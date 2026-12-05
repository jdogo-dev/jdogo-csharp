// The .NET side of the cross-language fuzzers in the jdogo hub (scripts/fuzz_codecs.py, scripts/fuzz_malformed.py).
// It speaks the same protocol as the other bridges:
//
//   jdogo-fuzzbridge encode in.json out.json      in: JSON array of JSON texts;          out: [{ok, text | error}]
//   jdogo-fuzzbridge timeencode                   the same, with spec 2.2 time columns turned on
//   jdogo-fuzzbridge reencode                     in: documents; decode each and encode it again
//   jdogo-fuzzbridge decode in.json out.json      in: JSON array of documents (or null); out: [{ok, json | error}]
//   jdogo-fuzzbridge typedencode / typeddecode    the same, for typed JDogo
//   jdogo-fuzzbridge legacydecode                 decode with the default reader (1.x fallback)
//
// Each result also carries "ms", the time the call took. An exception other than the codec's own errors is a
// finding and is reported like any other failure.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using JDogo;

if (args.Length != 3)
{
    Console.Error.WriteLine("usage: jdogo-fuzzbridge <mode> in.json out.json");
    return 2;
}
var (mode, inFile, outFile) = (args[0], args[1], args[2]);
var items = (List<object?>)JDogoCodec.FromJson(File.ReadAllText(inFile, Encoding.UTF8))!;

var output = new StringBuilder("[");
for (var i = 0; i < items.Count; i++)
{
    if (i > 0)
    {
        output.Append(',');
    }
    var watch = Stopwatch.StartNew();
    var (ok, field, value, error, errorType) = Run(mode, items[i] as string);
    var ms = watch.Elapsed.TotalMilliseconds;
    output.Append("{\"ok\":").Append(ok ? "true" : "false");
    if (field != null)
    {
        output.Append(",\"").Append(field).Append("\":").Append(JDogoCodec.ToJson(value));
    }
    if (error != null)
    {
        output.Append(",\"error\":").Append(JDogoCodec.ToJson(error)).Append(",\"errorType\":").Append(JDogoCodec.ToJson(errorType));
    }
    output.Append(",\"ms\":").Append(Math.Round(ms, 3).ToString("R", CultureInfo.InvariantCulture)).Append('}');
}
output.Append(']');
File.WriteAllText(outFile, output.ToString(), new UTF8Encoding(false));
return 0;

static (bool Ok, string? Field, string? Value, string? Error, string? ErrorType) Run(string mode, string? item)
{
    try
    {
        if (item == null)
        {
            return Failure(new ArgumentException("no input"));
        }
        switch (mode)
        {
            case "encode" or "timeencode" or "typedencode" or "reencode":
                {
                    var v = mode == "reencode" ? JDogoCodec.Decode(item, new DecodeOptions { DocumentOnly = true }) : JDogoCodec.FromJson(item);
                    var text = mode switch
                    {
                        "timeencode" => JDogoCodec.Encode(v, new EncodeOptions { TimeDeltas = true }),
                        "typedencode" => JDogoCodec.Encode(v, new EncodeOptions { Mode = JDogoMode.Typed }),
                        _ => JDogoCodec.Encode(v),
                    };
                    return (true, "text", text, null, null);
                }
            case "decode" or "typeddecode" or "legacydecode":
                {
                    var v = JDogoCodec.Decode(item, new DecodeOptions { DocumentOnly = mode == "decode" }); // "decode": the document reader, as in the other bridges
                    return (true, "json", JDogoCodec.ToJson(v), null, null);
                }
        }
        return Failure(new ArgumentException($"unknown mode \"{mode}\""));
    }
    catch (Exception e)
    {
        return Failure(e);
    }
}

static (bool, string?, string?, string?, string?) Failure(Exception e)
{
    var type = e.GetType().Name;
    var message = e.Message.Split('\n')[0];
    return (false, null, null, type + ": " + message, type);
}
