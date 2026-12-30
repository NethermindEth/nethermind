// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using NUnit.Framework;

namespace Nethermind.Db.Test;

[Parallelizable(ParallelScope.All)]
public class ReadOnlyDbTests
{
    [Test]
    public void Ordered_full_enumerations_merge_the_in_memory_writes_into_the_wrapped_keys()
    {
        using MemDb wrapped = new();
        foreach (byte key in (byte[])[1, 3, 5]) wrapped.Set([key], [key]);
        using ReadOnlyDb db = new(wrapped, createInMemWriteStore: true);
        db.Set([4], [4]);
        db.Set([0], [0]);
        db.Set([3], [33]);

        byte[][] keys = [[0], [1], [3], [4], [5]];
        byte[][] values = [[0], [1], [33], [4], [5]];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.GetAll(ordered: true).Select(static item => item.Key), Is.EqualTo(keys));
            Assert.That(db.GetAll(ordered: true).Select(static item => item.Value), Is.EqualTo(values));
            Assert.That(db.GetAllKeys(ordered: true), Is.EqualTo(keys));
            Assert.That(db.GetAllValues(ordered: true), Is.EqualTo(values), "an in-memory write overrides the wrapped value, as it does for a read");
        }
    }

    [Test]
    public void Atomic_batch_publishes_to_the_in_memory_store_only_on_commit()
    {
        using MemDb wrapped = new();
        wrapped.Set([1], [1]);
        using ReadOnlyDb db = new(wrapped, createInMemWriteStore: true);

        using (IAtomicWriteBatch aborted = db.StartAtomicWriteBatch())
        {
            aborted.Set([2], [2]);
            aborted.PutSpan([1], [11]);
        }

        IAtomicWriteBatch committed = db.StartAtomicWriteBatch();
        committed.Set([3], [3]);
        committed.PutSpan([1], [12]);
        Assert.That(db.Get([3]), Is.Null, "pending writes stay invisible until the commit");
        committed.Commit();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.Get([2]), Is.Null, "a batch disposed without a commit leaves nothing behind");
            Assert.That(db.Get([3]), Is.EqualTo(new byte[] { 3 }));
            Assert.That(db.Get([1]), Is.EqualTo(new byte[] { 12 }));
            Assert.That(wrapped.Get([1]), Is.EqualTo(new byte[] { 1 }), "the wrapped DB is never written");
            Assert.That(wrapped.Get([3]), Is.Null);
            Assert.That(() => committed.Set([4], [4]), Throws.TypeOf<ObjectDisposedException>());
        }
    }

    [Test]
    public void Atomic_batch_is_refused_without_an_in_memory_write_store()
    {
        using MemDb wrapped = new();
        using ReadOnlyDb db = new(wrapped, createInMemWriteStore: false);
        Assert.That(() => db.StartAtomicWriteBatch(), Throws.InvalidOperationException);
    }

    [Test]
    [CancelAfter(60_000)]
    public void Atomic_batch_commit_is_never_observed_partially_by_a_concurrent_reader()
    {
        const int batches = 200;
        const int fillerKeys = 2_000;
        byte[] first = [0];
        byte[] last = [2];
        using MemDb wrapped = new();
        using ReadOnlyDb db = new(wrapped, createInMemWriteStore: true);

        static int Read(ReadOnlyDb db, byte[] key) => db.Get(key) is { } value ? BinaryPrimitives.ReadInt32BigEndian(value) : 0;

        using CancellationTokenSource done = new();
        Task<string?> reader = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                int firstValue = Read(db, first);
                int lastValue = Read(db, last);
                if (lastValue < firstValue) return $"saw batch {firstValue} for the first key but batch {lastValue} for the last key";
            }

            return null;
        });

        byte[] filler = new byte[5];
        filler[0] = 1;
        for (int batch = 1; batch <= batches && !reader.IsCompleted; batch++)
        {
            byte[] value = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(value, batch);
            using IAtomicWriteBatch writeBatch = db.StartAtomicWriteBatch();
            writeBatch.Set(first, value);
            for (int i = 0; i < fillerKeys; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(filler.AsSpan(1), i);
                writeBatch.PutSpan(filler, value);
            }

            writeBatch.Set(last, value);
            writeBatch.Commit();
        }

        done.Cancel();
        Assert.That(reader.Result, Is.Null, "a batch becomes visible to readers in a single step");
    }

    [Test]
    [CancelAfter(60_000)]
    public void Direct_write_made_once_a_batch_is_visible_is_not_overwritten_by_its_publication(CancellationToken token)
    {
        using MemDb wrapped = new();
        using ReadOnlyDb db = new(wrapped, createInMemWriteStore: true);
        for (int round = 0; round < 5; round++)
        {
            db.ClearTempChanges();
            CommitLongBatchEndingWithB(db, () => db.Set(B, [99]), token);
            Assert.That(db.Get(B), Is.EqualTo(new byte[] { 99 }), $"round {round}: the write made after the batch became visible wins");
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public void Enumeration_once_a_batch_is_visible_sees_the_whole_batch_with_final_values(CancellationToken token)
    {
        using MemDb wrapped = new();
        using ReadOnlyDb db = new(wrapped, createInMemWriteStore: true);
        for (int round = 0; round < 5; round++)
        {
            db.ClearTempChanges();
            byte[][]? keys = null;
            KeyValuePair<byte[], byte[]>[]? ordered = null;
            CommitLongBatchEndingWithB(db, () =>
            {
                keys = db.GetAllKeys().ToArray();
                ordered = db.GetAll(ordered: true).ToArray();
            }, token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(keys, Has.Length.EqualTo(FillerKeys + 2), $"round {round}: unordered keys");
                Assert.That(keys, Has.Some.EqualTo(B), $"round {round}: unordered keys");
                Assert.That(ordered, Has.Length.EqualTo(FillerKeys + 2), $"round {round}: ordered items");
                Assert.That(ordered!.Single(static item => item.Key.AsSpan().SequenceEqual(A)).Value, Is.EqualTo(FinalA), $"round {round}: a repeated key shows only its last write");
            }
        }
    }

    private const int FillerKeys = 100_000;
    private static readonly byte[] A = [0];
    private static readonly byte[] B = [2];
    private static readonly byte[] FinalA = [0, 0, 3, 232];

    /// <summary>
    /// Commits distinct filler keys, repeated writes to <see cref="A"/> and finally B=22, running <paramref name="onVisible"/> on another thread once B=22 is readable.
    /// The observer stops when <paramref name="token"/> is cancelled or the commit fails, so a regression fails the test instead of hanging it.
    /// </summary>
    private static void CommitLongBatchEndingWithB(ReadOnlyDb db, Action onVisible, CancellationToken token)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken stopToken = stop.Token;
        using ManualResetEventSlim started = new();
        Task observer = Task.Factory.StartNew(() =>
        {
            started.Set();
            while (db.Get(B) is not [22]) stopToken.ThrowIfCancellationRequested();
            onVisible();
        }, stopToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        bool committed = false;
        try
        {
            started.Wait(token);
            CommitBatch(db);
            committed = true;
        }
        finally
        {
            if (!committed) stop.Cancel();
        }

        observer.Wait(token);
    }

    private static void CommitBatch(ReadOnlyDb db)
    {
        using IAtomicWriteBatch batch = db.StartAtomicWriteBatch();
        byte[] filler = new byte[5];
        filler[0] = 1;
        for (int i = 0; i < FillerKeys; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(filler.AsSpan(1), i);
            batch.PutSpan(filler, filler);
        }

        byte[] value = new byte[4];
        for (int i = 1; i <= 1000; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(value, i);
            batch.PutSpan(A, value);
        }

        batch.Set(B, [22]);
        batch.Commit();
    }
}
