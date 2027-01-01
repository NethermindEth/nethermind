// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.State.Repositories;

namespace Nethermind.Blockchain
{
    public partial class BlockTree : IBlockTreeHealer
    {
        // Cap per-flush memory of the upward scan at a few MB (~50-200 B per entry).
        private const int ClearStaleMarkersFlushThreshold = 65_536;

        // Start small so a scan that hits an immediate gap above head avoids reading a full LevelReadChunk
        // of missing keys, while matching DbOnTheRocks.MinPrefetchedBatch so long sweeps prefetch from chunk 1.
        private const int InitialClearStaleMarkersChunk = 16;

        // High-water mark of the highest level that may hold HasBlockOnMainChain = true.
        // Conservative upper bound: initialized to Max(BestKnownNumber, BestKnownBeaconNumber) on level
        // recalculation, raised whenever a writer sets HasBlockOnMainChain = true, and clamped after clean sweeps.
        // BatchWrite's repository lock orders level-writer raises against sweeps across threads; the leaf lock
        // and generation counter synchronize unlocked RecalculateTreeLevels raises and guard against re-entrant
        // raises (including to a level <= current) during an active sweep.
        private readonly Lock _highestCanonicalLevelLock = new();
        private ulong _highestCanonicalLevel;
        private long _highestCanonicalGeneration;

        /// <summary>
        /// Whether a forced head update (FCU reorg) clears canonical markers left above the new head.
        /// </summary>
        /// <remarks>
        /// Overlay trees that discard their writes (eth_simulateV1) turn this off: the levels above the base
        /// head belong to the base tree, and walking them up to <see cref="BestKnownNumber"/> costs a write
        /// per level when the head is far behind, e.g. during snap sync.
        /// </remarks>
        public bool ClearStaleMarkersOnForcedHeadUpdate { get; init; } = true;

        public void HealCanonicalChain(Hash256 startHash, long maxBlockDepth)
        {
            BlockHeader? start = FindHeader(startHash, BlockTreeLookupOptions.None);
            if (start is null) return;

            CanonicalMutationState mutatedCanonical = default;
            long repairedAbove, repairedBelow;
            try
            {
                using BatchWrite batch = _chainLevelInfoRepository.StartBatch();

                repairedAbove = ClearStaleMarkersAbove(start.Number, batch, out _, ref mutatedCanonical, bypassHighWaterMark: true);
                repairedBelow = RepairMarkersBelow(start, maxBlockDepth, batch, ref mutatedCanonical);
            }
            finally
            {
                if (mutatedCanonical.Active) EndCanonicalMutation(in mutatedCanonical);
            }

            if (Logger.IsInfo) Logger.Info($"Canonical chain heal complete: {repairedAbove + repairedBelow} level(s) repaired ({repairedAbove} stale above head cleared, {repairedBelow} incorrect markers fixed).");
        }

        private (ulong Level, long Generation) SnapshotHighestCanonicalLevel()
        {
            using (_highestCanonicalLevelLock.EnterScope())
            {
                return (_highestCanonicalLevel, _highestCanonicalGeneration);
            }
        }

        private void RaiseHighestCanonicalLevel(ulong levelNumber)
        {
            using (_highestCanonicalLevelLock.EnterScope())
            {
                _highestCanonicalGeneration++;
                if (levelNumber > _highestCanonicalLevel)
                {
                    _highestCanonicalLevel = levelNumber;
                }
            }
        }

        private void ClampHighestCanonicalLevel(ulong maxCanonicalLevel, long expectedGeneration)
        {
            using (_highestCanonicalLevelLock.EnterScope())
            {
                if (_highestCanonicalGeneration == expectedGeneration && maxCanonicalLevel < _highestCanonicalLevel)
                {
                    _highestCanonicalLevel = maxCanonicalLevel;
                }
            }
        }

        private long ClearStaleMarkersAbove(
            ulong fromExclusive,
            BatchWrite batch,
            out bool completedSweep,
            ref CanonicalMutationState mutatedCanonical,
            (ulong Start, ulong End)? deletedRange = null,
            ulong? scanThrough = null,
            ulong? clampTo = null,
            bool bypassHighWaterMark = false,
            (ulong Level, long Generation)? snapshot = null)
        {
            // Cap at the highest level we could have written — a corrupted DB must not drive an unbounded scan.
            ulong bestKnown = Math.Max(BestKnownNumber, BestKnownBeaconNumber);
            (ulong observedHighWater, long observedGeneration) = snapshot ?? SnapshotHighestCanonicalLevel();
            ulong upperBound = bypassHighWaterMark ? bestKnown : Math.Min(bestKnown, observedHighWater);
            ulong clampTarget = clampTo ?? fromExclusive;

            if (fromExclusive >= upperBound)
            {
                completedSweep = observedHighWater <= fromExclusive;
                if (completedSweep && deletedRange is null)
                {
                    ClampHighestCanonicalLevel(clampTarget, observedGeneration);
                }

                return 0L;
            }

            long cleared = 0L;
            int writesSinceFlush = 0;
            bool stoppedAtGap = false;
            ulong levelNumber = fromExclusive + 1;
            int chunkSize = InitialClearStaleMarkersChunk;
            int initialCapacity = (int)Math.Min((ulong)LevelReadChunk, upperBound - fromExclusive);
            using ArrayPoolListRef<ulong> chunkNumbers = new(initialCapacity);

            while (levelNumber <= upperBound)
            {
                // Jump over deleted levels: they need no marker writes and may already contain gaps.
                if (deletedRange is { } range && levelNumber >= range.Start && levelNumber <= range.End)
                {
                    if (range.End >= upperBound) break;
                    levelNumber = range.End + 1;
                    continue;
                }

                ulong segmentEnd = upperBound;
                if (deletedRange is { } upcoming && levelNumber < upcoming.Start && upcoming.Start - 1 < segmentEnd)
                {
                    segmentEnd = upcoming.Start - 1;
                }

                int count = (int)Math.Min((ulong)chunkSize, segmentEnd - levelNumber + 1);
                chunkNumbers.Clear();
                for (int i = 0; i < count; i++)
                {
                    chunkNumbers.Add(levelNumber + (ulong)i);
                }

                bool stopScan = false;
                using (IOwnedReadOnlyList<ChainLevelInfo?> levels = _chainLevelInfoRepository.MultiLoadLevel(chunkNumbers))
                {
                    for (int i = 0; i < count; i++)
                    {
                        ulong currentNumber = levelNumber + (ulong)i;
                        ChainLevelInfo? level = levels[i];
                        if (level is null)
                        {
                            // Recovery must reach the old head even when earlier levels are missing.
                            if (currentNumber < scanThrough) continue;
                            if (currentNumber < upperBound) stoppedAtGap = true;
                            stopScan = true;
                            break;
                        }

                        if (level.HasBlockOnMainChain)
                        {
                            BeginCanonicalMutation(ref mutatedCanonical, currentNumber);
                            level.HasBlockOnMainChain = false;
                            _chainLevelInfoRepository.PersistLevel(currentNumber, level, batch);
                            cleared++;

                            if (++writesSinceFlush >= ClearStaleMarkersFlushThreshold)
                            {
                                batch.Flush();
                                writesSinceFlush = 0;
                            }
                        }
                    }
                }

                if (stopScan) break;

                ulong chunkEnd = levelNumber + (ulong)(count - 1);
                if (chunkEnd == upperBound) break;
                levelNumber = chunkEnd + 1;

                if (chunkSize < LevelReadChunk)
                {
                    chunkSize = Math.Min(chunkSize * 4, LevelReadChunk);
                }
            }

            completedSweep = !stoppedAtGap && upperBound >= observedHighWater;
            if (completedSweep && deletedRange is null)
            {
                ClampHighestCanonicalLevel(clampTarget, observedGeneration);
            }

            return cleared;
        }

        private long RepairMarkersBelow(BlockHeader start, long maxBlockDepth, BatchWrite batch, ref CanonicalMutationState mutatedCanonical)
        {
            long repairedCount = 0L;
            long blocksWalked = 0L;
            BlockHeader current = start;
            ulong? highestCanonical = null;

            while (blocksWalked <= maxBlockDepth)
            {
                ChainLevelInfo? level = LoadLevel(current.Number);
                if (level is not null)
                {
                    int? index = level.FindIndex(current.Hash!);
                    if (index is null)
                    {
                        if (Logger.IsWarn) Logger.Warn($"Canonical heal: block {current.Hash} at height {current.Number} not found in any BlockInfo slot — repair halted.");
                        break;
                    }

                    bool needsRepair = index.Value != 0 || !level.HasBlockOnMainChain;

                    if (index.Value != 0 && level.HasBlockOnMainChain)
                    {
                        BeginCanonicalMutation(ref mutatedCanonical, current.Number);
                    }

                    if (index.Value != 0)
                        level.SwapToMain(index.Value);

                    level.HasBlockOnMainChain = true;

                    if (needsRepair)
                    {
                        _chainLevelInfoRepository.PersistLevel(current.Number, level, batch);
                        repairedCount++;
                    }

                    if (highestCanonical is null || current.Number > highestCanonical.Value)
                    {
                        highestCanonical = current.Number;
                    }
                }

                if (current.IsGenesis) break;

                BlockHeader? parent = FindHeader(current.ParentHash!, BlockTreeLookupOptions.None);
                if (parent is null)
                {
                    if (Logger.IsWarn) Logger.Warn($"Canonical heal: parent {current.ParentHash} of block {current.Number} not found — chain may be pruned, repair halted.");
                    break;
                }

                current = parent;
                blocksWalked++;
            }

            if (highestCanonical is not null)
            {
                RaiseHighestCanonicalLevel(highestCanonical.Value);
            }

            return repairedCount;
        }
    }
}
