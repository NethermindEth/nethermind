// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nethermind.Kademlia;

/// <summary>
/// This find nearest k query does not follow the kademlia paper faithfully. Instead of distinct rounds, it has
/// num worker where alpha is the number of worker. Worker does not wait for other worker. Stop condition
/// happens if no more node to query or no new node can be added to the current result set that can improve it
/// for more than alpha*2 request. It is slightly faster than the legacy query on find value where it can be cancelled
/// earlier as it converge to the content faster, but take more query for findnodes due to a more strict stop
/// condition.
/// </summary>
public class LookupKNearestNeighbour<TKey, TNode, TKadKey>(
    IRoutingTable<TNode, TKadKey> routingTable,
    INodeHashProvider<TNode, TKadKey> nodeHashProvider,
    IKademliaDistance<TKadKey> distance,
    INodeHealthTracker<TNode> nodeHealthTracker,
    KademliaConfig<TNode> config,
    ILoggerFactory loggerFactory) : ILookupAlgo<TNode, TKadKey>
    where TNode : notnull
    where TKadKey : notnull
{
    public LookupKNearestNeighbour(
        IRoutingTable<TNode, TKadKey> routingTable,
        INodeHashProvider<TNode, TKadKey> nodeHashProvider,
        IKademliaDistance<TKadKey> distance,
        INodeHealthTracker<TNode> nodeHealthTracker,
        KademliaConfig<TNode> config)
        : this(routingTable, nodeHashProvider, distance, nodeHealthTracker, config, NullLoggerFactory.Instance)
    {
    }

    private readonly TimeSpan _findNeighbourHardTimeout = config.LookupFindNeighbourHardTimeout;
    private readonly ILogger _logger = loggerFactory.CreateLogger<LookupKNearestNeighbour<TKey, TNode, TKadKey>>();

    public async Task<TNode[]> Lookup(
        TKadKey targetHash,
        int k,
        Func<TNode, CancellationToken, Task<TNode[]?>> findNeighbourOp,
        CancellationToken token
    )
        => await LookupCore(targetHash, k, findNeighbourOp, null, token, callerToken: token);

    public async IAsyncEnumerable<TNode> LookupNodes(
        TKadKey targetHash,
        int maxResults,
        Func<TNode, CancellationToken, Task<TNode[]?>> findNeighbourOp,
        [EnumeratorCancellation] CancellationToken token
    )
    {
        if (maxResults <= 0)
        {
            yield break;
        }

        Channel<TNode> results = Channel.CreateUnbounded<TNode>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        int emitted = 0;
        Task producer = ProduceResults();

        try
        {
            await foreach (TNode node in results.Reader.ReadAllAsync(token))
            {
                yield return node;
            }

            await producer;
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await producer;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
        }

        async Task ProduceResults()
        {
            Exception? error = null;
            try
            {
                _ = await LookupCore(targetHash, maxResults, findNeighbourOp, Publish, cts.Token, callerToken: token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                error = e;
            }
            finally
            {
                results.Writer.TryComplete(error);
            }
        }

        bool Publish(TNode node)
        {
            int count = Interlocked.Increment(ref emitted);
            if (count <= maxResults)
            {
                results.Writer.TryWrite(node);
            }

            if (count >= maxResults)
            {
                cts.Cancel();
                return false;
            }

            return true;
        }
    }

    private async Task<TNode[]> LookupCore(
        TKadKey targetHash,
        int k,
        Func<TNode, CancellationToken, Task<TNode[]?>> findNeighbourOp,
        Func<TNode, bool>? publishNode,
        CancellationToken token,
        CancellationToken callerToken
    )
    {
        if (_logger.IsEnabled(LogLevel.Trace)) _logger.LogTrace($"Initiate lookup for hash {targetHash}");

        // `token` drives this lookup and is shadowed below by a linked source cancelled on normal
        // completion — the drain after a worker finishes, and (via LookupNodes) on reaching maxResults.
        // `callerToken` is the real caller/shutdown token, used to tell an expected teardown failure from
        // a genuine one; it is never cancelled by normal completion.
        using CancellationTokenSource deadline = new(config.LookupTimeout, config.TimeProvider);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        token = cts.Token;
        int queryLimit = Math.Max(1, config.LookupQueryLimit);
        int seenLimit = Math.Max(1, config.LookupSeenLimit);

        HashSet<TKadKey> seen = [];

        IComparer<TKadKey> comparer = Comparer<TKadKey>.Create((h1, h2) =>
            distance.Compare(h1, h2, targetHash));
        IComparer<TKadKey> comparerReverse = Comparer<TKadKey>.Create((h1, h2) =>
            distance.Compare(h2, h1, targetHash));

        Lock queueLock = new();

        // Ordered by lowest distance. Will get popped for next round.
        PriorityQueue<(TKadKey, TNode), TKadKey> bestSeen = new(comparer);

        // Ordered by highest distance. Added on result. Get popped as result.
        PriorityQueue<(TKadKey, TNode), TKadKey> finalResult = new(comparerReverse);

        TaskCompletionSource roundComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int closestNodeRound = 0;
        int currentRound = 0;
        int queryingTask = 0;
        bool finished = false;

        foreach (TNode node in routingTable.GetKNearestNeighbour(targetHash))
        {
            if (seen.Count >= seenLimit || token.IsCancellationRequested) break;
            TKadKey nodeHash = nodeHashProvider.GetHash(node);
            if (!seen.Add(nodeHash))
            {
                continue;
            }

            bestSeen.Enqueue((nodeHash, node), nodeHash);
            if (!config.PublishQueriedNodesOnly && !TryPublish(node))
            {
                Volatile.Write(ref finished, true);
                break;
            }
        }

        Task[] workers = new Task[config.Alpha];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                while (!Volatile.Read(ref finished))
                {
                    if (token.IsCancellationRequested) break;
                    if (!TryGetNodeToQuery(out TKadKey toQueryHash, out TNode toQueryNode))
                    {
                        if (queryingTask > 0)
                        {
                            // Need to wait for all querying tasks first here.
                            await Task.WhenAny(Volatile.Read(ref roundComplete).Task, Task.Delay(100, token));
                            continue;
                        }

                        // No node to query and running query.
                        if (_logger.IsEnabled(LogLevel.Trace)) _logger.LogTrace("Stopping lookup. No node to query.");
                        break;
                    }

                    try
                    {
                        if (ShouldStopDueToNoBetterResult(out int round))
                        {
                            if (_logger.IsEnabled(LogLevel.Trace)) _logger.LogTrace("Stopping lookup. No better result.");
                            break;
                        }

                        TNode[]? neighbours = await WrappedFindNeighbourOp(toQueryNode);
                        if (neighbours is null) continue;

                        ProcessResult(toQueryHash, toQueryNode, neighbours, round);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref queryingTask);
                        TaskCompletionSource current = Volatile.Read(ref roundComplete);
                        if (current.TrySetResult())
                        {
                            Interlocked.CompareExchange(
                                ref roundComplete,
                                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                                current);
                        }
                    }
                }
            }, token);
        }

        // When any of the worker is finished, we consider the whole query as done.
        // This prevent this operation from hanging on a timed out request
        await Task.WhenAny(workers);
        Volatile.Write(ref finished, true);
        await cts.CancelAsync();
        try
        {
            await Task.WhenAll(workers);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        return publishNode is null ? CompileResult() : [];

        async Task<TNode[]?> WrappedFindNeighbourOp(TNode node)
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(_findNeighbourHardTimeout);

            try
            {
                // targetHash is implied in findNeighbourOp
                Task<TNode[]?> request = findNeighbourOp(node, cts.Token);
                await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (request.IsCanceled && cts.IsCancellationRequested)
                {
                    if (!token.IsCancellationRequested) nodeHealthTracker.OnRequestFailed(node);
                    return null;
                }

                TNode[]? ret = await request;
                if (ret is null)
                {
                    if (!token.IsCancellationRequested) nodeHealthTracker.OnRequestFailed(node);
                    return null;
                }

                nodeHealthTracker.OnIncomingMessageFrom(node);

                return ret;
            }
            catch (KademliaRequestNotSentException)
            {
                return null;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                nodeHealthTracker.OnRequestFailed(node);
                return null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested) nodeHealthTracker.OnRequestFailed(node);
                // Expected-and-quiet: a failure after the caller's token is cancelled (teardown, in whatever
                // shape DotNetty raises), or a transport failure (unreachable host, torn-down channel —
                // ClosedChannelException derives from IOException). Anything else is a genuine fault and
                // warrants a warning. Use the caller's token, not the internal one, which is also cancelled
                // on the normal drain after the first worker returns and on reaching maxResults.
                bool isExpectedFailure = callerToken.IsCancellationRequested
                    || e is SocketException or IOException
                    || e.InnerException is SocketException or IOException;
                if (!isExpectedFailure)
                {
                    if (_logger.IsEnabled(LogLevel.Warning)) _logger.LogWarning($"Find neighbour op failed: {e}");
                }
                else if (_logger.IsEnabled(LogLevel.Trace)) _logger.LogTrace($"Find neighbour op failed: {e.Message}");
                return null;
            }
        }

        bool TryGetNodeToQuery(out TKadKey hash, out TNode node)
        {
            lock (queueLock)
            {
                if (bestSeen.Count == 0)
                {
                    hash = default!;
                    node = default!;
                    // No more node to query.
                    // Note: its possible that there are other worker currently which may add to bestSeen.
                    return false;
                }

                Interlocked.Increment(ref queryingTask);
                (hash, node) = bestSeen.Dequeue();
                if (routingTable.TryGet(hash, out TNode? known) && config.IsVerified(known)) node = known;
                return true;
            }
        }

        void ProcessResult(TKadKey hash, TNode toQuery, TNode[] neighbours, int round)
        {
            lock (queueLock)
            {
                finalResult.Enqueue((hash, toQuery), hash);
                while (finalResult.Count > k)
                {
                    finalResult.Dequeue();
                }

                if (config.PublishQueriedNodesOnly && !TryPublish(toQuery))
                {
                    Volatile.Write(ref finished, true);
                    return;
                }

                foreach (TNode neighbour in neighbours)
                {
                    if (seen.Count >= seenLimit || token.IsCancellationRequested) break;
                    TKadKey neighbourHash = nodeHashProvider.GetHash(neighbour);

                    if (!seen.Add(neighbourHash)) continue;

                    bestSeen.Enqueue((neighbourHash, neighbour), neighbourHash);
                    if (!config.PublishQueriedNodesOnly && !TryPublish(neighbour))
                    {
                        Volatile.Write(ref finished, true);
                        break;
                    }

                    if (closestNodeRound < round)
                    {
                        if (finalResult.Count < k)
                        {
                            closestNodeRound = round;
                        }

                        // If the worst item in final result is worst that this neighbour, update closes node round
                        if (finalResult.TryPeek(out (TKadKey hash, TNode node) worstResult, out _) && comparer.Compare(neighbourHash, worstResult.hash) < 0)
                        {
                            closestNodeRound = round;
                        }
                    }
                }
            }
        }

        TNode[] CompileResult()
        {
            lock (queueLock)
            {
                if (finalResult.Count > k) finalResult.Dequeue();
                TNode[] result = new TNode[finalResult.Count];
                int i = 0;
                foreach (((TKadKey, TNode) Element, TKadKey Priority) entry in finalResult.UnorderedItems)
                {
                    result[i++] = entry.Element.Item2;
                }

                return result;
            }
        }

        bool ShouldStopDueToNoBetterResult(out int round)
        {
            lock (queueLock)
            {
                round = Interlocked.Increment(ref currentRound);
                if (round > queryLimit) return true;
                if (finalResult.Count >= k && round - closestNodeRound >= (config.Alpha * 2))
                {
                    // No closer node for more than or equal to _alpha*2 round.
                    // Assume exit condition
                    // Why not just _alpha?
                    // Because there could be currently running work that may increase closestNodeRound.
                    // So including this worker, assume no more
                    if (_logger.IsEnabled(LogLevel.Trace)) _logger.LogTrace($"No more closer node. Round: {round}, closestNodeRound {closestNodeRound}");
                    return true;
                }

                return false;
            }
        }

        bool TryPublish(TNode node) => publishNode?.Invoke(node) ?? true;
    }
}
