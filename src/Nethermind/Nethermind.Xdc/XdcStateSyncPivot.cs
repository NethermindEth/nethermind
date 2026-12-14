// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using ConcurrentCollections;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Synchronization.FastSync;
using Nethermind.Core.Extensions;

namespace Nethermind.Xdc;

public class XdcStateSyncPivot(
    IBlockTree blockTree,
    ISyncConfig syncConfig,
    IXdcStateSyncSnapshotManager syncSnapshotManager,
    ILogManager logManager) : IStateSyncPivot
{
    private readonly IBlockTree _blockTree = blockTree;
    private readonly ISyncConfig _syncConfig = syncConfig;
    private readonly ILogger _logger = logManager.GetClassLogger<XdcStateSyncPivot>();
    private readonly Queue<XdcBlockHeader> _targets = new();
    private XdcBlockHeader? _pivotHeader;
    private bool _initialized;
    private BlockHeader? _invalidTarget;
    private string? _pendingReason;

    private readonly IXdcStateSyncSnapshotManager _syncSnapshotManager = syncSnapshotManager;

    public BlockHeader? GetPivotHeader()
    {
        EnsureInitialized();

        if (_targets.Count > 0)
        {
            return _targets.Peek();
        }

        return _pivotHeader;
    }

    public void OnStateSynced(BlockHeader pivot)
    {
        if (_targets.TryPeek(out XdcBlockHeader? target) && target.Hash == pivot.Hash)
        {
            _syncSnapshotManager.StoreSnapshot(target);
            _targets.Dequeue();
        }
    }

    public void UpdateHeaderForcefully() { }

    public BlockHeader? CheckForInvalidTarget()
    {
        BlockHeader? invalidTarget = Volatile.Read(ref _invalidTarget);
        if (invalidTarget is not null || _pivotHeader is null) return invalidTarget;

        if (!_blockTree.IsMainChain(_pivotHeader)) invalidTarget = _pivotHeader;
        else if (_targets.TryPeek(out XdcBlockHeader? target) && !_blockTree.IsMainChain(target)) invalidTarget = target;

        return invalidTarget is null
            ? Volatile.Read(ref _invalidTarget)
            : Interlocked.CompareExchange(ref _invalidTarget, invalidTarget, null) ?? invalidTarget;
    }

    public ConcurrentHashSet<Hash256> UpdatedStorages { get; } = [];
    public ulong Diff => (_blockTree.BestSuggestedHeader?.Number ?? 0UL).SaturatingSub(_pivotHeader?.Number ?? 0UL);
    public bool CanFinalize(BlockHeader pivot)
    {
        EnsureInitialized();
        return _targets.Count == 0 && _pivotHeader is not null && pivot.Hash == _pivotHeader.Hash;
    }

    /// <remarks>
    /// The pivot header and its gap blocks are downloaded by the header sync, which walks down from the pivot, so
    /// neither is available the moment state sync starts. Initialization stays pending until every required header is
    /// in the block tree; latching a partial target queue would leave the node unable to recover without a restart.
    /// </remarks>
    private void EnsureInitialized()
    {
        if (_initialized) return;

        ulong pivotNumber = _syncConfig.PivotNumber;
        if (pivotNumber == 0)
        {
            _initialized = true;
            return;
        }

        if (_blockTree.FindHeader(pivotNumber) is not XdcBlockHeader pivotHeader)
        {
            LogPending($"pivot block {pivotNumber} is not in the block tree yet");
            return;
        }

        XdcBlockHeader[]? gapBlockHeaders = _syncSnapshotManager.GetGapBlocks(pivotHeader);
        if (gapBlockHeaders is null)
        {
            LogPending($"gap blocks below pivot {pivotNumber} are not in the block tree yet");
            return;
        }

        foreach (XdcBlockHeader gapBlockHeader in gapBlockHeaders)
        {
            _targets.Enqueue(gapBlockHeader);
        }

        _pivotHeader = pivotHeader;
        _initialized = true;

        if (_logger.IsInfo) _logger.Info($"State sync pivot {pivotNumber} ready with {gapBlockHeaders.Length} gap block(s) to sync first.");
    }

    /// <summary>
    /// Reports each distinct wait once, so a node that never resolves is distinguishable from one that resolves late,
    /// and the pivot header arriving without its gap blocks still shows as a change of state.
    /// </summary>
    private void LogPending(string reason)
    {
        if (_pendingReason == reason) return;
        _pendingReason = reason;
        if (_logger.IsInfo) _logger.Info($"Waiting for headers before state sync can start: {reason}.");
    }
}
