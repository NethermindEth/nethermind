// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Attributes;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Network.Libp2p;
using Snappier;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Why a <c>data_column_sidecar_{subnet_id}</c> gossip message was dropped.</summary>
public enum ColumnGossipDropReason
{
    Oversized,
    InvalidSnappy,
    InvalidSsz,
    WrongSubnet,
    FutureSlot,
    StaleSlot,
    Duplicate,
    FailedStructure,
    FailedBlobCount,
    FailedInclusionProof,
    FailedKzgProofs,

    /// <summary>A Gloas sidecar whose slot is not its block's slot.</summary>
    SlotMismatch,

    /// <summary>A Gloas sidecar whose block this node does not hold as a Gloas block; a well-formed one is kept as a pending candidate.</summary>
    UnknownBlock,

    /// <summary>A slot at or below the finalized checkpoint's start slot.</summary>
    BeforeFinalized,

    /// <summary>A sidecar on a subnet this node has not subscribed.</summary>
    UnsubscribedSubnet,

    /// <summary>A Gloas sidecar whose stored block is not cached and not canonical at a recent slot, after this slot's store decodes are spent.</summary>
    StoreDecodeBudgetSpent,

    /// <summary>A Fulu sidecar whose slot is not above the slot of its held parent.</summary>
    NotAboveParentSlot,

    /// <summary>A Fulu sidecar whose header is an imported block's but whose signature is not the one it was imported with.</summary>
    HeaderSignatureMismatch,

    /// <summary>A Fulu sidecar whose block is not a descendant of the finalized checkpoint.</summary>
    NotFinalizedDescendant,

    /// <summary>A Fulu sidecar whose proposer index has no public key in this node's validator key cache.</summary>
    UnknownProposer,

    /// <summary>A Fulu sidecar whose header signature does not verify against its proposer's public key.</summary>
    InvalidHeaderSignature,

    /// <summary>A Fulu sidecar under another signed header for a (slot, proposer_index) that already signed <see cref="ColumnGossipRouter.SignedHeadersPerProposal"/>.</summary>
    ProposerHeaderLimit,

    /// <summary>A Fulu sidecar whose proposer index is not the one the published proposer lookahead names for its slot on its branch.</summary>
    UnexpectedProposer,

    /// <summary>A Fulu sidecar of a header this node has not imported whose branch or slot the published proposer lookahead does not cover.</summary>
    ProposerNotVerifiable,

    /// <summary>A Fulu sidecar for a (block root, index, delivering peer) that already ran <see cref="ColumnGossipRouter.KzgBatchesPerColumn"/> KZG batches.</summary>
    KzgBatchLimit,

    /// <summary>A Fulu sidecar whose block's parent, or a Gloas sidecar whose block, the importer refused for failing validation.</summary>
    FailedBlockValidation,

    /// <summary>A queued Fulu sidecar retried after <see cref="ColumnGossipRouter.ParkedRetriesPerSlot"/> KZG batches ran for queued sidecars in the slot; it stays queued.</summary>
    RetryBudgetSpent,
}

/// <summary>
/// Subscribes this node's custodied <c>data_column_sidecar_{subnet_id}</c> gossip topics and raises a
/// typed event for sidecars that pass the validation this router can do without beacon state.
/// </summary>
/// <remarks>
/// Implements the fulu/p2p-interface.md <c>data_column_sidecar_{subnet_id}</c> conditions in the spec's
/// order: decode, the structural part of <c>verify_data_column_sidecar</c>, subnet correctness, and the
/// future and finalized slots. A sidecar whose header is a block this node imported (read from
/// <paramref name="store"/>) has the signature and proposer that import verified, so it is checked against the
/// finalized checkpoint, its inclusion proof and its KZG proofs, and is <see cref="MessageValidity.Accepted"/> when
/// all pass. Any other header is checked against the expected proposer in <paramref name="proposerLookahead"/>, then
/// the parent checks fork choice can answer and its proposer signature against <paramref name="pubkeys"/>, all before
/// any KZG work; one whose branch or slot the lookahead does not cover is dropped as the spec's IGNORE without KZG
/// work and, when its signature verified, queued until the next snapshot or lookahead is published. A sidecar that passes every check
/// is <see cref="MessageValidity.Accepted"/>. A slot not above a held parent's is rejected first, from the store. KZG work per (block root, index, delivering peer)
/// stops after <see cref="KzgBatchesPerColumn"/> batches, since every column of a block carries the same header.
/// <para>
/// A Gloas sidecar (gloas/p2p-interface.md) needs no state: its block is read from <paramref name="store"/>, which holds only
/// blocks fork choice accepted, so a held block stands in for both "seen" and "passes validation". A sidecar that verifies
/// against the block's bid is stored in <paramref name="pool"/> and returned as <see cref="MessageValidity.Accepted"/>, because
/// the spec requires a valid sidecar to be re-broadcast. A sidecar for the current or next slot whose block is not held is
/// parked as a pending candidate.
/// </para>
/// </remarks>
/// <param name="store">Where a Gloas sidecar's block is read from; <c>null</c> holds no block, so every Gloas sidecar is parked.</param>
/// <param name="status">Where the finalized checkpoint is read from; <c>null</c> applies no finalized-slot rule.</param>
/// <param name="forkChoice">Where a Fulu sidecar's parent and finalized ancestry are read from; <c>null</c> applies neither rule.</param>
/// <param name="pubkeys">Where a Fulu header's proposer public key is read from; <c>null</c> applies no signature rule.</param>
/// <param name="proposerLookahead">
/// Where a Fulu header's expected proposer is read from; <c>null</c> applies no expected-proposer rule, so no sidecar of
/// a header this node has not imported is forwarded.
/// </param>
/// <param name="failedBlocks">Where the roots of blocks the importer refused are read from; <c>null</c> applies no failed-validation rule.</param>
public sealed class ColumnGossipRouter(
    BeaconChainSpec spec,
    SlotClock slotClock,
    ILogManager logManager,
    DataColumnSidecarPool? pool = null,
    BeaconChainStore? store = null,
    IBeaconChainStatusSource? status = null,
    ForkChoiceSnapshotHolder? forkChoice = null,
    PubkeyCache? pubkeys = null,
    ProposerLookaheadHolder? proposerLookahead = null,
    FailedBlockRoots? failedBlocks = null) : IAsyncDisposable
{
    private readonly ConditionalWeakTable<DataColumnSidecar, PeerId> _sources = [];

    private const int SeenCacheSize = 4096;
    internal const int GloasBlockCacheSize = 64;
    internal const int NonGloasBlockCacheSize = 4096;
    private const int ImportedHeaderCacheSize = 256;
    private const int VerifiedColumnCacheSize = 1 << 14;
    private const int HeaderSignatureCacheSize = 1024;

    private const int KzgBatchCacheSize = 1 << 14;

    // Two blocks' worth of every column, with bounded copies per delivering peer and per key.
    private const int ParkedColumnCacheSize = 2 * Eip7594DasConstants.NumberOfColumns;

    /// <summary>The most (block root, index) keys one proposer_index may hold in the queue, so a single key holder cannot evict every honest column.</summary>
    internal const int ParkedColumnsPerProposer = ParkedColumnCacheSize / 2;

    /// <summary>The most KZG batches run per slot for retried queued sidecars, which no penalty bounds; a retried copy that is queued again costs none.</summary>
    internal const int ParkedRetriesPerSlot = ParkedColumnCacheSize * KzgBatchesPerColumn;

    /// <summary>The most Gloas sidecars of one delivering peer whose pubsub verdict waits for their unseen block, across its subnets.</summary>
    internal const int PendingGloasVerdictsPerSource = 8;

    /// <summary>The most distinct signed headers a (slot, proposer_index) may run KZG work under.</summary>
    /// <remarks>
    /// An honest proposer signs one header; two prove equivocation. Additional signed headers
    /// only increase signer-controlled KZG work.
    /// </remarks>
    internal const int SignedHeadersPerProposal = 2;

    /// <summary>The most KZG batches run for one (block root, index, delivering peer); later copies are dropped without KZG work.</summary>
    /// <remarks>
    /// Shared headers and inclusion proofs let anyone submit altered-cell copies. REJECT penalizes only
    /// the delivering peer (<see cref="GossipScoring"/>), which a new peer id escapes. Other peers retain their own verification budget.
    /// </remarks>
    internal const int KzgBatchesPerColumn = 2;

    /// <summary>The most stored blocks decoded per slot for sidecars whose block is not cached, has no block summary and is not canonical at a recent slot.</summary>
    /// <remarks>
    /// New blocks index the slot and bid required by gloas/p2p-interface.md; only legacy records spend
    /// this budget. Peer-score REJECT penalties cannot bound decoding because new peer ids escape them.
    /// Canonical roots at their own current or previous slot bypass the budget and are cached after one
    /// decode. Missing records cost only a lookup and are parked. Other stored roots spend the budget;
    /// once exhausted, they are Ignored until the next slot after lookup and canonical-index reads only.
    /// </remarks>
    internal const int StoreDecodesPerSlot = 16;

    /// <summary>The most stored blocks decoded per slot to read the slot of a Fulu sidecar's held, uncached parent.</summary>
    internal const int ParentSlotReadsPerSlot = 16;

    private readonly ILogger _logger = logManager.GetClassLogger<ColumnGossipRouter>();
    private readonly LruKeyCache<(ulong Slot, ulong ProposerIndex, ulong Index)> _seenSidecars = new(SeenCacheSize, "beacon column gossip seen sidecars");
    private readonly LruKeyCache<(Hash256 BlockRoot, ulong Index)> _seenGloasSidecars = new(SeenCacheSize, "beacon column gossip seen gloas sidecars");
    private readonly Lock _pendingGloasLock = new();
    private readonly Dictionary<DataColumnSidecarGloas, PendingGloasVerdict> _pendingGloasVerdicts = [with(ReferenceEqualityComparer.Instance)];
    private readonly Dictionary<(Hash256 Root, ulong Column), int> _pendingGloasCounts = [];
    private readonly Dictionary<PeerId, HashSet<ulong>> _pendingGloasSubnets = [];
    private sealed record PendingGloasVerdict((Hash256 Root, ulong Column) Key, ulong Subnet, PeerId Source, GossipVerdict Verdict)
    {
        public int Validating;
    }

    // The signature each stored block was imported with, or null for a stored root that is not a readable Fulu block.
    private readonly LruCache<Hash256, BlsSignature?> _importedHeaderSignatures = new(ImportedHeaderCacheSize, "beacon column gossip imported headers");
    private volatile SnapshotIndex? _snapshotIndex;
    private long _kzgBatches;
    private long _headerSignatureVerifications;

    // Keyed by header root, not by the header's (slot, proposer_index), so a forged header never marks an honest sidecar seen.
    private readonly LruKeyCache<(Hash256 BlockRoot, ulong Index)> _verifiedColumns = new(VerifiedColumnCacheSize, "beacon column gossip verified columns");

    // Every column of a block carries the same header, so its signature is verified once, not once per column.
    private readonly LruCache<Hash256, HeaderSignatureCheck> _headerSignatures = new(HeaderSignatureCacheSize, "beacon column gossip header signatures");
    private readonly LruCache<(ulong Slot, ulong ProposerIndex), Hash256[]> _signedHeaderRoots = new(SeenCacheSize, "beacon column gossip signed headers");
    private readonly Lock _signedHeaderRootsLock = new();
    private readonly LruCache<(Hash256 BlockRoot, ulong Index, PeerId? Source), int> _kzgBatchesByColumn = new(KzgBatchCacheSize, "beacon column gossip kzg batches");
    private readonly Lock _kzgBatchesLock = new();

    // Signed sidecars whose expected proposer the published snapshot and lookahead cannot verify yet.
    private readonly ParkedColumnCache _parkedColumns = new();
    private readonly Lock _parkedLock = new();
    private ForkChoiceSnapshot? _retriedSnapshot;
    private ProposerLookaheadSnapshot? _retriedLookahead;

    // Every column of a block reads the same bid, so a block is decoded from the store once, not once per column.
    private readonly LruCache<Hash256, GloasBlockColumns> _gloasBlocks = new(GloasBlockCacheSize, "beacon column gossip gloas blocks");

    // A root whose stored block is not a readable Gloas block never becomes one, so it is decoded once, not once per message.
    private readonly LruCache<Hash256, GloasBlockLookup> _nonGloasBlocks = new(NonGloasBlockCacheSize, "beacon column gossip non-gloas blocks");

    private readonly PerSlotBudget _storeDecodes = new(StoreDecodesPerSlot);
    private readonly PerSlotBudget _parentSlotReads = new(ParentSlotReadsPerSlot);
    private readonly PerSlotBudget _parkedRetries = new(ParkedRetriesPerSlot);
    private int _parkedRetryStart;
    private readonly StoredBlockSlots? _storedBlockSlots = store is null ? null : new(store, slotClock, logManager.GetClassLogger<ColumnGossipRouter>(), "beacon column gossip parent slots");

    // gloas/p2p-interface.md compute_max_data_column_sidecar_size: the progressive lists carry no SSZ bound of their own.
    private readonly int _maxGloasSidecarSize = (int)Math.Min(DataColumnSidecarGloasSize.ComputeMax(spec), (ulong)Eth2MessageId.MaxGossipSize);
    private readonly long[] _dropCounts = new long[Enum.GetValues<ColumnGossipDropReason>().Length];
    private readonly Lock _subscriptionLock = new();
    private readonly Dictionary<uint, List<(ulong Subnet, ITopic Topic)>> _subscriptions = [];

    // A copy of _subscriptions read without _subscriptionLock: publishing may run under the pubsub router's monitor, which subscribing takes under that lock.
    private volatile Dictionary<uint, List<(ulong Subnet, ITopic Topic)>> _publishTopics = [];
    private volatile CachedPublishDigest? _cachedPublishDigest;

    private readonly LruKeyCache<Hash256> _reconstructedBlockRoots = new(SeenCacheSize, "beacon column reconstruction completed blocks");

    // The header signature of each root with a sidecar that passed every check, so columns reconstructed under that signed header may be published.
    private readonly LruCache<Hash256, BlsSignature> _acceptedHeaders = new(SeenCacheSize, "beacon column gossip accepted headers");
    private readonly HashSet<Hash256> _reconstructionsInFlight = [];
    private readonly Lock _reconstructionLock = new();
    internal const int MaxPendingReconstructions = 16;
    private readonly Queue<(Hash256 Root, ulong Slot)> _pendingReconstructions = new();
    private Task _reconstructionWorker = Task.CompletedTask;
    private volatile bool _reconstructionStopped;

    internal Task WhenReconstructed()
    {
        lock (_reconstructionLock) return _reconstructionWorker;
    }

    /// <summary>Cancels queued reconstruction and waits for active recovery to finish.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_reconstructionLock)
        {
            _reconstructionStopped = true;
            while (_pendingReconstructions.TryDequeue(out (Hash256 Root, ulong Slot) entry))
                _reconstructionsInFlight.Remove(entry.Root);
            return new ValueTask(_reconstructionWorker);
        }
    }

    internal DataColumnReconstructor Reconstruct { private get; init; } = DataColumnReconstruction.TryReconstruct;

    internal delegate bool DataColumnReconstructor(IReadOnlyList<DataColumnSidecar> heldColumns, out DataColumnSidecar[] fullMatrix);

    private Func<string, ITopic>? _getTopic;
    private Action<string, byte[]>? _publishUnsubscribed;
    private IReadOnlyList<ulong> _subnets = [];

    /// <summary>
    /// Raised for a sidecar that passed every check this router can do without beacon state (see
    /// remarks) - not full spec acceptance.
    /// </summary>
    public event Action<DataColumnSidecar>? DataColumnSidecarReceived;

    public long GetDropCount(ColumnGossipDropReason reason) => Interlocked.Read(ref _dropCounts[(int)reason]);
    /// <summary>The Fulu KZG cell-proof batches this router has run.</summary>
    internal long KzgBatchCount => Interlocked.Read(ref _kzgBatches);
    /// <summary>The header signature pairings this router has run.</summary>
    internal long HeaderSignatureVerificationCount => Interlocked.Read(ref _headerSignatureVerifications);

    /// <summary>Subscribes <paramref name="subnets"/> for <paramref name="forkDigest"/>; every later digest subscribes the same subnets.</summary>
    public void Start(Func<string, ITopic> getTopic, byte[] forkDigest, IReadOnlyList<ulong> subnets, Action<string, byte[]>? publishUnsubscribed = null)
    {
        lock (_subscriptionLock)
        {
            _getTopic = getTopic;
            _publishUnsubscribed = publishUnsubscribed;
            _subnets = subnets;
            SubscribeDigest(forkDigest);
        }
    }

    /// <summary>Subscribes the subnets passed to <see cref="Start"/> for <paramref name="forkDigest"/>; does nothing when they are already subscribed.</summary>
    /// <remarks>Several digests are subscribed at once around a fork digest change (see <see cref="GossipTopics.DigestsAround"/>).</remarks>
    /// <exception cref="InvalidOperationException"><see cref="Start"/> has not run.</exception>
    public void SubscribeDigest(byte[] forkDigest)
    {
        lock (_subscriptionLock)
        {
            if (_getTopic is null)
            {
                throw new InvalidOperationException($"{nameof(ColumnGossipRouter)} is not started");
            }

            uint key = ForkDigest.ToKey(forkDigest);
            if (_subscriptions.ContainsKey(key))
            {
                return;
            }

            // The pubsub validator consumes every message (GossipMessageValidator); a topic handler would process an Accepted one twice.
            List<(ulong Subnet, ITopic Topic)> subscriptions = [];
            foreach (ulong subnetId in _subnets)
            {
                ITopic topic = _getTopic(GossipTopics.Topic(forkDigest, GossipTopics.DataColumnSidecarTopicName(subnetId)));
                topic.Subscribe();
                subscriptions.Add((subnetId, topic));
            }

            _subscriptions[key] = subscriptions;
            _publishTopics = [with(_subscriptions)];
            if (_logger.IsInfo) _logger.Info($"Subscribed {_subnets.Count} data column sidecar subnets for fork digest 0x{Convert.ToHexStringLower(forkDigest)}");
        }
    }

    /// <summary>Unsubscribes the subnets of <paramref name="forkDigest"/>; does nothing when none are subscribed.</summary>
    public void UnsubscribeDigest(byte[] forkDigest)
    {
        lock (_subscriptionLock)
        {
            uint key = ForkDigest.ToKey(forkDigest);
            if (!_subscriptions.Remove(key, out List<(ulong Subnet, ITopic Topic)>? subscriptions))
            {
                return;
            }

            _publishTopics = [with(_subscriptions)];

            foreach ((ulong _, ITopic topic) in subscriptions)
            {
                topic.Unsubscribe();
            }

            if (_logger.IsInfo) _logger.Info($"Unsubscribed data column sidecar subnets for fork digest 0x{Convert.ToHexStringLower(forkDigest)}");
        }
    }

    /// <summary>Validates a raw message from the <c>data_column_sidecar_{subnet_id}</c> topic of a Fulu or Gloas digest and consumes it when it passes.</summary>
    /// <returns>
    /// <see cref="MessageValidity.Accepted"/> for a Gloas sidecar that verified against its block's bid, or a Fulu sidecar that
    /// passed every check under an imported block's header or the expected proposer's; otherwise <see cref="MessageValidity.Rejected"/> or <see cref="MessageValidity.Ignored"/>,
    /// including for a consumed Fulu sidecar whose header this node cannot verify.
    /// </returns>
    internal MessageValidity Handle(ulong subnetId, bool gloasTopic, ReadOnlySpan<byte> message, GossipVerdict? verdict = null, PeerId? source = null)
    {
        bool retrying = _retrying;
        _retrying = false;
        try
        {
            return HandleReceived(subnetId, gloasTopic, message, verdict, source);
        }
        finally
        {
            _retrying = retrying;
        }
    }

    private MessageValidity HandleReceived(ulong subnetId, bool gloasTopic, ReadOnlySpan<byte> message, GossipVerdict? verdict, PeerId? source)
    {
        if (!IsSubscribed(subnetId))
        {
            return Drop(ColumnGossipDropReason.UnsubscribedSubnet, MessageValidity.Ignored);
        }

        // The type bound caps only the uncompressed size; the compressed one is bounded by MAX_PAYLOAD_SIZE on every topic.
        if (message.Length > Eth2MessageId.MaxCompressedGossipSize)
        {
            return Drop(ColumnGossipDropReason.Oversized, MessageValidity.Rejected);
        }

        SnappyDecodeResult snappy = Eth2MessageId.TryDecompress(message, gloasTopic ? _maxGloasSidecarSize : Eth2MessageId.MaxGossipSize, out byte[]? payload);
        if (snappy != SnappyDecodeResult.Decoded)
        {
            return Drop(snappy == SnappyDecodeResult.Oversized ? ColumnGossipDropReason.Oversized : ColumnGossipDropReason.InvalidSnappy, MessageValidity.Rejected);
        }

        return gloasTopic ? HandleGloas(subnetId, payload!, verdict, source) : HandleFulu(subnetId, payload!, source);
    }

    private MessageValidity HandleFulu(ulong subnetId, byte[] payload, PeerId? source)
    {
        RetryParked();

        DataColumnSidecar sidecar;
        try
        {
            DataColumnSidecar.Decode(payload!, out sidecar);
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Malformed data column sidecar gossip message: {e.Message}");
            return Drop(ColumnGossipDropReason.InvalidSsz, MessageValidity.Rejected);
        }

        if (source is not null) _sources.Add(sidecar, source);
        return ValidateFulu(subnetId, sidecar);
    }

    private MessageValidity ValidateFulu(ulong subnetId, DataColumnSidecar sidecar)
    {
        // SSZ containers populate every field on decode, so a wire-decoded sidecar's header is never
        // null; this only guards a sidecar reaching this path some other way (e.g. constructed
        // in-process) from null-referencing every check below that reads it.
        if (sidecar.SignedBlockHeader?.Message is not { } header)
        {
            return Drop(ColumnGossipDropReason.FailedStructure, MessageValidity.Rejected);
        }

        (ulong slot, ulong proposerIndex) = (header.Slot, header.ProposerIndex);

        // [IGNORE] first sidecar for the tuple (slot, proposer_index, index).
        if (_seenSidecars.Get((slot, proposerIndex, sidecar.Index)))
        {
            return Drop(ColumnGossipDropReason.Duplicate, MessageValidity.Ignored);
        }

        // [REJECT] structural part of verify_data_column_sidecar: index range, non-empty, matching lengths.
        if (!DataColumnSidecarVerifier.VerifyStructure(sidecar))
        {
            return Drop(ColumnGossipDropReason.FailedStructure, MessageValidity.Rejected);
        }

        // [REJECT] the commitment count is within the max_blobs_per_block scheduled for this
        // sidecar's own epoch, which a blob-parameter-only fork raises without a version bump.
        if (!DataColumnSidecarVerifier.VerifyBlobCount(sidecar, spec))
        {
            return Drop(ColumnGossipDropReason.FailedBlobCount, MessageValidity.Rejected);
        }

        // [REJECT] the sidecar is for the correct subnet.
        if (CustodyGroups.ComputeSubnetForDataColumnSidecar(sidecar.Index) != subnetId)
        {
            return Drop(ColumnGossipDropReason.WrongSubnet, MessageValidity.Rejected);
        }

        // [IGNORE] not from a future slot, and from a slot greater than the latest finalized slot. Like
        // GossipRouter.ValidateBlockSlot does for blocks, anything more than one epoch stale by the
        // wall clock is also dropped.
        ColumnGossipDropReason? future = ValidateNotFromFuture(slot);
        if (future is { } futureReason)
        {
            return Drop(futureReason, MessageValidity.Ignored);
        }

        if (status is not null && slot <= BeaconStateAccessors.ComputeStartSlotAtEpoch(status.CurrentStatus.FinalizedEpoch))
        {
            return Drop(ColumnGossipDropReason.BeforeFinalized, MessageValidity.Ignored);
        }

        ulong currentSlot = slotClock.CurrentSlot;
        if (currentSlot > spec.SlotsPerEpoch && slot < currentSlot - spec.SlotsPerEpoch)
        {
            return Drop(ColumnGossipDropReason.StaleSlot, MessageValidity.Ignored);
        }

        // [REJECT] the sidecar is from a higher slot than its parent: the store holds only accepted blocks, so a held parent was seen and passed validation.
        if (_storedBlockSlots?.TryRead(header.ParentRoot!, _parentSlotReads, out ulong parentSlot) == true && slot <= parentSlot)
        {
            return Drop(ColumnGossipDropReason.NotAboveParentSlot, MessageValidity.Rejected);
        }

        // [REJECT] the block's parent passes validation: a failed parent is never imported, so this runs before any signature or KZG work.
        if (failedBlocks?.Contains(header.ParentRoot!) == true)
        {
            return Drop(ColumnGossipDropReason.FailedBlockValidation, MessageValidity.Rejected);
        }

        // [REJECT] the proposer signature is valid: an imported block's signature was verified at import.
        Hash256 blockRoot = SszRoots.HashTreeRoot(header);
        return ReadImportedHeader(blockRoot, sidecar.SignedBlockHeader.Signature) switch
        {
            ImportedHeader.Found => HandleImportedFulu(sidecar, blockRoot, slot, proposerIndex),
            // ethereum/consensus-specs fulu/p2p-interface.md: "[REJECT] The proposer signature of sidecar.signed_block_header is valid".
            ImportedHeader.SignatureMismatch => Drop(ColumnGossipDropReason.HeaderSignatureMismatch,
                CheckHeaderSignature(header, blockRoot, sidecar.SignedBlockHeader.Signature) == HeaderSignature.Invalid ? MessageValidity.Rejected : MessageValidity.Ignored),
            _ => HandleUnimportedFulu(sidecar, header, blockRoot, slot, signatureVerifiedAtImport: false),
        };
    }

    /// <summary>The spec checks after the proposer signature, for a sidecar whose header is an imported block's.</summary>
    /// <remarks>
    /// Import already required the parent to be seen and valid and the slot to be above the parent's, so every check
    /// before the finalized-ancestor one has passed and a failure from it on is a REJECT. A sidecar that passes is
    /// <see cref="MessageValidity.Accepted"/>, so the pubsub library forwards it.
    /// </remarks>
    private MessageValidity HandleImportedFulu(DataColumnSidecar sidecar, Hash256 blockRoot, ulong slot, ulong proposerIndex)
    {
        // [REJECT] the current finalized checkpoint is an ancestor of the block.
        switch (DescendsFromFinalized(CurrentSnapshot(), blockRoot))
        {
            case false:
                return Drop(ColumnGossipDropReason.NotFinalizedDescendant, MessageValidity.Rejected);
            case null:
                return HandleUnimportedFulu(sidecar, sidecar.SignedBlockHeader!.Message!, blockRoot, slot, signatureVerifiedAtImport: true);
        }

        // [REJECT] verify_data_column_sidecar_inclusion_proof.
        if (!DataColumnSidecarVerifier.VerifyInclusionProof(sidecar))
        {
            return Drop(ColumnGossipDropReason.FailedInclusionProof, MessageValidity.Rejected);
        }

        // A copy that verified before import leaves the tuple below unmarked, so without this every later copy costs a KZG batch.
        if (IsColumnVerified(blockRoot, sidecar.Index))
        {
            return ForwardIfHeld(sidecar, blockRoot, slot, proposerIndex);
        }

        if (IsRetryBudgetSpent(sidecar, blockRoot))
        {
            return Drop(ColumnGossipDropReason.RetryBudgetSpent, MessageValidity.Ignored);
        }

        // [REJECT] verify_data_column_sidecar_kzg_proofs: a native KZG cell-proof batch, run inline on the pubsub read loop.
        if (VerifyKzgProofs(sidecar, blockRoot) is { } kzgFailure)
        {
            return Drop(kzgFailure, kzgFailure == ColumnGossipDropReason.FailedKzgProofs ? MessageValidity.Rejected : MessageValidity.Ignored);
        }

        return ConsumeVerified(sidecar, blockRoot, slot, proposerIndex);
    }

    /// <summary>Consumes a sidecar that passed every check and returns <see cref="MessageValidity.Accepted"/>, so the pubsub library forwards it.</summary>
    private MessageValidity ConsumeVerified(DataColumnSidecar sidecar, Hash256 blockRoot, ulong slot, ulong proposerIndex)
    {
        // [IGNORE] the first sidecar for (slot, proposer_index, index) with a valid header signature, inclusion proof and KZG proofs.
        if (!_seenSidecars.Set((slot, proposerIndex, sidecar.Index)))
        {
            return Drop(ColumnGossipDropReason.Duplicate, MessageValidity.Ignored);
        }

        // Before the consume, which may reconstruct the block's other columns and publish them under this header.
        _acceptedHeaders.Set(blockRoot, sidecar.SignedBlockHeader!.Signature);
        return TryConsume(sidecar, blockRoot, slot) ? Accept(MessageValidity.Accepted) : Drop(ColumnGossipDropReason.Duplicate, MessageValidity.Ignored);
    }

    /// <summary>
    /// Returns <see cref="MessageValidity.Accepted"/> for the first copy of a (slot, proposer_index, index) whose cells and
    /// proofs equal the pooled copy of its column, which verified under the same header; any other copy is a duplicate.
    /// </summary>
    /// <remarks>
    /// A column consumed without being forwarded, such as one pooled by sync or one whose checks could not all run yet,
    /// leaves its tuple unmarked. The inclusion proof binds the commitments to the header, so an equal copy needs no KZG batch.
    /// </remarks>
    private MessageValidity ForwardIfHeld(DataColumnSidecar sidecar, Hash256 blockRoot, ulong slot, ulong proposerIndex) =>
        pool is not null && pool.TryGet(blockRoot, sidecar.Index, out DataColumnSidecar? held) && held is not null
            && MemoryMarshal.AsBytes<SszBlobCell>(held.Column).SequenceEqual(MemoryMarshal.AsBytes<SszBlobCell>(sidecar.Column))
            && MemoryMarshal.AsBytes<SszKzgCommitment>(held.KzgProofs).SequenceEqual(MemoryMarshal.AsBytes<SszKzgCommitment>(sidecar.KzgProofs))
            && _seenSidecars.Set((slot, proposerIndex, sidecar.Index))
            ? Accept(MessageValidity.Accepted)
            : Drop(ColumnGossipDropReason.Duplicate, MessageValidity.Ignored);

    /// <summary>The spec checks for a sidecar whose header is not a block fork choice holds with known finalized ancestry.</summary>
    /// <remarks>
    /// A failure is <see cref="MessageValidity.Rejected"/> only when every check ordered before it ran and passed: the parent
    /// is in fork choice, its finalized ancestry is known, and the signature was checked; a source this router has none of, such as
    /// fork choice or the key cache, applies no rule. A sidecar that passes every check
    /// under a header whose proposer is verified is <see cref="MessageValidity.Accepted"/>; one that passes only the checks
    /// that could run is <see cref="MessageValidity.Ignored"/> and is marked seen only by header root, never by the
    /// (slot, proposer_index, index) it claims.
    /// </remarks>
    /// <param name="signatureVerifiedAtImport">Whether the header is a stored block's with the signature and proposer import verified.</param>
    private MessageValidity HandleUnimportedFulu(DataColumnSidecar sidecar, BeaconBlockHeader header, Hash256 blockRoot, ulong slot, bool signatureVerifiedAtImport)
    {
        // [IGNORE] the parent has been seen, and [REJECT] it passes validation: fork choice holds only valid blocks.
        SnapshotIndex? snapshot = CurrentSnapshot();
        ForkChoiceSnapshotNode? parent = null;
        if (snapshot is not null && header.ParentRoot is { } parentRoot)
        {
            snapshot.Nodes.TryGetValue(parentRoot, out parent);
        }

        if (!signatureVerifiedAtImport && forkChoice is not null && parent is null)
        {
            return Drop(ColumnGossipDropReason.UnknownBlock, MessageValidity.Ignored);
        }

        bool rejectable = parent is not null || forkChoice is null;

        // [REJECT] the expected proposer: checked first as it needs no BLS work; import verified an imported block's.
        ExpectedProposer? proposer = signatureVerifiedAtImport ? ExpectedProposer.Expected
            : proposerLookahead is null ? null
            : CheckExpectedProposer(snapshot, parent, header);
        if (proposer == ExpectedProposer.Unexpected)
        {
            return Drop(ColumnGossipDropReason.UnexpectedProposer, MessageValidity.Rejected);
        }

        // [REJECT] the proposer index is a valid validator index and the proposer signature is valid.
        bool signatureValid = signatureVerifiedAtImport;
        if (!signatureVerifiedAtImport)
        {
            switch (CheckHeaderSignature(header, blockRoot, sidecar.SignedBlockHeader!.Signature))
            {
                case HeaderSignature.Valid:
                    signatureValid = true;
                    break;
                case HeaderSignature.UnknownProposer:
                    return Drop(ColumnGossipDropReason.UnknownProposer, MessageValidity.Ignored);
                case HeaderSignature.Invalid:
                    return Drop(ColumnGossipDropReason.InvalidHeaderSignature, rejectable ? MessageValidity.Rejected : MessageValidity.Ignored);
            }
        }

        if (parent is not null)
        {
            // [REJECT] the sidecar is from a higher slot than its parent.
            if (header.Slot <= parent.Slot)
            {
                return Drop(ColumnGossipDropReason.NotAboveParentSlot, rejectable ? MessageValidity.Rejected : MessageValidity.Ignored);
            }

            // [REJECT] the current finalized checkpoint is an ancestor of the sidecar's block.
            switch (DescendsFromFinalized(snapshot, parent.Root))
            {
                case false:
                    return Drop(ColumnGossipDropReason.NotFinalizedDescendant, rejectable ? MessageValidity.Rejected : MessageValidity.Ignored);
                case null:
                    rejectable = false;
                    break;
            }
        }

        // [REJECT] verify_data_column_sidecar_inclusion_proof: a few SHA256 hashes, run before any KZG work.
        if (!DataColumnSidecarVerifier.VerifyInclusionProof(sidecar))
        {
            return Drop(ColumnGossipDropReason.FailedInclusionProof, rejectable ? MessageValidity.Rejected : MessageValidity.Ignored);
        }

        if (IsColumnVerified(blockRoot, sidecar.Index))
        {
            return proposer == ExpectedProposer.Expected && rejectable
                ? ForwardIfHeld(sidecar, blockRoot, slot, header.ProposerIndex)
                : Drop(ColumnGossipDropReason.Duplicate, MessageValidity.Ignored);
        }

        if (!TryAdmitSignedHeader(header.Slot, header.ProposerIndex, blockRoot))
        {
            return Drop(ColumnGossipDropReason.ProposerHeaderLimit, MessageValidity.Ignored);
        }

        // An expected proposer that cannot be verified yet is the spec's IGNORE, "MAY be queued": it runs no KZG work, the only expensive check.
        if (proposer == ExpectedProposer.Unverifiable)
        {
            if (signatureValid)
            {
                ParkUnverifiable(sidecar, blockRoot);
            }

            return Drop(ColumnGossipDropReason.ProposerNotVerifiable, MessageValidity.Ignored);
        }

        if (IsRetryBudgetSpent(sidecar, blockRoot))
        {
            return Drop(ColumnGossipDropReason.RetryBudgetSpent, MessageValidity.Ignored);
        }

        // [REJECT] verify_data_column_sidecar_kzg_proofs: a sidecar reaches the pool only after it passes, so a forgery never displaces the honest copy.
        if (VerifyKzgProofs(sidecar, blockRoot) is { } kzgFailure)
        {
            return Drop(kzgFailure, rejectable && kzgFailure == ColumnGossipDropReason.FailedKzgProofs ? MessageValidity.Rejected : MessageValidity.Ignored);
        }

        if (proposer == ExpectedProposer.Expected && rejectable)
        {
            return ConsumeVerified(sidecar, blockRoot, slot, header.ProposerIndex);
        }

        return TryConsume(sidecar, blockRoot, slot)
            ? Accept(MessageValidity.Ignored)
            : Drop(ColumnGossipDropReason.Duplicate, MessageValidity.Ignored);
    }

    // ethereum/consensus-specs fulu and gloas/p2p-interface.md: later block REJECTs require a validated parent and available payload.
    internal bool CanRejectBlockFields(ForkedSignedBeaconBlock block)
    {
        if (CurrentSnapshot() is not { } snapshot || !snapshot.Nodes.TryGetValue(block.ParentRoot, out ForkChoiceSnapshotNode? parent)
            || parent.ExecutionStatus == ExecutionStatus.Invalid)
            return false;

        return block is not ForkedSignedBeaconBlock.OfGloas { Block.Message.Body.SignedExecutionPayloadBid.Message: { } bid }
            || parent.PayloadValid || SignedBeaconBlockCodec.IsGloasSlot(parent.Slot, spec)
                && parent.ExecutionBlockHash is { } hash && bid.ParentBlockHash != hash;
    }

    // ethereum/consensus-specs gloas/p2p-interface.md: finalized ancestry precedes the same-slot payload REJECT.
    internal bool HasFinalizedAncestor(Hash256 blockRoot) =>
        CurrentSnapshot() is { } snapshot && snapshot.DescendsFromFinalized.GetValueOrDefault(blockRoot);

    /// <summary>
    /// The phase0 p2p-interface.md <c>beacon_block</c> rules that need beacon state, run for a Fulu block's header against the published
    /// fork-choice snapshot, proposer lookahead and key cache, as for a sidecar's header.
    /// </summary>
    /// <returns>
    /// <see cref="BlockHeaderCheck.Verified"/> when the parent is held and valid, the slot is above it, the finalized checkpoint is an ancestor,
    /// the proposer is the expected one and its signature verifies; a failing REJECT rule; or <see cref="BlockHeaderCheck.Unverifiable"/>
    /// when a source cannot answer yet, which the spec turns into an IGNORE.
    /// </returns>
    internal BlockHeaderCheck CheckBlockHeader(BeaconBlockHeader header, Hash256 blockRoot, BlsSignature signature, BeaconBlockBody body)
    {
        // [IGNORE] the parent has been seen, and [REJECT] it passes validation: fork choice holds only valid blocks.
        SnapshotIndex? snapshot = CurrentSnapshot();
        if (snapshot is null || header.ParentRoot is null || !snapshot.Nodes.TryGetValue(header.ParentRoot, out ForkChoiceSnapshotNode? parent))
        {
            return BlockHeaderCheck.Unverifiable;
        }

        // bellatrix p2p-interface.md beacon_block: a parent whose execution payload is invalidated does not pass validation; ignored, as fork choice keeps the node.
        if (parent.ExecutionStatus == ExecutionStatus.Invalid)
        {
            return BlockHeaderCheck.Unverifiable;
        }

        switch (CheckHeaderSignature(header, blockRoot, signature))
        {
            case HeaderSignature.Invalid:
                return BlockHeaderCheck.InvalidSignature;
            case HeaderSignature.Valid:
                break;
            default:
                return BlockHeaderCheck.Unverifiable;
        }

        // ethereum/consensus-specs fulu/p2p-interface.md: "[REJECT] The block's execution payload timestamp is correct with respect to the slot".
        if (body.ExecutionPayload!.Timestamp != (UInt128)spec.GenesisTime + (UInt128)header.Slot * spec.SecondsPerSlot)
            return BlockHeaderCheck.InvalidTimestamp;

        // [REJECT] the block is from a higher slot than its parent.
        if (header.Slot <= parent.Slot)
        {
            return BlockHeaderCheck.NotAboveParentSlot;
        }

        // [REJECT] the current finalized checkpoint is an ancestor of the block.
        switch (DescendsFromFinalized(snapshot, parent.Root))
        {
            case false:
                return BlockHeaderCheck.NotFinalizedDescendant;
            case null:
                return BlockHeaderCheck.Unverifiable;
        }

        // ethereum/consensus-specs fulu/p2p-interface.md: "[REJECT] The length of KZG commitments is less than or equal to the limit".
        if ((ulong)(body.BlobKzgCommitments?.Length ?? 0) > (spec.GetBlobParameters(spec.GetEpoch(header.Slot))?.MaxBlobsPerBlock ?? spec.MaxBlobsPerBlockElectra))
            return BlockHeaderCheck.ExcessiveCommitments;

        // [REJECT] the block is proposed by the expected proposer_index for its slot on its branch.
        switch (proposerLookahead is null ? ExpectedProposer.Unverifiable : CheckExpectedProposer(snapshot, parent, header))
        {
            case ExpectedProposer.Unexpected:
                return BlockHeaderCheck.UnexpectedProposer;
            case ExpectedProposer.Unverifiable:
                return BlockHeaderCheck.Unverifiable;
        }

        return BlockHeaderCheck.Verified;
    }

    /// <summary>fulu/p2p-interface.md: the header's proposer is the expected one for its slot in the shuffling of its branch.</summary>
    /// <remarks>
    /// The published lookahead answers only for a branch whose latest block before the lookahead's first slot is its
    /// dependent root. Any other branch, or a slot outside the lookahead, cannot be verified immediately, which the spec
    /// turns into an IGNORE.
    /// </remarks>
    private ExpectedProposer CheckExpectedProposer(SnapshotIndex? snapshot, ForkChoiceSnapshotNode? parent, BeaconBlockHeader header)
    {
        if (snapshot is null || parent is null || proposerLookahead!.Current is not { } lookahead || !lookahead.TryGetProposer(header.Slot, out ulong expected))
        {
            return ExpectedProposer.Unverifiable;
        }

        Hash256 dependentRoot = parent.Root;
        while (parent.Slot >= lookahead.StartSlot && parent.ParentRoot is { } parentRoot
            && snapshot.Nodes.TryGetValue(parentRoot, out parent))
        {
            dependentRoot = parent.Root;
        }

        if (dependentRoot != lookahead.DependentRoot)
        {
            return ExpectedProposer.Unverifiable;
        }

        return expected == header.ProposerIndex ? ExpectedProposer.Expected : ExpectedProposer.Unexpected;
    }

    /// <summary>fulu/p2p-interface.md: the header's proposer index is in the validator key cache and its signature verifies under <c>DOMAIN_BEACON_PROPOSER</c>.</summary>
    /// <remarks>
    /// Only the finalized registry prefix identifies the same proposer on every branch. The domain
    /// is the fork version scheduled for the header's epoch, which is what <c>get_domain</c> on the head state returns for it.
    /// </remarks>
    private HeaderSignature CheckHeaderSignature(BeaconBlockHeader header, Hash256 blockRoot, BlsSignature signature)
    {
        if (pubkeys is null)
        {
            return HeaderSignature.Unchecked;
        }

        if (_headerSignatures.TryGet(blockRoot, out HeaderSignatureCheck cached) && cached.Signature == signature)
        {
            return cached.Valid ? HeaderSignature.Valid : HeaderSignature.Invalid;
        }

        bool valid;
        try
        {
            if (header.ProposerIndex >= (ulong)pubkeys.FinalizedCount)
            {
                return HeaderSignature.UnknownProposer;
            }

            Hash256 domain = Domains.ComputeDomain(DomainType.BeaconProposer, spec.VersionForEpoch(spec.GetEpoch(header.Slot)), spec.GenesisValidatorsRoot);
            Interlocked.Increment(ref _headerSignatureVerifications);
            valid = pubkeys.TryGetValidPublicKey((int)header.ProposerIndex, out G1Affine key)
                && pubkeys.SignatureVerifier.Verify(key, signature.Bytes, Domains.ComputeSigningRoot(blockRoot, domain).Bytes);
        }
        catch (ArgumentOutOfRangeException)
        {
            // The import worker replaced the key buffer between the count read and the key read.
            return HeaderSignature.UnknownProposer;
        }

        // A header has one valid signature, so a verified one is never displaced by a failed one.
        if (valid || !cached.Valid)
        {
            _headerSignatures.Set(blockRoot, new HeaderSignatureCheck(signature, valid));
        }

        return valid ? HeaderSignature.Valid : HeaderSignature.Invalid;
    }

    /// <summary>Admits <paramref name="blockRoot"/> for KZG work unless (<paramref name="slot"/>, <paramref name="proposerIndex"/>) already has <see cref="SignedHeadersPerProposal"/> other roots.</summary>
    private bool TryAdmitSignedHeader(ulong slot, ulong proposerIndex, Hash256 blockRoot)
    {
        lock (_signedHeaderRootsLock)
        {
            Hash256[] roots = _signedHeaderRoots.Get((slot, proposerIndex)) ?? [];
            if (Array.IndexOf(roots, blockRoot) >= 0)
            {
                return true;
            }

            if (roots.Length >= SignedHeadersPerProposal)
            {
                return false;
            }

            _signedHeaderRoots.Set((slot, proposerIndex), [.. roots, blockRoot]);
            return true;
        }
    }

    /// <summary>Queues a signed sidecar whose expected proposer cannot be verified yet, keeping at most <see cref="KzgBatchesPerColumn"/> copies per (block root, index, delivering peer).</summary>
    /// <remarks>Copies from many peers may share a key, so the KZG batches their retries run are charged to <see cref="ParkedRetriesPerSlot"/>.</remarks>
    private void ParkUnverifiable(DataColumnSidecar sidecar, Hash256 blockRoot)
    {
        (Hash256, ulong) key = (blockRoot, sidecar.Index);
        lock (_parkedLock)
        {
            DataColumnSidecar[] copies = _parkedColumns.Get(key) ?? [];
            if (copies.Length == 0 && _parkedColumns.KeysOf(sidecar.SignedBlockHeader!.Message!.ProposerIndex) >= ParkedColumnsPerProposer)
            {
                return;
            }

            _sources.TryGetValue(sidecar, out PeerId? source);
            int fromSource = 0;
            foreach (DataColumnSidecar copy in copies)
            {
                _sources.TryGetValue(copy, out PeerId? copySource);
                if (Equals(source, copySource)) fromSource++;
            }

            if (fromSource < KzgBatchesPerColumn && copies.Length < 16)
            {
                _parkedColumns.Store(key, [.. copies, sidecar]);
            }
        }
    }

    internal sealed class ParkedColumnCache(int capacity = ParkedColumnCacheSize) : LruCache<(Hash256 BlockRoot, ulong Index), DataColumnSidecar[]>(capacity, "beacon column gossip parked columns")
    {
        private readonly Dictionary<ulong, int> _keysPerProposer = [];

        public int KeysOf(ulong proposer) => _keysPerProposer.GetValueOrDefault(proposer);

        public void Store((Hash256, ulong) key, DataColumnSidecar[] copies)
        {
            // Set evicts the old value on replacement as well as at capacity.
            Set(key, copies);
            ulong proposer = copies[0].SignedBlockHeader!.Message!.ProposerIndex;
            _keysPerProposer[proposer] = KeysOf(proposer) + 1;
        }

        protected override void Evict(DataColumnSidecar[] copies)
        {
            ulong proposer = copies[0].SignedBlockHeader!.Message!.ProposerIndex;
            if (--_keysPerProposer[proposer] == 0) _keysPerProposer.Remove(proposer);
        }
    }

    /// <summary>Runs every queued sidecar through the checks again once a new fork-choice snapshot or proposer lookahead is published.</summary>
    /// <remarks>
    /// Previously Ignored messages that now pass are pooled without forwarding. Pubsub suppresses copies
    /// while their message id is cached; a distinct id or seen-cache expiry permits later forwarding.
    /// Sidecars that remain unverifiable are queued again.
    /// </remarks>
    private void RetryParked()
    {
        ForkChoiceSnapshot? snapshot = forkChoice?.Current;
        ProposerLookaheadSnapshot? lookahead = proposerLookahead?.Current;
        if (ReferenceEquals(snapshot, Volatile.Read(ref _retriedSnapshot)) && ReferenceEquals(lookahead, Volatile.Read(ref _retriedLookahead)))
        {
            return;
        }

        KeyValuePair<(Hash256 BlockRoot, ulong Index), DataColumnSidecar[]>[] parked;
        lock (_parkedLock)
        {
            if (ReferenceEquals(snapshot, _retriedSnapshot) && ReferenceEquals(lookahead, _retriedLookahead))
            {
                return;
            }

            Volatile.Write(ref _retriedSnapshot, snapshot);
            Volatile.Write(ref _retriedLookahead, lookahead);
            if (_parkedColumns.Count == 0)
            {
                return;
            }

            parked = _parkedColumns.ToArray();
            _parkedColumns.Clear();
        }

        bool retrying = _retrying;
        _retrying = true;
        try
        {
            // Each retry starts at another key, so the keys queued first do not always take the budget of KZG batches.
            int start = (int)((uint)Interlocked.Increment(ref _parkedRetryStart) % (uint)parked.Length);
            for (int i = 0; i < parked.Length; i++)
            {
                KeyValuePair<(Hash256 BlockRoot, ulong Index), DataColumnSidecar[]> entry = parked[(start + i) % parked.Length];
                foreach (DataColumnSidecar sidecar in entry.Value)
                {
                    // Its message was already Ignored, so the tuple stays unmarked for any equal copy that reaches this router.
                    if (ValidateFulu(CustodyGroups.ComputeSubnetForDataColumnSidecar(sidecar.Index), sidecar) == MessageValidity.Accepted
                        && sidecar.SignedBlockHeader?.Message is { } header)
                    {
                        _seenSidecars.Delete((header.Slot, header.ProposerIndex, sidecar.Index));
                    }
                }
            }
        }
        finally
        {
            _retrying = retrying;
        }
    }

    /// <summary>Charges a retried queued sidecar to <see cref="ParkedRetriesPerSlot"/> just before its KZG batch, and queues it again once the budget is spent.</summary>
    /// <returns>Whether the budget is spent, so the sidecar runs no KZG batch now.</returns>
    /// <remarks>A copy that is queued again without KZG work costs nothing, so it cannot spend the turn of a copy that verifies.</remarks>
    private bool IsRetryBudgetSpent(DataColumnSidecar sidecar, Hash256 blockRoot)
    {
        if (!_retrying || _parkedRetries.TryTake(slotClock.CurrentSlot))
        {
            return false;
        }

        ParkUnverifiable(sidecar, blockRoot);
        return true;
    }

    /// <summary>Adds a sidecar whose KZG proofs passed to the pool and raises <see cref="DataColumnSidecarReceived"/>, unless a copy for its block root and index already did.</summary>
    private bool TryConsume(DataColumnSidecar sidecar, Hash256 blockRoot, ulong slot)
    {
        if (!_verifiedColumns.Set((blockRoot, sidecar.Index)))
        {
            return false;
        }

        pool?.Add(blockRoot, slot, sidecar);
        DataColumnSidecarReceived?.Invoke(sidecar);

        TrackHeldColumnAndMaybeReconstruct(blockRoot, slot);
        return true;
    }

    // The pool holds only sidecars whose proofs verified, so a pooled copy counts as verified too.
    private bool IsColumnVerified(Hash256 blockRoot, ulong index) =>
        _verifiedColumns.Get((blockRoot, index)) || (pool is not null && pool.TryGet(blockRoot, index, out _));

    /// <summary>Runs <c>verify_data_column_sidecar_kzg_proofs</c> unless <see cref="KzgBatchesPerColumn"/> batches already ran for the sidecar's (block root, index, delivering peer).</summary>
    /// <returns><c>null</c> when the proofs verify; otherwise why the sidecar is dropped.</returns>
    /// <remarks>A copy that verifies is held, so later copies of its column never reach this; only failures use up the bound.</remarks>
    private ColumnGossipDropReason? VerifyKzgProofs(DataColumnSidecar sidecar, Hash256 blockRoot)
    {
        _sources.TryGetValue(sidecar, out PeerId? source);
        (Hash256, ulong, PeerId?) key = (blockRoot, sidecar.Index, source);

        // Counted before the batch runs, so concurrent copies never run more batches than the bound.
        lock (_kzgBatchesLock)
        {
            _kzgBatchesByColumn.TryGet(key, out int batches);
            if (batches >= KzgBatchesPerColumn)
            {
                return ColumnGossipDropReason.KzgBatchLimit;
            }

            _kzgBatchesByColumn.Set(key, batches + 1);
        }

        Interlocked.Increment(ref _kzgBatches);
        return DataColumnSidecarVerifier.VerifyKzgProofs(sidecar) ? null : ColumnGossipDropReason.FailedKzgProofs;
    }

    /// <summary>Whether <paramref name="blockRoot"/> is a block this node imported, and if so whether <paramref name="signature"/> is the one it was imported with.</summary>
    /// <remarks>
    /// A stored root identifies an imported header whose proposer signature already verified.
    /// The preceding slot-window check bounds decoding to stored blocks in that window, each once.
    /// </remarks>
    private ImportedHeader ReadImportedHeader(Hash256 blockRoot, BlsSignature signature)
    {
        if (!_importedHeaderSignatures.TryGet(blockRoot, out BlsSignature? imported))
        {
            if (store is null || !store.HasBlock(blockRoot))
            {
                return ImportedHeader.Unknown;
            }

            try
            {
                imported = store.TryGetStoredBlock(blockRoot, out StoredBlock block) && !block.IsGloas ? block.Signature : null;
            }
            catch (Exception e) when (e is BeaconStateException or InvalidDataException)
            {
                if (_logger.IsWarn) _logger.Warn($"Unreadable stored block {blockRoot} named by a data column sidecar: {e.Message}");
                imported = null;
            }

            _importedHeaderSignatures.Set(blockRoot, imported);
        }

        return imported switch
        {
            null => ImportedHeader.Unknown,
            { } stored when stored == signature => ImportedHeader.Found,
            _ => ImportedHeader.SignatureMismatch,
        };
    }

    /// <summary>The latest fork-choice snapshot with its nodes and their finalized ancestry indexed by root, or <c>null</c> when none has been taken.</summary>
    private SnapshotIndex? CurrentSnapshot()
    {
        if (forkChoice?.Current is not { } snapshot)
        {
            return null;
        }

        SnapshotIndex? index = _snapshotIndex;
        if (index is null || !ReferenceEquals(index.Snapshot, snapshot))
        {
            _snapshotIndex = index = SnapshotIndex.Build(snapshot);
        }

        return index;
    }

    /// <summary>
    /// fork-choice.md <c>get_checkpoint_block(store, root, finalized.epoch) == finalized.root</c>, or <c>null</c> when
    /// <paramref name="snapshot"/> cannot answer it. With no snapshot source the rule is not applied.
    /// </summary>
    private bool? DescendsFromFinalized(SnapshotIndex? snapshot, Hash256 blockRoot)
    {
        if (forkChoice is null)
        {
            return true;
        }

        return snapshot is not null && snapshot.DescendsFromFinalized.TryGetValue(blockRoot, out bool descends) ? descends : null;
    }

    /// <summary>gloas/p2p-interface.md <c>validate_data_column_sidecar_gossip</c>, in the spec's order.</summary>
    private MessageValidity HandleGloas(ulong subnetId, byte[] payload, GossipVerdict? verdict, PeerId? source)
    {
        DataColumnSidecarGloas sidecar;
        try
        {
            DataColumnSidecarGloas.Decode(payload, out sidecar);
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Malformed Gloas data column sidecar gossip message: {e.Message}");
            return Drop(ColumnGossipDropReason.InvalidSsz, MessageValidity.Rejected);
        }

        MessageValidity? validity = ValidateGloas(subnetId, sidecar);
        if (validity is { } settled) return settled;
        MessageValidity parked = Park(sidecar, ValidateNotFromFuture(sidecar.Slot) ?? ColumnGossipDropReason.UnknownBlock, subnetId, verdict, source);
        PendingGloasVerdict? entry;
        lock (_pendingGloasLock) _pendingGloasVerdicts.TryGetValue(sidecar, out entry);
        if (entry is not null) RetryPendingGloas(sidecar, entry);
        return parked;
    }

    private MessageValidity? ValidateGloas(ulong subnetId, DataColumnSidecarGloas sidecar, bool consume = true)
    {
        if (sidecar.BeaconBlockRoot is not { } blockRoot)
        {
            return Drop(ColumnGossipDropReason.FailedStructure, MessageValidity.Rejected);
        }

        if (status is not null && sidecar.Slot <= BeaconStateAccessors.ComputeStartSlotAtEpoch(status.CurrentStatus.FinalizedEpoch))
        {
            return Drop(ColumnGossipDropReason.BeforeFinalized, MessageValidity.Ignored);
        }

        ulong currentSlot = slotClock.CurrentSlot;
        if (currentSlot > spec.SlotsPerEpoch && sidecar.Slot < currentSlot - spec.SlotsPerEpoch)
        {
            return Drop(ColumnGossipDropReason.StaleSlot, MessageValidity.Ignored);
        }

        // [IGNORE] first sidecar for the tuple (beacon_block_root, index).
        if (_seenGloasSidecars.Get((blockRoot, sidecar.Index)) || pool?.TryGetGloas(blockRoot, sidecar.Index, out _) == true)
        {
            return Drop(ColumnGossipDropReason.Duplicate, MessageValidity.Ignored);
        }

        // [REJECT] the sidecar is for the correct subnet.
        if (CustodyGroups.ComputeSubnetForDataColumnSidecar(sidecar.Index) != subnetId)
        {
            return Drop(ColumnGossipDropReason.WrongSubnet, MessageValidity.Rejected);
        }

        // A sidecar no bid can match is dropped before a block decode or parking. The spec orders its REJECT after the future-slot
        // and block-seen IGNOREs, so only a sidecar whose block is held is rejected: that block's bid is within the blob limit, so a longer column fails too.
        bool blockCached = _gloasBlocks.TryGet(blockRoot, out GloasBlockColumns block);
        if (!blockCached && ExceedsCandidateBounds(sidecar) is { } boundsReason)
        {
            bool convicted = ValidateNotFromFuture(sidecar.Slot) is null && store?.HasBlock(blockRoot) == true;
            return Drop(boundsReason, convicted ? MessageValidity.Rejected : MessageValidity.Ignored);
        }

        // [IGNORE] not from a future slot. An early next-slot sidecar can retain its pending verdict until the slot starts.
        if (ValidateNotFromFuture(sidecar.Slot) is { } futureReason)
        {
            return sidecar.Slot == slotClock.CurrentSlot + 1
                ? null
                : Drop(futureReason, MessageValidity.Ignored);
        }

        // No Gloas block precedes the fork, so such a sidecar can match none; this also makes every stored pre-Gloas block a slot mismatch below.
        if (!blockCached && spec.GetEpoch(sidecar.Slot) < spec.GloasForkEpoch)
        {
            return Drop(ColumnGossipDropReason.UnknownBlock, MessageValidity.Ignored);
        }

        // [REJECT] the block passes validation: a refused block is never stored, so it would otherwise read as unseen and be parked.
        if (failedBlocks?.Contains(blockRoot) == true)
        {
            return Drop(ColumnGossipDropReason.FailedBlockValidation, MessageValidity.Rejected);
        }

        // [IGNORE] the block has been seen, and [REJECT] it passes validation: the store holds only blocks fork choice accepted.
        switch (blockCached ? GloasBlockLookup.Found : ReadGloasBlock(blockRoot, sidecar.Slot, out block))
        {
            case GloasBlockLookup.Unknown:
                return null;
            case GloasBlockLookup.Unreadable:
                return Drop(ColumnGossipDropReason.UnknownBlock, MessageValidity.Ignored);
            case GloasBlockLookup.BudgetSpent:
                return Drop(ColumnGossipDropReason.StoreDecodeBudgetSpent, MessageValidity.Ignored);
            case GloasBlockLookup.PreGloas:
                // [REJECT] the sidecar's slot matches the slot of the block: a pre-Gloas block's slot is before the sidecar's.
                return Drop(ColumnGossipDropReason.SlotMismatch, MessageValidity.Rejected);
        }

        // [REJECT] the sidecar's slot matches the slot of the block.
        if (sidecar.Slot != block.Slot)
        {
            return Drop(ColumnGossipDropReason.SlotMismatch, MessageValidity.Rejected);
        }

        // An accepted block's bid is within max_blobs_per_block; a stored bid over it cannot convict the sidecar, only bound the KZG work.
        if ((ulong)block.Commitments.Length > MaxBlobsPerBlock(block.Slot))
        {
            return Drop(ColumnGossipDropReason.FailedBlobCount, MessageValidity.Ignored);
        }

        // [REJECT] verify_data_column_sidecar against the bid's commitments; it bounds the KZG batch below by the bid.
        if (!DataColumnSidecarVerifier.VerifyStructure(sidecar, block.Commitments))
        {
            return Drop(ColumnGossipDropReason.FailedStructure, MessageValidity.Rejected);
        }

        // [REJECT] verify_data_column_sidecar_kzg_proofs against the bid's commitments.
        if (!DataColumnSidecarVerifier.VerifyKzgProofs(sidecar, block.Commitments))
        {
            return Drop(ColumnGossipDropReason.FailedKzgProofs, MessageValidity.Rejected);
        }

        if (!consume) return MessageValidity.Accepted;
        if (!_seenGloasSidecars.Set((blockRoot, sidecar.Index)))
        {
            return Drop(ColumnGossipDropReason.Duplicate, MessageValidity.Ignored);
        }

        pool?.AddGloas(sidecar);
        return Accept(MessageValidity.Accepted);
    }

    /// <summary>
    /// Keeps a sidecar whose block is not yet held as a pending candidate (gloas/p2p-interface.md "MAY be queued until
    /// block is retrieved") when it is for the current or next slot, the only slots the future-slot IGNORE lets through.
    /// </summary>
    /// <remarks>
    /// Pending gossip retains its delivering peer and verdict until validation or pubsub expiry, bounded per peer/subnet, per peer,
    /// (root, column) and globally, and gives up its pending-validation reservation. Candidates without a pubsub verdict remain available only for local data recovery.
    /// </remarks>
    private MessageValidity Park(DataColumnSidecarGloas sidecar, ColumnGossipDropReason reason, ulong subnet, GossipVerdict? verdict, PeerId? source)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        if (sidecar.Slot != currentSlot && sidecar.Slot != currentSlot + 1)
            return Drop(reason, MessageValidity.Ignored);

        if (verdict is null || verdict == GossipVerdict.None || verdict.IsLocal || source is null)
        {
            pool?.AddPendingGloas(sidecar, currentSlot);
            return Drop(reason, MessageValidity.Ignored);
        }

        bool retainedVerdict = false;
        lock (_pendingGloasLock)
        {
            if (verdict.IsCompleted || _pendingGloasVerdicts.Count >= DataColumnSidecarPool.MaxPendingGloasSidecars)
                return Drop(reason, MessageValidity.Ignored);
            (Hash256 Root, ulong Column) key = (sidecar.BeaconBlockRoot!, sidecar.Index);
            int sameKey = _pendingGloasCounts.GetValueOrDefault(key);
            if (sameKey >= DataColumnSidecarPool.MaxPendingGloasCandidatesPerKey)
                return Drop(reason, MessageValidity.Ignored);
            if (!_pendingGloasSubnets.TryGetValue(source, out HashSet<ulong>? subnets))
                _pendingGloasSubnets.Add(source, subnets = []);
            if (subnets.Count < PendingGloasVerdictsPerSource && subnets.Add(subnet))
            {
                _pendingGloasVerdicts.Add(sidecar, new(key, subnet, source, verdict));
                _pendingGloasCounts[key] = sameKey + 1;
                retainedVerdict = true;
            }
        }

        if (!retainedVerdict)
        {
            pool?.AddPendingGloas(sidecar, currentSlot);
            return Drop(reason, MessageValidity.Ignored);
        }

        try
        {
            pool?.AddPendingGloas(sidecar, currentSlot);
        }
        finally
        {
            // Register after insertion: completion during a pool wake must remove the inserted candidate too.
            verdict.ReleaseOnEnd(() => RemovePendingGloas(sidecar));
        }
        verdict.HandOff();
        verdict.EndHoldEarly();
        return MessageValidity.Ignored;
    }

    private void RemovePendingGloas(DataColumnSidecarGloas sidecar)
    {
        lock (_pendingGloasLock)
        {
            if (_pendingGloasVerdicts.Remove(sidecar, out PendingGloasVerdict? pending))
            {
                if (--_pendingGloasCounts[pending.Key] == 0)
                    _pendingGloasCounts.Remove(pending.Key);
                HashSet<ulong> subnets = _pendingGloasSubnets[pending.Source];
                subnets.Remove(pending.Subnet);
                if (subnets.Count == 0)
                    _pendingGloasSubnets.Remove(pending.Source);
            }
        }
        pool?.DiscardPendingGloas(sidecar);
    }

    /// <summary>Rechecks queued Gloas gossip after block import or a slot tick, while its pubsub verdict is still pending.</summary>
    internal void RetryPendingGloas()
    {
        KeyValuePair<DataColumnSidecarGloas, PendingGloasVerdict>[] pending;
        lock (_pendingGloasLock)
        {
            if (_pendingGloasVerdicts.Count == 0) return;
            pending = [.. _pendingGloasVerdicts];
        }
        foreach ((DataColumnSidecarGloas sidecar, PendingGloasVerdict entry) in pending)
            RetryPendingGloas(sidecar, entry);
    }

    private void RetryPendingGloas(DataColumnSidecarGloas sidecar, PendingGloasVerdict entry)
    {
        if (Interlocked.Exchange(ref entry.Validating, 1) != 0) return;
        try
        {
            if (entry.Verdict.IsCompleted)
            {
                RemovePendingGloas(sidecar);
                return;
            }

            MessageValidity? validity;
            try
            {
                validity = !IsSubscribed(entry.Subnet) || sidecar.Slot < slotClock.CurrentSlot && slotClock.CurrentSlot - sidecar.Slot > 1
                    ? MessageValidity.Ignored : ValidateGloas(entry.Subnet, sidecar, consume: false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (_logger.IsError) _logger.Error("Deferred Gloas column validation failed", e);
                entry.Verdict.Complete(MessageValidity.Throttled);
                return;
            }
            if (validity == MessageValidity.Accepted)
            {
                (Hash256, ulong) key = (sidecar.BeaconBlockRoot!, sidecar.Index);
                if (!_seenGloasSidecars.Set(key))
                    entry.Verdict.Complete(MessageValidity.Ignored);
                else if (entry.Verdict.Complete(MessageValidity.Accepted))
                {
                    pool?.AddGloas(sidecar);
                    Accept(MessageValidity.Accepted);
                }
                else
                    _seenGloasSidecars.Delete(key);
            }
            else if (validity is { } settled) entry.Verdict.Complete(settled);
        }
        finally
        {
            Volatile.Write(ref entry.Validating, 0);
        }
    }

    /// <summary>The stateless part of <c>verify_data_column_sidecar</c> plus the blob limit every accepted bid is within, or <c>null</c> when it passes.</summary>
    private ColumnGossipDropReason? ExceedsCandidateBounds(DataColumnSidecarGloas sidecar)
    {
        if (sidecar.Index >= (ulong)Eip7594DasConstants.NumberOfColumns
            || sidecar.Column is not { Length: > 0 } column
            || sidecar.KzgProofs?.Length != column.Length)
        {
            return ColumnGossipDropReason.FailedStructure;
        }

        // A bid never commits more than max_blobs_per_block, so a longer column can never verify against one.
        return (ulong)column.Length > MaxBlobsPerBlock(sidecar.Slot) ? ColumnGossipDropReason.FailedBlobCount : null;
    }

    private GloasBlockLookup ReadGloasBlock(Hash256 blockRoot, ulong sidecarSlot, out GloasBlockColumns block)
    {
        block = default;
        if (_nonGloasBlocks.TryGet(blockRoot, out GloasBlockLookup cached))
        {
            return cached;
        }

        if (store is null || !store.HasBlock(blockRoot))
        {
            return GloasBlockLookup.Unknown;
        }

        if (store.TryGetBlockSummary(blockRoot, out StoredBlockSummary summary))
        {
            return CacheSummary(blockRoot, summary, out block);
        }

        if (!IsCanonicalAtRecentSlot(blockRoot, sidecarSlot) && !_storeDecodes.TryTake(slotClock.CurrentSlot))
        {
            return GloasBlockLookup.BudgetSpent;
        }

        ForkedSignedBeaconBlock? forked;
        try
        {
            if (!store.TryGetForkedBlock(blockRoot, out forked))
            {
                return GloasBlockLookup.Unknown;
            }
        }
        catch (Exception e) when (e is BeaconStateException or InvalidDataException)
        {
            if (_logger.IsWarn) _logger.Warn($"Unreadable stored block {blockRoot} named by a data column sidecar: {e.Message}");
            _nonGloasBlocks.Set(blockRoot, GloasBlockLookup.Unreadable);
            return GloasBlockLookup.Unreadable;
        }

        // Persist the slot and bid used by gloas/p2p-interface.md sidecar validation after a legacy decode.
        return CacheSummary(blockRoot, store.PutBlockSummary(blockRoot, forked), out block);
    }

    private GloasBlockLookup CacheSummary(Hash256 blockRoot, StoredBlockSummary summary, out GloasBlockColumns block)
    {
        block = default;
        if (!summary.IsGloas)
        {
            _nonGloasBlocks.Set(blockRoot, GloasBlockLookup.PreGloas);
            return GloasBlockLookup.PreGloas;
        }

        block = new GloasBlockColumns(summary.Slot, summary.Commitments);
        _gloasBlocks.Set(blockRoot, block);
        return GloasBlockLookup.Found;
    }

    // The canonical index maps a slot to the root of the block at that slot, so such a root is a Gloas block matching the sidecar's slot.
    private bool IsCanonicalAtRecentSlot(Hash256 blockRoot, ulong sidecarSlot)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        return (sidecarSlot == currentSlot || sidecarSlot + 1 == currentSlot)
            && store!.TryGetCanonicalRoot(sidecarSlot, out Hash256? canonical)
            && canonical == blockRoot;
    }

    private ulong MaxBlobsPerBlock(ulong slot) =>
        spec.GetBlobParameters(spec.GetEpoch(slot))?.MaxBlobsPerBlock ?? spec.MaxBlobsPerBlockElectra;

    private bool IsSubscribed(ulong subnetId)
    {
        foreach (ulong subscribed in _subnets)
        {
            if (subscribed == subnetId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Schedules bounded recovery of missing columns (fulu/das-core.md recover_matrix).</summary>
    private void TrackHeldColumnAndMaybeReconstruct(Hash256 blockRoot, ulong slot)
    {
        lock (_reconstructionLock)
        {
            if (_reconstructionStopped || pool is null || _pendingReconstructions.Count >= MaxPendingReconstructions
                || _reconstructedBlockRoots.Get(blockRoot) || _reconstructionsInFlight.Contains(blockRoot)
                || !pool.TryGetHeldColumns(blockRoot, slot, Eip7594DasConstants.RequiredColumnsForReconstruction, out _))
            {
                return;
            }
            _reconstructionsInFlight.Add(blockRoot);
            _pendingReconstructions.Enqueue((blockRoot, slot));
            if (_reconstructionWorker.IsCompleted) _reconstructionWorker = Task.Run(ReconstructPending);
        }
    }

    private void ReconstructPending()
    {
        while (true)
        {
            (Hash256 Root, ulong Slot) entry;
            lock (_reconstructionLock)
            {
                if (!_pendingReconstructions.TryDequeue(out entry))
                {
                    _reconstructionWorker = Task.CompletedTask;
                    return;
                }
            }
            try
            {
                if (!_reconstructionStopped && pool!.TryGetHeldColumns(entry.Root, entry.Slot,
                    Eip7594DasConstants.RequiredColumnsForReconstruction, out DataColumnSidecar[]? held))
                    ReconstructAndPublish(entry.Root, held);
            }
            catch (Exception e)
            {
                if (_logger.IsWarn) _logger.Warn($"Could not reconstruct data columns for {entry.Root}: {e.Message}");
            }
            finally
            {
                lock (_reconstructionLock) _reconstructionsInFlight.Remove(entry.Root);
            }
        }
    }

    private void ReconstructAndPublish(Hash256 blockRoot, DataColumnSidecar[] held)
    {
        // Recovered columns copy the first held column's signed header, and sync pools columns without checking its signature.
        if (_acceptedHeaders.TryGet(blockRoot, out BlsSignature accepted))
        {
            int signed = Array.FindIndex(held, column => column.SignedBlockHeader?.Signature == accepted);
            if (signed > 0) (held[0], held[signed]) = (held[signed], held[0]);
        }

        List<ReconstructedSidecarToPublish> exposed = [];
        if (!Reconstruct(held, out DataColumnSidecar[] fullMatrix) || _reconstructionStopped)
        {
            return;
        }

        IReadOnlyList<ReconstructedSidecarToPublish> entries = ReconstructionBroadcast.SelectNewlyReconstructed(held, fullMatrix);
        foreach (ReconstructedSidecarToPublish entry in entries)
        {
            if (_reconstructionStopped) return;
            if (ExposeReconstructed(entry, blockRoot))
            {
                exposed.Add(entry);
            }
        }
        lock (_reconstructionLock)
        {
            _reconstructedBlockRoots.Set(blockRoot);
        }
        foreach (ReconstructedSidecarToPublish entry in exposed)
        {
            if (_reconstructionStopped) return;
            DataColumnSidecarReceived?.Invoke(entry.Sidecar);
        }

        if (!_reconstructionStopped) PublishReconstructed(blockRoot, exposed);
    }

    /// <summary>Adds a locally reconstructed sidecar to the serving pool, unless a gossip copy of its (block root, index) already did.</summary>
    private bool ExposeReconstructed(ReconstructedSidecarToPublish entry, Hash256 blockRoot)
    {
        if (!_verifiedColumns.Set((blockRoot, entry.Sidecar.Index)))
        {
            return false;
        }

        pool?.Add(blockRoot, entry.Slot, entry.Sidecar);
        return true;
    }

    internal void PublishLocalColumns(Hash256 blockRoot, DataColumnSidecar[] columns)
    {
        _acceptedHeaders.Set(blockRoot, columns[0].SignedBlockHeader!.Signature);
        List<ReconstructedSidecarToPublish> entries = [];
        foreach (DataColumnSidecar sidecar in columns)
        {
            _verifiedColumns.Set((blockRoot, sidecar.Index));
            BeaconBlockHeader header = sidecar.SignedBlockHeader!.Message!;
            entries.Add(new(header.Slot, header.ProposerIndex, CustodyGroups.ComputeSubnetForDataColumnSidecar(sidecar.Index), sidecar));
        }
        PublishReconstructed(blockRoot, entries);
    }

    /// <summary>Publishes reconstructed sidecars on their own fork digest, including unsubscribed subnets.</summary>
    /// <remarks>
    /// Subscribed columns reach mesh neighbors; other columns use pubsub fanout without subscribing.
    /// This implementation publishes full sidecars, beyond the IHAVE exposure recommended by
    /// fulu/das-core.md "Reconstruction and cross-seeding". Publication requires
    /// a header that passed every check: reconstruction copies signatures, and sync or unverified pooled
    /// columns may carry forgeries. Failed sends release the (slot, proposer_index, index) tuple for later gossip.
    /// </remarks>
    private void PublishReconstructed(Hash256 blockRoot, List<ReconstructedSidecarToPublish> entries)
    {
        if (entries.Count == 0 || !_acceptedHeaders.TryGet(blockRoot, out BlsSignature accepted))
        {
            return;
        }

        // Every entry is a column of one block, so of one slot and one digest.
        CachedPublishDigest digest = GetPublishDigest(spec.GetEpoch(entries[0].Slot));
        if (!_publishTopics.TryGetValue(digest.Key, out List<(ulong Subnet, ITopic Topic)>? subscribed)) return;
        foreach (ReconstructedSidecarToPublish entry in entries)
        {
            // A reconstructed sidecar carries the signed header of a held column, which sync may have pooled under another signature.
            ITopic? topic = subscribed.Find(subscription => subscription.Subnet == entry.Subnet).Topic;
            if ((topic is null && _publishUnsubscribed is null) || entry.Sidecar.SignedBlockHeader?.Signature != accepted)
            {
                continue;
            }

            // [IGNORE] the first sidecar for (slot, proposer_index, index): claimed as a received copy would be, so an equivocating block's column is not sent.
            (ulong, ulong, ulong) tuple = (entry.Slot, entry.ProposerIndex, entry.Sidecar.Index);
            if (!_seenSidecars.Set(tuple))
            {
                continue;
            }

            try
            {
                byte[] message = Snappy.CompressToArray(DataColumnSidecar.Encode(entry.Sidecar));
                if (topic is not null) topic.Publish(message);
                else _publishUnsubscribed!(GossipTopics.Topic(digest.Bytes, GossipTopics.DataColumnSidecarTopicName(entry.Subnet)), message);
            }
            catch (InvalidOperationException e)
            {
                _seenSidecars.Delete(tuple);
                if (_logger.IsDebug) _logger.Debug($"Could not publish reconstructed data column {entry.Sidecar.Index} at slot {entry.Slot}: {e.Message}");
            }
        }
    }

    private CachedPublishDigest GetPublishDigest(ulong epoch)
    {
        CachedPublishDigest? cached = _cachedPublishDigest;
        if (cached is not null && cached.Epoch == epoch)
        {
            return cached;
        }

        byte[] bytes = ForkDigest.Compute(spec, epoch);
        cached = new CachedPublishDigest(epoch, ForkDigest.ToKey(bytes), bytes);
        _cachedPublishDigest = cached;
        return cached;
    }

    private sealed record CachedPublishDigest(ulong Epoch, uint Key, byte[] Bytes);

    private ColumnGossipDropReason? ValidateNotFromFuture(ulong slot)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        if (slot <= currentSlot)
        {
            return null;
        }

        // The only tolerated future slot is the next one within MAXIMUM_GOSSIP_CLOCK_DISPARITY of its start.
        return slot == currentSlot + 1 && slotClock.MillisecondsToNextSlot <= GossipRouter.MaximumGossipClockDisparityMs
            ? null
            : ColumnGossipDropReason.FutureSlot;
    }

    [ThreadStatic]
    private static bool _retrying;

    private static readonly StringLabel[] DropReasonLabels = Array.ConvertAll(Enum.GetValues<ColumnGossipDropReason>(), static reason => new StringLabel(reason.ToString()));

    /// <summary>Counts a consumed sidecar as accepted, whether it is forwarded or, unverified, only consumed.</summary>
    private static MessageValidity Accept(MessageValidity validity)
    {
        if (!_retrying) Interlocked.Increment(ref Metrics.GossipAcceptedCount);
        return validity;
    }

    private MessageValidity Drop(ColumnGossipDropReason reason, MessageValidity validity)
    {
        Interlocked.Increment(ref _dropCounts[(int)reason]);
        if (!_retrying)
        {
            Interlocked.Increment(ref Metrics.GossipDroppedCount);
            Metrics.BeaconChainColumnGossipDroppedByReason.Increment(DropReasonLabels[(int)reason]);
        }

        if (_logger.IsTrace) _logger.Trace($"Dropped data column sidecar gossip message: {reason}");
        return validity;
    }

    private readonly record struct GloasBlockColumns(ulong Slot, SszKzgCommitment[] Commitments);

    private enum GloasBlockLookup
    {
        Found,
        Unknown,
        PreGloas,
        Unreadable,
        BudgetSpent,
    }

    private enum ImportedHeader
    {
        Unknown,
        Found,
        SignatureMismatch,
    }

    /// <summary>The outcome of <see cref="CheckBlockHeader"/>.</summary>
    internal enum BlockHeaderCheck
    {
        Verified,
        Unverifiable,
        NotAboveParentSlot,
        NotFinalizedDescendant,
        UnexpectedProposer,
        InvalidSignature,
        InvalidTimestamp,
        ExcessiveCommitments,
    }

    private enum ExpectedProposer
    {
        Expected,
        Unexpected,
        Unverifiable,
    }

    private enum HeaderSignature
    {
        Valid,
        Invalid,
        UnknownProposer,
        Unchecked,
    }

    private readonly record struct HeaderSignatureCheck(BlsSignature Signature, bool Valid);

    /// <param name="DescendsFromFinalized">Whether each node's checkpoint block at the finalized epoch is the finalized root; a node whose ancestry leaves the snapshot has no entry.</param>
    private sealed record SnapshotIndex(ForkChoiceSnapshot Snapshot, Dictionary<Hash256, ForkChoiceSnapshotNode> Nodes, Dictionary<Hash256, bool> DescendsFromFinalized)
    {
        /// <remarks>One pass in proto-array order, parents before children, so a check costs a lookup, not a walk to the finalized slot.</remarks>
        public static SnapshotIndex Build(ForkChoiceSnapshot snapshot)
        {
            CheckpointRef finalized = snapshot.FinalizedCheckpoint;
            ulong finalizedSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(finalized.Epoch);
            Dictionary<Hash256, ForkChoiceSnapshotNode> nodes = [with(snapshot.Nodes.Count)];
            Dictionary<Hash256, bool> descends = [with(snapshot.Nodes.Count)];
            foreach (ForkChoiceSnapshotNode node in snapshot.Nodes)
            {
                nodes[node.Root] = node;
                if (node.Slot <= finalizedSlot)
                {
                    descends[node.Root] = node.Root == finalized.Root;
                }
                else if (node.ParentRoot is { } parentRoot && descends.TryGetValue(parentRoot, out bool parentDescends))
                {
                    descends[node.Root] = parentDescends;
                }
            }

            return new SnapshotIndex(snapshot, nodes, descends);
        }
    }
}
