// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Facade.Filters;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Test.Builders;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Facade.Eth;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Filters;

[Parallelizable(ParallelScope.None)]
public class FilterManagerTests
{
    private FilterStore _filterStore = null!;
    private TestMainProcessingContext _mainProcessingContext = null!;
    private ITxPool _txPool = null!;
    private IReceiptMonitor _receiptMonitor = null!;
    private IBlockTree _blockTree = null!;
    private ILogManager _logManager = null!;
    private FilterManager _filterManager = null!;
    private int _processedBlockCount;

    private uint _currentFilterId;

    [SetUp]
    public void Setup()
    {
        _currentFilterId = 0;
        _filterStore = new FilterStore(new TimerFactory());
        _mainProcessingContext = new TestMainProcessingContext();
        _txPool = Substitute.For<ITxPool>();
        _receiptMonitor = Substitute.For<IReceiptMonitor>();
        _blockTree = Substitute.For<IBlockTree>();
        _logManager = LimboLogs.Instance;
    }

    [TearDown]
    public void TearDown()
    {
        _filterStore.Dispose();
        _receiptMonitor.Dispose();
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task removing_filter_removes_data()
    {
        // Only this test expects filters to expire. A fixture-wide short lifetime also drops the data of any
        // other test whose filter goes unused for that long, which on a loaded runner is a matter of scheduling.
        _filterStore.Dispose();
        _filterStore = new FilterStore(new TimerFactory(), timeout: 400, cleanupInterval: 100);

        LogsShouldNotBeEmpty(static _ => { }, static _ => { });
        Assert.That(Drain(_filterManager.GetLogs(0)), Is.Not.Empty);
        await Task.Delay(600);
        Assert.That(Drain(_filterManager.GetLogs(0)), Is.Empty);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_default_filter_parameters()
        => LogsShouldNotBeEmpty(static _ => { }, static _ => { });

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void many_logs_should_not_be_empty_for_default_filters_parameters()
        => LogsShouldNotBeEmpty([static _ => { }, static _ => { }, static _ => { }],
            [static _ => { }, static _ => { }, static _ => { }]);

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_from_block_earliest_type()
        => LogsShouldNotBeEmpty(static filter => filter.FromEarliestBlock(), static _ => { });

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_from_block_pending_type()
        => LogsShouldNotBeEmpty(static filter => filter.FromPendingBlock(), static _ => { });

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_from_block_latest_type()
        => LogsShouldNotBeEmpty(static filter => filter.FromLatestBlock(), static _ => { });

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_to_block_earliest_type()
        => LogsShouldNotBeEmpty(static filter => filter.ToEarliestBlock(), static _ => { });

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_to_block_pending_type()
        => LogsShouldNotBeEmpty(static filter => filter.ToPendingBlock(), static _ => { });

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_to_block_latest_type()
        => LogsShouldNotBeEmpty(static filter => filter.ToLatestBlock(), static _ => { });

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_from_block_number_in_range()
        => LogsShouldNotBeEmpty(static filter => filter.FromBlock(1L),
            static receipt => receipt.WithBlockNumber(2L));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void many_logs_should_not_be_empty_for_from_blocks_numbers_in_range()
        => LogsShouldNotBeEmpty(
            [
                static filter => filter.FromBlock(1L),
                static filter => filter.FromBlock(2L),
                static filter => filter.FromBlock(3L)
            ],
            [
                static receipt => receipt.WithBlockNumber(1L),
                static receipt => receipt.WithBlockNumber(5L),
                static receipt => receipt.WithBlockNumber(10L)
            ]);

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_from_block_number_not_in_range()
        => LogsShouldBeEmpty(static filter => filter.FromBlock(1L),
            static receipt => receipt.WithBlockNumber(0L));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_to_block_number_in_range()
        => LogsShouldNotBeEmpty(static filter => filter.ToBlock(2L),
            static receipt => receipt.WithBlockNumber(1L));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void many_logs_should_not_be_empty_for_to_blocks_numbers_in_range()
        => LogsShouldNotBeEmpty(
            [
                static filter => filter.ToBlock(1L),
                static filter => filter.ToBlock(5L),
                static filter => filter.ToBlock(10L)
            ],
            [
                static receipt => receipt.WithBlockNumber(1L),
                static receipt => receipt.WithBlockNumber(2L),
                static receipt => receipt.WithBlockNumber(3L)
            ]);

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_to_block_number_not_in_range()
        => LogsShouldBeEmpty(static filter => filter.ToBlock(1L),
            static receipt => receipt.WithBlockNumber(2L));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_from_block_number_in_range_and_to_block_number_in_range()
        => LogsShouldNotBeEmpty(static filter => filter.FromBlock(2L).ToBlock(6L),
            static receipt => receipt.WithBlockNumber(4L));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_from_block_number_in_range_and_to_block_number_not_in_range()
        => LogsShouldBeEmpty(static filter => filter.FromBlock(2L).ToBlock(3L),
            static receipt => receipt.WithBlockNumber(4L));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_from_block_number_not_in_range_and_to_block_number_in_range()
        => LogsShouldBeEmpty(static filter => filter.FromBlock(5L).ToBlock(7L),
            static receipt => receipt.WithBlockNumber(4L));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_from_block_number_not_in_range_and_to_block_number_not_in_range()
        => LogsShouldBeEmpty(static filter => filter.FromBlock(2L).ToBlock(3L),
            static receipt => receipt.WithBlockNumber(4L));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_only_match_block_of_block_hash_filter([Values] bool isSameBlock)
        => AssertFilterLogs(
            [static filter => filter.AtBlockHash(TestItem.KeccakA)],
            [receipt => receipt.WithBlockHash(isSameBlock ? TestItem.KeccakA : TestItem.KeccakB)],
            logs => Assert.That(logs, isSameBlock ? Is.Not.Empty : Is.Empty));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_existing_address()
        => LogsShouldNotBeEmpty(static filter => filter.WithAddress(TestItem.AddressA),
            static receipt => receipt.WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_non_existing_address()
        => LogsShouldBeEmpty(static filter => filter.WithAddress(TestItem.AddressA),
            static receipt => receipt
                .WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressB).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_existing_addresses()
        => LogsShouldNotBeEmpty(static filter => filter.WithAddresses(TestItem.AddressA, TestItem.AddressB),
            static receipt => receipt
                .WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressB).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_non_existing_addresses()
        => LogsShouldBeEmpty(static filter => filter.WithAddresses(TestItem.AddressA, TestItem.AddressB),
            static receipt => receipt
                .WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressC).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_existing_specific_topic()
        => LogsShouldNotBeEmpty(static filter => filter
                .WithTopicExpressions(TestTopicExpressions.Specific(TestItem.KeccakA)),
            static receipt => receipt
                .WithLogs(Build.A.LogEntry.WithTopics(TestItem.KeccakA, TestItem.KeccakB).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_non_existing_specific_topic()
        => LogsShouldBeEmpty(static filter => filter
                .WithTopicExpressions(TestTopicExpressions.Specific(TestItem.KeccakA)),
            static receipt => receipt
                .WithLogs(Build.A.LogEntry.WithTopics(TestItem.KeccakB, TestItem.KeccakC).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_existing_any_topic()
        => LogsShouldNotBeEmpty(static filter => filter
                .WithTopicExpressions(TestTopicExpressions.Any),
            static receipt => receipt
                .WithLogs(Build.A.LogEntry.WithTopics(TestItem.KeccakA, TestItem.KeccakB).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_existing_or_topic()
        => LogsShouldNotBeEmpty(static filter => filter
                .WithTopicExpressions(TestTopicExpressions.Or(TestTopicExpressions.Specific(TestItem.KeccakB), TestTopicExpressions.Specific(TestItem.KeccakD))),
            static receipt => receipt
                .WithLogs(Build.A.LogEntry.WithTopics(TestItem.KeccakB, TestItem.KeccakC).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_non_existing_or_topic()
        => LogsShouldBeEmpty(static filter => filter
                .WithTopicExpressions(TestTopicExpressions.Or(TestTopicExpressions.Specific(TestItem.KeccakA), TestTopicExpressions.Specific(TestItem.KeccakD))),
            static receipt => receipt
                .WithLogs(Build.A.LogEntry.WithTopics(TestItem.KeccakB, TestItem.KeccakC).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_existing_block_and_address_and_topics()
        => LogsShouldNotBeEmpty(static filter => filter
                .FromBlock(1L)
                .ToBlock(10L)
                .WithAddress(TestItem.AddressA)
                .WithTopicExpressions(TestTopicExpressions.Or(TestTopicExpressions.Specific(TestItem.KeccakB), TestTopicExpressions.Specific(TestItem.KeccakD))),
            static receipt => receipt
                .WithBlockNumber(6L)
                .WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressA)
                    .WithTopics(TestItem.KeccakB, TestItem.KeccakC).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_not_be_empty_for_existing_block_and_addresses_and_topics()
        => LogsShouldNotBeEmpty(static filter => filter
                .FromBlock(1L)
                .ToBlock(10L)
                .WithAddresses(TestItem.AddressA, TestItem.AddressB)
                .WithTopicExpressions(TestTopicExpressions.Or(TestTopicExpressions.Specific(TestItem.KeccakB), TestTopicExpressions.Specific(TestItem.KeccakD))),
            static receipt => receipt
                .WithBlockNumber(6L)
                .WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressA)
                    .WithTopics(TestItem.KeccakB, TestItem.KeccakC).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void logs_should_be_empty_for_existing_block_and_addresses_and_non_existing_topic()
        => LogsShouldBeEmpty(static filter => filter
                .FromBlock(1L)
                .ToBlock(10L)
                .WithAddresses(TestItem.AddressA, TestItem.AddressB)
                .WithTopicExpressions(TestTopicExpressions.Or(TestTopicExpressions.Specific(TestItem.KeccakC), TestTopicExpressions.Specific(TestItem.KeccakD))),
            static receipt => receipt
                .WithBlockNumber(6L)
                .WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressA)
                    .WithTopics(TestItem.KeccakB, TestItem.KeccakC).TestObject));

    [Test, MaxTime(Timeout.MaxTestTime)]
    [TestCase(1, 1)]
    [TestCase(5, 3)]
    [NonParallelizable]
    public void logs_should_have_correct_log_indexes(int filtersCount, int logsPerTx)
    {
        const int txCount = 10;

        AssertFilterLogs(
            filterBuilder: (builder, _) => builder
                .FromBlock(1L)
                .ToBlock(10L)
                .WithAddresses(TestItem.AddressA, TestItem.AddressB)
                .WithTopicExpressions(TestTopicExpressions.Or(
                    TestTopicExpressions.Specific(TestItem.KeccakB),
                    TestTopicExpressions.Specific(TestItem.KeccakD)
                )),
            filterCount: filtersCount,
            receiptBuilder: (builder, _) => builder
                .WithBlockNumber(6L)
                .WithLogs(Enumerable.Range(0, logsPerTx).Select(_ =>
                    Build.A.LogEntry
                        .WithAddress(TestItem.AddressA)
                        .WithTopics(TestItem.KeccakB, TestItem.KeccakC).TestObject
                ).ToArray()),
            receiptCount: txCount,
            logsAssertion: logs => Assert.That(logs.Select(l => l.LogIndex), Is.EqualTo(Enumerable.Range(0, txCount * logsPerTx)))
        );
    }


    [Test, CancelAfter(Timeout.MaxTestTime)]
    public async Task concurrent_block_processing_and_poll_does_not_lose_data(CancellationToken cancellationToken)
    {
        BlockFilter blockFilter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(blockFilter);
        CreateFilterManager();

        RaiseBlockProcessed();
        _filterManager.PollBlockHashes(blockFilter.Id).Dispose();

        const int producerCount = 4;
        const int blocksPerProducer = 125;
        Block[] blocks = [.. Enumerable.Range(1, producerCount * blocksPerProducer).Select(static n => Build.A.Block.WithNumber(n).TestObject)];
        const int blockCount = producerCount * blocksPerProducer;
        int totalPolled = 0;

        Task[] producers = new Task[producerCount];
        for (int p = 0; p < producerCount; p++)
        {
            int producer = p;
            producers[p] = Task.Run(() =>
            {
                for (int i = 0; i < blocksPerProducer; i++)
                    RaiseCanonicalReceipts(blocks[producer * blocksPerProducer + i], []);
            }, cancellationToken);
        }

        Task production = Task.WhenAll(producers);
        Task consumer = Task.Run(async () =>
        {
            while (!production.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using ArrayPoolList<Hash256> polled = _filterManager.PollBlockHashes(blockFilter.Id);
                totalPolled += polled.Count;
                if (polled.Count == 0) await Task.Delay(1, cancellationToken);
            }
            await production;
            totalPolled += Drain(_filterManager.PollBlockHashes(blockFilter.Id)).Length;
        }, cancellationToken);

        List<Task> allTasks = [with(producerCount + 1)];
        for (int p = 0; p < producerCount; p++)
            allTasks.Add(producers[p]);
        allTasks.Add(consumer);
        await Task.WhenAll(allTasks);

        Assert.That(totalPolled, Is.EqualTo(blockCount));
    }

    [Test]
    [MaxTime(Timeout.MaxTestTime)]
    public void reorg_removed_logs_are_polled_as_removed([Values] bool explicitNumericRange)
    {
        Action<FilterBuilder> filterShape = explicitNumericRange
            ? f => f.FromBlock(1L).ToBlock(10L)
            : f => f.FromBlock(1L);
        LogFilter filter = BuildFilter(filterShape);
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager();

        TxReceipt receipt = BuildReceipt(static r => r.WithBlockNumber(2L));
        Block block = RaiseBlockProcessed(receipt);

        _receiptMonitor.ReceiptsInserted += Raise.EventWith(_receiptMonitor, new ReceiptsEventArgs(block.Header, [receipt], wasRemoved: true));

        using ArrayPoolList<FilterLog> logs = _filterManager.PollLogs(filter.Id);
        Assert.That(logs.Select(static l => (l.Removed, l.LogIndex, l.BlockNumber)),
            Is.EqualTo(new[] { (false, 0L, 2UL), (true, 0L, 2UL) }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Reorg_reports_removed_logs_without_a_receipt_store([Values] bool replaceAtSameHeight)
    {
        LogFilter filter = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager(storeReceipts: false);
        TxReceipt receipt = BuildReceipt(static r => r.WithBlockNumber(2L));
        Block block = RaiseBlockProcessedOnly(receipt);
        _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(block));

        if (replaceAtSameHeight)
        {
            Block replacement = Build.A.Block.WithNumber(block.Number).WithExtraData([1]).TestObject;
            _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(replacement, block));
        }
        else
        {
            _blockTree.BlockRemovedFromMain += Raise.EventWith(_blockTree, new BlockHeaderEventArgs(block.Header));
        }

        using ArrayPoolList<FilterLog> logs = _filterManager.PollLogs(filter.Id);
        Assert.That(logs.Select(static l => (l.Removed, l.LogIndex, l.BlockNumber)),
            Is.EqualTo(new[] { (false, 0L, 2UL), (true, 0L, 2UL) }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Log_filter_waits_for_the_block_to_become_canonical([Values] bool storeReceipts)
    {
        LogFilter filter = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager(storeReceipts);
        TxReceipt receipt = BuildReceipt(static r => r.WithBlockNumber(1L));
        Block block = RaiseBlockProcessedOnly(receipt);

        Assert.That(Drain(_filterManager.PollLogs(filter.Id)), Is.Empty);

        if (storeReceipts)
            RaiseCanonicalReceipts(block, [receipt]);
        else
            _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(block));

        Assert.That(Drain(_filterManager.PollLogs(filter.Id)), Has.Length.EqualTo(1));
        Assert.That(Drain(_filterManager.PollLogs(filter.Id)), Is.Empty);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Log_filter_installed_after_processing_sees_canonical_addition_without_receipt_storage()
    {
        CreateFilterManager(storeReceipts: false);
        TxReceipt receipt = BuildReceipt(static r => r.WithBlockNumber(1L));
        Block block = RaiseBlockProcessedOnly(receipt);
        LogFilter filter = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(filter);

        _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(block));

        Assert.That(Drain(_filterManager.PollLogs(filter.Id)), Has.Length.EqualTo(1));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Canonical_receipt_history_does_not_evict_a_pending_addition()
    {
        LogFilter filter = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager(storeReceipts: false);
        Block delayed = RaiseBlockProcessedOnly(BuildReceipt(static r => r.WithBlockNumber(1L)));

        for (ulong number = 2; number <= 130; number++)
        {
            TxReceipt receipt = BuildReceipt(builder => builder.WithBlockNumber(number));
            Block block = Build.A.Block.WithNumber(number).WithBloom(new Bloom(receipt.Logs ?? [])).TestObject;
            _mainProcessingContext.TestBranchProcessor.RaiseBlockProcessed(new BlockProcessedEventArgs(block, [receipt]));
            _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(block));
        }
        _filterManager.PollLogs(filter.Id).Dispose();

        _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(delayed));

        Assert.That(Drain(_filterManager.PollLogs(filter.Id)).Select(static log => log.BlockNumber), Is.EqualTo(new[] { 1UL }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Rewinding_the_head_to_a_canonical_ancestor_reports_only_the_removed_blocks([Values] bool storeReceipts)
    {
        LogFilter filter = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(filter);
        // Same-height blocks differ in their extra data, so each must report its own value.
        IBlockTimestampMsProvider provider = Substitute.For<IBlockTimestampMsProvider>();
        provider.GetTimestampMs(Arg.Any<BlockHeader>()).Returns(static call => call.Arg<BlockHeader>().Number * 1_000 + call.Arg<BlockHeader>().ExtraData[0] * 100UL);
        CreateFilterManager(storeReceipts, provider);
        (Block first, TxReceipt[] firstReceipts) = RaiseChainBlockProcessed(null);
        (Block second, TxReceipt[] secondReceipts) = RaiseChainBlockProcessed(first);
        (Block third, TxReceipt[] thirdReceipts) = RaiseChainBlockProcessed(second);
        RaiseAddedToMain(storeReceipts, first, firstReceipts);
        RaiseAddedToMain(storeReceipts, second, secondReceipts);
        RaiseAddedToMain(storeReceipts, third, thirdReceipts);
        _filterManager.PollLogs(filter.Id).Dispose();

        RaiseRemovedFromMain(storeReceipts, third, thirdReceipts);
        RaiseAddedToMain(storeReceipts, second, secondReceipts);
        (Block replacement, TxReceipt[] replacementReceipts) = RaiseChainBlockProcessed(second, 1);
        RaiseAddedToMain(storeReceipts, replacement, replacementReceipts);

        Assert.That(Drain(_filterManager.PollLogs(filter.Id)).Select(static log => (log.Removed, log.BlockHash, log.BlockTimestampMs)),
            Is.EqualTo(new (bool, Hash256?, ulong?)[] { (true, third.Hash, 3_000), (false, replacement.Hash, 3_100) }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Block_returning_to_the_main_chain_is_reported_again_without_a_receipt_store()
    {
        LogFilter filter = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager(storeReceipts: false);
        (Block original, _) = RaiseChainBlockProcessed(null);
        (Block replacement, _) = RaiseChainBlockProcessed(null, 1);

        _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(original));
        _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(replacement, original));
        _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(original, replacement));

        Assert.That(Drain(_filterManager.PollLogs(filter.Id)).Select(static log => (log.Removed, log.BlockHash)),
            Is.EqualTo(new[] { (false, original.Hash), (true, original.Hash), (false, replacement.Hash), (true, replacement.Hash), (false, original.Hash) }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void block_whose_bloom_excludes_the_filter_is_skipped()
    {
        LogFilter filter = BuildFilter(static f => f.WithAddress(TestItem.AddressA));
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager();

        // The log matches the filter, so only the bloom check can drop it.
        TxReceipt receipt = BuildReceipt(static r => r.WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject));
        Block block = Build.A.Block.WithBloom(new Bloom()).TestObject;
        RaiseCanonicalReceipts(block, [receipt]);

        Assert.That(Drain(_filterManager.PollLogs(filter.Id)), Is.Empty);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void receipt_whose_bloom_excludes_the_filter_is_skipped_without_shifting_log_indexes()
    {
        LogFilter filter = BuildFilter(static f => f.WithAddress(TestItem.AddressA));
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager();

        // Both logs match the filter, so only the first receipt's bloom can drop its log.
        TxReceipt skipped = BuildReceipt(static r => r.WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject).WithBloom(new Bloom()));
        TxReceipt matched = BuildReceipt(static r => r.WithLogs(Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject));
        RaiseBlockProcessed(skipped, matched);

        Assert.That(Drain(_filterManager.PollLogs(filter.Id)).Select(static l => l.LogIndex), Is.EqualTo(new[] { 1L }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void block_filter_reports_blocks_when_they_become_canonical([Values] bool storeReceipts)
    {
        BlockFilter blockFilter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(blockFilter);
        CreateFilterManager(storeReceipts);

        (Block original, TxReceipt[] originalReceipts) = RaiseChainBlockProcessed(null);
        (Block replacement, TxReceipt[] replacementReceipts) = RaiseChainBlockProcessed(null, 1);
        Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Is.Empty, "processed payloads are not canonical yet");

        RaiseAddedToMain(storeReceipts, original, originalReceipts);
        Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Is.EqualTo(new[] { original.Hash }));

        RaiseRemovedFromMain(storeReceipts, original, originalReceipts);
        RaiseAddedToMain(storeReceipts, replacement, replacementReceipts);
        Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Is.EqualTo(new[] { replacement.Hash }), "a reorg reports only the new canonical block");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void block_filter_first_poll_after_rewind_reports_the_new_tip([Values] bool storeReceipts)
    {
        BlockFilter earlyFilter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(earlyFilter);
        CreateFilterManager(storeReceipts);
        (Block parent, TxReceipt[] parentReceipts) = RaiseChainBlockProcessed(null);
        (Block child, TxReceipt[] childReceipts) = RaiseChainBlockProcessed(parent);
        RaiseAddedToMain(storeReceipts, parent, parentReceipts);
        RaiseAddedToMain(storeReceipts, child, childReceipts);
        Drain(_filterManager.PollBlockHashes(earlyFilter.Id));

        // A real rewind removes the child and then re-announces the parent as the new head
        RaiseRemovedFromMain(storeReceipts, child, childReceipts);
        RaiseAddedToMain(storeReceipts, parent, parentReceipts);
        BlockFilter blockFilter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(blockFilter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Drain(_filterManager.PollBlockHashes(earlyFilter.Id)), Is.Empty, "the re-announced parent is not reported again");
            Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Is.EqualTo(new[] { parent.Hash }), "the removed tip is not reported");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void block_filter_does_not_wait_for_canonical_receipts()
    {
        BlockFilter earlyFilter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(earlyFilter);
        CreateFilterManager();
        (Block parent, TxReceipt[] parentReceipts) = RaiseChainBlockProcessed(null);
        (Block child, _) = RaiseChainBlockProcessed(parent);
        RaiseCanonicalReceipts(parent, parentReceipts);

        // The receipt monitor dispatches the child's receipts later, or not at all when reading them fails
        RaiseBlockTreeAddedToMain(child);
        Assert.That(Drain(_filterManager.PollBlockHashes(earlyFilter.Id)), Is.EqualTo(new[] { parent.Hash, child.Hash }));

        RaiseBlockTreeRemovedFromMain(child);
        RaiseBlockTreeAddedToMain(parent);
        BlockFilter blockFilter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(blockFilter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Drain(_filterManager.PollBlockHashes(earlyFilter.Id)), Is.Empty, "the re-announced parent is not reported again");
            Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Is.EqualTo(new[] { parent.Hash }), "the removed tip is not reported");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void block_filter_polled_before_any_new_block_returns_the_last_processed_block_once()
    {
        CreateFilterManager();
        Block processedBeforeInstall = RaiseBlockProcessed();
        BlockFilter blockFilter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(blockFilter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Is.EqualTo(new[] { processedBeforeInstall.Hash }));
            Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Is.Empty);
        }

        Block next = RaiseBlockProcessed();
        Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Is.EqualTo(new[] { next.Hash }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void filter_sees_only_blocks_processed_after_it_was_installed()
    {
        LogFilter early = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(early);
        CreateFilterManager();

        RaiseBlockProcessed(BuildReceipt(static r => r.WithBlockNumber(1L)));
        LogFilter late = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(late);
        RaiseBlockProcessed(BuildReceipt(static r => r.WithBlockNumber(2L)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Drain(_filterManager.PollLogs(early.Id)).Select(static l => l.BlockNumber), Is.EqualTo(new ulong[] { 1, 2 }));
            Assert.That(Drain(_filterManager.PollLogs(late.Id)).Select(static l => l.BlockNumber), Is.EqualTo(new ulong[] { 2 }));
            Assert.That(Drain(_filterManager.PollLogs(early.Id)), Is.Empty);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void pending_transaction_filters_report_only_transactions_still_pending_and_drain_on_poll()
    {
        PendingTransactionFilter first = new(_currentFilterId++);
        PendingTransactionFilter second = new(_currentFilterId++);
        _filterStore.TrySaveFilter(first);
        _filterStore.TrySaveFilter(second);
        CreateFilterManager();

        Transaction removed = Build.A.Transaction.WithNonce(0).SignedAndResolved().TestObject;
        Transaction kept = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
        _txPool.NewPending += Raise.Event<EventHandler<TxPool.TxEventArgs>>(_txPool, new TxPool.TxEventArgs(removed));
        _txPool.NewPending += Raise.Event<EventHandler<TxPool.TxEventArgs>>(_txPool, new TxPool.TxEventArgs(kept));
        _txPool.ContainsTx(kept.Hash!, kept.Type).Returns(true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Drain(_filterManager.PollPendingTransactionHashes(first.Id)), Is.EqualTo(new[] { kept.Hash }));
            Assert.That(Drain(_filterManager.PollPendingTransactionHashes(first.Id)), Is.Empty);
            Assert.That(Drain(_filterManager.PollPendingTransactionHashes(second.Id)), Is.EqualTo(new[] { kept.Hash }));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void pending_transaction_re_added_to_the_pool_is_reported_once_per_poll([Values] bool pollBeforeReAdd)
    {
        PendingTransactionFilter filter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager();

        Transaction transaction = Build.A.Transaction.SignedAndResolved().TestObject;
        _txPool.ContainsTx(transaction.Hash!, transaction.Type).Returns(true);
        _txPool.NewPending += Raise.Event<EventHandler<TxPool.TxEventArgs>>(_txPool, new TxPool.TxEventArgs(transaction));
        Hash256[] beforeReAdd = pollBeforeReAdd ? Drain(_filterManager.PollPendingTransactionHashes(filter.Id)) : [];

        // Removed from the pool and admitted again, e.g. included and then reorged out.
        _txPool.NewPending += Raise.Event<EventHandler<TxPool.TxEventArgs>>(_txPool, new TxPool.TxEventArgs(transaction));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeReAdd, Is.EqualTo(pollBeforeReAdd ? new[] { transaction.Hash } : []));
            Assert.That(Drain(_filterManager.PollPendingTransactionHashes(filter.Id)), Is.EqualTo(new[] { transaction.Hash }));
            Assert.That(Drain(_filterManager.PollPendingTransactionHashes(filter.Id)), Is.Empty);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void block_receipts_are_released_once_every_log_filter_has_read_them()
    {
        LogFilter polled = BuildFilter(static _ => { });
        LogFilter lagging = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(polled);
        _filterStore.TrySaveFilter(lagging);
        CreateFilterManager();

        WeakReference receipt = RaiseBlockProcessedWithUnreferencedReceipt();
        _filterManager.PollLogs(polled.Id).Dispose();
        Assert.That(IsCollected(receipt), Is.False, "the lagging filter has not read the block yet");

        _filterStore.RemoveFilter(lagging.Id);
        Assert.That(IsCollected(receipt), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Removing_the_last_log_filter_releases_recent_canonical_receipts_without_a_receipt_store()
    {
        LogFilter filter = BuildFilter(static _ => { });
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager(storeReceipts: false);

        WeakReference receipt = RaiseBlockProcessedWithUnreferencedReceipt(storeReceipts: false);
        Assert.That(IsCollected(receipt), Is.False);

        _filterStore.RemoveFilter(filter.Id);
        Assert.That(IsCollected(receipt), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Canonical_receipts_are_not_kept_without_a_log_filter_or_receipt_store()
    {
        CreateFilterManager(storeReceipts: false);

        WeakReference receipt = RaiseBlockProcessedWithUnreferencedReceipt(storeReceipts: false);

        Assert.That(IsCollected(receipt), Is.True);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void block_filters_do_not_keep_receipts_alive()
    {
        BlockFilter blockFilter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(blockFilter);
        CreateFilterManager();

        WeakReference receipt = RaiseBlockProcessedWithUnreferencedReceipt();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsCollected(receipt), Is.True);
            Assert.That(Drain(_filterManager.PollBlockHashes(blockFilter.Id)), Has.Length.EqualTo(1));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void pending_transactions_are_released_when_the_last_pending_filter_is_removed()
    {
        PendingTransactionFilter filter = new(_currentFilterId++);
        _filterStore.TrySaveFilter(filter);
        CreateFilterManager();

        WeakReference hash = RaiseNewPendingWithUnreferencedHash();
        Assert.That(IsCollected(hash), Is.False, "the filter has not read the transaction yet");

        _filterStore.RemoveFilter(filter.Id);
        Assert.That(IsCollected(hash), Is.True);
    }

    private void LogsShouldNotBeEmpty(Action<FilterBuilder> filterBuilder, Action<ReceiptBuilder> receiptBuilder)
        => LogsShouldNotBeEmpty([filterBuilder], [receiptBuilder]);

    private void LogsShouldBeEmpty(Action<FilterBuilder> filterBuilder, Action<ReceiptBuilder> receiptBuilder)
        => LogsShouldBeEmpty([filterBuilder], [receiptBuilder]);

    private void LogsShouldNotBeEmpty(IEnumerable<Action<FilterBuilder>> filterBuilders, IEnumerable<Action<ReceiptBuilder>> receiptBuilders)
        => AssertFilterLogs(filterBuilders, receiptBuilders, static logs => Assert.That(logs, Is.Not.Empty));

    private void LogsShouldBeEmpty(IEnumerable<Action<FilterBuilder>> filterBuilders, IEnumerable<Action<ReceiptBuilder>> receiptBuilders)
        => AssertFilterLogs(filterBuilders, receiptBuilders, static logs => Assert.That(logs, Is.Empty));

    private void AssertFilterLogs(Action<FilterBuilder, int> filterBuilder, int filterCount,
        Action<ReceiptBuilder, int> receiptBuilder, int receiptCount,
        Action<IEnumerable<FilterLog>> logsAssertion)
        => AssertFilterLogs(
            Enumerable.Range(0, filterCount).Select<int, Action<FilterBuilder>>(i => builder => filterBuilder(builder, i)),
            Enumerable.Range(0, receiptCount).Select<int, Action<ReceiptBuilder>>(i => builder => receiptBuilder(builder, i)),
            logsAssertion
        );

    private void AssertFilterLogs(IEnumerable<Action<FilterBuilder>> filterBuilders,
        IEnumerable<Action<ReceiptBuilder>> receiptBuilders,
        Action<IEnumerable<FilterLog>> logsAssertion)
    {
        List<FilterBase> filters = [];
        List<TxReceipt> receipts = [];
        foreach (Action<FilterBuilder> filterBuilder in filterBuilders)
        {
            filters.Add(BuildFilter(filterBuilder));
        }

        foreach (Action<ReceiptBuilder> receiptBuilder in receiptBuilders)
        {
            receipts.Add(BuildReceipt(receiptBuilder));
        }

        // adding always a simple block filter and test
        BlockFilter blockFilter = new(_currentFilterId++);
        filters.Add(blockFilter);

        _filterStore.SaveFilters(filters.OfType<LogFilter>());
        _filterStore.SaveFilters(filters.OfType<BlockFilter>());
        CreateFilterManager();

        RaiseBlockProcessed([.. receipts]);

        using (Assert.EnterMultipleScope())
        {
            foreach (LogFilter filter in filters.OfType<LogFilter>())
            {
                using ArrayPoolList<FilterLog> logs = _filterManager.GetLogs(filter.Id);
                logsAssertion(logs);
            }

            using ArrayPoolList<Hash256> hashes = _filterManager.GetBlocksHashes(blockFilter.Id);
            Assert.That(hashes.Count, Is.EqualTo(1));
        }
    }

    private LogFilter BuildFilter(Action<FilterBuilder> builder)
    {
        FilterBuilder builderInstance = FilterBuilder.New(ref _currentFilterId);
        builder(builderInstance);

        return builderInstance.Build();
    }

    private static TxReceipt BuildReceipt(Action<ReceiptBuilder> builder)
    {
        ReceiptBuilder builderInstance = new();
        builder(builderInstance);

        return builderInstance.TestObject;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference RaiseBlockProcessedWithUnreferencedReceipt(bool storeReceipts = true)
    {
        TxReceipt receipt = BuildReceipt(static r => r.WithBlockNumber(1L));
        Block block = RaiseBlockProcessedOnly(receipt);
        if (storeReceipts)
            RaiseCanonicalReceipts(block, [receipt]);
        else
            _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(block));
        return new WeakReference(receipt);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference RaiseNewPendingWithUnreferencedHash()
    {
        Transaction transaction = Build.A.Transaction.SignedAndResolved().TestObject;
        _txPool.NewPending += Raise.Event<EventHandler<TxPool.TxEventArgs>>(_txPool, new TxPool.TxEventArgs(transaction));
        return new WeakReference(transaction.Hash);
    }

    private static T[] Drain<T>(ArrayPoolList<T> list)
    {
        using (list) return list.ToArray();
    }

    private static bool IsCollected(WeakReference reference)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return !reference.IsAlive;
    }

    private void CreateFilterManager(bool storeReceipts = true, IBlockTimestampMsProvider? blockTimestampMsProvider = null) =>
        _filterManager = new FilterManager(_filterStore, _mainProcessingContext, _txPool, _receiptMonitor, _logManager,
            MainnetSpecProvider.Instance, _blockTree, new ReceiptConfig { StoreReceipts = storeReceipts }, blockTimestampMsProvider ?? NullBlockTimestampMsProvider.Instance);

    private Block RaiseBlockProcessed(params TxReceipt[] receipts)
    {
        Block block = RaiseBlockProcessedOnly(receipts);
        RaiseCanonicalReceipts(block, receipts);
        return block;
    }

    private void RaiseCanonicalReceipts(Block block, TxReceipt[] receipts)
    {
        RaiseBlockTreeAddedToMain(block);
        _receiptMonitor.ReceiptsInserted += Raise.EventWith(_receiptMonitor, new ReceiptsEventArgs(block, receipts));
    }

    private void RaiseBlockTreeAddedToMain(Block block) =>
        _blockTree.BlockAddedToMain += Raise.EventWith(_blockTree, new BlockReplacementEventArgs(block));

    private void RaiseBlockTreeRemovedFromMain(Block block) =>
        _blockTree.BlockRemovedFromMain += Raise.EventWith(_blockTree, new BlockHeaderEventArgs(block.Header));

    private (Block Block, TxReceipt[] Receipts) RaiseChainBlockProcessed(Block? parent, byte variant = 0)
    {
        TxReceipt receipt = BuildReceipt(static _ => { });
        BlockBuilder builder = Build.A.Block.WithBloom(new Bloom(receipt.Logs ?? [])).WithExtraData([variant]);
        Block block = (parent is null ? builder.WithNumber(1) : builder.WithParent(parent)).TestObject;
        receipt.BlockHash = block.Hash;
        receipt.BlockNumber = block.Number;
        TxReceipt[] receipts = [receipt];
        _mainProcessingContext.TestBranchProcessor.RaiseBlockProcessed(new BlockProcessedEventArgs(block, receipts));
        return (block, receipts);
    }

    private void RaiseAddedToMain(bool storeReceipts, Block block, TxReceipt[] receipts)
    {
        if (storeReceipts)
            RaiseCanonicalReceipts(block, receipts);
        else
            RaiseBlockTreeAddedToMain(block);
    }

    private void RaiseRemovedFromMain(bool storeReceipts, Block block, TxReceipt[] receipts)
    {
        RaiseBlockTreeRemovedFromMain(block);
        if (storeReceipts)
            _receiptMonitor.ReceiptsInserted += Raise.EventWith(_receiptMonitor, new ReceiptsEventArgs(block, receipts, wasRemoved: true));
    }

    private Block RaiseBlockProcessedOnly(params TxReceipt[] receipts)
    {
        Bloom bloom = new();
        foreach (TxReceipt receipt in receipts)
        {
            if (receipt.Logs is not null) bloom.Add(receipt.Logs);
        }

        Block block = Build.A.Block.WithBloom(bloom).WithExtraData(BitConverter.GetBytes(++_processedBlockCount)).TestObject;
        _mainProcessingContext.TestBranchProcessor.RaiseBlockProcessed(new BlockProcessedEventArgs(block, receipts));
        return block;
    }
}

file static class FilterExtensions
{
    public static void SaveFilters<T>(this FilterStore store, IEnumerable<T> filters)
        where T : FilterBase
    {
        foreach (T filter in filters)
        {
            store.TrySaveFilter(filter);
        }
    }
}
