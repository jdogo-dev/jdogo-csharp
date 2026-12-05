using Xunit;

namespace JDogo.Tests;

// The shared 3.0 API vectors (spec fixtures/api_vectors.json): the same encode and decode results in every
// JDogo SDK.
public class ApiVectorsTests
{
    private static readonly Dictionary<string, JDogoMode> Modes = new()
    {
        ["compact"] = JDogoMode.Compact,
        ["readable"] = JDogoMode.Readable,
        ["typed"] = JDogoMode.Typed,
    };

    private static List<object?> Section(string name)
    {
        var cases = ConformanceTests.Cases(ConformanceTests.Fixture("api_vectors.json"), name);
        Assert.NotEmpty(cases);
        return cases;
    }

    private static EncodeOptions Options(object? c) => new()
    {
        // An unknown mode such as "v1" becomes an undefined enum value, which Encode refuses.
        Mode = Modes.TryGetValue(ConformanceTests.Str(c, "mode"), out var m) ? m : (JDogoMode)99,
        TimeDeltas = ConformanceTests.Get(c, "timeDeltas") is true,
    };

    private static void AssertKind(string name, string kind, Exception e)
    {
        var ok = kind switch
        {
            "decode" => e is JDogoSyntaxException,
            "limit" => e is JDogoLimitException,
            "argument" => e is ArgumentException,
            _ => false,
        };
        Assert.True(ok, $"{name}: want a {kind} error, got {e.GetType().Name}: {e.Message}");
    }

    [Fact]
    public void Encode()
    {
        foreach (var c in Section("encode"))
        {
            var name = ConformanceTests.Str(c, "name");
            var value = ConformanceTests.Get(c, "value");
            var text = JDogoCodec.Encode(value, Options(c));
            Assert.True(text == ConformanceTests.Str(c, "expected"), $"{name}:\n got {text}\nwant {ConformanceTests.Str(c, "expected")}");
            Assert.True(JDogoCodec.ValueEquals(value, JDogoCodec.Decode(text)), $"{name}: decode");
        }
    }

    [Fact]
    public void EncodeErrors()
    {
        foreach (var c in Section("encodeErrors"))
        {
            var name = ConformanceTests.Str(c, "name");
            var value = ConformanceTests.Get(c, "value");
            if (ConformanceTests.Get(c, "nest") is long n)
            {
                object? x = 1L;
                for (var i = 0; i < n; i++)
                {
                    x = new List<object?> { x };
                }
                value = x;
            }
            var e = Record.Exception(() => JDogoCodec.Encode(value, Options(c)));
            Assert.True(e != null, $"{name}: want an error");
            AssertKind(name, ConformanceTests.Str(c, "error"), e!);
        }
    }

    [Fact]
    public void Decode()
    {
        foreach (var c in Section("decode"))
        {
            var name = ConformanceTests.Str(c, "name");
            var got = JDogoCodec.Decode(ConformanceTests.Str(c, "text"));
            Assert.True(JDogoCodec.ValueEquals(ConformanceTests.Get(c, "expected"), got), $"{name}: got {JDogoCodec.ToJson(got)}");
        }
    }

    [Fact]
    public void DecodeErrors()
    {
        foreach (var c in Section("decodeErrors"))
        {
            var name = ConformanceTests.Str(c, "name");
            var e = Record.Exception(() => JDogoCodec.Decode(ConformanceTests.Str(c, "text")));
            Assert.True(e != null, $"{name}: want an error");
            AssertKind(name, ConformanceTests.Str(c, "error"), e!);
            Assert.IsAssignableFrom<JDogoException>(e);
        }
    }

    [Fact]
    public void DocumentOnlyKeepsThe2xDecode()
    {
        var typed = JDogoCodec.Encode(JDogoCodec.FromJson("{\"a\":1}"), new EncodeOptions { Mode = JDogoMode.Typed });
        var strict = new DecodeOptions { DocumentOnly = true };
        foreach (var text in new[] { typed, "@id,name\n1|Ana", "@" })
        {
            JDogoCodec.Decode(text);
            Assert.Throws<JDogoSyntaxException>(() => JDogoCodec.Decode(text, strict));
        }
        Assert.True(JDogoCodec.ValueEquals(JDogoCodec.FromJson("[{\"id\":1}]"), JDogoCodec.Decode("@id\n1", strict)));
    }
}
