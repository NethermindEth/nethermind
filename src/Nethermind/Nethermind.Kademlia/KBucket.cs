// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;

namespace Nethermind.Kademlia;

public class KBucket<TNode, TKadKey>(int k)
    where TNode : notnull
    where TKadKey : notnull
{
    public const int DefaultReplacementCacheSize = 16;

    private readonly DoubleEndedLru<TKadKey, TNode> _items = new(k);
    private readonly DoubleEndedLru<TKadKey, (TNode Node, object Revision)> _replacement = new(GetReplacementCacheSize(k));
    private readonly bool _cacheItems = k <= DefaultReplacementCacheSize;

    public int Count => _items.Count;

    private TNode[] _cachedArray = [];

    /// <summary>
    /// Add or refresh a node entry.
    /// Used when any traffic is received, or when seeding a node.
    /// Return the last entry in a bucket to refresh when bucket is full.
    /// </summary>
    /// <param name="item"></param>
    /// <returns></returns>
    public BucketAddResult TryAddOrRefresh(in TKadKey hash, TNode item, out TNode? toRefresh)
    {
        BucketAddResult addResult = _items.AddOrRefresh(hash, item, out TNode? previous);
        if (_cacheItems
            && (addResult == BucketAddResult.Added
                || (addResult == BucketAddResult.Refreshed && ShouldUpdateCachedArray(previous, item))))
        {
            _cachedArray = _items.GetAll();
        }

        // Either added or refreshed
        if (addResult != BucketAddResult.Full)
        {
            _replacement.Remove(hash);
            toRefresh = default;
            return addResult;
        }

        (TNode, object) replacement = (item, new object());
        if (_replacement.AddOrRefresh(hash, replacement) == BucketAddResult.Full)
        {
            _replacement.RemoveLast();
            _replacement.AddOrRefresh(hash, replacement);
        }
        _items.TryGetLast(out toRefresh);
        return BucketAddResult.Full;
    }

    public TNode[] GetAll() => _items.GetAll();

    internal TNode[] GetAllCached() => _cacheItems ? _cachedArray : _items.GetAll();

    public (TKadKey, TNode)[] GetAllWithHash() => _items.GetAllWithKey();

    internal int CopyAllWithHash((TKadKey Hash, TNode Node)[] destination) => _items.CopyAllWithKey(destination);

    public bool RemoveAndReplace(in TKadKey hash) => Remove(hash, promote: true, out _, out _);

    internal bool Remove(in TKadKey hash, bool promote, out TNode? promoted, out bool didPromote)
    {
        promoted = default;
        didPromote = false;
        if (!_items.Remove(hash)) return _replacement.Remove(hash);

        if (promote && _replacement.TryPopHead(out TKadKey replacementHash, out (TNode Node, object Revision) replacement))
        {
            _items.AddOrRefresh(replacementHash, replacement.Node);
            promoted = replacement.Node;
            didPromote = true;
        }

        if (_cacheItems) _cachedArray = _items.GetAll();
        return true;
    }

    internal TNode[] GetReplacementCandidates() => Array.ConvertAll(_replacement.GetAll(), static entry => entry.Node);

    internal bool TryGetReplacement(in TKadKey hash, [MaybeNullWhen(false)] out TNode node, out object? revision)
    {
        if (_replacement.TryGetValue(hash, out (TNode Node, object Revision) entry))
        {
            (node, revision) = entry;
            return true;
        }

        node = default;
        revision = null;
        return false;
    }

    internal void RemoveReplacement(in TKadKey hash, object revision)
    {
        if (TryGetReplacement(hash, out _, out object? current) && ReferenceEquals(current, revision))
            _replacement.Remove(hash);
    }

    internal bool TryGetReplacementToEvict(out TNode? node)
    {
        node = default;
        if (_items.Count < k || _replacement.Count < GetReplacementCacheSize(k) || !_replacement.TryGetLast(out (TNode Node, object Revision) entry))
            return false;
        node = entry.Node;
        return true;
    }

    internal int CountMatches(Func<TNode, bool> predicate) => CountMatches(predicate, int.MaxValue);

    internal int CountMatches(Func<TNode, bool> predicate, int limit)
    {
        int count = _items.CountMatches(predicate, limit);
        return count >= limit
            ? count
            : count + _replacement.CountMatches(predicate, static (entry, match) => match(entry.Node), limit - count);
    }

    public void Clear()
    {
        _items.Clear();
        _replacement.Clear();
        _cachedArray = [];
    }

    public bool ContainsNode(in TKadKey hash) => _items.Contains(hash);

    public TNode? GetByHash(TKadKey hash) => _items.GetByKey(hash);

    internal bool TryGetStored(in TKadKey hash, [MaybeNullWhen(false)] out TNode node)
        => _items.TryGetValue(hash, out node) || TryGetReplacement(hash, out node, out _);

    private static bool ShouldUpdateCachedArray(TNode? previous, TNode item)
        => previous is not null &&
            (typeof(TNode).IsValueType
            ? !EqualityComparer<TNode>.Default.Equals(previous, item)
            : !ReferenceEquals(previous, item));

    private static int GetReplacementCacheSize(int bucketSize)
        => bucketSize < DefaultReplacementCacheSize ? bucketSize : DefaultReplacementCacheSize;
}
