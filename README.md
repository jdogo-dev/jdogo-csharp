# JDogo for .NET

JDogo is a compact, lossless text format for JSON-like data, made for LLM prompts and APIs. A list of objects becomes a table whose structure appears once, in a header, and the rows hold only values:

```text
@id+,customer,status,total
1001,Customer 0,shipped,20
1,Customer 1,pending,25
1,Customer 2,shipped,30
```

`id+` stores each id as the difference from the one above.

This package implements **JDogo spec 2.3.2**. It writes the same bytes as the [Java](https://github.com/jdogo-dev/jdogo-java), [Python](https://github.com/jdogo-dev/jdogo-python), [TypeScript](https://github.com/jdogo-dev/jdogo-js), [Go](https://github.com/jdogo-dev/jdogo-go), [Rust](https://github.com/jdogo-dev/jdogo-rust), [Dart](https://github.com/jdogo-dev/jdogo-dart), [Swift](https://github.com/jdogo-dev/jdogo-swift), [PHP](https://github.com/jdogo-dev/jdogo-php) and [Ruby](https://github.com/jdogo-dev/jdogo-ruby) SDKs on every shared vector in [jdogo-spec](https://github.com/jdogo-dev/jdogo-spec), and reads everything they write.

## Install

```bash
dotnet add package JDogo
```

.NET 8 or newer. No dependencies outside the .NET base library.

## Quick start

```csharp
using JDogo;

record Order(int Id, string Status, double Total);

var orders = new[] { new Order(1001, "shipped", 20), new Order(1002, "pending", 25.5) };
var text = JDogoCodec.Encode(orders);
// text: "@Id,Status,Total\n1001,shipped,20\n1002,pending,25.5"

var back = JDogoCodec.Deserialize<Order[]>(text); // equals the original orders
```

`Encode` accepts anything System.Text.Json can serialize; properties keep their declared order. Pass a `JsonSerializerOptions` (for example `PropertyNamingPolicy = JsonNamingPolicy.CamelCase`) by serializing to a `JsonElement` first: `JDogoCodec.Encode(JsonSerializer.SerializeToElement(orders, options))`, and give the same options to `Deserialize<T>(text, jsonOptions: options)`.

To read without a target type, use `Read`. Objects come back as `JDogoObject`, which keeps its keys in the order they were written and implements `IDictionary<string, object?>` and `IReadOnlyDictionary<string, object?>`:

```csharp
var rows = (List<object?>)JDogoCodec.Decode(text)!;
foreach (JDogoObject order in rows)
{
    long id = (long)order["Id"]!;            // whole numbers are long
    var status = (string?)order.Get("Status"); // Get returns null for a missing key
    foreach (var (key, value) in order) { }   // keys in order
}

var row = new JDogoObject { ["id"] = 1, ["name"] = "Ana" }; // or JDogoObject.Of("id", 1, "name", "Ana")
```

## Modes

| Method | Writes | Spec |
|---|---|---|
| `Encode(v)` | The compact document: column differences (`id+`), dictionaries (`status@a;b`), shared prefixes and suffixes (`email$@example.com`), constants (`n=42`), ditto marks (`^`). The default, lossless format. | 2.0, 2.3 |
| `Encode(v, new EncodeOptions { TimeDeltas = true })` | The same, with columns of UTC timestamps stored as differences (`ts+t`, `ts+t3`). Readers on spec 2.1 reject them, so turn it on once every reader is on 2.2. | 2.2 |
| `Encode(v, new EncodeOptions { Mode = JDogoMode.Readable })` | Readable JDogo: full keys and values, no differences or dictionaries; wide sparse rows as `@:` record lines. Larger, but easy to read in logs and prompts. `ReadableOptions { Question = q }` and `{ DenseRows = true }` match the other SDKs' prompt encoder. | 2.3 §3 |
| `Encode(v, new EncodeOptions { Mode = JDogoMode.Typed })` | Typed JDogo: a line `!JDOGO/2 @doc`, then the compact document. | 2.0 §8 |
| `EncodeValue(v)` | One value on one line, readable on its own (a context value, a tool payload). | 2.1 §2 |

| Method | Reads |
|---|---|
| `Decode(text)` | Everything, as in every JDogo SDK (spec 2.1 §10): ignores a byte-order mark, reads compact, readable and typed JDogo and any JSON, and falls back to the JDogo 1.x reader only when the text is not a valid document and carries a 1.x marker. |
| `Deserialize<T>(text)` | `Decode`, then converts the result as `JsonSerializer.Deserialize<T>` would convert the equivalent JSON. |

The 3.0 names are the same in every JDogo SDK: `Encode` with a `Mode` and `Decode`. `Read` and `EncodeTyped` still work but are marked `[Obsolete]` until 3.1 (`Read` is now `Decode`). In 2.x `Decode` read documents and JSON only; it now also reads typed and 1.x text, and `new DecodeOptions { DocumentOnly = true }` keeps the 2.x behaviour. `EncodeReadable(v, new ReadableOptions { ... })` stays for the question and dense-row options. An unknown mode, or `TimeDeltas` with a mode other than `Compact`, throws an `ArgumentException`.

Malformed text throws a `JDogoSyntaxException` with the offset (in UTF-16 units); readers never invent values such as nulls for missing cells. Documents nested deeper than 64 levels or with more than 100,000 items in one list throw a `JDogoLimitException` (change the limits with `new DecodeOptions { MaxDepth = ..., MaxCollection = ... }`). Both derive from `JDogoException`, and the readers throw nothing else, whatever the input. The encoders refuse values nested deeper than 64 levels, so they never write text a reader would reject.

## Values

Decoded values use this model:

| JSON | .NET |
|---|---|
| null | `null` |
| true, false | `bool` |
| string | `string` |
| integer | `long`, or `System.Numerics.BigInteger` beyond 64 bits (kept exactly) |
| other number | `double` (`88.0` stays a double, `88` is a long) |
| list | `List<object?>` |
| object | `JDogoObject`, which keeps its keys in order |

The encoders also take the other .NET number types (`int`, `ulong`, `decimal`, `float`, `Int128`, ...), `char`, dictionaries (in their enumeration order; a `SortedDictionary` is sorted), any `IEnumerable`, `JsonElement`, `JsonDocument` and `JsonNode`, and any other object through System.Text.Json. `JDogoCodec.FromJson` and `JDogoCodec.ToJson` convert between JSON text and this model with key order kept, and `JDogoCodec.ValueEquals` compares two values (5 and 5.0 are equal, spec 2.1 rule 5.2).

Numbers follow the spec: a whole float below 10^15 is written as an integer, other floats with the shortest digits in ECMAScript layout (`.5`, `1e-7`, `1e+21`), NaN and infinities as `null`, and a number too large for a double (`1e999`) is a parse error. .NET strings are UTF-16, as in Java and TypeScript, so lengths and character classes follow the spec directly, and a lone surrogate written as `\ud83d` reads back unchanged.

## Not in this release

This package is the codec. The AI helpers of the other SDKs (`ask()` and compute, the prompt builder and its instructions, the optimizer, MCP, context sync), the streaming reader and writer, and writing JDogo 1.x text are not included.

## Development

```bash
git submodule update --init   # the shared fixtures, in spec/
dotnet test                   # every codec vector in spec/fixtures, byte for byte, plus unit and random round-trip tests
dotnet format JDogo.sln --verify-no-changes
```

Without a local .NET SDK, the same commands run in the official image:

```bash
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:8.0 dotnet test
```

`JDOGO_SPEC_DIR` points the tests at another checkout of jdogo-spec. `tools/JDogo.Bench` and `tools/JDogo.FuzzBridge` are the .NET sides of the cross-language benchmark (`scripts/bench_codecs.py`) and of the cross-language fuzzers in the jdogo hub (`scripts/fuzz_codecs.py`):

```bash
dotnet build -c Release
dotnet tools/JDogo.Bench/bin/Release/net8.0/jdogo-bench.dll spec/fixtures/conformance_encode_vectors.json bench.json
dotnet tools/JDogo.FuzzBridge/bin/Release/net8.0/jdogo-fuzzbridge.dll decode in.json out.json
```

## License

Apache 2.0
