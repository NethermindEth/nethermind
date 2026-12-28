// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Test.Modules;
using Nethermind.Consensus.Transactions;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NUnit.Framework;
using Nethermind.Consensus.Comparers;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Eip2930;
using Nethermind.Consensus.Validators;
using Nethermind.Specs;
using Nethermind.Specs.Test;
using Nethermind.Core;
using Nethermind.Core.Test;
using System.Linq;
using System.Collections.Generic;
using Nethermind.Config;
using NSubstitute;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.TxPool.Comparison;

namespace Nethermind.Consensus.Producers.Test;

[Parallelizable(ParallelScope.All)]
public class TxPoolSourceTests
{
    [Test]
    public void Only_standard_inclusion_list_sources_may_precede_the_gated_pool()
    {
        TestSingleReleaseSpecProvider spec = new(Cancun.Instance);
        ITxValidator validator = CreateSpecChangeTxValidator(spec);
        IEthereumEcdsa ecdsa = Substitute.For<IEthereumEcdsa>();
        InclusionListTxSource inclusionList = new(ecdsa, spec, validator, LimboLogs.Instance);
        InclusionListTxSource derived = Substitute.For<InclusionListTxSource>(ecdsa, spec, validator, LimboLogs.Instance);
        TxPoolTxSource pool = new(Substitute.For<ITxPool>(), spec, new TransactionComparerProvider(spec, Build.A.BlockTree().TestObject),
            LimboLogs.Instance, Substitute.For<ITxFilterPipeline>(), new BlocksConfig(), validator);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(new CompositeTxSource(inclusionList, inclusionList, pool).StandardPoolWithoutInclusionList, Is.SameAs(pool));
            Assert.That(new CompositeTxSource(inclusionList, derived, pool).StandardPoolWithoutInclusionList, Is.Null);
            Assert.That(new CompositeTxSource(inclusionList, pool, inclusionList).StandardPoolWithoutInclusionList, Is.Null);
        }
    }

    [Test]
    public void Ordering_preserves_sender_chains_and_stops_at_rejected_transaction([Values] bool rejectByFilter)
    {
        Transaction a0 = Build.A.Transaction.WithNonce(0).WithGasPrice(10).WithGasLimit(21_000).TestObject;
        Transaction a1 = Build.A.Transaction.WithNonce(1).WithGasPrice(30).WithGasLimit(21_000).TestObject;
        Transaction a2 = Build.A.Transaction.WithNonce(2).WithGasPrice(40).WithGasLimit(21_000).TestObject;
        Transaction b0 = Build.A.Transaction.WithNonce(0).WithGasPrice(20).WithGasLimit(21_000).TestObject;
        Dictionary<AddressAsKey, MempoolTransaction[]> buckets = new()
        {
            [TestItem.AddressA] = [a0, a1, a2],
            [TestItem.AddressB] = [b0],
            [TestItem.AddressC] = []
        };
        IComparer<MempoolTransaction> comparer = Comparer<Transaction>.Create((x, y) => y.GasPrice.CompareTo(x.GasPrice)).ForMempool();

        Transaction[] selected = TxPoolTxSource.Order(buckets, comparer,
            tx => !rejectByFilter || tx != a1, rejectByFilter ? 100_000UL : 21_000UL, Prague.Instance).Select(static tx => tx.Transaction).ToArray();

        Assert.That(selected, Is.EqualTo(new[] { b0, a0 }));
    }

    [Test]
    public void Ordering_reconsiders_each_senders_next_transaction()
    {
        Transaction a0 = Build.A.Transaction.WithNonce(0).WithGasPrice(10).TestObject;
        Transaction a1 = Build.A.Transaction.WithNonce(1).WithGasPrice(30).TestObject;
        Transaction b0 = Build.A.Transaction.WithNonce(0).WithGasPrice(20).TestObject;
        Dictionary<AddressAsKey, MempoolTransaction[]> buckets = new()
        {
            [TestItem.AddressA] = [a0, a1],
            [TestItem.AddressB] = [b0]
        };
        IComparer<MempoolTransaction> comparer = Comparer<Transaction>.Create((x, y) => y.GasPrice.CompareTo(x.GasPrice)).ForMempool();
        Assert.That(TxPoolTxSource.Order(buckets, comparer, _ => true, ulong.MaxValue, Prague.Instance).Select(static tx => tx.Transaction), Is.EqualTo(new[] { b0, a0, a1 }));
    }

    [Test]
    public void Ordering_matches_frontier_merge(
        [Values(0, 1, 2, 3, 4, 7, 16, 31, 32, 33, 257)] int senders,
        [Values(ulong.MaxValue, 42_000UL)] ulong resourceLimit,
        [Values] bool rejectByFilter)
    {
        Dictionary<AddressAsKey, MempoolTransaction[]> buckets = [];
        Dictionary<AddressAsKey, Queue<Transaction>> remaining = [];
        for (int sender = 0; sender < senders; sender++)
        {
            Address address = Address.FromNumber((UInt256)(sender + 1));
            Transaction[] transactions = Enumerable.Range(0, sender % 5)
                .Select(nonce => new Transaction
                {
                    SenderAddress = address,
                    Nonce = (ulong)nonce,
                    GasPrice = (UInt256)(nonce * senders + sender + 1),
                    GasLimit = 21_000
                }).ToArray();
            buckets.Add(address, [.. transactions]);
            remaining.Add(address, new Queue<Transaction>(transactions));
        }

        List<Transaction> expected = [];
        Dictionary<AddressAsKey, ulong> resources = [];
        bool Filter(Transaction tx) => !rejectByFilter || (ulong)tx.GasPrice % 3 != 0;
        while (remaining.Values.Any(queue => queue.Count != 0))
        {
            Transaction next = remaining.Values.Where(queue => queue.Count != 0).Select(queue => queue.Peek()).MaxBy(tx => tx.GasPrice)!;
            remaining[next.SenderAddress!].Dequeue();
            resources.TryGetValue(next.SenderAddress!, out ulong resource);
            resource += next.BlockGasUsed;
            if (resource > resourceLimit || !Filter(next))
            {
                remaining[next.SenderAddress!].Clear();
                continue;
            }
            resources[next.SenderAddress!] = resource;
            expected.Add(next);
        }
        IComparer<MempoolTransaction> comparer = Comparer<Transaction>.Create((x, y) => y.GasPrice.CompareTo(x.GasPrice)).ForMempool();
        IEnumerable<Transaction> ordered = TxPoolTxSource.Order(buckets, comparer, Filter, resourceLimit, Prague.Instance).Select(static tx => tx.Transaction);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ordered.Take(1), Is.EqualTo(expected.Take(1)));
            Assert.That(ordered, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Ordering_preserves_equal_priority_root_on_removal([Values(2, 3, 4, 7, 16, 33)] int senders)
    {
        Transaction[] transactions = Enumerable.Range(0, senders)
            .Select(i => new Transaction { SenderAddress = Address.FromNumber((UInt256)(i + 1)), GasLimit = 21_000 })
            .ToArray();
        Dictionary<AddressAsKey, MempoolTransaction[]> buckets = transactions.ToDictionary(tx => (AddressAsKey)tx.SenderAddress!, tx => new MempoolTransaction[] { tx });
        IComparer<MempoolTransaction> comparer = Comparer<Transaction>.Create((_, _) => 0).ForMempool();
        Transaction[] expected = transactions.Take(1).Concat(transactions.Skip(1).Reverse()).ToArray();

        Assert.That(TxPoolTxSource.Order(buckets, comparer, _ => true, ulong.MaxValue, Prague.Instance).Select(static tx => tx.Transaction), Is.EqualTo(expected));
    }

    [Test]
    public void Producer_heap_matches_full_width_comparison([Values] bool london)
    {
        TestSingleReleaseSpecProvider specs = new(london ? London.Instance : Berlin.Instance);
        BlockPreparationContext context = new(100, 1);
        IComparer<MempoolTransaction> producer = new TransactionComparerProvider(specs, null!).GetDefaultProducerComparer(context);
        IComparer<MempoolTransaction> reference = new CompositeComparer<MempoolTransaction>(
            new GasPriceTxComparerForProducer(context, specs).ForMempool(), BlobTxPriorityComparer.Instance.ForMempool(),
            CompareTxByTimestamp.Instance, CompareTxByPoolIndex.Instance, CompareTxByGasLimit.Instance.ForMempool());
        UInt256[] prices = [1, 2, ulong.MaxValue - 1, ulong.MaxValue, (UInt256)ulong.MaxValue + 1, UInt256.MaxValue];
        Dictionary<AddressAsKey, MempoolTransaction[]> buckets = [];
        for (int i = 0; i < prices.Length * 2; i++)
        {
            Address sender = Address.FromNumber((UInt256)(i + 1));
            buckets.Add(sender, Enumerable.Range(0, prices.Length).Select(n => new MempoolTransaction(new Transaction
            {
                SenderAddress = sender,
                Type = (i & 1) == 0 ? TxType.EIP1559 : TxType.Legacy,
                GasPrice = prices[(i + n) % prices.Length],
                DecodedMaxFeePerGas = prices[(i * 3 + n) % prices.Length],
                Nonce = (ulong)n,
                GasLimit = 21_000
            }, null)
            { PoolIndex = (ulong)i, Timestamp = (UInt256)(i % 3) }).ToArray());
        }

        MempoolTransaction[] actual = [.. TxPoolTxSource.Order(buckets, producer, _ => true, ulong.MaxValue, London.Instance)];
        Assert.That(actual, Is.EqualTo(TxPoolTxSource.Order(buckets, reference, _ => true, ulong.MaxValue, London.Instance)));
    }

    [Test]
    public void Producer_comparer_uses_target_blocks_fee_rules([Values(9UL, 10UL)] ulong blockNumber)
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Berlin.Instance)
            {
                ForkOnBlockNumber = 10,
                NextForkSpec = London.Instance
            })
            .Build();
        IComparer<MempoolTransaction> comparer = container.Resolve<ITransactionComparerProvider>()
            .GetDefaultProducerComparer(new BlockPreparationContext(100, blockNumber));
        Transaction x = new() { Type = TxType.EIP1559, GasPrice = 3, DecodedMaxFeePerGas = 103 };
        Transaction y = new() { Type = TxType.EIP1559, GasPrice = 5, DecodedMaxFeePerGas = 102 };

        Assert.That(Math.Sign(comparer.Compare(x, y)), Is.EqualTo(blockNumber < 10 ? 1 : -1));
    }

    // Deliberately below Amsterdam's intrinsic gas requirement for the access list built below.
    private const ulong UnderGassedTransactionGasLimit = 42_400;

    private static AccessList BuildUnderGassedAccessList()
    {
        AccessList.Builder accessListBuilder = new();
        accessListBuilder.AddAddress(TestItem.AddressC);
        for (int i = 0; i < 10; i++)
        {
            accessListBuilder.AddStorage((UInt256)i);
        }

        return accessListBuilder.Build();
    }

    [Test]
    public void Returns_blob_candidates_when_filter_throws()
    {
        LightTransaction first = new(Build.A.Transaction.WithShardBlobTxTypeAndFields(2, spec: Osaka.Instance).WithNonce(0).MempoolTestObject);
        LightTransaction second = new(Build.A.Transaction.WithShardBlobTxTypeAndFields(2, spec: Osaka.Instance).WithNonce(1).MempoolTestObject);
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            [TestItem.AddressA] = [first, second]
        }, isRevalidated: true);
        txPool.SupportsBlobs.Returns(true);
        MempoolTransaction[] expected = null!;
        ITxFilterPipeline filter = Substitute.For<ITxFilterPipeline>();
        filter.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>())
            .Returns(call =>
            {
                if (ReferenceEquals(call.Arg<Transaction>(), first)) return true;
                Assert.That(expected[0].Transaction, Is.SameAs(first));
                throw new InvalidOperationException();
            });
        OverridableReleaseSpec spec = new(Osaka.Instance) { MaxBlobCount = 32 };
        TestSingleReleaseSpecProvider specProvider = new(spec);
        TxPoolTxSource source = new(txPool, specProvider, new TransactionComparerProvider(specProvider, Build.A.BlockTree().TestObject),
            LimboLogs.Instance, filter, new BlocksConfig(), CreateSpecChangeTxValidator(specProvider));
        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader target = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;
        System.Buffers.ArrayPool<MempoolTransaction> pool = System.Buffers.ArrayPool<MempoolTransaction>.Shared;
        expected = pool.Rent(16);
        pool.Return(expected, clearArray: true);

        Assert.Throws<InvalidOperationException>(() => source.GetTransactions(parent, target, long.MaxValue).ToArray());
        MempoolTransaction[] actual = pool.Rent(16);
        try
        {
            Assert.That(actual, Is.SameAs(expected));
        }
        finally
        {
            pool.Return(actual, clearArray: true);
        }
    }

    private static ITxValidator CreateSpecChangeTxValidator(ISpecProvider specProvider) =>
        new SpecChangeTxValidator(specProvider.ChainId);

    private static void SetPendingForProduction(
        ITxPool txPool,
        IDictionary<AddressAsKey, MempoolTransaction[]>? transactions = null,
        IDictionary<AddressAsKey, MempoolTransaction[]>? blobTransactions = null,
        bool isRevalidated = false) =>
        txPool.GetPendingForProduction(Arg.Any<BlockHeader>(), Arg.Any<bool>(), Arg.Any<UInt256>())
            .Returns(new PendingTransactionsView(
                transactions ?? new Dictionary<AddressAsKey, MempoolTransaction[]>(),
                blobTransactions ?? new Dictionary<AddressAsKey, MempoolTransaction[]>(),
                isRevalidated));

    [TestCaseSource(nameof(BlobTransactionsWithBlobGasLimitPerBlockCombinations))]
    public void GetTransactions_should_respect_customizable_blob_gas_limit(int[] blobCountPerTx, ulong customMaxBlobGasPerBlock, int? customBlobLimit)
    {
        TestSingleReleaseSpecProvider specProvider = new(Cancun.Instance);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);

        ITxPool txPool = Substitute.For<ITxPool>();
        Dictionary<AddressAsKey, MempoolTransaction> transactionsWithBlobs = blobCountPerTx
            .Select((blobsCount, index) => (blobCount: blobsCount, index))
            .ToDictionary(
                pair => new AddressAsKey(new Address(new byte[19].Concat(new[] { (byte)pair.index }).ToArray())),
                pair => Build.A.Transaction.WithShardBlobTxTypeAndFields(pair.blobCount).WithHash(TestItem.Keccaks[pair.index]).MempoolTestObject);
        txPool.GetPendingTransactions().Returns([]);
        SetPendingForProduction(txPool, blobTransactions: transactionsWithBlobs.ToDictionary(
            pair => pair.Key,
            pair => new MempoolTransaction[] { new LightTransaction(pair.Value) }));
        txPool.TryGetPendingBlobTransaction(Arg.Any<Hash256>(), out Arg.Any<MempoolTransaction?>())
            .Returns(callInfo =>
            {
                callInfo[1] = transactionsWithBlobs.Values.Single(tx => tx.Hash == callInfo.ArgAt<Hash256>(0));
                return true;
            });

        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);

        TxPoolTxSource transactionSelector = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance, txFilterPipeline, new BlocksConfig { SecondsPerSlot = 12, BlockProductionBlobLimit = customBlobLimit }, CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;
        IEnumerable<Transaction> txs = transactionSelector.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction);
        ulong blobsCount = txs.Aggregate(0UL, (sum, tx) => sum + (ulong)tx.GetBlobCount());

        Assert.That(blobsCount, Is.LessThanOrEqualTo((ulong)Cancun.Instance.MaxProductionBlobCount(customBlobLimit)));
    }

    public static IEnumerable<TestCaseData> BlobTransactionsWithBlobGasLimitPerBlockCombinations()
    {
        int?[] customBlobLimits = [null, 0, 1, 2, 3, 5, 500];
        foreach ((int[] blobCountPerTx, ulong customMaxBlobGasPerBlock) in BlobTransactionsWithBlobGasLimitPerBlock())
        {
            foreach (int? customBlobLimit in customBlobLimits)
            {
                yield return new TestCaseData(blobCountPerTx, customMaxBlobGasPerBlock, customBlobLimit);
            }
        }
    }

    public static IEnumerable<(int[], ulong)> BlobTransactionsWithBlobGasLimitPerBlock()
    {
        yield return ([1, 2, 4], Eip4844Constants.GasPerBlob * 6);
        yield return ([1, 2, 6], Eip4844Constants.GasPerBlob * 6);
        yield return ([1, 6], Eip4844Constants.GasPerBlob * 6);
        yield return ([6, 1, 5], Eip4844Constants.GasPerBlob * 6);
        yield return ([1, 2], Eip4844Constants.GasPerBlob * 2);
        yield return ([1, 1], Eip4844Constants.GasPerBlob * 2);
        yield return ([2, 1], Eip4844Constants.GasPerBlob * 2);
        yield return ([2, 2], Eip4844Constants.GasPerBlob * 2);
        yield return ([3], Eip4844Constants.GasPerBlob * 2);
    }

    [TestCaseSource(nameof(MaxProductionBlobCountTests))]
    public ulong MaxProductionBlobCount_calculation(IReleaseSpec spec, int? customBlobLimit) => spec.MaxProductionBlobCount(customBlobLimit);

    public static IEnumerable<TestCaseData> MaxProductionBlobCountTests()
    {
        yield return new TestCaseData(Cancun.Instance, null).Returns(Cancun.Instance.MaxBlobCount);
        yield return new TestCaseData(Prague.Instance, null).Returns(Prague.Instance.MaxBlobCount);
        yield return new TestCaseData(BPO1.Instance, null).Returns(BPO1.Instance.MaxBlobCount);
        yield return new TestCaseData(BPO2.Instance, null).Returns(BPO2.Instance.MaxBlobCount);

        yield return new TestCaseData(Prague.Instance, -1).Returns(Prague.Instance.MaxBlobCount);
        yield return new TestCaseData(Prague.Instance, 0).Returns(0ul);
        yield return new TestCaseData(BPO1.Instance, 5).Returns(5ul);
        yield return new TestCaseData(BPO2.Instance, 500_000).Returns(BPO2.Instance.MaxBlobCount);
    }

    [Test]
    public void GetTransactions_should_order_blob_txs_before_regular_txs_when_blob_has_higher_priority()
    {
        TestSingleReleaseSpecProvider specProvider = new(Cancun.Instance);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);

        // Create a high-priority blob tx (high gas price)
        MempoolTransaction highPriorityBlobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields()
            .WithMaxFeePerGas(1000.GWei)
            .WithMaxPriorityFeePerGas(500.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .MempoolTestObject;

        // Create a lower-priority regular tx (lower gas price)
        Transaction lowerPriorityRegularTx = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithMaxFeePerGas(100.GWei)
            .WithMaxPriorityFeePerGas(50.GWei)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .TestObject;

        // Verify comparer semantics: higher priority tx should compare as "less than" (negative result)
        IComparer<MempoolTransaction> comparer = transactionComparerProvider.GetDefaultProducerComparer(
            new BlockPreparationContext(UInt256.Zero, 1));
        int compareResult = comparer.Compare(highPriorityBlobTx.Transaction, lowerPriorityRegularTx);
        Assert.That(compareResult, Is.EqualTo(TxComparisonResult.XFirst), "Higher priority transaction should compare as XFirst (negative)");

        // Setup mocks
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool,
            new Dictionary<AddressAsKey, MempoolTransaction[]> { { TestItem.AddressB, [lowerPriorityRegularTx] } },
            new Dictionary<AddressAsKey, MempoolTransaction[]> { { TestItem.AddressA, [new LightTransaction(highPriorityBlobTx)] } });
        txPool.TryGetPendingBlobTransaction(Arg.Is<Hash256>(h => h == highPriorityBlobTx.Hash), out Arg.Any<MempoolTransaction?>())
            .Returns(x =>
            {
                x[1] = highPriorityBlobTx;
                return true;
            });
        txPool.SupportsBlobs.Returns(true);

        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);

        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig { SecondsPerSlot = 12 }, CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;

        // Act
        IEnumerable<Transaction> selection = txSource.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction);
        Assert.That(selection.Take(1), Is.EqualTo(new[] { highPriorityBlobTx.Transaction }).UsingTransactionComparer());
        Transaction[] result = selection.ToArray();

        // Assert: High priority blob tx should come BEFORE lower priority regular tx
        Assert.That(result, Is.EqualTo(new[] { highPriorityBlobTx.Transaction, lowerPriorityRegularTx }).UsingTransactionComparer());
    }

    [Test]
    public void GetTransactions_scores_a_blob_tx_by_the_gas_its_last_execution_measured()
    {
        TestSingleReleaseSpecProvider specProvider = new(Cancun.Instance);
        // Four blobs each, so only one of the two fits a Cancun block and the knapsack scores them by premium * gas.
        MempoolTransaction BlobTx(PrivateKey key, UInt256 premium) => Build.A.Transaction
            .WithShardBlobTxTypeAndFields(4)
            .WithMaxFeePerGas(1000.GWei)
            .WithMaxPriorityFeePerGas(premium)
            .WithGasLimit(100_000)
            .SignedAndResolved(key)
            .MempoolTestObject;
        MempoolTransaction overEstimated = BlobTx(TestItem.PrivateKeyA, 2.GWei);
        MempoolTransaction exact = BlobTx(TestItem.PrivateKeyB, 1.GWei);
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            { TestItem.AddressA, [new LightTransaction(overEstimated)] },
            { TestItem.AddressB, [new LightTransaction(exact)] },
        });
        foreach (MempoolTransaction blobTx in new[] { overEstimated, exact })
        {
            txPool.TryGetPendingBlobTransaction(Arg.Is<Hash256>(h => h == blobTx.Hash), out Arg.Any<MempoolTransaction?>())
                .Returns(x =>
                {
                    x[1] = blobTx;
                    return true;
                });
        }
        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource txSource = new(txPool, specProvider, new TransactionComparerProvider(specProvider, Build.A.BlockTree().TestObject),
            LimboLogs.Instance, txFilterPipeline, new BlocksConfig { SecondsPerSlot = 12 }, CreateSpecChangeTxValidator(specProvider));

        (Hash256? Hash, bool Stable)[] ProduceBlock()
        {
            BlockHeader target = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;
            BlockMarginalWatermark watermark = new(target, Cancun.Instance, new BlocksConfig());
            List<(Hash256?, bool)> built = [];
            foreach (MempoolTransaction tx in txSource.GetTransactions(Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject,
                target, long.MaxValue, false, watermark))
            {
                tx.Transaction.SpentGas = ReferenceEquals(tx, overEstimated) ? 20_000UL : 80_000UL;
                built.Add((tx.Hash, watermark.HasStableGasEstimate(tx.Transaction, tx.GasLimit, false)));
            }
            return [.. built];
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ProduceBlock(), Is.EqualTo(new[] { (overEstimated.Hash, false) }), "its gas limit outscores the other");
            Assert.That(ProduceBlock(), Is.EqualTo(new[] { (exact.Hash, false) }), "the gas it measured no longer does");
            Assert.That(ProduceBlock(), Is.EqualTo(new[] { (exact.Hash, true) }), "the light record now scores the measured contract call");
        }
    }

    [TestCase(63, TestName = "Fee above 64 bits")]
    [TestCase(64, TestName = "Premium above 64 bits")]
    [TestCase(255, TestName = "Premium at 256 bits")]
    public void GetTransactions_selects_the_blob_tx_with_the_highest_fee_when_its_fee_exceeds_64_bits(int premiumShift) =>
        AssertBlobSelection(UInt256.One << premiumShift, 1.GWei, expectSecond: false);

    [Test]
    public void GetTransactions_saturates_the_sum_when_both_blob_fees_fit_individually() =>
        AssertBlobSelection(UInt256.MaxValue / 28_000 + 1, UInt256.MaxValue / 42_000 + 1, expectSecond: true);

    private static void AssertBlobSelection(UInt256 highestPremium, UInt256 secondPremium, bool expectSecond)
    {
        TestSingleReleaseSpecProvider specProvider = new(Cancun.Instance);
        static MempoolTransaction BlobTx(PrivateKey key, int blobCount, UInt256 premium) => Build.A.Transaction
            .WithShardBlobTxTypeAndFields(blobCount)
            .WithMaxFeePerGas(premium)
            .WithMaxPriorityFeePerGas(premium)
            .WithGasLimit(21_000)
            .SignedAndResolved(key)
            .MempoolTestObject;
        MempoolTransaction highest = BlobTx(TestItem.PrivateKeyA, 2, highestPremium);
        MempoolTransaction[] others = [BlobTx(TestItem.PrivateKeyB, 3, secondPremium), BlobTx(TestItem.PrivateKeyC, 3, 1.GWei)];
        Dictionary<ValueHash256, MempoolTransaction> fullTransactions = new()
        {
            [highest.Hash!.ValueHash256] = highest,
            [others[0].Hash!.ValueHash256] = others[0],
            [others[1].Hash!.ValueHash256] = others[1],
        };
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            [TestItem.AddressA] = [new LightTransaction(highest)],
            [TestItem.AddressB] = [new LightTransaction(others[0])],
            [TestItem.AddressC] = [new LightTransaction(others[1])],
        });
        txPool.TryGetPendingBlobTransaction(Arg.Any<Hash256>(), out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                bool found = fullTransactions.TryGetValue(call.ArgAt<Hash256>(0).ValueHash256, out MempoolTransaction? transaction);
                call[1] = transaction;
                return found;
            });
        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource txSource = new(txPool, specProvider, new TransactionComparerProvider(specProvider, Build.A.BlockTree().TestObject),
            LimboLogs.Instance, txFilterPipeline, new BlocksConfig { SecondsPerSlot = 12 }, CreateSpecChangeTxValidator(specProvider));
        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;

        Hash256?[] selected = [.. txSource.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Hash)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Has.Length.EqualTo(2), "2 + 3 of the 8 pending blobs fit the 6 slots");
            Assert.That(selected, Does.Contain(highest.Hash), "the transaction with the highest fee is always worth its slots");
            if (expectSecond) Assert.That(selected, Does.Contain(others[0].Hash));
        }
    }

    // A blob-carrying frame tx routed to the blob pool is metered against the block blob budget like a
    // type-3 tx. Source selection only — this does not assert end-to-end producibility.
    [TestCase(3, 6, true)]
    [TestCase(3, 2, false)]
    public void GetTransactions_meters_blob_carrying_frame_tx_against_blob_budget(int blobCount, int blobLimit, bool expectSelected)
    {
        TestSingleReleaseSpecProvider specProvider = new(Eip8141Prototype.Instance);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);

        MempoolTransaction frameBlobTx = BuildFrameBlobTxWithSidecar(senderByte: 1, blobCount: blobCount);

        ITxPool txPool = Substitute.For<ITxPool>();
        txPool.GetPendingTransactions().Returns([]);
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]> { { frameBlobTx.Transaction.SenderAddress!, [new LightTransaction(frameBlobTx)] } });
        txPool.TryGetPendingBlobTransaction(frameBlobTx.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(callInfo =>
            {
                callInfo[1] = frameBlobTx;
                return true;
            });
        txPool.SupportsBlobs.Returns(true);

        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);

        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig { SecondsPerSlot = 12, BlockProductionBlobLimit = blobLimit },
            CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).TestObject;
        Transaction[] result = txSource.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        ulong selectedBlobs = 0;
        foreach (Transaction selected in result)
        {
            selectedBlobs += (ulong)selected.GetBlobCount();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Contains(frameBlobTx.Transaction), Is.EqualTo(expectSelected));
            Assert.That(selectedBlobs, Is.EqualTo(expectSelected ? (ulong)blobCount : 0UL));
            Assert.That(selectedBlobs, Is.LessThanOrEqualTo((ulong)Eip8141Prototype.Instance.MaxProductionBlobCount(blobLimit)));
        }
    }

    private static MempoolTransaction BuildFrameBlobTxWithSidecar(byte senderByte, int blobCount)
    {
        byte[][] versionedHashes = new byte[blobCount][];
        byte[][] blobs = new byte[blobCount][];
        byte[][] commitments = new byte[blobCount][];
        byte[] proofs = [];
        for (int i = 0; i < blobCount; i++)
        {
            byte[] hash = new byte[Eip4844Constants.BytesPerBlobVersionedHash];
            hash[0] = KzgPolynomialCommitments.KzgBlobHashVersionV1;
            hash[1] = (byte)i;
            versionedHashes[i] = hash;
            // Non-empty so the sidecar reads as complete rather than locally sampled; the bytes are never verified here.
            blobs[i] = [1];
            commitments[i] = [];
        }

        byte[] senderBytes = new byte[Address.Size];
        senderBytes[^1] = senderByte;

        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            SenderAddress = new Address(senderBytes),
            Nonce = 0,
            GasLimit = 1_000_000,
            GasPrice = 1,
            MaxFee = 1.Ether,
            DecodedMaxFeePerGas = 100.GWei,
            Frames =
            [
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, default),
            ],
            BlobVersionedHashes = versionedHashes,
        };
        tx.Hash = tx.CalculateHash();
        return new MempoolTransaction(tx, new ShardBlobNetworkWrapper(blobs, commitments, proofs, Eip8141Prototype.Instance.BlobProofVersion));
    }

    // EIP-7999: the pool's per-gas view of a max_fee leaves out intrinsic gas, so it can clear the base fee while the
    // budget does not cover required_max_fee. Block building checks the budget execution checks.
    [Test]
    public void GetTransactions_selects_max_fee_frame_tx_only_when_it_covers_the_required_max_fee([Values] bool blobs, [Values] bool coversBudget)
    {
        MempoolTransaction tx = BuildMaxFeeFrameTx(blobs, coversBudget, out UInt256 baseFee);
        ITxPool txPool = Substitute.For<ITxPool>();
        Dictionary<AddressAsKey, MempoolTransaction[]> pending = new() { { tx.Transaction.SenderAddress!, [blobs ? new LightTransaction(tx) : tx.Transaction] } };
        SetPendingForProduction(txPool, transactions: blobs ? null : pending, blobTransactions: blobs ? pending : null);
        txPool.TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(callInfo =>
            {
                callInfo[1] = tx;
                return true;
            });

        Transaction[] result = GetMaxFeeFrameTxSelection(txPool);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.Transaction.CanPayBaseFee(baseFee), Is.True, "the per-gas view clears the base fee either way");
            Assert.That(result.Contains(tx.Transaction), Is.EqualTo(coversBudget));
        }
    }

    // Remote blob records remain frameless after revalidation. Check the full budget before reserving a blob slot.
    [Test]
    public void GetTransactions_checks_the_required_max_fee_of_a_revalidated_light_blob_record([Values] bool coversBudget, [Values] bool recordsMaxGas)
    {
        MempoolTransaction tx = BuildMaxFeeFrameTx(blobs: true, coversBudget, out UInt256 baseFee);
        MempoolTransaction laterTx = BuildMaxFeeFrameTx(blobs: true, coversBudget: true, out _);
        laterTx.Transaction.SenderAddress = TestItem.AddressB;
        laterTx.Transaction.GasPrice = 0;
        laterTx.Transaction.Hash = laterTx.Transaction.CalculateHash();
        LightTransaction lightTx = new(tx);
        MempoolTransaction lightRecord = lightTx;
        if (recordsMaxGas)
        {
            FrameTxValidation.TryCalculateGasBudget(tx.Transaction, BogotaFrames, out _, out _, out ulong maxGas);
            lightRecord.FrameMaxGas = maxGas;
        }

        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool,
            blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
            {
                { tx.Transaction.SenderAddress!, [lightRecord] },
                { laterTx.Transaction.SenderAddress!, [new LightTransaction(laterTx)] }
            },
            isRevalidated: true);
        foreach (MempoolTransaction fullTx in new[] { tx, laterTx })
        {
            txPool.TryGetPendingBlobTransaction(fullTx.Hash!, out Arg.Any<MempoolTransaction?>())
                .Returns(callInfo =>
                {
                    callInfo[1] = fullTx;
                    return true;
                });
        }

        Transaction[] result = GetMaxFeeFrameTxSelection(txPool, blobLimit: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lightTx.Frames, Is.Null, "remote blob records do not retain frames");
            Assert.That(FrameTxValidation.CoversRequiredMaxFee(lightTx, BogotaFrames, baseFee, UInt256.Zero), Is.True,
                "the light record's lower bound passes readiness even when the full budget is short");
            Assert.That(result, Is.EqualTo(new[] { coversBudget ? tx.Transaction : laterTx.Transaction }),
                "a budget-short remote blob must leave the only blob slot available for the later valid transaction");
        }

        // The recorded max_gas declines a short budget before its body is loaded, so it spends no rejected read.
        txPool.Received(recordsMaxGas && !coversBudget ? 0 : 1).TryGetPendingBlobTransaction(tx.Hash!, out Arg.Any<MempoolTransaction?>());
    }

    private static readonly OverridableReleaseSpec BogotaFrames = new(Bogota.Instance) { IsEip8141Enabled = true };
    private static readonly BlockHeader MaxFeeParent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).WithBaseFee(1.GWei).TestObject;

    /// <summary>A max_fee frame tx one wei short of <c>required_max_fee</c> at <see cref="MaxFeeParent"/>'s child, or exactly at it.</summary>
    private static MempoolTransaction BuildMaxFeeFrameTx(bool blobs, bool coversBudget, out UInt256 baseFee)
    {
        baseFee = BaseFeeCalculator.Calculate(MaxFeeParent, BogotaFrames);
        BlobGasCalculator.TryCalculateFeePerBlobGas(0, BogotaFrames.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas);

        MempoolTransaction mempoolTx = BuildFrameBlobTxWithSidecar(senderByte: 1, blobCount: blobs ? 1 : 0);
        Transaction tx = mempoolTx.Transaction;
        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
        FrameTxValidation.TryCalculateGasBudget(tx, BogotaFrames, out _, out _, out ulong maxGas);
        UInt256 requiredMaxFee = (UInt256)maxGas * baseFee + (UInt256)tx.GetBlobGas() * feePerBlobGas;
        UInt256 maxFee = coversBudget ? requiredMaxFee : requiredMaxFee - 1;
        tx.MaxFee = maxFee;
        tx.DecodedMaxFeePerGas = FrameTxValidation.ImpliedMaxFeePerGas(maxFee, tx.GasLimit);
        tx.Hash = tx.CalculateHash();
        return blobs ? mempoolTx : tx;
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    public void Full_frame_fee_rejection_requires_acceptance_of_the_same_nonce(bool hasList, bool sameNonce, bool accepted)
    {
        MempoolTransaction head = BuildMaxFeeFrameTx(blobs: true, coversBudget: false, out _);
        MempoolTransaction next = BuildMaxFeeFrameTx(blobs: true, coversBudget: true, out _);
        next.Transaction.Nonce = 1;
        next.Transaction.Hash = next.Transaction.CalculateHash();
        ITxPool pool = Substitute.For<ITxPool>();
        SetPendingForProduction(pool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            [head.SenderAddress!] = [new LightTransaction(head), new LightTransaction(next)]
        }, isRevalidated: true);
        pool.TryGetPendingBlobTransaction(head.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(call => { call[1] = head; return true; });
        pool.TryGetPendingBlobTransaction(next.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(call => { call[1] = next; return true; });

        Address sender = head.SenderAddress ?? throw new AssertionException("Missing sender.");
        Transaction[] result = GetMaxFeeFrameTxSelection(pool, hasList ? sender : null, sameNonce ? head.Nonce : head.Nonce + 1, accepted);

        pool.Received(sameNonce && accepted ? 0 : 1).TryGetPendingBlobTransaction(head.Hash!, out Arg.Any<MempoolTransaction?>());
        Assert.That(result, Is.EqualTo(sameNonce && accepted ? new[] { next.Transaction } : Array.Empty<Transaction>()).UsingTransactionComparer());
    }

    private static Transaction[] GetMaxFeeFrameTxSelection(ITxPool txPool, Address? sender = null, ulong nonce = 0, bool accepted = false, int? blobLimit = null)
    {
        TestSingleReleaseSpecProvider specProvider = new(BogotaFrames);
        txPool.SupportsBlobs.Returns(true);
        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource txSource = new(txPool, specProvider, new TransactionComparerProvider(specProvider, Build.A.BlockTree().TestObject),
            LimboLogs.Instance, txFilterPipeline, new BlocksConfig { SecondsPerSlot = 12, BlockProductionBlobLimit = blobLimit }, CreateSpecChangeTxValidator(specProvider));

        BlockHeader target = Build.A.BlockHeader.WithNumber(1).TestObject;
        if (sender is null) return txSource.GetTransactions(MaxFeeParent, target, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        IInclusionListTxSource list = Substitute.For<IInclusionListTxSource>();
        PayloadAttributes attributes = new() { InclusionListTransactions = [[1]] };
        MempoolTransaction entry = Build.A.Transaction.WithNonce(nonce).TestObject;
        entry.SenderAddress = sender;
        list.GetTransactions(MaxFeeParent, target, long.MaxValue, attributes).Returns(new[] { entry });
        CompositeTxSource composite = new(list, txSource);
        CompositeTxSource.InclusionListCandidates candidates = (CompositeTxSource.InclusionListCandidates)composite.GetTransactions(MaxFeeParent, target, long.MaxValue, attributes);
        CompositeTxSource.InclusionListSelection selection = new();
        using IEnumerator<MempoolTransaction> iterator = candidates.Enumerate(selection).GetEnumerator();
        Assert.That(iterator.MoveNext(), Is.True);
        if (accepted) selection.Record(iterator.Current.Transaction);
        List<Transaction> results = [];
        while (iterator.MoveNext()) results.Add(iterator.Current.Transaction);
        return results.ToArray();
    }

    [Test]
    public void GetTransactions_should_filter_transactions_that_are_under_gassed_for_next_fork()
    {
        TestSpecProvider specProvider = new(Osaka.Instance)
        {
            NextForkSpec = Amsterdam.Instance,
            ForkOnBlockNumber = 1
        };
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);

        Transaction underGassedTransaction = Build.A.Transaction
            .WithType(TxType.AccessList)
            .WithAccessList(BuildUnderGassedAccessList())
            .WithGasLimit(UnderGassedTransactionGasLimit)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            { new AddressAsKey(underGassedTransaction.SenderAddress!), [underGassedTransaction] }
        });

        ITxFilterPipeline txFilterPipeline = new TxFilterPipelineBuilder(LimboLogs.Instance)
            .WithHeadTxFilter()
            .Build;

        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig(), CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).TestObject;
        Transaction[] result = txSource.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void GetTransactions_should_use_injected_fork_sensitive_validator_when_pool_is_not_revalidated()
    {
        TestSingleReleaseSpecProvider specProvider = new(Osaka.Instance);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        Transaction transaction = Build.A.Transaction
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            { new AddressAsKey(transaction.SenderAddress!), [transaction] }
        });
        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        ITxValidator specChangeTxValidator = Substitute.For<ITxValidator>();
        specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>())
            .Returns(new ValidationResult("chain-specific rejection"));
        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig(), specChangeTxValidator);
        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).TestObject;

        Transaction[] result = txSource.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.Empty);
        specChangeTxValidator.Received(1).IsWellFormed(transaction, Osaka.Instance);
    }

    [Test]
    public void Default_pending_view_is_empty()
    {
        PendingTransactionsView view = default;
        IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> transactions = view.Transactions;
        IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> blobTransactions = view.BlobTransactions;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactions, Is.Empty);
            Assert.That(blobTransactions, Is.Empty);
        }
    }

    [TestCase(1, true)]
    [TestCase(10, true)]
    [TestCase(11, false)]
    public void GetTransactions_should_bound_resolved_rejections(int invalidBlobCount, bool expectValidBlob)
    {
        TestSpecProvider specProvider = new(Osaka.Instance)
        {
            NextForkSpec = Amsterdam.Instance,
            ForkOnBlockNumber = 1
        };
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);

        Transaction[] invalidBlobs = new Transaction[invalidBlobCount];
        Dictionary<AddressAsKey, MempoolTransaction[]> pendingBlobTransactions = [with(invalidBlobCount + 1)];
        Dictionary<ValueHash256, MempoolTransaction> fullBlobTransactions = [with(invalidBlobCount + 1)];
        for (int i = 0; i < invalidBlobs.Length; i++)
        {
            UInt256 fee = 2.GWei + (UInt256)(invalidBlobCount - i);
            MempoolTransaction invalidBlob = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Amsterdam.Instance)
                .WithAccessList(BuildUnderGassedAccessList())
                .WithGasLimit(UnderGassedTransactionGasLimit)
                .WithMaxFeePerGas(fee)
                .WithMaxPriorityFeePerGas(fee)
                .SignedAndResolved(TestItem.PrivateKeys[i])
                .MempoolTestObject;
            invalidBlobs[i] = invalidBlob.Transaction;
            pendingBlobTransactions[new AddressAsKey(invalidBlob.SenderAddress!)] = [new LightTransaction(invalidBlob)];
            fullBlobTransactions[invalidBlob.Hash!.ValueHash256] = invalidBlob;
        }

        MempoolTransaction validBlobInMempoolForm = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Amsterdam.Instance)
            .WithAccessList(BuildUnderGassedAccessList())
            .WithGasLimit(100_000)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .SignedAndResolved(TestItem.PrivateKeys[invalidBlobCount])
            .MempoolTestObject;
        Transaction validBlob = validBlobInMempoolForm.Transaction;
        pendingBlobTransactions[new AddressAsKey(validBlob.SenderAddress!)] = [new LightTransaction(validBlobInMempoolForm)];
        fullBlobTransactions[validBlob.Hash!.ValueHash256] = validBlobInMempoolForm;

        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: pendingBlobTransactions);
        txPool.TryGetPendingBlobTransaction(Arg.Any<Hash256>(), out Arg.Any<MempoolTransaction?>())
            .Returns(callInfo =>
            {
                bool found = fullBlobTransactions.TryGetValue(
                    callInfo.ArgAt<Hash256>(0).ValueHash256,
                    out MempoolTransaction? fullBlobTransaction);
                callInfo[1] = fullBlobTransaction;
                return found;
            });
        txPool.SupportsBlobs.Returns(true);

        ITxFilterPipeline realTxFilterPipeline = new TxFilterPipelineBuilder(LimboLogs.Instance)
            .WithHeadTxFilter()
            .Build;
        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(callInfo =>
            realTxFilterPipeline.Execute(callInfo.ArgAt<Transaction>(0), callInfo.ArgAt<TxFilterContext>(1)));

        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig { BlockProductionBlobLimit = 1 }, CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;

        Transaction[] result = txSource.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        Transaction[] expected = expectValidBlob ? [validBlob] : [];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(expected).UsingTransactionComparer());
            txPool.Received(expectValidBlob ? 1 : 0).TryGetPendingBlobTransaction(validBlob.Hash!, out Arg.Any<MempoolTransaction?>());
            txFilterPipeline.DidNotReceive().Execute(validBlob, Arg.Any<TxFilterContext>());
        }

        for (int i = 0; i < invalidBlobs.Length; i++)
        {
            txPool.Received(1).TryGetPendingBlobTransaction(invalidBlobs[i].Hash!, out Arg.Any<MempoolTransaction?>());
            txFilterPipeline.DidNotReceive().Execute(invalidBlobs[i], Arg.Any<TxFilterContext>());
        }
    }

    [TestCase(26)]
    public void GetTransactions_should_skip_light_rejections_without_resolving_them(int invalidBlobCount)
    {
        TestSpecProvider specProvider = new(Osaka.Instance)
        {
            NextForkSpec = Amsterdam.Instance,
            ForkOnBlockNumber = 1
        };
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        MempoolTransaction validBlob = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Amsterdam.Instance)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .SignedAndResolved(TestItem.PrivateKeys[invalidBlobCount])
            .MempoolTestObject;
        Dictionary<AddressAsKey, MempoolTransaction[]> pendingBlobTransactions = [with(invalidBlobCount + 1)];
        LightTransaction[] invalidBlobs = new LightTransaction[invalidBlobCount];
        for (int i = 0; i < invalidBlobs.Length; i++)
        {
            LightTransaction invalidBlob = new(validBlob)
            {
                Hash = TestItem.Keccaks[i],
                SenderAddress = TestItem.Addresses[i],
                GasPrice = 2.GWei,
                DecodedMaxFeePerGas = 2.GWei,
                ProofVersion = ProofVersion.V0
            };
            invalidBlobs[i] = invalidBlob;
            pendingBlobTransactions[new AddressAsKey(invalidBlob.SenderAddress)] = [new MempoolTransaction(invalidBlob, null) { GasBottleneck = 2.GWei }];
        }

        pendingBlobTransactions[new AddressAsKey(validBlob.SenderAddress!)] = [new LightTransaction(validBlob)];
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: pendingBlobTransactions);
        txPool.TryGetPendingBlobTransaction(validBlob.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(callInfo =>
            {
                callInfo[1] = validBlob;
                return true;
            });
        txPool.SupportsBlobs.Returns(true);
        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig { BlockProductionBlobLimit = 1 }, CreateSpecChangeTxValidator(specProvider));
        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;

        Transaction[] result = txSource.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.EqualTo(new[] { validBlob.Transaction }).UsingTransactionComparer());
        txPool.Received(1).TryGetPendingBlobTransaction(validBlob.Hash!, out Arg.Any<MempoolTransaction?>());
        for (int i = 0; i < invalidBlobs.Length; i++)
        {
            txPool.DidNotReceive().TryGetPendingBlobTransaction(invalidBlobs[i].Hash!, out Arg.Any<MempoolTransaction?>());
        }
    }

    [Test]
    public void GetTransactions_should_skip_full_fork_validation_when_pool_is_safe_for_target_block()
    {
        TestSingleReleaseSpecProvider specProvider = new(Cancun.Instance);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields()
            .WithMaxFeePerGas(2.GWei)
            .WithMaxPriorityFeePerGas(2.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .MempoolTestObject;
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            { new AddressAsKey(blobTx.SenderAddress!), [new LightTransaction(blobTx)] }
        }, isRevalidated: true);
        txPool.TryGetPendingBlobTransaction(Arg.Is<Hash256>(h => h == blobTx.Hash), out Arg.Any<MempoolTransaction?>())
            .Returns(x =>
            {
                x[1] = blobTx;
                return true;
            });
        txPool.SupportsBlobs.Returns(true);

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;

        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);

        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig(), CreateSpecChangeTxValidator(specProvider));

        Transaction[] result = txSource.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(new[] { blobTx.Transaction }).UsingTransactionComparer());
        }

        txPool.Received(1).GetPendingForProduction(targetBlock, Arg.Any<bool>(), Arg.Any<UInt256>());
        txFilterPipeline.DidNotReceive().Execute(blobTx.Transaction, Arg.Any<TxFilterContext>());
    }

    [Test]
    public void GetTransactions_should_limit_sender_by_execution_reservation_under_eip8037([Values] bool eip8037)
    {
        const ulong BlockGasLimit = 60_000_000;
        IReleaseSpec spec = eip8037 ? Amsterdam.Instance : Amsterdam.NoEip8037Instance;
        TestSingleReleaseSpecProvider specProvider = new(spec);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        Transaction[] transactions = new ulong[] { 16_000_000, 16_000_000, 30_000_000, 100_000 }
            .Select((gasLimit, nonce) => Build.A.Transaction
                .WithNonce((ulong)nonce)
                .WithGasLimit(gasLimit)
                .WithGasPrice(2.GWei)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject)
            .ToArray();
        // The first two ran in an earlier build and used their whole gas limit, so they count at it.
        transactions[0].BlockGasUsed = transactions[1].BlockGasUsed = 16_000_000;
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            { new AddressAsKey(TestItem.AddressA), [.. transactions] }
        }, isRevalidated: true);

        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig(), CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithGasLimit(BlockGasLimit).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithGasLimit(BlockGasLimit).TestObject;
        Transaction[] result = txSource.GetTransactions(parent, targetBlock, BlockGasLimit).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.EqualTo(eip8037 ? transactions : transactions[..2]));
    }

    [Test]
    public void GetTransactions_should_count_a_transaction_that_has_not_run_at_its_base_cost_against_later_nonces([Values] bool eip8037)
    {
        const ulong BlockGasLimit = 4_000_000;
        IReleaseSpec spec = eip8037 ? Amsterdam.Instance : Osaka.Instance;
        TestSingleReleaseSpecProvider specProvider = new(spec);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        // Ten transfers whose gas limits add up to 10M: each must fit at its 1M limit, none has run yet.
        Transaction[] transactions = Enumerable.Range(0, 10)
            .Select(nonce => Build.A.Transaction
                .WithNonce((ulong)nonce)
                .WithGasLimit(1_000_000)
                .WithGasPrice(2.GWei)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject)
            .ToArray();
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            { new AddressAsKey(TestItem.AddressA), [.. transactions] }
        }, isRevalidated: true);

        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig(), CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithGasLimit(BlockGasLimit).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithGasLimit(BlockGasLimit).TestObject;
        Transaction[] result = txSource.GetTransactions(parent, targetBlock, BlockGasLimit).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.EqualTo(transactions));
    }

    [Test]
    public void Ordering_counts_what_a_transaction_used_in_an_earlier_build_against_later_nonces(
        [Values(0UL, 21_000UL, 900_000UL, 1_000_000UL)] ulong usedGas,
        [Values] bool eip8037)
    {
        // Zero leaves BlockGasUsed unset: the transaction has not run.
        Transaction[] transactions = Enumerable.Range(0, 10)
            .Select(nonce => new Transaction
            {
                SenderAddress = TestItem.AddressA,
                Nonce = (ulong)nonce,
                GasLimit = 1_000_000,
                BlockGasUsed = usedGas
            })
            .ToArray();
        Dictionary<AddressAsKey, MempoolTransaction[]> buckets = new() { [TestItem.AddressA] = [.. transactions] };
        IComparer<MempoolTransaction> comparer = Comparer<Transaction>.Create((x, y) => y.GasPrice.CompareTo(x.GasPrice)).ForMempool();

        Transaction[] selected = TxPoolTxSource.Order(buckets, comparer, _ => true, 4_000_000UL,
            eip8037 ? Amsterdam.Instance : Osaka.Instance).Select(static tx => tx.Transaction).ToArray();

        int expected = usedGas switch { 900_000 or 1_000_000 => 4, _ => 10 };
        Assert.That(selected, Is.EqualTo(transactions[..expected]));
    }

    [Test]
    public void Ordering_counts_a_frame_transaction_that_has_not_run_at_its_intrinsic_cost_against_later_nonces()
    {
        Transaction[] transactions = Enumerable.Range(0, 10)
            .Select(nonce =>
            {
                TxFrame[] frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, 1_000_000, 0, UInt256.Zero, default)];
                return new Transaction
                {
                    Type = TxType.FrameTx,
                    ChainId = 1,
                    Nonce = (ulong)nonce,
                    SenderAddress = TestItem.AddressA,
                    Frames = frames,
                    GasLimit = FrameTxValidation.TotalGasLimit(frames),
                    GasPrice = 1,
                    DecodedMaxFeePerGas = 1,
                };
            })
            .ToArray();
        Dictionary<AddressAsKey, MempoolTransaction[]> buckets = new() { [TestItem.AddressA] = [.. transactions] };
        IComparer<MempoolTransaction> comparer = Comparer<Transaction>.Create((x, y) => y.GasPrice.CompareTo(x.GasPrice)).ForMempool();

        Transaction[] selected = TxPoolTxSource.Order(buckets, comparer, _ => true, 4_000_000UL, Eip8141Prototype.Instance).Select(static tx => tx.Transaction).ToArray();

        Assert.That(selected, Is.EqualTo(transactions));
    }

    [Test]
    public void Ordering_counts_a_transaction_that_has_not_run_at_the_base_cost_of_its_fork_against_later_nonces([Values] bool eip2780)
    {
        // Each later nonce must fit at its 100,000 gas limit on top of the base costs of the earlier ones:
        // 21,000 each leaves room for four of them, 12,000 under EIP-2780 for seven.
        const ulong GasLimit = 100_000;
        Transaction[] transactions = Enumerable.Range(0, 10)
            .Select(nonce => new Transaction { SenderAddress = TestItem.AddressA, Nonce = (ulong)nonce, GasLimit = GasLimit })
            .ToArray();
        Dictionary<AddressAsKey, MempoolTransaction[]> buckets = new() { [TestItem.AddressA] = [.. transactions] };
        IComparer<MempoolTransaction> comparer = Comparer<Transaction>.Create((x, y) => y.GasPrice.CompareTo(x.GasPrice)).ForMempool();

        Transaction[] selected = TxPoolTxSource.Order(buckets, comparer, _ => true, GasLimit + 4 * GasCostOf.Transaction,
            eip2780 ? Amsterdam.Instance : Osaka.Instance).Select(static tx => tx.Transaction).ToArray();

        Assert.That(selected, Is.EqualTo(transactions[..(eip2780 ? 8 : 5)]));
    }

    [Test]
    public async Task First_build_includes_every_transaction_of_a_sender_whose_gas_limits_add_up_above_the_block_gas_limit([Values] bool eip8037)
    {
        const ulong BlockGasLimit = 4_000_000;
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(eip8037 ? Amsterdam.Instance : Osaka.Instance))
            .WithGenesisPostProcessor((genesis, _) => { genesis.Header.GasLimit = BlockGasLimit; }));
        Transaction[] transfers = Enumerable.Range(0, 10)
            .Select(nonce => Build.A.Transaction
                .WithNonce((ulong)nonce)
                .WithTo(TestItem.AddressD)
                .WithValue(UInt256.One)
                .WithGasLimit(1_000_000)
                .SignedAndResolved(TestItem.PrivateKeyB)
                .TestObject)
            .ToArray();

        // MayMissTx takes the first block built, so the transactions it leaves out are not picked up by a retry.
        Block block = await chain.AddBlock(TestBlockchainUtil.AddBlockFlags.MayMissTx, transfers);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Header.GasLimit, Is.EqualTo(BlockGasLimit));
            Assert.That(block.Transactions.Select(static tx => tx.Hash).ToArray(), Is.EqualTo(transfers.Select(static tx => tx.Hash).ToArray()));
        }
    }

    [Test]
    public void GetTransactions_prunes_an_underpriced_blob_chain_unless_its_nonces_are_independent([Values] bool keyedHead, [Values] bool unrelated)
    {
        IReleaseSpec spec = keyedHead ? Eip8250Prototype.Instance : Cancun.Instance;
        TestSingleReleaseSpecProvider specProvider = new(spec);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        MempoolTransaction next = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: spec)
            .WithMaxFeePerBlobGas(1)
            .WithNonce(1)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .MempoolTestObject;
        LightTransaction underpriced = new(keyedHead ? BuildFrameBlobTxWithSidecar(1, 1) : next)
        {
            Nonce = 0,
            SenderAddress = next.SenderAddress,
            NonceKeys = keyedHead ? [42] : null,
            MaxFeePerBlobGas = 0
        };

        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            [next.SenderAddress!] = [underpriced, new LightTransaction(next)]
        }, isRevalidated: true);
        txPool.TryGetPendingBlobTransaction(next.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(call => { call[1] = next; return true; });
        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource txSource = new(txPool, specProvider, transactionComparerProvider, LimboLogs.Instance,
            txFilterPipeline, new BlocksConfig(), CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;
        Transaction[] result = txSource.GetTransactions(parent, targetBlock, long.MaxValue, false, null, unrelated ? [(TestItem.AddressC, 0UL)] : null).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.EqualTo(keyedHead ? new[] { next.Transaction } : Array.Empty<Transaction>()).UsingTransactionComparer());
        if (!keyedHead)
        {
            txFilterPipeline.DidNotReceiveWithAnyArgs().Execute(default!, default);
            txPool.DidNotReceiveWithAnyArgs().TryGetPendingBlobTransaction(Arg.Any<Hash256>(), out _);
        }
    }

    [Test]
    public void GetTransactions_should_skip_sampled_blob_txs()
    {
        MempoolTransaction sparseBlobTx = CreateSparseBlobTransaction();

        MempoolTransaction[] result = SelectSingleBlobTransaction(sparseBlobTx);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void GetTransactions_should_include_reconstructed_blob_txs()
    {
        MempoolTransaction sparseBlobTx = CreateSparseBlobTransaction(new BlobCellMask((UInt128)ulong.MaxValue));
        ShardBlobNetworkWrapper sparseWrapper = sparseBlobTx.NetworkWrapper!;
#pragma warning disable NUnit2045 // Each state transition must succeed before the following operation or state check.
        Assert.That(BlobCellsHelper.ValidateCells(sparseWrapper), Is.True);
#pragma warning restore NUnit2045
        Assert.That(BlobCellsHelper.TryRecoverBlobsFromVerifiedCells(sparseWrapper, out ShardBlobNetworkWrapper recoveredWrapper), Is.True);
        sparseBlobTx = sparseBlobTx with { NetworkWrapper = recoveredWrapper };

        MempoolTransaction[] result = SelectSingleBlobTransaction(sparseBlobTx);

        Assert.That(result, Is.EqualTo(new[] { sparseBlobTx }).UsingMempoolTransactionComparer());
    }

    [Test]
    public void GetTransactions_should_not_let_sampled_tx_crowd_out_complete_tx()
    {
        TestSingleReleaseSpecProvider specProvider = new(Osaka.Instance);
        TransactionComparerProvider comparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        MempoolTransaction sampled = CreateSparseBlobTransaction();
        MempoolTransaction complete = Build.A.Transaction
            .WithSenderAddress(TestItem.AddressB)
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithMaxFeePerGas(100.GWei)
            .WithMaxPriorityFeePerGas(50.GWei)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .MempoolTestObject;
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            [TestItem.AddressA] = [new LightTransaction(sampled)],
            [TestItem.AddressB] = [new LightTransaction(complete)]
        }, isRevalidated: true);
        txPool.TryGetPendingBlobTransaction(complete.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                call[1] = complete;
                return true;
            });
        txPool.SupportsBlobs.Returns(true);
        ITxFilterPipeline filterPipeline = Substitute.For<ITxFilterPipeline>();
        filterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource source = new(
            txPool,
            specProvider,
            comparerProvider,
            LimboLogs.Instance,
            filterPipeline,
            new BlocksConfig { SecondsPerSlot = 12, BlockProductionBlobLimit = 1 },
            CreateSpecChangeTxValidator(specProvider));
        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;

        Transaction[] result = source.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.EqualTo(new[] { complete.Transaction }).UsingTransactionComparer());
    }

    [TestCase(true, 1, true, 0, true, true, true, TestName = "Covered cheap head does not hide the next bid")]
    [TestCase(true, 1, true, 0, true, true, TestName = "Included nonce leaves both slots free")]
    [TestCase(true, 1, false, 0, TestName = "One blob head")]
    [TestCase(true, 2, false, 0, TestName = "Two blob head")]
    [TestCase(false, 1, false, 0, TestName = "Missing head")]
    [TestCase(false, 1, false, 0, true, TestName = "Missing revalidated head")]
    [TestCase(true, 1, true, 0, TestName = "One blob head with inclusion list")]
    [TestCase(true, 2, true, 0, TestName = "Two blob head with inclusion list")]
    [TestCase(false, 1, true, 0, TestName = "Missing head with inclusion list")]
    [TestCase(true, 2, false, 64, TestName = "Premium above 64 bits in a nonce chain")]
    [TestCase(true, 2, false, 255, TestName = "Saturated prefix fee")]
    public void GetTransactions_respects_blob_nonce_dependencies_during_selection(bool headAvailable, int headBlobs, bool hasInclusionList, int shift, bool revalidated = false, bool covered = false, bool singleSlot = false)
    {
        UInt256 premium = singleSlot ? 10.GWei : shift == 0 ? 1000.GWei : UInt256.One << shift;
        TestSingleReleaseSpecProvider specProvider = new(Osaka.Instance);
        TransactionComparerProvider comparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        MempoolTransaction ready = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(headBlobs, spec: Osaka.Instance)
            .WithNonce(0UL)
            .WithMaxFeePerGas(premium)
            .WithMaxPriorityFeePerGas(premium)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .MempoolTestObject;
        MempoolTransaction next = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(singleSlot ? 1 : 3 - headBlobs, spec: Osaka.Instance)
            .WithNonce(1UL)
            .WithMaxFeePerGas(900.GWei)
            .WithMaxPriorityFeePerGas(900.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .MempoolTestObject;
        MempoolTransaction otherReady = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(singleSlot ? 1 : 2, spec: Osaka.Instance)
            .WithNonce(0UL)
            .WithMaxFeePerGas(800.GWei)
            .WithMaxPriorityFeePerGas(800.GWei)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .MempoolTestObject;
        Dictionary<ValueHash256, MempoolTransaction> fullTransactions = new()
        {
            [ready.Hash!.ValueHash256] = ready,
            [next.Hash!.ValueHash256] = next,
            [otherReady.Hash!.ValueHash256] = otherReady,
        };
        if (!headAvailable) fullTransactions.Remove(ready.Hash!.ValueHash256);

        if (covered) ready.Transaction.MaxFeePerBlobGas = 0;
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            [TestItem.AddressA] = [new LightTransaction(ready), new LightTransaction(next)],
            [TestItem.AddressB] = [new LightTransaction(otherReady)],
        }, isRevalidated: revalidated);
        txPool.TryGetPendingBlobTransaction(Arg.Any<Hash256>(), out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                bool found = fullTransactions.TryGetValue(call.ArgAt<Hash256>(0).ValueHash256, out MempoolTransaction? transaction);
                call[1] = transaction;
                return found;
            });
        txPool.SupportsBlobs.Returns(true);
        ITxFilterPipeline filterPipeline = Substitute.For<ITxFilterPipeline>();
        filterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource source = new(
            txPool,
            specProvider,
            comparerProvider,
            LimboLogs.Instance,
            filterPipeline,
            new BlocksConfig { SecondsPerSlot = 12, BlockProductionBlobLimit = singleSlot ? 1 : covered ? 2 : 3 },
            CreateSpecChangeTxValidator(specProvider));
        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;

        Transaction[] result = source.GetTransactions(parent, targetBlock, long.MaxValue, false, null, hasInclusionList ? [(covered ? TestItem.AddressA : TestItem.AddressC, 0UL)] : null).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.EqualTo(covered ? new[] { next.Transaction } : headAvailable ? new[] { ready.Transaction, next.Transaction } : new[] { otherReady.Transaction }).UsingTransactionComparer());
    }

    [Test]
    public void GetTransactions_should_not_select_blob_transaction_after_sender_nonce_gap()
    {
        TestSingleReleaseSpecProvider specProvider = new(Osaka.Instance);
        TransactionComparerProvider comparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        MempoolTransaction ready = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .WithMaxFeePerGas(1000.GWei)
            .WithMaxPriorityFeePerGas(1000.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .MempoolTestObject;
        MempoolTransaction gap = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(2UL)
            .WithMaxFeePerGas(900.GWei)
            .WithMaxPriorityFeePerGas(900.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .MempoolTestObject;
        MempoolTransaction otherReady = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithNonce(0UL)
            .WithMaxFeePerGas(800.GWei)
            .WithMaxPriorityFeePerGas(800.GWei)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .MempoolTestObject;
        Dictionary<ValueHash256, MempoolTransaction> fullTransactions = new()
        {
            [ready.Hash!.ValueHash256] = ready,
            [gap.Hash!.ValueHash256] = gap,
            [otherReady.Hash!.ValueHash256] = otherReady,
        };
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            [TestItem.AddressA] = [new LightTransaction(ready), new LightTransaction(gap)],
            [TestItem.AddressB] = [new LightTransaction(otherReady)],
        }, isRevalidated: true);
        txPool.TryGetPendingBlobTransaction(Arg.Any<Hash256>(), out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                bool found = fullTransactions.TryGetValue(call.ArgAt<Hash256>(0).ValueHash256, out MempoolTransaction? transaction);
                call[1] = transaction;
                return found;
            });
        txPool.SupportsBlobs.Returns(true);
        ITxFilterPipeline filterPipeline = Substitute.For<ITxFilterPipeline>();
        filterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);
        TxPoolTxSource source = new(
            txPool,
            specProvider,
            comparerProvider,
            LimboLogs.Instance,
            filterPipeline,
            new BlocksConfig { SecondsPerSlot = 12, BlockProductionBlobLimit = 2 },
            CreateSpecChangeTxValidator(specProvider));
        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;

        Transaction[] result = source.GetTransactions(parent, targetBlock, long.MaxValue).Select(static tx => tx.Transaction).ToArray();

        Assert.That(result, Is.EqualTo(new[] { ready.Transaction, otherReady.Transaction }).UsingTransactionComparer());
    }

    private static MempoolTransaction[] SelectSingleBlobTransaction(MempoolTransaction blobTx)
    {
        TestSingleReleaseSpecProvider specProvider = new(Osaka.Instance);
        TransactionComparerProvider transactionComparerProvider = new(specProvider, Build.A.BlockTree().TestObject);
        ITxPool txPool = Substitute.For<ITxPool>();
        SetPendingForProduction(txPool, blobTransactions: new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            [TestItem.AddressA] = [new LightTransaction(blobTx)]
        }, isRevalidated: true);
        txPool.TryGetPendingBlobTransaction(blobTx.Hash!, out Arg.Any<MempoolTransaction?>())
            .Returns(x =>
            {
                x[1] = blobTx;
                return true;
            });
        txPool.SupportsBlobs.Returns(true);

        ITxFilterPipeline txFilterPipeline = Substitute.For<ITxFilterPipeline>();
        txFilterPipeline.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(true);

        TxPoolTxSource txSource = new(
            txPool,
            specProvider,
            transactionComparerProvider,
            LimboLogs.Instance,
            txFilterPipeline,
            new BlocksConfig { SecondsPerSlot = 12 },
            CreateSpecChangeTxValidator(specProvider));

        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithExcessBlobGas(0).TestObject;
        BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(1).WithExcessBlobGas(0).TestObject;
        return [.. txSource.GetTransactions(parent, targetBlock, long.MaxValue)];
    }

    private static MempoolTransaction CreateSparseBlobTransaction(BlobCellMask cellMask = default)
    {
        MempoolTransaction tx = Build.A.Transaction
            .WithSenderAddress(TestItem.AddressA)
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithMaxFeePerGas(1000.GWei)
            .WithMaxPriorityFeePerGas(500.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .MempoolTestObject;

        ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
        cellMask = cellMask.IsEmpty ? BlobCellMask.FromIndices([4, 9]) : cellMask;
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out byte[][] cells), Is.True);

        byte[][] emptyBlobs = new byte[wrapper.Blobs.Length][];
        for (int i = 0; i < emptyBlobs.Length; i++)
        {
            emptyBlobs[i] = [];
        }

        return tx with
        {
            NetworkWrapper = wrapper with
            {
                Blobs = emptyBlobs,
                CellMask = cellMask,
                Cells = cells
            }
        };
    }
}
