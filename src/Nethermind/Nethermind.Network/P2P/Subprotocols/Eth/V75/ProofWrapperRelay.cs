// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.P2P.Subprotocols.Eth.V72;
using Nethermind.Network.P2P.Subprotocols.Eth.V75.Messages;
using Nethermind.TxPool;
using TxEventArgs = Nethermind.TxPool.TxEventArgs;
using EncodingNode = System.Collections.Generic.LinkedListNode<(Nethermind.Core.Crypto.ValueHash256 Hash, byte[] Encoding)>;
using WrapperNode = System.Collections.Generic.LinkedListNode<Nethermind.Consensus.ProofAggregation.ProofWrapper>;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V75;

/// <summary>EIP-8437 mempool aggregation: holds validated proof wrappers, fetches announced ones, serves them over
/// <c>eth/75</c>, and aggregates pending transactions no wrapper covers into new ones.</summary>
/// <remarks>
/// <para>A fetched wrapper is checked against its sender's announcement and any manifest before its proof is verified, and
/// its transactions are then submitted to the pool with their stripped proof frames marked proven. Its proof is remembered by
/// <see cref="DependencyProofCache"/>, from which the block builder covers those transactions. It is relayed when its eligible
/// transactions, already pending, newly admitted or awaiting cells, are at least one and no fewer than those it rejected, as
/// EIP-8437 asks.</para>
/// <para>A block's dependency proof is remembered too, so a transaction a reorg returns to the pool with stripped proofs
/// stays buildable and is re-aggregated into a wrapper by the next aggregation round.</para>
/// <para>Wrappers are exchanged only while EIP-8288 is active at the current time; received messages are ignored otherwise.
/// A wrapper's blob-carrying transactions, their blob data elided, go to EIP-8070 cell sampling.</para>
/// </remarks>
public sealed class ProofWrapperRelay : IDisposable
{
    /// <summary>How often pending transactions no held wrapper covers are aggregated into a new wrapper.</summary>
    public static readonly TimeSpan AggregationInterval = TimeSpan.FromSeconds(6);

    private const int MaxHeldWrappers = DependencyProofCache.MaxStatements / 2;
    private const long MaxHeldBytes = 64 * 1024 * 1024;

    // The held wrappers' proofs stay remembered for block building, so they must fit the statement cache together.
    private const long MaxHeldProofBytes = DependencyProofCache.MaxStatementBytes / 2;
    private const int MaxProducedTransactions = 256;
    private const int PeerRecordCapacity = 4096;
    private const int PeerTransactionCapacity = 16384;
    private const long MaxEncodingBytes = 32 * 1024 * 1024;

    /// <summary>Concurrent requests to one peer; its other hashes wait, or go to another announcer.</summary>
    private const int MaxRequestsPerPeer = 4;

    /// <summary>Invalid proofs and unanswered requests after which a peer is no longer fetched from. EIP-8437 forbids
    /// penalizing a peer for proof failures, but allows deprioritizing its fetches.</summary>
    private const int MaxFailuresPerPeer = 8;

    /// <summary>Retained-proof failures under one verification context after which a node is disconnected.</summary>
    /// <remarks>EIP-8437 permits penalties only for repeated failures attributable to invalid proof data under the same rules
    /// and verifier code; a head fixes both.</remarks>
    private const int MaxRetainedProofFailures = 3;

    /// <summary>Requests in flight to all peers together.</summary>
    private const int MaxRequests = 64;

    /// <summary>Aggregate proofs not verified before that one node may have verified per window, and all nodes together:
    /// STARK verification is the relay's one expensive step, so even valid wrappers are rate limited.</summary>
    private const int MaxVerificationsPerNode = 30;
    private const int MaxVerifications = 300;
    private static readonly TimeSpan DefaultVerificationWindow = TimeSpan.FromMinutes(1);

    /// <summary>Node budgets remembered, beyond the connected peers: a node keeps its budget across reconnections.</summary>
    private const int NodeBudgetCapacity = 4096;

    /// <summary>Wanted wrappers, waiting or being fetched; announcements beyond them are not recorded.</summary>
    private const int MaxFetches = 4096;

    /// <summary>Blob-carrying transactions held, one per transaction, as the alternate to a recorded copy with other blob
    /// metadata.</summary>
    private const int MaxAlternates = 256;

    /// <summary>Wanted wrappers one peer may open, so that no peer fills <see cref="MaxFetches"/> alone.</summary>
    private const int MaxFetchesOpenedPerPeer = 512;

    /// <summary>Wanted wrappers that nodes without a proven record open together, one node's worth of
    /// <see cref="MaxFetchesOpenedPerPeer"/>; proven nodes split the rest of <see cref="MaxFetches"/>.</summary>
    /// <remarks>A fresh node costs nothing to connect, so however many identities an attacker uses, its fetches stay within
    /// this pool and cannot shrink proven nodes' shares. Honest nodes bootstrap from it until they serve a valid proof.</remarks>
    private const int MaxPooledFetches = MaxFetchesOpenedPerPeer;

    /// <summary>Pooled fetches one unproven node may open: twice the wrappers a peer is offered on connecting, so that one
    /// node cannot close the pool to the next.</summary>
    private const int MaxPooledFetchesPerNode = 2 * Eth75Protocol.MaxAnnouncedWrappers;

    /// <summary>Announcers recorded per wanted wrapper.</summary>
    private const int MaxAnnouncersPerFetch = 16;

    /// <summary>Wrappers above this length are first compared with held coverage through their manifests.</summary>
    private const int ManifestThreshold = 256 * 1024;

    /// <summary>The retries about a second apart a fetch gets after yielding to block work, before it waits a whole window.</summary>
    private const int MaxBlockWorkRetries = 3;

    /// <summary>Wrapper and manifest bytes this node serves per second across all peers, a hard cap split equally between the
    /// requesting ones: four peers' worth of <see cref="Eth75Protocol.MaxServedRequestsPerSecond"/> full responses.</summary>
    internal const long MaxServedBytesPerSecond = 4L * Eth75Protocol.MaxServedRequestsPerSecond * Eth75Protocol.SoftResponseLimit;

    /// <summary>EIP-8141 <c>MAX_VERIFY_GAS</c>: the retained proof work one wrapper transaction may ask of this node.</summary>
    private const ulong MaxRetainedProofGas = Eip8141Constants.MaxVerifyGas;

    /// <summary>The retained proof work one wrapper may ask of this node, as EIP-8437 requires it to be bounded.</summary>
    private const ulong MaxRetainedProofGasPerWrapper = 16 * Eip8141Constants.MaxVerifyGas;

    private readonly ITxPool _txPool;
    private readonly ISparseBlobPoolPeerRegistry? _sparseBlobPoolPeerRegistry;
    private readonly Func<bool>? _blockWorkInProgress;
    private readonly DependencyProofCache _proofCache;
    private readonly ISpecProvider _specProvider;
    private readonly IBlockTree _blockTree;
    private readonly ITimestamper _timestamper;
    private readonly bool _enabled;
    private readonly ILogger _logger;

    private readonly Lock _lock = new();
    private readonly Dictionary<ValueHash256, WrapperNode> _held = [];
    private readonly LinkedList<ProofWrapper> _heldOrder = [];
    private readonly Dictionary<(ValueHash256 Deps, ValueHash256 Txs), int> _heldDigests = [];
    private readonly Dictionary<ValueHash256, int> _coveredTxs = [];
    /// <summary>Held wrappers whose transactions were only awaiting cells, with the number they rejected.</summary>
    private readonly Dictionary<ValueHash256, int> _awaitingCells = [];
    private long _heldBytes;
    private long _heldProofBytes;

    private readonly Dictionary<ValueHash256, Fetch> _fetches = [];
    /// <summary>The fetches without a fetcher, the only ones a schedule round can assign.</summary>
    private readonly HashSet<ValueHash256> _unassigned = [];
    private int _pooledFetches;
    /// <summary>Fetches deferred because their retained proof checks yielded to block work, retried at the next round.</summary>
    private readonly HashSet<ValueHash256> _yieldedToBlockWork = [];
    private readonly LruKeyCache<ValueHash256> _discarded = new(PeerRecordCapacity, "discarded proof wrappers");
    private readonly EncodingCache _encodings = new(MaxEncodingBytes);
    private readonly LruCache<ValueHash256, ValueHash256> _sampledEncodings = new(PeerRecordCapacity, "blob transaction encodings awaiting cells");
    private readonly LruCache<ValueHash256, BlobAlternate> _blobAlternates = new(MaxAlternates, "blob transaction alternates");
    private readonly ConcurrentDictionary<IProofWrapperPeer, PeerState> _peers = new();
    private readonly LruCache<PublicKey, NodeBudget> _budgets = new(NodeBudgetCapacity, "proof wrapper node budgets");
    private readonly NodeBudget _global = new();
    private int _requests;
    private double _servingBytes = MaxServedBytesPerSecond;
    private long _servingRefilledAt = System.Diagnostics.Stopwatch.GetTimestamp();
    private long _verificationWindow = (long)(DefaultVerificationWindow.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Timer? _timer;
    private int _aggregating;

    public ProofWrapperRelay(ITxPool txPool, DependencyProofCache proofCache, ISpecProvider specProvider, IBlockTree blockTree,
        ITimestamper timestamper, IBlocksConfig blocksConfig, ILogManager logManager,
        ISparseBlobPoolPeerRegistry? sparseBlobPoolPeerRegistry = null, IChainHeadInfoProvider? chainHeadInfo = null)
    {
        _blockWorkInProgress = chainHeadInfo is null ? null : () => chainHeadInfo.IsProcessingBlock || chainHeadInfo.IsBuildingBlock;
        _txPool = txPool;
        _sparseBlobPoolPeerRegistry = sparseBlobPoolPeerRegistry;
        _proofCache = proofCache;
        _specProvider = specProvider;
        _blockTree = blockTree;
        _timestamper = timestamper;
        _logger = logManager.GetClassLogger<ProofWrapperRelay>();
        _enabled = blocksConfig.DependencyProofAggregation == DependencyProofAggregation.Mempool;
        if (!_enabled) return;

        _txPool.NewPending += OnNewPending;
        _blockTree.BlockAddedToMain += OnBlockAddedToMain;
        _timer = new Timer(_ => Tick(), null, AggregationInterval, AggregationInterval);
    }

    /// <summary>Whether wrappers are exchanged now: this node aggregates its mempool and EIP-8288 is active at the current time.</summary>
    /// <remarks>EIP-8437 selects the mempool fork by the current time, independently of the head.</remarks>
    public bool IsActive => _enabled
        && _specProvider.GetSpec(new ForkActivation(_blockTree.Head?.Number ?? 0, _timestamper.UnixTime.Seconds)).IsEip8288Enabled;

    /// <summary>The window verification budgets are counted over; shortened by tests.</summary>
    internal TimeSpan VerificationWindow
    {
        set => _verificationWindow = (long)(value.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
    }

    internal int HeldCount
    {
        get
        {
            lock (_lock) return _held.Count;
        }
    }

    internal int FetchCount
    {
        get
        {
            lock (_lock) return _fetches.Count;
        }
    }

    internal bool TryGetHeld(in ValueHash256 hash, out ProofWrapper? wrapper)
    {
        lock (_lock)
        {
            bool found = _held.TryGetValue(hash, out WrapperNode? node);
            wrapper = node?.Value;
            return found;
        }
    }

    /// <summary>Registers an <c>eth/75</c> connection and offers it up to 64 held wrappers covering pending transactions,
    /// most recent first.</summary>
    internal void AddPeer(IProofWrapperPeer peer)
    {
        NodeBudget budget;
        lock (_lock)
        {
            if (!_budgets.TryGet(peer.NodeId, out budget!))
            {
                budget = new NodeBudget();
                _budgets.Set(peer.NodeId, budget);
            }
        }

        PeerState state = new(budget) { SparsePeer = peer as ISparseBlobPoolPeer };
        if (!_peers.TryAdd(peer, state) || !IsActive) return;

        List<ProofWrapper> offered = [];
        lock (_lock)
        {
            for (WrapperNode? node = _heldOrder.Last; node is not null && offered.Count < Eth75Protocol.MaxAnnouncedWrappers; node = node.Previous)
            {
                if (CoversPending(node.Value)) offered.Add(node.Value);
            }
        }

        AnnounceTo(peer, state, offered);
    }

    /// <summary>Unregisters a connection: every fetch it headed or waited on goes to its next announcer, and a fetch left
    /// without one is forgotten.</summary>
    internal void RemovePeer(IProofWrapperPeer peer)
    {
        if (!_peers.TryRemove(peer, out _)) return;

        lock (_lock) DropAnnouncer(peer);
        Schedule();
    }

    /// <summary>Records <paramref name="peer"/>'s announcements and fetches the wrappers that may add coverage.</summary>
    /// <remarks>Only an announcement that opens a fetch or adds an announcer schedules, so repeated ones cost no scan of the
    /// waiting fetches; those wait for the next round.</remarks>
    /// <returns>The fetches started, for callers that wait on them.</returns>
    internal Task OnAnnouncement(IProofWrapperPeer peer, IReadOnlyList<WrapperAnnouncement> announcements)
    {
        if (!IsActive) return Task.CompletedTask;

        ProofWrapperMetrics.Record(ProofWrapperMetrics.AnnouncementReceived, announcements.Count);
        lock (_lock)
        {
            // Looked up under the lock: a peer removed before it records nothing, and one removed after is cleaned up by
            // RemovePeer, which takes the lock once the peer is gone.
            if (!_peers.TryGetValue(peer, out PeerState? state)) return Task.CompletedTask;

            bool evictable = true;
            bool changed = false;
            bool proven = IsProvenNode(state.Budget, System.Diagnostics.Stopwatch.GetTimestamp());
            foreach (WrapperAnnouncement announcement in announcements)
            {
                state.Announced.Set(announcement.Hash, announcement);
                state.Exchanged.Set(announcement.Hash);
                if (_held.TryGetValue(announcement.Hash, out WrapperNode? held))
                {
                    // A peer announces only wrappers it holds, so it holds their transaction encodings too.
                    state.Exchange(held.Value);
                    continue;
                }

                // Equal digests identify coverage held already, despite different proof bytes.
                if (_discarded.Get(announcement.Hash) || _heldDigests.ContainsKey((announcement.DepsHash, announcement.TxsHash))) continue;

                if (state.Budget.Failures >= MaxFailuresPerPeer) continue;
                if (_fetches.TryGetValue(announcement.Hash, out Fetch? fetch))
                {
                    changed |= AddAnnouncer(fetch, peer);
                }
                else if (CanOpenFetch(state.Budget, proven, ref evictable))
                {
                    _fetches[announcement.Hash] = new Fetch(peer, state.Budget, pooled: !proven);
                    _unassigned.Add(announcement.Hash);
                    if (proven)
                    {
                        state.Budget.Opened++;
                    }
                    else
                    {
                        state.Budget.PooledOpened++;
                        _pooledFetches++;
                    }

                    changed = true;
                }
            }

            if (!changed) return Task.CompletedTask;
        }

        return Schedule();
    }

    /// <summary>Answers <c>GetProofWrappers</c> with the requested wrappers this node announced to <paramref name="peer"/>.</summary>
    internal IReadOnlyList<ServedWrapper> ServeWrappers(IProofWrapperPeer peer, IReadOnlyList<ValueHash256> hashes, bool compact)
    {
        List<ServedWrapper> served = [];
        if (!IsActive || !_peers.TryGetValue(peer, out PeerState? state)) return served;

        long limit = ReserveServing(state);
        long size = 0;
        foreach (ValueHash256 hash in hashes)
        {
            if (size >= limit) break;
            if (!state.AnnouncedTo.Get(hash) || !TryGetHeld(hash, out ProofWrapper? wrapper)) continue;

            byte[] item = compact
                ? ProofWrapperCodec.EncodeCompact(wrapper!, encodingHash => state.Encodings.Get(encodingHash))
                : wrapper!.Encoded;
            if (!TryTakeServing(item.Length)) break;
            served.Add(new ServedWrapper(hash, item));
            size += item.Length;
            state.Exchange(wrapper);
        }

        ReturnServing(state, limit - size);
        ProofWrapperMetrics.Record(ProofWrapperMetrics.Served, served.Count);
        return served;
    }

    /// <summary>Answers <c>GetProofWrapperManifests</c> with the manifests of requested wrappers this node announced to
    /// <paramref name="peer"/>.</summary>
    internal IReadOnlyList<ServedManifest> ServeManifests(IProofWrapperPeer peer, IReadOnlyList<ValueHash256> hashes)
    {
        List<ServedManifest> served = [];
        if (!IsActive || !_peers.TryGetValue(peer, out PeerState? state)) return served;

        long limit = ReserveServing(state);
        long size = 0;
        foreach (ValueHash256 hash in hashes)
        {
            if (size >= limit) break;
            if (!state.AnnouncedTo.Get(hash) || !TryGetHeld(hash, out ProofWrapper? wrapper)) continue;

            if (!TryTakeServing(wrapper!.Manifest.Length * ValueHash256.MemorySize)) break;
            ValueHash256[] manifest = new ValueHash256[wrapper.Manifest.Length];
            for (int i = 0; i < manifest.Length; i++) manifest[i] = wrapper.Manifest[i].ValueHash256;
            served.Add(new ServedManifest(hash, manifest));
            size += manifest.Length * ValueHash256.MemorySize;
        }

        ReturnServing(state, limit - size);
        ProofWrapperMetrics.Record(ProofWrapperMetrics.ManifestsServed, served.Count);
        return served;
    }

    /// <summary>Takes the bytes <paramref name="state"/>'s peer may be served in one response from its serving allowance.</summary>
    /// <remarks>The allowance is the node's, kept across reconnections. It refills at an equal split of
    /// <see cref="MaxServedBytesPerSecond"/> between the connected peers that requested within the last second and one
    /// newcomer, up to one second's worth, so none can spend another's share, idle peers leave theirs to the rest and a
    /// newcomer finds room; a new node starts with one response's worth at most. A response may overdraw it by its last item,
    /// which later responses repay. The cap itself is kept by <see cref="TryTakeServing"/>.</remarks>
    /// <returns>The response's byte limit, at most <see cref="Eth75Protocol.SoftResponseLimit"/>; zero once it is spent.</returns>
    private long ReserveServing(PeerState state)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        NodeBudget budget = state.Budget;
        lock (_lock)
        {
            bool first = budget.ServeRequestedAt == 0;
            long elapsed = now - budget.ServeRequestedAt;
            budget.ServeRequestedAt = now;
            double share = (double)MaxServedBytesPerSecond / ServeRequesters(now);
            budget.ServeAllowance = first
                ? Math.Min(share, Eth75Protocol.SoftResponseLimit)
                : Math.Min(share, budget.ServeAllowance + (double)elapsed * share / System.Diagnostics.Stopwatch.Frequency);
            long reserved = (long)Math.Clamp(budget.ServeAllowance, 0, Eth75Protocol.SoftResponseLimit);
            budget.ServeAllowance -= reserved;
            return reserved;
        }
    }

    /// <summary>Returns the unserved part of a reservation, negative when the response overdrew it.</summary>
    private void ReturnServing(PeerState state, long unserved)
    {
        lock (_lock) state.Budget.ServeAllowance += unserved;
    }

    /// <summary>The connected peers that requested wrappers or manifests within the last second, and one newcomer.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private int ServeRequesters(long now)
    {
        int requesters = 1;
        foreach ((_, PeerState state) in _peers)
        {
            long requestedAt = state.Budget.ServeRequestedAt;
            if (requestedAt != 0 && now - requestedAt < System.Diagnostics.Stopwatch.Frequency) requesters++;
        }

        return requesters;
    }

    /// <summary>Takes <paramref name="length"/> served bytes from the node-wide budget, refilled at
    /// <see cref="MaxServedBytesPerSecond"/> up to one second's worth, unless it is spent.</summary>
    /// <remarks>Only the item that spends it takes it below zero, so the rate is a hard cap however many connections serve.</remarks>
    private bool TryTakeServing(long length)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_lock)
        {
            _servingBytes = Math.Min(MaxServedBytesPerSecond,
                _servingBytes + (double)(now - _servingRefilledAt) * MaxServedBytesPerSecond / System.Diagnostics.Stopwatch.Frequency);
            _servingRefilledAt = now;
            if (_servingBytes <= 0) return false;
            _servingBytes -= length;
            return true;
        }
    }

    /// <summary>Holds a wrapper this node built and announces it.</summary>
    internal void AddLocal(ProofWrapper wrapper)
    {
        _proofCache.Remember(wrapper.Deps, wrapper.StatementHash, wrapper.Proof);
        ProofWrapperMetrics.Record(ProofWrapperMetrics.Built);
        bool held = Hold(wrapper);
        if (held) AnnounceToAll(wrapper);
        if (_logger.IsDebug) _logger.Debug($"Built proof wrapper {wrapper.Hash}: {wrapper.Transactions.Length} transactions, {wrapper.Length} bytes{(held ? ", announced" : ", not held")}");
    }

    /// <summary>Assigns every waiting fetch to its first announcer with a free request, up to 32 hashes per request, and
    /// starts the requests.</summary>
    /// <remarks>A busy announcer is skipped for the next one; a fetch whose announcers are all busy waits for a request to
    /// finish, which schedules again.</remarks>
    /// <returns>The requests started.</returns>
    private Task Schedule()
    {
        Dictionary<IProofWrapperPeer, (NodeBudget Budget, List<ValueHash256> Hashes)> batches = [];
        lock (_lock)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (ValueHash256 hash in _unassigned)
            {
                Fetch fetch = _fetches[hash];
                if (fetch.DeferredAt != 0 && now - fetch.DeferredAt < _verificationWindow) continue;
                foreach (IProofWrapperPeer announcer in fetch.Announcers)
                {
                    // A node whose verification budget is spent would have its wrappers fetched only to be dropped, unless
                    // their dependencies are proven here already.
                    if (!_peers.TryGetValue(announcer, out PeerState? state) || state.Budget.Failures >= MaxFailuresPerPeer) continue;
                    bool exempted = !CanVerify(state.Budget);
                    if (exempted && !IsProven(state, hash)) continue;
                    // A fetch the spent global budget deferred waits for room in it, rather than being downloaded only to be
                    // deferred again.
                    if (fetch.DeferredAt != 0 && !HasGlobalRoom(state.Budget) && !IsProven(state, hash)) continue;
                    List<ValueHash256> batch;
                    if (batches.TryGetValue(announcer, out (NodeBudget Budget, List<ValueHash256> Hashes) started))
                    {
                        batch = started.Hashes;
                        if (batch.Count == Eth75Protocol.MaxRequestedWrappers) continue;
                    }
                    else
                    {
                        if (state.Budget.Requests >= MaxRequestsPerPeer || !WithinGlobalCap(state.Budget, _requests, MaxRequests)) continue;
                        state.Budget.Requests++;
                        _requests++;
                        batch = [];
                        batches[announcer] = (state.Budget, batch);
                    }

                    batch.Add(hash);
                    fetch.Fetcher = announcer;
                    fetch.Exempted = exempted;
                    break;
                }
            }

            foreach ((_, List<ValueHash256> assigned) in batches.Values) _unassigned.ExceptWith(assigned);
        }

        if (batches.Count == 0) return Task.CompletedTask;
        List<Task> requests = [];
        foreach ((IProofWrapperPeer peer, (NodeBudget budget, List<ValueHash256> batch)) in batches) requests.Add(FetchFrom(peer, budget, batch));
        return Task.WhenAll(requests);
    }

    private async Task FetchFrom(IProofWrapperPeer peer, NodeBudget budget, List<ValueHash256> hashes)
    {
        List<ValueHash256> assigned = [.. hashes];
        HashSet<ValueHash256> deferred = [];
        bool failed = false;
        try
        {
            if (!_peers.TryGetValue(peer, out PeerState? state)) return;

            Dictionary<ValueHash256, ValueHash256[]>? manifests = await FetchManifests(peer, state, hashes);
            if (hashes.Count == 0) return;

            List<ValueHash256> retryFull = [];
            await Request(peer, state, hashes, compact: true, manifests, retryFull, deferred);
            if (retryFull.Count != 0) await Request(peer, state, retryFull, compact: false, manifests, null, deferred);
        }
        catch (ProtocolViolation violation)
        {
            ProofWrapperMetrics.Record(ProofWrapperMetrics.Violation);
            if (_logger.IsDebug) _logger.Debug($"Disconnecting an eth/75 peer: {violation.Message}");
            peer.Disconnect(violation.Message);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            failed = true;
        }
        catch (Exception exception)
        {
            if (_logger.IsDebug) _logger.Debug($"Proof wrapper fetch failed: {exception}");
        }
        finally
        {
            Finish(peer, budget, assigned, failed, deferred);
        }
    }

    /// <summary>Ends a request: each of its hashes still waiting on <paramref name="peer"/> goes to its next announcer, or
    /// is forgotten when none is left, so a later announcement fetches it again.</summary>
    /// <param name="failed">Whether the request went unanswered, which counts against the peer as an invalid proof does.</param>
    /// <param name="deferred">Hashes refused only because the global verification budget is spent, or whose retained-proof
    /// check yielded to block work: they keep their announcers and wait for the window to roll, or about a second.</param>
    private void Finish(IProofWrapperPeer peer, NodeBudget budget, List<ValueHash256> hashes, bool failed, HashSet<ValueHash256> deferred)
    {
        lock (_lock)
        {
            budget.Requests--;
            _requests--;
            if (failed) CountFailure(peer, budget);

            foreach (ValueHash256 hash in hashes)
            {
                bool yielded = _yieldedToBlockWork.Remove(hash);
                if (!_fetches.TryGetValue(hash, out Fetch? fetch) || fetch.Fetcher != peer) continue;
                fetch.Fetcher = null;
                _unassigned.Add(hash);
                // A deferral keeps every announcer: the fetch stays bounded by its opener's share and MaxFetches.
                if (deferred.Contains(hash))
                {
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    // One that yielded to block work waits about a second instead of a whole window, a bounded number of times.
                    bool retrySoon = yielded && ++fetch.BlockWorkYields <= MaxBlockWorkRetries;
                    fetch.DeferredAt = retrySoon ? now - _verificationWindow + System.Diagnostics.Stopwatch.Frequency : now;
                    continue;
                }

                fetch.Announcers.Remove(peer);
                if (fetch.Announcers.Count == 0) RemoveFetch(hash);
            }
        }

        Schedule();
    }

    /// <summary>Adds <paramref name="peer"/> as an announcer; when they are full, in place of one that failed before or is
    /// busy, so that peers announcing first cannot shut out the rest.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    /// <returns>Whether <paramref name="peer"/> was added.</returns>
    private bool AddAnnouncer(Fetch fetch, IProofWrapperPeer peer)
    {
        List<IProofWrapperPeer> announcers = fetch.Announcers;
        if (announcers.Contains(peer)) return false;
        if (announcers.Count < MaxAnnouncersPerFetch)
        {
            announcers.Add(peer);
            return true;
        }

        for (int i = announcers.Count - 1; i >= 0; i--)
        {
            if (announcers[i] == fetch.Fetcher) continue;
            if (!_peers.TryGetValue(announcers[i], out PeerState? state) || state.Budget.Failures > 0 || state.Budget.Requests >= MaxRequestsPerPeer
                || !CanVerify(state.Budget))
            {
                announcers[i] = peer;
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="budget"/>'s node may open one more fetch: an unproven node from the shared pool, a
    /// proven one from the rest, displacing a fetch of a node over its share once its part is full.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private bool CanOpenFetch(NodeBudget budget, bool proven, ref bool evictable)
    {
        bool hasRoom = proven
            ? budget.Opened < MaxFetchesOpenedPerPeer && _fetches.Count - _pooledFetches < MaxFetches - MaxPooledFetches
            : budget.PooledOpened < MaxPooledFetchesPerNode && _pooledFetches < MaxPooledFetches;
        return hasRoom || ((proven ? budget.Opened < MaxFetchesOpenedPerPeer : budget.PooledOpened < MaxPooledFetchesPerNode)
            && evictable && (evictable = TryEvictOverShare(budget, pooled: !proven)));
    }

    /// <summary>Forgets a fetch of the pool, or outside it, opened by a node over its equal share of that part, which no proven
    /// node within its share announced, to make room for one of <paramref name="budget"/>'s node within its share, so that
    /// peers announcing without delivering cannot hold them all.</summary>
    /// <remarks>Called under <see cref="_lock"/>. Proven nodes split the fetches outside the pool and unproven ones the pool.
    /// Outside the pool only a waiting fetch is forgotten; a pooled one may be in flight, as fresh nodes cost nothing to connect
    /// and could otherwise hold the pool until their requests time out. A request still in flight is handled when it ends.</remarks>
    private bool TryEvictOverShare(NodeBudget budget, bool pooled)
    {
        int proven = ProvenNodes();
        int provenShare = (MaxFetches - MaxPooledFetches) / Math.Max(1, proven);
        int share = pooled ? MaxPooledFetches / Math.Max(1, _peers.Count - proven) : provenShare;
        if ((pooled ? budget.PooledOpened : budget.Opened) >= share) return false;
        foreach ((ValueHash256 hash, Fetch fetch) in _fetches)
        {
            if (fetch.Pooled != pooled || (!pooled && fetch.Fetcher is not null) || (pooled ? fetch.Opener.PooledOpened : fetch.Opener.Opened) <= share
                || HasProvenAnnouncerWithinShare(fetch, provenShare)) continue;
            RemoveFetch(hash);
            return true;
        }

        return false;
    }

    /// <summary>Whether a node within its share that has served a valid proof in the current window, and none invalid, announced
    /// <paramref name="fetch"/>.</summary>
    /// <remarks>Called under <see cref="_lock"/>. Fresh nodes do not count, as they cost nothing to connect.</remarks>
    private bool HasProvenAnnouncerWithinShare(Fetch fetch, int share)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (IProofWrapperPeer announcer in fetch.Announcers)
        {
            if (_peers.TryGetValue(announcer, out PeerState? state) && IsProvenNode(state.Budget, now) && state.Budget.Opened <= share) return true;
        }

        return false;
    }

    /// <summary>The connected peers whose nodes have a proven record, which split the fetches outside the pool.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private int ProvenNodes()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        int proven = 0;
        foreach ((_, PeerState state) in _peers)
        {
            if (IsProvenNode(state.Budget, now)) proven++;
        }

        return proven;
    }

    /// <summary>Whether a node has served a valid proof in the current window, and none invalid.</summary>
    /// <remarks>Called under <see cref="_lock"/>. Fresh nodes are not, as they cost nothing to connect.</remarks>
    private bool IsProvenNode(NodeBudget budget, long now)
    {
        budget.Roll(now, _verificationWindow);
        return budget is { Successes: > 0, Failures: 0 };
    }

    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private void RemoveFetch(in ValueHash256 hash)
    {
        if (!_fetches.Remove(hash, out Fetch? fetch)) return;
        _unassigned.Remove(hash);
        if (fetch.Pooled)
        {
            fetch.Opener.PooledOpened--;
            _pooledFetches--;
        }
        else
        {
            fetch.Opener.Opened--;
        }
    }

    /// <summary>Counts a retained proof refuted under the current verification context, across wrapper hashes, and
    /// disconnects a node that repeats it.</summary>
    /// <remarks>A local refusal is not a refutation and never reaches here.</remarks>
    private void CountRetainedProofFailure(IProofWrapperPeer peer, NodeBudget budget)
    {
        (IReleaseSpec, Hash256?) context = (
            _specProvider.GetSpec(new ForkActivation(_blockTree.Head?.Number ?? 0, _timestamper.UnixTime.Seconds)), _blockTree.HeadHash);
        bool disconnect;
        lock (_lock)
        {
            if (!Equals(budget.RetainedProofContext, context)) (budget.RetainedProofContext, budget.RetainedProofFailures) = (context, 0);
            disconnect = ++budget.RetainedProofFailures == MaxRetainedProofFailures;
        }

        if (!disconnect) return;
        ProofWrapperMetrics.Record(ProofWrapperMetrics.Violation);
        peer.Disconnect("repeated retained proof failures");
    }

    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private void CountFailure(IProofWrapperPeer peer, NodeBudget budget)
    {
        if (++budget.Failures == MaxFailuresPerPeer) DropAnnouncer(peer);
    }

    /// <summary>Whether a node may take one more of a globally capped resource. The cap is hard; its last quarter is kept for
    /// nodes that have served a valid proof, so that fresh nodes, however many, cannot shut out a proven one.</summary>
    private static bool WithinGlobalCap(NodeBudget budget, int used, int cap) =>
        used < cap - cap / 4 || (used < cap && budget.Successes > 0 && budget.Failures == 0);

    /// <summary>Whether a proof of the dependencies <paramref name="state"/>'s peer announced for <paramref name="hash"/> is
    /// remembered already, so its wrapper's proof is likely a cached one, which costs no verification.</summary>
    private bool IsProven(PeerState state, in ValueHash256 hash) =>
        state.Announced.TryGet(hash, out WrapperAnnouncement announcement) && _proofCache.IsProvenByWireDigest(announcement.DepsHash);

    /// <summary>Whether <paramref name="budget"/>'s window has a verification left.</summary>
    /// <remarks>Called under <see cref="_lock"/>. The global cap applies only where a verification happens, as a proof turns
    /// out cached only once fetched.</remarks>
    private bool CanVerify(NodeBudget budget)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        budget.Roll(now, _verificationWindow);
        return budget.Verifications < MaxVerificationsPerNode;
    }

    /// <summary>Whether the global verification window has room for <paramref name="budget"/>'s node.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private bool HasGlobalRoom(NodeBudget budget)
    {
        _global.Roll(System.Diagnostics.Stopwatch.GetTimestamp(), _verificationWindow);
        return WithinGlobalCap(budget, _global.Verifications, MaxVerifications);
    }

    /// <summary>Takes one verification from <paramref name="budget"/>'s window, and from the global one.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private bool TryTakeVerification(NodeBudget budget)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        budget.Roll(now, _verificationWindow);
        _global.Roll(now, _verificationWindow);
        if (budget.Verifications >= MaxVerificationsPerNode
            || !WithinGlobalCap(budget, _global.Verifications, MaxVerifications)) return false;
        budget.Verifications++;
        _global.Verifications++;
        return true;
    }

    /// <summary>Removes <paramref name="peer"/> from every waiting fetch's announcers, forgetting fetches left without one;
    /// the fetches it is serving end when their request does.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private void DropAnnouncer(IProofWrapperPeer peer)
    {
        List<ValueHash256> orphaned = [];
        foreach ((ValueHash256 hash, Fetch fetch) in _fetches)
        {
            if (fetch.Fetcher == peer)
            {
                // A removed peer's request may never end, so its fetches are reassigned now; a late end finds them moved.
                if (_peers.ContainsKey(peer)) continue;
                fetch.Fetcher = null;
                _unassigned.Add(hash);
            }

            fetch.Announcers.Remove(peer);
            if (fetch.Announcers.Count == 0 && fetch.Fetcher is null) orphaned.Add(hash);
        }

        foreach (ValueHash256 hash in orphaned) RemoveFetch(hash);
    }

    /// <summary>Fetches the manifests of large wrappers while wrappers are held, and drops each whose transactions held
    /// wrappers all cover.</summary>
    private async Task<Dictionary<ValueHash256, ValueHash256[]>?> FetchManifests(IProofWrapperPeer peer, PeerState state, List<ValueHash256> hashes)
    {
        List<ValueHash256> large = [];
        if (HeldCount != 0)
        {
            foreach (ValueHash256 hash in hashes)
            {
                if (state.Announced.TryGet(hash, out WrapperAnnouncement announcement) && announcement.Length > ManifestThreshold) large.Add(hash);
            }
        }

        if (large.Count == 0) return null;

        IReadOnlyList<ServedManifest> served = await peer.GetProofWrapperManifests(large, _shutdown.Token);
        Dictionary<ValueHash256, ValueHash256[]> manifests = [];
        foreach (ServedManifest manifest in Match(served, large, static m => m.Hash))
        {
            // An announcement the bounded record forgot cannot be checked; the wrapper fetch then leaves it to another announcer.
            if (!state.Announced.TryGet(manifest.Hash, out WrapperAnnouncement announcement)) continue;
            ValueHash256[] txHashes = [.. manifest.TransactionHashes];
            if (!IsValidManifest(txHashes, announcement)) throw new ProtocolViolation("manifest does not match its announcement");
            if (AllCovered(txHashes))
            {
                hashes.Remove(manifest.Hash);
                Complete(manifest.Hash);
                continue;
            }

            manifests[manifest.Hash] = txHashes;
        }

        return manifests;
    }

    /// <remarks>A hash the peer does not supply stays assigned to it, and <see cref="Finish"/> hands it to the next announcer.</remarks>
    private async Task Request(IProofWrapperPeer peer, PeerState state, List<ValueHash256> hashes, bool compact,
        Dictionary<ValueHash256, ValueHash256[]>? manifests, List<ValueHash256>? retryFull, HashSet<ValueHash256> deferred)
    {
        for (int offset = 0; offset < hashes.Count; offset += Eth75Protocol.MaxRequestedWrappers)
        {
            List<ValueHash256> batch = hashes.GetRange(offset, Math.Min(Eth75Protocol.MaxRequestedWrappers, hashes.Count - offset));
            List<ValueHash256> pending = batch;
            // Hashes after the last returned wrapper were cut by the response limit and are asked again; earlier omissions
            // are unavailable from this peer.
            while (pending.Count != 0)
            {
                ProofWrapperMetrics.Record(ProofWrapperMetrics.Requested, pending.Count);
                IReadOnlyList<ServedWrapper> served = await peer.GetProofWrappers(pending, compact, _shutdown.Token);
                if (served.Count == 0) break;

                int last = -1;
                foreach (ServedWrapper wrapper in Match(served, pending, static w => w.Hash))
                {
                    last = pending.IndexOf(wrapper.Hash);
                    Receive(peer, state, wrapper, compact, manifests, retryFull, deferred);
                }

                pending = pending.GetRange(last + 1, pending.Count - last - 1);
            }
        }
    }

    private void Receive(IProofWrapperPeer peer, PeerState state, ServedWrapper served, bool compact,
        Dictionary<ValueHash256, ValueHash256[]>? manifests, List<ValueHash256>? retryFull, HashSet<ValueHash256> deferred)
    {
        // An announcement the bounded record forgot cannot be checked, so the wrapper is left to another announcer.
        if (!state.Announced.TryGet(served.Hash, out WrapperAnnouncement announcement)) return;
        ProofWrapperMetrics.Record(ProofWrapperMetrics.Received);
        // A served item is never longer than its canonical wrapper, which the announcement gives; checked before decoding.
        if (served.Item.Length > announcement.Length) throw new ProtocolViolation("served wrapper exceeds its announced length");
        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(served.Item, compact ? ResolveEncoding : null, announcement.Length,
            out ProofWrapper? wrapper, out string? error, out ValueHash256 canonicalHash);
        switch (verdict)
        {
            case ProofWrapperCodec.Verdict.CacheMiss when retryFull is not null:
                ProofWrapperMetrics.Record(ProofWrapperMetrics.CacheMiss);
                retryFull.Add(served.Hash);
                return;
            case ProofWrapperCodec.Verdict.Malformed or ProofWrapperCodec.Verdict.CacheMiss:
                throw new ProtocolViolation(error!);
            // A wrapper is discarded only under the hash it really has, so a peer cannot have another's wrapper refused.
            case ProofWrapperCodec.Verdict.Invalid when canonicalHash != served.Hash:
                throw new ProtocolViolation("wrapper does not match its served hash");
            case ProofWrapperCodec.Verdict.Invalid:
                Discard(served.Hash, error!);
                return;
        }

        // The sender's hints and manifest are checked before the proof: a mismatch is its fault, whatever the proof.
        if (wrapper!.Hash.ValueHash256 != served.Hash || wrapper.Length != announcement.Length
            || wrapper.DepsHash != announcement.DepsHash || wrapper.TxsHash != announcement.TxsHash || wrapper.Flags != announcement.Flags
            || (manifests?.TryGetValue(served.Hash, out ValueHash256[]? manifest) == true && !ManifestMatches(manifest, wrapper)))
        {
            throw new ProtocolViolation("wrapper does not match its announcement");
        }

        // The bounds depend on the wrapper alone, so one beyond them is discarded under its real hash, blaming no peer.
        if (!TryMeasureRetainedProofs(wrapper, out bool hasRetainedProofs))
        {
            Discard(served.Hash, "retained proof work exceeds this node's bounds");
            return;
        }

        // A proof verified before costs nothing, but retained proofs still need verifying; any other takes from the sender's
        // verification budget, and one beyond it is left to another announcer, as no fault of the sender.
        bool verified = _proofCache.IsVerified(wrapper.Proof, wrapper.Deps);
        if (!verified || hasRetainedProofs)
        {
            lock (_lock)
            {
                // A hash fetched only for its proven statement, from a peer out of budget, that comes with another proof is
                // the peer's fault; any other refusal is not, and waits or goes to the next announcer.
                if (!verified && _fetches.TryGetValue(served.Hash, out Fetch? fetch) && fetch.Fetcher == peer && fetch.Exempted)
                {
                    CountFailure(peer, state.Budget);
                    return;
                }

                if (!CanVerify(state.Budget)) return;
                if (!TryTakeVerification(state.Budget))
                {
                    ProofWrapperMetrics.Record(ProofWrapperMetrics.VerificationDeferred);
                    deferred.Add(served.Hash);
                    return;
                }
            }
        }

        switch (CheckRetainedProofs(wrapper, served.Hash))
        {
            case RetainedProofs.Deferred:
                // A check yields only after verifying at least one proof, so its slot stays spent. Block work ends within
                // seconds, so the fetch is retried soon, a bounded number of times, rather than after a whole window.
                lock (_lock) _yieldedToBlockWork.Add(served.Hash);
                deferred.Add(served.Hash);
                return;
            case RetainedProofs.Failed:
                CountRetainedProofFailure(peer, state.Budget);
                return;
            case RetainedProofs.Refused:
                return;
        }

        if (!verified && !ProofWrapperCodec.VerifyProof(wrapper, _proofCache))
        {
            lock (_lock) CountFailure(peer, state.Budget);
            Discard(served.Hash, "wrapper proof does not verify");
            return;
        }

        ProofWrapperMetrics.Record(verified ? ProofWrapperMetrics.ProofReused : ProofWrapperMetrics.ProofVerified);
        state.Exchange(wrapper);
        // Only a proof this node verified itself, which became new coverage, earns a place in the reserved part of the caps.
        if (Accept(wrapper, peer, state, proofReused: verified) && !verified)
        {
            lock (_lock) state.Budget.Successes++;
        }
    }

    /// <summary>Measures a wrapper's retained proof work against <see cref="MaxRetainedProofGas"/> per transaction and
    /// <see cref="MaxRetainedProofGasPerWrapper"/> in all, refusing it, as a policy decision, once either is exceeded.</summary>
    /// <param name="hasRetainedProofs">Whether some proof frame keeps its proof, so verification work remains.</param>
    /// <returns>Whether the wrapper is within both bounds.</returns>
    private static bool TryMeasureRetainedProofs(ProofWrapper wrapper, out bool hasRetainedProofs)
    {
        hasRetainedProofs = false;
        ulong total = 0;
        foreach (MempoolTransaction transaction in wrapper.Transactions)
        {
            ulong retained = 0;
            foreach (TxFrame frame in transaction.Frames!)
            {
                if (!frame.IsProof || frame.IsProofStripped) continue;
                hasRetainedProofs = true;
                // Compared by subtraction, so that no limit, however large, wraps the sums past the bounds.
                if (frame.ExecutionGasLimit > MaxRetainedProofGas - retained || frame.ExecutionGasLimit > MaxRetainedProofGasPerWrapper - total)
                {
                    ProofWrapperMetrics.Record(ProofWrapperMetrics.RetainedProofsRefused);
                    return false;
                }

                retained += frame.ExecutionGasLimit;
                total += frame.ExecutionGasLimit;
            }
        }

        return true;
    }

    private enum RetainedProofs { Valid, Deferred, Failed, Refused }

    /// <summary>Checks a wrapper's retained precompile proofs before its aggregate, as EIP-8437 asks of cheap ones.</summary>
    /// <returns><see cref="RetainedProofs.Valid"/> when the aggregate may be verified next. A failed proof discards the wrapper,
    /// counted towards scoring; verification that yielded to this node's block work is deferred, and a verifier this node
    /// cannot run leaves the wrapper to another announcer.</returns>
    private RetainedProofs CheckRetainedProofs(ProofWrapper wrapper, in ValueHash256 hash)
    {
        // The stripped frames are marked proven only so that their siblings' proofs are checked here; the transactions are
        // dropped with the wrapper if its aggregate then fails.
        ProofWrapperCodec.MarkAggregated(wrapper);
        IReleaseSpec spec = _specProvider.GetSpec(new ForkActivation(_blockTree.Head?.Number ?? 0, _timestamper.UnixTime.Seconds));
        try
        {
            foreach (MempoolTransaction transaction in wrapper.Transactions)
            {
                if (FrameTxProofVerifier.VerifyProtocolVerifierClaims(transaction.Transaction, spec, _blockWorkInProgress, out bool preempted, out string? error)) continue;
                if (preempted) return RetainedProofs.Deferred;
                Discard(hash, $"retained proof of {transaction.Hash} failed: {error}");
                return RetainedProofs.Failed;
            }
        }
        catch (NativeLeanBackendException exception)
        {
            if (_logger.IsDebug) _logger.Debug($"Proof wrapper {hash} left to another announcer, its retained proofs cannot be verified here: {exception.Message}");
            return RetainedProofs.Refused;
        }

        return RetainedProofs.Valid;
    }

    /// <summary>Admits a verified wrapper's transactions, and holds and relays it unless a retained proof fails.</summary>
    /// <returns>Whether the wrapper was held and admitted at least one transaction, which credits its sender; a wrapper whose
    /// transactions only await cells may still be relayed.</returns>
    /// <param name="proofReused">Whether the proof was verified before, so the wrapper took no verification budget.</param>
    private bool Accept(ProofWrapper wrapper, IProofWrapperPeer peer, PeerState source, bool proofReused)
    {
        // The proof stands for its dependencies whatever the transactions' other proofs, so the transactions it admits
        // stay buildable even when the wrapper is discarded below.
        _proofCache.Remember(wrapper.Deps, wrapper.StatementHash, wrapper.Proof);
        ProofWrapperCodec.MarkAggregated(wrapper);

        int admitted = 0;
        int rejected = 0;
        int known = 0;
        int pending = 0;
        int skipped = 0;
        for (int i = 0; i < wrapper.Transactions.Length; i++)
        {
            MempoolTransaction transaction = wrapper.Transactions[i];
            (Admission admission, AcceptTxResult result) = Admit(transaction, wrapper.EncodingHashes[i], source);
            switch (admission)
            {
                case Admission.Admitted: admitted++; break;
                case Admission.Known: known++; break;
                // A blob-carrying transaction awaiting its cells is not admitted yet; EIP-8437 lets its wrapper circulate meanwhile.
                case Admission.Pending: pending++; break;
                case Admission.Skipped: skipped++; break;
                case Admission.Rejected when result == AcceptTxResult.FrameTxProofClaimDoesNotHold:
                    Discard(wrapper.Hash.ValueHash256, $"retained proof of {transaction.Hash} failed: {result}");
                    CountRetainedProofFailure(peer, source.Budget);
                    return false;
                // A local budget or policy refusal is no verdict on the transaction, so it counts as neither.
                case Admission.Rejected when result.IsLocalRefusal: skipped++; break;
                default: rejected++; break;
            }
        }

        ProofWrapperMetrics.Record(ProofWrapperMetrics.TxAdmitted, admitted);
        ProofWrapperMetrics.Record(ProofWrapperMetrics.TxKnown, known);
        ProofWrapperMetrics.Record(ProofWrapperMetrics.TxAwaitingCells, pending);
        ProofWrapperMetrics.Record(ProofWrapperMetrics.TxSkipped, skipped);
        ProofWrapperMetrics.Record(ProofWrapperMetrics.TxRejected, rejected);

        if (admitted == 0 && known == 0 && pending == 0)
        {
            // Skipped copies are no fault of the wrapper: it is left to the next announcer rather than discarded.
            if (skipped == 0) Discard(wrapper.Hash.ValueHash256, "no transaction of the wrapper is pending");
            return false;
        }

        // A proof verified before is free, and is not bound to one set of transactions: held and relayed without anything new,
        // it would let one proof carry unlimited wrappers past the verification budget.
        if (proofReused && admitted == 0 && pending == 0)
        {
            // Skipped copies are no fault of the wrapper, so a later announcer may still bring it.
            if (skipped == 0) Discard(wrapper.Hash.ValueHash256, "admits nothing new on a proof verified before");
            else Complete(wrapper.Hash.ValueHash256);
            return false;
        }

        // EIP-8437 counts distinct tx-ids already pending or newly admitted as eligible; one awaiting its cells counts as
        // neither, and its wrapper is reconsidered once sampling admits it.
        int eligible = admitted + known;
        bool relay = eligible > 0 && eligible >= rejected;
        bool held = Hold(wrapper);
        if (held && relay) AnnounceToAll(wrapper);
        else if (held && pending > 0) lock (_lock) _awaitingCells[wrapper.Hash.ValueHash256] = rejected;
        if (_logger.IsDebug)
            _logger.Debug($"Proof wrapper {wrapper.Hash} from {peer}: {wrapper.Transactions.Length} transactions, {admitted} admitted, {pending} awaiting cells, {known} known, {rejected} rejected{(held && relay ? ", relayed" : "")}");
        Complete(wrapper.Hash.ValueHash256);
        return held && admitted > 0;
    }

    /// <summary>How a covered transaction fared.</summary>
    private enum Admission
    {
        Admitted,
        Known,

        /// <summary>A blob-carrying transaction this wrapper sent to cell sampling.</summary>
        Pending,

        /// <summary>A blob-carrying copy the sparse blobpool did not take, for its quotas, the sender's state, or another copy
        /// it is sampling: neither admitted nor rejected.</summary>
        Skipped,
        Rejected,
    }

    /// <summary>Submits a covered transaction: to the pool, or, carrying blobs whose data the wrapper elides, to EIP-8070 cell
    /// sampling, which submits it once its blobs are available.</summary>
    /// <remarks>The wrapper's sender is not recorded as a cell provider: only cell announcements are. A copy whose blob
    /// metadata differs from the one awaiting cells is kept as the alternate while that one is sampled, so no peer can restart
    /// sampling; it is recorded once the recorded copy failed validation or expired.</remarks>
    private (Admission Admission, AcceptTxResult Result) Admit(MempoolTransaction transaction, in ValueHash256 encodingHash, PeerState source)
    {
        if (!transaction.CarriesBlobs)
        {
            AcceptTxResult submitted = _txPool.SubmitTx(transaction, TxHandlingOptions.None);
            return (submitted == AcceptTxResult.Accepted ? Admission.Admitted
                : submitted == AcceptTxResult.AlreadyKnown && IsPending(transaction) ? Admission.Known : Admission.Rejected, submitted);
        }

        // A blob copy this node cannot sample cannot be validated, so it counts against the wrapper.
        if (_sparseBlobPoolPeerRegistry is null || source.SparsePeer is not { } peer) return (Admission.Rejected, AcceptTxResult.Invalid);

        ValueHash256 txHash = transaction.Hash!.ValueHash256;
        bool recordedAlready = _sparseBlobPoolPeerRegistry.HasRecordedTransaction(txHash);
        if (recordedAlready && _sampledEncodings.TryGet(txHash, out ValueHash256 recorded) && recorded != encodingHash)
        {
            // Kept as the one alternate, the first; a later one cannot displace it.
            if (!_blobAlternates.TryGet(txHash, out _)) _blobAlternates.Set(txHash, new BlobAlternate(transaction, encodingHash, peer));
            return (Admission.Skipped, AcceptTxResult.Accepted);
        }

        // A copy still awaiting its cells is neither pending nor rejected.
        if (recordedAlready) return IsPending(transaction) ? (Admission.Known, AcceptTxResult.AlreadyKnown) : (Admission.Skipped, AcceptTxResult.Accepted);

        _sampledEncodings.Set(txHash, encodingHash);
        AcceptTxResult? result = _sparseBlobPoolPeerRegistry.RecordTransaction(peer, transaction);
        // A copy the pool already holds is pending, so it counts as known rather than rejected.
        if (result is { } value) return (value ? Admission.Admitted : value == AcceptTxResult.AlreadyKnown && IsPending(transaction) ? Admission.Known : Admission.Rejected, value);
        // Pending only when this wrapper started its sampling, which passed the pool's checks.
        return _sparseBlobPoolPeerRegistry.HasRecordedTransaction(txHash) ? (Admission.Pending, AcceptTxResult.Accepted) : (Admission.Skipped, AcceptTxResult.Accepted);
    }

    /// <summary>Whether the pool holds <paramref name="transaction"/>: its <c>AlreadyKnown</c> also answers for a hash it
    /// just rejected or saw included.</summary>
    private bool IsPending(MempoolTransaction transaction) => _txPool.TryGetPendingTransaction(transaction.Hash!.ValueHash256, out _);

    private bool Hold(ProofWrapper wrapper)
    {
        lock (_lock)
        {
            if (_held.ContainsKey(wrapper.Hash.ValueHash256)) return false;

            _held[wrapper.Hash.ValueHash256] = _heldOrder.AddLast(wrapper);
            _heldBytes += wrapper.Length;
            _heldProofBytes += wrapper.Proof.Length;
            _heldDigests[(wrapper.DepsHash, wrapper.TxsHash)] = _heldDigests.GetValueOrDefault((wrapper.DepsHash, wrapper.TxsHash)) + 1;
            foreach (Hash256 txHash in wrapper.Manifest)
            {
                _coveredTxs[txHash.ValueHash256] = _coveredTxs.GetValueOrDefault(txHash.ValueHash256) + 1;
            }

            for (int i = 0; i < wrapper.EncodedTransactions.Length; i++)
            {
                _encodings.Set(wrapper.EncodingHashes[i], wrapper.EncodedTransactions[i]);
            }

            while (_heldOrder.Count > MaxHeldWrappers || _heldBytes > MaxHeldBytes || _heldProofBytes > MaxHeldProofBytes) Release(_heldOrder.First!.Value);
            return _held.ContainsKey(wrapper.Hash.ValueHash256);
        }
    }

    private void Release(ProofWrapper wrapper)
    {
        if (!_held.Remove(wrapper.Hash.ValueHash256, out WrapperNode? node)) return;

        _awaitingCells.Remove(wrapper.Hash.ValueHash256);
        _heldOrder.Remove(node);
        _heldBytes -= wrapper.Length;
        _heldProofBytes -= wrapper.Proof.Length;
        Decrement(_heldDigests, (wrapper.DepsHash, wrapper.TxsHash));
        foreach (Hash256 txHash in wrapper.Manifest) Decrement(_coveredTxs, txHash.ValueHash256);
    }

    private static void Decrement<TKey>(Dictionary<TKey, int> counts, TKey key) where TKey : notnull
    {
        if (counts.TryGetValue(key, out int count) && count > 1) counts[key] = count - 1;
        else counts.Remove(key);
    }

    private void AnnounceToAll(ProofWrapper wrapper)
    {
        foreach ((IProofWrapperPeer peer, PeerState state) in _peers) AnnounceTo(peer, state, [wrapper]);
    }

    /// <summary>Announces the wrappers that add coverage for <paramref name="peer"/>: neither exchanged with it already nor
    /// covering only transactions wrappers exchanged with it cover.</summary>
    private static void AnnounceTo(IProofWrapperPeer peer, PeerState state, List<ProofWrapper> wrappers)
    {
        List<WrapperAnnouncement> announcements = [];
        foreach (ProofWrapper wrapper in wrappers)
        {
            if (state.Exchanged.Get(wrapper.Hash.ValueHash256) || state.Covers(wrapper)) continue;
            state.AnnouncedTo.Set(wrapper.Hash.ValueHash256);
            state.Exchanged.Set(wrapper.Hash.ValueHash256);
            state.Cover(wrapper);
            announcements.Add(new WrapperAnnouncement(wrapper.Length, wrapper.Hash.ValueHash256, wrapper.DepsHash, wrapper.TxsHash, wrapper.Flags));
        }

        if (announcements.Count == 0) return;

        ProofWrapperMetrics.Record(ProofWrapperMetrics.Announced, announcements.Count);
        announcements.Sort(static (left, right) => left.Hash.CompareTo(right.Hash));
        for (int offset = 0; offset < announcements.Count; offset += Eth75Protocol.MaxAnnouncedWrappers)
        {
            peer.Announce(announcements.GetRange(offset, Math.Min(Eth75Protocol.MaxAnnouncedWrappers, announcements.Count - offset)));
        }
    }

    private void Complete(in ValueHash256 hash)
    {
        lock (_lock) RemoveFetch(hash);
    }

    private void Discard(in ValueHash256 hash, string reason)
    {
        ProofWrapperMetrics.Record(ProofWrapperMetrics.Discarded);
        if (_logger.IsDebug) _logger.Debug($"Discarded proof wrapper {hash}: {reason}");
        _discarded.Set(hash);
        Complete(hash);
    }

    private byte[]? ResolveEncoding(ValueHash256 encodingHash) => _encodings.TryGet(encodingHash);

    private bool AllCovered(ValueHash256[] txHashes)
    {
        lock (_lock)
        {
            foreach (ValueHash256 txHash in txHashes)
            {
                if (!_coveredTxs.ContainsKey(txHash)) return false;
            }
        }

        return true;
    }

    private bool CoversPending(ProofWrapper wrapper)
    {
        foreach (Hash256 txHash in wrapper.Manifest)
        {
            if (_txPool.TryGetPendingTransaction(txHash.ValueHash256, out _)) return true;
        }

        return false;
    }

    /// <summary>EIP-8437's manifest checks on arrival: nonempty, strictly ascending, smaller than the announced wrapper, and
    /// hashing to the announced <c>txs-hash</c>.</summary>
    private static bool IsValidManifest(ValueHash256[] txHashes, in WrapperAnnouncement announcement)
    {
        if (txHashes.Length == 0 || Serialization.Rlp.Rlp.LengthOfSequence(txHashes.Length * Serialization.Rlp.Rlp.LengthOfKeccakRlp) >= announcement.Length)
            return false;

        KeccakHash hash = KeccakHash.Create();
        for (int i = 0; i < txHashes.Length; i++)
        {
            if (i > 0 && txHashes[i - 1].CompareTo(txHashes[i]) >= 0) return false;
            hash.Update(txHashes[i].Bytes);
        }

        return hash.GenerateValueHash() == announcement.TxsHash;
    }

    private static bool ManifestMatches(ValueHash256[] manifest, ProofWrapper wrapper)
    {
        if (manifest.Length != wrapper.Manifest.Length) return false;
        for (int i = 0; i < manifest.Length; i++)
        {
            if (manifest[i] != wrapper.Manifest[i].ValueHash256) return false;
        }

        return true;
    }

    /// <summary>Checks that a response holds requested hashes in request order without repeats.</summary>
    private static IEnumerable<T> Match<T>(IReadOnlyList<T> served, List<ValueHash256> requested, Func<T, ValueHash256> hashOf)
    {
        int position = 0;
        foreach (T item in served)
        {
            ValueHash256 hash = hashOf(item);
            while (position < requested.Count && requested[position] != hash) position++;
            if (position == requested.Count) throw new ProtocolViolation("response is unrequested, repeated or out of order");
            position++;
            yield return item;
        }
    }

    private void OnNewPending(object? sender, TxEventArgs args)
    {
        Transaction tx = args.Transaction;
        if (tx.Type != TxType.FrameTx) return;

        ReconsiderAwaitingCells(tx);
        if (FrameTxValidation.HasStrippedProof(tx)) return;

        // A complete transaction normalizes to the encoding a compact response refers to.
        if (ProofWrapperCodec.Normalize(new MempoolTransaction(tx, args.NetworkWrapper)) is { } encoding) _encodings.Set(ProofWrapperCodec.EncodingHash(encoding), encoding);
    }

    /// <summary>Announces held wrappers that waited only on cell sampling once one of their transactions is admitted and the
    /// eligible ones are no fewer than those the wrapper had rejected.</summary>
    private void ReconsiderAwaitingCells(Transaction admitted)
    {
        if (!admitted.CarriesBlobs) return;

        List<ProofWrapper> ready = [];
        lock (_lock)
        {
            if (_awaitingCells.Count == 0) return;
            foreach ((ValueHash256 hash, int rejected) in _awaitingCells)
            {
                if (!_held.TryGetValue(hash, out WrapperNode? node) || Array.IndexOf(node.Value.Manifest, admitted.Hash) < 0) continue;
                int eligible = 0;
                foreach (Hash256 txHash in node.Value.Manifest)
                {
                    if (txHash == admitted.Hash || _txPool.TryGetPendingTransaction(txHash.ValueHash256, out _)) eligible++;
                }

                if (eligible >= rejected) ready.Add(node.Value);
            }

            foreach (ProofWrapper wrapper in ready) _awaitingCells.Remove(wrapper.Hash.ValueHash256);
        }

        foreach (ProofWrapper wrapper in ready) AnnounceToAll(wrapper);
    }

    private void OnBlockAddedToMain(object? sender, BlockReplacementEventArgs args)
    {
        Block block = args.Block;
        if (block.DependencyProof is not { Length: > 0 } proof) return;

        // The block was validated, so its proof stands for its stripped proof frames: a reorg returning its transactions
        // to the pool can then still build and re-aggregate them.
        Task.Run(() => RememberBlockProof(block, proof));
    }

    internal void RememberBlockProof(Block block, byte[] proof)
    {
        List<AggregatedDependency> deps = AggregatedDependencyProof.StrippedDependencies(block.Transactions);
        if (deps.Count != 0) _proofCache.Remember(deps, Eip8288Dependencies.ComputeDepsHash(deps), proof);
    }

    /// <summary>Runs every aggregation interval: fetches that waited on a spent verification window are scheduled again once
    /// it rolls, and pending transactions are aggregated.</summary>
    internal void Tick()
    {
        UpdateGauges();
        if (!_peers.IsEmpty) _ = Schedule();
        StartAggregation();
    }

    private void StartAggregation()
    {
        if (_peers.IsEmpty || !IsActive || Interlocked.Exchange(ref _aggregating, 1) == 1) return;

        Task.Run(() =>
        {
            try
            {
                Prune();
                if (Aggregate() is { } wrapper) AddLocal(wrapper);
            }
            catch (Exception exception)
            {
                if (_logger.IsDebug) _logger.Debug($"Mempool aggregation failed: {exception.Message}");
            }
            finally
            {
                Volatile.Write(ref _aggregating, 0);
            }
        });
    }

    /// <summary>Releases held wrappers none of whose transactions are pending any more, keeps the proofs of the rest
    /// remembered for block building, and records the alternate of each blob-carrying transaction whose recorded copy the
    /// sparse blobpool no longer holds, because its validation failed or it expired.</summary>
    internal void Prune()
    {
        RecordAlternates();

        List<ProofWrapper> held;
        lock (_lock) held = [.. _heldOrder];

        foreach (ProofWrapper wrapper in held)
        {
            if (CoversPending(wrapper))
            {
                _proofCache.Remember(wrapper.Deps, wrapper.StatementHash, wrapper.Proof);
                continue;
            }

            lock (_lock) Release(wrapper);
        }
    }

    /// <summary>Aggregates pending frame transactions no held wrapper covers, blob-carrying ones included, into one wrapper.</summary>
    /// <remarks>A complete transaction contributes its leanSPHINCS proofs; one known only from a wrapper or a reorged block,
    /// which a held wrapper no longer covers, is re-aggregated from the proofs that cover it, and is left out when none does. A
    /// blob-carrying transaction enters in EIP-8070's elided form, as <see cref="ProofWrapperCodec.Normalize"/> requires.</remarks>
    /// <returns>The wrapper, or <see langword="null"/> when there is nothing to aggregate.</returns>
    internal ProofWrapper? Aggregate()
    {
        List<(MempoolTransaction Tx, byte[] Encoding)> chosen = [];
        List<Transaction> complete = [];
        List<AggregatedDependency> unwitnessed = [];
        int length = 0;
        foreach (MempoolTransaction tx in AggregationCandidates())
        {
            if (chosen.Count == MaxProducedTransactions) break;
            if (tx.Type != TxType.FrameTx || IsCovered(tx.Hash!) || ProofWrapperCodec.Normalize(tx) is not { } encoding) continue;

            bool aggregated = FrameTxValidation.HasStrippedProof(tx.Transaction);
            List<AggregatedDependency> deps = ProofWrapperCodec.AggregatedDependencies(tx.Transaction);
            if (aggregated && !_proofCache.HasProvenAll(deps)) continue;

            int added = Serialization.Rlp.Rlp.LengthOf(encoding);
            // The proof's bound is kept free, so the wrapper stays within MAX_WRAPPER_BYTES.
            if (length + added > ProofWrapperCodec.MaxWrapperBytes - Eip8288Constants.MaxDependencyProofBytes - 64 * 1024) continue;
            length += added;
            chosen.Add((tx, encoding));
            if (aggregated) unwitnessed.AddRange(deps);
            else complete.Add(tx.Transaction);
        }

        if (chosen.Count == 0) return null;

        List<AggregatedDependency> witnessedDeps = AggregatedDependencyProof.Strippable(complete, out List<ReadOnlyMemory<byte>> witnesses);

        List<AggregatedDependency> canonical = Eip8288Dependencies.Canonicalize([.. witnessedDeps, .. unwitnessed]);
        List<RecursiveProofInput> covering = [];
        if (unwitnessed.Count != 0)
        {
            // The statements covering them may have been evicted since they were chosen; the next round retries.
            if (_proofCache.FindProvenCover(unwitnessed) is not { } statements) return null;
            foreach (DependencyProofCache.Statement statement in statements) covering.Add(new RecursiveProofInput(statement.Deps, statement.Proof));
        }

        byte[] proof = DependencyProofAggregator.Prove(DependencyProofAggregator.Combine(witnessedDeps, witnesses, canonical, [.. covering]),
            _proofCache, _shutdown.Token);

        chosen.Sort(static (left, right) => left.Tx.Hash!.CompareTo(right.Tx.Hash!));
        byte[][] encodings = new byte[chosen.Count][];
        MempoolTransaction[] transactions = new MempoolTransaction[chosen.Count];
        for (int i = 0; i < chosen.Count; i++) (transactions[i], encodings[i]) = chosen[i];
        return ProofWrapperCodec.Create(encodings, transactions, canonical, proof);
    }

    /// <summary>The uncovered pending frame transactions, the blob pool's included, highest effective tip at the head's base
    /// fee first, as block production picks them; a blob pool light record is read in full, without blob data, only once it is
    /// reached.</summary>
    /// <remarks>Only transactions executable soon are candidates, as proving the rest would be wasted (ethereum/EIPs#12628):
    /// a transaction whose fee cap stays under the base fee after two blocks of the steepest EIP-1559 decrease, or whose fees
    /// cannot cover its blob gas at the blob base fee after two blocks without blobs, cannot be included soon, nor can an
    /// account-nonce transaction after a nonce gap or after such a transaction. An EIP-8250 keyed transaction is judged alone.</remarks>
    private IEnumerable<MempoolTransaction> AggregationCandidates()
    {
        BlockHeader? head = _blockTree.Head?.Header;
        UInt256 baseFee = head?.BaseFeePerGas ?? UInt256.Zero;
        UInt256 feeFloor = baseFee * 49 / 64;
        UInt256 blobFeeFloor = BlobFeeFloor(head);
        List<(MempoolTransaction Tx, bool Light, bool Payable, UInt256 Tip)> candidates = [];
        void AddExecutable(Address sender, MempoolTransaction[] senderTxs, bool light)
        {
            if (!Array.Exists(senderTxs, static tx => tx.Type == TxType.FrameTx)) return;
            ulong? nextNonce = null;
            bool blocked = false;
            foreach (MempoolTransaction tx in senderTxs)
            {
                bool priced = tx.MaxFeePerGas >= feeFloor && tx.Transaction.CanPayForBlobGas(blobFeeFloor);
                if (KeyedNonceManager.UsesKeyedNonce(tx.Transaction))
                {
                    if (!priced) continue;
                }
                else
                {
                    nextNonce ??= _txPool.GetLatestPendingNonce(sender);
                    blocked |= !priced || tx.Nonce >= nextNonce;
                    if (blocked) continue;
                }

                if (tx.Type != TxType.FrameTx || IsCovered(tx.Hash!)) continue;
                bool payable = tx.Transaction.TryCalculatePremiumPerGas(baseFee, out UInt256 tip);
                candidates.Add((tx, light, payable, tip));
            }
        }

        foreach ((AddressAsKey sender, MempoolTransaction[] senderTxs) in _txPool.GetPendingTransactionsBySender()) AddExecutable(sender, senderTxs, light: false);
        foreach ((AddressAsKey sender, MempoolTransaction[] senderTxs) in _txPool.GetPendingLightBlobTransactionsBySender()) AddExecutable(sender, senderTxs, light: true);

        candidates.Sort(static (left, right) =>
            right.Payable.CompareTo(left.Payable) is var byPayable and not 0 ? byPayable
            : right.Tip.CompareTo(left.Tip) is var byTip and not 0 ? byTip
            : right.Tx.MaxFeePerGas.CompareTo(left.Tx.MaxFeePerGas));
        foreach ((MempoolTransaction tx, bool light, _, _) in candidates)
        {
            if (!light) yield return tx;
            else if (_txPool.TryGetPendingTransactionWithoutBlobs(tx.Hash!.ValueHash256, out MempoolTransaction? full)) yield return full;
        }
    }

    /// <summary>The head's blob base fee after two blocks without blobs, each lowering the excess blob gas by the target;
    /// zero before EIP-4844.</summary>
    private UInt256 BlobFeeFloor(BlockHeader? head)
    {
        if (head?.ExcessBlobGas is not { } excess) return UInt256.Zero;
        IReleaseSpec spec = _specProvider.GetSpec(head);
        if (!spec.IsEip4844Enabled) return UInt256.Zero;
        ulong decrease = 2 * spec.GasCosts.TargetBlobGasPerBlock;
        return BlobGasCalculator.TryCalculateFeePerBlobGas(excess > decrease ? excess - decrease : 0, spec.BlobBaseFeeUpdateFraction,
            out UInt256 floor) ? floor : UInt256.MaxValue;
    }

    private void RecordAlternates()
    {
        if (_sparseBlobPoolPeerRegistry is null) return;
        foreach (KeyValuePair<ValueHash256, BlobAlternate> entry in _blobAlternates.ToArray())
        {
            if (_sparseBlobPoolPeerRegistry.HasRecordedTransaction(entry.Key) || !_blobAlternates.Delete(entry.Key)) continue;
            BlobAlternate alternate = entry.Value;
            _sampledEncodings.Set(entry.Key, alternate.EncodingHash);
            _sparseBlobPoolPeerRegistry.RecordTransaction(alternate.Peer, alternate.Transaction);
        }
    }

    private void UpdateGauges()
    {
        Metrics.ProofWrapperPeers = _peers.Count;
        lock (_lock)
        {
            Metrics.ProofWrapperHeld = _held.Count;
            Metrics.ProofWrapperHeldBytes = _heldBytes;
            Metrics.ProofWrapperFetches = _fetches.Count;
        }
    }

    private bool IsCovered(Hash256 txHash)
    {
        lock (_lock) return _coveredTxs.ContainsKey(txHash.ValueHash256);
    }

    public void Dispose()
    {
        if (!_enabled) return;

        _timer?.Dispose();
        // Cancelled, not disposed: fetch and aggregate work still in flight reads its token.
        _shutdown.Cancel();
        _txPool.NewPending -= OnNewPending;
        _blockTree.BlockAddedToMain -= OnBlockAddedToMain;
    }

    /// <summary>Aggregate transaction encodings by encoding hash, least recently used first out, bounded by their bytes.</summary>
    internal sealed class EncodingCache(long maxBytes)
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<ValueHash256, EncodingNode> _entries = [];
        private readonly LinkedList<(ValueHash256 Hash, byte[] Encoding)> _order = [];
        private long _bytes;

        public void Set(in ValueHash256 hash, byte[] encoding)
        {
            if (encoding.Length > maxBytes) return;
            lock (_lock)
            {
                if (_entries.TryGetValue(hash, out EncodingNode? node))
                {
                    _order.Remove(node);
                    _order.AddLast(node);
                    return;
                }

                _entries[hash] = _order.AddLast((hash, encoding));
                _bytes += encoding.Length;
                while (_bytes > maxBytes) RemoveCore(_order.First!.Value.Hash);
            }
        }

        public byte[]? TryGet(in ValueHash256 hash)
        {
            lock (_lock) return _entries.TryGetValue(hash, out EncodingNode? node) ? node.Value.Encoding : null;
        }

        public void Remove(in ValueHash256 hash)
        {
            lock (_lock) RemoveCore(hash);
        }

        internal long Bytes
        {
            get
            {
                lock (_lock) return _bytes;
            }
        }

        private void RemoveCore(in ValueHash256 hash)
        {
            if (!_entries.Remove(hash, out EncodingNode? node)) return;
            _order.Remove(node);
            _bytes -= node.Value.Encoding.Length;
        }
    }

    /// <summary>The fetch and verification budget of one node, shared by its connections and kept across reconnections.</summary>
    /// <remarks>Guarded by the relay's lock.</remarks>
    private sealed class NodeBudget
    {
        public int Requests;
        public int Failures;
        /// <summary>Fetches the node opened outside the pool, and from it.</summary>
        public int Opened;
        public int PooledOpened;
        public int Verifications;

        /// <summary>Retained proofs refuted under <see cref="RetainedProofContext"/>, the verification rules and head.</summary>
        public int RetainedProofFailures;
        public (IReleaseSpec, Hash256?)? RetainedProofContext;

        /// <summary>Valid proofs the node served that this node verified and kept as new coverage, halved with each window that
        /// passes, which admit it to the reserved part of the global caps.</summary>
        /// <remarks>A node with a record of several outlasts an idle window; one success lapses with its window.</remarks>
        public int Successes;
        private long _windowStart;

        /// <summary>Bytes this node may still serve the node, and when it last requested, in timestamp ticks.</summary>
        public double ServeAllowance;
        public long ServeRequestedAt;

        /// <summary>Starts a new verification window once the current one has passed.</summary>
        public void Roll(long now, long window)
        {
            long elapsed = now - _windowStart;
            if (elapsed < window) return;
            long windows = elapsed / window;
            _windowStart = now;
            Verifications = 0;
            Successes = windows >= 31 ? 0 : Successes >> (int)windows;
        }
    }

    /// <summary>A blob-carrying transaction from a verified wrapper, waiting for the recorded copy of it to give way.</summary>
    private sealed record BlobAlternate(MempoolTransaction Transaction, ValueHash256 EncodingHash, ISparseBlobPoolPeer Peer);

    /// <summary>A wanted wrapper: the peers that announced it, and the one it is being fetched from, if any.</summary>
    private sealed class Fetch(IProofWrapperPeer announcer, NodeBudget opener, bool pooled)
    {
        public List<IProofWrapperPeer> Announcers { get; } = [announcer];

        /// <summary>The peer whose announcement opened the fetch, which it counts against.</summary>
        public NodeBudget Opener { get; } = opener;

        /// <summary>Whether its opener had no proven record, so it counts against the shared pool.</summary>
        public bool Pooled { get; } = pooled;
        public IProofWrapperPeer? Fetcher { get; set; }

        /// <summary>Whether it is being fetched from a peer out of verification budget, for its proven statement only.</summary>
        public bool Exempted { get; set; }

        /// <summary>When the fetch was last deferred, by the spent global verification budget or by block work, in timestamp
        /// ticks; it is scheduled again a verification window after it.</summary>
        public long DeferredAt { get; set; }

        /// <summary>How often its retained proof checks yielded to block work.</summary>
        public int BlockWorkYields { get; set; }
    }

    /// <summary>What one connection has exchanged: bounded records, so old entries may be forgotten.</summary>
    private sealed class PeerState(NodeBudget budget)
    {
        public NodeBudget Budget { get; } = budget;

        /// <summary>The connection as EIP-8070 cell sampling knows it, for blob-carrying transactions it delivers.</summary>
        public ISparseBlobPoolPeer? SparsePeer { get; init; }

        public LruCache<ValueHash256, WrapperAnnouncement> Announced { get; } = new(PeerRecordCapacity, "announced proof wrappers");
        public LruKeyCache<ValueHash256> AnnouncedTo { get; } = new(PeerRecordCapacity, "proof wrappers announced to a peer");
        public LruKeyCache<ValueHash256> Exchanged { get; } = new(PeerRecordCapacity, "proof wrappers exchanged with a peer");
        public LruKeyCache<ValueHash256> CoveredTxs { get; } = new(PeerTransactionCapacity, "transactions a peer's wrappers cover");
        public LruKeyCache<ValueHash256> Encodings { get; } = new(PeerTransactionCapacity, "transaction encodings a peer holds");

        /// <summary>Records a validated wrapper both sides know, whose transaction encodings the peer then holds.</summary>
        public void Exchange(ProofWrapper wrapper)
        {
            Exchanged.Set(wrapper.Hash.ValueHash256);
            Cover(wrapper);
            foreach (ValueHash256 encodingHash in wrapper.EncodingHashes) Encodings.Set(encodingHash);
        }

        public void Cover(ProofWrapper wrapper)
        {
            foreach (Hash256 txHash in wrapper.Manifest) CoveredTxs.Set(txHash.ValueHash256);
        }

        public bool Covers(ProofWrapper wrapper)
        {
            foreach (Hash256 txHash in wrapper.Manifest)
            {
                if (!CoveredTxs.Get(txHash.ValueHash256)) return false;
            }

            return true;
        }
    }

    /// <summary>A response or wrapper its sender is at fault for, which warrants disconnection.</summary>
    private sealed class ProtocolViolation(string message) : Exception(message);
}
