using System.Globalization;
using System.Numerics;
using System.Text;

namespace JDogo;

internal enum Kind
{
    Any,
    Obj,   // nested object: name{...} or name?{...} (wrapped)
    Arr,   // list of objects: name[]{...} or name[]?{...} (wrapped)
    Const, // name=value: the same value in every row
    Dict,  // name@a;b;c: rows hold indexes
    Affix, // name^prefix$suffix, with '+' when the middle is an integer difference
    Delta, // name+: integer differences
    Time,  // name+t / name+t3: timestamp differences (spec 2.2)
}

internal sealed class Field
{
    internal readonly string Name;
    internal Kind Kind;
    internal List<Field>? Sub;
    internal bool Wrapped;
    internal object? ConstVal;
    internal List<string>? Dict;
    internal Dictionary<string, int>? DictIndex;
    internal string Prefix = "";
    internal string Suffix = "";
    internal bool Delta;
    internal int TimeUnit;
    internal bool TrimIntegral; // readable encoder: whole floats in this column as integers

    // Running state while a table is written or read.
    internal long Prev;
    internal bool HasPrev;
    internal object? PrevVal;

    // Copy sizes (spec 2.3.2 rule 8.1): the text as written of the constant, each dictionary entry, the prefix plus
    // suffix, and the cell that a '^' repeats.
    internal int ConstSize;
    internal List<int>? DictSizes;
    internal int AffixSize;
    internal int PrevSize;

    internal Field(string name) => Name = name;

    internal void Reset()
    {
        Prev = 0;
        HasPrev = false;
        PrevVal = null;
        PrevSize = 0;
    }

    // The difference from the previous running value (the value itself on the first row).
    internal long NextDiff(long cur)
    {
        var diff = HasPrev ? unchecked(cur - Prev) : cur;
        Prev = cur;
        HasPrev = true;
        return diff;
    }
}

// The compact encoder: the lossless document format, byte for byte the same as the Java, Python and
// TypeScript SDKs write it (spec 2.3).
internal sealed class Encoder
{
    private readonly bool _nest;
    private readonly bool _timeDeltas;
    private bool _sawNested;

    private Encoder(bool nest, bool timeDeltas)
    {
        _nest = nest;
        _timeDeltas = timeDeltas;
    }

    // ------------------------------------------------------------------ inline values

    internal static string WriteInline(object? v, bool inWrap, bool top)
    {
        var b = new StringBuilder();
        AppendInline(b, v, inWrap, top);
        return b.ToString();
    }

    internal static void AppendInline(StringBuilder b, object? v, bool inWrap, bool top)
    {
        switch (v)
        {
            case null:
                b.Append('~');
                break;
            case bool x:
                b.Append(x ? "true" : "false");
                break;
            case long l:
                b.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case BigInteger big:
                b.Append(big.ToString(CultureInfo.InvariantCulture));
                break;
            case double d:
                b.Append(Numbers.CompactFloat(d));
                break;
            case string s:
                b.Append(Text.WriteString(s, inWrap, top));
                break;
            case List<object?> list:
                b.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    if (i > 0)
                    {
                        b.Append(',');
                    }
                    AppendInline(b, list[i], inWrap, false);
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
                    AppendInline(b, o.Raw(k), inWrap, false);
                }
                b.Append('}');
                break;
        }
    }

    // ------------------------------------------------------------------ equality as the Java codec sees it

    // Same type and same value. 0 and 0.0 differ, as do 0.0 and -0.0; NaN equals nothing.
    internal static bool SameValue(object? a, object? b) => a switch
    {
        double x => b is double y && x == y && double.IsNegative(x) == double.IsNegative(y),
        BigInteger x => b is BigInteger y && x == y,
        List<object?> or JDogoObject => false,
        _ => Equals(a, b),
    };

    // SameValue for lists and objects too, with keys in the same order.
    internal static bool DeepSame(object? a, object? b)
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
                        if (!DeepSame(x[i], y[i]))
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
                        if (!string.Equals(y.KeyList[i], k, StringComparison.Ordinal) || !DeepSame(x.Raw(k), y.Raw(k)))
                        {
                            return false;
                        }
                    }
                    return true;
                }
            default:
                return SameValue(a, b);
        }
    }

    // ------------------------------------------------------------------ schema builder

    internal static int CellCount(List<Field> fields)
    {
        var n = 0;
        foreach (var f in fields)
        {
            if (f.Kind == Kind.Const)
            {
                continue;
            }
            n += f.Kind == Kind.Obj && !f.Wrapped ? CellCount(f.Sub!) : 1;
        }
        return n;
    }

    // One column order that keeps every row's own key order, as the Java codec does: a topological sort of
    // "a comes before b" taken from each row, ties broken by first appearance. Null when rows disagree.
    internal static List<string>? ColumnOrder(List<JDogoObject> maps)
    {
        var firstSeen = new Dictionary<string, int>(StringComparer.Ordinal);
        var succ = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var indeg = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new List<string>();
        foreach (var m in maps)
        {
            string? prev = null;
            foreach (var k in m.KeyList)
            {
                if (!firstSeen.ContainsKey(k))
                {
                    firstSeen[k] = firstSeen.Count;
                    indeg[k] = 0;
                    seen.Add(k);
                }
                if (prev != null)
                {
                    if (!succ.TryGetValue(prev, out var next))
                    {
                        next = new HashSet<string>(StringComparer.Ordinal);
                        succ[prev] = next;
                    }
                    if (next.Add(k))
                    {
                        indeg[k]++;
                    }
                }
                prev = k;
            }
        }
        var ready = new List<string>();
        foreach (var k in seen)
        {
            if (indeg[k] == 0)
            {
                ready.Add(k);
            }
        }
        var order = new List<string>(seen.Count);
        while (ready.Count > 0)
        {
            var best = 0;
            for (var i = 1; i < ready.Count; i++)
            {
                if (firstSeen[ready[i]] < firstSeen[ready[best]])
                {
                    best = i;
                }
            }
            var k = ready[best];
            ready.RemoveAt(best);
            order.Add(k);
            if (succ.TryGetValue(k, out var next))
            {
                foreach (var nx in seen) // in first-seen order, as the other SDKs do
                {
                    if (next.Contains(nx) && --indeg[nx] == 0)
                    {
                        ready.Add(nx);
                    }
                }
            }
        }
        return order.Count == seen.Count ? order : null;
    }

    private List<Field>? BuildFields(List<JDogoObject> maps)
    {
        var keys = ColumnOrder(maps);
        if (keys == null || keys.Count == 0)
        {
            return null;
        }
        var fields = new List<Field>(keys.Count);
        foreach (var k in keys)
        {
            var f = new Field(k);
            var present = new List<object?>();
            var nonNull = new List<object?>();
            bool hasAbsent = false, hasNull = false;
            foreach (var m in maps)
            {
                if (!m.TryGetValue(k, out var v))
                {
                    hasAbsent = true;
                }
                else if (v == null)
                {
                    hasNull = true;
                    present.Add(v);
                }
                else
                {
                    present.Add(v);
                    nonNull.Add(v);
                }
            }
            var handled = false;
            if (_nest && nonNull.Count > 0)
            {
                handled = BuildNested(f, nonNull, hasAbsent || hasNull);
            }
            if (!handled && !hasAbsent && maps.Count >= 2)
            {
                OptimizeLeaf(f, present);
            }
            fields.Add(f);
        }
        CollapseGuard(fields, keys, maps, true);
        return fields;
    }

    // Makes f a nested object or list-of-objects column when every non-null value allows it.
    private bool BuildNested(Field f, List<object?> nonNull, bool absentOrNull)
    {
        var objs = AllObjects(nonNull);
        if (objs != null)
        {
            var sub = BuildFields(objs);
            if (sub != null && CellCount(sub) > 0)
            {
                f.Kind = Kind.Obj;
                f.Sub = sub;
                f.Wrapped = absentOrNull;
                _sawNested = true;
                return true;
            }
            return false;
        }
        var items = new List<JDogoObject>();
        var nullItem = false;
        foreach (var v in nonNull)
        {
            if (v is not List<object?> list)
            {
                return false;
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
                        return false;
                }
            }
        }
        if (items.Count == 0)
        {
            return false;
        }
        var subs = BuildFields(items);
        if (subs == null || CellCount(subs) == 0)
        {
            return false;
        }
        // Items with one cell or less are wrapped as (..), or an empty object would vanish.
        f.Kind = Kind.Arr;
        f.Sub = subs;
        f.Wrapped = nullItem || CellCount(subs) <= 1;
        _sawNested = true;
        return true;
    }

    internal static List<JDogoObject>? AllObjects(List<object?> vals)
    {
        var output = new List<JDogoObject>(vals.Count);
        foreach (var v in vals)
        {
            if (v is not JDogoObject o)
            {
                return null;
            }
            output.Add(o);
        }
        return output;
    }

    // ------------------------------------------------------------------ column forms (the Java codec's optimizeLeaf)

    private static int DigitCost(long x) => (Numbers.Int(x).Length + 2) / 3;

    private static int StringCost(string s)
    {
        if (s.Length == 0)
        {
            return 1;
        }
        var cost = Text.TokenEstimate(s);
        if (Text.NeedsQuoteRaw(s, false, false))
        {
            cost += 2;
        }
        return cost;
    }

    private static bool CanonicalInt(string s)
    {
        if (s.Length == 0 || s.Length > 17 || (s.Length > 1 && s[0] == '0'))
        {
            return false;
        }
        foreach (var c in s)
        {
            if (!Text.IsAsciiDigit(c))
            {
                return false;
            }
        }
        return true;
    }

    // The running differences of long values, or null if one overflows.
    private static long[]? IntegerDiffs(long[] vals)
    {
        var diffs = new long[vals.Length];
        long prev = 0;
        for (var i = 0; i < vals.Length; i++)
        {
            var x = vals[i];
            var d = unchecked(x - prev);
            if ((x >= 0) != (prev >= 0) && (d >= 0) != (x >= 0))
            {
                return null; // overflow
            }
            diffs[i] = d;
            prev = x;
        }
        return diffs;
    }

    // Chooses a column form exactly as the Java codec does; vals holds every row's value.
    private void OptimizeLeaf(Field f, List<object?> vals)
    {
        var first = vals[0];
        var allSame = true;
        for (var i = 1; i < vals.Count; i++)
        {
            if (!DeepSame(vals[i], first))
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
        if (_timeDeltas && TimeColumns.IsTimeColumn(vals, out var unit))
        {
            f.Kind = Kind.Time;
            f.TimeUnit = unit;
            f.Delta = true;
            return;
        }
        var n = vals.Count;
        if (IntegerValues(vals, out var ints))
        {
            if (n < 4 || ints == null)
            {
                return;
            }
            var diffs = IntegerDiffs(ints);
            if (diffs == null)
            {
                return;
            }
            int plain = 0, dc = 0;
            for (var i = 0; i < ints.Length; i++)
            {
                plain += DigitCost(ints[i]);
                dc += DigitCost(diffs[i]);
            }
            if (dc <= plain * 0.85)
            {
                f.Kind = Kind.Delta;
                f.Delta = true;
            }
            return;
        }
        var strs = StringValues(vals);
        if (strs != null)
        {
            OptimizeStrings(f, strs);
        }
    }

    // True when every value is an integer; ints is null when one is beyond 64 bits.
    private static bool IntegerValues(List<object?> vals, out long[]? ints)
    {
        ints = new long[vals.Count];
        for (var i = 0; i < vals.Count; i++)
        {
            switch (vals[i])
            {
                case long x:
                    if (ints != null)
                    {
                        ints[i] = x;
                    }
                    break;
                case BigInteger:
                    ints = null;
                    break;
                default:
                    ints = null;
                    return false;
            }
        }
        return true;
    }

    internal static List<string>? StringValues(List<object?> vals)
    {
        var output = new List<string>(vals.Count);
        foreach (var v in vals)
        {
            if (v is not string s)
            {
                return null;
            }
            output.Add(s);
        }
        return output;
    }

    private static void OptimizeStrings(Field f, List<string> strs)
    {
        var n = strs.Count;
        var distinct = new List<string>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in strs)
        {
            if (!index.ContainsKey(s))
            {
                index[s] = distinct.Count;
                distinct.Add(s);
            }
        }
        var pfx = Text.SnapPrefix(strs);
        var sfx = Text.SnapSuffix(strs, pfx.Length);
        var canDict = n >= 4 && distinct.Count <= 99 && distinct.Count * 2 <= n;
        var canAffix = n >= 3 && (pfx.Length >= 2 || sfx.Length >= 2);
        if (!canDict && !canAffix)
        {
            return;
        }
        var plain = 0;
        foreach (var s in strs)
        {
            plain += StringCost(s);
        }
        var bestCost = plain * 0.95;
        var best = "";
        if (canDict)
        {
            var dc = n;
            foreach (var k in distinct)
            {
                dc += StringCost(k) + 1;
            }
            if (dc < bestCost)
            {
                bestCost = dc;
                best = "dict";
            }
        }
        var prefixDelta = false;
        if (canAffix)
        {
            var inner = new string[n];
            var pc = 0;
            if (pfx.Length > 0)
            {
                pc += Text.TokenEstimate(Text.WriteAffix(pfx)) + 1;
            }
            if (sfx.Length > 0)
            {
                pc += Text.TokenEstimate(Text.WriteAffix(sfx)) + 1;
            }
            var allInts = pfx.Length > 0 && sfx.Length == 0;
            for (var i = 0; i < n; i++)
            {
                var s = strs[i];
                inner[i] = s[pfx.Length..(s.Length - sfx.Length)];
                pc += StringCost(inner[i]);
                allInts = allInts && CanonicalInt(inner[i]);
            }
            var pd = double.PositiveInfinity;
            if (allInts)
            {
                var cost = Text.TokenEstimate(Text.WriteAffix(pfx)) + 2;
                long prev = 0;
                foreach (var x in inner)
                {
                    var cur = long.Parse(x, NumberStyles.None, CultureInfo.InvariantCulture);
                    cost += DigitCost(cur - prev);
                    prev = cur;
                }
                pd = cost;
            }
            if (pd < pc && pd < bestCost)
            {
                best = "affix";
                prefixDelta = true;
            }
            else if (pc < bestCost)
            {
                best = "affix";
            }
        }
        switch (best)
        {
            case "dict":
                f.Kind = Kind.Dict;
                f.Dict = distinct;
                f.DictIndex = index;
                break;
            case "affix":
                f.Kind = Kind.Affix;
                f.Prefix = pfx;
                f.Suffix = sfx;
                f.Delta = prefixDelta;
                break;
        }
    }

    // ------------------------------------------------------------------ collapse guard

    private const double CollapseThreshold = 0.5;
    private const int CollapseSampleRows = 256;

    // A value's text as Java's String.valueOf writes it; null for null, absent, lists and objects.
    private static string? ScalarText(object? v) => v switch
    {
        string s => s,
        bool b => b ? "true" : "false",
        long l => Numbers.Int(l),
        BigInteger big => big.ToString(CultureInfo.InvariantCulture),
        double d => Numbers.JavaDouble(d),
        _ => null,
    };

    // Java applyCollapseGuard, spec 2.3 rule 2.2: a hoisted prefix or suffix must not leave a column printing
    // the same cells as another column in half the rows or more (user_77 -> 77 next to id 77); models misread
    // such columns. It tries prefix and suffix, then suffix only, then prefix only, and otherwise writes the
    // values plainly. The compact encoder skips difference columns.
    internal static void CollapseGuard(List<Field> fields, List<string> keys, List<JDogoObject> maps, bool compact)
    {
        var nRows = Math.Min(maps.Count, CollapseSampleRows);
        if (nRows < 2 || fields.Count < 2)
        {
            return;
        }
        var raw = new string?[keys.Count][];
        for (var i = 0; i < keys.Count; i++)
        {
            raw[i] = new string?[nRows];
            for (var r = 0; r < nRows; r++)
            {
                raw[i][r] = ScalarText(maps[r].Get(keys[i]));
            }
        }
        var limit = (int)Math.Ceiling(nRows * CollapseThreshold);

        bool Compared(Field g) =>
            !(compact && g.Kind == Kind.Affix && g.Delta) && (g.Kind == Kind.Any || g.Kind == Kind.Affix);

        bool Collides(int k, string pfx, string sfx)
        {
            for (var j = 0; j < fields.Count; j++)
            {
                var g = fields[j];
                if (j == k || !Compared(g))
                {
                    continue;
                }
                var hits = 0;
                for (var r = 0; r < nRows; r++)
                {
                    var mineText = raw[k][r];
                    if (mineText == null || !Text.StripAffix(mineText, pfx, sfx, out var mine))
                    {
                        continue;
                    }
                    var theirs = raw[j][r];
                    if (theirs != null && g.Kind == Kind.Affix)
                    {
                        theirs = Text.StripAffix(theirs, g.Prefix, g.Suffix, out var t) ? t : null;
                    }
                    if (theirs != null && string.Equals(mine, theirs, StringComparison.Ordinal) && ++hits >= limit)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        for (var k = 0; k < fields.Count; k++)
        {
            var f = fields[k];
            if (f.Kind != Kind.Affix || (compact && f.Delta))
            {
                continue;
            }
            var candidates = new List<(string, string)> { (f.Prefix, f.Suffix) };
            if (f.Prefix.Length > 0 && f.Suffix.Length > 0)
            {
                candidates.Add(("", f.Suffix));
                candidates.Add((f.Prefix, ""));
            }
            var chosen = false;
            foreach (var (p, s) in candidates)
            {
                if (!Collides(k, p, s))
                {
                    f.Prefix = p;
                    f.Suffix = s;
                    chosen = true;
                    break;
                }
            }
            if (!chosen)
            {
                f.Kind = Kind.Any;
                f.Prefix = "";
                f.Suffix = "";
            }
        }
    }

    // ------------------------------------------------------------------ table writer

    private static void WriteHeaderSpecs(StringBuilder b, List<Field> fields)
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
                case Kind.Const:
                    b.Append('=');
                    AppendInline(b, f.ConstVal, false, false);
                    break;
                case Kind.Obj:
                    if (f.Wrapped)
                    {
                        b.Append('?');
                    }
                    b.Append('{');
                    WriteHeaderSpecs(b, f.Sub!);
                    b.Append('}');
                    break;
                case Kind.Arr:
                    b.Append("[]");
                    if (f.Wrapped)
                    {
                        b.Append('?');
                    }
                    b.Append('{');
                    WriteHeaderSpecs(b, f.Sub!);
                    b.Append('}');
                    break;
                case Kind.Dict:
                    b.Append('@');
                    for (var j = 0; j < f.Dict!.Count; j++)
                    {
                        if (j > 0)
                        {
                            b.Append(';');
                        }
                        b.Append(Text.WriteRawString(f.Dict[j], false));
                    }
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
                    if (f.Delta)
                    {
                        b.Append('+');
                    }
                    break;
                case Kind.Delta:
                    b.Append('+');
                    break;
                case Kind.Time:
                    b.Append(f.TimeUnit == TimeColumns.UnitMillis ? "+t3" : "+t");
                    break;
            }
        }
    }

    // Writes one row's cells; started says whether a cell has been written on this line.
    private static void WriteFields(StringBuilder b, List<Field> fields, JDogoObject? m, ref bool started, bool inWrap)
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
                WriteFields(b, f.Sub!, v as JDogoObject, ref started, inWrap);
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
                    {
                        if (v == null)
                        {
                            b.Append('~');
                            continue;
                        }
                        b.Append('(');
                        var s = false;
                        WriteFields(b, f.Sub!, (JDogoObject)v, ref s, true);
                        b.Append(')');
                        break;
                    }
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
                            var s = false;
                            if (!f.Wrapped)
                            {
                                WriteFields(b, f.Sub!, obj, ref s, inWrap);
                            }
                            else if (obj == null)
                            {
                                b.Append('~');
                            }
                            else
                            {
                                b.Append('(');
                                WriteFields(b, f.Sub!, obj, ref s, true);
                                b.Append(')');
                            }
                        }
                        b.Append(']');
                        break;
                    }
                default:
                    if (!inWrap && f.Kind == Kind.Any && f.PrevVal != null && SameValue(v, f.PrevVal) && DittoIsShorter(v))
                    {
                        b.Append('^');
                    }
                    else
                    {
                        b.Append(WriteLeaf(f, v, inWrap));
                        f.PrevVal = v;
                    }
                    break;
            }
        }
    }

    // Whether the ditto mark '^' is worth writing for a repeated value. Never for booleans (tokenizers merge
    // ",true" into one token while ",^," splits). Integers, and whole floats written as integers, from two
    // digits (spec 2.3 rule 2.5); other numbers always.
    private static bool DittoIsShorter(object? v) => v switch
    {
        string s => s.Length > 1 || Text.NeedsQuoteValue(s, false, false),
        long x => x <= -10 || x >= 10,
        BigInteger => true,
        double x => double.IsFinite(x) && (!Numbers.WholeUnder1e15(x) || x <= -10 || x >= 10),
        _ => false,
    };

    private static string WriteLeaf(Field f, object? v, bool inWrap)
    {
        switch (f.Kind)
        {
            case Kind.Dict:
                return Numbers.Int(f.DictIndex![(string)v!]);
            case Kind.Affix:
                {
                    var s = (string)v!;
                    var mid = s[f.Prefix.Length..(s.Length - f.Suffix.Length)];
                    if (f.Delta)
                    {
                        var cur = long.Parse(mid, NumberStyles.None, CultureInfo.InvariantCulture);
                        return Numbers.Int(f.NextDiff(cur));
                    }
                    if (mid.StartsWith('~') || mid.StartsWith('^'))
                    {
                        return Text.Quote(mid); // readers take a leading '~' as null and a lone '^' as a ditto
                    }
                    return Text.WriteRawString(mid, inWrap);
                }
            case Kind.Delta:
                return Numbers.Int(f.NextDiff((long)v!));
            case Kind.Time:
                TimeColumns.TryParse((string)v!, out _, out var t); // checked when the column form was chosen
                return Numbers.Int(f.NextDiff(t));
        }
        return WriteInline(v, inWrap, false);
    }

    internal static void ResetFields(List<Field>? fields)
    {
        if (fields == null)
        {
            return;
        }
        foreach (var f in fields)
        {
            f.Reset();
            ResetFields(f.Sub);
        }
    }

    private static string? EncodeTable(string lead, List<Field> fields, List<JDogoObject> maps, List<string>? keys)
    {
        ResetFields(fields);
        var b = new StringBuilder();
        b.Append(lead);
        WriteHeaderSpecs(b, fields);
        for (var i = 0; i < maps.Count; i++)
        {
            b.Append('\n');
            var mark = b.Length;
            var started = false;
            if (keys != null)
            {
                b.Append(Text.WriteRawString(keys[i], false));
                started = true;
            }
            WriteFields(b, fields, maps[i], ref started, false);
            if (b.Length == mark)
            {
                return null; // a blank row would be ambiguous, as in Java
            }
        }
        return b.ToString();
    }

    private static string? EncodeMatrix(List<List<object?>> rows)
    {
        // Every row non-empty and scalar only, or the matrix form would lose data.
        foreach (var row in rows)
        {
            if (row.Count == 0)
            {
                return null;
            }
            foreach (var x in row)
            {
                if (x is List<object?> or JDogoObject)
                {
                    return null;
                }
            }
        }
        var b = new StringBuilder("@[]");
        foreach (var row in rows)
        {
            b.Append('\n');
            for (var i = 0; i < row.Count; i++)
            {
                if (i > 0)
                {
                    b.Append(',');
                }
                AppendInline(b, row[i], false, false);
            }
        }
        return b.ToString();
    }

    private string? EncodeWith(object? v)
    {
        switch (v)
        {
            case List<object?> x:
                {
                    if (x.Count == 0)
                    {
                        return null;
                    }
                    var maps = AllObjects(x);
                    if (maps != null)
                    {
                        var fields = BuildFields(maps);
                        if (fields == null || CellCount(fields) == 0)
                        {
                            return null;
                        }
                        return EncodeTable("@", fields, maps, null);
                    }
                    if (x.Count >= 2)
                    {
                        var rows = new List<List<object?>>(x.Count);
                        foreach (var e in x)
                        {
                            if (e is not List<object?> row)
                            {
                                return null;
                            }
                            rows.Add(row);
                        }
                        return EncodeMatrix(rows);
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
                        var maps = AllObjects(ObjectValues(x));
                        if (maps != null)
                        {
                            var fields = BuildFields(maps);
                            if (fields != null && CellCount(fields) > 0)
                            {
                                return EncodeTable("@{}", fields, maps, x.KeyList);
                            }
                        }
                    }
                    var one = new List<JDogoObject> { x };
                    var oneFields = BuildFields(one);
                    if (oneFields == null || CellCount(oneFields) == 0)
                    {
                        return null;
                    }
                    return EncodeTable("@=", oneFields, one, null);
                }
        }
        return null;
    }

    internal static List<object?> ObjectValues(JDogoObject o)
    {
        var output = new List<object?>(o.Count);
        foreach (var k in o.KeyList)
        {
            output.Add(o.Raw(k));
        }
        return output;
    }

    // The shortest of the nested table, the flat table and the inline value, as every SDK picks it (lengths in
    // UTF-16 units).
    internal static string EncodeCompact(object? v, bool timeDeltas)
    {
        var nested = new Encoder(true, timeDeltas);
        var best = nested.EncodeWith(v);
        if (best != null && nested._sawNested)
        {
            var flat = new Encoder(false, timeDeltas).EncodeWith(v);
            if (flat != null && flat.Length < best.Length)
            {
                best = flat;
            }
        }
        if (best == null || best.Length < 256)
        {
            var inline = WriteInline(v, false, true);
            if (best == null || inline.Length <= best.Length)
            {
                best = inline;
            }
        }
        return best;
    }
}
