using Xunit;
using static JDogo.Tests.ConformanceTests;

namespace JDogo.Tests;

// Spec 2.3.2 section 8: the expansion limit (expansion_vectors.json), and decimals a double cannot hold.
public class ExpansionTests
{
    private static string TextOf(object? c)
    {
        var text = Str(c, "text");
        if (Get(c, "repeat") is JDogoObject rep)
        {
            text += string.Concat(Enumerable.Repeat("\n" + (string)rep.Get("line")!, (int)(long)rep.Get("count")!));
        }
        return text;
    }

    [Fact]
    public void EveryExpansionVector()
    {
        var cases = Cases(Fixture("expansion_vectors.json"), "cases");
        Assert.True(cases.Count >= 30);
        foreach (var c in cases)
        {
            var name = Str(c, "name");
            var limit = Get(c, "options") is JDogoObject o ? (long)o.Get("maxExpansion")! : JDogoCodec.MaxExpansion;
            var opts = new DecodeOptions { MaxExpansion = limit };
            if (((JDogoObject)c!).TryGetValue("expected", out var expected))
            {
                Assert.True(JDogoCodec.ValueEquals(expected, JDogoCodec.Decode(TextOf(c), opts)), name);
            }
            else
            {
                var e = Assert.Throws<JDogoLimitException>(() => JDogoCodec.Decode(TextOf(c), opts));
                Assert.Contains("expansion", e.Message);
            }
        }
    }

    [Fact]
    public void RaisingTheCollectionLimitReadsLargeTables()
    {
        var big = "@a" + string.Concat(Enumerable.Repeat("\n1", 150_000));
        Assert.Throws<JDogoLimitException>(() => JDogoCodec.Decode(big));
        var rows = (List<object?>)JDogoCodec.Decode(big, new DecodeOptions { MaxCollection = 200_000 })!;
        Assert.Equal(150_000, rows.Count);
    }

    [Fact]
    public void DecimalsADoubleWouldRoundAreRefused()
    {
        Assert.Equal("{x:1.1}", JDogoCodec.Encode(new Dictionary<string, object> { ["x"] = 1.10m }));
        Assert.Equal("{x:.3}", JDogoCodec.Encode(new Dictionary<string, object> { ["x"] = 0.1m + 0.2m }));
        Assert.Equal("{x:79228162514264337593543950335}", JDogoCodec.Encode(new Dictionary<string, object> { ["x"] = decimal.MaxValue }));
        var e = Assert.Throws<ArgumentException>(() => JDogoCodec.Encode(new Dictionary<string, object> { ["x"] = 12345678901234567.891m }));
        Assert.Contains("12345678901234567.891", e.Message);
    }
}
