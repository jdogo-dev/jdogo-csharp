# Changelog

## v2.4.0 (unreleased)

First release, in step with JDogo 2.4.0 for Python, TypeScript, Go, Dart and Swift and 2.4.1 for Java.

- The codec for JDogo spec 2.3.0: `JDogoCodec.Encode` (compact, with `EncodeOptions.TimeDeltas` for spec 2.2 time columns), `EncodeReadable` (with `ReadableOptions.Question` and `DenseRows`), `EncodeTyped`, `EncodeValue`, `Decode`, `Read` (typed JDogo and the JDogo 1.x reader as the spec requires) and `Deserialize<T>`.
- `JDogoObject`, an ordered `IDictionary<string, object?>`; integers beyond 64 bits as `BigInteger`; any object System.Text.Json can serialize is accepted by the encoders.
- Passes every codec vector in jdogo-spec byte for byte: `conformance_encode_vectors` (206 values, 251 readable variants), `conformance_tests`, `conformance_wire_vectors`, `value_vectors`, `number_vectors`, `read_vectors`, `time_vectors` and `read_edge_cases` (63 cases, plus 17 local cases shared with the Go SDK).
- `tools/JDogo.Bench` and `tools/JDogo.FuzzBridge` for the cross-language benchmark and fuzzers in the jdogo hub.
