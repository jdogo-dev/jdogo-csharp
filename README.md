<p align="center">
  <a href="https://jdogo.dev">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="https://jdogo.dev/assets/readme/hero-dark.svg">
      <source media="(prefers-color-scheme: light)" srcset="https://jdogo.dev/assets/readme/hero-light.svg">
      <img alt="JDogo: 67 tokens vs TOON 83 and JSON 121 for the same five records" src="https://jdogo.dev/assets/readme/hero.svg" width="100%">
    </picture>
  </a>
</p>

<p align="center">
  <a href="https://www.nuget.org/packages/JDogo"><img src="https://raw.githubusercontent.com/jdogo-dev/jdogo/main/docs/images/readme/badges/nuget.svg" alt="NuGet v3.1.1"></a>
  <a href="https://dotnet.microsoft.com"><img src="https://raw.githubusercontent.com/jdogo-dev/jdogo/main/docs/images/readme/badges/dotnet-ver.svg" alt=".NET 8.0+"></a>
  <a href="https://github.com/jdogo-dev/jdogo-spec"><img src="https://raw.githubusercontent.com/jdogo-dev/jdogo/main/docs/images/readme/badges/spec.svg" alt="Spec 2.3.2"></a>
  <a href="https://www.apache.org/licenses/LICENSE-2.0"><img src="https://raw.githubusercontent.com/jdogo-dev/jdogo/main/docs/images/readme/badges/license.svg" alt="Apache-2.0"></a>
  <a href="https://jdogo.dev/docs/sdk/csharp"><img src="https://raw.githubusercontent.com/jdogo-dev/jdogo/main/docs/images/readme/badges/docs.svg" alt="Docs"></a>
  <a href="https://youtu.be/r4_eN3yPzdk"><img src="https://raw.githubusercontent.com/jdogo-dev/jdogo/main/docs/images/readme/badges/youtube.svg" alt="Watch Official Film"></a>
</p>

<p align="center">
  <strong>JDogo for C# & .NET</strong> — Fastest JDogo decoder (74.0 MB/s), zero external dependencies, .NET 8+.<br>
  Half the LLM tokens, smaller than gzipped Avro, 100% lossless · Byte-identical across 11 languages.
</p>

<p align="center">
  <a href="https://jdogo.dev/playground"><strong>Playground</strong></a> ·
  <a href="https://jdogo.dev/docs/sdk/csharp">C# Docs</a> ·
  <a href="https://jdogo.dev/benchmarks">Benchmarks</a> ·
  <a href="https://jdogo.dev/docs/sdks">All 11 Languages</a>
</p>


<p align="center">
  <a href="https://youtu.be/r4_eN3yPzdk">
    <img src="https://raw.githubusercontent.com/jdogo-dev/jdogo/main/docs/images/readme/launch-film-thumb.jpg" alt="Watch JDogo 3.0 Official Launch Film on YouTube (−53.6% tokens, smaller than Avro, zero code changes)" width="85%">
  </a><br>
  <sub><a href="https://youtu.be/r4_eN3yPzdk">▶ Watch the official JDogo 3.0 launch film on YouTube (1:47)</a></sub>
</p>

---

## Install & Quick Start

```bash
dotnet add package JDogo
```

```csharp
using JDogo;

record Order(int Id, string Status, double Total);

var orders = new[] { new Order(1001, "shipped", 20), new Order(1002, "pending", 25.5) };
var text = JDogoCodec.Encode(orders);
// "@Id,Status,Total\n1001,shipped,20\n1002,pending,25.5"

var back = JDogoCodec.Deserialize<Order[]>(text); // equals the original orders
```

For untyped payloads, `JDogoCodec.Decode(text)` returns ordered `JDogoObject` dictionaries (preserving key order and `BigInteger` precision).

---

## Why .NET services use JDogo

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://jdogo.dev/assets/readme/wire-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="https://jdogo.dev/assets/readme/wire-light.svg">
    <img alt="Wire size after gzip across 200 payloads: JDogo 332 KB vs Avro 417 KB vs JSON 480 KB" src="https://jdogo.dev/assets/readme/wire.svg" width="100%">
  </picture>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://jdogo.dev/assets/readme/sdk-speed-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="https://jdogo.dev/assets/readme/sdk-speed-light.svg">
    <img alt="JDogo 3.0.1 codec throughput across all 10 SDKs" src="https://jdogo.dev/assets/readme/sdk-speed.svg" width="100%">
  </picture>
</p>

- **−53.6% LLM prompt tokens** vs. minified JSON and **−30.9%** vs. TOON 4.4 (`o200k`).
- **30.8% smaller than gzipped JSON** and **20.5% smaller than gzipped Avro**, with **no schema registry**.
- **200/200 lossless round trips** and **zero migration** (any valid JSON is valid JDogo).
- **25.8 MB/s encode · 74.0 MB/s decode** across the 206-value conformance suite.

---

## Modes, timestamps & security limits

```csharp
// Readable mode or delta-encoded UTC timestamps (+t / +t3):
var logs = JDogoCodec.Encode(events, new EncodeOptions { TimeDeltas = true });
var readable = JDogoCodec.Encode(events, new EncodeOptions { Mode = JDogoMode.Readable });

// Safe by default (Spec 2.3.2): depth <= 64, collection <= 100k, expansion <= 50M chars
var value = JDogoCodec.Decode(untrusted, new DecodeOptions { MaxExpansion = 50_000_000 });
```

## Compute: exact answers from a model's expression

A model reads a short schema card instead of every row, answers with a one-line expression, and `JDogoCompute` evaluates it over the rows. Sums are exact (`0.1 + 0.2` is `0.3`, whole totals past 2^53 keep every digit), and `Verify` recounts the answer with a second, independent evaluator. Model text is parsed, never executed.

```csharp
var rows = JDogoCodec.FromJson(ordersJson);
string prompt = JDogoCompute.FormatComputePrompt("How many orders shipped?", rows); // send to your model
string? expr = JDogoCompute.ParseAnswer(modelReply);  // e.g. count where status = "SHIPPED"
ComputeResult result = JDogoCompute.Run(expr, rows);  // result.Ok, result.Value, result.Error
string check = JDogoCompute.Verify(expr, rows, result.Value); // "passed", "mismatch: ...", "not checked: ..."
```

`JDogoCompute.FormatComputePrompt(question, rows, ComputeView.Full)` puts the rows themselves in the prompt, as readable JDogo, instead of the schema card: more input tokens, but the model sees the values.

Full API & examples: **[jdogo.dev/docs/sdk/csharp](https://jdogo.dev/docs/sdk/csharp)**.

---

## Not in this release

This package is the codec plus compute (`JDogoCompute`). The other AI helpers of the other SDKs (`ask()` with its model client, the prompt builder, the optimizer, MCP, context sync), the streaming reader and writer, and writing JDogo 1.x text are not included. Without `ask()`, compute is its own API: you send the prompt to your model yourself.

<details>
<summary><strong>Values and type mapping</strong></summary>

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

</details>

<details>
<summary><strong>Development & testing</strong></summary>

```bash
git clone --recurse-submodules https://github.com/jdogo-dev/jdogo-csharp
cd jdogo-csharp
dotnet test
```

</details>

## More from JDogo

This package is one part of JDogo. Around the same format:

- **MCP proxy, no code changes.** [`@jdogo/mcp-proxy`](https://github.com/jdogo-dev/jdogo-mcp-proxy) sits in front of any MCP server in Claude Code, Cursor or Codex: smaller tool results, big tables kept as handles the agent asks exact questions of, only the changes on later calls, exported files as handles (`lens`), and opt-in fresh answers in long sessions. Start with `npx -y @jdogo/mcp-proxy init --client codex` (or `claude`, `cursor`).
- **Exact answers.** The compute in this SDK is the same computation and check the proxy's `jdogo_ctx` and `lens` use: the model writes a query, JDogo computes it over every row and checks the result. See [grounded compute](https://jdogo.dev/docs/grounded-compute). Known issue in proxy 4.4.0: arithmetic between columns (`price * qty`) is done in floating point and can be off while the answer says checked; the fix is [in review](https://github.com/jdogo-dev/jdogo-mcp-proxy/pull/34).
- **Measured in long agent sessions.** With data that changed every turn, agents using the proxy's handles and refresh policy answered 316 of 432 questions correctly against 182 with raw JSON (Claude Haiku) and 90 of 96 against 76 (Codex); simulated workloads, limits on the [benchmarks page](https://jdogo.dev/benchmarks#lsTitle).
- **Try it** in the [playground](https://jdogo.dev/playground), or read the [docs](https://jdogo.dev/docs).

## License

[Apache-2.0](LICENSE)
