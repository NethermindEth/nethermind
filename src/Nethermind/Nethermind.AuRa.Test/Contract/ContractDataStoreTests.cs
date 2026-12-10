// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Contracts;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.AuRa.Contracts.DataStore;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.State;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;

namespace Nethermind.AuRa.Test.Contract;

public abstract class ContractDataStoreTests
{
    [Test]
    public void returns_data_from_getAll_on_init()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).TestObject;
        Address[] expected = { TestItem.AddressA };
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(expected);
        Assert.That(testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader), Is.EquivalentTo(expected.Cast<object>()));
    }

    [Test]
    public void returns_cached_data_from_on_consecutive_calls()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).TestObject;
        Address[] expected = { TestItem.AddressA };
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(expected);

        IEnumerable<object> firstResult = testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        IEnumerable<object> secondResult = testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        Assert.That(secondResult, Is.EquivalentTo(firstResult));
        testCase.DataContract.Received(1).GetAllItemsFromBlock(blockHeader);
    }

    [Test]
    public void returns_data_from_getAll_on_non_consecutive_call()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).TestObject;
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(new[] { TestItem.AddressA });
        BlockHeader secondBlockHeader = Build.A.BlockHeader.WithNumber(3).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakC).TestObject;
        Address[] expected = { TestItem.AddressB };
        testCase.DataContract.GetAllItemsFromBlock(secondBlockHeader).Returns(expected);

        testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        Assert.That(testCase.ContractDataStore.GetItemsFromContractAtBlock(secondBlockHeader), Is.EquivalentTo(expected.Cast<object>()));
    }

    [Test]
    public void returns_data_from_previous_block_on_error()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).TestObject;
        Address[] expected = { TestItem.AddressA };
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(expected);
        BlockHeader secondBlockHeader = Build.A.BlockHeader.WithNumber(3).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakC).TestObject;
        testCase.DataContract.GetAllItemsFromBlock(secondBlockHeader).Throws(new ContractException(string.Empty));

        testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        Assert.That(testCase.ContractDataStore.GetItemsFromContractAtBlock(secondBlockHeader), Is.EquivalentTo(expected.Cast<object>()));
    }

    [Test]
    public async Task returns_data_from_getAll_on_non_consecutive_receipts_with_incremental_changes()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).TestObject;
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(new[] { TestItem.AddressA });
        Block secondBlock = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(3).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakC).TestObject).TestObject;
        Address[] expected = { TestItem.AddressB };
        testCase.DataContract.GetAllItemsFromBlock(secondBlock.Header).Returns(expected);
        testCase.DataContract.TryGetItemsChangedFromBlock(secondBlock.Header, Arg.Any<TxReceipt[]>(), out Arg.Any<IEnumerable<Address>>())
            .Returns(static x =>
            {
                x[2] = new[] { TestItem.AddressC };
                return true;
            });

        testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        testCase.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(secondBlock));
        ContractDataStore<Address> store = (ContractDataStore<Address>)testCase.ContractDataStore;
        await store.LatestRefreshTask;

        Assert.That(store.Collection.GetSnapshot(), Is.EquivalentTo(expected));
    }

    [Test]
    public void returns_data_from_receipts_on_non_consecutive_with_not_incremental_changes()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        testCase.DataContract.IncrementalChanges.Returns(false);
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).TestObject;
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(new[] { TestItem.AddressA });
        Block secondBlock = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(3).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakC).TestObject).TestObject;
        Address[] expected = { TestItem.AddressB };
        testCase.DataContract.TryGetItemsChangedFromBlock(secondBlock.Header, [], out Arg.Any<IEnumerable<Address>>())
            .Returns(x =>
            {
                x[2] = expected;
                return true;
            });

        testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        testCase.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(secondBlock));

        Assert.That(
            () => testCase.ContractDataStore.GetItemsFromContractAtBlock(secondBlock.Header),
            Is.EquivalentTo(expected.Cast<object>()).After(200, 20)
        );
    }

    [Test]
    public async Task returns_data_from_getAll_on_non_consecutive_with_not_incremental_changes_if_genesis()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        testCase.DataContract.IncrementalChanges.Returns(false);
        Block block = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(0).TestObject).TestObject;
        Address[] expected = { TestItem.AddressB };
        testCase.DataContract.GetAllItemsFromBlock(block.Header).Returns(expected);
        testCase.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(block));
        await ((ContractDataStore<Address>)testCase.ContractDataStore).LatestRefreshTask;
        Assert.That(testCase.ContractDataStore.GetItemsFromContractAtBlock(block.Header), Is.EquivalentTo(expected.Cast<object>()));
    }

    [Test]
    public void returns_data_from_receipts_on_consecutive_with_not_incremental_changes()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        testCase.DataContract.IncrementalChanges.Returns(false);
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).TestObject;
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(new[] { TestItem.AddressA });
        Block secondBlock = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(2).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakA).TestObject).TestObject;
        Address[] expected = { TestItem.AddressB };
        testCase.DataContract.TryGetItemsChangedFromBlock(secondBlock.Header, [], out Arg.Any<IEnumerable<Address>>())
            .Returns(x =>
            {
                x[2] = expected;
                return true;
            });

        testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        testCase.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(secondBlock));

        Assert.That(
            () => testCase.ContractDataStore.GetItemsFromContractAtBlock(secondBlock.Header),
            Is.EquivalentTo(expected.Cast<object>()).After(200, 20)
        );
    }

    [Test]
    public void returns_data_from_receipts_on_consecutive_with_incremental_changes()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).TestObject;
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(new[] { TestItem.AddressA });
        Block secondBlock = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(2).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakA).TestObject).TestObject;
        testCase.DataContract.TryGetItemsChangedFromBlock(secondBlock.Header, [], out Arg.Any<IEnumerable<Address>>())
            .Returns(x =>
            {
                x[2] = new[] { TestItem.AddressB };
                return true;
            });

        testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        testCase.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(secondBlock));

        Assert.That(
            () => testCase.ContractDataStore.GetItemsFromContractAtBlock(secondBlock.Header).ToList(),
            Is.EquivalentTo(new ArrayList() { TestItem.AddressA, TestItem.AddressB }).After(200, 20)
            );
    }

    [Test]
    public void returns_unmodified_data_from_empty_receipts_on_consecutive_with_incremental_changes()
    {
        TestCase<Address> testCase = BuildTestCase<Address>();
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).TestObject;
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(new[] { TestItem.AddressA, TestItem.AddressC });
        Block secondBlock = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(2).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakA).TestObject).TestObject;
        testCase.DataContract.TryGetItemsChangedFromBlock(secondBlock.Header, [], out Arg.Any<IEnumerable<Address>>())
            .Returns(static x =>
            {
                x[2] = Array.Empty<Address>();
                return false;
            });

        testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        testCase.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(secondBlock));

        Assert.That(
            () => testCase.ContractDataStore.GetItemsFromContractAtBlock(secondBlock.Header),
            Is.EquivalentTo(new[] { TestItem.AddressA, TestItem.AddressC }).After(200, 20)
        );
    }

    [Test]
    public void returns_data_from_receipts_on_consecutive_with_incremental_changes_with_identity()
    {
        TestCase<TxPriorityContract.Destination> testCase = BuildTestCase(
            TxPriorityContract.DistinctDestinationMethodComparer.Instance,
            TxPriorityContract.ValueDestinationMethodComparer.Instance);
        BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).TestObject;
        testCase.DataContract.GetAllItemsFromBlock(blockHeader).Returns(
            new[]
            {
                new TxPriorityContract.Destination(TestItem.AddressB, new byte[] {0, 1, 2, 3}, 2),
                new TxPriorityContract.Destination(TestItem.AddressA, new byte[] {0, 1, 2, 3}, 1),
            });

        Block secondBlock = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(2).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakA).TestObject).TestObject;
        testCase.DataContract.TryGetItemsChangedFromBlock(secondBlock.Header, []
                , out Arg.Any<IEnumerable<TxPriorityContract.Destination>>())
            .Returns(x =>
            {
                x[2] = new[]
                {
                    new TxPriorityContract.Destination(TestItem.AddressB, new byte[] {0, 1, 2, 5}, 4),
                    new TxPriorityContract.Destination(TestItem.AddressB, new byte[] {0, 1, 2, 3}, 6)
                };
                return true;
            });

        testCase.ContractDataStore.GetItemsFromContractAtBlock(blockHeader);
        testCase.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(secondBlock));

        Assert.That(
            () => testCase.ContractDataStore.GetItemsFromContractAtBlock(secondBlock.Header).Count(),
            Is.EqualTo(3).After(200, 20)
        );

        Assert.That(testCase.ContractDataStore.GetItemsFromContractAtBlock(secondBlock.Header), Is.EquivalentTo(new[]
        {
            new TxPriorityContract.Destination(TestItem.AddressB, new byte[] {0, 1, 2, 3}, 6),
            new TxPriorityContract.Destination(TestItem.AddressB, new byte[] {0, 1, 2, 5}, 4),
            new TxPriorityContract.Destination(TestItem.AddressA, new byte[] {0, 1, 2, 3}, 1)
        }).UsingPropertiesComparer());
    }

    [Test]
    public async Task does_not_refresh_from_superseded_head()
    {
        Block staleHead = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).WithParentHash(TestItem.KeccakC).TestObject).TestObject;
        Block head = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(2).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakA).TestObject).TestObject;
        StoreContext context = BuildStoreWithLogger();
        context.BlockTree.Head.Returns(head);
        context.DataContract.GetAllItemsFromBlock(staleHead.Header).Throws(new StateNotRetainedException("State is unavailable"));
        Address[] expected = [TestItem.AddressB];
        context.DataContract.GetAllItemsFromBlock(head.Header).Returns(expected);

        context.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(staleHead));
        Task staleRefresh = context.Store.LatestRefreshTask;
        context.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(head));
        await Task.WhenAll(staleRefresh, context.Store.LatestRefreshTask);

        context.DataContract.DidNotReceive().GetAllItemsFromBlock(staleHead.Header);
        context.DataContract.Received(1).GetAllItemsFromBlock(head.Header);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Store.Collection.GetSnapshot(), Is.EquivalentTo(expected));
            Assert.That(context.Logger.LogList, Has.None.StartsWith("Couldn't load contract data"));
        }
    }

    [Test]
    public async Task skips_head_whose_state_is_pruned_after_it_was_superseded()
    {
        Block staleHead = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).WithParentHash(TestItem.KeccakC).TestObject).TestObject;
        Block head = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(2).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakA).TestObject).TestObject;
        StoreContext context = BuildStoreWithLogger();
        Block currentHead = staleHead;
        context.BlockTree.Head.Returns(_ => currentHead);
        context.DataContract.GetAllItemsFromBlock(staleHead.Header).Returns(_ =>
        {
            // the head moves on and the state of the previous one is pruned while it is being read
            currentHead = head;
            throw new StateNotRetainedException("State is unavailable");
        });
        Address[] expected = [TestItem.AddressB];
        context.DataContract.GetAllItemsFromBlock(head.Header).Returns(expected);

        context.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(staleHead));
        await context.Store.LatestRefreshTask;
        context.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(head));
        await context.Store.LatestRefreshTask;

        context.DataContract.Received(1).GetAllItemsFromBlock(head.Header);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Store.Collection.GetSnapshot(), Is.EquivalentTo(expected));
            Assert.That(context.Logger.LogList, Has.None.StartsWith("Couldn't load contract data"));
        }
    }

    [Test]
    public async Task refresh_of_older_head_does_not_overwrite_newer_head()
    {
        Block olderHead = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).WithParentHash(TestItem.KeccakC).TestObject).TestObject;
        Block head = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(3).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakD).TestObject).TestObject;
        StoreContext context = BuildStoreWithLogger();
        Block currentHead = olderHead;
        context.BlockTree.Head.Returns(_ => currentHead);
        using ManualResetEventSlim olderRefreshStarted = new();
        using ManualResetEventSlim releaseOlderRefresh = new();
        context.ReceiptFinder.Get(olderHead).Returns(_ =>
        {
            olderRefreshStarted.Set();
            releaseOlderRefresh.Wait(TimeSpan.FromSeconds(10));
            return [];
        });
        context.DataContract.GetAllItemsFromBlock(olderHead.Header).Returns([TestItem.AddressA]);
        Address[] expected = [TestItem.AddressB];
        context.DataContract.GetAllItemsFromBlock(head.Header).Returns(expected);

        context.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(olderHead));
        Task olderRefresh = context.Store.LatestRefreshTask;
        Assert.That(olderRefreshStarted.Wait(TimeSpan.FromSeconds(10)), Is.True);
        currentHead = head;
        context.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(head));
        Task headRefresh = context.Store.LatestRefreshTask;
        // give a refresh that does not wait for the older one the time to complete first
        await Task.WhenAny(headRefresh, Task.Delay(200));
        releaseOlderRefresh.Set();
        await Task.WhenAll(olderRefresh, headRefresh);

        Assert.That(context.Store.Collection.GetSnapshot(), Is.EquivalentTo(expected));
    }

    [Test]
    public async Task logs_error_when_state_of_current_head_is_unavailable()
    {
        Block head = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).WithParentHash(TestItem.KeccakC).TestObject).TestObject;
        StoreContext context = BuildStoreWithLogger();
        context.BlockTree.Head.Returns(head);
        context.DataContract.GetAllItemsFromBlock(head.Header).Throws(new StateNotRetainedException("State is unavailable"));

        context.BlockTree.NewHeadBlock += Raise.EventWith(new BlockEventArgs(head));
        await context.Store.LatestRefreshTask;

        Assert.That(context.Logger.LogList, Has.One.StartsWith("Couldn't load contract data"));
    }

    [Test]
    public async Task keeps_only_latest_head_waiting_for_refresh()
    {
        Block firstHead = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(1).WithHash(TestItem.KeccakA).WithParentHash(TestItem.KeccakC).TestObject).TestObject;
        Block head = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(5).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakD).TestObject).TestObject;
        StoreContext context = BuildStoreWithLogger();
        // invoke the subscribed handler directly, so that the substitute does not keep the raised event arguments
        EventHandler<BlockEventArgs> onNewHead = (EventHandler<BlockEventArgs>)context.BlockTree.ReceivedCalls()
            .Single(static c => c.GetMethodInfo().Name == $"add_{nameof(IBlockTree.NewHeadBlock)}").GetArguments()[0];
        Block currentHead = firstHead;
        context.BlockTree.Head.Returns(_ => currentHead);
        using ManualResetEventSlim firstRefreshStarted = new();
        using ManualResetEventSlim releaseFirstRefresh = new();
        context.ReceiptFinder.Get(firstHead).Returns(_ =>
        {
            firstRefreshStarted.Set();
            if (!releaseFirstRefresh.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("First refresh was not released.");
            return [];
        });
        context.DataContract.GetAllItemsFromBlock(firstHead.Header).Returns([TestItem.AddressA]);
        Address[] expected = [TestItem.AddressB];
        context.DataContract.GetAllItemsFromBlock(head.Header).Returns(expected);

        bool supersededHeadRetained;
        try
        {
            onNewHead(context.BlockTree, new BlockEventArgs(firstHead));
            Assert.That(firstRefreshStarted.Wait(TimeSpan.FromSeconds(10)), Is.True);
            WeakReference[] supersededHeads = RaiseNewHeads(onNewHead, context.BlockTree, 3);
            currentHead = head;
            onNewHead(context.BlockTree, new BlockEventArgs(head));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            supersededHeadRetained = supersededHeads.Any(static h => h.IsAlive);
        }
        finally
        {
            releaseFirstRefresh.Set();
        }

        await context.Store.LatestRefreshTask;

        context.DataContract.Received(1).GetAllItemsFromBlock(head.Header);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(supersededHeadRetained, Is.False);
            Assert.That(context.Store.Collection.GetSnapshot(), Is.EquivalentTo(expected));
            Assert.That(context.Logger.LogList, Has.None.StartsWith("Couldn't load contract data"));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RaiseNewHeads(EventHandler<BlockEventArgs> onNewHead, object sender, int count)
    {
        WeakReference[] heads = new WeakReference[count];
        for (int i = 0; i < count; i++)
        {
            Block block = Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(2 + i).TestObject).TestObject;
            onNewHead(sender, new BlockEventArgs(block));
            heads[i] = new WeakReference(block);
        }

        return heads;
    }

    private static StoreContext BuildStoreWithLogger()
    {
        IDataContract<Address> dataContract = Substitute.For<IDataContract<Address>>();
        dataContract.IncrementalChanges.Returns(true);
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.Get(Arg.Any<Block>()).Returns([]);
        TestLogger logger = new() { IsTrace = false };
        ContractDataStore<Address> store = new(new HashSetContractDataStoreCollection<Address>(), dataContract, blockTree, receiptFinder, new OneLoggerLogManager(new(logger)));
        return new StoreContext(store, dataContract, blockTree, receiptFinder, logger);
    }

    private sealed record StoreContext(ContractDataStore<Address> Store, IDataContract<Address> DataContract, IBlockTree BlockTree, IReceiptFinder ReceiptFinder, TestLogger Logger);

    protected virtual TestCase<T> BuildTestCase<T>(IComparer<T> keyComparer = null, IComparer<T> valueComparer = null)
    {
        IDataContract<T> dataContract = Substitute.For<IDataContract<T>>();
        dataContract.IncrementalChanges.Returns(true);

        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IReceiptFinder receiptsFinder = Substitute.For<IReceiptFinder>();
        receiptsFinder.Get(Arg.Any<Block>()).Returns([]);

        return new TestCase<T>()
        {
            DataContract = dataContract,
            BlockTree = blockTree,
            ReceiptFinder = receiptsFinder,
            ContractDataStore = keyComparer is null
                ? new ContractDataStore<T>(new HashSetContractDataStoreCollection<T>(), dataContract, blockTree, receiptsFinder, LimboLogs.Instance)
                : new DictionaryContractDataStore<T>(new SortedListContractDataStoreCollection<T>(keyComparer, valueComparer), dataContract, blockTree, receiptsFinder, LimboLogs.Instance)
        };
    }

    public class TestCase<T>
    {
        public IContractDataStore<T> ContractDataStore { get; set; }

        public IBlockTree BlockTree { get; set; }

        public IReceiptFinder ReceiptFinder { get; set; }

        public IDataContract<T> DataContract { get; set; }
    }
}
