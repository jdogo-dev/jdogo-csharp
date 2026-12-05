using System.Globalization;
using System.Text;

namespace JDogo;

// The document reader. It throws JDogoSyntaxException or JDogoLimitException and nothing else, whatever the
// input.
internal sealed class Decoder
{
    // A cell or value that is not there (as opposed to null).
    private static readonly object Absent = new();

    private readonly string _s;
    private int _p;
    private int _depth;
    private readonly int _maxDepth;
    private readonly int _maxCollection;
    private readonly long _maxExpansion;
    private long _expansion;

    private Decoder(string s, int maxDepth, int maxCollection, long maxExpansion)
    {
        _s = s;
        _maxDepth = maxDepth;
        _maxCollection = maxCollection;
        _maxExpansion = maxExpansion;
    }

    // Counts a copied value (spec 2.3.2 rule 8.1) and fails past the expansion limit (rule 8.2).
    private void Copy(int size)
    {
        _expansion += size;
        if (_expansion > _maxExpansion)
        {
            throw new JDogoLimitException($"Maximum expansion exceeded: more than {_maxExpansion} characters copied by constants, dictionaries, prefixes, suffixes and '^' cells");
        }
    }

    // The length of s[start..end) without the spaces and tabs at its end (rule 8.1: text as written).
    private static int WrittenSize(string s, int start, int end)
    {
        while (end > start && s[end - 1] is ' ' or '\t')
        {
            end--;
        }
        return end - start;
    }

    private bool Eof => _p >= _s.Length;

    private char Peek => _s[_p];

    private bool At(char ch) => _p < _s.Length && _s[_p] == ch;

    private JDogoSyntaxException Fail(string msg) => new(_p, msg);

    private void Expect(char ch)
    {
        if (ch == '\n' && At('\r') && _p + 1 < _s.Length && _s[_p + 1] == '\n')
        {
            _p++; // Windows line endings, as Java accepts them
        }
        if (!At(ch))
        {
            throw Fail($"expected '{ch}'");
        }
        _p++;
    }

    private void Enter()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (++_depth > _maxDepth)
        {
            throw new JDogoLimitException($"Maximum deserialization depth exceeded: {_depth} > {_maxDepth}");
        }
    }

    private void Leave() => _depth--;

    private void CheckSize(int n)
    {
        if (n >= _maxCollection)
        {
            throw new JDogoLimitException("Maximum collection size exceeded");
        }
    }

    private static bool IsWs(char ch) => ch is ' ' or '\t' or '\n' or '\r';

    // Skips spaces and tabs, and line breaks too when newlines (inside brackets), as JSON does.
    private void SkipWs(bool newlines)
    {
        while (_p < _s.Length)
        {
            var ch = _s[_p];
            if (ch is ' ' or '\t' || (newlines && ch is '\n' or '\r'))
            {
                _p++;
            }
            else
            {
                return;
            }
        }
    }

    private static string TrimSpaceTab(string s) => s.TrimEnd(' ', '\t');

    private string Slice(int from, int to) => _s[from..to];

    // ------------------------------------------------------------------ tokens

    private string ParseQuoted()
    {
        Expect('"');
        var b = new StringBuilder();
        while (_p < _s.Length)
        {
            var ch = _s[_p++];
            switch (ch)
            {
                case '"':
                    return b.ToString();
                case '\\':
                    if (Eof)
                    {
                        throw Fail("unterminated string escape");
                    }
                    var esc = _s[_p++];
                    switch (esc)
                    {
                        case '"' or '\\' or '/':
                            b.Append(esc);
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
                            // UTF-16 like Java and TypeScript: a pair joins by itself, a lone surrogate is kept.
                            if (_p + 4 > _s.Length || !Values.IsHex4(_s, _p))
                            {
                                throw Fail("invalid unicode escape");
                            }
                            b.Append((char)int.Parse(_s.AsSpan(_p, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                            _p += 4;
                            break;
                        default:
                            throw Fail($"invalid escape \\{esc}"); // only JSON escapes, as Java and Python
                    }
                    break;
                default:
                    b.Append(ch); // raw control characters are allowed, as in Java
                    break;
            }
        }
        throw Fail("unterminated quoted string");
    }

    // Reads up to a structural character (a dictionary index or difference cell).
    private string ParseToken(bool inWrap)
    {
        var start = _p;
        while (_p < _s.Length)
        {
            switch (_s[_p])
            {
                case ',' or '\n' or '\r' or '[' or ']' or '{' or '}' or ':' or ';':
                    return TrimSpaceTab(Slice(start, _p));
                case '(' or ')' when inWrap:
                    return TrimSpaceTab(Slice(start, _p));
            }
            _p++;
        }
        return TrimSpaceTab(_s[start..]);
    }

    // A bare value: it runs to the next ',', ']', '}', ';' or line end (and ')' inside a wrap), as in Java;
    // ':' and brackets inside it are text (timestamps, URLs).
    private string ParseValueToken(bool inWrap)
    {
        var start = _p;
        while (_p < _s.Length && !EndsValue(_s[_p], inWrap))
        {
            _p++;
        }
        return TrimSpaceTab(Slice(start, _p));
    }

    private static bool EndsValue(char ch, bool inWrap) => ch switch
    {
        ',' or '\n' or '\r' or ']' or '}' or ';' => true,
        ')' => inWrap,
        _ => false,
    };

    // ------------------------------------------------------------------ inline values

    // One value with the whitespace around it skipped (line breaks too when newlines).
    private object? ParseValue(bool inWrap, bool newlines)
    {
        SkipWs(newlines);
        var v = ParseValueRaw(inWrap);
        if (v != Absent)
        {
            SkipWs(newlines);
        }
        return v;
    }

    private object? ParseValueRaw(bool inWrap)
    {
        if (Eof || EndsValue(Peek, inWrap))
        {
            return Absent;
        }
        return Peek switch
        {
            '"' => ParseQuoted(),
            '[' => ParseList(inWrap),
            '{' => ParseObject(inWrap),
            _ => Scalar(ParseValueToken(inWrap)),
        };
    }

    private List<object?> ParseList(bool inWrap)
    {
        Enter();
        _p++;
        var list = new List<object?>();
        SkipWs(true);
        while (!Eof && Peek != ']')
        {
            CheckSize(list.Count);
            var v = ParseValueRaw(inWrap);
            if (v == Absent)
            {
                throw Fail("empty array element"); // as Java: never invent a null
            }
            list.Add(v);
            SkipWs(true);
            if (At(';') || At(','))
            {
                _p++;
                SkipWs(true);
                if (At(']'))
                {
                    throw Fail("empty array element"); // a trailing comma, as Java rejects it
                }
                continue;
            }
            break;
        }
        Expect(']');
        Leave();
        return list;
    }

    private JDogoObject ParseObject(bool inWrap)
    {
        Enter();
        _p++;
        var obj = new JDogoObject();
        SkipWs(true);
        while (!Eof && Peek != '}')
        {
            string key;
            if (Peek == '"')
            {
                key = ParseQuoted();
                SkipWs(true);
            }
            else
            {
                var start = _p; // as Java: an unquoted key runs to the ':'
                while (!Eof && Peek != ':')
                {
                    _p++;
                }
                key = Slice(start, _p).TrimEnd(' ', '\t', '\r', '\n');
            }
            Expect(':');
            SkipWs(true);
            var v = ParseValueRaw(inWrap);
            if (v == Absent)
            {
                throw Fail("empty object value"); // as Java: never invent a null
            }
            obj.Set(key, v);
            SkipWs(true);
            if (At(','))
            {
                _p++;
                SkipWs(true);
                if (At('}'))
                {
                    throw Fail("trailing comma in object");
                }
                continue;
            }
            break;
        }
        Expect('}');
        Leave();
        return obj;
    }

    // A bare token: '~' and 'null' are null, 'true' and 'false' booleans, a number (spec 2.1 rule 5) a long,
    // BigInteger or double, and anything else text.
    private object? Scalar(string tok)
    {
        switch (tok)
        {
            case "~" or "null":
                return null;
            case "true":
                return true;
            case "false":
                return false;
        }
        return Text.LooksNumeric(tok) ? Number(tok) : tok;
    }

    private object Number(string tok)
    {
        if (Values.IsIntegerToken(tok))
        {
            return Values.IntegerValue(tok);
        }
        if (!double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
        {
            throw Fail($"invalid number: {Values.Clip(tok, 40)}");
        }
        if (double.IsInfinity(f)) // too large for a double: an error, not Infinity (spec 2.1 rule 5.5)
        {
            throw Fail($"number out of range: {Values.Clip(tok, 40)}");
        }
        return f;
    }

    // ------------------------------------------------------------------ the header

    private List<Field> ParseSpecs()
    {
        Enter();
        var fields = new List<Field>();
        while (true)
        {
            fields.Add(ParseSpec());
            if (!At(','))
            {
                break;
            }
            _p++;
        }
        Leave();
        return fields;
    }

    private Field ParseSpec()
    {
        SkipWs(false);
        string name;
        if (At('"'))
        {
            name = ParseQuoted();
            SkipWs(false);
        }
        else
        {
            var start = _p;
            while (!Eof && Peek is not ('{' or '[' or '?' or '=' or '@' or '+' or '^' or '$' or ',' or '}' or '\n' or '\r'))
            {
                _p++;
            }
            name = TrimSpaceTab(Slice(start, _p));
            if (name.Length == 0)
            {
                throw Fail("expected a field name"); // an empty name is written as ""
            }
        }
        var f = new Field(name);
        if (Eof)
        {
            return f;
        }
        switch (Peek)
        {
            case '{':
                _p++;
                f.Kind = Kind.Obj;
                f.Sub = ParseSpecs();
                Expect('}');
                break;
            case '?':
                _p++;
                Expect('{');
                f.Kind = Kind.Obj;
                f.Wrapped = true;
                f.Sub = ParseSpecs();
                Expect('}');
                break;
            case '[':
                _p++;
                Expect(']');
                if (At('?'))
                {
                    _p++;
                    f.Wrapped = true;
                }
                Expect('{');
                f.Kind = Kind.Arr;
                f.Sub = ParseSpecs();
                Expect('}');
                break;
            case '=':
                {
                    _p++;
                    SkipWs(false);
                    var start = _p;
                    var v = ParseValueRaw(false);
                    if (v == Absent)
                    {
                        throw Fail("empty constant");
                    }
                    f.ConstSize = WrittenSize(_s, start, _p);
                    SkipWs(false);
                    f.Kind = Kind.Const;
                    f.ConstVal = v;
                    break;
                }
            case '@':
                _p++;
                f.Kind = Kind.Dict;
                f.Dict = new List<string>();
                f.DictSizes = new List<int>();
                while (true)
                {
                    // Read like Java's readRaw: up to , ] } ; or the line end; ':' and brackets are text.
                    var start = _p;
                    f.Dict.Add(At('"') ? ParseQuoted() : ParseValueToken(false));
                    f.DictSizes.Add(WrittenSize(_s, start, _p));
                    if (!At(';'))
                    {
                        break;
                    }
                    _p++;
                }
                break;
            case '^' or '$' or '+':
                ParseModifiers(f);
                break;
        }
        return f;
    }

    // ^prefix, $suffix and + (differences) in any order, or '+t' / '+t3' alone.
    private void ParseModifiers(Field f)
    {
        while (!Eof && Peek is '^' or '$' or '+')
        {
            var mod = Peek;
            _p++;
            if (mod == '+')
            {
                if (At('t'))
                {
                    if (f.Kind == Kind.Affix)
                    {
                        throw Fail("'+t' cannot follow a prefix or suffix");
                    }
                    _p++;
                    f.TimeUnit = TimeColumns.UnitSeconds;
                    if (At('3'))
                    {
                        _p++;
                        f.TimeUnit = TimeColumns.UnitMillis;
                    }
                    f.Kind = Kind.Time;
                    f.Delta = true;
                    if (!Eof && Peek is '^' or '$' or '+')
                    {
                        throw Fail("'+t' takes no other modifier");
                    }
                    return;
                }
                if (f.Kind != Kind.Affix)
                {
                    f.Kind = Kind.Delta;
                }
                f.Delta = true;
                continue;
            }
            f.Kind = Kind.Affix;
            string val;
            if (At('"'))
            {
                var qStart = _p;
                val = ParseQuoted();
                f.AffixSize += _p - qStart;
            }
            else
            {
                var start = _p;
                while (!Eof && Peek is not ('+' or ',' or '}' or '\n' or '\r' or ';') && Peek != (mod == '^' ? '$' : '^'))
                {
                    _p++;
                }
                val = TrimSpaceTab(Slice(start, _p));
                f.AffixSize += val.Length;
            }
            if (mod == '^')
            {
                f.Prefix = val;
            }
            else
            {
                f.Suffix = val;
            }
        }
    }

    // ------------------------------------------------------------------ rows

    private bool AtCellEnd => Eof || Peek is ',' or '\n' or '\r';

    // Reads one row's cells into target; started says whether a cell came before on this line.
    private void ParseFields(List<Field> fields, JDogoObject target, ref bool started, bool inWrap)
    {
        foreach (var f in fields)
        {
            if (f.Kind == Kind.Const)
            {
                Copy(f.ConstSize);
                target.Set(f.Name, CopyValue(f.ConstVal)); // each row gets its own copy of a list or object
                continue;
            }
            if (f.Kind == Kind.Obj && !f.Wrapped)
            {
                // An unwrapped object writes no separator of its own: its fields are cells of this row.
                var sub = new JDogoObject();
                ParseFields(f.Sub!, sub, ref started, inWrap);
                target.Set(f.Name, sub);
                continue;
            }
            if (started)
            {
                SkipWs(false);
                Expect(','); // every cell after the first needs its ',', so a cut-off row is an error
            }
            started = true;
            SkipWs(false);
            switch (f.Kind)
            {
                case Kind.Obj:
                    if (AtCellEnd)
                    {
                    }
                    else if (Peek == '~')
                    {
                        _p++;
                        target.Set(f.Name, null);
                    }
                    else if (Peek == '(')
                    {
                        _p++;
                        var sub = new JDogoObject();
                        var s = false;
                        ParseFields(f.Sub!, sub, ref s, true);
                        Expect(')');
                        target.Set(f.Name, sub);
                    }
                    break;
                case Kind.Arr:
                    if (AtCellEnd)
                    {
                    }
                    else if (Peek == '~')
                    {
                        _p++;
                        target.Set(f.Name, null);
                    }
                    else if (Peek == '[')
                    {
                        _p++;
                        target.Set(f.Name, ParseItems(f, inWrap));
                    }
                    break;
                default:
                    // An empty cell (field absent) ends at ',' or the line, or at ';' / ']' inside a list item and
                    // ')' inside a wrap.
                    if (AtCellEnd || Peek is ';' or ']' || (inWrap && Peek == ')'))
                    {
                        continue;
                    }
                    var v = ParseLeaf(f, inWrap);
                    if (v != Absent)
                    {
                        target.Set(f.Name, v);
                    }
                    break;
            }
        }
        SkipWs(false);
    }

    // A list-of-objects cell after its '[': '[]' is empty; otherwise one item per ';'. A wrapped item is '(...)'
    // or '~'; an unwrapped item may be empty.
    private List<object?> ParseItems(Field f, bool inWrap)
    {
        var list = new List<object?>();
        if (At(']'))
        {
            _p++;
            return list;
        }
        while (true)
        {
            CheckSize(list.Count);
            var s = false;
            if (f.Wrapped && At('~'))
            {
                _p++;
                list.Add(null);
            }
            else if (f.Wrapped)
            {
                Expect('(');
                var sub = new JDogoObject();
                ParseFields(f.Sub!, sub, ref s, true);
                Expect(')');
                list.Add(sub);
            }
            else
            {
                var sub = new JDogoObject();
                ParseFields(f.Sub!, sub, ref s, inWrap);
                list.Add(sub);
            }
            if (At(';'))
            {
                _p++;
                continue;
            }
            Expect(']');
            return list;
        }
    }

    private object? ParseLeaf(Field f, bool inWrap)
    {
        switch (f.Kind)
        {
            case Kind.Dict:
                {
                    var tok = ParseToken(inWrap);
                    if (!IsAllDigits(tok) || !int.TryParse(tok, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) || idx >= f.Dict!.Count)
                    {
                        throw Fail($"dictionary index out of range: \"{tok}\""); // an error, not a value, as in Java
                    }
                    Copy(f.DictSizes![idx]);
                    return f.Dict[idx];
                }
            case Kind.Affix:
                {
                    if (At('~'))
                    {
                        _p++;
                        return null;
                    }
                    Copy(f.AffixSize);
                    if (f.Delta)
                    {
                        return f.Prefix + Numbers.Int(RunningValue(f, inWrap)) + f.Suffix;
                    }
                    var mid = At('"') ? ParseQuoted() : ParseValueToken(inWrap);
                    return f.Prefix + mid + f.Suffix;
                }
            case Kind.Delta:
                return RunningValue(f, inWrap);
            case Kind.Time:
                {
                    var cur = DeltaSum(f, inWrap);
                    var text = TimeColumns.Format(f.TimeUnit, cur) ?? throw Fail("timestamp out of range");
                    f.Prev = cur;
                    f.HasPrev = true;
                    return text;
                }
        }
        if (!inWrap && Peek == '^')
        {
            var q = _p + 1;
            while (q < _s.Length && _s[q] is ' ' or '\t')
            {
                q++;
            }
            if (q >= _s.Length || _s[q] is ',' or ']' or '}' or ';' or '\n' or '\r')
            {
                _p++;
                Copy(f.PrevSize);
                return CopyValue(f.PrevVal);
            }
        }
        var cellStart = _p;
        var v = ParseValueRaw(inWrap); // ParseFields has skipped the spaces before the cell
        if (v != Absent)
        {
            f.PrevVal = v;
            f.PrevSize = WrittenSize(_s, cellStart, _p);
            SkipWs(false);
        }
        return v;
    }

    // Reads a difference cell and returns the new running value.
    private long RunningValue(Field f, bool inWrap)
    {
        var cur = DeltaSum(f, inWrap);
        f.Prev = cur;
        f.HasPrev = true;
        return cur;
    }

    // Reads a difference ('-'? and ASCII digits, as Java reads it) and adds it to the running value; outside
    // 64 bits is an error.
    private long DeltaSum(Field f, bool inWrap)
    {
        var tok = ParseToken(inWrap);
        var digits = tok.StartsWith('-') ? tok[1..] : tok;
        if (!IsAllDigits(digits))
        {
            throw Fail($"expected integer, got \"{tok}\"");
        }
        if (!long.TryParse(tok, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var diff))
        {
            throw Fail("integer out of range");
        }
        if (!f.HasPrev)
        {
            return diff;
        }
        var cur = unchecked(f.Prev + diff);
        if ((diff > 0 && cur < f.Prev) || (diff < 0 && cur > f.Prev))
        {
            throw Fail("integer out of range");
        }
        return cur;
    }

    private static bool IsAllDigits(string s)
    {
        foreach (var c in s)
        {
            if (!Text.IsAsciiDigit(c))
            {
                return false;
            }
        }
        return s.Length > 0;
    }

    // Copies lists and objects, so rows never share a constant or ditto value.
    private static object? CopyValue(object? v)
    {
        switch (v)
        {
            case List<object?> x:
                {
                    var output = new List<object?>(x.Count);
                    foreach (var e in x)
                    {
                        output.Add(CopyValue(e));
                    }
                    return output;
                }
            case JDogoObject x:
                {
                    var output = new JDogoObject(x.Count);
                    foreach (var k in x.KeyList)
                    {
                        output.Set(k, CopyValue(x.Raw(k)));
                    }
                    return output;
                }
        }
        return v;
    }

    // ------------------------------------------------------------------ record lines ('@:')

    private object? ReadHybridScalar(bool denseCell)
    {
        if (Eof)
        {
            throw Fail("missing value");
        }
        var ch = Peek;
        if (ch == '"')
        {
            return ParseQuoted();
        }
        if (!denseCell && ch is '{' or '[')
        {
            // Ends at the bracket: the space after it separates the next field (spec 2.3 rule 7.1).
            return ParseValueRaw(false);
        }
        var start = _p;
        while (!Eof)
        {
            var x = Peek;
            if (x is ' ' or '\n' || (denseCell && x == ','))
            {
                break;
            }
            _p++;
        }
        var tok = Slice(start, _p);
        switch (tok)
        {
            case "":
                throw Fail("empty value");
            case "~":
                return null;
            case "true":
                return true;
            case "false":
                return false;
        }
        return Readable.NumberToken.IsMatch(tok) ? Number(tok) : tok;
    }

    private List<object?> DecodeHybrid()
    {
        _p = 2;
        var dense = new List<string>();
        while (!Eof && Peek != '\n')
        {
            var start = _p;
            while (!Eof && Peek != ',' && Peek != '\n')
            {
                _p++;
            }
            dense.Add(Slice(start, _p));
            if (At(','))
            {
                _p++;
            }
        }
        var rows = new List<object?>();
        while (!Eof)
        {
            Expect('\n');
            CheckSize(rows.Count);
            var row = new JDogoObject();
            for (var i = 0; i < dense.Count; i++)
            {
                if (i > 0)
                {
                    Expect(',');
                }
                row.Set(dense[i], ReadHybridScalar(true));
            }
            var first = dense.Count == 0;
            while (!Eof && Peek != '\n')
            {
                if (!first)
                {
                    Expect(' ');
                }
                first = false;
                var start = _p;
                while (!Eof && Peek is not ('=' or ' ' or '\n'))
                {
                    _p++;
                }
                var key = Slice(start, _p);
                if (key.Length == 0)
                {
                    throw Fail("empty field name");
                }
                Expect('=');
                row.Set(key, ReadHybridScalar(false));
            }
            rows.Add(row);
        }
        return rows;
    }

    // ------------------------------------------------------------------ documents

    internal static object? DecodeDocument(string text, int maxDepth, int maxCollection, long maxExpansion = JDogoCodec.MaxExpansion)
    {
        if (text.StartsWith('﻿'))
        {
            text = text[1..]; // a byte-order mark is not part of the document
        }
        var s = text.TrimEnd('\r', '\n');
        if (s.Trim(' ', '\t', '\r', '\n').Length == 0)
        {
            return null; // empty or whitespace-only text reads as null
        }
        var c = new Decoder(s, maxDepth, maxCollection, maxExpansion);
        try
        {
            return c.Document();
        }
        catch (InsufficientExecutionStackException)
        {
            throw new JDogoLimitException("Maximum deserialization depth exceeded: the stack is full");
        }
    }

    private object? Document()
    {
        var s = _s;
        if (!StartsWithHeader(s))
        {
            var v = ParseValue(false, true);
            if (v == Absent)
            {
                throw Fail("empty value");
            }
            if (!Eof)
            {
                throw Fail("unexpected trailing data");
            }
            return v;
        }
        _p = 1;
        if (string.CompareOrdinal(s, 1, ":", 0, 1) == 0)
        {
            return DecodeHybrid();
        }
        if (string.CompareOrdinal(s, 1, "[]", 0, 2) == 0)
        {
            return DecodeMatrix();
        }
        if (string.CompareOrdinal(s, 1, "=", 0, 1) == 0)
        {
            _p = 2;
            var fields = ParseSpecs();
            if (Eof)
            {
                throw Fail("a single-object document ('@=') needs its row"); // '{}' is written inline
            }
            Expect('\n');
            var obj = new JDogoObject();
            var started = false;
            ParseFields(fields, obj, ref started, false);
            if (!Eof)
            {
                throw Fail("unexpected trailing data"); // nothing may follow the one row
            }
            return obj;
        }
        if (string.CompareOrdinal(s, 1, "{}", 0, 2) == 0)
        {
            _p = 3;
            var fields = ParseSpecs();
            var output = new JDogoObject();
            while (!Eof)
            {
                Expect('\n');
                CheckSize(output.Count);
                SkipWs(false);
                var key = At('"') ? ParseQuoted() : ParseValueToken(false); // like Java readRaw: ':' is text
                var row = new JDogoObject();
                var started = true;
                ParseFields(fields, row, ref started, false);
                output.Set(key, row);
            }
            return output;
        }
        var specs = ParseSpecs();
        var rows = new List<object?>();
        while (!Eof)
        {
            Expect('\n');
            CheckSize(rows.Count);
            var row = new JDogoObject();
            var started = false;
            ParseFields(specs, row, ref started, false);
            rows.Add(row);
        }
        return rows;
    }

    private List<object?> DecodeMatrix()
    {
        _p = 3;
        var rows = new List<object?>();
        while (!Eof)
        {
            Expect('\n');
            CheckSize(rows.Count);
            var row = new List<object?>();
            while (true)
            {
                var v = ParseValue(false, false);
                if (v == Absent)
                {
                    throw Fail("empty matrix cell");
                }
                row.Add(v);
                if (!At(','))
                {
                    break;
                }
                _p++;
            }
            rows.Add(row);
        }
        return rows;
    }

    // Whether the first character that is not whitespace is '@'.
    private static bool StartsWithHeader(string s)
    {
        foreach (var ch in s)
        {
            if (!IsWs(ch))
            {
                return ch == '@';
            }
        }
        return false;
    }
}
