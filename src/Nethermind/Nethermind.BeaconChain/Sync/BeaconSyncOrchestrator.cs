// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.SyncCommittee;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Channels;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Hashing;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.Core.Attributes;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Metric;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.BeaconChain.Sync;

/// <summary>Initializes the execution-layer anchor, replays persisted blocks, range-syncs to the clock, then follows gossip.</summary>
/// <remarks>
/// Gossip, timer and range-sync producers enqueue into bounded channels; only the worker owns the non-thread-safe importer,
/// state transition and fork choice. Blocking imports run serially on <see cref="ImportThread"/>.
/// Head steps update the engine, finality and status after work batches and slot ticks, or every
/// <see cref="HeadStepImportInterval"/> imports or <see cref="HeadStepInterval"/> while saturated.
/// </remarks>
public sealed class BeaconSyncOrchestrator(
    IBeaconChainConfig config,
    BeaconChainSpec spec,
    BeaconChainStore store,
    IBlockImporterFactory importerFactory,
    IEngineDriver engine,
    IBeaconPeerManager peerManager,
    RangeSync rangeSync,
    SlotClock slotClock,
    IGossipRouter gossipRouter,
    IGossipSeen gossipSeen,
    ExecutionPayloadArrivals payloadArrivals,
    BeaconChainStatusHolder statusHolder,
    ILogManager logManager,
    IBeaconP2P p2p,
    BeaconDiscovery discovery,
    ColumnGossipRouter columnRouter,
    DataColumnSidecarPool columnPool,
    ExecutionPayloadEnvelopePool envelopePool,
    HeadSnapshotHolder headSnapshots,
    ColumnBackfill columnBackfill,
    ForkChoiceSnapshotHolder forkChoiceSnapshots,
    AttestationSubnets attestationSubnets,
    SyncCommitteeSubnets syncCommitteeSubnets,
    BeaconBlockProducer beaconBlockProducer,
    BlockAttestationPool blockAttestations,
    GloasBlockProducer gloasBlockProducer,
    PayloadAttestationPool payloadAttestations) : IGossipConsumer
{
    private const int MaxBackfillDepth = 32;

    private const int MaxBackfillPeersPerRequest = 3;

    /// <summary>By-root backfills started per wall-clock slot for gossip blocks with an unknown parent.</summary>
    internal const int MaxBackfillsPerSlot = 4;

    /// <summary>Gossip blocks the backfill budget refused that are held for their parent at once.</summary>
    internal const int MaxHeldRefusedBackfills = 4 * MaxBackfillsPerSlot;

    /// <summary>The most distinct roots fetched by root at once for the ancestors of gossip blocks.</summary>
    internal const int MaxConcurrentAncestorFetches = 8;

    private const int MaxPendingGossipBlocks = 128;

    /// <summary>Bounds the range-synced blocks held for a deferred block, so gossip blocks held for a parent keep the rest of <see cref="MaxPendingGossipBlocks"/>.</summary>
    internal const int MaxRangeHeldBlocks = MaxPendingGossipBlocks / 2;

    /// <summary>The most held range blocks whose missing columns are fetched at once, so the blocks behind a deferred one do not wait for each other's fetch.</summary>
    internal const int MaxConcurrentHeldColumnFetches = 8;

    private const int MaxPendingRetryBlocks = 128;

    /// <summary>Epochs a block or envelope may wait in a retry set, so under stalled finality a stuck one does not keep its place.</summary>
    private const ulong MaxPendingRetryAgeEpochs = 2;

    /// <summary>Envelopes held per block root, first come, so forgeries naming one block cannot take every place.</summary>
    private const int MaxPendingEnvelopesPerBlock = 4;

    private const int MaxPendingEnvelopes = 128;

    private const int MaxColumnRecoveryBlocks = 32;

    private const int RecentEnvelopeRequestCapacity = 1024;
    private int _activeEnvelopeFetches;

    internal const int WorkQueueCapacity = 512;

    internal const int VoteQueueCapacity = 1024;

    /// <summary>The most queued votes that wait for a slot tick the worker has not reached.</summary>
    internal const int MaxVotesAheadOfTick = VoteQueueCapacity / 4;

    /// <summary>The most gossip votes and slashings verified per worker pass, so a flood of them delays queued blocks by one batch at most.</summary>
    internal const int VotesPerPass = 64;

    /// <summary>The most attestations from joined subnets queued for fork choice per wall slot, so they cannot take the room of aggregates.</summary>
    /// <remarks>Each costs the worker a second signature check against its target state; one past the budget still reaches fork choice in the aggregates that include it.</remarks>
    internal const int SubnetAttestationsPerSlot = VoteQueueCapacity / 4;

    private const int WorkItemsPerPass = 64;

    private const int HeadStepImportInterval = 64;

    /// <summary>The longest the worker imports without a head step, so the execution layer's head follows fork choice while range sync imports behind the wall clock.</summary>
    private static readonly TimeSpan HeadStepInterval = TimeSpan.FromSeconds(1);

    /// <summary>Head distance (~2 epochs) below which gossip is started while range sync finishes the residual gap.</summary>
    private const ulong GossipStartDistanceSlots = 64;

    // At a slot tick the newest block is usually the previous slot's, and one missed proposal adds another.
    private const ulong FollowingHeadSlackSlots = 2;

    private const long ProgressLogIntervalMs = 1000;

    private readonly ILogger _logger = logManager.GetClassLogger<BeaconSyncOrchestrator>();

    private readonly ImportThread _importThread = new();
    private readonly Channel<WorkItem> _work = Channel.CreateBounded<WorkItem>(
        new BoundedChannelOptions(WorkQueueCapacity) { SingleReader = true });

    // Each queued vote costs a BLS verify and a forged one is never penalized, so votes wait apart: a flood of them must not fill _work and drop gossip blocks.
    private readonly Channel<QueuedVote> _votes = Channel.CreateBounded<QueuedVote>(
        new BoundedChannelOptions(VoteQueueCapacity) { SingleReader = true });

    private readonly PerSlotBudget _subnetAttestations = new(SubnetAttestationsPerSlot);

    // Keep early local attestations separate so they wait for their slot without blocking current votes.
    private readonly Channel<QueuedVote> _pendingAttestations = Channel.CreateBounded<QueuedVote>(
        new BoundedChannelOptions(MaxVotesAheadOfTick) { SingleReader = true });

    // Aggregates the gossip router holds for their slot wait apart from early local attestations, so a held next-slot aggregate cannot hold back an attestation due earlier.
    private readonly Channel<QueuedVote> _heldAggregates = Channel.CreateBounded<QueuedVote>(
        new BoundedChannelOptions(MaxVotesAheadOfTick) { SingleReader = true });

    // Gossip blocks the importer would refuse as TooEarly, until their slot's tick; the gossip router bounds them by their open verdicts. Touched by the worker only.
    private readonly List<GossipBlockItem> _earlyGossipBlocks = [];

    // Publications of blocks this node imported before their slot, answered once the slot's tick has retried them. Touched by the worker only.
    private readonly List<LocalBlockItem> _earlyLocalBlocks = [];
    // Block requests admitted before their slot's tick, built once it and the votes before it are applied.
    private readonly List<EarlyProduction> _earlyProductions = [];

    /// <summary>1 while a <see cref="VoteWakeItem"/> may be queued in the work channel, so a vote flood adds at most one item there.</summary>
    private int _voteWakeQueued;

    private ulong _publishedHeadSlot;

    /// <summary>The newest slot tick the worker has read; a vote queued after a newer tick waits for that tick.</summary>
    private ulong _reachedSlotTick;

    /// <summary>The newest slot tick fork choice has been ticked to; touched by the worker only.</summary>
    private ulong _appliedSlotTick;

    /// <summary>Votes queued and not yet read that were stamped with a tick the worker had not reached.</summary>
    private int _votesAheadOfTick;

    /// <summary>The newest slot tick queued, written before the tick is; a queued tick older than it is skipped.</summary>
    private ulong _newestSlotTick;

    private ulong _statusLogEpoch;

    private readonly Dictionary<Hash256, List<ForkedSignedBeaconBlock>> _pendingByParent = [];

    private readonly Dictionary<Hash256, PendingRetry> _pendingRetry = [];

    /// <summary>The pending verdicts of gossip blocks whose import has not settled, by the signed copy that carried them.</summary>
    /// <remarks>Only a block whose proposer signature verified keeps one; every slot tick drops the ended ones and ignores those no longer held.</remarks>
    private readonly Dictionary<ForkedSignedBeaconBlock, GossipVerdict> _gossipVerdicts = [with(ReferenceEqualityComparer.Instance)];

    /// <summary>Retains other signed copies oldest-first, counting them against the retry cap. Gossip IDs include signatures (p2p-interface.md message-id), so a forgery may arrive before the genuine copy.</summary>
    private readonly Dictionary<Hash256, List<PendingRetry>> _pendingRetryCopies = [];
    private int _pendingRetryCopyCount;

    /// <summary>Blocks fetched by root that wait in <see cref="_pendingByParent"/> behind a fetched ancestor, so they import as fetched; bounded like that queue.</summary>
    private readonly LruCache<Hash256, HeldFetchedBlock> _heldFetched = new(MaxPendingGossipBlocks, nameof(_heldFetched));

    private readonly Dictionary<Hash256, RangeSync.ColumnFetchRotation> _columnFetchRotations = [];

    private readonly Dictionary<Hash256, Task> _columnFetchesInFlight = [];
    private readonly Lock _columnFetchLock = new();
    private bool _columnFetchesStopped;

    /// <summary>Deferred blocks whose fetch was running when a custodian was admitted; the fetch asks again when it ends short, as that custodian may not be in its rotation.</summary>
    private readonly HashSet<Hash256> _fetchAgainOnEnd = [];

    private Hash256? _refusedFetchRoot;

    private readonly HashSet<Hash256> _columnWatched = [];

    private readonly HashSet<Hash256> _heldForPayload = [];

    /// <summary>Envelopes that answered <see cref="ExecutionPayloadEnvelopeImportResult.UnknownBlock"/>, held until the block they name imports.</summary>
    /// <remarks>specs/gloas/p2p-interface.md <c>execution_payload</c>: an envelope for a block not yet seen MAY be queued until the block is retrieved.</remarks>
    private readonly EnvelopeParking _pendingEnvelopesByBlock = new(MaxPendingEnvelopesPerBlock, MaxPendingEnvelopes);

    private readonly EnvelopeParking _pendingEnvelopeRetry = new(MaxPendingEnvelopesPerBlock, MaxPendingEnvelopes);

    private readonly LruCache<Hash256, ulong> _envelopeRequestedAtSlot = new(RecentEnvelopeRequestCapacity, "beacon sync envelope by-root requests");
    private readonly LruCache<Hash256, RangeSync.ColumnFetchRotation> _envelopePeerSelections = new(RecentEnvelopeRequestCapacity, "beacon sync envelope peers");
    private readonly LruCache<Hash256, int> _ancestorPeerSelections = new(RecentEnvelopeRequestCapacity, "beacon sync ancestor peers");

    private readonly LruCache<Hash256, RangeSync.ColumnFetchRotation> _rangeEnvelopePeerSelections = new(RecentEnvelopeRequestCapacity, "beacon sync range envelope peers");

    private readonly Dictionary<Hash256, ColumnRecovery> _columnRecovery = [];

    /// <summary>The checkpoint anchor's root, whose payload no import of this process recorded (specs/gloas/fork-choice.md get_forkchoice_store: <c>payloads={}</c>).</summary>
    private Hash256? _anchorRoot;

    /// <summary>The unknown parent roots whose backfill started, kept past the slot it started in while the parent is fetched, waits for a retry or is held.</summary>
    private readonly HashSet<Hash256> _backfilledParents = [];
    private int _backfillsThisSlot;
    private ulong _backfillSlot;

    private readonly Queue<ForkedSignedBeaconBlock> _heldForBackfill = new();

    /// <summary>The ancestor roots whose by-root fetch runs off the worker, with the chains waiting on each, gossip block first; a fetch ends with an <see cref="AncestorFetchedItem"/>.</summary>
    private readonly Dictionary<Hash256, List<(List<ForkedSignedBeaconBlock> Chain, List<IBeaconSyncPeer?> Sources)>> _ancestorFetches = [];


    private IBlockImporter? _importer;

    /// <summary>Answers the PTC of a head root and slot for the gossip router; tests script it, otherwise the <see cref="BlockImporter"/> reads its head state.</summary>
    internal Func<Hash256, ulong, ulong[]?>? PtcReader { get; set; }

    /// <summary>Reads the post-state of a head or justified root for the Beacon API; tests script it, otherwise the <see cref="BlockImporter"/> reads its held state.</summary>
    internal Func<Hash256, ForkedBeaconState?>? ApiStateReader { get; set; }
    internal Func<CheckpointRef, ForkedBeaconState?>? ApiCheckpointStateReader { get; set; }
    private CachedBeaconStateHasher? _apiCheckpointHasher;

    private volatile Tip _syncTip = new(Hash256.Zero, 0);

    /// <summary>Cancelled and replaced to restart range sync; see <see cref="ResumeRangeSyncFromHead"/>.</summary>
    private CancellationTokenSource _rangeSyncRestart = new();
    private ulong? _rangeSyncResumedAtSlot;
    private int _activeRangeSyncRounds;

    /// <summary>Cancelled and replaced to end the feed's wait between rounds without ending a round in flight; see <see cref="WakeRangeSyncForAncestors"/>.</summary>
    private CancellationTokenSource _rangeSyncWake = new();
    private ulong? _ancestorWakeSlot;

    /// <summary>The newest range-synced block that waits in <see cref="_pendingRetry"/> or is held under it, so a round starts past it; written by the worker, read by the feed.</summary>
    private volatile HeldRange? _rangeHeld;

    /// <summary>The range-synced blocks held on the chain of <see cref="_rangeHeld"/>, by root, with their suppliers; touched by the worker only.</summary>
    private readonly Dictionary<Hash256, RangeHeldBlock> _rangeHeldRoots = [];

    private readonly HashSet<Hash256> _heldColumnFetches = [];

    private readonly Queue<(Hash256 Root, SignedBeaconBlock Block)> _heldColumnFetchQueue = new();

    private readonly Dictionary<Hash256, ForkedSignedBeaconBlock> _refusedOnHeldFetch = [];

    private (ulong HeadSlot, ulong SinceSlot)? _headSlotSeen;
    private Hash256 _anchorExecutionHash = Hash256.Zero;
    private ulong _anchorSlot;
    private ulong _anchorCheckpointEpoch;
    private HeadView? _lastHead;
    // The slot whose payload the worker last prepared, two thirds into the slot before.
    private ulong _preparedSlot;
    private bool _elInSync;

    private (Hash256 Root, Hash256 ExecutionHash, bool Full)? _appliedValidHead;
    private (ForkchoiceHashes Hashes, long SentAtMs, PayloadStatusV1 Status)? _lastForkchoice;
    private ulong _forkchoiceHeadSlot;

    /// <summary>Whether the consensus head last sent to the execution layer is more than an epoch behind the wall clock.</summary>
    /// <remarks>Missed slots at the tip leave a synced head a few slots behind, and its execution head, such as an EMPTY Gloas head's bid parent, must still reach the execution layer.</remarks>
    internal bool IsForkchoiceHeadCatchingUp => slotClock.CurrentSlot > Volatile.Read(ref _forkchoiceHeadSlot) + spec.SlotsPerEpoch;

    /// <summary>How often an unchanged <c>forkchoiceUpdated</c> is still sent; well inside the EL's default 300 s CL liveness window.</summary>
    internal static readonly TimeSpan ForkchoiceResendInterval = TimeSpan.FromSeconds(60);
    private bool _importedSinceHeadStep;
    private bool _gossipHeadMayAdvanceTip;
    private int _importsSinceHeadStep;

    private long _headStepMs;
    private int _pendingCount;
    private ForkDigest _currentDigest;
    private byte[]? _digestBytes;
    private (ulong Epoch, ForkDigest Digest)? _nextRotation;
    private (ForkDigest Digest, bool Gloas)[] _gossipDigests = [];
    private ulong _reconciledEpoch;
    private bool _columnGossipStarted;
    private Func<string, ITopic>? _getTopic;
    private readonly DiscoveryNodeCustodySource _custody = new(discovery);
    private ulong _progressLogSlot;
    private long _progressLogMs;
    private long _blocksSinceProgressLog;
    private long _importMsSinceProgressLog;
    private ulong _newPayloadMsAtProgressLog;

    private sealed record Tip(Hash256 Root, ulong Slot);

    private sealed record HeldRange(Hash256 DeferredRoot, Tip Tip);

    internal abstract record WorkItem;
    internal sealed record RangeBlockItem(ForkedSignedBeaconBlock Block, IBeaconSyncPeer? Source = null, CancellationToken RoundToken = default) : WorkItem;
    // A gossip item carries its message's pending verdict, which the worker gives once the checks the router left to it finish.
    internal sealed record GossipBlockItem(ForkedSignedBeaconBlock Block, GossipVerdict? Verdict = null) : WorkItem;
    internal sealed record GossipAggregateItem(SignedAggregateAndProof Aggregate, GossipVerdict? Verdict = null) : WorkItem;
    internal sealed record GossipGloasAggregateItem(SignedAggregateAndProofGloas Aggregate, GossipVerdict? Verdict = null) : WorkItem;
    internal sealed record GossipAttesterSlashingItem(AttesterSlashing Slashing, GossipVerdict? Verdict = null) : WorkItem;
    internal sealed record GossipGloasAttesterSlashingItem(AttesterSlashingGloas Slashing, GossipVerdict? Verdict = null) : WorkItem;
    internal sealed record GossipPayloadAttestationItem(PayloadAttestationMessage Message, GossipVerdict? Verdict = null) : WorkItem;

    /// <summary>An unaggregated attestation already checked as <c>beacon_attestation_{subnet_id}</c> gossip and published; only fork choice is left.</summary>
    internal sealed record GossipAttestationItem(Attestation Attestation) : WorkItem;
    internal sealed record SlotTickItem(ulong Slot) : WorkItem;
    internal sealed record PrepareSlotItem(ulong Slot) : WorkItem;

    /// <summary>Asks for the unsigned block of <paramref name="Slot"/> on the head (<see cref="BeaconBlockProducer"/>), answered through <paramref name="Produced"/>.</summary>
    private sealed record ProduceBlockItem(ulong Slot, BlsSignature RandaoReveal, Hash256 Graffiti, TaskCompletionSource<ProducedBlock> Produced) : WorkItem;

    /// <summary><see cref="ProduceBlockItem"/> for a Gloas slot (<see cref="GloasBlockProducer"/>).</summary>
    private sealed record ProduceGloasBlockItem(ulong Slot, BlsSignature RandaoReveal, Hash256 Graffiti, TaskCompletionSource<ProducedGloasBlock> Produced) : WorkItem;

    /// <summary>A block request of either fork held until the tick of <paramref name="Slot"/> is applied.</summary>
    private sealed record EarlyProduction(ulong Slot, Func<CancellationToken, Task> Build, Func<Exception, bool> Refuse);

    /// <summary>A block this node published for a validator, with its data column sidecars: all of them in column order, or none for a block without blobs.</summary>
    private sealed record LocalBlockItem(SignedBeaconBlock Block, Hash256 Root, DataColumnSidecar[] Columns, TaskCompletionSource<bool> Integrated) : WorkItem;

    /// <summary>The sidecar pool holds every sampled column awaited for <paramref name="BlockRoot"/>; queued at most once per watch.</summary>
    internal sealed record ColumnsHeldItem(Hash256 BlockRoot) : WorkItem;

    /// <summary>A by-root column fetch for <paramref name="BlockRoot"/> ended; <paramref name="Complete"/> is whether every sampled column is then held, and <paramref name="Refused"/> the deferred block the full retry set could not hold.</summary>
    internal sealed record ColumnFetchEndedItem(Hash256 BlockRoot, bool Complete, ForkedSignedBeaconBlock? Refused = null) : WorkItem;

    /// <summary>The by-root fetch of the ancestor <paramref name="Root"/> ended; <paramref name="Block"/> is <c>null</c> when no peer returned it.</summary>
    internal sealed record AncestorFetchedItem(Hash256 Root, ForkedSignedBeaconBlock? Block, IBeaconSyncPeer? Source) : WorkItem;

    /// <summary><paramref name="Peer"/> was admitted; a deferred block missing a column it custodies is fetched from it now, not at the next slot tick.</summary>
    internal sealed record PeerAdmittedItem(IBeaconSyncPeer Peer) : WorkItem;

    private sealed record VoteWakeItem : WorkItem
    {
        public static readonly VoteWakeItem Instance = new();
    }

    /// <summary>A queued gossip vote; <paramref name="NewestSlotTick"/> is the newest slot tick queued before it.</summary>
    private readonly record struct QueuedVote(WorkItem Item, ulong NewestSlotTick, bool AheadOfTick);

    /// <summary>An execution payload envelope to import; <paramref name="Source"/> is the req/resp peer that served it, if any.</summary>
    internal abstract record EnvelopeItem(SignedExecutionPayloadEnvelope Envelope, IBeaconSyncPeer? Source) : WorkItem;
    internal sealed record GossipEnvelopeItem(SignedExecutionPayloadEnvelope Envelope, GossipVerdict? Verdict = null) : EnvelopeItem(Envelope, null);
    internal sealed record RangeEnvelopeItem(SignedExecutionPayloadEnvelope Envelope, IBeaconSyncPeer Source) : EnvelopeItem(Envelope, Source);
    internal sealed record FetchedEnvelopeItem(SignedExecutionPayloadEnvelope Envelope, IBeaconSyncPeer? Source) : EnvelopeItem(Envelope, Source);

    /// <param name="Origin">How the block reached this node, so every retry imports it the same way.</param>
    /// <param name="ServedBy">The peer that served a block fetched by root or by range, blamed if a retry finds it invalid.</param>
    /// <param name="AwaitsRegeneration">Whether the block waits for the next slot's regeneration budget rather than for data or a payload.</param>
    private readonly record struct PendingRetry(ForkedSignedBeaconBlock Block, ulong QueuedAtSlot, ImportOrigin Origin, IBeaconSyncPeer? ServedBy, bool AwaitsRegeneration);

    private sealed record HeldFetchedBlock(ForkedSignedBeaconBlock Block, IBeaconSyncPeer? ServedBy);

    private readonly record struct RangeHeldBlock(ForkedSignedBeaconBlock Block, IBeaconSyncPeer? Source);

    private enum TipUpdate : byte
    {
        Advance,
        SupersedeRange,
        FollowHead,
    }

    /// <summary>How a block reached this node, which decides the regeneration budget its import is charged to.</summary>
    private enum ImportOrigin
    {
        Gossip,
        Range,
        ByRoot,
    }

    private sealed record ColumnRecovery(ExecutionPayloadBid Bid, ulong QueuedAtSlot, ulong LastAttemptSlot, RangeSync.ColumnFetchRotation Rotation);

    /// <summary>Whether gossip has started; settable by tests to keep it from starting.</summary>
    internal bool GossipStarted { get; set; }
    /// <summary>A work item or vote that holds the worker at least this long is logged at Debug with what it was.</summary>
    internal TimeSpan SlowWorkItemThreshold { get; set; } = TimeSpan.FromSeconds(1);
    internal ForkDigest CurrentGossipDigest => _currentDigest;
    internal (Hash256 Root, ulong Slot) SyncTip => (_syncTip.Root, _syncTip.Slot);
    internal ChannelWriter<WorkItem> WorkWriter => _work.Writer;
    /// <summary>Completes when a work item is queued, without taking it; for tests that drive the worker by hand.</summary>
    internal ValueTask<bool> WaitForWorkAsync(CancellationToken token) => _work.Reader.WaitToReadAsync(token);
    /// <summary>The work items queued and not yet taken; for tests.</summary>
    internal int QueuedWorkCount => _work.Reader.Count;
    /// <summary>The votes queued and not yet taken; for tests.</summary>
    internal int QueuedVoteCount => _votes.Reader.Count + _pendingAttestations.Reader.Count + _heldAggregates.Reader.Count;
    /// <summary>The by-root column fetches running off the worker; for tests.</summary>
    internal int ColumnFetchesInFlight => _columnFetchesInFlight.Count;
    /// <summary>The by-root ancestor fetches running off the worker, bounded by <see cref="MaxConcurrentAncestorFetches"/>; for tests.</summary>
    internal int AncestorFetchesInFlight => _ancestorFetches.Count;
    /// <summary>The gossip blocks held for a parent, bounded by <see cref="MaxPendingGossipBlocks"/>; for tests.</summary>
    internal int PendingGossipBlockCount => _pendingCount;
    /// <summary>The blocks whose by-root column fetches are tracked, bounded by the retry set; for tests.</summary>
    internal int ColumnFetchRotationCount => _columnFetchRotations.Count;
    /// <summary>The blocks awaiting a data or engine retry, bounded by <see cref="MaxPendingRetryBlocks"/>; for tests.</summary>
    internal int PendingRetryBlockCount => _pendingRetry.Count + _pendingRetryCopyCount;
    /// <summary>The slot of the newest range-synced block held for a deferred block, or <c>null</c> when none is; for tests.</summary>
    internal ulong? RangeHeldSlot => _rangeHeld?.Tip.Slot;
    /// <summary>The held blocks waiting for a place among the by-root column fetches, bounded by <see cref="MaxRangeHeldBlocks"/>; for tests.</summary>
    internal int HeldColumnFetchQueueCount => _heldColumnFetchQueue.Count;

    /// <summary>Runs the full sync flow from the given anchor until cancelled.</summary>
    /// <param name="afterEngineKick">Runs once the execution layer has been pointed at the anchor and before any block is imported, so slow start-up work does not delay that first call.</param>
    public async Task RunAsync(ForkedBeaconState anchorState, ForkedSignedBeaconBlock anchorBlock, Hash256 anchorRoot, CancellationToken token, Action? afterEngineKick = null)
    {
        using CancellationTokenSource runCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task run = RunCoreAsync(anchorState, anchorBlock, anchorRoot, runCancellation.Token, afterEngineKick);
        Task timer = RunHeadSlotDelayTimerAsync(runCancellation.Token);
        try
        {
            await run;
        }
        finally
        {
            await runCancellation.CancelAsync();
            await StopColumnFetchesAsync();
            await columnRouter.DisposeAsync();
            await discovery.Stop();
            try
            {
                await timer;
            }
            catch (OperationCanceledException) when (runCancellation.IsCancellationRequested)
            {
                if (_logger.IsTrace) _logger.Trace("Beacon head delay timer stopped.");
            }
        }
    }

    private async Task RunCoreAsync(ForkedBeaconState anchorState, ForkedSignedBeaconBlock anchorBlock, Hash256 anchorRoot, CancellationToken token, Action? afterEngineKick)
    {
        // A run stopped before the kick must neither build the importer nor reach the execution layer.
        token.ThrowIfCancellationRequested();

        Initialize(importerFactory.Create(anchorState, anchorBlock, anchorRoot), anchorState, anchorBlock, anchorRoot);

        // Engine kick: point the execution layer at the anchor payload so it starts beacon/snap
        // syncing toward it; SYNCING is the expected (successful) answer here.
        if (_logger.IsInfo) _logger.Info($"Beacon sync starting from anchor slot {_anchorSlot} ({anchorRoot}); kicking execution layer with forkchoiceUpdated(head=safe=finalized={_anchorExecutionHash})");
        PayloadStatusV1? kick = await KickExecutionAsync(anchorRoot).WaitAsync(token);
        if (_logger.IsInfo) _logger.Info(kick is null ? "Engine kick failed; the next head step sends it again" : $"Engine kick returned {kick.Status}{(kick.Status == PayloadStatus.Syncing ? " - execution layer is syncing toward the anchor" : "")}");

        // A run stopped during the kick must not start the work that follows it.
        token.ThrowIfCancellationRequested();
        afterEngineKick?.Invoke();

        // Inbound peers connect and discovery fills while the replay runs; dials and range sync wait for the loops below.
        await StartComponentAsync(p2p.StartAsync, token);
        await StartComponentAsync(discovery.Start, token);

        await ReplayStoredBlocksAsync(token);

        // The loops only stop on cancellation, so a fault in any of them stops all the others
        // before it is propagated to the caller.
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task[] tasks =
        [
            RunWorkerAsync(linked.Token),
            PumpSlotTicksAsync(linked.Token),
            RunRangeSyncFeedAsync(linked.Token),
            peerManager.Run(linked.Token),
            RunDiscoveryDialLoopAsync(linked.Token),
        ];
        Task first = await Task.WhenAny(tasks);
        await linked.CancelAsync();
        foreach (Task task in tasks)
        {
            if (ReferenceEquals(task, first))
            {
                continue;
            }

            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("Beacon sync loop failed while stopping.", e);
            }
        }

        await first;
    }

    /// <summary>Wait before a networking component whose start failed, e.g. on a port in use, is started again.</summary>
    internal TimeSpan ComponentStartRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Runs <paramref name="start"/> until it succeeds or <paramref name="token"/> is cancelled, so a failed bind does not leave the node without a driver.</summary>
    internal async Task StartComponentAsync(Func<CancellationToken, Task> start, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await start(token);
                return;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                if (_logger.IsWarn) _logger.Warn($"Beacon networking startup failed: {CheckpointSync.DescribeCause(e)}; retrying in {ComponentStartRetryDelay.TotalSeconds:F0} s.");
                await Task.Delay(ComponentStartRetryDelay, token);
            }
        }
    }

    /// <summary>Binds the importer and anchor bookkeeping before <see cref="RunAsync"/> yields.</summary>
    /// <remarks>The Gloas anchor hash is its bid's parent_block_hash, equal to state.latest_block_hash
    /// (gloas/fork-choice.md notify_forkchoice_updated); its own payload may be unrevealed.</remarks>
    internal void Initialize(IBlockImporter importer, ForkedBeaconState anchorState, ForkedSignedBeaconBlock anchorBlock, Hash256 anchorRoot)
    {
        _importer = importer;
        rangeSync.VerifyBlockSignature = block => _importThread.RunAsync(() => (importer as BlockImporter)?.VerifyCachedProposerSignature(block));
        _anchorSlot = anchorBlock.Slot;
        _anchorRoot = anchorRoot;
        _anchorExecutionHash = anchorBlock switch
        {
            ForkedSignedBeaconBlock.OfFulu fulu => fulu.Block.Message!.Body!.ExecutionPayload!.BlockHash!,
            ForkedSignedBeaconBlock.OfGloas gloas => gloas.Block.Message!.Body!.SignedExecutionPayloadBid!.Message!.ParentBlockHash!,
            _ => throw new NotSupportedException($"Unhandled anchor block {anchorBlock.GetType().Name}"),
        };
        // The genesis block carries a default payload, so the execution genesis hash is only in the state's header.
        if (anchorState is ForkedBeaconState.OfFulu { State.LatestExecutionPayloadHeader.BlockHash: { } anchorExecutionHash }) _anchorExecutionHash = anchorExecutionHash;
        _anchorCheckpointEpoch = _anchorSlot / spec.SlotsPerEpoch + (_anchorSlot % spec.SlotsPerEpoch == 0 ? 0UL : 1UL);
        _syncTip = new Tip(anchorRoot, _anchorSlot);
        Volatile.Write(ref _publishedHeadSlot, _anchorSlot);
        RefreshHeadSlotDelay();
        _progressLogSlot = _anchorSlot;
        _progressLogMs = slotClock.UnixMilliseconds;
        _headStepMs = _progressLogMs;
        _newPayloadMsAtProgressLog = Metrics.BeaconChainNewPayloadMilliseconds;

        ulong epoch = slotClock.CurrentEpoch;
        _currentDigest = GossipTopics.CurrentDigest(spec, epoch);
        _digestBytes = null;
        _nextRotation = GossipTopics.NextRotation(spec, epoch);

        // The slot fork choice is ticked to counts as reached, so the votes of the slot before it are read now rather than a slot later.
        _appliedSlotTick = slotClock.CurrentSlot;
        _reachedSlotTick = _appliedSlotTick;
        Volatile.Write(ref _newestSlotTick, _appliedSlotTick);
        importer.OnSlotTick(_appliedSlotTick);
        statusHolder.EarliestAvailableSlotSource = EarliestAvailableSlot;
        if (engine is EngineDriver driver) driver.IsCatchingUp = () => IsForkchoiceHeadCatchingUp;
        StatusMessageV2 anchorStatus = new()
        {
            ForkDigest = _digestBytes ??= _currentDigest.ToArray(),
            FinalizedRoot = anchorRoot,
            FinalizedEpoch = _anchorCheckpointEpoch,
            HeadRoot = anchorRoot,
            HeadSlot = _anchorSlot,
        };
        statusHolder.CurrentStatus = anchorStatus;
        headSnapshots.Current = new HeadSnapshot(anchorStatus, null, Hash256.Zero, false)
        {
            ForkChoice = forkChoiceSnapshots.Current,
            State = headSnapshots.CaptureState ? ReadApiState(importer, anchorRoot, null) : null,
        };
    }

    /// <summary>The epoch a status advertises for <paramref name="finalized"/>.</summary>
    /// <remarks>
    /// get_forkchoice_store gives the anchor the epoch of its block's slot, but a checkpoint root is the latest block at or before
    /// its epoch's start slot (get_block_root), so an anchor block past its epoch's first slot is a checkpoint of a later epoch only.
    /// </remarks>
    private ulong AdvertisedFinalizedEpoch(CheckpointRef finalized) =>
        finalized.Root == _anchorRoot ? Math.Max(finalized.Epoch, _anchorCheckpointEpoch) : finalized.Epoch;

    /// <summary>The earliest held block, raised by incomplete columns once all retention blocks are held (fulu/p2p-interface.md Status v2).</summary>
    private ulong EarliestAvailableSlot()
    {
        ulong blocksFrom = Math.Min(_anchorSlot, columnBackfill.CompleteFrom ?? _anchorSlot);
        if (store.TryGetEarliestBlockSlot(out ulong retainedFrom)) blocksFrom = Math.Max(blocksFrom, retainedFrom);
        if (slotClock.CurrentEpoch < spec.FuluForkEpoch)
        {
            return blocksFrom;
        }

        ulong serveFrom = DataAvailabilityBoundary.ComputeStartSlot(slotClock.CurrentEpoch, spec);
        if (blocksFrom > serveFrom)
        {
            return blocksFrom;
        }

        ulong columnsFrom = Math.Min(columnPool.EarliestCompletelyServableSlot, slotClock.CurrentSlot + 1);
        return columnsFrom <= serveFrom ? BlobSidecarFloor(blocksFrom) : columnsFrom;
    }

    /// <summary>Pre-Fulu blob sidecars are not retained, so full block coverage still requires a Fulu floor (fulu/p2p-interface.md).</summary>
    private ulong BlobSidecarFloor(ulong blocksFrom)
    {
        ulong epoch = slotClock.CurrentEpoch;
        ulong blobWindowStart = (epoch >= DataAvailabilityBoundary.MinEpochsForBlobSidecarsRequests ? epoch - DataAvailabilityBoundary.MinEpochsForBlobSidecarsRequests : 0) * spec.SlotsPerEpoch;
        ulong fuluSlot = spec.FuluForkEpoch * spec.SlotsPerEpoch;
        return blocksFrom <= blobWindowStart && blobWindowStart < fuluSlot ? fuluSlot : blocksFrom;
    }

    /// <summary>Replays persisted canonical blocks from the anchor to the clock without refetching them.</summary>
    /// <remarks>Previously verified signatures are skipped; broken parent linkage stops a stale index tail for range sync.
    /// Each verified Gloas envelope follows its block, including the anchor's. If absent, a stored child building on its FULL parent supplies
    /// its parent's verified-payload evidence (see <see cref="IBlockImporter.Import"/>).</remarks>
    internal async Task ReplayStoredBlocksAsync(CancellationToken token)
    {
        IBlockImporter importer = _importer!;
        Hash256 expectedParent = _syncTip.Root;
        int replayed = 0;
        ulong wallSlot = slotClock.CurrentSlot;
        // Fork choice starts with no payloads (gloas/fork-choice.md get_forkchoice_store), so the anchor's stored envelope is imported first.
        if (TryReadStoredEnvelope(expectedParent, out SignedExecutionPayloadEnvelope? anchorEnvelope))
        {
            await ImportEnvelopeAsync(anchorEnvelope, token);
        }

        foreach (ulong slot in store.EnumerateCanonicalSlots(_syncTip.Slot + 1, wallSlot, token))
        {
            token.ThrowIfCancellationRequested();
            if (!store.TryGetCanonicalRoot(slot, out Hash256? root))
            {
                continue;
            }

            ForkedSignedBeaconBlock? block;
            try
            {
                if (!store.TryGetForkedBlock(root, out block)) break;
            }
            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
            {
                if (_logger.IsWarn) _logger.Warn($"Cannot replay stored block {root} at slot {slot}; range sync will refetch it: {e.Message}");
                break;
            }

            Hash256 actualRoot = block.ComputeMessageRoot();
            if (actualRoot != root)
            {
                if (_logger.IsWarn) _logger.Warn($"Stored block at slot {slot} is indexed under {root} but has root {actualRoot}; range sync will refetch it");
                break;
            }

            long startMs = Environment.TickCount64;
            long startedAt = Stopwatch.GetTimestamp();
            if (block.ParentRoot != expectedParent || await _importThread.RunAsync(() => importer.Import(block, root, verifySignatures: false)) != BlockImportResult.Imported)
            {
                break;
            }

            Interlocked.Increment(ref Metrics.BlocksImportedCount);
            Metrics.BeaconChainLastBlockImportMs = Environment.TickCount64 - startMs;
            if (Metrics.BeaconChainBlockImportMicros is not NoopMetricObserver)
            {
                Metrics.ObserveMicros(Metrics.BeaconChainBlockImportMicros, startedAt, StableStringLabel.Get("Replay"));
            }

            if (block is ForkedSignedBeaconBlock.OfGloas && TryReadStoredEnvelope(root, out SignedExecutionPayloadEnvelope? envelope))
            {
                await ImportEnvelopeAsync(envelope, token);
            }

            expectedParent = root;
            _syncTip = new Tip(root, slot);
            replayed++;
        }

        if (replayed > 0)
        {
            if (_logger.IsInfo) _logger.Info($"Replayed {replayed} canonical beacon blocks from the store up to slot {_syncTip.Slot}");
            await RunHeadStepAsync(token);
        }
    }

    private bool TryReadStoredEnvelope(Hash256 root, [NotNullWhen(true)] out SignedExecutionPayloadEnvelope? envelope)
    {
        try
        {
            return store.TryGetExecutionPayloadEnvelope(root, out envelope);
        }
        catch (InvalidDataException e)
        {
            if (_logger.IsWarn) _logger.Warn($"Stored execution payload envelope {root} is unreadable and is not replayed: {e.Message}");
            envelope = null;
            return false;
        }
    }

    /// <summary>The single consumer of the work and vote channels; completes when the work channel is completed or the token fires.</summary>
    /// <remarks>
    /// The work channel is completed once it stops, so a writer waiting for room in it fails instead of waiting for ever, and the locally
    /// published blocks it has not imported and the block requests it has not built are refused.
    /// </remarks>
    internal async Task RunWorkerAsync(CancellationToken token)
    {
        ChannelReader<WorkItem> reader = _work.Reader;
        RoutePeerAdmissions();
        try
        {
            while (await reader.WaitToReadAsync(token))
            {
                await ProcessQueuedAsync(token);
            }
        }
        finally
        {
            peerManager.PeerAdmitted -= OnPeerAdmitted;
            _work.Writer.TryComplete();
            // No slot tick follows, so the blocks already admitted, queued or held for their slot, are never imported.
            while (reader.TryRead(out WorkItem? item))
            {
                if (item is LocalBlockItem local) RefuseStopped(local);
            }

            foreach (LocalBlockItem early in _earlyLocalBlocks) RefuseStopped(early);
            _earlyLocalBlocks.Clear();
            foreach (EarlyProduction early in _earlyProductions)
                early.Refuse(ValidatorApiHead.NotReady("The node stopped before building the block."));
            _earlyProductions.Clear();
        }

        static void RefuseStopped(LocalBlockItem item) =>
            item.Integrated.TrySetException(ValidatorApiHead.NotReady("The block was published, but the node stopped before importing it."));
    }

    /// <summary>Queues each admitted peer for the worker; an admission the full queue refuses is left to the slot tick.</summary>
    internal void RoutePeerAdmissions() => peerManager.PeerAdmitted += OnPeerAdmitted;
    private void OnPeerAdmitted(IBeaconSyncPeer peer) => _work.Writer.TryWrite(new PeerAdmittedItem(peer));

    /// <summary>Processes a batch of eligible votes and up to <see cref="WorkItemsPerPass"/> work items, then updates
    /// the head after imports. Each slot tick also processes any remaining votes that precede it.</summary>
    internal async Task ProcessQueuedAsync(CancellationToken token)
    {
        // Votes first, so one queued before a slot tick is not checked against the next slot, but none queued after a tick the worker has not reached (gloas/fork-choice.md on_payload_attestation_message).
        for (int i = 0; i < VotesPerPass &&
            (TryReadVoteBefore(_votes.Reader, _reachedSlotTick + 1, out QueuedVote vote) ||
             TryReadVoteBefore(_pendingAttestations.Reader, _reachedSlotTick + 1, out vote) ||
             TryReadVoteBefore(_heldAggregates.Reader, _reachedSlotTick + 1, out vote)); i++)
        {
            await ProcessVoteAsync(vote, token);
        }

        for (int i = 0; i < WorkItemsPerPass && _work.Reader.TryRead(out WorkItem? item); i++)
        {
            if (item is SlotTickItem tick)
            {
                while (TryReadVoteBefore(_votes.Reader, tick.Slot, out QueuedVote vote))
                {
                    await ProcessVoteAsync(vote, token);
                }

                Volatile.Write(ref _reachedSlotTick, Math.Max(_reachedSlotTick, tick.Slot));
            }

            await ProcessItemAsync(item, token);
            if (item is SlotTickItem reachedTick)
            {
                while (TryReadVoteBefore(_pendingAttestations.Reader, reachedTick.Slot + 1, out QueuedVote vote) ||
                       TryReadVoteBefore(_heldAggregates.Reader, reachedTick.Slot + 1, out vote))
                {
                    await ProcessVoteAsync(vote, token);
                }

                foreach (EarlyProduction due in _earlyProductions.FindAll(early => early.Slot <= _appliedSlotTick))
                {
                    _earlyProductions.Remove(due);
                    await due.Build(token);
                }
            }
        }

        // Queued work already guarantees another pass and may still contain the wake. Once empty, rearm
        // before checking votes so an arrival racing this pass can wake the worker.
        if (!_work.Reader.TryPeek(out _))
        {
            Interlocked.Exchange(ref _voteWakeQueued, 0);
            if ((_votes.Reader.TryPeek(out QueuedVote next) && next.NewestSlotTick <= _reachedSlotTick) ||
                (_pendingAttestations.Reader.TryPeek(out QueuedVote pending) && pending.NewestSlotTick <= _reachedSlotTick) ||
                (_heldAggregates.Reader.TryPeek(out QueuedVote held) && held.NewestSlotTick <= _reachedSlotTick))
                WakeForVotes();
        }

        if (_importedSinceHeadStep)
        {
            long startMs = Environment.TickCount64;
            try
            {
                await RunHeadStepAsync(token);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                Interlocked.Increment(ref Metrics.WorkerFaultsCount);
                if (_logger.IsError) _logger.Error("Import worker failed on the head step and skipped it; the next pass runs it again.", e);
            }

            if (IsSlowForDebug(startMs, out long elapsedMs)) _logger.Debug($"Import worker spent {elapsedMs} ms on the head step");
        }
    }

    private bool TryReadVoteBefore(ChannelReader<QueuedVote> reader, ulong tickSlot, out QueuedVote vote)
    {
        if (!(reader.TryPeek(out vote) && vote.NewestSlotTick < tickSlot && reader.TryRead(out vote)))
        {
            return false;
        }

        if (vote.AheadOfTick)
        {
            Interlocked.Decrement(ref _votesAheadOfTick);
        }

        return true;
    }

    private async Task ProcessVoteAsync(QueuedVote vote, CancellationToken token)
    {
        try
        {
            await ProcessVoteCoreAsync(vote, token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            OnWorkerFault(vote.Item, e);
        }
    }

    // A tick skipped in a backlog never ran on_tick, but a vote queued after it is checked against that slot (gloas/fork-choice.md on_payload_attestation_message).
    private async Task ProcessVoteCoreAsync(QueuedVote vote, CancellationToken token)
    {
        if (vote.NewestSlotTick > _appliedSlotTick)
        {
            _appliedSlotTick = vote.NewestSlotTick;
            _importer!.OnSlotTick(vote.NewestSlotTick);
            await RunHeadStepAsync(token);
        }
        else if (_importer!.IsHeadStale || _importedSinceHeadStep)
        {
            await RunHeadStepAsync(token);
        }

        await ProcessItemAsync(vote.Item, token);
    }

    private async Task ProcessItemAsync(WorkItem item, CancellationToken token)
    {
        try
        {
            await ProcessItemCoreAsync(item, token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            OnWorkerFault(item, e);
        }
    }

    /// <summary>Skips a work item whose handling threw, so one fault does not stop the worker.</summary>
    /// <remarks>A local fault is not charged to the sender: the item's pending gossip verdict is ignored, which caches the message id so a copy that faults the same way is not checked again for free.</remarks>
    private void OnWorkerFault(WorkItem item, Exception e)
    {
        Interlocked.Increment(ref Metrics.WorkerFaultsCount);
        if (_logger.IsError) _logger.Error($"Import worker failed on {DescribeWorkItem(item)} ({item.GetType().Name}) and skipped it.", e);
        GossipVerdict? verdict = item switch
        {
            GossipBlockItem gossip => gossip.Verdict,
            GossipAggregateItem aggregate => aggregate.Verdict,
            GossipGloasAggregateItem aggregate => aggregate.Verdict,
            GossipAttesterSlashingItem slashing => slashing.Verdict,
            GossipGloasAttesterSlashingItem slashing => slashing.Verdict,
            GossipPayloadAttestationItem payloadAttestation => payloadAttestation.Verdict,
            GossipEnvelopeItem envelope => envelope.Verdict,
            _ => null,
        };
        verdict?.Complete(MessageValidity.Ignored);
    }

    private async Task ProcessItemCoreAsync(WorkItem item, CancellationToken token)
    {
        long startMs = Environment.TickCount64;
        switch (item)
        {
            case RangeBlockItem range:
                if (!range.RoundToken.IsCancellationRequested)
                {
                    await ImportRangeBlockAsync(range, token);
                }
                break;
            case GossipBlockItem early when slotClock.UnixMilliseconds + GossipRouter.MaximumGossipClockDisparityMs < slotClock.SlotStartMilliseconds(early.Block.Slot):
                _earlyGossipBlocks.Add(early);
                break;
            case GossipBlockItem gossip:
                await ProcessGossipBlockAsync(gossip.Block, token, gossip.Verdict);
                break;
            case GossipAggregateItem { Aggregate: { Message: { Aggregate: { } vote } message } aggregate } aggregateItem:
                bool? aggregateAccepted = gossipSeen.IsAggregateSeen(vote.Data!, vote.CommitteeBits!, vote.AggregationBits!, message.AggregatorIndex) ? null : _importer!.OnGossipAggregate(aggregate);
                if (aggregateAccepted == true)
                {
                    gossipSeen.MarkAggregateSeen(vote.Data!, vote.CommitteeBits!, vote.AggregationBits!, message.AggregatorIndex);
                    blockAttestations.Add(vote);
                }

                Settle(aggregateItem.Verdict, aggregateAccepted);
                break;
            case GossipGloasAggregateItem { Aggregate: { Message: { Aggregate: { } vote } message } aggregate } gloasAggregateItem:
                bool? gloasAggregateAccepted = gossipSeen.IsAggregateSeen(vote.Data!, vote.CommitteeBits!, vote.AggregationBits!, message.AggregatorIndex) ? null : _importer!.OnGossipAggregate(aggregate);
                if (gloasAggregateAccepted == true)
                {
                    gossipSeen.MarkAggregateSeen(vote.Data!, vote.CommitteeBits!, vote.AggregationBits!, message.AggregatorIndex);
                }

                Settle(gloasAggregateItem.Verdict, gloasAggregateAccepted);
                break;
            case GossipAttesterSlashingItem { Slashing: AttesterSlashing slashing } slashingItem:
                // ethereum/consensus-specs p2p-interface.md: "[IGNORE] At least one index in the intersection has not yet been seen".
                bool? slashingAccepted = gossipSeen.HasUnseenSlashingIndex(slashing.Attestation1!.AttestingIndices!, slashing.Attestation2!.AttestingIndices!, out _)
                    ? _importer!.OnGossipAttesterSlashing(slashing) : null;
                if (slashingAccepted == true)
                {
                    MarkSlashedIndicesSeen(slashing.Attestation1!.AttestingIndices!, slashing.Attestation2!.AttestingIndices!);
                    await RunHeadStepAsync(token);
                }

                Settle(slashingItem.Verdict, slashingAccepted);
                break;
            case GossipGloasAttesterSlashingItem { Slashing: AttesterSlashingGloas slashing } gloasSlashingItem:
                // ethereum/consensus-specs p2p-interface.md: "[IGNORE] At least one index in the intersection has not yet been seen".
                bool? gloasSlashingAccepted = gossipSeen.HasUnseenSlashingIndex(slashing.Attestation1!.AttestingIndices!, slashing.Attestation2!.AttestingIndices!, out _)
                    ? _importer!.OnGossipAttesterSlashing(slashing) : null;
                if (gloasSlashingAccepted == true)
                {
                    MarkSlashedIndicesSeen(slashing.Attestation1!.AttestingIndices!, slashing.Attestation2!.AttestingIndices!);
                    await RunHeadStepAsync(token);
                }

                Settle(gloasSlashingItem.Verdict, gloasSlashingAccepted);
                break;
            case GossipPayloadAttestationItem payloadAttestation:
                if (gossipSeen.GetSettledPayloadAttestationValidity(payloadAttestation.Message) is { } settledVote)
                {
                    payloadAttestation.Verdict?.Complete(settledVote);
                    break;
                }

                bool? voteAccepted = _importer!.OnGossipPayloadAttestation(payloadAttestation.Message);
                if (voteAccepted == true)
                {
                    gossipSeen.MarkPayloadAttestationVerified(payloadAttestation.Message);
                    payloadAttestations.Add(payloadAttestation.Message);
                }
                else if (voteAccepted == false)
                {
                    gossipSeen.MarkPayloadAttestationRejected(payloadAttestation.Message);
                }

                Settle(payloadAttestation.Verdict, voteAccepted);
                break;
            case GossipAttestationItem attestation:
                _importer!.OnGossipAttestation(attestation.Attestation);
                break;
            // on_tick steps through every skipped slot, so only the newest tick of a backlog needs the per-slot work;
            // each older one would send another forkchoiceUpdated for the same head.
            case SlotTickItem tick when tick.Slot >= Volatile.Read(ref _newestSlotTick):
                _appliedSlotTick = tick.Slot;
                await ProcessSlotAsync(tick.Slot, token);
                break;
            case EnvelopeItem envelope:
                await ImportEnvelopeItemAsync(envelope, token);
                break;
            case PrepareSlotItem prepare when prepare.Slot == slotClock.CurrentSlot + 1:
                if (_importer is BlockImporter importer && _lastHead is { } currentHead)
                {
                    importer.PrepareNextSlot(currentHead.HeadRoot, prepare.Slot);
                    _preparedSlot = prepare.Slot;
                    await PreparePayloadAsync(importer, currentHead, prepare.Slot);
                }
                break;
            case ProduceBlockItem produce:
                await ProduceBlockAsync(produce.Slot, produce.Produced, (importer, head, sent) =>
                    beaconBlockProducer.ProduceAsync(importer, head.HeadRoot, sent.Head, sent.Safe, sent.Finalized, produce.Slot, produce.RandaoReveal, produce.Graffiti), token);
                break;
            case ProduceGloasBlockItem produce:
                await ProduceBlockAsync(produce.Slot, produce.Produced, (importer, head, sent) =>
                {
                    // The build may move the execution head back to the payload before the head's, so the next head step must send the head again.
                    _lastForkchoice = null;
                    return gloasBlockProducer.ProduceAsync(importer, head, sent.Head, sent.Safe, sent.Finalized, produce.Slot, produce.RandaoReveal, produce.Graffiti);
                }, token);
                break;
            case LocalBlockItem local:
                await ImportLocalBlockAsync(local, token);
                break;
            case ColumnsHeldItem held:
                // The pool dropped the fired watch; one a re-arm set since is dropped too, so none is orphaned.
                if (_columnWatched.Remove(held.BlockRoot))
                {
                    columnPool.Unwatch(held.BlockRoot);
                }

                await RetryOnColumnsAsync(held.BlockRoot, token);
                break;
            case AncestorFetchedItem fetched:
                await OnAncestorFetchedAsync(fetched, token);
                break;
            case PeerAdmittedItem admitted:
                FetchDeferredColumnsFrom(admitted.Peer, token);
                break;
            case ColumnFetchEndedItem ended:
                lock (_columnFetchLock) _columnFetchesInFlight.Remove(ended.BlockRoot);
                if (_heldColumnFetches.Remove(ended.BlockRoot))
                {
                    StartHeldColumnFetches(token);
                }

                bool fetchAgain = _fetchAgainOnEnd.Remove(ended.BlockRoot);
                if (ended.Refused is not null)
                {
                    _refusedFetchRoot = null;
                }

                ForkedSignedBeaconBlock? refusedBlock = ended.Refused;
                if (_refusedOnHeldFetch.Remove(ended.BlockRoot, out ForkedSignedBeaconBlock? carried))
                {
                    refusedBlock ??= carried;
                }

                if (ended.Complete)
                {
                    _columnRecovery.Remove(ended.BlockRoot);
                    await RetryOnColumnsAsync(ended.BlockRoot, token);
                    if (refusedBlock is { } refused && !_pendingRetry.ContainsKey(ended.BlockRoot) && !_importer!.IsKnown(ended.BlockRoot))
                    {
                        await ImportBlockAsync(refused, token, retryingOnColumns: true);
                    }
                }
                else if (fetchAgain && _pendingRetry.TryGetValue(ended.BlockRoot, out PendingRetry waiting))
                {
                    AwaitColumns(waiting.Block, ended.BlockRoot, token);
                }

                break;
        }

        if (IsSlowForDebug(startMs, out long elapsedMs)) _logger.Debug($"Import worker spent {elapsedMs} ms on {DescribeWorkItem(item)}");
    }

    private bool IsSlowForDebug(long startMs, out long elapsedMs)
    {
        elapsedMs = Environment.TickCount64 - startMs;
        return elapsedMs >= SlowWorkItemThreshold.TotalMilliseconds && _logger.IsDebug;
    }

    private static string DescribeWorkItem(WorkItem item) => item switch
    {
        GossipAggregateItem { Aggregate.Message.Aggregate.Data: { Target: { } target } data } => $"a gossip aggregate for slot {data.Slot} with target epoch {target.Epoch} root {target.Root}",
        GossipGloasAggregateItem { Aggregate.Message.Aggregate.Data: { Target: { } target } data } => $"a gossip aggregate for slot {data.Slot} with target epoch {target.Epoch} root {target.Root}",
        RangeBlockItem range => $"the range block at slot {range.Block.Slot}",
        GossipBlockItem gossip => $"the gossip block at slot {gossip.Block.Slot}",
        SlotTickItem tick => $"the slot tick of slot {tick.Slot}",
        GossipPayloadAttestationItem { Message.Data: { } data } => $"a payload attestation for block {data.BeaconBlockRoot} at slot {data.Slot}",
        EnvelopeItem envelope => $"the execution payload envelope for block {envelope.Envelope.Message?.BeaconBlockRoot}",
        ColumnsHeldItem held => $"the held columns of block {held.BlockRoot}",
        ColumnFetchEndedItem ended => $"the ended column fetch of block {ended.BlockRoot}",
        AncestorFetchedItem fetched => $"the fetched ancestor {fetched.Root}",
        _ => item.GetType().Name,
    };

    private static void Settle(GossipVerdict? verdict, bool? accepted) => verdict?.Complete(accepted switch
    {
        true => MessageValidity.Accepted,
        // ethereum/consensus-specs p2p-interface.md: "[REJECT] The signature is valid"; null preserves IGNORE for unavailable dependencies.
        false => MessageValidity.Rejected,
        null => MessageValidity.Ignored,
    });

    /// <summary>Settles a block verdict after proposer verification. Only a verified block waiting on its parent payload keeps a verdict; proven gossip rejection charges the sender, while unavailable dependencies are ignored (p2p-interface.md beacon_block).</summary>
    private void SettleBlockVerdict(ForkedSignedBeaconBlock block, BlockImportResult result, bool rejectGossip)
    {
        if (_gossipVerdicts.Count == 0 || result is BlockImportResult.ParentPayloadUnverified || !_gossipVerdicts.Remove(block, out GossipVerdict? verdict))
        {
            return;
        }

        verdict.Complete(result is BlockImportResult.Imported or BlockImportResult.EngineUnavailable or BlockImportResult.FutureSlot
            ? MessageValidity.Accepted
            // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] The proposer signature is valid"; full import validity alone cannot reject gossip.
            : result == BlockImportResult.Invalid && rejectGossip ? MessageValidity.Rejected : MessageValidity.Ignored);
    }

    private void IgnoreBlockVerdict(ForkedSignedBeaconBlock block)
    {
        if (_gossipVerdicts.Remove(block, out GossipVerdict? verdict))
        {
            verdict.Complete(MessageValidity.Ignored);
        }
    }

    private void TrackGossipVerdict(ForkedSignedBeaconBlock block, GossipVerdict? verdict)
    {
        if (verdict is not null && !verdict.IsCompleted && !_gossipVerdicts.TryAdd(block, verdict))
        {
            verdict.Complete(MessageValidity.Ignored);
        }
    }

    private void SweepGossipVerdicts()
    {
        foreach ((ForkedSignedBeaconBlock block, GossipVerdict verdict) in _gossipVerdicts.ToArray())
        {
            if (verdict.IsCompleted || !IsHeld(block))
            {
                _gossipVerdicts.Remove(block);
                verdict.Complete(MessageValidity.Ignored);
            }
        }

        bool IsHeld(ForkedSignedBeaconBlock block) =>
            (_pendingRetry.TryGetValue(block.ComputeMessageRoot(), out PendingRetry retry) && ReferenceEquals(retry.Block, block))
            || (_pendingByParent.TryGetValue(block.ParentRoot, out List<ForkedSignedBeaconBlock>? siblings) && siblings.Contains(block));
    }

    // phase0/p2p-interface.md attester_slashing: the seen set holds the intersecting indices of slashings whose signatures verified.
    private void MarkSlashedIndicesSeen(ulong[] indices1, ulong[] indices2)
    {
        HashSet<ulong> second = [.. indices2];
        List<ulong> intersecting = [];
        foreach (ulong index in indices1)
        {
            if (second.Contains(index))
            {
                intersecting.Add(index);
            }
        }

        gossipSeen.MarkSlashedIndicesSeen(intersecting);
    }

    private async Task ImportRangeBlockAsync(RangeBlockItem item, CancellationToken token)
    {
        ForkedSignedBeaconBlock block = item.Block;
        BlockImportResult result = await ImportBlockAsync(block, token, rangeItem: item);
        if (result is not (BlockImportResult.DataUnavailable or BlockImportResult.EngineUnavailable or BlockImportResult.ParentPayloadUnverified or BlockImportResult.FutureSlot or BlockImportResult.UnknownParent))
        {
            return;
        }

        Hash256 root = block.ComputeMessageRoot();
        HeldRange? held = _rangeHeld;
        Hash256 deferredRoot;
        if (result == BlockImportResult.UnknownParent)
        {
            // A block a restarted round delivers again is held once, but still extends the chain the round rebuilds.
            bool alreadyHeld = false;
            if (_pendingByParent.TryGetValue(block.ParentRoot, out List<ForkedSignedBeaconBlock>? siblings))
            {
                foreach (ForkedSignedBeaconBlock sibling in siblings)
                {
                    if (sibling.ComputeMessageRoot() != root) continue;
                    alreadyHeld = true;
                    break;
                }
            }

            // A child links to the newest held block, or to a deferred block, whose chain it then starts.
            if (held is not null && block.ParentRoot == held.Tip.Root)
            {
                deferredRoot = held.DeferredRoot;
            }
            else if (_pendingRetry.ContainsKey(block.ParentRoot))
            {
                deferredRoot = block.ParentRoot;
            }
            else
            {
                return;
            }

            if (!alreadyHeld && (_pendingCount >= MaxRangeHeldBlocks || !QueuePendingGossipBlock(block)))
            {
                return;
            }
        }
        else if (_pendingRetry.ContainsKey(root))
        {
            deferredRoot = root;
        }
        else
        {
            return;
        }

        if (held is null || block.Slot > held.Tip.Slot)
        {
            if (held?.DeferredRoot != deferredRoot)
            {
                ClearRangeHeldRoots();
            }

            _rangeHeld = new HeldRange(deferredRoot, new Tip(root, block.Slot));
        }

        // A block waiting on another chain's deferred block must not take this chain over.
        if (_rangeHeld?.DeferredRoot == deferredRoot && _rangeHeldRoots.TryAdd(root, new RangeHeldBlock(block, item.Source)) && result == BlockImportResult.UnknownParent)
        {
            QueueHeldColumnFetch(block, root, token);
        }
    }

    private void QueueHeldColumnFetch(ForkedSignedBeaconBlock block, Hash256 root, CancellationToken token)
    {
        if (block is ForkedSignedBeaconBlock.OfFulu { Block: { Message.Body.BlobKzgCommitments.Length: > 0 } signed })
        {
            _heldColumnFetchQueue.Enqueue((root, signed));
            StartHeldColumnFetches(token);
        }
    }

    private void StartHeldColumnFetches(CancellationToken token)
    {
        while (_heldColumnFetches.Count < MaxConcurrentHeldColumnFetches && _heldColumnFetchQueue.TryDequeue(out (Hash256 Root, SignedBeaconBlock Block) next))
        {
            Hash256 root = next.Root;
            SignedBeaconBlock signed = next.Block;
            // A block that left the held chain meanwhile needs nothing ahead of its turn.
            if (_rangeHeldRoots.ContainsKey(root) && StartColumnFetch(root, fetchToken => rangeSync.FetchColumnsByRootAsync(root, signed, fetchToken), token))
            {
                _heldColumnFetches.Add(root);
            }
        }
    }

    private void FetchDeferredColumnsFrom(IBeaconSyncPeer peer, CancellationToken token)
    {
        if (_pendingRetry.Count == 0 || _custody.Current is not { } custody)
        {
            return;
        }

        PeerColumnCustody peerCustody = peer.Custody;
        foreach ((Hash256 root, PendingRetry retry) in _pendingRetry.ToArray())
        {
            foreach (ulong column in custody.SampledColumns)
            {
                if (!peerCustody.Custodies(column) || columnPool.TryGet(root, column, out _)) continue;
                if (_columnFetchesInFlight.ContainsKey(root))
                {
                    _fetchAgainOnEnd.Add(root);
                }
                else
                {
                    AwaitColumns(retry.Block, root, token);
                }
                break;
            }
        }
    }

    /// <summary>Imports a block, drains its waiting children on success, and records data, parent-payload, future-slot or engine deferrals for retry.</summary>
    /// <param name="retryingOnColumns">A column-triggered retry; repeated deferral waits for a tick instead of watching and fetching again.</param>
    /// <param name="servedBy">The peer serving a by-root block; null otherwise.</param>
    /// <param name="otherCopyPending">Another signed copy still waits, so refusal must preserve its held children.</param>
    /// <param name="knownRoot">The message root computed for this work item or retained as its retry key.</param>
    internal async Task<BlockImportResult> ImportBlockAsync(ForkedSignedBeaconBlock block, CancellationToken token, bool retryingOnColumns = false, RangeBlockItem? rangeItem = null, bool fetchedByRoot = false, IBeaconSyncPeer? servedBy = null, bool otherCopyPending = false, Hash256? knownRoot = null)
    {
        try
        {
            return await ImportBlockCoreAsync(block, token, retryingOnColumns, rangeItem, fetchedByRoot, servedBy, otherCopyPending, knownRoot);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A held gossip copy resumed by another work item: a local fault is not charged to its sender, but its id is cached so a copy that faults the same way is not checked again for free.
            if (_gossipVerdicts.Remove(block, out GossipVerdict? tracked)) tracked.Complete(MessageValidity.Ignored);
            throw;
        }
    }

    private async Task<BlockImportResult> ImportBlockCoreAsync(ForkedSignedBeaconBlock block, CancellationToken token, bool retryingOnColumns, RangeBlockItem? rangeItem, bool fetchedByRoot, IBeaconSyncPeer? servedBy, bool otherCopyPending, Hash256? knownRoot)
    {
        Hash256 root = knownRoot ?? block.ComputeMessageRoot();
        long startMs = Environment.TickCount64;
        long startedAt = Stopwatch.GetTimestamp();
        // Provenance follows the exact signed block: a copy from gossip under the same message root may carry another signature.
        bool isQueued = _pendingRetry.TryGetValue(root, out PendingRetry queued) && IsSameSignedBlock(queued.Block, block);
        HeldFetchedBlock? heldFetched = _heldFetched.TryGet(root, out HeldFetchedBlock? held) && IsSameSignedBlock(held.Block, block) ? held : null;
        if (heldFetched is not null)
        {
            _heldFetched.Delete(root);
        }

        bool isRangeHeld = _rangeHeldRoots.TryGetValue(root, out RangeHeldBlock rangeHeld) && IsSameSignedBlock(rangeHeld.Block, block);
        ImportOrigin origin = fetchedByRoot || heldFetched is not null ? ImportOrigin.ByRoot
            : rangeItem is not null || isRangeHeld ? ImportOrigin.Range
            : isQueued ? queued.Origin
            : ImportOrigin.Gossip;
        IBeaconSyncPeer? rangeSource = rangeItem is not null ? rangeItem.Source : isRangeHeld ? rangeHeld.Source : null;
        servedBy ??= (origin == ImportOrigin.Range ? rangeSource : null) ?? (isQueued ? queued.ServedBy : heldFetched?.ServedBy);
        (BlockImportResult result, ImportRefusal refusal, bool rejectGossip) = await _importThread.RunAsync(() =>
        {
            BlockImportResult imported = origin == ImportOrigin.Gossip
                ? _importer!.Import(block, root, verifySignatures: true)
                : _importer!.ImportRequested(block, root, fetchedByRoot: origin == ImportOrigin.ByRoot);
            return (imported, _importer!.LastRefusal, _importer.RejectGossip);
        });
        // Only a spent budget waits for the next slot; a missing key or a state that cannot be regenerated stays refused.
        bool regenerationDeferred = origin == ImportOrigin.ByRoot && result == BlockImportResult.UnknownParent && refusal == ImportRefusal.RegenerationBudget;

        // These results come after the importer verified the proposer signature.
        if (result is BlockImportResult.Imported or BlockImportResult.EngineUnavailable or BlockImportResult.ParentPayloadUnverified or BlockImportResult.FutureSlot)
        {
            gossipSeen.MarkProposalSeen(block.Slot, block.ProposerIndex);
        }

        SettleBlockVerdict(block, result, rejectGossip);
        if (block is ForkedSignedBeaconBlock.OfGloas) columnRouter.RetryPendingGloas();

        PendingRetry? promoted = null;
        if (result == BlockImportResult.Imported)
        {
            Interlocked.Increment(ref Metrics.BlocksImportedCount);
            Metrics.BeaconChainLastBlockImportMs = Environment.TickCount64 - startMs;
            if (Metrics.BeaconChainBlockImportMicros is not NoopMetricObserver)
            {
                Metrics.ObserveMicros(Metrics.BeaconChainBlockImportMicros, startedAt, StableStringLabel.Get(origin.ToString()));
            }
            _importMsSinceProgressLog += Metrics.BeaconChainLastBlockImportMs;
            _pendingRetry.Remove(root);
            RemoveRetryCopies(root);
            _rangeHeldRoots.Remove(root);
            if (TrackColumnRecovery(root, block) is { } recovery)
            {
                RecoverColumns(root, recovery, slotClock.CurrentSlot, token);
            }

            await OnImportedAsync(root, block.Slot, token, origin != ImportOrigin.Gossip ? TipUpdate.Advance
                : block.ParentRoot == _syncTip.Root ? TipUpdate.SupersedeRange : TipUpdate.FollowHead);
            // After the held children imported or deferred in turn, so a child that waits takes the chain over first.
            ReleaseRangeHeld(root);
        }
        else if (regenerationDeferred || result is BlockImportResult.DataUnavailable or BlockImportResult.EngineUnavailable or BlockImportResult.ParentPayloadUnverified or BlockImportResult.FutureSlot)
        {
            if (origin == ImportOrigin.Gossip && result == BlockImportResult.DataUnavailable
                && (rangeSync.VerifyBlockSignature is null || await rangeSync.VerifyBlockSignature(block) != true))
                return result;

            if (!QueuePendingRetry(root, block, origin, servedBy, regenerationDeferred))
            {
                ReleaseImporterDeferral(root);
                DropPendingChildren(root, "the retry set is full");
                // The refused block's own fetch feeds back one import attempt; that attempt never fetches again, so the set stays the only place a block waits.
                if (result == BlockImportResult.DataUnavailable && !retryingOnColumns)
                {
                    AwaitColumns(block, root, token, refused: true);
                }
            }
            // A child of a deferred parent waits on that parent's import, not on an envelope fork choice could record.
            else if (result == BlockImportResult.ParentPayloadUnverified
                && _importer!.IsKnown(block.ParentRoot)
                && await RecoverParentEnvelopeAsync(block.ParentRoot, token)
                && _importer!.IsKnown(root))
            {
                // The recovered envelope re-drove this block from the retry set, so the caller must see it imported.
                return BlockImportResult.Imported;
            }
            else if (result == BlockImportResult.DataUnavailable && !retryingOnColumns)
            {
                if (origin == ImportOrigin.Gossip) gossipSeen.MarkProposalSeen(block.Slot, block.ProposerIndex);
                AwaitColumns(block, root, token);
            }

            // The walks waiting on this block's fetch hold their blocks behind it now, not when the fetch ends.
            if (IsWaitingForPayload(root))
            {
                await ResumeAncestorWalksAsync(root, token);
            }
        }
        else
        {
            // A retried block answers UnknownParent once its parent's state is gone, so it never imports.
            // Only the queued signed block itself leaves the retry set; an invalid copy under its root does not.
            bool wasRetried = isQueued && _pendingRetry.Remove(root);
            // A copy under another signature may be the genuine block, so it waits in place of an invalid queued copy.
            promoted = wasRetried && result == BlockImportResult.Invalid ? PromoteRetryCopy(root) : null;
            if (wasRetried && promoted is null)
            {
                RemoveRetryCopies(root);
            }
            else if (!isQueued && result == BlockImportResult.Invalid)
            {
                RemoveRetryCopy(root, block);
            }

            bool otherCopyQueued = otherCopyPending || _pendingRetry.ContainsKey(root);
            if (origin == ImportOrigin.ByRoot)
            {
                BlameInvalidFetchedBlock(result, refusal, servedBy, root);
            }

            // Rejection of the last deferred copy ends its held chain regardless of the copy's origin.
            if (result == BlockImportResult.Invalid && (rangeItem is not null || isRangeHeld || (_rangeHeld?.DeferredRoot == root && !otherCopyQueued)))
            {
                _rangeHeld = null;
                ClearRangeHeldRoots();
                EndRangeSyncRound();
            }

            // The copy range sync delivered answers for its supplier whatever other route also brought it; another signed copy does not.
            // A range copy waiting for a retry keeps its supplier once the held chain is gone, as when another range copy failed first.
            bool queuedRangeCopy = isQueued && queued.Origin == ImportOrigin.Range;
            if (result == BlockImportResult.Invalid && (rangeItem is not null || isRangeHeld || queuedRangeCopy))
            {
                if (refusal != ImportRefusal.LocalAdmission)
                {
                    (rangeItem is not null || isRangeHeld ? rangeSource : queued.ServedBy)?.ReportFailure(PeerFailureReason.ProtocolViolation, $"Invalid range block at slot {block.Slot}");
                }
            }
            // A promoted copy still waits under the root, so the held chain waits with it.
            else if (wasRetried && promoted is null)
            {
                ReleaseRangeHeld(root);
            }

            // The children wait on the queued copy, which an invalid copy with another signature says nothing about.
            if (!otherCopyQueued && (result == BlockImportResult.Invalid || (wasRetried && result == BlockImportResult.UnknownParent)))
            {
                DropPendingChildren(root, result == BlockImportResult.Invalid ? "it is invalid" : "its parent is no longer known");
            }
        }

        // Kept only while the block waits for a retry, which bounds the rotations to MaxPendingRetryBlocks.
        if (!_pendingRetry.ContainsKey(root))
        {
            _columnFetchRotations.Remove(root);
            ReleaseColumnWatch(root);
            // A held block that failed to import no longer holds its backfill, so a later child may fetch another copy.
            ReleaseBackfill(root);
        }

        // The promoted copy now stands for the root, so a caller walking on to its children acts on its result.
        if (promoted is { } next)
        {
            return await ImportBlockAsync(next.Block, token, retryingOnColumns, knownRoot: root);
        }

        return result;
    }

    /// <summary>Watches sampled columns and fetches missing ones with bounded custodian rotation. New and previously unsuccessful custodians remain eligible (fulu/das-core.md).</summary>
    /// <param name="refused">Whether the retry set refused the block: it is neither watched nor given a stored rotation, and the fetch ends with an import attempt of it.</param>
    private void AwaitColumns(ForkedSignedBeaconBlock block, Hash256 root, CancellationToken token, bool refused = false)
    {
        if (block is not ForkedSignedBeaconBlock.OfFulu { Block: { Message.Body.BlobKzgCommitments.Length: > 0 } signed })
        {
            return;
        }

        // A held block's fetch ahead of its turn may still run: its end retries this block, so a second fetch would only duplicate it.
        bool heldFetchRunning = _heldColumnFetches.Contains(root);
        RangeSync.ColumnFetchRotation? rotation;
        if (refused)
        {
            if (heldFetchRunning)
            {
                _refusedOnHeldFetch[root] = block;
                return;
            }

            if (_refusedFetchRoot is not null)
            {
                return;
            }

            rotation = new RangeSync.ColumnFetchRotation(slotClock);
        }
        else
        {
            WatchColumns(root, gloas: false);
            if (heldFetchRunning)
            {
                _fetchAgainOnEnd.Add(root);
                return;
            }

            if (!_columnFetchRotations.TryGetValue(root, out rotation))
            {
                _columnFetchRotations[root] = rotation = new RangeSync.ColumnFetchRotation(slotClock);
            }
        }

        if (StartColumnFetch(root, fetchToken => rangeSync.FetchColumnsByRootAsync(root, signed, rotation, fetchToken), token, refused ? block : null) && refused)
        {
            _refusedFetchRoot = root;
        }
    }

    private void WatchColumns(Hash256 root, bool gloas)
    {
        if (_custody.Current is { } custody
            && columnPool.TryWatch(root, custody.SampledColumns, gloas, () => _work.Writer.TryWrite(new ColumnsHeldItem(root))))
        {
            _columnWatched.Add(root);
        }
    }

    private void ReleaseColumnWatch(Hash256 root)
    {
        if (_columnWatched.Count == 0 || _pendingRetry.ContainsKey(root) || _pendingEnvelopeRetry.Contains(root) || !_columnWatched.Remove(root))
        {
            return;
        }

        columnPool.Unwatch(root);
    }

    private void ReleaseIdleColumnWatches()
    {
        if (_columnWatched.Count == 0)
        {
            return;
        }

        Hash256[] watched = [.. _columnWatched];
        foreach (Hash256 root in watched)
        {
            ReleaseColumnWatch(root);
        }
    }

    private bool StartColumnFetch(Hash256 root, Func<CancellationToken, Task<bool>> fetch, CancellationToken token, ForkedSignedBeaconBlock? refused = null)
    {
        TaskCompletionSource finished;
        lock (_columnFetchLock)
        {
            if (_columnFetchesStopped || _columnFetchesInFlight.ContainsKey(root))
            {
                return false;
            }

            finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _columnFetchesInFlight.Add(root, finished.Task);
        }

        _ = RunColumnFetchAsync(root, fetch, token, refused, finished);
        return true;
    }

    internal Task StopColumnFetchesAsync()
    {
        lock (_columnFetchLock)
        {
            _columnFetchesStopped = true;
            return Task.WhenAll(_columnFetchesInFlight.Values);
        }
    }

    /// <remarks>Touches no worker state: the fetched sidecars reach the pool, which wakes the worker, and the end is reported as a work item.</remarks>
    private async Task RunColumnFetchAsync(Hash256 root, Func<CancellationToken, Task<bool>> fetch, CancellationToken token, ForkedSignedBeaconBlock? refused, TaskCompletionSource finished)
    {
        try
        {
            bool complete = false;
            if (_logger.IsDebug) _logger.Debug($"By-root column fetch for {root} started");
            long startedAt = Stopwatch.GetTimestamp();
            try
            {
                complete = await fetch(token);
                if (_logger.IsDebug) _logger.Debug($"By-root column fetch for {root} ended after {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms, {(complete ? "every sampled column held" : "columns still missing")}");
            }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested && _logger.IsDebug) _logger.Debug($"By-root column fetch for {root} failed after {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms and is retried on the slot tick: {e.Message}");
            }

            try
            {
                await _work.Writer.WriteAsync(new ColumnFetchEndedItem(root, complete, refused), token);
            }
            catch (Exception e) when (e is OperationCanceledException or ChannelClosedException)
            {
            }
        }
        finally
        {
            finished.SetResult();
        }
    }

    private async Task RetryOnColumnsAsync(Hash256 root, CancellationToken token)
    {
        if (_pendingRetry.TryGetValue(root, out PendingRetry pending))
        {
            await ImportBlockAsync(pending.Block, token, retryingOnColumns: true, knownRoot: root);
        }

        foreach (ParkedEnvelope parked in _pendingEnvelopeRetry.HeldFor(root))
        {
            await RetryParkedEnvelopeAsync(parked, token, retryingOnColumns: true);
        }
    }

    /// <summary>Remembers a block for <see cref="DrainPendingRetriesAsync"/>; silently drops it once <see cref="MaxPendingRetryBlocks"/> is reached, same as <see cref="QueuePendingGossipBlock"/> does for its list.</summary>
    /// <returns>Whether the block is held for a retry.</returns>
    private bool QueuePendingRetry(Hash256 root, ForkedSignedBeaconBlock block, ImportOrigin origin, IBeaconSyncPeer? servedBy, bool awaitsRegeneration)
    {
        if (_pendingRetry.TryGetValue(root, out PendingRetry queued))
        {
            if (IsSameSignedBlock(queued.Block, block))
            {
                _pendingRetry[root] = queued = queued with { AwaitsRegeneration = awaitsRegeneration };
            }

            // A gossip block this node later fetched keeps its queue slot and age, and retries as requested from then on; only
            // the same signed block, so a copy with another signature never takes the fetched block's supplier.
            if (origin != ImportOrigin.Gossip && queued.Origin == ImportOrigin.Gossip && IsSameSignedBlock(queued.Block, block))
            {
                _pendingRetry[root] = queued with { Origin = origin, ServedBy = servedBy };
            }

            if (!IsSameSignedBlock(queued.Block, block))
            {
                QueueRetryCopy(root, new PendingRetry(block, slotClock.CurrentSlot, origin, servedBy, awaitsRegeneration));
            }

            return true;
        }

        if (_pendingRetry.Count + _pendingRetryCopyCount >= MaxPendingRetryBlocks)
        {
            return false;
        }

        _pendingRetry[root] = new PendingRetry(block, slotClock.CurrentSlot, origin, servedBy, awaitsRegeneration);
        // A held block that waits once the blocks before it imported holds the rest of the chain, as fulu/fork-choice.md is_data_available lets none of it import before it.
        if (_rangeHeld is { } held && (held.DeferredRoot == block.ParentRoot || _rangeHeldRoots.ContainsKey(root)))
        {
            _rangeHeld = held with { DeferredRoot = root };
        }

        return true;
    }

    private void QueueRetryCopy(Hash256 root, PendingRetry copy)
    {
        _pendingRetryCopies.TryGetValue(root, out List<PendingRetry>? copies);

        for (int i = 0; copies is not null && i < copies.Count; i++)
        {
            PendingRetry kept = copies[i];
            if (IsSameSignedBlock(kept.Block, copy.Block))
            {
                copies[i] = copy.Origin != ImportOrigin.Gossip && kept.Origin == ImportOrigin.Gossip ? kept with { Origin = copy.Origin, ServedBy = copy.ServedBy } : kept;
                return;
            }
        }

        if (_pendingRetry.Count + _pendingRetryCopyCount >= MaxPendingRetryBlocks)
        {
            return;
        }

        (copies ??= []).Add(copy);
        _pendingRetryCopies[root] = copies;
        _pendingRetryCopyCount++;
    }

    private PendingRetry? PromoteRetryCopy(Hash256 root)
    {
        if (!_pendingRetryCopies.TryGetValue(root, out List<PendingRetry>? copies))
        {
            return null;
        }

        PendingRetry next = copies[0];
        copies.RemoveAt(0);
        _pendingRetryCopyCount--;
        if (copies.Count == 0)
        {
            _pendingRetryCopies.Remove(root);
        }

        _pendingRetry[root] = next;
        return next;
    }

    private bool IsWaitingCopy(Hash256 root, ForkedSignedBeaconBlock block) =>
        (_pendingRetry.TryGetValue(root, out PendingRetry queued) && IsSameSignedBlock(queued.Block, block))
        || (_pendingRetryCopies.TryGetValue(root, out List<PendingRetry>? copies) && copies.Exists(copy => IsSameSignedBlock(copy.Block, block)));

    private void RecordFetchedProvenance(Hash256 root, ForkedSignedBeaconBlock block, IBeaconSyncPeer? servedBy)
    {
        if (_pendingRetry.TryGetValue(root, out PendingRetry queued) && IsSameSignedBlock(queued.Block, block))
        {
            if (queued.Origin == ImportOrigin.Gossip)
            {
                _pendingRetry[root] = queued with { Origin = ImportOrigin.ByRoot, ServedBy = servedBy };
            }
        }
        else
        {
            QueueRetryCopy(root, new PendingRetry(block, slotClock.CurrentSlot, ImportOrigin.ByRoot, servedBy, AwaitsRegeneration: false));
        }
    }

    private void RemoveRetryCopy(Hash256 root, ForkedSignedBeaconBlock block)
    {
        if (_pendingRetryCopies.TryGetValue(root, out List<PendingRetry>? copies)
            && copies.RemoveAll(copy => IsSameSignedBlock(copy.Block, block)) is > 0 and var removed)
        {
            _pendingRetryCopyCount -= removed;
            if (copies.Count == 0)
            {
                _pendingRetryCopies.Remove(root);
            }
        }
    }

    private void RemoveRetryCopies(Hash256 root)
    {
        if (_pendingRetryCopies.Remove(root, out List<PendingRetry>? copies))
        {
            _pendingRetryCopyCount -= copies.Count;
        }
    }

    private void ReleaseImporterDeferral(Hash256 root) => (_importer as BlockImporter)?.Release(root);

    private void ReleaseRangeHeld(Hash256 root)
    {
        if (_rangeHeld?.DeferredRoot == root)
        {
            _rangeHeld = null;
            ClearRangeHeldRoots();
        }
    }

    private void EndRangeSyncRound() => _ = Interlocked.Exchange(ref _rangeSyncRestart, new CancellationTokenSource()).CancelAsync();

    private void LowerRangeHeldTip()
    {
        if (_rangeHeld is not { } held)
        {
            return;
        }

        if (_pendingRetry.TryGetValue(held.DeferredRoot, out PendingRetry deferred))
        {
            _rangeHeld = held with { Tip = new Tip(held.DeferredRoot, deferred.Block.Slot) };
        }
        else
        {
            _rangeHeld = null;
            ClearRangeHeldRoots();
        }
    }

    private void ClearRangeHeldRoots()
    {
        _rangeHeldRoots.Clear();
        _heldColumnFetchQueue.Clear();
    }

    private void DropHeldColumnFetchesOfDroppedBlocks()
    {
        for (int waiting = _heldColumnFetchQueue.Count; waiting > 0; waiting--)
        {
            (Hash256 Root, SignedBeaconBlock Block) next = _heldColumnFetchQueue.Dequeue();
            if (_rangeHeldRoots.ContainsKey(next.Root))
            {
                _heldColumnFetchQueue.Enqueue(next);
            }
        }
    }

    /// <summary>Forgets the blocks held for <paramref name="parentRoot"/>, and theirs in turn, once that parent can no longer import.</summary>
    /// <remarks>Otherwise they keep their share of <see cref="MaxPendingGossipBlocks"/> for the process lifetime. The drop is logged once and counted.</remarks>
    /// <param name="cause">Why <paramref name="parentRoot"/> cannot import, for the log line.</param>
    private void DropPendingChildren(Hash256 parentRoot, string cause)
    {
        bool tipDropped = _rangeHeld?.Tip.Root == parentRoot;
        if (!_pendingByParent.ContainsKey(parentRoot))
        {
            if (tipDropped)
            {
                LowerRangeHeldTip();
            }

            return;
        }

        int count = 0;
        Stack<Hash256> dropped = new();
        dropped.Push(parentRoot);
        while (dropped.TryPop(out Hash256? root))
        {
            if (!_pendingByParent.Remove(root, out List<ForkedSignedBeaconBlock>? children))
            {
                continue;
            }

            _pendingCount -= children.Count;
            count += children.Count;
            foreach (ForkedSignedBeaconBlock child in children)
            {
                Hash256 childRoot = child.ComputeMessageRoot();
                _heldForPayload.Remove(childRoot);
                _rangeHeldRoots.Remove(childRoot);
                tipDropped |= _rangeHeld?.Tip.Root == childRoot;
                ReleaseImporterDeferral(childRoot);
                ReleaseBackfill(childRoot);
                dropped.Push(childRoot);
            }
        }

        if (tipDropped)
        {
            LowerRangeHeldTip();
        }

        if (count > 0)
        {
            DropHeldColumnFetchesOfDroppedBlocks();
            Interlocked.Add(ref Metrics.HeldBlocksDroppedCount, (ulong)count);
            if (_logger.IsInfo) _logger.Info($"Dropped the {count} held block{(count == 1 ? "" : "s")} behind {parentRoot}: {cause}");
        }
    }

    /// <summary>Retries directly through ImportBlockAsync, bypassing gossip duplicate detection. Finalized or over-age entries are dropped so stalled finality cannot retain them indefinitely.</summary>
    private async Task DrainPendingRetriesAsync(CancellationToken token)
    {
        if (_pendingRetry.Count == 0)
        {
            return;
        }

        ulong finalizedSlot = FinalizedSlot;
        ulong currentSlot = slotClock.CurrentSlot;
        List<KeyValuePair<Hash256, PendingRetry>> retries = [.. _pendingRetry];
        foreach ((Hash256 root, PendingRetry retry) in retries)
        {
            if (retry.Block.Slot <= finalizedSlot || IsRetryExpired(retry.QueuedAtSlot, currentSlot))
            {
                if (retry.Block.Slot > finalizedSlot && _logger.IsWarn)
                    _logger.Warn($"Dropping block {root} at slot {retry.Block.Slot}: its data did not become available within {MaxPendingRetryAgeEpochs} epochs");
                DropPendingRetry(root, retry, retry.Block.Slot <= finalizedSlot ? "it fell behind finality" : "its retry expired", finalizedSlot, currentSlot);
                continue;
            }

            try
            {
                await ImportBlockAsync(retry.Block, token, knownRoot: root);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // A retry that faults would fault again every slot until it expires, so it is dropped now.
                Interlocked.Increment(ref Metrics.WorkerFaultsCount);
                if (_logger.IsError) _logger.Error($"Dropping block {root} at slot {retry.Block.Slot}: its retried import failed", e);
                DropPendingRetry(root, retry, "its retried import failed", finalizedSlot, currentSlot);
            }
        }
    }

    private void DropPendingRetry(Hash256 root, PendingRetry retry, string cause, ulong finalizedSlot, ulong currentSlot)
    {
        _pendingRetry.Remove(root);
        RemoveRetryCopies(root);
        ReleaseImporterDeferral(root);
        ReleaseRangeHeld(root);
        _columnFetchRotations.Remove(root);
        ReleaseColumnWatch(root);
        DropPendingChildren(root, cause);
        ReleaseBackfill(root);
        // Nothing else brings back a dropped block the head waits on: range sync re-delivers it from the head.
        if (retry.Block.Slot > finalizedSlot && retry.Block.ParentRoot == _lastHead?.HeadRoot)
        {
            ResumeRangeSyncFromHead(currentSlot);
        }
    }

    private ulong FinalizedSlot => _lastHead is { } head ? BeaconStateAccessors.ComputeStartSlotAtEpoch(head.Finalized.Epoch) : 0;
    private bool IsRetryExpired(ulong queuedAtSlot, ulong currentSlot) => currentSlot > queuedAtSlot + MaxPendingRetryAgeEpochs * spec.SlotsPerEpoch;

    /// <summary>Drops finalized or over-age envelopes and retries data/engine deferrals. Their claimed slots are unverified, so per-root, total and age limits bound forged entries.</summary>
    private async Task DrainPendingEnvelopesAsync(CancellationToken token)
    {
        ulong finalizedSlot = FinalizedSlot;
        ulong currentSlot = slotClock.CurrentSlot;
        bool Expired(ParkedEnvelope parked) => ((parked.Envelope.Message!.Payload?.SlotNumber ?? 0) <= finalizedSlot
            && !NeedsParentPayload(parked.Envelope.Message.BeaconBlockRoot!)) || IsRetryExpired(parked.QueuedAtSlot, currentSlot);
        _pendingEnvelopesByBlock.RemoveWhere(parked => Expired(parked) || currentSlot > parked.QueuedAtSlot + 2);
        _pendingEnvelopeRetry.RemoveWhere(Expired);

        foreach (ParkedEnvelope parked in _pendingEnvelopeRetry.Snapshot())
        {
            try
            {
                await RetryParkedEnvelopeAsync(parked, token, retryingOnColumns: false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // A retry that faults would fault again every slot until it expires, so it is dropped now.
                Interlocked.Increment(ref Metrics.WorkerFaultsCount);
                if (_logger.IsError) _logger.Error($"Dropping the execution payload envelope for beacon block {parked.Envelope.Message?.BeaconBlockRoot}: its retried import failed", e);
                _pendingEnvelopeRetry.Remove(parked);
            }
        }
    }

    private async Task RetryParkedEnvelopeAsync(ParkedEnvelope parked, CancellationToken token, bool retryingOnColumns)
    {
        ExecutionPayloadEnvelopeImportResult? result = await ImportEnvelopeAsync(parked.Envelope, token, parked.Source, retryingOnColumns);
        if (result is not (ExecutionPayloadEnvelopeImportResult.DataUnavailable or ExecutionPayloadEnvelopeImportResult.EngineUnavailable or ExecutionPayloadEnvelopeImportResult.StateUnavailable))
        {
            _pendingEnvelopeRetry.Remove(parked);
        }
    }

    private void OnEnvelopeDataUnavailable(SignedExecutionPayloadEnvelope envelope, ExecutionPayloadEnvelopeImportResult result, bool retryingOnColumns, CancellationToken token, IBeaconSyncPeer? source)
    {
        Hash256 root = envelope.Message!.BeaconBlockRoot!;
        _pendingEnvelopeRetry.Add(root, envelope, source, slotClock.CurrentSlot);
        if (result == ExecutionPayloadEnvelopeImportResult.DataUnavailable && !retryingOnColumns)
        {
            WatchColumns(root, gloas: true);
            if (!_columnRecovery.ContainsKey(root) && store.TryGetForkedBlock(root, out ForkedSignedBeaconBlock? block))
            {
                TrackColumnRecovery(root, block);
            }

            if (_columnRecovery.TryGetValue(root, out ColumnRecovery? recovery))
            {
                RecoverColumns(root, recovery, slotClock.CurrentSlot, token);
            }
        }
    }

    private ColumnRecovery? TrackColumnRecovery(Hash256 root, ForkedSignedBeaconBlock block)
    {
        if (block is not ForkedSignedBeaconBlock.OfGloas { Block.Message.Body.SignedExecutionPayloadBid.Message: { BlobKzgCommitments.Length: > 0 } bid }
            || _columnRecovery.ContainsKey(root))
        {
            return null;
        }

        if (_columnRecovery.Count >= MaxColumnRecoveryBlocks)
        {
            // The newest block is the one whose envelope is due next, so the oldest gives way.
            Hash256? oldest = null;
            ulong oldestSlot = ulong.MaxValue;
            foreach ((Hash256 tracked, ColumnRecovery recovery) in _columnRecovery)
            {
                if (recovery.Bid.Slot < oldestSlot)
                {
                    oldest = tracked;
                    oldestSlot = recovery.Bid.Slot;
                }
            }

            _columnRecovery.Remove(oldest!);
        }

        ColumnRecovery added = new(bid, slotClock.CurrentSlot, LastAttemptSlot: ulong.MaxValue, new RangeSync.ColumnFetchRotation(slotClock));
        _columnRecovery[root] = added;
        return added;
    }

    /// <summary>Fetches missing sampled columns for imported Gloas blob blocks once per block per slot, starting at import.</summary>
    /// <remarks>Ticks retry until all columns arrive, finality removes the need, or <see cref="MaxPendingRetryAgeEpochs"/> expires.
    /// Gossip has no source-peer limit and may fill or fail every candidate; ByRoot remains necessary (gloas/p2p-interface.md).</remarks>
    private void RecoverGloasColumns(CancellationToken token)
    {
        if (_columnRecovery.Count == 0)
        {
            return;
        }

        ulong finalizedSlot = FinalizedSlot;
        ulong currentSlot = slotClock.CurrentSlot;
        List<KeyValuePair<Hash256, ColumnRecovery>> tracked = [.. _columnRecovery];
        foreach ((Hash256 root, ColumnRecovery recovery) in tracked)
        {
            if ((recovery.Bid.Slot <= finalizedSlot && !NeedsParentPayload(root)) || IsRetryExpired(recovery.QueuedAtSlot, currentSlot))
            {
                _columnRecovery.Remove(root);
                continue;
            }

            RecoverColumns(root, recovery, currentSlot, token);
        }
    }

    private bool NeedsParentPayload(Hash256 root)
    {
        if (root == _anchorRoot) return true;
        foreach (PendingRetry retry in _pendingRetry.Values)
        {
            if (retry.Block is ForkedSignedBeaconBlock.OfGloas && retry.Block.ParentRoot == root) return true;
        }

        if (_pendingByParent.TryGetValue(root, out List<ForkedSignedBeaconBlock>? children))
        {
            foreach (ForkedSignedBeaconBlock child in children)
            {
                if (_heldForPayload.Contains(child.ComputeMessageRoot())) return true;
            }
        }

        return false;
    }

    private void RecoverColumns(Hash256 root, ColumnRecovery recovery, ulong currentSlot, CancellationToken token)
    {
        if (recovery.LastAttemptSlot == currentSlot)
        {
            return;
        }

        if (StartColumnFetch(root, fetchToken => rangeSync.FetchGloasColumnsByRootAsync(root, recovery.Bid, recovery.Rotation, fetchToken), token))
        {
            _columnRecovery[root] = recovery with { LastAttemptSlot = currentSlot };
        }
    }

    /// <summary>Imports an envelope; recorded payloads are pooled for ByRange/ByRoot, marked seen by (block root, builder index), and wake children waiting on that payload immediately.</summary>
    /// <remarks>Unknown blocks hold envelopes until import; data/engine deferrals retry on ticks. Invalid envelopes penalize their serving peer.
    /// Unknown verdicts are dropped without pooling or marking seen, so new verdicts fail closed.</remarks>
    /// <param name="source">The req/resp serving peer; null for gossip.</param>
    /// <param name="retryingOnColumns">A column-triggered retry; repeated deferral waits for a tick.</param>
    /// <returns>The verdict, or null for missing message/root or a dropped local import fault.</returns>
    internal async Task<ExecutionPayloadEnvelopeImportResult?> ImportEnvelopeAsync(SignedExecutionPayloadEnvelope envelope, CancellationToken token, IBeaconSyncPeer? source = null, bool retryingOnColumns = false)
    {
        if (envelope.Message is not { BeaconBlockRoot: not null } message)
        {
            return null;
        }

        ExecutionPayloadEnvelopeImportResult result;
        try
        {
            result = await _importThread.RunAsync(() => _importer!.ImportEnvelope(envelope));
        }
        catch (Exception e)
        {
            // A local fault is not the sender's, and it must not stop the worker every other message goes through.
            if (_logger.IsError) _logger.Error($"Dropping the execution payload envelope for beacon block {message.BeaconBlockRoot}: its import failed", e);
            return null;
        }

        switch (result)
        {
            case ExecutionPayloadEnvelopeImportResult.Valid or ExecutionPayloadEnvelopeImportResult.Optimistic:
                Hash256 blockRoot = message.BeaconBlockRoot!;
                envelopePool.Add(blockRoot, envelope, persisted: true);
                gossipSeen.MarkEnvelopeSeen(blockRoot, message.BuilderIndex);
                payloadArrivals.RecordVerified(envelope);
                await OnPayloadRecordedAsync(blockRoot, token);
                break;
            case ExecutionPayloadEnvelopeImportResult.AlreadyKnown:
                gossipSeen.MarkEnvelopeSeen(message.BeaconBlockRoot!, message.BuilderIndex);
                break;
            case ExecutionPayloadEnvelopeImportResult.UnknownBlock:
                _pendingEnvelopesByBlock.Add(message.BeaconBlockRoot!, envelope, source, slotClock.CurrentSlot);
                break;
            case ExecutionPayloadEnvelopeImportResult.DataUnavailable or ExecutionPayloadEnvelopeImportResult.EngineUnavailable or ExecutionPayloadEnvelopeImportResult.StateUnavailable:
                OnEnvelopeDataUnavailable(envelope, result, retryingOnColumns, token, source);
                break;
            case ExecutionPayloadEnvelopeImportResult.Invalid:
                source?.ReportFailure(PeerFailureReason.ProtocolViolation, $"Execution payload envelope for beacon block {message.BeaconBlockRoot} is invalid");
                break;
            default:
                if (_logger.IsWarn) _logger.Warn($"Dropping the execution payload envelope for beacon block {message.BeaconBlockRoot}: unhandled import result {result}");
                break;
        }

        return result;
    }

    private async Task OnPayloadRecordedAsync(Hash256 blockRoot, CancellationToken token)
    {
        // The execution layer now holds the payload, and only forkchoiceUpdated makes it the head.
        _importedSinceHeadStep = true;
        List<ForkedSignedBeaconBlock>? children = null;
        foreach (PendingRetry pending in _pendingRetry.Values)
        {
            if (pending.Block.ParentRoot == blockRoot)
            {
                (children ??= []).Add(pending.Block);
            }
        }

        if (children is not null)
        {
            foreach (ForkedSignedBeaconBlock child in children)
            {
                await ImportBlockAsync(child, token);
            }
        }
    }

    private static bool IsPayloadRecorded(ExecutionPayloadEnvelopeImportResult? result) =>
        result is ExecutionPayloadEnvelopeImportResult.Valid or ExecutionPayloadEnvelopeImportResult.Optimistic or ExecutionPayloadEnvelopeImportResult.AlreadyKnown;

    private async Task<bool> ImportHeldEnvelopesAsync(Hash256 blockRoot, CancellationToken token)
    {
        if (_pendingEnvelopesByBlock.Take(blockRoot) is not { } held)
        {
            return false;
        }

        foreach (ParkedEnvelope parked in held)
        {
            ExecutionPayloadEnvelopeImportResult? result = await ImportEnvelopeAsync(parked.Envelope, token, parked.Source);
            if (IsPayloadRecorded(result))
            {
                return true;
            }

            if (result is ExecutionPayloadEnvelopeImportResult.DataUnavailable or ExecutionPayloadEnvelopeImportResult.EngineUnavailable)
            {
                await RecordHeldArrivalAsync(parked.Envelope);
            }
        }

        return false;
    }

    /// <summary>Records the arrival of an envelope that came before its block and now waits for blob data or the engine, neither of which a payload attestation waits for.</summary>
    private async Task RecordHeldArrivalAsync(SignedExecutionPayloadEnvelope envelope)
    {
        try
        {
            if (await _importThread.RunAsync(() => _importer!.VerifyGossipEnvelope(envelope)) == true) payloadArrivals.RecordVerified(envelope);
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"Checking the held envelope for beacon block {envelope.Message?.BeaconBlockRoot} failed", e);
        }
    }

    /// <summary>Recovers a held parent's payload needed by a parked child, checking held envelopes before ByRoot requests.</summary>
    /// <remarks>Requests ask at most <see cref="MaxBackfillPeersPerRequest"/> peers in turn until one serves it, once per root per slot a fetch starts; fetched envelopes wake children.
    /// This includes anchors: gloas/fork-choice.md get_forkchoice_store starts with no payloads. Wrong-root replies penalize their peer.</remarks>
    /// <returns>Whether the payload was recorded or already known.</returns>
    private async Task<bool> RecoverParentEnvelopeAsync(Hash256 parentRoot, CancellationToken token)
    {
        if (await ImportHeldEnvelopesAsync(parentRoot, token))
        {
            return true;
        }

        // The held envelope waits on its data or the engine, which another copy would not change.
        if (_pendingEnvelopeRetry.Contains(parentRoot))
        {
            return false;
        }

        ulong currentSlot = slotClock.CurrentSlot;
        if (_envelopeRequestedAtSlot.TryGet(parentRoot, out ulong requestedAt) && requestedAt == currentSlot)
        {
            return false;
        }

        if (!_envelopePeerSelections.TryGet(parentRoot, out RangeSync.ColumnFetchRotation? rotation))
        {
            rotation = new RangeSync.ColumnFetchRotation(slotClock);
            _envelopePeerSelections.Set(parentRoot, rotation);
        }
        if (Volatile.Read(ref _activeEnvelopeFetches) < MaxConcurrentAncestorFetches)
        {
            _envelopeRequestedAtSlot.Set(parentRoot, currentSlot);
            IReadOnlyList<IBeaconSyncPeer> peers = rotation.Take(peerManager.GetBestPeers(0), MaxBackfillPeersPerRequest);
            Interlocked.Increment(ref _activeEnvelopeFetches);
            _ = FetchParentEnvelopesAsync(parentRoot, peers, token);
        }
        return false;
    }

    private async Task FetchParentEnvelopesAsync(Hash256 parentRoot, IReadOnlyList<IBeaconSyncPeer> peers, CancellationToken token)
    {
        try
        {
            for (int i = 0; i < peers.Count && i < MaxBackfillPeersPerRequest; i++)
            {
                IBeaconSyncPeer peer = peers[i];
                IReadOnlyList<SignedExecutionPayloadEnvelope> envelopes;
                try
                {
                    envelopes = await peer.RequestExecutionPayloadEnvelopesByRootAsync([parentRoot], token);
                }
                catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    peer.ReportFailure(PeerFailureClassifier.Classify(e), $"Execution-payload-envelopes-by-root for {parentRoot} failed: {e.Message}");
                    continue;
                }

                bool served = false;
                foreach (SignedExecutionPayloadEnvelope envelope in envelopes)
                {
                    if (envelope.Message?.BeaconBlockRoot != parentRoot)
                    {
                        peer.ReportFailure(PeerFailureReason.ProtocolViolation, $"Execution-payload-envelopes-by-root for {parentRoot} returned an envelope for another block");
                        continue;
                    }

                    await _work.Writer.WriteAsync(new FetchedEnvelopeItem(envelope, peer), token);
                    served = true;
                }

                // An envelope that then fails on the worker is asked of other peers by the next slot's retry.
                if (served)
                {
                    return;
                }
            }
        }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested && _logger.IsDebug) _logger.Debug($"Parent envelope fetch for {parentRoot} ended: {e.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _activeEnvelopeFetches);
        }
    }

    private async Task<ExecutionPayloadEnvelopeImportResult?> ImportEnvelopeItemAsync(EnvelopeItem item, CancellationToken token)
    {
        // Ends the router's byte charge on an envelope for an unseen block: from here it imports, is refused, or parks under this worker's own bound.
        if (item is GossipEnvelopeItem { Verdict: { IsLocal: true } local })
        {
            local.Complete(MessageValidity.Ignored);
        }

        if (item is GossipEnvelopeItem gossip)
        {
            // A verdict abandoned while queued is not given; the envelope is still gossip-sourced and unverified.
            GossipVerdict? verdict = gossip.Verdict is { IsCompleted: false } pending ? pending : null;

            // gloas/p2p-interface.md execution_payload: [REJECT] the payload agrees with the post-state of the block it names, and the signature is
            // valid for that block's builder (or self-building proposer), after the block-seen IGNORE; the payload's execution is not a gossip rule,
            // so the envelope is accepted before the engine call.
            bool? signed;
            try
            {
                signed = await _importThread.RunAsync(() => _importer!.VerifyGossipEnvelope(item.Envelope));
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error($"Checking the gossip envelope for beacon block {item.Envelope.Message?.BeaconBlockRoot} failed", e);
                verdict?.Complete(MessageValidity.Throttled);
                return null;
            }

            if (signed == false)
            {
                verdict?.Complete(MessageValidity.Rejected);
                return null;
            }

            // An unverified gossip envelope must not buy the regeneration of an evicted state; by-root recovery still imports the payload a child needs.
            if (signed is null && item.Envelope.Message?.BeaconBlockRoot is { } evictedRoot && _importer!.IsKnown(evictedRoot))
            {
                verdict?.Complete(MessageValidity.Ignored);
                return null;
            }

            if (signed == true) payloadArrivals.RecordVerified(item.Envelope);

            // [IGNORE] a later envelope for a (block root, builder index) that already has a valid one; claimed before any data or engine wait.
            ExecutionPayloadEnvelope message = item.Envelope.Message!;
            verdict?.Complete(signed == true && gossipSeen.MarkEnvelopeSeen(message.BeaconBlockRoot!, message.BuilderIndex) ? MessageValidity.Accepted : MessageValidity.Ignored);
        }

        return await ImportEnvelopeAsync(item.Envelope, token, item.Source);
    }

    private async Task OnImportedAsync(Hash256 root, ulong slot, CancellationToken token, TipUpdate tipUpdate)
    {
        if (slot > _syncTip.Slot)
        {
            if (tipUpdate != TipUpdate.FollowHead)
            {
                _syncTip = new Tip(root, slot);
                if (tipUpdate == TipUpdate.SupersedeRange && Volatile.Read(ref _activeRangeSyncRounds) > 0)
                {
                    EndRangeSyncRound();
                }
            }
            else
            {
                _gossipHeadMayAdvanceTip = true;
            }
        }

        _importedSinceHeadStep = true;
        LogSyncProgress(slot);

        // Before the held children, so a full child finds its parent's payload recorded instead of asking a peer for it.
        await ImportHeldEnvelopesAsync(root, token);
        if (_pendingByParent.Remove(root, out List<ForkedSignedBeaconBlock>? children))
        {
            _pendingCount -= children.Count;
            Hash256[] childRoots = new Hash256[children.Count];
            for (int i = 0; i < children.Count; i++) childRoots[i] = children[i].ComputeMessageRoot();
            for (int i = 0; i < children.Count; i++)
            {
                ForkedSignedBeaconBlock child = children[i];
                if (_heldForPayload.Count > 0)
                {
                    _heldForPayload.Remove(childRoots[i]);
                }

                // A forged copy held beside the genuine block must not drop the children that wait on the genuine one.
                bool otherCopyPending = false;
                for (int j = i + 1; j < children.Count && !otherCopyPending; j++)
                {
                    otherCopyPending = childRoots[j] == childRoots[i] && !IsSameSignedBlock(children[j], child);
                }

                try
                {
                    await ImportBlockAsync(child, token, otherCopyPending: otherCopyPending);
                }
                catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    // The children are no longer held under their parent, so one that faults must not drop the rest.
                    Interlocked.Increment(ref Metrics.WorkerFaultsCount);
                    if (_logger.IsError) _logger.Error($"Dropping block {childRoots[i]}: its import after its parent {root} failed", e);
                }
            }
        }

        await ResumeAncestorWalksAsync(root, token);

        // A busy worker skips stale slot ticks, so the head step runs here too: the engine API wants forkchoiceUpdated after each head change.
        if (++_importsSinceHeadStep >= HeadStepImportInterval || slotClock.UnixMilliseconds - _headStepMs >= (long)HeadStepInterval.TotalMilliseconds)
        {
            await RunHeadStepAsync(token);
        }
    }

    /// <summary>Resumes the walks waiting on the by-root fetch of <paramref name="root"/>, which imported or began to wait for its parent's payload by another route.</summary>
    /// <remarks>The fetch keeps its place in the bound until it ends.</remarks>
    private async Task ResumeAncestorWalksAsync(Hash256 root, CancellationToken token)
    {
        if (_ancestorFetches.TryGetValue(root, out List<(List<ForkedSignedBeaconBlock> Chain, List<IBeaconSyncPeer?> Sources)>? waiting) && waiting.Count > 0)
        {
            (List<ForkedSignedBeaconBlock> Chain, List<IBeaconSyncPeer?> Sources)[] resumed = [.. waiting];
            waiting.Clear();
            foreach ((List<ForkedSignedBeaconBlock> chain, List<IBeaconSyncPeer?> sources) in resumed)
            {
                await AdvanceBackfillAsync(chain, sources, token);
            }
        }
    }

    /// <summary>Checks unknown block, finalized-slot boundary, unseen signed proposal and expected proposer, in that order, then imports.</summary>
    /// <remarks>The immediate state transition verifies the proposer signature; no separate verification pass is needed.</remarks>
    /// <param name="verdict">Completed once at import settlement or immediate rejection.</param>
    internal async Task ProcessGossipBlockAsync(ForkedSignedBeaconBlock block, CancellationToken token, GossipVerdict? verdict = null)
    {
        try
        {
            await ProcessGossipBlockCoreAsync(block, token, verdict);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A local fault is not charged to the sender, but its id is cached so a copy that faults the same way is not checked again for free.
            if (_gossipVerdicts.Remove(block, out GossipVerdict? tracked)) tracked.Complete(MessageValidity.Ignored);
            verdict?.Complete(MessageValidity.Ignored);
            throw;
        }
    }

    private async Task ProcessGossipBlockCoreAsync(ForkedSignedBeaconBlock block, CancellationToken token, GossipVerdict? verdict)
    {
        IBlockImporter importer = _importer!;
        Hash256 root = block.ComputeMessageRoot();
        if (importer.IsKnown(root))
        {
            verdict?.Complete(MessageValidity.Ignored);
            return;
        }

        if (_lastHead is { } head && block.Slot <= BeaconStateAccessors.ComputeStartSlotAtEpoch(head.Finalized.Epoch))
        {
            verdict?.Complete(MessageValidity.Ignored);
            return;
        }

        if (gossipSeen.IsProposalSeen(block.Slot, block.ProposerIndex))
        {
            if (_logger.IsDebug) _logger.Debug($"Ignoring repeat gossip proposal for slot {block.Slot} by proposer {block.ProposerIndex}");
            verdict?.Complete(MessageValidity.Ignored);
            return;
        }

        TrackGossipVerdict(block, verdict);

        // The parent's import drains this child, so the parent is not fetched again.
        if (IsWaitingForPayload(block.ParentRoot))
        {
            if (!await HoldForWaitingParentAsync(block, token))
            {
                IgnoreBlockVerdict(block);
            }

            return;
        }

        if (!importer.IsKnown(block.ParentRoot))
        {
            // phase0 p2p-interface.md beacon_block: [IGNORE] the parent has not been seen; the held block still imports once it is.
            IgnoreBlockVerdict(block);
            SignalChainAhead(block.Slot, $"gossip block at slot {block.Slot} has an unknown parent {block.ParentRoot}");
            // While far behind, range sync will deliver the parent chain anyway - just hold the
            // block; in steady state fetch the missing ancestors by root.
            if (_syncTip.Slot + MaxBackfillDepth < slotClock.CurrentSlot)
            {
                HoldRefusedBackfill(block);
            }
            else if (_ancestorFetches.Count < MaxConcurrentAncestorFetches && TryTakeBackfill(block))
            {
                await AdvanceBackfillAsync([block], [null], token);
            }
            else
            {
                if (_logger.IsDebug) _logger.Debug($"Holding gossip block at slot {block.Slot} for unknown parent {block.ParentRoot}: {(_ancestorFetches.Count >= MaxConcurrentAncestorFetches ? "ancestor fetches at their bound" : _backfilledParents.Contains(block.ParentRoot) ? "that parent is being fetched or waits for a retry" : "backfill budget for this slot spent")}");
                HoldRefusedBackfill(block);
            }

            return;
        }

        await ImportBlockAsync(block, token, knownRoot: root);
    }

    /// <summary>Allows one backfill per unknown parent within the wall-slot budget. Signature verification follows ancestor retrieval, so key by parent rather than (slot, proposer); failed fetches still spend the budget.</summary>
    private bool TryTakeBackfill(ForkedSignedBeaconBlock block)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        if (currentSlot != _backfillSlot)
        {
            _backfillSlot = currentSlot;
            PruneBackfilledParents();
            _backfillsThisSlot = 0;
        }

        if (_backfillsThisSlot >= MaxBackfillsPerSlot || !_backfilledParents.Add(block.ParentRoot))
        {
            return false;
        }

        _backfillsThisSlot++;
        return true;
    }

    /// <summary>Holds a block refused a backfill until its parent imports by another route, evicting the oldest such block past <see cref="MaxHeldRefusedBackfills"/>.</summary>
    /// <remarks>
    /// The cap keeps forged blocks from filling the queue shared with blocks held for a parent payload. Under a sustained flood the
    /// real block can still be evicted; a later block's backfill or the range-sync feed then fetches it.
    /// </remarks>
    private void HoldRefusedBackfill(ForkedSignedBeaconBlock block)
    {
        if (_pendingByParent.TryGetValue(block.ParentRoot, out List<ForkedSignedBeaconBlock>? held) && held.Contains(block))
        {
            return;
        }

        if (_heldForBackfill.Count >= MaxHeldRefusedBackfills)
        {
            ForkedSignedBeaconBlock oldest = _heldForBackfill.Dequeue();
            // An entry its parent's import already drained holds no queue slot.
            if (_pendingByParent.TryGetValue(oldest.ParentRoot, out List<ForkedSignedBeaconBlock>? siblings) && siblings.Remove(oldest))
            {
                _pendingCount--;
                if (siblings.Count == 0)
                {
                    _pendingByParent.Remove(oldest.ParentRoot);
                }

                // Nothing holds the evicted block any more, so a child naming it may fetch it within the slot's budget.
                ReleaseBackfill(oldest.ComputeMessageRoot());
            }
        }

        if (QueuePendingGossipBlock(block))
        {
            _heldForBackfill.Enqueue(block);
        }
    }

    private bool QueuePendingGossipBlock(ForkedSignedBeaconBlock block)
    {
        if (_pendingCount >= MaxPendingGossipBlocks)
        {
            return false;
        }

        Hash256 parent = block.ParentRoot;
        if (!_pendingByParent.TryGetValue(parent, out List<ForkedSignedBeaconBlock>? siblings))
        {
            _pendingByParent[parent] = siblings = [];
        }

        siblings.Add(block);
        _pendingCount++;
        return true;
    }

    private bool IsWaitingForPayload(Hash256 blockRoot) =>
        // A Gloas block is retried for its parent's payload unless it waits for a regeneration.
        (_pendingRetry.TryGetValue(blockRoot, out PendingRetry parked) && parked.Block is ForkedSignedBeaconBlock.OfGloas && !parked.AwaitsRegeneration)
        || _heldForPayload.Contains(blockRoot);

    /// <summary>Holds only proposer-verified blocks, marking their proposal seen after admission to the bounded queue. Fetched ancestors obey the same gate; refused entries remain unseen.</summary>
    /// <param name="fetchedByRoot">Whether this node fetched the block, so the importer does not charge it to the gossip regeneration budget.</param>
    /// <param name="servedBy">The peer that served a block fetched by root, blamed if the block is invalid.</param>
    /// <returns>Whether the block is held.</returns>
    private async Task<bool> HoldForWaitingParentAsync(ForkedSignedBeaconBlock block, CancellationToken token, bool fetchedByRoot = false, IBeaconSyncPeer? servedBy = null)
    {
        Hash256 root = block.ComputeMessageRoot();
        // Another walk may have held the same signed block first, so the caller's descendants are held behind it.
        if (_heldForPayload.Contains(root)
            && _pendingByParent.TryGetValue(block.ParentRoot, out List<ForkedSignedBeaconBlock>? held)
            && held.Exists(heldBlock => IsSameSignedBlock(heldBlock, block) && heldBlock.ComputeMessageRoot() == root))
        {
            return true;
        }

        if (_pendingCount >= MaxPendingGossipBlocks || gossipSeen.IsProposalSeen(block.Slot, block.ProposerIndex))
        {
            return false;
        }

        (BlockImportResult result, ImportRefusal refusal, bool rejectGossip) = await _importThread.RunAsync(() =>
        {
            BlockImportResult imported = fetchedByRoot ? _importer!.ImportRequested(block, root, fetchedByRoot: true) : _importer!.Import(block, root, verifySignatures: true);
            return (imported, _importer!.LastRefusal, _importer.RejectGossip);
        });
        SettleBlockVerdict(block, result, rejectGossip);
        if (result != BlockImportResult.ParentPayloadUnverified)
        {
            if (fetchedByRoot)
            {
                BlameInvalidFetchedBlock(result, refusal, servedBy, root);
            }

            return false;
        }

        QueuePendingGossipBlock(block);
        gossipSeen.MarkProposalSeen(block.Slot, block.ProposerIndex);
        _heldForPayload.Add(root);
        await ResumeAncestorWalksAsync(root, token);
        return true;
    }

    /// <summary>Blames <paramref name="servedBy"/> when the block it served for <paramref name="root"/> imported as invalid.</summary>
    /// <remarks>
    /// The block has the root this node asked for, so the peer served an invalid block, unless only this node's own
    /// fork-choice admission refused it (fork-choice.md on_block), which says nothing of the block's data.
    /// </remarks>
    private static void BlameInvalidFetchedBlock(BlockImportResult result, ImportRefusal refusal, IBeaconSyncPeer? servedBy, Hash256 root)
    {
        if (result == BlockImportResult.Invalid && refusal != ImportRefusal.LocalAdmission)
        {
            servedBy?.ReportFailure(PeerFailureReason.ProtocolViolation, $"Blocks-by-root for {root} returned an invalid block");
        }
    }

    private async Task HoldChainForWaitingParentAsync(List<ForkedSignedBeaconBlock> chain, List<IBeaconSyncPeer?> sources, int from, CancellationToken token)
    {
        for (int i = from; i >= 0; i--)
        {
            if (!await HoldForWaitingParentAsync(chain[i], token, fetchedByRoot: i > 0, servedBy: sources[i]))
            {
                return;
            }

            if (i > 0)
            {
                _heldFetched.Set(chain[i].ComputeMessageRoot(), new HeldFetchedBlock(chain[i], sources[i]));
            }
        }
    }

    /// <summary>Fetches ancestors off-worker, one request at a time to bounded depth, then imports oldest-first. AncestorFetchedItem resumes the walk without delaying head imports or ticks.</summary>
    /// <param name="sources">The peer that served each block of <paramref name="chain"/>; <c>null</c> for the gossip block.</param>
    private async Task AdvanceBackfillAsync(List<ForkedSignedBeaconBlock> chain, List<IBeaconSyncPeer?> sources, CancellationToken token)
    {
        ForkedSignedBeaconBlock block = chain[0];
        Hash256 parent = chain[^1].ParentRoot;
        if (!_importer!.IsKnown(parent))
        {
            if (IsWaitingForPayload(parent))
            {
                await HoldChainForWaitingParentAsync(chain, sources, chain.Count - 1, token);
            }
            else if (_pendingRetry.ContainsKey(parent))
            {
                // The parent's retry drains the blocks held for it, so it is not fetched again.
                HoldChainBehindRetriedAncestor(chain, sources, chain.Count - 1);
            }
            else if (chain.Count > MaxBackfillDepth)
            {
                if (_logger.IsDebug) _logger.Debug($"Giving up on gossip block at slot {block.Slot}: ancestor chain exceeds {MaxBackfillDepth} unknown blocks");
            }
            else
            {
                StartAncestorFetch(parent, chain, sources, token);
                return;
            }

            EndBackfill(block);
            return;
        }

        for (int i = chain.Count - 1; i >= 0; i--)
        {
            BlockImportResult result = await ImportBlockAsync(chain[i], token, fetchedByRoot: i > 0, servedBy: sources[i]);
            if (result == BlockImportResult.ParentPayloadUnverified && i > 0 && _pendingRetry.ContainsKey(chain[i].ComputeMessageRoot()))
            {
                await HoldChainForWaitingParentAsync(chain, sources, i - 1, token);
                break;
            }

            if (i > 0 && _pendingRetry.ContainsKey(chain[i].ComputeMessageRoot()))
            {
                // The ancestor waits for its data, the engine, its slot or the next slot's regeneration budget; its descendants import after it.
                HoldChainBehindRetriedAncestor(chain, sources, i - 1);
            }

            if (result is not (BlockImportResult.Imported or BlockImportResult.AlreadyKnown))
            {
                break;
            }
        }

        EndBackfill(block);
    }

    /// <summary>Holds <paramref name="chain"/> from index <paramref name="from"/> down to its gossip block behind an ancestor waiting in the retry set, whose import drains them; fetched blocks import as fetched.</summary>
    /// <remarks>
    /// Held under the evicting cap a refused backfill has, so no fetched chain can fill the shared queue. Only the descendants
    /// nearest the ancestor are held: the cap evicts the oldest held first, which would strand the rest.
    /// </remarks>
    /// <param name="sources">The peer that served each block of <paramref name="chain"/>; <c>null</c> for the gossip block.</param>
    private void HoldChainBehindRetriedAncestor(List<ForkedSignedBeaconBlock> chain, List<IBeaconSyncPeer?> sources, int from)
    {
        for (int j = from; j >= Math.Max(0, from + 1 - MaxHeldRefusedBackfills); j--)
        {
            HoldRefusedBackfill(chain[j]);
            if (j > 0)
            {
                _heldFetched.Set(chain[j].ComputeMessageRoot(), new HeldFetchedBlock(chain[j], sources[j]));
            }
        }
    }

    private void EndBackfill(ForkedSignedBeaconBlock block) => ReleaseBackfill(block.ParentRoot);

    /// <summary>Releases the backfill of <paramref name="root"/> unless it imported, waits for a retry or is held behind an ancestor that does, so a later block may fetch it again within the slot's spent budget.</summary>
    private void ReleaseBackfill(Hash256 root)
    {
        if (!_importer!.IsKnown(root) && !HoldsBackfill(root))
        {
            _backfilledParents.Remove(root);
        }
    }

    private bool HoldsBackfill(Hash256 root) => _pendingRetry.ContainsKey(root) || IsWaitingForPayload(root) || IsHeldFetched(root);

    /// <summary>Forgets, at the start of a slot, the backfilled parents that no walk in flight started from and nothing retries or holds.</summary>
    /// <remarks>A kept parent would otherwise be fetched again by the next block naming it; the ones kept are bounded by the retry set, the held queue and the walks in flight.</remarks>
    private void PruneBackfilledParents()
    {
        if (_backfilledParents.Count == 0)
        {
            return;
        }

        HashSet<Hash256> walked = [];
        foreach (List<(List<ForkedSignedBeaconBlock> Chain, List<IBeaconSyncPeer?> Sources)> walks in _ancestorFetches.Values)
        {
            foreach ((List<ForkedSignedBeaconBlock> chain, List<IBeaconSyncPeer?> _) in walks)
            {
                walked.Add(chain[0].ParentRoot);
            }
        }

        _backfilledParents.RemoveWhere(root => !HoldsBackfill(root) && !walked.Contains(root));
    }

    private bool IsHeldFetched(Hash256 root) =>
        _heldFetched.TryGet(root, out HeldFetchedBlock? held)
        && _pendingByParent.TryGetValue(held.Block.ParentRoot, out List<ForkedSignedBeaconBlock>? siblings)
        && siblings.Contains(held.Block);

    private void StartAncestorFetch(Hash256 root, List<ForkedSignedBeaconBlock> chain, List<IBeaconSyncPeer?> sources, CancellationToken token)
    {
        if (_ancestorFetches.TryGetValue(root, out List<(List<ForkedSignedBeaconBlock> Chain, List<IBeaconSyncPeer?> Sources)>? waiting))
        {
            waiting.Add((chain, sources));
            return;
        }

        _ancestorFetches[root] = [(chain, sources)];
        IReadOnlyList<IBeaconSyncPeer> candidates = peerManager.GetBestPeers(0);
        _ancestorPeerSelections.TryGet(root, out int cursor);
        IBeaconSyncPeer[] peers = new IBeaconSyncPeer[Math.Min(candidates.Count, MaxBackfillPeersPerRequest)];
        for (int i = 0; i < peers.Length; i++) peers[i] = candidates[(cursor + i) % candidates.Count];
        if (candidates.Count != 0) _ancestorPeerSelections.Set(root, (cursor + peers.Length) % candidates.Count);
        _ = RunAncestorFetchAsync(root, peers, token);
    }

    /// <remarks>Touches no worker state: the result is reported as an <see cref="AncestorFetchedItem"/>, also after a fault, so the fetch always frees its place.</remarks>
    private async Task RunAncestorFetchAsync(Hash256 root, IReadOnlyList<IBeaconSyncPeer> peers, CancellationToken token)
    {
        (ForkedSignedBeaconBlock Block, IBeaconSyncPeer Source)? fetched = null;
        try
        {
            fetched = await FetchBlockByRootAsync(root, peers, token);
        }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested && _logger.IsDebug) _logger.Debug($"By-root fetch of ancestor {root} failed and counts as not returned: {e.Message}");
        }

        try
        {
            await _work.Writer.WriteAsync(new AncestorFetchedItem(root, fetched?.Block, fetched?.Source), token);
        }
        catch (Exception e) when (e is OperationCanceledException or ChannelClosedException)
        {
        }
    }

    private async Task OnAncestorFetchedAsync(AncestorFetchedItem fetched, CancellationToken token)
    {
        if (!_ancestorFetches.Remove(fetched.Root, out List<(List<ForkedSignedBeaconBlock> Chain, List<IBeaconSyncPeer?> Sources)>? chains))
        {
            return;
        }

        // A queued copy under another signature may be a forgery, so the fetched copy is imported once to wait beside it or to be blamed.
        if (fetched.Block is { } fetchedBlock && _pendingRetry.ContainsKey(fetched.Root))
        {
            if (IsWaitingCopy(fetched.Root, fetchedBlock))
            {
                // The waiting copy was fetched too, so it retries as fetched, on the by-root regeneration budget.
                RecordFetchedProvenance(fetched.Root, fetchedBlock, fetched.Source);
            }
            else
            {
                await ImportBlockAsync(fetchedBlock, token, fetchedByRoot: true, servedBy: fetched.Source);
            }
        }

        // The ancestor may have imported, or begun to wait for a retry or its payload, by another route while the fetch ran.
        bool arrivedElsewhere = _importer!.IsKnown(fetched.Root) || IsWaitingForPayload(fetched.Root) || _pendingRetry.ContainsKey(fetched.Root);
        foreach ((List<ForkedSignedBeaconBlock> chain, List<IBeaconSyncPeer?> sources) in chains)
        {
            if (!arrivedElsewhere)
            {
                if (fetched.Block is null)
                {
                    ForkedSignedBeaconBlock block = chain[0];
                    // phase0/p2p-interface.md beacon_block: a block whose parent is unseen MAY be queued until the parent is retrieved.
                    if (_logger.IsDebug) _logger.Debug($"No peer returned ancestor {fetched.Root} of gossip block at slot {block.Slot}; holding the block for range sync");
                    HoldRefusedBackfill(block);
                    WakeRangeSyncForAncestors();
                    EndBackfill(block);
                    continue;
                }

                if (fetched.Block.Slot >= chain[^1].Slot || fetched.Block.Slot <= Math.Max(_anchorSlot, FinalizedSlot))
                {
                    HoldRefusedBackfill(chain[0]);
                    WakeRangeSyncForAncestors();
                    EndBackfill(chain[0]);
                    continue;
                }

                chain.Add(fetched.Block);
                sources.Add(fetched.Source);
            }

            await AdvanceBackfillAsync(chain, sources, token);
        }
    }

    /// <summary>Tells the peer pool the chain reached <paramref name="slot"/>, capped at the wall slot, when that is past the head.</summary>
    /// <remarks>An unknown-parent gossip block is not signature-checked yet, so the cap keeps a forged slot from claiming more than the clock allows.</remarks>
    private void SignalChainAhead(ulong slot, string reason)
    {
        ulong reached = Math.Min(slot, slotClock.CurrentSlot);
        if (reached > (_lastHead?.HeadSlot ?? _syncTip.Slot))
        {
            peerManager.RefreshStatusesBehind(reached, reason);
        }
    }

    /// <summary>Starts the next range-sync round now instead of after the feed's wait, at most once per wall slot, so range sync fetches the ancestors no peer returned by root.</summary>
    /// <remarks>A round in flight is left running: an unverified gossip block must not be able to throw away a download in progress.</remarks>
    private void WakeRangeSyncForAncestors()
    {
        ulong slot = slotClock.CurrentSlot;
        if (_ancestorWakeSlot == slot)
        {
            return;
        }

        _ancestorWakeSlot = slot;
        // Cancelled asynchronously, so the feed's continuation does not run on the worker.
        _ = Interlocked.Exchange(ref _rangeSyncWake, new CancellationTokenSource()).CancelAsync();
    }

    private static bool IsSameSignedBlock(ForkedSignedBeaconBlock first, ForkedSignedBeaconBlock second) =>
        ReferenceEquals(first, second) || (first, second) switch
        {
            (ForkedSignedBeaconBlock.OfFulu fulu, ForkedSignedBeaconBlock.OfFulu other) => fulu.Block.Signature == other.Block.Signature,
            (ForkedSignedBeaconBlock.OfGloas gloas, ForkedSignedBeaconBlock.OfGloas other) => gloas.Block.Signature == other.Block.Signature,
            _ => false,
        };

    private static async Task<(ForkedSignedBeaconBlock Block, IBeaconSyncPeer Source)?> FetchBlockByRootAsync(Hash256 root, IReadOnlyList<IBeaconSyncPeer> peers, CancellationToken token)
    {
        for (int i = 0; i < peers.Count && i < MaxBackfillPeersPerRequest; i++)
        {
            IBeaconSyncPeer peer = peers[i];
            IReadOnlyList<ForkedSignedBeaconBlock> blocks;
            try
            {
                blocks = await peer.RequestBlocksByRootAsync([root], token);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // Includes per-request timeouts, which cancel the request without cancelling the sync.
                peer.ReportFailure(PeerFailureClassifier.Classify(e), $"Blocks-by-root for {root} failed: {e.Message}");
                continue;
            }

            foreach (ForkedSignedBeaconBlock block in blocks)
            {
                if (block.ComputeMessageRoot() == root)
                {
                    return (block, peer);
                }
            }
        }

        return null;
    }

    /// <summary>Recomputes head and updates the engine with the confirmed safe hash, finality and status.</summary>
    /// <remarks>An INVALID verdict invalidates the payload and retries once.</remarks>
    internal async Task RunHeadStepAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _importedSinceHeadStep = false;
        try
        {
            await RunHeadStepCoreAsync(token);
        }
        catch
        {
            // Whichever caller absorbs the fault, the imports are not yet reflected in the head, so the next pass runs the step again.
            _importedSinceHeadStep = true;
            throw;
        }
    }

    private async Task RunHeadStepCoreAsync(CancellationToken token)
    {
        _importsSinceHeadStep = 0;
        _headStepMs = slotClock.UnixMilliseconds;

        IBlockImporter importer = _importer!;
        HeadView head = importer.ComputeHead();
        if (_logger.IsDebug) _logger.Debug($"Head step: head {head.HeadRoot} at slot {head.HeadSlot}, sync tip slot {_syncTip.Slot}, justified epoch {head.Justified.Epoch}, finalized epoch {head.Finalized.Epoch}, wall slot {slotClock.CurrentSlot}");
        if (head.HeadExecutionHash is { } headExec)
        {
            PayloadStatusV1? status = await ForkchoiceUpdatedAsync(head, headExec, token);
            if (status?.Status == PayloadStatus.Invalid)
            {
                if (_logger.IsWarn) _logger.Warn($"Execution layer reported head {head.HeadRoot} INVALID (latest valid hash {status.LatestValidHash}); invalidating and re-running fork choice");
                _elInSync = false;
                Metrics.BeaconChainElInSync = 0;
                ApplyForkchoiceVerdict(importer, head.HeadRoot, headExec, status);
                head = importer.ComputeHead();
                if (head.HeadExecutionHash is { } retryExec)
                {
                    PublishHead(importer, head, AdvertisedFinalizedEpoch(head.Finalized), false);
                    headExec = retryExec;
                    status = await ForkchoiceUpdatedAsync(head, retryExec, token);
                    if (status?.Status == PayloadStatus.Invalid)
                    {
                        ApplyForkchoiceVerdict(importer, head.HeadRoot, headExec, status);
                        head = importer.ComputeHead();
                    }
                }
            }

            if (status is not null)
            {
                // specs/bellatrix/optimistic-sync.md: a NOT_VALIDATED head and its ancestors become VALID on the engine's answer.
                if (status.Status == PayloadStatus.Valid && _appliedValidHead != (head.HeadRoot, headExec, head.HeadPayloadFull))
                {
                    if (ApplyForkchoiceVerdict(importer, head.HeadRoot, headExec, status))
                        _appliedValidHead = (head.HeadRoot, headExec, head.HeadPayloadFull);
                    head = importer.ComputeHead();
                }

                TrackExecutionSyncTransition(status);
            }
        }

        if (_lastHead is { } previous && head.Finalized.Epoch > previous.Finalized.Epoch)
        {
            if (_logger.IsInfo) _logger.Info($"Finalized epoch={head.Finalized.Epoch} root={head.Finalized.Root}");
            importer.OnFinalized(head.Finalized);
        }

        if (_gossipHeadMayAdvanceTip)
        {
            _gossipHeadMayAdvanceTip = false;
            if (head.HeadSlot > _syncTip.Slot)
            {
                _syncTip = new Tip(head.HeadRoot, head.HeadSlot);
                if (Volatile.Read(ref _activeRangeSyncRounds) > 0) EndRangeSyncRound();
            }
        }

        // Needs a pre-Gloas head from this run, so a restart past the fork does not show it again.
        if (_lastHead is { } priorHead && !spec.IsGloasSlot(priorHead.HeadSlot) && spec.IsGloasSlot(head.HeadSlot) && _logger.IsInfo)
        {
            _logger.Info(GloasForkBanner.Render(head.HeadSlot, spec.GetEpoch(head.HeadSlot)));
        }

        (Hash256?, Hash256?) previousHead = (_lastHead?.HeadRoot, _lastHead?.HeadExecutionHash);
        _lastHead = head;
        Metrics.BeaconChainHeadSlot = head.HeadSlot;
        Volatile.Write(ref _publishedHeadSlot, head.HeadSlot);
        RefreshHeadSlotDelay();
        ulong finalizedEpoch = AdvertisedFinalizedEpoch(head.Finalized);
        Metrics.BeaconChainFinalizedEpoch = finalizedEpoch;
        Metrics.BeaconChainJustifiedEpoch = head.Justified.Epoch;
        Metrics.BeaconChainElInSync = _elInSync ? 1 : 0;
        PublishHead(importer, head, finalizedEpoch, _elInSync);

        // A payload attestation is accepted for the wall slot and, within the clock disparity, its neighbours.
        ulong wallSlot = slotClock.CurrentSlot;
        for (ulong slot = wallSlot == 0 ? 0 : wallSlot - 1; slot <= wallSlot + 1; slot++)
        {
            gossipSeen.SetPtc(slot, PtcReader is { } reader ? reader(head.HeadRoot, slot) : (importer as BlockImporter)?.GetPtc(head.HeadRoot, slot));
        }

        // Topics exist only once the libp2p host has started.
        if (!GossipStarted && p2p.LocalPeerId is not null && head.HeadSlot + GossipStartDistanceSlots >= slotClock.CurrentSlot)
        {
            StartGossip();
        }

        // A head that moves, or whose Gloas payload arrives, after the next slot's payload was prepared leaves that build on the old head, which the proposal discards.
        if ((head.HeadRoot, head.HeadExecutionHash) != previousHead && _preparedSlot == slotClock.CurrentSlot + 1 && importer is BlockImporter blockImporter)
            await PreparePayloadAsync(blockImporter, head, _preparedSlot);
    }

    /// <summary>Has the execution layer start building the payload of <paramref name="slot"/> on <paramref name="head"/>, unless the node is syncing.</summary>
    /// <remarks>
    /// While the node catches up, an execution layer ahead of it keeps its own head, and a build on the older head last sent would move it
    /// back; <see cref="IProposerApi.ProduceBlock"/> refuses then anyway.
    /// </remarks>
    private async Task PreparePayloadAsync(BlockImporter importer, HeadView head, ulong slot)
    {
        if (slotClock.IsSyncing(slotClock.SyncDistance(head.HeadSlot))) return;
        if (ValidForkchoice(head) is not { } sent) return;
        if (spec.IsGloasSlot(slot)) await gloasBlockProducer.PreparePayloadAsync(importer, head, sent.Head, sent.Safe, sent.Finalized, slot);
        else await beaconBlockProducer.PreparePayloadAsync(importer, head.HeadRoot, sent.Head, sent.Safe, sent.Finalized, slot);
    }

    private void PublishHead(IBlockImporter importer, HeadView head, ulong finalizedEpoch, bool executionInSync)
    {
        statusHolder.JustifiedRoot = head.Justified.Root;
        statusHolder.ExecutionInSync = executionInSync;
        StatusMessageV2 headStatus = new()
        {
            ForkDigest = _digestBytes ??= _currentDigest.ToArray(),
            FinalizedRoot = head.Finalized.Root,
            FinalizedEpoch = finalizedEpoch,
            HeadRoot = head.HeadRoot,
            HeadSlot = head.HeadSlot,
        };
        Hash256? fullHeadRoot = head.HeadPayloadFull ? head.HeadRoot : null;
        statusHolder.Publish(headStatus, fullHeadRoot);
        HeadSnapshot? previousSnapshot = headSnapshots.Current;
        bool capture = headSnapshots.CaptureState;
        headSnapshots.Current = new HeadSnapshot(headStatus, fullHeadRoot, head.Justified.Root, executionInSync)
        {
            ForkChoice = forkChoiceSnapshots.Current,
            State = capture ? ReadApiState(importer, head.HeadRoot, previousSnapshot) : null,
            JustifiedState = capture ? ReadApiCheckpointState(importer, head.Justified, previousSnapshot) : null,
            FinalizedState = capture ? ReadApiCheckpointState(importer, new CheckpointRef(finalizedEpoch, head.Finalized.Root), previousSnapshot) : null,
        };
    }

    /// <summary>The post-state of <paramref name="root"/> for the Beacon API: the one <paramref name="previous"/> captured for it, otherwise the one the importer holds.</summary>
    private ForkedBeaconState? ReadApiState(IBlockImporter importer, Hash256 root, HeadSnapshot? previous) =>
        previous?.GetState(root) ?? (ApiStateReader is { } reader ? reader(root) : (importer as BlockImporter)?.GetStateForApi(root));

    private CheckpointStateSnapshot? ReadApiCheckpointState(IBlockImporter importer, CheckpointRef checkpoint, HeadSnapshot? previous)
    {
        if (previous?.JustifiedState is { } justified && justified.Checkpoint == checkpoint) return justified;
        if (previous?.FinalizedState is { } finalized && finalized.Checkpoint == checkpoint) return finalized;
        ForkedBeaconState? state = ApiCheckpointStateReader is { } reader ? reader(checkpoint) : (importer as BlockImporter)?.GetCheckpointStateForApi(checkpoint);
        if (state is null) return null;
        CachedBeaconStateHasher hasher = _apiCheckpointHasher ??= new();
        Hash256 root = state switch
        {
            ForkedBeaconState.OfFulu fulu => hasher.HashTreeRoot(fulu.State),
            ForkedBeaconState.OfGloas gloas => hasher.HashTreeRoot(gloas.State),
            _ => throw new NotSupportedException(),
        };
        return new CheckpointStateSnapshot(checkpoint, state, root);
    }

    /// <summary>Applies the execution layer's forkchoice verdict for <paramref name="headRoot"/> to fork choice, dropping one that contradicts an earlier verdict.</summary>
    private bool ApplyForkchoiceVerdict(IBlockImporter importer, Hash256 headRoot, Hash256 headExecutionHash, PayloadStatusV1 status)
    {
        try
        {
            importer.OnForkchoiceUpdated(headRoot, headExecutionHash, status);
            return true;
        }
        catch (ProtoArrayException e)
        {
            if (_logger.IsError) _logger.Error($"Execution layer reported head {headRoot} {status.Status} (latest valid hash {status.LatestValidHash}) against an earlier verdict; ignoring it: {e.Message}");
            return false;
        }
    }

    /// <summary>Points the execution layer at the anchor payload through <see cref="ForkchoiceUpdatedAsync"/>, so the first head step does not repeat an unchanged state.</summary>
    internal Task<PayloadStatusV1?> KickExecutionAsync(Hash256 anchorRoot)
    {
        CheckpointRef anchor = new(spec.GetEpoch(_anchorSlot), anchorRoot);
        return ForkchoiceUpdatedAsync(new HeadView(anchorRoot, _anchorSlot, _anchorExecutionHash, null, null, anchor, anchor), _anchorExecutionHash, CancellationToken.None);
    }

    /// <summary>Deduplicates unchanged forkchoiceUpdated calls within ForkchoiceResendInterval while maintaining EL liveness. Failed calls are not remembered and retry at the next head step.</summary>
    private async Task<PayloadStatusV1?> ForkchoiceUpdatedAsync(HeadView head, Hash256 headExec, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Hash256 finalized = head.FinalizedExecutionHash ?? _anchorExecutionHash;
        ForkchoiceHashes sent = new(SentHead(head.HeadRoot, headExec), head.SafeExecutionHash ?? finalized, finalized);
        long now = slotClock.UnixMilliseconds;
        if (_lastForkchoice is { } last && last.Hashes == sent && last.Status.Status != PayloadStatus.Invalid
            && now - last.SentAtMs < (long)ForkchoiceResendInterval.TotalMilliseconds)
        {
            return last.Status;
        }

        _appliedValidHead = null;
        PayloadStatusV1 status;
        Volatile.Write(ref _forkchoiceHeadSlot, head.HeadSlot);
        try
        {
            status = await engine.ForkchoiceUpdated(sent.Head, sent.Safe, sent.Finalized).WaitAsync(token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            _elInSync = false;
            _lastForkchoice = null;
            if (_logger.IsWarn) _logger.Warn($"forkchoiceUpdated returned no status; it is sent again on the next head step: {e.Message}");
            return null;
        }

        _lastForkchoice = (sent, now, status);
        return status;
    }

    private readonly record struct ForkchoiceHashes(Hash256 Head, Hash256 Safe, Hash256 Finalized);

    /// <summary>The head hash forkchoiceUpdated names for the payload <paramref name="headExec"/> of the block <paramref name="headRoot"/>.</summary>
    /// <remarks>A genesis anchor's node keeps its default payload's zero hash, as safe and finalized report it in the spec; the head names the execution genesis block instead.</remarks>
    private Hash256 SentHead(Hash256 headRoot, Hash256 headExec) => headExec == Hash256.Zero && headRoot == _anchorRoot ? _anchorExecutionHash : headExec;

    /// <summary>The forkchoice state last sent when the execution layer answered it VALID for the payload of <paramref name="head"/>: the only state a block is built on.</summary>
    private ForkchoiceHashes? ValidForkchoice(HeadView head) =>
        _lastForkchoice is { Status.Status: PayloadStatus.Valid } last && head.HeadExecutionHash is { } headExec && last.Hashes.Head == SentHead(head.HeadRoot, headExec) ? last.Hashes : null;

    /// <summary>Builds the asked block on the head a head step selects, and answers <paramref name="produced"/> with the block or the refusal.</summary>
    /// <remarks>
    /// A request whose caller stopped waiting is already answered, and is skipped; one of a slot the clock has passed is refused. One admitted
    /// before its slot's tick waits for it, so the head is selected with the proposer boost cleared and the votes before the slot applied
    /// (phase0/validator.md "Block proposal").
    /// </remarks>
    private async Task ProduceBlockAsync<TBlock>(ulong slot, TaskCompletionSource<TBlock> produced, Func<BlockImporter, HeadView, ForkchoiceHashes, Task<TBlock>> produce, CancellationToken token)
    {
        if (produced.Task.IsCompleted) return;
        if (slot > _appliedSlotTick)
        {
            _earlyProductions.Add(new EarlyProduction(slot, workerToken => ProduceBlockAsync(slot, produced, produce, workerToken), produced.TrySetException));
            return;
        }

        try
        {
            // Always: a vote applied since the last head step does not mark the cached head stale.
            await RunHeadStepAsync(token);
            if (_importer is not BlockImporter importer || _lastHead is not { } head)
                throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, "The node has no head to build a block on.");
            if (head.HeadSlot >= slot)
                throw new BeaconNodeApiException(BeaconNodeApiError.InvalidRequest, $"Slot {slot} is not after the head at slot {head.HeadSlot}.");
            if (ValidForkchoice(head) is not { } sent)
                throw new BeaconNodeApiException(BeaconNodeApiError.NotReady, $"The execution layer has not confirmed the head {head.HeadRoot} VALID.");
            // The head step may have outlasted the caller's wait or the slot.
            if (produced.Task.IsCompleted) return;
            if (slot < slotClock.CurrentSlot)
                throw new BeaconNodeApiException(BeaconNodeApiError.InvalidRequest, $"Slot {slot} is behind the current slot {slotClock.CurrentSlot}.");
            produced.TrySetResult(await produce(importer, head, sent));
        }
        catch (Exception e)
        {
            produced.TrySetException(e);
            if (e is OperationCanceledException && token.IsCancellationRequested) throw;
        }
    }

    /// <summary>Gives the pool every column of a block this node published, imports the block as one from gossip and answers the item with whether it was integrated.</summary>
    private async Task ImportLocalBlockAsync(LocalBlockItem item, CancellationToken token)
    {
        ulong slot = item.Block.Message!.Slot;
        // Every column, not only the sampled ones: the proposer serves its sidecars for the request window (fulu/validator.md "Sidecar retention").
        foreach (DataColumnSidecar column in item.Columns) columnPool.Add(item.Root, slot, column);

        BlockImportResult result;
        try
        {
            result = await ImportBlockAsync(new ForkedSignedBeaconBlock.OfFulu(item.Block), token, knownRoot: item.Root);
        }
        catch (Exception e)
        {
            item.Integrated.TrySetException(e);
            throw;
        }

        // Before its slot the block waits for a retry, so the publication is answered after it.
        if (result == BlockImportResult.FutureSlot)
        {
            _earlyLocalBlocks.Add(item);
            return;
        }

        AnswerLocalBlock(item, result);
    }

    private void AnswerLocalBlock(LocalBlockItem item, BlockImportResult result)
    {
        // Known already when another import of the same block won the race.
        bool integrated = result is BlockImportResult.Imported or BlockImportResult.AlreadyKnown;
        item.Integrated.TrySetResult(integrated);
        if (!integrated && _logger.IsWarn) _logger.Warn($"The block {item.Root} this node published for slot {item.Block.Message!.Slot} was not imported: {result}");
    }

    /// <summary>Answers the publications of the early local blocks due by <paramref name="slot"/>, whose retry has run.</summary>
    private void AnswerEarlyLocalBlocks(ulong slot)
    {
        foreach (LocalBlockItem due in _earlyLocalBlocks.FindAll(early => early.Block.Message!.Slot <= slot))
        {
            _earlyLocalBlocks.Remove(due);
            AnswerLocalBlock(due, _importer!.IsKnown(due.Root) ? BlockImportResult.Imported : BlockImportResult.FutureSlot);
        }
    }

    private void TrackExecutionSyncTransition(PayloadStatusV1 status)
    {
        if (!_elInSync && status.Status == PayloadStatus.Valid)
        {
            _elInSync = true;
            if (_logger.IsInfo) _logger.Info("Execution layer is in sync with the beacon chain head (forkchoiceUpdated returned VALID)");
        }
        else if (_elInSync && status.Status == PayloadStatus.Syncing)
        {
            _elInSync = false;
            if (_logger.IsWarn) _logger.Warn("Execution layer fell back to SYNCING");
        }
    }

    private void ReleaseEarlyGossipBlocks(ulong slot)
    {
        foreach (GossipBlockItem due in _earlyGossipBlocks.FindAll(early => early.Block.Slot <= slot))
        {
            _earlyGossipBlocks.Remove(due);
            if (!_work.Writer.TryWrite(due))
            {
                due.Verdict?.Complete(MessageValidity.Throttled);
            }
        }
    }

    /// <summary>Per-slot work: fork-choice tick, head step, BPO/fork digest rotation, and the once-per-epoch status log.</summary>
    internal async Task ProcessSlotAsync(ulong slot, CancellationToken token)
    {
        ReleaseEarlyGossipBlocks(slot);
        SweepGossipVerdicts();
        columnRouter.RetryPendingGloas();
        _importer!.OnSlotTick(slot);
        await RunHeadStepAsync(token);
        if (_lastHead is { } stalled && HasHeadStalled(stalled.HeadSlot, slot) && GossipStarted && stalled.HeadSlot + GossipStartDistanceSlots < slot)
        {
            ResumeRangeSyncFromHead(slot);
        }

        // A peer offered on a stale status does not count, or the signalled slot would stop following the clock.
        if (_lastHead is { } lagging && lagging.HeadSlot + FollowingHeadSlackSlots < slot)
        {
            bool peerAhead = false;
            foreach (IBeaconSyncPeer peer in peerManager.GetBestPeers(lagging.HeadSlot + 1))
            {
                if (peer.HeadSlot <= lagging.HeadSlot) continue;
                peerAhead = true;
                break;
            }
            if (!peerAhead)
            {
                SignalChainAhead(slot, $"head at slot {lagging.HeadSlot} is {slot - lagging.HeadSlot} slots behind the wall clock and no peer's status is past it");
            }
        }

        ulong epoch = spec.GetEpoch(slot);
        if (_nextRotation is { } rotation && epoch >= rotation.Epoch)
        {
            _currentDigest = rotation.Digest;
            _digestBytes = null;
            _nextRotation = GossipTopics.NextRotation(spec, rotation.Epoch);
            discovery.UpdateLocalEnr();
            if (_logger.IsInfo) _logger.Info($"Rotated beacon gossip fork digest to 0x{rotation.Digest} at epoch {epoch}");
        }

        // Empty until StartGossip has started the routers.
        if (_gossipDigests.Length > 0)
        {
            TryStartColumnGossip();
            ReconcileGossipDigests(epoch);
            // After the digests are joined, so a subnet is advertised only once its topics are.
            attestationSubnets.Update(slot);
            syncCommitteeSubnets.Update(epoch);
        }

        await DrainPendingRetriesAsync(token);
        AnswerEarlyLocalBlocks(slot);
        RecoverGloasColumns(token);
        await DrainPendingEnvelopesAsync(token);
        ReleaseIdleColumnWatches();

        if (epoch > _statusLogEpoch && _lastHead is { } head && _logger.IsInfo)
        {
            _statusLogEpoch = epoch;
            _logger.Info($"Beacon chain: head slot {head.HeadSlot} ({head.HeadRoot}), finalized epoch {head.Finalized.Epoch}, peers {peerManager.PeerCount}/{config.TargetPeerCount}, EL {(!engine.IsAvailable ? "unavailable" : _elInSync ? "in sync" : "syncing")}");
        }
    }

    /// <summary>Queues the building of the unsigned block of <paramref name="slot"/> on the head, answered through <paramref name="produced"/>.</summary>
    /// <returns><see langword="false"/> when the import worker's queue is full.</returns>
    public bool TryQueueBlockProduction(ulong slot, BlsSignature randaoReveal, Hash256 graffiti, TaskCompletionSource<ProducedBlock> produced) =>
        _work.Writer.TryWrite(new ProduceBlockItem(slot, randaoReveal, graffiti, produced));

    /// <summary><see cref="TryQueueBlockProduction"/> for a Gloas slot.</summary>
    public bool TryQueueGloasBlockProduction(ulong slot, BlsSignature randaoReveal, Hash256 graffiti, TaskCompletionSource<ProducedGloasBlock> produced) =>
        _work.Writer.TryWrite(new ProduceGloasBlockItem(slot, randaoReveal, graffiti, produced));

    /// <summary>
    /// Queues the import of a block this node published, with its data column sidecars: all of them in column order, or none for a block without
    /// blobs. <paramref name="integrated"/> is answered with whether the block was imported.
    /// </summary>
    public ValueTask QueueLocalBlockAsync(SignedBeaconBlock block, Hash256 root, DataColumnSidecar[] columns, TaskCompletionSource<bool> integrated, CancellationToken token) =>
        _work.Writer.WriteAsync(new LocalBlockItem(block, root, columns, integrated), token);

    /// <inheritdoc/>
    public bool TryQueueBeaconBlock(ForkedSignedBeaconBlock block, GossipVerdict verdict) => _work.Writer.TryWrite(new GossipBlockItem(block, verdict));

    /// <inheritdoc/>
    public bool TryQueueAggregateAndProof(SignedAggregateAndProof aggregate, GossipVerdict verdict) =>
        QueueVote(new GossipAggregateItem(aggregate, verdict), verdict.NotBeforeSlot, _heldAggregates);

    /// <inheritdoc/>
    public bool TryQueueGloasAggregateAndProof(SignedAggregateAndProofGloas aggregate, GossipVerdict verdict) =>
        QueueVote(new GossipGloasAggregateItem(aggregate, verdict), verdict.NotBeforeSlot, _heldAggregates);

    /// <inheritdoc/>
    public bool TryQueueAttesterSlashing(AttesterSlashing slashing, GossipVerdict verdict) => QueueVote(new GossipAttesterSlashingItem(slashing, verdict));

    /// <inheritdoc/>
    public bool TryQueueGloasAttesterSlashing(AttesterSlashingGloas slashing, GossipVerdict verdict) => QueueVote(new GossipGloasAttesterSlashingItem(slashing, verdict));

    /// <inheritdoc/>
    public bool TryQueueExecutionPayloadEnvelope(SignedExecutionPayloadEnvelope envelope, GossipVerdict verdict)
    {
        payloadArrivals.RecordReceived(envelope);
        return _work.Writer.TryWrite(new GossipEnvelopeItem(envelope, verdict));
    }

    /// <inheritdoc/>
    public bool TryQueuePayloadAttestationMessage(PayloadAttestationMessage vote, GossipVerdict verdict) => QueueVote(new GossipPayloadAttestationItem(vote, verdict));

    /// <inheritdoc/>
    /// <remarks>One the full vote queue refuses still counts against the slot's budget: the worker is behind as it is.</remarks>
    public void OnAcceptedAttestation(Attestation attestation)
    {
        if (_subnetAttestations.TryTake(slotClock.CurrentSlot)) QueueGossipAttestation(attestation);
    }

    /// <summary>Queues an attestation that passed the <c>beacon_attestation_{subnet_id}</c> gossip checks for fork choice on the worker, with the gossip votes.</summary>
    /// <returns><c>false</c> when the vote queue is full and the attestation is dropped.</returns>
    internal bool QueueGossipAttestation(Attestation attestation) => QueueVote(new GossipAttestationItem(attestation), attestation.Data!.Slot, _pendingAttestations);

    private bool QueueVote(WorkItem vote) => QueueVote(vote, 0, _votes);

    /// <param name="early">The queue the vote waits in when <paramref name="notBeforeSlot"/> is after the newest queued tick.</param>
    private bool QueueVote(WorkItem vote, ulong notBeforeSlot, Channel<QueuedVote> early)
    {
        ulong newestTick = Volatile.Read(ref _newestSlotTick);
        Channel<QueuedVote> queue = notBeforeSlot > newestTick ? early : _votes;
        newestTick = Math.Max(newestTick, notBeforeSlot);
        // A vote stamped with a tick the worker has not reached cannot be read until then, so a tick stuck behind a full work channel must not let them fill the queue.
        bool ahead = newestTick > Volatile.Read(ref _reachedSlotTick);
        if (ahead && Interlocked.Increment(ref _votesAheadOfTick) > MaxVotesAheadOfTick)
        {
            Interlocked.Decrement(ref _votesAheadOfTick);
        }
        else if (queue.Writer.TryWrite(new QueuedVote(vote, newestTick, ahead)))
        {
            WakeForVotes();
            return true;
        }
        else if (ahead)
        {
            Interlocked.Decrement(ref _votesAheadOfTick);
        }

        Interlocked.Increment(ref Metrics.GossipDroppedCount);
        return false;
    }

    // A wake refused by a full work channel is not needed: the worker has a pass to run, and each pass reads the votes.
    private void WakeForVotes()
    {
        if (Interlocked.Exchange(ref _voteWakeQueued, 1) == 0)
        {
            _work.Writer.TryWrite(VoteWakeItem.Instance);
        }
    }

    private void StartGossip() => StartGossip(p2p.GetTopic);

    /// <summary>Subscribes wall-epoch digests from <see cref="GossipTopics.DigestsAround"/> and sampled column subnets, routing droppable gossip into work.</summary>
    /// <remarks>Until discovery advertises custody, every tick retries column subscriptions.</remarks>
    internal void StartGossip(Func<string, ITopic> getTopic)
    {
        GossipStarted = true;
        _getTopic = getTopic;
        gossipSeen.RequiresPtc = true;
        if (!TryStartColumnGossip() && _logger.IsWarn)
        {
            _logger.Warn("No local column custody yet; data column sidecar subnets are subscribed once discovery has one");
        }

        ReconcileGossipDigests(slotClock.CurrentEpoch);
        if (_logger.IsInfo) _logger.Info($"Within {GossipStartDistanceSlots} slots of the wall clock - gossip following started");
    }

    private bool TryStartColumnGossip()
    {
        if (_columnGossipStarted)
        {
            return true;
        }

        if (_custody.Current is not { } custody)
        {
            return false;
        }

        // fulu/das-core.md custody sampling: availability needs every sampled column, so its subnet is subscribed, not only the custodied ones.
        SortedSet<ulong> subnets = [];
        foreach (ulong column in custody.SampledColumns)
        {
            subnets.Add(CustodyGroups.ComputeSubnetForDataColumnSidecar(column));
        }

        columnRouter.Start(_getTopic!, _currentDigest, [.. subnets], p2p.Publish);
        _columnGossipStarted = true;
        return true;
    }

    /// <summary>Subscribes both gossip routers to the digests of <see cref="GossipTopics.DigestsAround"/> at <paramref name="epoch"/> and unsubscribes the rest.</summary>
    /// <remarks>An epoch older than the last one applied is ignored: a tick queued behind imports must not undo the window gossip started at.</remarks>
    internal void ReconcileGossipDigests(ulong epoch)
    {
        if (_gossipDigests.Length > 0 && epoch < _reconciledEpoch)
        {
            return;
        }

        _reconciledEpoch = epoch;
        (ForkDigest Digest, bool Gloas)[] wanted = GossipTopics.DigestsAround(spec, epoch);
        foreach ((ForkDigest digest, bool _) in _gossipDigests)
        {
            if (!Array.Exists(wanted, w => w.Digest == digest))
            {
                gossipRouter.UnsubscribeDigest(digest);
                if (_columnGossipStarted)
                {
                    columnRouter.UnsubscribeDigest(digest);
                }
            }
        }

        foreach ((ForkDigest digest, bool _) in wanted)
        {
            gossipRouter.SubscribeDigest(digest);
            if (_columnGossipStarted)
            {
                columnRouter.SubscribeDigest(digest);
            }
        }

        _gossipDigests = wanted;
    }

    private void RefreshHeadSlotDelay() =>
        Metrics.BeaconChainHeadSlotDelay = (long)slotClock.CurrentSlot - (long)Volatile.Read(ref _publishedHeadSlot);

    internal async Task RunHeadSlotDelayTimerAsync(CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        ulong? preparedSlot = null;
        do
        {
            RefreshHeadSlotDelay();
            ulong nextSlot = slotClock.CurrentSlot + 1;
            if (preparedSlot != nextSlot && slotClock.TimeIntoSlot.TotalSeconds >= spec.SecondsPerSlot * 2.0 / 3
                && _work.Writer.TryWrite(new PrepareSlotItem(nextSlot)))
                preparedSlot = nextSlot;
        } while (await timer.WaitForNextTickAsync(token));
    }

    private async Task PumpSlotTicksAsync(CancellationToken token)
    {
        // From the slot Initialize ticked, so one whose boundary passed during the engine kick or the replay is ticked too.
        await foreach (ulong slot in slotClock.SlotTicks(Volatile.Read(ref _newestSlotTick), token))
        {
            await EnqueueSlotTickAsync(slot, token);
        }
    }

    internal ValueTask EnqueueSlotTickAsync(ulong slot, CancellationToken token)
    {
        Volatile.Write(ref _newestSlotTick, slot);
        return _work.Writer.WriteAsync(new SlotTickItem(slot), token);
    }

    /// <summary>Feeds range-synced blocks into the work channel, re-running as the wall clock outpaces the sync tip.</summary>
    internal async Task RunRangeSyncFeedAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            CancellationToken restart = Volatile.Read(ref _rangeSyncRestart).Token;
            // Read before the round, so a wake during it also skips the wait after it.
            CancellationToken wake = Volatile.Read(ref _rangeSyncWake).Token;
            try
            {
                await FeedRangeSyncRoundAsync(token);
            }
            catch (OperationCanceledException) when (restart.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // The feed must survive network-level failures; the next round restarts from the tip.
                if (_logger.IsDebug) _logger.Debug($"Range sync round failed and will be retried: {e.Message}");
            }

            // Caught up (or briefly stalled): in steady state gossip keeps the tip moving and this
            // loop only re-checks for gaps once per slot.
            using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token, restart, wake);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(spec.SecondsPerSlot), wait.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }
        }
    }

    private bool HasHeadStalled(ulong headSlot, ulong slot)
    {
        if (_headSlotSeen is not { } seen || seen.HeadSlot != headSlot)
        {
            _headSlotSeen = seen = (headSlot, slot);
        }

        return slot >= seen.SinceSlot + spec.SlotsPerEpoch;
    }

    /// <summary>Restarts the round and inter-round wait from the fork-choice head, at most once per epoch, so blocks skipped by an advancing sync tip can be fetched again.</summary>
    private void ResumeRangeSyncFromHead(ulong slot)
    {
        if (_lastHead is not { } head || (_rangeSyncResumedAtSlot is { } resumedAt && slot < resumedAt + spec.SlotsPerEpoch))
        {
            return;
        }

        _rangeSyncResumedAtSlot = slot;
        if (_syncTip.Root != head.HeadRoot)
        {
            _syncTip = new Tip(head.HeadRoot, head.HeadSlot);
        }

        // Cancelled asynchronously, so the round's continuations do not run on the worker.
        _ = Interlocked.Exchange(ref _rangeSyncRestart, new CancellationTokenSource()).CancelAsync();
        if (_logger.IsInfo) _logger.Info($"Beacon head at slot {head.HeadSlot} is stuck ({slot - Math.Min(slot, head.HeadSlot)} behind wall slot {slot}); resuming range sync from the head");
    }

    /// <summary>Feeds one range-sync round from the tip until completion or <see cref="ResumeRangeSyncFromHead"/> cancellation.</summary>
    /// <remarks>Gloas bid-only blocks share an ExecutionPayloadEnvelopesByRange request per buffered run (gloas/p2p-interface.md).
    /// Flush at <see cref="RangeSync.DefaultBatchSize"/>, before exceeding MAX_REQUEST_PAYLOADS slots, at a pre-Gloas block,
    /// or at round completion.</remarks>
    internal async Task FeedRangeSyncRoundAsync(CancellationToken token)
    {
        Interlocked.Increment(ref _activeRangeSyncRounds);
        try
        {
            // Before the tip, so a resume that moves the tip after this read also ends this round.
            CancellationToken restart = Volatile.Read(ref _rangeSyncRestart).Token;
            Tip tip = _syncTip;
            // A tip that is the fork-choice head is abandoned for finalized only on the word of two peers, so one peer cannot force a re-download each slot.
            bool tipIsHead = tip.Root == _lastHead?.HeadRoot;
            RangeSync.AnchorFallback? fallback = store.TryGetAnchor(out Hash256? finalizedRoot, out ulong finalizedSlot) && finalizedSlot < tip.Slot
                ? new RangeSync.AnchorFallback(finalizedRoot, finalizedSlot, () => { }, tipIsHead ? 2 : 1)
                : null;
            if (_rangeHeld is { } held && held.Tip.Slot > tip.Slot)
            {
                // Nothing past the held blocks can be held once the share is full, so fetching it would only repeat.
                if (Volatile.Read(ref _pendingCount) >= MaxRangeHeldBlocks)
                {
                    return;
                }

                if (_logger.IsDebug) _logger.Debug($"Range sync round starts past the blocks held for a deferred block, at slot {held.Tip.Slot} instead of {tip.Slot}");
                // A rejected held branch may also have an orphaned imported tip, so keep the finalized fallback when available and the tip is not the head.
                RangeSync.AnchorFallback? beforeTip = tipIsHead ? null : fallback;
                fallback = new RangeSync.AnchorFallback(beforeTip?.Root ?? tip.Root, beforeTip?.Slot ?? tip.Slot, () => Interlocked.CompareExchange(ref _rangeHeld, null, held));
                tip = held.Tip;
            }

            if (slotClock.CurrentSlot <= tip.Slot)
            {
                return;
            }

            using CancellationTokenSource round = CancellationTokenSource.CreateLinkedTokenSource(token, restart);
            token = round.Token;

            List<ForkedSignedBeaconBlock.OfGloas> gloasRun = [];
            List<IBeaconSyncPeer> sources = [];
            IBeaconSyncPeer source = null!;
            await foreach (ForkedSignedBeaconBlock block in rangeSync.Run(tip.Root, tip.Slot, () => slotClock.CurrentSlot, token, fallback, peer => source = peer, retryToken => WriteGloasRunAsync(gloasRun, sources, restart, retryToken), superseded: restart))
            {
                if (block is not ForkedSignedBeaconBlock.OfGloas gloas)
                {
                    await WriteGloasRunAsync(gloasRun, sources, restart, token);
                    await _work.Writer.WriteAsync(new RangeBlockItem(block, source, restart), token);
                    continue;
                }

                if (gloasRun.Count > 0 && gloas.Slot - gloasRun[0].Slot >= ExecutionPayloadEnvelopesProtocolBase.MaxRequestPayloads)
                {
                    await WriteGloasRunAsync(gloasRun, sources, restart, token);
                }

                gloasRun.Add(gloas);
                sources.Add(source);
                if ((ulong)gloasRun.Count >= RangeSync.DefaultBatchSize)
                {
                    await WriteGloasRunAsync(gloasRun, sources, restart, token);
                }
            }

            await WriteGloasRunAsync(gloasRun, sources, restart, token);
        }
        finally
        {
            Interlocked.Decrement(ref _activeRangeSyncRounds);
        }
    }

    /// <summary>Writes blocks in order with available envelopes. A FULL child proves its parent payload belongs to the chain; the last envelope needs a peer response. Missing required envelopes are recovered by root.</summary>
    private async Task WriteGloasRunAsync(List<ForkedSignedBeaconBlock.OfGloas> run, List<IBeaconSyncPeer> sources, CancellationToken restart, CancellationToken token)
    {
        if (run.Count == 0)
        {
            return;
        }

        (SignedExecutionPayloadEnvelope Envelope, IBeaconSyncPeer Source)?[] envelopes = await FetchRunEnvelopesAsync(run, token);
        for (int i = 0; i < run.Count; i++)
        {
            await _work.Writer.WriteAsync(new RangeBlockItem(run[i], sources[i], restart), token);
            if (envelopes[i] is { } served && (i == run.Count - 1 || IsPayloadOnChain(run[i], run[i + 1])))
            {
                await _work.Writer.WriteAsync(new RangeEnvelopeItem(served.Envelope, served.Source), token);
            }
        }

        run.Clear();
        sources.Clear();
    }

    private static ExecutionPayloadBid BidOf(ForkedSignedBeaconBlock.OfGloas block) => block.Block.Message!.Body!.SignedExecutionPayloadBid!.Message!;

    private static bool IsPayloadOnChain(ForkedSignedBeaconBlock.OfGloas block, ForkedSignedBeaconBlock.OfGloas child) =>
        BidOf(child).ParentBlockHash == BidOf(block).BlockHash;

    private async Task<(SignedExecutionPayloadEnvelope Envelope, IBeaconSyncPeer Source)?[]> FetchRunEnvelopesAsync(List<ForkedSignedBeaconBlock.OfGloas> run, CancellationToken token)
    {
        (SignedExecutionPayloadEnvelope Envelope, IBeaconSyncPeer Source)?[] found = new (SignedExecutionPayloadEnvelope, IBeaconSyncPeer)?[run.Count];
        Dictionary<Hash256, int> indexByRoot = [with(run.Count)];
        for (int i = 0; i < run.Count; i++)
        {
            indexByRoot[run[i].ComputeMessageRoot()] = i;
        }

        ulong startSlot = run[0].Slot;
        ulong count = run[^1].Slot - startSlot + 1;
        // Status v2 earliest_available_slot (fulu/p2p-interface.md): prefer peers serving from the run start; with none, a peer serving part of the run still beats none.
        IReadOnlyList<IBeaconSyncPeer> reaching = peerManager.GetBestPeers(startSlot);
        List<IBeaconSyncPeer> eligible = [with(reaching.Count)];
        foreach (IBeaconSyncPeer peer in reaching)
        {
            if (peer.EarliestAvailableSlot <= startSlot) eligible.Add(peer);
        }
        if (eligible.Count == 0)
        {
            foreach (IBeaconSyncPeer peer in reaching)
            {
                if (peer.EarliestAvailableSlot <= run[^1].Slot) eligible.Add(peer);
            }
        }
        Hash256 firstRoot = run[0].ComputeMessageRoot();
        if (!_rangeEnvelopePeerSelections.TryGet(firstRoot, out RangeSync.ColumnFetchRotation? rotation))
        {
            rotation = new RangeSync.ColumnFetchRotation(slotClock);
            _rangeEnvelopePeerSelections.Set(firstRoot, rotation);
        }
        IReadOnlyList<IBeaconSyncPeer> peers = rotation.Take(eligible, MaxBackfillPeersPerRequest);
        for (int p = 0; p < peers.Count && p < MaxBackfillPeersPerRequest; p++)
        {
            IBeaconSyncPeer peer = peers[p];
            IReadOnlyList<SignedExecutionPayloadEnvelope> envelopes;
            try
            {
                envelopes = await peer.RequestExecutionPayloadEnvelopesByRangeAsync(startSlot, count, token);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                peer.ReportFailure(PeerFailureClassifier.Classify(e), $"Execution-payload-envelopes-by-range from slot {startSlot} failed: {e.Message}");
                continue;
            }

            bool[] served = new bool[run.Count];
            bool invalid = false;
            foreach (SignedExecutionPayloadEnvelope envelope in envelopes)
            {
                if (envelope.Message is { BeaconBlockRoot: { } otherRoot } && !indexByRoot.ContainsKey(otherRoot))
                {
                    continue;
                }

                if (envelope.Message is not { BeaconBlockRoot: { } root } message
                    || !indexByRoot.TryGetValue(root, out int index)
                    || !MatchesBid(message, run[index]))
                {
                    peer.ReportFailure(PeerFailureReason.ProtocolViolation, $"Execution-payload-envelopes-by-range from slot {startSlot} returned an envelope for no block of the range");
                    invalid = true;
                    continue;
                }

                served[index] = true;
                found[index] ??= (envelope, peer);
            }

            // Networking BeaconBlocksByRange, which this request follows: a reply MAY stop early, but MUST NOT skip one that exists.
            // A served envelope puts its block, and so every earlier block of the run, on the peer's chain, where the same bids decide each payload.
            int lastServed = Array.LastIndexOf(served, true);
            for (int i = 0; !invalid && i < lastServed; i++)
            {
                if (!served[i] && run[i].Slot >= peer.EarliestAvailableSlot && IsPayloadOnChain(run[i], run[i + 1]))
                {
                    peer.ReportFailure(PeerFailureReason.ProtocolViolation, $"Execution-payload-envelopes-by-range from slot {startSlot} skipped the on-chain payload of slot {run[i].Slot}");
                    break;
                }
            }

            if (HasEveryOnChainEnvelope(run, found))
            {
                break;
            }
        }

        return found;
    }

    private static bool MatchesBid(ExecutionPayloadEnvelope message, ForkedSignedBeaconBlock.OfGloas block)
    {
        ExecutionPayloadBid bid = BidOf(block);
        return message.Payload is { } payload
            && payload.SlotNumber == block.Slot
            && message.BuilderIndex == bid.BuilderIndex
            && payload.BlockHash == bid.BlockHash;
    }

    private static bool HasEveryOnChainEnvelope(List<ForkedSignedBeaconBlock.OfGloas> run, (SignedExecutionPayloadEnvelope, IBeaconSyncPeer)?[] found)
    {
        for (int i = 0; i < run.Count - 1; i++)
        {
            if (found[i] is null && IsPayloadOnChain(run[i], run[i + 1]))
            {
                return false;
            }
        }

        return true;
    }

    private Task RunDiscoveryDialLoopAsync(CancellationToken token)
        => peerManager.DialDiscoveredPeersAsync(discovery.DiscoverPeers(token), token);

    /// <summary>Logs sync progress at most once per second, and only when the sync tip's slot has moved, until the node follows head in sync.</summary>
    /// <remarks>Once following head with the execution layer in sync, the per-epoch status line is enough.</remarks>
    internal void LogSyncProgress(ulong slot)
    {
        _blocksSinceProgressLog++;
        long now = slotClock.UnixMilliseconds;
        ulong wallSlot = slotClock.CurrentSlot;
        ulong behind = wallSlot > slot ? wallSlot - slot : 0;
        if (slot <= _progressLogSlot || now - _progressLogMs < ProgressLogIntervalMs || (_elInSync && behind <= FollowingHeadSlackSlots) || !_logger.IsInfo)
        {
            return;
        }

        double seconds = (now - _progressLogMs) / 1000.0;
        ulong newPayloadMs = Metrics.BeaconChainNewPayloadMilliseconds;
        _logger.Info($"Beacon sync: slot {slot} (+{slot - _progressLogSlot} slots, {_blocksSinceProgressLog / seconds:F1} blocks/s, {_importMsSinceProgressLog / _blocksSinceProgressLog} ms/block of which newPayload {(long)(newPayloadMs - _newPayloadMsAtProgressLog) / _blocksSinceProgressLog} ms), {behind} behind wall slot {wallSlot}, finalized epoch {_lastHead?.Finalized.Epoch ?? 0}, peers {peerManager.PeerCount}/{config.TargetPeerCount}, EL {(!engine.IsAvailable ? "unavailable" : _elInSync ? "in sync" : "syncing")}");
        _progressLogSlot = slot;
        _progressLogMs = now;
        _blocksSinceProgressLog = 0;
        _importMsSinceProgressLog = 0;
        _newPayloadMsAtProgressLog = newPayloadMs;
    }

    private sealed record ParkedEnvelope(SignedExecutionPayloadEnvelope Envelope, IBeaconSyncPeer? Source, ulong QueuedAtSlot, int Bytes);

    /// <summary>Envelopes held by the block root they name, first come: at most <paramref name="perBlock"/> for one root and <paramref name="total"/> in all.</summary>
    /// <remarks>An envelope already held is not held again, so a retry keeps the slot it was first queued at. Worker-only, not thread-safe.</remarks>
    private sealed class EnvelopeParking(int perBlock, int total)
    {
        private readonly Dictionary<Hash256, List<ParkedEnvelope>> _byBlock = [];
        private int _count;
        private long _bytes;
        private const int MaxBytes = 64 * 1024 * 1024;

        public bool Contains(Hash256 blockRoot) => _byBlock.ContainsKey(blockRoot);

        /// <returns>Whether the envelope is held.</returns>
        public bool Add(Hash256 blockRoot, SignedExecutionPayloadEnvelope envelope, IBeaconSyncPeer? source, ulong queuedAtSlot)
        {
            if (!_byBlock.TryGetValue(blockRoot, out List<ParkedEnvelope>? held))
            {
                if (_count >= total)
                {
                    return false;
                }

                held = [];
            }

            foreach (ParkedEnvelope parked in held)
            {
                if (ReferenceEquals(parked.Envelope, envelope))
                {
                    return true;
                }
            }

            int bytes = SignedExecutionPayloadEnvelope.GetLength(envelope);
            if (held.Count >= perBlock || _count >= total || bytes < 0 || bytes > MaxBytes - _bytes)
            {
                return false;
            }

            held.Add(new ParkedEnvelope(envelope, source, queuedAtSlot, bytes));
            _byBlock[blockRoot] = held;
            _bytes += bytes;
            _count++;
            return true;
        }

        /// <summary>Removes and returns the envelopes held for <paramref name="blockRoot"/> in arrival order.</summary>
        public List<ParkedEnvelope>? Take(Hash256 blockRoot)
        {
            if (!_byBlock.Remove(blockRoot, out List<ParkedEnvelope>? held))
            {
                return null;
            }

            _count -= held.Count;
            foreach (ParkedEnvelope parked in held) _bytes -= parked.Bytes;
            return held;
        }

        public void Remove(ParkedEnvelope parked)
        {
            Hash256 blockRoot = parked.Envelope.Message!.BeaconBlockRoot!;
            if (_byBlock.TryGetValue(blockRoot, out List<ParkedEnvelope>? held) && held.Remove(parked))
            {
                _count--;
                _bytes -= parked.Bytes;
                if (held.Count == 0)
                {
                    _byBlock.Remove(blockRoot);
                }
            }
        }

        public void RemoveWhere(Func<ParkedEnvelope, bool> predicate)
        {
            foreach (ParkedEnvelope parked in Snapshot())
            {
                if (predicate(parked))
                {
                    Remove(parked);
                }
            }
        }

        /// <summary>The envelopes held for <paramref name="blockRoot"/> in arrival order, still held.</summary>
        public List<ParkedEnvelope> HeldFor(Hash256 blockRoot) => _byBlock.TryGetValue(blockRoot, out List<ParkedEnvelope>? held) ? [.. held] : [];

        public List<ParkedEnvelope> Snapshot()
        {
            List<ParkedEnvelope> all = [with(_count)];
            foreach (List<ParkedEnvelope> held in _byBlock.Values)
            {
                all.AddRange(held);
            }

            return all;
        }
    }

    /// <summary>Runs blocking imports serially on a dedicated thread.</summary>
    /// <remarks>newPayload may block for minutes, so it cannot occupy a pool thread. The thread starts on first work
    /// and exits after <see cref="IdleTimeout"/> idle; an unused instance owns no thread and needs no disposal.</remarks>
    internal sealed class ImportThread
    {
        // Two slots, so gossip blocks 12 s apart keep one thread and its thread-local caches.
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(24);

        private readonly object _gate = new();
        private readonly Queue<Action> _queue = new();
        private readonly Action<Thread> _start;
        private bool _running;

        /// <param name="start">Starts the import thread; replaced by tests to fail it.</param>
        internal ImportThread(Action<Thread>? start = null) => _start = start ?? (static thread => thread.Start());

        /// <returns>A task with the result or the exception of <paramref name="work"/>, whose continuations never run on the import thread.</returns>
        public Task<T> RunAsync<T>(Func<T> work)
        {
            TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            long enqueuedAt = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                _queue.Enqueue(() =>
                {
                    Metrics.ObserveMicros(Metrics.BeaconChainImportQueueWaitMicros, enqueuedAt);
                    try
                    {
                        completion.SetResult(work());
                    }
                    catch (Exception e)
                    {
                        completion.SetException(e);
                    }
                });

                if (_running)
                {
                    Monitor.Pulse(_gate);
                }
                else
                {
                    _running = true;
                    try
                    {
                        _start(new Thread(Run) { IsBackground = true, Name = "Beacon block import" });
                    }
                    catch
                    {
                        // No thread will drain the queue, so the next call must start one instead of waiting for it.
                        _running = false;
                        _queue.Clear();
                        throw;
                    }
                }
            }

            return completion.Task;
        }

        private void Run()
        {
            while (true)
            {
                Action work;
                lock (_gate)
                {
                    while (!_queue.TryDequeue(out work!))
                    {
                        if (!Monitor.Wait(_gate, IdleTimeout) && _queue.Count == 0)
                        {
                            _running = false;
                            return;
                        }
                    }
                }

                work();
            }
        }
    }
}
