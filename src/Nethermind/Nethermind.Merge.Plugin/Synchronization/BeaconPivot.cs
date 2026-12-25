// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization;

namespace Nethermind.Merge.Plugin.Synchronization
{
    public class BeaconPivot : IBeaconPivot
    {
        private const ulong DeepReorgStep = 1024;
        private readonly ISyncConfig _syncConfig;
        private readonly IDb _metadataDb;
        private readonly IBlockTree _blockTree;
        private readonly ILogger _logger;
        private readonly IPoSSwitcher _poSSwitcher;
        private readonly Lock _headerSyncLock = new();
        private BlockHeader? _currentBeaconPivot;
        private int _headerSyncStarts;

        Lock? IBeaconPivot.HeaderSyncLock => _headerSyncLock;
        int IBeaconPivot.HeaderSyncStarts => _headerSyncStarts;

        private BlockHeader? CurrentBeaconPivot
        {
            get => Volatile.Read(ref _currentBeaconPivot);
            set
            {
                if (value is not null)
                {
                    Span<byte> buffer = stackalloc byte[Rlp.LengthOfKeccakRlp];
                    _metadataDb.PutSpan(MetadataDbKeys.BeaconSyncPivotHash, Rlp.Encode(value.GetOrCalculateHash(), buffer));
                    _metadataDb.PutSpan(MetadataDbKeys.BeaconSyncPivotNumber, Rlp.Encode(value.Number, buffer));
                }
                else _metadataDb.Delete(MetadataDbKeys.BeaconSyncPivotHash);
                Volatile.Write(ref _currentBeaconPivot, value);
            }
        }


        public BeaconPivot(
            ISyncConfig syncConfig,
            [KeyFilter(DbNames.Metadata)] IDb metadataDb,
            IBlockTree blockTree,
            IPoSSwitcher poSSwitcher,
            ILogManager logManager)
        {
            _syncConfig = syncConfig;
            _metadataDb = metadataDb;
            _blockTree = blockTree;
            _logger = logManager.GetClassLogger<BeaconPivot>();
            _poSSwitcher = poSSwitcher;
            LoadBeaconPivot();
        }

        public ulong PivotNumber => CurrentBeaconPivot?.Number ?? _blockTree.SyncPivot.BlockNumber;

        public Hash256? PivotHash => CurrentBeaconPivot?.Hash ?? _blockTree.SyncPivot.BlockHash;

        public BlockHeader? ProcessDestination { get; set; }
        public bool ShouldForceStartNewSync { get; set; } = false;

        // We actually start beacon header sync from the pivot parent hash because hive test.... And because
        // we can I guess?
        public Hash256? PivotParentHash => CurrentBeaconPivot?.ParentHash;

        // The stopping point (inclusive) for the reverse beacon header sync.
        public ulong PivotDestinationNumber
        {
            get
            {
                if (CurrentBeaconPivot is null)
                {
                    // Need to rethink if this is expected. Maybe it need to forward sync without a pivot.
                    return 0UL;
                }

                // If head is not null, that means we processed some block before.
                // It is possible that the head is lower than the sync pivot (restart with a new pivot) so we need to account for that.
                if (_blockTree.Head is not null && _blockTree.Head?.Number != 0)
                {
                    ulong destination = _blockTree.Head!.Number.SaturatingSub(Reorganization.MaxDepth);

                    // The download ends at the first known block. When it got this far without one, the head is on another branch which
                    // split off deeper, so continue in steps down to the sync pivot. Strict mode ignores known blocks, so it stops here.
                    // The destination also goes below the lowest header after it joined a known block, once the head is far enough above it.
                    // That starts no download, and ChainLevelHelper needs it to walk down to the split instead of stopping near the head.
                    if (!_syncConfig.StrictMode && _blockTree.LowestInsertedBeaconHeader?.Number is { } lowest && lowest <= destination + 1)
                    {
                        destination = Math.Max(lowest.SaturatingSub(DeepReorgStep + 1), Math.Min(destination, _blockTree.SyncPivot.BlockNumber));
                    }

                    return destination + 1;
                }

                return _blockTree.SyncPivot.BlockNumber + 1;
            }
        }

        public void EnsurePivot(BlockHeader? blockHeader, bool updateOnlyIfNull = false)
        {
            if (blockHeader is null || (updateOnlyIfNull && BeaconPivotExists())) return;

            if (blockHeader.IsGenesis)
            {
                if (_logger.IsWarn) _logger.Warn($"Ignoring beacon pivot {blockHeader.ToString(BlockHeader.Format.FullHashAndNumber)} numbered as genesis.");
                return;
            }

            lock (_headerSyncLock)
            {
                SetPivot(blockHeader, updateOnlyIfNull);
            }
        }

        private void SetPivot(BlockHeader blockHeader, bool updateOnlyIfNull)
        {
            bool beaconPivotExists = BeaconPivotExists();
            if (beaconPivotExists && updateOnlyIfNull)
            {
                return;
            }

            if (updateOnlyIfNull)
            {
                if (_logger.IsInfo) _logger.Info($"BeaconPivot was null. Setting beacon pivot to {blockHeader.ToString(BlockHeader.Format.FullHashAndNumber)}");
            }

            // A forced new sync for the same head must still restart the header download; else a gap below the pivot is never filled.
            if (beaconPivotExists && blockHeader.Hash == PivotHash && !ShouldForceStartNewSync)
            {
                return;
            }

            // BeaconHeaderSync starts from the parent of the pivot, so insert the pivot here.
            _blockTree.Insert(blockHeader, _blockTree.GetTotalDifficulty(blockHeader) ?? _poSSwitcher.FinalTotalDifficulty,
                BlockTreeInsertHeaderOptions.BeaconHeaderInsert | BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
            if (_blockTree.LowestInsertedBeaconHeader?.Hash != blockHeader.Hash)
            {
                _blockTree.LowestInsertedBeaconHeader = blockHeader;
            }
            ShouldForceStartNewSync = false;
            _headerSyncStarts++;
            CurrentBeaconPivot = blockHeader;
            if (_logger.IsInfo) _logger.Info($"New beacon pivot: {blockHeader.ToString(BlockHeader.Format.FullHashAndNumber)}");
        }

        public void RemoveBeaconPivot()
        {
            lock (_headerSyncLock)
            {
                if (_logger.IsInfo) _logger.Info($"Removing beacon pivot, previous pivot: {_currentBeaconPivot}");
                CurrentBeaconPivot = null;
            }
        }

        public bool BeaconPivotExists() => CurrentBeaconPivot is not null;

        private void LoadBeaconPivot()
        {
            if (_metadataDb.KeyExists(MetadataDbKeys.BeaconSyncPivotHash))
            {
                byte[]? pivotHashRlp = _metadataDb.Get(MetadataDbKeys.BeaconSyncPivotHash);
                RlpReader reader = new(pivotHashRlp);
                Hash256? pivotHash = pivotHashRlp is null ? null : reader.DecodeKeccak();
                if (pivotHash is not null)
                {
                    _currentBeaconPivot =
                        _blockTree.FindHeader(pivotHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
                }
            }

            if (CurrentBeaconPivot is not null)
            {
                if (_logger.IsInfo) _logger.Info($"Loaded Beacon Pivot: {CurrentBeaconPivot?.ToString(BlockHeader.Format.FullHashAndNumber)}");
            }
        }
    }

    public interface IBeaconPivot : IPivot
    {
        internal Lock? HeaderSyncLock => null;

        /// <summary>Counts the header syncs started under <see cref="HeaderSyncLock"/>, a forced restart for the same pivot included.</summary>
        internal int HeaderSyncStarts => 0;

        void EnsurePivot(BlockHeader? blockHeader, bool updateOnlyIfNull = false);

        void RemoveBeaconPivot();

        bool BeaconPivotExists();

        // Used as a hint for MergeBlockDownloader to check from what point should it start checking for beacon blocks
        // in case where the lowest beacon block is lower than the best known number. This header moves forward
        // as MergeBlockDownloader process higher block, making it somewhat like a lowest processed beacon block.
        // TODO: Check if we can just re-use pivot and move pivot forward
        BlockHeader? ProcessDestination { get; set; }
        bool ShouldForceStartNewSync { get; set; }
    }
}
