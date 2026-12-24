using Xunit;

namespace JDogo.Tests;

// The full-data compute prompt against prompts written by Python's format_compute_prompt(question, data,
// view="full") (testdata/compute_full_view.json).
public class ComputeFullViewTests
{
    [Fact]
    public void FullViewMatchesPython()
    {
        var doc = JDogoCodec.FromJson(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", "compute_full_view.json")));
        var cases = ConformanceTests.Cases(doc, "cases");
        Assert.NotEmpty(cases);
        var failures = new List<string>();
        foreach (var c in cases)
        {
            var got = JDogoCompute.FormatComputePrompt(ConformanceTests.Str(c, "question"), ConformanceTests.Get(c, "data"), ComputeView.Full);
            var want = ConformanceTests.Str(c, "expected");
            if (got != want)
            {
                failures.Add($"{ConformanceTests.Str(c, "name")}:\n got: {got}\nwant: {want}");
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    [Fact]
    public void FullViewShowsTheDataInsteadOfTheSchemaCard()
    {
        var rows = new List<object?>
        {
            new Dictionary<string, object?> { ["id"] = 1, ["status"] = "SHIPPED" },
            new Dictionary<string, object?> { ["id"] = 2, ["status"] = "PENDING" },
        };
        var got = JDogoCompute.FormatComputePrompt("How many orders shipped? Respond with only the number.", rows, ComputeView.Full);
        Assert.Equal(
            JDogoCompute.ComputeInstruction + "\n\n"
            + "Data is a CSV table of all 2 rows (the complete result; nothing was left out): the first line (after '@') names the columns, then one row per line.\n\n"
            + "Data (2 rows):\n@id,status\n1,SHIPPED\n2,PENDING\n\n"
            + "Question: How many orders shipped?",
            got);
        Assert.DoesNotContain("Schema:", got, StringComparison.Ordinal);
        Assert.Equal(JDogoCompute.FormatComputePrompt("q", rows), JDogoCompute.FormatComputePrompt("q", rows, ComputeView.Schema));
        Assert.Throws<ArgumentOutOfRangeException>(() => JDogoCompute.FormatComputePrompt("q", rows, (ComputeView)7));
    }

    [Fact]
    public void FullViewReportsWhatTheEncoderRejects()
    {
        object? v = 1;
        for (var i = 0; i <= JDogoCodec.MaxDepth; i++)
        {
            v = new List<object?> { v };
        }
        Assert.ThrowsAny<Exception>(() => JDogoCompute.FormatComputePrompt("q", v, ComputeView.Full));
    }

    [Theory]
    [InlineData("@a[b\n1")]
    [InlineData("@a?b\n1")]
    [InlineData("@a{b\n1")]
    [InlineData("@a}\n1")]
    [InlineData("@\"a\n1")]
    [InlineData("@a+b\n1")]
    public void BadHeadersGetTheConciseInstruction(string payload) =>
        Assert.Equal(FullView.Concise, FullView.InstructionFor(payload));

    [Fact]
    public void DictionaryHeaderGetsTheDictionaryInstruction() =>
        Assert.Equal(FullView.Dict, FullView.InstructionFor("@a;b\n1"));
}
