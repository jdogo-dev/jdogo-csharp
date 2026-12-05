using System.Numerics;
using Xunit;

namespace JDogo.Tests;

// Every shared vector in jdogo-spec/fixtures that applies to the codec. A case one SDK fails is a bug in that SDK
// or in the spec, never something to skip. The fixtures come from the 'spec' git submodule, or from the directory
// JDOGO_SPEC_DIR names. They are read with the SDK's own JSON reader, which keeps key order and big integers.
public class ConformanceTests
{
    internal static string SpecDir()
    {
        var env = Environment.GetEnvironmentVariable("JDOGO_SPEC_DIR");
        if (!string.IsNullOrEmpty(env))
        {
            return env;
        }
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "spec");
            if (Directory.Exists(Path.Combine(candidate, "fixtures")))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("spec/fixtures not found: run 'git submodule update --init' or set JDOGO_SPEC_DIR");
    }

    internal static object? Fixture(string name) =>
        JDogoCodec.FromJson(File.ReadAllText(Path.Combine(SpecDir(), "fixtures", name)));

    internal static object? Get(object? v, string key) => ((JDogoObject)v!).Get(key);

    internal static string Str(object? v, string key) => Get(v, key) as string ?? "";

    internal static List<object?> Cases(object? v, string? key = null) => (List<object?>)(key == null ? v : Get(v, key))!;

    private static object? MustDecode(string id, string text)
    {
        try
        {
            return JDogoCodec.Decode(text);
        }
        catch (JDogoException e)
        {
            throw new Xunit.Sdk.XunitException($"{id}: decode: {e.Message}");
        }
    }

    private static void CheckEqual(List<string> failures, string id, object? want, object? got)
    {
        if (!JDogoCodec.ValueEquals(want, got))
        {
            failures.Add($"{id}:\nwant {Clip(JDogoCodec.ToJson(want))}\ngot  {Clip(JDogoCodec.ToJson(got))}");
        }
    }

    private static void CheckBytes(List<string> failures, string id, string want, string got)
    {
        if (!string.Equals(want, got, StringComparison.Ordinal))
        {
            failures.Add($"{id}: bytes differ\nwant {Clip(JDogoCodec.ToJson(want))}\ngot  {Clip(JDogoCodec.ToJson(got))}");
        }
    }

    private static string Clip(string s) => s.Length > 300 ? s[..300] + "..." : s;

    private static void AssertNone(List<string> failures) =>
        Assert.True(failures.Count == 0, $"{failures.Count} failures:\n" + string.Join("\n\n", failures.Take(20)));

    [Fact]
    public void EncodeVectors()
    {
        var vectors = Cases(Fixture("conformance_encode_vectors.json"));
        Assert.True(vectors.Count >= 200, $"expected 200+ vectors, got {vectors.Count}");
        var failures = new List<string>();
        var variants = 0;
        foreach (var vec in vectors)
        {
            var id = Get(vec, "id")?.ToString() ?? "";
            var data = Get(vec, "data");
            CheckBytes(failures, id + " (compact)", Str(vec, "compact"), JDogoCodec.Encode(data));
            CheckEqual(failures, id + " (decode compact)", data, MustDecode(id, Str(vec, "compact")));
            foreach (var variant in Cases(vec, "variants"))
            {
                variants++;
                var question = Get(variant, "question") as string;
                var readable = JDogoCodec.EncodeReadable(data, new ReadableOptions { Question = question });
                CheckBytes(failures, $"{id} (readable, question {question})", Str(variant, "legible_keys"), readable);
                var dense = JDogoCodec.EncodeReadable(data, new ReadableOptions { Question = question, DenseRows = true });
                CheckBytes(failures, $"{id} (dense, question {question})", Str(variant, "dense"), dense);
                CheckEqual(failures, id + " (decode readable)", data, MustDecode(id, Str(variant, "legible_keys")));
            }
        }
        Assert.True(variants >= 250, $"expected 250+ variants, got {variants}");
        AssertNone(failures);
    }

    [Fact]
    public void ConformanceRoundTrip()
    {
        var failures = new List<string>();
        foreach (var vec in Cases(Fixture("conformance_tests.json")))
        {
            var id = Get(vec, "id")?.ToString() ?? "";
            var data = Get(vec, "data");
            CheckEqual(failures, id, data, MustDecode(id, JDogoCodec.Encode(data)));
            CheckEqual(failures, id + " (typed)", data, JDogoCodec.Decode(JDogoCodec.Encode(data, new EncodeOptions { Mode = JDogoMode.Typed })));
        }
        AssertNone(failures);
    }

    [Fact]
    public void WireVectors()
    {
        var failures = new List<string>();
        foreach (var vec in Cases(Fixture("conformance_wire_vectors.json")))
        {
            var id = Get(vec, "id")?.ToString() ?? "";
            CheckEqual(failures, id, Get(vec, "data"), MustDecode(id, Str(vec, "wire")));
        }
        AssertNone(failures);
    }

    [Fact]
    public void ValueVectors()
    {
        var f = Fixture("value_vectors.json");
        var failures = new List<string>();
        foreach (var c in Cases(f, "standalone"))
        {
            var name = Str(c, "name");
            var got = JDogoCodec.EncodeValue(Get(c, "value"));
            CheckBytes(failures, name, Str(c, "standalone"), got);
            CheckEqual(failures, name + " (read back)", Get(c, "value"), MustDecode(name, got));
        }
        foreach (var c in Cases(f, "decode"))
        {
            CheckEqual(failures, Str(c, "name"), Get(c, "expected"), MustDecode(Str(c, "name"), Str(c, "text")));
        }
        AssertNone(failures);
    }

    // {"$num": "NaN"} and the like become the doubles JSON cannot hold.
    private static object? Special(object? v)
    {
        switch (v)
        {
            case List<object?> x:
                return x.Select(Special).ToList();
            case JDogoObject x:
                if (x.Count == 1 && x.ContainsKey("$num"))
                {
                    switch (Str(x, "$num"))
                    {
                        case "NaN":
                            return double.NaN;
                        case "Infinity":
                            return double.PositiveInfinity;
                        case "-Infinity":
                            return double.NegativeInfinity;
                    }
                }
                var o = new JDogoObject();
                foreach (var (k, val) in x)
                {
                    o.Set(k, Special(val));
                }
                return o;
        }
        return v;
    }

    [Fact]
    public void NumberVectors()
    {
        var f = Fixture("number_vectors.json");
        var failures = new List<string>();
        foreach (var c in Cases(f, "encode"))
        {
            CheckBytes(failures, Str(c, "name"), Str(c, "expected"), JDogoCodec.Encode(Special(Get(c, "value"))));
        }
        foreach (var c in Cases(f, "decode"))
        {
            var name = Str(c, "name");
            object? got = null;
            Exception? err = null;
            try
            {
                got = JDogoCodec.Decode(Str(c, "text"));
            }
            catch (JDogoException e)
            {
                err = e;
            }
            if (Get(c, "error") != null)
            {
                if (err == null || !err.Message.Contains(Str(c, "error"), StringComparison.Ordinal))
                {
                    failures.Add($"{name}: want error {Str(c, "error")}, got {err?.Message ?? JDogoCodec.ToJson(got)}");
                }
            }
            else if (Get(c, "exact") != null)
            {
                if (got is not BigInteger b || b.ToString() != Str(c, "exact"))
                {
                    failures.Add($"{name}: want exactly {Str(c, "exact")}, got {got} ({err?.Message})");
                }
            }
            else if (err != null || !JDogoCodec.ValueEquals(Get(c, "equals"), got))
            {
                failures.Add($"{name}: want {JDogoCodec.ToJson(Get(c, "equals"))}, got {JDogoCodec.ToJson(got)} ({err?.Message})");
            }
        }
        AssertNone(failures);
    }

    [Fact]
    public void ReadVectors()
    {
        var failures = new List<string>();
        foreach (var c in Cases(Fixture("read_vectors.json"), "cases"))
        {
            ExpectRead(failures, c, Get(c, "expected") is "error");
        }
        AssertNone(failures);
    }

    private static void ExpectRead(List<string> failures, object? c, bool wantError)
    {
        var name = Str(c, "name");
        try
        {
            var got = JDogoCodec.Decode(Str(c, "text"));
            if (wantError)
            {
                failures.Add($"{name}: want an error, got {JDogoCodec.ToJson(got)}");
            }
            else
            {
                CheckEqual(failures, name, Get(c, "expected"), got);
            }
        }
        catch (JDogoException e)
        {
            if (!wantError)
            {
                failures.Add($"{name}: {e.Message}");
            }
        }
    }

    [Fact]
    public void TimeVectors()
    {
        var f = Fixture("time_vectors.json");
        var failures = new List<string>();
        foreach (var c in Cases(f, "encode"))
        {
            var name = Str(c, "name");
            var got = JDogoCodec.Encode(Get(c, "value"), new EncodeOptions { TimeDeltas = true });
            CheckBytes(failures, name, Str(c, "expected"), got);
            CheckEqual(failures, name + " (decode)", Get(c, "value"), MustDecode(name, got));
            var plain = JDogoCodec.Encode(Get(c, "value"));
            if (plain.Contains("+t", StringComparison.Ordinal))
            {
                failures.Add($"{name}: time columns written without the option: {plain}");
            }
        }
        foreach (var c in Cases(f, "decode"))
        {
            CheckEqual(failures, Str(c, "name"), Get(c, "expected"), MustDecode(Str(c, "name"), Str(c, "text")));
        }
        foreach (var c in Cases(f, "invalid"))
        {
            var name = Str(c, "name");
            try
            {
                failures.Add($"{name}: want an error, got {JDogoCodec.ToJson(JDogoCodec.Decode(Str(c, "text")))}");
            }
            catch (JDogoException e)
            {
                var want = Str(c, "error");
                if (want.Length > 0 && !e.Message.Contains(want, StringComparison.Ordinal))
                {
                    failures.Add($"{name}: want error containing {want}, got {e.Message}");
                }
            }
        }
        AssertNone(failures);
    }

    // Spec 2.3.1 section 7: each value written by the named writer gives the expected bytes and reads back with the
    // default reader as the same value; each decode text reads as expected.
    [Fact]
    public void RoundTripVectors()
    {
        var f = Fixture("round_trip_vectors.json");
        var encode = Cases(f, "encode");
        var decode = Cases(f, "decode");
        Assert.True(encode.Count >= 13 && decode.Count >= 3, $"{encode.Count} encode, {decode.Count} decode cases");
        var failures = new List<string>();
        foreach (var c in encode)
        {
            var name = Str(c, "name");
            var value = Get(c, "value");
            var mode = Str(c, "mode");
            var got = mode switch
            {
                "compact" => JDogoCodec.Encode(value),
                "readable" => JDogoCodec.EncodeReadable(value),
                "value" => JDogoCodec.EncodeValue(value),
                _ => throw new InvalidOperationException($"{name}: unknown mode {mode}"),
            };
            CheckBytes(failures, $"{name} ({mode})", Str(c, "expected"), got);
            try
            {
                CheckEqual(failures, name + " (read back)", value, JDogoCodec.Decode(got));
            }
            catch (JDogoException e)
            {
                failures.Add($"{name} (read back): {e.Message}");
            }
        }
        foreach (var c in decode)
        {
            ExpectRead(failures, c, false);
        }
        AssertNone(failures);
    }

    // The shared reader edge cases (spec fixtures/read_edge_cases.json: 1.x text, escapes, every document kind,
    // CRLF, malformed input), then testdata/read_edge_cases_extra.json: cases where the spec leaves the result open
    // and this SDK reads as Python and TypeScript do (typed text, 1.x details, 1e-400).
    [Fact]
    public void ReadEdgeCases()
    {
        var shared = Cases(Fixture("read_edge_cases.json"), "cases");
        var extra = Cases(JDogoCodec.FromJson(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", "read_edge_cases_extra.json"))), "cases");
        Assert.Equal(63, shared.Count);
        Assert.Equal(17, extra.Count);
        var failures = new List<string>();
        foreach (var c in shared.Concat(extra))
        {
            ExpectRead(failures, c, Get(c, "error") is true);
        }
        AssertNone(failures);
    }
}
