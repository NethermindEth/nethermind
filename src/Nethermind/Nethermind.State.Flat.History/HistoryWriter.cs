// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Io;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.PersistedSnapshots.Storage;

using Nethermind.State.Flat.History.Proofs;

namespace Nethermind.State.Flat.History;

/// <summary>
/// Captures finalized per-block changesets into the history columns before the per-block snapshots are pruned,
/// using the exact flat key/value encoders so the recorded bytes match the live flat columns. Deleted accounts
/// and zeroed/removed slots are recorded as empty tombstones.
/// </summary>
public sealed class HistoryWriter : IFlatPersistenceCaptureHook, IStateHistoryCaptureStatus, IHistoryPivotSeeder
{
    // A capture failing forever would stall persistence and grow the in-memory tier until OOM; degrade instead.
    private const int MaxConsecutiveCaptureFailures = 16;

    // Above this, materializing a pre-value row per wiped slot is unbounded work on one block; poison instead.
    internal const int DestructSlotEnumerationCap = 10_000;

    // Above every history key: the longest is a storage row, a flat storage key plus the block suffix.
    private const int MaxHistoryKeyLength = 128;

    private readonly IColumnsDb<FlatHistoryColumns> _history;
    private readonly HistoryStore? _accountHistory;
    private readonly HistoryStore? _storageHistory;
    private readonly HistoryStoreV3? _accountHistoryV3;
    private readonly HistoryStoreV3? _storageHistoryV3;
    // Safe to read during capture: capture always runs before this round's flat persist commits.
    private readonly IDb _persistedAccounts;
    private readonly IDb _persistedStorage;
    private readonly BaseFlatPersistence.Reader _persistedFlatReader;
    private readonly StorageClearStore _storageClears;
    private readonly HistoryAvailability _availability;
    private readonly bool _rlpWrapSlots;
    private readonly bool _isV3;
    private readonly bool _enabled;
    private readonly ILogger _logger;

    // Under the persistence lock a failed lease means the range below is gone for good (history enabled mid-life);
    // further captures would only write rows above a gap no read can cross, so skip them until restart.
    private volatile bool _permanentGapDetected;
    private int _consecutiveCaptureFailures;
    // Config cannot prove the hook is wired (a patricia backend constructs this writer but never invokes it).
    private volatile bool _captureProven;

    private readonly byte _formatVersion;
    private readonly ulong _captureFromBlock;
    private readonly PendingV3Writes? _pendingV3;
    private readonly ForwardCommitmentCapture? _commitments;
    private readonly ulong _pivotImageGranularity;
    private readonly FlatLayout _layout;
    private readonly PivotHistoryImageWriter? _pivotImageWriter;
    private bool _formatStamped;

    public HistoryWriter(
        IColumnsDb<FlatDbColumns> db,
        IColumnsDb<FlatHistoryColumns> history,
        IFlatDbConfig config,
        HistoryAvailability availability,
        HistoryRowFormat rowFormat,
        ILogManager logManager,
        ForwardCommitmentCapture? commitments,
        CommitmentDepthPolicy? commitmentPolicy = null,
        PivotHistoryImageWriter? pivotImageWriter = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        _pivotImageWriter = pivotImageWriter;
        _pivotImageGranularity = Math.Max(1UL, commitmentPolicy?.Interval ?? 1UL);
        _commitments = commitments is { Enabled: true } ? commitments : null;
        ILogger logger = logManager.GetClassLogger<HistoryWriter>();
        _enabled = config.HistoryEnabled;
        _layout = config.Layout;
        _history = history;
        _rlpWrapSlots = BasePersistence.ResolveSlotEncoding(
            db,
            (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage),
            logger);
        _logger = logger;
        _persistedAccounts = db.GetColumnDb(FlatDbColumns.Account);
        _persistedStorage = db.GetColumnDb(FlatDbColumns.Storage);
        _storageClears = new StorageClearStore(history.GetColumnDb(FlatHistoryColumns.StorageClears));
        _availability = availability;
        _formatVersion = rowFormat.FormatVersion;
        _formatStamped = availability.StampedFormatVersion == _formatVersion;
        _isV3 = rowFormat.IsV3;
        _pendingV3 = _isV3 ? new PendingV3Writes(_rlpWrapSlots) : null;
        _captureFromBlock = config.HistoryRetention == HistoryRetentionMode.SinceBlock ? config.HistoryRetentionSinceBlock : 0;
        if (_isV3)
        {
            _accountHistoryV3 = new HistoryStoreV3(history.GetColumnDb(FlatHistoryColumns.AccountHistory));
            _storageHistoryV3 = new HistoryStoreV3(history.GetColumnDb(FlatHistoryColumns.StorageHistory));
            _persistedFlatReader = new BaseFlatPersistence.Reader(
                (ISortedKeyValueStore)_persistedAccounts,
                (ISortedKeyValueStore)_persistedStorage,
                rlpWrapSlots: _rlpWrapSlots);
        }
        else
        {
            _accountHistory = new HistoryStore(history.GetColumnDb(FlatHistoryColumns.AccountHistory), logger);
            _storageHistory = new HistoryStore(history.GetColumnDb(FlatHistoryColumns.StorageHistory), logger);
        }

        if (_enabled)
        {
            _availability.VerifyFormat();
            Metrics.FlatHistoryWatermark = (long)LastCapturedBlock;
            bool hasFloor = _availability.TryGetGlobalFloor(out ulong floor);
            if (hasFloor) Metrics.FlatHistoryFloor = (long)floor;
            if (_pivotImageWriter is not null) _pivotImageWriter.Failed += DisableCapture;
            ReportFlatStateAboveHistory(db.GetColumnDb(FlatDbColumns.Metadata));
            if (_captureFromBlock > 0) PublishSinceBlockFloor();
            else if (hasFloor && config.HistoryRetention == HistoryRetentionMode.None)
            {
                if (_logger.IsInfo) _logger.Info(
                    $"Flat history starts at block {floor}: a floor published on this database stays, HistoryRetention=None never lowers one, so reads below it keep failing closed.");
            }
        }
    }

    /// <inheritdoc/>
    public bool HoldsFlatPersist => _enabled && _pivotImageWriter is { Holds: true };

    /// <inheritdoc/>
    public Task FlatPersistReleased => _pivotImageWriter?.Released ?? Task.CompletedTask;

    /// <inheritdoc/>
    public bool CaptureHealthy => _enabled && !_permanentGapDetected && _captureProven;

    /// <inheritdoc/>
    public event Action<ulong>? WatermarkAdvanced;

    /// <inheritdoc/>
    public event Action? CaptureDisabled;

    /// <summary>The contiguous-from-genesis watermark: the highest block a read is served for; 0 when none captured.</summary>
    public ulong LastCapturedBlock => _availability.TryGetWatermark(out ulong watermark) ? watermark : 0;

    /// <summary>
    /// Captures the changeset of every not-yet-captured block on <paramref name="persistedHead"/>'s chain, up to and
    /// including it, advances the contiguous watermark, and makes both crash-durable before returning.
    /// </summary>
    public void CaptureUpTo(in StateId persistedHead, ISnapshotRepository snapshotRepository, CancellationToken cancellationToken)
    {
        if (!_enabled || _permanentGapDetected) return;

        try
        {
            bool captured = CaptureUpToCore(persistedHead, snapshotRepository, cancellationToken);
            _consecutiveCaptureFailures = 0;
            if (captured) _captureProven = true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (++_consecutiveCaptureFailures >= MaxConsecutiveCaptureFailures)
            {
                DisableCapture(
                    $"History capture disabled after {MaxConsecutiveCaptureFailures} consecutive failures (last: {e.Message}). " +
                    $"Flat persistence resumes without capture; as-of reads above block {LastCapturedBlock} report no history. " +
                    "Resync the flatHistory database to re-enable.");
            }
            throw;
        }
    }

    /// <summary>Returns whether the head is covered by rows: written by this walk, or already on disk at or above the
    /// published floor. Only that proves the hook is wired and, through <see cref="CaptureHealthy"/>, that a receipt
    /// body skipped on disk can be derived from history later; a watermark advanced below a since-block floor proves
    /// neither.</summary>
    private bool CaptureUpToCore(in StateId persistedHead, ISnapshotRepository snapshotRepository, CancellationToken cancellationToken)
    {
        ulong target = persistedHead.BlockNumber;
        bool hasWatermark = _availability.TryGetWatermark(out ulong watermark);
        if (hasWatermark && target <= watermark) return !_availability.IsBelowGlobalFloor(target);

        if (target < _captureFromBlock)
        {
            AdvanceWatermarkWithoutRows(persistedHead, hasWatermark, watermark);
            return false;
        }

        // v3 only: oldest touch per key still waiting to learn its pre-value. Empty here: every walk clears it on the
        // way out.
        PendingV3Writes? pending = _pendingV3;

        StateId current = persistedHead;
        bool connected = false;

        // Rows are written in descending block order, so a key's upper row must not become visible before the
        // lower one ResolvePendingV3 writes. Holds only while every history write stays WriteFlags.None.
        // Not `connected`: ResolvePendingV3 writes into the same batch after the walk connects.
        bool complete = false;
        IColumnsWriteBatch<FlatHistoryColumns> walkBatch = _history.StartWriteBatch();
        try
        {
            HistoryColumnBatches columns = new(walkBatch);
            connected = WalkAndCapture(ref current, hasWatermark, watermark, snapshotRepository, pending, in columns, cancellationToken);

            if (connected && pending is not null) ResolvePendingV3(pending, in columns);
            complete = connected;
        }
        finally
        {
            // First, so a publish that throws below cannot hand this walk's touches to the retry; the resolve that
            // needed them has already run.
            pending?.Clear();
            // Disposing writes, and a refusal disables capture, so nothing would rewrite a half-published walk.
            if (!complete) walkBatch.Clear();
            walkBatch.Dispose();
            if (!complete) _commitments?.Discard();
        }

        if (connected)
        {
            _commitments?.Complete();

            // The rows are visible from the dispose above; readers must learn that before the caller supersedes the
            // live column, so this stays ahead of everything else here.
            _availability.MarkCapturePublished();

            // Durable (throwing WAL-sync) before the caller persists the flat state and prunes the sources.
            _availability.PublishWatermark(target, _formatVersion);
            _history.SyncWal();
            _formatStamped = true;
            Metrics.FlatHistoryWatermark = (long)target;

            try
            {
                WatermarkAdvanced?.Invoke(target);
            }
            catch (Exception e)
            {
                // Contained: the watermark has already published, so letting this out would abort the persist.
                if (_logger.IsError) _logger.Error($"A watermark-advanced handler failed at block {target}.", e);
            }
        }
        else
        {
            ReportUnconnectedWalk(current, hasWatermark, watermark, persistedHead, snapshotRepository);
        }

        return connected;
    }

    /// <summary>Below the first block to keep nothing is captured, but the watermark still follows every persisted
    /// head with its marker, as durably as a capture: the first real walk connects at the previous persist like any
    /// other (capturing the few blocks between that marker and the floor too; they sit unreadable below it), and
    /// readers below the floor already fail closed. Only the latest marker is kept: nothing connects at an older one
    /// and nothing prunes below a since-block floor.</summary>
    private void AdvanceWatermarkWithoutRows(in StateId persistedHead, bool hasWatermark, ulong watermark)
    {
        using (IColumnsWriteBatch<FlatHistoryColumns> batch = _history.StartWriteBatch())
        {
            HistoryAvailability.MarkBlock(new HistoryColumnBatches(batch).AvailableBlocks, persistedHead.BlockNumber, persistedHead.StateRoot, _formatVersion);
        }

        _availability.PublishWatermark(persistedHead.BlockNumber, _formatVersion);
        _history.SyncWal();
        _formatStamped = true;
        Metrics.FlatHistoryWatermark = (long)persistedHead.BlockNumber;

        // Only once the new marker and watermark are durable: losing this leaves an orphan marker, whereas losing
        // the marker the watermark names would fail the crossing walk's connect. An orphan is also the acceptable
        // outcome of a failure here; aborting the caller's persist over it is not, and a retry could not redo it.
        if (!hasWatermark) return;
        try
        {
            using IColumnsWriteBatch<FlatHistoryColumns> cleanup = _history.StartWriteBatch();
            HistoryAvailability.UnmarkBlock(new HistoryColumnBatches(cleanup).AvailableBlocks, watermark);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (_logger.IsWarn) _logger.Warn($"Could not remove the flat history marker for block {watermark}; it stays as an orphan ({e.Message}).");
        }
        finally
        {
            _availability.ForgetMatchedRoots();
        }
    }

    /// <summary>Capture runs before every flat persist, so a flat state persisted above the watermark means history was
    /// turned on after the node synced without it (for example by <c>Pruning.Mode=None</c> on an upgraded node). The
    /// blocks between are gone, and the first walk could only fail with a vaguer reason, so say why now.</summary>
    /// <remarks>Not a gap: no persisted state yet, a state at genesis (seeded, or captured by the walk), a wipe for a
    /// resync, a pivot image still being written, or a state below a since-block floor, where the watermark follows the
    /// state without rows. A genesis state with no history is also what a crash leaves after it recorded a pivot image
    /// and before the state pointer moved; the next sync begins a new image.</remarks>
    private void ReportFlatStateAboveHistory(IDb metadata)
    {
        if (_pivotImageWriter is { Holds: true } || BasePersistence.ReadWipedForSync(metadata)) return;

        StateId persisted = BasePersistence.ReadCurrentState(metadata);
        if (persisted == StateId.PreGenesis || persisted.BlockNumber == 0 || persisted.BlockNumber < _captureFromBlock) return;

        bool hasWatermark = _availability.TryGetWatermark(out ulong watermark);
        if (hasWatermark && persisted.BlockNumber <= watermark) return;

        DisableCapture(
            $"Flat history cannot follow this node: the flat state is persisted at block {persisted.BlockNumber}, but history is captured " +
            $"{(hasWatermark ? $"only up to block {watermark}" : "for no block")}, and the blocks between are no longer available. This happens " +
            "when history is turned on, for example by Pruning.Mode=None, on a node that synced without it. As-of reads report no history. " +
            "To keep history, wipe the flat and flatHistory databases and sync again.");
    }

    /// <summary>A since-block floor is set by config once and never moves. A published floor above it is a snap
    /// pivot, where this node's history genuinely starts; one below it, or a watermark with no floor at all, is
    /// history captured under a different setting, and publishing over it would strand rows nothing reclaims.
    /// Published before any watermark exists, the one moment the floor-above-watermark guard admits a floor the
    /// watermark has yet to reach; it then sits above the watermark for the whole below-floor phase, and nothing
    /// but <see cref="SeedPivot"/> writes the floor again in this mode.</summary>
    private void PublishSinceBlockFloor()
    {
        if (_availability.TryGetGlobalFloor(out ulong floor))
        {
            if (_captureFromBlock < floor)
            {
                // A pivot publishes watermark == floor and the watermark only grows, so a watermark still below the
                // floor can only mean the configured block was lowered after publishing it.
                bool lowered = !_availability.TryGetWatermark(out ulong captured) || captured < floor;
                if (lowered && _logger.IsWarn) _logger.Warn(
                    $"FlatDb.HistoryRetentionSinceBlock was lowered to {_captureFromBlock}, but the floor was published at {floor} and never " +
                    "moves, so history still starts there. Resync the flatHistory database to start lower.");
                else if (!lowered && _logger.IsInfo) _logger.Info(
                    $"Flat history starts at block {floor}, not at FlatDb.HistoryRetentionSinceBlock {_captureFromBlock}: the floor " +
                    "was published there (a sync pivot, or an earlier setting) and never moves; resync the flatHistory database " +
                    "to start lower.");
            }

            if (_captureFromBlock > floor)
            {
                throw new InvalidConfigurationException(
                    $"FlatDb.HistoryRetentionSinceBlock is {_captureFromBlock}, but this flatHistory database already publishes " +
                    $"its floor at {floor}. A since-block floor never moves, and nothing prunes the rows a raise would leave " +
                    $"below it. Set FlatDb.HistoryRetentionSinceBlock back to {floor}, or resync the flatHistory database.", -1);
            }

            return;
        }

        if (_availability.TryGetWatermark(out ulong watermark))
        {
            throw new InvalidConfigurationException(
                $"FlatDb.HistoryRetention is SinceBlock, but this flatHistory database already holds history captured up to " +
                $"block {watermark} with no floor, under another retention setting. Resync the flatHistory database to " +
                "start it at FlatDb.HistoryRetentionSinceBlock.", -1);
        }

        _availability.PublishGlobalFloor(_captureFromBlock);
    }

    /// <summary>A walk connects at the watermark's marker. The floor is part of that check because a marker below
    /// a rolling floor is pruned data; a since-block writer never prunes, and its watermark legitimately sits below
    /// the floor until capture reaches the first kept block, so only the marker and root decide there.</summary>
    private bool ConnectsAt(ulong block, in ValueHash256 stateRoot) => _captureFromBlock > 0
        ? _availability.IsCoveredAndRootMatches(block, stateRoot)
        : _availability.Matches(block, stateRoot);

    /// <summary>Returns whether it connected.</summary>
    private bool WalkAndCapture(
        ref StateId current,
        bool hasWatermark,
        ulong watermark,
        ISnapshotRepository snapshotRepository,
        PendingV3Writes? pending,
        in HistoryColumnBatches columns,
        CancellationToken cancellationToken)
    {
        while (current != StateId.PreGenesis)
        {
            // A first capture can span the whole in-memory depth under the persistence lock; stay responsive to
            // shutdown. Throwing (never returning) aborts the caller's persist, so the sources survive for a retry.
            cancellationToken.ThrowIfCancellationRequested();

            if (hasWatermark && current.BlockNumber <= watermark)
            {
                // A number-only connect would strand a reorged pre-finalization capture under a healthy watermark.
                if (!ConnectsAt(current.BlockNumber, current.StateRoot))
                {
                    DisableCapture(
                        $"History capture stopped: the captured state root at block {current.BlockNumber} does not match " +
                        $"the chain being persisted ({current.StateRoot}) - a pre-finalization capture was reorged away. " +
                        $"The watermark stays at {watermark}; resync the flatHistory database to re-enable capture.");
                    return false;
                }

                return true;
            }

            if (snapshotRepository.TryLeaseInMemoryState(current, SnapshotTier.InMemoryBase, out Snapshot? snapshot))
            {
                using (snapshot)
                {
                    CaptureBlock(current.BlockNumber, current.StateRoot, snapshot, pending, in columns);
                    current = snapshot.From;
                }
            }
            else if (snapshotRepository.TryLeaseBasePersistedSnapshot(current, out PersistedSnapshot? persisted))
            {
                using (persisted)
                {
                    CaptureBlock(current.BlockNumber, current.StateRoot, persisted, pending, in columns);
                    current = persisted.From;
                }
            }
            else
            {
                break;
            }
        }

        return current == StateId.PreGenesis;
    }

    /// <summary>Disables capture until restart when a required per-block source is missing. Continuing would publish
    /// coverage across a gap whose missing history cannot be reconstructed from compacted state alone.</summary>
    private void ReportUnconnectedWalk(in StateId current, bool hasWatermark, ulong watermark, in StateId persistedHead, ISnapshotRepository snapshotRepository)
    {
        // The walk reports a refusal it did not cause when capture is already off: a reorged capture disables it from
        // inside the walk, and a second Error would name a different, wrong cause and run the one-shot handlers twice.
        if (_permanentGapDetected) return;

        DisableCapture($"History capture stopped at {current} without connecting to the captured range - " +
            $"a required per-block snapshot was unavailable. The walk started at the persisted head " +
            $"{persistedHead}; at the stop {DescribeTiers(current, snapshotRepository)}. The watermark stays at " +
            $"{(hasWatermark ? watermark.ToString() : "none")}; as-of reads above it report no history, and capture " +
            "is disabled until restart.");
    }

    /// <summary>Diagnostics only, and they run on the way into a degradation: leases and the repository's own locks
    /// can throw against a concurrent teardown, and letting that out would abort the persist instead of disabling
    /// capture once, leaving the walk to fail the same way on every round.</summary>
    private static string DescribeTiers(in StateId stateId, ISnapshotRepository snapshotRepository)
    {
        try
        {
            return DescribeTiersCore(stateId, snapshotRepository);
        }
        catch (Exception e)
        {
            return $"the snapshot tiers could not be read ({e.Message})";
        }
    }

    private static string DescribeTiersCore(in StateId stateId, ISnapshotRepository snapshotRepository)
    {
        bool inMemoryBase = snapshotRepository.TryLeaseInMemoryState(stateId, SnapshotTier.InMemoryBase, out Snapshot? baseSnapshot);
        using Snapshot? baseLease = baseSnapshot;
        string baseSpan = inMemoryBase ? $"{baseSnapshot!.From.BlockNumber}->{baseSnapshot.To.BlockNumber}" : "none";

        bool inMemoryCompacted = snapshotRepository.TryLeaseInMemoryState(stateId, SnapshotTier.InMemoryCompacted, out Snapshot? compacted);
        using Snapshot? compactedLease = compacted;
        string compactedSpan = inMemoryCompacted ? $"{compacted!.From.BlockNumber}->{compacted.To.BlockNumber}" : "none";

        bool persistedBase = snapshotRepository.TryLeaseBasePersistedSnapshot(stateId, out PersistedSnapshot? persisted);
        using PersistedSnapshot? persistedLease = persisted;
        string persistedSpan = persistedBase ? $"{persisted!.From.BlockNumber}->{persisted.To.BlockNumber}" : "none";

        int statesAtBlock;
        using (ArrayPoolList<StateId> states = snapshotRepository.GetStatesAtBlockNumber(stateId.BlockNumber)) statesAtBlock = states.Count;

        return $"the snapshot tiers held [in-memory base {baseSpan}, in-memory compacted {compactedSpan}, " +
            $"persisted base {persistedSpan}] and the block carried {statesAtBlock} state(s)";
    }

    /// <summary>Permanently stops capture for this process, notifying dependants so they can persist retained data
    /// before the pending persist prunes the blocks above the watermark.</summary>
    private void DisableCapture(string reason)
    {
        _permanentGapDetected = true;
        Metrics.FlatHistoryCaptureDisabled = 1;
        if (_logger.IsError) _logger.Error(reason +
            " If receipt derivation is enabled, the receipt bodies retained for blocks above the watermark are persisted now (see the receipt store's log for the outcome).");

        try
        {
            CaptureDisabled?.Invoke();
        }
        catch (Exception e)
        {
            // Contained: disabling is one-shot, so a retry would prune without ever re-notifying the handler.
            if (_logger.IsError) _logger.Error("A capture-disabled handler failed; data retained for blocks above the watermark may be lost.", e);
        }
    }

    /// <summary>
    /// Seeds the block-0 changeset from the chain's initial allocations, for a node that cannot capture genesis via
    /// the walk — without it a dormant genesis allocation reads as absent at every height.
    /// </summary>
    /// <remarks>v3 writes no rows (the persisted-flat fallback answers); v2 must write explicit rows. Runs at
    /// startup before block processing - it writes without the persistence lock.</remarks>
    [SkipLocalsInit]
    public void SeedGenesis(IReadOnlyCollection<KeyValuePair<Address, Account>> allocations, in ValueHash256 genesisStateRoot)
    {
        if (!_enabled) return;

        using (IColumnsWriteBatch<FlatHistoryColumns> batch = _history.StartWriteBatch())
        {
            HistoryColumnBatches columns = new(batch);
            HistoryAvailability.MarkBlock(columns.AvailableBlocks, 0, genesisStateRoot, _formatVersion);

            if (!_isV3)
            {
                foreach (KeyValuePair<Address, Account> allocation in allocations)
                {
                    RecordAccount(0, allocation.Key.ToAccountPath, allocation.Value, in columns);
                }
            }
        }

        _availability.ForgetMatchedRoots();

        // The genesis floor a later walk connects to. Deliberately not proof of health: the nodes that reach the
        // seed (history enabled mid-life) are exactly the ones whose first walk fails.
        _availability.PublishWatermark(0, _formatVersion);
        _history.SyncWal();
    }

    /// <summary>Seeds the floor at a snap-sync pivot, publishing watermark = floor = pivot.</summary>
    /// <remarks>
    /// Under v2 (unwindowed) this only records the pivot image, see <see cref="SeedUnwindowedPivot"/>.
    /// No rows are needed under v3: the persisted flat column holds exactly the pivot's state and the fallback answers.
    /// A since-block floor already standing above the pivot stays - the state starts at the pivot, the history at the
    /// configured block. Every slice floor rises with the general one: a row below the pivot resolves through live
    /// state the sync replaced, so nothing below it may stay readable. Receipt bodies still retained in memory for
    /// blocks the pivot passes over are not derivable afterwards. Call at the sync-completion seam before any block
    /// processes on top.
    /// </remarks>
    public void SeedPivot(ulong pivotBlock, in ValueHash256 pivotStateRoot)
    {
        if (!_enabled) return;
        if (!_isV3)
        {
            SeedUnwindowedPivot(pivotBlock, pivotStateRoot);
            return;
        }

        // Raise-only for a rolling floor: seeding a pivot below it would re-admit reads for heights whose rows the
        // pruner has already deleted, and they would answer from live state instead of failing closed. A since-block
        // floor is config, not pruning, so a pivot below it is only where the state starts.
        bool hasFloor = _availability.TryGetGlobalFloor(out ulong currentFloor);
        if (hasFloor && pivotBlock < currentFloor && _captureFromBlock == 0)
        {
            throw new InvalidOperationException(
                $"Cannot seed the flat history floor at pivot {pivotBlock}: it is below the published retention floor " +
                $"{currentFloor}, whose rows are already pruned. Resync the flatHistory database to start from this pivot.");
        }

        bool hasWatermark = _availability.TryGetWatermark(out ulong currentWatermark);
        if (hasWatermark && pivotBlock < currentWatermark)
        {
            throw new InvalidOperationException(
                $"Cannot seed the flat history floor at pivot {pivotBlock}: it is inside the already-captured window, " +
                $"whose watermark is {currentWatermark}. The snap sync replaced the live state the captured history above " +
                "the pivot resolves through, so its as-of reads would answer from the pivot's state instead of failing " +
                "closed. Resync the flatHistory database to start from this pivot.");
        }

        // Nothing prunes below a since-block floor, so the rows this pivot leaves behind stay until the database is
        // wiped. Refusing instead would strand the sync: FinalizeSync cannot be retried in-process.
        if (_captureFromBlock > 0 && hasFloor && hasWatermark && currentWatermark > currentFloor && _logger.IsWarn) _logger.Warn(
            $"Flat history captured from block {currentFloor} to {currentWatermark} is unreachable from pivot {pivotBlock} on: it sits " +
            "below the new floor, and nothing reclaims it in this mode. Resync the flatHistory database to free the space.");

        using (IColumnsWriteBatch<FlatHistoryColumns> batch = _history.StartWriteBatch())
        {
            HistoryColumnBatches columns = new(batch);
            HistoryAvailability.MarkBlock(columns.AvailableBlocks, pivotBlock, pivotStateRoot, _formatVersion);
        }

        // A pivot at the watermark overwrites the marker a reader may already have matched.
        _availability.ForgetMatchedRoots();
        _availability.PublishWatermark(pivotBlock, _formatVersion);
        Metrics.FlatHistoryWatermark = (long)pivotBlock;
        if (!hasFloor || pivotBlock >= currentFloor)
        {
            // Slices first, so no read ever sees a general floor above a slice floor.
            foreach (ScopeFloor scope in _availability.GetScopesArray())
            {
                _availability.TryRaiseScopeFloor(scope.Key, pivotBlock);
            }

            _availability.PublishGlobalFloor(pivotBlock);
        }

        _history.SyncWal();

        if (_captureFromBlock > 0 && pivotBlock > _captureFromBlock && _logger.IsInfo) _logger.Info(
            $"Flat history starts at the sync pivot {pivotBlock}, not at FlatDb.HistoryRetentionSinceBlock {_captureFromBlock}: the node's state starts there.");
    }

    /// <summary>Starts an unwindowed history at a snap-sync pivot. v2 rows are post-values with no fallback, so the
    /// pivot's whole state must be in rows before the history starts there; <see cref="PivotHistoryImageWriter"/>
    /// writes them in the background and publishes the watermark and floor at the pivot when done. The image goes at the
    /// start of the pivot's checkpoint window, so the every-block walk builds proof commitments for the pivot itself.</summary>
    private void SeedUnwindowedPivot(ulong pivotBlock, in ValueHash256 pivotStateRoot)
    {
        if (_availability.TryGetWatermark(out ulong watermark) && (watermark > 0 || _availability.TryGetGlobalFloor(out _)))
        {
            throw new InvalidOperationException(
                $"Cannot start the unwindowed flat history at the sync pivot {pivotBlock}: the flatHistory database already " +
                $"holds history up to block {watermark}, whose rows resolve through state the snap sync replaced. Resync the " +
                "flatHistory database.");
        }

        // The slots copy over from the flat storage column, whose keys and values match history rows only on this layout.
        if (_layout != FlatLayout.Flat)
        {
            DisableCapture(
                $"The sync moved the state to pivot {pivotBlock}, but unwindowed (v2) history can start at a pivot only on " +
                $"FlatDb.Layout={nameof(FlatLayout.Flat)}; this node runs {_layout}. Capture stops here and as-of reads report no " +
                $"history. Resync with FlatDb.Layout={nameof(FlatLayout.Flat)}, or sync from genesis with Sync.FastSync=false.");
            return;
        }

        if (_pivotImageWriter is null)
        {
            throw new InvalidOperationException(
                $"Cannot start the unwindowed flat history at the sync pivot {pivotBlock} without the pivot image writer.");
        }

        DiscardPriorHistory();
        _pivotImageWriter.Begin(pivotBlock, pivotStateRoot, pivotBlock - pivotBlock % _pivotImageGranularity);
    }

    /// <summary>A fresh node executes genesis before it syncs, and an earlier sync attempt can leave part of an image:
    /// either would read through below the new image, and a key gone by the pivot would resurface. Nothing here is
    /// served yet, so all of it goes, at a cost independent of its size.</summary>
    private void DiscardPriorHistory()
    {
        _commitments?.DiscardForPivot();

        ReadOnlySpan<byte> first = [0x00];
        Span<byte> last = stackalloc byte[MaxHistoryKeyLength];
        last.Fill(0xFF);
        try
        {
            foreach (FlatHistoryColumns column in Enum.GetValues<FlatHistoryColumns>())
            {
                bool commitmentColumn = column is FlatHistoryColumns.AccountCommitments or FlatHistoryColumns.StorageCommitments;
                if (commitmentColumn && _commitments is not null) continue;

                IRangeRemovableKeyValueStore removable = (IRangeRemovableKeyValueStore)_history.GetColumnDb(column);
                removable.RemoveRange(first, last);
                removable.ReclaimRange(first, last);
            }

            _history.SyncWal();
        }
        finally
        {
            _availability.ForgetObservedRecords();
        }

        _formatStamped = false;
    }

    [SkipLocalsInit]
    private void CaptureBlock(ulong block, in ValueHash256 stateRoot, Snapshot snapshot, PendingV3Writes? pending, in HistoryColumnBatches columns)
    {
        HistoryAvailability.MarkBlock(columns.AvailableBlocks, block, stateRoot, _formatVersion, stampFormat: !_formatStamped);
        _commitments?.Capture(block, snapshot);

        foreach (KeyValuePair<HashedKey<Address>, bool> destructed in snapshot.SelfDestructedStorageAddresses)
        {
            // Value == true means the account had no persisted storage before the destruct; PersistenceManager
            // skips the flat range-delete in that case, so there is nothing in history to shadow either.
            if (destructed.Value) continue;

            ValueHash256 addrHash = destructed.Key.Key.ToAccountPath;
            _storageClears.RecordClear(block, addrHash.Bytes, columns.StorageClears);

            // Tracked before the enumeration, so an account that trips the cap still gets splices for its
            // in-walk slots. The reader answers from those rows; the poison only refuses reads that would
            // otherwise fall through to the live column.
            if (_isV3) pending!.TrackDestruct(addrHash, block);
        }

        foreach (KeyValuePair<HashedKey<Address>, Account?> change in snapshot.Accounts)
        {
            Address address = change.Key.Key;
            if (_isV3)
                RecordAccountV3(block, address.ToAccountPath, change.Value, pending!, columns.AccountHistory);
            else
                RecordAccount(block, address.ToAccountPath, change.Value, in columns);
        }

        Span<byte> storageKey = stackalloc byte[BaseFlatPersistence.StorageKeyLength];
        Span<byte> storageValue = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
        foreach (KeyValuePair<HashedKey<(Address, UInt256)>, UInt256?> change in snapshot.Storages)
        {
            (Address addr, UInt256 slot) = change.Key.Key;
            if (_isV3)
                RecordStorageV3(block, addr.ToAccountPath, slot, change.Value, storageKey, storageValue, pending!, columns.StorageHistory);
            else
                RecordStorage(block, addr.ToAccountPath, slot, change.Value, storageKey, storageValue, in columns);
        }

        if (!_isV3) return;

        foreach (KeyValuePair<HashedKey<Address>, bool> destructed in snapshot.SelfDestructedStorageAddresses)
        {
            if (destructed.Value) continue;

            ValueHash256 addrHash = destructed.Key.Key.ToAccountPath;
            HandleSelfDestructV3(block, addrHash, addrHash.Bytes, pending!, columns.StorageHistory, columns.StorageClears);
        }
    }

    /// <summary>
    /// Captures a block whose in-memory base was converted to the persisted tier by long-finality Phase 2 — the
    /// persisted base holds the same one-block changeset.
    /// </summary>
    [SkipLocalsInit]
    private void CaptureBlock(ulong block, in ValueHash256 stateRoot, PersistedSnapshot snapshot, PendingV3Writes? pending, in HistoryColumnBatches columns)
    {
        using WholeReadSession session = snapshot.BeginWholeReadSession(adviseDontNeedOnDispose: _commitments?.IsCapturing != true);
        WholeReadScanner scanner = PersistedSnapshotScanner.ForWholeRead(session, snapshot);

        HistoryAvailability.MarkBlock(columns.AvailableBlocks, block, stateRoot, _formatVersion, stampFormat: !_formatStamped);
        _commitments?.Capture(block, snapshot);

        Span<byte> storageKey = stackalloc byte[BaseFlatPersistence.StorageKeyLength];
        Span<byte> storageValue = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
        foreach (WholeReadScanner.PerAddressEntry entry in scanner.PerAddresses)
        {
            ValueHash256 addrHash = KeccakCache.Compute(entry.Address.AsSpan);

            if (entry.SelfDestructFlag is false)
            {
                _storageClears.RecordClear(block, addrHash.Bytes, columns.StorageClears);

                if (_isV3) pending!.TrackDestruct(addrHash, block);
            }

            if (entry.HasAccount)
            {
                using NoOpPin pin = entry.PinAccount();
                ReadOnlySpan<byte> account = WholeReadScanner.PerAddressEntry.SlimAccount(pin.Buffer);
                if (_isV3)
                    pending!.TrackAccount(addrHash, block, account, columns.AccountHistory, _accountHistoryV3!);
                else
                    RecordAccount(block, addrHash, account, in columns);
            }

            foreach (WholeReadScanner.SlotEntry slot in entry.Slots)
            {
                if (_isV3)
                {
                    RecordStorageV3(block, addrHash, slot.Slot, slot.Value, storageKey, storageValue, pending!, columns.StorageHistory);
                }
                else
                {
                    RecordStorage(block, addrHash, slot.Slot, slot.Value, storageKey, storageValue, in columns);
                }
            }

            if (_isV3 && entry.SelfDestructFlag is false)
            {
                HandleSelfDestructV3(block, addrHash, addrHash.Bytes, pending!, columns.StorageHistory, columns.StorageClears);
            }
        }
    }

    private void RecordAccount(ulong block, in ValueHash256 addrHash, Account? account, scoped in HistoryColumnBatches columns)
    {
        if (account is null)
        {
            RecordAccount(block, addrHash, ReadOnlySpan<byte>.Empty, in columns);
            return;
        }

        using ArrayPoolSpan<byte> value = AccountDecoder.Slim.EncodeToArrayPoolSpan(account);
        RecordAccount(block, addrHash, value, in columns);
    }

    /// <param name="slimAccount">The account's slim RLP; empty when the account is deleted.</param>
    private void RecordAccount(ulong block, in ValueHash256 addrHash, ReadOnlySpan<byte> slimAccount, scoped in HistoryColumnBatches columns) =>
        _accountHistory!.RecordChange(block, addrHash.Bytes, slimAccount, columns.AccountHistory);

    private void RecordStorage(ulong block, in ValueHash256 addrHash, in UInt256 slot, in UInt256? value, Span<byte> keyBuffer, Span<byte> valueBuffer, scoped in HistoryColumnBatches columns)
    {
        ValueHash256 slotHash = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(slot, ref slotHash);
        ReadOnlySpan<byte> flatKey = BaseFlatPersistence.EncodeStorageKeyHashedWithShortPrefix(keyBuffer, addrHash, slotHash);

        // A removed slot, or one stripped to empty (zero), is a tombstone — matching the flat column,
        // which removes / stores an empty value in the same cases.
        int written = value is UInt256 slotValue
            ? BaseFlatPersistence.EncodeSlotValue(slotValue, _rlpWrapSlots, valueBuffer)
            : 0;
        _storageHistory!.RecordChange(block, flatKey, valueBuffer[..written], columns.StorageHistory);
    }

    /// <summary>The walk visits newest-to-oldest, so this post-value finalizes the newer pending touch.</summary>
    private void RecordAccountV3(ulong block, in ValueHash256 addrHash, Account? account, PendingV3Writes pending, IWriteBatch accountBatch) =>
        pending.TrackAccount(addrHash, block, account, accountBatch, _accountHistoryV3!);

    private void RecordStorageV3(ulong block, in ValueHash256 addrHash, in UInt256 slot, in UInt256? value, Span<byte> keyBuffer, Span<byte> valueBuffer, PendingV3Writes pending, IWriteBatch storageBatch)
    {
        ValueHash256 slotHash = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(slot, ref slotHash);
        pending.TrackStorage(addrHash, slotHash, block, value, keyBuffer, valueBuffer, storageBatch, _storageHistoryV3!);
    }

    /// <summary>v3 only: a self-destruct wipes slots via a range-delete with no per-slot entries, so the account's
    /// persisted slots are enumerated and fed through the pending mechanism as synthetic empty-post-value touches.
    /// Slots first written lower in this same walk are absent from the persisted column and so invisible here;
    /// <see cref="PendingV3Writes.TrackDestruct"/> covers them when the walk reaches them.
    /// Above <see cref="DestructSlotEnumerationCap"/> slots, poisons the account for this block instead; the read
    /// path fails closed for it.</summary>
    private void HandleSelfDestructV3(ulong block, in ValueHash256 addrHash, scoped ReadOnlySpan<byte> accountKey, PendingV3Writes pending, IWriteBatch storageBatch, IWriteBatch clearsBatch)
    {
        using IPersistence.IFlatIterator slots = _persistedFlatReader.CreateStorageIterator(addrHash, ValueKeccak.Zero, ValueKeccak.MaxValue);
        Span<byte> storageKeyBuffer = stackalloc byte[BaseFlatPersistence.StorageKeyLength];
        int slotCount = 0;
        while (slots.MoveNext())
        {
            if (++slotCount > DestructSlotEnumerationCap)
            {
                _storageClears.RecordPoisonedClear(block, accountKey, clearsBatch);
                Metrics.FlatHistoryPoisonedDestructs++;
                if (_logger.IsWarn) _logger.Warn(
                    $"Account {addrHash} self-destructed at block {block} with more than {DestructSlotEnumerationCap} persisted slots; " +
                    "its per-slot pre-values were not recorded, so storage reads for it below this block will fail closed.");
                return;
            }

            pending.TrackStorage(addrHash, slots.CurrentKey, block, null, storageKeyBuffer, Span<byte>.Empty, storageBatch, _storageHistoryV3!);
        }
    }

    private const int PreValueMultiGetChunkSize = 1024;

    /// <summary>Resolves the oldest touches from the persisted flat column, which still holds pre-walk values.
    /// A walk-local destruct below a pending touch is spliced in - the counterpart of
    /// <see cref="PendingV3Writes.TrackStorage"/>'s in-walk splice, needing no lower bound because the pending
    /// touch is the walk's lowest for the key.</summary>
    private void ResolvePendingV3(PendingV3Writes pending, in HistoryColumnBatches columns)
    {
        if (pending.Accounts.Count == 0 && pending.Storages.Count == 0) return;

        IWriteBatch accountBatch = columns.AccountHistory;
        IWriteBatch storageBatch = columns.StorageHistory;

        int accountCount = pending.Accounts.Count;
        int storageCount = pending.Storages.Count;
        int chunkCapacity = Math.Min(PreValueMultiGetChunkSize, Math.Max(accountCount, storageCount));
        using ArrayPoolSpan<byte> keyBuffer = new(chunkCapacity * BaseFlatPersistence.StorageKeyLength);
        using ArrayPoolSpan<Range> preValueBuffer = new(chunkCapacity);
        using PreValueBytes preValueBytes = new();

        KeyValuePair<ValueHash256, ulong>[] accounts = ArrayPool<KeyValuePair<ValueHash256, ulong>>.Shared.Rent(accountCount);
        ((ICollection<KeyValuePair<ValueHash256, ulong>>)pending.Accounts).CopyTo(accounts, 0);
        Array.Sort(accounts, 0, accountCount, AccountKeyOrder);

        for (int offset = 0; offset < accountCount; offset += PreValueMultiGetChunkSize)
        {
            int count = Math.Min(PreValueMultiGetChunkSize, accountCount - offset);
            Span<byte> keys = keyBuffer.Slice(0, count * BaseFlatPersistence.AccountKeyLength);
            for (int i = 0; i < count; i++)
            {
                HistoryKeyLayout.ToFlatStateKey(accounts[offset + i].Key.Bytes).CopyTo(keys[(i * BaseFlatPersistence.AccountKeyLength)..]);
            }

            Span<Range> preValues = preValueBuffer.Slice(0, count);
            preValueBytes.Reset();
            _persistedAccounts.GetMany(keys, BaseFlatPersistence.AccountKeyLength, preValues, preValueBytes);
            for (int i = 0; i < count; i++)
            {
                _accountHistoryV3!.RecordPreValue(accounts[offset + i].Value, accounts[offset + i].Key.Bytes, preValueBytes[preValues[i]], accountBatch);
            }
        }

        ArrayPool<KeyValuePair<ValueHash256, ulong>>.Shared.Return(accounts);

        KeyValuePair<PendingV3Writes.SlotKey, ulong>[] storages = ArrayPool<KeyValuePair<PendingV3Writes.SlotKey, ulong>>.Shared.Rent(storageCount);
        ((ICollection<KeyValuePair<PendingV3Writes.SlotKey, ulong>>)pending.Storages).CopyTo(storages, 0);
        Array.Sort(storages, 0, storageCount, StorageKeyOrder);

        for (int offset = 0; offset < storageCount; offset += PreValueMultiGetChunkSize)
        {
            int count = Math.Min(PreValueMultiGetChunkSize, storageCount - offset);
            Span<byte> keys = keyBuffer.Slice(0, count * BaseFlatPersistence.StorageKeyLength);
            for (int i = 0; i < count; i++)
            {
                BaseFlatPersistence.EncodeStorageKeyHashedWithShortPrefix(keys.Slice(i * BaseFlatPersistence.StorageKeyLength, BaseFlatPersistence.StorageKeyLength), storages[offset + i].Key.AddrPath, storages[offset + i].Key.SlotHash);
            }

            Span<Range> preValues = preValueBuffer.Slice(0, count);
            preValueBytes.Reset();
            _persistedStorage.GetMany(keys, BaseFlatPersistence.StorageKeyLength, preValues, preValueBytes);
            for (int i = 0; i < count; i++)
            {
                ulong touch = storages[offset + i].Value;
                ReadOnlySpan<byte> key = keys.Slice(i * BaseFlatPersistence.StorageKeyLength, BaseFlatPersistence.StorageKeyLength);
                ReadOnlySpan<byte> preValue = preValueBytes[preValues[i]];

                if (pending.Destructs.Count != 0
                    && pending.Destructs.TryGetValue(storages[offset + i].Key.AddrPath, out ulong destructBlock)
                    && destructBlock < touch)
                {
                    _storageHistoryV3!.RecordPreValue(destructBlock, key, preValue, storageBatch);
                    preValue = ReadOnlySpan<byte>.Empty;
                }

                _storageHistoryV3!.RecordPreValue(touch, key, preValue, storageBatch);
            }
        }

        ArrayPool<KeyValuePair<PendingV3Writes.SlotKey, ulong>>.Shared.Return(storages);
    }

    /// <summary>Copies each pre-value a multi-get finds into one pooled buffer, so a lookup allocates no value
    /// arrays. A missing key keeps the default range, which reads back as an empty pre-value.</summary>
    private sealed class PreValueBytes : IValueDecoder<Range>, IDisposable
    {
        private byte[] _bytes = ArrayPool<byte>.Shared.Rent(PreValueMultiGetChunkSize * 32);
        private int _length;

        public ReadOnlySpan<byte> this[Range range] => _bytes.AsSpan(range);

        public void Reset() => _length = 0;

        public Range Decode(ReadOnlySpan<byte> buffer)
        {
            int start = _length;
            int end = start + buffer.Length;
            if (end > _bytes.Length) Grow(end);
            buffer.CopyTo(_bytes.AsSpan(start));
            _length = end;
            return start..end;
        }

        private void Grow(int required)
        {
            byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(required, _bytes.Length * 2));
            _bytes.AsSpan(0, _length).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_bytes);
            _bytes = larger;
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_bytes);
    }

    // Sorted so each multi-get hands the persisted column keys in key order (grouped per account for storage),
    // sharing index and data blocks instead of hitting them randomly per chunk.
    private static readonly IComparer<KeyValuePair<ValueHash256, ulong>> AccountKeyOrder =
        Comparer<KeyValuePair<ValueHash256, ulong>>.Create(static (a, b) => a.Key.Bytes.SequenceCompareTo(b.Key.Bytes));

    private static readonly IComparer<KeyValuePair<PendingV3Writes.SlotKey, ulong>> StorageKeyOrder =
        Comparer<KeyValuePair<PendingV3Writes.SlotKey, ulong>>.Create(static (a, b) =>
        {
            int byAccount = a.Key.AddrPath.Bytes.SequenceCompareTo(b.Key.AddrPath.Bytes);
            return byAccount != 0 ? byAccount : a.Key.SlotHash.Bytes.SequenceCompareTo(b.Key.SlotHash.Bytes);
        });

    /// <summary>Per-walk deferred-resolution state. Keyed on value structs so tracking a touch allocates nothing.
    /// Post-values are encoded only when a row is written: a key's first touch in the walk writes nothing.</summary>
    internal sealed class PendingV3Writes(bool rlpWrapSlots)
    {
        private const int AccountRlpBufferSize = 256;
        // Above what a capture of one persisted chunk normally tracks. A longer walk, a catch-up after a restart, grows
        // the maps far past it; trimming back to it, not to zero, releases that walk's memory without making a chunk
        // near the limit regrow its map from nothing on every capture.
        private const int MaxRetainedEntries = 1 << 16;

        public readonly record struct SlotKey(ValueHash256 AddrPath, ValueHash256 SlotHash);

        public readonly Dictionary<ValueHash256, ulong> Accounts = [];
        public readonly Dictionary<SlotKey, ulong> Storages = [];
        public readonly Dictionary<ValueHash256, ulong> Destructs = [];

        public void Clear()
        {
            Clear(Accounts);
            Clear(Storages);
            Clear(Destructs);
        }

        private static void Clear<TKey>(Dictionary<TKey, ulong> map) where TKey : notnull
        {
            map.Clear();
            if (map.EnsureCapacity(0) > MaxRetainedEntries) map.TrimExcess(MaxRetainedEntries);
        }

        /// <summary>Keeps the lowest destruct seen, for slots first written lower in this same walk.</summary>
        public void TrackDestruct(in ValueHash256 addrPath, ulong block) => Destructs[addrPath] = block;

        [SkipLocalsInit]
        public void TrackAccount(in ValueHash256 addrPath, ulong block, Account? postValue, IWriteBatch batch, HistoryStoreV3 store)
        {
            if (!TouchAccount(addrPath, block, out ulong newerTouch)) return;

            Span<byte> rlp = stackalloc byte[AccountRlpBufferSize];
            store.RecordPreValue(newerTouch, addrPath.Bytes, EncodeAccount(postValue, rlp), batch);
        }

        /// <param name="slimPostValue">The post-value's slim RLP; empty when the account is deleted.</param>
        public void TrackAccount(in ValueHash256 addrPath, ulong block, ReadOnlySpan<byte> slimPostValue, IWriteBatch batch, HistoryStoreV3 store)
        {
            if (TouchAccount(addrPath, block, out ulong newerTouch)) store.RecordPreValue(newerTouch, addrPath.Bytes, slimPostValue, batch);
        }

        /// <summary>Makes <paramref name="block"/> the key's oldest touch.</summary>
        /// <returns>Whether a newer touch in another block is pending, which this touch's post-value resolves.</returns>
        private bool TouchAccount(in ValueHash256 addrPath, ulong block, out ulong newerTouch)
        {
            ref ulong entry = ref CollectionsMarshal.GetValueRefOrAddDefault(Accounts, addrPath, out bool exists);
            newerTouch = entry;
            entry = block;
            // A same-block re-touch stays pending: resolving it would fabricate a pre-value.
            return exists && newerTouch != block;
        }

        public void TrackStorage(
            in ValueHash256 addrPath,
            in ValueHash256 slotHash,
            ulong block,
            in UInt256? postValue,
            Span<byte> keyBuffer,
            Span<byte> valueBuffer,
            IWriteBatch batch,
            HistoryStoreV3 store)
        {
            ref ulong entry = ref CollectionsMarshal.GetValueRefOrAddDefault(Storages, new SlotKey(addrPath, slotHash), out bool exists);
            if (exists && entry == block) return; // destruct wipe + same-block rewrite: leave the entry pending

            // A destruct standing between this touch and the next one up wiped the slot without enumerating it,
            // the slot having been absent from the persisted column at the time. Splice it into the chain: this
            // touch's post-value is what the destruct erased, and the next touch up therefore starts from empty.
            if (Destructs.Count != 0
                && Destructs.TryGetValue(addrPath, out ulong destructBlock)
                && destructBlock > block
                && (!exists || destructBlock < entry))
            {
                ReadOnlySpan<byte> destructKey = BaseFlatPersistence.EncodeStorageKeyHashedWithShortPrefix(keyBuffer, addrPath, slotHash);
                if (exists) store.RecordPreValue(entry, destructKey, ReadOnlySpan<byte>.Empty, batch);
                store.RecordPreValue(destructBlock, destructKey, EncodeSlot(postValue, valueBuffer), batch);
                entry = block;
                return;
            }

            if (exists)
            {
                ReadOnlySpan<byte> flatKey = BaseFlatPersistence.EncodeStorageKeyHashedWithShortPrefix(keyBuffer, addrPath, slotHash);
                store.RecordPreValue(entry, flatKey, EncodeSlot(postValue, valueBuffer), batch);
            }

            entry = block;
        }

        private static ReadOnlySpan<byte> EncodeAccount(Account? account, Span<byte> buffer)
        {
            if (account is null) return ReadOnlySpan<byte>.Empty;

            int contentLength = AccountDecoder.Slim.GetContentLength(account);
            RlpWriter writer = RlpWriter.ContentWriter(buffer);
            AccountDecoder.Slim.Encode(account, ref writer, contentLength);
            return buffer[..Rlp.LengthOfSequence(contentLength)];
        }

        private ReadOnlySpan<byte> EncodeSlot(in UInt256? value, Span<byte> buffer) =>
            value is UInt256 slotValue ? buffer[..BaseFlatPersistence.EncodeSlotValue(slotValue, rlpWrapSlots, buffer)] : ReadOnlySpan<byte>.Empty;
    }

    private readonly ref struct HistoryColumnBatches(IColumnsWriteBatch<FlatHistoryColumns> batch)
    {
        public readonly IWriteBatch AccountHistory = batch.GetColumnBatch(FlatHistoryColumns.AccountHistory);
        public readonly IWriteBatch StorageHistory = batch.GetColumnBatch(FlatHistoryColumns.StorageHistory);
        public readonly IWriteBatch StorageClears = batch.GetColumnBatch(FlatHistoryColumns.StorageClears);
        public readonly IWriteBatch AvailableBlocks = batch.GetColumnBatch(FlatHistoryColumns.AvailableBlocks);
    }
}
