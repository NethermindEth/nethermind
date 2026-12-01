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

    private readonly ConcurrentDictionary<TKadKey, bool> _isRefreshing = new();
    private readonly ConcurrentDictionary<TKadKey, Task> _refreshTasks = new();
    private readonly PeerFailureCache _peerFailures = new(1024);
    private readonly TKadKey _currentNodeIdAsHash = nodeHashProvider.GetHash(config.CurrentNodeId);
    private readonly TimeSpan _refreshPingTimeout = config.RefreshPingTimeout;
    private readonly TimeSpan _refreshPingDelay = config.RefreshPingDelay;
    private readonly CancellationTokenSource _refreshCancellation = new();

    // Serializes the table add with its liveness recording, and both with the refresh task's remove decision,
    // so a timed-out refresh cannot evict an entry that a concurrent message just revalidated. Tree mutations
    // remain under the routing-table lock; this gate only orders the tracker-side steps around them.
    private readonly Lock _stateGate = new();

    private int _disposed;

    private bool SameAsSelf(TNode node) => EqualityComparer<TKadKey>.Default.Equals(nodeHashProvider.GetHash(node), _currentNodeIdAsHash);

    private void TryRefresh(TNode toRefresh)
    {
        TKadKey nodeHash = nodeHashProvider.GetHash(toRefresh);
        if (_isRefreshing.TryAdd(nodeHash, true))
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _isRefreshing.TryRemove(nodeHash, out _);
                return;
            }

            _refreshTasks[nodeHash] = RefreshAsync(toRefresh, nodeHash, _refreshCancellation.Token);
        }
    }

    private async Task RefreshAsync(TNode toRefresh, TKadKey nodeHash, CancellationToken token)
    {
        try
        {
            // First, we delay in case any new message come and clear the refresh task, so we don't need to send any ping.
            await Task.Delay(_refreshPingDelay, token);
            if (!_isRefreshing.ContainsKey(nodeHash))
            {
                return;
            }

            try
            {
                if (await kademliaMessageSender.Ping(toRefresh, token))
                {
                    OnIncomingMessageFrom(toRefresh);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _isRefreshing.TryRemove(nodeHash, out _);
                return;
            }
            catch (Exception e)
            {
                OnRequestFailed(toRefresh);
                if (_logger.IsEnabled(LogLevel.Trace)) _logger.LogTrace($"Error while refreshing node {toRefresh}: {e}");
            }

            lock (_stateGate)
            {
                if (_isRefreshing.TryRemove(nodeHash, out _))
                {
                    routingTable.Remove(nodeHash);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _isRefreshing.TryRemove(nodeHash, out _);
        }
        finally
        {
            _refreshTasks.TryRemove(nodeHash, out _);
        }
    }

    /// <summary>
    /// Call when an incoming message from a node is received. This is used by other algorithm for health checks.
    /// </summary>
    /// <param name="node"></param>
    /// <returns>The routing-table verdict for <paramref name="node"/>.</returns>
    public BucketAddResult OnIncomingMessageFrom(TNode node)
    {
        TKadKey nodeHash = nodeHashProvider.GetHash(node);
        BucketAddResult addResult;
        lock (_stateGate)
        {
            addResult = routingTable.TryAddOrRefresh(nodeHash, node, out TNode? toRefresh);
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
        }

        return addResult;
    }

    /// <summary>
    /// Call when a request to a node failed. This is used by other algorithm for health checks.
    /// </summary>
    /// <param name="node"></param>
    public void OnRequestFailed(TNode node)
    {
        TKadKey hash = nodeHashProvider.GetHash(node);
        lock (_stateGate)
        {
            if (!_peerFailures.TryGet(hash, out int currentFailure))
            {
                _peerFailures.Set(hash, 1);
                return;
            }

            if (currentFailure >= config.NodeRequestFailureThreshold)
            {
                // The eviction ends the entry this refresh was armed against: disarm it so a stale
                // ping timeout cannot later remove a re-admitted entry.
                _isRefreshing.TryRemove(hash, out _);
                routingTable.Remove(hash);
                _peerFailures.Delete(hash);
                return;
            }

            _peerFailures.Set(hash, currentFailure + 1);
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
        foreach ((_, Task refreshTask) in _refreshTasks)
        {
            if (refreshTaskCount == refreshTasks.Length)
            {
                Array.Resize(ref refreshTasks, refreshTaskCount + 1);
            }

            refreshTasks[refreshTaskCount++] = refreshTask;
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

    private sealed class PeerFailureCache(int capacity)
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<TKadKey, (int FailureCount, LinkedListNode<TKadKey> OrderNode)> _values = [with(capacity)];
        private readonly LinkedList<TKadKey> _order = [];

        public bool TryGet(TKadKey hash, out int failureCount)
        {
            lock (_lock)
            {
                if (!_values.TryGetValue(hash, out (int FailureCount, LinkedListNode<TKadKey> OrderNode) entry))
                {
                    failureCount = 0;
                    return false;
                }

                _order.Remove(entry.OrderNode);
                _order.AddLast(entry.OrderNode);
                failureCount = entry.FailureCount;
                return true;
            }
        }

        public void Set(TKadKey hash, int failureCount)
        {
            lock (_lock)
            {
                ref (int FailureCount, LinkedListNode<TKadKey> OrderNode) entry =
                    ref CollectionsMarshal.GetValueRefOrAddDefault(_values, hash, out bool exists);
                if (exists)
                {
                    LinkedListNode<TKadKey> existingOrderNode = entry.OrderNode;
                    _order.Remove(existingOrderNode);
                    _order.AddLast(existingOrderNode);
                    entry = (failureCount, existingOrderNode);
                    return;
                }

                LinkedListNode<TKadKey> orderNode = _order.AddLast(hash);
                entry = (failureCount, orderNode);
                Trim();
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
