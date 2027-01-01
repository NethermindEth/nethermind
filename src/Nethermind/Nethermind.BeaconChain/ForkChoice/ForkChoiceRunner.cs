// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Hashing;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Attributes;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.ForkChoice;

/// <summary>
/// The spec-level fork-choice handlers (<c>on_tick</c>, <c>on_block</c>, <c>on_attestation</c>,
/// <c>on_attester_slashing</c>, <c>on_payload_attestation_message</c>, <c>get_head</c>) over the proto-array implementation, following
/// the consensus-specs fork-choice document (Electra/Fulu rules), with Gloas blocks registered through
/// their own <see cref="OnBlock(SignedBeaconBlockGloas, BeaconStateGloas)"/> overload.
/// </summary>
/// <remarks>
/// Owns the spec <c>Store</c> state that is not in the proto-array: wall-clock time, the realized
/// and unrealized checkpoints (via <see cref="ForkChoiceStore"/>), the proposer boost root, the verified payloads and PTC votes,
/// equivocating indices, queued current-slot attestations, and the derived checkpoint states and
/// justified balances (cached per checkpoint). Block post-states come from
/// <see cref="IForkChoiceStateProvider"/> for Fulu blocks and <see cref="IGloasBlockStateProvider"/> for
/// Gloas blocks, chosen by the fork of the block's own slot; the state transition itself stays outside - callers run
/// it and pass the post-state to <see cref="OnBlock"/>. Unrealized checkpoints are computed
/// clone-free via <see cref="EpochProcessing.ComputeJustificationAndFinalization"/> and
/// <see cref="GloasEpochProcessing.ComputeJustificationAndFinalization"/>.
/// Not thread-safe.
/// </remarks>
public sealed class ForkChoiceRunner
{
    internal Action<Hash256, ulong>? PayloadInvalidated { get; set; }
    /// <summary>Percent of the justified balance below which a head is "weak" enough to be overpowered by a proposer re-org; the spec's <c>REORG_HEAD_WEIGHT_THRESHOLD</c>.</summary>
    public const ulong ReorgHeadWeightThresholdPercent = 20;

    /// <summary>Percent of the justified balance above which a parent is "strong" enough to justify a proposer re-org; the spec's <c>REORG_PARENT_WEIGHT_THRESHOLD</c>.</summary>
    public const ulong ReorgParentWeightThresholdPercent = 160;

    /// <summary>Epochs since finality beyond which a proposer re-org is refused; the spec's <c>REORG_MAX_EPOCHS_SINCE_FINALIZATION</c>.</summary>
    public const ulong ReorgMaxEpochsSinceFinalization = 2;

    private readonly BeaconChainSpec _spec;
    private readonly ILogger _logger;
    private readonly IForkChoiceStateProvider _stateProvider;
    private readonly IGloasBlockStateProvider? _gloasStateProvider;
    private readonly PubkeyCache _pubkeys;
    private readonly ForkChoiceStore _store;
    private readonly ProtoArrayForkChoice _protoArray;
    internal FastConfirmation FastConfirmation { get; }
    private ulong? _fastConfirmationSlot;
    private readonly CheckpointRef _bootstrapCheckpoint;
    private readonly HashSet<ulong> _equivocatingIndices = [];
    private readonly List<QueuedAttestation> _queuedAttestations = [];
    private readonly Dictionary<CheckpointRef, ForkedBeaconState> _checkpointStates = [];
    private readonly Dictionary<CheckpointRef, JustifiedBalances> _justifiedBalances = [];
    private readonly Dictionary<Hash256, Hash256?> _finalizedAncestors = [];
    private CheckpointRef? _ancestryCheckpoint;

    private readonly List<(ShufflingKey Key, ForkedBeaconState State)> _voteStates = [];

    /// <summary>Caches the head for gossip authentication; ticks, blocks, slashings and invalidation clear it. Votes do not, avoiding a head recomputation per aggregate.</summary>
    private Hash256? _lastHeadRoot;
    private readonly List<(Hash256 Head, ulong Epoch, int Count)> _gossipCommitteeCounts = [];

    private ulong _offHeadBuildEpoch;

    private int _offHeadBuilds;

    /// <summary>The target epoch and aggregator of each aggregate that cost one of <see cref="_offHeadBuilds"/>, so one selected aggregator cannot spend them all.</summary>
    /// <remarks>Keyed as p2p-interface.md keys its first-aggregate-per-aggregator rule, so a previous-epoch duty does not use up a current-epoch one.</remarks>
    private readonly HashSet<(ulong TargetEpoch, ulong AggregatorIndex)> _offHeadAggregators = [];

    private ulong _otherShufflingBodyBuildEpoch;

    private int _otherShufflingBodyBuilds;

    private readonly Queue<DeferredBodyVote> _deferredBodyVotes = new();

    private ulong? _deferredBuildSlot;

    /// <summary>The root and post-state of the block <see cref="OnBlock"/> last registered, which its own body votes and later checkpoint advances read.</summary>
    private (Hash256 Root, ForkedBeaconState State)? _lastBlock;

    private readonly Dictionary<Hash256, BlockTimeliness> _blockTimeliness = [];

    private readonly Dictionary<Hash256, PtcVotes> _ptcVotes = [];

    private readonly HashSet<Hash256> _payloads = [];

    private readonly Dictionary<Hash256, Hash256> _parentBlockHashes = [];

    /// <summary>specs/bellatrix/optimistic-sync.md: invalid Gloas payloads cannot become FULL again.</summary>
    private readonly HashSet<Hash256> _invalidPayloads = [];

    /// <summary>specs/bellatrix/optimistic-sync.md: a Gloas payload reported VALID cannot become INVALID.</summary>
    private readonly HashSet<Hash256> _validPayloads = [];
    private readonly HashSet<Hash256> _validPayloadHashes = [];
    /// <summary>VALID Gloas roots whose parent payload hashes, and those of their valid ancestors, are indexed.</summary>
    private readonly HashSet<Hash256> _indexedValidPayloadParents = [];

    /// <summary>The slot and proposer of each registered block, for <c>is_proposer_equivocation</c>; pruned by slot, and <see cref="_blockTimeliness"/> keeps the roots it holds, so <c>should_apply_proposer_boost</c> sees both for the same blocks.</summary>
    private readonly Dictionary<Hash256, BlockProposer> _blockProposers = [];
    private readonly Dictionary<BlockProposer, (int Total, int PtcTimely)> _proposalCounts = [];

    private readonly CommitteeCacheLru _committees;

    /// <summary>Makes the hasher of one checkpoint state advance, which serves every <c>process_slot</c> state root of that advance.</summary>
    /// <remarks>An incremental hasher pays one full merkleization per advance instead of one per skipped slot.</remarks>
    internal Func<IBeaconStateHasher> CheckpointStateHasher { get; set; } = static () => new CachedBeaconStateHasher();

    private readonly record struct QueuedAttestation(ulong Slot, ulong[] AttestingIndices, Hash256 BlockRoot, ulong TargetEpoch, bool? PayloadPresent);

    private readonly record struct IndexedVote(ulong[] AttestingIndices, AttestationData Data, BlsSignature Signature);

    private readonly record struct AggregatorProof(ulong AggregatorIndex, BlsSignature SelectionProof, Hash256 MessageRoot, BlsSignature Signature);

    private readonly record struct BlockProposer(ulong Slot, ulong ProposerIndex);

    /// <summary>
    /// The block that fixes an epoch's shuffling, as the proto-array sees it: <paramref name="Root"/> is that block, or, when
    /// <paramref name="BelowTreeRoot"/>, the tree root whose own ancestor it is, which every block the tree holds shares.
    /// </summary>
    private readonly record struct ShufflingKey(ulong Epoch, Hash256 Root, bool BelowTreeRoot);

    /// <summary>Two epochs of the canonical shuffling plus a few forks; each entry is a whole checkpoint state.</summary>
    private const int MaxVoteStates = 8;

    /// <summary>A sibling of a decision block can carry the same RANDAO reveal and so the same committees; such a target is rare, and each costs a whole state.</summary>
    private const int MaxOffHeadBuildsPerEpoch = 2;

    /// <summary>The same rare sibling for body votes, counted per epoch of the including block so a range sync does not spend it in one wall-clock epoch.</summary>
    private const int MaxOtherShufflingBodyBuildsPerEpoch = 2;

    /// <summary>Eight blocks' worth of body votes (<c>MAX_ATTESTATIONS_ELECTRA</c>) waiting for a build; past it the oldest is dropped.</summary>
    private const int MaxDeferredBodyVotes = 64;

    private static readonly StringLabel BodyAttestationRejected = new("body_attestation");
    private static readonly StringLabel BodyAttestationDeferredDropped = new("body_attestation_deferred_dropped");

    private sealed record DeferredBodyVote(AttestationData Data, BitArray AggregationBits, BitArray CommitteeBits, BlsSignature Signature, bool GloasContainer, Hash256 IncludingBlock);

    private readonly record struct BlockTimeliness(bool Attestation, bool Ptc);

    private sealed record PtcVoteWrite(PtcVotes Votes, List<int> Seats, bool PayloadPresent, bool BlobDataAvailable)
    {
        public void Apply()
        {
            foreach (int seat in Seats)
            {
                Votes.Timeliness[seat] = PayloadPresent;
                Votes.DataAvailability[seat] = BlobDataAvailable;
            }
        }
    }

    /// <summary>Creates the store from an anchor (the spec's <c>get_forkchoice_store</c>): the anchor becomes the justified and finalized checkpoint at its own epoch.</summary>
    /// <param name="anchorState">The post-state of <paramref name="anchorBlock"/>; also supplies the genesis time.</param>
    /// <param name="anchorBlock">The finalized block to root the block tree at.</param>
    /// <param name="gloasStateProvider">
    /// The post-states of Gloas blocks. Without it every Gloas block is refused, because none of its
    /// checkpoint states could ever be resolved.
    /// </param>
    /// <exception cref="ForkChoiceException">
    /// The anchor block's state root does not match the anchor state, or the anchor block is in a Gloas epoch.
    /// </exception>
    public ForkChoiceRunner(
        BeaconChainSpec spec,
        BeaconStateFulu anchorState,
        BeaconBlock anchorBlock,
        IForkChoiceStateProvider stateProvider,
        PubkeyCache pubkeys,
        IGloasBlockStateProvider? gloasStateProvider = null,
        ILogManager? logManager = null,
        CommitteeCacheLru? committees = null)
        : this(spec, stateProvider, pubkeys, gloasStateProvider, FuluAnchor(spec, anchorState, anchorBlock), logManager, committees)
    {
    }

    /// <summary>
    /// Creates the store from a Gloas anchor (the Gloas <c>get_forkchoice_store</c>): the anchor becomes the
    /// justified and finalized checkpoint at its own epoch, and no payload is yet verified for it.
    /// </summary>
    /// <remarks>
    /// The spec's <c>payloads={}</c>: finality says nothing about whether the anchor's payload was revealed,
    /// so a child that builds on it waits for the anchor's envelope to be verified like any other. The anchor
    /// node is <see cref="ExecutionStatus.Valid"/> and carries the committed bid's <c>block_hash</c>, the hash
    /// every Gloas node carries; that hash need not exist on the execution layer when the payload was empty.
    /// </remarks>
    /// <param name="anchorState">The post-state of <paramref name="anchorBlock"/>; also supplies the genesis time.</param>
    /// <param name="anchorBlock">The finalized Gloas block to root the block tree at.</param>
    /// <param name="gloasStateProvider">The post-states of Gloas blocks, the anchor's included: its checkpoint state resolves through it.</param>
    /// <exception cref="ForkChoiceException">
    /// The anchor block's state root does not match the anchor state, or the anchor block is before the Gloas fork.
    /// </exception>
    public ForkChoiceRunner(
        BeaconChainSpec spec,
        BeaconStateGloas anchorState,
        BeaconBlockGloas anchorBlock,
        IForkChoiceStateProvider stateProvider,
        PubkeyCache pubkeys,
        IGloasBlockStateProvider gloasStateProvider,
        ILogManager? logManager = null,
        CommitteeCacheLru? committees = null)
        : this(spec, stateProvider, pubkeys, gloasStateProvider, GloasAnchor(spec, anchorState, anchorBlock), logManager, committees)
    {
        _parentBlockHashes[_bootstrapCheckpoint.Root] = anchorBlock.Body!.SignedExecutionPayloadBid!.Message!.ParentBlockHash!;
        IndexValidPayloadAncestors(_bootstrapCheckpoint.Root);
    }

    private ForkChoiceRunner(
        BeaconChainSpec spec,
        IForkChoiceStateProvider stateProvider,
        PubkeyCache pubkeys,
        IGloasBlockStateProvider? gloasStateProvider,
        AnchorNode anchor,
        ILogManager? logManager,
        CommitteeCacheLru? committees)
    {
        _committees = committees ?? new CommitteeCacheLru();
        _logger = (logManager ?? NullLogManager.Instance).GetClassLogger<ForkChoiceRunner>();
        _spec = spec;
        _stateProvider = stateProvider;
        _gloasStateProvider = gloasStateProvider;
        _pubkeys = pubkeys;
        GenesisTime = anchor.GenesisTime;
        TimeMilliseconds = (GenesisTime + spec.SecondsPerSlot * anchor.StateSlot) * 1000;

        CheckpointRef anchorCheckpoint = new(anchor.Epoch, anchor.Root);
        _bootstrapCheckpoint = anchorCheckpoint;
        _store = new ForkChoiceStore(spec.SlotsPerEpoch, anchor.StateSlot, anchorCheckpoint, anchorCheckpoint);
        _protoArray = new ProtoArrayForkChoice(
            currentSlot: anchor.StateSlot,
            finalizedBlockSlot: anchor.BlockSlot,
            finalizedBlockStateRoot: anchor.StateRoot,
            justifiedCheckpoint: anchorCheckpoint,
            finalizedCheckpoint: anchorCheckpoint,
            executionStatus: anchor.ExecutionBlockHash is null ? ExecutionStatus.Irrelevant : ExecutionStatus.Valid,
            executionBlockHash: anchor.ExecutionBlockHash,
            slotsPerEpoch: spec.SlotsPerEpoch,
            isGloas: anchor.IsGloas);

        FastConfirmation = new FastConfirmation(spec, _store, _protoArray, _equivocatingIndices,
            checkpoint => GetCheckpointState(checkpoint), GetBlockState,
            (head, epoch) => GetBlockSlot(head) / spec.SlotsPerEpoch >= epoch
                ? GetBlockState(head) : ComputeCheckpointState(new CheckpointRef(epoch, head)));

        if (anchor.IsGloas)
        {
            // specs/gloas/fork-choice.md get_forkchoice_store: block_timeliness={anchor_root: [True, True]}, and [None] * PTC_SIZE votes (#5545).
            _ptcVotes[anchor.Root] = new PtcVotes();
        }
        RecordProposer(anchor.Root, new BlockProposer(anchor.BlockSlot, anchor.ProposerIndex),
            anchor.IsGloas ? new BlockTimeliness(Attestation: true, Ptc: true) : null);
    }

    /// <summary>The fork-independent parts of an anchor that <c>get_forkchoice_store</c> reads.</summary>
    private readonly record struct AnchorNode(ulong GenesisTime, ulong StateSlot, ulong Epoch, ulong BlockSlot, ulong ProposerIndex, Hash256 Root, Hash256 StateRoot, Hash256? ExecutionBlockHash, bool IsGloas);

    private static AnchorNode FuluAnchor(BeaconChainSpec spec, BeaconStateFulu anchorState, BeaconBlock anchorBlock)
    {
        if (anchorBlock.StateRoot != SszRoots.HashTreeRoot(anchorState))
            throw new ForkChoiceException("Anchor block state root does not match the anchor state");
        // Every block state lookup picks the provider by slot, so a Gloas-epoch root must never be a Fulu node.
        if (spec.IsGloasSlot(anchorBlock.Slot))
            throw new ForkChoiceException($"Anchor block at slot {anchorBlock.Slot} is in a Gloas epoch; it must be a {nameof(BeaconBlockGloas)}");

        return new AnchorNode(
            anchorState.GenesisTime,
            anchorState.Slot,
            anchorState.GetCurrentEpoch(),
            anchorBlock.Slot,
            anchorBlock.ProposerIndex,
            SszRoots.HashTreeRoot(anchorBlock),
            anchorBlock.StateRoot!,
            anchorBlock.Body?.ExecutionPayload?.BlockHash,
            IsGloas: false);
    }

    private static AnchorNode GloasAnchor(BeaconChainSpec spec, BeaconStateGloas anchorState, BeaconBlockGloas anchorBlock)
    {
        // specs/gloas/fork-choice.md get_forkchoice_store: assert anchor_block.state_root == hash_tree_root(anchor_state).
        if (anchorBlock.StateRoot != SszRoots.HashTreeRoot(anchorState))
            throw new ForkChoiceException("Anchor block state root does not match the anchor state");
        if (!spec.IsGloasSlot(anchorBlock.Slot))
            throw new ForkChoiceException($"Anchor block at slot {anchorBlock.Slot} is before the Gloas fork; it must be a {nameof(BeaconBlock)}");

        return new AnchorNode(
            anchorState.GenesisTime,
            anchorState.Slot,
            anchorState.GetCurrentEpoch(),
            anchorBlock.Slot,
            anchorBlock.ProposerIndex,
            SszRoots.HashTreeRoot(anchorBlock),
            anchorBlock.StateRoot!,
            anchorBlock.Body!.SignedExecutionPayloadBid!.Message!.BlockHash!,
            IsGloas: true);
    }

    /// <summary>The wall-clock time in seconds, discarding the millisecond remainder.</summary>
    public ulong Time => TimeMilliseconds / 1000;
    internal ulong TimeMilliseconds { get; private set; }
    public ulong GenesisTime { get; }
    public ulong CurrentSlot => _store.CurrentSlot;
    public CheckpointRef JustifiedCheckpoint => _store.JustifiedCheckpoint;
    public CheckpointRef FinalizedCheckpoint => _store.FinalizedCheckpoint;
    internal Hash256 ConfirmedRoot => GetConfirmedRoot(GetHead());

    internal Hash256 GetConfirmedRoot(Hash256 head)
    {
        Hash256 root = FastConfirmation.ConfirmedRoot;
        return _protoArray.ContainsBlock(root) && _protoArray.IsDescendant(FinalizedCheckpoint.Root, root) && _protoArray.IsDescendant(root, head)
            && _protoArray.GetBlockExecutionStatus(root) == ExecutionStatus.Valid ? root : FinalizedCheckpoint.Root;
    }

    /// <summary>Observes a live slot before its attestation deadline, after past-slot votes have been applied.</summary>
    internal void OnFastConfirmation(ulong actualTimeMilliseconds)
    {
        ulong genesisMilliseconds = GenesisTime * 1000;
        ulong slotMilliseconds = _spec.SecondsPerSlot * 1000;
        if (actualTimeMilliseconds < genesisMilliseconds)
            return;
        ulong observedSlot = (actualTimeMilliseconds - genesisMilliseconds) / slotMilliseconds;
        if (observedSlot > CurrentSlot)
        {
            FastConfirmation.Reset();
            _fastConfirmationSlot = CurrentSlot;
            return;
        }
        if (observedSlot < CurrentSlot)
            return;
        if (_fastConfirmationSlot == CurrentSlot)
            return;

        ulong deadline = _spec.GetSlotComponentMilliseconds(_spec.GetFork(CurrentSlot).AttestationDueBps);
        if ((actualTimeMilliseconds - genesisMilliseconds) % slotMilliseconds >= deadline)
        {
            FastConfirmation.Reset();
            _fastConfirmationSlot = CurrentSlot;
            return;
        }
        if (_fastConfirmationSlot is not ulong previous || previous + 1 != CurrentSlot)
            FastConfirmation.Reset();

        _fastConfirmationSlot = CurrentSlot;
        try
        {
            FastConfirmation.OnSlot(GetHead());
        }
        catch (Exception exception) when (exception is ForkChoiceException or BeaconStateException)
        {
            FastConfirmation.Reset();
            if (_logger.IsDebug) _logger.Debug($"Fast confirmation reset at slot {CurrentSlot}: {exception.Message}");
        }
    }
    public Hash256 ProposerBoostRoot => _store.ProposerBoostRoot;
    public bool ContainsBlock(Hash256 blockRoot) => _protoArray.ContainsBlock(blockRoot);
    /// <inheritdoc cref="ProtoArrayForkChoice.GetBlockSlot"/>
    public ulong? GetBlockSlot(Hash256 blockRoot) => _protoArray.GetBlockSlot(blockRoot);
    /// <inheritdoc cref="ProtoArrayForkChoice.GetExecutionBlockHash"/>
    public Hash256? GetExecutionBlockHash(Hash256 blockRoot) => _protoArray.GetExecutionBlockHash(blockRoot);
    /// <inheritdoc cref="ProtoArrayForkChoice.EnumerateAncestorNodes"/>
    public IEnumerable<ProtoNode> EnumerateAncestors(Hash256 blockRoot) => _protoArray.EnumerateAncestorNodes(blockRoot);
    /// <summary>The execution status of <paramref name="blockRoot"/>'s payload, or <c>null</c> when the block is unknown.</summary>
    internal ExecutionStatus? GetBlockExecutionStatus(Hash256 blockRoot) => _protoArray.GetBlockExecutionStatus(blockRoot);
    internal int PruneThreshold { set => _protoArray.PruneThreshold = value; }

    /// <summary>An immutable copy of the store for readers off the import thread; see <see cref="ForkChoiceSnapshot"/>.</summary>
    /// <remarks>O(nodes): the tree is pruned at finalization, so this stays a few hundred entries and is taken on every head computation.</remarks>
    public ForkChoiceSnapshot Snapshot()
    {
        IReadOnlyList<ProtoNode> nodes = _protoArray.Nodes;
        ForkChoiceSnapshotNode[] copy = new ForkChoiceSnapshotNode[nodes.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            ProtoNode node = nodes[i];
            copy[i] = new ForkChoiceSnapshotNode(
                node.Slot,
                node.Root,
                node.Parent is int parent ? nodes[parent].Root : null,
                node.JustifiedCheckpoint.Epoch,
                node.FinalizedCheckpoint.Epoch,
                node.Weight,
                node.ExecutionStatus,
                node.ExecutionBlockHash,
                node.IsGloas ? _validPayloadHashes.Contains(node.ExecutionBlockHash!) : node.ExecutionStatus == ExecutionStatus.Valid)
            {
                PayloadHeld = _payloads.Contains(node.Root),
                PayloadInvalid = _invalidPayloads.Contains(node.Root),
            };
        }

        return new ForkChoiceSnapshot(_store.JustifiedCheckpoint, _store.FinalizedCheckpoint, _store.ProposerBoostRoot, copy)
        {
            BootstrapCheckpoint = _bootstrapCheckpoint,
        };
    }

    /// <summary>Rebuilds the hashes of Gloas payloads known VALID from the retained blocks and their own payload verdicts.</summary>
    /// <remarks>
    /// specs/bellatrix/optimistic-sync.md: the ancestors of a VALID payload are VALID, and so are their blocks, so the payload each VALID
    /// block builds on covers every execution ancestor. A VALID Gloas block never vouches for its own payload, which a child may have built EMPTY over.
    /// </remarks>
    private void RebuildValidGloasPayloadHashes()
    {
        _validPayloadHashes.Clear();
        _indexedValidPayloadParents.Clear();
        foreach (ProtoNode node in _protoArray.Nodes)
        {
            if (!node.IsGloas)
                continue;
            if (_validPayloads.Contains(node.Root))
                _validPayloadHashes.Add(node.ExecutionBlockHash!);
            if (node.ExecutionStatus == ExecutionStatus.Valid && _parentBlockHashes.TryGetValue(node.Root, out Hash256? builtOn))
            {
                _validPayloadHashes.Add(builtOn);
                _indexedValidPayloadParents.Add(node.Root);
            }
        }
    }

    /// <summary>
    /// Prunes fork-choice state below the finalized checkpoint: the proto-array block tree (subject
    /// to its prune threshold), the cached checkpoint states and justified balances of epochs
    /// before the finalized one, and the per-block records of every block the tree no longer holds
    /// (the proposer and timeliness records only of those at or before the finalized slot).
    /// </summary>
    public void Prune()
    {
        CheckpointRef finalized = _store.FinalizedCheckpoint;
        _protoArray.MaybePrune(finalized.Root);
        _finalizedAncestors.Clear();
        PruneCheckpointCache(_checkpointStates, finalized.Epoch);
        PruneCheckpointCache(_justifiedBalances, finalized.Epoch);
        PruneProposersAtOrBelowFinalizedSlot(BeaconStateAccessors.ComputeStartSlotAtEpoch(finalized.Epoch));
        PruneUnknownRoots(_parentBlockHashes);
        PruneUnknownRoots(_ptcVotes);
        _payloads.RemoveWhere(root => !_protoArray.ContainsBlock(root));
        _invalidPayloads.RemoveWhere(root => !_protoArray.ContainsBlock(root));
        _validPayloads.RemoveWhere(root => !_protoArray.ContainsBlock(root));
        RebuildValidGloasPayloadHashes();
    }

    /// <summary>
    /// Drops the proposer records of blocks the tree no longer holds and whose slot is at or before the finalized slot. A block off
    /// the finalized chain keeps its record until finality passes its slot: the spec's unpruned <c>store.blocks</c> still counts it in
    /// <c>is_proposer_equivocation</c>.
    /// </summary>
    private void PruneProposersAtOrBelowFinalizedSlot(ulong finalizedSlot)
    {
        List<Hash256>? stale = null;
        foreach ((Hash256 root, BlockProposer proposer) in _blockProposers)
        {
            if (proposer.Slot <= finalizedSlot && !_protoArray.ContainsBlock(root)) (stale ??= []).Add(root);
        }

        if (stale is not null)
        {
            foreach (Hash256 root in stale) RemoveProposer(root, _blockProposers[root]);
        }
    }

    private void RecordProposer(Hash256 root, BlockProposer proposer, BlockTimeliness? timeliness)
    {
        if (_blockProposers.TryGetValue(root, out BlockProposer previous))
            RemoveProposer(root, previous);
        _blockProposers[root] = proposer;
        if (timeliness is BlockTimeliness value) _blockTimeliness[root] = value;
        (int total, int timely) = _proposalCounts.GetValueOrDefault(proposer);
        _proposalCounts[proposer] = (total + 1, timely + (timeliness?.Ptc == true ? 1 : 0));
    }

    private void RemoveProposer(Hash256 root, BlockProposer proposer)
    {
        (int total, int timely) = _proposalCounts[proposer];
        if (_blockTimeliness.Remove(root, out BlockTimeliness timeliness) && timeliness.Ptc) timely--;
        _blockProposers.Remove(root);
        if (total == 1) _proposalCounts.Remove(proposer);
        else _proposalCounts[proposer] = (total - 1, timely);
    }

    private void PruneUnknownRoots<TValue>(Dictionary<Hash256, TValue> byRoot)
    {
        List<Hash256>? stale = null;
        foreach (Hash256 root in byRoot.Keys)
        {
            if (!_protoArray.ContainsBlock(root)) (stale ??= []).Add(root);
        }

        if (stale is not null)
        {
            foreach (Hash256 root in stale) byRoot.Remove(root);
        }
    }

    private static void PruneCheckpointCache<TValue>(Dictionary<CheckpointRef, TValue> cache, ulong finalizedEpoch)
    {
        List<CheckpointRef>? stale = null;
        foreach (CheckpointRef checkpoint in cache.Keys)
        {
            if (checkpoint.Epoch < finalizedEpoch) (stale ??= []).Add(checkpoint);
        }

        if (stale is not null)
        {
            foreach (CheckpointRef checkpoint in stale) cache.Remove(checkpoint);
        }
    }

    private void PruneRecentCheckpointCache<TValue>(Dictionary<CheckpointRef, TValue> cache, ulong oldestEpoch)
    {
        List<CheckpointRef>? stale = null;
        foreach (CheckpointRef checkpoint in cache.Keys)
        {
            if (checkpoint.Epoch < oldestEpoch && checkpoint != _store.JustifiedCheckpoint
                && checkpoint != FastConfirmation.PreviousEpochObservedJustifiedCheckpoint
                && checkpoint != FastConfirmation.CurrentEpochObservedJustifiedCheckpoint
                && checkpoint != FastConfirmation.PreviousEpochGreatestUnrealizedCheckpoint)
                (stale ??= []).Add(checkpoint);
        }
        if (stale is not null)
            foreach (CheckpointRef checkpoint in stale) cache.Remove(checkpoint);
    }

    /// <summary>
    /// The spec's <c>on_tick</c>: advances the store to <paramref name="time"/> (seconds), resetting
    /// the proposer boost and pulling up unrealized checkpoints at every slot/epoch boundary
    /// crossed, then applies attestations queued for slots that are now in the past.
    /// </summary>
    /// <exception cref="ForkChoiceException">Time moved backwards.</exception>
    public void OnTick(ulong time) => OnTickMilliseconds(time * 1000);

    internal void OnTickMilliseconds(ulong timeMilliseconds)
    {
        if (timeMilliseconds < TimeMilliseconds)
            throw new ForkChoiceException($"Cannot move the store time backwards from {TimeMilliseconds} to {timeMilliseconds} milliseconds");

        TimeMilliseconds = timeMilliseconds;
        _store.OnTick((timeMilliseconds - GenesisTime * 1000) / (_spec.SecondsPerSlot * 1000));
        DequeueAttestations();
        PruneVoteStates();
        ulong oldestEpoch = _store.CurrentEpoch > 0 ? _store.CurrentEpoch - 1 : 0;
        PruneRecentCheckpointCache(_checkpointStates, oldestEpoch);
        PruneRecentCheckpointCache(_justifiedBalances, oldestEpoch);
        ApplyDeferredBodyVotes();
        _lastHeadRoot = null;
    }

    /// <summary>
    /// The spec's <c>on_block</c>, minus the state transition: the caller has already computed
    /// <paramref name="postState"/> by applying <paramref name="signedBlock"/> to its parent state.
    /// Validates the block against the store, applies the proposer boost when timely, updates the
    /// realized and unrealized checkpoints, and registers the block with the proto-array.
    /// </summary>
    /// <remarks>
    /// This does not replay the block's body operations. The spec's <c>on_block</c> does not either:
    /// the fork_choice test format treats an <c>on_block</c> step as implying <c>on_attestation</c>
    /// for every body attestation and <c>on_attester_slashing</c> for every body attester slashing,
    /// and that convention is the caller's to honour.
    /// After this returns, the caller must feed <c>Body.Attestations</c> to
    /// <see cref="OnBodyAttestation(Attestation, Hash256)"/> with this block's root, which trusts the signatures the
    /// transition verified where it can, and <c>Body.AttesterSlashings</c> to <see cref="OnAttesterSlashing"/>
    /// with signature verification off (the transition already verified them). Whether a body operation the store refuses (typically an attestation
    /// for a head or target block this node never saw) is tolerated or fatal is the caller's policy;
    /// the block itself is in the tree either way. A caller that skips the replay loses LMD votes
    /// and equivocation discounts silently: <see cref="GetHead"/> keeps answering, from fewer votes.
    /// The runner keeps <paramref name="postState"/> as this block's <c>store.block_states</c> entry, so the caller must not mutate it
    /// afterwards; a child block is applied to a copy.
    /// </remarks>
    /// <param name="executionStatus">The execution layer's verdict on the block's payload, usually <see cref="ExecutionStatus.Optimistic"/> until <c>newPayload</c> completes.</param>
    /// <param name="dataColumns">
    /// The full column set retrieved for this block's blob commitments (the spec's
    /// <c>retrieve_column_sidecars</c> as a supernode sees it). Calling this overload selects
    /// <see cref="FullColumnSetAvailability"/>: every one of the 128 columns must be present and verify.
    /// That is the consensus-spec vectors' rule and impossible for a partial-custody node; production
    /// callers must use the <see cref="IDataAvailabilityRule"/> overload instead.
    /// </param>
    /// <exception cref="ForkChoiceException">The block violates an <c>on_block</c> assertion, or its data is not available.</exception>
    public void OnBlock(SignedBeaconBlock signedBlock, BeaconStateFulu postState, ExecutionStatus executionStatus, IReadOnlyList<DataColumnSidecar>? dataColumns) =>
        OnBlock(signedBlock, postState, executionStatus, new FullColumnSetAvailability(dataColumns));

    /// <inheritdoc cref="OnBlock(SignedBeaconBlock, BeaconStateFulu, ExecutionStatus, IReadOnlyList{DataColumnSidecar})"/>
    /// <param name="availability">
    /// The caller's explicit reading of <c>is_data_available</c>; see <see cref="IDataAvailabilityRule"/> for
    /// why the two rules cannot be inferred from each other.
    /// </param>
    public void OnBlock(SignedBeaconBlock signedBlock, BeaconStateFulu postState, ExecutionStatus executionStatus, IDataAvailabilityRule availability)
    {
        BeaconBlock block = signedBlock.Message!;
        if (_spec.IsGloasSlot(block.Slot))
            throw new ForkChoiceException($"Block at slot {block.Slot} is in a Gloas epoch; it must be a {nameof(SignedBeaconBlockGloas)}");
        Hash256 blockRoot = SszRoots.HashTreeRoot(block);
        // specs/phase0/fork-choice.md on_block: return early if the block is already known.
        if (_protoArray.ContainsBlock(blockRoot))
            return;
        Hash256 parentRoot = block.ParentRoot!;
        ValidateOnBlock(block.Slot, parentRoot);

        if (!availability.IsDataAvailable(block, blockRoot, _spec))
            throw new ForkChoiceException($"Block {blockRoot} at slot {block.Slot} does not have all its blob data available");
        ExtendPubkeys(postState.ValidatorBuffer!.Items);

        RegisterBlock(
            block.Slot,
            block.ProposerIndex,
            blockRoot,
            parentRoot,
            block.StateRoot!,
            CheckpointRef.From(postState.CurrentJustifiedCheckpoint!),
            CheckpointRef.From(postState.FinalizedCheckpoint!),
            EpochProcessing.ComputeJustificationAndFinalization(postState, new EpochCache(_committees)),
            executionStatus,
            block.Body?.ExecutionPayload?.BlockHash);
        _lastBlock = (blockRoot, new ForkedBeaconState.OfFulu(postState));
    }

    /// <summary>
    /// The Gloas <c>on_block</c>, minus the state transition: the caller has already computed
    /// <paramref name="postState"/> by applying <paramref name="signedBlock"/> to its parent state.
    /// Validates the block against the store, applies the proposer boost when timely, updates the
    /// realized and unrealized checkpoints, and registers the block with the proto-array.
    /// </summary>
    /// <remarks>
    /// The block is registered <see cref="ExecutionStatus.Optimistic"/> with the committed bid's
    /// <c>block_hash</c> as its execution block hash: under EIP-7732 the block carries only the bid and
    /// its payload arrives later in an envelope, and the invalidation walk maps a <c>latestValidHash</c>
    /// to roots through that hash, so the parent's applied hash would be wrong there.
    /// Its execution status is that of the payload the bid builds on; its own payload's verdicts are kept apart (<see cref="InvalidateExecutionChain"/>).
    /// There is no availability argument because the Gloas <c>on_block</c> no longer calls
    /// <c>is_data_available</c>. The body replay contract is the one the Fulu overload documents, through
    /// <see cref="OnBodyAttestation(AttestationGloas, Hash256)"/> and <see cref="OnAttesterSlashing(AttesterSlashingGloas, bool, ForkedBeaconState)"/>.
    /// As there, the runner keeps <paramref name="postState"/> as this block's <c>store.block_states</c> entry, so the caller must not mutate it afterwards.
    /// A block that builds on its parent's full payload (<see cref="IsParentNodeFull"/>) is refused until
    /// that payload is recorded through <see cref="OnExecutionPayloadVerified"/>; the refusal leaves the store untouched.
    /// The body's payload attestations are applied here, as the spec's <c>notify_ptc_messages</c> does, not by the caller:
    /// each is resolved against the store before the block is registered and written only once it is.
    /// </remarks>
    /// <exception cref="ForkChoiceException">
    /// The block's slot is before the Gloas fork, this runner has no <see cref="IGloasBlockStateProvider"/>,
    /// or the block violates an <c>on_block</c> assertion, including a full parent whose payload is not verified
    /// and a body payload attestation that <see cref="OnPayloadAttestationMessage"/> refuses.
    /// </exception>
    /// <exception cref="BeaconStateException">A body payload attestation's bits do not match its slot's PTC in <paramref name="postState"/>.</exception>
    public void OnBlock(SignedBeaconBlockGloas signedBlock, BeaconStateGloas postState)
    {
        BeaconBlockGloas block = signedBlock.Message!;
        if (!_spec.IsGloasSlot(block.Slot))
            throw new ForkChoiceException($"Block at slot {block.Slot} is before the Gloas fork; it must be a {nameof(SignedBeaconBlock)}");
        if (_gloasStateProvider is null)
            throw new ForkChoiceException($"Block at slot {block.Slot} is a Gloas block, but no {nameof(IGloasBlockStateProvider)} was supplied to resolve its checkpoint states");
        Hash256 blockRoot = SszRoots.HashTreeRoot(block);
        // specs/gloas/fork-choice.md on_block: return early if the block is already known.
        if (_protoArray.ContainsBlock(blockRoot))
            return;
        Hash256 parentRoot = block.ParentRoot!;
        ValidateOnBlock(block.Slot, parentRoot);
        // specs/gloas/fork-choice.md on_block (EIP-8560): assert len(block.body.attester_slashings) == 0.
        if (block.Body!.AttesterSlashings is { Length: > 0 } && _spec.AttesterSlashingsDisabledAt(block.Slot))
            throw new ForkChoiceException($"Block at slot {block.Slot} contains attester slashings, which EIP-8560 disables");
        // specs/gloas/fork-choice.md on_block: if is_parent_node_full, assert is_payload_verified(parent_root).
        if (IsParentNodeFull(block) && !IsPayloadVerified(parentRoot))
            throw new ForkChoiceException($"Block at slot {block.Slot} builds on the full payload of {parentRoot}, which is not verified");

        List<PtcVoteWrite> blockPtcVotes = [];
        foreach (PayloadAttestation attestation in block.Body!.PayloadAttestations ?? [])
        {
            IndexedPayloadAttestation indexed = postState.GetIndexedPayloadAttestation(attestation, _spec);
            if (ResolvePtcVote(attestation.Data!, indexed.AttestingIndices!, default, isFromBlock: true, verifySignature: false) is { } write)
                blockPtcVotes.Add(write);
        }

        ExtendPubkeys(postState.ValidatorBuffer!.Items);

        ExecutionPayloadBid bid = block.Body!.SignedExecutionPayloadBid!.Message!;
        RegisterBlock(
            block.Slot,
            block.ProposerIndex,
            blockRoot,
            parentRoot,
            block.StateRoot!,
            CheckpointRef.From(postState.CurrentJustifiedCheckpoint!),
            CheckpointRef.From(postState.FinalizedCheckpoint!),
            GloasEpochProcessing.ComputeJustificationAndFinalization(postState, new EpochCache(_committees)),
            ExecutionStatus.Optimistic,
            bid.BlockHash!,
            isGloas: true,
            parentBlockHash: bid.ParentBlockHash);
        _parentBlockHashes[blockRoot] = bid.ParentBlockHash!;
        _ptcVotes[blockRoot] = new PtcVotes();
        foreach (PtcVoteWrite write in blockPtcVotes)
            write.Apply();
        _lastBlock = (blockRoot, new ForkedBeaconState.OfGloas(postState));
    }

    /// <summary>
    /// The spec's <c>on_payload_attestation_message</c>: records a PTC member's vote on whether the payload of
    /// <c>data.beacon_block_root</c> arrived in time and its blob data is available, at every seat the member holds.
    /// </summary>
    /// <remarks>
    /// A vote whose <c>data.slot</c> is not its block's slot is ignored without error, as the spec returns early. The votes
    /// feed the head's EMPTY-or-FULL choice for a block of the previous slot (<see cref="GetHeadNode"/>). A block's own
    /// payload attestations reach the store through the Gloas <see cref="OnBlock(SignedBeaconBlockGloas, BeaconStateGloas)"/>,
    /// which passes <paramref name="isFromBlock"/> for each attester.
    /// </remarks>
    /// <param name="isFromBlock">Whether the vote came in a block body, which skips the current-slot and signature checks.</param>
    /// <param name="verifySignature">Skippable for a gossip message whose signature the caller already verified.</param>
    /// <exception cref="ForkChoiceException">
    /// The message has no data or block root, the block is unknown or pre-Gloas, the validator is not in the slot's PTC, or a
    /// gossip vote is not for the current slot or fails <c>is_valid_indexed_payload_attestation</c>. Nothing is written.
    /// </exception>
    public void OnPayloadAttestationMessage(PayloadAttestationMessage message, bool isFromBlock = false, bool verifySignature = true) =>
        ResolvePtcVote(
            message.Data ?? throw new ForkChoiceException($"Payload attestation from validator {message.ValidatorIndex} has no data"),
            [message.ValidatorIndex], message.Signature, isFromBlock, verifySignature)?.Apply();

    private PtcVoteWrite? ResolvePtcVote(PayloadAttestationData data, ulong[] validatorIndices, BlsSignature signature, bool isFromBlock, bool verifySignature)
    {
        Hash256 root = data.BeaconBlockRoot ?? throw new ForkChoiceException($"Payload attestation at slot {data.Slot} has no block root");
        ForkedBeaconState state = isFromBlock ? GetBlockState(root) : GetHeldBlockState(root);
        if (data.Slot != state.Slot)
            return null;
        // get_ptc asserts a Gloas epoch, and only Gloas blocks have PTC votes.
        if (state is not ForkedBeaconState.OfGloas { State: BeaconStateGloas gloasState } || !_ptcVotes.TryGetValue(root, out PtcVotes? votes))
            throw new ForkChoiceException($"Payload attestation for {root} at slot {data.Slot}: the block is before the Gloas fork and has no PTC");

        if (!isFromBlock)
        {
            if (data.Slot != _store.CurrentSlot)
                throw new ForkChoiceException($"Payload attestation for slot {data.Slot} is not for the current slot {_store.CurrentSlot}");
            ForkedBeaconState headState = GetHeldHeadState();
            if (headState is not ForkedBeaconState.OfGloas { State: BeaconStateGloas headGloas })
                throw new ForkChoiceException("Head state has no payload timeliness committee");
            ulong[] headPtc = headGloas.GetPtc(data.Slot, _spec).Indices!;
            foreach (ulong index in validatorIndices)
            {
                if (!headPtc.AsSpan().Contains(index))
                    // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] The validator is a member of the payload timeliness committee".
                    throw new ForkChoiceException($"Validator {index} is outside the head state's PTC") { RejectGossip = true };
            }
            RequireCachedKeys(headState, validatorIndices);
            IndexedPayloadAttestation indexed = new() { AttestingIndices = validatorIndices, Data = data, Signature = signature };
            if (!GloasBlockProcessing.IsValidIndexedPayloadAttestation(headGloas, indexed, _pubkeys, verifySignature))
                // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] The signature is valid".
                throw new ForkChoiceException("Payload attestation signature is invalid against the head state") { RejectGossip = true };
        }

        HashSet<ulong> voters = [.. validatorIndices];
        HashSet<ulong> seated = [];
        List<int> seats = [];
        ulong[] ptc = gloasState.GetPtc(data.Slot, _spec).Indices!;
        for (int seat = 0; seat < ptc.Length; seat++)
        {
            if (voters.Contains(ptc[seat]))
            {
                seats.Add(seat);
                seated.Add(ptc[seat]);
            }
        }

        if (seated.Count != voters.Count)
            throw new ForkChoiceException($"Payload attestation for {root} at slot {data.Slot} has a validator outside that slot's PTC");

        if (!isFromBlock)
        {
            RequireCachedKeys(state, validatorIndices);
            IndexedPayloadAttestation indexed = new() { AttestingIndices = validatorIndices, Data = data, Signature = signature };
            if (!GloasBlockProcessing.IsValidIndexedPayloadAttestation(gloasState, indexed, _pubkeys, verifySignature: false))
                throw new ForkChoiceException($"Payload attestation for {root} at slot {data.Slot} has invalid indices or signature");
        }

        return new PtcVoteWrite(votes, seats, data.PayloadPresent, data.BlobDataAvailable);
    }

    /// <summary>The PTC votes kept for <paramref name="blockRoot"/>, or <see langword="null"/> for a pre-Gloas or unknown block.</summary>
    internal (IReadOnlyList<bool?> Timeliness, IReadOnlyList<bool?> DataAvailability)? GetPtcVotes(Hash256 blockRoot) =>
        _ptcVotes.TryGetValue(blockRoot, out PtcVotes? votes) ? (votes.Timeliness, votes.DataAvailability) : null;

    /// <summary>
    /// The spec's <c>is_payload_verified</c>: whether the execution payload of <paramref name="blockRoot"/>
    /// has been delivered and verified.
    /// </summary>
    /// <remarks>
    /// A known pre-Gloas block counts as verified: its payload came inside the block and went through
    /// <c>newPayload</c> at import, and <c>upgrade_to_gloas</c> seeds <c>latest_block_hash</c> from it, so the
    /// first Gloas block always builds on it full. The spec does not define this boundary case; a literal
    /// <c>root in store.payloads</c> would refuse every first Gloas block. A Gloas block counts once
    /// <see cref="OnExecutionPayloadVerified"/> recorded it, and an unknown block never does.
    /// </remarks>
    public bool IsPayloadVerified(Hash256 blockRoot) =>
        _protoArray.GetBlockSlot(blockRoot) is ulong slot && (!_spec.IsGloasSlot(slot) || _payloads.Contains(blockRoot));

    /// <summary>
    /// The spec's <c>is_parent_node_full</c>: whether <paramref name="block"/>'s bid builds on its parent's
    /// execution payload rather than on the payload before it.
    /// </summary>
    /// <remarks>
    /// The spec's <c>get_parent_payload_status</c> compares the bid's <c>parent_block_hash</c> with the parent's
    /// bid <c>block_hash</c>, which is the execution block hash a Gloas node is registered with; a Fulu parent's is
    /// its own payload's hash. An unknown parent is not full.
    /// </remarks>
    public bool IsParentNodeFull(BeaconBlockGloas block) =>
        block.Body!.SignedExecutionPayloadBid!.Message!.ParentBlockHash == _protoArray.GetExecutionBlockHash(block.ParentRoot!);

    /// <summary>
    /// Records that the execution payload envelope of <paramref name="blockRoot"/> was delivered and verified:
    /// the spec's <c>store.payloads</c> write in <c>on_execution_payload_envelope</c>. Idempotent.
    /// </summary>
    /// <exception cref="ForkChoiceException">The block is unknown to fork choice (the spec asserts it is in <c>store.block_states</c>), or is a pre-Gloas block, which has no envelope.</exception>
    public void OnExecutionPayloadVerified(Hash256 blockRoot)
    {
        ulong slot = _protoArray.GetBlockSlot(blockRoot) ?? throw new ForkChoiceException($"Block {blockRoot} is unknown to fork choice");
        if (!_spec.IsGloasSlot(slot))
            throw new ForkChoiceException($"Block {blockRoot} at slot {slot} is before the Gloas fork; its payload has no envelope");
        if (!_invalidPayloads.Contains(blockRoot))
            _payloads.Add(blockRoot);
    }

    /// <summary>The committed bid's <c>parent_block_hash</c> of the Gloas block <paramref name="blockRoot"/>; <see langword="null"/> for a pre-Gloas or unknown block.</summary>
    public Hash256? GetParentBlockHash(Hash256 blockRoot) => _parentBlockHashes.GetValueOrDefault(blockRoot);

    private void ValidateOnBlock(ulong slot, Hash256 parentRoot)
    {
        CheckpointRef finalized = _store.FinalizedCheckpoint;
        if (!_protoArray.ContainsBlock(parentRoot))
            throw new ForkChoiceException($"Parent {parentRoot} of the block at slot {slot} is unknown to fork choice");
        // specs/bellatrix/optimistic-sync.md: the parent of the block MUST NOT have an INVALIDATED execution payload.
        if (_protoArray.GetBlockExecutionStatus(parentRoot) == ExecutionStatus.Invalid)
            throw new ForkChoiceException($"Parent {parentRoot} of the block at slot {slot} has an invalid execution payload");
        if (slot > _store.CurrentSlot)
            throw new ForkChoiceException($"Block at slot {slot} is from the future (current slot {_store.CurrentSlot})");
        ulong finalizedSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(finalized.Epoch);
        if (slot <= finalizedSlot)
            throw new ForkChoiceException($"Block at slot {slot} is not after the finalized slot {finalizedSlot}");
        if (GetCheckpointBlock(parentRoot, finalized.Epoch) != finalized.Root)
            throw new ForkChoiceException($"Block at slot {slot} does not descend from the finalized checkpoint {finalized}");
    }

    /// <summary>The store updates of an accepted <c>on_block</c>: proposer boost, realized and unrealized checkpoints, and the proto-array node.</summary>
    /// <param name="pulledUp">The justification weighing run on the block's post-state; the spec's <c>compute_pulled_up_tip</c>.</param>
    /// <param name="isGloas">Whether the block carries a signed execution payload bid, whose <c>block_hash</c> is then <paramref name="executionBlockHash"/>.</param>
    /// <param name="parentBlockHash">The bid's <c>parent_block_hash</c>, which decides whether the block builds on its parent's EMPTY or FULL node.</param>
    private void RegisterBlock(
        ulong slot,
        ulong proposerIndex,
        Hash256 blockRoot,
        Hash256 parentRoot,
        Hash256 stateRoot,
        CheckpointRef stateJustified,
        CheckpointRef stateFinalized,
        JustificationAndFinalizationState pulledUp,
        ExecutionStatus executionStatus,
        Hash256? executionBlockHash,
        bool isGloas = false,
        Hash256? parentBlockHash = null)
    {
        // Checked before the first store update: the proto-array would refuse it only after the boost and checkpoints moved.
        if ((executionStatus == ExecutionStatus.Irrelevant) != (executionBlockHash is null))
            throw new ForkChoiceException($"Block {blockRoot} must carry an execution block hash if and only if execution is enabled");

        // A valid post-state never names a checkpoint epoch after its block's own; a huge one would stall get_head or freeze finality.
        ulong blockEpoch = BeaconStateAccessors.ComputeEpochAtSlot(slot);
        foreach (ulong epoch in (ReadOnlySpan<ulong>)[stateJustified.Epoch, stateFinalized.Epoch, pulledUp.CurrentJustifiedCheckpoint.Epoch, pulledUp.FinalizedCheckpoint.Epoch])
        {
            if (epoch > blockEpoch)
                throw new ForkChoiceException($"Block {blockRoot} names checkpoint epoch {epoch}, after its own epoch {blockEpoch}");
        }

        // Proposer boost for the first block of the slot arriving before get_attestation_due_ms, which Gloas moves earlier
        // (specs/phase0/fork-choice.md and specs/gloas/fork-choice.md record_block_timeliness).
        ulong slotDurationMs = _spec.SecondsPerSlot * 1000;
        ulong timeIntoSlotMs = (TimeMilliseconds - GenesisTime * 1000) % slotDurationMs;
        ulong attestationDueMs = _spec.GetSlotComponentMilliseconds(_spec.GetFork(slot).AttestationDueBps);
        ulong ptcDueMs = _spec.GetSlotComponentMilliseconds(GloasTiming.PayloadAttestationDueBps);
        bool isCurrentSlot = slot == _store.CurrentSlot;
        BlockTimeliness timeliness = new(isCurrentSlot && timeIntoSlotMs < attestationDueMs, isCurrentSlot && timeIntoSlotMs < ptcDueMs);
        bool isTimely = timeliness.Attestation;
        // update_proposer_boost_root reads the pre-block get_head only for a timely first block of the slot.
        bool isBoosted = isTimely && _store.ProposerBoostRoot == Hash256.Zero && HasHeadDependentRoot(parentRoot);

        _store.UpdateCheckpoints(stateJustified, stateFinalized);

        // For blocks from prior epochs the unrealized values are already realized.
        CheckpointRef unrealizedJustified = CheckpointRef.From(pulledUp.CurrentJustifiedCheckpoint);
        CheckpointRef unrealizedFinalized = CheckpointRef.From(pulledUp.FinalizedCheckpoint);
        _store.UpdateUnrealizedCheckpoints(unrealizedJustified, unrealizedFinalized);
        if (BeaconStateAccessors.ComputeEpochAtSlot(slot) < _store.CurrentEpoch)
            _store.UpdateCheckpoints(unrealizedJustified, unrealizedFinalized);

        _protoArray.ProcessBlock(
            new ProtoBlock(
                Slot: slot,
                Root: blockRoot,
                ParentRoot: parentRoot,
                StateRoot: stateRoot,
                JustifiedCheckpoint: stateJustified,
                FinalizedCheckpoint: stateFinalized,
                ExecutionStatus: executionStatus,
                ExecutionBlockHash: executionBlockHash,
                UnrealizedJustifiedCheckpoint: unrealizedJustified,
                UnrealizedFinalizedCheckpoint: unrealizedFinalized,
                IsGloas: isGloas,
                ParentBlockHash: parentBlockHash),
            _store.CurrentSlot,
            _store.JustifiedCheckpoint,
            _store.FinalizedCheckpoint);

        // Recorded only once ProcessBlock returns: a block it refuses must neither hold the slot's boost nor count as its proposal.
        RecordProposer(blockRoot, new BlockProposer(slot, proposerIndex), timeliness);
        if (isBoosted)
            _store.ProposerBoostRoot = blockRoot;
        _lastHeadRoot = null;
    }

    /// <summary>Compares the parent's dependent root with the pre-block head before adding the block or moving checkpoints (update_proposer_boost_root). Both pruned walks end at the same finalized ancestry.</summary>
    private bool HasHeadDependentRoot(Hash256 parentRoot)
    {
        ulong lookaheadStartSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(_store.CurrentEpoch > Presets.MinSeedLookahead ? _store.CurrentEpoch - Presets.MinSeedLookahead : 0);
        ulong dependentSlot = lookaheadStartSlot > 0 ? lookaheadStartSlot - 1 : 0;
        return _protoArray.GetAncestor(GetHead(), dependentSlot) == _protoArray.GetAncestor(parentRoot, dependentSlot);
    }

    /// <summary>
    /// The spec's <c>on_attestation</c>: validates the attestation against the store, indexes and
    /// verifies it against the target checkpoint state, and records the LMD votes — queueing
    /// current-slot attestations until the next tick.
    /// </summary>
    /// <remarks>
    /// The committees and the signature domain come from the target checkpoint state, whose fork is
    /// that of the target epoch rather than of the container: a Gloas block's body can carry a vote
    /// targeting a Fulu epoch, and a checkpoint rooted in a Fulu block can be a Gloas state.
    /// </remarks>
    /// <param name="isFromBlock">Whether the attestation came in a block body, which skips the wall-clock recency checks.</param>
    /// <param name="verifySignature">Skippable for attestations whose aggregate signature was already verified by the state transition.</param>
    /// <exception cref="ForkChoiceException">The attestation violates a <c>validate_on_attestation</c> rule or its signature is invalid.</exception>
    /// <exception cref="BeaconStateException">The attestation's bitfields are inconsistent with the target state's committees.</exception>
    public void OnAttestation(Attestation attestation, bool isFromBlock = false, bool verifySignature = true) =>
        OnAttestation(attestation.Data!, attestation.AggregationBits!, attestation.CommitteeBits!, attestation.Signature, isFromBlock, verifySignature, gloasContainer: false);

    /// <inheritdoc cref="OnAttestation(Attestation, bool, bool)"/>
    /// <remarks>The Gloas <c>is_valid_indexed_attestation</c> bound on the attesting indices applies before any signature is aggregated, even against a Fulu target state.</remarks>
    public void OnAttestation(AttestationGloas attestation, bool isFromBlock = false, bool verifySignature = true) =>
        OnAttestation(attestation.Data!, attestation.AggregationBits!, attestation.CommitteeBits!, attestation.Signature, isFromBlock, verifySignature, gloasContainer: true);

    /// <summary>Applies an aggregate after authenticating its wrapper under p2p-interface.md beacon_aggregate_and_proof.</summary>
    /// <remarks>Gossip authenticates with the head committee; fork choice checks the vote separately against its target state.</remarks>
    internal void OnAggregateAndProof(SignedAggregateAndProof signed)
    {
        AggregateAndProof message = signed.Message!;
        Attestation aggregate = message.Aggregate!;
        OnAttestation(aggregate.Data!, aggregate.AggregationBits!, aggregate.CommitteeBits!, aggregate.Signature, isFromBlock: false, verifySignature: true, gloasContainer: false,
            new AggregatorProof(message.AggregatorIndex, message.SelectionProof, SszRoots.HashTreeRoot(message), signed.Signature));
    }

    /// <inheritdoc cref="OnAggregateAndProof(SignedAggregateAndProof)"/>
    internal void OnAggregateAndProof(SignedAggregateAndProofGloas signed)
    {
        AggregateAndProofGloas message = signed.Message!;
        AttestationGloas aggregate = message.Aggregate!;
        OnAttestation(aggregate.Data!, aggregate.AggregationBits!, aggregate.CommitteeBits!, aggregate.Signature, isFromBlock: false, verifySignature: true, gloasContainer: true,
            new AggregatorProof(message.AggregatorIndex, message.SelectionProof, SszRoots.HashTreeRoot(message), signed.Signature));
    }

    /// <summary>
    /// The spec's <c>on_attestation</c> with <c>is_from_block</c> for a vote in the body of <paramref name="blockRoot"/>, the block
    /// <see cref="OnBlock(SignedBeaconBlock, BeaconStateFulu, ExecutionStatus, IDataAvailabilityRule)"/> last registered, whose state transition verified it.
    /// </summary>
    /// <remarks>
    /// specs/phase0/fork-choice.md on_attestation reads only <c>get_indexed_attestation</c> and <c>is_valid_indexed_attestation</c> from
    /// <c>store_target_checkpoint_state</c>. For a target with the block's shuffling, <see cref="BodyVoteState"/> takes both from the block's
    /// post-state, which <c>process_attestation</c> already checked the vote against, so no checkpoint state is built or held. A target of another
    /// shuffling is checked against its own state, signature included, and costs one of <see cref="MaxOtherShufflingBodyBuildsPerEpoch"/> builds when
    /// none is held; a vote past that budget waits for <see cref="OnTick"/>, which builds at most one such state a slot (<see cref="ApplyDeferredBodyVotes"/>).
    /// </remarks>
    /// <exception cref="ForkChoiceException">The vote violates a <c>validate_on_attestation</c> rule or does not verify.</exception>
    internal void OnBodyAttestation(Attestation attestation, Hash256 blockRoot) =>
        OnAttestation(attestation.Data!, attestation.AggregationBits!, attestation.CommitteeBits!, attestation.Signature, isFromBlock: true, verifySignature: false, gloasContainer: false, includingBlock: blockRoot);

    /// <inheritdoc cref="OnBodyAttestation(Attestation, Hash256)"/>
    internal void OnBodyAttestation(AttestationGloas attestation, Hash256 blockRoot) =>
        OnAttestation(attestation.Data!, attestation.AggregationBits!, attestation.CommitteeBits!, attestation.Signature, isFromBlock: true, verifySignature: false, gloasContainer: true, includingBlock: blockRoot);

    private void OnAttestation(AttestationData data, BitArray aggregationBits, BitArray committeeBits, BlsSignature signature, bool isFromBlock, bool verifySignature, bool gloasContainer,
        AggregatorProof? aggregator = null, Hash256? includingBlock = null, bool deferred = false)
    {
        CheckpointRef target = CheckpointRef.From(data.Target!);
        Hash256 beaconBlockRoot = data.BeaconBlockRoot!;

        if (aggregator is not null)
        {
            if (!_protoArray.ContainsBlock(beaconBlockRoot))
                throw new ForkChoiceException($"Attestation head block {beaconBlockRoot} is unknown to fork choice");
            CheckGossipCommitteeRange(committeeBits, target.Epoch);
        }

        if (!isFromBlock)
        {
            // The spec's validate_target_epoch_against_current_time.
            ulong currentEpoch = _store.CurrentEpoch;
            ulong previousEpoch = currentEpoch > Presets.GenesisEpoch ? currentEpoch - 1 : Presets.GenesisEpoch;
            ulong attestationEpoch = BeaconStateAccessors.ComputeEpochAtSlot(data.Slot);
            if (attestationEpoch != currentEpoch && attestationEpoch != previousEpoch)
                throw new ForkChoiceException($"Attestation target epoch {target.Epoch} is not the current or previous epoch ({currentEpoch})");
            if (data.Slot > _store.CurrentSlot)
                throw new ForkChoiceException($"Attestation for slot {data.Slot} is from the future (current slot {_store.CurrentSlot})");
        }

        if (_protoArray.GetBlockSlot(beaconBlockRoot) is not ulong blockSlot)
            throw new ForkChoiceException($"Attestation head block {beaconBlockRoot} is unknown to fork choice");
        if (target.Epoch != BeaconStateAccessors.ComputeEpochAtSlot(data.Slot))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The aggregate attestation's epoch matches its target".
            throw new ForkChoiceException($"Attestation target epoch {target.Epoch} does not match its slot {data.Slot}") { RejectGossip = aggregator is not null };
        if (aggregator is null && !_protoArray.ContainsBlock(target.Root))
            throw new ForkChoiceException($"Attestation target {target.Root} is unknown to fork choice");
        if (blockSlot > data.Slot)
            throw new ForkChoiceException($"Attestation for slot {data.Slot} votes for the newer block at slot {blockSlot}");
        // The LMD vote must be consistent with the FFG vote target.
        if (GetCheckpointBlock(beaconBlockRoot, target.Epoch) != target.Root)
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The target block is an ancestor of the LMD vote block".
            throw new ForkChoiceException($"Attestation target {target.Root} is not the head block's ancestor at the target epoch start") { RejectGossip = true };

        ShufflingKey? key = GetShufflingKey(target);
        ForkedBeaconState? targetState = HeldVoteState(target, key);
        ulong[]? verifiedIndices = null;
        if (aggregator is { } gossipProof)
        {
            targetState = GetGossipTargetState(target, targetState, data, aggregationBits, committeeBits, signature, gossipProof, out verifiedIndices);
            verifySignature &= verifiedIndices is null;
        }

        // p2p-interface.md beacon_aggregate_and_proof: IGNORE unless the finalized checkpoint is an ancestor of the voted block.
        if (aggregator is not null && !_protoArray.IsFinalizedCheckpointOrDescendant(beaconBlockRoot, _store.FinalizedCheckpoint))
            throw new ForkChoiceException($"Aggregate head block {beaconBlockRoot} does not descend from the finalized checkpoint {_store.FinalizedCheckpoint}");

        if (gloasContainer || _spec.IsGloasSlot(data.Slot))
            ValidatePayloadStatusVote(data, blockSlot, aggregator is not null);

        bool fromIncludingBlock = false;
        if (includingBlock is not null)
        {
            if (BodyVoteState(target, targetState, includingBlock, budgeted: !deferred) is not { } source)
            {
                DeferBodyVote(new DeferredBodyVote(data, aggregationBits, committeeBits, signature, gloasContainer, includingBlock));
                return;
            }

            (targetState, verifySignature, fromIncludingBlock) = source;
            verifiedIndices = null;
        }

        bool unheld = targetState is null;
        targetState ??= ComputeCheckpointState(target, requireHeld: aggregator is not null);
        ulong[] attestingIndices = verifiedIndices ?? AttestingIndices(targetState, target.Epoch, data, aggregationBits, committeeBits, signature);
        if (gloasContainer)
            ThrowIfOverGloasIndexedAttestationBound(attestingIndices, "Attestation");
        IndexedVote vote = new(attestingIndices, data, signature);
        if (!IsValidIndexedAttestation(targetState, vote, verifySignature))
            throw new ForkChoiceException("Attestation indices or aggregate signature are invalid");

        // Cached only once the vote verified, so a refused one leaves no state behind.
        if (unheld)
            _checkpointStates[target] = targetState;
        if (!fromIncludingBlock)
            RegisterVoteState(key, targetState);

        // specs/gloas/fork-choice.md update_latest_messages: payload_present = data.index == 1; a pre-Gloas slot has no payload vote.
        bool? payloadPresent = _spec.IsGloasSlot(data.Slot) ? data.Index == 1 : null;

        // Attestations can only affect the fork choice of subsequent slots; current-slot
        // attestations wait in the queue until the next tick.
        if (!isFromBlock && data.Slot == _store.CurrentSlot)
        {
            _queuedAttestations.Add(new QueuedAttestation(data.Slot, attestingIndices, beaconBlockRoot, target.Epoch, payloadPresent));
            return;
        }

        ApplyVotes(attestingIndices, beaconBlockRoot, data.Slot, target.Epoch, payloadPresent);
    }

    /// <summary>Whether gossip needs the worker to recompute the cached head.</summary>
    internal bool IsHeadStale => _lastHeadRoot is null;

    /// <summary>Returns the cached head's held state without computing the head or replaying blocks.</summary>
    internal ForkedBeaconState GetHeldHeadState()
    {
        Hash256 head = _lastHeadRoot ?? throw new ForkChoiceException("No cached head for gossip validation");
        return GetHeldBlockState(head);
    }

    private ForkedBeaconState GetHeldBlockState(Hash256 blockRoot)
    {
        ulong slot = _protoArray.GetBlockSlot(blockRoot) ?? throw new ForkChoiceException($"Block {blockRoot} is unknown to fork choice");
        if (_spec.IsGloasSlot(slot))
        {
            if (_gloasStateProvider?.GetGloasBlockState(blockRoot) is { } gloas)
                return new ForkedBeaconState.OfGloas(gloas);
        }
        else if (_stateProvider.GetHeldBlockState(blockRoot) is { } fulu)
            return new ForkedBeaconState.OfFulu(fulu);
        throw new ForkChoiceException($"No held state for the block {blockRoot}");
    }

    /// <summary>How many times the committee count of a gossip aggregate's epoch was computed by walking the registry.</summary>
    internal int GossipCommitteeCountScans { get; private set; }
    /// <summary>Registry walks a slot may spend on committee counts of epochs outside the current and previous one.</summary>
    internal const int MaxOutOfWindowCommitteeScansPerSlot = 2;
    private ulong _outOfWindowCommitteeScanSlot;
    private int _outOfWindowCommitteeScans;

    private void CheckGossipCommitteeRange(BitArray committeeBits, ulong epoch)
    {
        int index = 0;
        while (index < committeeBits.Length && !committeeBits[index]) index++;
        if (index == 0) return;

        ForkedBeaconState state = GetHeldHeadState();
        int count = -1;
        foreach ((Hash256 Head, ulong Epoch, int Count) entry in _gossipCommitteeCounts)
        {
            if (entry.Head == _lastHeadRoot && entry.Epoch == epoch)
            {
                count = entry.Count;
                break;
            }
        }
        if (count < 0)
        {
            // The sender names the epoch: one outside the window is scanned within a slot budget and kept out of the memo, so it can
            // neither evict the window's entries nor exceed the budget; past it the epoch IGNORE that follows refuses the message.
            ulong currentEpoch = _store.CurrentEpoch;
            bool inWindow = epoch == currentEpoch || epoch + 1 == currentEpoch;
            if (!inWindow)
            {
                if (_outOfWindowCommitteeScanSlot != _store.CurrentSlot)
                {
                    _outOfWindowCommitteeScanSlot = _store.CurrentSlot;
                    _outOfWindowCommitteeScans = 0;
                }
                if (_outOfWindowCommitteeScans >= MaxOutOfWindowCommitteeScansPerSlot) return;
                _outOfWindowCommitteeScans++;
            }

            GossipCommitteeCountScans++;
            int active = 0;
            foreach (Validator validator in ValidatorsOf(state))
                if (validator.IsActiveValidator(epoch)) active++;
            count = CommitteeCache.GetCommitteeCountPerSlot(active);
            if (inWindow)
            {
                if (_gossipCommitteeCounts.Count == CommitteeCacheLru.DefaultCapacity)
                    _gossipCommitteeCounts.RemoveAt(0);
                _gossipCommitteeCounts.Add((_lastHeadRoot!, epoch, count));
            }
        }
        // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The committee index is within the expected range".
        if (index >= count)
            throw new ForkChoiceException($"Committee index {index} is out of range at epoch {epoch}") { RejectGossip = true };
    }

    // p2p-interface.md beacon_aggregate_and_proof: authenticate committee membership and all three signatures before applying votes.
    private void VerifyAggregator(ForkedBeaconState state, ulong targetEpoch, ulong slot, BitArray committeeBits, AggregatorProof proof, IndexedVote vote)
    {
        // get_attesting_indices has already refused committee bits naming no committee or one out of range.
        int committeeIndex = 0;
        while (!committeeBits[committeeIndex])
            committeeIndex++;

        CommitteeCache committees = state switch
        {
            ForkedBeaconState.OfFulu fulu => _committees.GetOrBuild(fulu.State, targetEpoch),
            ForkedBeaconState.OfGloas gloas => _committees.GetOrBuild(gloas.State, targetEpoch),
            _ => throw new NotSupportedException($"Unhandled state {state.GetType().Name}"),
        };
        ReadOnlySpan<int> committee = committees.GetBeaconCommittee(slot, committeeIndex);
        if (!BeaconStateAccessors.IsAggregator(committee.Length, proof.SelectionProof))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The selection proof selects the validator as an aggregator".
            throw new ForkChoiceException($"Validator {proof.AggregatorIndex} is not selected as an aggregator for slot {slot}") { RejectGossip = true };
        if (proof.AggregatorIndex > int.MaxValue || !committee.Contains((int)proof.AggregatorIndex))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The aggregator is a member of the committee".
            throw new ForkChoiceException($"Aggregator {proof.AggregatorIndex} is not a member of committee {committeeIndex} at slot {slot}") { RejectGossip = true };
        RequireCachedKeys(state, [proof.AggregatorIndex]);
        RequireCachedKeys(state, vote.AttestingIndices);
        if (!SignatureSets.TryGetValidatorKey(_pubkeys, ValidatorsOf(state), proof.AggregatorIndex, out G1Affine key))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The selection proof signature is valid".
            throw new ForkChoiceException($"Aggregator {proof.AggregatorIndex} has no valid public key") { RejectGossip = true };

        // compute_signing_root(slot, domain): hash_tree_root of a uint64 is its little-endian chunk.
        Span<byte> slotRoot = stackalloc byte[32];
        slotRoot.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(slotRoot, slot);
        Hash256 selectionRoot = Domains.ComputeSigningRoot(new Hash256(slotRoot), GetDomain(state, DomainType.SelectionProof, targetEpoch));
        Hash256 aggregatorRoot = Domains.ComputeSigningRoot(proof.MessageRoot, GetDomain(state, DomainType.AggregateAndProof, targetEpoch));

        BlockSignatureBatch batch = new(_pubkeys.SignatureVerifier);
        if (!BlockSignatureBatch.Verify(_pubkeys.SignatureVerifier, key, proof.SelectionProof, selectionRoot, batch.Defer("Aggregate selection proof is invalid"))
            || !BlockSignatureBatch.Verify(_pubkeys.SignatureVerifier, key, proof.Signature, aggregatorRoot, batch.Defer("Aggregator signature is invalid"))
            || !IsValidIndexedAttestation(state, vote, verifySignature: true, batch.Defer("Aggregate signature is invalid")))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The aggregate signature is valid".
            throw new ForkChoiceException("Aggregate indices or signatures are invalid") { RejectGossip = true };

        try
        {
            batch.Verify();
        }
        catch (BeaconStateException e)
        {
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The selection proof signature is valid"; "[REJECT] The aggregator signature is valid".
            throw new ForkChoiceException(e.Message) { RejectGossip = true };
        }
    }

    private void RequireCachedKeys(ForkedBeaconState state, ReadOnlySpan<ulong> indices)
    {
        int count = state switch
        {
            ForkedBeaconState.OfFulu fulu => fulu.State.ReadOnlyValidators.Length,
            ForkedBeaconState.OfGloas gloas => gloas.State.ReadOnlyValidators.Length,
            _ => throw new NotSupportedException($"Unhandled state {state.GetType().Name}"),
        };
        foreach (ulong index in indices)
        {
            if (index < (ulong)count && index >= (ulong)_pubkeys.Count)
                throw new ForkChoiceException("Validator public key cache is incomplete");
        }
    }

    private static Hash256 GetDomain(ForkedBeaconState state, ReadOnlySpan<byte> domainType, ulong epoch) => state switch
    {
        ForkedBeaconState.OfFulu fulu => fulu.State.GetDomain(domainType, epoch),
        ForkedBeaconState.OfGloas gloas => gloas.State.GetDomain(domainType, epoch),
        _ => throw new NotSupportedException($"Unhandled state {state.GetType().Name}"),
    };

    /// <summary>Enforces Gloas payload-status indices: 0/1, 0 in the block's own slot, and 1 only for roots in store.payloads. Pre-Gloas blocks are exempt only for on_block, not index-1 votes (gloas/fork-choice.md, EIP-7732).</summary>
    private void ValidatePayloadStatusVote(AttestationData data, ulong blockSlot, bool gossip)
    {
        if (data.Index > 1)
            throw new ForkChoiceException($"Attestation index {data.Index} is not a payload status (0 or 1)");
        if (blockSlot == data.Slot && data.Index != 0)
            // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] For same-slot attestations, the payload cannot yet be present".
            throw new ForkChoiceException($"Attestation for slot {data.Slot} votes for the payload of a block from its own slot") { RejectGossip = true };
        if (gossip && data.Index == 1)
        {
            // gloas/p2p-interface.md verify_attestation_payload_status: REJECT invalidated payloads, IGNORE optimistic payloads.
            if (_invalidPayloads.Contains(data.BeaconBlockRoot!))
                throw new ForkChoiceException($"Attestation votes for the invalidated payload of {data.BeaconBlockRoot}") { RejectGossip = true };
        }
        if (data.Index == 1 && !_payloads.Contains(data.BeaconBlockRoot!))
            throw new ForkChoiceException($"Attestation votes for the payload of {data.BeaconBlockRoot}, which is not verified");
        if (gossip && data.Index == 1 && !IsGloasPayloadValid(data.BeaconBlockRoot!))
            throw new ForkChoiceException($"Attestation votes for the optimistic payload of {data.BeaconBlockRoot}");
    }

    private bool IsGloasPayloadValid(Hash256 root)
    {
        if (_validPayloads.Contains(root)) return true;
        return _protoArray.GetExecutionBlockHash(root) is { } hash && _validPayloadHashes.Contains(hash);
    }

    /// <summary>
    /// The spec's <c>on_attester_slashing</c>: verifies both indexed attestations against the
    /// justified state and their slashability, then discounts the equivocating validators from all
    /// future <see cref="GetHead"/> computations.
    /// </summary>
    /// <remarks>The justified state is the justified block's own post-state, of that block's fork whichever container carried the slashing.</remarks>
    /// <param name="verifySignatures">Skippable for slashings whose signatures were already verified by the state transition.</param>
    /// <param name="gossipState">The retained head state for gossip authentication before justified-state validation.</param>
    /// <exception cref="ForkChoiceException">The slashing violates an <c>on_attester_slashing</c> assertion.</exception>
    internal void OnAttesterSlashing(AttesterSlashing slashing, bool verifySignatures = true, ForkedBeaconState? gossipState = null)
    {
        IndexedAttestation attestation1 = slashing.Attestation1!;
        IndexedAttestation attestation2 = slashing.Attestation2!;
        OnAttesterSlashing(
            new IndexedVote(attestation1.AttestingIndices!, attestation1.Data!, attestation1.Signature),
            new IndexedVote(attestation2.AttestingIndices!, attestation2.Data!, attestation2.Signature),
            verifySignatures, gossipState);
    }

    /// <inheritdoc cref="OnAttesterSlashing(AttesterSlashing, bool, ForkedBeaconState)"/>
    /// <remarks>
    /// The Gloas <c>is_valid_indexed_attestation</c> bound on the attesting indices, which the container's
    /// progressive list no longer carries, is enforced for both attestations before any signature is
    /// aggregated, whichever fork the justified state is; the signature domain stays that state's own.
    /// </remarks>
    internal void OnAttesterSlashing(AttesterSlashingGloas slashing, bool verifySignatures = true, ForkedBeaconState? gossipState = null)
    {
        IndexedAttestationGloas attestation1 = slashing.Attestation1!;
        IndexedAttestationGloas attestation2 = slashing.Attestation2!;
        ThrowIfOverGloasIndexedAttestationBound(attestation1.AttestingIndices, "Attester slashing attestation 1");
        ThrowIfOverGloasIndexedAttestationBound(attestation2.AttestingIndices, "Attester slashing attestation 2");
        OnAttesterSlashing(
            new IndexedVote(attestation1.AttestingIndices!, attestation1.Data!, attestation1.Signature),
            new IndexedVote(attestation2.AttestingIndices!, attestation2.Data!, attestation2.Signature),
            verifySignatures, gossipState);
    }

    private void OnAttesterSlashing(IndexedVote attestation1, IndexedVote attestation2, bool verifySignatures, ForkedBeaconState? gossipState)
    {
        if (!BeaconStateAccessors.IsSlashableAttestationData(attestation1.Data, attestation2.Data))
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The attestation data is slashable (double vote or surround vote)".
            throw new ForkChoiceException("Attester slashing votes are not slashable") { RejectGossip = true };

        if (gossipState is not null)
        {
            RequireCachedKeys(gossipState, attestation1.AttestingIndices);
            RequireCachedKeys(gossipState, attestation2.AttestingIndices);
            if (!IsValidIndexedAttestation(gossipState, attestation1, verifySignatures))
                // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The first indexed attestation has valid properties".
                throw new ForkChoiceException("Attester slashing attestation 1 is invalid") { RejectGossip = true };
            if (!IsValidIndexedAttestation(gossipState, attestation2, verifySignatures))
                // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The second indexed attestation has valid properties".
                throw new ForkChoiceException("Attester slashing attestation 2 is invalid") { RejectGossip = true };
        }

        // ethereum/consensus-specs fork-choice.md on_attester_slashing: "state = store.block_states[store.justified_checkpoint.root]".
        ForkedBeaconState justifiedState = gossipState is null
            ? GetBlockState(_store.JustifiedCheckpoint.Root)
            : GetHeldBlockState(_store.JustifiedCheckpoint.Root);
        if (!IsValidIndexedAttestation(justifiedState, attestation1, verifySignatures))
            throw new ForkChoiceException("Attester slashing attestation 1 is invalid against the justified state");
        if (!IsValidIndexedAttestation(justifiedState, attestation2, verifySignatures))
            throw new ForkChoiceException("Attester slashing attestation 2 is invalid against the justified state");

        HashSet<ulong> indices2 = [.. attestation2.AttestingIndices];
        foreach (ulong index in attestation1.AttestingIndices)
        {
            // A new equivocator's votes leave the weights, which can move the head gossip is checked against.
            if (indices2.Contains(index) && _equivocatingIndices.Add(index))
                _lastHeadRoot = null;
        }
    }

    /// <summary>The Gloas <c>is_valid_indexed_attestation</c> length bound (specs/gloas/beacon-chain.md, EIP-7688): at most <c>MAX_VALIDATORS_PER_COMMITTEE * MAX_COMMITTEES_PER_SLOT</c> attesting indices.</summary>
    internal static void ThrowIfOverGloasIndexedAttestationBound(ulong[]? attestingIndices, string what)
    {
        const int MaxAttestingIndices = Presets.MaxValidatorsPerCommittee * Presets.MaxCommitteesPerSlot;
        int count = attestingIndices?.Length ?? 0;
        if (count > MaxAttestingIndices)
            throw new ForkChoiceException($"{what} has {count} attesting indices, over the bound of {MaxAttestingIndices}");
    }

    private bool IsValidIndexedAttestation(ForkedBeaconState state, IndexedVote vote, bool verifySignature, BlockSignatureBatch.Deferral? deferral = null) => state switch
    {
        ForkedBeaconState.OfFulu fulu => BlockProcessing.IsValidIndexedAttestation(
            fulu.State,
            new IndexedAttestation { AttestingIndices = vote.AttestingIndices, Data = vote.Data, Signature = vote.Signature },
            _pubkeys,
            verifySignature,
            deferral),
        ForkedBeaconState.OfGloas gloas => GloasBlockProcessing.IsValidIndexedAttestation(
            gloas.State,
            new IndexedAttestationGloas { AttestingIndices = vote.AttestingIndices, Data = vote.Data, Signature = vote.Signature },
            _pubkeys,
            verifySignature,
            deferral),
        _ => throw new NotSupportedException($"Unhandled state {state.GetType().Name}"),
    };

    /// <summary>The spec's <c>get_head</c>: LMD-GHOST from the justified checkpoint, weighted by the justified state's balances and the proposer boost.</summary>
    /// <returns>The head block's root; <see cref="GetHeadNode"/> also says whether its payload is part of the head.</returns>
    /// <exception cref="ForkChoiceException">The justified block has an invalid execution payload.</exception>
    public Hash256 GetHead() => GetHeadNode().Root;

    /// <summary>
    /// The spec's <c>get_head</c> as a <see cref="ForkChoiceNode"/>: the head block, and whether the head builds on its
    /// payload (<see cref="ForkChoicePayloadStatus.Full"/>) or on the payload before it (<see cref="ForkChoicePayloadStatus.Empty"/>).
    /// </summary>
    /// <remarks>
    /// While the store's current slot is before the Gloas fork this is the Fulu <c>get_head</c>. From the fork on it is the Gloas
    /// walk (specs/gloas/fork-choice.md <c>get_head</c>, <c>get_node_children</c>, <c>get_weight</c>,
    /// <c>get_payload_status_tiebreaker</c>), which never returns a PENDING node. A pre-Gloas head is EMPTY on both sides of the
    /// fork: it is never in <c>store.payloads</c>, so <c>get_node_children</c> gives it no FULL node, and <c>validate_on_attestation</c>
    /// refuses an index-1 vote for it. The walk still passes through a pre-Gloas block to the Gloas children that build on its payload.
    /// </remarks>
    /// <exception cref="ForkChoiceException">The justified block has an invalid execution payload.</exception>
    public ForkChoiceNode GetHeadNode()
    {
        long started = Stopwatch.GetTimestamp();
        ForkChoiceNode node = FindHeadNode();
        Metrics.ObserveMicros(Metrics.BeaconChainForkChoiceGetHeadMicros, started);
        return node;
    }

    private ForkChoiceNode FindHeadNode()
    {
        // specs/bellatrix/optimistic-sync.md: an INVALIDATED justified checkpoint leaves no valid head; a node MAY exit.
        if (_protoArray.GetBlockExecutionStatus(_store.JustifiedCheckpoint.Root) == ExecutionStatus.Invalid)
            throw new ForkChoiceException($"Justified block {_store.JustifiedCheckpoint.Root} has an invalid execution payload");
        JustifiedBalances balances = GetJustifiedBalances(_store.JustifiedCheckpoint);
        _protoArray.SetProposerBoostRoot(_store.ProposerBoostRoot);
        Hash256 head = _protoArray.GetHead(_store.JustifiedCheckpoint, _store.FinalizedCheckpoint, balances, _equivocatingIndices, _store.CurrentSlot);
        ForkChoiceNode node = _spec.IsGloasSlot(_store.CurrentSlot) ? FindGloasHead(balances) : new ForkChoiceNode(head, ForkChoicePayloadStatus.Empty);
        _lastHeadRoot = node.Root;
        return node;
    }

    /// <summary>The Gloas <c>get_weight</c> of <paramref name="node"/>, after the score update of a <see cref="GetHeadNode"/> call.</summary>
    /// <exception cref="ForkChoiceException">The block is unknown, or <see cref="GetHeadNode"/> throws.</exception>
    internal ulong GetWeight(ForkChoiceNode node)
    {
        GetHeadNode();
        int index = _protoArray.IndexOf(node.Root) ?? throw new ForkChoiceException($"Block {node.Root} is unknown to fork choice");
        return new GloasWeights(this, GetJustifiedBalances(_store.JustifiedCheckpoint)).Of(index, node.PayloadStatus);
    }

    /// <summary>Returns all reachable leaves of the filtered Gloas fork-choice tree, including each payload status.</summary>
    internal IReadOnlyList<ForkChoiceNode> GetViableHeadNodes()
    {
        GetHeadNode();
        IReadOnlyList<ProtoNode> nodes = _protoArray.Nodes;
        bool[,] filtered = _protoArray.FilterNodeTree(_store.CurrentSlot, _store.JustifiedCheckpoint, _store.FinalizedCheckpoint, _payloads);
        int justified = _protoArray.IndexOf(_store.JustifiedCheckpoint.Root)
            ?? throw new ForkChoiceException($"Justified block {_store.JustifiedCheckpoint.Root} is unknown to fork choice");
        Stack<(int Index, ForkChoicePayloadStatus Status)> pending = new();
        pending.Push((justified, ForkChoicePayloadStatus.Pending));
        List<ForkChoiceNode> leaves = [];
        while (pending.TryPop(out (int Index, ForkChoicePayloadStatus Status) current))
        {
            ProtoNode node = nodes[current.Index];
            if (!filtered[current.Index, (int)current.Status]) continue;
            if (current.Status == ForkChoicePayloadStatus.Pending)
            {
                if (node.IsGloas)
                    pending.Push((current.Index, ForkChoicePayloadStatus.Empty));
                if (!node.IsGloas || _payloads.Contains(node.Root))
                    pending.Push((current.Index, ForkChoicePayloadStatus.Full));
                continue;
            }
            bool hasChildren = false;
            foreach (int child in node.Children)
            {
                if (!filtered[child, (int)ForkChoicePayloadStatus.Pending] || nodes[child].ParentPayloadStatus != current.Status) continue;
                pending.Push((child, ForkChoicePayloadStatus.Pending));
                hasChildren = true;
            }
            if (!hasChildren) leaves.Add(new ForkChoiceNode(node.Root, node.IsGloas ? current.Status : ForkChoicePayloadStatus.Empty));
        }
        return leaves;
    }

    private ForkChoiceNode FindGloasHead(JustifiedBalances balances)
    {
        IReadOnlyList<ProtoNode> nodes = _protoArray.Nodes;
        bool[,] filtered = _protoArray.FilterNodeTree(_store.CurrentSlot, _store.JustifiedCheckpoint, _store.FinalizedCheckpoint, _payloads);
        GloasWeights weights = new(this, balances);
        int index = _protoArray.IndexOf(_store.JustifiedCheckpoint.Root)
            ?? throw new ForkChoiceException($"Justified block {_store.JustifiedCheckpoint.Root} is unknown to fork choice");
        if (!filtered[index, (int)ForkChoicePayloadStatus.Pending])
            return new ForkChoiceNode(nodes[index].Root, ForkChoicePayloadStatus.Empty);

        while (true)
        {
            ProtoNode node = nodes[index];
            ForkChoicePayloadStatus status = ChoosePayloadNode(node, index, weights, filtered);

            int? best = null;
            ulong bestWeight = 0;
            foreach (int child in node.Children)
            {
                ProtoNode childNode = nodes[child];
                if (!filtered[child, (int)ForkChoicePayloadStatus.Pending] || childNode.ParentPayloadStatus != status)
                    continue;

                // Children are PENDING nodes of distinct roots, so (weight, root) decides and the payload tiebreaker never does.
                ulong weight = weights.Of(child, ForkChoicePayloadStatus.Pending);
                if (best is not int current || weight > bestWeight || (weight == bestWeight && childNode.Root.CompareTo(nodes[current].Root) > 0))
                {
                    best = child;
                    bestWeight = weight;
                }
            }

            if (best is not int next)
                return new ForkChoiceNode(node.Root, node.IsGloas ? status : ForkChoicePayloadStatus.Empty);
            index = next;
        }
    }

    private ForkChoicePayloadStatus ChoosePayloadNode(ProtoNode node, int index, GloasWeights weights, bool[,] filtered)
    {
        // Gloas children of a pre-Gloas block build on the payload it carried (ProtoArray.GetParentPayloadStatus).
        if (!node.IsGloas)
            return ForkChoicePayloadStatus.Full;
        if (!filtered[index, (int)ForkChoicePayloadStatus.Full])
            return ForkChoicePayloadStatus.Empty;
        if (!filtered[index, (int)ForkChoicePayloadStatus.Empty])
            return ForkChoicePayloadStatus.Full;

        ulong empty = weights.Of(index, ForkChoicePayloadStatus.Empty);
        ulong full = weights.Of(index, ForkChoicePayloadStatus.Full);
        if (empty != full)
            return full > empty ? ForkChoicePayloadStatus.Full : ForkChoicePayloadStatus.Empty;
        return GetPayloadStatusTiebreaker(node, ForkChoicePayloadStatus.Full) > GetPayloadStatusTiebreaker(node, ForkChoicePayloadStatus.Empty)
            ? ForkChoicePayloadStatus.Full
            : ForkChoicePayloadStatus.Empty;
    }

    private bool IsPreviousSlotPayloadDecision(ulong blockSlot, ForkChoicePayloadStatus status) =>
        status != ForkChoicePayloadStatus.Pending && blockSlot + 1 == _store.CurrentSlot;

    private byte GetPayloadStatusTiebreaker(ProtoNode node, ForkChoicePayloadStatus status)
    {
        if (!IsPreviousSlotPayloadDecision(node.Slot, status))
            return (byte)status;
        if (status == ForkChoicePayloadStatus.Empty)
            return 1;
        return ShouldExtendPayload(node.Root) ? (byte)2 : (byte)0;
    }

    /// <summary>
    /// The spec's <c>should_extend_payload</c> for a block of the previous slot: extend its verified payload when the PTC voted it
    /// timely and its data available, or unless the boosted block builds on this block's EMPTY node.
    /// </summary>
    private bool ShouldExtendPayload(Hash256 root)
    {
        if (!_payloads.Contains(root))
            return false;
        PtcVotes votes = _ptcVotes[root];
        if (PtcVotes.HasQuorum(votes.Timeliness, true) && PtcVotes.HasQuorum(votes.DataAvailability, true))
            return true;

        Hash256 boostRoot = _store.ProposerBoostRoot;
        if (boostRoot == Hash256.Zero)
            return true;
        ProtoNode boost = _protoArray.Nodes[_protoArray.IndexOf(boostRoot) ?? throw new ForkChoiceException($"Proposer boost root {boostRoot} is unknown to fork choice")];
        return _protoArray.GetParentRoot(boostRoot) != root || boost.ParentPayloadStatus == ForkChoicePayloadStatus.Full;
    }

    /// <summary>The spec's <c>should_build_on_full</c>: whether a block proposed at <paramref name="slot"/> on <paramref name="head"/> builds on the head's own payload or on the one before it.</summary>
    /// <remarks>A pre-Gloas head carries its payload, which <c>upgrade_to_gloas</c> seeds <c>latest_block_hash</c> from, so the first Gloas block builds on it although its node is EMPTY.</remarks>
    /// <param name="head">The head <see cref="GetHeadNode"/> returned.</param>
    public bool ShouldBuildOnFull(ForkChoiceNode head, ulong slot)
    {
        ulong headSlot = _protoArray.GetBlockSlot(head.Root) ?? throw new ForkChoiceException($"Head {head.Root} is unknown to fork choice");
        if (!_spec.IsGloasSlot(headSlot))
            return true;
        if (head.PayloadStatus != ForkChoicePayloadStatus.Full)
            return false;
        if (headSlot + 1 != slot)
            return true;

        // The PTC only voted on a head of the previous slot.
        PtcVotes votes = _ptcVotes[head.Root];
        return !PtcVotes.HasQuorum(votes.Timeliness, false) && !PtcVotes.HasQuorum(votes.DataAvailability, false);
    }

    /// <summary>
    /// The spec's <c>should_apply_proposer_boost</c>: the boost counts unless the boosted block's parent is from the previous slot, is
    /// weak, and its proposer had another block in that slot that arrived before the PTC deadline.
    /// </summary>
    /// <remarks>Valid only right after the score update of a <see cref="GetHeadNode"/> call, which <see cref="IsHeadWeak"/> reads.</remarks>
    private bool ShouldApplyProposerBoost(JustifiedBalances balances)
    {
        Hash256 boostRoot = _store.ProposerBoostRoot;
        if (boostRoot == Hash256.Zero)
            return false;

        ulong slot = _protoArray.GetBlockSlot(boostRoot) ?? throw new ForkChoiceException($"Proposer boost root {boostRoot} is unknown to fork choice");
        if (_protoArray.GetParentRoot(boostRoot) is not { } parentRoot)
            return true;
        ulong parentSlot = _protoArray.GetBlockSlot(parentRoot)!.Value;
        if (parentSlot + 1 < slot)
            return true;
        if (!IsHeadWeak(parentRoot, parentSlot, balances))
            return true;

        if (!_blockProposers.TryGetValue(parentRoot, out BlockProposer parent))
            throw new ForkChoiceException($"Parent {parentRoot} of the proposer boost root has no recorded proposer");
        BlockProposer previousSlotProposal = new(slot - 1, parent.ProposerIndex);
        int ownTimely = parent == previousSlotProposal && _blockTimeliness.TryGetValue(parentRoot, out BlockTimeliness timeliness) && timeliness.Ptc ? 1 : 0;
        return _proposalCounts.GetValueOrDefault(previousSlotProposal).PtcTimely == ownTimely;
    }

    /// <summary>Adjusts proto-array weights for Gloas get_weight: remove boost along its PENDING/ancestor payload path when should_apply_proposer_boost is false, and zero previous-slot EMPTY/FULL weights.</summary>
    private sealed class GloasWeights
    {
        private readonly ForkChoiceRunner _runner;
        private readonly Dictionary<int, ForkChoicePayloadStatus?> _boostPath = [];
        private readonly ulong _unappliedBoost;

        public GloasWeights(ForkChoiceRunner runner, JustifiedBalances balances)
        {
            _runner = runner;
            ProtoArrayForkChoice protoArray = runner._protoArray;
            Hash256 boostRoot = runner._store.ProposerBoostRoot;
            if (boostRoot == Hash256.Zero || protoArray.IndexOf(boostRoot) is not int index)
                return;

            IReadOnlyList<ProtoNode> nodes = protoArray.Nodes;
            ProtoNode node = nodes[index];
            if (node.ExecutionStatus == ExecutionStatus.Invalid || runner.ShouldApplyProposerBoost(balances))
                return;

            // Mirrors where ProtoArray.ApplyProposerBoost added the score.
            _unappliedBoost = protoArray.CalculateCommitteeFraction(balances, ProtoArrayForkChoice.DefaultProposerScoreBoostPercent);
            _boostPath[index] = null;
            while (node.Parent is int parentIndex)
            {
                ProtoNode parent = nodes[parentIndex];
                if (parent.Root == Hash256.Zero || parent.ExecutionStatus == ExecutionStatus.Invalid)
                    break;
                _boostPath[parentIndex] = node.ParentPayloadStatus;
                node = parent;
            }
        }

        public ulong Of(int index, ForkChoicePayloadStatus status)
        {
            ProtoNode node = _runner._protoArray.Nodes[index];
            if (_runner.IsPreviousSlotPayloadDecision(node.Slot, status))
                return 0;

            ulong weight = status switch
            {
                ForkChoicePayloadStatus.Empty => node.EmptyWeight,
                ForkChoicePayloadStatus.Full => node.FullWeight,
                _ => node.Weight,
            };
            bool onBoostPath = _boostPath.TryGetValue(index, out ForkChoicePayloadStatus? pathStatus)
                && (status == ForkChoicePayloadStatus.Pending || pathStatus == status);
            return onBoostPath ? checked(weight - _unappliedBoost) : weight;
        }
    }

    /// <summary>Marks the payload of <paramref name="blockRoot"/> (and hence of all its ancestors) execution-valid.</summary>
    public void OnValidExecutionPayload(Hash256 blockRoot)
    {
        try
        {
            _protoArray.ProcessExecutionPayloadValidation(blockRoot);
        }
        finally
        {
            // Propagation can promote a prefix before refusing an invalid ancestor; index the resulting statuses too.
            IndexValidPayloadAncestors(blockRoot);
        }
    }

    private void IndexValidPayloadAncestors(Hash256 root)
    {
        foreach (ProtoNode node in _protoArray.EnumerateAncestorNodes(root))
        {
            if (!node.IsGloas || node.ExecutionStatus != ExecutionStatus.Valid
                || !_parentBlockHashes.TryGetValue(node.Root, out Hash256? builtOn)
                || !_indexedValidPayloadParents.Add(node.Root))
                break;

            _validPayloadHashes.Add(builtOn);
        }
    }

    /// <summary>
    /// Applies an engine INVALID verdict on the payload <paramref name="payloadHash"/> of the chain ending at <paramref name="chainRoot"/>:
    /// that payload, and every payload after the one <paramref name="latestValidHash"/> names, becomes invalid with the blocks built on it.
    /// </summary>
    /// <remarks>
    /// specs/bellatrix/optimistic-sync.md: invalidate the execution suffix after latestValidHash; unknown hashes count as null.
    /// specs/gloas/fork-choice.md get_node_children: an invalid payload removes only FULL and blocks built on it, preserving EMPTY.
    /// </remarks>
    /// <param name="chainRoot">The last known beacon block on the execution chain being invalidated.</param>
    /// <param name="payloadHash">The payload in question; <c>null</c> when its block is not in fork choice and builds on <paramref name="chainRoot"/>'s payload.</param>
    /// <param name="latestValidHash">The engine's latest valid execution hash, or <c>null</c> to invalidate only the payload in question.</param>
    /// <exception cref="ProtoArrayException">A payload to invalidate was reported valid before.</exception>
    public void InvalidateExecutionChain(Hash256 chainRoot, Hash256? payloadHash, Hash256? latestValidHash)
    {
        _lastHeadRoot = null;
        List<ProtoNode> invalid = [];
        bool latestValidFound = false;
        Hash256? next = payloadHash;
        foreach (ProtoNode node in _protoArray.EnumerateAncestorNodes(chainRoot))
        {
            if (node.ExecutionStatus == ExecutionStatus.Irrelevant)
                break;
            if (next is not null && node.ExecutionBlockHash != next)
                continue;
            if (latestValidHash != Hash256.Zero && node.ExecutionBlockHash == latestValidHash)
            {
                latestValidFound = _protoArray.IsFinalizedCheckpointOrDescendant(node.Root, _store.FinalizedCheckpoint);
                break;
            }

            invalid.Add(node);
            // specs/gloas/fork-choice.md get_parent_payload_status: follow bid parent hashes across EMPTY nodes.
            next = null;
            if (node.IsGloas && node.Parent is int parent && _protoArray.Nodes[parent].IsGloas && !_parentBlockHashes.TryGetValue(node.Root, out next))
                break;
        }

        latestValidFound |= latestValidHash == Hash256.Zero;
        // specs/bellatrix/optimistic-sync.md: an unknown latestValidHash acts as null, naming only the payload in question.
        int count = latestValidFound ? invalid.Count : payloadHash is null ? 0 : Math.Min(1, invalid.Count);
        invalid.RemoveRange(count, invalid.Count - count);
        IReadOnlyList<ProtoNode> nodes = _protoArray.Nodes;
        HashSet<int> subtreeRoots = [];
        foreach (ProtoNode node in invalid)
        {
            if (node.IsGloas ? _validPayloads.Contains(node.Root) : node.ExecutionStatus == ExecutionStatus.Valid)
                throw new ProtoArrayException($"Valid execution payload {node.ExecutionBlockHash} of block {node.Root} became invalid");
            if (!node.IsGloas)
            {
                subtreeRoots.Add(_protoArray.IndexOf(node.Root)!.Value);
                continue;
            }

            foreach (int child in node.Children)
            {
                if (nodes[child].ParentPayloadStatus == ForkChoicePayloadStatus.Full)
                    subtreeRoots.Add(child);
            }
        }

        InvalidateSubtrees(subtreeRoots);
        foreach (ProtoNode node in invalid)
        {
            if (!node.IsGloas)
                continue;
            _payloads.Remove(node.Root);
            _invalidPayloads.Add(node.Root);
            PayloadInvalidated?.Invoke(node.Root, node.Slot);
        }
    }

    /// <summary>
    /// Applies an engine VALID verdict on the payload <paramref name="payloadHash"/> of the chain ending at <paramref name="chainRoot"/>:
    /// the nearest block that carries or builds on that payload, and all its ancestors, become valid.
    /// </summary>
    /// <remarks>
    /// specs/bellatrix/optimistic-sync.md: when a block becomes VALID, all its ancestors become VALID. Every beacon ancestor of a
    /// Gloas block builds on an execution ancestor of the payload that block builds on, so the walk holds across EMPTY and FULL nodes.
    /// </remarks>
    /// <exception cref="ProtoArrayException">An ancestor was invalidated before.</exception>
    public void ValidateExecutionChain(Hash256 chainRoot, Hash256 payloadHash) => ValidateExecutionChainAndGetPayloadRoot(chainRoot, payloadHash);

    /// <summary>Validates the execution chain and returns the Gloas root whose own payload received VALID, if any.</summary>
    internal Hash256? ValidateExecutionChainAndGetPayloadRoot(Hash256 chainRoot, Hash256 payloadHash)
    {
        foreach (ProtoNode node in _protoArray.EnumerateAncestorNodes(chainRoot))
        {
            bool carriesPayload = node.ExecutionBlockHash == payloadHash;
            if (!carriesPayload && (!node.IsGloas || GetParentBlockHash(node.Root) != payloadHash))
                continue;

            if (carriesPayload && _invalidPayloads.Contains(node.Root))
                throw new ProtoArrayException($"Invalid execution payload {node.ExecutionBlockHash} became valid");
            OnValidExecutionPayload(node.Root);
            if (carriesPayload)
            {
                if (!node.IsGloas) return null;
                _validPayloads.Add(node.Root);
                _validPayloadHashes.Add(node.ExecutionBlockHash!);
                return node.Root;
            }
        }

        return null;
    }

    /// <summary>specs/bellatrix/optimistic-sync.md: invalidates the blocks at <paramref name="subtreeRoots"/> and all their descendants, or none.</summary>
    /// <exception cref="ProtoArrayException">One of them is valid or has no execution payload.</exception>
    private void InvalidateSubtrees(HashSet<int> subtreeRoots)
    {
        if (subtreeRoots.Count == 0)
            return;

        IReadOnlyList<ProtoNode> nodes = _protoArray.Nodes;
        int start = int.MaxValue;
        foreach (int index in subtreeRoots)
            start = Math.Min(start, index);

        // specs/bellatrix/optimistic-sync.md: invalidate all descendants; parent-before-child storage permits one pass.
        bool[] invalid = new bool[nodes.Count];
        for (int i = start; i < nodes.Count; i++)
        {
            ProtoNode node = nodes[i];
            if (!subtreeRoots.Contains(i) && !(node.Parent is int parent && invalid[parent]))
                continue;
            if (node.ExecutionStatus is ExecutionStatus.Valid or ExecutionStatus.Irrelevant)
                throw new ProtoArrayException($"Block {node.Root} ({node.ExecutionStatus}) builds on an invalid execution payload");
            invalid[i] = true;
        }

        for (int i = start; i < nodes.Count; i++)
        {
            if (!invalid[i])
                continue;
            ProtoNode node = nodes[i];
            node.ExecutionStatus = ExecutionStatus.Invalid;
            node.BestChild = null;
            node.BestDescendant = null;
            if (node.IsGloas) PayloadInvalidated?.Invoke(node.Root, node.Slot);
        }
    }

    /// <summary>
    /// The spec's <c>get_proposer_head</c> (specs/fulu/fork-choice.md): the block the proposer of
    /// <paramref name="proposalSlot"/> should build on. That is <paramref name="headRoot"/>'s parent when the
    /// late, weakly attested head can safely be re-orged out, or when the head is weak and its proposer
    /// equivocated in the slot before the proposal; <paramref name="headRoot"/> itself otherwise.
    /// </summary>
    /// <remarks>
    /// Refreshes weights via <see cref="GetHead"/>: <c>get_attestation_score</c> must reflect current votes.
    /// Fulu proposer lookahead (EIP-7917) fixes the proposer before the epoch boundary, removing
    /// <c>is_shuffling_stable</c>. Conditions short-circuit as the spec permits.
    /// </remarks>
    /// <exception cref="ForkChoiceException">
    /// <paramref name="headRoot"/> or its parent is unknown to fork choice, the head still holds the proposer
    /// boost (its score has not worn off), a state <c>is_head_weak</c> needs cannot be resolved, or the justified
    /// block has an invalid execution payload.
    /// </exception>
    public Hash256 GetProposerHead(Hash256 headRoot, ulong proposalSlot)
    {
        Hash256 parentRoot = _protoArray.GetParentRoot(headRoot)
            ?? throw new ForkChoiceException($"Block {headRoot} is unknown to fork choice, or has no parent to reorg onto");
        ulong headSlot = _protoArray.GetBlockSlot(headRoot) ?? throw new ForkChoiceException($"Block {headRoot} is unknown to fork choice");
        ulong parentSlot = _protoArray.GetBlockSlot(parentRoot) ?? throw new ForkChoiceException($"Block {parentRoot} is unknown to fork choice");

        if (_store.ProposerBoostRoot == headRoot)
            throw new ForkChoiceException($"Cannot evaluate a proposer reorg for {headRoot}: it still holds the proposer boost");

        GetHead();
        JustifiedBalances justifiedBalances = GetJustifiedBalances(_store.JustifiedCheckpoint);
        bool headWeak = IsHeadWeak(headRoot, headSlot, justifiedBalances);

        bool reorgLateHead = IsHeadLate(headRoot)
            && _protoArray.GetUnrealizedJustifiedCheckpoint(headRoot) == _protoArray.GetUnrealizedJustifiedCheckpoint(parentRoot)
            && IsFinalizationOk(proposalSlot, _store.FinalizedCheckpoint.Epoch, ReorgMaxEpochsSinceFinalization)
            && IsProposingOnTime()
            && IsSingleSlotReorg(parentSlot, headSlot, proposalSlot)
            && headWeak
            && IsParentStrong(parentRoot, justifiedBalances);
        bool reorgEquivocatingHead = headWeak && headSlot + 1 == proposalSlot && IsProposerEquivocation(headRoot);

        return reorgLateHead || reorgEquivocatingHead ? parentRoot : headRoot;
    }

    private bool IsHeadLate(Hash256 headRoot) => !_blockTimeliness.TryGetValue(headRoot, out BlockTimeliness timeliness) || !timeliness.Attestation;

    private bool IsProposingOnTime()
    {
        ulong slotDurationMs = _spec.SecondsPerSlot * 1000;
        ulong timeIntoSlotMs = (TimeMilliseconds - GenesisTime * 1000) % slotDurationMs;
        return timeIntoSlotMs <= _spec.GetSlotComponentMilliseconds(GloasTiming.ProposerReorgCutoffBps);
    }

    /// <summary>Tests head weakness using boost-free attestation score plus unfiltered justified balances of equivocators. The supplied balances zero slashed validators, so they cannot supply the latter. Valid only immediately after GetHead.</summary>
    private bool IsHeadWeak(Hash256 headRoot, ulong headSlot, JustifiedBalances justifiedBalances)
    {
        ulong headWeight = GetAttestationScore(headRoot, justifiedBalances);
        // With no equivocators the committee term is zero, so the head state is not needed.
        if (_equivocatingIndices.Count != 0)
        {
            Validator[] justifiedValidators = ValidatorsOf(GetCheckpointState(_store.JustifiedCheckpoint));
            ulong headEpoch = BeaconStateAccessors.ComputeEpochAtSlot(headSlot);
            CommitteeCache committees = GetBlockState(headRoot) switch
            {
                ForkedBeaconState.OfFulu fulu => _committees.GetOrBuild(fulu.State, headEpoch),
                ForkedBeaconState.OfGloas gloas => _committees.GetOrBuild(gloas.State, headEpoch),
                ForkedBeaconState state => throw new NotSupportedException($"Unhandled block state {state.GetType().Name}"),
            };

            for (int index = 0; index < committees.CommitteesPerSlot; index++)
            {
                foreach (int member in committees.GetBeaconCommittee(headSlot, index))
                {
                    if (!_equivocatingIndices.Contains((ulong)member)) continue;
                    if (member >= justifiedValidators.Length)
                        throw new ForkChoiceException($"Equivocating validator {member} in the committees of slot {headSlot} is not in the justified state");
                    headWeight = checked(headWeight + justifiedValidators[member].EffectiveBalance);
                }
            }
        }

        return headWeight < _protoArray.CalculateCommitteeFraction(justifiedBalances, ReorgHeadWeightThresholdPercent);
    }

    private bool IsParentStrong(Hash256 parentRoot, JustifiedBalances justifiedBalances) =>
        GetAttestationScore(parentRoot, justifiedBalances) > _protoArray.CalculateCommitteeFraction(justifiedBalances, ReorgParentWeightThresholdPercent);

    /// <summary>Reads boost-free weight using the same balances as the preceding GetHead. Subtract only boost actually applied along the valid boosted ancestry.</summary>
    private ulong GetAttestationScore(Hash256 root, JustifiedBalances justifiedBalances)
    {
        ulong weight = _protoArray.GetWeight(root) ?? throw new ForkChoiceException($"Block {root} is unknown to fork choice");
        Hash256 boostRoot = _store.ProposerBoostRoot;
        if (boostRoot == Hash256.Zero || _protoArray.GetBlockExecutionStatus(boostRoot) == ExecutionStatus.Invalid)
            return weight;

        ulong slot = _protoArray.GetBlockSlot(root)!.Value;
        return _protoArray.GetAncestor(boostRoot, slot) == root
            ? checked(weight - _protoArray.CalculateCommitteeFraction(justifiedBalances, ProtoArrayForkChoice.DefaultProposerScoreBoostPercent))
            : weight;
    }

    /// <summary>The spec's <c>is_proposer_equivocation</c>: whether another block in the store has the same slot and proposer as <paramref name="root"/>.</summary>
    internal bool IsProposerEquivocation(Hash256 root)
    {
        if (!_blockProposers.TryGetValue(root, out BlockProposer proposer))
            return false;

        return _proposalCounts[proposer].Total > 1;
    }

    /// <summary>
    /// The spec's <c>is_finalization_ok</c>: whether finality at <paramref name="slot"/> permits a proposer reorg.
    /// If <paramref name="finalizedEpoch"/> exceeds the slot's epoch, ulong underflow fails closed.
    /// </summary>
    public static bool IsFinalizationOk(ulong slot, ulong finalizedEpoch, ulong reorgMaxEpochsSinceFinalization) =>
        BeaconStateAccessors.ComputeEpochAtSlot(slot) - finalizedEpoch <= reorgMaxEpochsSinceFinalization;

    /// <summary>The spec's single-slot-reorg guard: the parent must directly precede the head, and the head must directly precede the proposal slot.</summary>
    public static bool IsSingleSlotReorg(ulong parentSlot, ulong headSlot, ulong proposalSlot) =>
        parentSlot + 1 == headSlot && headSlot + 1 == proposalSlot;

    private Hash256 GetCheckpointBlock(Hash256 root, ulong epoch) =>
        (epoch == _store.FinalizedCheckpoint.Epoch ? GetFinalizedCheckpointBlock(root)
            : _protoArray.GetAncestor(root, BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch))) ?? ResolveMissingCheckpointBlock(root, epoch);

    /// <summary>The block's ancestor at the finalized checkpoint, including the trusted startup anchor.</summary>
    /// <remarks>Paths are cached until finality or pruning changes. Extending a checked path takes constant time; a cold path takes time linear in its uncached ancestors.</remarks>
    internal Hash256? GetFinalizedCheckpointBlock(Hash256 root)
    {
        CheckpointRef finalized = _store.FinalizedCheckpoint;
        if (_ancestryCheckpoint != finalized)
        {
            _finalizedAncestors.Clear();
            _ancestryCheckpoint = finalized;
        }

        if (!_protoArray.ContainsBlock(root)) return null;

        ulong finalizedSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(finalized.Epoch);
        Hash256 current = root;
        Hash256? ancestor;
        while (!_finalizedAncestors.TryGetValue(current, out ancestor))
        {
            if (_protoArray.GetBlockSlot(current) <= finalizedSlot)
            {
                ancestor = current;
                break;
            }

            if (_protoArray.GetParentRoot(current) is not { } parent)
            {
                // A mid-epoch startup anchor has no retained ancestor at its checkpoint's start slot.
                ancestor = finalized == _bootstrapCheckpoint && current == finalized.Root ? current : null;
                break;
            }

            current = parent;
        }

        Hash256 stop = current;
        current = root;
        while (_finalizedAncestors.TryAdd(current, ancestor) && current != stop)
        {
            current = _protoArray.GetParentRoot(current)!;
        }

        return ancestor;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Hash256 ResolveMissingCheckpointBlock(Hash256 root, ulong epoch)
    {
        if (epoch == _bootstrapCheckpoint.Epoch && IsBootstrapCheckpointDescendant(root, _bootstrapCheckpoint))
            return _bootstrapCheckpoint.Root;
        throw new ForkChoiceException($"Block {root} is unknown to fork choice");
    }

    /// <summary>Recognizes the trusted startup checkpoint while its epoch start precedes the retained block tree.</summary>
    internal bool IsBootstrapCheckpointDescendant(Hash256 root, CheckpointRef checkpoint) =>
        checkpoint == _bootstrapCheckpoint && _store.FinalizedCheckpoint == _bootstrapCheckpoint
        && _protoArray.GetBlockSlot(checkpoint.Root) is ulong slot
        && slot > BeaconStateAccessors.ComputeStartSlotAtEpoch(checkpoint.Epoch)
        && _protoArray.IsDescendant(checkpoint.Root, root);

    /// <summary>Resolves block post-state by its slot's fork, never offering a Gloas root to a Fulu provider.</summary>
    /// <exception cref="ForkChoiceException">The block is unknown, has no state, or is a Gloas block and this runner has no <see cref="IGloasBlockStateProvider"/>.</exception>
    private ForkedBeaconState GetBlockState(Hash256 blockRoot)
    {
        ulong slot = _protoArray.GetBlockSlot(blockRoot) ?? throw new ForkChoiceException($"Block {blockRoot} is unknown to fork choice");
        if (!_spec.IsGloasSlot(slot))
        {
            return new ForkedBeaconState.OfFulu(_stateProvider.GetBlockState(blockRoot)
                ?? throw new ForkChoiceException($"No state for the block {blockRoot}"));
        }

        IGloasBlockStateProvider provider = _gloasStateProvider
            ?? throw new ForkChoiceException($"Block {blockRoot} at slot {slot} is a Gloas block, but no {nameof(IGloasBlockStateProvider)} was supplied");
        return new ForkedBeaconState.OfGloas(provider.GetGloasBlockState(blockRoot)
            ?? throw new ForkChoiceException($"No state for the Gloas block {blockRoot}"));
    }

    /// <summary>The spec's <c>store_target_checkpoint_state</c>: the checkpoint's block state advanced to the checkpoint epoch start, cached.</summary>
    /// <remarks>
    /// A checkpoint at or after <see cref="BeaconChainSpec.GloasForkEpoch"/> may name a Fulu block after skipped slots.
    /// Its state advances to the fork boundary, upgrades, then uses Gloas slot processing, as in
    /// <see cref="ForkedStateTransition"/>. The block state is never mutated.
    /// </remarks>
    /// <exception cref="ForkChoiceException">The checkpoint block's state cannot be resolved; see <see cref="GetBlockState"/>.</exception>
    internal ForkedBeaconState GetCheckpointState(CheckpointRef checkpoint, bool requireHeld = false)
    {
        if (_checkpointStates.TryGetValue(checkpoint, out ForkedBeaconState? cached))
            return cached;

        ForkedBeaconState state = ComputeCheckpointState(checkpoint, requireHeld);
        _checkpointStates[checkpoint] = state;
        return state;
    }

    /// <summary>
    /// The target state a gossip aggregate is checked against: <paramref name="held"/> or the head's own target state when either has the
    /// head's shuffling, or, for a target of another shuffling, <paramref name="held"/> or <c>null</c> once the aggregate authenticated with
    /// that head state, so the caller builds its own.
    /// </summary>
    /// <remarks>
    /// specs/phase0/fork-choice.md on_attestation reads only the committees, the signing domain and the registry size from
    /// <c>store_target_checkpoint_state</c>. The committees and the fork of a target epoch are fixed by its shuffling decision
    /// block (<see cref="BeaconStateAccessors.GetShufflingDecisionRoot(BeaconStateFulu, ulong)"/>), and every index the vote names
    /// comes from those committees, so the head target's state stands in for every target with the same decision block.
    /// p2p-interface.md validate_beacon_aggregate_and_proof_gossip reads the committees, the domain and the keys from
    /// <c>store.block_states[get_head(store).root]</c>, so an aggregate of another shuffling is authenticated with the head target's
    /// state first, even when a state of its target is held; only then does it cost a state of its own, at most one per aggregator and
    /// <see cref="MaxOffHeadBuildsPerEpoch"/> per epoch.
    /// An ancestor of the head before its decision block lacks the RANDAO reveals of the blocks up to that block, so its committees
    /// are another shuffling's and a vote for it is ignored without a build.
    /// </remarks>
    /// <exception cref="ForkChoiceException">The target is such an ancestor, the aggregate does not authenticate with the head state, or the builds for other shufflings are spent.</exception>
    /// <param name="held">A state held for the target's shuffling, which stands in for the head's only when the shuffling is the head's.</param>
    /// <param name="verifiedIndices">The attesting indices whose aggregate signature verified against the returned state, or <c>null</c> for another shuffling.</param>
    private ForkedBeaconState? GetGossipTargetState(CheckpointRef target, ForkedBeaconState? held, AttestationData data, BitArray aggregationBits, BitArray committeeBits, BlsSignature signature, AggregatorProof proof, out ulong[]? verifiedIndices)
    {
        verifiedIndices = null;
        Hash256 head = _lastHeadRoot ?? throw new ForkChoiceException("No cached head for gossip validation");
        CheckpointRef headTarget = new(target.Epoch, GetCheckpointBlock(head, target.Epoch));
        ShufflingKey? headKey = GetShufflingKey(headTarget);
        bool sameShuffling = target == headTarget || HasShufflingOf(head, target);
        if (!sameShuffling && _protoArray.IsDescendant(target.Root, head))
            throw new ForkChoiceException($"Aggregate target {target} is an ancestor of the head with another shuffling than the head's target {headTarget}");

        ForkedBeaconState headState = (sameShuffling ? held : null) ?? HeldVoteState(headTarget, headKey) ?? GetCheckpointState(headTarget, requireHeld: true);
        ulong[] headIndices = AttestingIndices(headState, target.Epoch, data, aggregationBits, committeeBits, signature, rejectGossip: true);
        VerifyAggregator(headState, target.Epoch, data.Slot, committeeBits, proof, new IndexedVote(headIndices, data, signature));
        if (sameShuffling)
        {
            verifiedIndices = headIndices;
            return headState;
        }
        if (held is not null)
            return held;

        ulong epoch = _store.CurrentEpoch;
        if (epoch != _offHeadBuildEpoch)
        {
            _offHeadBuildEpoch = epoch;
            _offHeadBuilds = 0;
            _offHeadAggregators.Clear();
        }

        if (_offHeadBuilds == MaxOffHeadBuildsPerEpoch || !_offHeadAggregators.Add((target.Epoch, proof.AggregatorIndex)))
            throw new ForkChoiceException($"Aggregate target {target} has another shuffling than the head's target {headTarget}, and this epoch's builds for those are spent");

        _offHeadBuilds++;
        return null;
    }

    private ulong[] AttestingIndices(ForkedBeaconState state, ulong targetEpoch, AttestationData data, BitArray aggregationBits, BitArray committeeBits, BlsSignature signature, bool rejectGossip = false)
    {
        CommitteeCache committees = state switch
        {
            ForkedBeaconState.OfFulu fulu => _committees.GetOrBuild(fulu.State, targetEpoch),
            ForkedBeaconState.OfGloas gloas => _committees.GetOrBuild(gloas.State, targetEpoch),
            _ => throw new NotSupportedException($"Unhandled checkpoint state {state.GetType().Name}"),
        };
        try
        {
            return state switch
            {
                ForkedBeaconState.OfFulu fulu => fulu.State.GetAttestingIndices(
                    new Attestation { AggregationBits = aggregationBits, Data = data, Signature = signature, CommitteeBits = committeeBits }, committees),
                ForkedBeaconState.OfGloas gloas => gloas.State.GetAttestingIndices(
                    new AttestationGloas { AggregationBits = aggregationBits, Data = data, Signature = signature, CommitteeBits = committeeBits }, committees),
                _ => throw new NotSupportedException($"Unhandled checkpoint state {state.GetType().Name}"),
            };
        }
        catch (BeaconStateException e)
        {
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The committee index is within the expected range"; "[REJECT] The number of aggregation bits matches the committee size".
            throw new ForkChoiceException(e.Message) { RejectGossip = rejectGossip };
        }
    }

    private ForkedBeaconState? HeldVoteState(CheckpointRef target, ShufflingKey? key)
    {
        if (_checkpointStates.TryGetValue(target, out ForkedBeaconState? cached))
            return cached;

        int index = key is { } shuffling ? _voteStates.FindIndex(entry => entry.Key == shuffling) : -1;
        if (index < 0)
            return null;

        (ShufflingKey Key, ForkedBeaconState State) entry = _voteStates[index];
        _voteStates.RemoveAt(index);
        _voteStates.Add(entry);
        return entry.State;
    }

    /// <summary>
    /// The state a body vote of <paramref name="includingBlock"/> is checked against (<c>null</c> to build the target's), whether its signature
    /// still needs verifying, and whether that state is the including block's own post-state rather than a checkpoint state.
    /// </summary>
    /// <remarks>
    /// For a target with the block's shuffling the block's post-state gives the same <c>get_indexed_attestation</c> as the target checkpoint
    /// state (specs/phase0/beacon-chain.md): <c>get_beacon_committee</c> reads <c>get_seed</c>, the RANDAO mix of epoch
    /// <c>target - MIN_SEED_LOOKAHEAD - 1</c>, final at the decision slot both chains share, and <c>get_active_validator_indices</c>, whose
    /// activation and exit epochs are set <c>MAX_SEED_LOOKAHEAD + 1</c> or more epochs ahead (<c>compute_activation_exit_epoch</c>), so fixed
    /// for the target epoch in every state of that chain past the decision slot. <c>process_attestation</c> puts the target epoch at the
    /// block's current or previous one, whose committees the block's state holds.
    /// </remarks>
    /// <returns><c>null</c> for a target of another shuffling with no held state once <see cref="MaxOtherShufflingBodyBuildsPerEpoch"/> are spent, when <paramref name="budgeted"/>.</returns>
    private (ForkedBeaconState? State, bool VerifySignature, bool FromIncludingBlock)? BodyVoteState(CheckpointRef target, ForkedBeaconState? held, Hash256 includingBlock, bool budgeted)
    {
        // A block fork choice refused vouches for nothing: its votes take the spec's own path, signature included.
        if (_protoArray.GetBlockSlot(includingBlock) is not ulong blockSlot)
            return (held, true, false);

        if (HasShufflingOf(includingBlock, target))
        {
            return held is null && _lastBlock is { } last && last.Root == includingBlock
                ? (last.State, false, true)
                : (held, false, false);
        }

        if (held is null && budgeted)
        {
            // Only a later epoch renews the budget, so blocks arriving out of epoch order cannot renew it again and again.
            ulong blockEpoch = BeaconStateAccessors.ComputeEpochAtSlot(blockSlot);
            if (blockEpoch > _otherShufflingBodyBuildEpoch)
            {
                _otherShufflingBodyBuildEpoch = blockEpoch;
                _otherShufflingBodyBuilds = 0;
            }

            if (_otherShufflingBodyBuilds == MaxOtherShufflingBodyBuildsPerEpoch)
                return null;
            _otherShufflingBodyBuilds++;
        }

        return (held, true, false);
    }

    /// <summary>The body votes waiting for <see cref="OnTick"/> to build their target state.</summary>
    internal int DeferredBodyVoteCount => _deferredBodyVotes.Count;

    private void DeferBodyVote(DeferredBodyVote vote)
    {
        if (_deferredBodyVotes.Count == MaxDeferredBodyVotes)
        {
            DeferredBodyVote dropped = _deferredBodyVotes.Dequeue();
            Metrics.BeaconChainForkChoiceRejections.Increment(BodyAttestationDeferredDropped);
            if (_logger.IsDebug) _logger.Debug($"Dropped the oldest of {MaxDeferredBodyVotes} body votes waiting for a target state build, for target {CheckpointRef.From(dropped.Data.Target!)}");
        }

        _deferredBodyVotes.Enqueue(vote);
    }

    /// <summary>Applies held deferred votes and builds at most one target state per slot. Later votes replace only older target epochs, so delayed application can change which same-epoch vote wins; pruned or invalid votes are dropped.</summary>
    private void ApplyDeferredBodyVotes()
    {
        for (int pending = _deferredBodyVotes.Count; pending > 0; pending--)
        {
            DeferredBodyVote vote = _deferredBodyVotes.Dequeue();
            CheckpointRef target = CheckpointRef.From(vote.Data.Target!);
            if (HeldVoteState(target, GetShufflingKey(target)) is null)
            {
                if (_deferredBuildSlot == _store.CurrentSlot)
                {
                    _deferredBodyVotes.Enqueue(vote);
                    continue;
                }

                _deferredBuildSlot = _store.CurrentSlot;
            }

            try
            {
                OnAttestation(vote.Data, vote.AggregationBits, vote.CommitteeBits, vote.Signature, isFromBlock: true, verifySignature: true, vote.GloasContainer,
                    includingBlock: vote.IncludingBlock, deferred: true);
            }
            catch (Exception e) when (e is ForkChoiceException or BeaconStateException)
            {
                Metrics.BeaconChainForkChoiceRejections.Increment(BodyAttestationRejected);
            }
        }
    }

    /// <summary>Checks the shuffling decision shared by the target and including block; only then do transition-verified bits identify the same validators. The first two epochs share the slot-0 decision.</summary>
    private bool HasShufflingOf(Hash256 blockRoot, CheckpointRef target) =>
        target.Epoch <= Presets.MinSeedLookahead
        || (GetShufflingKey(target) is { } key && key == GetShufflingKey(new CheckpointRef(target.Epoch, blockRoot)));

    private ShufflingKey? GetShufflingKey(CheckpointRef target)
    {
        if (target.Epoch <= Presets.MinSeedLookahead)
            return null;

        ulong decisionSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(target.Epoch - Presets.MinSeedLookahead) - 1;
        Hash256? treeRoot = null;
        foreach (ProtoNode node in _protoArray.EnumerateAncestorNodes(target.Root))
        {
            if (node.Slot <= decisionSlot)
                return new ShufflingKey(target.Epoch, node.Root, BelowTreeRoot: false);
            treeRoot = node.Root;
        }

        return treeRoot is null ? null : new ShufflingKey(target.Epoch, treeRoot, BelowTreeRoot: true);
    }

    private void RegisterVoteState(ShufflingKey? key, ForkedBeaconState state)
    {
        if (key is not { } shuffling || shuffling.Epoch + 1 < _store.CurrentEpoch)
            return;

        int held = _voteStates.FindIndex(entry => entry.Key == shuffling);
        if (held >= 0)
        {
            (ShufflingKey Key, ForkedBeaconState State) entry = _voteStates[held];
            _voteStates.RemoveAt(held);
            _voteStates.Add(entry);
            return;
        }

        Hash256 decisionRoot = state switch
        {
            ForkedBeaconState.OfFulu fulu => fulu.State.GetShufflingDecisionRoot(shuffling.Epoch),
            ForkedBeaconState.OfGloas gloas => gloas.State.GetShufflingDecisionRoot(shuffling.Epoch),
            _ => throw new NotSupportedException($"Unhandled checkpoint state {state.GetType().Name}"),
        };
        // The walk and the state's own block roots must name the same block, or the state stands in for no other target.
        if (!shuffling.BelowTreeRoot && decisionRoot != shuffling.Root)
            return;

        if (_voteStates.Count == MaxVoteStates)
            _voteStates.RemoveAt(0);
        _voteStates.Add((shuffling, state));
    }

    private void PruneVoteStates()
    {
        ulong currentEpoch = _store.CurrentEpoch;
        _voteStates.RemoveAll(entry => entry.Key.Epoch + 1 < currentEpoch);
    }

    private ForkedBeaconState ComputeCheckpointState(CheckpointRef checkpoint, bool requireHeld = false)
    {
        ulong blockSlot = _protoArray.GetBlockSlot(checkpoint.Root) ?? throw new ForkChoiceException($"Block {checkpoint.Root} is unknown to fork choice");
        ulong startSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(checkpoint.Epoch);
        if (blockSlot >= startSlot)
            return requireHeld ? GetHeldBlockState(checkpoint.Root) : GetBlockState(checkpoint.Root);

        // Only a copy is asked for, so a Fulu block state that has to be regenerated is not held for this.
        ForkedBeaconState state = AdvanceCopy(checkpoint.Root, blockSlot, startSlot, _spec.ForkAtEpoch(checkpoint.Epoch), requireHeld);
        // The epoch transitions above can apply pending deposits and grow the registry.
        ExtendPubkeys(ValidatorsOf(state));
        return state;
    }

    /// <summary>A mutable copy of the post-state of <paramref name="blockRoot"/> advanced to <paramref name="targetSlot"/>, crossing into <paramref name="targetFork"/> on the way when needed.</summary>
    private ForkedBeaconState AdvanceCopy(Hash256 blockRoot, ulong blockSlot, ulong targetSlot, BeaconFork targetFork, bool requireHeld = false)
    {
        Hash256 blockStateRoot = _protoArray.Nodes[_protoArray.IndexOf(blockRoot) ?? throw new ForkChoiceException($"Block {blockRoot} is unknown to fork choice")].StateRoot;
        EpochCache cache = new(_committees) { Hasher = new KnownSlotRoots(blockSlot, KnownAdvanceRoots(blockRoot, blockStateRoot, blockSlot, targetSlot), CheckpointStateHasher()) };
        ForkedBeaconState state = _spec.IsGloasSlot(blockSlot)
            ? new ForkedBeaconState.OfGloas(((ForkedBeaconState.OfGloas)GetBlockState(blockRoot)).State.Clone())
            : new ForkedBeaconState.OfFulu(requireHeld
                ? ((ForkedBeaconState.OfFulu)GetHeldBlockState(blockRoot)).State.Clone()
                : _stateProvider.CopyBlockState(blockRoot) ?? throw new ForkChoiceException($"No state for the block {blockRoot}"));

        state = ForkedStateTransition.CrossBoundaryIfNeeded(state, targetFork, _spec, cache);
        switch (state)
        {
            // An anchor state can already be at the epoch start its earlier block opens.
            case ForkedBeaconState.OfFulu fulu when fulu.Slot < targetSlot:
                SlotProcessing.ProcessSlots(fulu.State, targetSlot, cache);
                break;
            // The crossing stops at the boundary slot, which may already be the target.
            case ForkedBeaconState.OfGloas gloas when gloas.Slot < targetSlot:
                GloasSlotProcessing.ProcessSlots(gloas.State, targetSlot, cache);
                break;
        }

        return state;
    }

    /// <summary>
    /// Known <c>process_slot</c> roots from <paramref name="blockSlot"/> towards <paramref name="targetSlot"/>:
    /// <paramref name="blockRoot"/>'s <c>state_root</c> and later roots from the last registered post-state's matching advance.
    /// </summary>
    /// <remarks>
    /// specs/phase0/beacon-chain.md <c>state_transition</c> commits to <c>store.block_states[root]</c>;
    /// the anchor commitment is checked at construction. <c>process_slot</c> writes state and block roots
    /// for each departed slot. <c>block_roots</c> equal to <paramref name="blockRoot"/> throughout prove no intervening
    /// block, so the recorded <c>state_roots</c> match the states this advance hashes.
    /// </remarks>
    private Hash256[] KnownAdvanceRoots(Hash256 blockRoot, Hash256 blockStateRoot, ulong blockSlot, ulong targetSlot)
    {
        (ulong slot, Hash256[]? blockRoots, Hash256[]? stateRoots) = _lastBlock?.State switch
        {
            ForkedBeaconState.OfFulu fulu => (fulu.State.Slot, fulu.State.BlockRoots, fulu.State.StateRoots),
            ForkedBeaconState.OfGloas gloas => (gloas.State.Slot, gloas.State.BlockRoots, gloas.State.StateRoots),
            _ => (0UL, null, null),
        };
        // block_roots and state_roots hold the last SLOTS_PER_HISTORICAL_ROOT slots before the state's own.
        if (blockRoots is null || stateRoots is null || slot < targetSlot || slot - blockSlot > Presets.SlotsPerHistoricalRoot)
            return [blockStateRoot];

        Hash256[] roots = new Hash256[targetSlot - blockSlot];
        for (ulong i = blockSlot; i < targetSlot; i++)
        {
            int index = (int)(i % Presets.SlotsPerHistoricalRoot);
            if (blockRoots[index] != blockRoot)
                return [blockStateRoot];
            roots[i - blockSlot] = stateRoots[index];
        }

        return roots;
    }

    /// <summary>Answers each <c>process_slot</c> root of a checkpoint advance from <paramref name="roots"/>, which start at <paramref name="firstSlot"/>, and hashes every later slot with <paramref name="next"/>.</summary>
    /// <remarks><c>process_slot</c> hashes the state before it moves the slot on, so the state's own slot names the root it asks for.</remarks>
    private sealed class KnownSlotRoots(ulong firstSlot, Hash256[] roots, IBeaconStateHasher next) : IBeaconStateHasher
    {
        public Hash256 HashTreeRoot(BeaconStateFulu state) => Known(state.Slot) ?? next.HashTreeRoot(state);
        public Hash256 HashTreeRoot(BeaconStateGloas state) => Known(state.Slot) ?? next.HashTreeRoot(state);
        private Hash256? Known(ulong slot) => slot >= firstSlot && slot - firstSlot < (ulong)roots.Length ? roots[slot - firstSlot] : null;
    }

    private static Validator[] ValidatorsOf(ForkedBeaconState state) => state switch
    {
        ForkedBeaconState.OfFulu fulu => fulu.State.ValidatorBuffer!.Items,
        ForkedBeaconState.OfGloas gloas => gloas.State.ValidatorBuffer!.Items,
        _ => throw new NotSupportedException($"Unhandled state {state.GetType().Name}"),
    };

    private JustifiedBalances GetJustifiedBalances(CheckpointRef justified)
    {
        if (_justifiedBalances.TryGetValue(justified, out JustifiedBalances? cached))
            return cached;

        ForkedBeaconState state = GetCheckpointState(justified);
        ulong epoch = BeaconStateAccessors.ComputeEpochAtSlot(state.Slot);
        Validator[] validators = ValidatorsOf(state);
        ulong[] effectiveBalances = new ulong[validators.Length];
        ulong unslashedActiveBalance = 0;
        for (int i = 0; i < validators.Length; i++)
        {
            Validator validator = validators[i];
            if (!validator.IsActiveValidator(epoch) || validator.Slashed)
                continue;

            effectiveBalances[i] = validator.EffectiveBalance;
            unslashedActiveBalance = checked(unslashedActiveBalance + validator.EffectiveBalance);
        }

        // calculate_committee_fraction takes get_total_balance of the unslashed active validators, floored at EFFECTIVE_BALANCE_INCREMENT (specs/phase0/fork-choice.md).
        JustifiedBalances balances = new(effectiveBalances, Math.Max(Presets.EffectiveBalanceIncrement, unslashedActiveBalance));
        _justifiedBalances[justified] = balances;
        return balances;
    }

    private void DequeueAttestations()
    {
        int retained = 0;
        for (int i = 0; i < _queuedAttestations.Count; i++)
        {
            QueuedAttestation queued = _queuedAttestations[i];
            if (queued.Slot < _store.CurrentSlot)
            {
                ApplyVotes(queued.AttestingIndices, queued.BlockRoot, queued.Slot, queued.TargetEpoch, queued.PayloadPresent);
            }
            else
            {
                _queuedAttestations[retained++] = queued;
            }
        }
        _queuedAttestations.RemoveRange(retained, _queuedAttestations.Count - retained);
    }

    private void ApplyVotes(ulong[] attestingIndices, Hash256 blockRoot, ulong slot, ulong targetEpoch, bool? payloadPresent)
    {
        foreach (ulong index in attestingIndices)
        {
            if (!_equivocatingIndices.Contains(index))
                _protoArray.ProcessAttestation(index, blockRoot, slot, targetEpoch, payloadPresent);
        }
    }

    private void ExtendPubkeys(Validator[] validators)
    {
        if (validators.Length > _pubkeys.Count)
            _pubkeys.Extend(validators, _pubkeys.Count);
    }
}
