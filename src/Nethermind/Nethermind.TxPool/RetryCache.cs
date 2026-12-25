// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Microsoft.Extensions.ObjectPool;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Logging;
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.TxPool;

public sealed partial class RetryCache<TMessage, TResourceId> : IAsyncDisposable
    where TMessage : INew<TResourceId, TMessage>
    where TResourceId : struct, IEquatable<TResourceId>, IHash64bit<TResourceId>
{
    private const int DefaultTimeoutMs = 3500;
    private const int DefaultRequestingCacheSize = 1024;
    private const int DefaultMaxRetryRequests = 4;
    private const int DefaultMaxPendingResourcesPerHandler = 4096;
    private const int DefaultTrackedHandlerCapacity = 50;
    private const int DefaultExpiringQueueLimit = DefaultMaxPendingResourcesPerHandler * DefaultTrackedHandlerCapacity;
    internal const int DefaultOverflowRequestLimit = 500_000;
    internal const int MaxRetryResourcesPerTick = 512;
    internal const int MaxRetryResourcesPerHandlerPerTick = 256;
    internal const int MaxLocalRefusals = 48;
    private const int MaxDeferredOverflowResourcesPerHandler = 4096;
    private const int MaxStaleQueueEntriesPerTick = 32_768;
    private const int AdmissionLockCount = 64;
    private const int MaxRetainedHandlerBags = 2048;

    private readonly int _timeoutMs;
    private readonly TimeSpan _timeout;
    private readonly CancellationTokenSource _lifetimeCancellation;
    private readonly CancellationToken _token;
    private readonly int _checkMs;
    private readonly int _expiringQueueLimit;
    private readonly int _expiringQueuePhysicalLimit;
    private readonly int _maxRetryRequests;
    private int _connectedPeers;
    private readonly int _maxPendingResourcesPerHandler;
    private readonly int _overflowRequestLimit;
    private readonly long _overflowGenerationPeriodTimestampTicks;
    private readonly TimeProvider _timeProvider;

    /// <summary>Lets the announce path skip the lookup while no unclaimed entry can be alive.</summary>
    private long _lastUnclaimedPublishedAt = long.MinValue;
    private readonly Task _mainLoopTask;
    private static readonly ObjectPool<HandlerBag<TMessage>> _handlerBagsPool = new DefaultObjectPool<HandlerBag<TMessage>>(new HandlerBagPolicy<TMessage>(), maximumRetained: MaxRetainedHandlerBags);
    private readonly RetryRequestStore _retryRequests = new();
    private int _deferredOverflowRequestsInUse;
    private RetryBatches? _batchedRetryRequests;
    private readonly ExpiringQueue _expiringQueue = new();
    private readonly OverflowRequestStripe[]? _overflowRequestStripes;
    private readonly int[]? _overflowRequestGenerationCounts;
    private readonly Lock[]? _admissionLocks;
    private readonly ReaderWriterLockSlim _overflowGenerationLock = new(LockRecursionPolicy.NoRecursion);
    private int _expiringQueueCounter = 0;
    private int _trackedRequestsCounter = 0;
    private long _requestGeneration = 0;
    private long _overflowEpoch = 0;
    private int _overflowRequestsInUse = 0;
    private long _overflowGenerationStartedAt;
    private int _activeOperations = 0;
    private int _disposeState = 0;
    private readonly TaskCompletionSource _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _disposeReachedOperationBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AssociativeKeyCache<TResourceId> _requestingResources;
    private readonly ILogger _logger;

    internal int ResourcesInRetryQueue => Math.Max(0, Volatile.Read(ref _expiringQueueCounter));
    internal int RawResourcesInRetryQueue => Volatile.Read(ref _expiringQueueCounter);
    internal int ExpiringQueueCapacity => _expiringQueue.Capacity;
    internal int PendingHandlersInUse => Volatile.Read(ref _trackedHandlers);
    internal int RetainedBatchCapacity => Volatile.Read(ref _batchedRetryRequests)?.Capacity ?? 0;
    internal int TrackedRequestsInUse => Volatile.Read(ref _trackedRequestsCounter);
    internal int RetryRequestRetainedCapacity => _retryRequests.RetainedCapacity;

    /// <summary>Sizes every request stripe for <paramref name="capacity"/> entries, so allocation tests do not see stripe resizes.</summary>
    internal void EnsureRetryRequestCapacity(int capacity) => _retryRequests.EnsureCapacity(capacity);

    internal int OverflowRequestsInUse => Volatile.Read(ref _overflowRequestsInUse);
    internal Task DisposalReachedOperationBarrier => _disposeReachedOperationBarrier.Task;
    internal int OverflowRetainedCapacity
    {
        get
        {
            if (_overflowRequestStripes is null)
            {
                return 0;
            }

            int capacity = 0;
            for (int i = 0; i < _overflowRequestStripes.Length; i++)
            {
                lock (_admissionLocks![i])
                {
                    capacity += _overflowRequestStripes[i].Generations[0].EnsureCapacity(0);
                    capacity += _overflowRequestStripes[i].Generations[1].EnsureCapacity(0);
                }
            }

            return capacity;
        }
    }

    private readonly record struct RetryRequestEntry(
        HandlerBag<TMessage> Handlers,
        long Generation,
        IMessageHandler<TMessage>? SourceHandler,
        long RequestGeneration,
        IMessageHandler<TMessage>? LocallyDeferredHandler = null,
        bool UsesOverflowBudget = false,
        long RequestStartedAt = 0,
        long Attempt = 0,
        IMessageHandler<TMessage>? RequestedHandler = null,
        RetryState? State = null);

    private sealed class OverflowRequestHandler : IMessageHandler<TMessage>
    {
        public static readonly OverflowRequestHandler Instance = new();

        public void HandleMessage(TMessage message) { }
    }

    private sealed class RetryBatches
    {
        public readonly Dictionary<IBatchMessageHandler<TMessage, TResourceId>, List<TResourceId>> Requests = [with(ReferenceEqualityComparer.Instance)];
        public readonly Dictionary<TResourceId, RetryState> States = [];
        public readonly Dictionary<IBatchMessageHandler<TMessage, TResourceId>, List<long>> RequestGenerations = [with(ReferenceEqualityComparer.Instance)];
        private readonly List<List<TResourceId>> _buffers = [];
        private readonly List<List<long>?> _generationBuffers = [];

        public int Capacity
        {
            get
            {
                int capacity = 0;
                foreach (List<TResourceId> buffer in _buffers) capacity += buffer.Capacity;
                return capacity;
            }
        }

        public void Add(IBatchMessageHandler<TMessage, TResourceId> handler, TResourceId resourceId, long requestGeneration)
        {
            if (!Requests.TryGetValue(handler, out List<TResourceId>? resources))
            {
                int index = Requests.Count;
                if (index == _buffers.Count) _buffers.Add([]);
                resources = _buffers[index];
                Requests.Add(handler, resources);
                if (handler is IGenerationAwareBatchMessageHandler<TMessage, TResourceId> generationAwareHandler)
                {
                    if (index == _generationBuffers.Count)
                    {
                        _generationBuffers.Add([]);
                    }
                    else
                    {
                        _generationBuffers[index] ??= [];
                    }

                    RequestGenerations.Add(generationAwareHandler, _generationBuffers[index]!);
                }
                else if (index == _generationBuffers.Count)
                {
                    _generationBuffers.Add(null);
                }
            }
            resources.Add(resourceId);
            if (RequestGenerations.TryGetValue(handler, out List<long>? generations))
            {
                generations.Add(requestGeneration);
            }
        }

        public bool Reset()
        {
            Requests.Clear();
            States.Clear();
            RequestGenerations.Clear();
            foreach (List<TResourceId> buffer in _buffers)
            {
                buffer.Clear();
            }
            foreach (List<long>? buffer in _generationBuffers)
            {
                buffer?.Clear();
            }
            return Capacity <= MaxRetryResourcesPerHandlerPerTick * 4;
        }
    }

    private sealed class RetryRequestStore
    {
        private const int MaxRetainedStripeCapacity = 1024;
        private readonly Stripe[] _stripes = CreateStripes();

        public int RetainedCapacity
        {
            get
            {
                int capacity = 0;
                foreach (Stripe stripe in _stripes)
                {
                    lock (stripe.Sync) capacity += stripe.Entries.EnsureCapacity(0);
                }
                return capacity;
            }
        }

        public void EnsureCapacity(int capacity)
        {
            foreach (Stripe stripe in _stripes)
            {
                lock (stripe.Sync) stripe.Entries.EnsureCapacity(capacity);
            }
        }

        private static Stripe[] CreateStripes()
        {
            Stripe[] stripes = new Stripe[AdmissionLockCount];
            for (int i = 0; i < stripes.Length; i++) stripes[i] = new Stripe();
            return stripes;
        }

        private Stripe GetStripe(in TResourceId resourceId) => _stripes[(int)resourceId.GetHashCode64() & (_stripes.Length - 1)];

        public bool TryGetValue(in TResourceId resourceId, out RetryRequestEntry entry)
        {
            Stripe stripe = GetStripe(resourceId);
            lock (stripe.Sync) return stripe.Entries.TryGetValue(resourceId, out entry);
        }

        public bool ContainsKey(in TResourceId resourceId) => TryGetValue(resourceId, out _);

        public bool TryAdd(in TResourceId resourceId, RetryRequestEntry entry)
        {
            Stripe stripe = GetStripe(resourceId);
            lock (stripe.Sync) return stripe.Entries.TryAdd(resourceId, entry);
        }

        public bool TryUpdate(in TResourceId resourceId, RetryRequestEntry entry, RetryRequestEntry comparand)
        {
            Stripe stripe = GetStripe(resourceId);
            lock (stripe.Sync)
            {
                if (!stripe.Entries.TryGetValue(resourceId, out RetryRequestEntry current) || current != comparand)
                {
                    return false;
                }

                stripe.Entries[resourceId] = entry;
                return true;
            }
        }

        public bool TryRemove(in TResourceId resourceId, out RetryRequestEntry entry)
        {
            Stripe stripe = GetStripe(resourceId);
            lock (stripe.Sync)
            {
                bool removed = stripe.Entries.Remove(resourceId, out entry);
                if (removed) TrimEmptyStripe(stripe);
                return removed;
            }
        }

        public bool TryRemove(KeyValuePair<TResourceId, RetryRequestEntry> item)
        {
            Stripe stripe = GetStripe(item.Key);
            lock (stripe.Sync)
            {
                bool removed = stripe.Entries.TryGetValue(item.Key, out RetryRequestEntry entry)
                    && entry == item.Value
                    && stripe.Entries.Remove(item.Key);
                if (removed) TrimEmptyStripe(stripe);
                return removed;
            }
        }

        private static void TrimEmptyStripe(Stripe stripe)
        {
            if (stripe.Entries.Count == 0 && stripe.Entries.EnsureCapacity(0) > MaxRetainedStripeCapacity)
            {
                stripe.Entries.TrimExcess();
            }
        }

        public ArrayPoolList<KeyValuePair<TResourceId, RetryRequestEntry>> GetSnapshot()
        {
            ArrayPoolList<KeyValuePair<TResourceId, RetryRequestEntry>> entries = new(0);
            foreach (Stripe stripe in _stripes)
            {
                lock (stripe.Sync)
                {
                    foreach (KeyValuePair<TResourceId, RetryRequestEntry> entry in stripe.Entries) entries.Add(entry);
                }
            }

            return entries;
        }

        private sealed class Stripe
        {
            public readonly Lock Sync = new();
            public readonly Dictionary<TResourceId, RetryRequestEntry> Entries = [];
        }
    }

    private sealed class ExpiringQueue
    {
        private const int MaxRetainedCapacity = 16_384;
        private readonly Lock _lock = new();
        private readonly Queue<(TResourceId ResourceId, long RequestGeneration, long EnqueuedAt)> _queue = new();
        private int _lowUsageTicks;

        public int Capacity
        {
            get
            {
                lock (_lock) return _queue.EnsureCapacity(0);
            }
        }

        public void TrimExcess()
        {
            lock (_lock)
            {
                if (_queue.Count > MaxRetainedCapacity / 2 || _queue.EnsureCapacity(0) <= MaxRetainedCapacity)
                {
                    _lowUsageTicks = 0;
                    return;
                }
                // Keep burst capacity until demand has stayed low across several retry ticks.
                if (++_lowUsageTicks >= 3)
                {
                    _queue.TrimExcess();
                    _lowUsageTicks = 0;
                }
            }
        }

        public void Enqueue((TResourceId ResourceId, long RequestGeneration, long EnqueuedAt) item)
        {
            lock (_lock)
            {
                _queue.Enqueue(item);
                if (_queue.Count > MaxRetainedCapacity / 2) _lowUsageTicks = 0;
            }
        }

        public bool TryDequeueExpired(TimeProvider timeProvider, TimeSpan timeout,
            out (TResourceId ResourceId, long RequestGeneration, long EnqueuedAt) item)
        {
            lock (_lock)
            {
                if (!_queue.TryPeek(out item) || timeProvider.GetElapsedTime(item.EnqueuedAt) < timeout) return false;
                _queue.Dequeue();
                return true;
            }
        }

        public bool TryDequeue(out (TResourceId ResourceId, long RequestGeneration, long EnqueuedAt) item)
        {
            lock (_lock) return _queue.TryDequeue(out item);
        }
    }

    private sealed class OverflowRequestStripe(int initialGenerationCapacity)
    {
        private const int MaxRetainedGenerationCapacity = 1_024;
        private const int MaxReusedGenerationCapacity = 16_384;
        // HashSet grows 431 to 919, still below the retention cap; requesting 512 rounds to 521 and grows to 1103.
        public const int MaxWarmSpareCapacity = 431;

        public readonly HashSet<TResourceId>[] Generations = [[], []];
        public readonly int RetainedGenerationCapacityLimit = Math.Min(
            initialGenerationCapacity * 2,
            MaxRetainedGenerationCapacity);
        public readonly int ReusedGenerationCapacityLimit = Math.Min(initialGenerationCapacity * 2, MaxReusedGenerationCapacity);
        public readonly long[] Epochs = [0, -1];
        public readonly bool[] WarmSpare = new bool[2];
        public readonly bool[] ReusedWarmSpare = new bool[2];
    }

    public RetryCache(
        ILogManager logManager,
        int timeoutMs = DefaultTimeoutMs,
        int requestingCacheSize = DefaultRequestingCacheSize,
        int expiringQueueLimit = DefaultExpiringQueueLimit,
        int maxRetryRequests = DefaultMaxRetryRequests,
        CancellationToken token = default,
        int maxPendingResourcesPerHandler = DefaultMaxPendingResourcesPerHandler)
        : this(
            logManager,
            TimeProvider.System,
            timeoutMs,
            requestingCacheSize,
            expiringQueueLimit,
            maxRetryRequests,
            maxPendingResourcesPerHandler,
            overflowRequestLimit: 0,
            token: token)
    {
    }

    internal RetryCache(
        ILogManager logManager,
        TimeProvider timeProvider,
        int timeoutMs = DefaultTimeoutMs,
        int requestingCacheSize = DefaultRequestingCacheSize,
        int expiringQueueLimit = DefaultExpiringQueueLimit,
        int maxRetryRequests = DefaultMaxRetryRequests,
        int maxPendingResourcesPerHandler = DefaultMaxPendingResourcesPerHandler,
        int overflowRequestLimit = 0,
        CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requestingCacheSize);
        _logger = logManager.GetClassLogger(typeof(RetryCache<,>));

        _timeoutMs = timeoutMs;
        _timeout = TimeSpan.FromMilliseconds(timeoutMs);
        _checkMs = Math.Max(1, _timeoutMs / 5);
        _requestingResources = new(requestingCacheSize);
        _expiringQueueLimit = expiringQueueLimit;
        _maxRetryRequests = maxRetryRequests;
        _maxPendingResourcesPerHandler = maxPendingResourcesPerHandler;
        _overflowRequestLimit = Math.Max(0, overflowRequestLimit);
        _overflowGenerationPeriodTimestampTicks = Math.Max(
            1,
            (long)Math.Ceiling(_timeout.TotalSeconds * timeProvider.TimestampFrequency));
        _expiringQueuePhysicalLimit = (int)Math.Min(int.MaxValue, (long)_expiringQueueLimit + _overflowRequestLimit);
        _overflowRequestStripes = _overflowRequestLimit > 0 ? CreateOverflowRequestStripes(_overflowRequestLimit) : null;
        _overflowRequestGenerationCounts = _overflowRequestLimit > 0 ? new int[2] : null;
        _admissionLocks = _overflowRequestLimit > 0 ? CreateAdmissionLocks() : null;
        _overflowGenerationStartedAt = timeProvider.GetTimestamp();
        _timeProvider = timeProvider;
        _lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _token = _lifetimeCancellation.Token;
        // Not Task.Run: the retry timer must exist when the constructor returns, not when a pool thread gets to it.
        _mainLoopTask = RunAsync();
    }

    private async Task RunAsync()
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(_checkMs), _timeProvider);

        while (await timer.WaitForNextTickAsync(_token).ConfigureAwait(false))
        {
            ProcessRetryTick();
        }

        if (_logger.IsDebug) _logger.Debug($"{typeof(TResourceId)} retry cache stopped");
    }

    internal void ProcessRetryTick()
    {
        if (!TryEnterOperation()) return;
        RetryBatches? batches = null;
        List<RetryState>? selected = null;
        RetrySelectionScratch? scratch = null;
        int expiryWork = 0;
        int selectionWork = 0;
        try
        {
            lock (_indexLock)
            {
                ExpireLocalRequests(ref expiryWork);
                selected = SelectRetryRequests(ref selectionWork, out scratch);
            }
            DispatchSelected(selected, ref batches);
            bool noSelection = selected.Count == 0;
            FinishDispatches(selected);
            selected = null;
            int queueWork = 0;
            CleanExpiryQueue(ref queueWork, expiryWork == 0 && noSelection
                ? MaxStaleQueueEntriesPerTick - selectionWork : 8192);
        }
        catch (Exception ex)
        {
            if (_logger.IsError) _logger.Error($"Unexpected error in {typeof(TResourceId)} retry cache loop", ex);
            Clear();
        }
        finally
        {
            if (selected is not null) FinishDispatches(selected);
            if (scratch is not null && scratch.Reset()) Interlocked.CompareExchange(ref _selectionScratch, scratch, null);
            ReturnBatchedRetryRequests(batches);
            MaintainOverflowStorage();
            _expiringQueue.TrimExcess();
            ExitOperation();
        }
    }

    private void DispatchSelected(List<RetryState> selected, ref RetryBatches? batches)
    {
        foreach (RetryState state in selected)
        {
            if (state.SelectedHandler is IBatchMessageHandler<TMessage, TResourceId> batchHandler)
                CollectRetryRequest(state.Resource, batchHandler, ref batches, state);
            else if (PrepareDispatch(state, out IMessageHandler<TMessage>? handler))
                CollectRetryRequest(state.Resource, handler!, ref batches, state);
        }
        SendBatchedRetryRequests(batches);
    }

    public AnnounceResult Announced(in TResourceId resourceId, IMessageHandler<TMessage> handler)
        => Announced(in resourceId, handler, out _);

    /// <summary>Announces a resource and returns the request-generation token for a request that this call admits.</summary>
    /// <param name="requestGeneration">The token identifying the admitted request attempt, or zero when it is not tracked.</param>
    public AnnounceResult Announced(in TResourceId resourceId, IMessageHandler<TMessage> handler, out long requestGeneration)
    {
        requestGeneration = 0;
        if (!TryEnterOperation())
        {
            return AnnounceResult.RequestRequired;
        }

        try
        {
            return AnnouncedCore(resourceId, handler, out requestGeneration);
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>Retains the actual handler for bounded retry after a local admission refusal.</summary>
    /// <remarks>Unsent overflow requests reuse the existing global overflow budget and expiry queue, with at most 4096 additional source references per handler.</remarks>
    /// <param name="resourceId">The resource whose request was not sent.</param>
    /// <param name="handler">The requesting handler to retain for retry.</param>
    /// <returns>Whether the request retains this handler for retry.</returns>
    internal bool TryDeferRequest(in TResourceId resourceId, IMessageHandler<TMessage> handler)
    {
        if (!TryEnterOperation()) return false;
        try
        {
            lock (_indexLock)
            {
                while (_retryRequests.TryGetValue(resourceId, out RetryRequestEntry entry))
                {
                    long dispatchGeneration = GetDispatchGeneration(resourceId, handler);
                    if (dispatchGeneration != 0 && dispatchGeneration != entry.RequestGeneration) return false;
                    RetryState? state = GetState(resourceId, ref entry);
                    if (state is null) return false;
                    long now = _timeProvider.GetTimestamp();
                    state.RequestDue = now;
                    if (!IsLive(state, now))
                    {
                        TryRemove(resourceId, entry);
                        return false;
                    }
                    if (entry.LocallyDeferredHandler is { } deferred)
                    {
                        RefreshAssociations(state);
                        return ReferenceEquals(deferred, handler);
                    }
                    if (state.HasLocalLifetime && state.LocalRefusals >= MaxLocalRefusals)
                    {
                        TryRemove(resourceId, entry);
                        return false;
                    }
                    bool extraSlot = !ReferenceEquals(entry.SourceHandler, handler);
                    if (extraSlot && !TryReserveHandlerSlot(handler)) return false;
                    RetryRequestEntry refused = entry with { LocallyDeferredHandler = handler };
                    if (!_retryRequests.TryUpdate(resourceId, refused, entry))
                    {
                        if (extraSlot) ReleaseHandlerSlot(handler);
                        continue;
                    }
                    if (!state.HasLocalLifetime)
                    {
                        state.HasLocalLifetime = true;
                        state.Due = now + LocalLifetimeTicks;
                        lock (state.Source.Bucket.Sync) state.ProgressEpoch = state.Source.PaymentSequence;
                    }
                    state.LocalRefusals++;
                    _localExpiry.Add(state);
                    PublishAssociation(resourceId, handler, refused.RequestGeneration, local: true);
                    return true;
                }
            }
            return GetDispatchGeneration(resourceId, handler) == 0
                && TryDeferOverflowRequest(resourceId, handler) && TryDeferRequest(resourceId, handler);
        }
        finally { ExitOperation(); }
    }

    /// <summary>
    /// The fallback candidates kept per resource: the configured count, raised to the number of connected peers so
    /// that silent peers cannot fill every place before an honest announcer.
    /// </summary>
    private int MaxCandidates => Math.Max(_maxRetryRequests, Volatile.Read(ref _connectedPeers));

    internal int ConnectedPeers => Volatile.Read(ref _connectedPeers);

    /// <summary>Counts a connected peer toward the fallback candidates kept per resource.</summary>
    internal void OnPeerConnected() => Interlocked.Increment(ref _connectedPeers);

    /// <summary>Stops counting a disconnected peer toward the fallback candidates kept per resource.</summary>
    internal void OnPeerDisconnected() => Interlocked.Decrement(ref _connectedPeers);

    private AnnounceResult AnnouncedCore(in TResourceId resourceId, IMessageHandler<TMessage> handler, out long requestGeneration)
    {
        requestGeneration = 0;
        if (_token.IsCancellationRequested)
        {
            return AnnounceResult.RequestRequired;
        }

        while (!_requestingResources.Contains(resourceId))
        {
            if (_retryRequests.TryGetValue(resourceId, out RetryRequestEntry existingEntry))
            {
                if (existingEntry.SourceHandler is null)
                {
                    if (TryClaim(resourceId, existingEntry, handler, out requestGeneration))
                    {
                        return AnnounceResult.RequestRequired;
                    }

                    return AnnounceResult.Delayed;
                }

                if (ReferenceEquals(existingEntry.SourceHandler, handler))
                {
                    return AnnounceResult.Delayed;
                }

                // A full bag refuses every later candidate of its lifecycle; answering here keeps them off the index lock.
                int maxCandidates = MaxCandidates;
                if (existingEntry.Handlers.IsFull(maxCandidates, existingEntry.Generation, handler))
                {
                    return AnnounceResult.Delayed;
                }

                bool candidateSlotReserved = false;
                HandlerBagAddResult addResult = HandlerBagAddResult.Inactive;
                IMessageHandler<TMessage>? displacedHandler = null;
                try
                {
                    lock (_indexLock)
                    {
                        if (_retryRequests.TryGetValue(resourceId, out RetryRequestEntry current)
                            && current.RequestGeneration == existingEntry.RequestGeneration
                            && current.Generation == existingEntry.Generation)
                        {
                            // A bag only fills up under this lock, so of the candidates that passed the check above
                            // together only the ones it still has a place for reserve a slot. The others would create
                            // and drop a source account per hash for a peer with nothing pending.
                            if (existingEntry.Handlers.IsFull(maxCandidates, existingEntry.Generation))
                            {
                                return AnnounceResult.Delayed;
                            }

                            candidateSlotReserved = TryReserveHandlerSlot(handler);
                            if (!candidateSlotReserved)
                            {
                                _logger.TraceWarn($"{handler} has reached the pending {typeof(TResourceId)} limit, suppressing request");
                                return AnnounceResult.Delayed;
                            }

                            addResult = existingEntry.Handlers.Add(handler, maxCandidates, existingEntry.Generation, out displacedHandler);
                            if (addResult is HandlerBagAddResult.Added)
                            {
                                candidateSlotReserved = false;
                                PublishAssociation(resourceId, handler, existingEntry.RequestGeneration, replaced: displacedHandler);
                            }
                        }
                    }
                }
                finally
                {
                    if (candidateSlotReserved)
                    {
                        ReleaseHandlerSlot(handler);
                    }
                    if (displacedHandler is not null) ReleaseHandlerSlot(displacedHandler);
                }

                if (addResult is not HandlerBagAddResult.Inactive)
                {
                    return AnnounceResult.Delayed;
                }

                if (_retryRequests.TryGetValue(resourceId, out RetryRequestEntry currentEntry)
                    && currentEntry == existingEntry)
                {
                    return AnnounceResult.RequestRequired;
                }

                continue;
            }

            HandlerBag<TMessage>? newBag = null;
            bool published = false;
            bool trackedSlotReserved = false;
            bool queueSlotReserved = false;
            bool handlerSlotReserved = TryReserveHandlerSlot(handler);
            if (!handlerSlotReserved)
            {
                if (TryReserveOverflowRequest(resourceId))
                {
                    return AnnounceResult.RequestRequired;
                }

                _logger.TraceWarn($"Shared pending {typeof(TResourceId)} overflow request is already pending or capacity is full, suppressing request from {handler}");
                return AnnounceResult.Delayed;
            }

            try
            {
                trackedSlotReserved = TryReserveTrackedSlot();
                if (!trackedSlotReserved)
                {
                    _logger.TraceWarn($"{typeof(TResourceId)} tracked request limit is full, bypassing retry tracking");
                    return _overflowRequestStripes is null || TryReserveOverflowRequest(resourceId)
                        ? AnnounceResult.RequestRequired
                        : AnnounceResult.Delayed;
                }

                queueSlotReserved = TryReserveExpiringQueueSlot();
                if (!queueSlotReserved)
                {
                    _logger.TraceWarn($"{typeof(TResourceId)} expiry queue is full, bypassing retry tracking");
                    return _overflowRequestStripes is null || TryReserveOverflowRequest(resourceId)
                        ? AnnounceResult.RequestRequired
                        : AnnounceResult.Delayed;
                }

                newBag = _handlerBagsPool.Get();
                RetryRequestEntry newEntry = new(
                    newBag,
                    newBag.Activate(),
                    handler,
                    Interlocked.Increment(ref _requestGeneration), RequestStartedAt: _timeProvider.GetTimestamp());
                published = TryPublishTrackedRequest(resourceId, newEntry);

                if (published)
                {
                    // First announcer: not added to the retry bag because the caller receives
                    // RequestRequired and will immediately request the resource itself.
                    // Only subsequent announcers (via TryAdd) are registered for retry.
                    Enqueue(resourceId, newEntry);
                    trackedSlotReserved = false;
                    queueSlotReserved = false;
                    handlerSlotReserved = false;
                    requestGeneration = newEntry.RequestGeneration;
                    return AnnounceResult.RequestRequired;
                }

                RetryRequestEntry overflowEntry = newEntry with { SourceHandler = OverflowRequestHandler.Instance };
                published = TryPromoteOverflowRequest(resourceId, overflowEntry);
                if (published)
                {
                    IMessageHandler<TMessage>? displacedHandler = null;
                    try
                    {
                        // The promoting announcer is the entry's first retry candidate; register it like a later announcer.
                        lock (_indexLock)
                        {
                            if (newBag.Add(handler, MaxCandidates, overflowEntry.Generation, out displacedHandler) is HandlerBagAddResult.Added)
                            {
                                handlerSlotReserved = false;
                                PublishAssociation(resourceId, handler, overflowEntry.RequestGeneration, replaced: displacedHandler);
                            }
                        }
                    }
                    finally
                    {
                        if (displacedHandler is not null) ReleaseHandlerSlot(displacedHandler);
                    }

                    Enqueue(resourceId, overflowEntry);
                    trackedSlotReserved = false;
                    queueSlotReserved = false;
                    return AnnounceResult.Delayed;
                }
            }
            finally
            {
                if (queueSlotReserved)
                {
                    Interlocked.Decrement(ref _expiringQueueCounter);
                }

                if (trackedSlotReserved)
                {
                    Interlocked.Decrement(ref _trackedRequestsCounter);
                }

                if (handlerSlotReserved)
                {
                    ReleaseHandlerSlot(handler);
                }

                if (!published && newBag is not null)
                {
                    _handlerBagsPool.Return(newBag);
                }
            }

            if (IsOverflowRequestPending(resourceId))
            {
                return AnnounceResult.Delayed;
            }
        }

        if (_logger.IsTrace) _logger.Trace($"Announced {resourceId} by {handler}, but a retry is in progress already, immediately firing");

        return AnnounceResult.RequestRequired;
    }

    private void Enqueue(TResourceId resourceId, RetryRequestEntry entry) =>
        _expiringQueue.Enqueue((resourceId, entry.RequestGeneration, _timeProvider.GetTimestamp()));

    /// <summary>Reports an omitted resource for the specific request attempt that carried it.</summary>
    /// <param name="requestGeneration">The request-generation token captured when that attempt was admitted.</param>
    /// <remarks>The retry advances only when both the requesting handler and its captured generation still match.</remarks>
    public void Undelivered(in TResourceId resourceId, IMessageHandler<TMessage> requestHandler, long requestGeneration) =>
        Undelivered(new ReadOnlySpan<TResourceId>(in resourceId), new ReadOnlySpan<long>(in requestGeneration), requestHandler);

    /// <summary>Reports omitted resources together with the request-generation token for each attempt.</summary>
    /// <param name="resourceIds">Resources whose current request was answered without the resource.</param>
    /// <param name="requestGenerations">The attempt token corresponding to each resource.</param>
    /// <param name="requestHandler">The handler that made the current request for every resource.</param>
    public void Undelivered(ReadOnlySpan<TResourceId> resourceIds, ReadOnlySpan<long> requestGenerations, IMessageHandler<TMessage> requestHandler)
    {
        if (resourceIds.Length != requestGenerations.Length)
        {
            throw new ArgumentException("Resource and request-generation counts must match.", nameof(requestGenerations));
        }

        if (!TryEnterOperation())
        {
            return;
        }

        RetryBatches? batches = null;
        List<RetryState>? selected = null;
        RetrySelectionScratch? scratch = null;
        try
        {
            lock (_indexLock)
            {
                selected = SelectAfterOmission(resourceIds, requestGenerations, requestHandler, out scratch);
            }

            DispatchSelected(selected, ref batches);
            FinishDispatches(selected);
            selected = null;
        }
        finally
        {
            if (selected is not null) FinishDispatches(selected);
            if (scratch is not null && scratch.Reset()) Interlocked.CompareExchange(ref _selectionScratch, scratch, null);
            ReturnBatchedRetryRequests(batches);
            ExitOperation();
        }
    }

    public void Received(in TResourceId resourceId)
    {
        if (!TryEnterOperation())
        {
            return;
        }

        try
        {
            ReceivedCore(resourceId);
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>
    /// Keeps a delivered resource tracked for retry because this node could not consume it yet.
    /// </summary>
    /// <remarks>Granted at most once per request sent in the resource's retry lifecycle, counting the first
    /// announcer's, so resending the resource cannot buy more deferrals than requests this node made.</remarks>
    /// <returns><see langword="false"/> when the resource is untracked or its deferrals are spent, in which
    /// case the caller treats it as received.</returns>
    internal bool TryDefer(in TResourceId resourceId)
    {
        if (!TryEnterOperation())
        {
            return false;
        }

        try
        {
            return _retryRequests.TryGetValue(resourceId, out RetryRequestEntry entry)
                && entry.SourceHandler is not null
                && entry.Handlers.TryDefer(entry.Generation);
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>Tracks a delivered resource nobody requested, so the first peer to announce it later is asked for it once.</summary>
    /// <remarks>Unclaimed, the entry grants no deferral and expires after the usual timeout; it uses a tracked slot.</remarks>
    /// <returns><see langword="false"/> when it is already requested or cannot be tracked: treat it as received.</returns>
    internal bool TryAwaitAnnouncement(in TResourceId resourceId)
    {
        if (!TryEnterOperation())
        {
            return false;
        }

        try
        {
            return AwaitAnnouncementCore(resourceId);
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>Lets <paramref name="handler"/> make the request an unclaimed entry waits for; true means request it.</summary>
    internal bool TryClaimUnrequested(in TResourceId resourceId, IMessageHandler<TMessage> handler)
        => TryClaimUnrequested(in resourceId, handler, out _);

    internal bool TryClaimUnrequested(in TResourceId resourceId, IMessageHandler<TMessage> handler, out long requestGeneration)
    {
        requestGeneration = 0;
        if (!MayHaveUnclaimed() || !TryEnterOperation())
        {
            return false;
        }

        try
        {
            return !_token.IsCancellationRequested
                && _retryRequests.TryGetValue(resourceId, out RetryRequestEntry entry)
                && entry.SourceHandler is null
                && TryClaim(resourceId, entry, handler, out requestGeneration);
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <summary>Whether an unclaimed entry waits for <paramref name="resourceId"/>; a resend must not consume it.</summary>
    internal bool IsAwaitingAnnouncement(in TResourceId resourceId)
    {
        if (!MayHaveUnclaimed() || !TryEnterOperation())
        {
            return false;
        }

        try
        {
            return _retryRequests.TryGetValue(resourceId, out RetryRequestEntry entry) && entry.SourceHandler is null;
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <remarks>Twice the timeout leaves room for expiry to run late; past it, no unclaimed entry can be alive.</remarks>
    private bool MayHaveUnclaimed()
    {
        long last = Volatile.Read(ref _lastUnclaimedPublishedAt);
        return last != long.MinValue && _timeProvider.GetElapsedTime(last) < _timeout * 2;
    }

    private bool AwaitAnnouncementCore(in TResourceId resourceId)
    {
        if (_token.IsCancellationRequested)
        {
            return false;
        }

        if (_retryRequests.TryGetValue(resourceId, out RetryRequestEntry existingEntry))
        {
            return existingEntry.SourceHandler is null;
        }

        if (!TryReserveTrackedSlot())
        {
            return false;
        }

        if (!TryReserveExpiringQueueSlot())
        {
            Interlocked.Decrement(ref _trackedRequestsCounter);
            return false;
        }

        HandlerBag<TMessage> bag = _handlerBagsPool.Get();
        RetryRequestEntry entry = new(bag, bag.Activate(), null, Interlocked.Increment(ref _requestGeneration), RequestStartedAt: _timeProvider.GetTimestamp());
        if (TryPublishTrackedRequest(resourceId, entry))
        {
            Volatile.Write(ref _lastUnclaimedPublishedAt, _timeProvider.GetTimestamp());
            Enqueue(resourceId, entry);
            return true;
        }

        Interlocked.Decrement(ref _expiringQueueCounter);
        Interlocked.Decrement(ref _trackedRequestsCounter);
        _handlerBagsPool.Return(bag);
        return _retryRequests.TryGetValue(resourceId, out existingEntry) && existingEntry.SourceHandler is null;
    }

    private bool TryClaim(in TResourceId resourceId, RetryRequestEntry entry, IMessageHandler<TMessage> handler, out long requestGeneration)
    {
        requestGeneration = 0;
        if (!TryReserveHandlerSlot(handler))
        {
            _logger.TraceWarn($"{handler} has reached the pending {typeof(TResourceId)} limit, suppressing request");
            return false;
        }

        // A claim starts its own timeout under a new generation; without a queue slot it is refused, as nothing
        // would be left to expire it.
        if (!TryReserveExpiringQueueSlot())
        {
            ReleaseHandlerSlot(handler);
            return false;
        }

        RetryRequestEntry claimed = entry with { SourceHandler = handler, RequestGeneration = Interlocked.Increment(ref _requestGeneration), RequestStartedAt = _timeProvider.GetTimestamp() };
        if (_retryRequests.TryUpdate(resourceId, claimed, entry))
        {
            Enqueue(resourceId, claimed);
            requestGeneration = claimed.RequestGeneration;
            return true;
        }

        Interlocked.Decrement(ref _expiringQueueCounter);
        ReleaseHandlerSlot(handler);
        return false;
    }

    private void ReceivedCore(in TResourceId resourceId)
    {
        if (_logger.IsTrace) _logger.Trace($"Received {resourceId}");

        if (_retryRequests.TryRemove(resourceId, out RetryRequestEntry entry))
        {
            ReleaseRequestBudget(entry);
            Return(entry);
        }

        ReleaseOverflowRequest(resourceId);

        _requestingResources.Delete(resourceId);
    }

    private void Clear()
    {
        while (_expiringQueue.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _expiringQueueCounter);
        }

        _requestingResources.Clear();
        ClearOverflowRequests();

        using ArrayPoolList<KeyValuePair<TResourceId, RetryRequestEntry>> retryRequests = _retryRequests.GetSnapshot();
        foreach (KeyValuePair<TResourceId, RetryRequestEntry> kvp in retryRequests)
        {
            if (_retryRequests.TryRemove(kvp))
            {
                ReleaseRequestBudget(kvp.Value);
                Return(kvp.Value);
            }
        }

    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0)
        {
            await _disposeCompletion.Task;
            return;
        }

        Exception? disposeException = null;
        try
        {
            await _lifetimeCancellation.CancelAsync();
            try
            {
                await _mainLoopTask;
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested) { }

            _disposeReachedOperationBarrier.TrySetResult();
        }
        catch (Exception ex)
        {
            disposeException = ex;
        }
        finally
        {
            while (Volatile.Read(ref _activeOperations) != 0)
            {
                await Task.Yield();
            }

            try
            {
                Clear();
                ReleaseOverflowStorage();
                _batchedRetryRequests = null;
                _selectionScratch = null;
            }
            catch (Exception ex)
            {
                disposeException = disposeException is null ? ex : new AggregateException(disposeException, ex);
            }

            try
            {
                _overflowGenerationLock.Dispose();
            }
            catch (Exception ex)
            {
                disposeException = disposeException is null ? ex : new AggregateException(disposeException, ex);
            }

            _lifetimeCancellation.Dispose();

            Volatile.Write(ref _disposeState, 2);
            if (disposeException is null)
            {
                _disposeCompletion.TrySetResult();
            }
            else
            {
                _disposeCompletion.TrySetException(disposeException);
            }
        }

        if (disposeException is not null)
        {
            ExceptionDispatchInfo.Capture(disposeException).Throw();
        }
    }

    private void SendBatchedRetryRequests(RetryBatches? batchedRetryRequests)
    {
        if (batchedRetryRequests is null)
        {
            return;
        }

        foreach (KeyValuePair<IBatchMessageHandler<TMessage, TResourceId>, List<TResourceId>> kvp in batchedRetryRequests.Requests)
        {
            using (new DispatchScope(this, kvp.Key, batchedRetryRequests.States, null))
            {
                try
                {
                    batchedRetryRequests.RequestGenerations.TryGetValue(kvp.Key, out List<long>? requestGenerations);
                    for (int i = kvp.Value.Count - 1; i >= 0; i--)
                    {
                        if (PrepareDispatch(batchedRetryRequests.States[kvp.Value[i]], out IMessageHandler<TMessage>? handler)
                            && ReferenceEquals(handler, kvp.Key)) continue;
                        kvp.Value.RemoveAt(i);
                        requestGenerations?.RemoveAt(i);
                    }
                    if (kvp.Value.Count == 0) continue;
                    ReadOnlySpan<TResourceId> resourceIds = CollectionsMarshal.AsSpan(kvp.Value);
                    if (kvp.Key is IGenerationAwareBatchMessageHandler<TMessage, TResourceId> generationAwareHandler
                        && requestGenerations is not null)
                    {
                        generationAwareHandler.HandleMessages(resourceIds, CollectionsMarshal.AsSpan(requestGenerations));
                    }
                    else
                    {
                        kvp.Key.HandleMessages(resourceIds);
                    }
                }
                catch (Exception ex)
                {
                    foreach (TResourceId resource in kvp.Value)
                    {
                        if (_retryRequests.TryGetValue(resource, out RetryRequestEntry entry) && entry.UsesOverflowBudget)
                            TryDeferRequest(resource, kvp.Key);
                    }
                    _logger.TraceError($"Failed to send batched retry requests to {kvp.Key} for {kvp.Value.Count} {typeof(TResourceId)} resources", ex);
                }
            }
        }
    }

    private void CollectRetryRequest(
        TResourceId resourceId,
        IMessageHandler<TMessage> retryHandler,
        ref RetryBatches? batchedRetryRequests,
        RetryState state)
    {
        if (_logger.IsTrace) _logger.Trace($"Sending a retry request for {resourceId}");

        if (retryHandler is IBatchMessageHandler<TMessage, TResourceId> batchRetryHandler)
        {
            batchedRetryRequests ??= Interlocked.Exchange(ref _batchedRetryRequests, null) ?? new();
            batchedRetryRequests.Add(batchRetryHandler, resourceId, state.Generation);
            batchedRetryRequests.States.Add(resourceId, state);
            return;
        }

        using (new DispatchScope(this, retryHandler, null, state))
        {
            try
            {
                retryHandler.HandleMessage(TMessage.New(resourceId));
            }
            catch (Exception ex)
            {
                if (_retryRequests.TryGetValue(resourceId, out RetryRequestEntry entry) && entry.UsesOverflowBudget)
                    TryDeferRequest(resourceId, retryHandler);
                _logger.TraceError($"Failed to send retry request to {retryHandler} for {resourceId}", ex);
            }
        }
    }

    private bool TryReserveTrackedSlot() => TryReserveSlot(ref _trackedRequestsCounter, _expiringQueueLimit);

    private bool TryReserveExpiringQueueSlot() => TryReserveSlot(ref _expiringQueueCounter, _expiringQueuePhysicalLimit);

    private static bool TryReserveSlot(ref int counter, int limit)
    {
        int count = Volatile.Read(ref counter);
        while (count < limit)
        {
            int observed = Interlocked.CompareExchange(ref counter, count + 1, count);
            if (observed == count)
            {
                return true;
            }

            count = observed;
        }

        return false;
    }

    private bool TryReserveHandlerSlot(IMessageHandler<TMessage> handler) =>
        _maxPendingResourcesPerHandler > 0
        && ReserveHandlerSlot(handler, overflow: false);

    private void ReleaseHandlerSlot(IMessageHandler<TMessage> handler) => ReleaseHandlerSlot(handler, overflow: false);

    private bool TryDeferOverflowRequest(in TResourceId resourceId, IMessageHandler<TMessage> handler)
    {
        if (_token.IsCancellationRequested || _overflowRequestStripes is null) return false;
        RotateOverflowGenerations(_timeProvider.GetTimestamp());
        lock (GetAdmissionLock(resourceId))
        {
            _overflowGenerationLock.EnterReadLock();
            try
            {
                long epoch = Volatile.Read(ref _overflowEpoch);
                OverflowRequestStripe stripe = GetOverflowRequestStripe(resourceId);
                PrepareOverflowStripe(stripe, epoch);
                if (!IsOverflowRequestPendingCore(stripe, resourceId, epoch)) return false;
                if (!ReserveHandlerSlot(handler, overflow: true)) return false;
                if (!TryReserveExpiringQueueSlot())
                {
                    ReleaseHandlerSlot(handler, overflow: true);
                    return false;
                }
                HandlerBag<TMessage> bag = _handlerBagsPool.Get();
                RetryRequestEntry entry = new(bag, bag.Activate(), handler,
                    Interlocked.Increment(ref _requestGeneration), UsesOverflowBudget: true, RequestStartedAt: _timeProvider.GetTimestamp());
                Interlocked.Increment(ref _deferredOverflowRequestsInUse);
                if (!_retryRequests.TryAdd(resourceId, entry))
                {
                    Interlocked.Decrement(ref _deferredOverflowRequestsInUse);
                    Interlocked.Decrement(ref _expiringQueueCounter);
                    ReleaseHandlerSlot(handler, overflow: true);
                    _handlerBagsPool.Return(bag);
                    return false;
                }
                RemoveOverflowEntry(stripe, resourceId, epoch);
                Enqueue(resourceId, entry);
                return true;
            }
            finally { _overflowGenerationLock.ExitReadLock(); }
        }
    }

    private void ReleaseRequestBudget(RetryRequestEntry entry)
    {
        if (!entry.UsesOverflowBudget)
        {
            Interlocked.Decrement(ref _trackedRequestsCounter);
            return;
        }
        _overflowGenerationLock.EnterReadLock();
        try
        {
            Interlocked.Decrement(ref _deferredOverflowRequestsInUse);
            Interlocked.Decrement(ref _overflowRequestsInUse);
        }
        finally { _overflowGenerationLock.ExitReadLock(); }
    }

    private bool TryReserveOverflowRequest(in TResourceId resourceId)
    {
        if (_overflowRequestStripes is null)
        {
            return false;
        }

        RotateOverflowGenerations(_timeProvider.GetTimestamp());
        lock (GetAdmissionLock(resourceId))
        {
            _overflowGenerationLock.EnterReadLock();
            try
            {
                long epoch = Volatile.Read(ref _overflowEpoch);
                OverflowRequestStripe stripe = GetOverflowRequestStripe(resourceId);
                PrepareOverflowStripe(stripe, epoch);
                if (_retryRequests.ContainsKey(resourceId)
                    || IsOverflowRequestPendingCore(stripe, resourceId, epoch)
                    || !TryReserveSlot(ref _overflowRequestsInUse, _overflowRequestLimit))
                {
                    return false;
                }

                int generation = (int)(epoch & 1);
                stripe.Generations[generation].Add(resourceId);
                stripe.ReusedWarmSpare[generation] |= stripe.WarmSpare[generation];
                stripe.WarmSpare[generation] = false;
                Interlocked.Increment(ref _overflowRequestGenerationCounts![generation]);
                return true;
            }
            finally
            {
                _overflowGenerationLock.ExitReadLock();
            }
        }
    }

    private bool TryPublishTrackedRequest(in TResourceId resourceId, RetryRequestEntry entry)
    {
        if (_overflowRequestStripes is null)
        {
            return _retryRequests.TryAdd(resourceId, entry);
        }

        RotateOverflowGenerations(_timeProvider.GetTimestamp());
        lock (GetAdmissionLock(resourceId))
        {
            long epoch = Volatile.Read(ref _overflowEpoch);
            OverflowRequestStripe stripe = GetOverflowRequestStripe(resourceId);
            PrepareOverflowStripe(stripe, epoch);
            return !IsOverflowRequestPendingCore(stripe, resourceId, epoch) && _retryRequests.TryAdd(resourceId, entry);
        }
    }

    private void ReleaseOverflowRequest(in TResourceId resourceId)
    {
        if (_overflowRequestStripes is null)
        {
            return;
        }

        RotateOverflowGenerations(_timeProvider.GetTimestamp());
        lock (GetAdmissionLock(resourceId))
        {
            _overflowGenerationLock.EnterReadLock();
            try
            {
                long epoch = Volatile.Read(ref _overflowEpoch);
                OverflowRequestStripe stripe = GetOverflowRequestStripe(resourceId);
                PrepareOverflowStripe(stripe, epoch);
                if (RemoveOverflowEntry(stripe, resourceId, epoch)) Interlocked.Decrement(ref _overflowRequestsInUse);
            }
            finally
            {
                _overflowGenerationLock.ExitReadLock();
            }
        }
    }

    private bool TryPromoteOverflowRequest(in TResourceId resourceId, RetryRequestEntry entry)
    {
        if (_overflowRequestStripes is null)
        {
            return false;
        }

        RotateOverflowGenerations(_timeProvider.GetTimestamp());
        lock (GetAdmissionLock(resourceId))
        {
            _overflowGenerationLock.EnterReadLock();
            try
            {
                long epoch = Volatile.Read(ref _overflowEpoch);
                OverflowRequestStripe stripe = GetOverflowRequestStripe(resourceId);
                PrepareOverflowStripe(stripe, epoch);
                if (!RemoveOverflowEntry(stripe, resourceId, epoch)) return false;
                // The promoted entry is charged to the tracked budget, so the overflow slot is handed back.
                Interlocked.Decrement(ref _overflowRequestsInUse);
                return _retryRequests.TryAdd(resourceId, entry);
            }
            finally
            {
                _overflowGenerationLock.ExitReadLock();
            }
        }
    }

    private bool RemoveOverflowEntry(OverflowRequestStripe stripe, in TResourceId resourceId, long epoch)
    {
        for (long candidateEpoch = epoch; candidateEpoch >= epoch - 1; candidateEpoch--)
        {
            int generation = (int)(candidateEpoch & 1);
            if (stripe.Generations[generation].Remove(resourceId))
            {
                Interlocked.Decrement(ref _overflowRequestGenerationCounts![generation]);
                return true;
            }
        }
        return false;
    }

    private bool IsOverflowRequestPending(in TResourceId resourceId)
    {
        if (_overflowRequestStripes is null)
        {
            return false;
        }

        RotateOverflowGenerations(_timeProvider.GetTimestamp());
        lock (GetAdmissionLock(resourceId))
        {
            long epoch = Volatile.Read(ref _overflowEpoch);
            OverflowRequestStripe stripe = GetOverflowRequestStripe(resourceId);
            PrepareOverflowStripe(stripe, epoch);
            return IsOverflowRequestPendingCore(stripe, resourceId, epoch);
        }
    }

    private static bool IsOverflowRequestPendingCore(OverflowRequestStripe stripe, in TResourceId resourceId, long epoch) =>
        stripe.Generations[(int)(epoch & 1)].Contains(resourceId)
        || stripe.Generations[(int)((epoch - 1) & 1)].Contains(resourceId);

    private void RotateOverflowGenerations(long now)
    {
        if (now - Volatile.Read(ref _overflowGenerationStartedAt) < _overflowGenerationPeriodTimestampTicks)
        {
            return;
        }

        _overflowGenerationLock.EnterWriteLock();
        try
        {
            RotateOverflowGenerationsCore(now);
        }
        finally
        {
            _overflowGenerationLock.ExitWriteLock();
        }
    }

    private void RotateOverflowGenerationsCore(long now)
    {
        long elapsed = now - _overflowGenerationStartedAt;
        if (elapsed < _overflowGenerationPeriodTimestampTicks)
        {
            return;
        }

        long completedPeriods = elapsed / _overflowGenerationPeriodTimestampTicks;
        Volatile.Write(
            ref _overflowGenerationStartedAt,
            _overflowGenerationStartedAt + completedPeriods * _overflowGenerationPeriodTimestampTicks);
        if (completedPeriods >= 2)
        {
            _overflowRequestGenerationCounts![0] = 0;
            _overflowRequestGenerationCounts[1] = 0;
            _overflowRequestsInUse = Volatile.Read(ref _deferredOverflowRequestsInUse);
            Volatile.Write(ref _overflowEpoch, _overflowEpoch + completedPeriods);
            return;
        }

        long nextEpoch = _overflowEpoch + 1;
        int nextGeneration = (int)(nextEpoch & 1);
        _overflowRequestsInUse -= _overflowRequestGenerationCounts![nextGeneration];
        _overflowRequestGenerationCounts[nextGeneration] = 0;
        Volatile.Write(ref _overflowEpoch, nextEpoch);
    }

    private static void PrepareOverflowStripe(OverflowRequestStripe stripe, long epoch)
    {
        PrepareOverflowGeneration(stripe, epoch);
        PrepareOverflowGeneration(stripe, epoch - 1);
    }

    private static void PrepareOverflowGeneration(OverflowRequestStripe stripe, long epoch)
    {
        int generation = (int)(epoch & 1);
        if (stripe.Epochs[generation] != epoch)
        {
            int capacity = stripe.Generations[generation].EnsureCapacity(0);
            bool retainReusedCapacity = stripe.ReusedWarmSpare[generation]
                && epoch - stripe.Epochs[generation] == 2
                && capacity <= stripe.ReusedGenerationCapacityLimit;
            if (stripe.WarmSpare[generation])
            {
                stripe.Generations[generation] = [];
                stripe.WarmSpare[generation] = false;
            }
            else if (capacity > stripe.RetainedGenerationCapacityLimit && !retainReusedCapacity)
            {
                // Resume at an existing growth step, without retaining a flood-sized set.
                capacity = stripe.RetainedGenerationCapacityLimit >= 3
                    ? Math.Min(OverflowRequestStripe.MaxWarmSpareCapacity, stripe.RetainedGenerationCapacityLimit / 2)
                    : 0;
                stripe.Generations[generation] = [with(capacity)];
                stripe.WarmSpare[generation] = capacity > 0;
            }
            else
            {
                stripe.Generations[generation].Clear();
                // Repeated demand keeps bounded capacity for one more use; an unused spare is released next rotation.
                stripe.WarmSpare[generation] = capacity > stripe.RetainedGenerationCapacityLimit;
            }

            stripe.ReusedWarmSpare[generation] = false;
            stripe.Epochs[generation] = epoch;
        }
    }

    private void MaintainOverflowStorage()
    {
        if (_overflowRequestStripes is null)
        {
            return;
        }

        RotateOverflowGenerations(_timeProvider.GetTimestamp());
        for (int i = 0; i < _overflowRequestStripes.Length; i++)
        {
            lock (_admissionLocks![i])
            {
                _overflowGenerationLock.EnterReadLock();
                try
                {
                    PrepareOverflowStripe(_overflowRequestStripes[i], Volatile.Read(ref _overflowEpoch));
                }
                finally
                {
                    _overflowGenerationLock.ExitReadLock();
                }
            }
        }
    }

    private OverflowRequestStripe GetOverflowRequestStripe(in TResourceId resourceId)
    {
        int index = (int)resourceId.GetHashCode64() & (AdmissionLockCount - 1);
        return _overflowRequestStripes![index];
    }

    private Lock GetAdmissionLock(in TResourceId resourceId)
    {
        int index = (int)resourceId.GetHashCode64() & (AdmissionLockCount - 1);
        return _admissionLocks![index];
    }

    private void ClearOverflowRequests()
    {
        if (_overflowRequestStripes is null)
        {
            return;
        }

        _overflowGenerationLock.EnterWriteLock();
        try
        {
            _overflowRequestGenerationCounts![0] = 0;
            _overflowRequestGenerationCounts[1] = 0;
            _overflowRequestsInUse = Volatile.Read(ref _deferredOverflowRequestsInUse);
            Volatile.Write(ref _overflowGenerationStartedAt, _timeProvider.GetTimestamp());
            Volatile.Write(ref _overflowEpoch, _overflowEpoch + 2);
        }
        finally
        {
            _overflowGenerationLock.ExitWriteLock();
        }
    }

    private void ReleaseOverflowStorage()
    {
        if (_overflowRequestStripes is null)
        {
            return;
        }

        for (int i = 0; i < _overflowRequestStripes.Length; i++)
        {
            lock (_admissionLocks![i])
            {
                _overflowRequestStripes[i].Generations[0] = [];
                _overflowRequestStripes[i].Generations[1] = [];
            }
        }
    }

    private static OverflowRequestStripe[] CreateOverflowRequestStripes(int overflowRequestLimit)
    {
        int initialGenerationCapacity = Math.Max(1, (overflowRequestLimit + AdmissionLockCount - 1) / AdmissionLockCount);
        OverflowRequestStripe[] stripes = new OverflowRequestStripe[AdmissionLockCount];
        for (int i = 0; i < stripes.Length; i++)
        {
            stripes[i] = new OverflowRequestStripe(initialGenerationCapacity);
        }

        return stripes;
    }

    private static Lock[] CreateAdmissionLocks()
    {
        Lock[] locks = new Lock[AdmissionLockCount];
        for (int i = 0; i < locks.Length; i++)
        {
            locks[i] = new Lock();
        }

        return locks;
    }

    private bool TryEnterOperation()
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return false;
        }

        Interlocked.Increment(ref _activeOperations);
        if (Volatile.Read(ref _disposeState) == 0)
        {
            return true;
        }

        Interlocked.Decrement(ref _activeOperations);
        return false;
    }

    private void ExitOperation() => Interlocked.Decrement(ref _activeOperations);

    private bool TryRemove(TResourceId resourceId, RetryRequestEntry entry)
    {
        if (_retryRequests.TryRemove(new KeyValuePair<TResourceId, RetryRequestEntry>(resourceId, entry)))
        {
            ReleaseRequestBudget(entry);
            Return(entry);
            return true;
        }

        return false;
    }

    private void Return(RetryRequestEntry entry)
    {
        RetireState(entry.State, entryRemoved: true);
        if (entry.SourceHandler is not null)
        {
            if (entry.UsesOverflowBudget) ReleaseHandlerSlot(entry.SourceHandler, overflow: true);
            else ReleaseHandlerSlot(entry.SourceHandler);
        }
        if (entry.LocallyDeferredHandler is not null
            && !ReferenceEquals(entry.SourceHandler, entry.LocallyDeferredHandler)) ReleaseHandlerSlot(entry.LocallyDeferredHandler);
        HandlerSlotReleaser releaser = new(this);
        if (entry.Handlers.Deactivate(entry.Generation, ref releaser))
        {
            _handlerBagsPool.Return(entry.Handlers);
        }
    }

    private struct HandlerSlotReleaser(RetryCache<TMessage, TResourceId> cache) : IHandlerBagProcessor<TMessage>
    {
        public void Process(IMessageHandler<TMessage> handler) => cache.ReleaseHandlerSlot(handler);
    }

    private void ReturnBatchedRetryRequests(RetryBatches? batchedRetryRequests)
    {
        if (batchedRetryRequests is not null && batchedRetryRequests.Reset())
        {
            Interlocked.CompareExchange(ref _batchedRetryRequests, batchedRetryRequests, null);
        }
    }

}

public enum AnnounceResult
{
    RequestRequired,
    Delayed
}

/// <summary>
/// Poolable handler collection with generation-guarded lifecycle.
/// <para>
/// Bags start inactive in the pool. <see cref="Activate"/> begins a new generation,
/// and every operation must present that generation. This prevents a stale reference
/// from a previous dictionary entry from mutating a pooled bag after reuse.
/// </para>
/// <para>
/// Each distinct handler can be selected once, and the total number accepted during a
/// lifecycle is bounded. Late announcements can therefore improve recovery without
/// extending a retry cycle indefinitely.
/// </para>
/// </summary>
/// <param name="initialCapacity">Handler slots allocated up front; a bag grows on demand either way.</param>
internal sealed class HandlerBag<TMessage>(int initialCapacity)
{
    /// <summary>The capacity of the first growth, used to presize pooled bags.</summary>
    internal const int MinHandlerCapacity = 4;

    private IMessageHandler<TMessage>[] _handlers = initialCapacity == 0 ? [] : new IMessageHandler<TMessage>[initialCapacity];
    private int _handlerCount;
    private readonly Lock _lock = new();
    private bool _active;
    private int _pendingCount;
    private int _selectionCount;
    private int _deferredCount;
    private long _generation;
    private bool _replacedPendingHandler;

    public HandlerBag() : this(0) { }

    /// <summary>
    /// Activates the bag for a new lifecycle and returns its generation.
    /// </summary>
    public long Activate()
    {
        lock (_lock)
        {
            _active = true;
            _pendingCount = 0;
            _selectionCount = 0;
            _deferredCount = 0;
            _replacedPendingHandler = false;
            return ++_generation;
        }
    }

    /// <summary>
    /// Deactivates the matching lifecycle before returning the bag to the pool.
    /// </summary>
    public bool Deactivate<TProcessor>(long generation, ref TProcessor processor)
        where TProcessor : struct, IHandlerBagProcessor<TMessage>
    {
        lock (_lock)
        {
            if (generation != _generation)
            {
                return false;
            }

            _active = false;
            for (int i = 0; i < _pendingCount; i++)
            {
                processor.Process(_handlers[i]);
            }

            Array.Clear(_handlers, 0, _handlerCount);
            _handlerCount = 0;
            _pendingCount = 0;
            return true;
        }
    }

    /// <summary>
    /// Adds a distinct handler. A full bag replaces a handler whose peer disconnected, or else its last pending
    /// handler once per lifecycle.
    /// </summary>
    /// <remarks><paramref name="displacedHandler"/> is set only for a replaced pending handler, which still holds a slot.</remarks>
    public HandlerBagAddResult Add(IMessageHandler<TMessage> handler, int maxCount, long generation, out IMessageHandler<TMessage>? displacedHandler)
    {
        lock (_lock)
        {
            displacedHandler = null;
            if (!_active || generation != _generation)
                return HandlerBagAddResult.Inactive;

            if (Contains(handler)) return HandlerBagAddResult.Duplicate;

            if (_handlerCount >= maxCount)
            {
                int disconnected = IndexOfDisconnected();
                if (disconnected >= 0)
                {
                    if (disconnected < _pendingCount)
                    {
                        displacedHandler = _handlers[disconnected];
                        _handlers[disconnected] = handler;
                    }
                    else
                    {
                        _handlers[disconnected] = _handlers[_pendingCount];
                        _handlers[_pendingCount] = handler;
                        _pendingCount++;
                    }
                    return HandlerBagAddResult.Added;
                }

                if (_pendingCount == 0 || _replacedPendingHandler) return HandlerBagAddResult.Full;
                int index = _pendingCount - 1;
                displacedHandler = _handlers[index];
                _handlers[index] = handler;
                _replacedPendingHandler = true;
                return HandlerBagAddResult.Added;
            }

            if (_handlerCount == _handlers.Length)
            {
                Array.Resize(ref _handlers, Math.Min(maxCount, Math.Max(MinHandlerCapacity, _handlerCount * 2)));
            }

            _handlers[_handlerCount] = _handlers[_pendingCount];
            _handlers[_pendingCount] = handler;
            _handlerCount++;

            _pendingCount++;
            return HandlerBagAddResult.Added;
        }
    }

    /// <summary>Whether the matching lifecycle has no slot for a new or replacement candidate.</summary>
    public bool IsFull(int maxCount, long generation, IMessageHandler<TMessage>? candidate = null)
    {
        lock (_lock)
        {
            return _active && generation == _generation &&
                ((candidate is not null && Contains(candidate)) ||
                 (_handlerCount >= maxCount && (_pendingCount == 0 || _replacedPendingHandler) && IndexOfDisconnected() < 0));
        }
    }

    private bool Contains(IMessageHandler<TMessage> handler)
    {
        for (int i = 0; i < _handlerCount; i++)
        {
            if (ReferenceEquals(_handlers[i], handler)) return true;
        }

        return false;
    }

    private int IndexOfDisconnected()
    {
        for (int i = 0; i < _handlerCount; i++)
        {
            if (_handlers[i] is ITxPoolPeer { IsDisconnected: true }) return i;
        }
        return -1;
    }

    /// <summary>
    /// Records one deferral while the matching lifecycle has sent more requests than it has deferred.
    /// </summary>
    /// <remarks>The first announcer's request is never in the bag, so the requests sent are the handlers
    /// taken plus one.</remarks>
    public bool TryDefer(long generation)
    {
        lock (_lock)
        {
            if (!_active || generation != _generation || _deferredCount > _selectionCount)
            {
                return false;
            }

            _deferredCount++;
            return true;
        }
    }

    /// <summary>
    /// Removes the specified pending handler from the matching lifecycle.
    /// </summary>
    internal bool TryTakeSpecific(long generation, IMessageHandler<TMessage> handler)
    {
        lock (_lock)
        {
            if (!_active || generation != _generation) return false;
            for (int i = 0; i < _pendingCount; i++)
            {
                if (!ReferenceEquals(_handlers[i], handler)) continue;
                _pendingCount--;
                _selectionCount++;
                (_handlers[i], _handlers[_pendingCount]) = (_handlers[_pendingCount], _handlers[i]);
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Called by the pool on Return. Clears any late additions.
    /// Does NOT reactivate — only Activate() does.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _active = false;
            _pendingCount = 0;
            Array.Clear(_handlers, 0, _handlerCount);
            _handlerCount = 0;
        }
    }
}

internal enum HandlerBagAddResult
{
    Added,
    Duplicate,
    Full,
    Inactive
}

internal interface IHandlerBagProcessor<TMessage>
{
    void Process(IMessageHandler<TMessage> handler);
}

file sealed class HandlerBagPolicy<TMessage> : IPooledObjectPolicy<HandlerBag<TMessage>>
{
    // The pool hands out bags in return order, so a bag created without slots would allocate them for whichever
    // lifecycle first gains a fallback handler, however long the pool has been warm. Pooled bags keep their slots.
    public HandlerBag<TMessage> Create() => new(HandlerBag<TMessage>.MinHandlerCapacity);

    public bool Return(HandlerBag<TMessage> obj)
    {
        obj.Reset();
        return true;
    }
}
