// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Consensus.Comparers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.TxPool.Collections;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.TxPool.Test.Collections
{
    [TestFixture]
    [Parallelizable(ParallelScope.Self)]
    public class DistinctValueSortedPoolTests
    {
        private const int Capacity = 16;
        private ITransactionComparerProvider _transactionComparerProvider = null!;

        private static Transaction[] GenerateTransactions(int count = Capacity, UInt256? gasPrice = null, Address? address = null, ulong? nonce = null) =>
            Enumerable.Range(0, count).Select(i =>
            {
                UInt256 iUint256 = (UInt256)i;
                Transaction transaction = Build.A.Transaction.WithGasPrice(gasPrice ?? iUint256).WithNonce(nonce ?? (ulong)i)
                    .WithSenderAddress(address ?? TestItem.Addresses[i]).TestObject;
                transaction.Hash = Keccak.Compute(i.ToString());
                return transaction;
            }).ToArray();

        [SetUp]
        public void Setup()
        {
            CollectAndFinalize();
            ResetCounts();

            ISpecProvider specProvider = Substitute.For<ISpecProvider>();
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            Block block = Build.A.Block.WithNumber(0).TestObject;
            blockTree.Head.Returns(block);
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(new ReleaseSpec() { IsEip1559Enabled = false });
            _transactionComparerProvider = new TransactionComparerProvider(specProvider, blockTree);
        }

        public static IEnumerable DistinctTestCases
        {
            get
            {
                yield return new TestCaseData(new object[] { GenerateTransactions(), Capacity });
                yield return new TestCaseData(new object[] { GenerateTransactions(gasPrice: 5, nonce: 5), Capacity });
                yield return new TestCaseData(new object[] { GenerateTransactions(gasPrice: 5, address: TestItem.AddressA), Capacity });
                yield return new TestCaseData(new object[] { GenerateTransactions(gasPrice: null, nonce: 5, address: TestItem.AddressA), 1 });
                yield return new TestCaseData(new object[] { GenerateTransactions(Capacity * 10), Capacity });
                yield return new TestCaseData(new object[] { GenerateTransactions(Capacity * 10, gasPrice: 5, nonce: 5), Capacity });
                yield return new TestCaseData(new object[] { GenerateTransactions(Capacity * 10, gasPrice: 5, address: TestItem.AddressA), Capacity });
                yield return new TestCaseData(new object[] { GenerateTransactions(Capacity * 10, gasPrice: null, nonce: 5, address: TestItem.AddressA), 1 });
            }
        }

        [TestCaseSource(nameof(DistinctTestCases))]
        public void Distinct_transactions_are_all_added(Transaction[] transactions, int expectedCount)
        {
            TxDistinctSortedPool pool = new(Capacity, _transactionComparerProvider.GetDefaultComparer(), LimboLogs.Instance);

            Parallel.ForEach(transactions, transaction =>
            {
                pool.TryInsert(transaction.Hash, transaction);
            });

            Assert.That(pool.Count, Is.EqualTo(expectedCount));
        }

        [Test]
        public void Same_transactions_are_all_replaced_with_highest_gas_price([Values] bool gasPriceAscending)
        {
            TxDistinctSortedPool pool = new(Capacity, _transactionComparerProvider.GetDefaultComparer(), LimboLogs.Instance);

            IOrderedEnumerable<Transaction> transactions = gasPriceAscending
                ? GenerateTransactions(address: TestItem.AddressB, nonce: 3).OrderBy(static t => t.GasPrice)
                : GenerateTransactions(address: TestItem.AddressB, nonce: 3).OrderByDescending(static t => t.GasPrice);

            foreach (Transaction transaction in transactions)
            {
                pool.TryInsert(transaction.Hash, transaction);
            }

            Assert.That(pool.Count, Is.EqualTo(1));
            Assert.That(pool.GetSnapshot().First().GasPrice, Is.EqualTo((UInt256)(Capacity - 1)));
        }

        private static FinalizerCounts _counts = new();
        private static int _finalizedCount => _counts.Finalized;
        private static int _allCount => _counts.All;

        private static void ResetCounts() => _counts = new();

        private sealed class FinalizerCounts
        {
            public int All;
            public int Finalized;
        }

        private class WithFinalizer
        {
            private readonly FinalizerCounts _owner = _counts;
            public int Index { get; }

            public WithFinalizer() => Index = Interlocked.Increment(ref _owner.All);

            public WithFinalizer(int index)
            {
                Index = index;
                Interlocked.Increment(ref _owner.All);
            }

            ~WithFinalizer() => Interlocked.Increment(ref _owner.Finalized);
        }

        private class WithFinalizerComparer : IEqualityComparer<WithFinalizer>
        {
            public bool Equals(WithFinalizer? x, WithFinalizer? y) => x?.Index == y?.Index;

            public int GetHashCode(WithFinalizer obj) => obj.Index.GetHashCode();
        }

        private class ShrinkableDistinctPool(int capacity, IComparer<DistinctValueSortedPoolTests.WithFinalizer> comparer, IEqualityComparer<DistinctValueSortedPoolTests.WithFinalizer> distinctComparer, ILogManager logManager) : WithFinalizerDistinctPool(capacity, comparer, distinctComparer, logManager)
        {
            public void Shrink(int capacity) => EnsureCapacity(capacity);
        }

        private class WithFinalizerDistinctPool(int capacity, IComparer<DistinctValueSortedPoolTests.WithFinalizer> comparer, IEqualityComparer<DistinctValueSortedPoolTests.WithFinalizer> distinctComparer, ILogManager logManager) : DistinctValueSortedPool<int, WithFinalizer, int>(capacity, comparer, distinctComparer, logManager)
        {
            protected override IComparer<WithFinalizer> GetUniqueComparer(IComparer<WithFinalizer> comparer) => comparer;

            protected override IComparer<WithFinalizer> GetGroupComparer(IComparer<WithFinalizer> comparer) => comparer;

            protected override int MapToGroup(WithFinalizer value) => value.Index;
            protected override int GetKey(WithFinalizer value) => value.Index;
        }

        readonly IComparer<WithFinalizer> _comparer = Comparer<WithFinalizer>.Create(static (t1, t2) =>
        {
            int t1Oddity = t1.Index % 2;
            int t2Oddity = t2.Index % 2;

            if (t1Oddity.CompareTo(t2Oddity) != 0)
            {
                return t1Oddity.CompareTo(t2Oddity);
            }

            return t1.Index.CompareTo(t2.Index);
        });

        [Test]
        public void Capacity_is_never_exceeded()
        {
            WithFinalizerDistinctPool pool = new(Capacity, _comparer, new WithFinalizerComparer(), LimboLogs.Instance);

            int capacityMultiplier = 10;
            int expectedAllCount = Capacity * capacityMultiplier;

            WithFinalizer? newOne;
            for (int i = 0; i < expectedAllCount; i++)
            {
                newOne = new WithFinalizer();
                pool.TryInsert(newOne.Index, newOne);
            }

            newOne = null;

            CollectAndFinalize();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_allCount, Is.EqualTo(expectedAllCount));
                Assert.That(_finalizedCount, Is.LessThanOrEqualTo(expectedAllCount - Capacity));
                Assert.That(pool.Count, Is.EqualTo(Capacity));
            }
        }

        [TestCase(0, 16)]
        [TestCase(1, 15)]
        [TestCase(2, 14)]
        [TestCase(6, 10)]
        [TestCase(10, 6)]
        [TestCase(11, 6)]
        [TestCase(13, 6)]
        public void Capacity_can_shrink_to_given_value(int shrinkValue, int expectedCapacity)
        {
            ShrinkableDistinctPool pool = new(Capacity, _comparer, new WithFinalizerComparer(), LimboLogs.Instance);

            int capacityMultiplier = 10;
            int expectedAllCount = Capacity * capacityMultiplier;

            Parallel.For(0, expectedAllCount, i =>
            {
                WithFinalizer newOne = new();
                pool.TryInsert(newOne.Index, newOne);
            });

            CollectAndFinalize();

            pool.Shrink(Capacity - shrinkValue);
            Assert.That(pool.Count, Is.EqualTo(expectedCapacity));
        }

        /// <summary>Shrinking below zero drains the pool and then finds no worst value to evict, where the repair has
        /// to give up. The items start at 1: an int key's default is a real key.</summary>
        [Test]
        public void Shrink_gives_up_once_no_worst_value_is_left()
        {
            ShrinkableDistinctPool pool = new(Capacity, _comparer, new WithFinalizerComparer(), LimboLogs.Instance);
            for (int i = 1; i <= 3; i++)
            {
                pool.TryInsert(i, new WithFinalizer(i));
            }

            // A spinning eviction holds the pool lock for good, so it runs on its own thread behind a bounded wait.
            Task shrink = Task.Factory.StartNew(() => pool.Shrink(-1), TaskCreationOptions.LongRunning);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(shrink.Wait(TimeSpan.FromSeconds(10)), Is.True, "the repair must give up when no worst value is left");
                Assert.That(pool.Count, Is.Zero);
            }
        }

        [Test]
        public void Capacity_is_never_exceeded_when_there_are_duplicates()
        {
            WithFinalizerDistinctPool pool = new(Capacity, _comparer, new WithFinalizerComparer(), LimboLogs.Instance);

            int capacityMultiplier = 10;

            for (int i = 0; i < Capacity * capacityMultiplier; i++)
            {
                WithFinalizer newOne = new(i % (Capacity * 2));
                pool.TryInsert(newOne.Index, newOne);
            }

            CollectAndFinalize();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_finalizedCount, Is.LessThanOrEqualTo(Capacity * (capacityMultiplier - 1)));
                Assert.That(_allCount, Is.EqualTo(Capacity * capacityMultiplier));
                Assert.That(pool.Count, Is.EqualTo(Capacity));
            }
        }

        [Test]
        public async Task Capacity_is_never_exceeded_with_multiple_threads()
        {
            int capacityMultiplier = 10;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_finalizedCount, Is.EqualTo(0));
                Assert.That(_allCount, Is.EqualTo(0));
            }

            WithFinalizerDistinctPool pool = new(Capacity, _comparer, new WithFinalizerComparer(), LimboLogs.Instance);

            void KeepGoing(int iterations)
            {
                for (int i = 0; i < iterations; i++)
                {
                    if (i % 3 == 2)
                    {
                        pool.TryRemove(i - 1);
                    }

                    pool.TryInsert(i, new WithFinalizer(i));

                    if (i % 3 == 1)
                    {
                        pool.GetSnapshot();
                    }
                }
            }

            Task a = new(() => KeepGoing(Capacity * capacityMultiplier));
            Task b = new(() => KeepGoing(Capacity * capacityMultiplier));
            Task c = new(() => KeepGoing(Capacity * capacityMultiplier));

            a.Start();
            b.Start();
            c.Start();

            await Task.WhenAll(a, b, c);

            CollectAndFinalize();

            int expectedAllCount = Capacity * capacityMultiplier * 3;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_allCount, Is.EqualTo(expectedAllCount));
                Assert.That(_finalizedCount, Is.GreaterThanOrEqualTo(expectedAllCount - Capacity));
            }
        }

        [Test]
        public void Previous_generation_finalizers_do_not_change_current_counts()
        {
            CreateValueAcrossCountsReset();
            CollectAndFinalize();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_allCount, Is.Zero);
                Assert.That(_finalizedCount, Is.Zero);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CreateValueAcrossCountsReset()
        {
            WithFinalizer value = new();
            ResetCounts();
            GC.KeepAlive(value);
        }

        private static void CollectAndFinalize()
        {
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForFullGCComplete();
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
        }
    }
}
