using System.Numerics;
using Xunit;

namespace JDogo.Tests;

// Seeded random values aimed at the format's edges: every encoder's output must read back as the same value, and
// no text a mutation produces may make a reader fail with anything but its own errors.
public class RandomRoundTripTests
{
    private static readonly string[] Tricky =
    {
        "true", "false", "null", "~", "^", "007", "1e5", ".5", "-0", "0", "1.0", "-1", "+1", "NaN", "", " ", "  x  ",
        "a b", "ORD-0001", "SKU-100", "x,y", "é", "東京", "١٢٣", "😀", "\u0000", "\u001f", "\"quoted\"", "a\\b", "@id",
        "$ref", "=x", "x=", "-", ".", "e", "1e", "1.", "[a]", "{a:1}", "(x)", "a;b", "line\nbreak", "tab\there",
        "2026-11-01T08:05:51Z", "2026-11-01T08:05:51.123Z", "user_77", " x", "𝐀1", "\r\n",
        "﻿x", "!JDOGO/2 @doc", "ORD-~1", "ORD-^", "ORD-^x", // spec 2.3.1 rules 7.2 and 7.3
    };

    private const string Alphabet = ",;[]{}()\"\\\n\r\t~^@$+=:?#|/' abcXYZ019-_.é東😀";

    private static readonly string[] Runes = EnumerateRunes(Alphabet);

    private static string[] EnumerateRunes(string s) => s.EnumerateRunes().Select(r => r.ToString()).ToArray();

    private static string Str(Random r)
    {
        if (r.NextDouble() < 0.4)
        {
            return Tricky[r.Next(Tricky.Length)];
        }
        return string.Concat(Enumerable.Range(0, r.Next(10)).Select(_ => Runes[r.Next(Runes.Length)]));
    }

    private static object? Scalar(Random r) => r.Next(9) switch
    {
        0 => null,
        1 => r.Next(2) == 0,
        2 => (long)(r.Next(200) - 50),
        3 => new long[] { 1L << 31, long.MinValue, long.MaxValue, 9007199254740993 }[r.Next(4)],
        4 => BigInteger.Parse("1234567890123456789012345") * (r.Next(2) == 0 ? 1 : -1),
        5 => new[] { 0.5, -0.25, 1e21, 1e-7, 5.0, 123.456, 1e300, -0.0 }[r.Next(8)],
        6 => r.NextDouble() * 1000,
        _ => Str(r),
    };

    internal static object? RandomValue(Random r, int depth)
    {
        var k = depth > 3 ? 0 : r.Next(10);
        if (k < 4)
        {
            return Scalar(r);
        }
        if (k < 7)
        {
            return Table(r, depth);
        }
        if (k == 7)
        {
            return Enumerable.Range(0, r.Next(4)).Select(_ => RandomValue(r, depth + 1)).ToList();
        }
        var o = new JDogoObject();
        for (var i = r.Next(4); i > 0; i--)
        {
            o.Set(Str(r), RandomValue(r, depth + 1));
        }
        return o;
    }

    // Rows that share columns, with constants, prefixes, sequences, nulls and missing cells.
    private static List<object?> Table(Random r, int depth)
    {
        var n = 1 + r.Next(8);
        var cols = Enumerable.Range(0, 1 + r.Next(4)).Select(_ => Str(r)).ToList();
        var styles = cols.Select(_ => r.Next(6)).ToList();
        var rows = new List<object?>();
        for (var row = 0; row < n; row++)
        {
            var o = new JDogoObject();
            for (var c = 0; c < cols.Count; c++)
            {
                if (r.NextDouble() <= 0.1)
                {
                    continue;
                }
                o.Set(cols[c], styles[c] switch
                {
                    0 => $"ORD-{1000 + row}",
                    1 => (long)(1000 + row * 3),
                    2 => "same",
                    3 => r.Next(2) == 0 ? "a" : "b",
                    4 when depth < 2 => RandomValue(r, depth + 1),
                    _ => Scalar(r),
                });
            }
            rows.Add(o);
        }
        return rows;
    }

    [Fact]
    public void RandomValuesRoundTripInEveryMode()
    {
        var r = new Random(1);
        var failures = new List<string>();
        for (var i = 0; i < 3000; i++)
        {
            var v = RandomValue(r, 0);
            foreach (var text in new[]
            {
                JDogoCodec.Encode(v),
                JDogoCodec.Encode(v, new EncodeOptions { TimeDeltas = true }),
                JDogoCodec.EncodeReadable(v),
                JDogoCodec.EncodeReadable(v, new ReadableOptions { DenseRows = true, Question = "Is ORD-1003 here?" }),
                JDogoCodec.Encode(v, new EncodeOptions { Mode = JDogoMode.Typed }),
                JDogoCodec.EncodeValue(v),
            })
            {
                object? back;
                try
                {
                    back = JDogoCodec.Decode(text);
                }
                catch (JDogoException e)
                {
                    failures.Add($"value {JDogoCodec.ToJson(v)}\nwritten {JDogoCodec.ToJson(text)}\nerror {e.Message}");
                    continue;
                }
                if (!JDogoCodec.ValueEquals(v, back))
                {
                    failures.Add($"value {JDogoCodec.ToJson(v)}\nwritten {JDogoCodec.ToJson(text)}\nread {JDogoCodec.ToJson(back)}");
                }
            }
        }
        Assert.True(failures.Count == 0, $"{failures.Count} failures:\n" + string.Join("\n\n", failures.Take(5)));
    }

    // Mutated documents: a reader may refuse them, but only with its own errors, and whatever it accepts the
    // encoders write back to text that reads as the same value.
    [Fact]
    public void MutatedTextNeverCrashesTheReaders()
    {
        var r = new Random(7);
        const string Noise = ",;[]{}()\"\\\n\r\t~^@$+=:?|!-.0123456789 aéT😀";
        var failures = new List<string>();
        for (var i = 0; i < 4000; i++)
        {
            var v = RandomValue(r, 0);
            var text = (r.Next(3) switch
            {
                0 => JDogoCodec.Encode(v, new EncodeOptions { TimeDeltas = true }),
                1 => JDogoCodec.EncodeReadable(v),
                _ => JDogoCodec.Encode(v, new EncodeOptions { Mode = JDogoMode.Typed }),
            }).ToCharArray().ToList();
            for (var m = 1 + r.Next(3); m > 0; m--)
            {
                var at = r.Next(text.Count + 1);
                switch (r.Next(3))
                {
                    case 0 when text.Count > 0:
                        text.RemoveAt(Math.Min(at, text.Count - 1));
                        break;
                    case 1 when text.Count > 0:
                        text[Math.Min(at, text.Count - 1)] = Noise[r.Next(Noise.Length)];
                        break;
                    default:
                        text.Insert(at, Noise[r.Next(Noise.Length)]);
                        break;
                }
            }
            var mutated = new string(text.ToArray());
            foreach (var read in new Func<string, object?>[] { t => JDogoCodec.Decode(t) })
            {
                object? got;
                try
                {
                    got = read(mutated);
                }
                catch (JDogoException)
                {
                    continue;
                }
                catch (Exception e)
                {
                    failures.Add($"{JDogoCodec.ToJson(mutated)}: {e.GetType().Name}: {e.Message}");
                    continue;
                }
                string written;
                try
                {
                    written = JDogoCodec.Encode(got);
                }
                catch (JDogoLimitException)
                {
                    continue; // nested deeper than MaxDepth after 1.x reading
                }
                if (!SameAsDoubles(got, JDogoCodec.Decode(written)))
                {
                    failures.Add($"{FirstDifference(got, JDogoCodec.Decode(written), "$")}\n{JDogoCodec.ToJson(mutated)} read as {JDogoCodec.ToJson(got)}, written as {JDogoCodec.ToJson(written)}");
                }
            }
        }
        Assert.True(failures.Count == 0, $"{failures.Count} failures:\n" + string.Join("\n\n", failures.Take(5)));
    }

    // Where two values first differ, with each side's .NET type.
    private static string FirstDifference(object? a, object? b, string path)
    {
        if (a is List<object?> x && b is List<object?> y && x.Count == y.Count)
        {
            for (var i = 0; i < x.Count; i++)
            {
                if (!JDogoCodec.ValueEquals(x[i], y[i]))
                {
                    return FirstDifference(x[i], y[i], $"{path}[{i}]");
                }
            }
        }
        if (a is JDogoObject o && b is JDogoObject p && o.Keys.SequenceEqual(p.Keys))
        {
            foreach (var k in o.Keys)
            {
                if (!JDogoCodec.ValueEquals(o[k], p[k]))
                {
                    return FirstDifference(o[k], p[k], $"{path}.{JDogoCodec.ToJson(k)}");
                }
            }
        }
        return $"{path}: {JDogoCodec.ToJson(a)} ({a?.GetType().Name}) became {JDogoCodec.ToJson(b)} ({b?.GetType().Name})";
    }

    // ValueEquals, except that a double and an integer compare as doubles. A whole double of 1e15 or more is
    // written with its shortest digits and reads back as the equal integer (known, as in the other SDKs' fuzz
    // tests), and that integer can differ from the double's exact binary value.
    private static bool SameAsDoubles(object? a, object? b)
    {
        switch (a)
        {
            case List<object?> x:
                return b is List<object?> y && x.Count == y.Count && x.Zip(y).All(p => SameAsDoubles(p.First, p.Second));
            case JDogoObject o:
                return b is JDogoObject p && o.Keys.SequenceEqual(p.Keys) && o.Keys.All(k => SameAsDoubles(o[k], p[k]));
            case double d when b is long or BigInteger:
                return d == (double)(b is long l ? l : (BigInteger)b);
            case long or BigInteger when b is double e:
                return e == (double)(a is long m ? m : (BigInteger)a);
            default:
                return JDogoCodec.ValueEquals(a, b);
        }
    }
}
