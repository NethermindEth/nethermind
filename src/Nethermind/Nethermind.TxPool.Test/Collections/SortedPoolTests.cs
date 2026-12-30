// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Consensus.Comparers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.TxPool.Collections;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.TxPool.Test.Collections
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    public class SortedPoolTests
    {
        private const int Capacity = 16;

        private SortedPool<ValueHash256, MempoolTransaction, AddressAsKey> _sortedPool = null!;

        private readonly MempoolTransaction[] _transactions = new MempoolTransaction[Capacity * 8];

        [SetUp]
        public void Setup()
        {
            ISpecProvider specProvider = Substitute.For<ISpecProvider>();
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            Block block = Build.A.Block.WithNumber(0).TestObject;
            blockTree.Head.Returns(block);
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(new ReleaseSpec() { IsEip1559Enabled = false });
            ITransactionComparerProvider transactionComparerProvider = new TransactionComparerProvider(specProvider, blockTree);
            _sortedPool = new TxDistinctSortedPool(Capacity, transactionComparerProvider.GetDefaultComparer(), LimboLogs.Instance);
            for (int i = 0; i < _transactions.Length; i++)
            {
                UInt256 gasPrice = (UInt256)i;
                _transactions[i] = Build.A.Transaction.WithGasPrice(gasPrice)
                    .WithSenderAddress(Address.FromNumber(gasPrice)).TestObject;
            }
        }

        [Test]
        public void Empty_production_snapshot_is_invalidated_when_pool_changes([Values] bool initiallyFiltered)
        {
            int filterCalls = 0;
            Predicate<(AddressAsKey key, MempoolTransaction first)> filter = _ => { filterCalls++; return true; };
            IDictionary<AddressAsKey, MempoolTransaction[]> empty = _sortedPool.GetProductionSnapshot(initiallyFiltered ? filter : null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_sortedPool.GetProductionSnapshot(filter), Is.SameAs(empty));
                Assert.That(filterCalls, Is.Zero);
            }

            MempoolTransaction transaction = _transactions[1];
            InsertSnapshotTransaction(transaction);
            Assert.That(_sortedPool.GetProductionSnapshot(filter)[transaction.SenderAddress!], Is.EqualTo(new[] { transaction }));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(filterCalls, Is.EqualTo(1));
                Assert.That(empty, Is.Empty);
                Assert.That(empty.IsReadOnly, Is.True);
            }

            Assert.That(_sortedPool.TryRemove(transaction.Hash!), Is.True);
            IDictionary<AddressAsKey, MempoolTransaction[]> drained = _sortedPool.GetProductionSnapshot(filter);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(drained, Is.Empty);
                Assert.That(_sortedPool.GetProductionSnapshot(filter), Is.SameAs(drained));
                Assert.That(filterCalls, Is.EqualTo(1));
            }

            InsertSnapshotTransaction(transaction);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_sortedPool.GetProductionSnapshot(filter)[transaction.SenderAddress!], Is.EqualTo(new[] { transaction }));
                Assert.That(drained, Is.Empty);
            }
        }

        [Test]
        public void Production_snapshot_reuses_only_unchanged_buckets()
        {
            MempoolTransaction first = _transactions[1];
            MempoolTransaction other = _transactions[2];
            InsertSnapshotTransaction(first);
            InsertSnapshotTransaction(other);
            IDictionary<AddressAsKey, MempoolTransaction[]> before = _sortedPool.GetProductionSnapshot();
            IDictionary<AddressAsKey, MempoolTransaction[]> unchanged = _sortedPool.GetProductionSnapshot();
            Assert.That(unchanged, Is.SameAs(before));

            MempoolTransaction next = Build.A.Transaction.WithSenderAddress(first.Transaction.SenderAddress!).WithNonce(1).WithGasPrice(10).TestObject;
            InsertSnapshotTransaction(next);
            IDictionary<AddressAsKey, MempoolTransaction[]> added = _sortedPool.GetProductionSnapshot();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(added[first.SenderAddress!], Is.EqualTo(new[] { first, next }));
                Assert.That(before[first.SenderAddress!], Is.EqualTo(new[] { first }));
                Assert.That(added[other.SenderAddress!], Is.SameAs(before[other.SenderAddress!]));
            }

            _sortedPool.TryRemove(first.Hash!);
            Assert.That(_sortedPool.GetProductionSnapshot()[first.SenderAddress!], Is.EqualTo(new[] { next }));
            _sortedPool.TryRemove(next.Hash!);
            Assert.That(_sortedPool.GetProductionSnapshot().ContainsKey(first.SenderAddress!), Is.False);
            InsertSnapshotTransaction(first);
            Assert.That(_sortedPool.GetProductionSnapshot()[first.SenderAddress!], Is.EqualTo(new[] { first }));
        }

        [Test]
        public void Production_snapshot_observes_replacements_and_rechecks_filter()
        {
            MempoolTransaction first = _transactions[1];
            InsertSnapshotTransaction(first);
            IDictionary<AddressAsKey, MempoolTransaction[]> before = _sortedPool.GetProductionSnapshot();
            MempoolTransaction replacement = Build.A.Transaction.WithSenderAddress(first.Transaction.SenderAddress!).WithGasPrice(100).TestObject;
            InsertSnapshotTransaction(replacement);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_sortedPool.GetProductionSnapshot()[first.SenderAddress!], Is.EqualTo(new[] { replacement }));
                Assert.That(_sortedPool.GetProductionSnapshot(_ => false), Is.Empty);
                Assert.That(_sortedPool.GetProductionSnapshot(_ => true)[first.SenderAddress!], Is.EqualTo(new[] { replacement }));
                Assert.That(before[first.SenderAddress!], Is.EqualTo(new[] { first }));
            }
        }

        [Test]
        public void Public_bucket_snapshots_do_not_expose_cached_arrays()
        {
            MempoolTransaction first = _transactions[1];
            InsertSnapshotTransaction(first);
            MempoolTransaction[] cached = _sortedPool.GetProductionSnapshot()[first.Transaction.SenderAddress!];
            _sortedPool.GetBucketSnapshot()[first.SenderAddress!][0] = _transactions[2];
            _sortedPool.GetBucketSnapshot(first.SenderAddress!)[0] = _transactions[2];
            Assert.That(_sortedPool.GetProductionSnapshot()[first.SenderAddress!], Is.SameAs(cached).And.EqualTo(new[] { first }));
        }

        [Test]
        public void Flat_snapshot_preserves_bucket_order_and_cached_snapshot_ownership([Values] bool cacheBuckets)
        {
            MempoolTransaction first = _transactions[1];
            MempoolTransaction next = Build.A.Transaction.WithSenderAddress(first.Transaction.SenderAddress!).WithNonce(1).WithGasPrice(10).TestObject;
            MempoolTransaction other = _transactions[2];
            InsertSnapshotTransaction(next);
            InsertSnapshotTransaction(first);
            InsertSnapshotTransaction(other);
            if (cacheBuckets) _sortedPool.GetProductionSnapshot();

            MempoolTransaction[] snapshot = _sortedPool.GetSnapshot();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshot, Is.EqualTo(new[] { first, next, other }));
                Assert.That(_sortedPool.GetSnapshot(), Is.SameAs(snapshot));
            }

            _sortedPool.TryRemove(first.Hash!);
            MempoolTransaction[] changed = _sortedPool.GetSnapshot();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(changed, Is.EqualTo(new[] { next, other }));
                Assert.That(snapshot, Is.EqualTo(new[] { first, next, other }));
            }

            changed[0] = other;
            Assert.That(_sortedPool.GetProductionSnapshot()[next.SenderAddress!], Is.EqualTo(new[] { next }));
        }

        [Test]
        public void Production_snapshot_discards_evicted_buckets()
        {
            for (int i = 1; i <= Capacity; i++) InsertSnapshotTransaction(_transactions[i]);
            IDictionary<AddressAsKey, MempoolTransaction[]> before = _sortedPool.GetProductionSnapshot();
            InsertSnapshotTransaction(_transactions[Capacity + 1]);
            IDictionary<AddressAsKey, MempoolTransaction[]> after = _sortedPool.GetProductionSnapshot();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(after.Count, Is.EqualTo(Capacity));
                Assert.That(after.ContainsKey(_transactions[1].SenderAddress!), Is.False);
                Assert.That(after[_transactions[Capacity + 1].SenderAddress!], Is.EqualTo(new[] { _transactions[Capacity + 1] }));
                Assert.That(before.ContainsKey(_transactions[1].SenderAddress!), Is.True);
            }
        }

        [Test]
        public void Snapshot_dictionary_preserves_read_only_contract(
            [Values(0, 1, 2, 31, 32, 33, 255, 256, 257, 2000)] int count,
            [Values] bool collisions)
        {
            KeyValuePair<SnapshotKey, object>[] entries = new KeyValuePair<SnapshotKey, object>[count + 1];
            for (int i = 0; i < count; i++) entries[i] = new(new(i, collisions), new object());
            KeyValuePair<SnapshotKey, object> unused = new(new(-1, collisions), new object());
            entries[count] = unused;
            SnapshotDictionary<SnapshotKey, object> snapshot = new(entries, count);
            IReadOnlyDictionary<SnapshotKey, object> readOnly = snapshot;
            KeyValuePair<SnapshotKey, object>[] copy = new KeyValuePair<SnapshotKey, object>[count + 2];
            copy[0] = copy[^1] = unused;
            snapshot.CopyTo(copy, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshot.Count, Is.EqualTo(count));
                Assert.That(snapshot.IsReadOnly, Is.True);
                Assert.That(snapshot, Is.SequenceEqualTo(entries.Take(count)));
                Assert.That(readOnly.Keys, Is.EqualTo(entries.Take(count).Select(entry => entry.Key)));
                Assert.That(readOnly.Values, Is.EqualTo(entries.Take(count).Select(entry => entry.Value)));
                Assert.That(copy.Skip(1).Take(count), Is.EqualTo(entries.Take(count)));
                Assert.That(copy[0], Is.EqualTo(unused));
                Assert.That(copy[^1], Is.EqualTo(unused));
                Assert.That(snapshot.ContainsKey(unused.Key), Is.False);
                Assert.That(snapshot.Values.Contains(unused.Value), Is.False);
                Assert.That(() => snapshot[unused.Key], Throws.TypeOf<KeyNotFoundException>());
                Assert.That(() => snapshot.Add(unused), Throws.TypeOf<NotSupportedException>());
                Assert.That(() => snapshot.Remove(unused.Key), Throws.TypeOf<NotSupportedException>());
                Assert.That(() => snapshot.Clear(), Throws.TypeOf<NotSupportedException>());
                Assert.That(() => snapshot.Keys.Clear(), Throws.TypeOf<NotSupportedException>());
                Assert.That(() => snapshot.Values.Clear(), Throws.TypeOf<NotSupportedException>());
            }

            using IEnumerator<object> first = snapshot.Values.GetEnumerator();
            using IEnumerator<object> second = snapshot.Values.GetEnumerator();
            for (int i = 0; i < count; i++)
            {
#pragma warning disable NUnit2045 // Snapshot lookup and enumerator advancement are sequencing prerequisites.
                Assert.That(snapshot.TryGetValue(new(i, collisions), out object value), Is.True);
#pragma warning restore NUnit2045
                Assert.That(first.MoveNext(), Is.True);
                Assert.That(second.MoveNext(), Is.True);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(value, Is.SameAs(entries[i].Value));
                    Assert.That(first.Current, Is.SameAs(value));
                    Assert.That(second.Current, Is.SameAs(value));
                }
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.MoveNext(), Is.False);
                Assert.That(second.MoveNext(), Is.False);
            }
            Assert.That(first.MoveNext(), Is.False);
        }

        [Test]
        public void Snapshot_dictionary_supports_concurrent_first_lookups([Values] bool collisions)
        {
            const int count = 257;
            KeyValuePair<SnapshotKey, object>[] entries = new KeyValuePair<SnapshotKey, object>[count + 1];
            for (int i = 0; i < count; i++) entries[i] = new(new(i, collisions), new object());
            SnapshotDictionary<SnapshotKey, object> snapshot = new(entries, count);

            Parallel.For(0, 16, worker =>
            {
                for (int i = 0; i < count; i++)
                {
                    int index = (i + worker) % count;
                    Assert.That(snapshot[entries[index].Key], Is.SameAs(entries[index].Value));
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(snapshot.ContainsKey(new(count, collisions)), Is.False);
                    Assert.That(snapshot.Values, Is.EqualTo(entries.Take(count).Select(entry => entry.Value)));
                }
            });
        }

        [Test]
        public void Snapshot_dictionary_rejects_invalid_count([Values(-1, 1, int.MaxValue)] int count)
            => Assert.That(() => new SnapshotDictionary<int, int>([], count), Throws.TypeOf<ArgumentOutOfRangeException>());

        private readonly record struct SnapshotKey(int Value, bool Collisions)
        {
            public override int GetHashCode() => Collisions ? 7 : HashCode.Combine(Value);
        }

        private void InsertSnapshotTransaction(MempoolTransaction transaction)
        {
            transaction.Transaction.Hash = transaction.Transaction.CalculateHash();
            Assert.That(_sortedPool.TryInsert(transaction.Hash!, transaction), Is.True);
        }

        [Test]
        public void Beyond_capacity()
        {
            for (int i = 0; i < _transactions.Length; i++)
            {
                MempoolTransaction tx = _transactions[^(i + 1)];
                tx.Transaction.Hash = tx.Transaction.CalculateHash();
                _sortedPool.TryInsert(tx.Hash, tx);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(_sortedPool.TryGetValue(tx.Transaction.Hash, out MempoolTransaction? txOther) ? txOther : null, Is.EqualTo(i > 15 ? null : tx));
                    Assert.That(_sortedPool.Count, Is.EqualTo(Math.Min(16, i + 1)));
                }
            }

            Assert.That(_sortedPool.GetSnapshot().Length, Is.EqualTo(Capacity));

            for (int i = 0; i < Capacity; i++)
            {
                _sortedPool.TryTakeFirst(out MempoolTransaction? tx);
                UInt256 gasPrice = (UInt256)(_transactions.Length - i - 1);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(_sortedPool.Count, Is.EqualTo(Capacity - i - 1));
                    Assert.That(tx!.GasPrice, Is.EqualTo(gasPrice));
                }
            }
        }

        [Test]
        public void Beyond_capacity_ordered()
        {
            for (int i = 0; i < _transactions.Length; i++)
            {
                MempoolTransaction tx = _transactions[i];
                tx.Transaction.Hash = tx.Transaction.CalculateHash();
                _sortedPool.TryInsert(tx.Hash, tx);
                Assert.That(_sortedPool.Count, Is.EqualTo(Math.Min(16, i + 1)));
            }

            for (int i = 0; i < Capacity; i++)
            {
                _sortedPool.TryTakeFirst(out MempoolTransaction? tx);
                UInt256 gasPrice = (UInt256)(_transactions.Length - i - 1);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(_sortedPool.Count, Is.EqualTo(Capacity - i - 1));
                    Assert.That(tx!.GasPrice, Is.EqualTo(gasPrice));
                }
            }
        }

        [Test]
        public void should_remove_empty_buckets()
        {
            MempoolTransaction tx = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithHash(TestItem.KeccakA).TestObject;

            _sortedPool.TryInsert(tx.Hash, tx);
            Assert.That(_sortedPool.TryGetBucket(tx.SenderAddress!, out _), Is.True);

            _sortedPool.TryRemove(tx.Hash);
            Assert.That(_sortedPool.TryGetBucket(tx.SenderAddress!, out _), Is.False);
        }

        [Test]
        public void GetBest_returns_first_transaction_without_removing_it()
        {
            MempoolTransaction lowPriority = Build.A.Transaction
                .WithGasPrice(1)
                .WithSenderAddress(TestItem.AddressA)
                .TestObject;
            lowPriority.Transaction.Hash = lowPriority.Transaction.CalculateHash();
            MempoolTransaction highPriority = Build.A.Transaction
                .WithGasPrice(2)
                .WithSenderAddress(TestItem.AddressB)
                .TestObject;
            highPriority.Transaction.Hash = highPriority.Transaction.CalculateHash();

            _sortedPool.TryInsert(lowPriority.Hash, lowPriority);
            _sortedPool.TryInsert(highPriority.Hash, highPriority);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_sortedPool.GetBest(), Is.EqualTo(highPriority));
                Assert.That(_sortedPool.Count, Is.EqualTo(2));
            }
        }

        private static IEnumerable<TestCaseData> VisitBucketCases()
        {
            foreach (bool cached in new[] { false, true })
            {
                yield return new TestCaseData(Array.Empty<ulong>(), int.MaxValue, Array.Empty<int>(), cached)
                    .SetName($"VisitBucket_missing_group_visits_nothing_cached_{cached}");
                yield return new TestCaseData(new ulong[] { 0, 1, 2, 3 }, int.MaxValue, new[] { 0, 1, 2, 3 }, cached)
                    .SetName($"VisitBucket_iterates_all_items_in_ascending_nonce_order_cached_{cached}");
                yield return new TestCaseData(new ulong[] { 0, 1, 2, 3 }, 2, new[] { 0, 1, 2 }, cached)
                    .SetName($"VisitBucket_stops_after_visitor_returns_false_cached_{cached}");
            }
        }

        [TestCaseSource(nameof(VisitBucketCases))]
        public void VisitBucket_visits_expected_nonces(ulong[] insertNonces, int stopAfterNonce, int[] expectedVisited, bool cached)
        {
            InsertNonces(TestItem.AddressA, insertNonces);
            if (cached) _sortedPool.GetProductionSnapshot();

            (List<int> Visited, int StopAfter) state = (new List<int>(), stopAfterNonce);
            _sortedPool.VisitBucket(TestItem.AddressA, ref state, static (MempoolTransaction tx, ref (List<int> Visited, int StopAfter) s) =>
            {
                s.Visited.Add((int)tx.Nonce);
                return (int)tx.Nonce < s.StopAfter;
            });

            Assert.That(state.Visited, Is.EqualTo(expectedVisited));
        }

        [Test]
        public void VisitBucket_observes_membership_changes_after_snapshot()
        {
            MempoolTransaction first = _transactions[1];
            MempoolTransaction next = Build.A.Transaction.WithSenderAddress(first.Transaction.SenderAddress!).WithNonce(1).WithGasPrice(10).TestObject;
            MempoolTransaction replacement = Build.A.Transaction.WithSenderAddress(first.Transaction.SenderAddress!).WithGasPrice(100).TestObject;
            InsertSnapshotTransaction(first);
            _sortedPool.GetProductionSnapshot();
            AssertVisited(first);

            InsertSnapshotTransaction(next);
            AssertVisited(first, next);
            _sortedPool.GetProductionSnapshot();
            InsertSnapshotTransaction(replacement);
            AssertVisited(replacement, next);
            _sortedPool.GetProductionSnapshot();
            _sortedPool.TryRemove(replacement.Hash!);
            AssertVisited(next);
            _sortedPool.GetProductionSnapshot();
            _sortedPool.TryRemove(next.Hash!);
            AssertVisited();

            void AssertVisited(params MempoolTransaction[] expected)
            {
                List<MempoolTransaction> visited = [];
                _sortedPool.VisitBucket(first.Transaction.SenderAddress!, ref visited, static (MempoolTransaction tx, ref List<MempoolTransaction> values) =>
                {
                    values.Add(tx);
                    return true;
                });
                Assert.That(visited, Is.EqualTo(expected));
            }
        }

        [Test]
        public void VisitBucket_throws_on_null_visitor()
        {
            int unused = 0;
            Action act = () => _sortedPool.VisitBucket(TestItem.AddressA, ref unused, null!);

            Assert.That(act, Throws.TypeOf<ArgumentNullException>());
        }

        private void InsertNonces(Address sender, ReadOnlySpan<ulong> nonces)
        {
            foreach (ulong nonce in nonces)
            {
                MempoolTransaction tx = Build.A.Transaction
                    .WithNonce(nonce)
                    .WithSenderAddress(sender)
                    .TestObject;
                tx.Transaction.Hash = tx.Transaction.CalculateHash();
                _sortedPool.TryInsert(tx.Hash, tx);
            }
        }
    }
}
