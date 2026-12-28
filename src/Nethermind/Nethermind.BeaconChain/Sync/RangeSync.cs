// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using ILogger = Nethermind.Logging.ILogger;

namespace Nethermind.BeaconChain.Sync;

/// <summary>Downloads blocks above an anchor with beacon_blocks_by_range, yielding parent-linked blocks in import order.</summary>
/// <remarks>
/// Within a batch every block must link to its predecessor. A new batch normally extends the tip. If peers corroborate a signed
/// block extending the tip's parent instead, yield that competing branch for import and fork choice.
/// Retry from the slot after the last yielded block, recovering false empty replies; repeated failures halve batches down to one slot.
/// Blob blocks fetch sampled columns from custodians before yielding, separately for Fulu and Gloas response shapes.
/// Gloas sidecars verify against their named block's bid. Failed fetches penalize peers but still yield blocks;
/// availability gates defer missing data, and the tip advances only on successful import.
/// No columns are requested before <see cref="DataAvailabilityBoundary"/> (fulu/fork-choice.md is_data_available).
/// </remarks>
/// <param name="clock">The wall clock shared with the importer's availability gate so both use the same window.</param>
public class RangeSync(IBeaconPeerManager peerPool, ILogManager logManager, DataColumnSidecarPool sidecarPool, BeaconChainSpec spec, SlotClock clock, BeaconDiscovery? discovery = null)
{
    /// <summary>Half-epoch batches avoid response rate limits, timeouts and exhaustion of scarce peers' failure budgets.</summary>
    public const ulong DefaultBatchSize = 16;

    private const int FailuresBeforeBatchShrink = 3;

    private const int MaxByRootColumnPeers = 3;

    private const int MaxColumnPeersPerBatch = 8;

    /// <summary>The fewest columns one peer is asked for in a batch, so a small sample still spreads over several custodians rather than one supernode.</summary>
    private const int MinColumnsPerPeer = 2;

    private const int MaxColumnRounds = 3;

    /// <summary>No further column round starts once a batch has spent this long on columns; the importer fetches what is left by root.</summary>
    private static readonly TimeSpan ColumnBatchBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger = logManager.GetClassLogger<RangeSync>();

    private readonly INodeColumnCustodySource _custodySource = new DiscoveryNodeCustodySource(discovery);

    /// <summary>The wall slot of a peer's first block that missed an anchor, kept across rounds; see <see cref="CountAnchorMismatches"/>.</summary>
    private AnchorMiss? _firstAnchorMiss;

    /// <summary>Verifies a block against cached proposer keys; null means its signature cannot yet be judged.</summary>
    internal Func<ForkedSignedBeaconBlock, Task<bool?>>? VerifyBlockSignature { get; set; }

    private sealed record AnchorMiss(Hash256 Anchor, string PeerId, ulong Since);

    /// <summary>The anchor a run restarts from when its first block does not link to the unverified anchor it was given; <paramref name="Rejected"/> runs when that happens.</summary>
    /// <param name="RequiredMismatches">The distinct peers whose first block must miss the given anchor before the run restarts here; a miss persisting for an epoch counts again.</param>
    public sealed record AnchorFallback(Hash256 Root, ulong Slot, Action Rejected, int RequiredMismatches = 1);

    /// <summary>Streams linked blocks after <paramref name="anchorSlot"/> until the moving target is reached; callers restart as it advances.</summary>
    /// <param name="anchorRoot">The required parent root of the first yielded block.</param>
    /// <param name="anchorSlot">The anchor block's slot.</param>
    /// <param name="targetHeadSlot">Re-evaluated each batch.</param>
    /// <param name="fallback">Unverified-anchor fallback: before any block links, a mismatch restarts here without penalizing its peer.</param>
    /// <param name="batchSource">Receives the serving peer before yielding its blocks.</param>
    /// <param name="beforeRetry">Flushes yielded blocks for verification before retrying a failed reply.</param>
    /// <param name="superseded">Round generation checked before reply attribution while request cancellation propagates asynchronously.</param>
    public async IAsyncEnumerable<ForkedSignedBeaconBlock> Run(
        Hash256 anchorRoot,
        ulong anchorSlot,
        Func<ulong> targetHeadSlot,
        [EnumeratorCancellation] CancellationToken token,
        AnchorFallback? fallback = null,
        Action<IBeaconSyncPeer>? batchSource = null,
        Func<CancellationToken, Task>? beforeRetry = null,
        CancellationToken superseded = default)
    {
        Hash256 lastRoot = anchorRoot;
        Hash256? lastParentRoot = null;
        ulong lastSlot = anchorSlot;
        ulong nextSlot = anchorSlot + 1;
        // The peer that supplied lastRoot; null while lastRoot is the anchor.
        string? lastSupplier = null;
        ulong batchSize = DefaultBatchSize;
        int peerCursor = 0;
        int consecutiveFailures = 0;
        // Peers whose empty answer the next batch contradicted, left out for the rest of the round.
        HashSet<string> behindTheirWord = [];
        // Peers whose empty answers skipped slots after the last verified block, until a batch links past them.
        HashSet<string>? skippedOnWordOf = null;
        // Peers whose first block after the slots they vouched for missed the unverified anchor, by id.
        HashSet<string>? anchorMisses = null;
        Dictionary<string, (IBeaconSyncPeer Peer, Hash256 Parent, ulong Start)> omittedParents = [];
        // The peers whose misses abandoned the anchor, each charged if it later serves the chain from the fallback through that anchor.
        (HashSet<string> PeerIds, Hash256 Root, ulong Slot)? abandonedOnWordOf = null;

        while (!token.IsCancellationRequested && nextSlot <= targetHeadSlot())
        {
            ulong target = targetHeadSlot();
            // BeaconBlocksByRange: linkage checks skipped slots before the earliest retained block.
            IReadOnlyList<IBeaconSyncPeer> offered = ServingFrom(peerPool.GetBestPeers(nextSlot), nextSlot, target, nearestFallback: true);
            IReadOnlyList<IBeaconSyncPeer> peers = offered;
            if (behindTheirWord.Count > 0)
            {
                List<IBeaconSyncPeer> eligible = [];
                foreach (IBeaconSyncPeer candidate in offered)
                {
                    if (!behindTheirWord.Contains(candidate.Id)) eligible.Add(candidate);
                }
                peers = eligible;
            }
            if (peers.Count == 0)
            {
                // Only contradicted peers remain, so the next round asks them again.
                if (offered.Count > 0)
                {
                    if (_logger.IsDebug) _logger.Debug($"Every beacon chain peer offered for slot {nextSlot} answered empty slots that held blocks; ending the range sync round");
                    yield break;
                }

                if (_logger.IsDebug) _logger.Debug($"No beacon chain peers with head at or past slot {nextSlot} and earliest available slot at or before {target}; waiting");
                // phase0/p2p-interface.md Status: a peer's last status can predate blocks it holds, so it is asked again rather than at the periodic refresh.
                // The wall slot alone is no such evidence: its block may simply not be out yet.
                if (nextSlot < target)
                {
                    peerPool.RefreshStatusesBelow(nextSlot, $"range sync waits for slot {nextSlot}, behind wall slot {target}, and no peer's status reaches it");
                }

                if (beforeRetry is not null)
                {
                    await beforeRetry(token);
                }
                await Task.Delay(RetryDelay, token);
                continue;
            }

            IBeaconSyncPeer peer = peers[peerCursor++ % peers.Count];
            // A peer may answer ResourceUnavailable below its earliest slot (phase0/p2p-interface.md); slots under it are taken as empty and block linkage still checks that.
            ulong from = Math.Max(nextSlot, peer.EarliestAvailableSlot);
            ulong count = Math.Min(batchSize, target - from + 1);
            (IReadOnlyList<ForkedSignedBeaconBlock> Blocks, Hash256[] Roots, bool Linked)? batch;
            try
            {
                batch = await FetchAndVerifyBatchAsync(peer, from, count, lastRoot, lastParentRoot, fallback is not null || skippedOnWordOf is not null || from != lastSlot + 1 || lastSupplier != peer.Id, token, superseded);
            }
            catch (PeerRequestBudgetExhaustedException e)
            {
                // Our own pacing says nothing about the peer or the chain, so the position, failure count and batch size stay.
                if (_logger.IsDebug) _logger.Debug($"Blocks [{from}, {from + count}) by range not requested: {e.Message}; retrying");
                if (beforeRetry is not null)
                {
                    await beforeRetry(token);
                }
                await Task.Delay(RetryDelay, token);
                continue;
            }

            if (batch is { Linked: false } alternative && (fallback is not null || alternative.Blocks[0].ParentRoot == lastParentRoot))
            {
                bool? signed = VerifyBlockSignature is { } verify ? await verify(alternative.Blocks[0]) : null;
                superseded.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (signed != true)
                {
                    if (signed == false)
                        peer.ReportFailure(PeerFailureReason.ProtocolViolation, "The block offered against the range anchor has an invalid proposer signature");
                    batch = null;
                }
                else if (alternative.Blocks[0].ParentRoot == lastParentRoot)
                {
                    // A skipped orphan leaves the next canonical block linked to a parent we already yielded or started from.
                    batch = CountAnchorMismatches(anchorMisses ??= [], lastRoot, peer.Id, target) >= 2
                        ? (alternative.Blocks, alternative.Roots, true)
                        : null;
                }
            }
            // Another peer's empty answer is contradicted before an unverified anchor is doubted; the answering peer's own may mean the anchor is off its chain.
            if (batch is { Linked: false } && skippedOnWordOf is { } behind && (fallback is null || behind.Count > 1 || !behind.Contains(peer.Id)))
            {
                if (_logger.IsDebug) _logger.Debug($"Blocks from slot {lastSlot + 1} exist although peers answered them empty; asking another peer");
                behindTheirWord.UnionWith(behind);
                skippedOnWordOf = null;
                nextSlot = lastSlot + 1;
                continue;
            }

            if (batch is { Linked: false } && fallback is not null && (skippedOnWordOf is not null || from == lastSlot + 1))
            {
                omittedParents[peer.Id] = (peer, batch.Value.Blocks[0].ParentRoot, from);
            }

            if (batch is { Linked: false } && fallback is not null && (skippedOnWordOf is not null || from == lastSlot + 1)
                && CountAnchorMismatches(anchorMisses ??= [], lastRoot, peer.Id, target) >= fallback.RequiredMismatches)
            {
                // The first block names another parent: the unverified anchor is off the peers' chain, not the peer at fault.
                abandonedOnWordOf = ([.. anchorMisses], lastRoot, lastSlot);
                lastRoot = fallback.Root;
                lastParentRoot = null;
                lastSlot = fallback.Slot;
                lastSupplier = null;
                nextSlot = lastSlot + 1;
                fallback.Rejected();
                fallback = null;
                skippedOnWordOf = null;
                continue;
            }

            if (batch is null or { Linked: false })
            {
                consecutiveFailures++;
                if (consecutiveFailures % FailuresBeforeBatchShrink == 0 && batchSize > 1)
                {
                    batchSize = Math.Max(1, batchSize / 2);
                    if (_logger.IsDebug) _logger.Debug($"Shrinking range sync batch size to {batchSize} after repeated failures");
                }

                // Restart from the slot after the last verified block: a linkage failure may stem
                // from an earlier batch that falsely came back empty.
                nextSlot = lastSlot + 1;
                skippedOnWordOf = null;
                if (beforeRetry is not null)
                {
                    await beforeRetry(token);
                }
                await Task.Delay(RetryDelay, token);
                continue;
            }

            if (batch.Value.Blocks.Count > 0)
            {
                consecutiveFailures = 0;
                fallback = null;
                anchorMisses = null;
                skippedOnWordOf = null;
                if (batchSize != DefaultBatchSize && _logger.IsDebug) _logger.Debug($"Restoring range sync batch size to {DefaultBatchSize} from {batchSize} after a served batch");
                batchSize = DefaultBatchSize;
            }
            else
            {
                // Linkage of the next reply must corroborate skipped slots, regardless of the advertised head.
                (skippedOnWordOf ??= []).Add(peer.Id);
            }

            await FetchColumnsForBatchAsync(batch.Value.Blocks, batch.Value.Roots, token);
            await FetchGloasColumnsForBatchAsync(batch.Value.Blocks, batch.Value.Roots, token);
            batchSource?.Invoke(peer);
            for (int blockIndex = 0; blockIndex < batch.Value.Blocks.Count; blockIndex++)
            {
                ForkedSignedBeaconBlock block = batch.Value.Blocks[blockIndex];
                yield return block;
                lastSlot = block.Slot;
                Hash256 root = batch.Value.Roots[blockIndex];
                foreach (KeyValuePair<string, (IBeaconSyncPeer Peer, Hash256 Parent, ulong Start)> miss in omittedParents)
                {
                    if (root == miss.Value.Parent && block.Slot >= miss.Value.Start)
                    {
                        miss.Value.Peer.ReportFailure(PeerFailureReason.ProtocolViolation, "The range response omitted the served block's parent inside the requested range");
                        omittedParents.Remove(miss.Key);
                        abandonedOnWordOf?.PeerIds.Remove(miss.Key);
                    }
                }
            }

            if (batch.Value.Blocks.Count > 0)
            {
                lastRoot = batch.Value.Roots[^1];
                lastParentRoot = batch.Value.Blocks[^1].ParentRoot;
                lastSupplier = peer.Id;
                if (abandonedOnWordOf is { } abandoned && lastSlot >= abandoned.Slot)
                {
                    // BeaconBlocksByRange is answered from the responder's own fork choice, so only a peer that serves both views contradicted itself.
                    if (Array.IndexOf(batch.Value.Roots, abandoned.Root) >= 0 && abandoned.PeerIds.Contains(peer.Id))
                    {
                        peer.ReportFailure(PeerFailureReason.ProtocolViolation, $"The first block after {abandoned.Root} named another parent, but its chain from the fallback anchor links through it");
                    }

                    abandonedOnWordOf = null;
                }
            }

            // BeaconBlocksByRange: a limited reply does not prove that its remaining slots are empty.
            nextSlot = batch.Value.Blocks.Count > 0 ? lastSlot + 1 : from + count;
        }
    }

    /// <summary>Records a miss of <paramref name="anchor"/> by <paramref name="peerId"/> and returns how many peers' word it now carries, or zero for a repeat that adds none.</summary>
    /// <remarks>A peer's miss that has persisted for an epoch of wall slots, across rounds, counts as a second word, so a lone peer can replace an orphaned tip at most once per epoch.</remarks>
    private int CountAnchorMismatches(HashSet<string> misses, Hash256 anchor, string peerId, ulong wallSlot)
    {
        bool added = misses.Add(peerId);
        AnchorMiss? first = Volatile.Read(ref _firstAnchorMiss);
        bool repeated = first is not null && first.Anchor == anchor && first.PeerId == peerId;
        if (repeated && wallSlot < first!.Since + spec.SlotsPerEpoch)
        {
            return added ? misses.Count : 0;
        }

        // Restarting the epoch here lets each persisted miss count only once.
        Volatile.Write(ref _firstAnchorMiss, new AnchorMiss(anchor, peerId, wallSlot));
        return repeated ? misses.Count + 1 : added ? misses.Count : 0;
    }

    private async Task<(IReadOnlyList<ForkedSignedBeaconBlock> Blocks, Hash256[] Roots, bool Linked)?> FetchAndVerifyBatchAsync(
        IBeaconSyncPeer peer,
        ulong startSlot,
        ulong count,
        Hash256 parentRoot,
        Hash256? lastParentRoot,
        bool allowFirstMismatch,
        CancellationToken token,
        CancellationToken superseded)
    {
        IReadOnlyList<ForkedSignedBeaconBlock> batch;
        if (_logger.IsDebug) _logger.Debug($"Requesting blocks [{startSlot}, {startSlot + count}) ({count}) by range from {peer.Id}");
        long startedAt = Stopwatch.GetTimestamp();
        try
        {
            batch = await peer.RequestBlocksByRangeAsync(startSlot, count, token);
        }
        catch (Exception e) when (e is not PeerRequestBudgetExhaustedException && (e is not OperationCanceledException || !token.IsCancellationRequested))
        {
            superseded.ThrowIfCancellationRequested();
            // BeaconBlocksByRange: the blocks a reply delivered before it failed are a prefix of it, kept like a limited reply and checked for linkage below.
            IReadOnlyList<ForkedSignedBeaconBlock> kept = (e as PartialBlocksException)?.Received ?? [];
            Exception cause = e is PartialBlocksException { InnerException: { } inner } ? inner : e;
            if (_logger.IsDebug) _logger.Debug($"Blocks [{startSlot}, {startSlot + count}) by range from {peer.Id} failed after {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms, keeping {kept.Count} blocks read: {BeaconPeerManager.DescribeFailure(cause)}");
            // Includes per-request timeouts, which cancel the request without cancelling the sync.
            peer.ReportFailure(PeerFailureClassifier.Classify(e), $"Blocks-by-range [{startSlot}, {startSlot + count}) failed: {e.Message}");
            if (kept.Count == 0)
            {
                return null;
            }

            batch = kept;
        }

        superseded.ThrowIfCancellationRequested();
        if (_logger.IsDebug) _logger.Debug($"Blocks [{startSlot}, {startSlot + count}) by range from {peer.Id}: {batch.Count} blocks in {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms");

        // Slot bounds and ordering are already enforced at the protocol layer; verify parent linkage here.
        bool linked = true;
        Hash256 expectedParent = parentRoot;
        Hash256[] roots = new Hash256[batch.Count];
        for (int i = 0; i < roots.Length; i++)
        {
            ForkedSignedBeaconBlock block = batch[i];
            if (block.ParentRoot != expectedParent)
            {
                if (i == 0 && (allowFirstMismatch || block.ParentRoot == lastParentRoot))
                {
                    linked = false;
                }
                else
                {
                    peer.ReportFailure(PeerFailureReason.ProtocolViolation, $"Block at slot {block.Slot} has parent {block.ParentRoot}, expected {expectedParent}");
                    return null;
                }
            }

            expectedParent = roots[i] = block.ComputeMessageRoot();
        }

        return (batch, roots, linked);
    }

    /// <summary>Fetches and pools verified missing sampled Fulu columns without failing the block batch.</summary>
    /// <remarks>Only Fulu blocks inside the availability window enter the request window; Gloas shapes and bid commitments need separate requests.
    /// Each column goes to a custodian (<see cref="AssignColumns"/>; fulu/p2p-interface.md DataColumnSidecarsByRange).
    /// Prefer earliest_available_slot at or before the start; otherwise request from peers' earliest slot up to the last blob slot.
    /// Failed or incomplete peers are excluded for the batch, but delivered sidecars remain. Up to <see cref="MaxColumnRounds"/>
    /// request missing columns within <see cref="ColumnBatchBudget"/>. Failures penalize peers; blocks still yield for importer deferral and ByRoot recovery.</remarks>
    private async Task FetchColumnsForBatchAsync(IReadOnlyList<ForkedSignedBeaconBlock> blocks, Hash256[] roots, CancellationToken token)
    {
        ulong windowStartEpoch = DataAvailabilityStartEpoch();
        Dictionary<Hash256, SignedBeaconBlock> blobBlocksByRoot = [];
        ulong startSlot = ulong.MaxValue;
        ulong endSlot = 0;
        ulong lastBlobSlot = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is not ForkedSignedBeaconBlock.OfFulu { Block: { Message: { } message } signed }
                || !IsInDataAvailabilityWindow(message.Slot, windowStartEpoch))
            {
                continue;
            }

            startSlot = Math.Min(startSlot, message.Slot);
            endSlot = Math.Max(endSlot, message.Slot);
            if (message.Body?.BlobKzgCommitments is { Length: > 0 })
            {
                blobBlocksByRoot[roots[i]] = signed;
                lastBlobSlot = Math.Max(lastBlobSlot, message.Slot);
            }
        }

        if (blobBlocksByRoot.Count == 0)
        {
            return;
        }

        // Discovery has not resolved this node's identity yet; nothing to demand columns as.
        if (_custodySource.Current is not { } custody)
        {
            return;
        }

        HashSet<string> spent = [];
        long startedAt = Stopwatch.GetTimestamp();
        for (int round = 0; round < MaxColumnRounds; round++)
        {
            using ArrayPoolList<ulong> missing = MissingBatchColumns(custody, blobBlocksByRoot, out ulong firstMissingSlot, out ulong lastMissingSlot);
            if (missing.Count == 0 || (round > 0 && Stopwatch.GetElapsedTime(startedAt) >= ColumnBatchBudget))
            {
                return;
            }

            // Later rounds ask only for the slots still lacking a column, not the whole batch again.
            ulong roundStart = round == 0 ? startSlot : firstMissingSlot;
            ulong roundEnd = round == 0 ? endSlot : lastMissingSlot;
            List<(IBeaconSyncPeer Peer, ulong[] Columns)> requests = AssignBatchColumns(missing, startSlot, roundStart, round == 0 ? lastBlobSlot : lastMissingSlot, spent, boundPerPeer: true);
            if (requests.Count == 0)
            {
                return;
            }

            Task<ColumnsReply>[] responses = new Task<ColumnsReply>[requests.Count];
            for (int i = 0; i < requests.Count; i++)
            {
                // A peer serves from its earliest slot; a request below it may be answered ResourceUnavailable (fulu/p2p-interface.md).
                ulong from = Math.Max(roundStart, requests[i].Peer.EarliestAvailableSlot);
                responses[i] = RequestColumnsByRangeAsync(requests[i].Peer, from, roundEnd - from + 1, requests[i].Columns, token);
            }

            ColumnsReply[] replies = await Task.WhenAll(responses);
            for (int i = 0; i < requests.Count; i++)
            {
                ColumnsReply reply = replies[i];
                AddVerifiedSidecars(requests[i].Peer, reply.Sidecars, blobBlocksByRoot);
                // A peer that failed, or left a column it was asked for unserved, is not asked again for this batch.
                bool incomplete = reply.Failed;
                foreach (ulong column in requests[i].Columns)
                {
                    if (incomplete) break;
                    incomplete = !HoldsColumnForAll(column, blobBlocksByRoot);
                }
                if (incomplete)
                {
                    spent.Add(requests[i].Peer.Id);
                }
            }
        }
    }

    private ArrayPoolList<ulong> MissingBatchColumns(NodeColumnCustody custody, Dictionary<Hash256, SignedBeaconBlock> blobBlocksByRoot, out ulong firstSlot, out ulong lastSlot)
    {
        firstSlot = ulong.MaxValue;
        lastSlot = 0;
        ArrayPoolList<ulong> missing = [with(custody.SampledColumns.Count)];
        foreach (ulong column in custody.SampledColumns)
        {
            bool lacking = false;
            foreach ((Hash256 root, SignedBeaconBlock block) in blobBlocksByRoot)
            {
                if (!sidecarPool.TryGet(root, column, out _))
                {
                    lacking = true;
                    firstSlot = Math.Min(firstSlot, block.Message!.Slot);
                    lastSlot = Math.Max(lastSlot, block.Message!.Slot);
                }
            }

            if (lacking)
            {
                missing.Add(column);
            }
        }

        return missing;
    }

    private bool HoldsColumnForAll(ulong column, Dictionary<Hash256, SignedBeaconBlock> blobBlocksByRoot)
    {
        foreach (Hash256 root in blobBlocksByRoot.Keys)
        {
            if (!sidecarPool.TryGet(root, column, out _))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Assigns missing columns to custodians, preferring heads reaching the missing slot over the batch start.</summary>
    /// <param name="batchStartSlot">Fallback head bound when no custodian reaches <paramref name="startSlot"/>;
    /// Status may predate a served block (phase0/p2p-interface.md).</param>
    /// <param name="boundPerPeer">An even share of <paramref name="missing"/>, at least <see cref="MinColumnsPerPeer"/>.
    /// Overflow waits for later rounds, so only retrying callers enable this cap.</param>
    private List<(IBeaconSyncPeer Peer, ulong[] Columns)> AssignBatchColumns(IReadOnlyList<ulong> missing, ulong batchStartSlot, ulong startSlot, ulong lastSlot, HashSet<string>? excluded, bool boundPerPeer)
    {
        IReadOnlyList<IBeaconSyncPeer> reaching = peerPool.GetBestPeers(startSlot);
        List<IBeaconSyncPeer> custodians = [];
        foreach (IBeaconSyncPeer peer in reaching)
        {
            if (IsCandidate(peer, missing)) custodians.Add(peer);
        }
        IReadOnlyList<IBeaconSyncPeer> serving = custodians.Count > 0 ? ServingFrom(custodians, startSlot, lastSlot) : [];
        List<(IBeaconSyncPeer Peer, ulong[] Columns)> requests = Assign(missing, serving, MaxColumnPeersPerBatch);
        List<ulong> uncovered = [];
        foreach (ulong column in missing)
        {
            bool covered = false;
            foreach (IBeaconSyncPeer peer in serving)
            {
                if (peer.Custody.Custodies(column))
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) uncovered.Add(column);
        }
        if (uncovered.Count > 0 && batchStartSlot < startSlot && requests.Count < MaxColumnPeersPerBatch)
        {
            IReadOnlyList<IBeaconSyncPeer> reachingBatchStart = peerPool.GetBestPeers(batchStartSlot);
            HashSet<string> considered = [];
            foreach (IBeaconSyncPeer peer in custodians) considered.Add(peer.Id);
            List<IBeaconSyncPeer> behind = [];
            foreach (IBeaconSyncPeer peer in reachingBatchStart)
            {
                if (!considered.Contains(peer.Id) && IsCandidate(peer, uncovered)) behind.Add(peer);
            }
            if (behind.Count > 0)
            {
                requests.AddRange(Assign(uncovered, ServingFrom(behind, startSlot, lastSlot), MaxColumnPeersPerBatch - requests.Count));
            }

            custodians.AddRange(behind);
            reaching = reachingBatchStart;
        }

        if (custodians.Count == 0)
        {
            LogNoCustodian(missing, reaching.Count);
        }

        return requests;

        bool IsCandidate(IBeaconSyncPeer peer, IReadOnlyList<ulong> columns) => excluded?.Contains(peer.Id) is not true && peer.Custody.CountCustodied(columns) > 0;

        List<(IBeaconSyncPeer Peer, ulong[] Columns)> Assign(IReadOnlyList<ulong> columns, IReadOnlyList<IBeaconSyncPeer> peers, int maxPeers)
        {
            if (!boundPerPeer || peers.Count == 0)
            {
                return AssignColumns(columns, peers, maxPeers);
            }

            // A lone custodian has to take the lot.
            int askedPeers = Math.Min(maxPeers, peers.Count);
            int perPeer = Math.Max(MinColumnsPerPeer, (columns.Count + askedPeers - 1) / askedPeers);
            return AssignColumns(columns, peers, maxPeers, perPeer);
        }
    }

    /// <summary>Prefers peers serving from <paramref name="startSlot"/>; otherwise accepts earliest slots through <paramref name="endSlot"/>.
    /// Earlier slots may be empty and skipped by range replies (phase0/p2p-interface.md).</summary>
    /// <param name="nearestFallback">Keeps only the lowest earliest slot within the fallback bound.</param>
    private IReadOnlyList<IBeaconSyncPeer> ServingFrom(IReadOnlyList<IBeaconSyncPeer> peers, ulong startSlot, ulong endSlot, bool nearestFallback = false)
    {
        IReadOnlyList<IBeaconSyncPeer> covering = AvailableFrom(peers, startSlot);
        if (covering.Count > 0)
        {
            if (covering.Count < peers.Count && _logger.IsDebug) _logger.Debug($"Left out {peers.Count - covering.Count} of {peers.Count} sync peers whose earliest available slot is after {startSlot}");
            return covering;
        }

        if (nearestFallback)
        {
            foreach (IBeaconSyncPeer peer in peers)
            {
                endSlot = Math.Min(endSlot, peer.EarliestAvailableSlot);
            }
        }

        IReadOnlyList<IBeaconSyncPeer> overlapping = AvailableFrom(peers, endSlot);
        if (_logger.IsDebug) _logger.Debug($"No sync peer serves from {startSlot}; {overlapping.Count} of {peers.Count} serve from at or before {endSlot}");
        return overlapping;
    }

    private static IReadOnlyList<IBeaconSyncPeer> AvailableFrom(IReadOnlyList<IBeaconSyncPeer> peers, ulong slot)
    {
        List<IBeaconSyncPeer>? available = null;
        for (int i = 0; i < peers.Count; i++)
        {
            if (peers[i].EarliestAvailableSlot <= slot)
            {
                available?.Add(peers[i]);
            }
            else if (available is null)
            {
                available = [with(peers.Count - 1)];
                for (int j = 0; j < i; j++) available.Add(peers[j]);
            }
        }
        return available is null ? peers : available;
    }

    private static ulong[] CustodiedColumns(IReadOnlyList<ulong> missing, PeerColumnCustody custody)
    {
        List<ulong> columns = [];
        for (int i = 0; i < missing.Count; i++)
        {
            ulong column = missing[i];
            if (custody.Custodies(column)) columns.Add(column);
        }
        return [.. columns];
    }

    private void LogNoCustodian(IReadOnlyList<ulong> missing, int connectedPeers)
    {
        if (_logger.IsDebug) _logger.Debug($"No connected sync peer custodies the missing sampled columns [{string.Join(", ", missing)}]: 0 custodians among {connectedPeers} peers");
    }

    private readonly record struct ColumnsReply(IReadOnlyList<DataColumnSidecar> Sidecars, bool Failed);

    private async Task<ColumnsReply> RequestColumnsByRangeAsync(IBeaconSyncPeer peer, ulong startSlot, ulong count, ulong[] columns, CancellationToken token)
    {
        long startedAt = Stopwatch.GetTimestamp();
        try
        {
            IReadOnlyList<DataColumnSidecar> sidecars = await peer.RequestDataColumnSidecarsByRangeAsync(startSlot, count, columns, token);
            if (_logger.IsDebug) _logger.Debug($"Columns [{string.Join(", ", columns)}] of slots [{startSlot}, {startSlot + count}) by range from {peer.Id}: {sidecars.Count} sidecars in {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms");
            return new ColumnsReply(sidecars, Failed: false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            IReadOnlyList<DataColumnSidecar> kept = (e as PartialSidecarsException)?.Received ?? [];
            Exception cause = e is PartialSidecarsException { InnerException: { } inner } ? inner : e;
            if (_logger.IsDebug) _logger.Debug($"Columns [{string.Join(", ", columns)}] of slots [{startSlot}, {startSlot + count}) by range from {peer.Id} failed after {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms, keeping {kept.Count} sidecars read: {BeaconPeerManager.DescribeFailure(cause)}");
            peer.ReportFailure(PeerFailureClassifier.Classify(e), $"Data-column-sidecars-by-range [{startSlot}, {startSlot + count}) failed: {e.Message}");
            return new ColumnsReply(kept, Failed: true);
        }
    }

    /// <summary>Adds verified sidecars of batch blocks; invalid sidecars penalize the supplier once per (root, index).</summary>
    /// <remarks>Only KZG failures shadow later copies of a requested column; consensus-specs v1.7.0-beta.2 fulu/p2p-interface.md defines the three independent checks.</remarks>
    private void AddVerifiedSidecars(IBeaconSyncPeer peer, IReadOnlyList<DataColumnSidecar> sidecars, Dictionary<Hash256, SignedBeaconBlock> blocksByRoot)
    {
        HashSet<(Hash256 Root, ulong Index)> rejected = [];
        HashSet<(Hash256 Root, ulong Index)> penalized = [];
        foreach (DataColumnSidecar sidecar in sidecars)
        {
            if (sidecar.SignedBlockHeader?.Message is not { } header)
            {
                peer.ReportFailure(PeerFailureReason.ProtocolViolation, "Data column sidecar has no block header");
                continue;
            }

            Hash256 sidecarBlockRoot = SszRoots.HashTreeRoot(header);
            (Hash256 Root, ulong Index) key = (sidecarBlockRoot, sidecar.Index);
            if (rejected.Contains(key))
            {
                continue;
            }

            bool requested = blocksByRoot.TryGetValue(sidecarBlockRoot, out SignedBeaconBlock? block);
            // By-range custodians serve their own fork choice, which can differ from the block supplier's.
            if (!requested && DataColumnSidecarVerifier.VerifyStructure(sidecar)
                && DataColumnSidecarVerifier.VerifyBlobCount(sidecar, spec)
                && DataColumnSidecarVerifier.VerifyInclusionProof(sidecar)
                && DataColumnSidecarVerifier.VerifyKzgProofs(sidecar))
                continue;
            // A column an earlier reply already supplied is not verified again.
            if (requested && sidecarPool.TryGet(sidecarBlockRoot, sidecar.Index, out _))
            {
                continue;
            }

            bool matchesBlock = requested && DataColumnAvailability.MatchesBlock(sidecar, sidecarBlockRoot, block!.Message!.Body!.BlobKzgCommitments!);
            // The header root is the block root, so a genuine header carries the block's own signature; neither side is verified yet, so neither is blamed.
            if (matchesBlock && sidecar.SignedBlockHeader.Signature != block!.Signature)
            {
                continue;
            }

            bool reachedKzg = matchesBlock
                && DataColumnSidecarVerifier.VerifyStructure(sidecar)
                && DataColumnSidecarVerifier.VerifyBlobCount(sidecar, spec)
                && DataColumnSidecarVerifier.VerifyInclusionProof(sidecar);
            if (reachedKzg && DataColumnSidecarVerifier.VerifyKzgProofs(sidecar))
            {
                sidecarPool.Add(sidecarBlockRoot, header.Slot, sidecar);
                continue;
            }

            if (penalized.Add(key))
            {
                peer.ReportFailure(PeerFailureReason.ProtocolViolation, $"Data column sidecar at slot {header.Slot} column {sidecar.Index} failed verification");
            }

            if (reachedKzg)
            {
                rejected.Add(key);
            }
        }
    }

    /// <summary>Assigns columns to custodians within <paramref name="maxPeers"/> peers and <paramref name="maxColumnsPerPeer"/> each; unassignable columns are omitted.</summary>
    /// <remarks>Deterministic order: advertised custody before the CUSTODY_REQUIREMENT floor, then fewest assigned columns,
    /// then position in <paramref name="peers"/>. The per-peer cap prevents one supernode taking the batch.</remarks>
    /// <returns>Chosen peers in first-assignment order.</returns>
    internal static List<(IBeaconSyncPeer Peer, ulong[] Columns)> AssignColumns(IReadOnlyList<ulong> columns, IReadOnlyList<IBeaconSyncPeer> peers, int maxPeers, int maxColumnsPerPeer = int.MaxValue)
    {
        PeerColumnCustody[] custodies = new PeerColumnCustody[peers.Count];
        for (int i = 0; i < peers.Count; i++)
        {
            custodies[i] = peers[i].Custody;
        }

        List<ulong>?[] assigned = new List<ulong>?[peers.Count];
        List<int> chosenOrder = [];
        foreach (ulong column in columns)
        {
            int best = -1;
            for (int i = 0; i < peers.Count; i++)
            {
                if (!custodies[i].Custodies(column) || (assigned[i] is null && chosenOrder.Count >= maxPeers) || (assigned[i]?.Count ?? 0) >= maxColumnsPerPeer)
                {
                    continue;
                }

                if (best < 0 || IsBetterColumnPeer(custodies[i], assigned[i]?.Count ?? 0, custodies[best], assigned[best]?.Count ?? 0))
                {
                    best = i;
                }
            }

            if (best < 0)
            {
                continue;
            }

            if (assigned[best] is null)
            {
                assigned[best] = [];
                chosenOrder.Add(best);
            }

            assigned[best]!.Add(column);
        }

        List<(IBeaconSyncPeer Peer, ulong[] Columns)> requests = [with(chosenOrder.Count)];
        foreach (int i in chosenOrder)
        {
            requests.Add((peers[i], [.. assigned[i]!]));
        }

        return requests;
    }

    private static bool IsBetterColumnPeer(PeerColumnCustody candidate, int candidateLoad, PeerColumnCustody best, int bestLoad) =>
        candidate.IsAdvertised != best.IsAdvertised ? candidate.IsAdvertised : candidateLoad < bestLoad;

    /// <summary>Fetches and pools verified missing sampled Fulu columns by root from at most <see cref="MaxByRootColumnPeers"/> custodians.</summary>
    /// <param name="blockRoot">The root of <paramref name="block"/>.</param>
    /// <param name="block">Supplies the commitments and the signature used for verification.</param>
    /// <param name="token">Cancels the fetch.</param>
    /// <returns>True when all sampled columns are held, no blobs are committed, or the block predates the availability window;
    /// false while this node's custody identity is unknown.</returns>
    /// <remarks>Advertised custodians come first. Peers custodying no missing columns neither receive requests nor consume the bound
    /// (fulu/p2p-interface.md DataColumnSidecarsByRoot).</remarks>
    public Task<bool> FetchColumnsByRootAsync(Hash256 blockRoot, SignedBeaconBlock block, CancellationToken token) =>
        FetchColumnsByRootAsync(blockRoot, block, new ColumnFetchRotation(clock), token);

    /// <inheritdoc cref="FetchColumnsByRootAsync(Hash256, SignedBeaconBlock, CancellationToken)"/>
    /// <param name="rotation">Tracks previously asked custodians; only unasked custodians are requested, in parallel.</param>
    /// <remarks>A silent peer costs one request timeout rather than serial timeouts across peers.</remarks>
    internal async Task<bool> FetchColumnsByRootAsync(Hash256 blockRoot, SignedBeaconBlock block, ColumnFetchRotation rotation, CancellationToken token)
    {
        SszKzgCommitment[] commitments = block.Message?.Body?.BlobKzgCommitments ?? [];
        if (commitments.Length == 0 || !IsInDataAvailabilityWindow(block.Message!.Slot, DataAvailabilityStartEpoch()))
        {
            return true;
        }

        if (_custodySource.Current is not { } custody)
        {
            return false;
        }

        using ArrayPoolList<ulong> missing = MissingColumns(blockRoot, custody);
        // A by-root request names the block, so a custodian whose last status head is behind it may still serve it (fulu/p2p-interface.md DataColumnSidecarsByRoot).
        // OrderBy is stable, so the pool's own order breaks ties.
        IReadOnlyList<IBeaconSyncPeer> connected = peerPool.GetBestPeers(0);
        IBeaconSyncPeer[] custodians = [.. connected.Where(p => p.Custody.CountCustodied(missing) > 0).OrderByDescending(static p => p.Custody.IsAdvertised)];
        if (custodians.Length == 0 && missing.Count > 0)
        {
            LogNoCustodian(missing, connected.Count);
        }

        List<IBeaconSyncPeer> asked = rotation.Take(custodians, MaxByRootColumnPeers);
        Task<IReadOnlyList<DataColumnSidecar>?>[] responses = new Task<IReadOnlyList<DataColumnSidecar>?>[asked.Count];
        for (int i = 0; i < asked.Count; i++)
        {
            PeerColumnCustody peerCustody = asked[i].Custody;
            responses[i] = RequestColumnsByRootAsync(asked[i], blockRoot, CustodiedColumns(missing, peerCustody), static (peer, ids, t) => peer.RequestDataColumnSidecarsByRootAsync(ids, t), token);
        }

        IReadOnlyList<DataColumnSidecar>?[] replies = await Task.WhenAll(responses).WaitAsync(token);
        Dictionary<Hash256, SignedBeaconBlock> blocksByRoot = new() { [blockRoot] = block };
        for (int i = 0; i < asked.Count; i++)
        {
            if (replies[i] is { } sidecars)
            {
                AddVerifiedSidecars(asked[i], sidecars, blocksByRoot);
            }
        }

        using ArrayPoolList<ulong> stillMissing = MissingColumns(blockRoot, custody);
        return stillMissing.Count == 0;
    }

    private static async Task<IReadOnlyList<TSidecar>?> RequestColumnsByRootAsync<TSidecar>(
        IBeaconSyncPeer peer,
        Hash256 blockRoot,
        ulong[] columns,
        Func<IBeaconSyncPeer, DataColumnsByRootIdentifier[], CancellationToken, Task<IReadOnlyList<TSidecar>>> request,
        CancellationToken token)
    {
        try
        {
            return await request(peer, [new DataColumnsByRootIdentifier { BlockRoot = blockRoot, Columns = columns }], token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            peer.ReportFailure(PeerFailureClassifier.Classify(e), $"Data-column-sidecars-by-root for {blockRoot} failed: {BeaconPeerManager.DescribeFailure(e)}");
            return null;
        }
    }

    private ArrayPoolList<ulong> MissingColumns(Hash256 blockRoot, NodeColumnCustody custody)
    {
        ArrayPoolList<ulong> missing = [with(custody.SampledColumns.Count)];
        foreach (ulong column in custody.SampledColumns)
        {
            if (!sidecarPool.TryGet(blockRoot, column, out _))
            {
                missing.Add(column);
            }
        }

        return missing;
    }

    /// <summary>Fetches and pools verified missing sampled Gloas columns by root from at most <see cref="MaxByRootColumnPeers"/> custodians.</summary>
    /// <param name="blockRoot">The root of the block committing <paramref name="bid"/>.</param>
    /// <param name="bid">Supplies commitments and slot for verification.</param>
    /// <param name="token">Cancels the fetch.</param>
    /// <returns>True when all sampled columns are held, no blobs are committed, or the bid predates the availability window;
    /// false while this node's custody identity is unknown.</returns>
    /// <remarks>Request only missing columns from each custodian in parallel, bounding silent-peer delay to one timeout.
    /// Invalid sidecars penalize their peer; independently verified siblings in the response still count.</remarks>
    public Task<bool> FetchGloasColumnsByRootAsync(Hash256 blockRoot, ExecutionPayloadBid bid, CancellationToken token) =>
        FetchGloasColumnsByRootAsync(blockRoot, bid, new ColumnFetchRotation(clock), token);

    /// <inheritdoc cref="FetchGloasColumnsByRootAsync(Hash256, ExecutionPayloadBid, CancellationToken)"/>
    /// <param name="rotation">The custodians earlier fetches for this block asked; this call asks only custodians it has not, all at once.</param>
    internal async Task<bool> FetchGloasColumnsByRootAsync(Hash256 blockRoot, ExecutionPayloadBid bid, ColumnFetchRotation rotation, CancellationToken token)
    {
        SszKzgCommitment[] commitments = bid.BlobKzgCommitments ?? [];
        if (commitments.Length == 0 || !IsInDataAvailabilityWindow(bid.Slot, DataAvailabilityStartEpoch()))
        {
            return true;
        }

        if (_custodySource.Current is not { } custody)
        {
            return false;
        }

        ulong[] missing = MissingGloasColumns(blockRoot, custody);
        if (missing.Length == 0)
        {
            return true;
        }

        // A by-root request names the block, so a custodian whose last status head is behind it may still serve it (fulu/p2p-interface.md DataColumnSidecarsByRoot).
        List<IBeaconSyncPeer> custodians = [];
        foreach (IBeaconSyncPeer peer in peerPool.GetBestPeers(0))
        {
            if (peer.Custody.CountCustodied(missing) > 0) custodians.Add(peer);
        }
        List<IBeaconSyncPeer> asked = rotation.Take(custodians, MaxByRootColumnPeers);
        ulong[][] requested = new ulong[asked.Count][];
        Task<IReadOnlyList<DataColumnSidecarGloas>?>[] responses = new Task<IReadOnlyList<DataColumnSidecarGloas>?>[asked.Count];
        for (int i = 0; i < asked.Count; i++)
        {
            PeerColumnCustody peerCustody = asked[i].Custody;
            requested[i] = CustodiedColumns(missing, peerCustody);
            responses[i] = RequestColumnsByRootAsync(asked[i], blockRoot, requested[i], static (peer, ids, t) => peer.RequestGloasDataColumnSidecarsByRootAsync(ids, t), token);
        }

        IReadOnlyList<DataColumnSidecarGloas>?[] replies = await Task.WhenAll(responses).WaitAsync(token);
        for (int i = 0; i < asked.Count; i++)
        {
            HashSet<(Hash256 Root, ulong Index)> rejected = [];
            foreach (DataColumnSidecarGloas sidecar in replies[i] ?? [])
            {
                // A repeat of a (root, index) this reply already failed is neither verified nor penalized again.
                if (sidecar.BeaconBlockRoot is { } sidecarRoot && rejected.Contains((sidecarRoot, sidecar.Index)))
                {
                    continue;
                }

                // A column an earlier reply already supplied is not verified again.
                if (sidecar.BeaconBlockRoot == blockRoot && sidecarPool.TryGetGloas(blockRoot, sidecar.Index, out _))
                {
                    continue;
                }

                if (sidecar.BeaconBlockRoot != blockRoot || !IsVerifiedGloasColumnOf(sidecar, bid.Slot, commitments, requested[i]))
                {
                    asked[i].ReportFailure(PeerFailureReason.ProtocolViolation, $"Gloas data column sidecar at slot {sidecar.Slot} column {sidecar.Index} failed verification");
                    if (sidecar.BeaconBlockRoot == blockRoot && ReachesKzgVerification(sidecar, bid.Slot, commitments, requested[i]))
                    {
                        rejected.Add((blockRoot, sidecar.Index));
                    }

                    continue;
                }

                sidecarPool.AddGloas(sidecar);
            }
        }

        return MissingGloasColumns(blockRoot, custody).Length == 0;
    }

    /// <summary>Fetches and verifies missing Gloas columns against each named block's slot and bid. Only the Gloas availability window is requested; pooled copies are skipped. Bounded rounds exclude failed/unserved custodians and never fail the block batch; failed replies retain no sidecars.</summary>
    private async Task FetchGloasColumnsForBatchAsync(IReadOnlyList<ForkedSignedBeaconBlock> blocks, Hash256[] roots, CancellationToken token)
    {
        ulong windowStartEpoch = DataAvailabilityStartEpoch();
        Dictionary<Hash256, (ulong Slot, ExecutionPayloadBid Bid)> bidsByRoot = [];
        ulong startSlot = ulong.MaxValue;
        ulong endSlot = 0;
        ulong lastBlobSlot = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is not ForkedSignedBeaconBlock.OfGloas { Block.Message: { } message }
                || message.Body?.SignedExecutionPayloadBid?.Message is not { BlobKzgCommitments.Length: > 0 } bid
                || !IsInDataAvailabilityWindow(message.Slot, windowStartEpoch))
            {
                continue;
            }

            if (i + 1 < blocks.Count && blocks[i + 1] is ForkedSignedBeaconBlock.OfGloas { Block.Message.Body.SignedExecutionPayloadBid.Message: { } childBid }
                && childBid.ParentBlockHash != bid.BlockHash)
                continue;

            startSlot = Math.Min(startSlot, message.Slot);
            endSlot = Math.Max(endSlot, message.Slot);
            lastBlobSlot = Math.Max(lastBlobSlot, message.Slot);
            bidsByRoot[roots[i]] = (message.Slot, bid);
        }

        if (bidsByRoot.Count == 0 || _custodySource.Current is not { } custody)
        {
            return;
        }

        HashSet<string> spent = [];
        long startedAt = Stopwatch.GetTimestamp();
        for (int round = 0; round < MaxColumnRounds; round++)
        {
            using ArrayPoolList<ulong> missing = MissingGloasBatchColumns(custody, bidsByRoot, out ulong firstMissingSlot, out ulong lastMissingSlot);
            if (missing.Count == 0 || (round > 0 && Stopwatch.GetElapsedTime(startedAt) >= ColumnBatchBudget))
            {
                return;
            }

            // Later rounds ask only for the slots still lacking a column, not the whole batch again.
            ulong roundStart = round == 0 ? startSlot : firstMissingSlot;
            ulong roundEnd = round == 0 ? endSlot : lastMissingSlot;
            List<(IBeaconSyncPeer Peer, ulong[] Columns)> requests = AssignBatchColumns(missing, startSlot, roundStart, round == 0 ? lastBlobSlot : lastMissingSlot, spent, boundPerPeer: true);
            if (requests.Count == 0)
            {
                return;
            }

            Task<IReadOnlyList<DataColumnSidecarGloas>?>[] responses = new Task<IReadOnlyList<DataColumnSidecarGloas>?>[requests.Count];
            for (int i = 0; i < requests.Count; i++)
            {
                // A peer serves from its earliest slot; a request below it may be answered ResourceUnavailable (fulu/p2p-interface.md).
                ulong from = Math.Max(roundStart, requests[i].Peer.EarliestAvailableSlot);
                responses[i] = RequestGloasColumnsByRangeAsync(requests[i].Peer, from, roundEnd - from + 1, requests[i].Columns, token);
            }

            IReadOnlyList<DataColumnSidecarGloas>?[] replies = await Task.WhenAll(responses);
            for (int i = 0; i < requests.Count; i++)
            {
                if (replies[i] is { } sidecars)
                {
                    AddVerifiedGloasSidecars(requests[i].Peer, sidecars, bidsByRoot, requests[i].Columns);
                }

                // A peer that failed, or left a column it was asked for unserved, is not asked again for this batch.
                bool incomplete = replies[i] is null;
                foreach (ulong column in requests[i].Columns)
                {
                    if (incomplete) break;
                    foreach (Hash256 root in bidsByRoot.Keys)
                    {
                        if (!sidecarPool.TryGetGloas(root, column, out _))
                        {
                            incomplete = true;
                            break;
                        }
                    }
                }
                if (incomplete)
                {
                    spent.Add(requests[i].Peer.Id);
                }
            }
        }
    }

    private ArrayPoolList<ulong> MissingGloasBatchColumns(NodeColumnCustody custody, Dictionary<Hash256, (ulong Slot, ExecutionPayloadBid Bid)> bidsByRoot, out ulong firstSlot, out ulong lastSlot)
    {
        firstSlot = ulong.MaxValue;
        lastSlot = 0;
        ArrayPoolList<ulong> missing = [with(custody.SampledColumns.Count)];
        foreach (ulong column in custody.SampledColumns)
        {
            bool lacking = false;
            foreach ((Hash256 root, (ulong slot, _)) in bidsByRoot)
            {
                if (!sidecarPool.TryGetGloas(root, column, out _))
                {
                    lacking = true;
                    firstSlot = Math.Min(firstSlot, slot);
                    lastSlot = Math.Max(lastSlot, slot);
                }
            }

            if (lacking)
            {
                missing.Add(column);
            }
        }

        return missing;
    }

    private static async Task<IReadOnlyList<DataColumnSidecarGloas>?> RequestGloasColumnsByRangeAsync(IBeaconSyncPeer peer, ulong startSlot, ulong count, ulong[] columns, CancellationToken token)
    {
        try
        {
            return await peer.RequestGloasDataColumnSidecarsByRangeAsync(startSlot, count, columns, token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            peer.ReportFailure(PeerFailureClassifier.Classify(e), $"Gloas data-column-sidecars-by-range [{startSlot}, {startSlot + count}) failed: {e.Message}");
            return null;
        }
    }

    private void AddVerifiedGloasSidecars(IBeaconSyncPeer peer, IReadOnlyList<DataColumnSidecarGloas> sidecars, Dictionary<Hash256, (ulong Slot, ExecutionPayloadBid Bid)> bidsByRoot, ulong[] requestedColumns)
    {
        HashSet<(Hash256 Root, ulong Index)> rejected = [];
        foreach (DataColumnSidecarGloas sidecar in sidecars)
        {
            // A by-range reply may describe the custodian's competing fork.
            if (sidecar.BeaconBlockRoot is { } otherRoot && !bidsByRoot.ContainsKey(otherRoot)) continue;
            // A repeat of a (root, index) this reply already failed is neither verified nor penalized again.
            if (sidecar.BeaconBlockRoot is { } rejectedRoot && rejected.Contains((rejectedRoot, sidecar.Index)))
            {
                continue;
            }

            if (sidecar.BeaconBlockRoot is { } root && bidsByRoot.TryGetValue(root, out (ulong Slot, ExecutionPayloadBid Bid) block))
            {
                // A column an earlier reply already supplied is not verified again.
                if (sidecarPool.TryGetGloas(root, sidecar.Index, out _))
                {
                    continue;
                }

                if (IsVerifiedGloasColumnOf(sidecar, block.Slot, block.Bid.BlobKzgCommitments!, requestedColumns))
                {
                    sidecarPool.AddGloas(sidecar);
                    continue;
                }
            }

            peer.ReportFailure(PeerFailureReason.ProtocolViolation, $"Gloas data column sidecar at slot {sidecar.Slot} column {sidecar.Index} failed verification");
            // Only a sidecar that reached KZG verification shadows later copies; a cheap rejection must not hide a valid copy.
            if (sidecar.BeaconBlockRoot is { } failedRoot && bidsByRoot.TryGetValue(failedRoot, out (ulong Slot, ExecutionPayloadBid Bid) failedBlock) && ReachesKzgVerification(sidecar, failedBlock.Slot, failedBlock.Bid.BlobKzgCommitments!, requestedColumns))
            {
                rejected.Add((failedRoot, sidecar.Index));
            }
        }
    }

    /// <remarks>KZG does not bind <c>sidecar.slot</c>, so a sidecar naming another slot would still verify against the right bid.</remarks>
    private static bool IsVerifiedGloasColumnOf(DataColumnSidecarGloas sidecar, ulong blockSlot, SszKzgCommitment[] commitments, ulong[] requestedColumns) =>
        NamesRequestedColumn(sidecar, blockSlot, requestedColumns)
        && DataColumnSidecarVerifier.VerifyKzgProofs(sidecar, commitments);

    private static bool ReachesKzgVerification(DataColumnSidecarGloas sidecar, ulong blockSlot, SszKzgCommitment[] commitments, ulong[] requestedColumns) =>
        NamesRequestedColumn(sidecar, blockSlot, requestedColumns)
        && DataColumnSidecarVerifier.VerifyStructure(sidecar, commitments);

    private static bool NamesRequestedColumn(DataColumnSidecarGloas sidecar, ulong blockSlot, ulong[] requestedColumns) =>
        sidecar.Slot == blockSlot && Array.IndexOf(requestedColumns, sidecar.Index) >= 0;

    private ulong[] MissingGloasColumns(Hash256 blockRoot, NodeColumnCustody custody)
    {
        List<ulong> missing = [];
        foreach (ulong column in custody.SampledColumns)
        {
            if (!sidecarPool.TryGetGloas(blockRoot, column, out _))
            {
                missing.Add(column);
            }
        }

        return [.. missing];
    }

    /// <summary>The first epoch whose columns are demanded. The window moves every epoch, so callers recompute it per use.</summary>
    private ulong DataAvailabilityStartEpoch() => DataAvailabilityBoundary.Compute(clock.CurrentEpoch, spec);
    private bool IsInDataAvailabilityWindow(ulong slot, ulong windowStartEpoch) => spec.GetEpoch(slot) >= windowStartEpoch;

    /// <summary>Tracks by-root custodians already asked for a block, rotating through all of them.</summary>
    /// <remarks>Prefer unasked newcomers but reserve one place for a previously seen custodian to prevent starvation.
    /// Drop departed custodians from the accumulated set; after all are asked, restart at most once per slot of <paramref name="clock"/>.
    /// Not thread-safe.</remarks>
    internal sealed class ColumnFetchRotation(SlotClock clock)
    {
        private readonly HashSet<string> _asked = [with(StringComparer.Ordinal)];
        private HashSet<string> _previous = [with(StringComparer.Ordinal)];
        private ulong _cycleSlot = clock.CurrentSlot;

        /// <summary>The custodians recorded as asked since the rotation last started over, counting only those still custodians at the last take.</summary>
        internal int AskedCount => _asked.Count;

        /// <summary>Takes up to <paramref name="max"/> of <paramref name="custodians"/>, in their order within each group, and records them as asked.</summary>
        public List<IBeaconSyncPeer> Take(IReadOnlyList<IBeaconSyncPeer> custodians, int max)
        {
            HashSet<string> current = [with(StringComparer.Ordinal)];
            foreach (IBeaconSyncPeer peer in custodians) current.Add(peer.Id);
            _asked.IntersectWith(current);
            ulong slot = clock.CurrentSlot;
            if (slot > _cycleSlot && _asked.Count == current.Count)
            {
                _asked.Clear();
                _cycleSlot = slot;
            }

            List<IBeaconSyncPeer> taken = [];
            TakeUpTo(max - 1, newcomers: true);
            TakeUpTo(max, newcomers: false);
            TakeUpTo(max, newcomers: true);
            _previous = current;
            return taken;

            void TakeUpTo(int limit, bool newcomers)
            {
                foreach (IBeaconSyncPeer peer in custodians)
                {
                    if (taken.Count < limit && _previous.Contains(peer.Id) != newcomers && _asked.Add(peer.Id))
                    {
                        taken.Add(peer);
                    }
                }
            }
        }
    }
}
