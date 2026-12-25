// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Serialization.FluentRlp;
using Nethermind.State.Flat.History.Walk;
using Nethermind.Trie;
using Nethermind.Core.Collections;

namespace Nethermind.State.Flat.History.Proofs;

internal sealed class HistoricalTrieNodeBuilder
{
    private readonly TrieHistoryScope _scope;
    private readonly ulong _block;
    private readonly ResolutionBudget _budget;
    private readonly int _fanOut;
    private readonly ArchiveProofNodeCache? _cache;
    private readonly ParallelOptions _fanOutOptions;
    private ConcurrentDictionary<TreePath, byte[]>? _prefetched;
    // A composed node takes a child its rows record as empty as empty instead of rebuilding it from the history rows:
    // a small trie has many empty children at the composed depth, and each rebuild reads every history row under the
    // child's path. The current writers never record a present child as empty, and if one ever did, the node or an
    // ancestor misses its hash check and LoadRlp resolves it again with this trust turned off.
    private int _trustedEmptyChildren;
    private bool _distrustEmptyChildren;

    public HistoricalTrieNodeBuilder(TrieHistoryScope scope, ulong block, ResolutionBudget budget, int fanOut, ArchiveProofNodeCache? cache)
    {
        _scope = scope;
        _block = block;
        _budget = budget;
        _fanOut = fanOut;
        _cache = cache;
        _fanOutOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, fanOut), CancellationToken = budget.CancellationToken };
    }

    /// <param name="fromCache">True when the node cache served the node; a prefetched or rebuilt node is a miss.</param>
    public byte[] LoadRlp(in TreePath path, in ValueHash256 expected, out bool fromCache)
    {
        if (_cache is not null && _cache.TryGet(expected, out byte[]? cached) && cached is not null)
        {
            fromCache = true;
            return cached;
        }

        fromCache = false;

        if (_prefetched is not null && _prefetched.TryRemove(path, out byte[]? prefetched) && ValueKeccak.Compute(prefetched) == expected) return Publish(expected, prefetched);

        bool rebuilt = false;
        int trustedBefore = Volatile.Read(ref _trustedEmptyChildren);
        byte[]? rlp = _scope.IsComposed(path.Length) || _scope.HasCommitmentRows(path.Length) ? ResolveRlp(path, _fanOut > 1, out rebuilt) : null;
        if (rlp is not null && ValueKeccak.Compute(rlp) == expected) return Publish(expected, rlp);

        if (!rebuilt && Volatile.Read(ref _trustedEmptyChildren) != trustedBefore)
        {
            _distrustEmptyChildren = true;
            try
            {
                rlp = ResolveRlp(path, _fanOut > 1, out rebuilt);
            }
            finally
            {
                _distrustEmptyChildren = false;
            }

            if (rlp is not null && ValueKeccak.Compute(rlp) == expected) return Publish(expected, rlp);
        }

        if (!rebuilt) rlp = RebuildRlp(path, _fanOut > 1);
        if (rlp is not null && ValueKeccak.Compute(rlp) == expected) return Publish(expected, rlp);

        throw new StateUnavailableException(
            $"The node at {path} as of block {_block} rebuilt to {(rlp is null ? "nothing" : ValueKeccak.Compute(rlp).ToString())} instead of the " +
            $"{expected} its parent commits to. The flat history rows below that path do not reproduce the proven " +
            "state root, so no proof is served for this height.");
    }

    private byte[] Publish(in ValueHash256 hash, byte[] rlp)
    {
        _cache?.Set(hash, rlp);
        return rlp;
    }

    public ParallelOptions FanOutOptions => _fanOutOptions;

    public void CollectPrefetch(in ValueHash256 fullPath, ICollection<(HistoricalTrieNodeBuilder Builder, TreePath Path)> work, int fromDepth = 0)
    {
        _prefetched ??= new ConcurrentDictionary<TreePath, byte[]>();
        int depth = 0;
        while (depth < CommitmentDepthPolicy.MaxTrieDepth && (_scope.HasCommitmentRows(depth) || _scope.IsComposed(depth))) depth++;
        for (int length = fromDepth; length < depth; length++)
        {
            if (_scope.IsComposed(length)) continue;

            TreePath prefix = new(fullPath, CommitmentDepthPolicy.MaxTrieDepth);
            prefix.TruncateMut(length);
            work.Add((this, prefix));
        }
    }

    public void PrefetchOne(in TreePath path)
    {
        _prefetched ??= new ConcurrentDictionary<TreePath, byte[]>();
        byte[]? rlp = ResolveRlp(path, parallelChildren: _fanOut > 1, allowRebuild: false);
        if (rlp is not null) _prefetched[path] = rlp;
    }

    public static void Prefetch(IReadOnlyList<(HistoricalTrieNodeBuilder Builder, TreePath Path)> work, ParallelOptions options)
    {
        using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(
            options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Environment.ProcessorCount);
        ParallelUnbalancedWork.For(0, work.Count, options, work, static (i, items) =>
        {
            (HistoricalTrieNodeBuilder Builder, TreePath Path) item = items[i];
            byte[]? rlp = item.Builder.ResolveRlp(item.Path, parallelChildren: item.Path.Length == 0 && item.Builder._fanOut > 1, allowRebuild: false);
            if (rlp is not null) item.Builder._prefetched![item.Path] = rlp;
            return items;
        });
    }

    private byte[]? ResolveRlp(in TreePath path, bool parallelChildren, bool allowRebuild = true) => ResolveRlp(path, parallelChildren, out _, out _, allowRebuild);

    private byte[]? ResolveRlp(in TreePath path, bool parallelChildren, out bool rebuilt, bool allowRebuild = true) =>
        ResolveRlp(path, parallelChildren, out rebuilt, out _, allowRebuild);

    /// <param name="empty">True when the rows say no node is at the path as of the block, so a null result needs no rebuild.</param>
    private byte[]? ResolveRlp(in TreePath path, bool parallelChildren, out bool rebuilt, out bool empty, bool allowRebuild = true)
    {
        rebuilt = false;
        empty = false;
        if (_scope.IsComposed(path.Length)) return Compose(path, parallelChildren, allowRebuild);
        if (!_scope.HasCommitmentRows(path.Length))
        {
            rebuilt = allowRebuild;
            return allowRebuild ? RebuildRlp(path, parallelChildren) : null;
        }

        if (_scope.MayHaveExactRows(path.Length))
        {
            using CommitmentStore.RowChain exact = _scope.OpenRows(path, exact: true, _block, _budget, bounded: !allowRebuild && path.Length > 0);
            if (exact.MoveNext() && ParentRowCodec.IsValid(exact.CurrentValue) && exact.CurrentSuffix <= _block)
            {
                if (path.Length == 0) _scope.NoteRootLastBlock(ParentRowCodec.LastBlock(exact.CurrentValue));
                if (DemotionCannotHideNewerRows(exact.CurrentSuffix) || !NewerCheckpointRowExists(path, ParentRowCodec.LastBlock(exact.CurrentValue)))
                {
                    if (ParentRowCodec.IsEmptyRow(exact.CurrentValue))
                    {
                        empty = true;
                        return null;
                    }

                    if (TryMaterialize(exact, out byte[]? fromExact) && fromExact is not null) return fromExact;
                }
            }
        }

        return ResolveCheckpointed(path, parallelChildren, allowRebuild, out rebuilt, out empty);
    }

    private bool DemotionCannotHideNewerRows(ulong exactRowBlock) => _scope.Policy.Epoch(exactRowBlock) == _scope.Policy.Epoch(_block);

    private bool NewerCheckpointRowExists(in TreePath path, ulong exactLastBlock)
    {
        using CommitmentStore.RowChain chain = _scope.OpenRows(path, exact: false, _scope.Policy.WindowAtOrBelow(_block) + 1, _budget);
        return chain.MoveNext() && ParentRowCodec.IsValid(chain.CurrentValue) && ParentRowCodec.LastBlock(chain.CurrentValue) > exactLastBlock && ParentRowCodec.LastBlock(chain.CurrentValue) <= _block;
    }

    private byte[]? ResolveCheckpointed(in TreePath path, bool parallelChildren, bool allowRebuild, out bool rebuilt, out bool empty)
    {
        rebuilt = false;
        empty = false;
        ulong anchor = _scope.Policy.WindowAtOrBelow(_block);
        using CommitmentStore.RowChain chain = _scope.OpenRows(path, exact: false, anchor + 1, _budget, bounded: !allowRebuild && path.Length > 0);
        if (!chain.MoveNext() || !ParentRowCodec.IsValid(chain.CurrentValue))
        {
            rebuilt = allowRebuild;
            return allowRebuild ? RebuildRlp(path, parallelChildren) : null;
        }

        if (path.Length == 0) _scope.NoteRootLastBlock(ParentRowCodec.LastBlock(chain.CurrentValue));
        if (chain.CurrentSuffix <= anchor || ParentRowCodec.LastBlock(chain.CurrentValue) <= _block)
        {
            if (TryMaterialize(chain, out byte[]? settled))
            {
                empty = settled is null;
                return settled;
            }

            rebuilt = allowRebuild;
            return allowRebuild ? RebuildRlp(path, parallelChildren) : null;
        }

        ReadOnlySpan<byte> movedRow = chain.CurrentValue;
        if (!ParentRowCodec.IsBranchRow(movedRow))
        {
            rebuilt = allowRebuild;
            return allowRebuild ? RebuildRlp(path, parallelChildren) : null;
        }

        ushort presenceMoved = ParentRowCodec.Presence(movedRow);
        ushort changed = ParentRowCodec.Changed(movedRow);
        ChildVector children = ChildVector.Rent();
        try
        {
            ushort presenceAnchor = 0;
            using (CommitmentStore.RowChain anchored = _scope.OpenRows(path, exact: false, anchor, _budget))
            {
                if (anchored.MoveNext() && ParentRowCodec.IsBranchRow(anchored.CurrentValue))
                {
                    presenceAnchor = ParentRowCodec.Presence(anchored.CurrentValue);
                    ushort fromAnchor = (ushort)(presenceMoved & ~changed & presenceAnchor);
                    FillFromChainIncludingCurrent(anchored, fromAnchor, children);
                    if ((fromAnchor & ~children.Presence) != 0)
                    {
                        rebuilt = allowRebuild;
                        return allowRebuild ? RebuildRlp(path, parallelChildren) : null;
                    }
                }
            }

            ushort recompute = (ushort)(changed | (presenceAnchor & ~presenceMoved) | (presenceMoved & ~presenceAnchor & ~changed));
            return ResolveChangedChildren(path, recompute, children, parallelChildren, allowRebuild) ? BranchRlp.Encode(children) : null;
        }
        finally
        {
            ChildVector.Return(children);
        }
    }

    private bool ResolveChangedChildren(in TreePath path, ushort changed, ChildVector children, bool parallelChildren, bool allowRebuild)
    {
        int unresolved = 0;
        if (parallelChildren)
        {
            TreePath parent = path;
            RunFanOut(index =>
            {
                if (((changed >> index) & 1) == 1 && !ResolveChild(parent.Append(index), children, index, allowRebuild)) Interlocked.Increment(ref unresolved);
            });

            return unresolved == 0;
        }

        for (int index = 0; index < BranchRlp.ChildCount; index++)
        {
            if (((changed >> index) & 1) == 1 && !ResolveChild(path.Append(index), children, index, allowRebuild)) return false;
        }

        return true;
    }

    private void RunFanOut(Action<int> child)
    {
        using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Math.Max(1, _fanOut));
        ParallelUnbalancedWork.For(0, BranchRlp.ChildCount, _fanOutOptions, child);
    }

    private byte[]? Compose(in TreePath path, bool parallelChildren, bool allowRebuild)
    {
        byte[]?[] children = new byte[]?[BranchRlp.ChildCount];
        int unknown = 0;
        if (parallelChildren)
        {
            TreePath parent = path;
            RunFanOut(index =>
            {
                children[index] = ResolveComposedChild(parent.Append(index), allowRebuild, out bool known);
                if (!known) Interlocked.Increment(ref unknown);
            });
        }
        else
        {
            for (int index = 0; index < BranchRlp.ChildCount; index++)
            {
                children[index] = ResolveComposedChild(path.Append(index), allowRebuild, out bool known);
                if (!known) unknown++;
            }
        }

        if (!allowRebuild && unknown > 0) return null;

        NodeView[] views = new NodeView[BranchRlp.ChildCount];
        try
        {
            NodeViews.FromChildrenRlp(children, views);
            PublishChildren(children, views);

            NodeView composed = NodeViews.Combine(views);
            try
            {
                return composed.Kind == NodeViewKind.Empty ? null : composed.Rlp.ToArray();
            }
            finally
            {
                composed.Release();
            }
        }
        catch (Exception e) when (e is RlpReaderException or InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return null;
        }
        finally
        {
            foreach (NodeView view in views) view.Release();
        }
    }

    private bool ResolveChild(in TreePath childPath, ChildVector children, int index, bool allowRebuild)
    {
        byte[]? rlp = ResolveRlp(childPath, parallelChildren: false, allowRebuild);
        if (rlp is null)
        {
            children.Clear(index);
            return allowRebuild;
        }

        if (rlp.Length < Hash256.Size)
        {
            children.Set(index, rlp);
            return true;
        }

        ValueHash256 hash = ValueKeccak.Compute(rlp);
        children.SetHash(index, hash);
        _cache?.Set(hash, rlp);
        return true;
    }

    private bool TryMaterialize(CommitmentStore.RowChain chain, out byte[]? rlp)
    {
        ReadOnlySpan<byte> newest = chain.CurrentValue;
        if (!ParentRowCodec.IsBranchRow(newest))
        {
            rlp = ParentRowCodec.IsWholeNodeRow(newest) ? ParentRowCodec.WholeNodeRlp(newest).ToArray() : null;
            return true;
        }

        ushort presence = ParentRowCodec.Presence(newest);
        if (presence == 0)
        {
            rlp = null;
            return true;
        }

        ChildVector children = ChildVector.Rent();
        try
        {
            ushort missing = (ushort)(presence & ~ParentRowCodec.Fill(newest, presence, children));
            while (missing != 0 && chain.MoveNext())
            {
                ReadOnlySpan<byte> older = chain.CurrentValue;
                if (!ParentRowCodec.IsBranchRow(older)) break;

                missing = (ushort)(missing & ~ParentRowCodec.Fill(older, missing, children));
            }

            rlp = missing == 0 ? BranchRlp.Encode(children) : null;
            return missing == 0;
        }
        finally
        {
            ChildVector.Return(children);
        }
    }

    private static void FillFromChainIncludingCurrent(CommitmentStore.RowChain chain, ushort wanted, ChildVector children)
    {
        ushort missing = (ushort)(wanted & ~ParentRowCodec.Fill(chain.CurrentValue, wanted, children));
        while (missing != 0 && chain.MoveNext())
        {
            ReadOnlySpan<byte> row = chain.CurrentValue;
            if (!ParentRowCodec.IsBranchRow(row)) return;

            missing = (ushort)(missing & ~ParentRowCodec.Fill(row, missing, children));
        }
    }

    private byte[]? RebuildRlp(in TreePath path, bool parallelChildren)
    {
        bool enumerateByChild = parallelChildren && path.Length == 0;
        using ArrayPoolList<TrieLeaf> leaves = enumerateByChild ? EnumerateLeavesByChild(path) : new(0);
        if (!enumerateByChild) _scope.EnumerateLeaves(path, _block, _budget, leaves);

        TrieNode? node = SparseTrieBuilder.Build(leaves, path);
        if (node is null) return null;

        PublishSubtree(node);
        return node.FullRlp.ToArray();
    }

    private ArrayPoolList<TrieLeaf> EnumerateLeavesByChild(in TreePath path)
    {
        ArrayPoolList<TrieLeaf>[] parts = new ArrayPoolList<TrieLeaf>[BranchRlp.ChildCount];
        for (int index = 0; index < parts.Length; index++) parts[index] = new(0);
        try
        {
            TreePath parent = path;
            RunFanOut(index => _scope.EnumerateLeaves(parent.Append(index), _block, _budget, parts[index]));
            int total = 0;
            foreach (ArrayPoolList<TrieLeaf> part in parts) total += part.Count;
            ArrayPoolList<TrieLeaf> leaves = [with(total)];
            foreach (ArrayPoolList<TrieLeaf> part in parts) leaves.AddRange(part.AsSpan());
            return leaves;
        }
        finally
        {
            foreach (ArrayPoolList<TrieLeaf> part in parts) part.Dispose();
        }
    }

    // The views already hold each child's keccak, so the cache can serve the children a later proof descends into.
    private void PublishChildren(byte[]?[] children, NodeView[] views)
    {
        if (_cache is null) return;

        for (int index = 0; index < BranchRlp.ChildCount; index++)
        {
            if (children[index] is { Length: >= Hash256.Size } child) _cache.Set(views[index].Hash, child);
        }
    }

    private byte[]? ResolveComposedChild(in TreePath childPath, bool allowRebuild, out bool known)
    {
        known = true;
        if (_prefetched is not null && _prefetched.TryGetValue(childPath, out byte[]? prefetched)) return prefetched;

        byte[]? rlp = ResolveRlp(childPath, parallelChildren: false, out bool rebuilt, out bool empty, allowRebuild);
        if (rlp is not null || rebuilt) return rlp;
        if (empty && !_distrustEmptyChildren)
        {
            Interlocked.Increment(ref _trustedEmptyChildren);
            return null;
        }
        if (allowRebuild) return RebuildRlp(childPath, parallelChildren: false);

        known = false;
        return null;
    }

    private void PublishSubtree(TrieNode node)
    {
        if (_cache is null) return;

        int children = node.IsBranch ? BranchRlp.ChildCount : node.IsExtension ? 1 : 0;
        for (int index = 0; index < children; index++)
        {
            if (!node.TryGetDirtyChild(index, out TrieNode? child)) continue;

            if (child.Keccak is { } keccak && child.FullRlp.ToArray() is { } rlp) _cache.Set(keccak.ValueHash256, rlp);
            PublishSubtree(child);
        }
    }
}
