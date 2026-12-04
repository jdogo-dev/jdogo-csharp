// The .NET side of the cross-language codec benchmark in the jdogo hub (scripts/bench_codecs.py). Every SDK's bench
// program does the same:
//
//   jdogo-bench <conformance_encode_vectors.json> <out.json>
//
// It reads the 206 shared values, checks that its compact output equals the shared bytes, then times one pass over
// all values for each operation: compact encode, decode of the compact documents, readable encode, and
// System.Text.Json encode and decode (JsonNode) as a baseline. Each time is the median of 11 batches of at least
// 200 ms, after 1 s of warm-up. It writes nanoseconds per pass. Run it from a Release build.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JDogo;

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: jdogo-bench <conformance_encode_vectors.json> <out.json>");
    return 2;
}
var raw = File.ReadAllText(args[0], Encoding.UTF8);
var vectors = (List<object?>)JDogoCodec.FromJson(raw)!;
// One fixture value nests deeper than System.Text.Json's default limit of 64.
var deep = new JsonDocumentOptions { MaxDepth = 1000 };
var deepWrite = new JsonSerializerOptions { MaxDepth = 1000 };
var plain = JsonNode.Parse(raw, null, deep)!.AsArray(); // the same values as System.Text.Json reads them, for the baseline

var values = new List<object?>();
var compact = new List<string>();
var plainValues = new List<JsonNode?>();
var jsonTexts = new List<string>();
for (var i = 0; i < vectors.Count; i++)
{
    var vec = (JDogoObject)vectors[i]!;
    values.Add(vec.Get("data"));
    compact.Add((string)vec.Get("compact")!);
    var node = plain[i]!["data"];
    plainValues.Add(node);
    jsonTexts.Add(node?.ToJsonString(deepWrite) ?? "null");
}
var mismatches = values.Where((v, i) => JDogoCodec.Encode(v) != compact[i]).Count();

object? sink = null;
var ns = new (string Name, Action Op)[]
{
    ("encode", () => { foreach (var v in values) { sink = JDogoCodec.Encode(v); } }),
    ("decode", () => { foreach (var c in compact) { sink = JDogoCodec.Decode(c); } }),
    ("readable", () => { foreach (var v in values) { sink = JDogoCodec.EncodeReadable(v); } }),
    ("json_encode", () => { foreach (var v in plainValues) { sink = v?.ToJsonString(deepWrite); } }),
    ("json_decode", () => { foreach (var t in jsonTexts) { sink = JsonNode.Parse(t, null, deep); } }),
}.Select(op => (op.Name, Ns: Median(op.Op))).ToList();
GC.KeepAlive(sink);

var inv = CultureInfo.InvariantCulture;
var output = new StringBuilder();
output.Append(inv, $"{{\"sdk\":\"csharp\",\"values\":{values.Count},\"mismatches\":{mismatches},\"ns\":{{");
output.AppendJoin(',', ns.Select(x => string.Create(inv, $"\"{x.Name}\":{Math.Round(x.Ns, 1).ToString("R", inv)}")));
output.Append("}}");
File.WriteAllText(args[1], output.ToString(), new UTF8Encoding(false));
return mismatches == 0 ? 0 : 1;

static double Median(Action op)
{
    var warm = Stopwatch.StartNew();
    while (warm.Elapsed < TimeSpan.FromSeconds(1))
    {
        op();
    }
    var one = Stopwatch.StartNew();
    op();
    var per = Math.Max(1, (int)(TimeSpan.FromMilliseconds(200).Ticks / Math.Max(one.Elapsed.Ticks, TimeSpan.TicksPerMillisecond / 1000)));
    var batches = new double[11];
    for (var b = 0; b < batches.Length; b++)
    {
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < per; i++)
        {
            op();
        }
        batches[b] = watch.Elapsed.TotalMilliseconds * 1e6 / per;
    }
    Array.Sort(batches);
    return batches[5];
}
