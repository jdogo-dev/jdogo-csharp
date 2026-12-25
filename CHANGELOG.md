# Changelog

## v3.1.1 (2026-12-25)

All 11 JDogo SDKs are released together as 3.1.1, on jdogo-spec `471a217`. The only code change is in jdogo-js (TypeScript / JavaScript).

- No changes in this SDK; it is released so every SDK keeps one version.

## v3.1.0 (2026-12-24)

All 11 JDogo SDKs are released together as 3.1.0, on jdogo-spec `471a217` (218 shared compute cases).

- **Compute (`JDogoCompute`)**, ported from the Python, TypeScript and Java SDKs. A model answers a question with a one-line expression (`count where status = "SHIPPED"`, `sum(total)`, `avg(x)`, `min`/`max` (also over text and timestamps), `median`, `count distinct(col)`, `top`/`bottom`/`rank group by ... with count|sum|avg`, `having`, `ratio(...)`, `percent(...)`, nested fields and list items), and `Run` evaluates it over the rows; model text is parsed, never executed. `Run` never throws: it returns a `ComputeResult` with `Ok`, `Value` or `Error`, `MatchedRows`, and on request `RowRefs` (row IDs, or else indexes, up to 1,000).
- **Exact sums.** `sum` adds each value as the decimal it is written as, so `0.1 + 0.2` is `0.3` and whole totals past 2^53 (or past the double range) keep every digit. The value is a `double` when a double holds the total exactly, else a `long` or `BigInteger` for a whole total, else the decimal digits as a string. `avg` divides the exact total and rounds once; `median` takes the midpoint without overflow. NaN or an infinity in an aggregate is an error that says "out of range".
- **Independent check.** `Verify(expr, data, value)` recounts with a second, simpler evaluator and returns `passed`, `mismatch: ...` or `not checked: <reason>` (nested paths, list fields, group-by, mixed types). Whole sums are recounted exactly, so a rounded total is a mismatch.
- `SchemaCard`, `FormatComputePrompt`, `FormatRoutingPrompt`, `ParseAnswer`, `QuestionForCompute`, `IsNeedRows`, `IsGroupByQuery`, and the `ComputeInstruction` and `ComputeRoutingInstruction` text, byte for byte the same as in the other SDKs. The C# SDK has no `ask()` or model client, so compute is its own API: send the prompt to your model, then parse, run and verify its answer.
- **Group-by and `Verify` use exact totals.** `top` / `bottom` / `rank` group scores for `sum` and `avg` come from the exact total, so `1e14 + 0.001 - 1e14` ranks as `0.001` (it ranked as `0`), and only equal scores tie (no `1e-9` tolerance). `Verify` recounts decimal sums as written with its own helper and takes `avg` from the exact total, so a correct `0.001` is no longer a `mismatch`.
- **Full-data compute prompt:** `JDogoCompute.FormatComputePrompt(question, data, ComputeView.Full)` builds the compute prompt with the data itself, as readable JDogo with its row count and the instruction that explains it (rows numbered from 20 rows), instead of the schema card (`ComputeView.Schema`, the default). The text is byte for byte the `full` view of Python's `format_compute_prompt` and of TypeScript's and Java's `formatComputePrompt`; tests compare it with 19 prompts written by Python.
- Tests run all 218 shared compute vectors (`spec/fixtures/compute_vectors.json`) and both instructions; the spec submodule moves to jdogo-spec `471a217`.
- **Integers that fit a `long` are `long`s again.** `Values.BigValue` typed `cond ? (long)x : x` as `BigInteger`, so a small `BigInteger`, `Int128` or `UInt128` stayed a `BigInteger` instead of a `long`.
- The NuGet package page links to https://jdogo.dev.

## v3.0.2 (2026-12-08)

Spec 2.3.2. No output changes: every document is written with the same bytes as 3.0.1.

- No code changes. The deep-nesting test runs on a 1 MB stack, so it no longer depends on the runner.
- Tests run the shared vectors of spec commit `89e5317` (6 new API cases).

## v3.0.1 (2026-12-06)

Spec 2.3.2. No output changes for any value that encoded correctly in 3.0.0.

- **Security: expansion limit (spec 2.3.2 section 8).** Column constants, dictionary entries, prefixes, suffixes and `^` cells let a short document stand for far more data: 0.3 MB could read as 10 GB, and each repeated list or object was copied. `Decode` now counts what these copy and throws `JDogoLimitException` past 50,000,000 characters (`DecodeOptions.MaxExpansion`, `JDogoCodec.MaxExpansion`).
- **Decimals are never rounded silently.** A `decimal` that a double holds exactly is written as before; any other (`12345678901234567.891m`) throws `ArgumentException` instead of being written as `12345678901234568`. Convert it to a string, or to `double` if rounding is acceptable.
- A limit error is no longer retried as 1.x text.
## v3.0.0 (2026-12-05)

The first release, with the 3.0 names that every JDogo SDK shares. It implements spec 2.3.1 and writes the same bytes as the Java, Python, TypeScript, Go, Dart, Swift and Rust SDKs.

- **`Encode` takes a mode:** `new EncodeOptions { Mode = JDogoMode.Readable }` or `JDogoMode.Typed`; `Compact` is the default. An unknown mode, or `TimeDeltas` with another mode, throws an `ArgumentException`.
- **`Decode` reads everything** (typed JDogo, documents, any JSON, and JDogo 1.x when the text carries a 1.x marker), as `decode` does in every SDK; `Deserialize<T>` uses it. `Read` and `EncodeTyped` remain, `[Obsolete]`, until 3.1. `new DecodeOptions { DocumentOnly = true }` keeps 2.x `Decode`: documents and JSON only.
- `SpecVersion` is `2.3.1` (it said 2.3.0). Tests run the shared 3.0 API vectors (`spec/fixtures/api_vectors.json`, 56 cases); the spec submodule moves to jdogo-spec 75f9119.
- CI reads the private `jdogo-spec` with the `SUBMODULES_TOKEN` secret.

Spec 2.3.1 (round trips), in step with Java and the other SDKs: every value now reads back as written.

- Rule 7.1: in an `@:` record line, a `{...}` or `[...]` field ends at its bracket, so the space after it starts the next `name=value` field (it was read as part of the value, or refused).
- Rule 7.2: the readable writer quotes an affix column's middle that starts with `~` or `^`, which would read as null or a ditto mark.
- Rule 7.3: at the top level, a string that starts with U+FEFF or `!JDOGO/` is quoted, like one that starts with `@` (readers drop a byte-order mark and take `!JDOGO/` as typed text).
- Rule 7.4: record lines write a fraction with its leading zero (`0.5`, `-0.25`), so it reads back as a number, not text.
- Tests read the new shared `round_trip_vectors.json`; the spec submodule moves to jdogo-spec 7c1e39e.

The codec, built as v2.4.0 and never published:

- The codec for JDogo spec 2.3.0: `JDogoCodec.Encode` (compact, with `EncodeOptions.TimeDeltas` for spec 2.2 time columns), `EncodeReadable` (with `ReadableOptions.Question` and `DenseRows`), `EncodeTyped`, `EncodeValue`, `Decode`, `Read` (typed JDogo and the JDogo 1.x reader as the spec requires) and `Deserialize<T>`.
- `JDogoObject`, an ordered `IDictionary<string, object?>`; integers beyond 64 bits as `BigInteger`; any object System.Text.Json can serialize is accepted by the encoders.
- Passes every codec vector in jdogo-spec byte for byte: `conformance_encode_vectors` (206 values, 251 readable variants), `conformance_tests`, `conformance_wire_vectors`, `value_vectors`, `number_vectors`, `read_vectors`, `time_vectors` and `read_edge_cases` (63 cases, plus 17 local cases shared with the Go SDK).
- `tools/JDogo.Bench` and `tools/JDogo.FuzzBridge` for the cross-language benchmark and fuzzers in the jdogo hub.
