using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace JDogo;

// The readable encoder (Java DocCodec.encodeLegibleKeys, Python encode_readable, TypeScript encodeReadable):
// full key names and values, no differences, dictionaries or ditto marks. Columns may still hoist a shared
// prefix or suffix, and wide sparse rows use '@:' record lines (spec 2.3 rule 3.2). Every reader decodes it.
internal sealed class Readable
{
    private const int SparseMinColumns = 8;
    private const double SparseMaxFill = 0.5;
    private const double PromptMissingShare = 0.2;
    private const double PromptHybridMaxGrowth = 1.5;
    private const int UniformSampleRows = 64;

    // ASCII digits only and '\z' (a .NET '$' also matches before a final line break).
    private static readonly Regex IsoDateTime = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}(T[0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?(Z|[+-][0-9]{2}:[0-9]{2})?)?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex HybridName = new(@"^[A-Za-z_][A-Za-z0-9_.\-]*\z", RegexOptions.CultureInvariant);
    internal static readonly Regex NumberToken = new(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);

    private readonly bool _nest;
    private readonly string _question;
    private bool _sawNested;

    private Readable(bool nest, string question)
    {
        _nest = nest;
        _question = question;
    }

    // ------------------------------------------------------------------ values

    private static string ReadableInline(object? v, bool inWrap, bool top)
    {
        var b = new StringBuilder();
        AppendReadable(b, v, inWrap, top);
        return b.ToString();
    }

    private static void AppendReadable(StringBuilder b, object? v, bool inWrap, bool top)
    {
        switch (v)
        {
            case double d:
                b.Append(Numbers.JavaDouble(d));
                break;
            case List<object?> list:
                b.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    if (i > 0)
                    {
                        b.Append(',');
                    }
                    AppendReadable(b, list[i], inWrap, false);
                }
                b.Append(']');
                break;
            case JDogoObject o:
                b.Append('{');
                for (var i = 0; i < o.Count; i++)
                {
                    if (i > 0)
                    {
                        b.Append(',');
                    }
                    var k = o.KeyList[i];
                    b.Append(Text.WriteKey(k)).Append(':');
                    AppendReadable(b, o.Raw(k), inWrap, false);
                }
                b.Append('}');
                break;
            default: // null, booleans, integers and strings are written as in compact documents
                Encoder.AppendInline(b, v, inWrap, top);
                break;
        }
    }

    // A value's type as Jackson would parse it, so equality follows Java's Objects.equals.
    private static int JavaType(object? v) => v switch
    {
        null => 0,
        bool => 1,
        long or BigInteger => 2,
        double => 3,
        string => 4,
        List<object?> => 5,
        JDogoObject => 6,
        _ => 7,
    };

    // java.util.Objects.equals for parsed JSON: 1 and 1.0 differ, NaN equals NaN, 0.0 and -0.0 differ, and
    // objects compare by keys regardless of order.
    private static bool JavaEquals(object? a, object? b)
    {
        if (JavaType(a) != JavaType(b))
        {
            return false;
        }
        switch (a)
        {
            case double x:
                {
                    var y = (double)b!;
                    if (double.IsNaN(x))
                    {
                        return double.IsNaN(y);
                    }
                    return x == y && double.IsNegative(x) == double.IsNegative(y);
                }
            case long or BigInteger:
                return Values.ToBig(a) == Values.ToBig(b!);
            case List<object?> x:
                {
                    var y = (List<object?>)b!;
                    if (x.Count != y.Count)
                    {
                        return false;
                    }
                    for (var i = 0; i < x.Count; i++)
                    {
                        if (!JavaEquals(x[i], y[i]))
                        {
                            return false;
                        }
                    }
                    return true;
                }
            case JDogoObject x:
                {
                    var y = (JDogoObject)b!;
                    if (x.Count != y.Count)
                    {
                        return false;
                    }
                    foreach (var k in x.KeyList)
                    {
                        if (!y.TryGetValue(k, out var yv) || !JavaEquals(x.Raw(k), yv))
                        {
                            return false;
                        }
                    }
                    return true;
                }
        }
        return Equals(a, b);
    }

    // ------------------------------------------------------------------ shape

    // The column order, and whether every row has exactly those keys in that order. Null keys when rows disagree.
    private static List<string>? KeyShape(List<JDogoObject> maps, out bool uniform)
    {
        uniform = true;
        if (maps.Count == 0)
        {
            return new List<string>();
        }
        var first = maps[0].KeyList;
        for (var i = 1; i < maps.Count; i++)
        {
            if (!maps[i].KeyList.SequenceEqual(first, StringComparer.Ordinal))
            {
                uniform = false;
                break;
            }
        }
        return uniform ? first : Encoder.ColumnOrder(maps);
    }

    private List<Field>? ReadableFields(List<JDogoObject> maps)
    {
        var keys = KeyShape(maps, out var uniform);
        return keys == null ? null : ReadableFieldsShape(maps, keys, uniform);
    }

    private List<Field>? ReadableFieldsShape(List<JDogoObject> maps, List<string> keys, bool uniform)
    {
        if (keys.Count == 0)
        {
            return null;
        }
        var n = maps.Count;
        // Uniform rows: column forms come from a sample, then are checked.
        var rows = uniform && n > UniformSampleRows ? maps.GetRange(0, UniformSampleRows) : maps;
        var output = new List<Field>(keys.Count);
        for (var i = 0; i < keys.Count; i++)
        {
            var k = keys[i];
            var col = new List<object?>(rows.Count);
            var absent = new bool[rows.Count];
            for (var r = 0; r < rows.Count; r++)
            {
                absent[r] = !rows[r].TryGetValue(k, out var v);
                col.Add(v);
            }
            var f = ReadableField(k, col, absent, i == 0);
            for (var r = rows.Count; r < n; r++)
            {
                var v = maps[r].Get(k);
                if (f.Kind == Kind.Const && !JavaEquals(f.ConstVal, v))
                {
                    f.Kind = Kind.Any;
                    f.ConstVal = null;
                    break;
                }
                if (f.Kind == Kind.Affix && (v is not string s || !s.StartsWith(f.Prefix, StringComparison.Ordinal) || !s.EndsWith(f.Suffix, StringComparison.Ordinal)))
                {
                    f.Kind = Kind.Any;
                    f.Prefix = "";
                    f.Suffix = "";
                    break;
                }
            }
            output.Add(f);
        }
        Encoder.CollapseGuard(output, keys, maps, false);
        return output;
    }

    private Field ReadableField(string name, List<object?> vals, bool[] absent, bool isFirst)
    {
        bool hasAbsent = false, hasNull = false, complexVal = false, seen = false;
        var present = new List<object?>();
        var nonNull = new List<object?>();
        for (var i = 0; i < vals.Count; i++)
        {
            var v = vals[i];
            if (absent[i])
            {
                hasAbsent = true;
                continue;
            }
            if (v == null)
            {
                hasNull = true;
            }
            else if (!seen)
            {
                seen = true;
                complexVal = v is List<object?> or JDogoObject;
            }
            present.Add(v);
            if (v != null)
            {
                nonNull.Add(v);
            }
        }
        var f = new Field(name);
        if (!complexVal && _nest)
        {
            if (!hasAbsent && vals.Count >= 2)
            {
                OptimizeReadable(f, vals, isFirst);
            }
            return f;
        }
        if (_nest && nonNull.Count > 0)
        {
            var objs = Encoder.AllObjects(nonNull);
            if (objs != null)
            {
                var sub = ReadableFields(objs);
                if (sub != null && sub.Count > 0)
                {
                    f.Kind = Kind.Obj;
                    f.Sub = sub;
                    f.Wrapped = hasAbsent || hasNull;
                    _sawNested = true;
                    return f;
                }
            }
            else
            {
                var items = ObjectItems(nonNull, out var nullItem);
                if (items != null && items.Count > 0)
                {
                    var sub = ReadableFields(items);
                    if (sub != null && sub.Count > 0)
                    {
                        f.Kind = Kind.Arr;
                        f.Sub = sub;
                        f.Wrapped = nullItem || Encoder.CellCount(sub) <= 1;
                        _sawNested = true;
                        return f;
                    }
                }
            }
        }
        if (!hasAbsent && present.Count >= 2)
        {
            OptimizeReadable(f, present, isFirst);
        }
        return f;
    }

    // The objects of lists whose items are all objects or null; null when a value is not such a list.
    private static List<JDogoObject>? ObjectItems(List<object?> vals, out bool nullItem)
    {
        nullItem = false;
        var items = new List<JDogoObject>();
        foreach (var v in vals)
        {
            if (v is not List<object?> list)
            {
                return null;
            }
            foreach (var e in list)
            {
                switch (e)
                {
                    case null:
                        nullItem = true;
                        break;
                    case JDogoObject o:
                        items.Add(o);
                        break;
                    default:
                        return null;
                }
            }
        }
        return items;
    }

    // ------------------------------------------------------------------ prefixes and suffixes

    private static int ReadableTokens(string s) => s.Length == 0 ? 0 : Math.Max(1, Text.TokenEstimate(s));

    private static int ReadableStringCost(string s)
    {
        if (s.Length == 0)
        {
            return 1;
        }
        var cost = ReadableTokens(s);
        if (Text.NeedsQuoteRaw(s, false, false))
        {
            cost += 2;
        }
        return cost;
    }

    private static bool IsIdentifierColumn(string name, List<string> vals, bool isFirst)
    {
        var lower = name.ToLowerInvariant();
        if (lower is "id" or "key" or "uuid" or "ref" or "sku")
        {
            return true;
        }
        foreach (var sfx in new[] { "_id", "_key", "_uuid", "_ref" })
        {
            if (lower.EndsWith(sfx, StringComparison.Ordinal))
            {
                return true;
            }
        }
        if (!isFirst || vals.Count == 0)
        {
            return false;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in vals)
        {
            if (!seen.Add(v))
            {
                return false;
            }
        }
        return true;
    }

    // Java's Character.isLetterOrDigit on one UTF-16 unit: false for a surrogate.
    private static bool LetterOrDigit16(char c) => Text.IsLetter16(c) || Text.IsDigit16(c);

    // Whether the question quotes one of the values as a whole word; such columns stay verbatim so a model can
    // match them.
    private static bool QuotedByQuestion(List<string> vals, string question)
    {
        if (question.Length == 0)
        {
            return false;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in vals)
        {
            if (s.Length < 2 || !seen.Add(s))
            {
                continue;
            }
            for (var from = 0; from <= question.Length;)
            {
                var at = question.IndexOf(s, from, StringComparison.Ordinal);
                if (at < 0)
                {
                    break;
                }
                var end = at + s.Length;
                var leftOk = at == 0 || !LetterOrDigit16(question[at - 1]);
                var rightOk = end == question.Length || !LetterOrDigit16(question[end]);
                if (leftOk && rightOk)
                {
                    return true;
                }
                from = at + 1;
            }
            if (seen.Count > 2000)
            {
                break;
            }
        }
        return false;
    }

    private static bool IsBareNumber(string s)
    {
        var digit = false;
        foreach (var c in s)
        {
            if (Text.IsAsciiDigit(c))
            {
                digit = true;
            }
            else if (c != '.' && c != '-' && c != '+')
            {
                return false;
            }
        }
        return digit;
    }

    // Whether removing the affixes leaves a bare number in at least half the values. Models then read the
    // column as numbers, so the affix is not hoisted.
    private static bool StrippingLeavesBareNumbers(List<string> vals, string pfx, string sfx)
    {
        int numeric = 0, need = pfx.Length + sfx.Length;
        foreach (var s in vals)
        {
            if (s.Length >= need && IsBareNumber(s[pfx.Length..(s.Length - sfx.Length)]))
            {
                numeric++;
            }
        }
        return vals.Count > 0 && numeric * 2 >= vals.Count;
    }

    private void OptimizeReadable(Field f, List<object?> vals, bool isFirst)
    {
        f.TrimIntegral = true;
        var first = vals[0];
        var allSame = true;
        for (var i = 1; i < vals.Count; i++)
        {
            if (!JavaEquals(first, vals[i]))
            {
                allSame = false;
                break;
            }
        }
        if (allSame)
        {
            f.Kind = Kind.Const;
            f.ConstVal = first;
            return;
        }
        var strs = Encoder.StringValues(vals);
        if (strs == null)
        {
            return;
        }
        var ident = IsIdentifierColumn(f.Name, strs, isFirst) || QuotedByQuestion(strs, _question) || AllIsoDates(strs);
        if (ident || strs.Count < 3)
        {
            return;
        }
        var pfx = Text.SnapPrefix(strs);
        var sfx = Text.SnapSuffix(strs, pfx.Length);
        if ((pfx.Length > 0 || sfx.Length > 0) && StrippingLeavesBareNumbers(strs, pfx, sfx))
        {
            if (sfx.Length > 0 && !StrippingLeavesBareNumbers(strs, "", sfx))
            {
                pfx = "";
            }
            else if (pfx.Length > 0 && sfx.Length > 0 && !StrippingLeavesBareNumbers(strs, pfx, ""))
            {
                sfx = "";
            }
            else
            {
                pfx = "";
                sfx = "";
            }
        }
        if (pfx.Length < 2 && sfx.Length < 2)
        {
            return;
        }
        int plain = 0, cost = 0;
        if (pfx.Length > 0)
        {
            cost += ReadableTokens(Text.WriteAffix(pfx)) + 1;
        }
        if (sfx.Length > 0)
        {
            cost += ReadableTokens(Text.WriteAffix(sfx)) + 1;
        }
        foreach (var s in strs)
        {
            plain += ReadableStringCost(s);
            cost += ReadableStringCost(s[pfx.Length..(s.Length - sfx.Length)]);
        }
        if (cost < plain * 0.95)
        {
            f.Kind = Kind.Affix;
            f.Prefix = pfx;
            f.Suffix = sfx;
        }
    }

    // Dates and timestamps stay whole, so a model can compare them with the times a question names (spec 2.3
    // rule 3.1).
    private static bool AllIsoDates(List<string> strs)
    {
        foreach (var s in strs)
        {
            if (!IsoDateTime.IsMatch(s))
            {
                return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ writers

    private static void WriteReadableSpecs(StringBuilder b, List<Field> fields)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            if (i > 0)
            {
                b.Append(',');
            }
            b.Append(Text.WriteKey(f.Name));
            switch (f.Kind)
            {
                case Kind.Obj or Kind.Arr:
                    if (f.Kind == Kind.Arr)
                    {
                        b.Append("[]");
                    }
                    if (f.Wrapped)
                    {
                        b.Append('?');
                    }
                    b.Append('{');
                    WriteReadableSpecs(b, f.Sub!);
                    b.Append('}');
                    break;
                case Kind.Const:
                    b.Append('=');
                    AppendReadable(b, f.ConstVal, false, false);
                    break;
                case Kind.Affix:
                    if (f.Prefix.Length > 0)
                    {
                        b.Append('^').Append(Text.WriteAffix(f.Prefix));
                    }
                    if (f.Suffix.Length > 0)
                    {
                        b.Append('$').Append(Text.WriteAffix(f.Suffix));
                    }
                    break;
            }
        }
    }

    private static string WriteReadableLeaf(Field f, object? v, bool inWrap)
    {
        if (f.Kind == Kind.Affix)
        {
            if (v is not string s)
            {
                return "~";
            }
            if (f.Prefix.Length + f.Suffix.Length > s.Length)
            {
                return Text.WriteRawString(s, inWrap);
            }
            var mid = s[f.Prefix.Length..(s.Length - f.Suffix.Length)];
            if (mid.StartsWith('~') || mid.StartsWith('^'))
            {
                return Text.Quote(mid); // a bare leading '~' or '^' reads as null or ditto (spec 2.3 rule 7.2)
            }
            return Text.WriteRawString(mid, inWrap);
        }
        if (v is double x && f.TrimIntegral && !double.IsInfinity(x) && Numbers.WholeUnder1e15(x) && !(x == 0 && double.IsNegative(x)))
        {
            return Numbers.Int((long)x);
        }
        return ReadableInline(v, inWrap, false);
    }

    private static bool WriteReadableFields(StringBuilder b, List<Field> fields, JDogoObject? m, bool started, bool inWrap)
    {
        foreach (var f in fields)
        {
            if (f.Kind == Kind.Const)
            {
                continue;
            }
            object? v = null;
            var present = m != null && m.TryGetValue(f.Name, out v);
            if (f.Kind == Kind.Obj && !f.Wrapped)
            {
                started = WriteReadableFields(b, f.Sub!, v as JDogoObject, started, inWrap);
                continue;
            }
            if (started)
            {
                b.Append(',');
            }
            started = true;
            if (!present)
            {
                continue;
            }
            switch (f.Kind)
            {
                case Kind.Obj:
                    if (v == null)
                    {
                        b.Append('~');
                        continue;
                    }
                    b.Append('(');
                    WriteReadableFields(b, f.Sub!, (JDogoObject)v, false, true);
                    b.Append(')');
                    break;
                case Kind.Arr:
                    {
                        if (v == null)
                        {
                            b.Append('~');
                            continue;
                        }
                        b.Append('[');
                        var list = (List<object?>)v;
                        for (var i = 0; i < list.Count; i++)
                        {
                            if (i > 0)
                            {
                                b.Append(';');
                            }
                            var obj = list[i] as JDogoObject;
                            if (!f.Wrapped)
                            {
                                WriteReadableFields(b, f.Sub!, obj, false, inWrap);
                            }
                            else if (obj == null)
                            {
                                b.Append('~');
                            }
                            else
                            {
                                b.Append('(');
                                WriteReadableFields(b, f.Sub!, obj, false, true);
                                b.Append(')');
                            }
                        }
                        b.Append(']');
                        break;
                    }
                default:
                    b.Append(WriteReadableLeaf(f, v, inWrap));
                    break;
            }
        }
        return started;
    }

    private static string? ReadableTable(string lead, List<Field> fields, List<JDogoObject> rows, List<string>? keys, bool uniform)
    {
        var b = new StringBuilder(lead);
        WriteReadableSpecs(b, fields);
        var flat = fields.All(f => f.Kind != Kind.Obj && f.Kind != Kind.Arr);
        if (flat && keys == null && uniform)
        {
            foreach (var m in rows)
            {
                b.Append('\n');
                var first = true;
                foreach (var f in fields)
                {
                    if (f.Kind == Kind.Const)
                    {
                        continue;
                    }
                    if (!first)
                    {
                        b.Append(',');
                    }
                    first = false;
                    b.Append(WriteReadableLeaf(f, m.Get(f.Name), false));
                }
            }
            return b.ToString();
        }
        for (var r = 0; r < rows.Count; r++)
        {
            b.Append('\n');
            var mark = b.Length;
            var started = false;
            if (keys != null)
            {
                b.Append(Text.WriteRawString(keys[r], false));
                started = true;
            }
            WriteReadableFields(b, fields, rows[r], started, false);
            if (b.Length == mark)
            {
                return null;
            }
        }
        return b.ToString();
    }

    private static string? ReadableMatrix(List<object?> rows)
    {
        var b = new StringBuilder("@[]");
        foreach (var r in rows)
        {
            var row = (List<object?>)r!;
            if (row.Count == 0)
            {
                return null;
            }
            b.Append('\n');
            for (var i = 0; i < row.Count; i++)
            {
                if (row[i] is List<object?> or JDogoObject)
                {
                    return null;
                }
                if (i > 0)
                {
                    b.Append(',');
                }
                AppendReadable(b, row[i], false, false);
            }
        }
        return b.ToString();
    }

    private string? ReadableWith(object? v)
    {
        switch (v)
        {
            case List<object?> x:
                {
                    if (x.Count == 0)
                    {
                        return null;
                    }
                    var maps = Encoder.AllObjects(x);
                    if (maps != null)
                    {
                        var keys = KeyShape(maps, out var uniform);
                        if (keys == null || keys.Count == 0)
                        {
                            return null;
                        }
                        var fields = ReadableFieldsShape(maps, keys, uniform);
                        if (fields == null || Encoder.CellCount(fields) == 0)
                        {
                            return null;
                        }
                        return ReadableTable("@", fields, maps, null, uniform);
                    }
                    if (x.Count >= 2)
                    {
                        return x.All(e => e is List<object?>) ? ReadableMatrix(x) : null;
                    }
                    return null;
                }
            case JDogoObject x:
                {
                    if (x.Count == 0)
                    {
                        return null;
                    }
                    if (x.Count >= 2)
                    {
                        var maps = Encoder.AllObjects(Encoder.ObjectValues(x));
                        if (maps != null)
                        {
                            var keys = KeyShape(maps, out var uniform);
                            if (keys != null && keys.Count > 0)
                            {
                                var fields = ReadableFieldsShape(maps, keys, uniform);
                                if (fields != null && Encoder.CellCount(fields) > 0)
                                {
                                    return ReadableTable("@{}", fields, maps, x.KeyList, uniform);
                                }
                            }
                        }
                    }
                    var one = new List<JDogoObject> { x };
                    var oneKeys = KeyShape(one, out var oneUniform);
                    if (oneKeys == null || oneKeys.Count == 0)
                    {
                        return null;
                    }
                    var oneFields = ReadableFieldsShape(one, oneKeys, oneUniform);
                    if (oneFields == null || Encoder.CellCount(oneFields) == 0)
                    {
                        return null;
                    }
                    return ReadableTable("@=", oneFields, one, null, oneUniform);
                }
        }
        return null;
    }

    // ------------------------------------------------------------------ record lines ('@:')

    private static bool IsHybridScalar(object? v) => v is null or string or long or BigInteger or double or bool;

    private static string WriteHybridScalar(object? v)
    {
        switch (v)
        {
            case null:
                return "~";
            case bool x:
                return x ? "true" : "false";
            case long l:
                return Numbers.Int(l);
            case BigInteger big:
                return big.ToString(CultureInfo.InvariantCulture);
            case double d:
                if (!double.IsFinite(d))
                {
                    return "null";
                }
                if (Numbers.WholeUnder1e15(d))
                {
                    return Numbers.Int((long)d);
                }
                return Numbers.JavaDouble(d); // a fraction keeps its leading zero: 0.5 reads as a number (spec 2.3 rule 7.4)
        }
        var s = (string)v;
        var bare = s.Length > 0 && s is not ("~" or "true" or "false") && !NumberToken.IsMatch(s) && s[0] != '{' && s[0] != '[';
        if (bare)
        {
            foreach (var c in s)
            {
                if (c <= ' ' || c is ',' or '=' or '"' or '\\')
                {
                    bare = false;
                    break;
                }
            }
        }
        return bare ? s : Text.Quote(s);
    }

    // A list of objects whose union of keys is wide (8 or more) and mostly (over 50%) absent.
    private static bool IsWideSparse(List<JDogoObject> rows)
    {
        if (rows.Count < 2)
        {
            return false;
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var present = 0;
        foreach (var r in rows)
        {
            keys.UnionWith(r.KeyList);
            present += r.Count;
        }
        if (keys.Count < SparseMinColumns)
        {
            return false;
        }
        return present < SparseMaxFill * keys.Count * rows.Count;
    }

    // 5 or more objects, 3 or more field names, one missing from at least 20% of the rows.
    private static bool HasMissingColumn(List<JDogoObject> rows)
    {
        if (rows.Count < 5)
        {
            return false;
        }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            foreach (var k in r.KeyList)
            {
                counts[k] = counts.GetValueOrDefault(k) + 1;
            }
        }
        if (counts.Count < 3)
        {
            return false;
        }
        return counts.Values.Any(c => rows.Count - c >= PromptMissingShare * rows.Count);
    }

    // '@:' and the leading fields every row has, then one row per line: those as CSV, every other field as
    // ' name=value'.
    private static string? EncodeHybrid(List<JDogoObject> rows)
    {
        List<string>? dense = null;
        foreach (var m in rows)
        {
            var prefix = new List<string>();
            foreach (var k in m.KeyList)
            {
                if (!HybridName.IsMatch(k))
                {
                    return null;
                }
                if (dense != null && prefix.Count >= dense.Count)
                {
                    continue;
                }
                if (dense != null && !string.Equals(dense[prefix.Count], k, StringComparison.Ordinal))
                {
                    break;
                }
                if (!IsHybridScalar(m.Raw(k)))
                {
                    break;
                }
                prefix.Add(k);
            }
            if (dense == null)
            {
                dense = prefix;
            }
            else if (prefix.Count < dense.Count)
            {
                dense = dense.GetRange(0, prefix.Count);
            }
        }
        dense ??= new List<string>();
        foreach (var m in rows)
        {
            if (dense.Count == 0 && m.Count == 0)
            {
                return null;
            }
            foreach (var k in m.KeyList)
            {
                if (!HybridName.IsMatch(k))
                {
                    return null;
                }
            }
        }
        var b = new StringBuilder("@:");
        b.AppendJoin(',', dense);
        foreach (var m in rows)
        {
            b.Append('\n');
            for (var i = 0; i < m.Count; i++)
            {
                var k = m.KeyList[i];
                var val = m.Raw(k);
                if (i < dense.Count)
                {
                    if (i > 0)
                    {
                        b.Append(',');
                    }
                    b.Append(WriteHybridScalar(val));
                    continue;
                }
                if (i > 0)
                {
                    b.Append(' ');
                }
                b.Append(k).Append('=');
                if (IsHybridScalar(val))
                {
                    b.Append(WriteHybridScalar(val));
                }
                else
                {
                    AppendReadable(b, val, false, false);
                }
            }
        }
        return b.ToString();
    }

    // ------------------------------------------------------------------ entry point

    internal static string Encode(object? v, string question, bool denseSparse)
    {
        var nested = new Readable(true, question);
        var res = nested.ReadableWith(v);
        if (res == null || nested._sawNested)
        {
            var flat = new Readable(false, question).ReadableWith(v);
            if (flat != null && (res == null || flat.Length <= res.Length))
            {
                res = flat;
            }
        }
        var list = v as List<object?>;
        var rows = list == null ? null : Encoder.AllObjects(list);
        if (rows != null && list!.Count >= 2 &&
            (res == null || (!denseSparse && res.StartsWith('@') && IsWideSparse(rows))))
        {
            var hybrid = EncodeHybrid(rows);
            if (hybrid != null)
            {
                return hybrid;
            }
        }
        if (!denseSparse && res != null && res.StartsWith('@') && !res.StartsWith("@:", StringComparison.Ordinal) &&
            rows != null && HasMissingColumn(rows))
        {
            var hybrid = EncodeHybrid(rows);
            if (hybrid != null && hybrid.Length <= PromptHybridMaxGrowth * res.Length)
            {
                return hybrid;
            }
        }
        return res ?? ReadableInline(v, false, true);
    }
}
