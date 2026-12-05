# Changelog

## Unreleased

Spec 2.3.1 (round trips), in step with Java and the other SDKs: every value now reads back as written.

- Rule 7.1: in an `@:` record line, a `{...}` or `[...]` field ends at its bracket, so the space after it starts the next `name=value` field (it was read as part of the value, or refused).
- Rule 7.2: the readable writer quotes an affix column's middle that starts with `~` or `^`, which would read as null or a ditto mark.
- Rule 7.3: at the top level, a string that starts with U+FEFF or `!JDOGO/` is quoted, like one that starts with `@` (readers drop a byte-order mark and take `!JDOGO/` as typed text).
- Rule 7.4: record lines write a fraction with its leading zero (`0.5`, `-0.25`), so it reads back as a number, not text.
- Tests read the new shared `round_trip_vectors.json`; the spec submodule moves to jdogo-spec 7c1e39e.

## v2.4.0 (unreleased)

First release, in step with JDogo 2.4.0 for Python, TypeScript, Go, Dart and Swift and 2.4.1 for Java.

- The codec for JDogo spec 2.3.0: `JDogoCodec.Encode` (compact, with `EncodeOptions.TimeDeltas` for spec 2.2 time columns), `EncodeReadable` (with `ReadableOptions.Question` and `DenseRows`), `EncodeTyped`, `EncodeValue`, `Decode`, `Read` (typed JDogo and the JDogo 1.x reader as the spec requires) and `Deserialize<T>`.
- `JDogoObject`, an ordered `IDictionary<string, object?>`; integers beyond 64 bits as `BigInteger`; any object System.Text.Json can serialize is accepted by the encoders.
- Passes every codec vector in jdogo-spec byte for byte: `conformance_encode_vectors` (206 values, 251 readable variants), `conformance_tests`, `conformance_wire_vectors`, `value_vectors`, `number_vectors`, `read_vectors`, `time_vectors` and `read_edge_cases` (63 cases, plus 17 local cases shared with the Go SDK).
- `tools/JDogo.Bench` and `tools/JDogo.FuzzBridge` for the cross-language benchmark and fuzzers in the jdogo hub.
