// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Hashing;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Logging;

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
namespace Nethermind.BeaconChain.Sync;

/// <summary>
/// The block post-states retained for fork choice (the spec store's <c>block_states</c>), backed by
/// three tiers: the live canonical-lineage state, an LRU of cloned epoch-boundary and fork-branch
/// states, and the state snapshots persisted in the <see cref="BeaconChainStore"/>.
/// </summary>
/// <remarks>
/// Fork choice only ever resolves states of checkpoint roots (justified balances, target checkpoint
/// states), which are epoch-boundary blocks of recent epochs, so a small LRU of the states retained
/// around epoch boundaries suffices. States falling out of all tiers make the corresponding (old or
/// exotic-fork) roots unprocessable, which is acceptable below finality. Not thread-safe; owned by
/// the import worker. Fulu checkpoint candidates also go to an epoch-boundary tier that persists what it evicts above
/// finality, as the Gloas one below does, so a missing state is regenerated from at most one epoch of stored blocks.
/// <para/>
/// Post-Gloas states live in a tier of their own (<see cref="RetainGloas"/>): every recent Gloas
/// block's post-state, not only epoch boundaries, because an execution payload envelope is verified
/// against the frozen post-state of exactly the block it names, one slot after that block. Gloas
/// checkpoint candidates are also kept in a small epoch-boundary tier, as the Fulu ones are in the LRU
/// above, so a justified root resolved first epochs later has not aged out with the per-block tier.
/// The finalized Gloas checkpoint's state is pinned (<see cref="PinGloas"/>) and never ages out, and so are the two
/// latest justified ones, of which the next finalized checkpoint is one: before a checkpoint candidate can evict a
/// boundary entry, the root <paramref name="justifiedRoot"/> names is pinned while its state is still held. So is the head's (<see cref="PinHead"/>). A persisted
/// Gloas state is read back from the store only for a root <paramref name="isGloasBlock"/> accepts, into the per-block
/// tier, so the read never evicts a checkpoint candidate unpinned. An undecodable persisted state of either fork is logged and treated as absent.
/// A checkpoint candidate evicted from the boundary tier while <paramref name="isAboveFinalized"/> holds is persisted,
/// because a root first justified after leaving both tiers is resolvable only from the store. With finality two or three
/// epochs behind, a canonical candidate is usually finalized before eight later ones evict it; under non-finality this
/// writes about one state per epoch beyond the tier's span.
/// <para/>
/// A node started from a Gloas anchor has no Fulu lineage: <see cref="LineageRoot"/> and
/// <see cref="LineageState"/> are then <c>null</c>.
/// </remarks>
/// <param name="isGloasBlock">Whether fork choice holds the root at a Gloas slot; bounds which roots may cost a store read.</param>
/// <param name="justifiedRoot">Fork choice's justified checkpoint root, whose Gloas state must outlive the boundary tier until finalization passes it.</param>
/// <param name="isAboveFinalized">Whether fork choice holds the root above the finalized checkpoint's start slot, so it can still become justified.</param>
internal sealed class PostStateCache(
    BeaconChainStore store,
    BeaconChainSpec spec,
    Hash256? lineageRoot,
    BeaconStateFulu? lineageState,
    Func<Hash256, bool>? isGloasBlock = null,
    Func<Hash256>? justifiedRoot = null,
    ILogManager? logManager = null,
    Func<Hash256, bool>? isAboveFinalized = null,
    PubkeyCache? pubkeys = null,
    Func<Hash256, IEnumerable<Hash256>>? ancestors = null,
    CommitteeCacheLru? committees = null) : IForkChoiceStateProvider, IGloasBlockStateProvider
{
    private readonly CommitteeCacheLru _committees = committees ?? new(CommitteeCacheLru.DefaultCapacity);
    private readonly ILogger _logger = (logManager ?? LimboLogs.Instance).GetClassLogger<PostStateCache>();

    private const int RetainedStateCount = 8;

    // A regenerated state is asked for again by its siblings or votes, but lives apart, so a run of regenerations never pushes out the states of live blocks.
    private const int RegeneratedStateCount = 2;

    /// <summary>Byte offset of <c>slot</c> in a persisted state, the same in the Fulu and Gloas layouts: <c>genesis_time</c> (8) plus <c>genesis_validators_root</c> (32).</summary>
    private const int StateSlotOffset = 40;

    // Late envelopes regenerate from the separately retained checkpoint states.
    private const int RetainedGloasStateCount = 4;

    private readonly LruCache<Hash256, BeaconStateFulu> _retained = new(RetainedStateCount, nameof(PostStateCache));
    private readonly BoundaryTier<BeaconStateFulu> _retainedBoundaries = new(store, isAboveFinalized, BeaconStateFulu.Encode, nameof(PostStateCache) + "Boundaries", (logManager ?? LimboLogs.Instance).GetClassLogger<PostStateCache>());
    private readonly LruCache<Hash256, BeaconStateGloas> _retainedGloas = new(RetainedGloasStateCount, nameof(PostStateCache) + "Gloas");
    private readonly LruCache<Hash256, ForkedBeaconState> _regenerated = new(RegeneratedStateCount, nameof(PostStateCache) + "Regenerated");
    private readonly BoundaryTier<BeaconStateGloas> _retainedGloasBoundaries = new(store, isAboveFinalized, BeaconStateGloas.Encode, nameof(PostStateCache) + "GloasBoundaries", (logManager ?? LimboLogs.Instance).GetClassLogger<PostStateCache>());

    private Hash256? _pinnedGloasRoot;
    private BeaconStateGloas? _pinnedGloasState;
    private Hash256? _pinnedJustifiedRoot;
    private BeaconStateGloas? _pinnedJustifiedState;
    private Hash256? _previousJustifiedRoot;
    private BeaconStateGloas? _previousJustifiedState;
    private Hash256? _pinnedHeadRoot;
    private BeaconStateGloas? _pinnedHeadState;

    public Hash256? LineageRoot { get; private set; } = lineageRoot;
    public BeaconStateFulu? LineageState { get; private set; } = lineageState;

    /// <summary>Replaces the lineage with a new (root, state) pair, e.g. after adopting a reorged head.</summary>
    public void SetLineage(Hash256 root, BeaconStateFulu state)
    {
        LineageRoot = root;
        LineageState = state;
    }

    /// <summary>Adds a post-state to the retained LRU. The state must not be mutated afterwards.</summary>
    /// <param name="checkpointCandidate">Whether the block can be an epoch's checkpoint block, so its state also goes to the epoch-boundary tier.</param>
    public void Retain(Hash256 blockRoot, BeaconStateFulu state, bool checkpointCandidate = false)
    {
        _retained.Set(blockRoot, state);
        if (checkpointCandidate)
        {
            _retainedBoundaries.Set(blockRoot, new RetainedState<BeaconStateFulu>(blockRoot, state));
        }
    }

    /// <inheritdoc/>
    public BeaconStateFulu? GetBlockState(Hash256 blockRoot) => GetHeldBlockState(blockRoot) ?? Regenerate(blockRoot, hold: true);

    BeaconStateFulu? IForkChoiceStateProvider.GetHeldBlockState(Hash256 blockRoot) => GetHeldBlockState(blockRoot);

    /// <summary>The post-state of <paramref name="blockRoot"/> if it is held, without regenerating it from stored blocks.</summary>
    internal BeaconStateFulu? GetHeldBlockState(Hash256 blockRoot) => GetHeldBlockState(blockRoot, readStore: true);

    /// <inheritdoc cref="GetHeldBlockState(Hash256)"/>
    /// <param name="blockRoot">The block root.</param>
    /// <param name="readStore">Whether a state persisted in the store counts as held; otherwise only the tiers in memory are read.</param>
    internal BeaconStateFulu? GetHeldBlockState(Hash256 blockRoot, bool readStore)
    {
        if (_retained.TryGet(blockRoot, out BeaconStateFulu? retained))
        {
            return retained;
        }

        if (_retainedBoundaries.TryGet(blockRoot, out RetainedState<BeaconStateFulu> boundary))
        {
            return boundary.State;
        }

        if (_regenerated.TryGet(blockRoot, out ForkedBeaconState? regenerated) && regenerated is ForkedBeaconState.OfFulu { State: BeaconStateFulu regeneratedState })
        {
            return regeneratedState;
        }

        if (blockRoot == LineageRoot)
        {
            return LineageState;
        }

        // A Gloas snapshot is not this root's Fulu state, so it is refused by its slot before a full decode; the Gloas getter serves it.
        if (readStore && store.TryGetState(blockRoot, out byte[]? ssz) && !IsGloasSnapshot(ssz) && DecodePersisted(blockRoot, ssz) is ForkedBeaconState.OfFulu { State: BeaconStateFulu state })
        {
            _retained.Set(blockRoot, state);
            return state;
        }

        return null;
    }

    /// <summary>The post-state of the Gloas block <paramref name="blockRoot"/>, regenerated from stored blocks when it is not held.</summary>
    /// <remarks>For block import only; gossip validation reads held states through <see cref="GetGloasBlockState"/>.</remarks>
    internal BeaconStateGloas? GetOrRegenerateGloasBlockState(Hash256 blockRoot) =>
        GetGloasBlockState(blockRoot) ?? (isGloasBlock?.Invoke(blockRoot) == true ? (RegenerateForked(blockRoot, hold: true) as ForkedBeaconState.OfGloas)?.State : null);

    private BeaconStateFulu? Regenerate(Hash256 blockRoot, bool hold) =>
        isGloasBlock?.Invoke(blockRoot) == true ? null : (RegenerateForked(blockRoot, hold) as ForkedBeaconState.OfFulu)?.State;

    /// <summary>consensus-specs v1.7.0-beta.2 fork choice <c>on_block</c> requires every known parent's post-state.
    /// Replays at most <see cref="BeaconChainSpec.SlotsPerEpoch"/> already validated stored blocks on a clone of the nearest held ancestor, bounded by the fork-choice root.</summary>
    /// <remarks>
    /// specs/gloas/fork-choice.md <c>on_block</c> keeps one state per block, the same for a full or an empty parent: a child
    /// applies its parent's payload from its own body (specs/gloas/beacon-chain.md <c>process_parent_execution_payload</c>),
    /// so stored blocks alone rebuild a Gloas state, across the Fulu-to-Gloas upgrade when the held ancestor is a Fulu state.
    /// The bound holds because the checkpoint block state of every epoch above finality stays in a boundary tier or the store,
    /// so only the blocks after the checkpoint block of the target's epoch need replay.
    /// </remarks>
    /// <param name="hold">Whether the regenerated state joins the tier block import reads, or is only handed to the caller.</param>
    private ForkedBeaconState? RegenerateForked(Hash256 blockRoot, bool hold)
    {
        if (ancestors is null || pubkeys is null)
        {
            return null;
        }

        List<Hash256> replay = [];
        ForkedBeaconState? ancestorState = null;
        foreach (Hash256 root in ancestors(blockRoot))
        {
            if (root != blockRoot && GetHeldForkedState(root) is { } held)
            {
                ancestorState = held;
                break;
            }

            if ((ulong)replay.Count == spec.SlotsPerEpoch)
            {
                if (_logger.IsWarn) _logger.Warn($"Cannot regenerate the post-state of {blockRoot}: no ancestor state is held within {spec.SlotsPerEpoch} blocks");
                return null;
            }

            replay.Add(root);
        }

        if (ancestorState is null)
        {
            if (replay.Count > 0 && _logger.IsWarn) _logger.Warn($"Cannot regenerate the post-state of {blockRoot}: no ancestor state down to the fork-choice root is held");
            return null;
        }

        long started = Stopwatch.GetTimestamp();
        // A held state is frozen, and upgrade_to_gloas aliases the Fulu state's arrays.
        ForkedBeaconState state = ancestorState switch
        {
            ForkedBeaconState.OfGloas gloas => new ForkedBeaconState.OfGloas(gloas.State.Clone()),
            ForkedBeaconState.OfFulu fulu => new ForkedBeaconState.OfFulu(fulu.State.Clone()),
            _ => throw new NotSupportedException($"Unhandled state {ancestorState.GetType().Name}"),
        };
        EpochCache cache = new(_committees) { Hasher = new CachedBeaconStateHasher() };
        try
        {
            for (int i = replay.Count - 1; i >= 0; i--)
            {
                if (!store.TryGetForkedBlock(replay[i], out ForkedSignedBeaconBlock? block))
                {
                    if (_logger.IsWarn) _logger.Warn($"Cannot regenerate the post-state of {blockRoot}: its ancestor {replay[i]} is not stored");
                    return null;
                }

                state = ForkedStateTransition.Apply(state, block, cache, pubkeys, ReplayedPayload.Instance, spec, validateResult: true, verifySignatures: false);
            }
        }
        catch (Exception e) when (e is BeaconStateException or InvalidOperationException)
        {
            if (_logger.IsWarn) _logger.Warn($"Cannot regenerate the post-state of {blockRoot}: stored block replay failed");
            return null;
        }

        if (hold)
        {
            _regenerated.Set(blockRoot, state);
        }

        if (_logger.IsDebug) _logger.Debug($"Regenerated the post-state of {blockRoot} at slot {state.Slot} by replaying {replay.Count} stored blocks in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
        return state;
    }

    private ForkedBeaconState? GetHeldForkedState(Hash256 blockRoot) =>
        isGloasBlock?.Invoke(blockRoot) == true
            ? GetGloasBlockState(blockRoot) is { } gloas ? new ForkedBeaconState.OfGloas(gloas) : null
            : GetHeldBlockState(blockRoot) is { } fulu ? new ForkedBeaconState.OfFulu(fulu) : null;

    private bool IsGloasSnapshot(byte[] ssz) =>
        ssz.Length >= StateSlotOffset + sizeof(ulong) && SignedBeaconBlockCodec.IsGloasSlot(BinaryPrimitives.ReadUInt64LittleEndian(ssz.AsSpan(StateSlotOffset)), spec);

    /// <inheritdoc/>
    /// <remarks>A regenerated state is already the caller's own copy, so it is not held: a copy fork choice asks for never pushes out the state an import needs.</remarks>
    public BeaconStateFulu? CopyBlockState(Hash256 blockRoot) => GetHeldBlockState(blockRoot)?.Clone() ?? Regenerate(blockRoot, hold: false);

    /// <summary>
    /// Retains a Gloas block's post-state under its block root, frozen: the state must not be
    /// mutated afterwards, or an envelope for that block will be verified against a state its
    /// builder never saw. A lineage that keeps advancing in place retains a clone, not itself.
    /// </summary>
    /// <param name="checkpointCandidate">Whether the block can be an epoch's checkpoint block, so its state also goes to the epoch-boundary tier.</param>
    public void RetainGloas(Hash256 blockRoot, BeaconStateGloas state, bool checkpointCandidate = false)
    {
        _retainedGloas.Set(blockRoot, state);
        if (checkpointCandidate)
        {
            PinJustified();
            _retainedGloasBoundaries.Set(blockRoot, new RetainedState<BeaconStateGloas>(blockRoot, state));
        }
    }

    /// <summary>Pins the finalized Gloas checkpoint's post-state, replacing the previous pin; the state must not be mutated afterwards.</summary>
    /// <remarks>Also releases the outgoing justified state, which was kept only until finalization moved.</remarks>
    public void PinGloas(Hash256 blockRoot, BeaconStateGloas state)
    {
        _retained.Clear();
        _retainedBoundaries.Clear();
        _regenerated.Clear();
        LineageRoot = null;
        LineageState = null;
        _pinnedGloasRoot = blockRoot;
        _pinnedGloasState = state;
        _previousJustifiedRoot = null;
        _previousJustifiedState = null;
    }

    /// <summary>Pins the head's held Gloas post-state, replacing the previous pin, so blocks imported off the head never evict it.</summary>
    /// <remarks>A head whose Gloas state is not held keeps the previous pin, so the pin never costs a store read or more than one state.</remarks>
    public void PinHead(Hash256 headRoot)
    {
        if (headRoot != _pinnedHeadRoot && GetHeldGloasBlockState(headRoot) is { } state)
        {
            _pinnedHeadRoot = headRoot;
            _pinnedHeadState = state;
        }
    }

    /// <summary>Pins justified state and retains the outgoing justification for one more change. Epoch weighing can finalize it during the same import that justifies its successor, before OnFinalized reads it.</summary>
    private void PinJustified()
    {
        if (justifiedRoot?.Invoke() is not { } root || root == _pinnedJustifiedRoot)
        {
            return;
        }

        if (GetGloasBlockState(root) is { } state)
        {
            _previousJustifiedRoot = _pinnedJustifiedRoot;
            _previousJustifiedState = _pinnedJustifiedState;
            _pinnedJustifiedRoot = root;
            _pinnedJustifiedState = state;
        }
    }

    /// <inheritdoc/>
    public BeaconStateGloas? GetGloasBlockState(Hash256 blockRoot) => GetHeldGloasBlockState(blockRoot) ?? ReadPersistedGloasState(blockRoot);

    /// <summary>The post-state of the Gloas block <paramref name="blockRoot"/> if a tier holds it, without reading the store.</summary>
    internal BeaconStateGloas? GetHeldGloasBlockState(Hash256 blockRoot)
    {
        if (blockRoot == _pinnedGloasRoot)
        {
            return _pinnedGloasState;
        }

        if (blockRoot == _pinnedJustifiedRoot)
        {
            return _pinnedJustifiedState;
        }

        if (blockRoot == _previousJustifiedRoot)
        {
            return _previousJustifiedState;
        }

        if (blockRoot == _pinnedHeadRoot)
        {
            return _pinnedHeadState;
        }

        if (_retainedGloas.TryGet(blockRoot, out BeaconStateGloas? retained))
        {
            return retained;
        }

        if (_retainedGloasBoundaries.TryGet(blockRoot, out RetainedState<BeaconStateGloas> boundary))
        {
            return boundary.State;
        }

        if (_regenerated.TryGet(blockRoot, out ForkedBeaconState? regenerated) && regenerated is ForkedBeaconState.OfGloas { State: BeaconStateGloas regeneratedState })
        {
            return regeneratedState;
        }

        return null;
    }

    private BeaconStateGloas? ReadPersistedGloasState(Hash256 blockRoot)
    {
        if (isGloasBlock?.Invoke(blockRoot) == true
            && store.TryGetState(blockRoot, out byte[]? ssz)
            && DecodePersisted(blockRoot, ssz) is ForkedBeaconState.OfGloas { State: BeaconStateGloas state })
        {
            _retainedGloas.Set(blockRoot, state);
            return state;
        }

        return null;
    }

    private ForkedBeaconState? DecodePersisted(Hash256 blockRoot, byte[] ssz)
    {
        try
        {
            return BeaconStateCodec.DecodeForked(ssz, spec);
        }
        catch (Exception e) when (e is BeaconStateException or InvalidDataException or NotSupportedException)
        {
            // A corrupt local snapshot must not fail every import or envelope naming this root.
            if (_logger.IsWarn) _logger.Warn($"Ignoring the undecodable persisted state of {blockRoot}: {e.Message}");
            return null;
        }
    }

    private readonly record struct RetainedState<TState>(Hash256 Root, TState State);

    private sealed class ReplayedPayload : INewPayloadNotifier
    {
        public static readonly ReplayedPayload Instance = new();

        public ExecutionStatus NotifyNewPayload(BeaconBlockBody body) => ExecutionStatus.Optimistic;
    }

    /// <summary>An epoch-boundary tier, which persists a checkpoint candidate it evicts while that root can still become justified.</summary>
    private sealed class BoundaryTier<TState>(BeaconChainStore store, Func<Hash256, bool>? isAboveFinalized, Func<TState, byte[]> encode, string name, ILogger logger)
        : LruCache<Hash256, RetainedState<TState>>(RetainedStateCount, name)
    {
        protected override void Evict(RetainedState<TState> evicted)
        {
            // Also raised when a retained root is set again, which evicts nothing.
            if (Contains(evicted.Root) || isAboveFinalized?.Invoke(evicted.Root) != true)
            {
                return;
            }

            store.PutState(evicted.Root, encode(evicted.State));
            if (logger.IsDebug) logger.Debug($"Persisted the evicted checkpoint candidate state of {evicted.Root}");
        }
    }
}
