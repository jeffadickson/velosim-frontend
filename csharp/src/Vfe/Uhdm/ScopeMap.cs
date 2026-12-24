using System.Diagnostics.CodeAnalysis;

namespace Vfe.Uhdm;

/// <summary>
/// A name table for one scope. It behaves like a <see cref="Dictionary{TKey, TValue}"/> with
/// ordinal string keys, except that <see cref="Import"/> shares the other table's entries
/// instead of copying them. A shared table is never written again: whichever scope writes
/// next starts a new dictionary on top of it, so each scope sees the entries it had when
/// it imported them.
/// </summary>
internal sealed class ScopeMap<TValue>
{
    // Copying a few entries is cheaper than another table to search on every lookup.
    private const int MinShared = 8;
    private const int MaxLayers = 4;

    private static readonly Dictionary<string, TValue> s_none = [];

    private Dictionary<string, TValue>? own;
    private bool ownShared;
    // Oldest first. A later layer hides an earlier one, and own hides them all.
    private Dictionary<string, TValue>[]? layers;

    public int Count => Entries().Count;

    public TValue this[string key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
        set => Writable()[key] = value;
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out TValue value)
    {
        if (own is not null && own.TryGetValue(key, out value)) return true;
        if (layers is not null)
            for (int i = layers.Length - 1; i >= 0; i--)
                if (layers[i].TryGetValue(key, out value)) return true;
        value = default;
        return false;
    }

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public TValue? GetValueOrDefault(string key) => TryGetValue(key, out var value) ? value : default;

    public bool TryAdd(string key, TValue value)
    {
        if (ContainsKey(key)) return false;
        Writable().Add(key, value);
        return true;
    }

    public void Add(string key, TValue value)
    {
        if (!TryAdd(key, value)) throw new ArgumentException($"An entry named '{key}' already exists.", nameof(key));
    }

    public bool Remove(string key)
    {
        if (!ContainsKey(key)) return false;
        if (layers is not null || ownShared) Flatten();
        return own!.Remove(key);
    }

    /// <summary>Entries in the order they were first added.</summary>
    public Dictionary<string, TValue>.Enumerator GetEnumerator() => Entries().GetEnumerator();

    /// <summary>Sets every entry of <paramref name="source"/> here, replacing entries with the same name.</summary>
    public void Import(ScopeMap<TValue> source)
    {
        var entries = source.Entries();
        if (entries.Count == 0 || ReferenceEquals(source, this)) return;
        if (entries.Count < MinShared)
        {
            var target = Writable();
            foreach (var (key, value) in entries) target[key] = value;
            return;
        }
        if (ReferenceEquals(entries, source.own)) source.ownShared = true;
        PushOwn();
        if (layers is null) layers = [entries];
        else if (!ReferenceEquals(layers[^1], entries)) layers = [.. layers, entries];
        if (layers.Length > MaxLayers) Flatten();
    }

    public bool Overlaps(ScopeMap<TValue> other)
    {
        var (few, many) = Count <= other.Count ? (this, other) : (other, this);
        foreach (var (key, _) in few)
            if (many.ContainsKey(key)) return true;
        return false;
    }

    private Dictionary<string, TValue> Writable()
    {
        if (ownShared) PushOwn();
        if (layers is { Length: > MaxLayers }) Flatten();
        return own ??= [];
    }

    private void PushOwn()
    {
        if (own is { Count: > 0 }) layers = layers is null ? [own] : [.. layers, own];
        own = null;
        ownShared = false;
    }

    private Dictionary<string, TValue> Entries()
    {
        if (layers is null) return own ?? s_none;
        if (own is null && layers.Length == 1) return layers[0];
        Flatten();
        return own!;
    }

    private void Flatten()
    {
        int count = own?.Count ?? 0;
        foreach (var layer in layers ?? []) count += layer.Count;
        var merged = new Dictionary<string, TValue>(count);
        foreach (var layer in layers ?? [])
            foreach (var (key, value) in layer) merged[key] = value;
        if (own is not null)
            foreach (var (key, value) in own) merged[key] = value;
        own = merged;
        ownShared = false;
        layers = null;
    }
}

internal static class ScopeMapExtensions
{
    /// <summary>Looks in a table that may not have been created yet.</summary>
    public static bool Find<TValue>(this ScopeMap<TValue>? map, string key, [MaybeNullWhen(false)] out TValue value)
    {
        if (map is not null) return map.TryGetValue(key, out value);
        value = default;
        return false;
    }

    public static bool Has<TValue>(this ScopeMap<TValue>? map, string key) => map is not null && map.ContainsKey(key);
}
