using System.Globalization;
using System.Text;

namespace JDogo;

/// <summary>What a compute prompt shows of the data.</summary>
public enum ComputeView
{
    /// <summary>The schema card: row count and, per column, the type, nulls and the range or the values.</summary>
    Schema,

    /// <summary>
    /// The data itself as readable JDogo, with the instruction that explains it, the row count and, from 20 rows,
    /// numbered rows. More input tokens than the schema card, but the model sees the values.
    /// </summary>
    Full,
}

// The data block of the full-data compute prompt. The layout and instruction follow Python's jdogo/_legible.py
// (layout_counted, instruction_for) and TypeScript's and Java's JDogoAI.instructionFor.
internal static class FullView
{
    private const int NumberRowsFrom = 20;
    private const string RowNumberNote = "Rows are numbered 1., 2., ... to help counting; the numbers are not part of the data, and answers should not quote rows.";
    internal const string Concise = "JDogo: '@' header (^P prefix, $S suffix), rows newline-separated, '~' null.";
    internal const string Dict = "JDogo: '@' header (dictionary '@v1;v2' indexed 0,1..), rows newline-separated, '~' null.";
    private const string ConstNote = "'col=V' means every row has value V; that column is not repeated in the rows.";

    /// <summary>The AUTO data block of the query prompt for the data, without the question.</summary>
    internal static string DataBlock(object? data)
    {
        var body = JDogoCodec.EncodeReadable(data);
        var laid = LayoutCounted(InstructionFor(body), body, "");
        var i = laid.IndexOf("\n\nQuestion:", StringComparison.Ordinal);
        return (i < 0 ? laid : laid[..i]).Trim();
    }

    // Data rows of a JDogo table payload (lines after the '@' header), or -1 when it is not a row table.
    private static int TableRows(string data)
    {
        if (data.Length < 2 || data[0] != '@' || data.StartsWith("@=", StringComparison.Ordinal))
        {
            return -1;
        }
        var nl = data.IndexOf('\n');
        return nl < 0 ? -1 : CountLines(data[(nl + 1)..]);
    }

    private static int CountLines(string s) => s.Split('\n').Count(l => l.Length > 0);

    private static string RowsWord(int n) => n == 1 ? " row" : " rows";

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static string LayoutCounted(string instruction, string data, string question)
    {
        var rows = TableRows(data);
        var head = instruction.Length == 0 ? "" : instruction + "\n\n";
        if (rows < 0)
        {
            return head + "Data:\n" + data + "\n\nQuestion: " + question;
        }
        if (rows >= NumberRowsFrom)
        {
            var lines = data.Split('\n');
            var b = new StringBuilder(lines[0]);
            for (var i = 1; i < lines.Length; i++)
            {
                b.Append('\n').Append(Num(i)).Append(". ").Append(lines[i]);
            }
            data = b.ToString();
            head = (instruction.Length == 0 ? "" : instruction + " ") + RowNumberNote + "\n\n";
        }
        return head + "Data (" + Num(rows) + RowsWord(rows) + "):\n" + data + "\n\nQuestion: " + question;
    }

    private static string CountText(int rows) =>
        rows < 2 ? Num(rows) + RowsWord(rows) : "all " + Num(rows) + " rows (the complete result; nothing was left out)";

    // The plain-language instruction naming only the header features the payload uses.
    internal static string InstructionFor(string payload)
    {
        if (payload.Length == 0 || payload[0] != '@')
        {
            return Concise;
        }
        if (payload.StartsWith("@:", StringComparison.Ordinal))
        {
            var nl0 = payload.IndexOf('\n');
            var cols = nl0 < 0 ? payload[2..] : payload[2..nl0];
            var rows = payload.Count(c => c == '\n');
            var lead = cols.Length == 0
                ? "Each row lists"
                : "Each row starts with " + cols.Replace(",", ", ", StringComparison.Ordinal) + " (comma-separated), then lists";
            return "Data has " + CountText(rows) + ", one per line after the '@:' header line. " + lead
                + " only the other fields it has, as name=value separated by spaces; a field not listed is missing from that row."
                + (payload.Contains("=~", StringComparison.Ordinal) || payload.Contains(",~", StringComparison.Ordinal) ? " '~' is null." : "");
        }
        var nl = payload.IndexOf('\n');
        var header = nl < 0 ? payload[1..] : payload[1..nl];
        var body = nl < 0 ? "" : payload[(nl + 1)..];
        if (header.Contains(';', StringComparison.Ordinal))
        {
            return Dict;
        }
        if (header.Contains('+', StringComparison.Ordinal))
        {
            return Concise;
        }
        var keyed = header.StartsWith("{}", StringComparison.Ordinal);
        if (keyed)
        {
            header = header[2..];
        }
        var specs = ParseHeader(header);
        if (specs == null)
        {
            return Concise;
        }
        var nulls = body.StartsWith("~,", StringComparison.Ordinal) || body.Contains(",~,", StringComparison.Ordinal)
            || body.Contains(",~\n", StringComparison.Ordinal) || body.Contains("\n~,", StringComparison.Ordinal)
            || body.EndsWith(",~", StringComparison.Ordinal);
        var lines = body.Split('\n');
        var rowCount = lines.Count(l => l.Length > 0);
        var empty = lines.Any(l => l.StartsWith(',') || l.EndsWith(',') || l.Contains(",,", StringComparison.Ordinal));
        var cells = new List<string>();
        var notes = new List<string>();
        var nested = Describe(specs, cells, notes, "", "");
        var out_ = new StringBuilder();
        if (nested)
        {
            out_.Append("Data is a table of ").Append(CountText(rowCount))
                .Append(", one per line after the '@' header line. Each row's cells, in order: ")
                .Append(keyed ? "key, " : "").Append(string.Join(", ", cells)).Append('.');
        }
        else
        {
            out_.Append("Data is a CSV table of ").Append(CountText(rowCount))
                .Append(": the first line (after '@') names the columns, then one row per line.");
            if (keyed)
            {
                out_.Append(" '@{}': each row starts with its key name.");
            }
        }
        foreach (var n in notes)
        {
            out_.Append(' ').Append(n);
        }
        if (nulls)
        {
            out_.Append(" '~' is null.");
        }
        if (empty)
        {
            out_.Append(" An empty cell means the row does not have that field.");
        }
        return out_.ToString();
    }

    private sealed class Spec
    {
        public string Raw = "", Name = "";
        public string? Prefix, Suffix;
        public bool Constant, Wrapped;
        public int Kind; // 0 plain, 1 object, 2 list
        public List<Spec> Sub = [];
    }

    // Names a row's cells in order (flattened objects by their path) and notes each list, wrapped object, constant
    // and affix column, a list or wrapped object before the lists inside it.
    private static bool Describe(List<Spec> specs, List<string> cells, List<string> notes, string rel, string abs)
    {
        var nested = false;
        foreach (var s in specs)
        {
            if (s.Constant)
            {
                if (!notes.Contains(ConstNote))
                {
                    notes.Add(ConstNote);
                }
                continue;
            }
            if (s.Kind == 1 && !s.Wrapped)
            {
                nested = true;
                Describe(s.Sub, cells, notes, rel + s.Name + ".", abs + s.Name + ".");
                continue;
            }
            var path = abs + s.Name;
            var name = rel + s.Name;
            cells.Add(name.Contains(',', StringComparison.Ordinal) ? "\"" + name + "\"" : name);
            if (s.Kind is 1 or 2)
            {
                nested = true;
                var sub = new List<string>();
                var inner = new List<string>();
                Describe(s.Sub, sub, inner, "", path + ".");
                if (s.Kind == 1)
                {
                    notes.Add(path + " is written as (" + string.Join(",", sub) + "), left empty when missing.");
                }
                else
                {
                    notes.Add(path + " is a list in [ ] with one entry per ';'; each entry is "
                        + (s.Wrapped ? "(" + string.Join(",", sub) + ") or ~" : string.Join(",", sub)) + ".");
                }
                foreach (var n in inner)
                {
                    if (n != ConstNote || !notes.Contains(n))
                    {
                        notes.Add(n);
                    }
                }
            }
            else if (s.Prefix != null || s.Suffix != null)
            {
                string what;
                if (s.Prefix != null && s.Suffix != null)
                {
                    what = "starts with '" + s.Prefix + "' and ends with '" + s.Suffix + "'";
                }
                else if (s.Prefix != null)
                {
                    what = "starts with '" + s.Prefix + "'";
                }
                else
                {
                    what = "ends with '" + s.Suffix + "'";
                }
                notes.Add("In column " + path + " (header '" + s.Raw + "'), every value " + what + "; the rows leave that part out.");
            }
        }
        return nested;
    }

    private static int ScanHeaderValue(string h, int p, string stops)
    {
        var depth = 0;
        while (p < h.Length)
        {
            var c = h[p];
            if (c == '"')
            {
                p++;
                while (p < h.Length && h[p] != '"')
                {
                    if (h[p] == '\\')
                    {
                        p++;
                    }
                    p++;
                }
                p++;
                continue;
            }
            if (c is '[' or '{' or '(')
            {
                if (depth == 0 && stops.Contains(c, StringComparison.Ordinal))
                {
                    return p;
                }
                depth++;
            }
            else if (c is ']' or '}' or ')')
            {
                if (depth == 0)
                {
                    return p;
                }
                depth--;
            }
            else if (depth == 0 && stops.Contains(c, StringComparison.Ordinal))
            {
                return p;
            }
            p++;
        }
        return p;
    }

    // h[a..b] with Python's clamping, for a scan that ends past the text (an unclosed quote).
    private static string Clamp(string h, int a, int b)
    {
        b = Math.Min(b, h.Length);
        return a >= b ? "" : h[a..b];
    }

    private static string UnquoteHeader(string s) =>
        s.Length >= 2 && s[0] == '"' && s[^1] == '"'
            ? s[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal)
            : s;

    private static List<Spec>? ParseHeader(string h)
    {
        var p = 0;
        var out_ = ParseSpecs(h, ref p, false);
        return out_ != null && p == h.Length ? out_ : null;
    }

    private static List<Spec>? ParseSpecs(string h, ref int p, bool inner)
    {
        var out_ = new List<Spec>();
        while (p < h.Length)
        {
            var s = new Spec();
            var start = p;
            var e = ScanHeaderValue(h, p, "{[?^$=,");
            s.Name = UnquoteHeader(Clamp(h, p, e));
            p = e;
            if (p < h.Length && (h[p] == '{' || h.AsSpan(p).StartsWith("?{", StringComparison.Ordinal)))
            {
                s.Kind = 1;
                s.Wrapped = h[p] == '?';
                p += s.Wrapped ? 2 : 1;
                var sub = ParseSpecs(h, ref p, true);
                if (sub == null)
                {
                    return null;
                }
                s.Sub = sub;
            }
            else if (p < h.Length && h.AsSpan(p).StartsWith("[]", StringComparison.Ordinal))
            {
                s.Kind = 2;
                p += 2;
                if (p < h.Length && h[p] == '?')
                {
                    s.Wrapped = true;
                    p++;
                }
                if (p >= h.Length || h[p] != '{')
                {
                    return null;
                }
                p++;
                var sub = ParseSpecs(h, ref p, true);
                if (sub == null)
                {
                    return null;
                }
                s.Sub = sub;
            }
            else
            {
                if (p < h.Length && h[p] == '=')
                {
                    p = ScanHeaderValue(h, p + 1, ",");
                    s.Constant = true;
                }
                if (p < h.Length && h[p] == '^')
                {
                    e = ScanHeaderValue(h, p + 1, "$,");
                    s.Prefix = UnquoteHeader(Clamp(h, p + 1, e));
                    p = e;
                }
                if (p < h.Length && h[p] == '$')
                {
                    e = ScanHeaderValue(h, p + 1, ",");
                    s.Suffix = UnquoteHeader(Clamp(h, p + 1, e));
                    p = e;
                }
            }
            s.Raw = Clamp(h, start, p);
            out_.Add(s);
            if (p >= h.Length)
            {
                break;
            }
            var c = h[p];
            if (c == ',')
            {
                p++;
                continue;
            }
            if (c == '}' && inner)
            {
                p++;
                return out_;
            }
            return null;
        }
        return inner ? null : out_;
    }
}
