using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace JDogo;

/// <summary>
/// The result of <see cref="JDogoCompute.Run"/>: a value, or an error. Never throws.
/// </summary>
/// <param name="Ok">Whether the expression evaluated.</param>
/// <param name="Value">
/// The answer: a double for count, avg, min, max and median; for sum a double when a double holds the total
/// exactly, else a <see cref="long"/> or <see cref="BigInteger"/> for a whole total, else its decimal digits as a
/// string (such as <c>"10000000000000000.5"</c>); a string for min or max over text; a group key, or a list of group
/// keys, for group-by; null when there is nothing to aggregate.
/// </param>
/// <param name="Error">Why the expression did not evaluate, when <paramref name="Ok"/> is false.</param>
/// <param name="MatchedRows">How many rows the condition matched.</param>
/// <param name="RowRefs">The ID (or else the index) of up to 1,000 matching rows, when asked for.</param>
/// <param name="RowRefsCapped">Whether more rows matched than <paramref name="RowRefs"/> holds.</param>
public sealed record ComputeResult(bool Ok, object? Value, string? Error, int MatchedRows, IReadOnlyList<object?> RowRefs, bool RowRefsCapped)
{
    internal static ComputeResult Success(object? value, int matched = 0, IReadOnlyList<object?>? refs = null, bool capped = false) =>
        new(true, value, null, matched, refs ?? Array.Empty<object?>(), capped);

    internal static ComputeResult Failure(string error) => new(false, null, error, 0, Array.Empty<object?>(), false);
}

/// <summary>
/// JDogo compute: a model writes a one-line query expression (<c>count where status = "SHIPPED"</c>,
/// <c>sum(total)</c>, <c>top group by team with sum(points)</c>) and this engine evaluates it over the rows,
/// exactly and deterministically. Model text is parsed by a small recursive-descent parser and never executed.
/// <see cref="Verify"/> recounts an answer with a second, independent evaluator.
/// </summary>
/// <remarks>
/// Data is the SDK value model (<see cref="JDogoCodec.Decode"/> or <see cref="JDogoCodec.FromJson"/> output): a
/// list of records, each an <see cref="IDictionary{TKey,TValue}"/> of string to object (a <see cref="JDogoObject"/>,
/// or a <c>Dictionary&lt;string, object?&gt;</c>), with numbers as long, BigInteger or double (other .NET number
/// types work too), and lists as any <see cref="IList"/>. The C# SDK has no model client, so compute is its own API:
/// build the prompt with <see cref="FormatComputePrompt"/>, send it to a model, read its reply with
/// <see cref="ParseAnswer"/>, then <see cref="Run"/> and <see cref="Verify"/>.
/// </remarks>
public static class JDogoCompute
{
    /// <summary>The instruction sent before the schema card; the same bytes in every JDogo SDK.</summary>
    public const string ComputeInstruction =
        "Write a query expression to answer the question: count | count distinct(col) | sum(col) | avg(col) | min(col) | max(col) | [top|bottom] group by col with count|sum(col)|avg(col).\n" +
        "Operators: = != < <= > >= in [..] and or not. is null (null or missing) / is not null / is missing (no such field) / is present (field there, even if null)\n" +
        "min(col) and max(col) also work on text and timestamps. Nested fields: write customer.city.\n" +
        "For lists items[], write items.sku or items.length. Use double quotes for strings.\n" +
        "Examples:\n" +
        "  count where status = \"SHIPPED\"\n" +
        "  count distinct(city)\n" +
        "  group by team with sum(points)\n" +
        "  count where items.length >= 3\n" +
        "Always answer with an expression, even when the schema already shows the number.\n" +
        "Answer with one line: the expression only.";

    /// <summary>The routing instruction: an expression, or NEED_ROWS when the grammar cannot answer.</summary>
    public const string ComputeRoutingInstruction =
        "Write a query expression to answer the question: count | count distinct(col) | sum(col) | avg(col) | min(col) | max(col).\n" +
        "Operators: = != < <= > >= in [..] and or not. is null (null or missing) / is not null / is missing (no such field) / is present (field there, even if null)\n" +
        "min(col) and max(col) also work on text and timestamps. Nested fields: write customer.city.\n" +
        "For lists items[], write items.sku or items.length. Use double quotes for strings.\n" +
        "Examples:\n" +
        "  count where status = \"SHIPPED\"\n" +
        "  count distinct(city)\n" +
        "  count where items.length >= 3\n" +
        "If the question asks to list records, retrieve specific fields, look up an entity, or perform operations not supported by the grammar (such as group-by, percentage/ratios, or row arithmetic like price * qty), answer: NEED_ROWS.\n" +
        "Always answer with an expression when the grammar can express the question, even when the schema already shows the number.\n" +
        "Answer with one line: the expression only, or NEED_ROWS.";

    /// <summary>Most rows <see cref="Run"/> accepts.</summary>
    public const int MaxDatasetRows = 1_000_000;

    /// <summary>Most row references a result carries.</summary>
    public const int RowRefsCap = 1000;

    /// <summary>Longest expression accepted, in characters.</summary>
    public const int MaxExpressionLength = 2000;

    private static readonly Regex NeedRowsRe = new(@"\bNEED_ROWS\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Whether a model reply says the question needs the rows (NEED_ROWS), not an expression.</summary>
    public static bool IsNeedRows(string? text) => text != null && NeedRowsRe.IsMatch(text);

    // ------------------------------------------------------------------ AST

    internal abstract record Cond;

    internal sealed record Or(Cond Left, Cond Right) : Cond;

    internal sealed record And(Cond Left, Cond Right) : Cond;

    internal sealed record Not(Cond Inner) : Cond;

    internal sealed record Compare(IReadOnlyList<string> Path, string Op, object? Value) : Cond;

    internal sealed record In(IReadOnlyList<string> Path, IReadOnlyList<object?> Values) : Cond;

    internal sealed record IsNull(IReadOnlyList<string> Path) : Cond;

    internal sealed record IsNotNull(IReadOnlyList<string> Path) : Cond;

    // The field is not there at all (a null value is not missing).
    internal sealed record IsMissing(IReadOnlyList<string> Path) : Cond;

    // The field is there, whatever its value (null included).
    internal sealed record IsPresent(IReadOnlyList<string> Path) : Cond;

    internal abstract record AggExpr;

    internal sealed record Agg(string Name, IReadOnlyList<string>? Path) : AggExpr;

    // Rows grouped by a key, each group scored with count / sum / avg. Limit null or 1: the single best group (a tie
    // is an error); Limit N > 1: the N best, best first (a tie at the cut is an error); RankAll: every group, best
    // first; Having: the groups whose score passes (op, number), in first-appearance order.
    internal sealed record GroupBy(IReadOnlyList<string> GroupPath, Agg Agg, string Order, int? Limit, bool RankAll, (string Op, object Num)? Having) : AggExpr;

    // ratio(A, B) = A / B; percent(A) = 100 * A / count; percent(A, B) = 100 * A / B.
    internal sealed record Ratio(Query Num, Query? Den, bool Percent) : AggExpr
    {
        internal string Name => Percent ? "percent" : "ratio";
    }

    internal sealed record Query(AggExpr Agg, Cond? Cond);

    internal sealed class ParseException : Exception
    {
        internal ParseException(string msg) : base(msg)
        {
        }
    }

    internal sealed class EvalException : Exception
    {
        internal EvalException(string msg) : base(msg)
        {
        }
    }

    // ------------------------------------------------------------------ lexer

    internal sealed record Token(string Type, object Value, int Pos);

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "count", "sum", "avg", "min", "max", "where", "or", "and", "not", "in", "is", "null", "true", "false",
        "distinct", "group", "by", "with", "top", "bottom",
    };

    private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

    internal static List<Token> Tokenize(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        var n = s.Length;
        while (i < n)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            switch (c)
            {
                case '(':
                    tokens.Add(new Token("LPAREN", "(", i++));
                    continue;
                case ')':
                    tokens.Add(new Token("RPAREN", ")", i++));
                    continue;
                case '[':
                    tokens.Add(new Token("LBRACKET", "[", i++));
                    continue;
                case ']':
                    tokens.Add(new Token("RBRACKET", "]", i++));
                    continue;
                case ',':
                    tokens.Add(new Token("COMMA", ",", i++));
                    continue;
                case '.':
                    tokens.Add(new Token("DOT", ".", i++));
                    continue;
                case '=':
                    tokens.Add(new Token("OP", "=", i++));
                    continue;
                case '!':
                    if (i + 1 < n && s[i + 1] == '=')
                    {
                        tokens.Add(new Token("OP", "!=", i));
                        i += 2;
                        continue;
                    }
                    throw new ParseException($"Unexpected character '!' at pos {i}");
                case '<':
                case '>':
                    if (i + 1 < n && s[i + 1] == '=')
                    {
                        tokens.Add(new Token("OP", c + "=", i));
                        i += 2;
                    }
                    else
                    {
                        tokens.Add(new Token("OP", new string(c, 1), i++));
                    }
                    continue;
            }
            if (c == '"' || c == '\'')
            {
                var start = i++;
                var sb = new StringBuilder();
                while (i < n && s[i] != c)
                {
                    if (s[i] == '\\' && i + 1 < n)
                    {
                        i++;
                    }
                    sb.Append(s[i]);
                    i++;
                }
                if (i >= n)
                {
                    throw new ParseException($"Unterminated string literal at pos {start}");
                }
                i++;
                tokens.Add(new Token("STRING", sb.ToString(), start));
            }
            else if (IsAsciiDigit(c) || (c == '-' && i + 1 < n && IsAsciiDigit(s[i + 1])))
            {
                var start = i++;
                while (i < n && (IsAsciiDigit(s[i]) || s[i] == '.'))
                {
                    i++;
                }
                var num = s[start..i];
                if (num.Contains('.', StringComparison.Ordinal))
                {
                    if (!double.TryParse(num, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d))
                    {
                        throw new ParseException($"Invalid number format at pos {start}");
                    }
                    tokens.Add(new Token("NUMBER", d, start));
                }
                else
                {
                    if (!long.TryParse(num, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
                    {
                        throw new ParseException($"Invalid number format at pos {start}");
                    }
                    tokens.Add(new Token("NUMBER", l, start));
                }
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var start = i++;
                while (i < n && (char.IsLetterOrDigit(s[i]) || s[i] == '_'))
                {
                    i++;
                }
                var word = s[start..i];
                var lower = word.ToLowerInvariant();
                tokens.Add(Keywords.Contains(lower) ? new Token(lower.ToUpperInvariant(), lower, start) : new Token("IDENT", word, start));
            }
            else
            {
                throw new ParseException($"Unexpected character '{c}' at pos {i}");
            }
        }
        tokens.Add(new Token("EOF", "", n));
        return tokens;
    }

    // ------------------------------------------------------------------ parser

    private static readonly HashSet<string> IdentLike = new(StringComparer.Ordinal) { "IDENT", "GROUP", "BY", "TOP", "BOTTOM", "WITH", "DISTINCT" };
    private static readonly HashSet<string> GroupAggs = new(StringComparer.Ordinal) { "count", "sum", "avg" };

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private int _pos;
        private int _depth;

        internal Parser(List<Token> tokens) => _tokens = tokens;

        private Token Current => _tokens[_pos];

        private string PeekType(int offset = 0) => _tokens[Math.Min(_pos + offset, _tokens.Count - 1)].Type;

        private static bool IsWord(Token tok, string word) =>
            tok.Type == "IDENT" && string.Equals(((string)tok.Value).ToLowerInvariant(), word, StringComparison.Ordinal);

        private Token Consume(string? expected = null)
        {
            var tok = Current;
            if (expected != null && tok.Type != expected)
            {
                throw new ParseException($"Expected {expected} but got {tok.Type} at pos {tok.Pos}");
            }
            _pos++;
            return tok;
        }

        private Token ConsumeIdent()
        {
            var tok = Current;
            if (IdentLike.Contains(tok.Type))
            {
                _pos++;
                return tok;
            }
            throw new ParseException($"Expected identifier but got {tok.Type} at pos {tok.Pos}");
        }

        // ratio(A, B) / percent(A[, B]): A and B are aggregates with their own optional 'where'.
        private Query ParseRatio()
        {
            var percent = string.Equals(((string)Consume().Value).ToLowerInvariant(), "percent", StringComparison.Ordinal);
            Consume("LPAREN");
            var num = ParseSimpleQuery();
            Query? den = null;
            if (PeekType() == "COMMA")
            {
                Consume("COMMA");
                den = ParseSimpleQuery();
            }
            else if (!percent)
            {
                throw new ParseException("ratio needs two aggregates: ratio(A, B)");
            }
            Consume("RPAREN");
            if (PeekType() != "EOF")
            {
                throw new ParseException($"Unexpected token after {(percent ? "percent" : "ratio")}(...) at pos {Current.Pos}");
            }
            return new Query(new Ratio(num, den, percent), null);
        }

        private Query ParseSimpleQuery()
        {
            var agg = ParseAgg();
            Cond? cond = null;
            if (PeekType() == "WHERE")
            {
                Consume("WHERE");
                cond = ParseCond();
            }
            return new Query(agg, cond);
        }

        private (string Op, object Num)? ParseHaving()
        {
            if (!IsWord(Current, "having"))
            {
                return null;
            }
            Consume();
            var op = Current;
            if (op.Type != "OP")
            {
                throw new ParseException($"having needs a comparison such as '> 10' at pos {op.Pos}");
            }
            Consume();
            var num = Current;
            if (num.Type != "NUMBER")
            {
                throw new ParseException($"having compares the group score with a number, at pos {num.Pos}");
            }
            Consume();
            return ((string)op.Value, num.Value);
        }

        internal IReadOnlyList<string> ParsePath()
        {
            var tok = ConsumeIdent();
            SkipBrackets();
            var parts = new List<string> { (string)tok.Value };
            while (PeekType() == "DOT")
            {
                Consume("DOT");
                var sub = ConsumeIdent();
                SkipBrackets();
                parts.Add((string)sub.Value);
            }
            return parts;
        }

        private void SkipBrackets()
        {
            if (PeekType() == "LBRACKET")
            {
                Consume("LBRACKET");
                Consume("RBRACKET");
            }
        }

        private object? ParseValue()
        {
            var tok = Current;
            switch (tok.Type)
            {
                case "STRING":
                case "NUMBER":
                    Consume();
                    return tok.Value;
                case "TRUE":
                    Consume();
                    return true;
                case "FALSE":
                    Consume();
                    return false;
                default:
                    throw new ParseException($"Expected value literal but got {tok.Type} at pos {tok.Pos}");
            }
        }

        internal Query ParseQuery()
        {
            var tok = Current;
            // 'ratio', 'percent' and 'rank' are not reserved: they only start a query in these positions.
            if ((IsWord(tok, "ratio") || IsWord(tok, "percent")) && PeekType(1) == "LPAREN")
            {
                return ParseRatio();
            }
            var rankAll = false;
            if (IsWord(tok, "rank") && PeekType(1) == "GROUP")
            {
                Consume();
                rankAll = true;
                tok = Current;
            }
            var order = "top";
            var hasOrder = false;
            int? limit = null;
            if ((tok.Type == "TOP" || tok.Type == "BOTTOM") && !rankAll)
            {
                order = ((string)Consume().Value).ToLowerInvariant();
                hasOrder = true;
                if (PeekType() == "NUMBER")
                {
                    var numTok = Consume();
                    if (numTok.Value is not long n || n < 1)
                    {
                        throw new ParseException($"{order} needs a whole number of groups, got {Fmt(numTok.Value)}");
                    }
                    limit = (int)Math.Min(n, int.MaxValue);
                }
            }

            Cond? cond = null;
            AggExpr agg;
            if (Current.Type == "GROUP")
            {
                Consume("GROUP");
                Consume("BY");
                var groupPath = ParsePath();
                Consume("WITH");
                var subAgg = ParseAgg();
                CheckGroupAgg(subAgg);
                var having = ParseHaving();
                if (PeekType() == "WHERE")
                {
                    Consume("WHERE");
                    cond = ParseCond();
                }
                having ??= ParseHaving();
                agg = new GroupBy(groupPath, subAgg, order, limit, rankAll, having);
            }
            else
            {
                var first = ParseAgg();
                agg = first;
                if (PeekType() == "WHERE")
                {
                    Consume("WHERE");
                    cond = ParseCond();
                }
                if (PeekType() == "GROUP")
                {
                    Consume("GROUP");
                    Consume("BY");
                    var groupPath = ParsePath();
                    Agg subAgg;
                    if (PeekType() == "WITH")
                    {
                        Consume("WITH");
                        subAgg = ParseAgg();
                    }
                    else
                    {
                        subAgg = first;
                    }
                    CheckGroupAgg(subAgg);
                    var having = ParseHaving();
                    if (PeekType() == "WHERE")
                    {
                        Consume("WHERE");
                        var c2 = ParseCond();
                        cond = cond != null ? new And(cond, c2) : c2;
                    }
                    having ??= ParseHaving();
                    agg = new GroupBy(groupPath, subAgg, order, limit, rankAll, having);
                }
                else if (hasOrder || rankAll)
                {
                    throw new ParseException($"{(rankAll ? "rank" : order)} only supported with group by");
                }
            }
            if (PeekType() != "EOF")
            {
                throw new ParseException($"Unexpected token after query at pos {Current.Pos}");
            }
            return new Query(agg, cond);
        }

        private static void CheckGroupAgg(Agg a)
        {
            if (!GroupAggs.Contains(a.Name))
            {
                throw new ParseException($"group by only supports count, sum, avg; got {a.Name}");
            }
        }

        private Agg ParseAgg()
        {
            var tok = Current;
            if (tok.Type == "COUNT")
            {
                Consume("COUNT");
                if (PeekType() == "DISTINCT")
                {
                    Consume("DISTINCT");
                    Consume("LPAREN");
                    var path = ParsePath();
                    Consume("RPAREN");
                    return new Agg("count_distinct", path);
                }
                if (PeekType() == "LPAREN")
                {
                    Consume("LPAREN");
                    if (PeekType() == "DISTINCT")
                    {
                        Consume("DISTINCT");
                        var path = ParsePath();
                        Consume("RPAREN");
                        return new Agg("count_distinct", path);
                    }
                    if (PeekType() == "RPAREN")
                    {
                        Consume("RPAREN");
                        return new Agg("count", null);
                    }
                    var p = ParsePath();
                    Consume("RPAREN");
                    return new Agg("count", p);
                }
                return new Agg("count", null);
            }
            if (IsWord(tok, "median") && PeekType(1) == "LPAREN")
            {
                // 'median' is not a reserved word: it is an aggregate only when followed by '('.
                Consume();
                Consume("LPAREN");
                var path = ParsePath();
                Consume("RPAREN");
                return new Agg("median", path);
            }
            if (tok.Type is "SUM" or "AVG" or "MIN" or "MAX")
            {
                var name = ((string)Consume().Value).ToLowerInvariant();
                Consume("LPAREN");
                if (PeekType() == "DISTINCT")
                {
                    throw new ParseException("distinct is only supported with count");
                }
                var path = ParsePath();
                Consume("RPAREN");
                return new Agg(name, path);
            }
            throw new ParseException($"Expected aggregate function at pos {tok.Pos}");
        }

        private Cond ParseCond()
        {
            var left = ParseTerm();
            while (PeekType() == "OR")
            {
                Consume("OR");
                left = new Or(left, ParseTerm());
            }
            return left;
        }

        private Cond ParseTerm()
        {
            var left = ParseFactor();
            while (PeekType() == "AND")
            {
                Consume("AND");
                left = new And(left, ParseFactor());
            }
            return left;
        }

        private Cond ParseFactor()
        {
            if (PeekType() == "NOT")
            {
                Consume("NOT");
                Enter();
                var inner = ParseFactor();
                _depth--;
                return new Not(inner);
            }
            if (PeekType() == "LPAREN")
            {
                Consume("LPAREN");
                Enter();
                var inner = ParseCond();
                Consume("RPAREN");
                _depth--;
                return inner;
            }
            return ParseCompare();
        }

        private void Enter()
        {
            if (++_depth > 32)
            {
                throw new ParseException("Expression nested too deeply");
            }
        }

        private Cond ParseCompare()
        {
            var path = ParsePath();
            var tok = Current;
            if (tok.Type == "IS")
            {
                Consume("IS");
                var nxt = Current;
                if (nxt.Type == "IDENT")
                {
                    // 'missing' and 'present' are not reserved words; they only mean this after 'is'
                    var w = ((string)nxt.Value).ToLowerInvariant();
                    if (w == "missing" || w == "present")
                    {
                        Consume();
                        return w == "missing" ? new IsMissing(path) : new IsPresent(path);
                    }
                }
                if (PeekType() == "NOT")
                {
                    Consume("NOT");
                    Consume("NULL");
                    return new IsNotNull(path);
                }
                Consume("NULL");
                return new IsNull(path);
            }
            if (tok.Type == "IN")
            {
                Consume("IN");
                Consume("LBRACKET");
                var values = new List<object?> { ParseValue() };
                while (PeekType() == "COMMA")
                {
                    Consume("COMMA");
                    values.Add(ParseValue());
                }
                Consume("RBRACKET");
                return new In(path, values);
            }
            if (tok.Type == "OP")
            {
                var op = (string)Consume("OP").Value;
                return new Compare(path, op, ParseValue());
            }
            throw new ParseException($"Expected comparison operator at pos {tok.Pos}");
        }
    }

    internal static Query ParseExpression(string? expr)
    {
        if (expr == null)
        {
            throw new ParseException("Expression is missing");
        }
        if (expr.Length > MaxExpressionLength)
        {
            throw new ParseException("Expression too long");
        }
        return new Parser(Tokenize(expr)).ParseQuery();
    }

    /// <summary>
    /// Whether an expression parses and is a group-by, ratio, percent or median query: forms that callers may keep
    /// behind an opt-in, as the other SDKs' ask() does.
    /// </summary>
    public static bool IsGroupByQuery(string? expr)
    {
        if (string.IsNullOrWhiteSpace(expr))
        {
            return false;
        }
        try
        {
            var q = ParseExpression(expr);
            return q.Agg is GroupBy or Ratio || (q.Agg is Agg a && a.Name == "median");
        }
        catch (ParseException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ value helpers

    private static bool IsMap(object? o, out IDictionary<string, object?> m)
    {
        if (o is IDictionary<string, object?> d)
        {
            m = d;
            return true;
        }
        m = null!;
        return false;
    }

    private static bool IsList(object? o, out IList l)
    {
        if (o is IList list && o is not string)
        {
            l = list;
            return true;
        }
        l = null!;
        return false;
    }

    internal static bool IsNumber(object? v) =>
        v is long or int or short or sbyte or byte or ushort or uint or ulong or double or float or decimal or BigInteger;

    internal static double ToDouble(object v) => v switch
    {
        double d => d,
        float f => f,
        BigInteger b => (double)b,
        decimal m => (double)m,
        _ => Convert.ToDouble(v, CultureInfo.InvariantCulture),
    };

    private static bool IsNonFinite(object v) => v is double d ? !double.IsFinite(d) : v is float f && !float.IsFinite(f);

    private static bool IsLengthWord(string s) =>
        string.Equals(s, "length", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "size", StringComparison.OrdinalIgnoreCase);

    private static string TypeName(object v) => v switch
    {
        string => "String",
        bool => "Boolean",
        double or float or decimal => "Double",
        _ when IsNumber(v) => "Long",
        _ when IsList(v, out _) => "List",
        _ when IsMap(v, out _) => "Map",
        _ => v.GetType().Name,
    };

    // A value as text, as the Java and Python SDKs print it in messages and schema cards.
    internal static string Fmt(object? v) => v switch
    {
        null => "null",
        string s => s,
        bool b => b ? "true" : "false",
        double d => Numbers.JavaDouble(d),
        float f => Numbers.JavaDouble(f),
        IFormattable f when IsNumber(v) => f.ToString(null, CultureInfo.InvariantCulture),
        _ => JDogoCodec.ToJson(v),
    };

    // One key per distinct value: numbers by their value (1 and 1.0 are one key), text, booleans, else JSON.
    private static string KeyOf(object v)
    {
        if (v is string s)
        {
            return "s:" + s;
        }
        if (v is bool b)
        {
            return b ? "b:1" : "b:0";
        }
        if (IsNumber(v))
        {
            return IsNonFinite(v) ? "n:" + Fmt(v) : "n:" + ExactDecimal.Of(v).ToPlain();
        }
        return "j:" + JDogoCodec.ToJson(v);
    }

    // ------------------------------------------------------------------ evaluator

    private static void ValidatePath(IReadOnlyList<string>? path, IList rows)
    {
        if (path == null || path.Count == 0 || rows.Count == 0)
        {
            return;
        }
        var level = new List<object?>(rows.Cast<object?>());
        foreach (var curr in path)
        {
            var next = new List<object?>();
            var found = false;
            foreach (var obj in level)
            {
                if (IsMap(obj, out var map))
                {
                    if (map.TryGetValue(curr, out var v))
                    {
                        found = true;
                        next.Add(v);
                    }
                }
                else if (IsList(obj, out var list))
                {
                    if (IsLengthWord(curr))
                    {
                        found = true;
                    }
                    foreach (var item in list)
                    {
                        if (IsMap(item, out var im) && im.TryGetValue(curr, out var iv))
                        {
                            found = true;
                            next.Add(iv);
                        }
                    }
                }
            }
            if (!found)
            {
                throw new EvalException($"Unknown column '{curr}'");
            }
            level = next;
        }
    }

    private static List<object?> GetPathValues(object? obj, IReadOnlyList<string> path, int start = 0)
    {
        if (obj == null)
        {
            return new List<object?> { null };
        }
        if (start >= path.Count)
        {
            return new List<object?> { obj };
        }
        var curr = path[start];
        if (IsMap(obj, out var map))
        {
            if (!map.TryGetValue(curr, out var val))
            {
                return new List<object?> { null };
            }
            return start + 1 == path.Count ? new List<object?> { val } : GetPathValues(val, path, start + 1);
        }
        if (IsList(obj, out var list))
        {
            if (start + 1 == path.Count && IsLengthWord(curr)
                && (list.Count == 0 || !IsMap(list[0], out var first) || !first.ContainsKey(curr)))
            {
                return new List<object?> { (double)list.Count };
            }
            var res = new List<object?>();
            foreach (var item in list)
            {
                res.AddRange(GetPathValues(item, path, start));
            }
            return res;
        }
        throw new EvalException($"Cannot traverse path '{curr}' on non-object {TypeName(obj)}");
    }

    private static bool CompareValues(object? a, string op, object? b)
    {
        if (a == null || b == null)
        {
            return op switch
            {
                "=" => a == null && b == null,
                "!=" => !(a == null && b == null),
                _ => false,
            };
        }
        var aNum = IsNumber(a);
        var bNum = IsNumber(b);
        if (aNum != bNum)
        {
            throw new EvalException($"Type mismatch: cannot compare {TypeName(a)} with {TypeName(b)}");
        }
        if (a is bool || b is bool)
        {
            if (a is not bool x || b is not bool y)
            {
                throw new EvalException($"Type mismatch: cannot compare boolean with {TypeName(b)}");
            }
            return op switch
            {
                "=" => x == y,
                "!=" => x != y,
                _ => throw new EvalException($"Unsupported operator '{op}' for booleans"),
            };
        }
        if (a is string sa && b is string sb)
        {
            var cmp = string.CompareOrdinal(sa, sb);
            return op switch
            {
                "=" => cmp == 0,
                "!=" => cmp != 0,
                "<" => cmp < 0,
                "<=" => cmp <= 0,
                ">" => cmp > 0,
                ">=" => cmp >= 0,
                _ => throw new EvalException($"Unsupported operator: {op}"),
            };
        }
        if (aNum && bNum)
        {
            var x = ToDouble(a);
            var y = ToDouble(b);
            return op switch
            {
                "=" => x.CompareTo(y) == 0,
                "!=" => x.CompareTo(y) != 0,
                "<" => x < y,
                "<=" => x <= y,
                ">" => x > y,
                ">=" => x >= y,
                _ => throw new EvalException($"Unsupported operator: {op}"),
            };
        }
        throw new EvalException($"Unsupported comparison between {TypeName(a)} and {TypeName(b)}");
    }

    // For each place the path leads to, whether its last field is there (null counts as there).
    private static List<bool> FieldPresent(object? obj, IReadOnlyList<string> path, int start = 0)
    {
        if (start >= path.Count)
        {
            return new List<bool> { true };
        }
        if (IsList(obj, out var l))
        {
            var res = new List<bool>();
            foreach (var item in l)
            {
                res.AddRange(FieldPresent(item, path, start));
            }
            return res;
        }
        if (!IsMap(obj, out var m) || !m.TryGetValue(path[start], out var nxt))
        {
            return new List<bool> { false };
        }
        if (start + 1 == path.Count)
        {
            return new List<bool> { true };
        }
        return nxt == null ? new List<bool> { false } : FieldPresent(nxt, path, start + 1);
    }

    // A leaf name that is not a top-level column but sits under exactly one nested object or list ('city' for
    // customer.city) is completed. Anything else is left for validation.
    private static IReadOnlyList<string>? ResolvePath(IReadOnlyList<string>? path, IList rows)
    {
        if (path == null || path.Count == 0 || rows.Count == 0)
        {
            return path;
        }
        var head = path[0];
        if (IsLengthWord(head))
        {
            return path;
        }
        var sample = new List<IDictionary<string, object?>>();
        for (var i = 0; i < Math.Min(200, rows.Count); i++)
        {
            if (IsMap(rows[i], out var m))
            {
                sample.Add(m);
            }
        }
        if (sample.Any(m => m.ContainsKey(head)))
        {
            return path;
        }
        var parents = new List<string>();
        foreach (var m in sample)
        {
            foreach (var e in m)
            {
                var hit = false;
                if (IsMap(e.Value, out var inner) && inner.ContainsKey(head))
                {
                    hit = true;
                }
                else if (IsList(e.Value, out var items))
                {
                    foreach (var it in items)
                    {
                        if (IsMap(it, out var im) && im.ContainsKey(head))
                        {
                            hit = true;
                            break;
                        }
                    }
                }
                if (hit && !parents.Contains(e.Key))
                {
                    parents.Add(e.Key);
                }
            }
        }
        if (parents.Count != 1)
        {
            return path;
        }
        var outPath = new List<string> { parents[0] };
        outPath.AddRange(path);
        return outPath;
    }

    private static Cond? ResolveCond(Cond? c, IList rows) => c switch
    {
        null => null,
        And a => new And(ResolveCond(a.Left, rows)!, ResolveCond(a.Right, rows)!),
        Or o => new Or(ResolveCond(o.Left, rows)!, ResolveCond(o.Right, rows)!),
        Not n => new Not(ResolveCond(n.Inner, rows)!),
        Compare cmp => cmp with { Path = ResolvePath(cmp.Path, rows)! },
        In i => i with { Path = ResolvePath(i.Path, rows)! },
        IsNull n => new IsNull(ResolvePath(n.Path, rows)!),
        IsNotNull n => new IsNotNull(ResolvePath(n.Path, rows)!),
        IsMissing n => new IsMissing(ResolvePath(n.Path, rows)!),
        IsPresent n => new IsPresent(ResolvePath(n.Path, rows)!),
        _ => c,
    };

    private static Agg ResolveAgg(Agg a, IList rows) => a with { Path = ResolvePath(a.Path, rows) };

    private static Query? ResolveQuery(Query? q, IList rows)
    {
        if (q == null)
        {
            return null;
        }
        var agg = q.Agg switch
        {
            Agg a => ResolveAgg(a, rows),
            GroupBy g => g with { GroupPath = ResolvePath(g.GroupPath, rows)!, Agg = ResolveAgg(g.Agg, rows) },
            Ratio r => new Ratio(ResolveQuery(r.Num, rows)!, ResolveQuery(r.Den, rows), r.Percent),
            _ => q.Agg,
        };
        return new Query(agg, ResolveCond(q.Cond, rows));
    }

    private static List<IReadOnlyList<string>> CondPaths(Cond? c)
    {
        var res = new List<IReadOnlyList<string>>();
        switch (c)
        {
            case IsMissing m:
                res.Add(m.Path);
                break;
            case IsPresent m:
                res.Add(m.Path);
                break;
            case Compare cmp:
                res.Add(cmp.Path);
                break;
            case In i:
                res.Add(i.Path);
                break;
            case IsNull n:
                res.Add(n.Path);
                break;
            case IsNotNull n:
                res.Add(n.Path);
                break;
            case And a:
                res.AddRange(CondPaths(a.Left));
                res.AddRange(CondPaths(a.Right));
                break;
            case Or o:
                res.AddRange(CondPaths(o.Left));
                res.AddRange(CondPaths(o.Right));
                break;
            case Not n:
                res.AddRange(CondPaths(n.Inner));
                break;
        }
        return res;
    }

    private static List<Cond> FlattenAnd(Cond c)
    {
        if (c is And a)
        {
            var res = FlattenAnd(a.Left);
            res.AddRange(FlattenAnd(a.Right));
            return res;
        }
        return new List<Cond> { c };
    }

    private static bool IsItemCond(Cond c, string listName)
    {
        var paths = CondPaths(c);
        if (paths.Count == 0)
        {
            return false;
        }
        foreach (var p in paths)
        {
            if (p.Count < 2 || p[0] != listName)
            {
                return false;
            }
            if (p.Count == 2 && IsLengthWord(p[1]))
            {
                return false;
            }
        }
        return true;
    }

    private static JDogoObject SubEnv(string key, object? item) => new() { [key] = new List<object?> { item } };

    private static bool EvalCond(Cond cond, object? row)
    {
        switch (cond)
        {
            case Or o:
                return EvalCond(o.Left, row) || EvalCond(o.Right, row);
            case And a:
                {
                    var conjuncts = FlattenAnd(a);
                    var handled = new HashSet<Cond>(ReferenceEqualityComparer.Instance);
                    if (IsMap(row, out var map))
                    {
                        foreach (var entry in map)
                        {
                            if (!IsList(entry.Value, out var list) || list.Count == 0)
                            {
                                continue;
                            }
                            var itemConds = conjuncts.Where(c => IsItemCond(c, entry.Key)).ToList();
                            if (itemConds.Count <= 1)
                            {
                                continue;
                            }
                            // several conditions on one list must hold for the same item
                            var matchedAny = false;
                            foreach (var item in list)
                            {
                                var env = SubEnv(entry.Key, item);
                                if (itemConds.All(ic => EvalCond(ic, env)))
                                {
                                    matchedAny = true;
                                    break;
                                }
                            }
                            if (!matchedAny)
                            {
                                return false;
                            }
                            handled.UnionWith(itemConds);
                        }
                    }
                    foreach (var c in conjuncts)
                    {
                        if (!handled.Contains(c) && !EvalCond(c, row))
                        {
                            return false;
                        }
                    }
                    return true;
                }
            case Not n:
                return !EvalCond(n.Inner, row);
            case Compare cmp:
                return GetPathValues(row, cmp.Path).Any(v => CompareValues(v, cmp.Op, cmp.Value));
            case In i:
                return GetPathValues(row, i.Path).Any(v => v != null && i.Values.Any(t => CompareValues(v, "=", t)));
            case IsNull n:
                return GetPathValues(row, n.Path).Any(v => v == null);
            case IsNotNull n:
                return GetPathValues(row, n.Path).Any(v => v != null);
            case IsMissing m:
                return !FieldPresent(row, m.Path).Contains(true);
            case IsPresent m:
                return FieldPresent(row, m.Path).Contains(true);
            default:
                throw new EvalException("Unknown condition node");
        }
    }

    private static List<object?> CollectAggregateValues(object? row, IReadOnlyList<string> aggPath, Cond? cond)
    {
        var topKey = aggPath[0];
        if (IsMap(row, out var map) && map.TryGetValue(topKey, out var top) && IsList(top, out var items))
        {
            var res = new List<object?>();
            foreach (var item in items)
            {
                var itemMatches = true;
                if (cond != null)
                {
                    try
                    {
                        itemMatches = EvalCond(cond, SubEnv(topKey, item));
                    }
                    catch (EvalException)
                    {
                        // the condition reads fields outside this item
                        itemMatches = true;
                    }
                }
                if (itemMatches)
                {
                    res.AddRange(GetPathValues(item, aggPath, 1));
                }
            }
            return res;
        }
        return GetPathValues(row, aggPath);
    }

    private static string? FindIdColumn(IList rows)
    {
        if (rows.Count == 0 || !IsMap(rows[0], out var first))
        {
            return null;
        }
        foreach (var col in first.Keys)
        {
            var lower = col.ToLowerInvariant();
            if (!(lower == "id" || lower.EndsWith("_id", StringComparison.Ordinal) || col.EndsWith("Id", StringComparison.Ordinal)))
            {
                continue;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var valid = true;
            foreach (var r in rows)
            {
                if (!IsMap(r, out var m))
                {
                    valid = false;
                    break;
                }
                m.TryGetValue(col, out var val);
                if (val == null || (val is string s && s.Length == 0) || (val is double d && double.IsNaN(d)) || !seen.Add(TypeName(val) + ":" + Fmt(val)))
                {
                    valid = false;
                    break;
                }
            }
            if (valid && seen.Count == rows.Count)
            {
                return col;
            }
        }
        return null;
    }

    /// <summary>
    /// Evaluates a compute expression over rows. Never throws: a bad expression or data gives a result with
    /// <see cref="ComputeResult.Ok"/> false and an <see cref="ComputeResult.Error"/>.
    /// </summary>
    /// <param name="expr">The expression, such as <c>sum(total) where status = "PAID"</c>.</param>
    /// <param name="data">A list of records, or one record.</param>
    /// <param name="withRefs">
    /// Fill <see cref="ComputeResult.RowRefs"/> with the ID (or else the index) of up to 1,000 matching rows. Finding
    /// the ID column costs a pass over the data, so it is off by default.
    /// </param>
    public static ComputeResult Run(string? expr, object? data, bool withRefs = false)
    {
        if (expr != null && expr.Length > MaxExpressionLength)
        {
            return ComputeResult.Failure("Parse error: Expression too long");
        }
        IList rows;
        if (IsList(data, out var l))
        {
            rows = l;
        }
        else if (IsMap(data, out var m))
        {
            rows = new List<object?> { m };
        }
        else
        {
            return ComputeResult.Failure("Data must be a list of records");
        }
        if (rows.Count > MaxDatasetRows)
        {
            return ComputeResult.Failure("Dataset exceeds maximum limit of 1,000,000 rows");
        }
        Query query;
        try
        {
            query = ParseExpression(expr);
        }
        catch (ParseException e)
        {
            return ComputeResult.Failure("Parse error: " + e.Message);
        }
        return Evaluate(ResolveQuery(query, rows)!, rows, withRefs);
    }

    private static ComputeResult EvaluateRatio(Ratio r, IList rows, bool withRefs)
    {
        if (r.Den == null && !(r.Num.Agg is Agg a && a.Name == "count"))
        {
            // percent(A) divides by the row count, which only makes sense when A counts rows
            return ComputeResult.Failure($"{r.Name} of a sum or average needs a denominator, for example {r.Name}(sum(x) where ..., sum(x))");
        }
        var num = Evaluate(r.Num, rows, withRefs);
        if (!num.Ok)
        {
            return num;
        }
        object? denValue = (double)rows.Count;
        if (r.Den != null)
        {
            var den = Evaluate(r.Den, rows, false);
            if (!den.Ok)
            {
                return den;
            }
            denValue = den.Value;
        }
        if (!TryNumeric(num.Value, out var n) || !TryNumeric(denValue, out var d))
        {
            return ComputeResult.Failure($"{r.Name} needs numeric parts");
        }
        if (d == 0)
        {
            return ComputeResult.Failure($"{r.Name}: the denominator is 0");
        }
        var value = n / d;
        return ComputeResult.Success(r.Percent ? value * 100 : value, num.MatchedRows, num.RowRefs, num.RowRefsCapped);
    }

    // A number, or an exact sum given as decimal digits.
    private static bool TryNumeric(object? v, out double d)
    {
        if (IsNumber(v))
        {
            d = ToDouble(v!);
            return true;
        }
        if (v is string s && DecimalText.IsMatch(s))
        {
            d = ExactDecimal.Parse(s).ToDouble();
            return true;
        }
        d = 0;
        return false;
    }

    private sealed record GroupScore(object Key, double Score, int Idx);

    private static ComputeResult Evaluate(Query query, IList rows, bool withRefs)
    {
        if (query.Agg is Ratio ratio)
        {
            return EvaluateRatio(ratio, rows, withRefs);
        }
        try
        {
            string aggName;
            if (query.Agg is Agg a0)
            {
                aggName = a0.Name;
            }
            else if (query.Agg is GroupBy)
            {
                aggName = "group_by";
            }
            else
            {
                return ComputeResult.Failure("Unknown query target");
            }

            if (rows.Count == 0)
            {
                switch (aggName)
                {
                    case "count" or "count_distinct" or "sum":
                        return ComputeResult.Success(0.0);
                    case "avg" or "min" or "max" or "median":
                        return ComputeResult.Success(null);
                }
                if (query.Agg is GroupBy g0)
                {
                    var many = g0.RankAll || g0.Having != null || (g0.Limit is > 1);
                    return ComputeResult.Success(many ? new List<object?>() : null);
                }
            }

            var toValidate = new List<IReadOnlyList<string>?>();
            if (query.Agg is GroupBy gv)
            {
                toValidate.Add(gv.GroupPath);
                toValidate.Add(gv.Agg.Path);
            }
            else if (query.Agg is Agg av)
            {
                toValidate.Add(av.Path);
            }
            toValidate.AddRange(CondPaths(query.Cond));
            foreach (var p in toValidate)
            {
                ValidatePath(p, rows);
            }

            var matching = new List<object?>();
            var rowRefs = new List<object?>();
            string? idCol = withRefs ? FindIdColumn(rows) : null;
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (query.Cond == null || EvalCond(query.Cond, r))
                {
                    matching.Add(r);
                    if (withRefs && rowRefs.Count < RowRefsCap)
                    {
                        rowRefs.Add(idCol != null && IsMap(r, out var rm) && rm.TryGetValue(idCol, out var id) ? id : (long)i);
                    }
                }
            }
            var matched = matching.Count;
            var capped = withRefs && matched > RowRefsCap;
            ComputeResult Ok(object? v) => ComputeResult.Success(v, matched, rowRefs, capped);

            if (aggName == "count")
            {
                return Ok((double)matched);
            }

            if (aggName == "count_distinct")
            {
                var path = ((Agg)query.Agg).Path;
                if (path == null)
                {
                    return ComputeResult.Failure("count distinct requires column path");
                }
                var unique = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in matching)
                {
                    foreach (var v in CollectAggregateValues(r, path, query.Cond))
                    {
                        if (v != null)
                        {
                            unique.Add(KeyOf(v));
                        }
                    }
                }
                return Ok((double)unique.Count);
            }

            if (query.Agg is GroupBy g)
            {
                return EvaluateGroupBy(g, query.Cond, matching, Ok);
            }

            var aggPath = ((Agg)query.Agg).Path;
            if (aggPath == null)
            {
                return ComputeResult.Failure($"Aggregate '{aggName}' requires path");
            }
            var raw = new List<object>();
            var texts = new List<string>();
            var minMax = aggName is "min" or "max";
            foreach (var r in matching)
            {
                foreach (var v in CollectAggregateValues(r, aggPath, query.Cond))
                {
                    if (v == null)
                    {
                        continue;
                    }
                    if (v is string str && minMax)
                    {
                        texts.Add(str); // text and ISO timestamps compare as text
                        continue;
                    }
                    if (!IsNumber(v))
                    {
                        return ComputeResult.Failure($"Non-numeric value in {aggName}: {Fmt(v)}");
                    }
                    raw.Add(v);
                }
            }
            if (texts.Count > 0)
            {
                if (raw.Count > 0)
                {
                    return ComputeResult.Failure($"Mixed text and numbers in {aggName}");
                }
                var pick = texts[0];
                foreach (var t in texts)
                {
                    var c = string.CompareOrdinal(t, pick);
                    if (aggName == "min" ? c < 0 : c > 0)
                    {
                        pick = t;
                    }
                }
                return Ok(pick);
            }
            if (raw.Any(IsNonFinite))
            {
                return ComputeResult.Failure($"Value out of range in {aggName}: a value is not a finite number");
            }
            if (aggName == "sum")
            {
                return Ok(ExactSum(raw));
            }
            if (raw.Count == 0)
            {
                return Ok(null);
            }
            if (aggName == "avg")
            {
                var avg = AsWritten(raw).DivideToDouble(raw.Count);
                if (!double.IsFinite(avg))
                {
                    return ComputeResult.Failure("Value out of range in avg: the result is not a finite number");
                }
                return Ok(avg);
            }
            var values = raw.Select(ToDouble).ToList();
            switch (aggName)
            {
                case "min":
                    return Ok(values.Min());
                case "max":
                    return Ok(values.Max());
                case "median":
                    {
                        values.Sort();
                        var mid = values.Count / 2;
                        // the midpoint without overflow: halve first
                        return Ok(values.Count % 2 == 1 ? values[mid] : values[mid - 1] / 2 + values[mid] / 2);
                    }
            }
            return ComputeResult.Failure($"Unknown aggregate: {aggName}");
        }
        catch (EvalException e)
        {
            return ComputeResult.Failure(e.Message);
        }
        catch (Exception e)
        {
            return ComputeResult.Failure("Evaluation error: " + e.Message);
        }
    }

    private static ComputeResult EvaluateGroupBy(GroupBy g, Cond? cond, List<object?> matching, Func<object?, ComputeResult> ok)
    {
        var groupKeys = new List<string>();
        var groups = new Dictionary<string, (object Key, List<object?> Rows)>(StringComparer.Ordinal);
        foreach (var r in matching)
        {
            foreach (var gv in GetPathValues(r, g.GroupPath))
            {
                if (gv == null)
                {
                    continue;
                }
                var k = KeyOf(gv);
                if (!groups.TryGetValue(k, out var grp))
                {
                    grp = (gv, new List<object?>());
                    groups[k] = grp;
                    groupKeys.Add(k);
                }
                grp.Rows.Add(r);
            }
        }
        if (groups.Count == 0)
        {
            return ok(null);
        }

        var scores = new List<GroupScore>();
        var idx = 0;
        foreach (var k in groupKeys)
        {
            var (key, gRows) = groups[k];
            var currIdx = idx++;
            double? score = null;
            if (g.Agg.Name == "count")
            {
                score = gRows.Count;
            }
            else
            {
                var vals = new List<object>();
                foreach (var r in gRows)
                {
                    foreach (var v in CollectAggregateValues(r, g.Agg.Path!, cond))
                    {
                        if (v == null)
                        {
                            continue;
                        }
                        if (!IsNumber(v))
                        {
                            return ComputeResult.Failure($"Non-numeric value in {g.Agg.Name}: {Fmt(v)}");
                        }
                        vals.Add(v);
                    }
                }
                if (vals.Count == 0)
                {
                    score = g.Agg.Name == "sum" ? 0.0 : null;
                }
                else if (vals.Any(IsNonFinite))
                {
                    var s = 0.0;
                    foreach (var v in vals)
                    {
                        s += ToDouble(v);
                    }
                    score = g.Agg.Name == "sum" ? s : s / vals.Count;
                }
                else
                {
                    // the exact total, rounded once: groups rank by the totals they report
                    var total = AsWritten(vals);
                    score = g.Agg.Name == "sum" ? total.ToDouble() : total.DivideToDouble(vals.Count);
                }
            }
            if (score is double sc)
            {
                scores.Add(new GroupScore(key, sc, currIdx));
            }
        }

        if (g.Having is { } having)
        {
            return ok(scores.Where(gs => CompareValues(gs.Score, having.Op, having.Num)).Select(gs => (object?)gs.Key).ToList());
        }
        if (g.RankAll)
        {
            return ok(scores.OrderBy(x => -x.Score).ThenBy(x => x.Idx).Select(gs => (object?)gs.Key).ToList());
        }
        var isTop = string.Equals(g.Order, "top", StringComparison.OrdinalIgnoreCase);
        if (g.Limit is int n && n > 1)
        {
            var sign = isTop ? -1.0 : 1.0;
            var ordered = scores.OrderBy(x => sign * x.Score).ThenBy(x => x.Idx).ToList();
            if (ordered.Count > n && ordered[n - 1].Score == ordered[n].Score)
            {
                var cut = ordered[n - 1].Score;
                var names = string.Join(", ", ordered.Where(x => x.Score == cut).Select(x => Fmt(x.Key)));
                return ComputeResult.Failure($"Tie at position {n} between groups: {names}");
            }
            return ok(ordered.Take(n).Select(gs => (object?)gs.Key).ToList());
        }
        if (scores.Count == 0)
        {
            return ok(null);
        }
        var sorted = isTop ? scores.OrderByDescending(x => x.Score).ToList() : scores.OrderBy(x => x.Score).ToList();
        var win = sorted[0].Score;
        var tied = sorted.Where(x => x.Score == win).OrderBy(x => x.Idx).ToList();
        if (tied.Count > 1)
        {
            return ComputeResult.Failure("Tie between groups: " + string.Join(", ", tied.Select(x => Fmt(x.Key))));
        }
        return ok(sorted[0].Key);
    }

    // ------------------------------------------------------------------ exact sums

    private static ExactDecimal AsWritten(IEnumerable<object> values)
    {
        var total = ExactDecimal.Zero;
        foreach (var v in values)
        {
            total = total.Add(ExactDecimal.Of(v));
        }
        return total;
    }

    // Sum without floating-point drift: each value adds as the decimal it is written as, so 0.1 + 0.2 is 0.3 and
    // whole totals past 2^53 stay exact. A double when a double holds the total exactly, else a long or BigInteger
    // for a whole total, else its decimal digits as a string.
    internal static object ExactSum(IEnumerable<object> values)
    {
        var total = AsWritten(values);
        if (total.FitsDouble(out var d))
        {
            return d;
        }
        if (total.IsWhole)
        {
            var big = total.ToBigInteger();
            return big >= long.MinValue && big <= long.MaxValue ? (object)(long)big : big;
        }
        return total.ToPlain();
    }

    // ------------------------------------------------------------------ schema card

    private static readonly Regex IsoTimestamp = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// A short description of the rows for the model: the row count, and for each column its type, null and missing
    /// counts, and a range or the distinct values. The same bytes in every JDogo SDK.
    /// </summary>
    public static string SchemaCard(object? data)
    {
        if (!IsList(data, out var list) || list.Count == 0)
        {
            return "Table: 0 rows\nColumns:";
        }
        var lines = new List<string> { $"Table: {list.Count.ToString(CultureInfo.InvariantCulture)} rows", "Columns:" };
        var cols = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(50, list.Count); i++)
        {
            Explore(list[i], "", cols, seen);
        }

        foreach (var col in cols)
        {
            if (col.EndsWith("[]", StringComparison.Ordinal))
            {
                var baseParts = col[..^2].Split('.');
                var lens = new List<int>();
                var nulls = 0;
                foreach (var r in list)
                {
                    if (IsList(GetSingle(r, baseParts, 0), out var l))
                    {
                        lens.Add(l.Count);
                    }
                    else
                    {
                        nulls++;
                    }
                }
                var typeStr = $"list of {(lens.Count == 0 ? 0 : lens.Min())}..{(lens.Count == 0 ? 0 : lens.Max())}";
                if (nulls > 0)
                {
                    typeStr += $", nulls: {nulls}";
                }
                lines.Add($"- {col} ({typeStr})");
                continue;
            }

            var parts = col.Split('.');
            var vals = new List<object?>();
            foreach (var r in list)
            {
                vals.AddRange(CollectSchemaValues(r, parts, 0));
            }
            var nullCount = 0;
            var missingCount = 0;
            var bracket = col.IndexOf("[]", StringComparison.Ordinal);
            if (bracket >= 0)
            {
                var listParts = col[..bracket].Split('.');
                var subParts = bracket + 3 < col.Length ? col[(bracket + 3)..].Split('.') : Array.Empty<string>();
                foreach (var r in list)
                {
                    var curr = new List<object?> { r };
                    foreach (var p in listParts)
                    {
                        var next = new List<object?>();
                        foreach (var obj in curr)
                        {
                            if (IsMap(obj, out var m) && m.TryGetValue(p, out var v))
                            {
                                next.Add(v);
                            }
                        }
                        curr = next;
                    }
                    foreach (var obj in curr)
                    {
                        if (IsList(obj, out var l))
                        {
                            foreach (var item in l)
                            {
                                var iv = CollectSchemaValues(item, subParts, 0);
                                if (iv.Count == 0 || iv.Contains(null))
                                {
                                    nullCount++;
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                foreach (var r in list)
                {
                    if (!FieldPresent(r, parts).Contains(true))
                    {
                        missingCount++; // the field is not there at all
                        continue;
                    }
                    var rv = CollectSchemaValues(r, parts, 0);
                    if (rv.Count == 0 || rv.Contains(null))
                    {
                        nullCount++;
                    }
                }
            }

            var nonNull = vals.Where(v => v != null).Select(v => v!).ToList();
            string colType;
            string desc;
            if (nonNull.Count == 0)
            {
                colType = "null";
                desc = "null [all null]";
            }
            else if (nonNull.All(v => v is bool))
            {
                colType = "boolean";
                var bs = new List<string>();
                if (nonNull.Contains(false))
                {
                    bs.Add("false");
                }
                if (nonNull.Contains(true))
                {
                    bs.Add("true");
                }
                desc = "[" + string.Join(", ", bs) + "]";
            }
            else if (nonNull.All(IsNumber))
            {
                colType = "number";
                var minV = nonNull[0];
                var maxV = nonNull[0];
                foreach (var v in nonNull)
                {
                    if (ToDouble(v) < ToDouble(minV))
                    {
                        minV = v;
                    }
                    if (ToDouble(v) > ToDouble(maxV))
                    {
                        maxV = v;
                    }
                }
                var examples = new List<string>();
                foreach (var v in nonNull)
                {
                    var s = FormatNumber(v);
                    if (!examples.Contains(s))
                    {
                        examples.Add(s);
                        if (examples.Count == 3)
                        {
                            break;
                        }
                    }
                }
                desc = $"{FormatNumber(minV)}..{FormatNumber(maxV)} [e.g. {string.Join(", ", examples)}]";
            }
            else
            {
                colType = "string";
                var distinct = new List<string>();
                var seenEx = new HashSet<string>(StringComparer.Ordinal);
                foreach (var v in nonNull)
                {
                    var s = Fmt(v);
                    if (seenEx.Add(s))
                    {
                        distinct.Add(s);
                    }
                }
                if (distinct.Count <= 30)
                {
                    var sortedD = distinct.OrderBy(s => s, StringComparer.Ordinal).Select(s => "\"" + Escape(s) + "\"");
                    desc = "[" + string.Join(", ", sortedD) + "]";
                }
                else if (distinct.All(d => IsoTimestamp.IsMatch(d)))
                {
                    var ordered = distinct.OrderBy(s => s, StringComparer.Ordinal).ToList();
                    desc = $"{distinct.Count} timestamps, {ordered[0]}..{ordered[^1]}";
                }
                else
                {
                    desc = $"{distinct.Count} values [e.g. {string.Join(", ", distinct.Take(3).Select(s => "\"" + Escape(s) + "\""))}]";
                }
            }
            var typeDesc = colType;
            if (nullCount > 0)
            {
                typeDesc += $", nulls: {nullCount}";
            }
            if (missingCount > 0)
            {
                typeDesc += $", missing: {missingCount}";
            }
            lines.Add($"- {col} ({typeDesc}): {desc}");
        }
        return string.Join("\n", lines);
    }

    // A whole number as its digits (1.0 is "1"); any other as Java and Python print it.
    private static string FormatNumber(object v)
    {
        if (v is double or float)
        {
            var d = ToDouble(v);
            if (double.IsFinite(d) && d == Math.Floor(d))
            {
                return new BigInteger(d).ToString(CultureInfo.InvariantCulture);
            }
        }
        return Fmt(v);
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static object? GetSingle(object? r, string[] parts, int start)
    {
        if (r == null || start >= parts.Length)
        {
            return r;
        }
        var curr = parts[start];
        if (curr.EndsWith("[]", StringComparison.Ordinal))
        {
            curr = curr[..^2];
        }
        return IsMap(r, out var m) ? GetSingle(m.TryGetValue(curr, out var v) ? v : null, parts, start + 1) : null;
    }

    private static void Explore(object? obj, string prefix, List<string> cols, HashSet<string> seen)
    {
        if (!IsMap(obj, out var map))
        {
            return;
        }
        foreach (var e in map)
        {
            var p = prefix.Length == 0 ? e.Key : prefix + "." + e.Key;
            if (IsMap(e.Value, out _))
            {
                Explore(e.Value, p, cols, seen);
            }
            else if (IsList(e.Value, out var list))
            {
                var listCol = p + "[]";
                if (seen.Add(listCol))
                {
                    cols.Add(listCol);
                }
                if (list.Count > 0 && IsMap(list[0], out _))
                {
                    Explore(list[0], listCol, cols, seen);
                }
            }
            else if (seen.Add(p))
            {
                cols.Add(p);
            }
        }
    }

    private static List<object?> CollectSchemaValues(object? r, string[] parts, int start)
    {
        var res = new List<object?>();
        if (r == null || start >= parts.Length)
        {
            return res;
        }
        var curr = parts[start];
        var last = start + 1 >= parts.Length;
        if (curr.EndsWith("[]", StringComparison.Ordinal))
        {
            if (IsMap(r, out var map) && map.TryGetValue(curr[..^2], out var v) && IsList(v, out var list))
            {
                foreach (var item in list)
                {
                    if (last)
                    {
                        res.Add(item);
                    }
                    else
                    {
                        res.AddRange(CollectSchemaValues(item, parts, start + 1));
                    }
                }
            }
            return res;
        }
        if (IsMap(r, out var m))
        {
            m.TryGetValue(curr, out var val);
            if (!last)
            {
                return CollectSchemaValues(val, parts, start + 1);
            }
            if (val != null)
            {
                res.Add(val);
            }
        }
        return res;
    }

    // ------------------------------------------------------------------ prompts and answers

    private static readonly Regex AnswerFormat = new(
        @"\s*(?:Respond|Reply|Answer) (?:with )?only[^.?!]*[.?!]?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Fence = new(@"```(?:[a-zA-Z0-9_]*\n)?([\s\S]*?)```", RegexOptions.CultureInvariant);

    private static readonly Regex AnswerLabel = new(@"^(?:expression|query|answer)\s*:\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The question without a trailing answer-format sentence ("Respond with only the number."): the compute prompt
    /// asks for an expression, and models obey the last instruction they read.
    /// </summary>
    public static string QuestionForCompute(string? question)
    {
        var q = question?.Trim() ?? "";
        var stripped = AnswerFormat.Replace(q, "", 1).Trim();
        return stripped.Length == 0 ? q : stripped;
    }

    /// <summary>
    /// The compute prompt: <see cref="ComputeInstruction"/>, the schema card of the rows (or with
    /// <see cref="ComputeView.Full"/>, the data itself as readable JDogo), and the question. Byte for byte the text
    /// of Python's format_compute_prompt and TypeScript's and Java's formatComputePrompt with the same view.
    /// </summary>
    public static string FormatComputePrompt(string? question, object? data, ComputeView view = ComputeView.Schema) =>
        view switch
        {
            ComputeView.Schema => ComputeInstruction + "\n\nSchema:\n" + SchemaCard(data) + "\n\nQuestion: " + QuestionForCompute(question),
            ComputeView.Full => ComputeInstruction + "\n\n" + FullView.DataBlock(data) + "\n\nQuestion: " + QuestionForCompute(question),
            _ => throw new ArgumentOutOfRangeException(nameof(view), view, "Unknown view. Expected Schema or Full."),
        };

    /// <summary>The routing prompt: <see cref="ComputeRoutingInstruction"/>, the schema card, and the question.</summary>
    public static string FormatRoutingPrompt(string? question, object? data) =>
        ComputeRoutingInstruction + "\n\n" + SchemaCard(data) + "\n\nQuestion: " + QuestionForCompute(question);

    /// <summary>
    /// The expression in a model reply: the first line that parses, after removing code fences, an
    /// "Expression:" label, backticks and a final period. Null when no line parses, or the reply says NEED_ROWS.
    /// </summary>
    public static string? ParseAnswer(string? text)
    {
        if (text == null || IsNeedRows(text))
        {
            return null;
        }
        var cleaned = text.Trim();
        var fence = Fence.Match(cleaned);
        if (fence.Success)
        {
            cleaned = fence.Groups[1].Value.Trim();
        }
        foreach (var rawLine in cleaned.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            line = AnswerLabel.Replace(line, "").Trim();
            line = Unquote(line);
            if (line.EndsWith('.'))
            {
                line = line[..^1].Trim();
            }
            line = Unquote(line);
            if (line.Length == 0)
            {
                continue;
            }
            try
            {
                ParseExpression(line);
                return line;
            }
            catch (ParseException)
            {
                // try the next line
            }
        }
        return null;
    }

    private static string Unquote(string line) =>
        line.Length >= 2 && line[0] == '`' && line[^1] == '`' ? line[1..^1].Trim() : line;

    // ------------------------------------------------------------------ independent check
    //
    // A second, deliberately simple evaluator. It shares only the parser with Run: conditions and aggregates are
    // recomputed with plain loops over plain top-level fields. Anything it cannot recompute exactly (nested paths,
    // list fields, group-by, values of mixed types) is "not checked", never "passed".

    private sealed class NotCheckable : Exception
    {
        internal NotCheckable(string reason) : base(reason)
        {
        }
    }

    private static readonly Regex WholeText = new(@"^-?[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex DecimalText = new(@"^-?[0-9]+(\.[0-9]+)?\z", RegexOptions.CultureInvariant);

    // A whole-number result as an exact integer (a double as the integer it prints as), or null.
    private static BigInteger? WholeOf(object? v)
    {
        if (v is string t)
        {
            return WholeText.IsMatch(t) ? BigInteger.Parse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : null;
        }
        if (!IsNumber(v) || IsNonFinite(v!))
        {
            return null;
        }
        var d = ExactDecimal.Of(v!);
        return d.IsWhole ? d.ToBigInteger() : null;
    }

    // sum(col) over whole numbers only, recounted exactly; null when some value is not a whole number.
    private static BigInteger? WholeSum(Query q, IList rows)
    {
        if (q.Agg is not Agg agg || agg.Name != "sum")
        {
            return null;
        }
        var total = BigInteger.Zero;
        foreach (var r in rows)
        {
            if (q.Cond != null && !Holds(q.Cond, r))
            {
                continue;
            }
            var v = Flat(r, agg.Path);
            if (v == null)
            {
                continue;
            }
            if (!IsNumber(v))
            {
                throw new NotCheckable("non-numeric values");
            }
            if (IsNonFinite(v))
            {
                throw new NotCheckable("value out of range");
            }
            if (WholeOf(v) is not BigInteger w)
            {
                return null;
            }
            total += w;
        }
        return total;
    }

    private static object? Flat(object? row, IReadOnlyList<string>? path)
    {
        if (path == null || path.Count != 1 || !IsMap(row, out var m))
        {
            throw new NotCheckable("nested path");
        }
        m.TryGetValue(path[0], out var v);
        if (IsMap(v, out _) || IsList(v, out _))
        {
            throw new NotCheckable("list or object field");
        }
        return v;
    }

    private static bool SameKind(object a, object b) => (IsNumber(a) && IsNumber(b)) || a.GetType() == b.GetType();

    private static int Order(object a, object b)
    {
        if (IsNumber(a) && IsNumber(b))
        {
            return ToDouble(a).CompareTo(ToDouble(b));
        }
        if (a is string x && b is string y)
        {
            return string.CompareOrdinal(x, y);
        }
        throw new NotCheckable("mixed types");
    }

    private static bool Same(object a, object b) => IsNumber(a) && IsNumber(b) ? ToDouble(a) == ToDouble(b) : a.Equals(b);

    private static bool Holds(Cond c, object? row)
    {
        switch (c)
        {
            case And a:
                return Holds(a.Left, row) && Holds(a.Right, row);
            case Or o:
                return Holds(o.Left, row) || Holds(o.Right, row);
            case Not n:
                return !Holds(n.Inner, row);
            case IsNull n:
                return Flat(row, n.Path) == null;
            case IsNotNull n:
                return Flat(row, n.Path) != null;
            case IsMissing or IsPresent:
                {
                    var path = c is IsMissing im ? im.Path : ((IsPresent)c).Path;
                    if (path.Count != 1 || !IsMap(row, out var rm))
                    {
                        throw new NotCheckable("nested path");
                    }
                    return (c is IsMissing) != rm.ContainsKey(path[0]);
                }
            case In i:
                {
                    var v = Flat(row, i.Path);
                    if (v == null)
                    {
                        return false;
                    }
                    foreach (var t in i.Values)
                    {
                        if (t != null && !SameKind(v, t))
                        {
                            throw new NotCheckable("mixed types");
                        }
                        if (t != null && Same(v, t))
                        {
                            return true;
                        }
                    }
                    return false;
                }
            case Compare cmp:
                {
                    var v = Flat(row, cmp.Path);
                    var t = cmp.Value;
                    if (v == null || t == null)
                    {
                        return cmp.Op switch
                        {
                            "=" => v == null && t == null,
                            "!=" => !(v == null && t == null),
                            _ => false,
                        };
                    }
                    if (!SameKind(v, t) || (v is bool && cmp.Op != "=" && cmp.Op != "!="))
                    {
                        throw new NotCheckable("mixed types");
                    }
                    return cmp.Op switch
                    {
                        "=" => Same(v, t),
                        "!=" => !Same(v, t),
                        "<" => Order(v, t) < 0,
                        "<=" => Order(v, t) <= 0,
                        ">" => Order(v, t) > 0,
                        ">=" => Order(v, t) >= 0,
                        _ => throw new NotCheckable("operator " + cmp.Op),
                    };
                }
            default:
                throw new NotCheckable("condition");
        }
    }

    private static double? Recompute(Query q, IList rows)
    {
        if (q.Agg is Ratio r)
        {
            var num = Recompute(r.Num, rows);
            var den = r.Den != null ? Recompute(r.Den, rows) : rows.Count;
            if (num == null || den == null || den == 0)
            {
                throw new NotCheckable("ratio part is not a number");
            }
            return num / den * (r.Percent ? 100 : 1);
        }
        if (q.Agg is not Agg agg)
        {
            throw new NotCheckable("group-by");
        }
        var matching = new List<object?>();
        foreach (var row in rows)
        {
            if (q.Cond == null || Holds(q.Cond, row))
            {
                matching.Add(row);
            }
        }
        if (agg.Name == "count")
        {
            return matching.Count;
        }
        var values = new List<object>();
        foreach (var row in matching)
        {
            if (Flat(row, agg.Path) is { } v)
            {
                values.Add(v);
            }
        }
        if (agg.Name == "count_distinct")
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in values)
            {
                keys.Add(IsNumber(v) ? "n:" + ToDouble(v).ToString("R", CultureInfo.InvariantCulture) : TypeName(v) + ":" + Fmt(v));
            }
            return keys.Count;
        }
        var nums = new double[values.Count];
        for (var i = 0; i < nums.Length; i++)
        {
            if (!IsNumber(values[i]))
            {
                throw new NotCheckable("non-numeric values");
            }
            nums[i] = ToDouble(values[i]);
            if (!double.IsFinite(nums[i]))
            {
                throw new NotCheckable("value out of range");
            }
        }
        if (agg.Name == "sum")
        {
            return DecimalTotalAsWritten(values) ?? nums.Sum();
        }
        if (nums.Length == 0)
        {
            return null;
        }
        switch (agg.Name)
        {
            case "avg":
                {
                    var exact = DecimalTotalAsWritten(values);
                    if (exact is double t && double.IsFinite(t))
                    {
                        return t / nums.Length;
                    }
                    return nums.Select(x => x / nums.Length).Sum(); // divide first: no overflow
                }
            case "min":
                return nums.Min();
            case "max":
                return nums.Max();
            case "median":
                {
                    var s = (double[])nums.Clone();
                    Array.Sort(s);
                    var m = s.Length / 2;
                    return s.Length % 2 == 1 ? s[m] : s[m - 1] / 2 + s[m] / 2;
                }
            default:
                throw new NotCheckable(agg.Name);
        }
    }

    private static readonly Regex WrittenNumber = new(
        @"^(-?)([0-9]+)(?:\.([0-9]+))?(?:[eE]([+-]?[0-9]+))?\z", RegexOptions.CultureInvariant);

    // The decimal total of numbers as written (1e14 + 0.001 - 1e14 is 0.001), rounded once to a double; null when a
    // value is too small to scale (more than 40 decimal places). Kept apart from Run's exact sum.
    private static double? DecimalTotalAsWritten(List<object> values)
    {
        var total = BigInteger.Zero;
        var scale = 0;
        foreach (var v in values)
        {
            var text = v switch
            {
                double d => d.ToString("R", CultureInfo.InvariantCulture),
                float f => f.ToString("R", CultureInfo.InvariantCulture),
                IFormattable x => x.ToString(null, CultureInfo.InvariantCulture),
                _ => null,
            };
            var m = text == null ? null : WrittenNumber.Match(text);
            if (m == null || !m.Success)
            {
                return null;
            }
            var digits = m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value;
            var s = m.Groups[3].Value.Length - (m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : 0);
            if (s > 40)
            {
                return null;
            }
            var n = BigInteger.Parse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (s < 0)
            {
                n *= BigInteger.Pow(10, -s);
                s = 0;
            }
            if (s > scale)
            {
                total *= BigInteger.Pow(10, s - scale);
                scale = s;
            }
            total += n * BigInteger.Pow(10, scale - s);
        }
        return double.Parse(
            total.ToString(CultureInfo.InvariantCulture) + "E-" + scale.ToString(CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    // min or max over text, recomputed independently of Run.
    private static string VerifyText(Query q, IList rows, string value)
    {
        if (q.Agg is not Agg agg || (agg.Name != "min" && agg.Name != "max"))
        {
            return "not checked: non-numeric result";
        }
        string? expected = null;
        foreach (var r in rows)
        {
            if (q.Cond != null && !Holds(q.Cond, r))
            {
                continue;
            }
            var v = Flat(r, agg.Path);
            if (v == null)
            {
                continue;
            }
            if (v is not string s)
            {
                throw new NotCheckable("mixed types");
            }
            if (expected == null || (agg.Name == "min" ? string.CompareOrdinal(s, expected) < 0 : string.CompareOrdinal(s, expected) > 0))
            {
                expected = s;
            }
        }
        return string.Equals(value, expected, StringComparison.Ordinal) ? "passed" : $"mismatch: compute={value}, recount={expected ?? "null"}";
    }

    /// <summary>
    /// Recomputes <paramref name="expr"/> over <paramref name="data"/> independently of <see cref="Run"/> and
    /// compares the result with <paramref name="value"/>, such as an answer a model gave or a value Run returned.
    /// Whole sums are recounted exactly, so a rounded total is a mismatch. Never throws.
    /// </summary>
    /// <returns>
    /// "passed", "mismatch: compute=..., recount=...", or "not checked: &lt;reason&gt;" (nested paths, list fields,
    /// group-by, mixed types).
    /// </returns>
    public static string Verify(string? expr, object? data, object? value)
    {
        double? expected;
        try
        {
            IList? rows = IsList(data, out var l) ? l : IsMap(data, out var m) ? new List<object?> { m } : null;
            if (rows == null)
            {
                return "not checked: data is not a list of records";
            }
            var q = ResolveQuery(ParseExpression(expr), rows)!;
            // a sum of whole numbers is recounted exactly, so a total past 2^53 cannot agree with a rounded one
            if (WholeSum(q, rows) is BigInteger whole)
            {
                return WholeOf(value) is BigInteger got && got == whole
                    ? "passed"
                    : $"mismatch: compute={Fmt(value)}, recount={whole.ToString(CultureInfo.InvariantCulture)}";
            }
            if (value is string text)
            {
                if (!DecimalText.IsMatch(text))
                {
                    return VerifyText(q, rows, text);
                }
                value = ExactDecimal.Parse(text).ToDouble(); // an exact decimal total: compared within tolerance below
            }
            expected = Recompute(q, rows);
        }
        catch (NotCheckable e)
        {
            return "not checked: " + e.Message;
        }
        catch (Exception e)
        {
            return "not checked: " + e.GetType().Name;
        }
        if (value != null && !IsNumber(value))
        {
            return "not checked: non-numeric result";
        }
        double? actual = value == null ? null : ToDouble(value);
        if (actual == null || expected == null)
        {
            return actual == null && expected == null ? "passed" : $"mismatch: compute={Fmt(value)}, recount={Fmt(expected)}";
        }
        var tol = 1e-9 * Math.Max(1.0, Math.Max(Math.Abs(actual.Value), Math.Abs(expected.Value)));
        return Math.Abs(actual.Value - expected.Value) <= tol ? "passed" : $"mismatch: compute={Fmt(value)}, recount={Fmt(expected)}";
    }
}
