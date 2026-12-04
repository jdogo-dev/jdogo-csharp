using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace JDogo;

/// <summary>
/// A JSON object that keeps its keys in insertion order. JDogo is lossless, so a decoded object comes back
/// with its keys in the order they were written. Keys compare by their exact UTF-16 units (ordinal).
/// </summary>
/// <example>
/// <code>
/// var order = new JDogoObject { ["id"] = 1001, ["status"] = "shipped" };
/// long id = (long)order["id"]!;
/// foreach (var (key, value) in order) { ... }   // keys in order
/// </code>
/// </example>
public sealed class JDogoObject : IDictionary<string, object?>, IReadOnlyDictionary<string, object?>
{
    private readonly List<string> _keys;
    private readonly Dictionary<string, object?> _values;

    /// <summary>An empty object.</summary>
    public JDogoObject()
    {
        _keys = new List<string>();
        _values = new Dictionary<string, object?>(StringComparer.Ordinal);
    }

    internal JDogoObject(int capacity)
    {
        _keys = new List<string>(capacity);
        _values = new Dictionary<string, object?>(capacity, StringComparer.Ordinal);
    }

    /// <summary>An object holding the given pairs, in order. A repeated key keeps its first position and its last value.</summary>
    public JDogoObject(IEnumerable<KeyValuePair<string, object?>> pairs) : this()
    {
        ArgumentNullException.ThrowIfNull(pairs);
        foreach (var (k, v) in pairs)
        {
            Set(k, v);
        }
    }

    /// <summary>
    /// An object from alternating keys and values: <c>JDogoObject.Of("id", 1, "name", "Ana")</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The arguments are not in pairs, or a key is not a string.</exception>
    public static JDogoObject Of(params object?[] pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        if (pairs.Length % 2 != 0)
        {
            throw new ArgumentException("JDogoObject.Of: arguments must be key and value pairs", nameof(pairs));
        }
        var o = new JDogoObject(pairs.Length / 2);
        for (var i = 0; i < pairs.Length; i += 2)
        {
            if (pairs[i] is not string k)
            {
                throw new ArgumentException($"JDogoObject.Of: key {pairs[i]} is not a string", nameof(pairs));
            }
            o.Set(k, pairs[i + 1]);
        }
        return o;
    }

    /// <summary>The value stored under <paramref name="key"/>. Setting a new key adds it last; an existing key keeps its position.</summary>
    /// <exception cref="KeyNotFoundException">On get, when the key is not present.</exception>
    public object? this[string key]
    {
        get => _values[key];
        set => Set(key, value);
    }

    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/>. A new key goes last; an existing key keeps its position.</summary>
    public void Set(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!_values.ContainsKey(key))
        {
            _keys.Add(key);
        }
        _values[key] = value;
    }

    /// <summary>The value under <paramref name="key"/>, or null when the key is absent.</summary>
    public object? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;

    /// <summary>The value under <paramref name="key"/> and whether the key is present (its value may be null).</summary>
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out object? value) => _values.TryGetValue(key, out value);

    /// <summary>Whether <paramref name="key"/> is present (its value may be null).</summary>
    public bool ContainsKey(string key) => _values.ContainsKey(key);

    /// <summary>The number of keys.</summary>
    public int Count => _keys.Count;

    /// <summary>The keys, in order.</summary>
    public IReadOnlyList<string> Keys => _keys;

    /// <summary>The values, in key order.</summary>
    public IReadOnlyList<object?> Values => _keys.Select(k => _values[k]).ToList();

    /// <summary>Adds a key that is not present yet.</summary>
    /// <exception cref="ArgumentException">The key is already present.</exception>
    public void Add(string key, object? value)
    {
        if (_values.ContainsKey(key))
        {
            throw new ArgumentException($"An item with the same key has already been added. Key: {key}", nameof(key));
        }
        Set(key, value);
    }

    /// <summary>Removes a key; the others keep their order.</summary>
    public bool Remove(string key)
    {
        if (!_values.Remove(key))
        {
            return false;
        }
        _keys.Remove(key);
        return true;
    }

    /// <summary>Removes every key.</summary>
    public void Clear()
    {
        _keys.Clear();
        _values.Clear();
    }

    /// <summary>The pairs, in key order.</summary>
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        foreach (var k in _keys)
        {
            yield return new KeyValuePair<string, object?>(k, _values[k]);
        }
    }

    /// <summary>The object as compact JSON, keys in order.</summary>
    public override string ToString() => JDogoCodec.ToJson(this);

    // Internal access without copies.
    internal List<string> KeyList => _keys;

    internal object? Raw(string key) => _values[key];

    ICollection<string> IDictionary<string, object?>.Keys => _keys;
    ICollection<object?> IDictionary<string, object?>.Values => _keys.Select(k => _values[k]).ToList();
    IEnumerable<string> IReadOnlyDictionary<string, object?>.Keys => _keys;
    IEnumerable<object?> IReadOnlyDictionary<string, object?>.Values => Values;
    bool ICollection<KeyValuePair<string, object?>>.IsReadOnly => false;

    void ICollection<KeyValuePair<string, object?>>.Add(KeyValuePair<string, object?> item) => Add(item.Key, item.Value);

    bool ICollection<KeyValuePair<string, object?>>.Contains(KeyValuePair<string, object?> item) =>
        _values.TryGetValue(item.Key, out var v) && Equals(v, item.Value);

    void ICollection<KeyValuePair<string, object?>>.CopyTo(KeyValuePair<string, object?>[] array, int arrayIndex)
    {
        foreach (var pair in this)
        {
            array[arrayIndex++] = pair;
        }
    }

    bool ICollection<KeyValuePair<string, object?>>.Remove(KeyValuePair<string, object?> item) =>
        ((ICollection<KeyValuePair<string, object?>>)this).Contains(item) && Remove(item.Key);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
