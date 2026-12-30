// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Hashing;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Attributes;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.Sync;

/// <summary>Applies state transitions, proto-array fork choice, engine newPayload and persistence.</summary>
/// <remarks>
/// A live Fulu state follows the canonical lineage with one <see cref="CachedBeaconStateHasher"/> in its <see cref="EpochCache"/>.
/// Branch clones use fresh balance caches and share the incremental hasher; reorg adoption uses the retained post-state and fresh cached hasher.
/// Live blocks and trusted persisted replays apply to clones to protect lineage from partial mutation.
/// Gloas always clones its parent's post-state, carrying Fulu parents across the fork on that clone, and retains frozen results
/// for fork choice and envelope verification. A child of the last Gloas block reuses its CachedBeaconStateHasher with envelope root checks;
/// branches share the hasher with fresh balance caches. Retain each epoch's last block and the next epoch's first in <see cref="PostStateCache"/> for checkpoints despite skipped first slots.
/// Not thread-safe: callers must use the orchestrator's import worker.
/// </remarks>
public sealed class BlockImporter : IBlockImporter
{
    private static readonly StringLabel BodyAttestationRejected = new("body_attestation");
    private static readonly StringLabel BodyAttesterSlashingRejected = new("body_attester_slashing");
    private static readonly StringLabel GossipAggregateRejected = new("gossip_aggregate");
    private static readonly StringLabel GossipAttestationRejected = new("gossip_attestation");
    private static readonly StringLabel GossipAttesterSlashingRejected = new("gossip_attester_slashing");
    private static readonly StringLabel GossipPayloadAttestationRejected = new("gossip_payload_attestation");

    private const int MaxDeferredBlocks = 256;

    private const int MaxUntrustedRegenerationsPerSlot = 2;

    private const int MaxByRootRegenerationsPerSlot = 2;

    private readonly BeaconChainSpec _spec;
    private readonly BeaconChainStore _store;
    private readonly PubkeyCache _pubkeys;
    private readonly ValidatorPubkeyIndex _requestRegistry = new();
    private readonly IEngineDriver _engine;
    private readonly IBeaconChainConfig _config;
    private readonly SlotClock _clock;
    private readonly ILogger _logger;

    private readonly IDataAvailabilityRule _availability;
    internal Func<SignedBeaconBlock, DataColumnSidecar[]>? RecoverLocalColumns { get; init; }
    internal Action<Hash256, DataColumnSidecar[]>? PublishLocalColumns { get; init; }
    private PreparedSlot? _preparedSlot;
    private sealed record PreparedSlot(Hash256 Parent, BeaconStateFulu Original, BeaconStateFulu State, EpochCache Cache);
    private EarlyFuluBlock? _earlyFuluBlock;
    private sealed record EarlyFuluBlock(Hash256 Root, BlsSignature Signature, BeaconStateFulu Parent,
        BeaconStateFulu State, EpochCache Cache, DataColumnSidecar[] LocalColumns);

    internal void PrepareNextSlot(Hash256 headRoot, ulong nextSlot)
    {
        if (_spec.IsGloasSlot(nextSlot))
        {
            _preparedSlot = null;
            return;
        }
        if (_runner.GetBlockSlot(headRoot) is not { } headSlot || headSlot >= nextSlot || nextSlot - headSlot > 2) return;
        if (_preparedSlot is { } held && held.Parent == headRoot && held.State.Slot == nextSlot) return;
        if (_states.GetHeldBlockState(headRoot) is not { } parent) return;
        BeaconStateFulu copy = parent.CloneForImport(_lineageCache.Hasher, headRoot);
        EpochCache cache = headRoot == _states.LineageRoot ? _lineageCache.ForSpeculativeImport() : new EpochCache(_committees) { Hasher = _lineageCache.Hasher };
        cache.SigningSpec = _spec;
        SlotProcessing.ProcessSlots(copy, nextSlot, cache);
        _preparedSlot = new(headRoot, parent, copy, cache);
    }

    /// <summary>A private copy of the post-state of <paramref name="headRoot"/> processed to <paramref name="slot"/>, to build a block of that slot on, with the epoch cache its transition must use.</summary>
    /// <returns><c>null</c> when the post-state of <paramref name="headRoot"/> is not held.</returns>
    /// <remarks>
    /// Copies the slot <see cref="PrepareNextSlot"/> prepared, which stays for the import of the block built on it. The cache shares the
    /// lineage hasher, which stays correct for any state it hashes and only costs the next import a full diff.
    /// </remarks>
    public (BeaconStateFulu State, EpochCache Cache)? AdvanceForProposal(Hash256 headRoot, ulong slot)
    {
        PrepareNextSlot(headRoot, slot);
        if (_preparedSlot is { } prepared && prepared.Parent == headRoot && prepared.State.Slot == slot)
            return (prepared.State.Clone(), prepared.Cache.ForSpeculativeImport());
        if (_states.GetHeldBlockState(headRoot) is not { } parent) return null;
        BeaconStateFulu copy = parent.Clone();
        EpochCache cache = new() { Hasher = _lineageCache.Hasher, SigningSpec = _spec };
        SlotProcessing.ProcessSlots(copy, slot, cache);
        return (copy, cache);
    }

    /// <summary><see cref="AdvanceForProposal"/> for a Gloas slot, upgrading a pre-Gloas head at the fork.</summary>
    /// <returns><c>null</c> when the post-state of <paramref name="headRoot"/> is not held.</returns>
    public (BeaconStateGloas State, EpochCache Cache)? AdvanceForGloasProposal(Hash256 headRoot, ulong slot)
    {
        ForkedBeaconState parent;
        if (_states.GetGloasBlockState(headRoot) is { } gloas) parent = new ForkedBeaconState.OfGloas(gloas.Clone());
        else if (_states.GetHeldBlockState(headRoot) is { } fulu) parent = new ForkedBeaconState.OfFulu(fulu.Clone());
        else return null;

        EpochCache cache = new(_committees) { Hasher = _gloasLineageCache.Hasher, SigningSpec = _spec };
        BeaconStateGloas state = ((ForkedBeaconState.OfGloas)ForkedStateTransition.CrossBoundaryIfNeeded(parent, BeaconFork.Gloas, _spec, cache)).State;
        // The upgrade already leaves the state at the fork's first slot.
        if (state.Slot < slot) GloasSlotProcessing.ProcessSlots(state, slot, cache);
        return (state, cache);
    }

    /// <summary>Whether a block of <paramref name="slot"/> on <paramref name="head"/> builds on the head's own payload (<see cref="ForkChoiceRunner.ShouldBuildOnFull"/>).</summary>
    public bool ShouldBuildOnFull(HeadView head, ulong slot) =>
        _runner.ShouldBuildOnFull(new ForkChoiceNode(head.HeadRoot, head.HeadPayloadFull ? ForkChoicePayloadStatus.Full : ForkChoicePayloadStatus.Empty), slot);

    private PreparedSlot? TakePreparedSlot(Hash256 parentRoot, ulong slot, BeaconStateFulu original)
    {
        PreparedSlot? prepared = _preparedSlot;
        _preparedSlot = null;
        return prepared is not null && prepared.Parent == parentRoot && prepared.State.Slot == slot && ReferenceEquals(prepared.Original, original) ? prepared : null;
    }

    private readonly PostStateCache _states;
    private readonly ForkChoiceRunner _runner;
    private readonly ExecutionPayloadEnvelopeImporter _envelopes;
    private readonly ForkChoiceSnapshotHolder? _forkChoiceSnapshots;
    private readonly ProposerLookaheadHolder? _proposerLookaheads;
    private readonly FailedBlockRoots? _failedBlocks;

    private readonly Dictionary<Hash256, ulong> _unfinalized = [];

    /// <summary>Tracks ParentPayloadUnverified blocks by root and their nearest held ancestor that verified the proposer.
    /// Bounded by <see cref="MaxDeferredBlocks"/> and pruned at finalization.</summary>
    private readonly Dictionary<Hash256, DeferredBlock> _deferred = [];

    private readonly CommitteeCacheLru _committees;
    private EpochCache _lineageCache;

    private bool _lineageBlockStartsEpoch = true;

    /// <summary>Null until the first index update, so a restart reconciles the index even when the head is still the anchor.</summary>
    private Hash256? _canonicalHead;
    private ulong _canonicalIndexTopSlot;

    /// <summary>The last Gloas block imported; only its children may reuse <see cref="_gloasLineageCache"/>, which refuses a memo built on another branch.</summary>
    private Hash256? _gloasLineageRoot;

    private EpochCache _gloasLineageCache;

    private readonly Hash256? _fuluProposerDomain;

    private readonly Hash256 _gloasProposerDomain = null!;

    private ulong _regenerationSlot;

    private int _regenerationsThisSlot;

    private readonly Dictionary<(ulong Slot, ulong ProposerIndex), Hash256> _regenerationProposals = [];

    private int _byRootRegenerationsThisSlot;

    private RequestedImport _importing;

    private enum RequestedImport
    {
        None,
        Range,
        ByRoot,
    }

    private readonly record struct DeferredBlock(Hash256 AncestorRoot, ulong Slot);

    /// <param name="isEnvelopeDataAvailable">The Gloas <c>is_data_available</c> an execution payload envelope is checked against; see <see cref="ExecutionPayloadEnvelopeImporter"/>.</param>
    /// <param name="clock">The node's slot clock; a block after its current slot (within <c>MAXIMUM_GOSSIP_CLOCK_DISPARITY</c>) is refused.</param>
    /// <param name="anchorState">The post-state of <paramref name="anchorBlock"/>, of the same fork.</param>
    /// <param name="forkChoiceSnapshots">Where <see cref="ComputeHead"/> publishes a copy of the fork-choice store for readers off the import thread; <c>null</c> publishes nothing.</param>
    /// <param name="proposerLookaheads">Where <see cref="ComputeHead"/> publishes the head state's proposer lookahead; <c>null</c> publishes nothing.</param>
    /// <param name="failedBlocks">Where the root of a block refused for failing validation is recorded, until it finalizes; <c>null</c> records nothing.</param>
    /// <exception cref="ArgumentException">The anchor state and block belong to different forks.</exception>
    public BlockImporter(
        BeaconChainSpec spec,
        BeaconChainStore store,
        PubkeyCache pubkeys,
        IEngineDriver engine,
        IBeaconChainConfig config,
        ILogManager logManager,
        IDataAvailabilityRule availability,
        Func<Hash256, ExecutionPayloadBid, bool> isEnvelopeDataAvailable,
        SlotClock clock,
        ForkedBeaconState anchorState,
        ForkedSignedBeaconBlock anchorBlock,
        Hash256 anchorRoot,
        ForkChoiceSnapshotHolder? forkChoiceSnapshots = null,
        ProposerLookaheadHolder? proposerLookaheads = null,
        FailedBlockRoots? failedBlocks = null,
        CommitteeCacheLru? committees = null)
    {
        _committees = committees ?? new CommitteeCacheLru();
        _lineageCache = new(_committees) { Hasher = new CachedBeaconStateHasher() };
        _gloasLineageCache = new(_committees) { Hasher = new CachedBeaconStateHasher() };
        _spec = spec;
        _store = store;
        _pubkeys = pubkeys;
        _engine = engine;
        _config = config;
        _clock = clock;
        _logger = logManager.GetClassLogger<BlockImporter>();
        _availability = availability;
        _forkChoiceSnapshots = forkChoiceSnapshots;
        _proposerLookaheads = proposerLookaheads;
        _failedBlocks = failedBlocks;

        switch (anchorState, anchorBlock)
        {
            case (ForkedBeaconState.OfFulu { State: BeaconStateFulu fuluState }, ForkedSignedBeaconBlock.OfFulu { Block: SignedBeaconBlock fuluBlock }):
                _states = new PostStateCache(store, spec, anchorRoot, fuluState, IsGloasBlock, GetJustifiedRoot, logManager, IsAboveFinalized, pubkeys, AncestorRoots, _committees);
                _runner = new ForkChoiceRunner(spec, fuluState, fuluBlock.Message!, _states, pubkeys, _states, logManager, _committees);
                _fuluProposerDomain = Domains.ComputeDomain(DomainType.BeaconProposer, fuluState.Fork!.CurrentVersion!, fuluState.GenesisValidatorsRoot!);
                _gloasProposerDomain = Domains.ComputeDomain(DomainType.BeaconProposer, spec.GloasForkVersion, fuluState.GenesisValidatorsRoot!);
                break;
            case (ForkedBeaconState.OfGloas { State: BeaconStateGloas gloasState }, ForkedSignedBeaconBlock.OfGloas { Block: SignedBeaconBlockGloas gloasBlock }):
                // specs/gloas/fork-choice.md get_forkchoice_store: block_states holds the anchor state, the finalized checkpoint's.
                _states = new PostStateCache(store, spec, null, null, IsGloasBlock, GetJustifiedRoot, logManager, IsAboveFinalized, pubkeys, AncestorRoots, _committees);
                _states.PinGloas(anchorRoot, gloasState);
                _runner = new ForkChoiceRunner(spec, gloasState, gloasBlock.Message!, _states, pubkeys, _states, logManager, _committees);
                _fuluProposerDomain = Domains.ComputeDomain(DomainType.BeaconProposer, spec.VersionForEpoch(spec.FuluForkEpoch), gloasState.GenesisValidatorsRoot!);
                _gloasProposerDomain = Domains.ComputeDomain(DomainType.BeaconProposer, gloasState.Fork!.CurrentVersion!, gloasState.GenesisValidatorsRoot!);
                break;
            default:
                throw new ArgumentException($"The anchor state at slot {anchorState.Slot} is a {anchorState.Fork} state, but its block at slot {anchorBlock.Slot} is a {anchorBlock.GetType().Name} block", nameof(anchorBlock));
        }

        _runner.PayloadInvalidated = store.DeleteExecutionPayloadEnvelope;
        using ArrayPoolList<(Hash256 Root, ulong Slot)> storedBlocks = store.StoredBlocksForPruning(anchorBlock.Slot);
        foreach ((Hash256 root, ulong slot) in storedBlocks)
        {
            _unfinalized[root] = slot;
        }

        _envelopes = new ExecutionPayloadEnvelopeImporter(_states, engine, pubkeys, isEnvelopeDataAvailable, logManager, () => _gloasLineageCache.Hasher, _states.GetHeldGloasBlockState);
        store.SetCanonicalRoot(anchorBlock.Slot, anchorRoot);
        PruneStore(anchorBlock.Slot);
        // A restart must clear what the previous run indexed above the head it replays up to.
        _canonicalIndexTopSlot = Math.Max(anchorBlock.Slot, store.GetCanonicalIndexTopSlot() ?? 0);
    }

    /// <summary>The post-state of <paramref name="root"/> for the Beacon API to read off the import worker, or <c>null</c> when no tier in memory holds it.</summary>
    /// <remarks>Shared as is, not copied: every import applies its block to a copy of the parent state, so a held state is never mutated afterwards.</remarks>
    internal ForkedBeaconState? GetStateForApi(Hash256 root) => IsGloasBlock(root)
        ? _states.GetHeldGloasBlockState(root) is { } gloas ? new ForkedBeaconState.OfGloas(gloas) : null
        : _states.GetHeldBlockState(root, readStore: false) is { } fulu ? ExposeForApi(new ForkedBeaconState.OfFulu(fulu)) : null;

    internal ForkedBeaconState GetCheckpointStateForApi(CheckpointRef checkpoint) => ExposeForApi(_runner.GetCheckpointState(checkpoint));

    private static ForkedBeaconState ExposeForApi(ForkedBeaconState state)
    {
        if (state is ForkedBeaconState.OfFulu fulu)
            fulu.State.ExposedForApi = true;
        return state;
    }

    /// <inheritdoc/>
    public bool IsKnown(Hash256 blockRoot) => _runner.ContainsBlock(blockRoot);

    bool IBlockImporter.IsHeadStale => _runner.IsHeadStale;

    /// <summary>The root of the live Fulu lineage state; for tests.</summary>
    internal Hash256? LineageRoot => _states.LineageRoot;
    private bool IsGloasBlock(Hash256 blockRoot) => _runner.GetBlockSlot(blockRoot) is ulong slot && _spec.IsGloasSlot(slot);
    private Hash256 GetJustifiedRoot() => _runner.JustifiedCheckpoint.Root;

    private IEnumerable<Hash256> AncestorRoots(Hash256 blockRoot)
    {
        foreach (ProtoNode node in _runner.EnumerateAncestors(blockRoot))
        {
            yield return node.Root;
        }
    }

    private bool IsAboveFinalized(Hash256 blockRoot) => IsAboveFinalized(_runner, blockRoot);

    /// <summary>Whether <paramref name="runner"/> holds <paramref name="blockRoot"/> above the finalized epoch's start slot, so the block can still become justified.</summary>
    /// <remarks>A block at or below that slot is the finalized checkpoint block or off its chain, and a block fork choice pruned is off it too.</remarks>
    internal static bool IsAboveFinalized(ForkChoiceRunner runner, Hash256 blockRoot) =>
        runner.GetBlockSlot(blockRoot) is ulong slot && slot > BeaconStateAccessors.ComputeStartSlotAtEpoch(runner.FinalizedCheckpoint.Epoch);

    private static bool IsInLookahead(ulong stateEpoch, ulong[] lookahead, ulong slot, ulong proposerIndex)
    {
        ulong epoch = BeaconStateAccessors.ComputeEpochAtSlot(slot);
        if (epoch != stateEpoch && epoch != stateEpoch + 1)
        {
            return true;
        }

        int offset = epoch == stateEpoch ? 0 : (int)Presets.SlotsPerEpoch;
        return lookahead[offset + (int)(slot % Presets.SlotsPerEpoch)] == proposerIndex;
    }

    /// <summary>Forgets the deferral entry of a block the orchestrator dropped, so it does not hold a share of <see cref="MaxDeferredBlocks"/> until finality.</summary>
    internal void Release(Hash256 blockRoot) => _deferred.Remove(blockRoot);

    /// <inheritdoc/>
    public BlockImportResult ImportRequested(ForkedSignedBeaconBlock block, Hash256 blockRoot, bool fetchedByRoot = false)
    {
        _importing = fetchedByRoot ? RequestedImport.ByRoot : RequestedImport.Range;
        try
        {
            return Import(block, blockRoot, verifySignatures: true);
        }
        finally
        {
            _importing = RequestedImport.None;
        }
    }

    /// <inheritdoc/>
    public BlockImportResult Import(ForkedSignedBeaconBlock block, Hash256 blockRoot, bool verifySignatures)
    {
        if (_earlyFuluBlock is { } early && _clock.CurrentSlot > early.State.Slot)
            _earlyFuluBlock = null;
        LastRefusal = ImportRefusal.None;
        RejectGossip = false;
        // Recorded again only if this attempt defers it too.
        if (_deferred.Count > 0)
        {
            _deferred.Remove(blockRoot);
        }

        if (_runner.ContainsBlock(blockRoot))
        {
            return BlockImportResult.AlreadyKnown;
        }

        long receivedMs = _clock.UnixMilliseconds;

        // Refused before any engine call or state copy: fork choice would refuse the shape only after the transition ran.
        if (_spec.IsGloasSlot(block.Slot) != block is ForkedSignedBeaconBlock.OfGloas)
        {
            if (_logger.IsWarn) _logger.Warn($"Dropping block {blockRoot} at slot {block.Slot}: a {block.GetType().Name} block does not belong to the fork of its slot");
            return BlockImportResult.Invalid;
        }

        if (!_runner.ContainsBlock(block.ParentRoot))
        {
            BlockImportResult result = verifySignatures && block is ForkedSignedBeaconBlock.OfGloas gloasChild && _deferred.TryGetValue(block.ParentRoot, out DeferredBlock deferredParent)
                ? DeferBehindDeferredParent(gloasChild.Block, blockRoot, deferredParent)
                : BlockImportResult.UnknownParent;
            // ethereum/consensus-specs gloas/p2p-interface.md: "[IGNORE] The block's parent has been seen (via gossip or non-gossip sources)".
            RejectGossip = false;
            return result;
        }

        if (CheckBeforeTransition(block.Slot, block.ParentRoot, out bool failedValidation, out bool rejectGossip, out BlockImportResult refusalResult) is { } refusal)
        {
            RejectGossip = rejectGossip && verifySignatures && CanRejectBlock(block);
            // specs/phase0/beacon-chain.md process_block_header: a block not after its parent's slot is invalid data, whatever this node's store.
            LastRefusal = block.Slot > _runner.GetBlockSlot(block.ParentRoot) ? ImportRefusal.LocalAdmission : ImportRefusal.None;
            if (_logger.IsWarn) _logger.Warn($"Dropping block {blockRoot} at slot {block.Slot} before its state transition: {refusal}");
            if (failedValidation)
            {
                _failedBlocks?.Add(blockRoot, block.Slot);
            }

            return refusalResult;
        }

        // fork-choice.md on_block: even a trusted replay must wait until its slot.
        if (!verifySignatures && IsBeforeItsSlot(block.Slot, blockRoot))
        {
            return BlockImportResult.FutureSlot;
        }

        // specs/gloas/fork-choice.md on_block (EIP-8560), refused before the transition whose slashings it disables.
        if (block is ForkedSignedBeaconBlock.OfGloas { Block.Message.Body.AttesterSlashings.Length: > 0 } && _spec.AttesterSlashingsDisabledAt(block.Slot))
        {
            if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {block.Slot}: it contains attester slashings, which EIP-8560 disables (see BeaconChain.{nameof(IBeaconChainConfig.EnforceEip8560)})");
            RejectGossip = verifySignatures && CanRejectBlock(block);
            _failedBlocks?.Add(blockRoot, block.Slot);
            return BlockImportResult.Invalid;
        }

        if (block is ForkedSignedBeaconBlock.OfGloas && HasInvalidGossipFields(block))
        {
            RejectGossip = verifySignatures && CanRejectBlock(block);
            _failedBlocks?.Add(blockRoot, block.Slot);
            return BlockImportResult.Invalid;
        }

        _requestRegistry.BeginBlock(block.ParentRoot);
        BlockImportResult resultAfterTransition = block switch
        {
            ForkedSignedBeaconBlock.OfFulu fulu => ImportFulu(fulu.Block, blockRoot, verifySignatures, receivedMs),
            ForkedSignedBeaconBlock.OfGloas gloas => ImportGloas(gloas, blockRoot, verifySignatures, receivedMs),
            _ => throw new NotSupportedException($"Unhandled block {block.GetType().Name}"),
        };
        if (resultAfterTransition == BlockImportResult.Imported)
            _requestRegistry.AdmitBlock(blockRoot);
        return resultAfterTransition;
    }

    /// <summary>Checks on_block conditions in spec order, then block.slot &gt; parent slot, before costly process_slots (phase0/fork-choice.md).</summary>
    /// <param name="failedValidation">Permanent validation failure; false for future slots or blocks at/below finality.</param>
    /// <param name="rejectGossip">Whether this failure rejects gossip after preceding checks pass.</param>
    /// <param name="result">Distinguishes an unvalidated future block from other refusals.</param>
    /// <returns>The refusal, or null.</returns>
    /// <remarks>Uses the node clock, never fork-choice time, with MAXIMUM_GOSSIP_CLOCK_DISPARITY;
    /// early blocks inside that allowance still wait for their slot (see <see cref="IsBeforeItsSlot"/>).</remarks>
    private string? CheckBeforeTransition(ulong slot, Hash256 parentRoot, out bool failedValidation, out bool rejectGossip, out BlockImportResult result)
    {
        failedValidation = false;
        rejectGossip = false;
        result = BlockImportResult.Invalid;
        ulong currentSlot = _clock.CurrentSlot;
        ulong latestSlot = _clock.UnixMilliseconds + GossipRouter.MaximumGossipClockDisparityMs >= _clock.SlotStartMilliseconds(currentSlot + 1) ? currentSlot + 1 : currentSlot;
        if (slot > latestSlot)
        {
            result = BlockImportResult.TooEarly;
            return $"the block is from the future (current slot {currentSlot})";
        }

        CheckpointRef finalized = _runner.FinalizedCheckpoint;
        ulong finalizedSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(finalized.Epoch);
        if (slot <= finalizedSlot)
        {
            return $"the block is not after the finalized slot {finalizedSlot}";
        }

        // specs/bellatrix/optimistic-sync.md: the parent of the block MUST NOT have an INVALIDATED execution payload.
        if (_runner.GetBlockExecutionStatus(parentRoot) == ExecutionStatus.Invalid)
        {
            failedValidation = true;
            return $"its parent {parentRoot} has an invalid execution payload";
        }

        if (_runner.GetFinalizedCheckpointBlock(parentRoot) != finalized.Root)
        {
            // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] The current finalized checkpoint is an ancestor of the block".
            rejectGossip = true;
            failedValidation = true;
            return $"the block does not descend from the finalized checkpoint {finalized}";
        }

        ulong parentSlot = _runner.GetBlockSlot(parentRoot)!.Value;
        failedValidation = slot <= parentSlot;
        // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] The block is from a higher slot than its parent".
        if (failedValidation) rejectGossip = true;
        return slot > parentSlot ? null : $"the block is not after its parent's slot {parentSlot}";
    }

    private bool CanRejectBlock(ForkedSignedBeaconBlock block)
    {
        bool? signatureValid = CheckGossipSignature(block);
        // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] The proposer signature is valid".
        if (signatureValid != true)
            return signatureValid == false;

        // ethereum/consensus-specs gloas/p2p-interface.md: "[IGNORE] If the parent block is full, the parent payload is valid".
        return block is not ForkedSignedBeaconBlock.OfGloas gloas
            || !_runner.IsParentNodeFull(gloas.Block.Message!) || _runner.IsPayloadVerified(block.ParentRoot);
    }

    private bool? CheckGossipSignature(ForkedSignedBeaconBlock block)
    {
        Hash256 head = _runner.GetHead();
        Validator[]? validators = _states.GetGloasBlockState(head)?.ValidatorBuffer?.Items ?? _states.GetHeldBlockState(head)?.ValidatorBuffer?.Items;
        Hash256? domain = block is ForkedSignedBeaconBlock.OfGloas ? _gloasProposerDomain : _fuluProposerDomain;
        if (validators is null || domain is null)
            return null;
        if (block.ProposerIndex >= (ulong)validators.Length)
            return false;
        if (block.ProposerIndex >= (ulong)_pubkeys.Count)
            return null;
        BlsSignature signature = block is ForkedSignedBeaconBlock.OfGloas gloas ? gloas.Block.Signature : ((ForkedSignedBeaconBlock.OfFulu)block).Block.Signature;
        return VerifyCachedProposerSignature(block.ComputeMessageRoot(), block.ProposerIndex, signature, domain, validators);
    }

    private bool HasInvalidGossipFields(ForkedSignedBeaconBlock block)
    {
        ulong blobCount;
        if (block is ForkedSignedBeaconBlock.OfGloas gloas)
        {
            ExecutionPayloadBid bid = gloas.Block.Message!.Body!.SignedExecutionPayloadBid!.Message!;
            // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] The bid's parent equals the block's parent".
            if (bid.ParentBlockRoot != block.ParentRoot)
                return true;
            blobCount = (ulong)(bid.BlobKzgCommitments?.Length ?? 0);
        }
        else
        {
            BeaconBlockBody body = ((ForkedSignedBeaconBlock.OfFulu)block).Block.Message!.Body!;
            // ethereum/consensus-specs fulu/p2p-interface.md: "[REJECT] The block's execution payload timestamp is correct with respect to the slot".
            if (body.ExecutionPayload!.Timestamp != (UInt128)_runner.GenesisTime + (UInt128)block.Slot * Presets.SecondsPerSlot)
                return true;
            blobCount = (ulong)(body.BlobKzgCommitments?.Length ?? 0);
        }

        // ethereum/consensus-specs fulu/p2p-interface.md: "[REJECT] The length of KZG commitments is less than or equal to the limit".
        return blobCount > (_spec.GetBlobParameters(_spec.GetEpoch(block.Slot))?.MaxBlobsPerBlock ?? _spec.MaxBlobsPerBlockElectra);
    }

    private sealed class ConfirmedBlockAvailability(Hash256 confirmedRoot) : IDataAvailabilityRule
    {
        public bool IsDataAvailable(BeaconBlock block, Hash256 blockRoot, BeaconChainSpec spec) => blockRoot == confirmedRoot;
    }

    private BlockImportResult ImportFulu(SignedBeaconBlock signedBlock, Hash256 blockRoot, bool verifySignatures, long receivedMs)
    {
        BeaconBlock block = signedBlock.Message!;
        Hash256 parentRoot = block.ParentRoot!;

        bool? proposerSignatureValid = verifySignatures ? VerifyCachedProposerSignature(blockRoot, block.ProposerIndex, signedBlock.Signature, _fuluProposerDomain) : null;

        // Check on_block availability before cloning or calling the engine, so missing columns defer cheaply.
        // Trusted replays already passed this gate.
        IDataAvailabilityRule availability = verifySignatures ? _availability : ReplayedBlockAvailability.Instance;
        DataColumnSidecar[] localColumns = [];
        bool dataAvailable = availability.IsDataAvailable(block, blockRoot, _spec);
        if (verifySignatures && !dataAvailable
            && proposerSignatureValid == true)
        {
            localColumns = RecoverLocalColumns?.Invoke(signedBlock) ?? [];
            if (localColumns.Length != 0) dataAvailable = availability.IsDataAvailable(block, blockRoot, _spec);
        }
        if (!dataAvailable)
        {
            // Honest columns carry the honest signature, so a requested copy with altered signature bytes would never become available.
            // Gossip verified the signature before import (phase0/p2p-interface.md beacon_block).
            if (_importing != RequestedImport.None && proposerSignatureValid == false)
            {
                RejectGossip = true;
                if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {block.Slot}: invalid proposer signature");
                return BlockImportResult.Invalid;
            }

            if (_logger.IsDebug) _logger.Debug($"Deferring block {blockRoot} at slot {block.Slot}: blob data is not yet available");
            return BlockImportResult.DataUnavailable;
        }

        bool onLineage = parentRoot == _states.LineageRoot;
        // Kept frozen: the body operations below may load states that push it out of the retained tiers before it is marked.
        BeaconStateFulu? heldParent = null;
        bool regenerationBudgetUsed = false;
        if (!onLineage && (heldParent = _states.GetHeldBlockState(parentRoot)) is null)
        {
            if (verifySignatures && RefuseRegeneration(blockRoot, block.Slot, block.ProposerIndex, proposerSignatureValid) is { } refused)
            {
                return refused;
            }

            heldParent = _states.GetBlockState(parentRoot);
            regenerationBudgetUsed = verifySignatures;
        }

        BeaconStateFulu? parentState = onLineage ? _states.LineageState : heldParent;
        if (parentState is null)
        {
            // The parent is known to fork choice but its post-state fell out of all retention
            // tiers (a deep fork point); the branch cannot be processed.
            if (_logger.IsWarn) _logger.Warn($"Cannot import block at slot {block.Slot}: the post-state of its parent {parentRoot} is no longer retained");
            return BlockImportResult.UnknownParent;
        }

        if (verifySignatures)
            proposerSignatureValid ??= VerifyCachedProposerSignature(blockRoot, block.ProposerIndex, signedBlock.Signature, _fuluProposerDomain, parentState.ValidatorBuffer!.Items);

        if (verifySignatures && (block.ProposerIndex >= (ulong)parentState.ReadOnlyValidators.Length
            || proposerSignatureValid == false))
        {
            RejectGossip = true;
            if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {block.Slot}: Invalid proposer signature");
            return BlockImportResult.Invalid;
        }

        ulong parentEpoch = parentState.GetCurrentEpoch();
        ulong blockEpoch = BeaconStateAccessors.ComputeEpochAtSlot(block.Slot);
        if (verifySignatures && CheckProposerBeforeAdvance(blockRoot, block.Slot, block.ProposerIndex, parentEpoch, parentState.ProposerLookahead!, regenerationBudgetUsed, proposerSignatureValid) is { } proposerRefusal)
            return proposerRefusal;
        bool crossesEpoch = blockEpoch > parentEpoch;
        // specs/phase0/fork-choice.md get_checkpoint_block: the parent is one when it sits at an epoch start slot or this block skips one.
        bool parentIsCheckpoint = parentState.Slot % _spec.SlotsPerEpoch == 0 || blockEpoch > parentEpoch + (block.Slot % _spec.SlotsPerEpoch == 0 ? 1UL : 0UL);

        BeaconStateFulu state;
        EpochCache cache;
        ExecutionStatus executionStatus;
        EarlyFuluBlock? early = _earlyFuluBlock;
        if (early is not null && early.Root == blockRoot && early.Signature.Equals(signedBlock.Signature)
            && ReferenceEquals(early.Parent, parentState))
        {
            _earlyFuluBlock = null;
            state = early.State;
            cache = early.Cache;
            localColumns = early.LocalColumns;
            executionStatus = ExecutionStatus.Valid;
        }
        else
        {
            PreparedSlot? prepared = TakePreparedSlot(parentRoot, block.Slot, parentState);
            if (prepared is not null)
            {
                state = prepared.State;
                cache = prepared.Cache;
            }
            else if (onLineage)
            {
                // Replay can now receive an INVALID execution verdict; preserve the parent until admission succeeds.
                state = parentState.CloneForImport(_lineageCache.Hasher, parentRoot);
                cache = _lineageCache;
            }
            else
            {
                if (_logger.IsDebug) _logger.Debug($"Importing block {blockRoot} at slot {block.Slot} on a copy of its parent's state: the lineage is at {_states.LineageRoot}");
                state = parentState.CloneForImport(_lineageCache.Hasher, parentRoot);
                cache = new EpochCache(_committees) { Hasher = _lineageCache.Hasher };
            }

            ImportVerdict verdict = new(_engine);
            cache.RequestRegistry = _requestRegistry;
            _engine.CurrentBlock = signedBlock;
            long transitionStarted = Stopwatch.GetTimestamp();
            try
            {
                if (prepared is not null) StateTransition.StateTransition.ApplyPrepared(state, signedBlock, cache, _pubkeys, verdict, _spec, validateResult: true, verifySignatures, proposerSignatureVerified: proposerSignatureValid == true, trackBlockChanges: true);
                else StateTransition.StateTransition.Apply(state, signedBlock, cache, _pubkeys, verdict, _spec, validateResult: true, verifySignatures, proposerSignatureVerified: proposerSignatureValid == true, trackBlockChanges: true);
            }
            catch (EngineUnavailableException e)
            {
                if (_logger.IsWarn) _logger.Warn($"Deferring block {blockRoot} at slot {block.Slot}: {e.Message}");
                return BlockImportResult.EngineUnavailable;
            }
            catch (BeaconStateException e)
            {
                // An incomplete key cache cannot convict a validator whose index passed the registry bound.
                if (verifySignatures && !e.RejectGossip && block.ProposerIndex >= (ulong)_pubkeys.Count)
                    return BlockImportResult.UnknownParent;
                if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {block.Slot}: {e.Message}");
                // ethereum/consensus-specs fulu/p2p-interface.md: "[REJECT] The proposer signature is valid"; unrelated transition failures are not gossip rejections.
                RejectGossip = verifySignatures && (e is ProposerSignatureException || e.RejectGossip || HasInvalidGossipFields(new ForkedSignedBeaconBlock.OfFulu(signedBlock)))
                    && CanRejectBlock(new ForkedSignedBeaconBlock.OfFulu(signedBlock));
                MarkFailed(blockRoot, block.Slot, e);
                // specs/bellatrix/optimistic-sync.md: the optimistic blocks after the payload latestValidHash names are invalid too.
                if (verdict.Status == ExecutionStatus.Invalid)
                {
                    try
                    {
                        _runner.InvalidateExecutionChain(parentRoot, payloadHash: null, verdict.LatestValidHash);
                    }
                    catch (ProtoArrayException invalidation)
                    {
                        // The block is dropped either way; a latest valid hash that contradicts a VALID ancestor is the execution layer's fault, not the block's.
                        if (_logger.IsError) _logger.Error($"Execution layer reported the payload of {blockRoot} INVALID (latest valid hash {verdict.LatestValidHash}) against a VALID ancestor; ignoring the latest valid hash: {invalidation.Message}");
                    }
                }
                return BlockImportResult.Invalid;
            }
            finally
            {
                Metrics.ObserveMicros(Metrics.BeaconChainStateTransitionMicros, transitionStarted);
                cache.EndImportedRequests();
                _engine.CurrentBlock = null;
            }

            // The transition hook already drove engine_newPayload; an INVALID verdict made Apply throw.
            executionStatus = verdict.Status;
        }
        if (IsBeforeItsSlot(block.Slot, blockRoot))
        {
            if (verifySignatures && executionStatus == ExecutionStatus.Valid)
                _earlyFuluBlock = new(blockRoot, signedBlock.Signature, parentState, state,
                    cache.ForSpeculativeImport(), localColumns);
            return BlockImportResult.FutureSlot;
        }

        TickToClock(block.Slot, receivedMs);

        // Spec Fulu on_block asserts is_data_available before state_transition; reuse that verdict only for this root.
        try
        {
            long onBlockStarted = Stopwatch.GetTimestamp();
            _runner.OnBlock(signedBlock, state, executionStatus, new ConfirmedBlockAvailability(blockRoot));
            Metrics.ObserveMicros(Metrics.BeaconChainForkChoiceOnBlockMicros, onBlockStarted);
        }
        catch (ForkChoiceException e)
        {
            LastRefusal = ImportRefusal.LocalAdmission;
            if (_logger.IsWarn) _logger.Warn($"Dropping block {blockRoot} at slot {block.Slot} rejected by fork choice: {e.Message}");
            RecordIfRefusalIsPermanent(blockRoot, block.Slot, parentRoot);
            return BlockImportResult.Invalid;
        }

        if (executionStatus is ExecutionStatus.Valid)
        {
            _runner.OnValidExecutionPayload(blockRoot);
        }

        ApplyBodyOperations(block.Body!, blockRoot);

        _store.StoreBlock(blockRoot, new ForkedSignedBeaconBlock.OfFulu(signedBlock), state.LatestBlockHeader!.BodyRoot);
        if (localColumns.Length > 0) PublishLocalColumns?.Invoke(blockRoot, localColumns);
        _unfinalized[blockRoot] = block.Slot;

        if (onLineage)
        {
            if (crossesEpoch || _lineageBlockStartsEpoch)
            {
                // The pre-clone original is the parent post-state, retained as-is.
                _states.Retain(parentRoot, parentState, parentIsCheckpoint);
            }

            _states.SetLineage(blockRoot, state);
            _lineageCache = cache;
            _lineageBlockStartsEpoch = crossesEpoch;
        }
        else
        {
            _states.Retain(blockRoot, state);
            if (parentIsCheckpoint)
            {
                _states.Retain(parentRoot, heldParent!, checkpointCandidate: true);
            }
        }

        if (cache.Hasher is CachedBeaconStateHasher hasher)
            hasher.AdmitBlock(state, blockRoot);
        return BlockImportResult.Imported;
    }

    private BlockImportResult ImportGloas(ForkedSignedBeaconBlock.OfGloas forked, Hash256 blockRoot, bool verifySignatures, long receivedMs)
    {
        SignedBeaconBlockGloas signedBlock = forked.Block;
        BeaconBlockGloas block = signedBlock.Message!;
        Hash256 parentRoot = block.ParentRoot!;

        // specs/gloas/fork-choice.md on_block: if is_parent_node_full, assert is_payload_verified(parent_root), before state_transition.
        bool parentPayloadUnverified = _runner.IsParentNodeFull(block) && !_runner.IsPayloadVerified(parentRoot);
        if (parentPayloadUnverified && verifySignatures)
        {
            return DeferForParentPayload(signedBlock, blockRoot, parentRoot, parentDeferred: false);
        }

        bool? proposerSignatureValid = verifySignatures ? VerifyCachedProposerSignature(blockRoot, block.ProposerIndex, signedBlock.Signature, _gloasProposerDomain) : null;
        ulong parentSlot = _runner.GetBlockSlot(parentRoot)!.Value;
        BeaconStateGloas? gloasParent = null;
        BeaconStateFulu? fuluParent = null;
        bool regenerationBudgetUsed = false;
        ForkedBeaconState? parentState;
        bool gloasParentSlot = _spec.IsGloasSlot(parentSlot);
        if (gloasParentSlot)
        {
            gloasParent = _states.GetGloasBlockState(parentRoot);
        }
        else
        {
            fuluParent = _states.GetHeldBlockState(parentRoot);
        }

        if (gloasParent is null && fuluParent is null)
        {
            if (verifySignatures && RefuseRegeneration(blockRoot, block.Slot, block.ProposerIndex, proposerSignatureValid) is { } refused)
            {
                return refused;
            }

            if (gloasParentSlot)
            {
                gloasParent = _states.GetOrRegenerateGloasBlockState(parentRoot);
            }
            else
            {
                fuluParent = _states.GetBlockState(parentRoot);
            }
            regenerationBudgetUsed = verifySignatures;
        }

        Validator[]? validators = gloasParent?.ValidatorBuffer?.Items ?? fuluParent?.ValidatorBuffer?.Items;
        if (verifySignatures && validators is not null)
            proposerSignatureValid ??= VerifyCachedProposerSignature(blockRoot, block.ProposerIndex, signedBlock.Signature, _gloasProposerDomain, validators);

        if (verifySignatures && validators is not null
            && (block.ProposerIndex >= (ulong)validators.Length
                || proposerSignatureValid == false))
        {
            RejectGossip = true;
            if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {block.Slot}: invalid proposer signature");
            return BlockImportResult.Invalid;
        }

        if (verifySignatures && (gloasParent is not null || fuluParent is not null)
            && CheckProposerBeforeAdvance(blockRoot, block.Slot, block.ProposerIndex,
                gloasParent?.GetCurrentEpoch() ?? fuluParent!.GetCurrentEpoch(),
                gloasParent?.ProposerLookahead ?? fuluParent!.ProposerLookahead!, regenerationBudgetUsed, proposerSignatureValid) is { } proposerRefusal)
            return proposerRefusal;

        parentState = gloasParent is not null ? new ForkedBeaconState.OfGloas(gloasParent.Clone())
            : fuluParent is not null ? new ForkedBeaconState.OfFulu(fuluParent.Clone())
            : null;

        if (parentState is null)
        {
            if (_logger.IsWarn) _logger.Warn($"Cannot import block at slot {block.Slot}: the post-state of its parent {parentRoot} is no longer retained");
            return BlockImportResult.UnknownParent;
        }

        bool extendsLineage = parentRoot == _gloasLineageRoot;
        EpochCache cache = extendsLineage ? _gloasLineageCache : new EpochCache(_committees) { Hasher = _gloasLineageCache.Hasher };
        cache.RequestRegistry = _requestRegistry;
        BeaconStateGloas postState;
        long transitionStarted = Stopwatch.GetTimestamp();
        try
        {
            // On a copy: the transition mutates before its last check, and UpgradeToGloas aliases the Fulu parent's arrays.
            postState = ((ForkedBeaconState.OfGloas)ForkedStateTransition.Apply(parentState, forked, cache, _pubkeys, new ImportVerdict(_engine), _spec, validateResult: true, verifySignatures, proposerSignatureVerified: proposerSignatureValid == true)).State;
        }
        catch (BeaconStateException e)
        {
            // An incomplete key cache cannot convict a validator whose index passed the registry bound.
            if (verifySignatures && !e.RejectGossip && block.ProposerIndex >= (ulong)_pubkeys.Count)
                return BlockImportResult.UnknownParent;
            if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {block.Slot}: {e.Message}");
            // ethereum/consensus-specs fulu/p2p-interface.md: "[REJECT] The proposer signature is valid"; unrelated transition failures are not gossip rejections.
            RejectGossip = verifySignatures && (e is ProposerSignatureException || e.RejectGossip) && CanRejectBlock(forked);
            MarkFailed(blockRoot, block.Slot, e);
            return BlockImportResult.Invalid;
        }
        finally
        {
            Metrics.ObserveMicros(Metrics.BeaconChainStateTransitionMicros, transitionStarted);
            cache.EndImportedRequests();
        }

        if (parentPayloadUnverified)
        {
            // Recorded before OnBlock, which needs it: a stored full child was persisted only after passing that gate, so the record holds even if OnBlock now refuses it.
            _runner.OnExecutionPayloadVerified(parentRoot);
        }

        if (IsBeforeItsSlot(block.Slot, blockRoot))
        {
            return BlockImportResult.FutureSlot;
        }

        TickToClock(block.Slot, receivedMs);
        try
        {
            long onBlockStarted = Stopwatch.GetTimestamp();
            _runner.OnBlock(signedBlock, postState);
            Metrics.ObserveMicros(Metrics.BeaconChainForkChoiceOnBlockMicros, onBlockStarted);
        }
        catch (Exception e) when (e is ForkChoiceException or BeaconStateException)
        {
            LastRefusal = ImportRefusal.LocalAdmission;
            if (_logger.IsWarn) _logger.Warn($"Dropping block {blockRoot} at slot {block.Slot} rejected by fork choice: {e.Message}");
            RecordIfRefusalIsPermanent(blockRoot, block.Slot, parentRoot);
            return BlockImportResult.Invalid;
        }

        // Only after OnBlock: the Gloas tier must hold states of blocks fork choice accepted (the spec's store.block_states).
        bool startsEpoch = block.Slot % _spec.SlotsPerEpoch == 0;
        _states.RetainGloas(blockRoot, postState, checkpointCandidate: startsEpoch);
        // The parent is the checkpoint block of every epoch whose start slot this block skipped.
        if (_spec.GetEpoch(block.Slot) > _spec.GetEpoch(parentSlot) + (startsEpoch ? 1UL : 0UL))
        {
            if (gloasParent is not null)
            {
                _states.RetainGloas(parentRoot, gloasParent, checkpointCandidate: true);
            }
            else if (fuluParent is not null)
            {
                _states.Retain(parentRoot, fuluParent, checkpointCandidate: true);
            }
        }

        ApplyBodyOperations(block.Body!, blockRoot);

        _store.StoreBlock(blockRoot, forked, postState.LatestBlockHeader!.BodyRoot);
        _unfinalized[blockRoot] = block.Slot;
        _gloasLineageRoot = blockRoot;
        _gloasLineageCache = cache;
        return BlockImportResult.Imported;
    }

    /// <summary>Checks a block signature against the finalized proposer key without reading mutable fork-choice state.</summary>
    /// <returns>Null when the domain or that key is not known, so the signature cannot be judged.</returns>
    internal bool? VerifyCachedProposerSignature(ForkedSignedBeaconBlock block) => block switch
    {
        ForkedSignedBeaconBlock.OfFulu fulu => VerifyCachedProposerSignature(block.ComputeMessageRoot(), block.ProposerIndex, fulu.Block.Signature, _fuluProposerDomain),
        ForkedSignedBeaconBlock.OfGloas gloas => VerifyCachedProposerSignature(block.ComputeMessageRoot(), block.ProposerIndex, gloas.Block.Signature, _gloasProposerDomain),
        _ => null,
    };

    /// <summary>Verifies the proposer against the selected registry, or against the finalized prefix when the state is unavailable.</summary>
    /// <returns>Null when the domain or that key is not known, so the signature cannot be judged.</returns>
    private bool? VerifyCachedProposerSignature(Hash256 blockRoot, ulong proposerIndex, BlsSignature signature, Hash256? domain, Validator[]? validators = null)
    {
        if (domain is null)
            return null;

        G1Affine key;
        if (validators is null)
        {
            if (proposerIndex >= (ulong)_pubkeys.FinalizedCount || !_pubkeys.TryGetValidPublicKey((int)proposerIndex, out key))
                return null;
        }
        else if (!SignatureSets.TryGetValidatorKey(_pubkeys, validators, proposerIndex, out key))
            return false;

        return _pubkeys.SignatureVerifier.Verify(key, signature.Bytes, Domains.ComputeSigningRoot(blockRoot, domain).Bytes);
    }

    private BlockImportResult? CheckProposerBeforeAdvance(Hash256 root, ulong slot, ulong proposer, ulong parentEpoch, ulong[] lookahead, bool budgetUsed, bool? proposerSignatureValid)
    {
        // Fulu/Gloas process_proposer_lookahead preserves the parent's current and next epoch entries.
        if (BeaconStateAccessors.ComputeEpochAtSlot(slot) <= parentEpoch + 1)
        {
            if (IsInLookahead(parentEpoch, lookahead, slot, proposer)) return null;
            RejectGossip = true;
            return BlockImportResult.Invalid;
        }
        return budgetUsed ? null : RefuseRegeneration(root, slot, proposer, proposerSignatureValid);
    }

    /// <summary>Allows untrusted state regeneration only after proposer-signature verification, subject to source budgets.</summary>
    /// <remarks>Gossip must be the first signed (slot, proposer) proposal and fit <see cref="MaxUntrustedRegenerationsPerSlot"/> per wall slot.
    /// Range sync bypasses that budget; by-root fetches use <see cref="MaxByRootRegenerationsPerSlot"/> separately.
    /// Verify using the cached proposer key and block-fork domain without the missing state (phase0/beacon-chain.md get_domain).
    /// Post-anchor states share that fork version. This gate prevents unsigned children of evicted blocks buying replay;
    /// any cached key can sign, so the gossip budget still bounds signed abuse without blocking fetched ancestors or range forks.
    /// Refused gossip is recovered by its first child's ByRoot backfill; later signed proposals cost no regeneration
    /// (phase0/p2p-interface.md beacon_block).</remarks>
    /// <returns>Null to allow regeneration; otherwise the block's refusal result.</returns>
    private BlockImportResult? RefuseRegeneration(Hash256 blockRoot, ulong slot, ulong proposerIndex, bool? valid)
    {
        if (valid is null)
        {
            if (_logger.IsDebug) _logger.Debug($"Not regenerating a state for block {blockRoot} at slot {slot}: its proposer {proposerIndex} has no cached key");
            return BlockImportResult.UnknownParent;
        }

        if (valid == false)
        {
            // ethereum/consensus-specs fulu/p2p-interface.md: "[REJECT] The proposer signature is valid".
            RejectGossip = true;
            if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {slot}: invalid proposer signature");
            return BlockImportResult.Invalid;
        }

        if (_importing == RequestedImport.Range)
        {
            return null;
        }

        ulong currentSlot = _clock.CurrentSlot;
        if (currentSlot != _regenerationSlot)
        {
            _regenerationSlot = currentSlot;
            _regenerationsThisSlot = 0;
            _byRootRegenerationsThisSlot = 0;
            // on_block refuses a block at or below the finalized epoch's start slot, so no later block repeats its (slot, proposer).
            ulong finalizedSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(_runner.FinalizedCheckpoint.Epoch);
            foreach ((ulong Slot, ulong ProposerIndex) proposal in _regenerationProposals.Keys)
            {
                if (proposal.Slot <= finalizedSlot)
                {
                    _regenerationProposals.Remove(proposal);
                }
            }
        }

        if (_importing == RequestedImport.ByRoot)
        {
            if (_byRootRegenerationsThisSlot >= MaxByRootRegenerationsPerSlot)
            {
                if (_logger.IsDebug) _logger.Debug($"Not regenerating the parent state of block {blockRoot} at slot {slot}: this slot's {MaxByRootRegenerationsPerSlot} regenerations for blocks fetched by root are spent");
                LastRefusal = ImportRefusal.RegenerationBudget;
                return BlockImportResult.UnknownParent;
            }

            _byRootRegenerationsThisSlot++;
            return null;
        }

        // A retry of the same block, deferred after its first regeneration, is no repeat proposal.
        string? refusal = _regenerationProposals.TryGetValue((slot, proposerIndex), out Hash256? first) && first != blockRoot ? $"another block of proposer {proposerIndex} at this slot already cost one"
            : _regenerationsThisSlot >= MaxUntrustedRegenerationsPerSlot ? $"this slot's {MaxUntrustedRegenerationsPerSlot} regenerations are spent"
            : null;
        if (refusal is not null)
        {
            // Debug: any cached key can trigger it at will.
            if (_logger.IsDebug) _logger.Debug($"Not regenerating the parent state of block {blockRoot} at slot {slot}: {refusal}");
            LastRefusal = ImportRefusal.RegenerationBudget;
            return BlockImportResult.UnknownParent;
        }

        _regenerationProposals[(slot, proposerIndex)] = blockRoot;
        _regenerationsThisSlot++;
        return null;
    }

    /// <summary>Records a block <c>on_block</c> refused after <see cref="TickToClock"/>, when the ticked store shows the refusal is permanent.</summary>
    /// <remarks>The tick pulls up unrealized finality (specs/phase0/fork-choice.md on_tick), which the checks before the transition never saw; a refusal for any other reason, such as data availability, stays unrecorded.</remarks>
    private void RecordIfRefusalIsPermanent(Hash256 blockRoot, ulong slot, Hash256 parentRoot)
    {
        if (_failedBlocks is not null && CheckBeforeTransition(slot, parentRoot, out bool failedValidation, out _, out _) is not null && failedValidation)
        {
            _failedBlocks.Add(blockRoot, slot);
        }
    }

    /// <summary>Records a block the state transition refused, unless only its proposer signature failed: that signature is not part of the block root, so a forged copy would mark the honest block.</summary>
    private void MarkFailed(Hash256 blockRoot, ulong slot, BeaconStateException failure)
    {
        if (failure is not ProposerSignatureException)
        {
            _failedBlocks?.Add(blockRoot, slot);
        }
    }

    /// <summary>Checks deferred Gloas children against the nearest held ancestor before reserving retry space. Past its lookahead, a direct child uses an advanced state copy; intervening deferred blocks have unknown RANDAO effects and cannot supply that proposer seed.</summary>
    private BlockImportResult DeferForParentPayload(SignedBeaconBlockGloas signedBlock, Hash256 blockRoot, Hash256 ancestorRoot, bool parentDeferred)
    {
        BeaconBlockGloas block = signedBlock.Message!;
        bool? proposerSignatureValid = VerifyCachedProposerSignature(blockRoot, block.ProposerIndex, signedBlock.Signature, _gloasProposerDomain);
        // A full parent whose payload is unverified is a Gloas block: a known Fulu block counts as verified.
        BeaconStateGloas? ancestorState = _states.GetGloasBlockState(ancestorRoot);
        bool regenerationBudgetUsed = false;
        if (ancestorState is null)
        {
            if (RefuseRegeneration(blockRoot, block.Slot, block.ProposerIndex, proposerSignatureValid) is { } refused)
            {
                return refused;
            }

            ancestorState = _states.GetOrRegenerateGloasBlockState(ancestorRoot);
            regenerationBudgetUsed = true;
        }

        if (ancestorState is null)
        {
            if (_logger.IsWarn) _logger.Warn($"Cannot import block at slot {block.Slot}: the post-state of its ancestor {ancestorRoot} is no longer retained");
            return BlockImportResult.UnknownParent;
        }

        proposerSignatureValid ??= VerifyCachedProposerSignature(blockRoot, block.ProposerIndex, signedBlock.Signature, _gloasProposerDomain, ancestorState.ValidatorBuffer!.Items);

        string? refusal;
        try
        {
            BeaconStateGloas proposerState = ancestorState;
            if (BeaconStateAccessors.ComputeEpochAtSlot(block.Slot) > ancestorState.GetCurrentEpoch() + 1)
            {
                if (parentDeferred)
                {
                    if (_logger.IsDebug) _logger.Debug($"Not deferring block {blockRoot} at slot {block.Slot}: it is past the proposer lookahead of its ancestor {ancestorRoot}");
                    return BlockImportResult.UnknownParent;
                }

                // Checked before the clone and multi-epoch advance, which a forged block must not buy.
                switch (block.ProposerIndex >= (ulong)ancestorState.ReadOnlyValidators.Length ? false
                    : proposerSignatureValid)
                {
                    case false:
                        RejectGossip = true;
                        if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {block.Slot}: invalid proposer signature");
                        return BlockImportResult.Invalid;
                    case null:
                        if (_logger.IsDebug) _logger.Debug($"Not advancing the state of {ancestorRoot} for block {blockRoot} at slot {block.Slot}: its proposer {block.ProposerIndex} has no cached key");
                        return BlockImportResult.UnknownParent;
                }

                if (!regenerationBudgetUsed && RefuseRegeneration(blockRoot, block.Slot, block.ProposerIndex, proposerSignatureValid) is { } refused)
                    return refused;

                proposerState = ancestorState.Clone();
                GloasSlotProcessing.ProcessSlots(proposerState, block.Slot, new EpochCache(_committees) { SigningSpec = _spec, Hasher = _gloasLineageCache.Hasher });
            }

            refusal = CheckProposal(signedBlock, proposerState, proposerSignatureValid);
        }
        catch (BeaconStateException)
        {
            if (_logger.IsDebug) _logger.Debug("Cannot check the proposer with the retained state");
            return BlockImportResult.UnknownParent;
        }

        if (refusal is not null)
        {
            // ethereum/consensus-specs gloas/p2p-interface.md: "[REJECT] The proposer signature is valid" precedes the parent payload check.
            RejectGossip = !parentDeferred && CheckGossipSignature(new ForkedSignedBeaconBlock.OfGloas(signedBlock)) == false;
            if (_logger.IsWarn) _logger.Warn($"Dropping invalid block {blockRoot} at slot {block.Slot}: {refusal}");
            return BlockImportResult.Invalid;
        }

        if (_deferred.Count < MaxDeferredBlocks)
        {
            _deferred[blockRoot] = new DeferredBlock(ancestorRoot, block.Slot);
        }

        if (_logger.IsDebug) _logger.Debug($"Deferring block {blockRoot} at slot {block.Slot}: a payload it builds on is not verified");
        return BlockImportResult.ParentPayloadUnverified;
    }

    private BlockImportResult DeferBehindDeferredParent(SignedBeaconBlockGloas signedBlock, Hash256 blockRoot, DeferredBlock parent)
    {
        ulong slot = signedBlock.Message!.Slot;
        string? refusal = CheckBeforeTransition(slot, parent.AncestorRoot, out _, out _, out BlockImportResult refusalResult) ?? (slot > parent.Slot ? null : $"the block is not after its parent's slot {parent.Slot}");
        if (refusal is not null)
        {
            LastRefusal = slot > parent.Slot ? ImportRefusal.LocalAdmission : ImportRefusal.None;
            if (_logger.IsWarn) _logger.Warn($"Dropping block {blockRoot} at slot {slot} before its state transition: {refusal}");
            return refusalResult;
        }

        return DeferForParentPayload(signedBlock, blockRoot, parent.AncestorRoot, parentDeferred: true);
    }

    private string? CheckProposal(SignedBeaconBlockGloas signedBlock, BeaconStateGloas state, bool? proposerSignatureValid)
    {
        BeaconBlockGloas block = signedBlock.Message!;
        try
        {
            if (!IsInLookahead(state.GetCurrentEpoch(), state.ProposerLookahead!, block.Slot, block.ProposerIndex))
            {
                return $"proposer {block.ProposerIndex} is not the expected proposer";
            }

            if (block.ProposerIndex >= (ulong)state.ReadOnlyValidators.Length)
                return $"Block proposer index {block.ProposerIndex} is not a validator index (registry size {state.ReadOnlyValidators.Length})";
            return (proposerSignatureValid ?? GloasBlockProcessing.VerifyProposerSignature(state, signedBlock, _pubkeys)) ? null : "invalid proposer signature";
        }
        catch (BeaconStateException e) when (e.RejectGossip)
        {
            return e.Message;
        }
    }

    /// <inheritdoc/>
    public ExecutionPayloadEnvelopeImportResult ImportEnvelope(SignedExecutionPayloadEnvelope envelope)
    {
        Hash256? blockRoot = envelope.Message!.BeaconBlockRoot;
        if (blockRoot is not null)
        {
            if (_runner.GetBlockSlot(blockRoot) is not ulong slot)
            {
                // The Gloas tier can outlive a root fork choice pruned; the spec asserts the root is in store.block_states.
                return ExecutionPayloadEnvelopeImportResult.UnknownBlock;
            }

            if (_spec.IsGloasSlot(slot) && _runner.IsPayloadVerified(blockRoot))
            {
                return ExecutionPayloadEnvelopeImportResult.AlreadyKnown;
            }

            if (_spec.IsGloasSlot(slot) && _states.GetGloasBlockState(blockRoot) is null)
            {
                ulong currentSlot = _clock.CurrentSlot;
                if (currentSlot != _regenerationSlot)
                {
                    _regenerationSlot = currentSlot;
                    _regenerationsThisSlot = 0;
                    _byRootRegenerationsThisSlot = 0;
                }
                if (_byRootRegenerationsThisSlot >= MaxByRootRegenerationsPerSlot)
                    return ExecutionPayloadEnvelopeImportResult.StateUnavailable;
                _byRootRegenerationsThisSlot++;
                if (_states.GetOrRegenerateGloasBlockState(blockRoot) is null)
                    return ExecutionPayloadEnvelopeImportResult.StateUnavailable;
            }
        }

        ExecutionPayloadEnvelopeImportResult result = _envelopes.Import(envelope, out (ExecutionStatus? Status, Hash256? LatestValidHash) verdict);
        // specs/bellatrix/optimistic-sync.md: a null latest valid hash names only this payload, so a forged copy must not mark the committed block hash.
        if (verdict is { Status: ExecutionStatus.Invalid, LatestValidHash: not null })
        {
            _runner.InvalidateExecutionChain(blockRoot!, envelope.Message.Payload!.BlockHash, verdict.LatestValidHash);
        }
        if (result is ExecutionPayloadEnvelopeImportResult.Valid or ExecutionPayloadEnvelopeImportResult.Optimistic)
        {
            bool valid = false;
            // specs/bellatrix/optimistic-sync.md: a VALID newPayload makes the payload and its ancestors VALID; an invalidated payload stays unverified and keeps its verdict.
            if (result == ExecutionPayloadEnvelopeImportResult.Valid && _runner.GetExecutionBlockHash(blockRoot!) is { } payloadHash)
            {
                try
                {
                    valid = _runner.ValidateExecutionChainAndGetPayloadRoot(blockRoot!, payloadHash) == blockRoot;
                }
                catch (ProtoArrayException e)
                {
                    // The payload is recorded either way; a verdict that contradicts an invalid ancestor is the execution layer's fault, not the envelope's.
                    if (_logger.IsError) _logger.Error($"Execution layer reported the payload of {blockRoot} VALID against an invalid ancestor: {e.Message}");
                }
            }

            _store.PutExecutionPayloadEnvelope(blockRoot!, envelope, valid);
            _runner.OnExecutionPayloadVerified(blockRoot!);
        }

        return result;
    }

    /// <inheritdoc/>
    public bool? VerifyGossipEnvelope(SignedExecutionPayloadEnvelope envelope) => _envelopes.VerifyGossip(envelope);

    /// <summary>Advances fork-choice time to the node's clock when the block reached the importer, before <c>on_block</c>, whose proposer boost and <c>record_block_timeliness</c> read <c>store.time_ms</c>.</summary>
    /// <remarks>
    /// fork-choice.md on_block: transition latency does not count as lateness; an early receipt uses its slot start after the clock reaches it.
    /// </remarks>
    private void TickToClock(ulong blockSlot, long receivedMs)
    {
        long slotStartMs = _clock.SlotStartMilliseconds(blockSlot);
        long tickMs = receivedMs < slotStartMs ? Math.Min(_clock.UnixMilliseconds, slotStartMs) : receivedMs;
        ulong timeMilliseconds = _runner.GenesisTime * 1000 + (ulong)Math.Max(0L, tickMs - _clock.SlotStartMilliseconds(0));
        if (timeMilliseconds > _runner.TimeMilliseconds)
        {
            _runner.OnTickMilliseconds(timeMilliseconds);
        }
    }

    /// <summary>Whether neither the node's clock nor fork-choice time has reached <paramref name="slot"/>, so the block must wait for its slot.</summary>
    /// <remarks>fork-choice.md on_block: future blocks wait until the clock or slot tick reaches their slot.</remarks>
    private bool IsBeforeItsSlot(ulong slot, Hash256 blockRoot)
    {
        if (slot <= _runner.CurrentSlot || _clock.UnixMilliseconds >= _clock.SlotStartMilliseconds(slot)) return false;

        if (_logger.IsDebug) _logger.Debug($"Deferring block {blockRoot} at slot {slot} until its slot starts");
        return true;
    }

    /// <inheritdoc/>
    public void OnSlotTick(ulong slot)
    {
        if (_earlyFuluBlock is { } early && slot > early.State.Slot)
            _earlyFuluBlock = null;
        ulong timeMilliseconds = (_runner.GenesisTime + slot * _spec.SecondsPerSlot) * 1000;
        if (timeMilliseconds > _runner.TimeMilliseconds)
        {
            _runner.OnTickMilliseconds(timeMilliseconds);
        }
        if (_config.EnableFastConfirmation)
        {
            ulong observedMilliseconds = _runner.GenesisTime * 1000 + (ulong)Math.Max(0L, _clock.UnixMilliseconds - _clock.SlotStartMilliseconds(0));
            _runner.OnFastConfirmation(observedMilliseconds);
        }
    }

    /// <summary>Spec <c>get_ptc</c> of the post-state of <paramref name="headRoot"/> for <paramref name="slot"/>.</summary>
    /// <returns>The committee's validator indices, or <c>null</c> when the head is not a held Gloas block or the slot is outside its window.</returns>
    internal ulong[]? GetPtc(Hash256 headRoot, ulong slot)
    {
        try
        {
            return _states.GetGloasBlockState(headRoot)?.GetPtc(slot, _spec).Indices;
        }
        catch (BeaconStateException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public ImportRefusal LastRefusal { get; private set; }

    /// <inheritdoc/>
    bool IBlockImporter.RejectGossip => RejectGossip;

    private bool RejectGossip { get; set; }

    /// <inheritdoc/>
    public HeadView ComputeHead()
    {
        ForkChoiceNode headNode = _runner.GetHeadNode();
        Hash256 head = headNode.Root;
        _states.PinHead(head);
        // After GetHeadNode, so the copy carries the weights this head was chosen by.
        ForkChoiceSnapshot? snapshot = _forkChoiceSnapshots is null && _proposerLookaheads is null ? null : _runner.Snapshot();
        _forkChoiceSnapshots?.Current = snapshot;
        AdoptHeadLineage(head);
        PublishProposerLookahead(head, snapshot);
        UpdateCanonicalIndex(head);
        return new HeadView(
            head,
            _runner.GetBlockSlot(head) ?? 0,
            // A pre-Gloas head is EMPTY and has no bid, so it keeps its own payload hash.
            headNode.PayloadStatus == ForkChoicePayloadStatus.Full ? _runner.GetExecutionBlockHash(head) : _runner.GetParentBlockHash(head) ?? _runner.GetExecutionBlockHash(head),
            CheckpointExecutionHash(_config.EnableFastConfirmation ? _runner.GetConfirmedRoot(head) : _runner.JustifiedCheckpoint.Root),
            CheckpointExecutionHash(_runner.FinalizedCheckpoint.Root),
            _runner.JustifiedCheckpoint,
            _runner.FinalizedCheckpoint,
            headNode.PayloadStatus == ForkChoicePayloadStatus.Full);
    }

    private Hash256? CheckpointExecutionHash(Hash256 root) => _runner.GetParentBlockHash(root) ?? _runner.GetExecutionBlockHash(root);

    /// <inheritdoc/>
    public void OnForkchoiceUpdated(Hash256 headRoot, Hash256 headExecutionHash, PayloadStatusV1 status)
    {
        if (status.Status == PayloadStatus.Valid)
            ValidateExecutionChain(headRoot, headExecutionHash);
        else if (status.Status == PayloadStatus.Invalid)
            _runner.InvalidateExecutionChain(headRoot, headExecutionHash, status.LatestValidHash);
    }

    private void ValidateExecutionChain(Hash256 root, Hash256 payloadHash)
    {
        if (_runner.ValidateExecutionChainAndGetPayloadRoot(root, payloadHash) is { } payloadRoot)
            _store.SetExecutionPayloadValid(payloadRoot);
    }

    /// <inheritdoc/>
    public void OnFinalized(CheckpointRef finalized)
    {
        ulong finalizedSlot = _runner.GetBlockSlot(finalized.Root) ?? BeaconStateAccessors.ComputeStartSlotAtEpoch(finalized.Epoch);

        // Chosen by slot, so a Fulu root never costs the Gloas getter a store read.
        bool gloasFinalized = _spec.IsGloasSlot(finalizedSlot);
        if (gloasFinalized && _states.GetGloasBlockState(finalized.Root) is { } gloasState)
        {
            PersistAnchor(finalized.Root, finalizedSlot, BeaconStateGloas.Encode(gloasState), gloasState.ValidatorBuffer!.Items);
            _states.PinGloas(finalized.Root, gloasState);
            // No Fulu block can extend the lineage below a Gloas finalized checkpoint; release its hasher trees and registry index.
            _lineageCache = new EpochCache(_committees);
        }
        else if (!gloasFinalized && _states.GetBlockState(finalized.Root) is { } finalizedState)
        {
            PersistAnchor(finalized.Root, finalizedSlot, BeaconStateFulu.Encode(finalizedState), finalizedState.ValidatorBuffer!.Items);
        }
        else if (_logger.IsDebug)
        {
            _logger.Debug($"Finalized state {finalized.Root} is not retained; the persisted anchor stays at its previous checkpoint");
        }

        _runner.Prune();
        PruneStore(finalizedSlot);
        // Replay after a restart starts from the persisted anchor, which stays behind when the finalized state was not retained;
        // with no anchor, a finalized block fork choice does not hold has no known slot, and the epoch start could be past it.
        ulong replaySlot = _store.TryGetAnchor(out _, out ulong anchorSlot) ? Math.Min(anchorSlot, finalizedSlot) : _runner.GetBlockSlot(finalized.Root) ?? 0;
        _store.PruneExecutionPayloadEnvelopes(_clock.CurrentEpoch, replaySlot);
        _store.PruneCanonicalBlocks(_clock.CurrentEpoch, replaySlot);
        // on_block refuses every block at or below the finalized epoch's start slot, even when that slot is empty.
        ulong neverImportable = Math.Max(finalizedSlot, BeaconStateAccessors.ComputeStartSlotAtEpoch(finalized.Epoch));
        _failedBlocks?.Prune(neverImportable);
        foreach ((Hash256 root, DeferredBlock deferred) in _deferred)
        {
            if (deferred.Slot <= neverImportable)
            {
                _deferred.Remove(root);
            }
        }
    }

    private void PersistAnchor(Hash256 root, ulong slot, byte[] stateSsz, Validator[] validators)
    {
        _store.PutState(root, stateSsz);
        _store.SetAnchor(root, slot);
        _pubkeys.FinalizeRegistry(validators);
        _pubkeys.Persist(_store, validators.Length);
    }

    /// <inheritdoc/>
    public bool? OnGossipAggregate(SignedAggregateAndProof aggregate)
    {
        try
        {
            _runner.OnAggregateAndProof(aggregate);
            return true;
        }
        catch (Exception e)
        {
            Metrics.BeaconChainForkChoiceRejections.Increment(GossipAggregateRejected);
            if (_logger.IsTrace) _logger.Trace($"Rejected gossip aggregate: {e.Message}");
            return IsGossipRejection(e) ? false : null;
        }
    }

    /// <inheritdoc/>
    public bool? OnGossipAggregate(SignedAggregateAndProofGloas aggregate)
    {
        try
        {
            _runner.OnAggregateAndProof(aggregate);
            return true;
        }
        catch (Exception e)
        {
            Metrics.BeaconChainForkChoiceRejections.Increment(GossipAggregateRejected);
            if (_logger.IsTrace) _logger.Trace($"Rejected Gloas gossip aggregate: {e.Message}");
            return IsGossipRejection(e) ? false : null;
        }
    }

    /// <inheritdoc/>
    public bool? OnGossipAttestation(Attestation attestation)
    {
        try
        {
            _runner.OnAttestation(attestation);
            return true;
        }
        catch (Exception e)
        {
            Metrics.BeaconChainForkChoiceRejections.Increment(GossipAttestationRejected);
            if (_logger.IsTrace) _logger.Trace($"Rejected gossip attestation: {e.Message}");
            return IsGossipRejection(e) ? false : null;
        }
    }

    /// <inheritdoc/>
    public bool? OnGossipAttesterSlashing(AttesterSlashing slashing)
    {
        try
        {
            ForkedBeaconState head = RequireSlashableIntersection(slashing.Attestation1!.AttestingIndices!, slashing.Attestation2!.AttestingIndices!);
            _runner.OnAttesterSlashing(slashing, gossipState: head);
            return true;
        }
        catch (Exception e)
        {
            Metrics.BeaconChainForkChoiceRejections.Increment(GossipAttesterSlashingRejected);
            if (_logger.IsTrace) _logger.Trace($"Rejected gossip attester slashing: {e.Message}");
            return IsGossipRejection(e) ? false : null;
        }
    }

    /// <inheritdoc/>
    public bool? OnGossipAttesterSlashing(AttesterSlashingGloas slashing)
    {
        try
        {
            ForkedBeaconState head = RequireSlashableIntersection(slashing.Attestation1!.AttestingIndices!, slashing.Attestation2!.AttestingIndices!);
            _runner.OnAttesterSlashing(slashing, gossipState: head);
            return true;
        }
        catch (Exception e)
        {
            Metrics.BeaconChainForkChoiceRejections.Increment(GossipAttesterSlashingRejected);
            if (_logger.IsTrace) _logger.Trace($"Rejected Gloas gossip attester slashing: {e.Message}");
            return IsGossipRejection(e) ? false : null;
        }
    }

    // p2p-interface.md attester_slashing: an intersecting index must be slashable in the head state before gossip is accepted.
    private ForkedBeaconState RequireSlashableIntersection(ulong[] first, ulong[] second)
    {
        // EIP-8560: on_attester_slashing must not run outside a block, even for a message queued before the fork.
        if (_spec.AttesterSlashingsDisabledAt(_runner.CurrentSlot))
            throw new ForkChoiceException("Attester slashings are disabled by EIP-8560");

        ForkedBeaconState state = _runner.GetHeldHeadState();
        ReadOnlySpan<Validator> validators = state switch
        {
            ForkedBeaconState.OfFulu fulu => fulu.State.ReadOnlyValidators,
            ForkedBeaconState.OfGloas gloas => gloas.State.ReadOnlyValidators,
            _ => throw new NotSupportedException("Unsupported head state"),
        };
        ulong epoch = BeaconStateAccessors.ComputeEpochAtSlot(state.Slot);

        HashSet<ulong> indices = [.. second];
        foreach (ulong index in first)
        {
            if (index < (ulong)validators.Length && indices.Contains(index) && validators[(int)index].IsSlashableValidator(epoch))
            {
                return state;
            }
        }

        // ethereum/consensus-specs p2p-interface.md: "[REJECT] At least one validator in the intersection is slashable".
        throw new ForkChoiceException("Attester slashing has no slashable validator") { RejectGossip = true };
    }

    /// <inheritdoc/>
    public bool? OnGossipPayloadAttestation(PayloadAttestationMessage message)
    {
        // on_payload_attestation_message returns before any check for a vote whose slot is not its block's, recording nothing.
        if (message.Data is not { BeaconBlockRoot: { } blockRoot } data || _runner.GetBlockSlot(blockRoot) != data.Slot)
        {
            return Refuse("it does not name a block fork choice holds at its slot");
        }

        try
        {
            _runner.OnPayloadAttestationMessage(message);
            return true;
        }
        catch (Exception e)
        {
            return Refuse(e.Message, IsGossipRejection(e));
        }

        bool? Refuse(string reason, bool reject = false)
        {
            Metrics.BeaconChainForkChoiceRejections.Increment(GossipPayloadAttestationRejected);
            if (_logger.IsTrace) _logger.Trace($"Rejected gossip payload attestation from validator {message.ValidatorIndex}: {reason}");
            return reject ? false : null;
        }
    }

    private static bool IsGossipRejection(Exception error) =>
        error is ForkChoiceException { RejectGossip: true } or BeaconStateException { RejectGossip: true };

    /// <summary>Feeds transition-verified body attestations and slashings to fork choice; refused operations are counted and skipped.</summary>
    /// <remarks>Completes <see cref="ForkChoiceRunner.OnBlock(SignedBeaconBlock, BeaconStateFulu, ExecutionStatus, IDataAvailabilityRule)"/>;
    /// votes follow <see cref="ForkChoiceRunner.OnBodyAttestation(Attestation, Hash256)"/> checks.</remarks>
    private void ApplyBodyOperations(BeaconBlockBody body, Hash256 blockRoot)
    {
        foreach (Attestation attestation in body.Attestations!)
        {
            try
            {
                _runner.OnBodyAttestation(attestation, blockRoot);
            }
            catch (Exception e) when (e is ForkChoiceException or BeaconStateException)
            {
                // Body attestations may reference targets outside our block tree; that does not
                // invalidate the block (the transition already accepted it).
                Metrics.BeaconChainForkChoiceRejections.Increment(BodyAttestationRejected);
                if (_logger.IsTrace) _logger.Trace($"Skipped body attestation: {e.Message}");
            }
        }

        foreach (AttesterSlashing slashing in body.AttesterSlashings!)
        {
            try
            {
                _runner.OnAttesterSlashing(slashing, verifySignatures: false);
            }
            catch (Exception e) when (e is ForkChoiceException or BeaconStateException)
            {
                Metrics.BeaconChainForkChoiceRejections.Increment(BodyAttesterSlashingRejected);
                if (_logger.IsTrace) _logger.Trace($"Skipped body attester slashing: {e.Message}");
            }
        }
    }

    /// <remarks>Fork choice applies payload attestations during OnBlock; they must not be replayed here.</remarks>
    private void ApplyBodyOperations(BeaconBlockBodyGloas body, Hash256 blockRoot)
    {
        foreach (AttestationGloas attestation in body.Attestations!)
        {
            try
            {
                _runner.OnBodyAttestation(attestation, blockRoot);
            }
            catch (Exception e) when (e is ForkChoiceException or BeaconStateException)
            {
                Metrics.BeaconChainForkChoiceRejections.Increment(BodyAttestationRejected);
                if (_logger.IsTrace) _logger.Trace($"Skipped body attestation: {e.Message}");
            }
        }

        foreach (AttesterSlashingGloas slashing in body.AttesterSlashings!)
        {
            try
            {
                _runner.OnAttesterSlashing(slashing, verifySignatures: false);
            }
            catch (Exception e) when (e is ForkChoiceException or BeaconStateException)
            {
                Metrics.BeaconChainForkChoiceRejections.Increment(BodyAttesterSlashingRejected);
                if (_logger.IsTrace) _logger.Trace($"Skipped body attester slashing: {e.Message}");
            }
        }
    }

    /// <summary>Moves the live lineage onto the new head after a reorg, with fresh per-lineage caches.</summary>
    /// <remarks>A Gloas head has no Fulu lineage to adopt; the Fulu lineage stays on the last Fulu block it followed.</remarks>
    private void AdoptHeadLineage(Hash256 head)
    {
        // Without a Fulu lineage (a Gloas anchor) there is none to move.
        if (_states.LineageRoot is not { } lineageRoot || _states.LineageState is not { } lineageState
            || head == lineageRoot || _runner.GetBlockSlot(head) is ulong headSlot && _spec.IsGloasSlot(headSlot))
        {
            return;
        }

        // A head that fell back to an ancestor (phase0/fork-choice.md filter_block_tree) is no fork: the next block still extends the lineage.
        // An invalid lineage root is not: invalidation also marks every descendant, so no block can extend it again.
        if (_runner.GetBlockExecutionStatus(lineageRoot) != ExecutionStatus.Invalid && IsStrictAncestor(head, lineageRoot))
        {
            if (_logger.IsDebug) _logger.Debug($"Head {head} at slot {_runner.GetBlockSlot(head)} is an ancestor of lineage {lineageRoot}; lineage stays");
            return;
        }

        BeaconStateFulu? headState = _states.GetBlockState(head);
        if (headState is null)
        {
            // Imports building on this head fall back to the fork path until its state is seen again.
            if (_logger.IsWarn) _logger.Warn($"Reorg to {head} whose post-state is not retained; lineage stays at {lineageRoot}");
            return;
        }

        if (_logger.IsInfo) _logger.Info($"Beacon chain reorg: adopting head {head} at slot {_runner.GetBlockSlot(head)} (was {lineageRoot})");
        _states.Retain(lineageRoot, lineageState);
        _states.SetLineage(head, headState);
        _lineageCache = new EpochCache(_committees) { Hasher = new CachedBeaconStateHasher() };
        // Unknown here; forces retention at the next epoch advance, which is harmless.
        _lineageBlockStartsEpoch = true;
    }

    private bool IsStrictAncestor(Hash256 ancestor, Hash256 root)
    {
        if (_runner.GetBlockSlot(ancestor) is not ulong ancestorSlot)
        {
            return false;
        }

        foreach (ProtoNode node in _runner.EnumerateAncestors(root))
        {
            if (node.Slot <= ancestorSlot)
            {
                return node.Root == ancestor && root != ancestor;
            }
        }

        return false;
    }

    private void PublishProposerLookahead(Hash256 head, ForkChoiceSnapshot? snapshot)
    {
        if (_proposerLookaheads is null || snapshot is null)
        {
            return;
        }

        (ulong epoch, ulong[]? lookahead) = head == _states.LineageRoot && _states.LineageState is { } lineageState
            ? (lineageState.GetCurrentEpoch(), lineageState.ProposerLookahead)
            : _states.GetGloasBlockState(head) is { } gloasState ? (gloasState.GetCurrentEpoch(), gloasState.ProposerLookahead) : default;
        if (lookahead is null)
        {
            return;
        }

        // The head is a node of the snapshot, so a root is always found.
        Hash256 dependentRoot = ProposerLookaheadSnapshot.FindDependentRoot(snapshot.Nodes, head, BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch))!;
        _proposerLookaheads.Current = new ProposerLookaheadSnapshot(epoch, dependentRoot, lookahead);
    }

    /// <summary>Reconciles the canonical index with head ancestry, removing skipped and higher slots. Stops below the first clean canonical ancestor, caps stale-tail reads at the clock's next slot, and applies changes atomically so interruption preserves the previous index.</summary>
    private void UpdateCanonicalIndex(Hash256 head)
    {
        if (head == _canonicalHead)
        {
            return;
        }

        List<(ulong Slot, Hash256? Root)> changes = [];
        ulong? headSlot = null;
        ulong? childSlot = null;
        bool childWasCanonical = false;
        foreach (ProtoNode node in _runner.EnumerateAncestors(head))
        {
            headSlot ??= node.Slot;
            // Above the head, clear up to the index's top slot; below it, the slots between this block and its child.
            ulong clearTo = childSlot is ulong child ? child - 1 : Math.Max(Math.Min(_canonicalIndexTopSlot, _clock.CurrentSlot + 1), node.Slot);
            bool skippedSlotsWereEmpty = true;
            foreach (ulong slot in _store.EnumerateCanonicalSlots(node.Slot + 1, clearTo))
            {
                if (_store.TryGetCanonicalRoot(slot, out _))
                {
                    changes.Add((slot, null));
                    skippedSlotsWereEmpty = false;
                }
            }

            if (childWasCanonical && skippedSlotsWereEmpty)
            {
                break;
            }

            childWasCanonical = _store.TryGetCanonicalRoot(node.Slot, out Hash256? existing) && existing == node.Root;
            if (!childWasCanonical)
            {
                changes.Add((node.Slot, node.Root));
            }

            childSlot = node.Slot;
        }

        ulong topSlot = headSlot ?? _canonicalIndexTopSlot;
        _store.ApplyCanonicalIndexChanges(changes, topSlot);
        _canonicalHead = head;
        _canonicalIndexTopSlot = topSlot;
    }

    private void PruneStore(ulong finalizedSlot)
    {
        List<Hash256>? finalizedRoots = null;
        int pruned = 0;
        foreach ((Hash256 root, ulong slot) in _unfinalized)
        {
            if (slot > finalizedSlot)
            {
                continue;
            }

            (finalizedRoots ??= []).Add(root);
            if (!_store.TryGetCanonicalRoot(slot, out Hash256? canonical) || canonical != root)
            {
                _store.DeleteBlock(root);
                pruned++;
            }
        }

        if (finalizedRoots is not null)
        {
            foreach (Hash256 root in finalizedRoots)
            {
                _unfinalized.Remove(root);
            }
        }

        _store.AdvancePrunedThroughSlot(finalizedSlot);

        if (pruned > 0 && _logger.IsDebug) _logger.Debug($"Pruned {pruned} non-canonical blocks below finalized slot {finalizedSlot}");
    }

    /// <summary>Captures one import's execution verdict. A shared notifier field could substitute another caller's VALID verdict for SYNCING, which fork choice cannot later invalidate; per-import ownership prevents that race.</summary>
    private sealed class ImportVerdict(IEngineDriver engine) : INewPayloadNotifier
    {
        /// <summary>The verdict for this import, optimistic until the hook produces one.</summary>
        public ExecutionStatus Status { get; private set; } = ExecutionStatus.Optimistic;
        public Hash256? LatestValidHash { get; private set; }

        public ExecutionStatus NotifyNewPayload(BeaconBlockBody body)
        {
            Status = engine.NotifyNewPayload(body, out Hash256? latestValidHash);
            LatestValidHash = latestValidHash;
            return Status;
        }

        public ExecutionStatus NotifyNewPayload(ExecutionPayloadGloas payload, Hash256?[] versionedHashes, Hash256 parentBeaconBlockRoot, ExecutionRequestsGloas executionRequests) =>
            Status = engine.NotifyNewPayload(payload, versionedHashes, parentBeaconBlockRoot, executionRequests);
    }
}

/// <inheritdoc cref="IBlockImporterFactory"/>
/// <remarks>Uses <see cref="CustodySamplingAvailability"/> for Fulu blocks and <see cref="GloasCustodySamplingAvailability"/>
/// for Gloas envelopes, backed by gossip columns and discovery identity. Vector-only <see cref="FullColumnSetAvailability"/> is unreachable here.</remarks>
/// <param name="pool">Supplies locally held columns.</param>
/// <param name="clock">Shared with range sync for availability-window and future-slot bounds.</param>
/// <param name="discovery">Supplies custody identity; null leaves it unknown, so blob blocks remain unavailable.</param>
/// <param name="forkChoiceSnapshots">Receives fork-choice snapshots; null publishes nothing.</param>
/// <param name="proposerLookaheads">Receives the head proposer lookahead; null publishes nothing.</param>
/// <param name="failedBlocks">Receives roots refused for validation failure; null records nothing.</param>
public sealed class BlockImporterFactory(
    BeaconChainSpec spec,
    BeaconChainStore store,
    PubkeyCache pubkeys,
    IEngineDriver engine,
    IBeaconChainConfig config,
    ILogManager logManager,
    DataColumnSidecarPool pool,
    SlotClock clock,
    CommitteeCacheLru committees,
    BeaconDiscovery? discovery = null,
    ForkChoiceSnapshotHolder? forkChoiceSnapshots = null,
    ProposerLookaheadHolder? proposerLookaheads = null,
    FailedBlockRoots? failedBlocks = null,
    ColumnGossipRouter? columnRouter = null) : IBlockImporterFactory
{
    public IBlockImporter Create(ForkedBeaconState anchorState, ForkedSignedBeaconBlock anchorBlock, Hash256 anchorRoot)
    {
        DiscoveryNodeCustodySource custody = new(discovery);
        return new BlockImporter(
            spec,
            store,
            pubkeys,
            engine,
            config,
            logManager,
            new CustodySamplingAvailability(custody, new DataColumnPoolSource(pool), clock),
            new GloasCustodySamplingAvailability(custody, pool, clock, spec).IsDataAvailable,
            clock,
            anchorState,
            anchorBlock,
            anchorRoot,
            forkChoiceSnapshots,
            proposerLookaheads,
            failedBlocks,
            committees)
        {
            RecoverLocalColumns = block =>
            {
                if (engine is not EngineDriver driver) return [];
                DataColumnSidecar[] columns = driver.GetLocalColumns(block).GetAwaiter().GetResult();
                Hash256 root = SszRoots.HashTreeRoot(block.Message!);
                foreach (DataColumnSidecar column in columns) pool.Add(root, block.Message!.Slot, column);
                return columns;
            },
            PublishLocalColumns = columnRouter is null ? null : columnRouter.PublishLocalColumns,
        };
    }

}
