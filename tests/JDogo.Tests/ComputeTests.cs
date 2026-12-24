using System.Globalization;
using System.Numerics;
using Xunit;

namespace JDogo.Tests;

// Every case in spec/fixtures/compute_vectors.json (Python, TypeScript and Java run the same file), the shared
// instruction text, and C#-only cases the JSON fixtures cannot hold (NaN and infinities).
public class ComputeTests
{
    private static ExactDecimal Exact(object? v) => v switch
    {
        string s => ExactDecimal.Parse(s),
        null => throw new Xunit.Sdk.XunitException("no value"),
        _ => ExactDecimal.Of(v),
    };

    private static string Show(object? v) => v is string s ? s : JDogoCodec.ToJson(v);

    [Fact]
    public void AllComputeVectors()
    {
        var vectors = ConformanceTests.Cases(ConformanceTests.Fixture("compute_vectors.json"));
        var failures = new List<string>();
        var n = 0;
        foreach (var v in vectors)
        {
            var name = ConformanceTests.Str(v, "name");
            var exp = ConformanceTests.Get(v, "expected");
            switch (ConformanceTests.Str(v, "type"))
            {
                case "eval":
                    {
                        var expr = ConformanceTests.Str(v, "expression");
                        var res = JDogoCompute.Run(expr, ConformanceTests.Get(v, "data"), ConformanceTests.Get(v, "with_refs") is true);
                        var wantOk = ConformanceTests.Get(exp, "ok") is true;
                        if (res.Ok != wantOk)
                        {
                            failures.Add($"{name}: ok {res.Ok}, want {wantOk} on {expr} (error: {res.Error}, value: {Show(res.Value)})");
                            break;
                        }
                        var e = (JDogoObject)exp!;
                        if (!wantOk)
                        {
                            if (e.Get("error_contains") is string want && !res.Error!.Contains(want, StringComparison.OrdinalIgnoreCase))
                            {
                                failures.Add($"{name}: error '{res.Error}' does not contain '{want}'");
                            }
                            break;
                        }
                        if (e.Get("exact_value") is string exact)
                        {
                            // the result must equal these decimal digits exactly: a double, a long, a BigInteger or digits
                            if (res.Value == null || res.Value is double d && !double.IsFinite(d) || !Exact(res.Value).Same(ExactDecimal.Parse(exact)))
                            {
                                failures.Add($"{name}: got {Show(res.Value)}, want exactly {exact}");
                            }
                        }
                        else if (e.ContainsKey("value"))
                        {
                            var want = e.Get("value");
                            if (want == null ? res.Value != null
                                : JDogoCompute.IsNumber(want)
                                    ? !JDogoCompute.IsNumber(res.Value) || Math.Abs(JDogoCompute.ToDouble(res.Value!) - JDogoCompute.ToDouble(want)) > 1e-6 * Math.Max(1, Math.Abs(JDogoCompute.ToDouble(want)))
                                    : !JDogoCodec.ValueEquals(want, res.Value))
                            {
                                failures.Add($"{name}: got {Show(res.Value)}, want {Show(want)} on {expr}");
                            }
                        }
                        if (e.ContainsKey("matched_rows") && !JDogoCodec.ValueEquals(e.Get("matched_rows"), (long)res.MatchedRows))
                        {
                            failures.Add($"{name}: matched_rows {res.MatchedRows}, want {Show(e.Get("matched_rows"))}");
                        }
                        if (e.ContainsKey("row_refs") && !JDogoCodec.ValueEquals(e.Get("row_refs"), res.RowRefs.ToList()))
                        {
                            failures.Add($"{name}: row_refs {Show(res.RowRefs.ToList())}, want {Show(e.Get("row_refs"))}");
                        }
                        if (e.ContainsKey("row_refs_capped") && !Equals(e.Get("row_refs_capped"), res.RowRefsCapped))
                        {
                            failures.Add($"{name}: row_refs_capped {res.RowRefsCapped}");
                        }
                        break;
                    }
                case "check":
                    {
                        var status = JDogoCompute.Verify(ConformanceTests.Str(v, "expression"), ConformanceTests.Get(v, "data"), ConformanceTests.Get(v, "value"));
                        var want = ConformanceTests.Str(exp, "check_status");
                        if (!status.StartsWith(want, StringComparison.Ordinal))
                        {
                            failures.Add($"{name}: check gave '{status}', want '{want}'");
                        }
                        break;
                    }
                case "schema_card":
                    {
                        var card = JDogoCompute.SchemaCard(ConformanceTests.Get(v, "data"));
                        var want = ConformanceTests.Str(v, "expected_card");
                        if (!string.Equals(card, want, StringComparison.Ordinal))
                        {
                            failures.Add($"{name}: schema card\nwant {want}\ngot  {card}");
                        }
                        break;
                    }
                case "parse_answer":
                    {
                        var got = JDogoCompute.ParseAnswer(ConformanceTests.Str(v, "text"));
                        var want = ConformanceTests.Get(v, "expected_expression") as string;
                        if (!string.Equals(got, want, StringComparison.Ordinal))
                        {
                            failures.Add($"{name}: parsed '{got}', want '{want}'");
                        }
                        break;
                    }
                case "compute_question":
                    {
                        var got = JDogoCompute.QuestionForCompute(ConformanceTests.Str(v, "question"));
                        var want = ConformanceTests.Str(v, "expected_question");
                        if (!string.Equals(got, want, StringComparison.Ordinal))
                        {
                            failures.Add($"{name}: question '{got}', want '{want}'");
                        }
                        break;
                    }
                default:
                    failures.Add($"{name}: unknown case type");
                    break;
            }
            n++;
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {n} compute vectors failed:\n" + string.Join("\n", failures));
        Assert.Equal(vectors.Count, n);
        Assert.True(n >= 218, $"expected 218+ compute vectors, got {n}");
    }

    [Fact]
    public void InstructionsMatchTheSpec()
    {
        var checkedCount = 0;
        foreach (var c in ConformanceTests.Cases(ConformanceTests.Fixture("instruction_vectors.json"), "cases"))
        {
            var text = ConformanceTests.Str(c, "constant") switch
            {
                "COMPUTE_ROUTING_INSTRUCTION" => JDogoCompute.ComputeRoutingInstruction,
                "COMPUTE_INSTRUCTION" => JDogoCompute.ComputeInstruction,
                _ => null, // other SDKs' constants, such as the context-store instruction
            };
            if (text != null)
            {
                Assert.Equal(ConformanceTests.Str(c, "text"), text);
                checkedCount++;
            }
        }
        Assert.Equal(2, checkedCount);
    }

    private static List<object?> Rows(params object[] values) =>
        values.Select(v => (object?)JDogoObject.Of("v", v)).ToList();

    [Theory]
    [InlineData("sum(v)")]
    [InlineData("avg(v)")]
    [InlineData("min(v)")]
    [InlineData("max(v)")]
    [InlineData("median(v)")]
    public void NonFiniteValuesAreOutOfRange(string expr)
    {
        foreach (var bad in new object[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, float.NaN })
        {
            var res = JDogoCompute.Run(expr, Rows(1.0, bad));
            Assert.False(res.Ok, $"{expr} over {bad}");
            Assert.Contains("out of range", res.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void VerifyDoesNotPassNonFiniteValues()
    {
        Assert.StartsWith("not checked", JDogoCompute.Verify("sum(v)", Rows(1L, double.NaN), 1.0), StringComparison.Ordinal);
        Assert.StartsWith("not checked", JDogoCompute.Verify("avg(v)", Rows(1.0, double.PositiveInfinity), 1.0), StringComparison.Ordinal);
    }

    [Fact]
    public void SumReturnTypes()
    {
        Assert.Equal(4.0, JDogoCompute.Run("sum(v)", Rows(1.5, 2.5)).Value);
        Assert.Equal(0.3, JDogoCompute.Run("sum(v)", Rows(0.1, 0.2)).Value);
        Assert.Equal(10999999999999989L, JDogoCompute.Run("sum(v)", Rows(Enumerable.Repeat((object)999999999999999L, 11).ToArray())).Value);
        // a total whose double prints as other digits stays exact, as a BigInteger
        Assert.Equal(BigInteger.Pow(10, 30) * 2 + 1, JDogoCompute.Run("sum(v)", Rows(BigInteger.Pow(10, 30), BigInteger.Pow(10, 30) + 1)).Value);
        // a total a double prints exactly is a double, as in the other SDKs
        Assert.Equal(2e30, JDogoCompute.Run("sum(v)", Rows(BigInteger.Pow(10, 30), BigInteger.Pow(10, 30) + 1, -1L)).Value);
        Assert.Equal("10000000000000000.5", JDogoCompute.Run("sum(v)", Rows(1e16, 0.5)).Value);
        Assert.Equal(0.0, JDogoCompute.Run("sum(v)", new List<object?>()).Value);
        // other .NET number types add as written too
        Assert.Equal(0.6, JDogoCompute.Run("sum(v)", Rows(0.1m, 0.2f, 0.3)).Value);
    }

    [Fact]
    public void VerifyRecountsWholeSumsExactly()
    {
        var rows = Rows(Enumerable.Repeat((object)999999999999999L, 11).ToArray());
        var res = JDogoCompute.Run("sum(v)", rows);
        Assert.Equal("passed", JDogoCompute.Verify("sum(v)", rows, res.Value));
        Assert.Equal("passed", JDogoCompute.Verify("sum(v)", rows, new BigInteger(10999999999999989L)));
        Assert.StartsWith("mismatch", JDogoCompute.Verify("sum(v)", rows, 10999999999999988.0), StringComparison.Ordinal);
    }

    [Fact]
    public void Limits()
    {
        var longExpr = "count where " + string.Join(" and ", Enumerable.Repeat("active = true", 600));
        var res = JDogoCompute.Run(longExpr, new List<object?> { JDogoObject.Of("active", true) });
        Assert.False(res.Ok);
        Assert.Contains("Expression too long", res.Error, StringComparison.Ordinal);

        var deep = "count where " + new string('(', 33) + "active = true" + new string(')', 33);
        res = JDogoCompute.Run(deep, new List<object?> { JDogoObject.Of("active", true) });
        Assert.False(res.Ok);
        Assert.Contains("Expression nested too deeply", res.Error, StringComparison.Ordinal);

        Assert.False(JDogoCompute.Run("count", "not rows").Ok);
        Assert.False(JDogoCompute.Run(null, new List<object?>()).Ok);
    }

    [Fact]
    public void GroupScoresAndVerifyUseExactTotals()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            new() { ["team"] = "A", ["v"] = 100000000000000L },
            new() { ["team"] = "A", ["v"] = 0.001 },
            new() { ["team"] = "A", ["v"] = -100000000000000L },
            new() { ["team"] = "B", ["v"] = 0.0005 },
        };
        Assert.Equal("A", JDogoCompute.Run("top group by team with sum(v)", rows).Value);
        Assert.Equal("A", JDogoCompute.Run("bottom group by team with avg(v)", rows).Value);
        const string expr = "sum(v) where team = \"A\"";
        Assert.Equal(0.001, JDogoCompute.Run(expr, rows).Value);
        Assert.Equal("passed", JDogoCompute.Verify(expr, rows, 0.001));
        Assert.StartsWith("mismatch", JDogoCompute.Verify(expr, rows, 0L), StringComparison.Ordinal);
        Assert.Equal("passed", JDogoCompute.Verify("avg(v) where team = \"A\"", rows, 0.0003333333333333333));
    }

    [Fact]
    public void AcceptsPlainDictionariesAndOneRecord()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            new() { ["k"] = "a", ["n"] = 2 },
            new() { ["k"] = "b", ["n"] = 3 },
        };
        Assert.Equal(5.0, JDogoCompute.Run("sum(n)", rows).Value);
        Assert.Equal(1.0, JDogoCompute.Run("count where k = \"b\"", rows).Value);
        Assert.Equal(1.0, JDogoCompute.Run("count", JDogoObject.Of("k", "a")).Value);
    }

    [Fact]
    public void NeedRowsAndPrompts()
    {
        Assert.True(JDogoCompute.IsNeedRows("`NEED_ROWS`."));
        Assert.True(JDogoCompute.IsNeedRows("need_rows"));
        Assert.False(JDogoCompute.IsNeedRows("count"));
        Assert.False(JDogoCompute.IsNeedRows(null));
        Assert.Null(JDogoCompute.ParseAnswer("NEED_ROWS"));

        var data = JDogoCodec.FromJson("[{\"a\":1},{\"a\":2}]");
        var prompt = JDogoCompute.FormatComputePrompt("How many? Respond with only the number.", data);
        Assert.StartsWith(JDogoCompute.ComputeInstruction + "\n\nSchema:\nTable: 2 rows\n", prompt, StringComparison.Ordinal);
        Assert.EndsWith("\n\nQuestion: How many?", prompt, StringComparison.Ordinal);
        Assert.StartsWith(JDogoCompute.ComputeRoutingInstruction + "\n\nTable: 2 rows", JDogoCompute.FormatRoutingPrompt("q", data), StringComparison.Ordinal);

        Assert.True(JDogoCompute.IsGroupByQuery("top group by k with count"));
        Assert.True(JDogoCompute.IsGroupByQuery("median(a)"));
        Assert.False(JDogoCompute.IsGroupByQuery("count"));
        Assert.False(JDogoCompute.IsGroupByQuery("nonsense ("));
    }

    [Fact]
    public void ExactDecimalArithmetic()
    {
        Assert.Equal("0.3", ExactDecimal.Of(0.1).Add(ExactDecimal.Of(0.2)).ToPlain());
        Assert.Equal("-0.05", ExactDecimal.Parse("-5E-2").ToPlain());
        Assert.Equal("200", ExactDecimal.Parse("2E+2").ToPlain());
        Assert.Equal(1e308, ExactDecimal.Parse("2E+308").DivideToDouble(2));
        Assert.Equal(1.0 / 3, ExactDecimal.Of(1L).DivideToDouble(3));
        Assert.Equal(0.1.ToString("R", CultureInfo.InvariantCulture), ExactDecimal.Of(0.1).ToDouble().ToString("R", CultureInfo.InvariantCulture));
    }
}
