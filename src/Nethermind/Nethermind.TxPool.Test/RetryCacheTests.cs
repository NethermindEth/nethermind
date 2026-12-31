// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Collections;
using Nethermind.Core.Test.Threading;
using Nethermind.Logging;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.TxPool.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class RetryCacheTests
{
    public readonly struct ResourceId(int value) : IEquatable<ResourceId>, IHash64bit<ResourceId>
    {
        public readonly int Value = value;
        public bool Equals(ResourceId other) => Value == other.Value;
        public bool Equals(in ResourceId other) => Value == other.Value;
        public override bool Equals([NotNullWhen(true)] object? obj) => obj is ResourceId other && Equals(other);
        public override int GetHashCode() => Value;
        public long GetHashCode64() => Value * unchecked((long)0x9E3779B97F4A7C15UL);
        public static implicit operator ResourceId(int value) => new(value);
    }

    public readonly struct ResourceRequestMessage : INew<ResourceId, ResourceRequestMessage>
    {
        public ResourceId Resource { get; init; }
        public static ResourceRequestMessage New(ResourceId resourceId) => new() { Resource = resourceId };
    }

    public readonly struct CollisionResourceId(int value) : IEquatable<CollisionResourceId>, IHash64bit<CollisionResourceId>
    {
        public readonly int Value = value;
        public bool Equals(CollisionResourceId other) => Value == other.Value;
        public bool Equals(in CollisionResourceId other) => Value == other.Value;
        public override bool Equals([NotNullWhen(true)] object? obj) => obj is CollisionResourceId other && Equals(other);
        public override int GetHashCode() => 0;
        public long GetHashCode64() => 0;
    }

    public readonly struct CollisionRequestMessage : INew<CollisionResourceId, CollisionRequestMessage>
    {
        public static CollisionRequestMessage New(CollisionResourceId resourceId) => new();
    }

    private sealed class CollisionHandler : IMessageHandler<CollisionRequestMessage>
    {
        public void HandleMessage(CollisionRequestMessage message) { }
    }

    private sealed class BlockingHashState : IDisposable
    {
        private int _blocking;
        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Continue = new();

        public void Block() => Volatile.Write(ref _blocking, 1);

        public long GetHashCode64(int value)
        {
            if (Volatile.Read(ref _blocking) != 0)
            {
                Entered.Set();
                Continue.Wait();
            }

            return value;
        }

        public void Dispose()
        {
            Entered.Dispose();
            Continue.Dispose();
        }
    }

    private readonly struct BlockingResourceId(int value, BlockingHashState state) : IEquatable<BlockingResourceId>, IHash64bit<BlockingResourceId>
    {
        public readonly int Value = value;
        public bool Equals(BlockingResourceId other) => Value == other.Value;
        public bool Equals(in BlockingResourceId other) => Value == other.Value;
        public override bool Equals([NotNullWhen(true)] object? obj) => obj is BlockingResourceId other && Equals(other);
        public override int GetHashCode() => Value;
        public long GetHashCode64() => state.GetHashCode64(Value);
    }

    private readonly struct BlockingRequestMessage : INew<BlockingResourceId, BlockingRequestMessage>
    {
        public static BlockingRequestMessage New(BlockingResourceId resourceId) => new();
    }

    private sealed class BlockingHandler : IMessageHandler<BlockingRequestMessage>
    {
        public void HandleMessage(BlockingRequestMessage message) { }
    }

    public interface ITestHandler : IMessageHandler<ResourceRequestMessage>;

    /// <summary>
    /// A test handler that tracks HandleMessage calls without using NSubstitute.
    /// </summary>
    private class TestHandler : ITestHandler
    {
        private int _handleMessageCallCount;
        public int HandleMessageCallCount => Volatile.Read(ref _handleMessageCallCount);
        public bool WasCalled => HandleMessageCallCount > 0;
        public Action<ResourceRequestMessage>? OnHandleMessage { get; set; }

        public virtual void HandleMessage(ResourceRequestMessage message)
        {
            Interlocked.Increment(ref _handleMessageCallCount);
            OnHandleMessage?.Invoke(message);
        }
    }

    private delegate void BatchCallback(ReadOnlySpan<ResourceId> resources);

    private class BatchTestHandler : TestHandler, IGenerationAwareBatchMessageHandler<ResourceRequestMessage, ResourceId>
    {
        private readonly Lock _lock = new();
        private readonly List<int> _batchResourceValues = [];
        private readonly List<long> _batchRequestGenerations = [];
        private int _handleMessagesCallCount;
        public BatchCallback? OnBatch { get; set; }

        public int HandleMessagesCallCount => Volatile.Read(ref _handleMessagesCallCount);

        public int[] BatchResourceValues
        {
            get
            {
                lock (_lock)
                {
                    return [.. _batchResourceValues];
                }
            }
        }

        public long[] BatchRequestGenerations
        {
            get
            {
                lock (_lock)
                {
                    return [.. _batchRequestGenerations];
                }
            }
        }

        public void HandleMessages(ReadOnlySpan<ResourceId> resourceIds)
        {
            Interlocked.Increment(ref _handleMessagesCallCount);
            lock (_lock)
            {
                for (int i = 0; i < resourceIds.Length; i++)
                {
                    _batchResourceValues.Add(resourceIds[i].Value);
                }
            }
            OnBatch?.Invoke(resourceIds);
        }

        public void HandleMessages(ReadOnlySpan<ResourceId> resourceIds, ReadOnlySpan<long> requestGenerations)
        {
            lock (_lock)
            {
                _batchRequestGenerations.AddRange(requestGenerations.ToArray());
            }

            HandleMessages(resourceIds);
        }
    }

    private sealed class ValueEqualBatchTestHandler : BatchTestHandler
    {
        public override bool Equals(object? obj) => obj is ValueEqualBatchTestHandler;
        public override int GetHashCode() => 0;
    }

    private CancellationTokenSource _cancellationTokenSource = null!;
    private RetryCache<ResourceRequestMessage, ResourceId> _cache = null!;
    private ManualTimeProvider _timeProvider = null!;

    // Short cache timeout so retries fire quickly (~600ms); generous assertion timeout for slow CI
    private const int CacheTimeoutMs = 500;
    private const int AssertTimeoutMs = 10_000;
    private const int MaxRetryRequests = 4;

    [SetUp]
    public void Setup()
    {
        _cancellationTokenSource = new CancellationTokenSource();
        _timeProvider = new ManualTimeProvider();
        _cache = new(
            TestLogManager.Instance,
            _timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: _cancellationTokenSource.Token);
        Assert.That(_timeProvider.TimerCreated.IsCompleted, Is.True);
    }

    [Test]
    public void Local_refusal_retries_the_only_announcer_without_spending_alternate_attempts()
    {
        const int count = 100;
        BatchTestHandler source = new();
        bool refused = true;
        source.OnBatch = resources =>
        {
            foreach (ref readonly ResourceId resource in resources)
            {
                if (refused) Assert.That(_cache.TryDeferRequest(in resource, source), Is.True);
                else _cache.Received(resource);
            }
        };
        for (int index = 0; index < count; index++)
        {
            ResourceId resource = index;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_cache.Announced(in resource, source), Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(_cache.TryDeferRequest(in resource, source), Is.True);
                Assert.That(_cache.TryDeferRequest(in resource, source), Is.True);
            }
        }

        for (int attempt = 1; attempt <= 6; attempt++)
        {
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            _cache.ProcessRetryTick();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(source.BatchResourceValues.Length, Is.EqualTo(count * attempt));
                Assert.That(_cache.TrackedRequestsInUse, Is.EqualTo(count));
                Assert.That(_cache.ResourcesInRetryQueue, Is.EqualTo(count));
            }
        }

        refused = false;
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.BatchResourceValues.GroupBy(static resource => resource)
                .Select(static group => group.Count()), Is.All.EqualTo(7));
            Assert.That(_cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
        }
    }

    [Test]
    public async Task Unsent_overflow_requests_keep_the_original_source_within_their_own_bound()
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance,
            _timeProvider, timeoutMs: CacheTimeoutMs, maxPendingResourcesPerHandler: 1, overflowRequestLimit: 8192);
        BatchTestHandler source = new();
        Assert.That(cache.Announced(-1, source), Is.EqualTo(AnnounceResult.RequestRequired));
        for (int index = 0; index < 4096; index++)
        {
            ResourceId resource = index;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.Announced(in resource, source), Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(cache.TryDeferRequest(in resource, source), Is.True);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Announced(4096, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.TryDeferRequest(4096, source), Is.False);
        }
        cache.Received(0);
        Assert.That(cache.TryDeferRequest(4096, source), Is.True);
        for (int tick = 0; tick < 4096 / 256; tick++)
        {
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 5));
            cache.ProcessRetryTick();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.BatchResourceValues, Is.EquivalentTo(Enumerable.Range(1, 4096)));
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Announced(-2, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.Announced(4097, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.TryDeferRequest(4097, source), Is.True, "sent overflow slots become reusable after their actual request timeout");
        }
        await cache.DisposeAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            Assert.That(cache.ResourcesInRetryQueue, Is.Zero);
        }
    }

    [Test]
    public async Task Deferred_overflow_budget_survives_generation_rotation_and_releases_on_receipt()
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance,
            _timeProvider, timeoutMs: CacheTimeoutMs, maxPendingResourcesPerHandler: 1, overflowRequestLimit: 1);
        BatchTestHandler source = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Announced(0, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.Announced(1, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.TryDeferRequest(1, source), Is.True);
        }
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs * 2));
        Assert.That(cache.Announced(2, source), Is.EqualTo(AnnounceResult.Delayed),
            "rotating hash-only generations must not free the transferred unsent request budget");
        cache.Received(1);
        Assert.That(cache.Announced(2, source), Is.EqualTo(AnnounceResult.RequestRequired));
        cache.Received(2);
        cache.Received(0);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.ResourcesInRetryQueue, Is.Zero);
        }
    }

    [Test]
    public async Task Local_refusal_reuses_the_original_sources_pending_slot()
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance,
            _timeProvider, timeoutMs: CacheTimeoutMs, maxPendingResourcesPerHandler: 2);
        BatchTestHandler source = new();
        for (int index = 0; index < 2; index++)
        {
            ResourceId resource = index;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.Announced(in resource, source), Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(cache.TryDeferRequest(in resource, source), Is.True);
            }
        }
        Assert.That(cache.Announced(2, source), Is.EqualTo(AnnounceResult.Delayed));
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.BatchResourceValues, Is.EquivalentTo(new[] { 0, 1 }));
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(2));
            Assert.That(cache.Announced(2, source), Is.EqualTo(AnnounceResult.Delayed));
        }
        cache.Received(0);
        Assert.That(cache.Announced(2, source), Is.EqualTo(AnnounceResult.RequestRequired));
        cache.Received(1);
        cache.Received(2);
        Assert.That(cache.TrackedRequestsInUse, Is.Zero);
    }

    [Test]
    public void Local_refusal_uses_an_alternate_announcer_before_retrying_the_refused_source()
    {
        ResourceId resource = 1;
        BatchTestHandler refused = new();
        BatchTestHandler available = new();
        available.OnBatch = resources =>
        {
            foreach (ref readonly ResourceId received in resources) _cache.Received(received);
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.Announced(in resource, refused), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(_cache.TryDeferRequest(in resource, refused), Is.True);
            Assert.That(_cache.Announced(in resource, available), Is.EqualTo(AnnounceResult.Delayed));
        }

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.BatchResourceValues, Is.Empty);
            Assert.That(available.BatchResourceValues, Is.EqualTo(new[] { 1 }));
            Assert.That(_cache.TrackedRequestsInUse, Is.Zero);
        }
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
    }

    [Test]
    public async Task Local_refusal_racing_delivery_releases_both_handler_slots()
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance,
            _timeProvider, timeoutMs: CacheTimeoutMs, maxPendingResourcesPerHandler: 2);
        TestHandler source = new();
        for (int attempt = 0; attempt < 100; attempt++)
        {
            ResourceId resource = attempt;
            Assert.That(cache.Announced(in resource, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Parallel.Invoke(() => cache.TryDeferRequest(in resource, source), () => cache.Received(resource));
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Announced(100, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.Announced(101, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(2));
        }
        cache.Received(100);
        cache.Received(101);
    }

    [Test]
    public async Task Local_refusal_after_delivery_released_the_source_keeps_no_source_account()
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance,
            _timeProvider, timeoutMs: CacheTimeoutMs);
        IdHookPeerHandler source = new(TestItem.PublicKeyA);
        ResourceId resource = 1;
        Assert.That(cache.Announced(in resource, source), Is.EqualTo(AnnounceResult.RequestRequired));

        // The refusal reads the source identity before taking its account; the delivery completes in between and
        // releases the source's only slot.
        bool delivered = false;
        source.ReadingId = () =>
        {
            cache.Received(resource);
            delivered = true;
        };
        bool deferred = cache.TryDeferRequest(in resource, source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(delivered, Is.True);
            Assert.That(deferred, Is.False);
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.HandlerReferences(source), Is.EqualTo((0, 0)));
            Assert.That(cache.SourceAccounts, Is.Zero);
        }
    }

    [TearDown]
    public async Task TearDown()
    {
        await _cancellationTokenSource.CancelAsync();
        await _cache.DisposeAsync();
        _cancellationTokenSource.Dispose();
    }

    [Test]
    public void Announced_SameResourceDifferentNode_ReturnsEnqueued()
    {
        AnnounceResult result1 = _cache.Announced(1, new TestHandler());
        AnnounceResult result2 = _cache.Announced(1, new TestHandler());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result1, Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(result2, Is.EqualTo(AnnounceResult.Delayed));
        }
    }

    [Test]
    public void TryDefer_GrantsOneDeferralPerRequestSent([Values(0, 1, 4)] int retryPeers)
    {
        TestHandler source = new();
        TestHandler[] peers = new TestHandler[retryPeers];
        Assert.That(_cache.Announced(1, source), Is.EqualTo(AnnounceResult.RequestRequired));
        for (int i = 0; i < peers.Length; i++)
        {
            peers[i] = new TestHandler();
            Assert.That(_cache.Announced(1, peers[i]), Is.EqualTo(AnnounceResult.Delayed));
        }

        int granted = 0;
        for (int requestsSent = 1; requestsSent <= retryPeers + 1; requestsSent++)
        {
            for (int resend = 0; resend < 3; resend++)
            {
                if (_cache.TryDefer(1)) granted++;
            }

            Assert.That(granted, Is.EqualTo(requestsSent));
            _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            int retriesSent = Math.Min(requestsSent, retryPeers);
            Assert.That(() => peers.Sum(static peer => peer.HandleMessageCallCount), Is.EqualTo(retriesSent).After(AssertTimeoutMs, 10));
        }

        Assert.That(() => _cache.TrackedRequestsInUse, Is.Zero.After(AssertTimeoutMs, 10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.TryDefer(1), Is.False);
            Assert.That(granted, Is.EqualTo(retryPeers + 1));
            Assert.That(source.WasCalled, Is.False);
        }
    }

    [Test]
    public void TryAwaitAnnouncement_LetsOneAnnouncerRequestAnUnrequestedResource([Values] bool claimedWhileKnown)
    {
        TestHandler claimant = new();
        TestHandler retryPeer = new();
        Assert.That(_cache.TryAwaitAnnouncement(1), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.TryAwaitAnnouncement(1), Is.True, "a resend of the same unrequested resource");
            Assert.That(_cache.TryDefer(1), Is.False, "nothing was requested, so nothing is owed a deferral");
        }

        AnnounceResult claim = claimedWhileKnown
            ? _cache.TryClaimUnrequested(1, claimant) ? AnnounceResult.RequestRequired : AnnounceResult.Delayed
            : _cache.Announced(1, claimant);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim, Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(_cache.TryClaimUnrequested(1, retryPeer), Is.False);
            Assert.That(_cache.Announced(1, retryPeer), Is.EqualTo(AnnounceResult.Delayed));
            Assert.That(_cache.TryAwaitAnnouncement(1), Is.False, "claimed, so a delivery is the claimant's response");
            Assert.That(_cache.TryDefer(1), Is.True);
            Assert.That(_cache.TryDefer(1), Is.False);
        }
    }

    [Test]
    public void TryAwaitAnnouncement_ClaimStartsAFullTimeout()
    {
        TestHandler claimant = new();
        TestHandler laterPeer = new();
        Assert.That(_cache.TryAwaitAnnouncement(1), Is.True);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs * 3 / 4));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.Announced(1, claimant), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(_cache.Announced(1, laterPeer), Is.EqualTo(AnnounceResult.Delayed));
        }

        // Past the push's deadline, inside the claim's: the claimed request is still in flight.
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
        _cache.ProcessRetryTick();
        Assert.That(laterPeer.WasCalled, Is.False, "a late claim must get a full timeout before a retry");

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2 + 1));
        _cache.ProcessRetryTick();
        Assert.That(laterPeer.HandleMessageCallCount, Is.EqualTo(1), "once the claim's own timeout passes, the next announcer is asked");
        _cache.Received(1);
    }

    [Test]
    public void TryAwaitAnnouncement_ClaimRacingExpiryKeepsALiveLifecycle()
    {
        const int attempts = 1_000;
        for (int resourceId = 0; resourceId < attempts; resourceId++)
        {
            Assert.That(_cache.TryAwaitAnnouncement(resourceId), Is.True);
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs + 1));

            bool claimed = false;
            Parallel.Invoke(
                _cache.ProcessRetryTick,
                () => claimed = _cache.TryClaimUnrequested(resourceId, new TestHandler()));

            // Expiry losing to the claim must not leave it a deactivated bag, or the claimed request is owed no deferral.
            if (claimed) Assert.That(_cache.TryDefer(resourceId), Is.True, $"attempt {resourceId}");
            _cache.Received(resourceId);
        }
    }

    [Test]
    public void TryAwaitAnnouncement_ExpiresUnclaimedWithoutRequesting()
    {
        Assert.That(_cache.TryAwaitAnnouncement(1), Is.True);
        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => _cache.TrackedRequestsInUse, Is.Zero.After(AssertTimeoutMs, 10));

        TestHandler announcer = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
            Assert.That(_cache.TryClaimUnrequested(1, announcer), Is.False);
            Assert.That(_cache.Announced(1, announcer), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(_cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.Delayed), "a fresh lifecycle, not one left firing");
        }
    }

    [Test]
    public void Announced_AfterTimeout_ExecutesOneRetryPerTimeout()
    {
        TestHandler request1 = new();
        TestHandler request2 = new();
        TestHandler request3 = new();

        _cache.Announced(1, request1);
        _cache.Announced(1, request2);
        _cache.Announced(1, request3);

        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(
            () => request2.HandleMessageCallCount + request3.HandleMessageCallCount,
            Is.EqualTo(1).After(AssertTimeoutMs, 10));
        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                () => request2.HandleMessageCallCount + request3.HandleMessageCallCount,
                Is.EqualTo(2).After(AssertTimeoutMs, 10));
            Assert.That(request1.WasCalled, Is.False);
        }
    }

    [Test]
    public void Announced_MultipleResources_ExecutesAllRetryRequestsExceptInitialOne()
    {
        TestHandler request1 = new();
        TestHandler request2 = new();
        TestHandler request3 = new();
        TestHandler request4 = new();

        _cache.Announced(1, request1);
        _cache.Announced(1, request2);
        _cache.Announced(2, request3);
        _cache.Announced(2, request4);

        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => request2.WasCalled, Is.True.After(AssertTimeoutMs, 100));
        Assert.That(() => request4.WasCalled, Is.True.After(AssertTimeoutMs, 100));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request1.WasCalled, Is.False);
            Assert.That(request3.WasCalled, Is.False);
        }
    }

    [Test]
    [NonParallelizable]
    public void Announced_MultipleResourcesForSameBatchHandler_ExecutesOneBatchedRetryRequest()
    {
        TestHandler request1 = new();
        TestHandler request3 = new();
        BatchTestHandler batchRequest = new();

        _cache.Announced(1, request1);
        _cache.Announced(1, batchRequest);
        _cache.Announced(2, request3);
        _cache.Announced(2, batchRequest);

        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => batchRequest.HandleMessagesCallCount, Is.EqualTo(1).After(AssertTimeoutMs, 100));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchRequest.BatchResourceValues, Is.EquivalentTo(new[] { 1, 2 }));
            Assert.That(batchRequest.HandleMessageCallCount, Is.Zero);
            Assert.That(request1.WasCalled, Is.False);
            Assert.That(request3.WasCalled, Is.False);
        }
    }

    [Test]
    public async Task Announced_OverlappingBatchHandlers_DistributesActualIdentities()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            BatchTestHandler sharedHandler = new();
            BatchTestHandler otherHandler = new();

            cache.Announced(1, new TestHandler());
            cache.Announced(1, sharedHandler);
            cache.Announced(2, new TestHandler());
            cache.Announced(2, sharedHandler);
            cache.Announced(2, otherHandler);

            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            cache.ProcessRetryTick();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sharedHandler.HandleMessagesCallCount, Is.EqualTo(1));
                Assert.That(sharedHandler.BatchResourceValues, Is.EquivalentTo(new[] { 1 }));
                Assert.That(otherHandler.BatchResourceValues, Is.EquivalentTo(new[] { 2 }));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_PreferredBatchAtFairShareWithoutAlternate_StillMakesProgress()
    {
        const int resourceCount = 65;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            BatchTestHandler sharedHandler = new();

            for (int resourceId = 1; resourceId <= resourceCount; resourceId++)
            {
                cache.Announced(resourceId, new TestHandler());
                cache.Announced(resourceId, sharedHandler);
            }

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));

            Assert.That(() => sharedHandler.HandleMessagesCallCount, Is.EqualTo(1).After(AssertTimeoutMs, 10));
            Assert.That(sharedHandler.BatchResourceValues, Has.Length.EqualTo(resourceCount));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_ValueEqualBatchHandlers_GroupsByReference()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            ValueEqualBatchTestHandler firstHandler = new();
            ValueEqualBatchTestHandler secondHandler = new();

            cache.Announced(1, new TestHandler());
            cache.Announced(1, firstHandler);
            cache.Announced(2, new TestHandler());
            cache.Announced(2, secondHandler);

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));

            Assert.That(
                () => firstHandler.HandleMessagesCallCount + secondHandler.HandleMessagesCallCount,
                Is.EqualTo(2).After(AssertTimeoutMs, 10));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstHandler.BatchResourceValues, Is.EqualTo(new[] { 1 }));
                Assert.That(secondHandler.BatchResourceValues, Is.EqualTo(new[] { 2 }));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public void Received_RemovesResourceFromRetryQueue()
    {
        _cache.Announced(1, new TestHandler());
        _cache.Received(1);

        AnnounceResult result = _cache.Announced(1, new TestHandler());
        Assert.That(result, Is.EqualTo(AnnounceResult.RequestRequired));
    }

    [Test]
    public async Task RetryExpiryUsesMonotonicTime()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler controlHandler = new();
            TestHandler retryHandler = new();
            cache.Announced(1, new TestHandler());
            cache.Announced(1, controlHandler);

            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
            cache.Announced(2, new TestHandler());
            cache.Announced(2, retryHandler);

            timeProvider.JumpUtc(TimeSpan.FromDays(1));
            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
            Assert.That(() => controlHandler.WasCalled, Is.True.After(AssertTimeoutMs, 10));
            Assert.That(retryHandler.WasCalled, Is.False);

            timeProvider.JumpUtc(TimeSpan.FromDays(-2));
            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
            Assert.That(() => retryHandler.WasCalled, Is.True.After(AssertTimeoutMs, 10));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public void Received_BeforeTimeout_PreventsRetryExecution()
    {
        TestHandler request1 = new();
        TestHandler request2 = new();
        TestHandler request3 = new();

        _cache.Announced(1, request1);
        _cache.Announced(1, request2);
        _cache.Announced(1, request3);
        _cache.Received(1);

        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => _cache.ResourcesInRetryQueue, Is.Zero.After(AssertTimeoutMs, 10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request1.WasCalled, Is.False);
            Assert.That(request2.WasCalled, Is.False);
            Assert.That(request3.WasCalled, Is.False);
        }
    }

    [Test]
    public async Task Clear_cache_after_timeout()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        ManualTimeProvider timeProvider = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxRetryRequests: MaxRetryRequests);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler[] handlers = new TestHandler[100];
            for (int i = 0; i < handlers.Length; i++)
            {
                handlers[i] = new TestHandler();
            }

            Parallel.For(0, 100, resourceId =>
                Parallel.For(0, handlers.Length, handlerIndex => cache.Announced(resourceId, handlers[handlerIndex])));

            for (int retry = 1; retry <= MaxRetryRequests; retry++)
            {
                timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
                Assert.That(() => GetTotalCalls(handlers), Is.EqualTo(retry * 100).After(AssertTimeoutMs, 10));
            }

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));

            Assert.That(() => cache.ResourcesInRetryQueue, Is.Zero.After(AssertTimeoutMs, 10));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task RetryExecution_DispatchesAtMost256ResourcesPerTickAndContinuesOnNextTick()
    {
        const int resourceCount = 257;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler retryHandler = new();
            for (int resourceId = 0; resourceId < resourceCount; resourceId++)
            {
                cache.Announced(resourceId, new TestHandler());
                cache.Announced(resourceId, retryHandler);
            }

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            Assert.That(() => retryHandler.HandleMessageCallCount, Is.EqualTo(256).After(AssertTimeoutMs, 10));

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(1));
            Assert.That(() => retryHandler.HandleMessageCallCount, Is.EqualTo(resourceCount).After(AssertTimeoutMs, 10));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public void RetryExecution_HandlesExceptions()
    {
        TestHandler faultyRequest = new() { OnHandleMessage = _ => throw new InvalidOperationException("Test exception") };
        TestHandler normalRequest = new();

        _cache.Announced(1, new TestHandler());
        _cache.Announced(1, faultyRequest);
        _cache.Announced(2, new TestHandler());
        _cache.Announced(2, normalRequest);

        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => normalRequest.WasCalled, Is.True.After(AssertTimeoutMs, 100));
    }

    [Test]
    public void Undelivered_RequestsTheNextAnnouncerWithoutWaitingForTheTimeout()
    {
        TestHandler source = new();
        TestHandler request2 = new();
        TestHandler request3 = new();

        _cache.Announced(1, source, out long sourceGeneration);
        _cache.Announced(1, request2);
        _cache.Announced(1, request3);

        _cache.Undelivered(1, source, sourceGeneration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request2.HandleMessageCallCount + request3.HandleMessageCallCount, Is.EqualTo(1));
            Assert.That(source.WasCalled, Is.False);
        }
    }

    [Test]
    public void Undelivered_RestartsTheTimeoutInsteadOfAddingOne()
    {
        TestHandler source = new();
        TestHandler request2 = new();
        TestHandler request3 = new();
        TestHandler request4 = new();

        _cache.Announced(1, source, out long sourceGeneration);
        _cache.Announced(1, request2);
        _cache.Announced(1, request3);
        _cache.Announced(1, request4);

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
        _cache.Undelivered(1, source, sourceGeneration);
        Assert.That(
            request2.HandleMessageCallCount + request3.HandleMessageCallCount + request4.HandleMessageCallCount,
            Is.EqualTo(1));

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2 + 1));
        _cache.ProcessRetryTick();
        Assert.That(
            request2.HandleMessageCallCount + request3.HandleMessageCallCount + request4.HandleMessageCallCount,
            Is.EqualTo(1),
            "the retired timeout must not make a second retry at its original deadline");

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
        _cache.ProcessRetryTick();
        Assert.That(
            request2.HandleMessageCallCount + request3.HandleMessageCallCount + request4.HandleMessageCallCount,
            Is.EqualTo(2),
            "one timeout must make one retry, not one for the retired timer as well");
    }

    [Test]
    public void Undelivered_WithoutAnotherAnnouncer_PreservesTrackingForLateAnnouncement()
    {
        TestHandler source = new();
        TestHandler lateAlternate = new();
        _cache.Announced(1, source, out long sourceGeneration);

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
        _cache.Undelivered(1, source, sourceGeneration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.TrackedRequestsInUse, Is.EqualTo(1));
            Assert.That(_cache.PendingHandlersInUse, Is.EqualTo(1));
            Assert.That(_cache.ResourcesInRetryQueue, Is.EqualTo(1));
        }

        Assert.That(_cache.Announced(1, lateAlternate), Is.EqualTo(AnnounceResult.Delayed));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.TrackedRequestsInUse, Is.EqualTo(1));
            Assert.That(_cache.PendingHandlersInUse, Is.EqualTo(2));
            Assert.That(lateAlternate.WasCalled, Is.False);
        }

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2 + 1));
        _cache.ProcessRetryTick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.WasCalled, Is.False);
            Assert.That(lateAlternate.HandleMessageCallCount, Is.EqualTo(1));
            Assert.That(_cache.TrackedRequestsInUse, Is.EqualTo(1));
            Assert.That(_cache.ResourcesInRetryQueue, Is.EqualTo(1));
            Assert.That(_cache.PendingHandlersInUse, Is.EqualTo(1));
        }

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lateAlternate.HandleMessageCallCount, Is.EqualTo(1));
            Assert.That(_cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
            Assert.That(_cache.PendingHandlersInUse, Is.Zero);
        }
    }

    [Test]
    public void Undelivered_ForAResourceNotAwaited_DoesNothing()
    {
        TestHandler source = new();
        TestHandler request2 = new();
        _cache.Announced(1, source, out long sourceGeneration);
        _cache.Announced(1, request2);
        _cache.Received(1);

        _cache.Undelivered(1, source, sourceGeneration);
        _cache.Undelivered(2, source, sourceGeneration);

        Assert.That(request2.WasCalled, Is.False);
    }

    [Test]
    public void Undelivered_FromAForeignHandler_DoesNotAdvanceTheRetry()
    {
        TestHandler source = new();
        TestHandler request2 = new();
        TestHandler foreign = new();
        _cache.Announced(1, source, out long sourceGeneration);
        _cache.Announced(1, request2);

        _cache.Undelivered(1, foreign, sourceGeneration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request2.WasCalled, Is.False);
            Assert.That(_cache.ResourcesInRetryQueue, Is.EqualTo(1));
        }
    }

    [Test]
    public void Undelivered_StaleRequestGenerationDoesNotAdvanceAReusedPeerLifecycle()
    {
        TestHandler peer = new();
        TestHandler firstAlternate = new();
        TestHandler secondAlternate = new();

        AnnounceResult firstAdmission = _cache.Announced(1, peer, out long firstGeneration);
        AnnounceResult firstAlternateAdmission = _cache.Announced(1, firstAlternate);
        _cache.Received(1);

        AnnounceResult secondAdmission = _cache.Announced(1, peer, out long secondGeneration);
        bool generationsDiffer = secondGeneration != firstGeneration;
        AnnounceResult secondAlternateAdmission = _cache.Announced(1, secondAlternate);
        int retryQueueBeforeStaleResponse = _cache.ResourcesInRetryQueue;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstAdmission, Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(firstAlternateAdmission, Is.EqualTo(AnnounceResult.Delayed));
            Assert.That(secondAdmission, Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(generationsDiffer, Is.True);
            Assert.That(secondAlternateAdmission, Is.EqualTo(AnnounceResult.Delayed));
        }

        _cache.Undelivered(1, peer, firstGeneration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondAlternate.WasCalled, Is.False);
            Assert.That(_cache.ResourcesInRetryQueue, Is.EqualTo(retryQueueBeforeStaleResponse));
            Assert.That(_cache.TrackedRequestsInUse, Is.EqualTo(1));
        }

        _cache.Undelivered(1, peer, secondGeneration);
        Assert.That(secondAlternate.HandleMessageCallCount, Is.EqualTo(1));
    }

    [Test]
    public void Undelivered_FromTheCurrentHandler_AdvancesToTheNextRetry()
    {
        TestHandler source = new();
        BatchTestHandler request2 = new();
        BatchTestHandler request3 = new();
        _cache.Announced(1, source, out long sourceGeneration);
        _cache.Announced(1, request2);
        _cache.Announced(1, request3);

        _cache.Undelivered(1, source, sourceGeneration);
        BatchTestHandler current = request2.HandleMessagesCallCount is 1 ? request2 : request3;
        BatchTestHandler next = ReferenceEquals(current, request2) ? request3 : request2;

        _cache.Undelivered(1, source, sourceGeneration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(current.HandleMessagesCallCount, Is.EqualTo(1));
            Assert.That(next.HandleMessagesCallCount, Is.Zero);
            Assert.That(source.WasCalled, Is.False);
        }

        _cache.Undelivered(1, current, current.BatchRequestGenerations[0]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(current.HandleMessagesCallCount, Is.EqualTo(1));
            Assert.That(next.HandleMessagesCallCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Undelivered_BatchesRequestsForSameHandler()
    {
        TestHandler source = new();
        BatchTestHandler retry = new();
        BatchTestHandler finalRetry = new();
        ResourceId[] resources = [1, 2, 3];
        long[] sourceGenerations = new long[resources.Length];

        for (int i = 0; i < resources.Length; i++)
        {
            _cache.Announced(resources[i], source, out sourceGenerations[i]);
            _cache.Announced(resources[i], retry);
        }

        _cache.Undelivered(resources, sourceGenerations, source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retry.HandleMessagesCallCount, Is.EqualTo(1));
            Assert.That(retry.BatchResourceValues, Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(retry.BatchRequestGenerations, Has.Length.EqualTo(resources.Length));
            Assert.That(retry.BatchRequestGenerations, Has.All.GreaterThan(0));
            Assert.That(_cache.TrackedRequestsInUse, Is.EqualTo(resources.Length));
        }

        foreach (ResourceId resource in resources) _cache.Announced(resource, finalRetry);

        long[] retryGenerations = retry.BatchRequestGenerations;
        _cache.Undelivered(resources, retryGenerations, retry);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retryGenerations, Has.Length.EqualTo(resources.Length));
            Assert.That(retryGenerations, Has.All.GreaterThan(0));
            Assert.That(finalRetry.BatchResourceValues, Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(finalRetry.BatchRequestGenerations, Has.Length.EqualTo(resources.Length));
            Assert.That(finalRetry.BatchRequestGenerations, Has.All.GreaterThan(0));
        }

        foreach (ResourceId resource in resources) _cache.Received(resource);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(_cache.PendingHandlersInUse, Is.Zero);
        }
    }

    [Test]
    public void Undelivered_AfterTimeout_UsesThePeerThatReceivedTheRequest()
    {
        TestHandler source = new();
        BatchTestHandler request2 = new();
        BatchTestHandler request3 = new();
        _cache.Announced(1, source, out long sourceGeneration);
        _cache.Announced(1, request2);
        _cache.Announced(1, request3);

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();

        BatchTestHandler current = request2.HandleMessagesCallCount is 1 ? request2 : request3;
        BatchTestHandler next = ReferenceEquals(current, request2) ? request3 : request2;
        _cache.Undelivered(1, source, sourceGeneration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request2.HandleMessagesCallCount + request3.HandleMessagesCallCount, Is.EqualTo(1));
            Assert.That(next.HandleMessagesCallCount, Is.Zero);
            Assert.That(source.WasCalled, Is.False);
        }

        _cache.Undelivered(1, current, current.BatchRequestGenerations[0]);

        Assert.That(next.HandleMessagesCallCount, Is.EqualTo(1));
    }

    [Test]
    public void Received_AfterFirstRetry_PreventsRemainingRetries()
    {
        TestHandler request2 = new() { OnHandleMessage = _ => _cache.Received(1) };
        TestHandler request3 = new() { OnHandleMessage = _ => _cache.Received(1) };

        _cache.Announced(1, new TestHandler());
        _cache.Announced(1, request2);
        _cache.Announced(1, request3);

        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(
            () => request2.HandleMessageCallCount + request3.HandleMessageCallCount,
            Is.EqualTo(1).After(AssertTimeoutMs, 100));

        _cache.Received(1);
        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => _cache.ResourcesInRetryQueue, Is.Zero.After(AssertTimeoutMs, 10));

        Assert.That(request2.HandleMessageCallCount + request3.HandleMessageCallCount, Is.EqualTo(1));
    }

    [Test]
    public void Announced_SourceHandlerAgain_DoesNotRetrySameHandler()
    {
        TestHandler source = new();

        Assert.That(_cache.Announced(1, source), Is.EqualTo(AnnounceResult.RequestRequired));
        Assert.That(_cache.Announced(1, source), Is.EqualTo(AnnounceResult.Delayed));

        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => _cache.ResourcesInRetryQueue, Is.Zero.After(AssertTimeoutMs, 10));

        Assert.That(source.HandleMessageCallCount, Is.Zero);
    }

    [Test]
    public void Announced_LateAlternateHandler_RetriesWithinBoundedCycle()
    {
        TestHandler firstAlternate = new();
        TestHandler lateAlternate = new();

        _cache.Announced(1, new TestHandler());
        _cache.Announced(1, firstAlternate);
        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => firstAlternate.WasCalled, Is.True.After(AssertTimeoutMs, 100));

        Assert.That(_cache.Announced(1, lateAlternate), Is.EqualTo(AnnounceResult.Delayed));
        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => lateAlternate.WasCalled, Is.True.After(AssertTimeoutMs, 100));
    }

    [Test]
    public void Announced_SelectedBatchHandlerAgain_DoesNotRetryHandlerTwice()
    {
        BatchTestHandler batchHandler = new();

        _cache.Announced(1, new TestHandler());
        _cache.Announced(1, batchHandler);
        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => batchHandler.HandleMessagesCallCount, Is.EqualTo(1).After(AssertTimeoutMs, 100));

        Assert.That(_cache.Announced(1, batchHandler), Is.EqualTo(AnnounceResult.Delayed));
        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => _cache.ResourcesInRetryQueue, Is.Zero.After(AssertTimeoutMs, 10));

        Assert.That(batchHandler.HandleMessagesCallCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Received_ThenReannounced_IgnoresPreviousExpiry()
    {
        const int timeoutMs = 1500;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: timeoutMs,
            token: cancellationTokenSource.Token);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            cache.Announced(1, new TestHandler());
            timeProvider.Advance(TimeSpan.FromMilliseconds(timeoutMs / 2));

            cache.Received(1);
            TestHandler retryHandler = new();
            cache.Announced(1, new TestHandler());
            cache.Announced(1, retryHandler);

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(timeoutMs / 2));

            Assert.That(() => cache.ResourcesInRetryQueue, Is.EqualTo(1).After(AssertTimeoutMs, 10));
            Assert.That(retryHandler.WasCalled, Is.False);

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(timeoutMs / 2));

            Assert.That(() => retryHandler.WasCalled, Is.True.After(AssertTimeoutMs, 100));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task CancellationToken_StopsProcessing()
    {
        TestHandler request = new();

        _cache.Announced(1, request);
        await _cancellationTokenSource.CancelAsync();
        await _cache.DisposeAsync();

        Assert.That(request.WasCalled, Is.False);
    }

    [Test]
    public void Announced_AfterRetryInProgress_ReturnsNew()
    {
        _cache.Announced(1, new TestHandler());

        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        Assert.That(() => _cache.ResourcesInRetryQueue, Is.Zero.After(AssertTimeoutMs, 10));

        Assert.That(_cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.RequestRequired));
    }

    [Test]
    public void Received_NonExistentResource_DoesNotThrow() => Assert.That(() => _cache.Received(999), Throws.Nothing);

    [Test]
    public async Task Announced_WhenRetryHandlerLimitReached_RetainsTheLatestCandidate()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            maxRetryRequests: 2,
            token: cancellationTokenSource.Token);
        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler request1 = new();
            TestHandler request2 = new();
            TestHandler request3 = new();
            TestHandler latestRequest = new();

            cache.Announced(1, request1);
            AnnounceResult result1 = cache.Announced(1, request2);
            AnnounceResult result2 = cache.Announced(1, request3);
            AnnounceResult result3 = cache.Announced(1, latestRequest);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.HandlerReferences(request3).Tracked, Is.Zero);
                Assert.That(cache.HandlerReferences(latestRequest).Tracked, Is.EqualTo(1));
            }

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            Assert.That(
                () => request2.HandleMessageCallCount + latestRequest.HandleMessageCallCount,
                Is.EqualTo(1).After(AssertTimeoutMs, 100));
            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            Assert.That(
                () => request2.HandleMessageCallCount + latestRequest.HandleMessageCallCount,
                Is.EqualTo(2).After(AssertTimeoutMs, 100));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result1, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(result2, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(result3, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(request1.WasCalled, Is.False);
                Assert.That(request2.WasCalled, Is.True);
                Assert.That(request3.WasCalled, Is.False);
                Assert.That(latestRequest.WasCalled, Is.True);
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_AfterManySilentAnnouncers_StillAsksTheLaterAnnouncer()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token);
        try
        {
            TestHandler[] silent = [.. Enumerable.Range(0, 8).Select(static _ => new TestHandler())];
            TestHandler honest = new();
            for (int i = 0; i <= silent.Length; i++) cache.OnPeerConnected();
            Assert.That(cache.Announced(1, silent[0]), Is.EqualTo(AnnounceResult.RequestRequired));
            for (int i = 1; i < silent.Length; i++)
            {
                Assert.That(cache.Announced(1, silent[i]), Is.EqualTo(AnnounceResult.Delayed));
            }
            Assert.That(cache.Announced(1, honest), Is.EqualTo(AnnounceResult.Delayed));

            for (int retries = 1; retries < silent.Length + 1 && !honest.WasCalled; retries++)
            {
                timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
                int expected = retries;
                Assert.That(() => silent.Sum(static h => h.HandleMessageCallCount) + honest.HandleMessageCallCount,
                    Is.EqualTo(expected).After(AssertTimeoutMs, 10));
            }

            Assert.That(honest.WasCalled, Is.True, "every distinct announcer is asked before the request is dropped");
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_WhenRetryQueueIsFull_BypassesRetryTracking()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, timeoutMs: CacheTimeoutMs, expiringQueueLimit: 0, token: cancellationTokenSource.Token);
        try
        {
            cache.Announced(1, new TestHandler());
            AnnounceResult result = cache.Announced(2, new TestHandler());

            Assert.That(result, Is.EqualTo(AnnounceResult.RequestRequired));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_ConcurrentUniqueResources_DoesNotExceedRetryQueueLimit()
    {
        const int queueLimit = 10;
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeoutMs: AssertTimeoutMs,
            expiringQueueLimit: queueLimit,
            token: cancellationTokenSource.Token);

        try
        {
            Parallel.For(0, 100, i => cache.Announced(i, new TestHandler()));
            Assert.That(cache.ResourcesInRetryQueue, Is.EqualTo(queueLimit));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_SameHandler_DoesNotExceedPendingResourceLimit()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeoutMs: AssertTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 2);

        try
        {
            TestHandler source = new();
            AnnounceResult result1 = cache.Announced(1, source);
            AnnounceResult result2 = cache.Announced(2, source);
            AnnounceResult limitedResult = cache.Announced(3, source);

            cache.Received(1);
            AnnounceResult resultAfterRelease = cache.Announced(4, source);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result1, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(result2, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(limitedResult, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(resultAfterRelease, Is.EqualTo(AnnounceResult.RequestRequired));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_OverflowRequestsBeyondHandlerLimitWithoutRetryEntries()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            TimeProvider.System,
            timeoutMs: AssertTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 2,
            overflowRequestLimit: 2);

        try
        {
            TestHandler source = new();
            AnnounceResult tracked1 = cache.Announced(1, source);
            AnnounceResult tracked2 = cache.Announced(2, source);
            AnnounceResult overflow1 = cache.Announced(3, source);
            AnnounceResult overflow2 = cache.Announced(4, source);
            AnnounceResult limited = cache.Announced(5, source);

            cache.Received(3);
            AnnounceResult afterRelease = cache.Announced(6, source);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracked1, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(tracked2, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(overflow1, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(overflow2, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(limited, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(afterRelease, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(cache.ResourcesInRetryQueue, Is.EqualTo(2));
                Assert.That(cache.OverflowRequestsInUse, Is.EqualTo(2));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }

        Assert.That(cache.OverflowRequestsInUse, Is.Zero);
    }

    [Test]
    public async Task Announced_OverflowCapacityDoesNotConsumeAnotherHandlersTrackedLimit()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            TimeProvider.System,
            timeoutMs: AssertTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 2,
            overflowRequestLimit: 2);

        try
        {
            TestHandler spammer = new();
            TestHandler other = new();

            for (int resourceId = 1; resourceId <= 4; resourceId++)
            {
                Assert.That(cache.Announced(resourceId, spammer), Is.EqualTo(AnnounceResult.RequestRequired));
            }

            AnnounceResult spammerLimited = cache.Announced(5, spammer);
            AnnounceResult otherTracked1 = cache.Announced(101, other);
            AnnounceResult otherTracked2 = cache.Announced(102, other);
            AnnounceResult otherOverflowLimited = cache.Announced(103, other);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(spammerLimited, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(otherTracked1, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(otherTracked2, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(otherOverflowLimited, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(cache.ResourcesInRetryQueue, Is.EqualTo(4));
                Assert.That(cache.OverflowRequestsInUse, Is.EqualTo(2));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_ConcurrentSameHandlerDoesNotExceedOverflowCapacity()
    {
        const int trackedLimit = 1;
        const int overflowLimit = 10;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: AssertTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: trackedLimit,
            overflowRequestLimit: overflowLimit);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler source = new();
            int admitted = 0;
            Parallel.For(0, 100, resourceId =>
            {
                if (cache.Announced(resourceId, source) is AnnounceResult.RequestRequired)
                {
                    Interlocked.Increment(ref admitted);
                }
            });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(admitted, Is.EqualTo(trackedLimit + overflowLimit));
                Assert.That(cache.ResourcesInRetryQueue, Is.EqualTo(trackedLimit));
                Assert.That(cache.OverflowRequestsInUse, Is.EqualTo(overflowLimit));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_QueueFullRequestsConsumeOverflowCapacity()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            TimeProvider.System,
            timeoutMs: AssertTimeoutMs,
            expiringQueueLimit: 0,
            token: cancellationTokenSource.Token,
            overflowRequestLimit: 2);

        try
        {
            AnnounceResult overflow1 = cache.Announced(1, new TestHandler());
            AnnounceResult overflow2 = cache.Announced(2, new TestHandler());
            AnnounceResult limited = cache.Announced(3, new TestHandler());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(overflow1, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(overflow2, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(limited, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(cache.ResourcesInRetryQueue, Is.Zero);
                Assert.That(cache.OverflowRequestsInUse, Is.EqualTo(2));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_ReceivedTrackedRequestsReleaseLogicalCapacityBeforeQueueExpiry()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            TimeProvider.System,
            timeoutMs: AssertTimeoutMs,
            expiringQueueLimit: 2,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 2,
            overflowRequestLimit: 2);

        try
        {
            TestHandler source = new();
            cache.Announced(1, source);
            cache.Announced(2, source);
            cache.Received(1);
            cache.Received(2);

            AnnounceResult refilled1 = cache.Announced(3, source);
            AnnounceResult refilled2 = cache.Announced(4, source);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(refilled1, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(refilled2, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(2));
                Assert.That(cache.ResourcesInRetryQueue, Is.EqualTo(4));
                Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task ExpiryQueue_RetryVisibilitySurvivesBoundedStaleBacklog()
    {
        const int staleResources = 32_769;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            expiringQueueLimit: 40_000,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 40_000);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler source = new();
            for (int resourceId = 0; resourceId < staleResources; resourceId++)
            {
                cache.Announced(resourceId, source);
                cache.Received(resourceId);
            }

            TestHandler retryHandler = new();
            cache.Announced(staleResources, source);
            cache.Announced(staleResources, retryHandler);

            Assert.That(cache.ResourcesInRetryQueue, Is.EqualTo(staleResources + 1));

            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            cache.ProcessRetryTick();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.ResourcesInRetryQueue, Is.EqualTo(staleResources + 1 - 8192));
                Assert.That(retryHandler.WasCalled, Is.True);
            }

            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 5));
            cache.ProcessRetryTick();

            Assert.That(retryHandler.WasCalled, Is.True);
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Concurrent_pending_limits_are_per_peer_and_reusable()
    {
        ManualTimeProvider time = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            NullLogManager.Instance, time, maxPendingResourcesPerHandler: 4);
        Assert.That(time.TimerCreated.IsCompleted, Is.True);
        ValueEqualBatchTestHandler[] peers = [new(), new()];
        for (int cycle = 0; cycle < 16; cycle++)
        {
            int[] accepted = new int[peers.Length];
            Parallel.For(0, 128, i =>
            {
                int peer = i % peers.Length;
                if (cache.Announced(cycle * 128 + i, peers[peer]) == AnnounceResult.RequestRequired)
                    Interlocked.Increment(ref accepted[peer]);
            });
            Assert.That(accepted, Is.EqualTo(new[] { 4, 4 }));

            Parallel.For(0, 128, i => cache.Received(cycle * 128 + i));
            Assert.That(cache.PendingHandlersInUse, Is.Zero);
        }
    }

    [Test]
    public void BatchedRetries_ReuseStorageAfterCallback([Values] bool throws)
    {
        TestHandler source = new();
        for (int cycle = 0; cycle < 8; cycle++)
        {
            BatchTestHandler alternate = new()
            {
                OnBatch = throws ? _ => throw new InvalidOperationException("Test callback failure") : null
            };
            int first = cycle * 2;
            for (int id = first; id < first + 2; id++)
            {
                _cache.Announced(id, source);
                _cache.Announced(id, alternate);
            }
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            _cache.ProcessRetryTick();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(alternate.BatchResourceValues, Is.EqualTo(new[] { first, first + 1 }));
                Assert.That(alternate.HandleMessagesCallCount, Is.EqualTo(1));
            }
            for (int id = first; id < first + 2; id++) _cache.Received(id);
            Assert.That(_cache.PendingHandlersInUse, Is.Zero);
        }
    }

    [Test]
    public void BatchedRetries_ReentrantTickUsesIndependentStorage()
    {
        TestHandler source = new();
        BatchTestHandler nested = new();
        ResourceId[] outerResourcesAfterNestedTick = [];
        BatchTestHandler outer = new()
        {
            OnBatch = resources =>
            {
                _cache.Announced(2, source);
                _cache.Announced(2, nested);
                _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
                _cache.ProcessRetryTick();
                outerResourcesAfterNestedTick = resources.ToArray();
            }
        };
        _cache.Announced(1, source);
        _cache.Announced(1, outer);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outer.BatchResourceValues, Is.EqualTo(new[] { 1 }));
            Assert.That(nested.BatchResourceValues, Is.EqualTo(new[] { 2 }));
            Assert.That(outer.HandleMessagesCallCount, Is.EqualTo(1));
            Assert.That(nested.HandleMessagesCallCount, Is.EqualTo(1));
            Assert.That(outerResourcesAfterNestedTick, Is.EqualTo(new ResourceId[] { 1 }));
        }
        _cache.Received(1);
        _cache.Received(2);
        Assert.That(_cache.PendingHandlersInUse, Is.Zero);
    }

    [Test]
    public void BatchedRetries_BoundRetainedScratchAcrossChangingPeerGroups()
    {
        const int count = 256;
        TestHandler source = new();
        for (int id = 0; id < count; id++)
        {
            _cache.Announced(id, source);
            _cache.Announced(id, new BatchTestHandler());
        }
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        Assert.That(_cache.RetainedBatchCapacity, Is.InRange(count, 1024));
        for (int id = 0; id < count; id++) _cache.Received(id);

        BatchTestHandler shared = new();
        for (int id = count; id < count * 2; id++)
        {
            _cache.Announced(id, source);
            _cache.Announced(id, shared);
        }
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(shared.BatchResourceValues, Has.Length.EqualTo(count));
            Assert.That(_cache.RetainedBatchCapacity, Is.LessThanOrEqualTo(1024));
        }
    }

    [Test]
    public void CompletedRetries_ReleaseHandlerReferences()
    {
        WeakReference[] references = CompleteRetryWithTemporaryHandlers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.PendingHandlersInUse, Is.Zero);
            foreach (WeakReference reference in references) Assert.That(reference.IsAlive, Is.False);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference[] CompleteRetryWithTemporaryHandlers()
    {
        TestHandler source = new();
        BatchTestHandler alternate = new();
        _cache.Announced(1, source);
        _cache.Announced(1, alternate);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        _cache.Received(1);
        return [new(source), new(alternate)];
    }

    [Test]
    public void RequestStorage_ReleasesOversizedEmptyStripe([Values] bool receive)
    {
        const int count = 2048;
        TestHandler source = new();
        for (int i = 0; i < count; i++) _cache.Announced(i * 64, source);
        Assert.That(_cache.RetryRequestRetainedCapacity, Is.GreaterThanOrEqualTo(count));

        if (receive)
        {
            for (int i = 0; i < count; i++) _cache.Received(i * 64);
        }
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
            Assert.That(_cache.RetryRequestRetainedCapacity, Is.LessThanOrEqualTo(1024));
        }
    }

    [Test]
    public void StorageReuse_PreservesReannouncedRequestDeadlines([Values(1, 64)] int keyStride)
    {
        const int count = 129;
        int[] expected = new int[count];
        for (int i = 0; i < count; i++) expected[i] = i * keyStride;
        List<int> retried = [];
        TestHandler source = new();
        TestHandler alternate = new() { OnHandleMessage = message => retried.Add(message.Resource.Value) };

        for (int cycle = 0; cycle < 8; cycle++)
        {
            foreach (int resource in expected) _cache.Announced(resource, source);
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
            foreach (int resource in expected)
            {
                _cache.Received(resource);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(_cache.Announced(resource, source), Is.EqualTo(AnnounceResult.RequestRequired));
                    Assert.That(_cache.Announced(resource, alternate), Is.EqualTo(AnnounceResult.Delayed));
                }
            }

            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
            _cache.ProcessRetryTick();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retried, Is.Empty);
                Assert.That(_cache.TrackedRequestsInUse, Is.EqualTo(count));
                Assert.That(_cache.ResourcesInRetryQueue, Is.EqualTo(count));
            }

            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
            _cache.ProcessRetryTick();
            Assert.That(retried, Is.EqualTo(expected));
            retried.Clear();

            foreach (int resource in expected) _cache.Received(resource);
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            _cache.ProcessRetryTick();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_cache.TrackedRequestsInUse, Is.Zero);
                Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
            }
        }
    }

    [Test]
    public void StorageReuse_ConcurrentReceiveAndReannouncePreservesAccounting([Values(1, 64)] int keyStride)
    {
        Parallel.For(0, 4, worker =>
        {
            TestHandler source = new();
            for (int cycle = 0; cycle < 16; cycle++)
            {
                for (int i = 0; i < 128; i++)
                {
                    ResourceId resource = (worker * 128 + i) * keyStride;
                    Assert.That(_cache.Announced(resource, source), Is.EqualTo(AnnounceResult.RequestRequired));
                    Assert.That(_cache.Announced(resource, source), Is.EqualTo(AnnounceResult.Delayed));
                    _cache.Received(resource);
                }
            }
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(_cache.ResourcesInRetryQueue, Is.EqualTo(4 * 16 * 128));
            Assert.That(_cache.PendingHandlersInUse, Is.Zero);
        }

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        _cache.ProcessRetryTick();
        Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
    }

    [Test]
    public async Task ExpiryQueue_ReusesBoundedStorageAcrossCumulativeChurn()
    {
        const int batchCount = 64;
        const int resourcesPerBatch = 256;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            expiringQueueLimit: resourcesPerBatch,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: resourcesPerBatch);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler source = new();
            for (int batch = 0; batch < batchCount; batch++)
            {
                for (int resource = 0; resource < resourcesPerBatch; resource++)
                {
                    int resourceId = batch * resourcesPerBatch + resource;
                    cache.Announced(resourceId, source);
                    cache.Received(resourceId);
                }

                Assert.That(cache.ResourcesInRetryQueue, Is.EqualTo(resourcesPerBatch));
                timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
                cache.ProcessRetryTick();
                Assert.That(cache.ResourcesInRetryQueue, Is.Zero);
            }

            Assert.That(cache.ExpiringQueueCapacity, Is.EqualTo(resourcesPerBatch));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public void ExpiryQueue_ReleasesOversizedStorageWithOrWithoutPendingRequests([Values] bool keepPending)
    {
        const int count = 16_385;
        TestHandler source = new();
        for (int i = 0; i < count; i++)
        {
            _cache.Announced(i, source);
            _cache.Received(i);
        }
        Assert.That(_cache.ExpiringQueueCapacity, Is.GreaterThanOrEqualTo(count));

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
        if (keepPending) _cache.Announced(count, source);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs / 2));
        _cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.ResourcesInRetryQueue, Is.EqualTo(keepPending ? 1 : 0));
            Assert.That(_cache.ExpiringQueueCapacity, Is.GreaterThanOrEqualTo(count));
        }
        _cache.ProcessRetryTick();
        _cache.ProcessRetryTick();
        if (keepPending)
        {
            Assert.That(_cache.ExpiringQueueCapacity, Is.LessThan(count));
            _cache.Received(count);
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            _cache.ProcessRetryTick();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
            Assert.That(_cache.ExpiringQueueCapacity, Is.LessThan(count));
        }
    }

    [Test]
    public void Expiring_queue_keeps_capacity_across_recurring_bursts()
    {
        const int count = 16_385;
        TestHandler source = new();
        for (int burst = 0; burst < 4; burst++)
        {
            for (int i = 0; i < count; i++)
            {
                int resource = burst * count + i;
                _cache.Announced(resource, source);
                _cache.Received(resource);
            }
            int capacity = _cache.ExpiringQueueCapacity;
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            _cache.ProcessRetryTick();
            _cache.ProcessRetryTick();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_cache.ResourcesInRetryQueue, Is.Zero);
                Assert.That(_cache.ExpiringQueueCapacity, Is.EqualTo(capacity));
            }
        }
        _cache.ProcessRetryTick();
        Assert.That(_cache.ExpiringQueueCapacity, Is.LessThan(count));
    }

    [Test]
    public async Task Announced_OverflowResourceIsTrackedOnceAnnouncerHasFreeSlot()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 1,
            overflowRequestLimit: 1);

        try
        {
            TestHandler source = new();
            TestHandler other = new();
            cache.Announced(1, source);
            AnnounceResult overflow = cache.Announced(2, source);
            cache.Received(1);

            AnnounceResult sameHandler = cache.Announced(2, source);
            AnnounceResult otherHandler = cache.Announced(2, other);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(overflow, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(sameHandler, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(otherHandler, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(1));
                Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            }

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            Assert.That(() => source.HandleMessageCallCount + other.HandleMessageCallCount, Is.EqualTo(1).After(AssertTimeoutMs, 10));

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => source.HandleMessageCallCount, Is.EqualTo(1).After(AssertTimeoutMs, 10));
                Assert.That(() => other.HandleMessageCallCount, Is.EqualTo(1).After(AssertTimeoutMs, 10));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Received_AfterOverflowResourceIsTracked_ReleasesLaterAnnouncerSlot()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            TimeProvider.System,
            timeoutMs: AssertTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 1,
            overflowRequestLimit: 1);

        try
        {
            TestHandler source = new();
            TestHandler laterAnnouncer = new();
            cache.Announced(1, source);
            cache.Announced(2, source);
            AnnounceResult promoted = cache.Announced(2, laterAnnouncer);

            cache.Received(1);
            int trackedBeforeReceipt = cache.TrackedRequestsInUse;
            int overflowBeforeReceipt = cache.OverflowRequestsInUse;
            int pendingHandlersBeforeReceipt = cache.PendingHandlersInUse;
            cache.Received(2);
            AnnounceResult next = cache.Announced(3, laterAnnouncer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(promoted, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(trackedBeforeReceipt, Is.EqualTo(1));
                Assert.That(overflowBeforeReceipt, Is.Zero);
                Assert.That(pendingHandlersBeforeReceipt, Is.EqualTo(1));
                Assert.That(next, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(1));
                Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_OverflowResourceIsRetriedWithLaterAnnouncers()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 1,
            overflowRequestLimit: 1);

        try
        {
            TestHandler source = new();
            TestHandler[] laterAnnouncers = [new(), new()];
            AnnounceResult tracked = cache.Announced(1, source);
            AnnounceResult overflow = cache.Announced(2, source);
            AnnounceResult first = cache.Announced(2, laterAnnouncers[0]);
            AnnounceResult second = cache.Announced(2, laterAnnouncers[1]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracked, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(overflow, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(first, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(second, Is.EqualTo(AnnounceResult.Delayed));
            }

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            Assert.That(() => laterAnnouncers.Sum(static peer => peer.HandleMessageCallCount), Is.EqualTo(1).After(AssertTimeoutMs, 10));

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => laterAnnouncers.Sum(static peer => peer.HandleMessageCallCount), Is.EqualTo(2).After(AssertTimeoutMs, 10));
                Assert.That(source.WasCalled, Is.False);
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_OverflowResourceIsRetainedForTimeoutAcrossGenerationBoundary()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 0,
            overflowRequestLimit: 2);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);

            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs - 1));
            AnnounceResult initial = cache.Announced(1, new TestHandler());
            AnnounceResult duplicate = cache.Announced(1, new TestHandler());
            cache.Announced(2, new TestHandler());
            AnnounceResult full = cache.Announced(3, new TestHandler());

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(1));
            AnnounceResult acrossBoundary = cache.Announced(1, new TestHandler());
            AnnounceResult capacityAcrossBoundary = cache.Announced(3, new TestHandler());
            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            AnnounceResult afterTimeout = cache.Announced(1, new TestHandler());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(initial, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(duplicate, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(full, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(acrossBoundary, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(capacityAcrossBoundary, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(afterTimeout, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(cache.OverflowRequestsInUse, Is.EqualTo(1));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_OverflowExpiryUsesMonotonicTime()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 0,
            overflowRequestLimit: 1);

        try
        {
            Assert.That(cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.RequestRequired));

            timeProvider.JumpUtc(TimeSpan.FromDays(1));
            Assert.That(cache.Announced(2, new TestHandler()), Is.EqualTo(AnnounceResult.Delayed));

            timeProvider.JumpUtc(TimeSpan.FromDays(-2));
            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs * 2));
            Assert.That(cache.Announced(2, new TestHandler()), Is.EqualTo(AnnounceResult.RequestRequired));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_LateOverflowRotationPreservesGenerationBoundary()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 0,
            overflowRequestLimit: 1);

        try
        {
            Assert.That(cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.RequestRequired));

            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs * 2 - 1));
            Assert.That(cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.Delayed));

            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.RequestRequired));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Announced_OverflowRetainsCollidingHashesExactly()
    {
        const int overflowLimit = 32;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<CollisionRequestMessage, CollisionResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 0,
            overflowRequestLimit: overflowLimit);

        try
        {
            CollisionHandler handler = new();
            for (int resourceId = 0; resourceId < overflowLimit; resourceId++)
            {
                Assert.That(cache.Announced(new CollisionResourceId(resourceId), handler), Is.EqualTo(AnnounceResult.RequestRequired));
            }

            for (int resourceId = 0; resourceId < overflowLimit; resourceId++)
            {
                Assert.That(cache.Announced(new CollisionResourceId(resourceId), handler), Is.EqualTo(AnnounceResult.Delayed));
            }

            AnnounceResult limited = cache.Announced(new CollisionResourceId(overflowLimit), handler);
            int retainedCapacityAtLimit = cache.OverflowRetainedCapacity;
            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs * 2));
            AnnounceResult afterExpiry = cache.Announced(new CollisionResourceId(overflowLimit), handler);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(limited, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(afterExpiry, Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(cache.OverflowRequestsInUse, Is.EqualTo(1));
                Assert.That(cache.OverflowRetainedCapacity, Is.LessThan(retainedCapacityAtLimit));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task OverflowStorage_ReleasesLargeExpiredGenerationWithoutNewAnnouncement()
    {
        const int resourceCount = 2_048;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<CollisionRequestMessage, CollisionResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 0,
            overflowRequestLimit: RetryCache<CollisionRequestMessage, CollisionResourceId>.DefaultOverflowRequestLimit);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            CollisionHandler handler = new();
            for (int resourceId = 0; resourceId < resourceCount; resourceId++)
            {
                Assert.That(cache.Announced(new CollisionResourceId(resourceId), handler), Is.EqualTo(AnnounceResult.RequestRequired));
            }

            int retainedCapacityAtPeak = cache.OverflowRetainedCapacity;
            Assert.That(retainedCapacityAtPeak, Is.GreaterThan(resourceCount));

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs * 2));

            Assert.That(() => cache.OverflowRequestsInUse, Is.Zero.After(AssertTimeoutMs, 10));
            Assert.That(() => cache.OverflowRetainedCapacity, Is.InRange(1, 1024).After(AssertTimeoutMs, 10));

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs * 2));
            Assert.That(() => cache.OverflowRetainedCapacity, Is.Zero.After(AssertTimeoutMs, 10));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    // GC pause accounting is process-wide and other tests force collections.
    [NonParallelizable]
    public async Task OverflowStorage_ReusesBoundedCapacityAcrossRepeatedBursts(
        [Values(1024, 8192, 32768)] int resourceCount, [Values(2, 6)] int idlePeriods)
    {
        ManualTimeProvider timeProvider = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            LimboLogs.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            requestingCacheSize: 0,
            maxPendingResourcesPerHandler: 0,
            overflowRequestLimit: RetryCache<ResourceRequestMessage, ResourceId>.DefaultOverflowRequestLimit);
        TestHandler handler = new();

        Assert.That(AnnounceBurst(), Is.EqualTo(resourceCount));
        Assert.That(AnnounceBurst(), Is.Zero);

        bool measuresAllocation = resourceCount < 32768;
        int bursts = 4;
        int measuredBursts = 0;
        for (int burst = 0; burst < bursts; burst++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs * 2));
            TimeSpan pausedBefore = GC.GetTotalPauseDuration();
            long before = GC.GetAllocatedBytesForCurrentThread();
            cache.ProcessRetryTick();
            int retainedAfterExpiry = cache.OverflowRetainedCapacity;
            int requested = AnnounceBurst();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            // A background GC pausing this thread can add up to one 8 KB allocation buffer to its counter without any
            // allocation, so a paused window only rules out regrowth and another burst takes its place.
            bool paused = GC.GetTotalPauseDuration() != pausedBefore;
            bool measured = measuresAllocation && burst > 0 && !paused;
            if (measured) measuredBursts++;
            else if (measuresAllocation && burst > 0 && bursts < 16) bursts++;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(requested, Is.EqualTo(resourceCount));
                Assert.That(cache.OverflowRequestsInUse, Is.EqualTo(resourceCount));
                if (resourceCount == 32768)
                    Assert.That(retainedAfterExpiry, Is.LessThanOrEqualTo(1024), "repeated oversized bursts must not bypass the retention cap");
                else if (burst > 0)
                    Assert.That(allocated, Is.LessThan(paused ? 16_000 : 4_000), "repeated bursts should reuse the grown set after the warm spare proves useful");
            }
            Assert.That(AnnounceBurst(), Is.Zero);
        }

        if (measuresAllocation)
            Assert.That(measuredBursts, Is.EqualTo(3), "GC pauses interrupted too many allocation measurements");

        timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs * idlePeriods));
        cache.ProcessRetryTick();
        Assert.That(cache.OverflowRequestsInUse, Is.Zero);
        if (idlePeriods == 2 && resourceCount < 32768)
            Assert.That(cache.OverflowRetainedCapacity, Is.GreaterThanOrEqualTo(resourceCount));
        else
            Assert.That(cache.OverflowRetainedCapacity, Is.LessThanOrEqualTo(1024), "a long idle interval must discard learned capacity");
        timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs * 2));
        cache.ProcessRetryTick();
        Assert.That(cache.OverflowRetainedCapacity, Is.Zero, "retention must fall after a generation without demand");

        int AnnounceBurst()
        {
            int requested = 0;
            for (int i = 0; i < resourceCount; i++)
            {
                if (cache.Announced(i * 64, handler) == AnnounceResult.RequestRequired) requested++;
            }
            return requested;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Announced_ConcurrentTrackedAndOverflowAdmissionRequestsResourceOnce()
    {
        const int resourceCount = 200;
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: AssertTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 1,
            overflowRequestLimit: 256);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler cappedHandler = new();
            cache.Announced(0, cappedHandler);

            for (int resourceId = 1; resourceId <= resourceCount; resourceId++)
            {
                int requestsRequired = 0;
                Parallel.Invoke(
                    () => CountRequest(cache.Announced(resourceId, cappedHandler)),
                    () => CountRequest(cache.Announced(resourceId, new TestHandler())));

                Assert.That(requestsRequired, Is.EqualTo(1));
                cache.Received(resourceId);

                void CountRequest(AnnounceResult result)
                {
                    if (result is AnnounceResult.RequestRequired)
                    {
                        Interlocked.Increment(ref requestsRequired);
                    }
                }
            }

        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public async Task Dispose_AllowsRepeatedDisposalAndLateReceipt()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            TimeProvider.System,
            timeoutMs: AssertTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 0,
            overflowRequestLimit: 1);

        cache.Announced(1, new TestHandler());
        Task firstDisposal = cache.DisposeAsync().AsTask();
        Task concurrentDisposal = cache.DisposeAsync().AsTask();
        await Task.WhenAll(firstDisposal, concurrentDisposal).WaitAsync(TimeSpan.FromMilliseconds(AssertTimeoutMs));

        Assert.DoesNotThrow(() => cache.Received(1));
        await Assert.DoesNotThrowAsync(async () => await cache.DisposeAsync());
    }

    [Test]
    public void Constructor_ValidatesRequestingCacheSizeBeforeStartingTimer()
    {
        ManualTimeProvider timeProvider = new();

        Assert.That(
            () => new RetryCache<ResourceRequestMessage, ResourceId>(
                TestLogManager.Instance,
                timeProvider,
                requestingCacheSize: -1),
            Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(timeProvider.TimerCreated.IsCompleted, Is.False);
    }

    [Test]
    public async Task Constructor_AcceptsTokenInOriginalPositionalSignatures()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cacheWithDefaultHandlerLimit = new(
            TestLogManager.Instance,
            CacheTimeoutMs,
            1_024,
            100,
            4,
            cancellationTokenSource.Token);
        RetryCache<ResourceRequestMessage, ResourceId> cacheWithExplicitHandlerLimit = new(
            TestLogManager.Instance,
            CacheTimeoutMs,
            1_024,
            100,
            4,
            cancellationTokenSource.Token,
            32);

        await cancellationTokenSource.CancelAsync();
        await cacheWithDefaultHandlerLimit.DisposeAsync();
        await cacheWithExplicitHandlerLimit.DisposeAsync();
    }

    [Test]
    [NonParallelizable]
    public async Task Dispose_WaitsForActiveReceiptBeforeDisposingLock()
    {
        using BlockingHashState state = new();
        BlockingResourceId resourceId = new(1, state);
        RetryCache<BlockingRequestMessage, BlockingResourceId> cache = new(
            TestLogManager.Instance,
            TimeProvider.System,
            timeoutMs: AssertTimeoutMs,
            maxPendingResourcesPerHandler: 0,
            overflowRequestLimit: 1);

        cache.Announced(resourceId, new BlockingHandler());
        state.Block();
        // Own thread: in a parallel run a starved pool can start a pooled receipt after the Entered timeout.
        Task receipt = Task.Factory.StartNew(() => cache.Received(resourceId), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task disposal = Task.CompletedTask;
        try
        {
            Assert.That(state.Entered.Wait(AssertTimeoutMs), Is.True);
            disposal = cache.DisposeAsync().AsTask();
            await cache.DisposalReachedOperationBarrier.WaitAsync(TimeSpan.FromMilliseconds(AssertTimeoutMs));
            Assert.That(disposal.IsCompleted, Is.False);
        }
        finally
        {
            state.Continue.Set();
        }

        await Task.WhenAll(receipt, disposal).WaitAsync(TimeSpan.FromMilliseconds(AssertTimeoutMs));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Announced(resourceId, new BlockingHandler()), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.OverflowRetainedCapacity, Is.Zero);
        }
    }

    [Test]
    public async Task Announced_SameAlternateHandler_DoesNotExceedPendingResourceLimit()
    {
        ManualTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        RetryCache<ResourceRequestMessage, ResourceId> cache = new(
            TestLogManager.Instance,
            timeProvider,
            timeoutMs: CacheTimeoutMs,
            token: cancellationTokenSource.Token,
            maxPendingResourcesPerHandler: 2);

        try
        {
            Assert.That(timeProvider.TimerCreated.IsCompleted, Is.True);
            TestHandler alternate = new();
            for (int resourceId = 1; resourceId <= 3; resourceId++)
            {
                cache.Announced(resourceId, new TestHandler());
                cache.Announced(resourceId, alternate);
            }

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            Assert.That(() => alternate.HandleMessageCallCount, Is.EqualTo(2).After(AssertTimeoutMs, 100));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await cache.DisposeAsync();
        }
    }

    [Test]
    public void Replacing_a_selected_disconnected_peer_preserves_its_deferral()
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        long generation = bag.Activate();
        PeerBatchHandler peer = new(TestItem.PublicKeyA);
        TestHandler replacement = new();
        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(bag.Add(peer, 1, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
        Assert.That(bag.TryDefer(generation), Is.True);
        Assert.That(bag.TryTakeSpecific(generation, peer), Is.True);

        peer.IsDisconnected = true;
        Assert.That(bag.Add(replacement, 1, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
        Assert.That(bag.TryDefer(generation), Is.True);
        Assert.That(bag.TryDefer(generation), Is.False);
        Assert.That(bag.TryTakeSpecific(generation, replacement), Is.True);
    }

    [Test]
    public void HandlerBag_StaleAddAfterDrainAndReuse_IsRejected()
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        long staleGeneration = bag.Activate();

        TestHandler handler1 = new();
        TestHandler staleHandler = new();

        bag.Add(handler1, 8, staleGeneration, out _);
        Assert.That(TakeAll(bag, staleGeneration), Has.Count.EqualTo(1));

        bag.Reset();
        long currentGeneration = bag.Activate();

        HandlerBagAddResult staleAdd = bag.Add(staleHandler, 8, staleGeneration, out _);
        HandlerBagAddResult currentAdd = bag.Add(handler1, 8, currentGeneration, out _);
        List<IMessageHandler<ResourceRequestMessage>> currentHandlers = TakeAll(bag, currentGeneration);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staleAdd, Is.EqualTo(HandlerBagAddResult.Inactive));
            Assert.That(currentAdd, Is.EqualTo(HandlerBagAddResult.Added));
            Assert.That(currentHandlers, Is.EqualTo(new[] { handler1 }));
        }
    }

    [Test]
    public void HandlerBag_AcceptsLateCandidateAfterSpecificSelection()
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        long generation = bag.Activate();

        TestHandler first = new(), later = new();
        bag.Add(first, 8, generation, out _);
        Assert.That(bag.TryTakeSpecific(generation, first), Is.True);

        HandlerBagAddResult added = bag.Add(later, 8, generation, out _);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(added, Is.EqualTo(HandlerBagAddResult.Added));
            Assert.That(bag.TryTakeSpecific(generation, later), Is.True);
            Assert.That(bag.TryTakeSpecific(generation, first), Is.False);
        }
    }

    [Test]
    public void HandlerBag_AddAfterDeactivate_IsRejected()
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        long generation = bag.Activate();

        bag.Add(new TestHandler(), 8, generation, out _);
        NoopHandlerBagProcessor processor = default;
        bag.Deactivate(generation, ref processor);

        HandlerBagAddResult added = bag.Add(new TestHandler(), 8, generation, out _);
        Assert.That(added, Is.EqualTo(HandlerBagAddResult.Inactive));
    }

    [Test]
    public void HandlerBag_PreservesSetSemantics_NoDuplicates()
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        long generation = bag.Activate();

        TestHandler handler = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bag.Add(handler, 8, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
            Assert.That(bag.Add(handler, 8, generation, out _), Is.EqualTo(HandlerBagAddResult.Duplicate));
            Assert.That(bag.TryTakeSpecific(generation, handler), Is.True);
            Assert.That(bag.TryTakeSpecific(generation, handler), Is.False);
        }
    }

    [Test]
    public void HandlerBag_AcceptsLateDistinctHandlersWithinLifetimeBound()
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        long generation = bag.Activate();

        TestHandler first = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bag.Add(first, 3, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
            Assert.That(bag.Add(new TestHandler(), 3, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
            Assert.That(bag.TryTakeSpecific(generation, first), Is.True);
            Assert.That(bag.Add(new TestHandler(), 3, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
            Assert.That(bag.Add(new TestHandler(), 3, generation, out IMessageHandler<ResourceRequestMessage>? displaced),
                Is.EqualTo(HandlerBagAddResult.Added));
            Assert.That(displaced, Is.Not.Null);
            Assert.That(bag.Add(displaced!, 3, generation, out _), Is.EqualTo(HandlerBagAddResult.Full));
            Assert.That(bag.IsFull(3, generation), Is.True);
        }
    }

    [Test]
    public void HandlerBag_cannot_replace_a_handler_after_all_attempts_are_taken()
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        long generation = bag.Activate();
        TestHandler handler = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bag.Add(handler, 1, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
            Assert.That(bag.IsFull(1, generation), Is.False);
            Assert.That(bag.TryTakeSpecific(generation, handler), Is.True);
            Assert.That(bag.IsFull(1, generation), Is.True);
            Assert.That(bag.Add(new TestHandler(), 1, generation, out _), Is.EqualTo(HandlerBagAddResult.Full));
        }
    }

    [Test]
    public void HandlerBag_growth_and_reuse_preserve_pending_handlers([Values(1, 4, 9)] int count)
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        TestHandler[] handlers = new TestHandler[count + 1];
        for (int i = 0; i < handlers.Length; i++) handlers[i] = new();

        for (int cycle = 0; cycle < 2; cycle++)
        {
            long generation = bag.Activate();
            for (int i = 0; i < count; i++)
            {
                Assert.That(bag.Add(handlers[i], handlers.Length, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
            }

            IMessageHandler<ResourceRequestMessage> taken = handlers[0];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bag.TryTakeSpecific(generation, taken), Is.True);
                Assert.That(bag.Add(taken, handlers.Length, generation, out _), Is.EqualTo(HandlerBagAddResult.Duplicate));
                Assert.That(bag.Add(handlers[count], handlers.Length, generation, out _), Is.EqualTo(HandlerBagAddResult.Added));
            }
            List<IMessageHandler<ResourceRequestMessage>> remaining = TakeAll(bag, generation);
            remaining.Add(taken!);
            Assert.That(remaining, Is.EquivalentTo(handlers));
            bag.Reset();
        }
    }

    [Test]
    public void Announced_RetryHandlerReceivesCorrectResourceId()
    {
        int receivedResourceId = -1;
        TestHandler retryHandler = new() { OnHandleMessage = msg => receivedResourceId = msg.Resource.Value };

        _cache.Announced(42, new TestHandler());
        _cache.Announced(42, retryHandler);
        _timeProvider.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(CacheTimeoutMs));

        Assert.That(() => receivedResourceId, Is.EqualTo(42).After(AssertTimeoutMs, 100));
    }

    private static List<IMessageHandler<ResourceRequestMessage>> TakeAll(HandlerBag<ResourceRequestMessage> bag, long generation)
    {
        List<IMessageHandler<ResourceRequestMessage>> handlers = [];
        CollectHandlerBagProcessor processor = new(handlers);
        bag.Deactivate(generation, ref processor);
        return handlers;
    }

    private static int GetTotalCalls(TestHandler[] handlers)
    {
        int total = 0;
        for (int i = 0; i < handlers.Length; i++)
        {
            total += handlers[i].HandleMessageCallCount;
        }

        return total;
    }

    private readonly struct NoopHandlerBagProcessor : IHandlerBagProcessor<ResourceRequestMessage>
    {
        public void Process(IMessageHandler<ResourceRequestMessage> handler) { }
    }

    private readonly struct CollectHandlerBagProcessor(List<IMessageHandler<ResourceRequestMessage>> handlers)
        : IHandlerBagProcessor<ResourceRequestMessage>
    {
        public void Process(IMessageHandler<ResourceRequestMessage> handler) => handlers.Add(handler);
    }

    private sealed class PeerBatchHandler(PublicKey id) : BatchTestHandler, ITxPoolPeer
    {
        public PublicKey Id { get; } = id;
        public ulong HeadNumber { get; set; }
        public bool IsDisconnected { get; set; }
        public void SendNewTransactions(ReadOnlySpan<Transaction> transactions, bool sendFullTx) => throw new NotSupportedException();
    }

    /// <summary>A peer handler that runs <see cref="ReadingId"/> once, the next time its identity is read.</summary>
    private sealed class IdHookPeerHandler(PublicKey id) : TestHandler, ITxPoolPeer
    {
        public Action? ReadingId { get; set; }

        public PublicKey Id
        {
            get
            {
                Action? hook = ReadingId;
                ReadingId = null;
                hook?.Invoke();
                return id;
            }
        }

        public ulong HeadNumber { get; set; }
        public void SendNewTransactions(ReadOnlySpan<Transaction> transactions, bool sendFullTx) => throw new NotSupportedException();
    }

    private sealed class RearmingHandler(RetryCache<ResourceRequestMessage, ResourceId> cache)
        : IBatchMessageHandler<ResourceRequestMessage, ResourceId>
    {
        internal int Resources;
        public void HandleMessage(ResourceRequestMessage message) => cache.TryDeferRequest(message.Resource, this);
        public void HandleMessages(ReadOnlySpan<ResourceId> resources)
        {
            Resources += resources.Length;
            foreach (ResourceId resource in resources) cache.TryDeferRequest(resource, this);
        }
    }

    [Test]
    public async Task Local_refusal_count_bounds_actual_attempts([Values] bool overflow)
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock,
            maxPendingResourcesPerHandler: overflow ? 1 : 4096, overflowRequestLimit: overflow ? 4096 : 0);
        BatchTestHandler source = new();
        if (overflow) cache.Announced(-1, source);
        cache.Announced(0, source);
        Assert.That(cache.TryDeferRequest(0, source), Is.True);
        int attempts = 0;
        bool deferred = false;
        source.OnBatch = resources =>
        {
            attempts++;
            deferred = cache.TryDeferRequest(resources[0], source);
        };
        for (int attempt = 0; attempt < 48; attempt++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            cache.ProcessRetryTick();
            Assert.That(deferred, Is.EqualTo(attempts < 48));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(48));
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(overflow ? 1 : 0));
            Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            Assert.That(cache.ReadyAssociationsInUse, Is.Zero);
        }
        cache.Received(-1);
        clock.Advance(TimeSpan.FromSeconds(3.5));
        cache.ProcessRetryTick();
        Assert.That(cache.RawResourcesInRetryQueue, Is.Zero);
    }

    [Test]
    public async Task Duplicate_local_notifications_do_not_spend_the_attempt_bound()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new();
        cache.Announced(0, source);
        for (int duplicate = 0; duplicate < 100; duplicate++) Assert.That(cache.TryDeferRequest(0, source), Is.True);
        bool allDeferralsRetained = true;
        source.OnBatch = resources => allDeferralsRetained &= cache.TryDeferRequest(resources[0], source);
        for (int attempt = 0; attempt < 47; attempt++) cache.ProcessRetryTick();
        Assert.That(cache.TryDeferRequest(0, source), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(allDeferralsRetained, Is.True);
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(1));
            Assert.That(source.BatchResourceValues, Has.Length.EqualTo(47));
        }
    }

    [Test]
    public async Task Local_deadline_retires_an_undispatched_backlog_after_49_callbacks([Values] bool overflow)
    {
        const int count = 4096;
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock,
            maxPendingResourcesPerHandler: overflow ? 1 : count, overflowRequestLimit: overflow ? count : 0);
        BatchTestHandler source = new();
        if (overflow) cache.Announced(-1, source);
        source.OnBatch = resources =>
        {
            foreach (ResourceId resource in resources) cache.TryDeferRequest(resource, source);
        };
        clock.Advance(TimeSpan.FromMilliseconds(1));
        for (int resource = 0; resource < count; resource++)
        {
            cache.Announced(resource, source);
            Assert.That(cache.TryDeferRequest(resource, source), Is.True);
        }
        for (int callback = 1; callback <= 49; callback++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(callback == 1 ? 699 : 700));
            cache.ProcessRetryTick();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            Assert.That(cache.ReadyAssociationsInUse, Is.Zero);
            Assert.That(cache.RawResourcesInRetryQueue, Is.Zero);
        }
    }

    [Test]
    public async Task Stable_peer_identity_shares_pending_admission()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock,
            maxPendingResourcesPerHandler: 1);
        PeerBatchHandler first = new(TestItem.PublicKeyA);
        PeerBatchHandler replacement = new(new PublicKey(TestItem.PublicKeyA.Bytes));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Announced(0, first), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.Announced(1, replacement), Is.EqualTo(AnnounceResult.Delayed));
        }
        cache.Received(0);
        Assert.That(cache.Announced(1, replacement), Is.EqualTo(AnnounceResult.RequestRequired));
        cache.Received(1);
        Assert.That(cache.PendingHandlersInUse, Is.Zero);
    }

    [Test]
    public async Task Dispatch_caps_each_identity_even_when_another_has_one_hash()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler a = new(), b = new();
        AddLocallyDeferred(cache, a, 0, 512);
        AddLocallyDeferred(cache, b, 512, 1);
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(a.BatchResourceValues, Has.Length.EqualTo(256));
            Assert.That(b.BatchResourceValues, Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task A_refusing_identity_cannot_delay_256_honest_hashes_beyond_one_callback()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler refusing = new(), honest = new();
        AddLocallyDeferred(cache, refusing, 0, 4096);
        AddLocallyDeferred(cache, honest, 4096, 256);
        bool refusalsRetained = true;
        refusing.OnBatch = resources =>
        {
            foreach (ResourceId resource in resources) refusalsRetained &= cache.TryDeferRequest(resource, refusing);
        };
        honest.OnBatch = resources =>
        {
            foreach (ResourceId resource in resources) cache.Received(resource);
        };
        for (int callback = 1; callback <= 49; callback++)
        {
            int before = refusing.BatchResourceValues.Length;
            clock.Advance(TimeSpan.FromMilliseconds(700));
            cache.ProcessRetryTick();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refusing.BatchResourceValues.Length - before, Is.LessThanOrEqualTo(256));
                Assert.That(honest.BatchResourceValues, Is.EquivalentTo(Enumerable.Range(4096, 256)));
                Assert.That(honest.HandleMessagesCallCount, Is.EqualTo(1));
                Assert.That(refusalsRetained, Is.True);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.RawResourcesInRetryQueue, Is.Zero);
            Assert.That(cache.HandlerReferences(refusing), Is.EqualTo((0, 0)));
            Assert.That(cache.HandlerReferences(honest), Is.EqualTo((0, 0)));
        }
    }

    [TestCase(512, 256, 256)]
    [TestCase(400, 400, 250)]
    public async Task Two_peer_assignment_preserves_feasible_shared_hash_dispatch(int aCount, int bCount, int shared)
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new(), a = new(), b = new();
        for (int resource = 0; resource < aCount; resource++)
        {
            cache.Announced(resource, source);
            cache.Announced(resource, a);
            if (resource < shared) cache.Announced(resource, b);
        }
        for (int resource = aCount; resource < aCount + bCount - shared; resource++)
        {
            cache.Announced(resource, source);
            cache.Announced(resource, b);
        }
        clock.Advance(TimeSpan.FromSeconds(3.5));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(a.BatchResourceValues, Has.Length.EqualTo(256));
            Assert.That(b.BatchResourceValues, Has.Length.EqualTo(256));
            Assert.That(a.BatchResourceValues.Concat(b.BatchResourceValues).Distinct().Count(), Is.EqualTo(512));
        }
    }

    [Test]
    public async Task Sixteen_ready_identities_get_32_hashes_each()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler[] handlers = Enumerable.Range(0, 16).Select(static _ => new BatchTestHandler()).ToArray();
        for (int peer = 0; peer < handlers.Length; peer++) AddLocallyDeferred(cache, handlers[peer], peer * 512, 512);
        cache.ProcessRetryTick();
        Assert.That(handlers.Select(static handler => handler.BatchResourceValues.Length), Is.All.EqualTo(32));
    }

    [Test]
    public async Task Two_full_backlogs_drain_once_after_a_10_second_pause()
    {
        const int perPeer = 8192;
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock,
            overflowRequestLimit: perPeer);
        BatchTestHandler a = new(), b = new();
        bool paused = true;
        bool everySendUnique = true;
        HashSet<int> sent = [];
        void Handle(BatchTestHandler source, ReadOnlySpan<ResourceId> resources)
        {
            foreach (ResourceId resource in resources)
            {
                if (paused) cache.TryDeferRequest(resource, source);
                else
                {
                    everySendUnique &= sent.Add(resource.Value);
                    cache.Received(resource);
                }
            }
        }
        a.OnBatch = resources => Handle(a, resources);
        b.OnBatch = resources => Handle(b, resources);
        AddLocallyDeferred(cache, a, 0, perPeer);
        AddLocallyDeferred(cache, b, perPeer, perPeer);
        for (int callback = 0; callback < 14; callback++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(700));
            cache.ProcessRetryTick();
        }
        clock.Advance(TimeSpan.FromMilliseconds(200));
        paused = false;
        for (int callback = 0; callback < 32; callback++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(700));
            cache.ProcessRetryTick();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(everySendUnique, Is.True);
            Assert.That(sent, Has.Count.EqualTo(perPeer * 2));
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            Assert.That(cache.ReadyAssociationsInUse, Is.Zero);
        }
    }

    private static void AddLocallyDeferred(RetryCache<ResourceRequestMessage, ResourceId> cache,
        IMessageHandler<ResourceRequestMessage> handler, int start, int count)
    {
        for (int resource = start; resource < start + count; resource++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.Announced(resource, handler), Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(cache.TryDeferRequest(resource, handler), Is.True);
            }
        }
    }

    [Test]
    public async Task Waiting_batch_keeps_its_selected_alternate_admission_slot()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock,
            maxPendingResourcesPerHandler: 1, overflowRequestLimit: 0);
        BatchTestHandler a = new(), b = new();
        cache.Announced(0, new TestHandler());
        cache.Announced(0, a);
        cache.Announced(1, new TestHandler());
        cache.Announced(1, b);
        AnnounceResult competingAdmission = AnnounceResult.RequestRequired;
        a.OnBatch = resources =>
        {
            competingAdmission = cache.Announced(99, b);
            cache.Received(resources[0]);
        };
        b.OnBatch = resources => cache.Received(resources[0]);
        clock.Advance(TimeSpan.FromSeconds(3.5));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(competingAdmission, Is.EqualTo(AnnounceResult.Delayed));
            Assert.That(a.BatchResourceValues, Is.EqualTo(new[] { 0 }));
            Assert.That(b.BatchResourceValues, Is.EqualTo(new[] { 1 }));
            Assert.That(cache.RawResourcesInRetryQueue, Is.Zero);
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.HandlerReferences(b), Is.EqualTo((0, 0)));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Announced(100, b), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.Announced(101, b), Is.EqualTo(AnnounceResult.Delayed));
        }
    }

    [Test]
    public async Task Batch_dispatch_revalidates_a_generation_replaced_by_an_earlier_callback()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler a = new(), b = new();
        cache.Announced(0, new TestHandler());
        cache.Announced(0, a);
        cache.Announced(1, new TestHandler());
        cache.Announced(1, b);
        AnnounceResult replacementAdmission = AnnounceResult.Delayed;
        a.OnBatch = _ =>
        {
            cache.Received(1);
            replacementAdmission = cache.Announced(1, b);
        };
        clock.Advance(TimeSpan.FromSeconds(3.5));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacementAdmission, Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(a.BatchResourceValues, Is.EqualTo(new[] { 0 }));
            Assert.That(b.BatchResourceValues, Is.Empty);
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(2));
            Assert.That(cache.RetainedAssociationsInUse, Is.Zero);
        }
    }

    [Test]
    public async Task A_running_retry_callback_cannot_attribute_or_defer_its_replacement_generation()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new();
        cache.Announced(1, source);
        AddLocallyDeferred(cache, source, 0, 1);
        AnnounceResult replacementAdmission = AnnounceResult.Delayed;
        long capturedGeneration = -1;
        bool replacementDeferred = true;
        source.OnBatch = resources =>
        {
            cache.Received(resources[0]);
            replacementAdmission = cache.Announced(resources[0], source);
            RetryRequestToken<ResourceId>[] tokens = new RetryRequestToken<ResourceId>[1];
            cache.CaptureRequestTokens(resources, source, tokens);
            capturedGeneration = tokens[0].Generation;
            replacementDeferred = cache.TryDeferRequest(resources[0], source);
        };
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacementAdmission, Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(capturedGeneration, Is.Zero);
            Assert.That(replacementDeferred, Is.False);
            Assert.That(source.BatchResourceValues, Is.EqualTo(new[] { 0 }));
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(2));
            Assert.That(cache.RetainedAssociationsInUse, Is.Zero);
        }
    }

    [Test]
    public async Task Unanswered_alternate_preserves_the_original_local_source()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new(), alternate = new();
        AddLocallyDeferred(cache, source, 0, 1);
        cache.Announced(0, alternate);
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(alternate.BatchResourceValues, Is.EqualTo(new[] { 0 }));
            Assert.That(source.BatchResourceValues, Is.Empty);
        }
        clock.Advance(TimeSpan.FromSeconds(3.5));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.BatchResourceValues, Is.EqualTo(new[] { 0 }));
            Assert.That(alternate.BatchResourceValues, Is.EqualTo(new[] { 0 }));
        }
    }

    [Test]
    public async Task Successful_overflow_send_retains_its_source_slot_until_receipt_or_timeout([Values] bool receipt)
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock,
            maxPendingResourcesPerHandler: 1, overflowRequestLimit: 4096);
        BatchTestHandler source = new();
        cache.Announced(-1, source);
        AddLocallyDeferred(cache, source, 0, 1);
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.HandlerReferences(source), Is.EqualTo((1, 1)));
            Assert.That(cache.OverflowRequestsInUse, Is.EqualTo(1));
        }
        if (receipt) cache.Received(0);
        else
        {
            clock.Advance(TimeSpan.FromSeconds(3.5));
            cache.ProcessRetryTick();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.HandlerReferences(source).Overflow, Is.Zero);
            Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            Assert.That(source.BatchResourceValues, Is.EqualTo(new[] { 0 }));
        }
    }

    [Test]
    public async Task Simultaneous_expiry_keeps_charged_entries_until_each_bounded_cleanup()
    {
        const int peers = 16, perPeer = 8192, cleanup = 8192;
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock,
            overflowRequestLimit: 500_000);
        BatchTestHandler[] sources = Enumerable.Range(0, peers).Select(static _ => new BatchTestHandler()).ToArray();
        for (int peer = 0; peer < peers; peer++) AddLocallyDeferred(cache, sources[peer], peer * perPeer, perPeer);
        clock.Advance(TimeSpan.FromSeconds(33.6));
        for (int callback = 1; callback <= peers; callback++)
        {
            cache.ProcessRetryTick();
            int retained = peers * perPeer - callback * cleanup;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.TrackedRequestsInUse + cache.OverflowRequestsInUse, Is.EqualTo(retained));
                Assert.That(cache.RetainedAssociationsInUse, Is.EqualTo(retained));
                Assert.That(cache.RawResourcesInRetryQueue, Is.EqualTo(retained));
                Assert.That(cache.HandlerReferences(sources[callback - 1]), Is.EqualTo((0, 0)));
                Assert.That(sources.Select(static source => source.BatchResourceValues.Length), Is.All.Zero);
            }
            clock.Advance(TimeSpan.FromMilliseconds(700));
        }
    }

    [Test]
    public async Task Positive_send_confirmation_obeys_the_attribution_deadline([Values(3499, 3500, 3501)] int elapsedMs)
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new();
        AddLocallyDeferred(cache, source, 1, 1);
        cache.Announced(0, source);
        RetryRequestToken<ResourceId>[] tokens = new RetryRequestToken<ResourceId>[1];
        cache.CaptureRequestTokens(new ResourceId[] { 0 }, source, tokens);
        object? progress = cache.CaptureUsefulProgress(source, tokens[0]);
        Assert.That(progress, Is.Not.Null);
        cache.Received(0);
        cache.RecordUsefulProgress(progress, tokens[0]);
        clock.Advance(TimeSpan.FromMilliseconds(elapsedMs));
        cache.CompleteRequest(tokens[0].Confirmation, sent: true);
        clock.Advance(TimeSpan.FromMilliseconds(33_700 - elapsedMs));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(elapsedMs < 3500 ? 1 : 0));
            Assert.That(source.BatchResourceValues, Is.EqualTo(elapsedMs < 3500 ? new[] { 1 } : Array.Empty<int>()));
        }
    }

    [Test]
    public async Task Reversed_send_confirmations_cannot_refresh_with_an_older_payment()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new();
        AddLocallyDeferred(cache, source, 1, 1);
        RetryRequestToken<ResourceId>[] older = PendingPayment(0);
        clock.Advance(TimeSpan.FromSeconds(1));
        RetryRequestToken<ResourceId>[] newer = PendingPayment(2);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        cache.CompleteRequest(newer[0].Confirmation, sent: true);
        clock.Advance(TimeSpan.FromMilliseconds(2399));
        cache.CompleteRequest(older[0].Confirmation, sent: true);
        clock.Advance(TimeSpan.FromMilliseconds(31_301));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(source.BatchResourceValues, Is.Empty);
        }

        RetryRequestToken<ResourceId>[] PendingPayment(int resource)
        {
            cache.Announced(resource, source);
            RetryRequestToken<ResourceId>[] tokens = new RetryRequestToken<ResourceId>[1];
            cache.CaptureRequestTokens(new ResourceId[] { resource }, source, tokens);
            object? progress = cache.CaptureUsefulProgress(source, tokens[0]);
            Assert.That(progress, Is.Not.Null);
            cache.Received(resource);
            cache.RecordUsefulProgress(progress, tokens[0]);
            return tokens;
        }
    }

    [Test]
    public async Task Pending_send_payment_does_not_renew_a_later_local_admission([Values] bool sent)
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new();
        cache.Announced(0, source);
        AddLocallyDeferred(cache, source, 1, 1);
        RetryRequestToken<ResourceId>[] tokens = new RetryRequestToken<ResourceId>[1];
        cache.CaptureRequestTokens(new ResourceId[] { 0 }, source, tokens);
        object? progress = cache.CaptureUsefulProgress(source, tokens[0]);
        Assert.That(progress, Is.Not.Null);
        cache.Received(0);
        cache.RecordUsefulProgress(progress, tokens[0]);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        AddLocallyDeferred(cache, source, 2, 1);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        cache.CompleteRequest(tokens[0].Confirmation, sent);
        clock.Advance(TimeSpan.FromSeconds(32.7));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(sent ? 1 : 0));
            Assert.That(source.BatchResourceValues, Is.EqualTo(sent ? new[] { 1 } : Array.Empty<int>()));
        }
        clock.Advance(TimeSpan.FromSeconds(1));
        cache.ProcessRetryTick();
        Assert.That(cache.TrackedRequestsInUse, Is.Zero);
    }

    [Test]
    public async Task Late_useful_progress_cannot_revive_a_generation_awaiting_physical_cleanup()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new();
        AddLocallyDeferred(cache, source, 0, 1);
        clock.Advance(TimeSpan.FromSeconds(34));
        PayUsefulReply(cache, source, 1);
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.HandlerReferences(source), Is.EqualTo((0, 0)));
            Assert.That(source.BatchResourceValues, Is.Empty);
        }
    }

    [Test]
    public async Task Request_expires_after_its_last_retry_association_is_selected()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock, timeoutMs: CacheTimeoutMs);
        TestHandler source = new();
        BatchTestHandler alternate = new();
        const int batchSize = RetryCache<ResourceRequestMessage, ResourceId>.MaxRetryResourcesPerHandlerPerTick;
        for (int i = 0; i <= batchSize; i++)
        {
            cache.Announced(i, source);
            cache.Announced(i, alternate);
        }

        clock.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs + 1));
        cache.ProcessRetryTick();
        Assert.That(cache.RetainedAssociationsInUse, Is.EqualTo(1));

        cache.ProcessRetryTick();
        Assert.That(cache.RetainedAssociationsInUse, Is.Zero);
        clock.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs + 1));
        cache.ProcessRetryTick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(alternate.BatchResourceValues, Has.Length.EqualTo(batchSize + 1));
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.RawResourcesInRetryQueue, Is.Zero);
            Assert.That(cache.HandlerReferences(source), Is.EqualTo((0, 0)));
        }
    }

    [Test]
    public async Task Local_expiry_racing_receipt_keeps_the_reannounced_generation()
    {
        HookedClock clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new();
        AddLocallyDeferred(cache, source, 0, 1);
        clock.Advance(TimeSpan.FromSeconds(34));
        Task receipt = Task.CompletedTask;
        bool receiptRemovedEntry = false;
        AnnounceResult reannounced = AnnounceResult.Delayed;
        // Runs on the tick thread inside the expiry lock: the receipt removes the entry but cannot retire its state yet.
        clock.OnNextTimestamp(() =>
        {
            receipt = Task.Run(() => cache.Received(0));
            receiptRemovedEntry = SpinWait.SpinUntil(() => cache.TrackedRequestsInUse == 0, TimeSpan.FromSeconds(10));
            reannounced = cache.Announced(0, source);
        });
        cache.ProcessRetryTick();
        await receipt;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptRemovedEntry, Is.True);
            Assert.That(reannounced, Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(1));
            Assert.That(cache.HandlerReferences(source), Is.EqualTo((1, 0)));
        }
    }

    private sealed class HookedClock : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private Action? _onNextTimestamp;

        public void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);
        public void OnNextTimestamp(Action action) => Volatile.Write(ref _onNextTimestamp, action);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _clock.CreateTimer(callback, state, dueTime, period);

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref _onNextTimestamp, null)?.Invoke();
            return _clock.GetTimestamp();
        }
    }

    [Test]
    public async Task Continuous_progress_bridges_lazy_inspection_but_an_exact_window_gap_does_not([Values] bool missedWindow)
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler source = new();
        source.OnBatch = resources =>
        {
            foreach (ResourceId resource in resources) cache.TryDeferRequest(resource, source);
        };
        AddLocallyDeferred(cache, source, 0, 1);
        for (int payment = 1; payment <= 3; payment++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            PayUsefulReply(cache, source, payment);
        }
        clock.Advance(TimeSpan.FromSeconds(missedWindow ? 33.6 : 30));
        PayUsefulReply(cache, source, 4);
        clock.Advance(TimeSpan.FromSeconds(1));
        cache.ProcessRetryTick();
        Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(missedWindow ? 0 : 1));
        if (!missedWindow)
        {
            clock.Advance(TimeSpan.FromSeconds(31.9));
            cache.ProcessRetryTick();
            Assert.That(cache.TrackedRequestsInUse, Is.EqualTo(1));
            clock.Advance(TimeSpan.FromSeconds(0.7));
            cache.ProcessRetryTick();
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
        }
    }

    [Test]
    public async Task Whole_generation_expiry_releases_normal_and_overflow_sources_with_remaining_alternates()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock,
            maxPendingResourcesPerHandler: 1, overflowRequestLimit: 1);
        BatchTestHandler source = new();
        AddLocallyDeferred(cache, source, 0, 2);
        BatchTestHandler[] alternates = Enumerable.Range(0, 8).Select(static _ => new BatchTestHandler()).ToArray();
        for (int alternate = 0; alternate < alternates.Length; alternate++)
        {
            cache.Announced(alternate / 4, alternates[alternate]);
        }
        Assert.That(cache.HandlerReferences(source), Is.EqualTo((1, 1)));
        clock.Advance(TimeSpan.FromSeconds(33.6));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.HandlerReferences(source), Is.EqualTo((0, 0)));
            Assert.That(cache.TrackedRequestsInUse, Is.Zero);
            Assert.That(cache.OverflowRequestsInUse, Is.Zero);
            Assert.That(cache.RetainedAssociationsInUse, Is.Zero);
            Assert.That(cache.RawResourcesInRetryQueue, Is.Zero);
            foreach (BatchTestHandler alternate in alternates) Assert.That(cache.HandlerReferences(alternate), Is.EqualTo((0, 0)));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Announced(2, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.Announced(3, source), Is.EqualTo(AnnounceResult.RequestRequired));
            Assert.That(cache.TryDeferRequest(3, source), Is.True);
        }
    }

    [Test]
    public async Task Wide_ready_identity_sets_make_progress_and_rotate_the_cursor()
    {
        const int count = 20_000;
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        BatchTestHandler[] sources = Enumerable.Range(0, count).Select(static _ => new BatchTestHandler()).ToArray();
        for (int source = 0; source < count; source++)
        {
            BatchTestHandler handler = sources[source];
            handler.OnBatch = resources => cache.TryDeferRequest(resources[0], handler);
            AddLocallyDeferred(cache, handler, source, 1);
        }
        cache.ProcessRetryTick();
        Assert.That(sources.Count(static source => source.HandleMessagesCallCount == 1), Is.EqualTo(512));
        cache.ProcessRetryTick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sources.Count(static source => source.HandleMessagesCallCount == 1), Is.EqualTo(1024));
            Assert.That(sources.Select(static source => source.HandleMessagesCallCount), Is.All.LessThanOrEqualTo(1));
            Assert.That(cache.RetainedSelectionCapacity, Is.LessThanOrEqualTo(16_384));
        }
    }

    [Test]
    public async Task Repeated_local_rearming_reuses_bounded_selection_and_association_storage()
    {
        ManualTimeProvider clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock);
        RearmingHandler[] sources = Enumerable.Range(0, 16).Select(_ => new RearmingHandler(cache)).ToArray();
        for (int source = 0; source < sources.Length; source++) AddLocallyDeferred(cache, sources[source], source * 64, 64);
        for (int warmup = 0; warmup < 4; warmup++) cache.ProcessRetryTick();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int callback = 0; callback < 20; callback++) cache.ProcessRetryTick();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocated, Is.LessThan(20 * 2048));
            Assert.That(sources.Select(static source => source.Resources), Is.All.EqualTo(24 * 32));
            Assert.That(cache.RetainedSelectionCapacity, Is.LessThanOrEqualTo(16_384));
        }
    }

    [Test]
    public void Reused_peer_state_starts_clean_for_a_new_peer()
    {
        TestHandler source = new();
        TestHandler alternate = new();
        TestHandler next = new();
        AnnounceWithFallbacks(_cache, 1, source, alternate);
        // The source's local refusal is parked behind the pending alternate: its heap is empty, but it is still referenced.
        Assert.That(_cache.TryDeferRequest(1, source), Is.True);
        RetryCache<ResourceRequestMessage, ResourceId>.PeerStateView? parked = _cache.PeerStateOf(source);
        RetryCache<ResourceRequestMessage, ResourceId>.PeerStateView? ready = _cache.PeerStateOf(alternate);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parked, Is.Not.Null, "a referenced peer with an empty heap keeps its state");
            Assert.That(ready, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parked!.Value.References, Is.EqualTo(1));
            Assert.That(parked.Value.Associations, Is.Zero);
            Assert.That(ready!.Value.Ready, Is.True);
            Assert.That(_cache.ReadyPeers, Is.EqualTo(1));
            Assert.That(_cache.PooledPeerStates, Is.Zero);
        }

        _cache.Received(1);
        RetryCache<ResourceRequestMessage, ResourceId>.PeerStateView? pooled = _cache.NextPooledPeerState();
        Assert.That(pooled, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.PooledPeerStates, Is.EqualTo(2));
            Assert.That(_cache.IndexedPeers, Is.Zero);
            Assert.That(_cache.ReadyPeers, Is.Zero);
            Assert.That(_cache.FuturePeers, Is.Zero);
            Assert.That(pooled!.Value.Identity, Is.Null, "a pooled state does not keep its last peer alive");
            Assert.That(pooled.Value.References, Is.Zero);
            Assert.That(pooled.Value.Associations, Is.Zero);
            Assert.That(pooled.Value.Ready, Is.False);
            Assert.That(pooled.Value.HeapIndex, Is.EqualTo(-1));
        }

        AnnounceWithFallbacks(_cache, 2, source, next);
        RetryCache<ResourceRequestMessage, ResourceId>.PeerStateView? reused = _cache.PeerStateOf(next);
        Assert.That(reused, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reused!.Value.Node, Is.SameAs(pooled.Value.Node), "the new peer takes the pooled state");
            Assert.That(reused.Value.Identity, Is.SameAs(next));
            Assert.That(reused.Value.Sequence, Is.GreaterThan(Math.Max(parked.Value.Sequence, ready.Value.Sequence)),
                "a reused state is ordered after every earlier peer, like a new one");
            Assert.That(reused.Value.References, Is.EqualTo(1));
            Assert.That(reused.Value.Associations, Is.EqualTo(1));
            Assert.That(reused.Value.Ready, Is.False);
            Assert.That(reused.Value.HeapIndex, Is.Zero, "the only entry of the future heap");
            Assert.That(_cache.PeerStateOf(source), Is.Null);
            Assert.That(_cache.PeerStateOf(alternate), Is.Null);
            Assert.That(_cache.IndexedPeers, Is.EqualTo(1));
            Assert.That(_cache.FuturePeers, Is.EqualTo(1));
            Assert.That(_cache.ReadyPeers, Is.Zero);
            Assert.That(_cache.PooledPeerStates, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Idle_peer_state_pool_is_bounded_by_count_and_heap_capacity()
    {
        const int peers = 130;
        TestHandler source = new();
        for (int i = 0; i < peers; i++) AnnounceWithFallbacks(_cache, i, source, new TestHandler());
        Assert.That(_cache.IndexedPeers, Is.EqualTo(peers));
        for (int i = 0; i < peers; i++) _cache.Received(i);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_cache.IndexedPeers, Is.Zero);
            Assert.That(_cache.PooledPeerStates, Is.EqualTo(128), "at most 128 idle states are retained");
        }

        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, _timeProvider, timeoutMs: CacheTimeoutMs);
        TestHandler small = new();
        TestHandler large = new();
        for (int i = 0; i <= 1024; i++)
        {
            if (i < 1024) AnnounceWithFallbacks(cache, i, source, large, small);
            else AnnounceWithFallbacks(cache, i, source, large);
        }
        RetryCache<ResourceRequestMessage, ResourceId>.PeerStateView? smallState = cache.PeerStateOf(small);
        RetryCache<ResourceRequestMessage, ResourceId>.PeerStateView? largeState = cache.PeerStateOf(large);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(smallState, Is.Not.Null);
            Assert.That(largeState, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(smallState!.Value.AssociationCapacity, Is.EqualTo(1024));
            Assert.That(largeState!.Value.AssociationCapacity, Is.GreaterThan(1024));
        }

        for (int i = 0; i <= 1024; i++) cache.Received(i);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.IndexedPeers, Is.Zero);
            Assert.That(cache.PooledPeerStates, Is.EqualTo(1), "a heap above 1024 entries is not retained");
            Assert.That(cache.NextPooledPeerState()?.Node, Is.SameAs(smallState.Value.Node), "a heap of exactly 1024 entries is retained");
        }
    }

    [Test]
    public async Task Full_handler_bag_delays_without_reserving_until_its_lifecycle_ends()
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = CreateCappedCache();
        TestHandler source = new();
        TestHandler[] fallbacks = [new(), new(), new(), new()];
        AnnounceWithFallbacks(cache, 1, source, fallbacks);
        // A full bag replaces its last pending fallback once per lifecycle.
        TestHandler replacement = new();
        Assert.That(cache.Announced(1, replacement), Is.EqualTo(AnnounceResult.Delayed));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.HandlerReferences(replacement), Is.EqualTo((1, 0)), "the latest candidate is retained");
            Assert.That(cache.HandlerReferences(fallbacks[^1]), Is.EqualTo((0, 0)), "the displaced fallback is released");
        }
        // Runs the refused path once, so the measured calls below see only steady-state allocations.
        Assert.That(cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.Delayed));

        AssertRefusedWithoutReservation("full bag");

        _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
        cache.ProcessRetryTick();
        TestHandler[] candidates = [.. fallbacks, replacement];
        Assert.That(candidates.Count(static candidate => candidate.WasCalled), Is.EqualTo(1), "the retry selected one candidate");
        AssertRefusedWithoutReservation("full bag after a selection");

        cache.Received(1);
        TestHandler admitted = new();
        AnnounceWithFallbacks(cache, 1, source, admitted);
        Assert.That(cache.HandlerReferences(admitted), Is.EqualTo((1, 0)), "a new lifecycle admits a new fallback");

        void AssertRefusedWithoutReservation(string when)
        {
            TestHandler late = new();
            // A background GC that finishes marking inside the measured window counts the unused part of this thread's
            // allocation context as allocated (dotnet/runtime#134724, fixed for .NET 12 by dotnet/runtime#134855).
            // A blocking collection leaves the context empty, and it stays empty while nothing allocates.
            GC.Collect();
            long before = GC.GetAllocatedBytesForCurrentThread();
            AnnounceResult result = cache.Announced(1, late);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AnnounceResult.Delayed), when);
                Assert.That(allocated, Is.Zero, $"{when}: no source account is created and dropped");
                Assert.That(cache.HandlerReferences(late), Is.EqualTo((0, 0)), when);
            }
        }
    }

    [Test]
    public async Task Concurrent_candidates_for_a_bag_at_capacity_reserve_only_the_replacement()
    {
        const int Rounds = 16;
        const int Candidates = 8;
        HookedClock clock = new();
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = new(TestLogManager.Instance, clock, maxRetryRequests: MaxRetryRequests);
        for (int round = 0; round < Rounds; round++)
        {
            ResourceId resource = round;
            TestHandler[] fallbacks = [new(), new(), new(), new()];
            AnnounceWithFallbacks(cache, round, new TestHandler(), fallbacks);

            TestHandler[] candidates = new TestHandler[Candidates];
            AnnounceResult[] results = new AnnounceResult[Candidates];
            Thread[] announcers = new Thread[Candidates];
            for (int i = 0; i < Candidates; i++)
            {
                int index = i;
                candidates[i] = new TestHandler();
                results[i] = AnnounceResult.RequestRequired;
                announcers[i] = new Thread(() => results[index] = cache.Announced(resource, candidates[index])) { IsBackground = true };
            }

            bool queued = false;
            int reservedWhileQueued = -1;
            // Runs on this thread inside the tick's index lock: every candidate sees a bag that can still replace its last
            // pending fallback and queues on the lock, where only the first to enter can take that replacement.
            clock.OnNextTimestamp(() =>
            {
                foreach (Thread announcer in announcers) announcer.Start();
                queued = SpinWait.SpinUntil(
                    () => announcers.All(static announcer => announcer.ThreadState.HasFlag(ThreadState.WaitSleepJoin)),
                    TimeSpan.FromMilliseconds(AssertTimeoutMs));
                reservedWhileQueued = candidates.Count(candidate => cache.HandlerReferences(candidate) != (0, 0));
            });
            cache.ProcessRetryTick();
            foreach (Thread announcer in announcers) Assert.That(announcer.Join(AssertTimeoutMs), Is.True);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(queued, Is.True, "every candidate waits for the index lock");
                Assert.That(reservedWhileQueued, Is.Zero, "a candidate reserves no slot before the bag accepts it");
                Assert.That(results, Is.All.EqualTo(AnnounceResult.Delayed));
                Assert.That(candidates.Count(candidate => cache.HandlerReferences(candidate) == (1, 0)), Is.EqualTo(1), "one candidate takes the replacement");
                Assert.That(candidates.Count(candidate => cache.HandlerReferences(candidate) == (0, 0)), Is.EqualTo(Candidates - 1), "a refused candidate holds no slot");
                Assert.That(cache.HandlerReferences(fallbacks[^1]), Is.EqualTo((0, 0)), "the displaced fallback is released");
            }
        }
    }

    [Test]
    public async Task Replacement_takes_over_the_displaced_candidates_index_node()
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = CreateCappedCache();
        TestHandler source = new();
        TestHandler replacement = new();
        // Tracking another resource gives the replacement its account and peer state, so only an index node is left to allocate.
        AnnounceWithFallbacks(cache, 0, source, replacement);

        // The first replacement warms the path up, so the second sees only steady-state allocations.
        Replace(1);
        Assert.That(Replace(2), Is.Zero, "the replacement reuses the displaced candidate's index node");

        long Replace(int resource)
        {
            TestHandler[] fallbacks = [new(), new(), new(), new()];
            AnnounceWithFallbacks(cache, resource, source, fallbacks);
            int associations = cache.RetainedAssociationsInUse;
            // A background GC that finishes marking inside the measured window counts the unused part of this thread's
            // allocation context as allocated (dotnet/runtime#134724, fixed for .NET 12 by dotnet/runtime#134855).
            // A blocking collection leaves the context empty, and it stays empty while nothing allocates.
            GC.Collect();
            long before = GC.GetAllocatedBytesForCurrentThread();
            AnnounceResult result = cache.Announced(resource, replacement);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(cache.HandlerReferences(replacement), Is.EqualTo((resource + 1, 0)), "the replacement is retained");
                Assert.That(cache.HandlerReferences(fallbacks[^1]), Is.EqualTo((0, 0)), "the displaced fallback is released");
                Assert.That(cache.RetainedAssociationsInUse, Is.EqualTo(associations), "one index node per retained candidate");
            }
            return allocated;
        }
    }

    [Test]
    public void Handler_bag_is_full_only_for_its_active_lifecycle()
    {
        HandlerBag<ResourceRequestMessage> bag = new();
        TestHandler[] handlers = [new(), new(), new(), new(), new()];
        long first = bag.Activate();
        for (int i = 0; i < 3; i++) Assert.That(bag.Add(handlers[i], 4, first, out _), Is.EqualTo(HandlerBagAddResult.Added));
        Assert.That(bag.IsFull(4, first), Is.False);
        HandlerBagAddResult fourth = bag.Add(handlers[3], 4, first, out _);
        Assert.That(fourth, Is.EqualTo(HandlerBagAddResult.Added));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bag.IsFull(4, first), Is.False, "a full bag can still replace its last pending handler once");
            Assert.That(bag.IsFull(4, first + 1), Is.False, "another lifecycle's generation");
        }

        // A selection takes a pending handler; the lifecycle has accepted its maximum, so its one replacement displaces
        // a still pending handler and then the bag is full.
        Assert.That(bag.TryTakeSpecific(first, handlers[0]), Is.True);
        bool fullAfterSelection = bag.IsFull(4, first);
        Assert.That(fullAfterSelection, Is.False);
        HandlerBagAddResult replaced = bag.Add(handlers[4], 4, first, out IMessageHandler<ResourceRequestMessage>? displaced);
        Assert.That(replaced, Is.EqualTo(HandlerBagAddResult.Added));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(displaced, Is.Not.Null.And.Not.SameAs(handlers[0]), "the taken handler is never displaced");
            Assert.That(bag.IsFull(4, first), Is.True);
            Assert.That(bag.IsFull(4, first + 1), Is.False, "another lifecycle's generation");
        }
        Assert.That(bag.Add(new TestHandler(), 4, first, out _), Is.EqualTo(HandlerBagAddResult.Full));

        NoopBagProcessor processor = default;
        bool deactivated = bag.Deactivate(first, ref processor);
        Assert.That(deactivated, Is.True);
        bool fullOnceDeactivated = bag.IsFull(4, first);
        Assert.That(fullOnceDeactivated, Is.False, "deactivated");

        long second = bag.Activate();
        for (int i = 1; i < 5; i++) Assert.That(bag.Add(handlers[i], 4, second, out _), Is.EqualTo(HandlerBagAddResult.Added));
        Assert.That(bag.Add(handlers[0], 4, second, out _), Is.EqualTo(HandlerBagAddResult.Added), "the reused bag's one replacement");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bag.IsFull(4, second), Is.True);
            Assert.That(bag.IsFull(4, first), Is.False, "a stale generation never sees the reused bag as full");
        }
    }

    [Test]
    public void Default_handler_bag_is_bounded_without_connected_peers()
    {
        TestHandler[] fallbacks = [.. Enumerable.Range(0, MaxRetryRequests).Select(static _ => new TestHandler())];
        AnnounceWithFallbacks(_cache, 1, new TestHandler(), fallbacks);
        Assert.That(_cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.Delayed), "the one replacement");

        TestHandler late = new();
        AnnounceResult result = _cache.Announced(1, late);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AnnounceResult.Delayed));
            Assert.That(_cache.HandlerReferences(late), Is.EqualTo((0, 0)), "the default keeps a finite number of candidates");
        }
    }

    [Test]
    public async Task Full_handler_bag_keeps_one_candidate_per_connected_peer()
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = CreateCappedCache();
        TestHandler[] fallbacks = [.. Enumerable.Range(0, MaxRetryRequests + 2).Select(static _ => new TestHandler())];
        for (int i = 0; i < fallbacks.Length; i++) cache.OnPeerConnected();
        AnnounceWithFallbacks(cache, 1, new TestHandler(), fallbacks);
        Assert.That(cache.Announced(1, new TestHandler()), Is.EqualTo(AnnounceResult.Delayed), "the one replacement");

        TestHandler late = new();
        Assert.That(cache.Announced(1, late), Is.EqualTo(AnnounceResult.Delayed));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fallbacks.Count(f => cache.HandlerReferences(f) == (1, 0)), Is.EqualTo(fallbacks.Length - 1), "one place per connected peer");
            Assert.That(cache.HandlerReferences(late), Is.EqualTo((0, 0)), "the bag stays bounded");
        }
    }

    [Test]
    public async Task Full_handler_bag_replaces_a_disconnected_candidate([Values] bool asked)
    {
        await using RetryCache<ResourceRequestMessage, ResourceId> cache = CreateCappedCache();
        PeerBatchHandler[] candidates = [.. Enumerable.Range(0, MaxRetryRequests + 1).Select(static i => new PeerBatchHandler(TestItem.PublicKeys[i]))];
        AnnounceWithFallbacks(cache, 1, new TestHandler(), candidates);
        if (asked)
        {
            _timeProvider.Advance(TimeSpan.FromMilliseconds(CacheTimeoutMs));
            cache.ProcessRetryTick();
        }
        PeerBatchHandler gone = asked ? candidates.Single(static c => c.WasCalled || c.HandleMessagesCallCount > 0) : candidates[0];
        TestHandler refused = new();
        AnnounceResult refusedResult = cache.Announced(1, refused);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusedResult, Is.EqualTo(AnnounceResult.Delayed));
            Assert.That(cache.HandlerReferences(refused), Is.EqualTo((0, 0)), "a full bag refuses a new candidate");
        }

        gone.IsDisconnected = true;
        TestHandler later = new();
        Assert.That(cache.Announced(1, later), Is.EqualTo(AnnounceResult.Delayed));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.HandlerReferences(later), Is.EqualTo((1, 0)), "the later announcer takes the disconnected place");
            Assert.That(cache.HandlerReferences(gone), Is.EqualTo((0, 0)), "the disconnected candidate holds no slot");
        }
    }

    private RetryCache<ResourceRequestMessage, ResourceId> CreateCappedCache() =>
        new(TestLogManager.Instance, _timeProvider, timeoutMs: CacheTimeoutMs, token: _cancellationTokenSource.Token, maxRetryRequests: MaxRetryRequests);

    private static void AnnounceWithFallbacks(RetryCache<ResourceRequestMessage, ResourceId> cache, int resource,
        TestHandler source, params TestHandler[] fallbacks)
    {
        Assert.That(cache.Announced(resource, source), Is.EqualTo(AnnounceResult.RequestRequired));
        foreach (TestHandler fallback in fallbacks) Assert.That(cache.Announced(resource, fallback), Is.EqualTo(AnnounceResult.Delayed));
    }

    private struct NoopBagProcessor : IHandlerBagProcessor<ResourceRequestMessage>
    {
        public readonly void Process(IMessageHandler<ResourceRequestMessage> handler) { }
    }

    private static void PayUsefulReply(RetryCache<ResourceRequestMessage, ResourceId> cache,
        IMessageHandler<ResourceRequestMessage> source, int resource)
    {
        Assert.That(cache.Announced(resource, source), Is.EqualTo(AnnounceResult.RequestRequired));
        RetryRequestToken<ResourceId>[] tokens = [default];
        cache.CaptureRequestTokens([resource], source, tokens);
        cache.CompleteRequest(tokens[0].Confirmation, sent: true);
        object? progress = cache.CaptureUsefulProgress(source, tokens[0]);
        Assert.That(progress, Is.Not.Null);
        cache.Received(resource);
        cache.RecordUsefulProgress(progress, tokens[0]);
    }
}
