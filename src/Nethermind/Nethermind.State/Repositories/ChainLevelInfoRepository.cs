// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Autofac.Features.AttributeFilters;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.State.Repositories
{
    public class ChainLevelInfoRepository : IChainLevelInfoRepository, IClearableCache, IStackIndependentBlockhashLookup
    {
        bool IStackIndependentBlockhashLookup.IsStackIndependent => GetType() == typeof(ChainLevelInfoRepository);

        // Above the header cache's capacity, so a number lookup for a recent or cached block rarely falls through to the db.
        private const int CacheSize = 512;

        private readonly object _writeLock = new();
        private long _writes;
        private readonly AssociativeCache<LevelNumber, ChainLevelInfo> _blockInfoCache = new(CacheSize);
        private readonly IRlpDecoder<ChainLevelInfo> _decoder = Rlp.GetDecoder<ChainLevelInfo>()
            ?? throw new InvalidOperationException($"No RLP decoder is registered for {nameof(ChainLevelInfo)}.");

        private readonly IDb _blockInfoDb;

        public ChainLevelInfoRepository(
            [KeyFilter(DbNames.BlockInfos)] IDb blockInfoDb,
            IStatePersistenceBarrier? persistenceBarrier = null)
        {
            _blockInfoDb = blockInfoDb ?? throw new ArgumentNullException(nameof(blockInfoDb));
            // The start block is found by the number of the persisted state, so its level must not be lost when that state is kept.
            persistenceBarrier?.RegisterFlush(() => _blockInfoDb.Flush(onlyWal: true));
        }

        /// <summary>Stands in the cache for a level the database does not have.</summary>
        /// <remarks>A new block's total difficulty is looked up before its level is stored, so without this each such
        /// lookup would read the database.</remarks>
        private static readonly ChainLevelInfo MissingLevel = new(false);

        private bool TryGetCached(in LevelNumber key, out ChainLevelInfo? level)
        {
            bool found = _blockInfoCache.TryGet(in key, out level);
            if (ReferenceEquals(level, MissingLevel)) level = null;
            return found;
        }

        private bool TryGetCachedNoRefresh(in LevelNumber key, out ChainLevelInfo? level)
        {
            bool found = _blockInfoCache.TryGetNoRefresh(in key, out level);
            if (ReferenceEquals(level, MissingLevel)) level = null;
            return found;
        }

        public void Delete(ulong number, BatchWrite? batch = null)
        {
            LevelNumber key = new(number);
            if (batch is null || batch.Disposed)
            {
                lock (_writeLock)
                {
                    _blockInfoCache.Delete(in key);
                    _blockInfoDb.Delete(number);
                    Interlocked.Increment(ref _writes);
                    // A load that read the level before the db delete may have cached it since.
                    _blockInfoCache.Delete(in key);
                }
            }
            else
            {
                Interlocked.Increment(ref _writes);
                _blockInfoCache.Delete(in key);
                batch.Delete(number);
            }
        }

        /// <summary>Withdraws a level cached for <paramref name="number"/> other than the <paramref name="committed"/> one.</summary>
        /// <remarks>A load that read the db before the commit may have cached the level it replaced since, while the
        /// committed level was out of the cache. The counter is bumped first so such a load withdraws its own entry
        /// when this one misses it.</remarks>
        private void ReconcileCommittedLevel(ulong number, ChainLevelInfo? committed)
        {
            Interlocked.Increment(ref _writes);
            LevelNumber key = new(number);
            if (_blockInfoCache.TryGetNoRefresh(in key, out ChainLevelInfo? cached) && cached is not null && !ReferenceEquals(cached, committed))
            {
                _blockInfoCache.TryRemove(in key, cached);
            }
        }

        public void PersistLevel(ulong number, ChainLevelInfo level, BatchWrite? batch = null)
        {
            void LocalPersistLevel()
            {
                Interlocked.Increment(ref _writes);
                _blockInfoCache.Set(new LevelNumber(number), level);
                using ArrayPoolSpan<byte> rlp = _decoder.EncodeToArrayPoolSpan(level);
                _blockInfoDb.PutSpan(number.ToBigEndianSpanWithoutLeadingZeros(out _), rlp);
                ReconcileCommittedLevel(number, level);
            }

            if (batch is null || batch.Disposed)
            {
                lock (_writeLock)
                {
                    LocalPersistLevel();
                }
            }
            else
            {
                Interlocked.Increment(ref _writes);
                _blockInfoCache.Set(new LevelNumber(number), level);
                using ArrayPoolSpan<byte> rlp = _decoder.EncodeToArrayPoolSpan(level);
                batch.Put(number, level, rlp);
            }
        }

        public BatchWrite StartBatch() => new(_writeLock, _blockInfoDb.StartWriteBatch, ReconcileCommittedLevel);

        public bool AreBothCanonical(ulong first, Hash256 firstHash, ulong second, Hash256 secondHash)
        {
            // A reorg updates levels in ascending order. Do not mix the new prefix with the old head.
            if (Monitor.IsEntered(_writeLock)) return false;
            lock (_writeLock)
            {
                return ReadMainChainBlock(first, out ValueHash256 a, out _) && a == firstHash.ValueHash256
                    && ReadMainChainBlock(second, out ValueHash256 b, out _) && b == secondHash.ValueHash256;
            }
        }

        public ChainLevelInfo? LoadLevel(ulong number)
        {
            LevelNumber key = new(number);
            if (TryGetCached(in key, out ChainLevelInfo? level)) return level;

            long writes = Volatile.Read(ref _writes);
            if (Monitor.IsEntered(_writeLock) || !Monitor.TryEnter(_writeLock))
                return LoadLevelWithoutCaching(number);
            Monitor.Exit(_writeLock);

            level = _blockInfoDb.Get(number, _decoder);
            ChainLevelInfo cacheEntry = level ?? MissingLevel;

            // Validate and publish under the same lock so a committed replacement cannot
            // be evicted between the version check and insertion of the old level.
            if (Monitor.TryEnter(_writeLock))
            {
                try
                {
                    if (_writes == writes && _blockInfoCache.TryAdd(in key, cacheEntry)) return level;
                }
                finally
                {
                    Monitor.Exit(_writeLock);
                }
            }

            if (TryGetCachedNoRefresh(in key, out ChainLevelInfo? cached)) return cached;
            return level;
        }

        public ChainLevelInfo? LoadLevelWithoutCaching(ulong number)
        {
            LevelNumber key = new(number);
            if (TryGetCachedNoRefresh(in key, out ChainLevelInfo? level)) return level;

            level = _blockInfoDb.Get(number, _decoder);
            // A level persisted while this load ran is newer than the one read.
            return TryGetCachedNoRefresh(in key, out ChainLevelInfo? cached) ? cached : level;
        }

        public bool TryGetMainChainBlockWithoutCaching(ulong number, out ValueHash256 blockHash, out UInt256 totalDifficulty)
        {
            LevelNumber key = new(number);
            if (TryGetCachedNoRefresh(in key, out ChainLevelInfo? level)) return IChainLevelInfoRepository.TryGetMainChainBlock(level, out blockHash, out totalDifficulty);

            bool found = ReadMainChainBlock(number, out blockHash, out totalDifficulty);
            return TryGetCachedNoRefresh(in key, out ChainLevelInfo? cached)
                ? IChainLevelInfoRepository.TryGetMainChainBlock(cached, out blockHash, out totalDifficulty)
                : found;
        }

        private bool ReadMainChainBlock(ulong number, out ValueHash256 blockHash, out UInt256 totalDifficulty)
        {
            ReadOnlySpan<byte> key = number.ToBigEndianSpanWithoutLeadingZeros(out ulong _);
            if (_blockInfoDb is IReadOnlyNativeKeyValueStore native)
            {
                ReadOnlySpan<byte> slice = native.GetNativeSlice(key, out IntPtr handle);
                if (slice.IsNull()) return NotFound(out blockHash, out totalDifficulty);

                try
                {
                    return ReadMainChainBlock(_decoder, slice, out blockHash, out totalDifficulty);
                }
                finally
                {
                    native.DangerousReleaseHandle(handle);
                }
            }

            Span<byte> data = _blockInfoDb.GetSpan(key);
            if (data.IsNull()) return NotFound(out blockHash, out totalDifficulty);

            try
            {
                return ReadMainChainBlock(_decoder, data, out blockHash, out totalDifficulty);
            }
            finally
            {
                _blockInfoDb.DangerousReleaseMemory(data);
            }
        }

        private static bool ReadMainChainBlock(IRlpDecoder<ChainLevelInfo> decoder, ReadOnlySpan<byte> rlp, out ValueHash256 blockHash, out UInt256 totalDifficulty)
        {
            if (rlp.Length == 0) return NotFound(out blockHash, out totalDifficulty);
            if (ChainLevelDecoder.TryReadMainChainBlock(rlp, out bool hasMainChainBlock, out blockHash, out totalDifficulty)) return hasMainChainBlock;

            RlpReader reader = new(rlp);
            return IChainLevelInfoRepository.TryGetMainChainBlock(decoder.Decode(ref reader, RlpBehaviors.AllowExtraBytes | RlpBehaviors.TrustedInput), out blockHash, out totalDifficulty);
        }

        /// <inheritdoc/>
        /// <remarks>The levels not in the cache are read in one batch when their keys have the same length.</remarks>
        public void GetMainChainBlocksWithoutCaching(ReadOnlyMemory<ulong> blockNumbers, Memory<(ValueHash256 BlockHash, UInt256 TotalDifficulty)> blocks) =>
            GetMainChainBlocksWithoutCaching(blockNumbers.Span, blocks.Span);

        private void GetMainChainBlocksWithoutCaching(ReadOnlySpan<ulong> blockNumbers, Span<(ValueHash256 BlockHash, UInt256 TotalDifficulty)> blocks)
        {
            if (blockNumbers.IsEmpty) return;

            int keyLength = GetKeyLength(blockNumbers[0]);
            using ArrayPoolListRef<int> reads = new(blockNumbers.Length);
            for (int i = 0; i < blockNumbers.Length; i++)
            {
                if (GetKeyLength(blockNumbers[i]) != keyLength)
                {
                    for (int k = 0; k < blockNumbers.Length; k++)
                    {
                        blocks[k] = TryGetMainChainBlockWithoutCaching(blockNumbers[k], out ValueHash256 blockHash, out UInt256 totalDifficulty)
                            ? (blockHash, totalDifficulty)
                            : default;
                    }

                    return;
                }

                if (TryGetCachedNoRefresh(new LevelNumber(blockNumbers[i]), out ChainLevelInfo? level))
                {
                    blocks[i] = MainChainBlockOf(level);
                }
                else
                {
                    reads.Add(i);
                }
            }

            if (reads.Count == 0) return;

            using ArrayPoolSpan<byte> keys = new(reads.Count * keyLength);
            for (int j = 0; j < reads.Count; j++)
            {
                blockNumbers[reads[j]].ToBigEndianSpanWithoutLeadingZeros(out _).CopyTo(keys.Slice(j * keyLength, keyLength));
            }

            using ArrayPoolSpan<(ValueHash256, UInt256)> read = new(reads.Count);
            _blockInfoDb.GetMany<(ValueHash256, UInt256), MainChainBlockDecoder>(keys, keyLength, read, new MainChainBlockDecoder(_decoder));
            for (int j = 0; j < reads.Count; j++)
            {
                int i = reads[j];
                // A level persisted while this read ran is newer than the one read.
                blocks[i] = TryGetCachedNoRefresh(new LevelNumber(blockNumbers[i]), out ChainLevelInfo? cached)
                    ? MainChainBlockOf(cached)
                    : read[j];
            }
        }

        private static (ValueHash256, UInt256) MainChainBlockOf(ChainLevelInfo? level) =>
            IChainLevelInfoRepository.TryGetMainChainBlock(level, out ValueHash256 blockHash, out UInt256 totalDifficulty) ? (blockHash, totalDifficulty) : default;

        private readonly struct MainChainBlockDecoder(IRlpDecoder<ChainLevelInfo> decoder) : IValueDecoder<(ValueHash256, UInt256)>
        {
            public (ValueHash256, UInt256) Decode(ReadOnlySpan<byte> buffer) =>
                ReadMainChainBlock(decoder, buffer, out ValueHash256 blockHash, out UInt256 totalDifficulty) ? (blockHash, totalDifficulty) : default;
        }

        /// <inheritdoc/>
        /// <remarks>The levels missing from the cache are read in one batch for each key length, and only their main
        /// chain block is decoded where the encoding allows it.</remarks>
        public void GetMainChainBlockHashesWithoutCaching(ReadOnlySpan<ulong> blockNumbers, Span<ValueHash256?> blockHashes)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(blockHashes.Length, blockNumbers.Length);
            using ArrayPoolListRef<int> missed = new(blockNumbers.Length);
            for (int i = 0; i < blockNumbers.Length; i++)
            {
                if (TryGetCachedNoRefresh(new LevelNumber(blockNumbers[i]), out ChainLevelInfo? level))
                {
                    blockHashes[i] = GetMainChainBlockHash(level);
                }
                else
                {
                    missed.Add(i);
                }
            }

            if (missed.Count == 0) return;

            using ArrayPoolListRef<int> sameLength = new(missed.Count);
            using ArrayPoolSpan<ValueHash256?> read = new(missed.Count);
            using ArrayPoolSpan<byte> keys = new(missed.Count * sizeof(ulong));
            for (int keyLength = 1; keyLength <= sizeof(ulong); keyLength++)
            {
                sameLength.Clear();
                foreach (int index in missed.AsSpan())
                {
                    if (GetKeyLength(blockNumbers[index]) != keyLength) continue;
                    blockNumbers[index].ToBigEndianSpanWithoutLeadingZeros(out _).CopyTo(keys.Slice(sameLength.Count * keyLength, keyLength));
                    sameLength.Add(index);
                }

                if (sameLength.Count == 0) continue;

                Span<ValueHash256?> hashes = ((Span<ValueHash256?>)read)[..sameLength.Count];
                _blockInfoDb.GetMany(keys.Slice(0, sameLength.Count * keyLength), keyLength, hashes, new MainChainBlockHashDecoder(_decoder));
                for (int i = 0; i < sameLength.Count; i++) blockHashes[sameLength[i]] = hashes[i];
            }

            foreach (int index in missed.AsSpan())
            {
                // A level persisted while this load ran is newer than the one read.
                if (TryGetCachedNoRefresh(new LevelNumber(blockNumbers[index]), out ChainLevelInfo? cached))
                {
                    blockHashes[index] = GetMainChainBlockHash(cached);
                }
            }
        }

        private static ValueHash256? GetMainChainBlockHash(ChainLevelInfo? level) =>
            IChainLevelInfoRepository.TryGetMainChainBlock(level, out ValueHash256 blockHash, out _) ? blockHash : (ValueHash256?)null;

        public IOwnedReadOnlyList<ChainLevelInfo?> MultiLoadLevel(in ArrayPoolListRef<ulong> blockNumbers)
        {
            int count = blockNumbers.Count;
            if (count == 0) return ArrayPoolList<ChainLevelInfo?>.Empty();

            ArrayPoolList<ChainLevelInfo?> levels = new(count, count);
            try
            {
                using ArrayPoolListRef<ulong> missingNumbers = new(count);
                using ArrayPoolListRef<int> missingIndexes = new(count);
                for (int i = 0; i < count; i++)
                {
                    if (TryGetCachedNoRefresh(new LevelNumber(blockNumbers[i]), out ChainLevelInfo? cached))
                    {
                        levels[i] = cached;
                    }
                    else
                    {
                        missingNumbers.Add(blockNumbers[i]);
                        missingIndexes.Add(i);
                    }
                }

                if (missingNumbers.Count > 0)
                {
                    using IOwnedReadOnlyList<ChainLevelInfo?> read = ReadLevels(missingNumbers);
                    for (int i = 0; i < missingNumbers.Count; i++)
                    {
                        // A level persisted while this read ran is newer than the one read.
                        levels[missingIndexes[i]] = TryGetCachedNoRefresh(new LevelNumber(missingNumbers[i]), out ChainLevelInfo? cached)
                            ? cached
                            : read[i];
                    }
                }

                return levels;
            }
            catch
            {
                levels.Dispose();
                throw;
            }
        }

        private IOwnedReadOnlyList<ChainLevelInfo?> ReadLevels(in ArrayPoolListRef<ulong> blockNumbers)
        {
            int count = blockNumbers.Count;

            int keyLength = GetKeyLength(blockNumbers[0]);
            for (int i = 1; i < count; i++)
            {
                if (GetKeyLength(blockNumbers[i]) != keyLength)
                    return ReadVariableLengthLevels(blockNumbers);
            }

            return ReadFixedLengthLevels(blockNumbers, keyLength);
        }

        private static int GetKeyLength(ulong number) =>
            sizeof(ulong) - Math.Min(BitOperations.LeadingZeroCount(number) / sizeof(ulong), sizeof(ulong) - 1);

        private IOwnedReadOnlyList<ChainLevelInfo?> ReadFixedLengthLevels(in ArrayPoolListRef<ulong> blockNumbers, int keyLength)
        {
            int count = blockNumbers.Count;
            int byteCount = checked(count * keyLength);
            if (byteCount <= 256)
                return ReadFixedLengthLevels(blockNumbers, keyLength, stackalloc byte[byteCount]);

            using ArrayPoolSpan<byte> keys = new(ArrayPool<byte>.Shared, byteCount);
            return ReadFixedLengthLevels(blockNumbers, keyLength, keys);
        }

        private IOwnedReadOnlyList<ChainLevelInfo?> ReadFixedLengthLevels(in ArrayPoolListRef<ulong> blockNumbers, int keyLength, Span<byte> keys)
        {
            int count = blockNumbers.Count;
            ArrayPoolList<ChainLevelInfo?> levels = new(count, count);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    blockNumbers[i].ToBigEndianSpanWithoutLeadingZeros(out _).CopyTo(keys.Slice(i * keyLength, keyLength));
                }

                _blockInfoDb.GetMany<ChainLevelInfo?, LevelDecoder>(keys, keyLength, levels.AsSpan(), new LevelDecoder(_decoder));
                return levels;
            }
            catch
            {
                levels.Dispose();
                throw;
            }
        }

        private IOwnedReadOnlyList<ChainLevelInfo?> ReadVariableLengthLevels(in ArrayPoolListRef<ulong> blockNumbers)
        {
            int count = blockNumbers.Count;
            ArrayPoolList<ChainLevelInfo?> levels = new(count, count);
            try
            {
                using ArrayPoolListRef<ulong> group = new(count);
                using ArrayPoolListRef<int> positions = new(count);
                for (int keyLength = 1; keyLength <= sizeof(ulong); keyLength++)
                {
                    group.Clear();
                    positions.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        if (GetKeyLength(blockNumbers[i]) != keyLength) continue;
                        group.Add(blockNumbers[i]);
                        positions.Add(i);
                    }

                    if (group.Count == 0) continue;

                    using IOwnedReadOnlyList<ChainLevelInfo?> groupLevels = ReadFixedLengthLevels(group, keyLength);
                    for (int i = 0; i < positions.Count; i++)
                    {
                        levels[positions[i]] = groupLevels[i];
                    }
                }

                return levels;
            }
            catch
            {
                levels.Dispose();
                throw;
            }
        }

        void IClearableCache.ClearCache() => _blockInfoCache.Clear();

        private readonly struct MainChainBlockHashDecoder(IRlpDecoder<ChainLevelInfo> decoder) : IValueDecoder<ValueHash256?>
        {
            public ValueHash256? Decode(ReadOnlySpan<byte> buffer)
            {
                if (buffer.IsEmpty) return null;
                if (ChainLevelDecoder.TryReadMainChainBlock(buffer, out bool hasMainChainBlock, out ValueHash256 blockHash, out _))
                {
                    return hasMainChainBlock ? blockHash : (ValueHash256?)null;
                }

                return GetMainChainBlockHash(new LevelDecoder(decoder).Decode(buffer));
            }
        }

        private readonly struct LevelDecoder(IRlpDecoder<ChainLevelInfo> decoder) : IValueDecoder<ChainLevelInfo?>
        {
            public ChainLevelInfo? Decode(ReadOnlySpan<byte> buffer)
            {
                if (buffer.IsEmpty) return null;
                RlpReader reader = new(buffer);
                return decoder.Decode(ref reader, RlpBehaviors.AllowExtraBytes | RlpBehaviors.TrustedInput);
            }
        }

        private readonly struct LevelNumber(ulong number) : IHash64bit<LevelNumber>
        {
            private const ulong GoldenRatio = 0x9E3779B97F4A7C15;

            private readonly ulong _number = number;

            // The cache picks the set from the low bits: rotating the product brings its well-mixed middle bits there,
            // so consecutive levels and strided ones both spread evenly over the sets.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public long GetHashCode64() => (long)BitOperations.RotateLeft(_number * GoldenRatio, 32);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Equals(in LevelNumber other) => _number == other._number;
        }

        private static bool NotFound(out ValueHash256 blockHash, out UInt256 totalDifficulty)
        {
            blockHash = default;
            totalDifficulty = default;
            return false;
        }
    }
}
