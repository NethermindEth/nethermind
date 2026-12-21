// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Numerics;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.NodeBuffer;

/// <summary>The part of <see cref="NodeRecordBufferVisitor{TNodeContext}"/> that does not depend on the node context, so it is compiled once.</summary>
internal abstract class NodeRecordBufferVisitor(
    ReadOnlySnapshotBundle bundle,
    Snapshot? stateSnapshot,
    VisitingStats? diagnostics,
    ReadFlags readFlags)
{
    private static readonly ReadOnlySpanAction<byte, LoadTarget> Decode = static (rlp, target) => target.Record = DecodeRecord(rlp, target.Hash, target.Buffer);

    private readonly INodeRecordBuffer? _nodeRecordBuffer = stateSnapshot?.BufferPin?.Buffer;

    /// <summary>Loads a trie's root, starting at the record the state's snapshot finds by hash, as block processing does.</summary>
    /// <param name="address">The storage trie's address hash, or null for the state trie.</param>
    /// <param name="buffer">As for <see cref="TryLoad"/>.</param>
    /// <returns>False when neither the buffer nor persistence holds it.</returns>
    protected bool TryLoadRoot(Hash256? address, in ValueHash256 rootHash, DecodeBuffer buffer, out NodeRecord root)
    {
        RecordLookup(TreePath.Empty);
        return TryLoad(address, TreePath.Empty, rootHash, stateSnapshot?.ResolveRoot(address, rootHash) ?? 0, buffer, out root);
    }

    /// <summary>Loads the node <paramref name="hash"/> names at <paramref name="path"/>: the buffer record at <paramref name="pointer"/>, otherwise the record of the RLP the persisted snapshots or persistence hold.</summary>
    /// <remarks>A record decoded from RLP has no child pointers, so every node below it is loaded from persistence too.</remarks>
    /// <param name="address">The storage trie's address hash, or null for the state trie.</param>
    /// <param name="buffer">The walking worker's buffer, which a record decoded from RLP is written to.</param>
    /// <returns>False when neither holds it.</returns>
    protected bool TryLoad(Hash256? address, in TreePath path, in ValueHash256 hash, ulong pointer, DecodeBuffer buffer, out NodeRecord record)
    {
        if (pointer != 0 && _nodeRecordBuffer is not null && _nodeRecordBuffer.TryLocate(pointer, out record))
        {
            Nethermind.Trie.Pruning.Metrics.IncrementLoadedFromCacheNodesCount();
            return true;
        }

        diagnostics?.RecordCacheMiss();
        NodeRecord? loaded = null;
        Persistence.StorageTrieBuckets.Probe.Source probeSource = Persistence.StorageTrieBuckets.Probe.Enter(Persistence.StorageTrieBuckets.Probe.Source.Visitor);
        try
        {
            bundle.TryLoadPersistedRlp(address, path, hash, readFlags, Decode, new LoadTarget(in hash, buffer, ref loaded));
        }
        finally
        {
            Persistence.StorageTrieBuckets.Probe.Exit(probeSource);
        }
        record = loaded.GetValueOrDefault();
        return loaded.HasValue;
    }

    /// <summary>The record of a child embedded in its parent's record, written to <paramref name="buffer"/>.</summary>
    protected static NodeRecord InlineRecord(in ChildRef child, DecodeBuffer buffer) => DecodeRecord(child.InlineRlp, default, buffer);

    protected void RecordLookup(in TreePath path)
    {
        diagnostics?.RecordLookup();
        diagnostics?.ObserveDepth(path.Length);
    }

    /// <returns>The record of <paramref name="rlp"/> with every child pointer 0, written to <paramref name="buffer"/>.</returns>
    private static NodeRecord DecodeRecord(ReadOnlySpan<byte> rlp, in ValueHash256 hash, DecodeBuffer buffer)
    {
        NodeRecordCodec.Decode(rlp, out NodeRecordKind kind, out ushort hashMask);
        byte[] record = buffer.Reserve(NodeRecordCodec.Length(BitOperations.PopCount(hashMask), rlp.Length));
        NodeRecordCodec.WriteFromRlp(rlp, kind, hashMask, hash, 0, record);
        return new NodeRecord(record, 0);
    }

    /// <summary>The pooled array one worker of a walk decodes records into, each overwriting the last.</summary>
    /// <remarks>
    /// A record is only read until the walk descends below it: a branch or extension copies its child references out first, and an
    /// account leaf is decoded and visited before its storage root is loaded.
    /// </remarks>
    protected sealed class DecodeBuffer : IDisposable
    {
        /// <summary>Fits any branch, extension, account or storage slot record.</summary>
        private const int MinLength = 1024;

        private byte[]? _array;

        /// <returns>The array, rented anew first when there is none or it is shorter than <paramref name="length"/>.</returns>
        public byte[] Reserve(int length)
        {
            if (_array is not null && _array.Length >= length) return _array;

            Dispose();
            return _array = ArrayPool<byte>.Shared.Rent(Math.Max(length, MinLength));
        }

        /// <summary>Returns the array to the pool; a later <see cref="Reserve"/> rents another.</summary>
        public void Dispose()
        {
            if (_array is null) return;

            ArrayPool<byte>.Shared.Return(_array);
            _array = null;
        }
    }

    private readonly ref struct LoadTarget
    {
        public readonly ref readonly ValueHash256 Hash;
        public readonly DecodeBuffer Buffer;
        public readonly ref NodeRecord? Record;

        public LoadTarget(ref readonly ValueHash256 hash, DecodeBuffer buffer, ref NodeRecord? record)
        {
            Hash = ref hash;
            Buffer = buffer;
            Record = ref record;
        }
    }
}

/// <summary>Runs a tree visitor over the tries of a <see cref="ReadOnlySnapshotBundle"/> by following trie node buffer record pointers.</summary>
/// <remarks>
/// Calls the visitor as <see cref="PatriciaTree.Accept{TNodeContext}"/> does. Each trie starts at the root record the state's snapshot
/// finds by hash, as block processing does, and each child at the record its parent points at. A node no pointer resolves, and every node
/// below it, is loaded by path from the persisted snapshots and persistence instead. The walk reads only records, and hands them to the visitor.
/// Each worker decodes the records it loads from RLP into one <see cref="NodeRecordBufferVisitor.DecodeBuffer"/> of its own.
/// Records are borrowed under the caller's pins, so every parallel worker joins before <see cref="Accept"/> returns.
/// </remarks>
/// <param name="stateSnapshot">The in-memory snapshot of the visited state, whose buffer holds its records; null when the state is persisted.</param>
internal sealed class NodeRecordBufferVisitor<TNodeContext>(
    ReadOnlySnapshotBundle bundle,
    Snapshot? stateSnapshot,
    INodeRecordVisitor<TNodeContext> visitor,
    VisitingOptions options,
    VisitingStats? diagnostics)
    : NodeRecordBufferVisitor(bundle, stateSnapshot, diagnostics, visitor.ExtraReadFlag | (visitor.IsRangeScan ? ReadFlags.HintReadAhead : ReadFlags.None))
    where TNodeContext : struct, INodeContext<TNodeContext>
{
    private const long SubtreeSizeThreshold = 256 * 1024;
    private readonly ConcurrencyController _workers = new(options.MaxDegreeOfParallelism);
    private readonly DecodeBuffer _buffer = new();

    /// <param name="address">The address hash of the storage trie at <paramref name="rootHash"/>, to visit that trie alone as <see cref="PatriciaTree.Accept{TNodeContext}"/> does given a storage address; null for the state trie.</param>
    public void Accept(Hash256 rootHash, Hash256? address)
    {
        if (!visitor.IsFullDbScan) visitor.VisitTree(default, rootHash);
        if (rootHash == Keccak.EmptyTreeHash)
        {
            if (visitor.IsFullDbScan) visitor.VisitTree(default, rootHash);
            return;
        }

        if (!TryLoadRoot(address, rootHash, _buffer, out NodeRecord root))
        {
            visitor.VisitMissingNode(default, rootHash);
            return;
        }

        if (visitor.IsFullDbScan) visitor.VisitTree(default, rootHash);
        Visit(root, default, address, TreePath.Empty, long.MaxValue, _buffer);
        _buffer.Dispose();
    }

    /// <summary>Whether the visitor descends into <paramref name="child"/>, counting a lookup of it when it is referenced by hash.</summary>
    private bool ShouldVisit(in ChildRef child, in TNodeContext childContext, in TreePath childPath)
    {
        if (child.Kind != ChildRefKind.Hash) return visitor.ShouldVisit(childContext, default);

        RecordLookup(childPath);
        return visitor.ShouldVisit(childContext, child.Data);
    }

    private long Descend(in ChildRef child, in TNodeContext context, Hash256? address, in TreePath path, long sizeHint, DecodeBuffer buffer)
    {
        if (child.Kind == ChildRefKind.Inline) return Visit(InlineRecord(child, buffer), context, address, path, sizeHint, buffer);
        if (TryLoad(address, path, child.Data, child.Pointer, buffer, out NodeRecord record)) return Visit(record, context, address, path, sizeHint, buffer);

        visitor.VisitMissingNode(context, child.Data);
        return 1;
    }

    private long Visit(NodeRecord record, in TNodeContext context, Hash256? address, TreePath path, long sizeHint, DecodeBuffer buffer)
    {
        long size = 1;
        sizeHint--;
        switch (record.Kind)
        {
            case NodeRecordKind.HashedBranch:
            case NodeRecordKind.InlineBranch:
                visitor.VisitBranch(context, record.View);
                size += VisitBranch(record, context, address, path, sizeHint, buffer);
                break;
            case NodeRecordKind.Extension:
                visitor.VisitExtension(context, record.View);
                size += VisitExtension(record, context, address, path, sizeHint, buffer);
                break;
            case NodeRecordKind.Leaf:
                visitor.VisitLeaf(context, record.View);
                if (address is null && visitor.ExpectAccounts) size += VisitAccount(record, context, path, sizeHint, buffer);
                break;
            default:
                throw new TrieException($"An attempt was made to visit a {record.Kind} record");
        }
        return size;
    }

    private long VisitExtension(NodeRecord extension, in TNodeContext context, Hash256? address, TreePath path, long sizeHint, DecodeBuffer buffer)
    {
        NodeRecordRef view = extension.View;
        Span<byte> key = stackalloc byte[view.KeyLength(0)];
        view.CopyKey(0, key);
        path.AppendMut(key);
        TNodeContext childContext = context.Add(key);
        ChildRef child = view.Child(0);
        return ShouldVisit(child, childContext, path) ? Descend(child, childContext, address, path, sizeHint, buffer) : 0;
    }

    private long VisitAccount(NodeRecord leaf, in TNodeContext context, TreePath path, long sizeHint, DecodeBuffer buffer)
    {
        RlpReader reader = new(leaf.LeafValue.Span);
        if (!AccountDecoder.Instance.TryDecodeStruct(ref reader, out AccountStruct account))
            throw new InvalidDataException("Non storage leaf should be an account");

        NodeRecordRef view = leaf.View;
        Span<byte> key = stackalloc byte[view.KeyLength(0)];
        view.CopyKey(0, key);
        TNodeContext leafContext = context.Add(key);
        visitor.VisitAccount(leafContext, view, account);
        if (!account.HasStorage || !visitor.ShouldVisit(leafContext, account.StorageRoot)) return 0;

        path.AppendMut(key);
        Hash256 address = path.Path.ToCommitment();
        if (TryLoadRoot(address, account.StorageRoot, buffer, out NodeRecord storageRoot))
            return Visit(storageRoot, leafContext.AddStorage(address), address, TreePath.Empty, sizeHint, buffer);

        visitor.VisitMissingNode(leafContext, account.StorageRoot);
        return 0;
    }

    private long VisitBranch(NodeRecord branch, in TNodeContext context, Hash256? address, TreePath path, long sizeHint, DecodeBuffer buffer)
    {
        Span<ChildRef> children = stackalloc ChildRef[TrieNode.BranchesCount];
        branch.View.CopyChildren(children);
        int childCount = 0;
        foreach (ChildRef child in children)
        {
            if (child.Kind != ChildRefKind.Empty) childCount++;
        }

        // As in TrieNodeTraverser: fanning out only over the top state levels and the top storage level, splitting the size hint
        // among the children there, and keeping the last child for this thread rather than idling until the workers finish.
        bool parallel = options.MaxDegreeOfParallelism != 1 && path.Length <= (address is null ? 2 : 1);
        sizeHint /= parallel ? childCount : TrieNode.BranchesCount;
        List<Task<long>>? tasks = null;
        long size = 0;
        int handledChildren = 0;
        try
        {
            for (int i = 0; i < TrieNode.BranchesCount; i++)
            {
                ChildRef child = children[i];
                if (child.Kind == ChildRefKind.Empty) continue;
                handledChildren++;
                TreePath childPath = path.Append(i);
                TNodeContext childContext = context.Add((byte)i);
                if (!ShouldVisit(child, childContext, childPath)) continue;

                if (parallel && handledChildren < childCount && sizeHint > SubtreeSizeThreshold && _workers.TryTakeSlot(out ConcurrencyController.Slot slot))
                {
                    tasks ??= [];
                    tasks.Add(DescendInWorker(slot, child, childContext, address, childPath, sizeHint));
                }
                else
                {
                    // Changing the size hint mid-iteration is deliberate, as in TrieNodeTraverser.
                    sizeHint = Descend(child, childContext, address, childPath, sizeHint, buffer);
                    size += sizeHint;
                }
            }
        }
        finally
        {
            // Borrowed buffer records must outlive every worker, even when a callback on this thread fails. Waiting on each worker,
            // not on Task.WhenAll, lets this thread run one that has not started, and suppressing their exceptions here keeps the
            // exception this thread is unwinding with.
            if (tasks is not null)
            {
                foreach (Task task in tasks) task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            }
        }

        if (tasks is not null)
        {
            foreach (Task<long> task in tasks) size += task.GetAwaiter().GetResult();
        }
        return size;
    }

    /// <summary>Descends into <paramref name="child"/> on a worker with a decode buffer of its own, which releases <paramref name="slot"/> when done.</summary>
    /// <remarks>Kept out of <see cref="VisitBranch"/> so that its closure is allocated only when a worker starts, not for every child.</remarks>
    private Task<long> DescendInWorker(ConcurrencyController.Slot slot, ChildRef child, TNodeContext context, Hash256? address, TreePath path, long sizeHint) =>
        Task.Run(() =>
        {
            using ConcurrencyController.Slot worker = slot;
            using DecodeBuffer buffer = new();
            return Descend(child, context, address, path, sizeHint, buffer);
        });
}
