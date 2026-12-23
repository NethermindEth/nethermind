// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.PersistedSnapshots.Storage;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

[assembly: InternalsVisibleTo("Nethermind.Benchmark")]
[assembly: InternalsVisibleTo("Nethermind.State.Flat.Test")]
[assembly: InternalsVisibleTo("Nethermind.State.Flat.History")]
[assembly: InternalsVisibleTo("Nethermind.State.Flat.History.Test")]
[assembly: InternalsVisibleTo("Nethermind.Synchronization.Test")]

namespace Nethermind.State.Flat;

public class PersistenceManager(
    IFlatDbConfig configuration,
    ICompactionSchedule schedule,
    IStateHeaderProvider finalizedStateProvider,
    IPersistence persistence,
    ISnapshotRepository snapshotRepository,
    IStatePersistenceBarrier persistenceBarrier,
    ILogManager logManager,
    IPersistedSnapshotCompactor compactor,
    IPersistedSnapshotLoader loader,
    IProcessExitSource processExitSource,
    IPersistTarget persistTarget,
    IFlatPersistenceCaptureHook? captureHook = null) : IPersistenceManager, IDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<PersistenceManager>();
    // Linked to process exit so the conversion loop below cancels at shutdown-start —
    // before DI disposal order matters — letting the owning FlatDbManager.RunPersistence task drain.
    private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(processExitSource.Token);
    private readonly ulong _minReorgDepth = configuration.MinReorgDepth;
    private readonly int _maxInMemoryBaseSnapshotCount = configuration.MaxInMemoryBaseSnapshotCount;
    // Force-persist backstop depth: the long-finality window when enabled (the persisted tier serves
    // deep reorgs), otherwise the smaller non-long-finality MaxReorgDepth. Raised to at least one
    // CompactSize above MinReorgDepth so the normal finalized-persistence trigger (which engages around
    // MinReorgDepth) always has room to act before the backstop fires. This lets MinReorgDepth be
    // configured at or above the backstop without the two thresholds colliding — the backstop is
    // adjusted up accordingly.
    private readonly ulong _backstopReorgDepth = Math.Max(
        configuration.EnableLongFinality ? configuration.LongFinalityMaxReorgDepth : configuration.MaxReorgDepth,
        configuration.MinReorgDepth + configuration.CompactSize);
    private readonly ulong _compactSize = configuration.CompactSize;
    private readonly long _maxInMemorySnapshotBytes = (long)configuration.MaxInMemorySnapshotBytes;
    private readonly bool _enableLongFinality = configuration.EnableLongFinality;
    // Under long finality a forced fold waits one CompactSize past the backstop, so a fold of at most CompactSize
    // keeps the new base at or below the EIP-8252 window floor (head - backstop) and every
    // in-window post-state stays reconstructable — including the last finalized block's, which a reorg may fork at.
    // A wider bulk-imported base is persisted whole; it never held per-block states, so no stored state is lost.
    private ulong ForcedPersistDepth => _backstopReorgDepth.SaturatingAdd(_enableLongFinality ? _compactSize : 0);
    // SemaphoreSlim rather than a Lock: the AddToPersistence drain awaits the compactor's async
    // Enqueue while holding the mutex, which a Lock.Scope (a ref struct) cannot span.
    private readonly SemaphoreSlim _persistenceLock = new(1, 1);
    // The last persist's page-cache drop of its base blob ranges; joined by the next one and on dispose.
    private Task _droppingBlobRanges = Task.CompletedTask;
    private StateId? _lastWarnedStall;
    private bool _warnedHeldPastBackstop;
    private const int InitialShutdownTailCapacity = 256;
    private static readonly StableStringLabel _stateNodesLabel = StableStringLabel.Get("state_nodes");
    private static readonly StableStringLabel _storageNodesLabel = StableStringLabel.Get("storage_nodes");

    // StateId is a 40-byte struct (ulong + ValueHash256), so a direct field read/write is not atomic and
    // query threads calling GetCurrentPersistedStateId could observe a torn (BlockNumber, StateRoot) pair
    // while the persistence worker updates it. Publish it as an immutable boxed reference and access it via
    // Volatile — reference assignment is atomic and the box is never mutated after creation.
    private StrongBox<StateId> _currentPersistedState = new(StateId.PreGenesis);

    private StateId CurrentPersistedStateId
    {
        get => Volatile.Read(ref _currentPersistedState).Value;
        set => Volatile.Write(ref _currentPersistedState, new StrongBox<StateId>(value));
    }

    public IPersistence.IPersistenceReader LeaseReader(ReaderFlags flags = ReaderFlags.None) => persistence.CreateReader(flags);

    public StateId GetCurrentPersistedStateId()
    {
        StateId current = CurrentPersistedStateId;
        if (current == StateId.PreGenesis)
        {
            using IPersistence.IPersistenceReader reader = persistence.CreateReader();
            current = reader.CurrentState;
            CurrentPersistedStateId = current;
        }
        return current;
    }

    /// <summary>
    /// Two-phase action: Phase 1 (persistence to RocksDB) runs first; Phase 2 (conversion to
    /// the persisted-snapshot tier) runs only when Phase 1 returns no candidate.
    /// </summary>
    /// <remarks>
    /// Phase 1 seed selection — the finalized trigger and the backstop are evaluated independently,
    /// the backstop being a fallback rather than an alternative so it stays reachable even when the
    /// finalized trigger ran but found nothing to persist:
    /// <list type="bullet">
    ///   <item>Finalized trigger: if <c>finalizedBlock &gt;= persistedBlock + CompactSize</c> AND
    ///   <c>head - nextBoundary &gt;= MinReorgDepth</c> (the depth remaining above the new base)
    ///   → seed = canonical state at
    ///   the next boundary block (<c>persistedBlock + CompactSize</c>). Looked up via
    ///   <see cref="IStateHeaderProvider"/> — the boundary is always locally synced even
    ///   during catch-up sync where the CL-reported finalized tip is beyond the chain head.
    ///   A persisted-tier candidate that stops short of the boundary from an aligned base is skipped
    ///   until <c>head - nextBoundary &gt;= MinReorgDepth + CompactSize</c>, waiting for the full chunk.</item>
    ///   <item>Backstop fallback (if the finalized trigger persisted nothing): if
    ///   <c>snapshotsDepth &gt; </c> the backstop depth (<c>LongFinalityMaxReorgDepth</c> when long
    ///   finality is enabled, otherwise <c>MaxReorgDepth</c>, raised to at least
    ///   <c>MinReorgDepth + CompactSize</c>) plus <c>CompactSize</c> when long finality is enabled, so a fold of at most <c>CompactSize</c>
    ///   keeps the new base at or below the window floor (<c>head - backstop</c>), both measured from the forkchoice head
    ///   (<see cref="IStateHeaderProvider.ForkchoiceHead"/>) -> seed = that head; when it is unknown or at or
    ///   below the persisted base, the committed head, then the longest chain, then <c>latestSnapshot</c>.</item>
    ///   <item>Otherwise → no candidate; Phase 1 doesn't run, fall through to Phase 2.</item>
    /// </list>
    /// Phase 2 runs only with <see cref="_enableLongFinality"/> enabled AND
    /// <c>SnapshotCount &gt; MaxInMemoryBaseSnapshotCount</c>, and not while the next boundary is finalized
    /// and merely short of the finalized trigger's depth gate within the count limit. When it finds no conversion and a positive
    /// <c>MaxInMemorySnapshotBytes</c> is exceeded, the next in-memory snapshot is force-persisted if that
    /// leaves at least <c>MinReorgDepth</c> blocks above the new base.
    /// </remarks>
    internal (PersistedSnapshot? ToPersistPersistedSnapshot, Snapshot? ToPersist, ConversionCandidate? ToConvert) DetermineSnapshotAction(StateId latestSnapshot)
    {
        StateId currentPersistedState = GetCurrentPersistedStateId();
        // PreGenesis (nothing persisted) carries the ulong.MaxValue sentinel, so subtracting it would
        // wrap; the in-memory depth from genesis is then latestSnapshot.BlockNumber + 1. A latest below
        // the persisted block means a deep reorg stranded the persisted base on an orphaned fork;
        // persistence stalls until the chain climbs back. SaturatingSub keeps the depth at 0 rather than
        // underflowing, so the keep-in-memory guard returns early.
        if (currentPersistedState != StateId.PreGenesis && latestSnapshot.BlockNumber < currentPersistedState.BlockNumber && _logger.IsWarn)
            _logger.Warn($"Latest snapshot {latestSnapshot} is below persisted state {currentPersistedState}; persisted base may be on an orphaned fork. Skipping persistence.");

        ulong snapshotsDepth = currentPersistedState == StateId.PreGenesis
            ? latestSnapshot.BlockNumber + 1
            : latestSnapshot.BlockNumber.SaturatingSub(currentPersistedState.BlockNumber);

        // The forkchoice-selected head anchors the backstop: a competing branch's newPayload advances the
        // committed state and `latestSnapshot`, but the forced persist must fold along the chain forkchoice
        // actually chose, or it prunes the selected head's branch. Use it only when it sits above the base
        // (a head at or below it is stale/orphaned); null otherwise, and the committed/latest fallback holds.
        StateId? forkchoiceHead = finalizedStateProvider.ForkchoiceHead is { } fcHeader
            && (currentPersistedState == StateId.PreGenesis || fcHeader.Number > currentPersistedState.BlockNumber)
            ? new StateId(fcHeader)
            : null;
        StateId forcedAnchor = forkchoiceHead ?? latestSnapshot;
        ulong forcedDepth = currentPersistedState == StateId.PreGenesis
            ? forcedAnchor.BlockNumber + 1
            : forcedAnchor.BlockNumber.SaturatingSub(currentPersistedState.BlockNumber);

        // A held persist (the history image of a sync pivot reads the persisted columns) only converts.
        bool held = captureHook is { HoldsFlatPersist: true };

        if (persistTarget.TargetBlock is { } targetBlock && currentPersistedState != StateId.PreGenesis)
            return held ? (null, null, null) : StepTowardsTarget(latestSnapshot, currentPersistedState, targetBlock);

        // ---- Phase 1: persistence to RocksDB ----
        ulong finalizedBlockNumber = finalizedStateProvider.FinalizedBlockNumber;
        ulong nextBoundary = schedule.NextFullCompactionAfter(in currentPersistedState);

        // Normal finalized-driven persistence. Anchor at the next boundary block, not at the
        // CL-reported finalized tip. The outer gate guarantees boundary <= finalizedBlockNumber, so
        // the provider's own range check passes; the boundary is below chain head by construction, so
        // the canonical header is in the block tree and FindHeader resolves.
        // MinReorgDepth is a floor on what stays reachable, so the gate is on the depth left *above*
        // the new base rather than the depth before the fold: folding is allowed only while the state
        // above nextBoundary still covers MinReorgDepth.
        if (!held && finalizedBlockNumber >= nextBoundary
            && latestSnapshot.BlockNumber.SaturatingSub(nextBoundary) >= _minReorgDepth)
        {
            Hash256? canonicalRoot = finalizedStateProvider.GetFinalizedHeader(nextBoundary)?.StateRoot;
            if (canonicalRoot is not null)
            {
                (PersistedSnapshot? persisted, Snapshot? inMemory) = snapshotRepository.FindSnapshotToPersist(
                    new StateId(nextBoundary, canonicalRoot), currentPersistedState, _compactSize);
                if (IsDeferrablePartialChunk(persisted, currentPersistedState, nextBoundary, latestSnapshot))
                    persisted!.Dispose();
                else if (persisted is not null || inMemory is not null)
                    return (persisted, inMemory, null);
            }
        }

        // Force-persist backstop: an independent safety net, NOT an alternative to the finalized
        // trigger. It must stay reachable even when the finalized branch ran but produced no
        // persistable candidate (e.g. its synthetic boundary seed matched no live snapshot). An
        // `else if` here would let the always-satisfied finalized depth gate permanently shadow it
        // once MinReorgDepth is configured near the backstop depth, so deep state would never persist.
        // Measure the depth and seed from the forkchoice-selected head so the fold follows the chain
        // forkchoice chose, not a competing branch whose newPayload advanced the committed state (which
        // RemoveSiblingAndDescendents would then orphan). Fall back to committed, longest chain, then latest
        // when the head is unknown or at or below the persisted base.
        if (!held && forcedDepth > ForcedPersistDepth)
        {
            (PersistedSnapshot? persisted, Snapshot? inMemory) =
                snapshotRepository.FindSnapshotToPersist(ForcedPersistSeed(forkchoiceHead, latestSnapshot), currentPersistedState, _compactSize);
            if (persisted is not null || inMemory is not null)
            {
                if (_logger.IsWarn) _logger.Warn(
                    $"In-memory state depth {forcedDepth} exceeded the force-persist backstop {_backstopReorgDepth}; " +
                    $"forcing persistence to bound memory (finalized block {finalizedBlockNumber}).");
                return (persisted, inMemory, null);
            }
        }

        // ---- Phase 2: conversion to the persisted-snapshot tier ----
        // The finalized trigger above gates on the depth of the snapshot this job was queued for, while
        // SnapshotCount also counts the blocks committed since. While catching up, that backlog alone pushes
        // the count past the limit although finality is not stalled, and converting then routes every block
        // through the persisted tier. With the next boundary finalized and only its depth gate pending, the
        // jobs already queued persist it to RocksDB, so conversion waits for them while the job-relative
        // depth still fits the count limit.
        bool finalizedPersistPending = !held && finalizedBlockNumber >= nextBoundary
            && latestSnapshot.BlockNumber.SaturatingSub(nextBoundary) < _minReorgDepth
            && snapshotsDepth <= (ulong)_maxInMemoryBaseSnapshotCount
            && snapshotRepository.GetLastCommittedStateId() is { } committed
            && committed.BlockNumber.SaturatingSub(nextBoundary) >= _minReorgDepth;
        ConversionCandidate? conversion = _enableLongFinality && !finalizedPersistPending
            && snapshotRepository.SnapshotCount > _maxInMemoryBaseSnapshotCount
            ? TryFindSnapshotToConvert(currentPersistedState) : null;
        if (!held && conversion is null && _maxInMemorySnapshotBytes > 0 && snapshotsDepth > _minReorgDepth
            && snapshotRepository.InMemoryBytes > _maxInMemorySnapshotBytes
            && TryFindByteBudgetPersist(latestSnapshot, currentPersistedState) is { } byteBudgetPersist)
        {
            if (_logger.IsDebug) _logger.Debug(
                $"In-memory snapshot bytes {snapshotRepository.InMemoryBytes} exceeded the byte budget {_maxInMemorySnapshotBytes}; " +
                $"forcing persistence to bound memory (depth {snapshotsDepth}, finalized block {finalizedBlockNumber}).");
            return (null, byteBudgetPersist, null);
        }

        if (!held && conversion is null && forcedDepth > ForcedPersistDepth
            && _logger.IsWarn && _lastWarnedStall != currentPersistedState)
        {
            _lastWarnedStall = currentPersistedState;
            _logger.Warn($"In-memory state depth {forcedDepth} exceeded the force-persist backstop {_backstopReorgDepth}, " +
                $"but neither persistence nor conversion found a candidate (persisted {currentPersistedState}, " +
                $"latest {latestSnapshot}, finalized block {finalizedBlockNumber}).");
        }

        return (null, null, conversion);
    }

    /// <summary>Advances persistence towards a pinned target block and freezes it there.</summary>
    /// <remarks>
    /// Batched persistence lands only on CompactSize-aligned boundaries, so it would step over the target;
    /// within <see cref="IPersistTarget.StepDistance"/> this persists a single block at a time instead.
    /// Each step keeps the ordinary finality and <see cref="_minReorgDepth"/> gates, so a target is reached
    /// only once it is as deep as anything else this node persists — flat keeps no history to undo it with.
    /// Conversion to the persisted-snapshot tier is suppressed as well: the target exists so a consumer can
    /// read one exact persisted state, and nothing may move underneath it.
    /// </remarks>
    private (PersistedSnapshot?, Snapshot?, ConversionCandidate?) StepTowardsTarget(StateId latestSnapshot, StateId currentPersistedState, ulong targetBlock)
    {
        ulong persistedBlock = currentPersistedState.BlockNumber;
        if (persistedBlock >= targetBlock) return (null, null, null);
        ulong step = targetBlock - persistedBlock <= persistTarget.StepDistance ? persistedBlock + 1 : schedule.NextFullCompactionAfter(in currentPersistedState);
        if (step > targetBlock
            || finalizedStateProvider.GetFinalizedHeader(step)?.StateRoot is not { } stepRoot
            || latestSnapshot.BlockNumber.SaturatingSub(step) < _minReorgDepth)
            return (null, null, null);
        (PersistedSnapshot? persisted, Snapshot? inMemory) = snapshotRepository.FindSnapshotToPersist(
            new StateId(step, stepRoot), currentPersistedState, step - persistedBlock);
        return (persisted, inMemory, null);
    }

    /// <summary>
    /// Whether a finalized-driven persisted-tier candidate stops short of the next compaction boundary and
    /// can wait one more compaction window for the full chunk.
    /// </summary>
    /// <remarks>
    /// When persistence outruns the persisted-snapshot compactor, the walk only finds the oldest small piece
    /// of the range, and draining it piece by piece (1, 2, 4, 8, 16 blocks) costs one RocksDB batch each
    /// instead of one per range. Deferring is bounded: once the head is a full window past the
    /// <c>MinReorgDepth</c> gate, the partial chunk is persisted as before. Only a base on a compaction
    /// boundary, or one no persisted snapshot ends at (left by an in-memory persist, so the compactor
    /// restarts its range there), defers. A base left mid-window by a persisted-tier persist keeps its
    /// persisted snapshot and the compactor builds boundary-aligned ranges, so no range would start at
    /// the base and waiting gains nothing. A fresh database never defers: from <c>PreGenesis</c> the full
    /// chunk spans more than <c>CompactSize</c> and can never be persisted whole.
    /// </remarks>
    private bool IsDeferrablePartialChunk(PersistedSnapshot? persisted, in StateId currentPersistedState, ulong nextBoundary, in StateId latestSnapshot) =>
        persisted is not null
        && persisted.To.BlockNumber != nextBoundary
        && currentPersistedState != StateId.PreGenesis
        && (nextBoundary - currentPersistedState.BlockNumber == _compactSize
            || !snapshotRepository.HasBasePersistedSnapshot(currentPersistedState))
        && latestSnapshot.BlockNumber.SaturatingSub(nextBoundary) < _minReorgDepth + _compactSize;

    private StateId ForcedPersistSeed(StateId? forkchoiceHead, in StateId latestSnapshot) =>
        forkchoiceHead ?? snapshotRepository.GetLastCommittedStateId() ?? snapshotRepository.GetLastSnapshotId() ?? latestSnapshot;

    /// <summary>
    /// Byte-pressure fallback of <see cref="DetermineSnapshotAction"/>: the next in-memory snapshot to persist,
    /// or <c>null</c> when the next candidate is in the persisted tier or would leave fewer than
    /// <c>MinReorgDepth</c> blocks above the new base.
    /// </summary>
    /// <remarks>
    /// A persisted-tier candidate holds none of the bytes the budget counts, so flushing it would drain the
    /// long-finality window block after block without bringing the in-memory size down.
    /// </remarks>
    private Snapshot? TryFindByteBudgetPersist(StateId latestSnapshot, StateId currentPersistedState)
    {
        StateId? committedHead = snapshotRepository.GetLastCommittedStateId();
        StateId seed = committedHead ?? snapshotRepository.GetLastSnapshotId() ?? latestSnapshot;
        (PersistedSnapshot? persisted, Snapshot? inMemory) =
            snapshotRepository.FindSnapshotToPersist(seed, currentPersistedState, _compactSize);
        persisted?.Dispose();
        if (inMemory is not null && (committedHead ?? latestSnapshot).BlockNumber.SaturatingSub(inMemory.To.BlockNumber) >= _minReorgDepth)
            return inMemory;

        inMemory?.Dispose();
        return null;
    }

    /// <summary>
    /// Phase 2 — scan in-memory snapshots in ascending block-number order using two passes so
    /// boundary-CompactSize compacted candidates (Branch A) globally win over base candidates
    /// (Branch B), regardless of block-number ordering. Boundary compacted exist only at
    /// multiples of <see cref="_compactSize"/> while bases exist at every block, so a
    /// single-pass ascending walk would always pick the smallest-block base first and starve
    /// the boundary candidates.
    /// </summary>
    /// <remarks>
    /// Both passes share the same <c>ordered</c> list and the same on-disk gate
    /// (<see cref="IsOnDisk"/> — either equals <paramref name="currentPersistedState"/> or is
    /// the <c>To</c> of an existing persisted base snapshot). Pass 1 keeps the
    /// <c>span == _compactSize</c> guard so sub-CompactSize compacted (width 1/2/4/8/16,
    /// produced by <see cref="SnapshotCompactor"/> at non-boundary blocks) cannot be
    /// returned as boundary candidates.
    /// </remarks>
    private ConversionCandidate? TryFindSnapshotToConvert(StateId currentPersistedState)
    {
        // long.MaxValue, not ulong.MaxValue: the latter is the PreGenesis sentinel that
        // GetStatesUpToBlock treats as "before any state" (returns empty). long.MaxValue is above every
        // real block height, so this returns every in-memory state, ascending.
        using ArrayPoolList<StateId> ordered = snapshotRepository.GetStatesUpToBlock(long.MaxValue);

        // Pass 1 (global): boundary-CompactSize in-memory compacted → Branch A.
        foreach (StateId X in ordered)
        {
            if (!snapshotRepository.TryLeaseInMemoryState(X, SnapshotTier.InMemoryCompacted, out Snapshot? compacted)) continue;

            if (compacted!.To.BlockNumber - compacted.From.BlockNumber == _compactSize
                && IsOnDisk(compacted.From, currentPersistedState))
            {
                return new ConversionCandidate(compacted, Base: null);
            }
            compacted.Dispose();
        }

        // Pass 2 (fallback): in-memory base → Branch B.
        foreach (StateId X in ordered)
        {
            if (!snapshotRepository.TryLeaseInMemoryState(X, SnapshotTier.InMemoryBase, out Snapshot? baseSnap)) continue;

            if (IsOnDisk(baseSnap!.From, currentPersistedState))
            {
                return new ConversionCandidate(Compacted: null, baseSnap);
            }
            baseSnap.Dispose();
        }

        return null;
    }

    private bool IsOnDisk(in StateId state, in StateId currentPersistedState) =>
        state == currentPersistedState || snapshotRepository.HasBasePersistedSnapshot(state);

    internal sealed record ConversionCandidate(Snapshot? Compacted, Snapshot? Base);

    public async Task AddToPersistence(StateId latestSnapshot)
    {
        await WaitWhileHeldPastBackstop(latestSnapshot);
        await _persistenceLock.WaitAsync();
        try
        {
            // Bound the drain per invocation so a deep backlog (e.g. early catch-up sync) does
            // not block the processing thread for an unbounded time. The caller re-enters on
            // every block, so the remaining backlog is consumed across subsequent invocations.
            const int MaxDrainIterations = 4;
            for (int i = 0; i < MaxDrainIterations; i++)
            {
                (PersistedSnapshot? persistedToPersist, Snapshot? toPersist, ConversionCandidate? toConvert) =
                    DetermineSnapshotAction(latestSnapshot);

                if (toPersist is not null)
                {
                    using Snapshot _ = toPersist;
                    // The span tells a per-block chunk from a multi-block one, which is what the history capture
                    // walking on top of this can and cannot follow.
                    if (_logger.IsDebug) _logger.Debug($"Persisting in-memory chunk {toPersist.From.BlockNumber}->{toPersist.To.BlockNumber}.");
                    snapshotRepository.RemoveSiblingAndDescendents(toPersist.To);
                    CaptureHistory(toPersist.To, _cts.Token);
                    PersistSnapshot(toPersist);
                    CurrentPersistedStateId = toPersist.To;
                    snapshotRepository.RemoveStatesUntil(toPersist.To.BlockNumber);
                }
                else if (persistedToPersist is not null)
                {
                    using PersistedSnapshot _ = persistedToPersist;
                    if (_logger.IsDebug) _logger.Debug($"Persisting persisted-tier chunk {persistedToPersist.From.BlockNumber}->{persistedToPersist.To.BlockNumber}.");
                    snapshotRepository.RemoveSiblingAndDescendents(persistedToPersist.To);
                    CaptureHistory(persistedToPersist.To, _cts.Token);
                    PersistPersistedSnapshot(persistedToPersist);
                    CurrentPersistedStateId = persistedToPersist.To;
                    snapshotRepository.RemoveStatesUntil(persistedToPersist.To.BlockNumber);
                }
                else if (toConvert?.Compacted is not null)
                {
                    await ConvertCompactedRange(toConvert.Compacted);
                }
                else if (toConvert?.Base is not null)
                {
                    await ConvertSingleBase(toConvert.Base);
                }
                else
                {
                    break;
                }
            }

            // Finality can rule out forks before the depth/compaction gates allow a RocksDB persist.
            snapshotRepository.RemoveFinalizedPersistedForks(GetCurrentPersistedStateId());
        }
        finally
        {
            _persistenceLock.Release();
        }
    }

    /// <summary>
    /// Backpressure for a held flat persist (see <see cref="IFlatPersistenceCaptureHook.HoldsFlatPersist"/>): once the
    /// in-memory depth passes the force-persist backstop, block processing waits for the hold to end instead of the
    /// forced persist moving the state it protects. With long finality on, conversion to the persisted-snapshot tier
    /// keeps memory bounded well before that depth.
    /// </summary>
    private async Task WaitWhileHeldPastBackstop(StateId latestSnapshot)
    {
        if (captureHook is not { HoldsFlatPersist: true } hook) return;

        StateId persisted = GetCurrentPersistedStateId();
        ulong depth = persisted == StateId.PreGenesis
            ? latestSnapshot.BlockNumber + 1
            : latestSnapshot.BlockNumber.SaturatingSub(persisted.BlockNumber);
        if (depth <= _backstopReorgDepth) return;

        if (!_warnedHeldPastBackstop && _logger.IsWarn)
        {
            _warnedHeldPastBackstop = true;
            _logger.Warn($"In-memory state depth {depth} passed the force-persist backstop {_backstopReorgDepth} while the flat " +
                "persist is held for the history image of the sync pivot; block processing waits until the image is written.");
        }

        await hook.FlatPersistReleased.WaitAsync(_cts.Token);
    }

    // Runs before the persist and the prune: the flat head must never advance past durable history, or a crash in
    // between leaves a permanently uncapturable range. Failures propagate and abort this iteration (retried next).
    // Takes the caller's token rather than _cts: that one is linked to process exit, so the final flush would
    // cancel itself on the way out and abort the persist it exists to complete.
    private void CaptureHistory(in StateId persistedHead, CancellationToken cancellationToken)
    {
        if (captureHook is null || persistedHead == StateId.PreGenesis) return;

        captureHook.CaptureUpTo(persistedHead, snapshotRepository, cancellationToken);
    }

    /// <summary>
    /// Branch A — boundary CompactSize compacted: convert every in-memory base in the range it
    /// spans whose parent is on disk or converted with it, and queue them for batched compaction. The CompactSized snapshot is produced by the
    /// batched compactor (a linked merge of the bases), not here, so the compacted in-memory
    /// snapshot is used only to delimit the block range. Disposes <paramref name="compacted"/>.
    /// </summary>
    private async Task ConvertCompactedRange(Snapshot compacted)
    {
        // Ownership of allStateIds transfers to the compactor on the EnqueueAsync handoff below; until then
        // this method owns it and must dispose it on any early exit (e.g. conversion cancellation).
        ArrayPoolList<StateId> allStateIds = [with(64)];
        bool handedOff = false;
        try
        {
            // From == PreGenesis (ulong.MaxValue) wraps to 0 here, i.e. the first block after genesis.
            ulong start = compacted.From.BlockNumber + 1;
            ulong end = compacted.To.BlockNumber;

            // A fork that branched below `start` after the range under it was converted still has an in-memory
            // parent. A walk that crosses into the persisted tier cannot return to memory, so converting it would
            // strand the fork's tip.
            StateId currentPersistedState = GetCurrentPersistedStateId();
            for (ulong b = start; b <= end; b++)
            {
                using ArrayPoolList<StateId> statesAtBlock = snapshotRepository.GetStatesAtBlockNumber(b);
                foreach (StateId state in statesAtBlock)
                {
                    if (!snapshotRepository.TryLeaseInMemoryState(state, SnapshotTier.InMemoryBase, out Snapshot? baseSnap)) continue;
                    using Snapshot _ = baseSnap;
                    if (IsOnDisk(baseSnap.From, currentPersistedState) || allStateIds.Contains(baseSnap.From))
                        allStateIds.Add(state);
                }
            }

            using (ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount))
            {
                ParallelUnbalancedWork.For(
                    0, allStateIds.Count,
                    new ParallelOptions { CancellationToken = _cts.Token },
                    i =>
                    {
                        StateId state = allStateIds[i];
                        if (snapshotRepository.TryLeaseInMemoryState(state, SnapshotTier.InMemoryBase, out Snapshot? snap))
                        {
                            using Snapshot _ = snap;
                            long sw = Stopwatch.GetTimestamp();
                            loader.ConvertAndRegister(snap);
                            Metrics.PersistedSnapshotConvertTime.Observe(Stopwatch.GetTimestamp() - sw);
                        }
                    });
            }

            // Remove exactly the converted in-memory snapshots — not RemoveStatesUntil(end),
            // which would also drop snapshots added concurrently within the block range. Must
            // run before the channel handoff below: the compactor takes ownership of
            // allStateIds and disposes it.
            foreach (StateId state in allStateIds)
            {
                // A To can exist in both in-memory tiers — remove from each.
                snapshotRepository.RemoveAndReleaseInMemoryKnownState(state, SnapshotTier.InMemoryCompacted);
                snapshotRepository.RemoveAndReleaseInMemoryKnownState(state, SnapshotTier.InMemoryBase);
            }

            handedOff = true;
            await compactor.EnqueueAsync(allStateIds, GetCurrentPersistedStateId().BlockNumber, _cts.Token);
        }
        finally
        {
            if (!handedOff) allStateIds.Dispose();
            compacted.Dispose();
        }
    }

    /// <summary>
    /// Branch B — single base convert (fragmented case: no full-CompactSize compacted available
    /// for the candidate range yet). Disposes <paramref name="baseSnap"/>.
    /// </summary>
    private async Task ConvertSingleBase(Snapshot baseSnap)
    {
        try
        {
            long sw = Stopwatch.GetTimestamp();
            loader.ConvertAndRegister(baseSnap);
            Metrics.PersistedSnapshotConvertTime.Observe(Stopwatch.GetTimestamp() - sw);

            snapshotRepository.RemoveAndReleaseInMemoryKnownState(baseSnap.To, SnapshotTier.InMemoryCompacted);
            snapshotRepository.RemoveAndReleaseInMemoryKnownState(baseSnap.To, SnapshotTier.InMemoryBase);

            ArrayPoolList<StateId> single = new(1) { baseSnap.To };
            await compactor.EnqueueAsync(single, GetCurrentPersistedStateId().BlockNumber, _cts.Token);
        }
        finally
        {
            baseSnap.Dispose();
        }
    }

    /// <summary>
    /// Walk and persist every snapshot up to the current tip, ignoring the finality gate, and return
    /// the resulting persisted state.
    /// </summary>
    /// <remarks>
    /// Called only by the genesis loader (via <c>FlatDbManager.FlushCache</c>), for sync compatibility:
    /// it advances the persisted RocksDB state all the way to the tip and prunes both tiers behind it,
    /// leaving only the persisted state that the sync pipeline reads directly. Unlike
    /// <see cref="AddToPersistence"/> it has no per-call drain bound and seeds the walk from the
    /// finalized state when available, falling back to the in-memory then tier-aware latest tip.
    /// </remarks>
    public StateId FlushToPersistence(CancellationToken cancellationToken)
    {
        using SemaphoreSlimExtensions.Scope _ = _persistenceLock.EnterScope();
        return FlushToPersistenceLocked(cancellationToken);
    }

    private StateId FlushToPersistenceLocked(CancellationToken cancellationToken)
    {
        StateId currentPersistedState = GetCurrentPersistedStateId();
        if (captureHook is { HoldsFlatPersist: true })
        {
            if (_logger.IsInfo) _logger.Info($"Flat persist is held for the history image of the sync pivot; the flush keeps the persisted state at {currentPersistedState}.");
            return currentPersistedState;
        }

        // Follow the committed head; fall back to the longest chain when nothing was committed this session.
        StateId? latestStateId = snapshotRepository.GetLastCommittedStateId() ?? snapshotRepository.GetLastSnapshotId();

        if (latestStateId is null)
        {
            return currentPersistedState;
        }

        // Persist all snapshots from current persisted state to latest. Flush ignores the
        // finality gate but still prefers the finalized state as the BFS seed when one is
        // available — that biases the walk onto the canonical chain. Falls back to the committed
        // head (then the longest chain) when no finalized state root is exposed, which also covers
        // a persisted-only backlog after the in-memory tier has been drained.
        while (currentPersistedState == StateId.PreGenesis || currentPersistedState.BlockNumber < latestStateId.Value.BlockNumber)
        {
            StateId? seed = null;
            ulong finalizedBlockNumber = finalizedStateProvider.FinalizedBlockNumber;
            if (currentPersistedState == StateId.PreGenesis || finalizedBlockNumber > currentPersistedState.BlockNumber)
            {
                Hash256? finalizedStateRoot = finalizedStateProvider.GetFinalizedHeader(finalizedBlockNumber)?.StateRoot;
                if (finalizedStateRoot is not null)
                    seed = new StateId(finalizedBlockNumber, finalizedStateRoot);
            }
            // Fall back to the committed head (latestStateId folds in GetLastCommittedStateId, then the
            // longest chain) so the forced walk follows the canonical chain rather than a longer
            // non-canonical fork, and still covers a persisted-only backlog once the in-memory tier drains.
            seed ??= latestStateId;
            if (seed is null) break;

            (PersistedSnapshot? persisted, Snapshot? snapshotToPersist) =
                snapshotRepository.FindSnapshotToPersist(seed.Value, currentPersistedState, _compactSize);

            if (persisted is not null)
            {
                using PersistedSnapshot persistedScope = persisted;
                snapshotRepository.RemoveSiblingAndDescendents(persisted.To);
                CaptureHistory(persisted.To, cancellationToken);
                PersistPersistedSnapshot(persisted);
                CurrentPersistedStateId = persisted.To;
                currentPersistedState = CurrentPersistedStateId;
                snapshotRepository.RemoveStatesUntil(persisted.To.BlockNumber);
                continue;
            }

            if (snapshotToPersist is null) break;

            using Snapshot inMemScope = snapshotToPersist;

            snapshotRepository.RemoveSiblingAndDescendents(snapshotToPersist.To);
            CaptureHistory(snapshotToPersist.To, cancellationToken);
            PersistSnapshot(snapshotToPersist);
            CurrentPersistedStateId = snapshotToPersist.To;
            currentPersistedState = CurrentPersistedStateId;
            snapshotRepository.RemoveStatesUntil(snapshotToPersist.To.BlockNumber);
        }

        return currentPersistedState;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Requires stopped block processing and persistence workers. Keeps the tail reorgable in the
    /// persisted-snapshot tier without advancing RocksDB; blocks become durable oldest first.
    /// Without long finality there is no persisted tier. The next start compacts what this converts
    /// (<see cref="CompactReloadedSnapshots"/>).
    /// </remarks>
    public int PersistInMemoryTailForShutdown(CancellationToken cancellationToken)
    {
        if (!_enableLongFinality || cancellationToken.IsCancellationRequested) return 0;

        using SemaphoreSlimExtensions.Scope _ = _persistenceLock.EnterScope();
        if (snapshotRepository.GetLastCommittedStateId() is not { } head) return 0;

        StateId currentPersistedState = GetCurrentPersistedStateId();
        using ArrayPoolList<Snapshot> tail = new(InitialShutdownTailCapacity);
        try
        {
            StateId cursor = head;
            while (!IsOnDisk(cursor, currentPersistedState))
            {
                if (cancellationToken.IsCancellationRequested) return 0;
                // A gap means the head's state cannot be reached from disk, so converting part of it would not help.
                if (!snapshotRepository.TryLeaseInMemoryState(cursor, SnapshotTier.InMemoryBase, out Snapshot? snapshot)) return 0;
                tail.Add(snapshot);
                cursor = snapshot.From;
            }

            if (tail.Count == 0 || cancellationToken.IsCancellationRequested) return 0;

            persistenceBarrier.FlushDeferred();

            int converted = 0;
            for (int i = tail.Count - 1; i >= 0 && !cancellationToken.IsCancellationRequested; i--)
            {
                loader.ConvertAndRegister(tail[i]);
                converted++;
            }

            return converted;
        }
        finally
        {
            foreach (Snapshot snapshot in tail.AsSpan()) snapshot.Dispose();
        }
    }

    /// <inheritdoc/>
    /// <remarks>Takes no lock: it runs before the workers start, so nothing else uses the tier yet.</remarks>
    public int CompactReloadedSnapshots(CancellationToken cancellationToken) =>
        // An empty tier is the steady state, a crash and a new node: nothing is read and nothing is written.
        snapshotRepository.PersistedSnapshotCount == 0
            ? 0
            : compactor.CompactReloaded(GetCurrentPersistedStateId().BlockNumber, cancellationToken);

    public void ResetPersistedStateId()
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        CurrentPersistedStateId = reader.CurrentState;
    }

    public void DropStateNotReachableFrom(in StateId head)
    {
        using SemaphoreSlimExtensions.Scope _ = _persistenceLock.EnterScope();
        snapshotRepository.RemoveUnreachableFrom(head, GetCurrentPersistedStateId());
    }

    public bool TryWriteOnPersistedState(in StateId expected, Action<IPersistence.IWriteBatch> write)
    {
        if (!_persistenceLock.Wait(0)) return false;
        try
        {
            // Bypasses the reader caches, which may still serve the state before the last persist.
            using (IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync))
            {
                if (reader.CurrentState != expected) return false;
            }

            // Held until the batch is disposed: a from == to batch rewrites the state pointer on dispose without
            // checking it again, so a persist committed meanwhile would be rolled back.
            using IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(expected, expected);
            try
            {
                write(batch);
            }
            catch
            {
                // Disposal alone would commit the part written so far.
                batch.Abort();
                throw;
            }
            return true;
        }
        finally
        {
            _persistenceLock.Release();
        }
    }

    public void Dispose()
    {
        try
        {
            JoinBlobDrop(_droppingBlobRanges);
        }
        finally
        {
            _cts.Dispose();
            _persistenceLock.Dispose();
        }
    }

    internal void PersistSnapshot(Snapshot snapshot)
    {
        // Make this block's deferred block-data durable before its state (see IStatePersistenceBarrier).
        // A throw must abort the persist (state not yet written, so the invariant holds); log first because
        // the background persistence loop that unwinds this does not otherwise report it.
        try
        {
            persistenceBarrier.FlushDeferred();
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"Block-data flush failed before persisting state {snapshot.To}; aborting this persist.", e);
            throw;
        }

        // From == PreGenesis (ulong.MaxValue) wraps so the span is To.BlockNumber + 1 (a genesis-spanning snapshot).
        ulong compactLength = snapshot.To.BlockNumber - snapshot.From.BlockNumber;

        // Usually at the start of the application
        if (compactLength != _compactSize && _logger.IsTrace) _logger.Trace($"Persisting non compacted state of length {compactLength}");

        long sw = Stopwatch.GetTimestamp();
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(snapshot.From, snapshot.To))
        {
            try
            {
                foreach (KeyValuePair<HashedKey<Address>, bool> toSelfDestructStorage in snapshot.SelfDestructedStorageAddresses)
                {
                    if (toSelfDestructStorage.Value)
                    {
                        continue;
                    }

                    batch.SelfDestruct(toSelfDestructStorage.Key.Key);
                }

                foreach (KeyValuePair<HashedKey<Address>, Account?> kv in snapshot.Accounts)
                {
                    batch.SetAccount(kv.Key.Key, kv.Value);
                }

                foreach (KeyValuePair<HashedKey<(Address, UInt256)>, UInt256?> kv in snapshot.Storages)
                {
                    (Address addr, UInt256 slot) = kv.Key.Key;

                    batch.SetStorage(addr, slot, kv.Value);
                }

                // Traversal skips nodes written before the snapshot's pin, so only this snapshot's nodes are persisted.
                long stateNodesSize = 0;
                foreach ((TreePath path, _, NodeRecord record) in snapshot.StateNodes)
                {
                    ReadOnlySpan<byte> rlp = record.Rlp;

                    stateNodesSize += rlp.Length;
                    batch.SetStateTrieNode(path, rlp);
                }

                long storageNodesSize = 0;
                foreach ((Hash256 address, TreePath path, _, NodeRecord record) in snapshot.StorageNodes)
                {
                    ReadOnlySpan<byte> rlp = record.Rlp;

                    storageNodesSize += rlp.Length;
                    batch.SetStorageTrieNode(address, path, rlp);
                }

                Metrics.FlatPersistenceSnapshotSize.Observe(stateNodesSize, labels: _stateNodesLabel);
                Metrics.FlatPersistenceSnapshotSize.Observe(storageNodesSize, labels: _storageNodesLabel);
            }
            catch
            {
                // Disposal alone would commit the part written so far and record snapshot.To as persisted.
                batch.Abort();
                throw;
            }
        }

        Metrics.FlatPersistenceTime.Observe(Stopwatch.GetTimestamp() - sw);
    }

    internal void PersistPersistedSnapshot(PersistedSnapshot snapshot)
    {
        long sw = Stopwatch.GetTimestamp();

        if (OperatingSystem.IsLinux())
            _droppingBlobRanges = WriteWithBlobReadAhead(snapshot, _droppingBlobRanges);
        else
            WritePersistedSnapshot(snapshot);

        Metrics.FlatPersistenceTime.Observe(Stopwatch.GetTimestamp() - sw);
    }

    /// <summary>Persists the snapshot synchronously and returns the pending page-cache eviction.</summary>
    internal Task WriteWithBlobReadAhead(PersistedSnapshot snapshot, Task previousDrop)
    {
        PersistedSnapshotList bases = snapshotRepository.LeaseBaseSnapshotsInRange(snapshot.From, snapshot.To);
        bool handedOff = false;
        try
        {
            // A linked CompactSized reads blobs out of order. Prefetch each base's contiguous range.
            bool hasRanges = false;
            foreach (PersistedSnapshot baseSnapshot in bases)
            {
                if (baseSnapshot.BlobRange.IsEmpty) continue;
                hasRanges = true;
                baseSnapshot.AdviseWillNeedBlobRange();
            }

            WritePersistedSnapshot(snapshot);
            JoinBlobDrop(previousDrop);
            if (!hasRanges) return Task.CompletedTask;

            // Transfer the original leases only once the worker has been scheduled.
            Task drop = Task.Run(() => DropBlobRanges(bases));
            handedOff = true;
            return drop;
        }
        finally
        {
            if (!handedOff)
            {
                try
                {
                    bases.Dispose();
                }
                catch (Exception e)
                {
                    // Cleanup must neither mask a write failure nor turn a committed batch into a failed persist.
                    if (_logger.IsError) _logger.Error("Failed to release base blob ranges", e);
                }
            }
        }
    }

    private void WritePersistedSnapshot(PersistedSnapshot snapshot)
    {
        using WholeReadSession session = snapshot.BeginWholeReadSession();
        WholeReadScanner scanner = PersistedSnapshotScanner.ForWholeRead(session, snapshot);
        using IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(snapshot.From, snapshot.To);
        try
        {
            // Single walk over column 0x01: SD, account, and slot sub-tags all sit in the
            // same per-address inner table, so one outer pass + TryResolveAll resolves all
            // three for each address. Per-address ordering (SD before SetAccount/SetStorage)
            // is preserved within the row; cross-address ordering is irrelevant to the
            // write batch.
            foreach (WholeReadScanner.PerAddressEntry entry in scanner.PerAddresses)
            {
                Address address = entry.Address.ToAddress();
                if (entry.SelfDestructFlag is false)
                    batch.SelfDestruct(address);

                if (entry.HasAccount)
                    entry.WriteAccount(batch, address);

                foreach (WholeReadScanner.SlotEntry slot in entry.Slots)
                    batch.SetStorage(address, slot.Slot, slot.Value);
            }

            foreach (WholeReadScanner.StateNodeEntry entry in scanner.StateNodes)
                entry.Write(batch);

            foreach (WholeReadScanner.StorageNodeEntry entry in scanner.StorageNodes)
                entry.Write(batch);
        }
        catch
        {
            // Disposal alone would commit the part written so far and record snapshot.To as persisted.
            batch.Abort();
            throw;
        }
    }

    private void JoinBlobDrop(Task drop)
    {
        try
        {
            drop.GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            // The batch is already durable. A failed last-lease cleanup must not poison later persists.
            if (_logger.IsError) _logger.Error("Failed to release base blob ranges", e);
        }
    }

    private void DropBlobRanges(PersistedSnapshotList bases)
    {
        using (bases)
        {
            try
            {
                foreach (PersistedSnapshot baseSnapshot in bases)
                    baseSnapshot.AdviseDontNeedBlobRange();
            }
            catch (Exception e)
            {
                if (_logger.IsDebug) _logger.Debug($"Could not drop base blob ranges from the page cache: {e.Message}");
            }
        }
    }

}
