#pragma warning disable CS0618 // also exercises the 2.x names (Read, EncodeTyped), kept until 3.1
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace JDogo.Tests;

public class CodecTests
{
    private static JDogoObject O(params object?[] pairs) => JDogoObject.Of(pairs);

    private static List<object?> L(params object?[] items) => items.ToList();

    // Runs action on a new thread with a 1 MB stack and returns what it threw, or null.
    private static Exception? OnSmallStack(Action action)
    {
        Exception? thrown = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                thrown = e;
            }
        }, 1024 * 1024);
        thread.Start();
        thread.Join();
        return thrown;
    }

    private sealed record Item(string Sku, int Qty, float Price);

    private sealed record Order(int Id, List<Item> Items);

    public sealed record ReadmeOrder(int Id, string Status, double Total);

    [Fact]
    public void ReadmeQuickStart()
    {
        var orders = new[] { new ReadmeOrder(1001, "shipped", 20), new ReadmeOrder(1002, "pending", 25.5) };
        var text = JDogoCodec.Encode(orders);
        Assert.Equal("@Id,Status,Total\n1001,shipped,20\n1002,pending,25.5", text);
        Assert.Equal(orders, JDogoCodec.Deserialize<ReadmeOrder[]>(text));
        var rows = (List<object?>)JDogoCodec.Read(text)!;
        var first = (JDogoObject)rows[0]!;
        Assert.Equal(1001L, (long)first["Id"]!);
        Assert.Equal("shipped", (string?)first.Get("Status"));
        Assert.Null(first.Get("missing"));
        Assert.Equal(new[] { "Id", "Status", "Total" }, first.Select(p => p.Key));
    }

    [Fact]
    public void DotNetObjectsKeepDeclaredOrder()
    {
        var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var order = new Order(7, new List<Item> { new("A-1", 2, 0.1f), new("A-2", 1, 2.5f) });
        var text = JDogoCodec.Encode(JsonSerializer.SerializeToElement(order, opts));
        Assert.Equal("@=id,items[]{sku,qty,price}\n7,[A-1,2,.1;A-2,1,2.5]", text);
        var back = JDogoCodec.Deserialize<Order>(text, jsonOptions: opts);
        Assert.Equal("A-2", back!.Items[1].Sku);
        Assert.Equal(0.1f, back.Items[0].Price);

        // Without a naming policy, System.Text.Json keeps the property names.
        Assert.Equal("{Sku:A-1,Qty:2,Price:.1}", JDogoCodec.Encode(new Item("A-1", 2, 0.1f)));
        Assert.Equal("{a:1,b:2}", JDogoCodec.Encode(new { a = 1, b = 2 }));
    }

    [Fact]
    public void DotNetTypesAreAccepted()
    {
        var big = BigInteger.One << 63;
        Assert.Equal("[-1,2,3,4,5.5,9223372036854775808,18446744073709551615,x,.1]", JDogoCodec.EncodeValue(new object?[]
        {
            (sbyte)-1, (ushort)2, 3u, 4L, 5.5m, big, ulong.MaxValue, 'x', 0.1f,
        }));
        Assert.Equal("[1,2.5,-7,1e+21]", JDogoCodec.EncodeValue(new object[] { (byte)1, (Half)2.5, (short)-7, 1e21 }));
        Assert.Equal("{b:1,a:2}", JDogoCodec.Encode(new Dictionary<string, int> { ["b"] = 1, ["a"] = 2 }));
        Assert.Equal("{a:2,b:1}", JDogoCodec.Encode(new SortedDictionary<string, object> { ["b"] = 1, ["a"] = 2 }));
        Assert.Equal("{1:x}", JDogoCodec.Encode(new Dictionary<int, string> { [1] = "x" }));
        Assert.Equal("[1,2,3]", JDogoCodec.Encode(new HashSet<int> { 1, 2, 3 }));
        Assert.Equal("{a:[1,{b:~}]}", JDogoCodec.Encode(JsonNode.Parse("{\"a\":[1,{\"b\":null}]}")));
        using var doc = JsonDocument.Parse("[1.5,true]");
        Assert.Equal("[1.5,true]", JDogoCodec.Encode(doc));
        Assert.Equal("[170141183460469231731687303715884105727,1]", JDogoCodec.EncodeValue(new object[] { Int128.MaxValue, (UInt128)1 }));
        Assert.Equal("[3,4]", JDogoCodec.EncodeValue(new object[] { (nint)3, (nuint)4 }));
        Assert.Equal("\"2026-11-01T08:05:51Z\"", JDogoCodec.ToJson(JDogoCodec.FromJson(JDogoCodec.ToJson(new DateTime(2026, 11, 1, 8, 5, 51, DateTimeKind.Utc)))));
        var expando = new System.Dynamic.ExpandoObject() as IDictionary<string, object?>;
        expando["z"] = 1;
        expando["y"] = 2;
        Assert.Equal("{z:1,y:2}", JDogoCodec.Encode(expando));
        Assert.Throws<ArgumentException>(() => JDogoCodec.Encode(new Action(() => { })));
    }

    [Theory]
    [InlineData(5.0, "5")]
    [InlineData(-0.0, "0")]
    [InlineData(0.5, ".5")]
    [InlineData(-0.25, "-.25")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(1.5e300, "1.5e+300")]
    [InlineData(123456789012345.0, "123456789012345")]
    [InlineData(1e15, "1000000000000000")]
    [InlineData(0.000001, ".000001")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(123.456, "123.456")]
    [InlineData(-1.7976931348623157e308, "-1.7976931348623157e+308")]
    [InlineData(double.NaN, "null")]
    [InlineData(double.NegativeInfinity, "null")]
    public void CompactNumbers(double value, string want) => Assert.Equal(want, JDogoCodec.EncodeValue(value));

    [Fact]
    public void Numbers()
    {
        Assert.Equal("1180591620717411303424", JDogoCodec.EncodeValue(BigInteger.One << 70));
        Assert.Equal("[0.5,5.0,1.0E7,1.0E-4,-0.0,123.456,1.5E300]", JDogoCodec.EncodeReadable(L(0.5, 5.0, 1e7, 1e-4, -0.0, 123.456, 1.5e300)));
        var v = (List<object?>)JDogoCodec.Decode("[1e-400,9223372036854775808,-9223372036854775808,007,-0,.5,-.5e1,88.0]")!;
        Assert.Equal(0.0, v[0]);
        Assert.Equal(BigInteger.One << 63, v[1]);
        Assert.Equal(long.MinValue, v[2]);
        Assert.Equal(7L, v[3]);
        Assert.Equal(0L, v[4]);
        Assert.Equal(0.5, v[5]);
        Assert.Equal(-5.0, v[6]);
        Assert.IsType<double>(v[7]);
        var e = Assert.Throws<JDogoSyntaxException>(() => JDogoCodec.Decode("[1e999]"));
        Assert.Contains("number out of range", e.Message, StringComparison.Ordinal);
        Assert.Throws<JDogoSyntaxException>(() => JDogoCodec.Decode("{a:-1e400000}"));
    }

    public static IEnumerable<object[]> TrickyStrings() => new[]
    {
        "", " x", "x ", "true", "~", "^", "@x", "007", "1e5", "a,b", "[x]", "{a:1}", "line\nbreak", "\b\f\u0001",
        "é東😀", "a\\b", "\"q\"", "x=y", "$ref", "\ud83d", "\ude00x", "\u00a0", "a;b", "(x)", "-", ".5",
    }.Select(s => new object[] { s });

    [Theory]
    [MemberData(nameof(TrickyStrings))]
    public void StringsRoundTripInEveryMode(string s)
    {
        var rows = L(O("v", s), O("v", s), O("v", "other"));
        foreach (var text in new[]
        {
            JDogoCodec.Encode(rows), JDogoCodec.EncodeReadable(rows), JDogoCodec.EncodeValue(rows),
            JDogoCodec.Encode(rows, new EncodeOptions { TimeDeltas = true }), JDogoCodec.EncodeValue(s), JDogoCodec.Encode(O(s, s)),
        })
        {
            var back = JDogoCodec.Decode(text);
            var want = text == JDogoCodec.EncodeValue(s) ? (object?)s : text == JDogoCodec.Encode(O(s, s)) ? O(s, s) : rows;
            Assert.True(JDogoCodec.ValueEquals(want, back), $"{JDogoCodec.ToJson(s)}: {JDogoCodec.ToJson(text)} read back as {JDogoCodec.ToJson(back)}");
        }
    }

    [Fact]
    public void SurrogateEscapesStayUtf16()
    {
        Assert.Equal("😀 \ud83d x", JDogoCodec.Decode("\"\\ud83d\\ude00 \\ud83d x\""));
        Assert.Equal("\"\\ud83d\"", JDogoCodec.ToJson("\ud83d"));
    }

    [Fact]
    public void DittoAndDifferences()
    {
        string[] cities = { "Berlin", "Paris", "Rome" };
        var rows = new List<object?>();
        for (var i = 0; i < 7; i++)
        {
            rows.Add(O("id", 1000 + i, "city", cities[i % 3] + new string('x', i), "n", i >= 5 ? 7 : 42));
        }
        var text = JDogoCodec.Encode(rows);
        Assert.Equal("@id+,city,n\n1000,Berlin,42\n1,Parisx,^\n1,Romexx,^\n1,Berlinxxx,^\n1,Parisxxxx,^\n1,Romexxxxx,7\n1,Berlinxxxxxx,7", text);
        Assert.True(JDogoCodec.ValueEquals(rows, JDogoCodec.Decode(text)));
    }

    [Fact]
    public void TimeDeltas()
    {
        var rows = L(O("ts", "2026-11-01T08:05:51Z"), O("ts", "2026-11-01T08:06:01Z"), O("ts", "2026-11-01T09:00:00Z"));
        var text = JDogoCodec.Encode(rows, new EncodeOptions { TimeDeltas = true });
        Assert.Equal("@ts+t\n1793520351\n10\n3239", text);
        Assert.True(JDogoCodec.ValueEquals(rows, JDogoCodec.Decode(text)));
        Assert.True(JDogoCodec.ValueEquals(L(O("t", "0001-01-01T00:00:00.000Z"), O("t", "9999-12-31T23:59:59.999Z")),
            JDogoCodec.Decode("@t+t3\n-62135596800000\n315537897599999")));
        Assert.Throws<JDogoSyntaxException>(() => JDogoCodec.Decode("@t+t\n253402300800"));
    }

    [Fact]
    public void ErrorsAndLimits()
    {
        var syntax = Assert.Throws<JDogoSyntaxException>(() => JDogoCodec.Decode("@a,b\n1"));
        Assert.StartsWith("Invalid JDogo document at offset", syntax.Message, StringComparison.Ordinal);
        Assert.Equal(3, Assert.Throws<JDogoSyntaxException>(() => JDogoCodec.Decode("[1,")).Offset);
        Assert.Throws<JDogoLimitException>(() => JDogoCodec.Decode(new string('[', 65) + new string(']', 65)));
        Assert.Single((List<object?>)JDogoCodec.Decode(new string('[', 64) + new string(']', 64))!);
        Assert.Throws<JDogoLimitException>(() => JDogoCodec.Decode("[1,2,3]", new DecodeOptions { MaxCollection = 2 }));
        Assert.Throws<JDogoLimitException>(() => JDogoCodec.Decode("@a\n1\n2\n3", new DecodeOptions { MaxCollection = 2 }));
        Assert.Throws<JDogoLimitException>(() => JDogoCodec.Decode("[[1]]", new DecodeOptions { MaxDepth = 1 }));
        Assert.Throws<JDogoLimitException>(() => JDogoCodec.Read("@nulls[5]", new DecodeOptions { MaxCollection = 2 }));
        // With no depth limit, a full stack must still end as a limit error, not a crash. The decode runs on a thread
        // with a 1 MB stack: on a bigger stack 100,000 levels can fit, and the text then fails as unclosed instead.
        Assert.IsType<JDogoLimitException>(OnSmallStack(() => JDogoCodec.Decode(new string('[', 100_000), new DecodeOptions { MaxDepth = int.MaxValue })));
        object? deep = "x";
        for (var i = 0; i < 65; i++)
        {
            deep = L(deep);
        }
        Assert.Throws<JDogoLimitException>(() => JDogoCodec.Encode(deep));
        foreach (var bad in new[] { "[1,]", "[,1]", "{a:}", "{a:1,}", "@a,b\n1,2\n3", "@a@x\n1", "@a+\nx", "@a\n1\n", "\"x", "@=a\n1\n2", "@=a", "\"\\q\"", "\"\\u12\"" })
        {
            if (bad == "@a\n1\n")
            {
                Assert.NotNull(JDogoCodec.Decode(bad)); // a trailing line break is not a row
                continue;
            }
            Assert.ThrowsAny<JDogoException>(() => JDogoCodec.Decode(bad));
        }
        foreach (var bad in new[] { "[1,", "01", "1 2", "{\"a\":}", "[1,]", "{\"a\" 1}", "\"\\x\"", "nul", "-", "1.", "1e", "\"\u0001\"", "{a:1}" })
        {
            Assert.Throws<FormatException>(() => JDogoCodec.FromJson(bad));
        }
    }

    [Fact]
    public void EmptyAndWhitespaceReadAsNull()
    {
        foreach (var t in new[] { "", " ", "\n\r\n", "\uFEFF", "\t" })
        {
            Assert.Null(JDogoCodec.Read(t));
            Assert.Null(JDogoCodec.Decode(t));
        }
        Assert.Equal(1L, JDogoCodec.Read("\uFEFF1"));
    }

    [Fact]
    public void Typed()
    {
        Assert.Equal("!JDOGO/2 @mode TYPED\nnull", JDogoCodec.EncodeTyped(null));
        Assert.Equal("!JDOGO/2 @doc\n{a:1}", JDogoCodec.EncodeTyped(O("a", 1)));
        Assert.Null(JDogoCodec.Read("!JDOGO/2 @mode TYPED\nnull"));
        var v = JDogoCodec.Read("!JDOGO/2 @mode TYPED\n@fields id:int32,name:string\n1|Ana\n2|B\\|o");
        Assert.True(JDogoCodec.ValueEquals(L(O("id", 1, "name", "Ana"), O("id", 2, "name", "B|o")), v));
        Assert.True(JDogoCodec.ValueEquals(L(null, null), JDogoCodec.Read("!JDOGO/2 @mode TYPED\n@list nulls count=2")));
        Assert.True(JDogoCodec.ValueEquals(L(), JDogoCodec.Read("!JDOGO/2 @mode TYPED\n@list empty")));
        Assert.True(JDogoCodec.ValueEquals(L(1L, "x"), JDogoCodec.Read("!JDOGO/2 @mode TYPED\n@type list\n[1,x]")));
        Assert.True(JDogoCodec.ValueEquals(L(1L), JDogoCodec.Read("!JDOGO/2 @doc\r\n[1]")));
        Assert.Equal("x", JDogoCodec.Read("!JDOGO/2 @mode TYPED\nx"));
    }

    [Fact]
    public void LegacyText()
    {
        Assert.True(JDogoCodec.ValueEquals(O("a", 1, "b", "x|y"), JDogoCodec.Read("@a,b\n1|x\\|y")));
        Assert.True(JDogoCodec.ValueEquals(L(), JDogoCodec.Read("@empty[]")));
        Assert.True(JDogoCodec.ValueEquals(L(null, null, null), JDogoCodec.Read("@nulls[3]")));
        var rows = JDogoCodec.Read("@o,l\n{k=1,z}|[1,a\\nb]\nnull");
        Assert.True(JDogoCodec.ValueEquals(L(O("o", O("k", 1L, "z", null), "l", L(1L, "a\nb")), null), rows), JDogoCodec.ToJson(rows));
        Assert.Contains("number out of range", Assert.Throws<JDogoSyntaxException>(() => JDogoCodec.Read("@a,b\n1e999|x")).Message, StringComparison.Ordinal);
        Assert.Throws<JDogoSyntaxException>(() => JDogoCodec.Read("@a,b\n1,2,3"));
        Assert.Equal("1 2", JDogoCodec.Decode("1 2")); // bare text may hold spaces
        Assert.True(JDogoCodec.ValueEquals(L("1 2"), JDogoCodec.Decode("[1 2]")));
        Assert.True(JDogoCodec.ValueEquals(L(O("a", "[[,{]|"), O("a", "]")), JDogoCodec.Read("@a\n[[,{]|\n]|"))); // as the Go SDK reads it
    }

    [Fact]
    public void ObjectKeepsOrder()
    {
        var o = O("b", 1, "a", 2);
        o["b"] = 3;
        o.Set("c", null);
        Assert.Equal(new[] { "b", "a", "c" }, o.Keys);
        Assert.True(o.ContainsKey("c"));
        Assert.Equal(3, o.Count);
        Assert.Equal("{\"b\":3,\"a\":2,\"c\":null}", o.ToString());
        Assert.True(o.Remove("b"));
        Assert.False(o.Remove("b"));
        Assert.Equal(new object?[] { 2, null }, o.Values);
        Assert.Throws<ArgumentException>(() => o.Add("a", 1));
        Assert.Throws<KeyNotFoundException>(() => o["zz"]);
        Assert.Null(o.Get("zz"));
        var init = new JDogoObject { ["x"] = 1, ["y"] = 2 };
        IDictionary<string, object?> d = init;
        Assert.Equal(new[] { "x", "y" }, d.Keys);
        Assert.True(d.Contains(new KeyValuePair<string, object?>("x", 1)));
        var arr = new KeyValuePair<string, object?>[2];
        d.CopyTo(arr, 0);
        Assert.Equal("y", arr[1].Key);
        Assert.True(d.Remove(new KeyValuePair<string, object?>("x", 1)));
        Assert.False(d.IsReadOnly);
        IReadOnlyDictionary<string, object?> r = new JDogoObject(new[] { new KeyValuePair<string, object?>("k", 1), new KeyValuePair<string, object?>("k", 2) });
        Assert.Equal(new object?[] { 2 }, r.Values);
        Assert.Single(r.Keys);
        init.Clear();
        Assert.Empty(init);
        Assert.Throws<ArgumentException>(() => JDogoObject.Of("a"));
        Assert.Throws<ArgumentException>(() => JDogoObject.Of(1, 2));
    }

    [Fact]
    public void ValueEqualsComparesNumbersByValue()
    {
        var big = BigInteger.One << 63;
        Assert.True(JDogoCodec.ValueEquals(5, 5.0));
        Assert.False(JDogoCodec.ValueEquals(5, 5.5));
        Assert.True(JDogoCodec.ValueEquals(big, 9223372036854775808.0));
        Assert.False(JDogoCodec.ValueEquals(big, long.MaxValue));
        Assert.False(JDogoCodec.ValueEquals(double.NaN, double.NaN));
        Assert.False(JDogoCodec.ValueEquals(double.PositiveInfinity, big));
        Assert.False(JDogoCodec.ValueEquals("1", 1));
        Assert.True(JDogoCodec.ValueEquals(null, null));
        Assert.True(JDogoCodec.ValueEquals(L(1, "x"), L(1.0, "x")));
        Assert.False(JDogoCodec.ValueEquals(O("a", 1, "b", 2), O("b", 2, "a", 1)));
        Assert.False(JDogoCodec.ValueEquals(new Action(() => { }), 1));
    }

    // Column choices that match the Java codec byte for byte (expected strings are Java's own output): a letter
    // before a prefix digit is one UTF-16 unit (never half of 𝐀), the digit is any Unicode Nd ('٣', not '²'), a
    // no-break space is not whitespace, and a non-empty value costs at least one token.
    [Theory]
    [InlineData(new[] { "𝐀1", "𝐀2", "𝐀3" }, "@c\n𝐀1\n𝐀2\n𝐀3")]
    [InlineData(new[] { "ab٣", "ab٤", "ab٥" }, "@c^ab\n٣\n٤\n٥")]
    [InlineData(new[] { "xé²1", "xé²2", "xé²3" }, "@c\nxé²1\nxé²2\nxé²3")]
    [InlineData(new[] { "é-", "é-", "é-\u00a0" }, "@c^é-\n\"\"\n\"\"\n\u00a0")]
    [InlineData(new[] { " é_", " é_", " ", " " }, "@c@\" é_\";\" \"\n0\n0\n1\n1")]
    public void ColumnChoicesMatchJava(string[] col, string want)
    {
        var rows = col.Select(c => (object?)O("c", c)).ToList();
        var got = JDogoCodec.Encode(rows);
        Assert.Equal(want, got);
        Assert.Equal(JDogoCodec.ToJson(rows), JDogoCodec.ToJson(JDogoCodec.Decode(got)));
    }

    [Fact]
    public void ReadableOptions()
    {
        // Expected strings are the Go SDK's output.
        var rows = Enumerable.Range(0, 4).Select(i => (object?)O("id", i, "email", "u" + (char)('a' + i) + "x@company.internal")).ToList();
        Assert.Equal("@id,email$@company.internal\n0,uax\n1,ubx\n2,ucx\n3,udx", JDogoCodec.EncodeReadable(rows));
        Assert.Equal("@id,email\n0,uax@company.internal\n1,ubx@company.internal\n2,ucx@company.internal\n3,udx@company.internal",
            JDogoCodec.EncodeReadable(rows, new ReadableOptions { Question = "Who is uax@company.internal?" }));
        var sparse = Enumerable.Range(0, 3).Select(i => (object?)O("id", i, "f" + i, "v", "g" + i, 1, "h" + i, 2)).ToList();
        Assert.StartsWith("@:id\n0 f0=v g0=1 h0=2", JDogoCodec.EncodeReadable(sparse), StringComparison.Ordinal);
        Assert.StartsWith("@id,", JDogoCodec.EncodeReadable(sparse, new ReadableOptions { DenseRows = true }), StringComparison.Ordinal);
        Assert.True(JDogoCodec.ValueEquals(sparse, JDogoCodec.Decode(JDogoCodec.EncodeReadable(sparse))));
    }

    [Fact]
    public void JsonBridge()
    {
        var v = JDogoCodec.FromJson(" {\"b\":[1,2.5,\"x\\n\\u00e9\\/\",true,false,null,-0,1e2,123456789012345678901234567890],\"a\":{}} ");
        Assert.Equal("{\"b\":[1,2.5,\"x\\né/\",true,false,null,0,100,123456789012345678901234567890],\"a\":{}}", JDogoCodec.ToJson(v));
        Assert.Equal("[null,null,\"\\u0001\\b\\f\\t\\r\"]", JDogoCodec.ToJson(L(double.NaN, double.PositiveInfinity, "\u0001\b\f\t\r")));
        Assert.Equal("[]", JDogoCodec.ToJson(JDogoCodec.FromJson("[ ]")));
        Assert.Throws<FormatException>(() => JDogoCodec.FromJson(new string('[', 1002) + new string(']', 1002)));
        Assert.Throws<FormatException>(() => JDogoCodec.FromJson("1e999"));
        Assert.Equal("2.3.2", JDogoCodec.SpecVersion);
    }
}

public class BigValueTests
{
    [Fact]
    public void IntegersThatFitALongAreLongs()
    {
        // `cond ? (long)x : x` typed the whole expression as BigInteger, so a small BigInteger, Int128 or UInt128 stayed
        // a BigInteger instead of the one representation a fitting integer has (a long).
        Assert.IsType<long>(Values.BigValue(new BigInteger(5)));
        Assert.IsType<long>(Values.Normalize(new BigInteger(-7), 0, 100));
        Assert.IsType<long>(Values.Normalize((Int128)42, 0, 100));
        Assert.IsType<long>(Values.Normalize((UInt128)42, 0, 100));
        Assert.IsType<BigInteger>(Values.BigValue(BigInteger.Pow(10, 20)));
        Assert.Equal(5L, Values.BigValue(new BigInteger(5)));
    }
}
