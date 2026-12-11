// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Network.P2P.Subprotocols.Eth;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth;

public class PooledTransactionRequestsTests
{
    [Test]
    public void Unused_tracker_can_be_disposed_before_first_request()
    {
        TrackingPool pool = new();
        using PooledTransactionRequests requests = new(2048, pool);
        Assert.That(requests.TryClaim(1, out _), Is.False);
        requests.Dispose();
        requests.Add(1, [TestItem.KeccakA.ValueHash256]);
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(requests.TryClaim(1, out _), Is.False);
#pragma warning restore NUnit2045
        Assert.That(pool.Count, Is.Zero);
    }

    [Test]
    public void Snapshot_survives_source_disposal_and_tracker_disposal([Values(0, 1, 16, 17, 256)] int count)
    {
        TrackingPool pool = new();
        using PooledTransactionRequests requests = new(2, pool);
        ValueHash256[] hashes = new ValueHash256[count];
        hashes.AsSpan().Fill(TestItem.KeccakA.ValueHash256);
        requests.Add(1, hashes);
        hashes.AsSpan().Clear();

        Assert.That(requests.TryClaim(1, out PooledTransactionRequests.Request request), Is.True);
        using (request)
        {
            requests.Dispose();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pool.Count, Is.EqualTo(1));
                Assert.That(request.Hashes.Length, Is.EqualTo(count));
            }
            foreach (ValueHash256 hash in request.Hashes) Assert.That(hash, Is.EqualTo(TestItem.KeccakA.ValueHash256));
            Assert.That(requests.TryClaim(1, out _), Is.False);
        }
        Assert.That(pool.Count, Is.Zero);
        requests.Add(2, hashes);
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(requests.TryClaim(2, out _), Is.False);
#pragma warning restore NUnit2045
        Assert.That(pool.Count, Is.Zero);
    }

    [Test]
    public void Sparse_request_keeps_response_validation_without_retry_reporting()
    {
        TrackingPool pool = new();
        using PooledTransactionRequests requests = new(1, pool);
        requests.Add(1, [TestItem.KeccakA.ValueHash256], reportUndelivered: false);

        Assert.That(requests.TryClaim(1, out PooledTransactionRequests.Request request), Is.True);
        using (request)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.ShouldReportUndelivered, Is.False);
                Assert.That(request.Hashes.Length, Is.EqualTo(1));
            }
        }

        Assert.That(pool.Count, Is.Zero);
    }

    [Test]
    public void Snapshot_keeps_request_generations_with_hashes()
    {
        using PooledTransactionRequests requests = new(1);
        ValueHash256[] hashes = [TestItem.KeccakA.ValueHash256, TestItem.KeccakB.ValueHash256];
        long[] generations = [17, 29];

        requests.Add(1, hashes, generations);

        Assert.That(requests.TryClaim(1, out PooledTransactionRequests.Request request), Is.True);
        using (request)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.HashesMemory.ToArray(), Is.EqualTo(hashes));
                Assert.That(request.RequestGenerationsMemory.ToArray(), Is.EqualTo(generations));
            }
        }
    }

    [Test]
    public void Replacing_and_evicting_returns_snapshots_and_preserves_fifo()
    {
        TrackingPool pool = new();
        using PooledTransactionRequests requests = new(2, pool);
        requests.Add(1, [TestItem.KeccakA.ValueHash256]);
        requests.Add(2, [TestItem.KeccakA.ValueHash256]);
        requests.Add(1, [TestItem.KeccakB.ValueHash256]);
        requests.Add(3, [TestItem.KeccakC.ValueHash256]);
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(pool.Count, Is.EqualTo(2));
#pragma warning restore NUnit2045
        Assert.That(requests.TryClaim(2, out _), Is.False);
        Assert.That(requests.TryClaim(1, out PooledTransactionRequests.Request request), Is.True);
        using (request) Assert.That(request.Hashes[0], Is.EqualTo(TestItem.KeccakB.ValueHash256));
        requests.Dispose();
        requests.Dispose();
        Assert.That(pool.Count, Is.Zero);
    }

    [Test]
    public void Slot_reuse_matches_bounded_fifo([Values(1, 2, 17)] int capacity)
    {
        using PooledTransactionRequests requests = new(capacity);
        List<long> expected = [];
        Random random = new(42);
        for (int i = 0; i < 10000; i++)
        {
            long id = random.Next(capacity * 2);
            if (random.Next(2) == 0)
            {
                expected.Remove(id);
                if (expected.Count == capacity) expected.RemoveAt(0);
                expected.Add(id);
                requests.Add(id, [TestItem.KeccakA.ValueHash256]);
            }
            else
            {
                bool claimed = requests.TryClaim(id, out PooledTransactionRequests.Request request);
                Assert.That(claimed, Is.EqualTo(expected.Remove(id)));
                if (claimed) request.Dispose();
            }
        }
    }

    [Test]
    public void Concurrent_claim_eviction_and_disposal_return_each_rental_once()
    {
        TrackingPool pool = new();
        using PooledTransactionRequests requests = new(16, pool);
        Parallel.For(0, 10000, i =>
        {
            requests.Add(i, [TestItem.KeccakA.ValueHash256]);
            if (requests.TryClaim(i, out PooledTransactionRequests.Request request))
            {
                using (request) Assert.That(request.Hashes[0], Is.EqualTo(TestItem.KeccakA.ValueHash256));
            }
            if (i == 5000) requests.Dispose();
        });
        requests.Dispose();
        Assert.That(pool.Count, Is.Zero);
    }

    private sealed class TrackingPool : ArrayPool<ValueHash256>
    {
        private readonly HashSet<ValueHash256[]> _rented = [];
        public int Count => _rented.Count;

        public override ValueHash256[] Rent(int minimumLength)
        {
            ValueHash256[] array = new ValueHash256[minimumLength + 3];
            lock (_rented) _rented.Add(array);
            return array;
        }

        public override void Return(ValueHash256[] array, bool clearArray = false)
        {
            lock (_rented) Assert.That(_rented.Remove(array), Is.True, "Buffer returned twice");
            array.AsSpan().Clear();
        }
    }
}
