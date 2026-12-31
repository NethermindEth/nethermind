// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Blocks;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Filters.Topics;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Test.Builders;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Db.LogIndex;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Find;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Find;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class LogFinderTests
{
    private IBlockTree _blockTree = null!;
    private BlockTree _rawBlockTree = null!;
    private IBlockStore _blockStore = null!;
    private IReceiptStorage _receiptStorage = null!;
    private LogFinder _logFinder = null!;
    private IReceiptsRecovery _receiptsRecovery = null!;
    private Block _headTestBlock = null!;
    private ISpecProvider? _specProvider;

    [SetUp]
    public void SetUp() => SetUp(true);

    private void SetUp(bool allowReceiptIterator, int chainLength = 5)
    {
        _specProvider = Substitute.For<ISpecProvider>();
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).IsEip155Enabled.Returns(true);
        PersistentReceiptStorage receiptStorage = TestPersistentReceiptStorage.Create();
        _receiptStorage = receiptStorage;
        BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree()
            .WithTransactions(_receiptStorage, LogsForBlockBuilder)
            .OfChainLength(out _headTestBlock, chainLength);
        _rawBlockTree = blockTreeBuilder.TestObject;
        _blockStore = blockTreeBuilder.BlockStore;
        _blockTree = _rawBlockTree;
        _receiptsRecovery = Substitute.For<IReceiptsRecovery>();
        _logFinder = CreateLogFinder();
        if (!allowReceiptIterator)
        {
            // Receipts below the migration pointer are read without the iterator.
            receiptStorage.ClearCache();
            receiptStorage.MigratedBlockNumber = ulong.MaxValue;
        }
    }

    private void SetupHeadWithNoTransaction()
    {
        Block blockWithNoTransaction = Build.A.Block
            .WithParent(_headTestBlock)
            .TestObject;
        Assert.That(_rawBlockTree.SuggestBlock(blockWithNoTransaction), Is.EqualTo(AddBlockResult.Added));
        _rawBlockTree.TryUpdateMainChain(blockWithNoTransaction.Header, true, preloadedBlocks: new[] { blockWithNoTransaction });
    }

    private IEnumerable<LogEntry> LogsForBlockBuilder(Block block, Transaction transaction)
    {
        if (block.Number == 1)
        {
            if (transaction.Value == 1)
            {
                yield return Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).TestObject;
            }
            else if (transaction.Value == 2)
            {
                yield return Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA, TestItem.KeccakB).TestObject;
            }
        }
        else if (block.Number == 4)
        {
            if (transaction.Value == 1)
            {
                yield return Build.A.LogEntry.WithAddress(TestItem.AddressB).WithTopics(TestItem.KeccakA, TestItem.KeccakB).TestObject;
            }
            else if (transaction.Value == 2)
            {
                yield return Build.A.LogEntry.WithAddress(TestItem.AddressC).WithTopics(TestItem.KeccakB, TestItem.KeccakA, TestItem.KeccakE).TestObject;
                yield return Build.A.LogEntry.WithAddress(TestItem.AddressD).WithTopics(TestItem.KeccakD, TestItem.KeccakA).TestObject;
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void filter_all_logs([Values(false, true)] bool allowReceiptIterator)
    {
        SetUp(allowReceiptIterator);
        LogFilter logFilter = AllBlockFilter().Build();
        FilterLog[] logs = _logFinder.FindLogs(logFilter).ToArray();
        Assert.That(logs.Length, Is.EqualTo(5));
        int[] indexes = logs.Select(static l => (int)l.LogIndex).ToArray();
        Assert.That(indexes, Is.EqualTo(new[] { 0, 1, 0, 1, 2 }));
        AssertSerializedAsFilterLogs(_logFinder.FindLogs(logFilter));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void filter_all_logs_reports_the_providers_millisecond_timestamp([Values] bool allowReceiptIterator)
    {
        SetUp(allowReceiptIterator);

        IEnumerable<FilterLog> logs = CreateLogFinder(blockTimestampMsProvider: MillisecondTimestampProvider()).FindLogs(AllBlockFilter().Build());

        Assert.That(logs.Select(static l => (l.BlockNumber, l.BlockTimestampMs)),
            Is.EqualTo(new (ulong, ulong?)[] { (1, 1_600), (1, 1_600), (4, 4_600), (4, 4_600), (4, 4_600) }));
        AssertSerializedAsFilterLogs(logs);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void filter_all_logs_iteratively([Values(false, true)] bool allowReceiptIterator)
    {
        SetUp(allowReceiptIterator);
        LogFilter logFilter = AllBlockFilter().Build();
        FilterLog[] logs = _logFinder.FindLogs(logFilter).ToArray();
        int[] indexes = logs.Select(static l => (int)l.LogIndex).ToArray();
        Assert.That(indexes, Is.EqualTo([0, 1, 0, 1, 2]));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Legacy_missing_bloom_and_log_entries_degrade_without_losing_valid_logs()
    {
        Block block = _rawBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
        LogEntry validLog = Build.A.LogEntry
            .WithAddress(TestItem.AddressA)
            .WithTopics(TestItem.KeccakA)
            .TestObject;
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled
            .WithBlockHash(block.Hash)
            .WithBlockNumber(block.Number)
            .WithIndex(0)
            .WithLogs(validLog)
            .TestObject;
        ReceiptStorageDecoder decoder = new();
        byte[] receiptRlp = decoder.Encode(
            receipt,
            RlpBehaviors.Storage | RlpBehaviors.Eip658Receipts);
        receiptRlp = HeaderRlpTestHelper.ReplaceFieldEncoding(
            receiptRlp,
            fieldIndex: 9,
            [Rlp.EmptyByteArrayByte]);
        receiptRlp = HeaderRlpTestHelper.ReplaceFieldEncoding(
            receiptRlp,
            fieldIndex: 10,
            RlpTestHelper.EncodeSequence(RlpTestHelper.OfEmptyList, Rlp.Encode(validLog)));
        int receiptsContentLength = receiptRlp.Length * 2 + 1;
        byte[] receiptsRlp = new byte[Rlp.LengthOfSequence(receiptsContentLength)];
        int receiptPosition = Rlp.StartSequence(receiptsRlp, 0, receiptsContentLength);
        receiptRlp.CopyTo(receiptsRlp.AsSpan(receiptPosition));
        receiptsRlp[receiptPosition + receiptRlp.Length] = Rlp.EmptyListByte;
        receiptRlp.CopyTo(receiptsRlp.AsSpan(receiptPosition + receiptRlp.Length + 1));
        LegacyReceiptFinder receiptFinder = new(receiptsRlp);
        LogFinder logFinder = new(
            _blockTree,
            receiptFinder,
            _receiptStorage,
            LimboLogs.Instance,
            _receiptsRecovery,
            MainnetSpecProvider.Instance,
            NullBlockTimestampMsProvider.Instance);

        FilterLog[] allLogs = logFinder.FindLogs(FilterBuilder.New().FromBlock(1).ToBlock(1).Build()).ToArray();
        FilterLog[] addressedLogs = logFinder.FindLogs(
            FilterBuilder.New().FromBlock(1).ToBlock(1).WithAddress(TestItem.AddressA).Build()).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allLogs, Has.Length.EqualTo(1));
            Assert.That(allLogs[0].LogIndex, Is.Zero);
            Assert.That(addressedLogs, Has.Length.EqualTo(1));
            Assert.That(addressedLogs[0].Address, Is.EqualTo(TestItem.AddressA));
        }
    }

    [Test]
    [NonParallelizable]
    public void Unenumerated_parallel_getLogs_does_not_leak_parallel_slot()
    {
        SetUp(allowReceiptIterator: true, chainLength: Environment.ProcessorCount + 2);

        bool before = LogFinder.IsParallelScanSlotHeld;

        _ = _logFinder.FindLogs(AllBlockFilter().Build());

        Assert.That(LogFinder.IsParallelScanSlotHeld, Is.EqualTo(before), "building an unenumerated parallel getLogs result must not acquire the process-wide parallel slot");
    }

    // Everything the receipt path lets escape must leave the parallel scan unwrapped: the RPC layer maps the bare
    // types onto error codes. A single-block range takes the sequential path and cannot cover this.
    // One method per case: the parallel path needs the process-wide parallel-scan slot, which any other scan in
    // the assembly can hold, and a [NonParallelizable] on a parameterized method does not isolate it (nunit/nunit#3371).
    [Test]
    [MaxTime(Timeout.MaxTestTime)]
    [NonParallelizable]
    public void throw_unwrapped_resource_not_found_on_the_parallel_path() => AssertUnwrappedExceptionOnTheParallelPath(typeof(ResourceNotFoundException));

    [Test]
    [MaxTime(Timeout.MaxTestTime)]
    [NonParallelizable]
    public void throw_unwrapped_concurrency_limit_reached_on_the_parallel_path() => AssertUnwrappedExceptionOnTheParallelPath(typeof(ConcurrencyLimitReachedException));

    private void AssertUnwrappedExceptionOnTheParallelPath(Type exceptionType)
    {
        int chainLength = Math.Max(64, Environment.ProcessorCount + 2);
        SetUp(allowReceiptIterator: true, chainLength: chainLength);

        ThrowingReceiptFinder throwing = new(exceptionType);
        LogFinder logFinder = new(_blockTree, throwing, _receiptStorage, LimboLogs.Instance,
            _receiptsRecovery, MainnetSpecProvider.Instance, NullBlockTimestampMsProvider.Instance, new ReceiptConfig { DeriveFromState = true });

        Assert.That(() => logFinder.FindLogs(AllBlockFilter().Build()).ToArray(),
            Throws.TypeOf(exceptionType));
        Assert.That(throwing.SawParallelScanSlotHeld, Is.True,
            "the scan must have taken the parallel path, or this test cannot cover the unwrap");
    }

    // One method per case, for the same reason as above.
    [Test]
    [MaxTime(Timeout.MaxTestTime)]
    [NonParallelizable]
    public void Parallel_scan_yields_logs_in_block_order() => AssertParallelScanYieldsLogsInBlockOrderAndStopsWhenAbandoned(int.MaxValue);

    [Test]
    [MaxTime(Timeout.MaxTestTime)]
    [NonParallelizable]
    public void Parallel_scan_stops_when_abandoned() => AssertParallelScanYieldsLogsInBlockOrderAndStopsWhenAbandoned(1);

    private void AssertParallelScanYieldsLogsInBlockOrderAndStopsWhenAbandoned(int logsTaken)
    {
        const int chainLength = 600;
        _receiptStorage = TestPersistentReceiptStorage.Create();
        _blockTree = Build.A.BlockTree()
            .WithTransactions(_receiptStorage, static (_, _) => [Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject])
            .OfChainLength(chainLength)
            .TestObject;
        LogFinder blockByBlock = CreateLogFinder();
        (ulong, Hash256)[] expected = Enumerable.Range(0, chainLength)
            .SelectMany(n => blockByBlock.FindLogs(FilterBuilder.New().FromBlock((ulong)n).ToBlock((ulong)n).Build()))
            .Select(static l => (l.BlockNumber, l.TransactionHash))
            .ToArray();
        CountingReceiptFinder counting = new(_receiptStorage);
        LogFinder logFinder = new(_blockTree, counting, _receiptStorage, LimboLogs.Instance, _receiptsRecovery, MainnetSpecProvider.Instance, NullBlockTimestampMsProvider.Instance);

        FilterLog[] logs = logFinder.FindLogs(AllBlockFilter().Build()).Take(logsTaken).ToArray();
        int callsAfterDispose = counting.Calls;
        Thread.Sleep(50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counting.SawParallelScanSlotHeld, Is.True, "the scan must have taken the parallel path");
            Assert.That(LogFinder.IsParallelScanSlotHeld, Is.False);
            Assert.That(logs.Select(static l => (l.BlockNumber, l.TransactionHash)), Is.EqualTo(expected.Take(logsTaken)));
            Assert.That(counting.Calls, Is.EqualTo(callsAfterDispose), "no worker may keep scanning once the result is disposed");
            if (logsTaken == 1) Assert.That(callsAfterDispose, Is.LessThan(expected.Length / 2));
        }
    }

    [Test]
    [MaxTime(Timeout.MaxTestTime)]
    [NonParallelizable]
    public void Parallel_scan_disposes_the_logs_it_never_yields([Values] bool workerFails)
    {
        const int failingItem = 300;
        LogFinder logFinder = CreateLogFinder();
        ConcurrentQueue<TrackedLog> scanned = new();
        List<TrackedLog> yielded = [];

        IEnumerable<TrackedLog> Scan(int item)
        {
            if (workerFails && item == failingItem) throw new InvalidOperationException();
            TrackedLog log = new();
            scanned.Enqueue(log);
            return [log];
        }

        try
        {
            foreach (TrackedLog log in logFinder.ScanInOrderedChunks(Enumerable.Range(0, 2 * failingItem), Scan))
            {
                yielded.Add(log);
                if (!workerFails) break;
            }
        }
        catch (InvalidOperationException) when (workerFails) { }

        Assert.That(scanned.Where(static l => !l.Disposed), Is.EquivalentTo(yielded));
    }

    [Test]
    [NonParallelizable]
    public void Cancelled_scan_disposes_the_partly_filled_block()
    {
        using CancellationTokenSource cancellation = new();
        DisposeTrackingLogFinder finder = new(_blockTree, _receiptStorage, _receiptsRecovery);
        DisposeTrackingLogFinder.BlockLogs.Reset(cancellation);

        Assert.That(() => finder.Scan(AllBlockFilter().Build(), [4], cancellation.Token).ToArray(), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(DisposeTrackingLogFinder.BlockLogs.Disposed, Is.EqualTo(1));
    }

    [Test]
    public void Parallel_scan_starts_at_four_blocks_per_worker([Values(1, 3)] int workers, [Values(-1, 0)] int rangeOffset) =>
        Assert.That(LogFinder.ScansInParallel((ulong)(workers * 4 + rangeOffset), workers), Is.EqualTo(rangeOffset == 0));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void throw_exception_when_receipts_are_missing()
    {
        _receiptStorage = NullReceiptStorage.Instance;
        _logFinder = CreateLogFinder();

        LogFilter logFilter = AllBlockFilter().Build();

        Assert.That(() => _logFinder.FindLogs(logFilter), Throws.TypeOf<ResourceNotFoundException>());
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void when_receipts_are_missing_and_header_has_no_receipt_root_do_not_throw_exception_()
    {
        _receiptStorage = NullReceiptStorage.Instance;
        _logFinder = CreateLogFinder();

        SetupHeadWithNoTransaction();

        LogFilter logFilter = AllBlockFilter().Build();

        Assert.That(() => _logFinder.FindLogs(logFilter), Throws.Nothing);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Does_not_read_the_block_when_receipts_are_not_stored()
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        BlockHeader header = Build.A.BlockHeader.TestObject;

        FilterLog[] logs = CreateLogFinder(blockFinder, NullReceiptStorage.Instance).FindLogs(AllBlockFilter().Build(), header, header).ToArray();

        Assert.That(logs, Is.Empty);
        blockFinder.DidNotReceiveWithAnyArgs().FindBlock(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>());
    }

    private static (Block Block, Transaction Transaction, TxReceipt Receipt) BuildNonCanonicalTestBlock(Block parent, bool withReceiptsRoot = false)
    {
        LogEntry log = Build.A.LogEntry.WithAddress(TestItem.AddressE).WithTopics(TestItem.KeccakF).TestObject;
        Transaction transaction = Build.A.Transaction.SignedAndResolved().TestObject;
        BlockBuilder blockBuilder = Build.A.Block
            .WithParent(parent)
            .WithTransactions(transaction)
            .WithBloom(new Bloom([log]))
            .WithExtraData([1]);
        Block block = (withReceiptsRoot ? blockBuilder.WithReceiptsRoot(TestItem.KeccakA) : blockBuilder).TestObject;
        TxReceipt receipt = Build.A.Receipt
            .WithLogs(log)
            .WithTransactionHash(transaction.Hash)
            .WithBlockHash(block.Hash)
            .WithBlockNumber(block.Number)
            .TestObject;
        return (block, transaction, receipt);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void filter_by_block_hash_finds_logs_of_a_stored_block_that_is_not_canonical([Values] bool siblingOfCanonical, [Values] bool recoverTxHashes)
    {
        PersistentReceiptStorage? persistentStorage = null;
        if (recoverTxHashes)
        {
            // Records without tx hashes make the storage recover them from the body of the requested block.
            TestSpecProvider specProvider = new(Byzantium.Instance);
            _receiptsRecovery = new ReceiptsRecovery(new EthereumEcdsa(specProvider.ChainId), specProvider);
            TestMemColumnsDb<ReceiptsColumns> receiptsDb = new();
            receiptsDb.GetColumnDb(ReceiptsColumns.Blocks).Set(Keccak.Zero, []);
            _receiptStorage = persistentStorage = new PersistentReceiptStorage(
                receiptsDb,
                TestTieredBlockDataStore.DatabaseOnly(receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)), specProvider, _receiptsRecovery, _rawBlockTree, _blockStore, new ReceiptConfig { StoreTxHashes = false })
            { MigratedBlockNumber = 0 };
            _logFinder = CreateLogFinder();
        }

        Block parent = siblingOfCanonical ? _rawBlockTree.FindBlock(_headTestBlock.Number - 1, BlockTreeLookupOptions.None)! : _headTestBlock;
        (Block block, Transaction transaction, TxReceipt receipt) = BuildNonCanonicalTestBlock(parent);
        Assert.That(_rawBlockTree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
        _receiptStorage.Insert(block, receipt);
        persistentStorage?.ClearCache();
        BlockParameter blockHash = new(block.Hash!);
        LogFilter logFilter = new(0, blockHash, blockHash, AddressFilter.AnyAddress, new SequenceTopicsFilter());

        FilterLog[] logs = _logFinder.FindLogs(logFilter).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_rawBlockTree.IsMainChain(block.Header), Is.False);
            Assert.That(logs.Select(static l => (l.BlockHash, l.Address, l.TransactionHash, l.TransactionIndex, l.LogIndex)),
                Is.EqualTo(new[] { (block.Hash, TestItem.AddressE, transaction.Hash, 0L, 0L) }));
        }
        AssertSerializedAsFilterLogs(_logFinder.FindLogs(logFilter));
    }

    [Test]
    public void noncanonical_block_with_missing_receipts_reports_processing_state([Values] bool aheadOfHead, [Values] bool wasProcessed)
    {
        Block parent = aheadOfHead ? _headTestBlock : _rawBlockTree.FindBlock(_headTestBlock.Number - 1, BlockTreeLookupOptions.None)!;
        (Block orphan, Transaction _, TxReceipt receipt) = BuildNonCanonicalTestBlock(parent, withReceiptsRoot: true);

        Assert.That(_rawBlockTree.SuggestBlock(orphan), Is.EqualTo(AddBlockResult.Added));
        if (wasProcessed) _rawBlockTree.MarkChainAsProcessed([orphan]);

        // Match the history pruner's order: reclaim the receipts, then the block body.
        // Header and chain-level metadata remain available for hash-pinned RPC lookups.
        _receiptStorage.Insert(orphan, [receipt], ensureCanonical: false);
        _receiptStorage.RemoveReceipts(orphan);
        _rawBlockTree.DeleteOldBlock(orphan.Number, orphan.Hash!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_rawBlockTree.WasProcessed(orphan.Number, orphan.Hash!), Is.EqualTo(wasProcessed));
            Assert.That(_rawBlockTree.IsMainChain(orphan.Header), Is.False);
            Assert.That(_rawBlockTree.FindHeader(orphan.Hash, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(_receiptStorage.HasBlock(orphan.Number, orphan.Hash!), Is.False);
        }

        BlockParameter blockHash = new(orphan.Hash!);
        LogFilter filter = new(0, blockHash, blockHash, AddressFilter.AnyAddress, new SequenceTopicsFilter());

        Type expectedException = wasProcessed ? typeof(ResourceNotFoundException) : typeof(BlockNotProcessedException);
        Assert.That(() => _logFinder.FindLogs(filter).ToArray(), Throws.TypeOf(expectedException));
    }

    [Test]
    public void indexed_block_hash_filter_reads_the_requested_orphan_instead_of_the_canonical_height()
    {
        Block parent = _rawBlockTree.FindBlock(_headTestBlock.Number - 1, BlockTreeLookupOptions.None)!;
        (Block orphan, Transaction transaction, TxReceipt receipt) = BuildNonCanonicalTestBlock(parent);
        Assert.That(_rawBlockTree.SuggestBlock(orphan), Is.EqualTo(AddBlockResult.Added));
        _receiptStorage.Insert(orphan, receipt);

        ILogIndexStorage index = CreateLogIndexStorage(0, (int)orphan.Number);
        // The index can only name canonical heights; even a hit here must not redirect the hash query.
        index.GetEnumerator(TestItem.AddressE, Arg.Any<int>(), Arg.Any<int>())
            .Returns(_ => new[] { (int)orphan.Number }.AsEnumerable().GetEnumerator());

        BlockParameter hash = new(orphan.Hash!);
        LogFilter filter = new(0, hash, hash, new AddressFilter(TestItem.AddressE), new SequenceTopicsFilter());
        FilterLog[] logs = CreateIndexedLogFinder(index).FindLogs(filter).ToArray();

        Assert.That(logs.Select(static log => (log.BlockHash, log.TransactionHash)),
            Is.EqualTo(new[] { (orphan.Hash, transaction.Hash) }));
        index.DidNotReceiveWithAnyArgs().GetEnumerator(Arg.Any<Address>(), Arg.Any<int>(), Arg.Any<int>());
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void single_block_filter_reads_receipts_only_when_enumerated()
    {
        CountingReceiptFinder counting = new(_receiptStorage);
        LogFinder logFinder = new(_blockTree, counting, _receiptStorage, LimboLogs.Instance, _receiptsRecovery, MainnetSpecProvider.Instance, NullBlockTimestampMsProvider.Instance);
        IEnumerable<FilterLog> logs = logFinder.FindLogs(FilterBuilder.New().FromBlock(4).ToBlock(4).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counting.Calls, Is.Zero);
            Assert.That(logs.Count(), Is.EqualTo(3));
        }
        Assert.That(counting.Calls, Is.EqualTo(1));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void filter_all_logs_should_throw_when_to_block_is_not_found()
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        _logFinder = CreateLogFinder(blockFinder);
        LogFilter logFilter = AllBlockFilter().Build();
        Func<IEnumerable<FilterLog>> action = new(() => _logFinder.FindLogs(logFilter));
        Assert.That(action, Throws.TypeOf<ResourceNotFoundException>());
        blockFinder.Received().FindHeader(logFilter.ToBlock, false);
        blockFinder.DidNotReceive().FindHeader(logFilter.FromBlock);
    }

    public static IEnumerable FilterByAddressTestsData
    {
        get
        {
            yield return new TestCaseData(new[] { TestItem.AddressA }, 2).SetName("filter_by_address_A");
            yield return new TestCaseData(new[] { TestItem.AddressB }, 1).SetName("filter_by_address_B");
            yield return new TestCaseData(new[] { TestItem.AddressC }, 1).SetName("filter_by_address_C");
            yield return new TestCaseData(new[] { TestItem.AddressD }, 1).SetName("filter_by_address_D");
            yield return new TestCaseData(new[] { TestItem.AddressA, TestItem.AddressC, TestItem.AddressD }, 4).SetName("filter_by_addresses_A_C_D");
        }
    }

    [TestCaseSource(nameof(FilterByAddressTestsData))]
    public void filter_by_address(Address[] addresses, int expectedCount)
    {
        FilterBuilder filterBuilder = AllBlockFilter();
        filterBuilder = addresses.Length == 1 ? filterBuilder.WithAddress(addresses[0]) : filterBuilder.WithAddresses(addresses);
        LogFilter logFilter = filterBuilder.Build();

        FilterLog[] logs = _logFinder.FindLogs(logFilter).ToArray();

        Assert.That(logs.Length, Is.EqualTo(expectedCount));
    }

    public static IEnumerable FilterByTopicsTestsData
    {
        get
        {
            yield return new TestCaseData(new[] { TestTopicExpressions.Specific(TestItem.KeccakA) }, new ulong[] { 1ul, 1ul, 4ul }).SetName("filter_by_topic_A");
            yield return new TestCaseData(new[] { TestTopicExpressions.Any, TestTopicExpressions.Specific(TestItem.KeccakB) }, new ulong[] { 1ul, 4ul }).SetName("filter_by_any_then_topic_B");
            yield return new TestCaseData(new[] { TestTopicExpressions.Any, TestTopicExpressions.Specific(TestItem.KeccakA), TestTopicExpressions.Any }, new ulong[] { 4ul }).SetName("filter_by_any_A_any");
            yield return new TestCaseData(new[] { TestTopicExpressions.Specific(TestItem.KeccakB), TestTopicExpressions.Any, TestTopicExpressions.Specific(TestItem.KeccakE) }, new ulong[] { 4ul }).SetName("filter_by_B_any_E");
            yield return new TestCaseData(new[] { TestTopicExpressions.Or(TestItem.KeccakA, TestItem.KeccakB) }, new ulong[] { 1ul, 1ul, 4ul, 4ul }).SetName("filter_by_topic_A_or_B");
            yield return new TestCaseData(new[] { TestTopicExpressions.Or(TestItem.KeccakA, TestItem.KeccakB), TestTopicExpressions.Specific(TestItem.KeccakB) }, new ulong[] { 1ul, 4ul }).SetName("filter_by_A_or_B_then_B");
        }
    }

    [TestCaseSource(nameof(FilterByTopicsTestsData))]
    public void filter_by_topics_and_return_logs_in_order(TopicExpression[] topics, ulong[] expectedBlockNumbers)
    {
        LogFilter logFilter = AllBlockFilter().WithTopicExpressions(topics).Build();

        FilterLog[] logs = _logFinder.FindLogs(logFilter).ToArray();

        ulong[] blockNumbers = logs.Select(static (log) => log.BlockNumber).ToArray();
        Assert.That(expectedBlockNumbers, Is.EqualTo(blockNumbers));
    }

    public static IEnumerable FilterByBlocksTestsData
    {
        get
        {
            yield return new TestCaseData(FilterBuilder.New().FromLatestBlock().ToLatestBlock().Build(), 3).SetName("filter_by_latest_to_latest");
            yield return new TestCaseData(FilterBuilder.New().FromEarliestBlock().ToLatestBlock().Build(), 5).SetName("filter_by_earliest_to_latest");
            yield return new TestCaseData(FilterBuilder.New().FromEarliestBlock().ToPendingBlock().Build(), 5).SetName("filter_by_earliest_to_pending");
            yield return new TestCaseData(FilterBuilder.New().FromEarliestBlock().ToEarliestBlock().Build(), 0).SetName("filter_by_earliest_to_earliest");
            yield return new TestCaseData(FilterBuilder.New().FromBlock(1).ToBlock(1).Build(), 2).SetName("filter_by_block_one");
        }
    }

    [TestCaseSource(nameof(FilterByBlocksTestsData))]
    public void filter_by_blocks(LogFilter filter, int expectedCount)
    {
        FilterLog[] logs = _logFinder.FindLogs(filter).ToArray();
        Assert.That(logs.Length, Is.EqualTo(expectedCount));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void filter_by_blocks_with_limit()
    {
        _logFinder = CreateLogFinder();
        LogFilter filter = FilterBuilder.New().FromLatestBlock().ToLatestBlock().Build();
        FilterLog[] logs = _logFinder.FindLogs(filter).ToArray();

        Assert.That(logs.Length, Is.EqualTo(3));
    }

    public static IEnumerable ComplexFilterTestsData
    {
        get
        {
            yield return new TestCaseData(FilterBuilder.New().FromLatestBlock().ToLatestBlock()
                .WithTopicExpressions(TestTopicExpressions.Or(TestItem.KeccakD, TestItem.KeccakB), TestTopicExpressions.Specific(TestItem.KeccakA))
                .WithAddresses(TestItem.AddressC, TestItem.AddressD).Build(), 2).SetName("complex_filter_C_D");

            yield return new TestCaseData(FilterBuilder.New().FromLatestBlock().ToLatestBlock()
                .WithTopicExpressions(TestTopicExpressions.Or(TestItem.KeccakD, TestItem.KeccakB), TestTopicExpressions.Specific(TestItem.KeccakA))
                .WithAddresses(TestItem.AddressC).Build(), 1).SetName("complex_filter_C");
        }
    }

    [TestCaseSource(nameof(ComplexFilterTestsData))]
    public void complex_filter(LogFilter filter, int expectedCount)
    {
        FilterLog[] logs = _logFinder.FindLogs(filter).ToArray();
        Assert.That(logs.Length, Is.EqualTo(expectedCount));
    }

    [Test]
    [NonParallelizable]
    public void FindLogs_WhenEnumerated_ObservesCancellation([Values] bool cancelBeforeEnumeration)
    {
        using CancellationTokenSource cancellationTokenSource = new();
        CancellationToken cancellationToken = cancellationTokenSource.Token;
        _logFinder = CreateLogFinder();
        LogFilter logFilter = AllBlockFilter().Build();
        IEnumerable<FilterLog> logs = _logFinder.FindLogs(logFilter, cancellationToken);

        if (cancelBeforeEnumeration) cancellationTokenSource.Cancel();

        FilterLog[] result = [];
        Action action = () => result = logs.ToArray();

        if (cancelBeforeEnumeration)
        {
            Assert.That(action, Throws
                .Exception.InstanceOf<OperationCanceledException>());
        }
        else
        {
            Assert.DoesNotThrow(action);
            Assert.That(result, Has.Length.EqualTo(5), "uncancelled enumeration must return every fixture log");
        }
    }

    private static IEnumerable<TestCaseData> LogIndexRangeCases()
    {
        yield return Case("Empty index", 1UL, 2UL, null, null, null, null);
        yield return Case("No intersection, left", 1UL, 2UL, 4, 6, null, null);
        yield return Case("No intersection, adjacent left", 1UL, 3UL, 4, 6, null, null);
        yield return Case("1 block intersection, left", 1UL, 4UL, 4, 6, 4, 4);
        yield return Case("Partial intersection, left", 1UL, 5UL, 4, 6, 4, 5);
        yield return Case("Full containment, border right", 1UL, 6UL, 4, 6, 4, 6);
        yield return Case("Full containment", 1UL, 9UL, 4, 6, 4, 6);
        yield return Case("Full containment, border left", 4UL, 9UL, 4, 6, 4, 6);
        yield return Case("Partial intersection, right", 5UL, 9UL, 4, 6, 5, 6);
        yield return Case("1 block intersection, right", 6UL, 9UL, 4, 6, 6, 6);
        yield return Case("No intersection, adjacent right", 7UL, 9UL, 4, 6, null, null);
        yield return Case("No intersection, right", 8UL, 9UL, 4, 6, null, null);

        static TestCaseData Case(string name, ulong from, ulong to, int? indexFrom, int? indexTo, int? exFrom, int? exTo) =>
            new TestCaseData(from, to, indexFrom, indexTo, exFrom, exTo).SetName($"{{m}}({name})");
    }

    [TestCaseSource(nameof(LogIndexRangeCases))]
    public void query_intersected_range_from_log_index(ulong from, ulong to, int? indexFrom, int? indexTo, int? exFrom, int? exTo)
    {
        SetUp(true, chainLength: 10);

        ILogIndexStorage logIndexStorage = CreateLogIndexStorage(indexFrom, indexTo);

        Address address = TestItem.AddressA;
        BlockHeader fromHeader = Build.A.BlockHeader.WithNumber(from).TestObject;
        BlockHeader toHeader = Build.A.BlockHeader.WithNumber(to).TestObject;
        LogFilter filter = FilterBuilder.New()
            .FromBlock(from).ToBlock(to)
            .WithAddress(address)
            .Build();

        IndexedLogFinder logFinder = CreateIndexedLogFinder(logIndexStorage);
        _ = logFinder.FindLogs(filter, fromHeader, toHeader).ToArray();

        if (exTo is not null && exFrom is not null)
            logIndexStorage.Received(1).GetEnumerator(address, exFrom.Value, exTo.Value);
        else
            logIndexStorage.DidNotReceiveWithAnyArgs().GetEnumerator(Arg.Any<Address>(), Arg.Any<int>(), Arg.Any<int>());
    }

    [Test]
    public void Indexed_logs_serialize_as_their_filter_logs_across_indexed_and_scanned_blocks()
    {
        ILogIndexStorage logIndexStorage = CreateLogIndexStorage(1, 3);
        logIndexStorage.GetEnumerator(TestItem.AddressA, 1, 3).Returns(_ => new[] { 1 }.AsEnumerable().GetEnumerator());
        LogFilter filter = FilterBuilder.New().FromBlock(0UL).ToBlock(4).WithAddresses(TestItem.AddressA, TestItem.AddressB).Build();

        IEnumerable<FilterLog> logs = CreateIndexedLogFinder(logIndexStorage, MillisecondTimestampProvider())
            .FindLogs(filter, _blockTree.FindHeader(0)!, _blockTree.FindHeader(4)!);

        Assert.That(logs.Select(static log => (log.BlockNumber, log.BlockTimestampMs)),
            Is.EqualTo(new (ulong, ulong?)[] { (1, 1_600), (1, 1_600), (4, 4_600) }));
        AssertSerializedAsFilterLogs(logs);
        logIndexStorage.Received().GetEnumerator(TestItem.AddressA, 1, 3);
    }

    [Test]
    public void Indexed_range_ending_in_unprocessed_block_throws_before_enumeration([Values] bool indexCoversEnd)
    {
        Block parent = _rawBlockTree.FindBlock(_headTestBlock.Number - 1, BlockTreeLookupOptions.None)!;
        Block unprocessed = Build.A.Block.WithParent(parent).WithReceiptsRoot(TestItem.KeccakA).WithExtraData([1]).TestObject;
        Assert.That(_rawBlockTree.SuggestBlock(unprocessed), Is.EqualTo(AddBlockResult.Added));
        ILogIndexStorage logIndexStorage = CreateLogIndexStorage(1, (int)unprocessed.Number - (indexCoversEnd ? 0 : 1));
        LogFilter filter = FilterBuilder.New().FromBlock(1).ToBlock(unprocessed.Number).WithAddress(TestItem.AddressA).Build();

        Assert.That(() => CreateIndexedLogFinder(logIndexStorage).FindLogs(filter, _blockTree.FindHeader(1)!, unprocessed.Header),
            Throws.TypeOf<BlockNotProcessedException>());
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void filter_throws_descriptive_exception_when_receipts_exist_in_compact_encoding_but_block_missing()
    {
        PersistentReceiptStorage receiptStorage = CreateCompactEncodedReceiptStorage();
        Block block = _rawBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;

        receiptStorage.Insert(block, [
            Build.A.Receipt.WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject).TestObject,
            Build.A.Receipt.TestObject
        ]);
        receiptStorage.ClearCache();

        Assert.That(() => CreateLogFinder(_rawBlockTree, receiptStorage).FindLogs(FilterBuilder.New().FromBlock(1).ToBlock(1).Build()).ToArray(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains(@"missing block data"));
    }

    [Test]
    public void FindLogs_WhenEncodedLogsAreFiltered_ReturnsOwnedDataAndOriginalIndexes([Values] bool compact, [Values] bool filterByTopic, [Values(0, 31, 64)] int zeroPrefix)
    {
        Block block = _rawBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
        byte[] data = new byte[64];
        data.AsSpan(zeroPrefix).Fill(0x42);
        LogEntry rejected = new(filterByTopic ? TestItem.AddressA : TestItem.AddressB, new byte[1024], [TestItem.KeccakB]);
        LogEntry accepted = new(TestItem.AddressA, data, [TestItem.KeccakA]);
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled
            .WithBlockHash(block.Hash)
            .WithBlockNumber(block.Number)
            .WithIndex(0)
            .WithTransactionHash(block.Transactions[0].Hash)
            .WithLogs(rejected, accepted)
            .TestObject;
        byte[] encoded = new ReceiptArrayStorageDecoder(compact).Encode([receipt], RlpBehaviors.Storage | RlpBehaviors.Eip658Receipts);
        IReceiptRefDecoder decoder = compact ? CompactReceiptStorageDecoder.Instance : new ReceiptStorageDecoder();
        ReceiptsRecovery recovery = new(Substitute.For<IEthereumEcdsa>(), _specProvider);
        LegacyReceiptFinder receiptFinder = new(encoded, decoder,
            () => recovery.CreateLogRecoveryContext(new ReceiptRecoveryBlock(block)));
        LogFinder finder = new(_blockTree, receiptFinder, _receiptStorage, LimboLogs.Instance, recovery, _specProvider!, NullBlockTimestampMsProvider.Instance);
        FilterBuilder builder = FilterBuilder.New().FromBlock(1).ToBlock(1).WithAddress(TestItem.AddressA);
        if (filterByTopic) builder = builder.WithTopicExpressions(TestTopicExpressions.Specific(TestItem.KeccakA));

        AssertSerializedAsFilterLogs(finder.FindLogs(builder.Build()));
        FilterLog[] logs = finder.FindLogs(builder.Build()).ToArray();
        Array.Clear(encoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logs, Has.Length.EqualTo(1));
            foreach (FilterLog log in logs)
            {
                Assert.That(log.LogIndex, Is.EqualTo(1), "rejected logs must still count towards the block log index");
                Assert.That(log.Data, Is.EqualTo(data), "response data must survive release of the encoded receipt buffer");
                Assert.That(log.Topics, Is.EqualTo(accepted.Topics));
                Assert.That(log.Address, Is.EqualTo(accepted.Address));
                Assert.That(log.BlockHash, Is.EqualTo(block.Hash));
                Assert.That(log.BlockNumber, Is.EqualTo(block.Number));
                Assert.That(log.TransactionHash, Is.EqualTo(block.Transactions[0].Hash));
                Assert.That(log.TransactionIndex, Is.Zero);
            }
        }
    }

    [Test]
    public void FindLogs_WhenCompactReceiptTxHashIsNotRecovered_Throws()
    {
        Block block = _rawBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled
            .WithBlockHash(block.Hash)
            .WithBlockNumber(block.Number)
            .WithIndex(0)
            .WithTransactionHash(block.Transactions[0].Hash)
            .WithLogs(new LogEntry(TestItem.AddressA, [], [TestItem.KeccakA]))
            .TestObject;
        byte[] encoded = new ReceiptArrayStorageDecoder(true).Encode([receipt], RlpBehaviors.Storage | RlpBehaviors.Eip658Receipts);
        LogFinder finder = new(_blockTree, new LegacyReceiptFinder(encoded, CompactReceiptStorageDecoder.Instance), _receiptStorage,
            LimboLogs.Instance, _receiptsRecovery, _specProvider!, NullBlockTimestampMsProvider.Instance);
        LogFilter filter = FilterBuilder.New().FromBlock(1).ToBlock(1).WithAddress(TestItem.AddressA).Build();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => finder.FindLogs(filter).ToArray(), Throws.ArgumentException);
            Assert.That(() => FoundLogs.Serialize(finder.FindLogs(filter)).ToArray(), Throws.ArgumentException);
        }
    }

    private static readonly Hash256 TopicOne = new("0x0000000000000000000000000000000000000000000000000000000000000001");

    private const int MaxBytesPerSerializedLogs = 96;

    [Test]
    public void FindLogs_WhenEncodedLogsHaveManyTopics_SerializesThemAsFilterLogs([Values] bool compact, [Values] bool indexed, [Values] bool streamsTopics)
    {
        LogEntry[] logEntries =
        [
            new(TestItem.AddressA, [1], [TestItem.KeccakA, TopicOne, Keccak.Zero, TestItem.KeccakB]),
            new(TestItem.AddressA, [], []),
            new(TestItem.AddressA, [], [Keccak.Zero, new Hash256("0x00ff00000000000000000000000000000000000000000000000000000000ff00")]),
        ];
        Block block = _rawBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
        byte[] encoded = EncodeReceipt(block, compact, logEntries);
        TopicCountingDecoder decoder = TopicCountingDecoder.Create(compact, streamsTopics);
        LogFinder finder = CreateEncodedLogFinder(block, encoded, decoder, indexed, out ILogIndexStorage? index);
        LogFilter filter = FilterBuilder.New().FromBlock(1).ToBlock(1).WithAddress(TestItem.AddressA).Build();

        foreach (SerializedLogs logs in FoundLogs.Serialize(finder.FindLogs(filter)))
        {
            logs.Dispose();
        }

        Assert.That(decoder.DecodeTopicsCalls, Is.EqualTo(streamsTopics ? 0 : logEntries.Length));
        AssertSerializedAsFilterLogs(finder.FindLogs(filter));
        Assert.That(finder.FindLogs(filter).Select(static log => log.Topics), Is.EqualTo(logEntries.Select(static log => log.Topics)));
        index?.Received().GetEnumerator(TestItem.AddressA, 1, 1);
    }

    [Test]
    public void FindLogs_WhenEncodedTopicIsMalformed_ThrowsOnEveryPath([Values] bool compact, [Values] bool indexed, [Values] bool streamsTopics, [Range(0, 1)] int malformedIndex)
    {
        Hash256[] topics = compact
            ? malformedIndex == 0 ? [TopicOne, TestItem.KeccakA] : [TestItem.KeccakA, TopicOne]
            : malformedIndex == 0 ? [TestItem.KeccakB, TestItem.KeccakA] : [TestItem.KeccakA, TestItem.KeccakB];
        Block block = _rawBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
        byte[] encoded = EncodeReceipt(block, compact, new LogEntry(TestItem.AddressA, [], topics));
        // The log's address follows the receipt's sender, which is also TestItem.AddressA.
        int address = encoded.AsSpan().LastIndexOf(TestItem.AddressA.Bytes);
        if (compact)
        {
            // TopicOne is stored as the single byte 0x01; an RLP null of the same length replaces it.
            int topic = address + Address.Size + 1 + malformedIndex * Rlp.LengthOfKeccakRlp;
            Assert.That(encoded[topic], Is.EqualTo(0x01));
            encoded[topic] = Rlp.EmptyByteArrayByte;
        }
        else
        {
            // A list prefix of the same length replaces the hash prefix of TestItem.KeccakB.
            int topic = encoded.AsSpan(address).IndexOf(TestItem.KeccakB.Bytes) + address - 1;
            Assert.That(encoded[topic], Is.EqualTo(0xa0));
            encoded[topic] = 0xe0;
        }

        LogFinder finder = CreateEncodedLogFinder(block, encoded, TopicCountingDecoder.Create(compact, streamsTopics), indexed, out _);
        LogFilter filter = FilterBuilder.New().FromBlock(1).ToBlock(1).WithAddress(TestItem.AddressA).Build();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => finder.FindLogs(filter).ToArray(), Throws.InstanceOf<RlpReaderException>());
            Assert.That(() => FoundLogs.Serialize(finder.FindLogs(filter)).ToArray(), Throws.InstanceOf<RlpReaderException>());
        }
    }

    [Test]
    public void FindLogs_AfterAMalformedLogFailed_SerializesTheNextLogsUnchanged([Values] bool compact, [Values] bool streamsTopics)
    {
        Block block = _rawBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
        byte[] malformed = EncodeReceipt(block, compact, new LogEntry(TestItem.AddressA, [], [TestItem.KeccakA, TestItem.KeccakB]));
        int topic = malformed.AsSpan().LastIndexOf(TestItem.KeccakB.Bytes) - 1;
        malformed[topic] = 0xe0;
        LogFinder malformedFinder = CreateEncodedLogFinder(block, malformed, TopicCountingDecoder.Create(compact, streamsTopics), false, out _);
        byte[] valid = EncodeReceipt(block, compact,
            new LogEntry(TestItem.AddressA, [1, 2, 3], [TestItem.KeccakA, TopicOne]),
            new LogEntry(TestItem.AddressA, new byte[300], [TestItem.KeccakB]));
        LogFinder validFinder = CreateEncodedLogFinder(block, valid, TopicCountingDecoder.Create(compact, streamsTopics), false, out _);
        LogFilter filter = FilterBuilder.New().FromBlock(1).ToBlock(1).WithAddress(TestItem.AddressA).Build();

        Assert.That(() => FoundLogs.Serialize(malformedFinder.FindLogs(filter)).ToArray(), Throws.InstanceOf<RlpReaderException>());
        AssertSerializedAsFilterLogs(validFinder.FindLogs(filter));
    }

    [Test]
    public void FindLogs_AfterAMalformedLogFailed_DetachesTheThreadWriter([Values] bool compact, [Values] bool streamsTopics)
    {
        Block block = _rawBlockTree.FindBlock(1, BlockTreeLookupOptions.None)!;
        byte[] malformed = EncodeReceipt(block, compact, new LogEntry(TestItem.AddressA, [1, 2, 3], [TestItem.KeccakA, TestItem.KeccakB]));
        int topic = malformed.AsSpan().LastIndexOf(TestItem.KeccakB.Bytes) - 1;
        malformed[topic] = 0xe0;
        LogFinder finder = CreateEncodedLogFinder(block, malformed, TopicCountingDecoder.Create(compact, streamsTopics), false, out _);
        LogFilter filter = FilterBuilder.New().FromBlock(1).ToBlock(1).WithAddress(TestItem.AddressA).Build();

        Assert.That(() => FoundLogs.Serialize(finder.FindLogs(filter)).ToArray(), Throws.InstanceOf<RlpReaderException>());

        Utf8JsonWriter? writer = (Utf8JsonWriter?)typeof(SerializedLogs).GetField("_threadWriter", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
        Assert.That(writer, Is.Not.Null);
        Assert.That(writer!.BytesPending, Is.Zero, "the failed instance's partly written log is still held by the thread writer");
    }

    [Test]
    public void Serialize_KeepsEachLogInItsOwnInstance()
    {
        FilterLog[] logs = Enumerable.Range(0, 4)
            .Select(static i => new FilterLog(i, 1, 2, TestItem.KeccakA, i, TestItem.KeccakB, TestItem.AddressA, new byte[i * 40], [TestItem.KeccakC]))
            .ToArray();
        EthereumJsonSerializer serializer = new();

        SerializedLogs[] serialized = FoundLogs.Serialize(logs).ToArray();
        try
        {
            Assert.That(serialized.Select(static s => Encoding.UTF8.GetString(s[0])), Is.EqualTo(logs.Select(log => serializer.Serialize(log))));
        }
        finally
        {
            foreach (SerializedLogs s in serialized) s.Dispose();
        }
    }

    [Test]
    public void Serialize_DoesNotAllocateAJsonWriterPerInstance()
    {
        const int Count = 64;
        const int Rounds = 5;
        FilterLog[] logs = Enumerable.Range(0, Count)
            .Select(static i => new FilterLog(i, 1, 2, TestItem.KeccakA, i, TestItem.KeccakB, TestItem.AddressA, [], []))
            .ToArray();
        SerializeAll(logs);

        // The fewest bytes of several rounds: a one-off refill, such as of a pool trimmed by a GC of a parallel test,
        // lands in one round only, while a writer per instance lands in every round.
        long allocatedPerInstance = long.MaxValue;
        for (int round = 0; round < Rounds; round++)
        {
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            SerializeAll(logs);
            allocatedPerInstance = Math.Min(allocatedPerInstance, (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / Count);
        }

        Assert.That(allocatedPerInstance, Is.LessThan(MaxBytesPerSerializedLogs));

        static void SerializeAll(FilterLog[] logs)
        {
            foreach (SerializedLogs s in FoundLogs.Serialize(logs)) s.Dispose();
        }
    }

    private static byte[] EncodeReceipt(Block block, bool compact, params LogEntry[] logEntries)
    {
        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled
            .WithBlockHash(block.Hash)
            .WithBlockNumber(block.Number)
            .WithIndex(0)
            .WithTransactionHash(block.Transactions[0].Hash)
            .WithLogs(logEntries)
            .TestObject;
        return new ReceiptArrayStorageDecoder(compact).Encode([receipt], RlpBehaviors.Storage | RlpBehaviors.Eip658Receipts);
    }

    private LogFinder CreateEncodedLogFinder(Block block, byte[] encoded, IReceiptRefDecoder decoder, bool indexed, out ILogIndexStorage? index)
    {
        ReceiptsRecovery recovery = new(Substitute.For<IEthereumEcdsa>(), _specProvider);
        LegacyReceiptFinder receiptFinder = new(encoded, decoder, () => recovery.CreateLogRecoveryContext(new ReceiptRecoveryBlock(block)));
        if (!indexed)
        {
            index = null;
            return new LogFinder(_blockTree, receiptFinder, _receiptStorage, LimboLogs.Instance, recovery, _specProvider!, NullBlockTimestampMsProvider.Instance);
        }

        index = CreateLogIndexStorage(1, 1);
        index.GetEnumerator(TestItem.AddressA, 1, 1).Returns(_ => new[] { 1 }.AsEnumerable().GetEnumerator());
        return new IndexedLogFinder(_blockTree, receiptFinder, _receiptStorage, LimboLogs.Instance, recovery, _specProvider!, index, NullBlockTimestampMsProvider.Instance, minBlocksToUseIndex: 1);
    }

    private const ulong BoundaryOldestStored = 50;
    private const int BoundaryFrom = 10;
    private const int BoundaryTo = 200;

    private static IndexedLogFinder CreateBoundaryFinder(out IBlockFinder blockFinder, out ILogIndexStorage index, IPrunedLogsRetention? retention = null, int? indexFrom = 0, ulong lowestStored = BoundaryOldestStored, IHistoryPruner? historyPruner = null)
    {
        blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.GetLowestBlock().Returns(lowestStored);
        index = Substitute.For<ILogIndexStorage>();
        index.Enabled.Returns(true);
        index.MinBlockNumber.Returns(indexFrom);
        index.MaxBlockNumber.Returns(indexFrom is null ? (int?)null : BoundaryTo);
        return new IndexedLogFinder(
            blockFinder, Substitute.For<IReceiptFinder>(), Substitute.For<IReceiptStorage>(), LimboLogs.Instance,
            Substitute.For<IReceiptsRecovery>(), MainnetSpecProvider.Instance, index, NullBlockTimestampMsProvider.Instance, prunedLogsRetention: retention, historyPruner: historyPruner);
    }

    private static LogFilter BoundaryFilter(ulong from = BoundaryFrom) =>
        FilterBuilder.New().FromBlock(from).ToBlock(BoundaryTo).WithAddress(TestItem.AddressA).Build();

    private static LogFilter BoundaryFilter(BlockHeader from, BlockHeader to, bool hashFrom, bool hashTo) =>
        new(0, hashFrom ? new(from.Hash!) : new(from.Number), hashTo ? new(to.Hash!) : new(to.Number),
            new AddressFilter(TestItem.AddressA), new SequenceTopicsFilter());

    private static BlockHeader BoundaryHeader(ulong number) => Build.A.BlockHeader.WithNumber(number).TestObject;

    [Test]
    public void Should_ServeBetweenTheReclaimCursorAndThePublishedBoundary_FromTheIndex()
    {
        IHistoryPruner pruner = Substitute.For<IHistoryPruner>();
        pruner.OldestUnreclaimedBlockNumber.Returns(1UL);
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out ILogIndexStorage index, historyPruner: pruner);

        FilterLog[] logs = finder.FindLogs(BoundaryFilter(), BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray();

        Assert.That(logs, Is.Empty);
        index.Received().GetEnumerator(TestItem.AddressA, BoundaryFrom, BoundaryTo);
    }

    [TestCase(10UL)]
    [TestCase(0UL)]
    public void Should_ReportAnInvertedRangeAsInvalid_NotAsPrunedData(ulong toBlock)
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out _);
        LogFilter inverted = FilterBuilder.New().FromBlock(30UL).ToBlock(toBlock).WithAddress(TestItem.AddressA).Build();

        Assert.Throws<ArgumentException>(() =>
            finder.FindLogs(inverted, BoundaryHeader(30), BoundaryHeader(toBlock)).ToArray());
    }

    [Test]
    public void Should_FailClosed_BelowTheReclaimCursor([Values] bool hashFrom, [Values] bool hashTo)
    {
        IHistoryPruner pruner = Substitute.For<IHistoryPruner>();
        pruner.OldestUnreclaimedBlockNumber.Returns(BoundaryOldestStored);
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out _, historyPruner: pruner);
        BlockHeader from = BoundaryHeader(BoundaryFrom);
        BlockHeader to = BoundaryHeader(BoundaryTo);

        Assert.Throws<ResourceNotFoundException>(() =>
            finder.FindLogs(BoundaryFilter(from, to, hashFrom, hashTo), from, to).ToArray());
    }

    [Test]
    public void Should_UseTheIndex_ForRangesExceedingMaxBlockDepth([Values] bool hashFrom, [Values] bool hashTo)
    {
        IndexedLogFinder indexedFinder = CreateBoundaryFinder(out IBlockFinder blockFinder, out ILogIndexStorage index, lowestStored: 1UL);
        RangeLimitedLogFinder finder = new(indexedFinder, blockFinder, new ReceiptConfig { MaxBlockDepth = 2 }, index);
        BlockHeader from = BoundaryHeader(BoundaryFrom);
        BlockHeader to = BoundaryHeader(BoundaryTo);

        FilterLog[] logs = finder.FindLogs(BoundaryFilter(from, to, hashFrom, hashTo), from, to).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logs, Is.Empty);
            index.Received().GetEnumerator(TestItem.AddressA, BoundaryFrom, BoundaryTo);
            blockFinder.DidNotReceiveWithAnyArgs().FindCanonicalHeadersIfBloomMatches(default(ulong), default!, default, default);
            blockFinder.DidNotReceiveWithAnyArgs().FindCanonicalHeadersIfBloomMatches(default(ReadOnlyMemory<ulong>), default!, default, default);
        }
    }

    [Test]
    public void LogFinder_batches_canonical_headers_and_prefetches_receipts([Values] bool indexed)
    {
        LogFilter filter = FilterBuilder.New()
            .FromBlock(1UL)
            .ToBlock(4UL)
            .WithAddresses(TestItem.AddressA, TestItem.AddressB)
            .Build();

        RecordingReceiptFinder recordingReceiptFinder = new(_receiptStorage);
        LogFinder finder;
        if (indexed)
        {
            ILogIndexStorage index = CreateLogIndexStorage(1, 4);
            index.GetEnumerator(TestItem.AddressA, 1, 4).Returns(_ => new[] { 1, 2 }.Cast<int>().GetEnumerator());
            index.GetEnumerator(TestItem.AddressB, 1, 4).Returns(_ => new[] { 4, 99 }.Cast<int>().GetEnumerator());
            finder = new IndexedLogFinder(_blockTree, recordingReceiptFinder, _receiptStorage, LimboLogs.Instance,
                _receiptsRecovery, _specProvider!, index, NullBlockTimestampMsProvider.Instance, minBlocksToUseIndex: 1);
        }
        else
        {
            finder = new LogFinder(_blockTree, recordingReceiptFinder, _receiptStorage, LimboLogs.Instance,
                _receiptsRecovery, _specProvider!, NullBlockTimestampMsProvider.Instance);
        }

        FilterLog[] expected = CreateLogFinder().FindLogs(filter).ToArray();
        FilterLog[] actual = finder.FindLogs(filter).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                actual.Select(static log => (log.BlockNumber, log.BlockHash, log.TransactionHash, log.LogIndex, log.Address)),
                Is.EqualTo(expected.Select(static log => (log.BlockNumber, log.BlockHash, log.TransactionHash, log.LogIndex, log.Address))));
            Assert.That(actual, Is.Not.Empty);
            Assert.That(recordingReceiptFinder.PrefetchedBatches, Is.Not.Empty, "multi-block match batches must prefetch receipts");
            Assert.That(recordingReceiptFinder.PrefetchedBatches.SelectMany(static b => b.Blocks).Select(static b => b.Number), Is.EqualTo(new ulong[] { 1, 4 }));
            Assert.That(recordingReceiptFinder.PrefetchedBatches.All(static b => !b.PrefetchBodies), Is.True, "log scans must not force body prefetching");
        }

        AssertSerializedAsFilterLogs(finder.FindLogs(filter));
    }

    [Test]
    public void Should_AnswerAWholeGenesisQuery_WhenTheBoundaryIsTheAncientBarrier()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out ILogIndexStorage index, indexFrom: 1, lowestStored: 24_600_000);
        LogFilter genesisFilter = FilterBuilder.New().FromBlock(0UL).ToBlock(0UL).WithAddress(TestItem.AddressA).Build();

        FilterLog[] logs = finder.FindLogs(genesisFilter, BoundaryHeader(0), BoundaryHeader(0)).ToArray();

        Assert.That(logs, Is.Empty);
        index.DidNotReceive().GetEnumerator(Arg.Any<Address>(), Arg.Any<int>(), Arg.Any<int>());
    }

    [Test]
    public void Should_ServeBelowTheOldestStoredBlockFromTheIndex_WhenTheRetentionCoversTheFilter()
    {
        IPrunedLogsRetention retention = Substitute.For<IPrunedLogsRetention>();
        retention.RetainsLogsFor(Arg.Any<IReadOnlyCollection<AddressAsKey>>(), Arg.Any<ulong>(), Arg.Any<ulong>()).Returns(true);
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out ILogIndexStorage index, retention);

        FilterLog[] logs = finder.FindLogs(BoundaryFilter(), BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray();

        Assert.That(logs, Is.Empty);
        index.Received().GetEnumerator(TestItem.AddressA, BoundaryFrom, BoundaryTo);
    }

    [Test]
    public void Should_FailClosedBelowTheOldestStoredBlock_WhenTheRetentionDoesNotCoverTheFilter()
    {
        IPrunedLogsRetention retention = Substitute.For<IPrunedLogsRetention>();
        retention.RetainsLogsFor(Arg.Any<IReadOnlyCollection<AddressAsKey>>(), Arg.Any<ulong>(), Arg.Any<ulong>()).Returns(false);
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out _, retention);

        Assert.Throws<ResourceNotFoundException>(() =>
            finder.FindLogs(BoundaryFilter(), BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray());
    }

    [Test]
    public void Should_FailClosedBelowTheOldestStoredBlock_WhenNoRetentionIsConfigured()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out _);

        Assert.Throws<ResourceNotFoundException>(() =>
            finder.FindLogs(BoundaryFilter(), BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray());
    }

    [Test]
    public void Should_FailClosedBelowTheOldestStoredBlock_EvenWhenBothEndpointsCarryNoReceipts()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out _);
        BlockHeader emptyFrom = BoundaryHeader(BoundaryFrom);
        BlockHeader emptyTo = BoundaryHeader(BoundaryTo);

        Assert.That(emptyFrom.ReceiptsRoot, Is.EqualTo(Keccak.EmptyTreeHash),
            "the scenario needs endpoints the endpoint probe cannot see, so their receipt roots must be empty");

        Assert.Throws<ResourceNotFoundException>(() =>
            finder.FindLogs(BoundaryFilter(), emptyFrom, emptyTo).ToArray());
    }

    [Test]
    public void Should_FailClosedBelowTheOldestStoredBlock_EvenWhenTheIndexStartsExactlyAtTheBoundary()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out _, indexFrom: (int)BoundaryOldestStored);

        Assert.Throws<ResourceNotFoundException>(() =>
            finder.FindLogs(BoundaryFilter(), BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray());
    }

    [Test]
    public void Should_FailClosedBelowTheOldestStoredBlock_OnEveryPollOfAStoredFilter()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out _);
        LogFilter stored = BoundaryFilter();

        Assert.Throws<ResourceNotFoundException>(() =>
            finder.FindLogs(stored, BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray());
        Assert.That(stored.UseIndex, Is.True,
            "eth_getFilterLogs reuses the stored LogFilter instance, so a throw must not leave UseIndex cleared and route the retry around the guard");
        Assert.Throws<ResourceNotFoundException>(() =>
            finder.FindLogs(stored, BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray());
    }

    [Test]
    public void Should_ConsultTheIndex_OnALaterPollOfAStoredFilter_OnceTheIndexCoversTheRange()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out ILogIndexStorage index, indexFrom: null, lowestStored: 1UL);
        LogFilter stored = BoundaryFilter();

        _ = finder.FindLogs(stored, BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray();
        index.DidNotReceiveWithAnyArgs().GetEnumerator(Arg.Any<Address>(), Arg.Any<int>(), Arg.Any<int>());

        index.MinBlockNumber.Returns(0);
        index.MaxBlockNumber.Returns(BoundaryTo);

        _ = finder.FindLogs(stored, BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray();

        index.Received().GetEnumerator(TestItem.AddressA, BoundaryFrom, BoundaryTo);
    }

    [Test]
    public void Should_FallBackToThePlainScan_ForAnAddressLessFilter()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out ILogIndexStorage index);
        LogFilter addressLess = FilterBuilder.New().FromBlock((ulong)BoundaryFrom).ToBlock(BoundaryTo).Build();

        FilterLog[] logs = finder.FindLogs(addressLess, BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray();

        Assert.That(logs, Is.Empty);
        index.DidNotReceiveWithAnyArgs().GetEnumerator(Arg.Any<Address>(), Arg.Any<int>(), Arg.Any<int>());
    }

    [Test]
    public void Should_FailClosedBelowTheOldestStoredBlock_ForATopicOnlyFilter()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out _);
        LogFilter topicOnly = FilterBuilder.New()
            .FromBlock((ulong)BoundaryFrom).ToBlock(BoundaryTo)
            .WithAnyAddress()
            .WithTopicExpressions(TestTopicExpressions.Specific(TestItem.KeccakA))
            .Build();

        Assert.Throws<ResourceNotFoundException>(() =>
            finder.FindLogs(topicOnly, BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray(),
            "a sliced index holds fabricated empties below the boundary, so a topic-only filter there must refuse rather than answer silently short");
    }

    [Test]
    public void Should_FallBackToThePlainScan_WhenNothingIsIndexedYet()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out ILogIndexStorage index, indexFrom: null);

        FilterLog[] logs = finder.FindLogs(BoundaryFilter(), BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray();

        Assert.That(logs, Is.Empty);
        index.DidNotReceiveWithAnyArgs().GetEnumerator(Arg.Any<Address>(), Arg.Any<int>(), Arg.Any<int>());
    }

    [Test]
    public void Should_UseTheFullIndexRange_WhenTheQueryDoesNotReachBelowTheOldestStoredBlock()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out _, out ILogIndexStorage index, lowestStored: 1UL);

        FilterLog[] logs = finder.FindLogs(BoundaryFilter(), BoundaryHeader(BoundaryFrom), BoundaryHeader(BoundaryTo)).ToArray();

        Assert.That(logs, Is.Empty);
        index.Received().GetEnumerator(TestItem.AddressA, BoundaryFrom, BoundaryTo);
    }

    [Test]
    public void Should_AnswerAFromGenesisQueryUnchanged_OnANodeThatNeverPrunedHistory()
    {
        IndexedLogFinder finder = CreateBoundaryFinder(out IBlockFinder blockFinder, out ILogIndexStorage index, lowestStored: 1UL);
        BlockHeader genesis = BoundaryHeader(0);
        blockFinder.FindHeader(0UL).Returns(genesis);

        FilterLog[] logs = finder.FindLogs(BoundaryFilter(from: 0), genesis, BoundaryHeader(BoundaryTo)).ToArray();

        Assert.That(logs, Is.Empty);
        index.Received().GetEnumerator(TestItem.AddressA, 1, BoundaryTo);
    }

    private static FilterBuilder AllBlockFilter() => FilterBuilder.New().FromEarliestBlock().ToPendingBlock();

    private static void AssertSerializedAsFilterLogs(IEnumerable<FilterLog> logs)
    {
        EthereumJsonSerializer serializer = new();
        FilterLog[] filterLogs = logs.ToArray();
        string[] expected = filterLogs.Select(log => serializer.Serialize(log)).ToArray();
        List<string> serialized = [];
        int serializedBlocks = 0;
        foreach (SerializedLogs blockLogs in FoundLogs.Serialize(logs))
        {
            using (blockLogs)
            {
                serializedBlocks++;
                for (int i = 0; i < blockLogs.Count; i++)
                {
                    serialized.Add(Encoding.UTF8.GetString(blockLogs[i]));
                }
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logs, Is.TypeOf<FoundLogs>());
            Assert.That(serialized, Is.EqualTo(expected));
            Assert.That(serializedBlocks, Is.EqualTo(filterLogs.DistinctBy(static log => log.BlockHash).Count()), "logs are serialized a block at a time");
        }
    }

    // NSubstitute cannot stub a method with a ref-struct out parameter, so the throwing finder is hand-rolled.
    private sealed class ThrowingReceiptFinder(Type exceptionType) : IReceiptFinder
    {
        public bool SawParallelScanSlotHeld { get; private set; }

        public Hash256? FindBlockHash(Hash256 txHash) => null;
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => throw Create();
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => throw Create();

        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            // Recorded from inside a worker: proves the enumeration really went through the parallel path rather than
            // silently degrading to sequential (where the bare exception propagates without any unwrap).
            SawParallelScanSlotHeld |= LogFinder.IsParallelScanSlotHeld;
            throw Create();
        }

        private Exception Create() => (Exception)Activator.CreateInstance(exceptionType, "receipts path failure")!;
    }

    private sealed class TrackedLog : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class CountingReceiptFinder(IReceiptFinder inner) : IReceiptFinder
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public bool SawParallelScanSlotHeld { get; private set; }

        public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => inner.Get(block, recover, recoverSender);
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inner.Get(blockHash, recover);

        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            SawParallelScanSlotHeld |= LogFinder.IsParallelScanSlotHeld;
            Interlocked.Increment(ref _calls);
            return inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
        }
    }

    private sealed class RecordingReceiptFinder(IReceiptFinder inner) : IReceiptFinder
    {
        private readonly Lock _lock = new();
        public List<((ulong Number, ValueHash256 Hash)[] Blocks, bool PrefetchBodies)> PrefetchedBatches { get; } = [];

        public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => inner.Get(block, recover, recoverSender);
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inner.Get(blockHash, recover);
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator) =>
            inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);

        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks)
        {
            lock (_lock) PrefetchedBatches.Add((blocks.ToArray(), true));
            inner.Prefetch(blocks);
        }

        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, bool prefetchBodies)
        {
            lock (_lock) PrefetchedBatches.Add((blocks.ToArray(), prefetchBodies));
            inner.Prefetch(blocks, prefetchBodies);
        }
    }

    /// <summary>Counts the calls to <see cref="IReceiptRefDecoder.DecodeTopics"/>.</summary>
    /// <remarks>Implements only <see cref="IReceiptRefDecoder"/>, as a plugin decoder built before <see cref="IReceiptRefTopicDecoder"/> does.</remarks>
    private class TopicCountingDecoder(IReceiptRefTopicDecoder decoder) : IReceiptRefDecoder
    {
        private int _decodeTopicsCalls;

        protected IReceiptRefTopicDecoder Decoder { get; } = decoder;

        public int DecodeTopicsCalls => Volatile.Read(ref _decodeTopicsCalls);

        public static TopicCountingDecoder Create(bool compact, bool streamsTopics)
        {
            IReceiptRefTopicDecoder decoder = compact ? CompactReceiptStorageDecoder.Instance : new ReceiptStorageDecoder();
            return streamsTopics ? new TopicStreamingCountingDecoder(decoder) : new TopicCountingDecoder(decoder);
        }

        public void DecodeStructRef(scoped ref RlpReader decoderContext, RlpBehaviors rlpBehaviors, out TxReceiptStructRef item) =>
            Decoder.DecodeStructRef(ref decoderContext, rlpBehaviors, out item);

        public void DecodeLogEntryStructRef(scoped ref RlpReader decoderContext, RlpBehaviors none, out LogEntryStructRef current) =>
            Decoder.DecodeLogEntryStructRef(ref decoderContext, none, out current);

        public Hash256[] DecodeTopics(RlpReader reader, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
        {
            Interlocked.Increment(ref _decodeTopicsCalls);
            return Decoder.DecodeTopics(reader, rlpBehaviors);
        }

        public bool CanDecodeBloom => Decoder.CanDecodeBloom;
    }

    private sealed class TopicStreamingCountingDecoder(IReceiptRefTopicDecoder decoder) : TopicCountingDecoder(decoder), IReceiptRefTopicDecoder
    {
        public RlpReader StartDecodingTopics(scoped ref RlpReader reader) => Decoder.StartDecodingTopics(ref reader);

        public void DecodeTopic(ref RlpReader reader, int index, scoped Span<byte> topic) => Decoder.DecodeTopic(ref reader, index, topic);
    }

    private sealed class LegacyReceiptFinder(byte[] receiptsData, IReceiptRefDecoder? decoder = null,
        Func<IReceiptsRecovery.IRecoveryContext>? recoveryContextFactory = null) : IReceiptFinder
    {
        public Hash256? FindBlockHash(Hash256 txHash) => null;
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => [];
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => [];

        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            iterator = new ReceiptsIterator(
                receiptsData,
                null,
                0,
                recoveryContextFactory,
                decoder ?? new ReceiptStorageDecoder());
            return true;
        }
    }

    private sealed class DisposeTrackingLogFinder(IBlockFinder blockFinder, IReceiptStorage receiptStorage, IReceiptsRecovery receiptsRecovery)
        : LogFinder(blockFinder, receiptStorage, receiptStorage, LimboLogs.Instance, receiptsRecovery, MainnetSpecProvider.Instance, NullBlockTimestampMsProvider.Instance)
    {
        public IEnumerable<FilterLog> Scan(LogFilter filter, IEnumerable<ulong> blockNumbers, CancellationToken cancellationToken) =>
            FilterLogsInBlocksParallel<BlockLogs, FilterLog>(filter, blockNumbers, tryParallel: false, cancellationToken);

        /// <summary>Cancels the scan on the first accepted log, so the block is left partly filled.</summary>
        public struct BlockLogs : IBlockLogs<BlockLogs, FilterLog>
        {
            private static CancellationTokenSource? _cancellation;

            public static int Disposed { get; private set; }

            public static void Reset(CancellationTokenSource cancellation)
            {
                _cancellation = cancellation;
                Disposed = 0;
            }

            public readonly void Add(long logIndex, ulong blockNumber, ulong blockTimestamp, ulong? blockTimestampMs, Hash256 blockHash, in TxReceiptStructRef receipt,
                ReadOnlySpan<byte> transactionHashBytes, ref Hash256? transactionHash, in LogEntryStructRef log, in ReceiptsIterator iterator) =>
                _cancellation!.Cancel();

            public readonly IEnumerable<FilterLog> Complete() => [];

            public readonly void Dispose() => Disposed++;

            public static IEnumerable<FilterLog> From(IEnumerable<FilterLog> logs) => logs;

            public static IEnumerable<FilterLog> FromBlock(IEnumerable<FilterLog> blockLogs) => blockLogs;
        }
    }

    private LogFinder CreateLogFinder(IBlockFinder? blockFinder = null, IReceiptStorage? receiptStorage = null, IBlockTimestampMsProvider? blockTimestampMsProvider = null) =>
        new(blockFinder ?? _blockTree, receiptStorage ?? _receiptStorage, receiptStorage ?? _receiptStorage, LimboLogs.Instance, _receiptsRecovery, MainnetSpecProvider.Instance,
            blockTimestampMsProvider ?? NullBlockTimestampMsProvider.Instance);

    private IndexedLogFinder CreateIndexedLogFinder(ILogIndexStorage logIndexStorage, IBlockTimestampMsProvider? blockTimestampMsProvider = null) =>
        new(_blockTree, _receiptStorage, _receiptStorage, LimboLogs.Instance, _receiptsRecovery, MainnetSpecProvider.Instance, logIndexStorage,
            blockTimestampMsProvider ?? NullBlockTimestampMsProvider.Instance, minBlocksToUseIndex: 1);

    private static IBlockTimestampMsProvider MillisecondTimestampProvider()
    {
        IBlockTimestampMsProvider provider = Substitute.For<IBlockTimestampMsProvider>();
        provider.GetTimestampMs(Arg.Any<BlockHeader>()).Returns(static call => call.Arg<BlockHeader>().Number * 1_000 + 600);
        return provider;
    }

    private static ILogIndexStorage CreateLogIndexStorage(int? indexFrom, int? indexTo)
    {
        ILogIndexStorage logIndexStorage = Substitute.For<ILogIndexStorage>();
        logIndexStorage.Enabled.Returns(true);
        logIndexStorage.MinBlockNumber.Returns(indexFrom);
        logIndexStorage.MaxBlockNumber.Returns(indexTo);
        logIndexStorage.GetEnumerator(Arg.Any<Address>(), Arg.Any<int>(), Arg.Any<int>())
            .Returns(_ => Array.Empty<int>().Cast<int>().GetEnumerator());
        return logIndexStorage;
    }

    private PersistentReceiptStorage CreateCompactEncodedReceiptStorage()
    {
        TestMemColumnsDb<ReceiptsColumns> receiptsDb = new();
        receiptsDb.GetColumnDb(ReceiptsColumns.Blocks).Set(Keccak.Zero, []);

        return new PersistentReceiptStorage(
            receiptsDb,
            TestTieredBlockDataStore.DatabaseOnly(receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)), _specProvider!, _receiptsRecovery, _rawBlockTree, TestTieredBlockDataStore.BlockStoreOver(new MemDb()),
            new ReceiptConfig(), new ReceiptArrayStorageDecoder(true)
        )
        { MigratedBlockNumber = 0 };
    }
}
