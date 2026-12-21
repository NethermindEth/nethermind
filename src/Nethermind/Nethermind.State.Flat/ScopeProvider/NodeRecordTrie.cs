// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Diagnostics;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.ScopeProvider;

/// <summary>
/// One trie of a <see cref="SnapshotBundle"/>, written by <see cref="NodeRecordBulkSet"/>: the state trie when
/// <paramref name="addressHash"/> is null, otherwise that account's storage trie.
/// </summary>
/// <remarks>
/// Written nodes go to the bundle's <see cref="SnapshotBundle.NodeRecordBuffer"/> at once, but reach the bundle only on <see cref="Publish"/>, so like the
/// managed tries nothing is visible to the bundle's readers before the scope commits. Until then the bulk sets read them
/// back from the buffer by pointer, which the scope's pin keeps readable.
/// </remarks>
/// <param name="root">The trie's root, as <see cref="NodeRecordBufferExtensions.ResolveRoot"/> returns it.</param>
internal sealed class NodeRecordTrie(SnapshotBundle bundle, Hash256? addressHash, (ValueHash256 Hash, ulong Pointer) root) : INodeRecordStore
{
    // Account leaves carry the full account RLP, so fewer entries amortize the first worker split.
    private const int MinAccountsForFirstParallelSplit = 64;
    private Hash256 _rootHash = new(root.Hash);
    private bool _rootDirty;

    public (ValueHash256 Hash, ulong Pointer) Root { get; private set; } = root;

    public Hash256 RootHash => _rootHash;

    /// <summary>Whether the root changed since the last <see cref="Publish"/>, including a change to empty.</summary>
    public bool HasUnpublishedNodes => _rootDirty;

    /// <inheritdoc cref="NodeRecordBulkSet.BulkSet"/>
    public void BulkSet(in ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries, bool canParallelize) =>
        SetRoot(NodeRecordBulkSet.BulkSet(this, addressHash, Root, entries, canParallelize,
            addressHash is null ? MinAccountsForFirstParallelSplit : PatriciaTree.MinEntriesToParallelizeThreshold));

    /// <summary>Adopts the root of a completed private update.</summary>
    internal void Adopt(in (ValueHash256 Hash, ulong Pointer) root) => SetRoot(root);

    /// <summary>Makes the final root readable from the bundle.</summary>
    public void Publish()
    {
        // The endpoint state root is needed even for a no-op block following a changed snapshot.
        if (addressHash is not null && !_rootDirty) return;

        long start = Stopwatch.GetTimestamp();
        // A published root always points at its record, so a root the buffer no longer holds is copied back in.
        if (Root.Pointer == 0 && Root.Hash != ValueKeccak.EmptyTreeHash) SetRoot((Root.Hash, CopyRootRecord()));
        if (_rootDirty && Root.Pointer != 0) bundle.NodeRecordBuffer!.SetRoot(addressHash, Root.Hash, Root.Pointer);
        if (addressHash is null) bundle.PublishBufferedStateRoot(Root);
        else bundle.PublishBufferedStorageRoot(addressHash, Root);

        _rootDirty = false;
        Metrics.TrieNodePublishTime.Observe(Stopwatch.GetTimestamp() - start);
    }

    /// <exception cref="MissingTrieNodeException">Neither the warmed nodes nor persistence hold the root.</exception>
    private ulong CopyRootRecord()
    {
        using LoadedRecordBuffer loaded = new();
        Persistence.StorageTrieBuckets.Probe.Source probeSource = Persistence.StorageTrieBuckets.Probe.Enter(Persistence.StorageTrieBuckets.Probe.Source.Publish);
        NodeRecord record;
        try
        {
            if (!loaded.TryLoad(this, TreePath.Empty, Root.Hash, out record))
                throw NodeRecordBulkSet.MissingNode(addressHash, TreePath.Empty, Root.Hash);
        }
        finally
        {
            Persistence.StorageTrieBuckets.Probe.Exit(probeSource);
        }

        return bundle.NodeRecordBuffer!.AppendRecordFromRlp(addressHash, TreePath.Empty, Root.Hash, record.Rlp, []);
    }

    /// <summary>Empties the trie and drops the unpublished nodes, as when the storage is cleared.</summary>
    public void Clear()
    {
        SetRoot((ValueKeccak.EmptyTreeHash, 0));
        _rootDirty = true;
    }

    public bool TryLocate(ulong pointer, out NodeRecord record) => bundle.TryLocate(pointer, out record);

    public INodeRecordWriteBatch StartWriteBatch(int alignedTotalLength) => bundle.NodeRecordBuffer!.StartWriteBatch(alignedTotalLength);

    public bool TryLoad<TArg>(in TreePath path, in ValueHash256 hash, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
        bundle.TryLoadTrieNodeRecord(addressHash, path, hash, action, arg);

    private void SetRoot(in (ValueHash256 Hash, ulong Pointer) updated)
    {
        bool hashChanged = updated.Hash != Root.Hash;
        _rootDirty |= hashChanged || updated.Pointer != Root.Pointer;
        if (hashChanged) _rootHash = new(updated.Hash);
        Root = updated;
    }

    /// <remarks>Only for <see cref="Nethermind.Db.IFlatDbConfig.VerifyWithTrie"/>, which checks flat reads against the trie; normal reads never walk the trie.</remarks>
    /// <returns>The value at <paramref name="key"/>, or null when the trie has none.</returns>
    /// <exception cref="MissingTrieNodeException">A node on the path is in neither the buffer nor the bundle.</exception>
    public byte[]? TryGet(in ValueHash256 key)
    {
        byte[]? value = null;
        TryGet(this, addressHash, Root, key, static (found, copy) => copy[0] = found.ToArray(), new Span<byte[]?>(ref value));
        return value;
    }

    /// <summary>Passes the value at <paramref name="key"/> to <paramref name="action"/>, which must not keep it, following record pointers from <paramref name="root"/> and loading from <paramref name="store"/> the nodes they do not resolve.</summary>
    /// <param name="address">The storage trie's address hash, or null for the state trie.</param>
    /// <param name="root">The trie's root, as <see cref="NodeRecordBufferExtensions.ResolveRoot"/> returns it.</param>
    /// <returns>Whether the trie has a value at <paramref name="key"/>.</returns>
    /// <exception cref="MissingTrieNodeException">A node on the path is in neither the buffer nor the store.</exception>
    internal static bool TryGet<TArg>(INodeRecordStore store, Hash256? address, (ValueHash256 Hash, ulong Pointer) root, in ValueHash256 key,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        TreePath keyPath = new(key, BulkSetWorkingState.MaxKeyNibbles);
        Span<byte> nodeKey = stackalloc byte[BulkSetWorkingState.MaxKeyNibbles];
        using LoadedRecordBuffer loaded = new();
        TreePath path = TreePath.Empty;
        ChildRef child = root.Hash == ValueKeccak.EmptyTreeHash ? default : ChildRef.ForHash(root.Hash, root.Pointer);
        while (true)
        {
            if (child.Kind == ChildRefKind.Empty) return false;

            NodeRecord record;
            // An embedded node may be a branch or an extension, though only theoretically (see NodeRecordCodec.IsInlineLeaf), so it is decoded like any other.
            if (child.Kind == ChildRefKind.Inline) record = loaded.AddEmbedded(child.InlineRlp);
            else if (!store.TryLocate(child.Pointer, out record) && !loaded.TryLoad(store, path, child.Data, out record))
            {
                throw NodeRecordBulkSet.MissingNode(address, path, child.Data);
            }

            NodeRecordRef view = record.View;
            switch (view.Kind)
            {
                case NodeRecordKind.Leaf:
                    int leafKeyLength = view.KeyLength(0);
                    view.CopyKey(0, nodeKey);
                    return path.Length + leafKeyLength == keyPath.Length && path.Append(nodeKey[..leafKeyLength]) == keyPath && Pass(record.LeafValue.Span, action, arg);
                case NodeRecordKind.Extension:
                    int keyLength = view.KeyLength(0);
                    if (keyLength > keyPath.Length - path.Length) return false;

                    view.CopyKey(0, nodeKey);
                    path.AppendMut(nodeKey[..keyLength]);
                    if (!keyPath.StartsWith(path)) return false;

                    child = view.Child(0);
                    break;
                default:
                    int nibble = keyPath[path.Length];
                    path.AppendMut(nibble);
                    child = view.Child(nibble);
                    break;
            }
        }
    }

    private static bool Pass<TArg>(ReadOnlySpan<byte> value, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        action(value, arg);
        return true;
    }
}
