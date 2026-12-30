// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.History;
using Nethermind.Init.Steps.Migrations;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Synchronization.Reporting;
using Testably.Abstractions;

namespace Nethermind.Runner.Test.Ethereum.Steps.Migrations;

[Parallelizable(ParallelScope.All)]
public class ReceiptTxHashesMigrationTests
{
    private static readonly ReceiptArrayStorageDecoder CompactDecoder = new(compactEncoding: true);

    [Test]
    public async Task Adds_transaction_hashes_to_compact_receipts_and_does_not_repeat_after_a_restart()
    {
        using Chain chain = new(3);
        for (ulong number = 1; number <= 3; number++)
        {
            chain.Store(number, CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage));
        }

        await chain.RunMigration();

        using (Assert.EnterMultipleScope())
        {
            for (ulong number = 1; number <= 3; number++)
            {
                Assert.That(chain.Read(number), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithTxHashes(number), RlpBehaviors.Storage)));
            }
        }

        byte[] writtenAfterCompletion = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(3), RlpBehaviors.Storage);
        chain.Store(3, writtenAfterCompletion);
        await chain.RunMigration();
        Assert.That(chain.Read(3), Is.EqualTo(writtenAfterCompletion));
    }

    [Test]
    public async Task Leaves_values_that_cannot_take_transaction_hashes_unchanged()
    {
        using Chain chain = new(4);
        byte[] withHashes = CompactDecoder.Encode(chain.ReceiptsWithTxHashes(1), RlpBehaviors.Storage);
        byte[] full = new ReceiptArrayStorageDecoder(compactEncoding: false).Encode(chain.ReceiptsWithTxHashes(2), RlpBehaviors.Storage);
        byte[] withoutBody = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(4), RlpBehaviors.Storage);
        chain.Store(1, withHashes);
        chain.Store(2, full);
        chain.Store(4, withoutBody);
        chain.DeleteBody(4);

        await chain.RunMigration();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Read(1), Is.EqualTo(withHashes));
            Assert.That(chain.Read(2), Is.EqualTo(full));
            Assert.That(chain.Read(3), Is.Null);
            Assert.That(chain.Read(4), Is.EqualTo(withoutBody));
        }
    }

    [Test]
    public async Task Waits_until_block_processing_stops_before_a_block()
    {
        using Chain chain = new(1);
        byte[] withoutHashes = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(1), RlpBehaviors.Storage);
        chain.Store(1, withoutHashes);
        chain.ProcessingQueue.IsProcessingBlocks(Arg.Any<ulong?>()).Returns(true, true, false);

        await chain.RunMigration();

        // Three checks before the block and one before the last compaction.
        chain.ProcessingQueue.Received(4).IsProcessingBlocks(Arg.Any<ulong?>());
        Assert.That(chain.Read(1), Is.Not.EqualTo(withoutHashes));
    }

    [Test]
    public async Task Waits_while_blocks_are_queued_for_processing()
    {
        using Chain chain = new(1);
        byte[] withoutHashes = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(1), RlpBehaviors.Storage);
        chain.Store(1, withoutHashes);
        chain.ProcessingQueue.IsEmpty.Returns(false, false, true);

        await chain.RunMigration();

        // Three checks before the block and one before the last compaction.
        _ = chain.ProcessingQueue.Received(4).IsEmpty;
        Assert.That(chain.Read(1), Is.Not.EqualTo(withoutHashes));
    }

    [Test]
    public async Task Stops_at_the_oldest_unreclaimed_block_when_it_rises_during_the_pass()
    {
        using Chain chain = new(3);
        byte[][] withoutHashes = new byte[4][];
        for (ulong number = 1; number <= 3; number++)
        {
            withoutHashes[number] = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage);
            chain.Store(number, withoutHashes[number]);
        }

        chain.HistoryPruner.OldestUnreclaimedBlockNumber.Returns(0UL, 0UL, 3UL);
        TestLogger logger = new();

        await chain.RunMigration(new ReceiptConfig(), new OneLoggerLogManager(new(logger)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Read(3), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithTxHashes(3), RlpBehaviors.Storage)));
            Assert.That(chain.Read(2), Is.EqualTo(withoutHashes[2]));
            Assert.That(chain.Read(1), Is.EqualTo(withoutHashes[1]));
            Assert.That(logger.LogList.Last(static line => line.StartsWith("Receipt hashes")), Does.Match(@"^Receipt hashes\s+1 /\s+1 "));
        }
    }

    [Test]
    public async Task Migrates_below_the_ancient_barrier_once_the_pruner_loads_its_pointers([Values] bool restarted)
    {
        using Chain chain = new(3);
        byte[][] withoutHashes = new byte[4][];
        for (ulong number = 1; number <= 3; number++)
        {
            withoutHashes[number] = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage);
            chain.Store(number, withoutHashes[number]);
        }

        bool pointersLoaded = false;
        chain.BlockTree.NewOldestBlock(3);
        chain.HistoryPruner.OldestUnreclaimedBlockNumber.Returns(_ => pointersLoaded ? 1UL : 3UL);
        chain.HistoryPruner.OldestBlockHeader.Returns(_ =>
        {
            pointersLoaded = true;
            chain.BlockTree.NewOldestBlock(1);
            return chain.Blocks[1].Header;
        });
        if (restarted) chain.SavePosition(2);

        await chain.RunMigration();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Read(3), Is.EqualTo(restarted ? withoutHashes[3] : CompactDecoder.Encode(chain.ReceiptsWithTxHashes(3), RlpBehaviors.Storage)));
            Assert.That(chain.Read(2), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithTxHashes(2), RlpBehaviors.Storage)));
            Assert.That(chain.Read(1), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithTxHashes(1), RlpBehaviors.Storage)));
        }
    }

    [Test]
    public async Task Keeps_its_position_at_the_ancient_barrier_until_the_pruner_loads_its_pointers()
    {
        using Chain chain = new(3);
        for (ulong number = 1; number <= 3; number++)
        {
            chain.Store(number, CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage));
        }

        bool pointersLoaded = false;
        chain.BlockTree.NewOldestBlock(3);
        chain.HistoryPruner.OldestUnreclaimedBlockNumber.Returns(_ => pointersLoaded ? 2UL : 3UL);
        chain.HistoryPruner.OldestBlockHeader.Returns(_ => pointersLoaded ? chain.Blocks[2].Header : null);

        await chain.RunMigration();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Read(2), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(2), RlpBehaviors.Storage)));
            Assert.That(chain.ReadPosition(), Is.EqualTo(2UL));
        }

        pointersLoaded = true;
        chain.BlockTree.NewOldestBlock(2);
        await chain.RunMigration();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Read(3), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithTxHashes(3), RlpBehaviors.Storage)));
            Assert.That(chain.Read(2), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithTxHashes(2), RlpBehaviors.Storage)));
            Assert.That(chain.Read(1), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(1), RlpBehaviors.Storage)));
            Assert.That(chain.ReadPosition(), Is.EqualTo(1UL));
        }
    }

    [Test]
    public async Task Keeps_a_margin_above_the_history_pruning_cutoff()
    {
        using Chain chain = new(2);
        byte[] withoutHashes = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(2), RlpBehaviors.Storage);
        chain.Store(2, withoutHashes);
        chain.HistoryPruner.CutoffBlockNumber.Returns(0UL);

        await chain.RunMigration();

        Assert.That(chain.Read(2), Is.EqualTo(withoutHashes));
    }

    [Test]
    public async Task Adds_transaction_hashes_to_receipts_written_while_disabled_after_it_is_enabled_again()
    {
        using Chain chain = new(2);
        for (ulong number = 1; number <= 2; number++)
        {
            chain.Store(number, CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage));
        }

        await chain.RunMigration();
        byte[] writtenWhileDisabled = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(2), RlpBehaviors.Storage);
        chain.Store(2, writtenWhileDisabled);
        await chain.RunMigration(new ReceiptConfig { StoreTxHashes = false });

        await chain.RunMigration();

        Assert.That(chain.Read(2), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithTxHashes(2), RlpBehaviors.Storage)));
    }

    [Test]
    public void Is_registered_as_a_database_migration()
    {
        using Chain chain = new(1);

        Assert.That(chain.RegisteredMigrations().OfType<ReceiptTxHashesMigration>().Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task Logs_its_progress_while_it_runs()
    {
        using Chain chain = new(3);
        for (ulong number = 1; number <= 3; number++)
        {
            chain.Store(number, CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage));
        }

        TestLogger logger = new();
        await chain.RunMigration(new ReceiptConfig(), new OneLoggerLogManager(new(logger)));

        Assert.That(logger.LogList, Has.Some.Matches(@"^Receipt hashes\s+1 /\s+3 "));
    }

    [Test]
    public async Task Counts_the_blocks_done_before_a_restart_in_its_progress()
    {
        using Chain chain = new(3);
        for (ulong number = 1; number <= 3; number++)
        {
            chain.Store(number, CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage));
        }

        chain.SavePosition(2);
        TestLogger logger = new();
        await chain.RunMigration(new ReceiptConfig(), new OneLoggerLogManager(new(logger)));

        Assert.That(logger.LogList, Has.Some.Matches(@"^Receipt hashes\s+2 /\s+3 "));
    }

    [Test]
    public async Task Logs_a_final_progress_line_when_it_stops()
    {
        using Chain chain = new(3);
        for (ulong number = 1; number <= 3; number++)
        {
            chain.Store(number, CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage));
        }

        TestLogger logger = new();
        await chain.RunMigration(new ReceiptConfig(), new OneLoggerLogManager(new(logger)), new ManualTimestamper());

        Assert.That(logger.LogList.Where(static line => line.StartsWith("Receipt hashes")), Has.One.Matches(@"^Receipt hashes\s+3 /\s+3 "));
    }

    [Test]
    public async Task Borrows_each_receipts_value_and_writes_the_new_value_as_a_span()
    {
        using Chain chain = new(3);
        for (ulong number = 1; number <= 3; number++)
        {
            chain.Store(number, CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage));
        }

        IColumnsDb<ReceiptsColumns> columns = chain.ReceiptsDb;
        SpanCountingDb blocks = new(columns.GetColumnDb(ReceiptsColumns.Blocks));
        IColumnsDb<ReceiptsColumns> observed = WithBlocksColumn(columns, blocks);

        TestLogger logger = new();
        await chain.RunMigration(new ReceiptConfig(), new OneLoggerLogManager(new(logger)), receiptsDb: observed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks.Borrows, Is.EqualTo(3));
            Assert.That(blocks.CacheMissHints, Is.EqualTo(3));
            Assert.That(blocks.Spans, Is.Zero);
            Assert.That(blocks.ArrayReads, Is.Zero);
            Assert.That(blocks.SpanWrites, Is.EqualTo(3));
            Assert.That(blocks.ArrayWrites, Is.Zero);
            Assert.That(logger.LogList, Has.Some.Contains("of 3 blocks, 198 bytes added"));
            Assert.That(chain.Read(2), Is.EqualTo(CompactDecoder.Encode(chain.ReceiptsWithTxHashes(2), RlpBehaviors.Storage)));
        }
    }

    [Test]
    public async Task Does_nothing_when_disabled()
    {
        using Chain chain = new(1);
        byte[] withoutHashes = CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(1), RlpBehaviors.Storage);
        chain.Store(1, withoutHashes);

        await chain.RunMigration(new ReceiptConfig { StoreTxHashes = false });

        Assert.That(chain.Read(1), Is.EqualTo(withoutHashes));
    }

    [Test]
    public async Task Keeps_replaced_values_from_piling_up_on_disk([Values] bool restarted)
    {
        const int length = 64;
        const int receiptsSize = 64 * 1024;
        using TempPath directory = TempPath.GetTempDirectory();
        // Stands for upper levels with room for all new values: RocksDB alone does not merge them into the old ones.
        DbConfig dbConfig = new() { ReceiptsBlocksDbAdditionalRocksDbOptions = "disable_auto_compactions=true;compression=kNoCompression;write_buffer_size=65536;target_file_size_base=65536;" };
        RocksDbConfigFactory configFactory = new(dbConfig, new PruningConfig(), new TestHardwareInfo(), LimboLogs.Instance, validateConfig: false);
        using HyperClockCacheWrapper cache = new();
        using IColumnsDb<ReceiptsColumns> receiptsDb = new RocksDbFactory(configFactory, dbConfig, cache, new RealFileSystem(), LimboLogs.Instance, directory.Path)
            .CreateColumnsDb<ReceiptsColumns>(new DbSettings(DbNames.Receipts, DbNames.Receipts));
        using Chain chain = new(length, receiptsDb);
        byte[] receipts = new byte[receiptsSize];
        new Random(1).NextBytes(receipts);
        receipts[0] = ReceiptArrayStorageDecoder.CompactEncoding;
        for (ulong number = 1; number <= length; number++) chain.Store(number, receipts);
        IDb blocks = receiptsDb.GetColumnDb(ReceiptsColumns.Blocks);
        blocks.Compact();

        long before = SstBytes();
        long peak = before;
        int blocksSeen = 0;
        using CancellationTokenSource stop = new();
        chain.ProcessingQueue.IsEmpty.Returns(_ =>
        {
            peak = Math.Max(peak, SstBytes());
            if (restarted && ++blocksSeen == length / 2) stop.Cancel();
            return true;
        });

        await chain.RunMigration(compactionBatchSize: 8 * receiptsSize, cancellationToken: stop.Token);
        if (restarted)
        {
            Assert.That(chain.ReadPosition(), Is.InRange(1UL, (ulong)length - 1));
            await chain.RunMigration(compactionBatchSize: 8 * receiptsSize);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peak, Is.LessThan(before * 3 / 2));
            Assert.That(SstBytes(), Is.LessThan(before * 5 / 4));
            Assert.That(blocks.GetAllValues().All(static value => value[0] == ReceiptArrayStorageDecoder.CompactEncodingWithTxHashes));
        }

        long SstBytes() => new System.IO.DirectoryInfo(directory.Path).EnumerateFiles("*.sst", System.IO.SearchOption.AllDirectories).Sum(static file => file.Exists ? file.Length : 0);
    }

    [Test]
    public async Task Stops_without_waiting_for_a_running_compaction()
    {
        using Chain chain = new(3);
        for (ulong number = 1; number <= 3; number++)
        {
            chain.Store(number, CompactDecoder.Encode(chain.ReceiptsWithoutTxHashes(number), RlpBehaviors.Storage));
        }

        IColumnsDb<ReceiptsColumns> columns = chain.ReceiptsDb;
        SpanCountingDb blocks = new(columns.GetColumnDb(ReceiptsColumns.Blocks)) { BlocksCompactions = true };
        IColumnsDb<ReceiptsColumns> observed = WithBlocksColumn(columns, blocks);
        using CancellationTokenSource stop = new();

        Task migration = chain.RunMigration(receiptsDb: observed, compactionBatchSize: 1, cancellationToken: stop.Token);
        await blocks.CompactionStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        stop.Cancel();
        await migration.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(chain.ReadPosition(), Is.EqualTo(2UL));
    }

    [TestCase(new ulong[] { 6 }, long.MaxValue, ExpectedResult = "[6, 7)")]
    [TestCase(new ulong[] { 3, 9 }, long.MaxValue, ExpectedResult = "[3, 10)")]
    [TestCase(new ulong[] { 3, 9 }, 1L, ExpectedResult = "[9, 10) [3, 4)")]
    public async Task<string> Compacts_only_the_range_of_the_blocks_it_rewrote(ulong[] withoutTxHashes, long compactionBatchSize)
    {
        using Chain chain = new(12);
        for (ulong number = 1; number <= 12; number++)
        {
            TxReceipt[] receipts = withoutTxHashes.Contains(number) ? chain.ReceiptsWithoutTxHashes(number) : chain.ReceiptsWithTxHashes(number);
            chain.Store(number, CompactDecoder.Encode(receipts, RlpBehaviors.Storage));
        }

        IColumnsDb<ReceiptsColumns> columns = chain.ReceiptsDb;
        SpanCountingDb blocks = new(columns.GetColumnDb(ReceiptsColumns.Blocks));

        await chain.RunMigration(receiptsDb: WithBlocksColumn(columns, blocks), compactionBatchSize: compactionBatchSize);

        return string.Join(' ', blocks.CompactedRanges);
    }

    private static IColumnsDb<ReceiptsColumns> WithBlocksColumn(IColumnsDb<ReceiptsColumns> columns, IDb blocks)
    {
        IColumnsDb<ReceiptsColumns> observed = Substitute.For<IColumnsDb<ReceiptsColumns>>();
        observed.GetColumnDb(ReceiptsColumns.Blocks).Returns(blocks);
        observed.GetColumnDb(ReceiptsColumns.Default).Returns(columns.GetColumnDb(ReceiptsColumns.Default));
        return observed;
    }

    private sealed class Chain : System.IDisposable
    {
        public readonly Block[] Blocks;
        public readonly IBlockProcessingQueue ProcessingQueue = Substitute.For<IBlockProcessingQueue>();
        public readonly IHistoryPruner HistoryPruner = Substitute.For<IHistoryPruner>();
        private readonly ISyncReport _syncReport = Substitute.For<ISyncReport>();
        private readonly IContainer _container;
        private readonly IDb _receipts;

        public Chain(int length, IColumnsDb<ReceiptsColumns>? receiptsDb = null)
        {
            _syncReport.SyncStatus.Returns(SyncStatus.WaitingForBlock);
            ProcessingQueue.IsEmpty.Returns(true);
            ContainerBuilder builder = new ContainerBuilder()
                .AddModule(new TestNethermindModule(new ReceiptConfig()))
                .AddSingleton(_syncReport)
                .AddSingleton(ProcessingQueue)
                .AddSingleton(HistoryPruner);
            if (receiptsDb is not null) builder.AddSingleton(receiptsDb);
            _container = builder.Build();
            _receipts = _container.Resolve<IColumnsDb<ReceiptsColumns>>().GetColumnDb(ReceiptsColumns.Blocks);

            IBlockTree blockTree = _container.Resolve<IBlockTree>();
            Blocks = new Block[length + 1];
            Blocks[0] = Core.Test.Builders.Build.A.Block.WithNumber(0).TestObject;
            AddToMainChain(blockTree, Blocks[0]);
            for (int number = 1; number <= length; number++)
            {
                Blocks[number] = Core.Test.Builders.Build.A.Block
                    .WithParent(Blocks[number - 1])
                    .WithTransactions(
                        Core.Test.Builders.Build.A.Transaction.WithNonce((ulong)number).SignedAndResolved().TestObject,
                        Core.Test.Builders.Build.A.Transaction.WithNonce((ulong)number + 100).SignedAndResolved().TestObject)
                    .TestObject;
                AddToMainChain(blockTree, Blocks[number]);
            }
        }

        public TxReceipt[] ReceiptsWithTxHashes(ulong number) =>
            Blocks[number].Transactions
                .Select(static tx => Core.Test.Builders.Build.A.Receipt.WithAllFieldsFilled.WithTransactionHash(tx.Hash).WithCalculatedBloom().TestObject)
                .ToArray();

        public TxReceipt[] ReceiptsWithoutTxHashes(ulong number) =>
            ReceiptsWithTxHashes(number).Select(static r => new TxReceipt(r) { TxHash = null }).ToArray();

        public void Store(ulong number, byte[] value) => _receipts.Set(Key(number), value);

        public byte[] Read(ulong number) => _receipts.Get(Key(number))!;

        public IBlockTree BlockTree => _container.Resolve<IBlockTree>();

        public IColumnsDb<ReceiptsColumns> ReceiptsDb => _container.Resolve<IColumnsDb<ReceiptsColumns>>();

        public void SavePosition(ulong next) =>
            _container.Resolve<IColumnsDb<ReceiptsColumns>>().GetColumnDb(ReceiptsColumns.Default).PutSpan(ReceiptTxHashesMigration.NextBlockKey.Bytes, next.ToBigEndianSpanWithoutLeadingZeros(out _));

        public ulong? ReadPosition() =>
            _container.Resolve<IColumnsDb<ReceiptsColumns>>().GetColumnDb(ReceiptsColumns.Default).Get(ReceiptTxHashesMigration.NextBlockKey.Bytes) is { } value
                ? value.AsSpan().ToULongFromBigEndianByteArrayWithoutLeadingZeros()
                : null;

        public void DeleteBody(ulong number) => _container.Resolve<IBlockStore>().Delete(number, Blocks[number].Hash!);

        public IEnumerable<IDatabaseMigration> RegisteredMigrations() => _container.Resolve<IEnumerable<IDatabaseMigration>>();

        /// <summary>
        /// Runs a new instance over the same databases, as a node restart does. Unless a clock is given, each clock read
        /// is one progress interval later than the previous one, so every block is a point at which progress is due.
        /// </summary>
        public async Task RunMigration(
            ReceiptConfig? config = null,
            ILogManager? logManager = null,
            ITimestamper? timestamper = null,
            IColumnsDb<ReceiptsColumns>? receiptsDb = null,
            long? compactionBatchSize = null,
            CancellationToken cancellationToken = default)
        {
            await using ILifetimeScope scope = _container.BeginLifetimeScope(builder =>
            {
                builder
                    .AddSingleton<IReceiptConfig>(config ?? new ReceiptConfig())
                    .AddSingleton<ILogManager>(logManager ?? LimboLogs.Instance)
                    .AddSingleton<ITimestamper>(timestamper ?? new SteppingTimestamper())
                    .AddSingleton<ReceiptTxHashesMigration>();
                if (receiptsDb is not null) builder.AddSingleton(receiptsDb);
            });
            ReceiptTxHashesMigration migration = scope.Resolve<ReceiptTxHashesMigration>();
            if (compactionBatchSize is { } size) migration.CompactionBatchSize = size;

            await migration.Run(cancellationToken);
            await migration.Completion;
        }

        private sealed class SteppingTimestamper : ITimestamper
        {
            private DateTime _now = DateTime.UnixEpoch;

            public DateTime UtcNow => _now += ReceiptTxHashesMigration.ProgressInterval;
        }

        private static void AddToMainChain(IBlockTree blockTree, Block block)
        {
            blockTree.SuggestBlock(block);
            blockTree.TryUpdateMainChain(block.Header, wereProcessed: true, forceUpdateHeadBlock: true, block);
        }

        private byte[] Key(ulong number)
        {
            byte[] key = new byte[40];
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(number, Blocks[number].Hash!, key);
            return key;
        }

        public void Dispose() => _container.Dispose();
    }

    private sealed class SpanCountingDb(IDb inner) : IDb
    {
        public int Borrows { get; private set; }
        public int CacheMissHints { get; private set; }
        public int Spans { get; private set; }
        public int ArrayReads { get; private set; }
        public int SpanWrites { get; private set; }
        public int ArrayWrites { get; private set; }
        public List<string> CompactedRanges { get; } = [];
        public bool BlocksCompactions { get; init; }
        public TaskCompletionSource CompactionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CompactRange(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive)
        {
            CompactedRanges.Add($"[{BinaryPrimitives.ReadUInt64BigEndian(firstKeyInclusive)}, {BinaryPrimitives.ReadUInt64BigEndian(lastKeyExclusive)})");
            CompactionStarted.TrySetResult();
            if (BlocksCompactions) _interrupted.Task.Wait();
        }

        public void InterruptCompactions() => _interrupted.TrySetResult();

        bool IReadOnlyKeyValueStore.TryGet<TArg>(scoped ReadOnlySpan<byte> key, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg)
        {
            Borrows++;
            if ((flags & ReadFlags.HintCacheMiss) != 0) CacheMissHints++;
            return inner.TryGet(key, flags, action, arg);
        }

        public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            Spans++;
            return inner.GetSpan(key, flags);
        }

        void IReadOnlyKeyValueStore.DangerousReleaseMemory(in ReadOnlySpan<byte> span) => inner.DangerousReleaseMemory(span);

        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            ArrayReads++;
            return inner.Get(key, flags);
        }

        void IWriteOnlyKeyValueStore.PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags)
        {
            SpanWrites++;
            inner.PutSpan(key, value, flags);
        }

        public void Set(scoped ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            ArrayWrites++;
            inner.Set(key, value, flags);
        }
        public string Name => inner.Name;
        public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => inner.GetAll(ordered);
        public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => inner.GetAllKeys(ordered);
        public IEnumerable<byte[]> GetAllValues(bool ordered = false) => inner.GetAllValues(ordered);
        public IWriteBatch StartWriteBatch() => inner.StartWriteBatch();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void Dispose() { }
    }
}
