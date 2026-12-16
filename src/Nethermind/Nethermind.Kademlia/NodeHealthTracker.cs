// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nethermind.Kademlia;

/// <summary>
/// Tracks node liveness signals and evicts peers that repeatedly fail Kademlia requests.
/// </summary>
public class NodeHealthTracker<TKey, TNode, TKadKey>(
    KademliaConfig<TNode> config,
    IRoutingTable<TNode, TKadKey> routingTable,
    INodeHashProvider<TNode, TKadKey> nodeHashProvider,
    IKademliaMessageSender<TKey, TNode> kademliaMessageSender,
    ILoggerFactory loggerFactory
) : INodeHealthTracker<TNode>, IDisposable, IAsyncDisposable
    where TNode : notnull
    where TKadKey : notnull
{
    public NodeHealthTracker(
        KademliaConfig<TNode> config,
        IRoutingTable<TNode, TKadKey> routingTable,
        INodeHashProvider<TNode, TKadKey> nodeHashProvider,
        IKademliaMessageSender<TKey, TNode> kademliaMessageSender)
        : this(config, routingTable, nodeHashProvider, kademliaMessageSender, NullLoggerFactory.Instance)
    {
    }

    private readonly ILogger _logger = loggerFactory.CreateLogger<NodeHealthTracker<TKey, TNode, TKadKey>>();

    private readonly ConcurrentDictionary<TKadKey, long> _isRefreshing = new();
    private readonly ConcurrentDictionary<TKadKey, RefreshRegistration> _refreshTasks = new();
    private readonly PeerFailureCache _peerFailures = new(1024);
    private readonly TKadKey _currentNodeIdAsHash = nodeHashProvider.GetHash(config.CurrentNodeId);
    private readonly TimeSpan _refreshPingTimeout = config.RefreshPingTimeout;
    private readonly TimeSpan _refreshPingDelay = config.RefreshPingDelay;
    private readonly CancellationTokenSource _refreshCancellation = new();

    // Serializes the table add with its liveness recording, and both with the refresh task's remove decision,
    // so a timed-out refresh cannot evict an entry that a concurrent message just revalidated. The remove decision
    // also checks registration ownership, so a superseded refresh cannot consume a newer registration's marker.
    // Tree mutations remain under the routing-table lock; this gate only orders the tracker-side steps around them.
    private readonly Lock _stateGate = new();

    private int _disposed;
    private long _refreshRegistration;

    private bool SameAsSelf(TNode node) => EqualityComparer<TKadKey>.Default.Equals(nodeHashProvider.GetHash(node), _currentNodeIdAsHash);

    private void TryRefresh(TNode toRefresh)
    {
        TKadKey nodeHash = nodeHashProvider.GetHash(toRefresh);
        long token = Interlocked.Increment(ref _refreshRegistration);
        if (_isRefreshing.TryAdd(nodeHash, token))
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _isRefreshing.TryRemove(nodeHash, out _);
                return;
            }

            _refreshTasks[nodeHash] = new RefreshRegistration(token, RefreshAsync(toRefresh, nodeHash, token, _refreshCancellation.Token));
        }
    }

    private async Task RefreshAsync(TNode toRefresh, TKadKey nodeHash, long token, CancellationToken cancellation)
    {
        try
        {
            // First, we delay in case any new message come and clear the refresh task, so we don't need to send any ping.
            await Task.Delay(_refreshPingDelay, cancellation);
            if (!_isRefreshing.TryGetValue(nodeHash, out long current) || current != token)
            {
                return;
            }

            try
            {
                if (await kademliaMessageSender.PingForRefresh(toRefresh, cancellation))
                {
                    OnRefreshPingSucceeded(toRefresh, token);
                }
                else
                {
                    OnRefreshPingFailed(toRefresh, token);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                _isRefreshing.TryRemove(new(nodeHash, token));
                return;
            }
            catch (Exception e)
            {
                OnRefreshPingFailed(toRefresh, token);
                if (_logger.IsEnabled(LogLevel.Trace)) _logger.LogTrace($"Error while refreshing node {toRefresh}: {e}");
            }

            lock (_stateGate)
            {
                // Conditional on the token: the same hash may have been re-armed by a newer registration,
                // whose marker this task must not consume.
                if (_isRefreshing.TryRemove(new(nodeHash, token)))
                {
                    routingTable.Remove(nodeHash);
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _isRefreshing.TryRemove(new(nodeHash, token));
        }
        finally
        {
            // Untrack only our own registration; a newer one may have replaced the entry in the meantime.
            if (_refreshTasks.TryGetValue(nodeHash, out RefreshRegistration? registration) && registration.Token == token)
            {
                _refreshTasks.TryRemove(new(nodeHash, registration));
            }
        }
    }

    /// <summary>
    /// Call when an incoming message from a node is received. This is used by other algorithm for health checks.
    /// </summary>
    /// <param name="node"></param>
    /// <returns>The routing-table verdict for <paramref name="node"/>.</returns>
    public BucketAddResult OnIncomingMessageFrom(TNode node)
    {
        lock (_stateGate)
        {
            return OnIncomingMessageFromUnderGate(node);
        }
    }

    /// <summary>
    /// Records liveness for <paramref name="node"/>; evicts nothing itself. Must be called under
    /// <see cref="_stateGate"/> so the table add with its liveness recording stays atomic with the
    /// refresh task's remove decision.
    /// </summary>
    /// <param name="node">The node a message was received from.</param>
    /// <returns>The routing-table verdict for <paramref name="node"/>.</returns>
    private BucketAddResult OnIncomingMessageFromUnderGate(TNode node)
    {
        TKadKey nodeHash = nodeHashProvider.GetHash(node);
        BucketAddResult addResult = routingTable.TryAddOrRefresh(nodeHash, node, out TNode? toRefresh);
        if (addResult == BucketAddResult.Full && toRefresh is not null)
        {
            if (SameAsSelf(toRefresh))
            {
                // Move the current node entry to the front of its bucket.
                routingTable.TryAddOrRefresh(_currentNodeIdAsHash, toRefresh, out TNode? _);
            }
            else
            {
                TryRefresh(toRefresh);
            }
        }

        if (addResult != BucketAddResult.Rejected)
        {
            // A rejected endpoint leaves the retained entry untouched, so it proves nothing about
            // that entry's liveness. Keep any pending refresh and the failure count so the retained
            // endpoint can still be evicted.
            _isRefreshing.TryRemove(nodeHash, out _);
            _peerFailures.Delete(nodeHash);
        }

        return addResult;
    }

    /// <summary>
    /// Call when a request to a node failed. This is used by other algorithm for health checks.
    /// </summary>
    /// <remarks>
    /// The endpoint check reads through <see cref="IRoutingTable{TNode, TKadKey}.TryGet"/>, which returns
    /// the active entry first and falls back to a parked replacement copy. A hash present only in the
    /// replacement cache is therefore compared against that parked copy: a failure charged there survives
    /// a later promotion, since promotion does not notify the tracker, until accepted liveness clears it
    /// or the threshold evicts the promoted entry. Narrow and accepted: a parked-only hash has no active
    /// entry to protect, and the count is bounded by the failure cache.
    /// </remarks>
    /// <param name="node"></param>
    public void OnRequestFailed(TNode node)
    {
        TKadKey hash = nodeHashProvider.GetHash(node);
        lock (_stateGate)
        {
            if (routingTable.TryGet(hash, out TNode? retained) && !config.IsSameEndpoint(retained, node))
            {
                return;
            }

            RecordFailureUnderGate(hash);
        }
    }

    /// <summary>
    /// Records a successful refresh ping only when this task still owns the refresh marker: the pong's
    /// liveness was already recorded when the pong arrived, so a superseded success must not replay it
    /// and disarm a newer registration's marker.
    /// </summary>
    /// <param name="node">The node the ping was sent to.</param>
    /// <param name="token">The registration token this refresh task owns.</param>
    private void OnRefreshPingSucceeded(TNode node, long token)
    {
        TKadKey nodeHash = nodeHashProvider.GetHash(node);
        lock (_stateGate)
        {
            if (_isRefreshing.TryGetValue(nodeHash, out long current) && current == token)
            {
                OnIncomingMessageFromUnderGate(node);
            }
        }
    }

    /// <summary>
    /// Charges a failed refresh ping only when this task still owns the refresh marker: a faulting ping
    /// that has been superseded proves nothing about the current registration's node, so it must neither
    /// charge a failure nor disturb the newer registration's marker.
    /// </summary>
    /// <param name="node">The node the ping was sent to.</param>
    /// <param name="token">The registration token this refresh task owns.</param>
    private void OnRefreshPingFailed(TNode node, long token)
    {
        TKadKey nodeHash = nodeHashProvider.GetHash(node);
        lock (_stateGate)
        {
            if (_isRefreshing.TryGetValue(nodeHash, out long current) && current == token)
            {
                RecordFailureUnderGate(nodeHash);
            }
        }
    }

    /// <summary>
    /// Records one request failure for <paramref name="hash"/>; evicts the entry when the failure threshold
    /// is reached. Must be called under <see cref="_stateGate"/> so the failure attribution is atomic with
    /// the liveness disarm and refresh re-registration that run under the same gate.
    /// </summary>
    /// <param name="hash">The hash of the node the request to failed.</param>
    private void RecordFailureUnderGate(TKadKey hash)
    {
        if (_peerFailures.RecordFailure(hash, config.NodeRequestFailureThreshold))
        {
            // The eviction ends the current entry: disarm any pending refresh so a stale
            // ping timeout cannot later remove a re-admitted entry.
            _isRefreshing.TryRemove(hash, out _);
            routingTable.Remove(hash);
        }
    }

    public void Dispose()
    {
        Task[] refreshTasks = CancelAndGetRefreshTasks();
        if (refreshTasks.Length == 0) return;

        bool completed = false;
        try
        {
            completed = Task.WaitAll(refreshTasks, _refreshPingTimeout + TimeSpan.FromMilliseconds(500));
        }
        catch (AggregateException e)
        {
            completed = true;
            if (!HasOnlyCancellationExceptions(e))
            {
                if (_logger.IsEnabled(LogLevel.Debug)) _logger.LogDebug($"Error while disposing node health tracker: {e}");
            }
        }

        if (completed)
        {
            _refreshCancellation.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] refreshTasks = CancelAndGetRefreshTasks();
        if (refreshTasks.Length == 0) return;

        bool completed = false;
        try
        {
            await Task.WhenAll(refreshTasks).WaitAsync(_refreshPingTimeout + TimeSpan.FromMilliseconds(500));
            completed = true;
        }
        catch (TimeoutException)
        {
            if (_logger.IsEnabled(LogLevel.Debug)) _logger.LogDebug($"Node health tracker refreshes did not stop within {_refreshPingTimeout + TimeSpan.FromMilliseconds(500)} of disposal");
        }
        catch (OperationCanceledException)
        {
            completed = true;
        }
        catch (Exception e)
        {
            completed = true;
            if (_logger.IsEnabled(LogLevel.Debug)) _logger.LogDebug($"Error while disposing node health tracker: {e}");
        }

        if (completed)
        {
            _refreshCancellation.Dispose();
        }
    }

    private Task[] CancelAndGetRefreshTasks()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return [];
        }

        _refreshCancellation.Cancel();
        Task[] refreshTasks = new Task[_refreshTasks.Count];
        int refreshTaskCount = 0;
        foreach ((_, RefreshRegistration registration) in _refreshTasks)
        {
            if (refreshTaskCount == refreshTasks.Length)
            {
                Array.Resize(ref refreshTasks, refreshTaskCount + 1);
            }

            refreshTasks[refreshTaskCount++] = registration.Task;
        }

        if (refreshTaskCount == 0)
        {
            _refreshCancellation.Dispose();
            return [];
        }

        if (refreshTaskCount != refreshTasks.Length)
        {
            Array.Resize(ref refreshTasks, refreshTaskCount);
        }

        return refreshTasks;
    }

    private static bool HasOnlyCancellationExceptions(AggregateException e)
    {
        foreach (Exception exception in e.InnerExceptions)
        {
            if (exception is not OperationCanceledException)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A refresh registration minted by <see cref="TryRefresh"/>; ties the tracked task to the in-flight marker entry,
    /// so a task's completion cleanup only removes the entries that the task itself owns.
    /// </summary>
    private sealed record RefreshRegistration(long Token, Task Task);

    private sealed class PeerFailureCache(int capacity)
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<TKadKey, (int FailureCount, LinkedListNode<TKadKey> OrderNode)> _values = [with(capacity)];
        private readonly LinkedList<TKadKey> _order = [];

        /// <summary>
        /// Records one failed request in a single lock acquisition: a miss starts the failure count at one,
        /// a hit below <paramref name="failureThreshold"/> increments it, and a hit at or above the threshold
        /// removes the entry instead.
        /// </summary>
        /// <returns>Whether the entry was removed for having reached the threshold, so the caller must evict it.</returns>
        public bool RecordFailure(TKadKey hash, int failureThreshold)
        {
            lock (_lock)
            {
                ref (int FailureCount, LinkedListNode<TKadKey> OrderNode) entry =
                    ref CollectionsMarshal.GetValueRefOrAddDefault(_values, hash, out bool exists);
                if (!exists)
                {
                    LinkedListNode<TKadKey> orderNode = _order.AddLast(hash);
                    entry = (1, orderNode);
                    Trim();
                    return false;
                }

                if (entry.FailureCount >= failureThreshold)
                {
                    LinkedListNode<TKadKey> orderNode = entry.OrderNode;
                    _values.Remove(hash);
                    _order.Remove(orderNode);
                    return true;
                }

                LinkedListNode<TKadKey> existingOrderNode = entry.OrderNode;
                _order.Remove(existingOrderNode);
                _order.AddLast(existingOrderNode);
                entry = (entry.FailureCount + 1, existingOrderNode);
                return false;
            }
        }

        public void Delete(TKadKey hash)
        {
            lock (_lock)
            {
                if (_values.Remove(hash, out (int FailureCount, LinkedListNode<TKadKey> OrderNode) entry))
                {
                    _order.Remove(entry.OrderNode);
                }
            }
        }

        private void Trim()
        {
            while (_values.Count > capacity)
            {
                LinkedListNode<TKadKey> oldest = _order.First!;

                _order.RemoveFirst();
                _values.Remove(oldest.Value);
            }
        }
    }
}
