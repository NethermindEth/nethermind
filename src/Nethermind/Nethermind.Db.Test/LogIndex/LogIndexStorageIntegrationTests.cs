// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db.LogIndex;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Nethermind.TurboPForBindings;
using NSubstitute;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using Testably.Abstractions;
using static Nethermind.Db.LogIndex.LogIndexStorage;

namespace Nethermind.Db.Test.LogIndex
{
    [TestFixtureSource(nameof(TestCases))]
    [Parallelizable(ParallelScope.All)]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    public class LogIndexStorageIntegrationTests(LogIndexStorageIntegrationTests.TestData testData)
    {
        private const int RaceConditionTestRepeat = 3;

#if DEBUG
        private static bool LogStatistics => true;
#else
        private static bool LogStatistics => false;
#endif

        public static readonly TestFixtureData[] TestCases =
        [
            new(new TestData(10, 100) { Compression = CompressionAlgorithm.Best.Key }),
            new(new TestData(5, 200) { Compression = nameof(TurboPFor.p4nd1enc128v32) }),
            new(new TestData(10, 100) { Compression = CompressionAlgorithm.Best.Key, ExtendedGetRanges = true }) { RunState = RunState.Explicit },
            new(new TestData(100, 100) { Compression = nameof(TurboPFor.p4nd1enc128v32) }) { RunState = RunState.Explicit },
            new(new TestData(100, 200) { Compression = CompressionAlgorithm.Best.Key }) { RunState = RunState.Explicit }
        ];

        private string _dbPath = null!;
        private IDbFactory _dbFactory = null!;
        private readonly List<ILogIndexStorage> _createdStorages = [];
        private IColumnsDb<LogIndexColumns> _root = null!;

        [Test]
        public void Posting_enumerator_respects_direction_and_range(
            [Values("empty", "forward", "backward", "mixed", "compressed", "sizes")] string layout, [Values] bool backwards)
        {
            using IDb db = _dbFactory.CreateDb(new DbSettings(nameof(LogIndexStorage), "reverse-postings"));
            int[] blocks = SeedPostingChunks(db, layout);
            (int From, int To)[] ranges = [(-1, int.MaxValue), (0, 0), (1, 1), (2, 2), (3, 5), (5, 15), (6, 14), (9, 11), (0, 5), (0, 7), (0, 9), (0, 11), (0, 13), (0, 15), (16, 18), (19, int.MaxValue), (120, 310), (139, 200), (int.MaxValue, int.MaxValue)];
            foreach ((int from, int to) in ranges)
            {
                using IEnumerator<int> enumerator = CreatePostingEnumerator(db, from, to, backwards);
                List<int> actual = [];
                while (enumerator.MoveNext()) actual.Add(enumerator.Current);
                IEnumerable<int> expected = blocks.Where(block => block >= from && block <= to);
                bool hasMore = enumerator.MoveNext();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(actual, Is.EqualTo(backwards ? expected.Reverse() : expected), $"{from}..{to}");
                    Assert.That(hasMore, Is.False);
                }
            }
        }

        [Test]
        public void Posting_enumerator_ends_when_disposed([Values] bool backwards)
        {
            using IDb db = _dbFactory.CreateDb(new DbSettings(nameof(LogIndexStorage), "reverse-postings"));
            SeedPostingChunks(db, "mixed");
            IEnumerator<int> enumerator = CreatePostingEnumerator(db, 0, int.MaxValue, backwards);
            Assert.That(enumerator.MoveNext(), Is.True);

            enumerator.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(enumerator.MoveNext(), Is.False);
                Assert.That(enumerator.Current, Is.EqualTo(-1));
            }
            enumerator.Dispose();
        }

        [Test]
        public void Posting_enumerator_rejects_inverted_range([Values] bool backwards)
        {
            using IDb db = _dbFactory.CreateDb(new DbSettings(nameof(LogIndexStorage), "reverse-postings"));
            Assert.Throws<ArgumentException>(() => CreatePostingEnumerator(db, 2, 1, backwards));
        }

        [Test]
        public void LogIndexEnumerator_SkipTo_MatchesReferenceAcrossLayoutsAndTargets(
            [Values("empty", "forward", "backward", "mixed", "compressed", "sizes")] string layout,
            [Values("backward-seekable", "forward-seekable", "non-seekable")] string viewMode)
        {
            using IDb db = _dbFactory.CreateDb(new DbSettings(nameof(LogIndexStorage), "skipto-postings"));
            int[] blocks = SeedPostingChunks(db, layout);
            ISortedKeyValueStore store = viewMode switch
            {
                "backward-seekable" => (ISortedKeyValueStore)db,
                "forward-seekable" => new ForwardSeekableSortedStore((ISortedKeyValueStore)db),
                _ => new NonSeekableSortedStore((ISortedKeyValueStore)db)
            };
            CompressionAlgorithm algorithm = CompressionAlgorithm.Supported[testData.Compression!];
            byte[] key = TestItem.AddressA.Bytes.ToArray();

            (int From, int To)[] ranges = [(-1, int.MaxValue), (0, 20), (3, 18), (6, 350), (100, 401)];
            int[] initialTargets = [int.MinValue, -1, 0, 1, 2, 3, 4, 5, 10, 11, 16, 17, 18, 19, 120, 201, 315, 400, int.MaxValue];

            foreach ((int from, int to) in ranges)
            {
                int clampedFrom = Math.Max(from, 0);
                int[] inRange = blocks.Where(b => b >= clampedFrom && b <= to).ToArray();

                // 1. SkipTo before first MoveNext, then drain via MoveNext.
                foreach (int target in initialTargets)
                {
                    using LogIndexEnumerator enumerator = new(store, algorithm, key, from, to);
                    List<int> actual = [];
                    if (enumerator.SkipTo(target))
                    {
                        actual.Add(enumerator.Current);
                        // Idempotent SkipTo on current or smaller value must keep position.
                        Assert.That(enumerator.SkipTo(enumerator.Current), Is.True);
                        if (enumerator.Current > int.MinValue)
                        {
                            Assert.That(enumerator.SkipTo(enumerator.Current - 1), Is.True);
                        }
                        Assert.That(enumerator.Current, Is.EqualTo(actual[0]));

                        while (enumerator.MoveNext())
                            actual.Add(enumerator.Current);
                    }

                    int[] expected = inRange.Where(b => b >= target).ToArray();
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(actual, Is.EqualTo(expected), $"layout={layout} range={from}..{to} initialTarget={target}");
                        Assert.That(enumerator.SkipTo(0), Is.False, "SkipTo after exhaustion must return false");
                        Assert.That(enumerator.MoveNext(), Is.False, "MoveNext after exhaustion must return false");
                    }
                }

                // 2. Interleaved MoveNext and SkipTo across gaps, exact hits, and chunk boundaries.
                using (LogIndexEnumerator enumerator = new(store, algorithm, key, from, to))
                {
                    int[] stepTargets = [0, 2, 3, 4, 6, 9, 10, 11, 16, 18, 19, 105, 139, 200, 202, 305, 399, 400, int.MaxValue];
                    int cursor = 0;
                    foreach (int target in stepTargets)
                    {
                        while (cursor < inRange.Length && inRange[cursor] < target)
                            cursor++;

                        bool hasValue = enumerator.SkipTo(target);
                        if (cursor < inRange.Length)
                        {
                            using (Assert.EnterMultipleScope())
                            {
                                Assert.That(hasValue, Is.True, $"layout={layout} range={from}..{to} target={target}");
                                Assert.That(enumerator.Current, Is.EqualTo(inRange[cursor]), $"layout={layout} range={from}..{to} target={target}");
                            }

                            // Advance one step sequentially after half of the skips to verify MoveNext after SkipTo.
                            if ((target & 1) == 0)
                            {
                                cursor++;
                                bool moved = enumerator.MoveNext();
                                Assert.That(moved, Is.EqualTo(cursor < inRange.Length));
                                if (moved)
                                    Assert.That(enumerator.Current, Is.EqualTo(inRange[cursor]));
                            }
                        }
                        else
                        {
                            using (Assert.EnterMultipleScope())
                            {
                                Assert.That(hasValue, Is.False, $"layout={layout} range={from}..{to} target={target}");
                                Assert.That(enumerator.Current, Is.EqualTo(-1));
                            }
                        }
                    }

                    enumerator.Dispose();
                    Assert.That(enumerator.SkipTo(0), Is.False, "SkipTo after Dispose must return false");
                }
            }
        }

        [Test]
        public void LogIndexEnumerator_SkipTo_SkipsIntermediateChunksWithoutReadingThem()
        {
            using IDb db = _dbFactory.CreateDb(new DbSettings(nameof(LogIndexStorage), "skipto-chunks"));
            WritePostingChunk(db, Postfix.BackwardMerge, [3, 1], compressed: false);

            const int chunkCount = 40;
            const int chunkStride = 100;
            const int blocksPerChunk = 20;
            for (int c = 1; c <= chunkCount; c++)
            {
                int first = c * chunkStride;
                byte[] suffix = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(suffix, first + 1);
                int[] chunk = Enumerable.Range(first, blocksPerChunk).ToArray();
                WritePostingChunk(db, suffix, chunk, compressed: true);
            }

            WritePostingChunk(db, Postfix.ForwardMerge, [5000, 5010, 5020], compressed: false);

            CountingSeekableStore countingStore = new((ISortedKeyValueStore)db);
            CompressionAlgorithm algorithm = CompressionAlgorithm.Supported[testData.Compression!];
            byte[] key = TestItem.AddressA.Bytes.ToArray();

            using LogIndexEnumerator enumerator = new(countingStore, algorithm, key, 0, int.MaxValue);
            bool started = enumerator.MoveNext();
            int firstBlock = enumerator.Current;

            // Jump from BackwardMerge across ~38 finalized chunks into chunk 39 (blocks 3900..3919).
            bool skippedToChunk39 = enumerator.SkipTo(3910);
            int chunk39Block = enumerator.Current;

            // Jump within the same already-decompressed chunk (must not read any DB chunk).
            int readsBeforeIntraChunk = countingStore.ValueReads;
            bool skippedIntraChunk = enumerator.SkipTo(3918);
            int intraChunkBlock = enumerator.Current;
            int readsAfterIntraChunk = countingStore.ValueReads;

            // Jump into ForwardMerge past the last finalized chunk (4000..4019).
            bool skippedToForward = enumerator.SkipTo(5005);
            int forwardBlock = enumerator.Current;

            // Jump past ForwardMerge must complete without seeking backwards.
            bool skippedPastEnd = enumerator.SkipTo(6000);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(started, Is.True);
                Assert.That(firstBlock, Is.EqualTo(1));
                Assert.That(skippedToChunk39, Is.True);
                Assert.That(chunk39Block, Is.EqualTo(3910));
                Assert.That(skippedIntraChunk, Is.True);
                Assert.That(intraChunkBlock, Is.EqualTo(3918));
                Assert.That(readsAfterIntraChunk, Is.EqualTo(readsBeforeIntraChunk));
                Assert.That(skippedToForward, Is.True);
                Assert.That(forwardBlock, Is.EqualTo(5010));
                Assert.That(skippedPastEnd, Is.False);
                Assert.That(countingStore.SeekBeforeCalls, Is.GreaterThanOrEqualTo(2));
                Assert.That(countingStore.ValueReads, Is.LessThanOrEqualTo(5), "intermediate chunks must be skipped rather than decompressed");
            }
        }

        private sealed class ForwardSeekableSortedStore(ISortedKeyValueStore inner) : ISortedKeyValueStore
        {
            public byte[]? FirstKey => inner.FirstKey;
            public byte[]? LastKey => inner.LastKey;
            public byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.Get(key, flags);
            public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.GetSpan(key, flags);
            public bool KeyExists(ReadOnlySpan<byte> key) => inner.KeyExists(key);
            public void DangerousReleaseMemory(in ReadOnlySpan<byte> span) => inner.DangerousReleaseMemory(span);
            public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None) =>
                new ForwardSeekableView((ISeekableSortedView)inner.GetViewBetween(firstKeyInclusive, lastKeyExclusive, flags));

            private sealed class ForwardSeekableView(ISeekableSortedView view) : ISeekableSortedView
            {
                public bool StartBefore(ReadOnlySpan<byte> value) => view.StartBefore(value);
                public bool MoveNext() => view.MoveNext();
                public bool SeekTo(ReadOnlySpan<byte> key) => view.SeekTo(key);
                public ReadOnlySpan<byte> CurrentKey => view.CurrentKey;
                public ReadOnlySpan<byte> CurrentValue => view.CurrentValue;
                public void Dispose() => view.Dispose();
            }
        }

        private sealed class NonSeekableSortedStore(ISortedKeyValueStore inner) : ISortedKeyValueStore
        {
            public byte[]? FirstKey => inner.FirstKey;
            public byte[]? LastKey => inner.LastKey;
            public byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.Get(key, flags);
            public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.GetSpan(key, flags);
            public bool KeyExists(ReadOnlySpan<byte> key) => inner.KeyExists(key);
            public void DangerousReleaseMemory(in ReadOnlySpan<byte> span) => inner.DangerousReleaseMemory(span);
            public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None) =>
                new NonSeekableView(inner.GetViewBetween(firstKeyInclusive, lastKeyExclusive, flags));

            private sealed class NonSeekableView(ISortedView view) : ISortedView
            {
                public bool StartBefore(ReadOnlySpan<byte> value) => view.StartBefore(value);
                public bool MoveNext() => view.MoveNext();
                public ReadOnlySpan<byte> CurrentKey => view.CurrentKey;
                public ReadOnlySpan<byte> CurrentValue => view.CurrentValue;
                public void Dispose() => view.Dispose();
            }
        }

        private sealed class CountingSeekableStore(ISortedKeyValueStore inner) : ISortedKeyValueStore
        {
            public int ValueReads { get; private set; }
            public int SeekBeforeCalls { get; private set; }

            public byte[]? FirstKey => inner.FirstKey;
            public byte[]? LastKey => inner.LastKey;
            public byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.Get(key, flags);
            public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.GetSpan(key, flags);
            public bool KeyExists(ReadOnlySpan<byte> key) => inner.KeyExists(key);
            public void DangerousReleaseMemory(in ReadOnlySpan<byte> span) => inner.DangerousReleaseMemory(span);
            public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None) =>
                new CountingView(this, (IBackwardSeekableSortedView)inner.GetViewBetween(firstKeyInclusive, lastKeyExclusive, flags));

            private sealed class CountingView(CountingSeekableStore owner, IBackwardSeekableSortedView view) : IBackwardSeekableSortedView
            {
                public bool StartBefore(ReadOnlySpan<byte> value) => view.StartBefore(value);
                public bool MoveNext() => view.MoveNext();
                public bool SeekTo(ReadOnlySpan<byte> key) => view.SeekTo(key);
                public bool SeekBefore(ReadOnlySpan<byte> key)
                {
                    owner.SeekBeforeCalls++;
                    return view.SeekBefore(key);
                }
                public ReadOnlySpan<byte> CurrentKey => view.CurrentKey;
                public ReadOnlySpan<byte> CurrentValue
                {
                    get
                    {
                        owner.ValueReads++;
                        return view.CurrentValue;
                    }
                }
                public void Dispose() => view.Dispose();
            }
        }

        [Test]
        public void Posting_enumerator_retains_one_view_when_chunks_are_replaced(
            [Values("mixed", "compressed", "sizes")] string layout, [Values] bool backwards)
        {
            using IDb db = _dbFactory.CreateDb(new DbSettings(nameof(LogIndexStorage), "reverse-postings"));
            int[] blocks = SeedPostingChunks(db, layout);
            using IEnumerator<int> enumerator = CreatePostingEnumerator(db, 0, int.MaxValue, backwards);
            Assert.That(enumerator.MoveNext(), Is.True);
            List<int> actual = [enumerator.Current];
            foreach (byte[] key in db.GetAllKeys().ToArray()) db.Remove(key);
            WritePostingChunk(db, Postfix.ForwardMerge, [2, 4, 6], compressed: false);
            db.Flush();
            db.Compact();
            while (enumerator.MoveNext()) actual.Add(enumerator.Current);
            Assert.That(actual, Is.EqualTo(backwards ? blocks.Reverse() : blocks));
        }

        [Test]
        public void Reverse_view_rejects_invalid_positions([Values("unstarted", "empty", "before-first", "after-last", "failed-seek")] string state)
        {
            using IDb db = _dbFactory.CreateDb(new DbSettings(nameof(LogIndexStorage), "reverse-view"));
            if (state != "empty") db.Set(new byte[] { 1 }, new byte[] { 2 });
            using ISortedView view = ((ISortedKeyValueStore)db).GetViewBetween(new byte[] { 0 }, new byte[] { 3 });
            IReverseSortedView reverse = (IReverseSortedView)view;
            switch (state)
            {
                case "empty": Assert.That(view.StartBefore(new byte[] { 2 }), Is.False); break;
                case "before-first":
                    Assert.That(view.StartBefore(new byte[] { 2 }), Is.True);
                    Assert.That(reverse.MovePrevious(), Is.False);
                    break;
                case "after-last":
                    Assert.That(view.MoveNext(), Is.True);
                    Assert.That(view.MoveNext(), Is.False);
                    break;
                case "failed-seek": Assert.That(((ISeekableSortedView)view).SeekTo(new byte[] { 2 }), Is.False); break;
            }
            Assert.That(reverse.MovePrevious(), Is.False);
        }

        private IEnumerator<int> CreatePostingEnumerator(IDb db, int from, int to, bool backwards) => backwards
            ? ReverseLogIndexEnumerator.TryCreate((ISortedKeyValueStore)db, CompressionAlgorithm.Supported[testData.Compression!],
                TestItem.AddressA.Bytes.ToArray(), from, to)!
            : new LogIndexEnumerator((ISortedKeyValueStore)db, CompressionAlgorithm.Supported[testData.Compression!],
                TestItem.AddressA.Bytes.ToArray(), from, to);

        private int[] SeedPostingChunks(IDb db, string layout)
        {
            List<int> blocks = [];
            if (layout == "sizes")
            {
                // Chunks that grow, shrink and grow again, compressed and not, so an enumerator reuses its buffer.
                WritePostingChunk(db, Postfix.BackwardMerge, [3, 1], compressed: false);
                blocks.AddRange([1, 3]);
                foreach ((int first, int count, bool compressed) in new[] { (100, 40, true), (200, 3, true), (300, 20, false) })
                {
                    byte[] suffix = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(suffix, first + 1);
                    int[] chunk = Enumerable.Range(first, count).ToArray();
                    WritePostingChunk(db, suffix, chunk, compressed);
                    blocks.AddRange(chunk);
                }
                WritePostingChunk(db, Postfix.ForwardMerge, [400, 401, int.MaxValue], compressed: false);
                blocks.AddRange([400, 401, int.MaxValue]);
                return blocks.ToArray();
            }

            if (layout is "backward" or "mixed" or "compressed")
            {
                WritePostingChunk(db, Postfix.BackwardMerge, [3, 1], compressed: false);
                blocks.AddRange([1, 3]);
            }
            if (layout is "mixed" or "compressed")
            {
                foreach (int first in new[] { 5, 11 })
                {
                    byte[] suffix = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(suffix, first + 1);
                    int[] chunk = [first, first + 2, first + 4];
                    WritePostingChunk(db, suffix, chunk, compressed: layout == "compressed");
                    blocks.AddRange(chunk);
                }
            }
            if (layout is "forward" or "mixed" or "compressed")
            {
                WritePostingChunk(db, Postfix.ForwardMerge, [17, 19, int.MaxValue], compressed: false);
                blocks.AddRange([17, 19, int.MaxValue]);
            }
            return blocks.ToArray();
        }

        private void WritePostingChunk(IDb db, byte[] suffix, int[] blocks, bool compressed)
        {
            byte[] value = new byte[sizeof(int) + CompressionAlgorithm.GetMaxCompressedLength(blocks.Length)];
            if (compressed)
            {
                BinaryPrimitives.WriteInt32LittleEndian(value, -blocks.Length);
                int length = (int)CompressionAlgorithm.Supported[testData.Compression!].Compress(blocks, (nuint)blocks.Length, value.AsSpan(4));
                value = value[..(length + 4)];
            }
            else
            {
                for (int i = 0; i < blocks.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(value.AsSpan(i * 4), blocks[i]);
                value = value[..(blocks.Length * 4)];
            }
            db.Set(TestItem.AddressA.Bytes.ToArray().Concat(suffix).ToArray(), value);
        }

        [Test]
        public async Task Compressor_waits_for_pending_work_and_supports_cancelled_waits([Values] bool enqueueAsync)
        {
            LogIndexStorage storage = (LogIndexStorage)CreateLogIndexStorage();
            using Compressor compressor = new(storage, compressionDistance: 1, parallelism: 2);
            byte[] key = new byte[24];
            if (enqueueAsync) await compressor.EnqueueAsync(null, key);
            else Assert.That(compressor.TryEnqueue(null, key, new byte[8]), Is.True);

            try
            {
                using CancellationTokenSource cancellation = new();
                Task cancelledWait = compressor.WaitUntilEmptyAsync(TimeSpan.FromSeconds(30), cancellation.Token);
                Task<bool> completedWait = compressor.WaitUntilEmptyAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
                Assert.That(completedWait.IsCompleted, Is.False);
                cancellation.Cancel();
                Assert.That(async () => await cancelledWait, Throws.InstanceOf<OperationCanceledException>());

                bool drainedWithinZero = await compressor.WaitUntilEmptyAsync(TimeSpan.Zero, CancellationToken.None);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(drainedWithinZero, Is.False);
                    Assert.That(completedWait.IsCompleted, Is.False, "a timeout or cancellation must not signal queue completion");
                }
                compressor.Start();
                Assert.That(await completedWait.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);

                await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
                {
                    for (int i = 0; i < 20; i++)
                    {
                        await compressor.EnqueueAsync(null, key);
                        await compressor.WaitUntilEmptyAsync(Timeout.InfiniteTimeSpan, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }));
            }
            finally
            {
                compressor.Start();
                await compressor.StopAsync();
            }

            if (enqueueAsync) await compressor.EnqueueAsync(null, key);
            else Assert.That(compressor.TryEnqueue(null, key, new byte[8]), Is.False);
            await compressor.WaitUntilEmptyAsync(Timeout.InfiniteTimeSpan, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(storage.HasBackgroundError, Is.False);
        }

        [Test]
        public void Rejects_compression_parallelism_below_one([Values(0, -1)] int parallelism) =>
            Assert.That(() => CreateLogIndexStorage(compressionParallelism: parallelism),
                Throws.TypeOf<InvalidConfigurationException>().With.Message.Contain($"LogIndex.{nameof(ILogIndexConfig.MaxCompressionParallelism)}"));

        private ILogIndexStorage CreateLogIndexStorage(
            int compactionDistance = 262_144, int compressionParallelism = 16, ulong maxReorgDepth = 64, IDbFactory? dbFactory = null,
            string? compressionAlgo = null, int? failOnBlock = null, int? failOnCallN = null, bool failOnMerge = false, bool reset = false,
            bool multiScan = false, bool ioUring = false
        )
        {
            LogIndexConfig config = new()
            {
                Enabled = true,
                Reset = reset,
                CompactionDistance = compactionDistance,
                MaxCompressionParallelism = compressionParallelism,
                MaxReorgDepth = maxReorgDepth,
                CompressionAlgorithm = compressionAlgo ?? testData.Compression,
                UseMultiScan = multiScan,
                UseIoUring = ioUring
            };

            ILogIndexStorage storage = failOnBlock is null && failOnCallN is null
                ? new LogIndexStorage(dbFactory ?? _dbFactory, LimboLogs.Instance, config)
                : new SaveFailingLogIndexStorage(dbFactory ?? _dbFactory, LimboLogs.Instance, config)
                {
                    FailOnBlock = failOnBlock ?? 0,
                    FailOnCallN = failOnCallN ?? 0,
                    FailOnMerge = failOnMerge
                };

            return storage.AddTo(_createdStorages);
        }

        [SetUp]
        public void Setup()
        {
            _dbPath = $"{nameof(LogIndexStorageIntegrationTests)}/{Guid.NewGuid():N}";

            if (Directory.Exists(_dbPath))
                Directory.Delete(_dbPath, true);

            Directory.CreateDirectory(_dbPath);

            DbConfig config = new();
            RocksDbConfigFactory configFactory = new(config, new PruningConfig(), new TestHardwareInfo(0), LimboLogs.Instance);
            _dbFactory = new RocksDbFactory(configFactory, config, new HyperClockCacheWrapper(), new RealFileSystem(), new TestLogManager(), _dbPath);
        }

        [TearDown]
        public async Task TearDown()
        {
            foreach (ILogIndexStorage storage in _createdStorages)
            {
                await using (storage)
                    await storage.StopAsync();
            }

            if (!Directory.Exists(_dbPath))
                return;

            try
            {
                Directory.Delete(_dbPath, true);
            }
            catch
            {
                // ignore
            }
        }

        [OneTimeSetUp]
        //[OneTimeTearDown] // Causes dispose issues, seems to be executed out-of-order
        public static void RemoveRootFolder()
        {
            if (!Directory.Exists(nameof(LogIndexStorageIntegrationTests)))
                return;

            try
            {
                Directory.Delete(nameof(LogIndexStorageIntegrationTests), true);
            }
            catch
            {
                // ignore
            }
        }

        [Combinatorial]
        public async Task Set_Get_Test(
            [Values(100, 200, int.MaxValue)] int compactionDistance,
            [Values(1, 8, 16)] byte ioParallelism,
            [Values] bool isBackwardsSync,
            [Values] bool compact
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance, ioParallelism);

            BlockReceipts[][] batches = isBackwardsSync ? Reverse(testData.Batches) : testData.Batches;
            await AddReceiptsAsync(logIndexStorage, batches, isBackwardsSync);

            if (compact)
                await CompactAsync(logIndexStorage);

            VerifyReceipts(logIndexStorage, testData);
        }

        [Test]
        public async Task ABackwardBatchOfOneBlock_ExtendsTheIndexDownwards()
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage();

            BlockReceipts[] blocks = testData.Batches.SelectMany(static batch => batch).ToArray();
            await logIndexStorage.AddReceiptsAsync(blocks[1..], isBackwardSync: false);

            await logIndexStorage.AddReceiptsAsync([blocks[0]], isBackwardSync: true);

            Assert.That(logIndexStorage.MinBlockNumber, Is.EqualTo(blocks[0].BlockNumber),
                "a batch of one block has the same first and last number, so the direction cannot be read back from them");
        }

        [Combinatorial]
        public async Task SetIntersecting_Get_Test(
            [Values(100, 200, int.MaxValue)] int compactionDistance,
            [Values(1, 8, 16)] byte ioParallelism,
            [Values] bool isBackwardsSync,
            [Values] bool compact
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance, ioParallelism);

            BlockReceipts[][] batches = isBackwardsSync ? Reverse(testData.Batches) : testData.Batches;
            batches = Intersect(batches);
            await AddReceiptsAsync(logIndexStorage, batches, isBackwardsSync);

            if (compact)
                await CompactAsync(logIndexStorage);

            VerifyReceipts(logIndexStorage, testData);
        }

        public enum MultiScanCap { None, Keys, ReadAhead, BufferedBlocks }

        [Test]
        public async Task GetEnumerators_with_multi_scan_match_single_key_enumerators([Values] bool compact, [Values] MultiScanCap cap)
        {
            LogIndexStorage storage = (LogIndexStorage)CreateLogIndexStorage(compactionDistance: 100, multiScan: true, ioUring: true);
            Action setCap = cap switch
            {
                MultiScanCap.Keys => () => storage.MultiScanMaxKeys = 2,
                MultiScanCap.ReadAhead => () => storage.MultiScanMaxReadAheadBytes = 1,
                MultiScanCap.BufferedBlocks => () => storage.MultiScanMaxBufferedBlocks = 10,
                _ => static () => { }
            };
            setCap();

            BlockReceipts[][] batches = testData.Batches;
            int half = batches.Length / 2;
            await AddReceiptsAsync(storage, batches[half..], isBackwardsSync: false);
            await AddReceiptsAsync(storage, Reverse(batches[..half]), isBackwardsSync: true);
            if (compact)
                await CompactAsync(storage);

            List<(int? TopicIndex, byte[][] Keys)> keySets =
            [
                (null, [.. testData.Addresses.Select(static a => a.Bytes.ToArray())]),
                (null, [.. testData.Addresses.Take(3).Select(static a => a.Bytes.ToArray()), testData.Addresses[0].Bytes.ToArray(), TestItem.AddressF.Bytes.ToArray()]),
                .. testData.Topics.GroupBy(static t => t.Item1).Select(static g => ((int?)g.Key, g.Select(static t => t.Item2.BytesToArray()).ToArray()))
            ];

            int fallbacks = 0;
            foreach ((int from, int to) in testData.Ranges.Append((int.MaxValue, int.MaxValue)))
            {
                foreach ((int? topicIndex, byte[][] keys) in keySets)
                {
                    IEnumerator<int>[] enumerators = storage.GetEnumerators(topicIndex, keys, from, to);
                    for (int i = 0; i < keys.Length; i++)
                    {
                        using IEnumerator<int> expected = topicIndex is { } index
                            ? storage.GetEnumerator(index, new Hash256(keys[i]), from, to)
                            : storage.GetEnumerator(new Address(keys[i]), from, to);
                        using IEnumerator<int> actual = enumerators[i];
                        if (actual is LogIndexEnumerator) fallbacks++;
                        Assert.That(Drain(actual, from, i), Is.EqualTo(Drain(expected, from, i)), $"Key {keys[i].ToHexString()}, from {from} to {to}");
                    }
                }
            }

            // Data still in memtables is not read ahead, so only table files can pass the read-ahead cap.
            bool expectFallback = cap is MultiScanCap.BufferedBlocks || (cap is MultiScanCap.ReadAhead && compact);
            if (expectFallback) Assert.That(fallbacks, Is.Positive, "a cap did not make keys fall back to the single-key path");
            else if (cap is not MultiScanCap.ReadAhead) Assert.That(fallbacks, Is.Zero, "multi-scan path not taken");

            // Mixes SkipTo and MoveNext the way intersections do, with targets that depend on the key position.
            static List<int> Drain(IEnumerator<int> enumerator, int from, int seed)
            {
                ISeekableIntEnumerator seekable = (ISeekableIntEnumerator)enumerator;
                List<int> values = [];
                int target = from + seed % 7;
                for (int step = 0; ; step++)
                {
                    bool moved = step % 3 == 0 ? seekable.SkipTo(target) : seekable.MoveNext();
                    if (!moved) break;
                    values.Add(seekable.Current);
                    target = seekable.Current + 1 + step % 5;
                }

                values.Add(seekable.MoveNext() ? seekable.Current : -1);
                return values;
            }
        }

        [Test]
        public async Task GetEnumerators_with_multi_scan_keep_repeated_key_after_first_is_disposed()
        {
            LogIndexStorage storage = (LogIndexStorage)CreateLogIndexStorage(compactionDistance: 100, multiScan: true);
            await AddReceiptsAsync(storage, testData.Batches, isBackwardsSync: false);
            await CompactAsync(storage);

            byte[] key = testData.Addresses[0].Bytes.ToArray();
            List<int> expected = [];
            using (IEnumerator<int> single = storage.GetEnumerator(testData.Addresses[0], 0, int.MaxValue))
            {
                while (single.MoveNext()) expected.Add(single.Current);
            }

            IEnumerator<int>[] enumerators = storage.GetEnumerators(null, [key, key], 0, int.MaxValue);
            enumerators[0].Dispose();

            // Takes back from the pool, and overwrites, any array that the disposed enumerator returned.
            List<int[]> reused = [];
            for (int length = 1; length <= expected.Count * 2; length *= 2)
            {
                int[] array = SafeArrayPool<int>.Shared.Rent(length);
                array.AsSpan().Fill(-1);
                reused.Add(array);
            }

            List<int> actual = [];
            using (IEnumerator<int> repeated = enumerators[1])
            {
                while (repeated.MoveNext()) actual.Add(repeated.Current);
            }

            foreach (int[] array in reused) SafeArrayPool<int>.Shared.Return(array);
            Assert.That(actual, Is.EqualTo(expected));
        }

        [Combinatorial]
        public async Task BackwardsSet_Set_Get_Test(
            [Values(100, 200, int.MaxValue)] int compactionDistance
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            BlockReceipts[][] batches = testData.Batches;
            int half = batches.Length / 2;

            for (int i = 0; i < half + 1; i++)
            {
                if (half + i < batches.Length)
                    await AddReceiptsAsync(logIndexStorage, [batches[half + i]], isBackwardsSync: false);
                if (i != 0 && half - i >= 0)
                    await AddReceiptsAsync(logIndexStorage, Reverse([batches[half - i]]), isBackwardsSync: true);
            }

            VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        [Repeat(RaceConditionTestRepeat)]
        [SuppressMessage("ReSharper", "AccessToDisposedClosure")]
        public async Task Concurrent_BackwardsSet_Set_Get_Test(
            [Values(100, int.MaxValue)] int compactionDistance
        )
        {
            await using (ILogIndexStorage setStorage = CreateLogIndexStorage(compactionDistance))
            {
                int half = testData.Batches.Length / 2;
                BlockReceipts[][] batches = testData.Batches
                    .Select((b, i) => i >= half ? b : b.Reverse().ToArray())
                    .ToArray();

                Task forwardTask = Task.Run(async () =>
                {
                    for (int i = half; i < batches.Length; i++)
                    {
                        BlockReceipts[] batch = batches[i];
                        await AddReceiptsAsync(setStorage, [batch], isBackwardsSync: false);

                        using (Assert.EnterMultipleScope())
                        {
                            Assert.That(setStorage.MinBlockNumber, Is.LessThanOrEqualTo(batch[0].BlockNumber));
                            Assert.That(setStorage.MaxBlockNumber, Is.EqualTo(batch[^1].BlockNumber));
                        }
                    }
                });

                Task backwardTask = Task.Run(async () =>
                {
                    for (int i = half - 1; i >= 0; i--)
                    {
                        BlockReceipts[] batch = batches[i];
                        await AddReceiptsAsync(setStorage, [batch], isBackwardsSync: true);

                        using (Assert.EnterMultipleScope())
                        {
                            Assert.That(setStorage.MinBlockNumber, Is.EqualTo(batch[^1].BlockNumber));
                            Assert.That(setStorage.MaxBlockNumber, Is.GreaterThanOrEqualTo(batch[0].BlockNumber));
                        }
                    }
                });

                await Task.WhenAll(forwardTask, backwardTask);
            }

            // Create new storage to force-load everything from DB
            await using ILogIndexStorage testStorage = CreateLogIndexStorage(compactionDistance);
            VerifyReceipts(testStorage, testData);
        }

        [Combinatorial]
        [Repeat(RaceConditionTestRepeat)]
        [SuppressMessage("ReSharper", "AccessToDisposedClosure")]
        public async Task Concurrent_BackwardSet_Reorg_Get_Test(
            [Values(1, 5, 10)] int reorgDepth,
            [Values(100, int.MaxValue)] int compactionDistance
        )
        {
            int half = testData.Batches.Length / 2;
            BlockReceipts[][] forwardBatches = testData.Batches.Skip(half).ToArray();
            BlockReceipts[][] backwardBatches = testData.Batches.Take(half).ToArray();

            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            // Add forward blocks first to establish the head of the chain
            await AddReceiptsAsync(logIndexStorage, forwardBatches, isBackwardsSync: false);

            BlockReceipts[] reorgBlocks = forwardBatches.SelectMany(b => b).TakeLast(reorgDepth).ToArray();

            Task reorgTask = Task.Run(async () =>
            {
                foreach (BlockReceipts block in reorgBlocks)
                    await logIndexStorage.RemoveReorgedAsync(block);
            });

            Task backwardTask = Task.Run(async () =>
            {
                foreach (BlockReceipts[] batch in Reverse(backwardBatches))
                    await AddReceiptsAsync(logIndexStorage, [batch], isBackwardsSync: true);
            });

            await Task.WhenAll(reorgTask, backwardTask);

            VerifyReceipts(logIndexStorage, testData, excludedBlocks: reorgBlocks, maxBlock: reorgBlocks[0].BlockNumber - 1);
        }

        [Combinatorial]
        public async Task Set_ReorgLast_Get_Test(
            [Values(1, 5, 20)] int reorgDepth,
            [Values(100, int.MaxValue)] int compactionDistance
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            await AddReceiptsAsync(logIndexStorage, testData.Batches);

            BlockReceipts[] reorgBlocks = testData.Batches.SelectMany(b => b).TakeLast(reorgDepth).ToArray();
            foreach (BlockReceipts block in reorgBlocks)
                await logIndexStorage.RemoveReorgedAsync(block);

            VerifyReceipts(logIndexStorage, testData, excludedBlocks: reorgBlocks, maxBlock: reorgBlocks[0].BlockNumber - 1);
        }

        [Ignore("Out-of-order reorgs are not supported ATM: only the first (by write order) Reorg operand per key is applied by MergeOperator.")]
        [Combinatorial]
        public async Task Set_ReorgOutOfOrder_Get_Test(
            [Values(2, 5, 10)] int reorgDepth,
            [Values(100, int.MaxValue)] int compactionDistance
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            await AddReceiptsAsync(logIndexStorage, testData.Batches);

            BlockReceipts[] reverseReorg = testData.Batches.SelectMany(b => b).Reverse().Take(reorgDepth).ToArray();

            foreach (BlockReceipts block in reverseReorg)
                await logIndexStorage.RemoveReorgedAsync(block);

            // Full data verification: would fail because MergeOperator only applies the first Reorg operand
            // (the highest block in descending order), leaving intermediate blocks as stale data.
            VerifyReceipts(logIndexStorage, testData, excludedBlocks: reverseReorg, maxBlock: reverseReorg[0].BlockNumber - 1);
        }

        [Combinatorial]
        public async Task Set_ReorgAndSetLast_Get_Test(
            [Values(1, 5, 20)] int reorgDepth,
            [Values(100, int.MaxValue)] int compactionDistance
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            await AddReceiptsAsync(logIndexStorage, testData.Batches);

            BlockReceipts[] reorgBlocks = testData.Batches.SelectMany(b => b).TakeLast(reorgDepth).ToArray();
            foreach (BlockReceipts block in reorgBlocks)
            {
                await logIndexStorage.RemoveReorgedAsync(block);
                await logIndexStorage.AddReceiptsAsync([block], false);
            }

            VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        public async Task Set_ReorgLast_SetLast_Get_Test(
            [Values(1, 5, 20)] int reorgDepth,
            [Values(100, int.MaxValue)] int compactionDistance
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            await AddReceiptsAsync(logIndexStorage, testData.Batches);

            BlockReceipts[] reorgBlocks = testData.Batches.SelectMany(b => b).TakeLast(reorgDepth).ToArray();

            foreach (BlockReceipts block in reorgBlocks)
                await logIndexStorage.RemoveReorgedAsync(block);

            await logIndexStorage.AddReceiptsAsync(reorgBlocks, false);

            VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        public async Task Set_ReorgNonexistent_Get_Test(
            [Values(1, 5)] int reorgDepth,
            [Values(100, int.MaxValue)] int compactionDistance
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            await AddReceiptsAsync(logIndexStorage, testData.Batches);

            int lastBlock = testData.Batches[^1][^1].BlockNumber;
            BlockReceipts[] reorgBlocks = GenerateBlocks(new Random(4242), lastBlock - reorgDepth + 1, reorgDepth);
            foreach (BlockReceipts block in reorgBlocks)
                await logIndexStorage.RemoveReorgedAsync(block);

            // Need custom check because Reorg updates the last block even if it's "nonexistent"
            Assert.That(logIndexStorage.MaxBlockNumber, Is.EqualTo(lastBlock - reorgDepth));

            VerifyReceipts(logIndexStorage, testData, excludedBlocks: reorgBlocks, validateMinMax: false);
        }

        [TestCase(1, 1UL)]
        [TestCase(32, 64UL)]
        [TestCase(64, 64UL)]
        [TestCase(65, 64UL, Explicit = true)]
        public async Task Set_Compact_ReorgLast_Get_Test(int reorgDepth, ulong maxReorgDepth)
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(maxReorgDepth: maxReorgDepth);

            await AddReceiptsAsync(logIndexStorage, testData.Batches);
            await CompactAsync(logIndexStorage);

            BlockReceipts[] reorgBlocks = testData.Batches.SelectMany(b => b).TakeLast(reorgDepth).ToArray();
            foreach (BlockReceipts block in reorgBlocks)
                await logIndexStorage.RemoveReorgedAsync(block);

            int lastBlock = testData.Batches[^1][^1].BlockNumber;
            VerifyReceipts(logIndexStorage, testData, maxBlock: lastBlock - reorgDepth);
        }

        [Test]
        public async Task Set_ReorgBeyondRevertableDepth_CapsIndexAcrossRestart_Test()
        {
            const ulong maxReorgDepth = 4;
            BlockReceipts reorged = testData.Batches.SelectMany(b => b).ToArray()[^((int)maxReorgDepth + 1)];

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(maxReorgDepth: maxReorgDepth))
            {
                await AddReceiptsAsync(logIndexStorage, testData.Batches);
                await Assert.ThatAsync(() => logIndexStorage.RemoveReorgedAsync(reorged), Throws.TypeOf<LogIndexStateException>());
            }

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(maxReorgDepth: maxReorgDepth))
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(logIndexStorage.MaxBlockNumber, Is.Null, "queries must not use the index once a reorg could not be reverted");
                    await Assert.ThatAsync(() => logIndexStorage.AddReceiptsAsync([reorged], false), Throws.TypeOf<LogIndexStateException>());
                }
            }
        }

        [Test]
        public async Task Set_ReorgBelowRevertedMaxBlock_ThrowsBeyondPeakDepth_Test([Values] bool restart)
        {
            const ulong maxReorgDepth = 4;
            BlockReceipts[] blocks = testData.Batches.SelectMany(b => b).ToArray();

            ILogIndexStorage logIndexStorage = CreateLogIndexStorage(maxReorgDepth: maxReorgDepth);
            await AddReceiptsAsync(logIndexStorage, testData.Batches);
            await logIndexStorage.RemoveReorgedAsync(blocks[^1]);

            if (restart)
            {
                await logIndexStorage.DisposeAsync();
                logIndexStorage = CreateLogIndexStorage(maxReorgDepth: maxReorgDepth);
            }

            await Assert.ThatAsync(() => logIndexStorage.RemoveReorgedAsync(blocks[^((int)maxReorgDepth + 1)]), Throws.TypeOf<LogIndexStateException>());
        }

        [Test]
        public async Task Set_Compact_ReorgBeyondFirstDepth_AfterDepthRaised_Throws_Test([Values] bool depthRecorded)
        {
            const ulong firstDepth = 4;
            const ulong raisedDepth = firstDepth * 2;
            BlockReceipts[] blocks = testData.Batches.SelectMany(b => b).ToArray();
            IDbFactory dbFactory = CreateRecordingDbFactory();

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(maxReorgDepth: firstDepth, dbFactory: dbFactory))
            {
                await AddReceiptsAsync(logIndexStorage, testData.Batches);
                await CompactAsync(logIndexStorage);

                // As an index written before the depth was recorded
                if (!depthRecorded)
                    _root.GetColumnDb(LogIndexColumns.Meta).Remove("mrd"u8);
            }

            // A second open at the raised depth must not replace the smallest depth the index has run with
            await CreateLogIndexStorage(maxReorgDepth: raisedDepth, dbFactory: dbFactory).DisposeAsync();

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(maxReorgDepth: raisedDepth, dbFactory: dbFactory))
                await Assert.ThatAsync(() => logIndexStorage.RemoveReorgedAsync(blocks[^((int)firstDepth + 1)]), Throws.TypeOf<LogIndexStateException>());
        }

        [Combinatorial]
        public async Task Set_PeriodicReorg_Get_Test(
            [Values(10, 70)] int reorgFrequency,
            [Values(1, 5)] int maxReorgDepth,
            [Values] bool compactAfter
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage();

            Random random = new(42);
            List<BlockReceipts> allReorgBlocks = [];
            List<BlockReceipts> allAddedBlocks = [];

            foreach (BlockReceipts[][] batches in testData.Batches.GroupBy(b => b[0].BlockNumber / reorgFrequency).Select(g => g.ToArray()))
            {
                await AddReceiptsAsync(logIndexStorage, batches);

                int reorgDepth = random.Next(1, maxReorgDepth);
                BlockReceipts[] reorgBlocks = batches.SelectMany(b => b).TakeLast(reorgDepth).ToArray();
                BlockReceipts[] addedBlocks = GenerateBlocks(random, reorgBlocks.First().BlockNumber, reorgBlocks.Length);

                allReorgBlocks.AddRange(reorgBlocks);
                allAddedBlocks.AddRange(addedBlocks);

                foreach (BlockReceipts block in reorgBlocks)
                    await logIndexStorage.RemoveReorgedAsync(block);

                if (compactAfter)
                    await CompactAsync(logIndexStorage);

                await logIndexStorage.AddReceiptsAsync(addedBlocks, false);
            }

            VerifyReceipts(logIndexStorage, testData, excludedBlocks: allReorgBlocks, addedBlocks: allAddedBlocks);
        }

        [Combinatorial]
        public async Task Set_ConsecutiveReorgsLast_Get_Test(
            [Values(new[] { 2, 1 }, new[] { 1, 2 })] int[] reorgDepths,
            [Values] bool compactBetween
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage();

            await AddReceiptsAsync(logIndexStorage, testData.Batches);

            BlockReceipts[] testBlocks = testData.Batches.SelectMany(b => b).ToArray();

            foreach (int reorgDepth in reorgDepths)
            {
                foreach (BlockReceipts block in testBlocks.TakeLast(reorgDepth).ToArray())
                    await logIndexStorage.RemoveReorgedAsync(block);

                if (compactBetween)
                    await CompactAsync(logIndexStorage);
            }

            VerifyReceipts(logIndexStorage, testData, maxBlock: testBlocks[^1].BlockNumber - reorgDepths.Max());
        }

        [Combinatorial]
        public async Task SetMultiInstance_Get_Test(
            [Values(100, int.MaxValue)] int compactionDistance,
            [Values] bool isBackwardsSync
        )
        {
            int half = testData.Batches.Length / 2;

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance))
                await AddReceiptsAsync(logIndexStorage, testData.Batches.Take(half));

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance))
                await AddReceiptsAsync(logIndexStorage, testData.Batches.Skip(half));

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance))
                VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        public async Task RepeatedSet_Get_Test(
            [Values(100, int.MaxValue)] int compactionDistance,
            [Values] bool isBackwardsSync
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            await AddReceiptsAsync(logIndexStorage, testData.Batches);
            await AddReceiptsAsync(logIndexStorage, testData.Batches);

            VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        public async Task RepeatedSetMultiInstance_Get_Test(
            [Values(100, int.MaxValue)] int compactionDistance,
            [Values] bool isBackwardsSync
        )
        {
            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance))
                await AddReceiptsAsync(logIndexStorage, testData.Batches);

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance))
                await AddReceiptsAsync(logIndexStorage, testData.Batches);

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance))
                VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        public async Task Set_NewInstance_Get_Test(
            [Values(1, 8)] int ioParallelism,
            [Values(100, int.MaxValue)] int compactionDistance,
            [Values] bool isBackwardsSync
        )
        {
            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance))
                await AddReceiptsAsync(logIndexStorage, testData.Batches);

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance))
                VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        [Repeat(RaceConditionTestRepeat)]
        [SuppressMessage("ReSharper", "AccessToDisposedClosure")]
        public async Task Set_ConcurrentGet_Test(
            [Values(1, 200, int.MaxValue)] int compactionDistance,
            [Values] bool isBackwardsSync
        )
        {
            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage(compactionDistance);

            using CancellationTokenSource getCancellation = new();
            CancellationToken token = getCancellation.Token;

            ConcurrentBag<Exception> exceptions = [];
            Thread[] getThreads =
            [
                new(() => VerifyReceiptsPartialLoop(new Random(42), logIndexStorage, testData, exceptions, token)),
                new(() => VerifyReceiptsPartialLoop(new Random(4242), logIndexStorage, testData, exceptions, token)),
                new(() => VerifyReceiptsPartialLoop(new Random(424242), logIndexStorage, testData, exceptions, token))
            ];
            getThreads.ForEach(t => t.Start());

            await AddReceiptsAsync(logIndexStorage, testData.Batches);

            await getCancellation.CancelAsync();
            getThreads.ForEach(t => t.Join());

            if (exceptions.FirstOrDefault() is { } exception)
                ExceptionDispatchInfo.Capture(exception).Throw();

            VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        public async Task SetFailure_Get_Test(
            [Values(1, 20, 51, 100)] int failOnCallN,
            [Values] bool isBackwardsSync
        )
        {
            BlockReceipts[][] batches = isBackwardsSync ? Reverse(testData.Batches) : testData.Batches;
            int midBlock = testData.Batches[^1][^1].BlockNumber / 2;

            await using ILogIndexStorage failLogIndexStorage = CreateLogIndexStorage(failOnBlock: midBlock, failOnCallN: failOnCallN);

            Exception exception = await Assert.ThrowsAsync<Exception>(() => AddReceiptsAsync(failLogIndexStorage, batches, isBackwardsSync));
            Assert.That(exception, Has.Message.EqualTo(SaveFailingLogIndexStorage.FailMessage));

            VerifyReceipts(
                failLogIndexStorage, testData,
                minBlock: failLogIndexStorage.MinBlockNumber ?? 0, maxBlock: failLogIndexStorage.MaxBlockNumber ?? 0
            );
        }

        [Combinatorial]
        public async Task SetFailure_Set_Get_Test(
            [Values(1, 20, 51, 100)] int failOnCallN,
            [Values] bool isBackwardsSync
        )
        {
            BlockReceipts[][] batches = isBackwardsSync ? Reverse(testData.Batches) : testData.Batches;
            int midBlock = testData.Batches[^1][^1].BlockNumber / 2;

            await using (ILogIndexStorage failLogIndexStorage = CreateLogIndexStorage(failOnBlock: midBlock, failOnCallN: failOnCallN))
            {
                Exception exception = await Assert.ThrowsAsync<Exception>(() => AddReceiptsAsync(failLogIndexStorage, batches, isBackwardsSync));
                Assert.That(exception, Has.Message.EqualTo(SaveFailingLogIndexStorage.FailMessage));
            }

            await using ILogIndexStorage logIndexStorage = CreateLogIndexStorage();
            await AddReceiptsAsync(logIndexStorage, batches, isBackwardsSync);

            VerifyReceipts(logIndexStorage, testData);
        }

        [Combinatorial]
        [SuppressMessage("ReSharper", "AccessToDisposedClosure")]
        public async Task SetMergeFailure_AnyWrite_Test(
            [Values(1, 20, 51, 100)] int failOnCallN
        )
        {
            int midBlock = testData.Batches[^1][^1].BlockNumber / 2;
            await using LogIndexStorage storage = (LogIndexStorage)CreateLogIndexStorage(failOnBlock: midBlock, failOnCallN: failOnCallN, failOnMerge: true);

            try
            {
                await AddReceiptsAsync(storage, testData.Batches);

                // force compaction if the error hasn't propagated already
                await storage.CompactAsync();
            }
            catch (LogIndexStateException)
            {
                // Expected
            }

            Assert.That(storage.HasBackgroundError, Is.True);

            IEnumerable<BlockReceipts> sinceLastBatch = testData.Batches.SelectMany(b => b)
                .SkipWhile(b => b.BlockNumber < storage.MaxBlockNumber);

            await Assert.ThatAsync(
                () => storage.AddReceiptsAsync(sinceLastBatch.Skip(1).Take(10).ToArray(), false),
                Throws.InstanceOf<LogIndexStateException>().And.Message.Contain("merge")
            );

            await Assert.ThatAsync(
                () => storage.RemoveReorgedAsync(sinceLastBatch.First()),
                Throws.InstanceOf<LogIndexStateException>().And.Message.Contain("merge")
            );

            await Assert.ThatAsync(
                () => storage.CompactAsync(),
                Throws.InstanceOf<LogIndexStateException>().And.Message.Contain("merge")
            );

            await Assert.DoesNotThrowAsync(() => storage.StopAsync());
            await Assert.DoesNotThrowAsync(() => storage.StopAsync());
        }

        [Combinatorial]
        public async Task Set_AlgoChange_Test()
        {
            if (CompressionAlgorithm.Supported.Count < 2)
                Assert.Ignore("Less than 2 supported compression algorithms");

            await using (ILogIndexStorage logIndexStorage = CreateLogIndexStorage())
                await AddReceiptsAsync(logIndexStorage, [testData.Batches[0]]);

            string oldAlgo = testData.Compression ?? CompressionAlgorithm.Best.Key;
            string newAlgo = CompressionAlgorithm.Supported.First(c => c.Key != oldAlgo).Key;

            NotSupportedException exception = Assert.Throws<NotSupportedException>(() => CreateLogIndexStorage(compressionAlgo: newAlgo));
            Assert.That(exception, Has.Message.Contain(oldAlgo).And.Message.Contain(newAlgo));
        }

        [Test]
        public async Task Reopen_resets_index_with_legacy_version()
        {
            Hash256[] oldTopics = [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD];
            Hash256[] newTopics = [TestItem.KeccakE, TestItem.KeccakF, TestItem.KeccakG, TestItem.KeccakH];
            IDbFactory dbFactory = CreateRecordingDbFactory();

            await using (ILogIndexStorage storage = CreateLogIndexStorage(dbFactory: dbFactory))
            {
                await AddBlocksAsync(storage, TestItem.AddressA, oldTopics, forward: 10, backward: 9);
                AssertBlocks(storage, TestItem.AddressA, oldTopics, [9, 10]);

                IDb meta = _root.GetColumnDb(LogIndexColumns.Meta);
                meta.Set("ver"u8, [1]);
                meta.Set("sentinel"u8, [1]);
            }

            await using (ILogIndexStorage storage = CreateLogIndexStorage(dbFactory: dbFactory))
            {
                IDb meta = _root.GetColumnDb(LogIndexColumns.Meta);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((storage.MinBlockNumber, storage.MaxBlockNumber), Is.EqualTo(((int?)null, (int?)null)));
                    Assert.That(meta.Get("ver"u8), Is.EqualTo(new byte[] { 2 }));
                    Assert.That(new[] { meta.Get("sentinel"u8), meta.Get("min"u8), meta.Get("max"u8) }, Is.All.Null);
                    AssertBlocks(storage, TestItem.AddressA, oldTopics, []);
                }

                await AddBlocksAsync(storage, TestItem.AddressB, newTopics, forward: 20, backward: 19);
            }

            await using (ILogIndexStorage storage = CreateLogIndexStorage(dbFactory: dbFactory))
            {
                Assert.That((storage.MinBlockNumber, storage.MaxBlockNumber), Is.EqualTo(((int?)19, (int?)20)));
                AssertBlocks(storage, TestItem.AddressB, newTopics, [19, 20]);
                AssertBlocks(storage, TestItem.AddressA, oldTopics, []);
            }
        }

        [Test]
        public async Task Reopen_keeps_index_with_current_version()
        {
            Hash256[] topics = [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD];
            IDbFactory dbFactory = CreateRecordingDbFactory();

            await using (ILogIndexStorage storage = CreateLogIndexStorage(dbFactory: dbFactory))
                await AddBlocksAsync(storage, TestItem.AddressA, topics, forward: 10, backward: 9);

            await using (ILogIndexStorage storage = CreateLogIndexStorage(dbFactory: dbFactory))
            using (Assert.EnterMultipleScope())
            {
                Assert.That((storage.MinBlockNumber, storage.MaxBlockNumber), Is.EqualTo(((int?)9, (int?)10)));
                Assert.That(_root.GetColumnDb(LogIndexColumns.Meta).Get("ver"u8), Is.EqualTo(new byte[] { 2 }));
                AssertBlocks(storage, TestItem.AddressA, topics, [9, 10]);
            }
        }

        [Test]
        public async Task Reopen_resets_index_without_version_or_with_reset_config([Values] bool resetConfig)
        {
            Hash256[] topics = [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD];
            IDbFactory dbFactory = CreateRecordingDbFactory();

            await using (ILogIndexStorage storage = CreateLogIndexStorage(dbFactory: dbFactory))
            {
                await AddBlocksAsync(storage, TestItem.AddressA, topics, forward: 10, backward: 9);

                // Without the reset config: index data left with an empty Meta, as after a reset whose delete failed
                if (!resetConfig)
                {
                    IDb meta = _root.GetColumnDb(LogIndexColumns.Meta);
                    foreach (byte[] key in meta.GetAllKeys().ToArray())
                        meta.Remove(key);
                }
            }

            await using (ILogIndexStorage storage = CreateLogIndexStorage(dbFactory: dbFactory, reset: resetConfig))
            using (Assert.EnterMultipleScope())
            {
                Assert.That((storage.MinBlockNumber, storage.MaxBlockNumber), Is.EqualTo(((int?)null, (int?)null)));
                Assert.That(_root.GetColumnDb(LogIndexColumns.Meta).Get("ver"u8), Is.EqualTo(new byte[] { 2 }));
                AssertBlocks(storage, TestItem.AddressA, topics, []);
            }
        }

        [Test]
        public void Reset_fails_when_data_survives_clear([Values] LogIndexColumns column, [Values] bool legacyVersion)
        {
            // The old root holds either a legacy version or data without any version
            ReleaseCountingDb legacyMeta = new();
            legacyMeta.Set(legacyVersion ? "ver"u8 : "leftover"u8, [1]);
            IColumnsDb<LogIndexColumns> legacy = Substitute.For<IColumnsDb<LogIndexColumns>>();
            legacy.ColumnKeys.Returns(Enum.GetValues<LogIndexColumns>());
            legacy.GetColumnDb(Arg.Any<LogIndexColumns>()).Returns(legacyMeta);

            // A clear that returned without deleting anything: the reopened database still has a key
            MemColumnsDb<LogIndexColumns> leftover = new();
            ReleaseCountingDb replacementMeta = new();
            IDb Column(LogIndexColumns key) => key == LogIndexColumns.Meta ? replacementMeta : leftover.GetColumnDb(key);
            Column(column).Set("leftover"u8, [1]);
            IColumnsDb<LogIndexColumns> replacement = Substitute.For<IColumnsDb<LogIndexColumns>>();
            replacement.ColumnKeys.Returns(leftover.ColumnKeys);
            replacement.GetColumnDb(Arg.Any<LogIndexColumns>()).Returns(c => Column(c.Arg<LogIndexColumns>()));

            DbSettings? rootSettings = null;
            IDbFactory dbFactory = Substitute.For<IDbFactory>();
            dbFactory.CreateColumnsDb<LogIndexColumns>(Arg.Do<DbSettings>(s => rootSettings = s)).Returns(legacy, replacement);
            dbFactory.GetFullDbPath(Arg.Any<DbSettings>()).Returns(c => $"/data/{c.Arg<DbSettings>().DbName}/{c.Arg<DbSettings>().DbPath}");

            LogIndexStateException exception = Assert.Throws<LogIndexStateException>(() => CreateLogIndexStorage(dbFactory: dbFactory));
            replacement.Received(1).Dispose();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exception.Message, Does.Contain($"{column} still has data")
                    .And.Contain($"Delete /data/{rootSettings!.DbName}/{rootSettings.DbPath} manually"));
                Assert.That(replacementMeta.Get("ver"u8), Is.Null);
                Assert.That((legacyMeta.Releases, replacementMeta.Releases), Is.EqualTo((1, 0)), "stored version released through the meta that returned it");
            }
        }

        private sealed class ReleaseCountingDb : MemDb, IReadOnlyKeyValueStore
        {
            public int Releases { get; private set; }
            public new void DangerousReleaseMemory(in ReadOnlySpan<byte> span) => Releases++;
        }

        private IDbFactory CreateRecordingDbFactory()
        {
            IDbFactory dbFactory = Substitute.For<IDbFactory>();
            dbFactory.CreateColumnsDb<LogIndexColumns>(Arg.Any<DbSettings>())
                .Returns(c => _root = _dbFactory.CreateColumnsDb<LogIndexColumns>(c.Arg<DbSettings>()));
            dbFactory.GetFullDbPath(Arg.Any<DbSettings>()).Returns(c => _dbFactory.GetFullDbPath(c.Arg<DbSettings>()));
            return dbFactory;
        }

        private static async Task AddBlocksAsync(ILogIndexStorage storage, Address address, Hash256[] topics, int forward, int backward)
        {
            TxReceipt[] receipts = [new() { Logs = [Build.A.LogEntry.WithAddress(address).WithTopics(topics).TestObject] }];
            await storage.AddReceiptsAsync([new BlockReceipts(forward, receipts)], isBackwardSync: false);
            await storage.AddReceiptsAsync([new BlockReceipts(backward, receipts)], isBackwardSync: true);
        }

        private static void AssertBlocks(ILogIndexStorage storage, Address address, Hash256[] topics, int[] expected)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(storage.GetBlockNumbersFor(address, 0, int.MaxValue), Is.EqualTo(expected), "address");
                for (int i = 0; i < topics.Length; i++)
                    Assert.That(storage.GetBlockNumbersFor(i, topics[i], 0, int.MaxValue), Is.EqualTo(expected), $"topic {i}");
            }
        }

        private static BlockReceipts[] GenerateBlocks(Random random, int from, int count) =>
            new TestData(random, 1, count, startNum: from).Batches[0];

        private static async Task AddReceiptsAsync(ILogIndexStorage logIndexStorage, IEnumerable<BlockReceipts[]> batches, bool isBackwardsSync = false)
        {
            long timestamp = Stopwatch.GetTimestamp();

            LogIndexUpdateStats totalStats = new(logIndexStorage);
            (int count, int length) = (0, 0);
            foreach (BlockReceipts[] batch in batches)
            {
                count++;
                length = batch.Length;
                await logIndexStorage.AddReceiptsAsync(batch, isBackwardsSync, totalStats);
            }

            if (LogStatistics)
            {
                await TestContext.Out.WriteLineAsync(
                    $"""
                     x{count} {nameof(LogIndexStorage.AddReceiptsAsync)}([{length}], {isBackwardsSync}) in {Stopwatch.GetElapsedTime(timestamp)}:
                     {totalStats:d}
                     {'\t'}DB size: {logIndexStorage.GetDbSize()}

                     """
                );
            }
        }

        private static void VerifyReceipts(ILogIndexStorage logIndexStorage, TestData testData,
            Dictionary<Address, HashSet<int>>? excludedAddresses = null,
            Dictionary<int, Dictionary<Hash256, HashSet<int>>>? excludedTopics = null,
            Dictionary<Address, HashSet<int>>? addedAddresses = null,
            Dictionary<int, Dictionary<Hash256, HashSet<int>>>? addedTopics = null,
            int? minBlock = null, int? maxBlock = null,
            bool validateMinMax = true
        )
        {
            minBlock ??= testData.Batches[0][0].BlockNumber;
            maxBlock ??= testData.Batches[^1][^1].BlockNumber;

            if (validateMinMax)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(logIndexStorage.MinBlockNumber, Is.EqualTo(minBlock));
                    Assert.That(logIndexStorage.MaxBlockNumber, Is.EqualTo(maxBlock));
                }
            }

            foreach ((Address address, HashSet<int> blocks) in testData.AddressMap)
            {
                IEnumerable<int> expectedBlocks = blocks;

                if (excludedAddresses != null && excludedAddresses.TryGetValue(address, out HashSet<int> addressExcludedBlocks))
                    expectedBlocks = expectedBlocks.Except(addressExcludedBlocks);

                if (addedAddresses != null && addedAddresses.TryGetValue(address, out HashSet<int> addressAddedBlocks))
                    expectedBlocks = expectedBlocks.Concat(addressAddedBlocks);

                expectedBlocks = expectedBlocks.Order();

                if (minBlock > testData.Batches[0][0].BlockNumber)
                    expectedBlocks = expectedBlocks.SkipWhile(b => b < minBlock);

                if (maxBlock < testData.Batches[^1][^1].BlockNumber)
                    expectedBlocks = expectedBlocks.TakeWhile(b => b <= maxBlock);

                expectedBlocks = expectedBlocks.ToArray();

                foreach ((int from, int to) in testData.Ranges)
                {
                    Assert.That(
                        logIndexStorage.GetBlockNumbersFor(address, from, to),
                        Is.EqualTo(expectedBlocks.SkipWhile(i => i < from).TakeWhile(i => i <= to)),
                        $"Address: {address}, from {from} to {to}"
                    );
                }
            }

            foreach ((int idx, Dictionary<Hash256, HashSet<int>> byTopic) in testData.TopicMap)
            {
                foreach ((Hash256 topic, HashSet<int> blocks) in byTopic)
                {
                    IEnumerable<int> expectedBlocks = blocks;

                    if (excludedTopics != null && excludedTopics[idx].TryGetValue(topic, out HashSet<int> topicExcludedBlocks))
                        expectedBlocks = expectedBlocks.Except(topicExcludedBlocks);

                    if (addedTopics != null && addedTopics[idx].TryGetValue(topic, out HashSet<int> topicAddedBlocks))
                        expectedBlocks = expectedBlocks.Concat(topicAddedBlocks);

                    expectedBlocks = expectedBlocks.Order();

                    if (minBlock > testData.Batches[0][0].BlockNumber)
                        expectedBlocks = expectedBlocks.SkipWhile(b => b < minBlock);

                    if (maxBlock < testData.Batches[^1][^1].BlockNumber)
                        expectedBlocks = expectedBlocks.TakeWhile(b => b <= maxBlock);

                    expectedBlocks = expectedBlocks.ToArray();

                    foreach ((int from, int to) in testData.Ranges)
                    {
                        Assert.That(
                            logIndexStorage.GetBlockNumbersFor(idx, topic, from, to),
                            Is.EqualTo(expectedBlocks.SkipWhile(i => i < from).TakeWhile(i => i <= to)),
                            $"Topic: [{idx}] {topic}, {from} - {to}"
                        );
                    }
                }
            }
        }

        private static void VerifyReceipts(ILogIndexStorage logIndexStorage, TestData testData,
            IEnumerable<BlockReceipts>? excludedBlocks, IEnumerable<BlockReceipts>? addedBlocks = null,
            int? minBlock = null, int? maxBlock = null,
            bool validateMinMax = true)
        {
            (Dictionary<Address, HashSet<int>> address, Dictionary<int, Dictionary<Hash256, HashSet<int>>> topic) excludeMaps = excludedBlocks == null ? default : TestData.GenerateMaps(excludedBlocks);
            (Dictionary<Address, HashSet<int>> address, Dictionary<int, Dictionary<Hash256, HashSet<int>>> topic) addMaps = addedBlocks == null ? default : TestData.GenerateMaps(addedBlocks);

            VerifyReceipts(
                logIndexStorage, testData,
                excludedAddresses: excludeMaps.address, excludedTopics: excludeMaps.topic,
                addedAddresses: addMaps.address, addedTopics: addMaps.topic,
                minBlock: minBlock, maxBlock: maxBlock,
                validateMinMax: validateMinMax
            );
        }

        private static void VerifyReceiptsPartialLoop(Random random, ILogIndexStorage logIndexStorage, TestData testData,
            ConcurrentBag<Exception> exceptions, CancellationToken cancellationToken)
        {
            try
            {
                (List<Address> addresses, List<(int, Hash256)> topics) = (testData.Addresses, testData.Topics);

                while (!cancellationToken.IsCancellationRequested)
                {
                    if (addresses.Count != 0)
                    {
                        Address address = random.NextFrom(addresses);
                        HashSet<int> expectedBlocks = testData.AddressMap[address];

                        if (logIndexStorage.MinBlockNumber is not { } min || logIndexStorage.MaxBlockNumber is not { } max)
                            continue;

                        Assert.That(
                            logIndexStorage.GetBlockNumbersFor(address, min, max),
                            Is.EqualTo(expectedBlocks.SkipWhile(i => i < min).TakeWhile(i => i <= max)),
                            $"Address: {address}, available: {min} - {max}"
                        );
                    }

                    if (topics.Count != 0)
                    {
                        (int idx, Hash256 topic) = random.NextFrom(topics);
                        HashSet<int> expectedBlocks = testData.TopicMap[idx][topic];

                        if (logIndexStorage.MinBlockNumber is not { } min || logIndexStorage.MaxBlockNumber is not { } max)
                            continue;

                        Assert.That(
                            logIndexStorage.GetBlockNumbersFor(idx, topic, min, max),
                            Is.EqualTo(expectedBlocks.SkipWhile(i => i < min).TakeWhile(i => i <= max)),
                            $"Topic: [{idx}] {topic}, available: {min} - {max}"
                        );
                    }
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        }

        private static BlockReceipts[][] Reverse(BlockReceipts[][] batches)
        {
            int length = batches.Length;
            BlockReceipts[][] result = new BlockReceipts[length][];

            int index = 0;
            foreach (BlockReceipts[] batch in batches.Reverse())
                result[index++] = batch.Reverse().ToArray();

            return result;
        }

        private static BlockReceipts[][] Intersect(BlockReceipts[][] batches)
        {
            BlockReceipts[][] result = new BlockReceipts[batches.Length + 1][];

            for (int i = 0; i < result.Length; i++)
            {
                if (i == 0)
                    result[i] = batches[i];
                else if (i == batches.Length)
                    result[i] = batches[^1].Skip(batches[^2].Length / 2).ToArray();
                else
                    result[i] = batches[i - 1].Skip(batches[i - 1].Length / 2).Concat(batches[i].Take(batches[i].Length / 2)).ToArray();
            }

            return result;
        }

        private static async Task CompactAsync(ILogIndexStorage logIndexStorage)
        {
            long timestamp = Stopwatch.GetTimestamp();
            await ((LogIndexStorage)logIndexStorage).CompactAsync();

            if (LogStatistics)
            {
                await TestContext.Out.WriteLineAsync(
                    $"""
                     {nameof(LogIndexStorage.CompactAsync)}() in {Stopwatch.GetElapsedTime(timestamp)}:
                     {'\t'}DB size: {logIndexStorage.GetDbSize()}

                     """
                );
            }
        }

        public class TestData
        {
            private readonly int _batchCount;
            private readonly int _blocksPerBatch;
            private readonly int _startNum;

            // Lazy avoids generating all the data just to display test cases in the runner
            private readonly Lazy<BlockReceipts[][]> _batches;
            public BlockReceipts[][] Batches => _batches.Value;

            private List<Address>? _addresses;
            private List<(int, Hash256)>? _topics;

            private readonly Lazy<IEnumerable<(int from, int to)>> _ranges;
            public IEnumerable<(int from, int to)> Ranges => _ranges.Value;

            public Dictionary<Address, HashSet<int>> AddressMap { get; private set; } = [];
            public Dictionary<int, Dictionary<Hash256, HashSet<int>>> TopicMap { get; private set; } = [];

            public List<Address> Addresses
            {
                get
                {
                    _ = Batches;
                    return _addresses!;
                }
            }

            public List<(int, Hash256)> Topics
            {
                get
                {
                    _ = Batches;
                    return _topics!;
                }
            }

            public bool ExtendedGetRanges { get; init; }
            public string? Compression { get; init; }

            public TestData(Random random, int batchCount, int blocksPerBatch, int startNum = 0)
            {
                _batchCount = batchCount;
                _blocksPerBatch = blocksPerBatch;
                _startNum = startNum;

                _batches = new(() => GenerateBatches(random, batchCount, blocksPerBatch, startNum));
                _ranges = new(() => ExtendedGetRanges ? GenerateExtendedRanges() : GenerateSimpleRanges());
            }

            public TestData(int batchCount, int blocksPerBatch, int startNum = 0) : this(new(42), batchCount, blocksPerBatch, startNum) { }

            private BlockReceipts[][] GenerateBatches(Random random, int batchCount, int blocksPerBatch, int startNum = 0)
            {
                BlockReceipts[][] batches = new BlockReceipts[batchCount][];
                int blocksCount = batchCount * blocksPerBatch;

                Address[] customAddresses =
                [
                    Address.Zero, Address.MaxValue,
                    new(new byte[] { 1 }.PadLeft(Address.Size)), new(new byte[] { 1, 1 }.PadLeft(Address.Size)),
                    new(new byte[] { 1 }.PadRight(Address.Size)), new(new byte[] { 1, 1 }.PadRight(Address.Size)),
                    new(new byte[] { 0 }.PadLeft(Address.Size, 0xFF)), new(new byte[] { 0 }.PadRight(Address.Size, 0xFF)),
                ];

                Hash256[] customTopics =
                [
                    Hash256.Zero, new(Array.Empty<byte>().PadRight(Hash256.Size, 0xFF)),
                    new(new byte[] { 0 }.PadLeft(Hash256.Size)), new(new byte[] { 1 }.PadLeft(Hash256.Size)),
                    new(new byte[] { 0 }.PadRight(Hash256.Size)), new(new byte[] { 1 }.PadRight(Hash256.Size)),
                    new(new byte[] { 0 }.PadLeft(Hash256.Size, 0xFF)), new(new byte[] { 0 }.PadRight(Hash256.Size, 0xFF)),
                ];

                Address[] addresses = Enumerable.Repeat(0, Math.Max(10, blocksCount / 5) - customAddresses.Length)
                //var addresses = Enumerable.Repeat(0, 0)
                    .Select(_ => new Address(random.NextBytes(Address.Size)))
                    .Concat(customAddresses)
                    .ToArray();
                Hash256[] topics = Enumerable.Repeat(0, addresses.Length * 7 - customTopics.Length)
                //var topics = Enumerable.Repeat(0, 0)
                    .Select(_ => new Hash256(random.NextBytes(Hash256.Size)))
                    .Concat(customTopics)
                    .ToArray();

                // Generate batches
                int blockNum = startNum;
                for (int i = 0; i < batches.Length; i++)
                {
                    BlockReceipts[] batch = batches[i] = new BlockReceipts[blocksPerBatch];

                    for (int j = 0; j < batch.Length; j++)
                        batch[j] = new(blockNum++, GenerateReceipts(random, addresses, topics));
                }

                (Dictionary<Address, HashSet<int>> address, Dictionary<int, Dictionary<Hash256, HashSet<int>>> topic) maps = GenerateMaps(batches.SelectMany(b => b));

                (AddressMap, TopicMap) = (maps.address, maps.topic);

                _addresses = maps.address.Keys.ToList();
                _topics = maps.topic.SelectMany(byIdx => byIdx.Value.Select(byTpc => (byIdx.Key, byTpc.Key))).ToList();

                return batches;
            }

            public static (Dictionary<Address, HashSet<int>> address, Dictionary<int, Dictionary<Hash256, HashSet<int>>> topic) GenerateMaps(
                IEnumerable<BlockReceipts> blocks)
            {
                Dictionary<Address, HashSet<int>> address = [];
                Dictionary<int, Dictionary<Hash256, HashSet<int>>> topic = [];

                foreach (BlockReceipts block in blocks)
                {
                    BlockReceipts.LogReader logs = block.ReadLogs();
                    while (logs.TryGetNext(out ReadOnlySpan<byte> logAddress, out ReadOnlySpan<byte> logTopics))
                    {
                        HashSet<int> addressMap = address.GetOrAdd(new Address(logAddress), static _ => []);
                        addressMap.Add(block.BlockNumber);

                        for (int i = 0; i < logTopics.Length / Hash256.Size; i++)
                        {
                            Dictionary<Hash256, HashSet<int>> topicI = topic.GetOrAdd(i, static _ => []);
                            HashSet<int> topicMap = topicI.GetOrAdd(new Hash256(logTopics.Slice(i * Hash256.Size, Hash256.Size)), static _ => []);
                            topicMap.Add(block.BlockNumber);
                        }
                    }
                }

                return (address, topic);
            }

            private static TxReceipt[] GenerateReceipts(Random random, Address[] addresses, Hash256[] topics)
            {
                (int min, int max) logsPerBlock = (0, 200);
                (int min, int max) logsPerTx = (0, 10);

                LogEntry[] logs = Enumerable
                    .Repeat(0, random.Next(logsPerBlock.min, logsPerBlock.max + 1))
                    .Select(_ => Build.A.LogEntry
                        .WithAddress(random.NextFrom(addresses))
                        .WithTopics(topics.Length == 0
                            ? []
                            : Enumerable.Repeat(0, random.Next(4)).Select(_ => random.NextFrom(topics)).ToArray()
                        ).TestObject
                    ).ToArray();

                List<TxReceipt> receipts = [];
                for (int i = 0; i < logs.Length;)
                {
                    int count = random.Next(logsPerTx.min, Math.Min(logsPerTx.max, logs.Length - i) + 1);
                    Range range = i..(i + count);

                    receipts.Add(new() { Logs = logs[range] });
                    i = range.End.Value;
                }

                return receipts.ToArray();
            }

            private static HashSet<(int from, int to)> GenerateSimpleRanges(int min, int max)
            {
                int quarter = (max - min) / 4;
                return [(0, int.MaxValue), (min, max), (min + quarter, max - quarter)];
            }

            private static HashSet<(int from, int to)> GenerateExtendedRanges(int min, int max)
            {
                HashSet<(int, int)> ranges = [];

                int[] edges = [min - 1, min, min + 1, max - 1, max + 1];
                ranges.AddRange(edges.SelectMany(_ => edges, static (x, y) => (x, y)));

                const int step = 100;
                for (int i = min; i <= max; i += step)
                {
                    int[] middles = new[] { i - step, i - 1, i, i + 1, i + step };
                    ranges.AddRange(middles.SelectMany(_ => middles, static (x, y) => (x, y)));
                }

                return ranges;
            }

            private HashSet<(int from, int to)> GenerateSimpleRanges() => GenerateSimpleRanges(
                _startNum, _startNum + _batchCount * _blocksPerBatch - 1
            );

            private HashSet<(int from, int to)> GenerateExtendedRanges() => GenerateExtendedRanges(
                _startNum, _startNum + _batchCount * _blocksPerBatch - 1
            );

            public override string ToString() =>
                $"{_batchCount} * {_blocksPerBatch} blocks (ex-ranges: {ExtendedGetRanges}, compression: {Compression})";
        }

        private class SaveFailingLogIndexStorage(IDbFactory dbFactory, ILogManager logManager, ILogIndexConfig config)
            : LogIndexStorage(dbFactory, logManager, config)
        {
            public const string FailMessage = "Test exception.";

            public int FailOnBlock { get; init; }
            public int FailOnCallN { get; init; }
            public bool FailOnMerge { get; init; }

            private int _count;
            private bool _corrupted;

            protected override void MergeBlockNumbers(IWriteBatch dbBatch, ReadOnlySpan<byte> key, List<int> numbers, bool isBackwardSync, LogIndexUpdateStats? stats)
            {
                bool isFailBlock =
                    FailOnBlock >= Math.Min(numbers[0], numbers[^1]) &&
                    FailOnBlock <= Math.Max(numbers[0], numbers[^1]);

                if (isFailBlock && Interlocked.Increment(ref _count) >= FailOnCallN && !Interlocked.Exchange(ref _corrupted, true))
                {
                    if (FailOnMerge)
                    {
                        // Force "invalid order" in MergeOperator
                        int invalidBlockNum = isBackwardSync ? int.MaxValue : 0;
                        base.MergeBlockNumbers(dbBatch, key, [invalidBlockNum], isBackwardSync, stats);
                    }
                    else
                    {
                        throw new(FailMessage);
                    }
                }

                base.MergeBlockNumbers(dbBatch, key, numbers, isBackwardSync, stats);
            }
        }
    }
}
