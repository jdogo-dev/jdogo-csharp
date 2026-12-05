using System.Text.Json;

namespace JDogo;

/// <summary>The form <see cref="JDogoCodec.Encode"/> writes, the same three in every JDogo SDK.</summary>
public enum JDogoMode
{
    /// <summary>The smallest lossless text (the default).</summary>
    Compact,

    /// <summary>Full key names and values, for logs and prompts (<see cref="JDogoCodec.EncodeReadable"/> without its options).</summary>
    Readable,

    /// <summary>The compact text after a <c>!JDOGO/2 @doc</c> line.</summary>
    Typed,
}

/// <summary>Options for <see cref="JDogoCodec.Encode"/>.</summary>
public sealed record EncodeOptions
{
    /// <summary>The form to write (default <see cref="JDogoMode.Compact"/>).</summary>
    public JDogoMode Mode { get; init; }

    /// <summary>
    /// Write columns of canonical UTC timestamps (<c>2026-11-01T08:05:51Z</c>, or with exactly three fraction
    /// digits) as <c>+t</c> / <c>+t3</c> differences (spec 2.2). Readers that only know spec 2.1 reject such
    /// documents, so turn it on once every reader is on 2.2. Works with <see cref="JDogoMode.Compact"/> only.
    /// </summary>
    public bool TimeDeltas { get; init; }
}

/// <summary>Options for <see cref="JDogoCodec.EncodeReadable"/>.</summary>
public sealed record ReadableOptions
{
    /// <summary>Keep columns verbatim when the question quotes one of their values, so a model can match the text it was asked about.</summary>
    public string? Question { get; init; }

    /// <summary>Keep wide sparse rows as one table instead of <c>@:</c> record lines.</summary>
    public bool DenseRows { get; init; }
}

/// <summary>Options for <see cref="JDogoCodec.Decode"/> and <see cref="JDogoCodec.Read"/>.</summary>
public sealed record DecodeOptions
{
    /// <summary>How deeply a document may nest (default 64).</summary>
    public int MaxDepth { get; init; } = JDogoCodec.MaxDepth;

    /// <summary>How many items one list or table may hold (default 100,000).</summary>
    public int MaxCollection { get; init; } = JDogoCodec.MaxCollection;

    /// <summary>
    /// How many characters a document may copy through column constants, dictionaries, prefixes, suffixes and
    /// <c>^</c> cells (default 50,000,000; spec 2.3.2 section 8).
    /// </summary>
    public long MaxExpansion { get; init; } = JDogoCodec.MaxExpansion;

    /// <summary>
    /// Read compact and readable documents and JSON only, as <see cref="JDogoCodec.Decode"/> did in 2.x: typed
    /// and 1.x text throw <see cref="JDogoSyntaxException"/>. For input that must be a document.
    /// </summary>
    public bool DocumentOnly { get; init; }
}

/// <summary>
/// Reads and writes JDogo, a compact, lossless text format for JSON-like data, aimed at LLM prompts and APIs.
/// Implements JDogo spec 2.3.2 and writes the same bytes as the Java, Python, TypeScript, Go, Dart and Swift SDKs
/// on every shared conformance vector.
/// </summary>
/// <remarks>
/// Decoded values use this model: <c>null</c>, <see cref="bool"/>, <see cref="string"/>, <see cref="long"/>,
/// <see cref="System.Numerics.BigInteger"/> (integers beyond 64 bits), <see cref="double"/>,
/// <c>List&lt;object?&gt;</c> and <see cref="JDogoObject"/> (an object that keeps its key order). The encoders also
/// accept the other .NET number types, dictionaries, sequences, <see cref="JsonElement"/> /
/// <see cref="System.Text.Json.Nodes.JsonNode"/>, and any object System.Text.Json can serialize (properties in
/// declared order).
/// </remarks>
public static class JDogoCodec
{
    /// <summary>The JDogo specification this library implements.</summary>
    public const string SpecVersion = "2.3.2";

    /// <summary>
    /// The default nesting limit of the readers, the same in every SDK. The encoders refuse values nested deeper,
    /// so they never write text a reader would reject.
    /// </summary>
    public const int MaxDepth = 64;

    /// <summary>The default limit on the items of one list or table, the same in every SDK.</summary>
    public const int MaxCollection = 100_000;

    /// <summary>The default expansion limit (spec 2.3.2 section 8).</summary>
    public const long MaxExpansion = 50_000_000;

    // ------------------------------------------------------------------ writing

    /// <summary>
    /// The JDogo text for <paramref name="value"/>, by default the compact document: the lossless default format,
    /// the same bytes the other SDKs write. <see cref="EncodeOptions.Mode"/> picks <see cref="JDogoMode.Readable"/>
    /// or <see cref="JDogoMode.Typed"/>. <see cref="Decode"/> gives the value back.
    /// </summary>
    /// <exception cref="JDogoLimitException">The value nests deeper than <see cref="MaxDepth"/>.</exception>
    /// <exception cref="ArgumentException">The value holds a type that cannot be encoded, the mode is unknown, or
    /// <see cref="EncodeOptions.TimeDeltas"/> is set with a mode other than <see cref="JDogoMode.Compact"/>.</exception>
    public static string Encode(object? value, EncodeOptions? options = null)
    {
        var mode = options?.Mode ?? JDogoMode.Compact;
        var timeDeltas = options?.TimeDeltas ?? false;
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(options), mode, "unknown mode: use Compact, Readable or Typed");
        }
        if (timeDeltas && mode != JDogoMode.Compact)
        {
            throw new ArgumentException("TimeDeltas works with JDogoMode.Compact only", nameof(options));
        }
        var n = Values.Normalize(value, 0, MaxDepth);
        return mode switch
        {
            JDogoMode.Readable => Readable.Encode(n, "", false),
            JDogoMode.Typed => n == null ? Legacy.TypedV1Header + "\nnull" : Legacy.TypedDocMarker + "\n" + Encoder.EncodeCompact(n, false),
            _ => Encoder.EncodeCompact(n, timeDeltas),
        };
    }

    /// <summary>
    /// Typed JDogo: the line <c>!JDOGO/2 @doc</c> followed by the compact document. null is written as
    /// <c>!JDOGO/2 @mode TYPED</c> and a line <c>null</c>, as Java writes it.
    /// </summary>
    [Obsolete("Use Encode(value, new EncodeOptions { Mode = JDogoMode.Typed }). Kept until 3.1.")]
    public static string EncodeTyped(object? value, EncodeOptions? options = null)
    {
        var n = Values.Normalize(value, 0, MaxDepth);
        if (n == null)
        {
            return Legacy.TypedV1Header + "\nnull";
        }
        return Legacy.TypedDocMarker + "\n" + Encoder.EncodeCompact(n, options?.TimeDeltas ?? false);
    }

    /// <summary>
    /// One value on one line, readable on its own (spec 2.1 section 2): a context value or a tool payload. A string
    /// that would start a document, or read as another type, is quoted.
    /// </summary>
    public static string EncodeValue(object? value) =>
        Encoder.WriteInline(Values.Normalize(value, 0, MaxDepth), false, true);

    /// <summary>
    /// Readable JDogo: full key names and values, with no differences, dictionaries or ditto marks. Larger than
    /// <see cref="Encode"/>'s output but easy to read in logs and prompts, and every reader decodes it. The same
    /// output as Java's DocCodec.encodeLegibleKeys, Python's encode_readable and TypeScript's encodeReadable.
    /// </summary>
    public static string EncodeReadable(object? value, ReadableOptions? options = null)
    {
        var n = Values.Normalize(value, 0, MaxDepth);
        return Readable.Encode(n, options?.Question ?? "", options?.DenseRows ?? false);
    }

    // ------------------------------------------------------------------ reading

    /// <summary>
    /// Reads JDogo text, the same in every JDogo SDK: compact, readable and typed (<c>!JDOGO/2</c>) text, any JSON,
    /// and text written by JDogo 1.x when it is not a valid document and carries a 1.x marker (spec 2.1 section 10).
    /// A byte-order mark is ignored and empty or whitespace-only text reads as null. Decode never makes up values.
    /// </summary>
    /// <exception cref="JDogoSyntaxException">The text is not valid JDogo.</exception>
    /// <exception cref="JDogoLimitException">The document nests too deeply or holds too many items.</exception>
    public static object? Decode(string text, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        options ??= DefaultDecode;
        if (options.DocumentOnly)
        {
            return Decoder.DecodeDocument(text, options.MaxDepth, options.MaxCollection, options.MaxExpansion);
        }
        if (text.StartsWith('\uFEFF'))
        {
            text = text[1..];
        }
        var legacy = new Legacy(options.MaxDepth, options.MaxCollection, options.MaxExpansion);
        if (text.Trim().StartsWith("!JDOGO/2", StringComparison.Ordinal))
        {
            return legacy.DecodeTyped(text);
        }
        try
        {
            return Decoder.DecodeDocument(text, options.MaxDepth, options.MaxCollection, options.MaxExpansion);
        }
        catch (JDogoSyntaxException) when (Legacy.LooksV1(text)) // a limit is the answer, not a sign of 1.x text
        {
            return legacy.DecodeV1(text);
        }
    }

    /// <summary><see cref="Decode"/>, under its 2.x name.</summary>
    [Obsolete("Use Decode, which reads the same text since 3.0. Kept until 3.1.")]
    public static object? Read(string text, DecodeOptions? options = null) => Decode(text, options);

    /// <summary>
    /// Reads <paramref name="text"/> as <see cref="Decode"/> does and converts the result to <typeparamref name="T"/>
    /// with System.Text.Json, as JsonSerializer would convert the equivalent JSON.
    /// </summary>
    public static T? Deserialize<T>(string text, DecodeOptions? options = null, JsonSerializerOptions? jsonOptions = null) =>
        JsonSerializer.Deserialize<T>(ToJson(Decode(text, options)), jsonOptions);

    private static readonly DecodeOptions DefaultDecode = new();

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Reads JSON text into the value model, keeping object keys in order and integers of any size exactly.
    /// </summary>
    /// <exception cref="FormatException">The text is not valid JSON.</exception>
    public static object? FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Values.FromJson(json);
    }

    /// <summary>
    /// A value as compact JSON, object keys in order. NaN and infinities are written as null, as JSON.stringify
    /// writes them.
    /// </summary>
    public static string ToJson(object? value) => Values.ToJson(value);

    /// <summary>
    /// Whether two values are the same JSON value: numbers compare by value (5 and 5.0 are equal, spec 2.1
    /// rule 5.2), objects by their keys in order and their values.
    /// </summary>
    public static bool ValueEquals(object? a, object? b)
    {
        try
        {
            return Values.EqualValues(Values.Normalize(a, 0, Values.MaxJsonDepth), Values.Normalize(b, 0, Values.MaxJsonDepth));
        }
        catch (Exception e) when (e is ArgumentException or JDogoException or FormatException)
        {
            return false;
        }
    }
}

/// <summary>The base of the errors the JDogo readers and encoders throw.</summary>
public abstract class JDogoException : Exception
{
    /// <summary>An error with a message.</summary>
    protected JDogoException(string message) : base(message)
    {
    }
}

/// <summary>Thrown for text that is not a valid JDogo document.</summary>
public sealed class JDogoSyntaxException : JDogoException
{
    /// <summary>An error at <paramref name="offset"/>.</summary>
    public JDogoSyntaxException(int offset, string detail)
        : base($"Invalid JDogo document at offset {offset}: {detail}")
    {
        Offset = offset;
        Detail = detail;
    }

    /// <summary>The offset in UTF-16 units, after a byte-order mark and trailing line endings are removed.</summary>
    public int Offset { get; }

    /// <summary>What was wrong.</summary>
    public string Detail { get; }
}

/// <summary>Thrown when a document nests deeper or holds more items than the reader allows, or a value nests deeper than the encoders allow.</summary>
public sealed class JDogoLimitException : JDogoException
{
    /// <summary>An error with a message.</summary>
    public JDogoLimitException(string message) : base(message)
    {
    }
}
