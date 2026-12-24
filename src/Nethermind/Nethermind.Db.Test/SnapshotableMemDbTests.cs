// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using NUnit.Framework;
using Bytes = Nethermind.Core.Extensions.Bytes;

namespace Nethermind.Db.Test
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public class SnapshotableMemDbTests
    {
        private readonly byte[] _sampleValue = { 1, 2, 3 };
        private readonly byte[] _sampleValue2 = { 4, 5, 6 };

        [Test]
        [NonParallelizable]
        public void Batch_history_scratch_depends_on_touched_keys(
            [Values(256, 16384)] int population, [Values] bool retainSnapshot, [Values] bool atomic)
        {
            using SnapshotableMemDb db = new();
            for (int i = 0; i < population; i++) db.Set(BitConverter.GetBytes(i), [1]);
            using IKeyValueStoreSnapshot? snapshot = retainSnapshot ? db.CreateSnapshot() : null;
            ArrayPool<(byte[] Key, int Version, byte[]? Value)> pool = ArrayPool<(byte[] Key, int Version, byte[]? Value)>.Shared;
            using HistoryScratchListener listener = new(pool.GetHashCode());
            (byte[] Key, int Version, byte[]? Value)[] probe = pool.Rent(1);
            pool.Return(probe);
            Assert.That(listener.RentCount, Is.GreaterThan(0));
            listener.Reset();
            for (int i = 0; i < 3; i++)
            {
                using IWriteBatch batch = atomic ? db.StartAtomicWriteBatch() : db.StartWriteBatch();
                batch.Set(BitConverter.GetBytes(0), [2]);
                if (atomic) ((IAtomicWriteBatch)batch).Commit();
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(listener.MaximumLength, Is.LessThanOrEqualTo(16));
                Assert.That(db.Get(BitConverter.GetBytes(0)), Is.EqualTo(new byte[] { 2 }));
                Assert.That(db.Get(BitConverter.GetBytes(population - 1)), Is.EqualTo(new byte[] { 1 }));
                Assert.That(RetainedEntryCount(db), Is.EqualTo(population + (retainSnapshot ? 1 : 0)));
                if (snapshot is not null) Assert.That(snapshot.Get(BitConverter.GetBytes(0)), Is.EqualTo(new byte[] { 1 }));
            }
        }

        [Test]
        [NonParallelizable]
        public void Atomic_commit_allocation_depends_on_touched_keys(
            [Values(256, 16384)] int population, [Values] bool retainSnapshot, [Values] bool neverPrune)
        {
            using SnapshotableMemDb db = new(neverPrune: neverPrune);
            for (int i = 0; i < population; i++) db.Set(BitConverter.GetBytes(i), [1]);
            using IKeyValueStoreSnapshot? snapshot = retainSnapshot ? db.CreateSnapshot() : null;
            byte[] key = BitConverter.GetBytes(0);
            for (int i = 0; i < 3; i++)
            {
                using IAtomicWriteBatch warmup = db.StartAtomicWriteBatch();
                warmup.Set(key, [2]);
                warmup.Commit();
            }
            using IAtomicWriteBatch batch = db.StartAtomicWriteBatch();
            batch.Set(key, [3]);
            long before = GC.GetAllocatedBytesForCurrentThread();
            batch.Commit();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(allocated, Is.LessThanOrEqualTo(65_536));
                Assert.That(db.Get(key), Is.EqualTo(new byte[] { 3 }));
                Assert.That(db.Get(BitConverter.GetBytes(population - 1)), Is.EqualTo(new byte[] { 1 }));
                Assert.That(db.WritesCount, Is.EqualTo(population + 4));
                Assert.That(RetainedEntryCount(db), Is.EqualTo(population + (neverPrune ? 4 : retainSnapshot ? 1 : 0)));
                if (snapshot is not null) Assert.That(snapshot.Get(key), Is.EqualTo(new byte[] { 1 }));
            }
        }

        private sealed class HistoryScratchListener(int poolId) : EventListener
        {
            private readonly int _threadId = Environment.CurrentManagedThreadId;
            internal int RentCount;
            internal int MaximumLength;

            internal void Reset()
            {
                RentCount = 0;
                MaximumLength = 0;
            }

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "System.Buffers.ArrayPoolEventSource") EnableEvents(eventSource, EventLevel.Verbose);
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (Environment.CurrentManagedThreadId == _threadId && eventData.EventId == 1 &&
                    eventData.Payload is { Count: >= 3 } && eventData.Payload[2] is int id && id == poolId &&
                    eventData.Payload[1] is int length)
                {
                    RentCount++;
                    MaximumLength = Math.Max(MaximumLength, length);
                }
            }
        }

        [Test]
        public void Batch_history_is_bounded_and_preserves_retained_snapshots(
            [Values] bool atomic, [Values] bool retainSnapshot, [Values] bool neverPrune)
        {
            using SnapshotableMemDb db = new(neverPrune: neverPrune);
            db.Set([1], [2]);
            using IKeyValueStoreSnapshot? first = retainSnapshot ? db.CreateSnapshot() : null;
            using IKeyValueStoreSnapshot? retained = retainSnapshot ? db.CreateSnapshot() : null;
            for (int i = 0; i < 100; i++)
            {
                using IWriteBatch batch = atomic ? db.StartAtomicWriteBatch() : db.StartWriteBatch();
                batch.Set([1], i % 2 == 0 ? new byte[] { 3 } : null);
                byte[] transient = System.BitConverter.GetBytes(i);
                batch.Set(transient, [4]);
                batch.Set(transient, null);
                if (atomic) ((IAtomicWriteBatch)batch).Commit();
                if (i == 49)
                {
                    first?.Dispose();
                    first?.Dispose();
                }
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.Get([1]), Is.Null);
                Assert.That(RetainedEntryCount(db), Is.EqualTo(neverPrune ? 201 : retainSnapshot ? 2 : 0));
                if (retained is not null) Assert.That(retained.Get([1]), Is.EqualTo(new byte[] { 2 }));
            }
            retained?.Dispose();
            Assert.That(RetainedEntryCount(db), Is.EqualTo(neverPrune ? 201 : 0));
        }

        [Test]
        public void Ordinary_state_factory_batches_discard_deleted_key_history()
        {
            using IDb configured = new MemDbFactory().CreateDb(new DbSettings(DbNames.State, "bounded-history"));
            SnapshotableMemDb db = (SnapshotableMemDb)configured;
            for (int i = 0; i < 100; i++)
            {
                byte[] key = System.BitConverter.GetBytes(i);
                using (IWriteBatch insert = db.StartWriteBatch()) insert.Set(key, [1]);
                using IWriteBatch remove = db.StartWriteBatch();
                remove.Set(key, null);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.GetAllKeys(), Is.Empty);
                Assert.That(RetainedEntryCount(db), Is.Zero);
            }
        }

        private static int RetainedEntryCount(SnapshotableMemDb db) =>
            ((SortedSet<(byte[] Key, int Version, byte[]? Value)>)typeof(SnapshotableMemDb)
                .GetField("_db", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(db)!).Count;

        [Test]
        public void Simple_set_get_is_fine()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);
            byte[] retrievedBytes = memDb.Get(TestItem.KeccakA)!;
            Assert.That(retrievedBytes, Is.EqualTo(_sampleValue));
        }

        [Test]
        public void Can_create_with_name()
        {
            SnapshotableMemDb memDb = new("test_db");
            memDb.Set(TestItem.KeccakA, _sampleValue);
            memDb.Get(TestItem.KeccakA);
            Assert.That(memDb.Name, Is.EqualTo("test_db"));
        }

        [Test]
        public void Can_create_snapshot()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);

            IKeyValueStoreSnapshot snapshot = memDb.CreateSnapshot();
            Assert.That(snapshot, Is.Not.Null);

            byte[] value = snapshot.Get(TestItem.KeccakA)!;
            Assert.That(value, Is.EqualTo(_sampleValue));

            snapshot.Dispose();
        }

        [Test]
        public void Snapshot_is_isolated_from_subsequent_writes()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);

            IKeyValueStoreSnapshot snapshot = memDb.CreateSnapshot();

            // Modify after snapshot
            memDb.Set(TestItem.KeccakA, _sampleValue2);
            memDb.Set(TestItem.KeccakB, _sampleValue2);

            // Snapshot should see old values
            byte[] valueA = snapshot.Get(TestItem.KeccakA)!;
            Assert.That(valueA, Is.EqualTo(_sampleValue));

            byte[]? valueB = snapshot.Get(TestItem.KeccakB);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(valueB, Is.Null);

                // Main db should see new values
                Assert.That(memDb.Get(TestItem.KeccakA), Is.EqualTo(_sampleValue2));
                Assert.That(memDb.Get(TestItem.KeccakB), Is.EqualTo(_sampleValue2));
            }

            snapshot.Dispose();
        }

        [Test]
        public void Multiple_snapshots_see_correct_versions()
        {
            SnapshotableMemDb memDb = new();

            // Version 1
            memDb.Set(TestItem.KeccakA, new byte[] { 1 });
            IKeyValueStoreSnapshot snapshot1 = memDb.CreateSnapshot();

            // Version 2
            memDb.Set(TestItem.KeccakA, new byte[] { 2 });
            IKeyValueStoreSnapshot snapshot2 = memDb.CreateSnapshot();

            // Version 3
            memDb.Set(TestItem.KeccakA, new byte[] { 3 });
            IKeyValueStoreSnapshot snapshot3 = memDb.CreateSnapshot();

            // Check each snapshot sees its version
            byte[]? value1 = snapshot1.Get(TestItem.KeccakA);
            byte[]? value2 = snapshot2.Get(TestItem.KeccakA);
            byte[]? value3 = snapshot3.Get(TestItem.KeccakA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(value1, Is.Not.Null);
                Assert.That(value2, Is.Not.Null);
                Assert.That(value3, Is.Not.Null);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(value1, Is.EqualTo(new byte[] { 1 }));
                Assert.That(value2, Is.EqualTo(new byte[] { 2 }));
                Assert.That(value3, Is.EqualTo(new byte[] { 3 }));
            }

            snapshot1.Dispose();
            snapshot2.Dispose();
            snapshot3.Dispose();
        }

        [Test]
        public void Disposing_all_snapshots_clears_old_versions()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, new byte[] { 1 });

            IKeyValueStoreSnapshot snapshot1 = memDb.CreateSnapshot();
            memDb.Set(TestItem.KeccakA, new byte[] { 2 });

            IKeyValueStoreSnapshot snapshot2 = memDb.CreateSnapshot();
            memDb.Set(TestItem.KeccakA, new byte[] { 3 });

            // Dispose all snapshots
            snapshot1.Dispose();
            snapshot2.Dispose();

            // After disposal, old versions should be pruned
            // Main db should still work
            Assert.That(memDb.Get(TestItem.KeccakA), Is.EqualTo(new byte[] { 3 }));
            memDb.Set(TestItem.KeccakA, new byte[] { 4 });
            Assert.That(memDb.Get(TestItem.KeccakA), Is.EqualTo(new byte[] { 4 }));
        }

        [Test]
        public void Can_remove_key()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);
            memDb.Remove(TestItem.KeccakA.Bytes);
            Assert.That(memDb.KeyExists(TestItem.KeccakA), Is.False);
        }

        [Test]
        public void Snapshot_sees_removed_key_as_existing_if_removed_after_snapshot()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);

            IKeyValueStoreSnapshot snapshot = memDb.CreateSnapshot();

            memDb.Remove(TestItem.KeccakA.Bytes);

            // Main db should not see key
            using (Assert.EnterMultipleScope())
            {
                Assert.That(memDb.KeyExists(TestItem.KeccakA), Is.False);

                // Snapshot should still see key
                Assert.That(snapshot.KeyExists(TestItem.KeccakA), Is.True);
                Assert.That(snapshot.Get(TestItem.KeccakA), Is.EqualTo(_sampleValue));
            }

            snapshot.Dispose();
        }

        [Test]
        public void Can_get_keys()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);
            memDb.Set(TestItem.KeccakB, _sampleValue);
            Assert.That(memDb.Keys, Has.Count.EqualTo(2));
        }

        [Test]
        public void Can_get_all()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);
            memDb.Set(TestItem.KeccakB, _sampleValue);
            Assert.That(System.Linq.Enumerable.Count(memDb.GetAllValues()), Is.EqualTo(2));
        }

        [Test]
        public void Can_get_values()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);
            memDb.Set(TestItem.KeccakB, _sampleValue);
            Assert.That(memDb.Values, Has.Count.EqualTo(2));
        }

        [Test]
        public void Can_clear()
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);
            memDb.Set(TestItem.KeccakB, _sampleValue);
            memDb.Clear();
            Assert.That(memDb.Keys, Has.Count.EqualTo(0));
        }

        [Test]
        public void FirstKey_returns_sorted_first_key()
        {
            SnapshotableMemDb memDb = new();
            byte[] keyA = new byte[] { 0x01 };
            byte[] keyB = new byte[] { 0x02 };
            byte[] keyC = new byte[] { 0x03 };

            memDb.Set(keyC, _sampleValue);  // Insert out of order
            memDb.Set(keyA, _sampleValue);
            memDb.Set(keyB, _sampleValue);

            byte[]? firstKey = memDb.FirstKey;
            Assert.That(firstKey, Is.Not.Null);
            Assert.That(firstKey, Is.EqualTo(keyA));  // 0x01 is smallest
        }

        [Test]
        public void LastKey_returns_sorted_last_key()
        {
            SnapshotableMemDb memDb = new();
            byte[] keyA = new byte[] { 0x01 };
            byte[] keyB = new byte[] { 0x02 };
            byte[] keyC = new byte[] { 0x03 };

            memDb.Set(keyA, _sampleValue);  // Insert out of order
            memDb.Set(keyC, _sampleValue);
            memDb.Set(keyB, _sampleValue);

            byte[]? lastKey = memDb.LastKey;
            Assert.That(lastKey, Is.Not.Null);
            Assert.That(lastKey, Is.EqualTo(keyC));  // 0x03 is largest
        }

        [Test]
        public void GetViewBetween_returns_keys_in_range()
        {
            SnapshotableMemDb memDb = new();
            byte[] keyA = new byte[] { 0x01 };
            byte[] keyB = new byte[] { 0x02 };
            byte[] keyC = new byte[] { 0x03 };
            byte[] keyD = new byte[] { 0x04 };
            byte[] keyE = new byte[] { 0x05 };

            memDb.Set(keyA, new byte[] { 1 });
            memDb.Set(keyB, new byte[] { 2 });
            memDb.Set(keyC, new byte[] { 3 });
            memDb.Set(keyD, new byte[] { 4 });
            memDb.Set(keyE, new byte[] { 5 });

            // Get keys between B (inclusive) and E (exclusive)
            ISortedView view = memDb.GetViewBetween(keyB, keyE);

            List<byte[]> keys = [];
            List<byte[]> values = [];
            while (view.MoveNext())
            {
                keys.Add(view.CurrentKey.ToArray());
                values.Add(view.CurrentValue.ToArray());
            }

            Assert.That(keys, Has.Count.EqualTo(3));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(keys[0], Is.EqualTo(keyB));
                Assert.That(keys[1], Is.EqualTo(keyC));
                Assert.That(keys[2], Is.EqualTo(keyD));

                Assert.That(values[0], Is.EqualTo(new byte[] { 2 }));
                Assert.That(values[1], Is.EqualTo(new byte[] { 3 }));
                Assert.That(values[2], Is.EqualTo(new byte[] { 4 }));
            }

            view.Dispose();
        }

        [Test]
        public void SeekTo_MidIteration_LandsOnTheFirstLiveKeyAtOrAfterTheTargetWithinTheViewBounds()
        {
            SnapshotableMemDb memDb = new();
            foreach (byte b in new byte[] { 0, 1, 2, 3, 4, 5, 7 })
            {
                memDb.Set([b], [b]);
            }

            memDb.Remove([4]);

            using ISeekableSortedView view = (ISeekableSortedView)memDb.GetViewBetween([1], [7]);

#pragma warning disable NUnit2045 // Positioning and seeking must succeed before CurrentKey is accessed.
            Assert.That(view.MoveNext(), Is.True, "precondition: the view starts on its first key");
#pragma warning restore NUnit2045
            Assert.That(view.SeekTo([4]), Is.True, "a live key at or after 4 remains below the upper bound");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 5 }), "4 was removed, so the seek lands on the next live key");
            Assert.That(view.MoveNext(), Is.False, "7 is the exclusive upper bound, so 5 is the last key of the view");
            Assert.That(view.SeekTo([6]), Is.False, "the only key at or after 6 is the excluded upper bound itself");
            Assert.That(view.SeekTo([0]), Is.True, "a target below the lower bound is clamped to it");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 1 }), "0 sits outside the view, so the seek lands on the lower bound");
        }

        [Test]
        public void SeekBefore_MidIteration_LandsOnTheLastLiveKeyAtOrBeforeTheTargetWithinTheViewBounds()
        {
            SnapshotableMemDb memDb = new();
            foreach (byte b in new byte[] { 0, 1, 2, 3, 4, 5, 7 })
            {
                memDb.Set([b], [b]);
            }

            memDb.Remove([4]);

            using IBackwardSeekableSortedView view = (IBackwardSeekableSortedView)memDb.GetViewBetween([1], [7]);

#pragma warning disable NUnit2045 // Positioning and seeking must succeed before CurrentKey is accessed.
            Assert.That(view.MoveNext(), Is.True, "precondition: the view starts on its first key");
            Assert.That(view.SeekBefore([4]), Is.True, "4 was removed, so the seek lands on the preceding live key");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 3 }));
            Assert.That(view.MoveNext(), Is.True, "MoveNext continues from the seeked key");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 5 }));
            Assert.That(view.MoveNext(), Is.False, "7 is the exclusive upper bound");

            Assert.That(view.SeekBefore([3]), Is.True, "exact match lands on the live key itself");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 3 }));
            Assert.That(view.SeekBefore([7]), Is.True, "target at or above the exclusive upper bound lands on the last live key in bounds");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 5 }));
            Assert.That(view.MoveNext(), Is.False);
            Assert.That(view.SeekBefore([1]), Is.True, "exact lower bound matches");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 1 }));
            Assert.That(view.SeekBefore([0]), Is.False, "no live key at or before 0 exists within the view bounds");
            Assert.That(view.MoveNext(), Is.True, "MoveNext after a below-bound SeekBefore starts at the first live key in bounds");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 1 }));
#pragma warning restore NUnit2045
        }

        [Test]
        public void Snapshot_GetViewBetween_sees_correct_version()
        {
            SnapshotableMemDb memDb = new();
            byte[] keyA = new byte[] { 0x01 };
            byte[] keyB = new byte[] { 0x02 };
            byte[] keyC = new byte[] { 0x03 };
            byte[] keyD = new byte[] { 0x04 };
            byte[] keyE = new byte[] { 0x05 };

            memDb.Set(keyA, new byte[] { 1 });
            memDb.Set(keyB, new byte[] { 2 });
            memDb.Set(keyC, new byte[] { 3 });

            IKeyValueStoreSnapshot snapshot = memDb.CreateSnapshot();

            // Modify after snapshot
            memDb.Set(keyB, new byte[] { 99 });
            memDb.Set(keyD, new byte[] { 4 });

            // Snapshot view should see old version
            ISortedKeyValueStore sortedSnapshot = (ISortedKeyValueStore)snapshot;
            ISortedView view = sortedSnapshot.GetViewBetween(keyA, keyE);

            List<byte[]> values = [];
            while (view.MoveNext())
            {
                values.Add(view.CurrentValue.ToArray());
            }

            Assert.That(values, Has.Count.EqualTo(3));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(values[0], Is.EqualTo(new byte[] { 1 }));
                Assert.That(values[1], Is.EqualTo(new byte[] { 2 })); // Old version
                Assert.That(values[2], Is.EqualTo(new byte[] { 3 }));
            }

            view.Dispose();
            snapshot.Dispose();
        }

        [Test]
        public void Can_use_batches()
        {
            SnapshotableMemDb memDb = new();
            using (IWriteBatch batch = memDb.StartWriteBatch())
            {
                batch.Set(TestItem.KeccakA, _sampleValue);
            }

            byte[] retrieved = memDb.Get(TestItem.KeccakA)!;
            Assert.That(retrieved, Is.EqualTo(_sampleValue));
        }

        [Test]
        public void Can_get_all_ordered()
        {
            SnapshotableMemDb memDb = new();

            memDb.Set(TestItem.KeccakE, _sampleValue);
            memDb.Set(TestItem.KeccakC, _sampleValue);
            memDb.Set(TestItem.KeccakA, _sampleValue);
            memDb.Set(TestItem.KeccakB, _sampleValue);
            memDb.Set(TestItem.KeccakD, _sampleValue);

            IEnumerable<KeyValuePair<byte[], byte[]>> orderedItems = memDb.GetAll(true);

            Assert.That(System.Linq.Enumerable.Count(orderedItems), Is.EqualTo(5));

            byte[][] keys = orderedItems.Select(kvp => kvp.Key).ToArray();
            for (int i = 0; i < keys.Length - 1; i++)
            {
                Assert.That(Bytes.BytesComparer.Compare(keys[i], keys[i + 1]), Is.LessThan(0), $"Keys should be in ascending order at position {i}");
            }
        }

        [Test]
        public void Snapshot_FirstKey_and_LastKey_work()
        {
            SnapshotableMemDb memDb = new();
            byte[] keyA = new byte[] { 0x01 };
            byte[] keyB = new byte[] { 0x02 };
            byte[] keyC = new byte[] { 0x03 };

            memDb.Set(keyA, _sampleValue);
            memDb.Set(keyB, _sampleValue);

            IKeyValueStoreSnapshot snapshot = memDb.CreateSnapshot();

            memDb.Set(keyC, _sampleValue);  // Add after snapshot

            ISortedKeyValueStore sortedSnapshot = (ISortedKeyValueStore)snapshot;
            byte[]? firstKey = sortedSnapshot.FirstKey;
            byte[]? lastKey = sortedSnapshot.LastKey;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstKey, Is.Not.Null);
                Assert.That(lastKey, Is.Not.Null);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstKey, Is.EqualTo(keyA));  // 0x01
                Assert.That(lastKey, Is.EqualTo(keyB));   // 0x02 (not keyC which was added after)
            }

            snapshot.Dispose();
        }

        [Test]
        public void Snapshot_survives_pruning_when_newer_snapshot_disposed()
        {
            // Use default (pruning enabled) to verify the fix
            SnapshotableMemDb memDb = new();

            // Write key A at version 1
            memDb.Set(TestItem.KeccakA, new byte[] { 1 });

            // Write key B at version 2
            memDb.Set(TestItem.KeccakB, new byte[] { 2 });

            // Create snapshot1 at version 2 (sees both keys)
            IKeyValueStoreSnapshot snapshot1 = memDb.CreateSnapshot();

            // Update key A at version 3
            memDb.Set(TestItem.KeccakA, new byte[] { 3 });

            // Create snapshot2 at version 3
            IKeyValueStoreSnapshot snapshot2 = memDb.CreateSnapshot();

            // Dispose snapshot2 - triggers PruneVersionsOlderThan(2)
            snapshot2.Dispose();

            // snapshot1 should still see the original value for key A
            byte[]? valueA = snapshot1.Get(TestItem.KeccakA);
            Assert.That(valueA, Is.Not.Null, "snapshot1 at version 2 should still see key A written at version 1");
            Assert.That(valueA, Is.EqualTo(new byte[] { 1 }));

            // Key B should still work
            byte[]? valueB = snapshot1.Get(TestItem.KeccakB);
            Assert.That(valueB, Is.EqualTo(new byte[] { 2 }));

            snapshot1.Dispose();
        }

        [Test]
        public void Snapshot_survives_disposal_of_another_snapshot_at_the_same_version([Values] bool newerSnapshotOpen, [Values] bool clearBeforeSnapshot)
        {
            SnapshotableMemDb memDb = new();
            memDb.Set(TestItem.KeccakA, _sampleValue);
            IKeyValueStoreSnapshot otherSnapshot = memDb.CreateSnapshot();
            if (clearBeforeSnapshot)
            {
                memDb.Clear();
                memDb.Set(TestItem.KeccakA, _sampleValue);
            }
            using IKeyValueStoreSnapshot snapshot = memDb.CreateSnapshot();
            memDb.Set(TestItem.KeccakA, _sampleValue2);
            memDb.Set(TestItem.KeccakB, _sampleValue2);
            using IKeyValueStoreSnapshot? newerSnapshot = newerSnapshotOpen ? memDb.CreateSnapshot() : null;

            otherSnapshot.Dispose();
            otherSnapshot.Dispose();

            Assert.That(snapshot.Get(TestItem.KeccakA), Is.EqualTo(_sampleValue));
        }

        [Test]
        public void View_keeps_its_version_after_later_writes([Values] bool snapshotOpen)
        {
            SnapshotableMemDb memDb = new();
            byte[] key = Bytes.FromHexString("0x01");
            memDb.Set(key, _sampleValue);
            IKeyValueStoreSnapshot? snapshot = snapshotOpen ? memDb.CreateSnapshot() : null;
            using ISortedView view = memDb.GetViewBetween(key, Bytes.FromHexString("0x02"));
            memDb.Set(key, _sampleValue2);
            snapshot?.Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(view.MoveNext(), Is.True);
                Assert.That(view.CurrentValue.ToArray(), Is.EqualTo(_sampleValue));
            }
        }

        [Test]
        public void NeverPrune_option_disables_pruning()
        {
            SnapshotableMemDb memDb = new(neverPrune: true);

            memDb.Set(TestItem.KeccakA, new byte[] { 1 });
            IKeyValueStoreSnapshot snapshot1 = memDb.CreateSnapshot();

            memDb.Set(TestItem.KeccakA, new byte[] { 2 });
            IKeyValueStoreSnapshot snapshot2 = memDb.CreateSnapshot();

            // Dispose in any order - no pruning should occur
            snapshot2.Dispose();

            // snapshot1 should still work
            byte[]? value = snapshot1.Get(TestItem.KeccakA);
            Assert.That(value, Is.EqualTo(new byte[] { 1 }));

            snapshot1.Dispose();
        }
    }
}
