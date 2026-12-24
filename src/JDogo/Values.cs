using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JDogo;

// The value model. Decoded values are:
//
//   null                 null
//   bool                 true, false
//   string               text
//   long                 an integer that fits in 64 bits
//   BigInteger           any larger integer, kept exactly
//   double               any other number
//   List<object?>        a list
//   JDogoObject          an object, keys in order
//
// The encoders also accept the other .NET number types, dictionaries (in their enumeration order), any
// IEnumerable, JsonElement / JsonNode, and anything System.Text.Json can serialize (properties in declared order).
internal static class Values
{
    // FromJson nests at most this deep; the encoders then apply MaxDepth.
    internal const int MaxJsonDepth = 1000;

    internal static object? Normalize(object? v, int depth, int limit)
    {
        switch (v)
        {
            case null:
                return null;
            case string s:
                return s;
            case bool b:
                return b;
            case long l:
                return l;
            case int i:
                return (long)i;
            case double d:
                return d;
            case short x:
                return (long)x;
            case sbyte x:
                return (long)x;
            case byte x:
                return (long)x;
            case ushort x:
                return (long)x;
            case uint x:
                return (long)x;
            case ulong x:
                return x <= long.MaxValue ? (long)x : new BigInteger(x);
            case nint x:
                return (long)x;
            case nuint x:
                return Normalize((ulong)x, depth, limit);
            case Int128 x:
                return BigValue((BigInteger)x);
            case UInt128 x:
                return BigValue((BigInteger)x);
            case BigInteger x:
                return BigValue(x);
            case float f:
                // The float's own shortest digits, as System.Text.Json writes it ((double)0.1f is 0.10000000149...).
                return double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            case Half h:
                return double.Parse(h.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            case decimal m:
                {
                    // JDogo numbers are doubles, as in JSON. A decimal a double holds exactly is written as before;
                    // any other one (12345678901234567.891m, 0.1m + 0.2m is fine) would be rounded silently, so it is
                    // refused: convert it to a string, or to double if rounding is acceptable.
                    var n = NumberValue(m.ToString(CultureInfo.InvariantCulture));
                    if (n is double d && (!decimal.TryParse(d.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var back) || back != m))
                    {
                        throw new ArgumentException($"JDogo cannot encode the decimal {m.ToString(CultureInfo.InvariantCulture)} exactly: a JDogo number is a double, which would round it. Convert it to a string, or to double if rounding is acceptable.", nameof(v));
                    }
                    return n;
                }
            case char c:
                return c.ToString();
            case JsonElement e:
                return Normalize(FromJson(e.GetRawText()), depth, limit);
            case JsonDocument doc:
                return Normalize(FromJson(doc.RootElement.GetRawText()), depth, limit);
            case JsonNode node:
                return Normalize(FromJson(node.ToJsonString()), depth, limit);
        }
        if (depth >= limit && (v is IEnumerable || v is IEnumerable<KeyValuePair<string, object?>>))
        {
            // The encoders never write text that a reader would reject.
            throw new JDogoLimitException($"Maximum recursion depth exceeded: {depth + 1} > {limit}");
        }
        switch (v)
        {
            case List<object?> list:
                {
                    var out1 = new List<object?>(list.Count);
                    foreach (var e in list)
                    {
                        out1.Add(Normalize(e, depth + 1, limit));
                    }
                    return out1;
                }
            case JDogoObject obj:
                {
                    var o = new JDogoObject(obj.Count);
                    foreach (var k in obj.KeyList)
                    {
                        o.Set(k, Normalize(obj.Raw(k), depth + 1, limit));
                    }
                    return o;
                }
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                {
                    var o = new JDogoObject();
                    foreach (var (k, val) in pairs)
                    {
                        o.Set(k, Normalize(val, depth + 1, limit));
                    }
                    return o;
                }
            case IDictionary dict:
                {
                    var o = new JDogoObject(dict.Count);
                    foreach (DictionaryEntry entry in dict)
                    {
                        var key = entry.Key as string ?? Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "";
                        o.Set(key, Normalize(entry.Value, depth + 1, limit));
                    }
                    return o;
                }
            case IEnumerable seq:
                {
                    var out2 = new List<object?>();
                    foreach (var e in seq)
                    {
                        out2.Add(Normalize(e, depth + 1, limit));
                    }
                    return out2;
                }
        }
        byte[] json;
        try
        {
            json = JsonSerializer.SerializeToUtf8Bytes(v, v.GetType());
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new ArgumentException($"JDogo cannot encode a {v.GetType()}: {e.Message}", nameof(v), e);
        }
        return Normalize(FromJson(Encoding.UTF8.GetString(json)), depth, limit);
    }

    // An integer that fits is a long, so every integer has one representation.
    internal static object BigValue(BigInteger x) =>
        x >= long.MinValue && x <= long.MaxValue ? (object)(long)x : x;

    // A JSON number: an integer of any size, or a double.
    internal static object NumberValue(string tok)
    {
        if (IsIntegerToken(tok))
        {
            return IntegerValue(tok);
        }
        if (!double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) || double.IsInfinity(f))
        {
            throw new FormatException($"JDogo: number out of range: {Clip(tok, 40)}");
        }
        return f;
    }

    // Reads '-?[0-9]+' (already checked) as a long, or a BigInteger when it does not fit.
    internal static object IntegerValue(string tok)
    {
        if (long.TryParse(tok, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
        {
            return n;
        }
        return BigValue(BigInteger.Parse(tok, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture));
    }

    internal static bool IsIntegerToken(string s)
    {
        var i = 0;
        if (i < s.Length && s[i] == '-')
        {
            i++;
        }
        if (i == s.Length)
        {
            return false;
        }
        for (; i < s.Length; i++)
        {
            if (s[i] < '0' || s[i] > '9')
            {
                return false;
            }
        }
        return true;
    }

    internal static string Clip(string s, int n) => s.Length <= n ? s : s[..n];

    // ------------------------------------------------------------------ JSON reader

    // A strict JSON reader (RFC 8259) that keeps object keys in order and integers of any size exactly.
    internal static object? FromJson(string text)
    {
        var r = new JsonReader(text);
        r.SkipWs();
        var v = r.ReadValue(0);
        r.SkipWs();
        if (r.Pos != text.Length)
        {
            throw r.Error("unexpected data after the JSON value");
        }
        return v;
    }

    private sealed class JsonReader
    {
        private readonly string _s;
        internal int Pos;

        internal JsonReader(string s) => _s = s;

        internal FormatException Error(string msg) => new($"JDogo: invalid JSON at offset {Pos}: {msg}");

        internal void SkipWs()
        {
            while (Pos < _s.Length && _s[Pos] is ' ' or '\t' or '\n' or '\r')
            {
                Pos++;
            }
        }

        private void Expect(char c)
        {
            if (Pos >= _s.Length || _s[Pos] != c)
            {
                throw Error($"expected '{c}'");
            }
            Pos++;
        }

        private bool Literal(string word)
        {
            if (string.CompareOrdinal(_s, Pos, word, 0, word.Length) == 0)
            {
                Pos += word.Length;
                return true;
            }
            return false;
        }

        internal object? ReadValue(int depth)
        {
            if (depth > MaxJsonDepth)
            {
                throw Error($"JSON nested deeper than {MaxJsonDepth} levels");
            }
            if (Pos >= _s.Length)
            {
                throw Error("unexpected end of JSON");
            }
            switch (_s[Pos])
            {
                case '{':
                    {
                        Pos++;
                        var obj = new JDogoObject();
                        SkipWs();
                        if (Pos < _s.Length && _s[Pos] == '}')
                        {
                            Pos++;
                            return obj;
                        }
                        while (true)
                        {
                            SkipWs();
                            if (Pos >= _s.Length || _s[Pos] != '"')
                            {
                                throw Error("expected a key");
                            }
                            var key = ReadString();
                            SkipWs();
                            Expect(':');
                            SkipWs();
                            obj.Set(key, ReadValue(depth + 1));
                            SkipWs();
                            if (Pos < _s.Length && _s[Pos] == ',')
                            {
                                Pos++;
                                continue;
                            }
                            Expect('}');
                            return obj;
                        }
                    }
                case '[':
                    {
                        Pos++;
                        var list = new List<object?>();
                        SkipWs();
                        if (Pos < _s.Length && _s[Pos] == ']')
                        {
                            Pos++;
                            return list;
                        }
                        while (true)
                        {
                            SkipWs();
                            list.Add(ReadValue(depth + 1));
                            SkipWs();
                            if (Pos < _s.Length && _s[Pos] == ',')
                            {
                                Pos++;
                                continue;
                            }
                            Expect(']');
                            return list;
                        }
                    }
                case '"':
                    return ReadString();
            }
            if (Literal("true"))
            {
                return true;
            }
            if (Literal("false"))
            {
                return false;
            }
            if (Literal("null"))
            {
                return null;
            }
            return ReadNumber();
        }

        private object ReadNumber()
        {
            var start = Pos;
            if (Pos < _s.Length && _s[Pos] == '-')
            {
                Pos++;
            }
            if (Pos < _s.Length && _s[Pos] == '0')
            {
                Pos++;
            }
            else if (Pos < _s.Length && _s[Pos] is >= '1' and <= '9')
            {
                while (Pos < _s.Length && char.IsAsciiDigit(_s[Pos]))
                {
                    Pos++;
                }
            }
            else
            {
                throw Error("invalid value");
            }
            if (Pos < _s.Length && _s[Pos] == '.')
            {
                Pos++;
                var fs = Pos;
                while (Pos < _s.Length && char.IsAsciiDigit(_s[Pos]))
                {
                    Pos++;
                }
                if (Pos == fs)
                {
                    throw Error("invalid number");
                }
            }
            if (Pos < _s.Length && _s[Pos] is 'e' or 'E')
            {
                Pos++;
                if (Pos < _s.Length && _s[Pos] is '+' or '-')
                {
                    Pos++;
                }
                var es = Pos;
                while (Pos < _s.Length && char.IsAsciiDigit(_s[Pos]))
                {
                    Pos++;
                }
                if (Pos == es)
                {
                    throw Error("invalid number");
                }
            }
            return NumberValue(_s[start..Pos]);
        }

        private string ReadString()
        {
            Pos++; // the opening quote
            var b = new StringBuilder();
            while (true)
            {
                if (Pos >= _s.Length)
                {
                    throw Error("unterminated string");
                }
                var c = _s[Pos++];
                if (c == '"')
                {
                    return b.ToString();
                }
                if (c < 0x20)
                {
                    throw Error("control character in string");
                }
                if (c != '\\')
                {
                    b.Append(c);
                    continue;
                }
                if (Pos >= _s.Length)
                {
                    throw Error("unterminated escape");
                }
                var e = _s[Pos++];
                switch (e)
                {
                    case '"' or '\\' or '/':
                        b.Append(e);
                        break;
                    case 'b':
                        b.Append('\b');
                        break;
                    case 'f':
                        b.Append('\f');
                        break;
                    case 'n':
                        b.Append('\n');
                        break;
                    case 'r':
                        b.Append('\r');
                        break;
                    case 't':
                        b.Append('\t');
                        break;
                    case 'u':
                        if (Pos + 4 > _s.Length || !IsHex4(_s, Pos))
                        {
                            throw Error("invalid unicode escape");
                        }
                        b.Append((char)int.Parse(_s.AsSpan(Pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                        Pos += 4;
                        break;
                    default:
                        throw Error($"invalid escape \\{e}");
                }
            }
        }
    }

    internal static bool IsHex4(string s, int at)
    {
        for (var i = at; i < at + 4; i++)
        {
            if (!char.IsAsciiHexDigit(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ JSON writer

    // Compact JSON, object keys in order; NaN and infinities as null, as JSON.stringify writes them.
    internal static string ToJson(object? v)
    {
        var b = new StringBuilder();
        WriteJson(b, Normalize(v, 0, MaxJsonDepth));
        return b.ToString();
    }

    private static void WriteJson(StringBuilder b, object? v)
    {
        switch (v)
        {
            case null:
                b.Append("null");
                break;
            case bool x:
                b.Append(x ? "true" : "false");
                break;
            case string s:
                WriteJsonString(b, s);
                break;
            case long l:
                b.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case BigInteger big:
                b.Append(big.ToString(CultureInfo.InvariantCulture));
                break;
            case double d:
                b.Append(double.IsFinite(d) ? Numbers.EsNumber(d) : "null");
                break;
            case List<object?> list:
                b.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    if (i > 0)
                    {
                        b.Append(',');
                    }
                    WriteJson(b, list[i]);
                }
                b.Append(']');
                break;
            case JDogoObject o:
                b.Append('{');
                for (var i = 0; i < o.KeyList.Count; i++)
                {
                    if (i > 0)
                    {
                        b.Append(',');
                    }
                    var k = o.KeyList[i];
                    WriteJsonString(b, k);
                    b.Append(':');
                    WriteJson(b, o.Raw(k));
                }
                b.Append('}');
                break;
        }
    }

    // A JSON string: control characters and lone surrogates escaped, everything else as it is.
    internal static void WriteJsonString(StringBuilder b, string s)
    {
        b.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"':
                    b.Append("\\\"");
                    break;
                case '\\':
                    b.Append("\\\\");
                    break;
                case '\n':
                    b.Append("\\n");
                    break;
                case '\r':
                    b.Append("\\r");
                    break;
                case '\t':
                    b.Append("\\t");
                    break;
                case '\b':
                    b.Append("\\b");
                    break;
                case '\f':
                    b.Append("\\f");
                    break;
                default:
                    if (c < 0x20)
                    {
                        b.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    }
                    else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                    {
                        b.Append(c).Append(s[++i]);
                    }
                    else if (char.IsSurrogate(c))
                    {
                        b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        b.Append(c);
                    }
                    break;
            }
        }
        b.Append('"');
    }

    // ------------------------------------------------------------------ equality

    // Whether a and b are the same JSON value: numbers by value (5 and 5.0 are equal, spec 2.1 rule 5.2),
    // objects by their keys in order and their values.
    internal static bool EqualValues(object? a, object? b)
    {
        switch (a)
        {
            case List<object?> x:
                {
                    if (b is not List<object?> y || x.Count != y.Count)
                    {
                        return false;
                    }
                    for (var i = 0; i < x.Count; i++)
                    {
                        if (!EqualValues(x[i], y[i]))
                        {
                            return false;
                        }
                    }
                    return true;
                }
            case JDogoObject x:
                {
                    if (b is not JDogoObject y || x.Count != y.Count)
                    {
                        return false;
                    }
                    for (var i = 0; i < x.Count; i++)
                    {
                        var k = x.KeyList[i];
                        if (!string.Equals(y.KeyList[i], k, StringComparison.Ordinal) || !EqualValues(x.Raw(k), y.Raw(k)))
                        {
                            return false;
                        }
                    }
                    return true;
                }
            case long or BigInteger or double:
                return IsNumber(b) && NumbersEqual(a, b!);
            default:
                return Equals(a, b);
        }
    }

    internal static bool IsNumber(object? v) => v is long or BigInteger or double;

    // Exact numeric equality; NaN equals nothing.
    internal static bool NumbersEqual(object a, object b)
    {
        if (a is double x)
        {
            if (b is double y)
            {
                return x == y;
            }
            return DoubleEqualsInteger(x, ToBig(b));
        }
        if (b is double y2)
        {
            return DoubleEqualsInteger(y2, ToBig(a));
        }
        return ToBig(a) == ToBig(b);
    }

    private static bool DoubleEqualsInteger(double d, BigInteger n) =>
        double.IsFinite(d) && d == Math.Floor(d) && new BigInteger(d) == n;

    internal static BigInteger ToBig(object v) => v is long l ? l : (BigInteger)v;
}
