using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JDogo;

// Readers for older layouts. JDogo 1.x text ('|'-separated rows) and the old typed layout
// ('!JDOGO/2 @mode TYPED') must still load (spec 2.1 rule 10.3). This package reads them and never writes them.
internal sealed class Legacy
{
    internal const string TypedDocMarker = "!JDOGO/2 @doc";
    internal const string TypedV1Header = "!JDOGO/2 @mode TYPED";

    private static readonly Regex V1Object = new("\\{[^{}:\"]*=", RegexOptions.CultureInvariant); // {key=value}
    private static readonly Regex V1Number = new(@"^-?[0-9]+(\.[0-9]+)?([eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex LineEnd = new("\r?\n", RegexOptions.CultureInvariant);

    private readonly int _maxDepth;
    private readonly int _maxCollection;
    private readonly long _maxExpansion;

    internal Legacy(int maxDepth, int maxCollection, long maxExpansion = JDogoCodec.MaxExpansion)
    {
        _maxDepth = maxDepth;
        _maxCollection = maxCollection;
        _maxExpansion = maxExpansion;
    }

    // A marker only the 1.x format writes: a '@' header with '|'-separated rows, a {key=value} object, or the
    // headers '@', '@empty[]' and '@nulls[n]'.
    internal static bool LooksV1(string text)
    {
        var s = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (!s.StartsWith('@'))
        {
            return false;
        }
        var nl = s.IndexOf('\n');
        var first = nl < 0 ? s : s[..nl];
        var rest = nl < 0 ? "" : s[(nl + 1)..];
        if (first.EndsWith('\r'))
        {
            first = first[..^1];
        }
        if (first == "@" || first.StartsWith("@empty[]", StringComparison.Ordinal) || first.StartsWith("@nulls[", StringComparison.Ordinal))
        {
            return true;
        }
        return rest.Contains('|') || V1Object.IsMatch(rest);
    }

    private void CheckSize(int n)
    {
        if (n > _maxCollection)
        {
            throw new JDogoLimitException($"Collection size {n} exceeds the maximum of {_maxCollection}");
        }
    }

    // Splits on line endings and drops empty lines, as the 1.x readers do.
    private static List<string> NonEmptyLines(string s) => LineEnd.Split(s).Where(l => l.Length > 0).ToList();

    // Reads JDogo 1.x compact text.
    internal object? DecodeV1(string text)
    {
        var s = text.Trim();
        if (s is "" or "null" or "~")
        {
            return null;
        }
        if (s == "@empty[]")
        {
            return new List<object?>();
        }
        if (s.StartsWith("@nulls[", StringComparison.Ordinal) && s.EndsWith(']'))
        {
            return Nulls(s["@nulls[".Length..^1]);
        }
        if (!s.StartsWith('@'))
        {
            return ScalarOrList(s);
        }
        var lines = NonEmptyLines(s);
        var pipes = lines.Skip(1).Any(l => l.Contains('|'));
        if (!pipes)
        {
            try
            {
                return Decoder.DecodeDocument(s, _maxDepth, _maxCollection, _maxExpansion);
            }
            catch (JDogoException)
            {
                // read as 1.x below
            }
        }
        var names = SplitEscaped(lines[0][1..], ',').Select(n => n.Trim()).ToList();
        return Rows(names, lines.Skip(1).ToList());
    }

    private object? Nulls(string count)
    {
        if (!int.TryParse(count.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < 0)
        {
            return new List<object?>();
        }
        CheckSize(n);
        return Enumerable.Repeat<object?>(null, n).ToList();
    }

    private object? ScalarOrList(string s)
    {
        if (s.StartsWith('[') && s.EndsWith(']') && s.Length >= 2)
        {
            var inner = s[1..^1].Trim();
            if (inner.Length == 0)
            {
                return new List<object?>();
            }
            var parts = SplitEscaped(inner, ',');
            CheckSize(parts.Count);
            return parts.Select(p => Unescape(p.Trim(), 1)).ToList();
        }
        return Unescape(s, 1);
    }

    // '|'-separated rows under the given field names: one row is an object, several a list.
    private object? Rows(List<string> names, List<string> lines)
    {
        CheckSize(lines.Count);
        var output = new List<object?>(lines.Count);
        foreach (var line in lines)
        {
            if (line == "null")
            {
                output.Add(null);
                continue;
            }
            var cells = SplitEscaped(line, '|');
            var item = new JDogoObject();
            for (var i = 0; i < names.Count; i++)
            {
                item.Set(names[i], Unescape(i < cells.Count ? cells[i] : "~", 1));
            }
            output.Add(item);
        }
        return output.Count switch
        {
            0 => new List<object?>(),
            1 => output[0],
            _ => output,
        };
    }

    // One 1.x cell.
    private object? Unescape(string tok, int depth)
    {
        if (depth > _maxDepth)
        {
            throw new JDogoLimitException($"Maximum recursion depth exceeded: {depth} > {_maxDepth}");
        }
        switch (tok)
        {
            case "" or "~" or "null":
                return null;
            case "\"\"":
                return "";
            case "true":
                return true;
            case "false":
                return false;
        }
        if (V1Number.IsMatch(tok))
        {
            if (Values.IsIntegerToken(tok))
            {
                return Values.IntegerValue(tok);
            }
            if (!double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) || double.IsInfinity(f))
            {
                throw new JDogoSyntaxException(0, $"number out of range: {Values.Clip(tok, 40)}");
            }
            return f;
        }
        if (tok.Length >= 2 && tok.StartsWith('[') && tok.EndsWith(']'))
        {
            var inner = tok[1..^1].Trim();
            var output = new List<object?>();
            if (inner.Length == 0)
            {
                return output;
            }
            foreach (var p in SplitEscaped(inner, ','))
            {
                output.Add(Unescape(p.Trim(), depth + 1));
            }
            return output;
        }
        if (tok.Length >= 2 && tok.StartsWith('{') && tok.EndsWith('}'))
        {
            var inner = tok[1..^1].Trim();
            var output = new JDogoObject();
            if (inner.Length == 0)
            {
                return output;
            }
            foreach (var p in SplitEscaped(inner, ','))
            {
                var eq = p.IndexOf('=');
                if (eq < 0)
                {
                    output.Set(p.Trim(), null);
                    continue;
                }
                output.Set(p[..eq].Trim(), Unescape(p[(eq + 1)..].Trim(), depth + 1));
            }
            return output;
        }
        var b = new StringBuilder(tok.Length);
        for (var i = 0; i < tok.Length; i++)
        {
            if (tok[i] == '\\' && i + 1 < tok.Length)
            {
                i++;
                b.Append(tok[i] switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    _ => tok[i], // '\|', '\\', '\,' and any other escaped character stand for themselves
                });
                continue;
            }
            b.Append(tok[i]);
        }
        return b.ToString();
    }

    // Splits on delim outside brackets and braces, keeping backslash escapes in the parts.
    private static List<string> SplitEscaped(string s, char delim)
    {
        var parts = new List<string>();
        int start = 0, bracket = 0, brace = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\')
            {
                i++;
            }
            else if (c == '[')
            {
                bracket++;
            }
            else if (c == ']')
            {
                bracket = Math.Max(0, bracket - 1);
            }
            else if (c == '{')
            {
                brace++;
            }
            else if (c == '}')
            {
                brace = Math.Max(0, brace - 1);
            }
            else if (c == delim && bracket == 0 && brace == 0)
            {
                parts.Add(s[start..i]);
                start = i + 1;
            }
        }
        parts.Add(start <= s.Length ? s[start..] : "");
        return parts;
    }

    // ------------------------------------------------------------------ typed

    // Typed JDogo: '!JDOGO/2 @doc' and a document, as every SDK writes it, or the older '!JDOGO/2 @mode TYPED'
    // layout.
    internal object? DecodeTyped(string text)
    {
        foreach (var marker in new[] { TypedDocMarker + "\n", TypedDocMarker + "\r\n" })
        {
            if (text.StartsWith(marker, StringComparison.Ordinal))
            {
                return Decoder.DecodeDocument(text[marker.Length..], _maxDepth, _maxCollection, _maxExpansion);
            }
        }
        var s = text.Trim();
        if (s.StartsWith(TypedV1Header, StringComparison.Ordinal))
        {
            s = s[TypedV1Header.Length..].Trim();
        }
        if (s is "" or "null" or "~")
        {
            return null;
        }
        if (s.StartsWith("@list empty", StringComparison.Ordinal))
        {
            return new List<object?>();
        }
        if (s.StartsWith("@list nulls", StringComparison.Ordinal))
        {
            var at = s.IndexOf("count=", StringComparison.Ordinal);
            var words = at < 0 ? Array.Empty<string>() : s[(at + "count=".Length)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return words.Length > 0 ? Nulls(words[0]) : new List<object?>();
        }
        var lines = NonEmptyLines(s);
        if (lines[0].StartsWith("@type ", StringComparison.Ordinal))
        {
            return ScalarOrList(string.Join("\n", lines.Skip(1)).Trim());
        }
        if (!lines[0].StartsWith("@fields ", StringComparison.Ordinal))
        {
            return Unescape(s, 1);
        }
        var specs = SplitEscaped(lines[0]["@fields ".Length..].Trim(), ',');
        var names = specs.Select(spec =>
        {
            var t = spec.Trim();
            var colon = t.IndexOf(':');
            return (colon < 0 ? t : t[..colon]).Trim();
        }).ToList();
        return Rows(names, lines.Skip(1).ToList());
    }
}
