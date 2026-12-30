// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Memory;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Merge.Plugin.GC;

public class NoSyncGcRegionStrategy : IGCStrategy
{
    private readonly ISyncStatusTracker _syncStatusTracker;
    private readonly bool _canStartNoGCRegion;
    private readonly (GcLevel GCGenerationToCollect, GcCompaction AggressivelyCompactMemory) _gcParams;

    public NoSyncGcRegionStrategy(ISyncStatusTracker syncStatusTracker, IMergeConfig mergeConfig)
    {
        _syncStatusTracker = syncStatusTracker;
        _canStartNoGCRegion = mergeConfig.PrioritizeBlockLatency;
        CollectionsPerDecommit = mergeConfig.CollectionsPerDecommit;
        DecommitMemoryLoadPercent = mergeConfig.DecommitMemoryLoadPercent;
        CollectionsPerUnconditionalDecommit = mergeConfig.CollectionsPerUnconditionalDecommit;
        GcLevel gcLevel = (GcLevel)Math.Min((int)GcLevel.Gen2, (int)mergeConfig.SweepMemory);
        GcCompaction gcCompaction = (GcCompaction)Math.Min((int)GcCompaction.Full, (int)mergeConfig.CompactMemory);
        _gcParams = (gcLevel, gcCompaction);
        PostBlockDelayMs = mergeConfig.PostBlockGcDelayMs ?? (int)((mergeConfig.SecondsPerSlot * 1000) / 8);
    }

    public int CollectionsPerDecommit { get; }
    public int DecommitMemoryLoadPercent { get; }
    public int CollectionsPerUnconditionalDecommit { get; }
    public int PostBlockDelayMs { get; }

    public bool CanStartNoGCRegion() => _canStartNoGCRegion && _syncStatusTracker.Current == SyncStatus.WaitingForBlock;
    public (GcLevel, GcCompaction) GetForcedGCParams() => _gcParams;
}
