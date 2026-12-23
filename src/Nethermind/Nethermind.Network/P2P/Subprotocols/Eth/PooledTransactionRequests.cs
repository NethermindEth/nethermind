// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Network.P2P.Utils;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;

namespace Nethermind.Network.P2P.Subprotocols.Eth;

/// <summary>Owns bounded request snapshots and reservations until claimed, expired, or disposed.</summary>
internal sealed class PooledTransactionRequests : IDisposable
{
    private readonly Lock _lock = new();
    private readonly ArrayPool<ValueHash256> _pool;
    private readonly int _capacity;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private ITimer? _timer;
    private readonly Dictionary<long, int> _indices = [];
    private Entry[] _entries = [];
    private int _allocated;
    private int _free = -1;
    private int _first = -1;
    private int _last = -1;
    private bool _disposed;

    internal PooledTransactionRequests(int capacity, ArrayPool<ValueHash256>? pool = null, TimeProvider? timeProvider = null, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _pool = pool ?? ArrayPool<ValueHash256>.Shared;
        _capacity = capacity;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? LimboLogs.Instance.GetClassLogger<PooledTransactionRequests>();
    }

    /// <param name="requestGenerations">The retry-attempt generation of each hash, or empty when the request is untracked.</param>
    /// <param name="reportUndelivered">Whether a response that leaves out requested transactions reports them to the pool.</param>
    internal bool TryAdd(long id, ReadOnlySpan<ValueHash256> hashes, PeerWorkQuota.Reservation? reservation = null,
        RequestLifecycle? lifecycle = null, ReadOnlySpan<RetryRequestToken<ValueHash256>> tokens = default,
        ReadOnlySpan<long> requestGenerations = default, bool reportUndelivered = true)
    {
        if (requestGenerations.Length != 0 && requestGenerations.Length != hashes.Length)
        {
            throw new ArgumentException("Hash and request-generation counts must match.", nameof(requestGenerations));
        }

        List<Request>? expired = null;
        try
        {
            lock (_lock)
            {
                if (_disposed) return false;
                Expire(ref expired);
                if (_indices.ContainsKey(id) || _indices.Count == _capacity) return false;
                if (_entries.Length == 0)
                {
                    _indices.EnsureCapacity(_capacity);
                    _entries = new Entry[_capacity];
                }

                ValueHash256[] array = _pool.Rent(hashes.Length);
                PeerWorkQuota.Reservation? retained = null;
                try
                {
                    hashes.CopyTo(array);
                    retained = reservation?.Retain();
                    _timer ??= _timeProvider.CreateTimer(static state => ((PooledTransactionRequests)state!).OnTimer(),
                        this, Timeouts.Eth, Timeouts.Eth);
                    Request request = new(_pool, array, hashes.Length, retained, lifecycle, tokens, requestGenerations, reportUndelivered);
                    long sentAt = _timeProvider.GetTimestamp();
                    int index;
                    if (_free >= 0)
                    {
                        index = _free;
                        _free = _entries[index].Next;
                    }
                    else index = _allocated++;

                    _entries[index] = new Entry(id, request, _last, sentAt);
                    if (_last >= 0) _entries[_last].Next = index;
                    else _first = index;
                    _last = index;
                    _indices.Add(id, index);
                    return true;
                }
                catch
                {
                    _pool.Return(array);
                    retained?.Dispose();
                    throw;
                }
            }
        }
        finally { CompleteExpired(expired); }
    }

    internal bool TryClaim(long id, [NotNullWhen(true)] out Request? request, DateTimeOffset? receivedAt = null)
    {
        List<Request>? expired = null;
        Request? claimed = null;
        try
        {
            lock (_lock)
            {
                if (_indices.TryGetValue(id, out int index)
                    && _entries[index].Request.Lifecycle is { } candidateLifecycle
                    && candidateLifecycle.IsOnTime(receivedAt))
                {
                    claimed = Remove(index);
                    Expire(ref expired);
                }
                else
                {
                    Expire(ref expired);
                    if (_indices.TryGetValue(id, out index))
                    {
                        if (_entries[index].Request.Lifecycle is null) claimed = Remove(index);
                        else (expired ??= []).Add(Remove(index));
                    }
                }
            }
        }
        catch
        {
            if (claimed is not null) CompleteRequest(claimed, expired: false, dispose: true);
            throw;
        }
        finally { CompleteExpired(expired); }
        if (claimed is not null) CompleteRequest(claimed, expired: false, dispose: false);
        request = claimed;
        return request is not null;
    }

    internal void ConfirmSent(long id)
    {
        RequestLifecycle? lifecycle = null;
        try
        {
            lock (_lock)
            {
                if (_indices.TryGetValue(id, out int index))
                {
                    lifecycle = _entries[index].Request.Lifecycle;
                    lifecycle?.ConfirmSent();
                }
            }
            lifecycle?.NotifySent();
        }
        catch
        {
            Cancel(id);
            throw;
        }
    }

    internal void Cancel(long id)
    {
        Request? canceled = null;
        lock (_lock)
        {
            if (_indices.TryGetValue(id, out int index)) canceled = Remove(index);
        }
        if (canceled is null) return;
        CompleteRequest(canceled, expired: false, dispose: true);
    }

    internal void ExpirePending()
    {
        List<Request>? expired = null;
        try
        {
            lock (_lock)
                if (!_disposed) Expire(ref expired);
        }
        finally { CompleteExpired(expired); }
    }

    private void OnTimer()
    {
        try { ExpirePending(); }
        catch (Exception exception) { _logger.Error("Failed to complete expired pooled transaction requests.", exception); }
    }

    private void Expire(ref List<Request>? expired)
    {
        long now = _timeProvider.GetTimestamp();
        for (int index = _first; index >= 0;)
        {
            Entry entry = _entries[index];
            bool due = entry.Request.Lifecycle is { } lifecycle
                ? lifecycle.CanExpire()
                : _timeProvider.GetElapsedTime(entry.SentAt, now) >= Timeouts.Eth;
            if (due) (expired ??= []).Add(Remove(index));
            index = entry.Next;
        }
    }

    private void CompleteExpired(List<Request>? expired)
        => CompleteRequests(expired, expired: true);

    private void CompleteRequests(List<Request>? requests, bool expired)
    {
        if (requests is null) return;
        foreach (Request request in requests)
            CompleteRequest(request, expired, dispose: true);
    }

    private void CompleteRequest(Request request, bool expired, bool dispose)
    {
        try { request.Lifecycle?.Complete(expired); }
        catch (Exception exception) { _logger.Error("Failed to complete a pooled transaction request.", exception); }
        if (!dispose) return;
        try { request.Dispose(); }
        catch (Exception exception) { _logger.Error("Failed to release a pooled transaction request.", exception); }
    }

    private Request Remove(int index)
    {
        ref Entry entry = ref _entries[index];
        _indices.Remove(entry.Id);
        if (entry.Previous >= 0) _entries[entry.Previous].Next = entry.Next;
        else _first = entry.Next;
        if (entry.Next >= 0) _entries[entry.Next].Previous = entry.Previous;
        else _last = entry.Previous;
        Request request = entry.Request;
        entry = default;
        entry.Next = _free;
        _free = index;
        return request;
    }

    public void Dispose()
    {
        List<Request>? pending = null;
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
            while (_first >= 0) (pending ??= []).Add(Remove(_first));
        }
        CompleteRequests(pending, expired: false);
    }

    internal sealed class RequestLifecycle(PacketReceiptTracker receipts, ITimestamper clock, Action<bool> completed, Action? sent = null, Action<ValueHash256, bool>? omitted = null)
    {
        private readonly PacketReceiptTracker.ExpiryGuard _guard = receipts.CreateExpiryGuard();
        private DateTimeOffset _deadline;
        private bool _sent;
        private int _completed;

        internal void ConfirmSent()
        {
            _deadline = clock.UtcNowOffset + Timeouts.Eth;
            _sent = true;
        }

        internal void NotifySent() => sent?.Invoke();

        internal void RecordOmission(ValueHash256 hash, bool retainCellAnnouncement) => omitted?.Invoke(hash, retainCellAnnouncement);

        internal bool IsOnTime(DateTimeOffset? receivedAt)
            => !_sent || (receivedAt ?? clock.UtcNowOffset) <= _deadline;

        internal bool CanExpire() => receipts.IsClosed || (_sent && clock.UtcNowOffset >= _deadline && _guard.CanExpire());

        internal void Complete(bool expired)
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0) completed(expired && _sent);
        }
    }

    private struct Entry(long id, Request request, int previous, long sentAt)
    {
        internal long Id = id;
        internal long SentAt = sentAt;
        internal Request Request = request;
        internal int Previous = previous;
        internal int Next = -1;
    }

    /// <summary>A claimed snapshot whose reservation remains live through response processing.</summary>
    internal sealed class Request(ArrayPool<ValueHash256> pool, ValueHash256[] hashes, int count,
        PeerWorkQuota.Reservation? reservation, RequestLifecycle? lifecycle, ReadOnlySpan<RetryRequestToken<ValueHash256>> tokens,
        ReadOnlySpan<long> requestGenerations = default, bool shouldReportUndelivered = true) : IDisposable
    {
        private ValueHash256[]? _hashes = hashes;
        private readonly ArrayPoolList<RetryRequestToken<ValueHash256>> _tokens = [with(tokens)];
        private readonly ArrayPoolList<long>? _generations = requestGenerations.IsEmpty ? null : [with(requestGenerations)];
        internal PeerWorkQuota.Reservation? Reservation => reservation;
        internal RequestLifecycle? Lifecycle => lifecycle;
        internal ReadOnlySpan<ValueHash256> Hashes => (_hashes ?? ThrowRequestDisposed()).AsSpan(0, count);
        internal ReadOnlySpan<long> RequestGenerations => _generations is null ? [] : _generations.AsSpan();
        internal bool ShouldReportUndelivered => shouldReportUndelivered;

        /// <param name="transactions">The delivered transactions, already checked to follow the request order.</param>
        internal ResponseContext CreateResponseContext(ReadOnlySpan<MempoolTransaction> transactions, DateTimeOffset? receivedAt = null)
        {
            ResponseContext context = new(transactions.Length) { ReceivedAt = receivedAt };
            int requestedIndex = 0;
            ReadOnlySpan<ValueHash256> requested = Hashes;
            foreach (MempoolTransaction transaction in transactions)
            {
                ValueHash256 fullHash = FrameTxHash.GetFullHash(transaction.Transaction).ValueHash256;
                while (requestedIndex < count && requested[requestedIndex] != fullHash) requestedIndex++;
                RetryRequestToken<ValueHash256> token = requestedIndex < _tokens.Count ? _tokens[requestedIndex] : default;
                context.Tokens.Add(token);
                requestedIndex++;
            }

            if (shouldReportUndelivered && _generations is not null)
                context.CaptureUndelivered(requested, _generations.AsSpan(), transactions);
            return context;
        }

        public void Dispose()
        {
            ValueHash256[]? owned = Interlocked.Exchange(ref _hashes, null);
            if (owned is null) return;
            try { pool.Return(owned); }
            finally
            {
                _tokens.Dispose();
                _generations?.Dispose();
                reservation?.Dispose();
            }
        }
    }

    internal sealed class ResponseContext(int capacity, Action? completed = null) : IDisposable
    {
        internal ArrayPoolList<RetryRequestToken<ValueHash256>> Tokens { get; } = [with(capacity)];
        internal DateTimeOffset? ReceivedAt { get; init; }

        /// <summary>The requested transactions the response left out, for the pool to request from another announcer.</summary>
        internal ArrayPoolList<ValueHash256>? UndeliveredHashes { get; private set; }

        /// <summary>The retry-attempt generation of each of <see cref="UndeliveredHashes"/>.</summary>
        internal ArrayPoolList<long>? UndeliveredGenerations { get; private set; }

        /// <summary>Whether the response was empty, so every requested hash is undelivered.</summary>
        internal bool UndeliveredAllRequested { get; private set; }

        private int _disposed;

        internal RetryRequestToken<ValueHash256> GetToken(int index) => index < Tokens.Count ? Tokens[index] : default;

        /// <summary>Takes the requested transactions that <paramref name="delivered"/> left out.</summary>
        /// <remarks>An empty response confirms every requested hash is unavailable, so all requested hashes are
        /// reportable. Otherwise, a response lists what it delivers in request order, so only omissions before its
        /// last returned transaction are reportable. The unexamined suffix remains on the ordinary announcement path.
        /// A response out of that order reports nothing rather than reporting transactions it did deliver.</remarks>
        internal void CaptureUndelivered(ReadOnlySpan<ValueHash256> requested, ReadOnlySpan<long> generations,
            ReadOnlySpan<MempoolTransaction> delivered)
        {
            if (delivered.Length == 0)
            {
                UndeliveredHashes = [with(requested)];
                UndeliveredGenerations = [with(generations)];
                UndeliveredAllRequested = true;
                return;
            }

            if (delivered.Length >= requested.Length) return;

            int maximumUndelivered = requested.Length - delivered.Length;
            ArrayPoolList<ValueHash256>? hashes = null;
            ArrayPoolList<long>? undeliveredGenerations = null;
            int next = 0;
            for (int i = 0; i < requested.Length; i++)
            {
                if (delivered[next].Hash is not null && FrameTxHash.GetFullHash(delivered[next].Transaction).ValueHash256 == requested[i])
                {
                    if (++next == delivered.Length) break;
                }
                else if ((hashes?.Count ?? 0) < maximumUndelivered && generations[i] != 0)
                {
                    (hashes ??= [with(maximumUndelivered)]).Add(requested[i]);
                    (undeliveredGenerations ??= [with(maximumUndelivered)]).Add(generations[i]);
                }
            }

            if (next != delivered.Length)
            {
                hashes?.Dispose();
                undeliveredGenerations?.Dispose();
                return;
            }

            UndeliveredHashes = hashes;
            UndeliveredGenerations = undeliveredGenerations;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Tokens.Dispose();
            UndeliveredHashes?.Dispose();
            UndeliveredGenerations?.Dispose();
            completed?.Invoke();
        }
    }

    [DoesNotReturn, StackTraceHidden]
    private static ValueHash256[] ThrowRequestDisposed() =>
        throw new ObjectDisposedException(nameof(Request));
}
