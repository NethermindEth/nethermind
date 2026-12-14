// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.PersistedSnapshots.Storage;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.History.Proofs;

public sealed class ForwardCommitmentCapture(
    IColumnsDb<FlatHistoryColumns> history,
    CommitmentDepthPolicy policy,
    CommitmentMetadata metadata,
    ArchiveProofSettings settings,
    CommitmentReclaimer reclaimer,
    ILogManager logManager) : IDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<ForwardCommitmentCapture>();
    private readonly SortedDictionary<ulong, CapturedBlock> _captured = [];
    private ulong _firstCaptured;
    private ulong _lastCaptured;
    private bool _stopped;
    private CommitmentEmitter? _emitter;

    public bool Enabled => settings.BuildEnabled;
    public bool IsCapturing => Enabled && !_stopped;

    public void Capture(ulong block, Snapshot snapshot)
    {
        if (!IsCapturing) return;

        if (snapshot.TryAcquire()) Hold(block, new CapturedBlock(snapshot, null));
        else Stop(new InvalidOperationException($"The snapshot of block {block} was released while it was being captured."));
    }

    public void Capture(ulong block, PersistedSnapshot snapshot)
    {
        if (!IsCapturing) return;

        if (snapshot.TryAcquire()) Hold(block, new CapturedBlock(null, snapshot));
        else Stop(new InvalidOperationException($"The persisted snapshot of block {block} was released while it was being captured."));
    }

    /// <summary>Drops everything captured so far, rows and series included, for a history restarting at a snap pivot.</summary>
    public void DiscardForPivot()
    {
        _emitter?.Dispose();
        _emitter = null;
        Discard();
        metadata.DiscardForPivot();
    }

    public void Discard()
    {
        foreach (CapturedBlock captured in _captured.Values) captured.Release();
        _captured.Clear();
    }

    public void Dispose()
    {
        _emitter?.Dispose();
        _emitter = null;
        Discard();
    }

    public void Complete()
    {
        if (_captured.Count == 0) return;

        try
        {
            Replay();
        }
        catch (Exception e)
        {
            Stop(e);
        }
        finally
        {
            Discard();
        }
    }

    private void Hold(ulong block, CapturedBlock captured)
    {
        if (_captured.Remove(block, out CapturedBlock replaced)) replaced.Release();

        if (_captured.Count == 0 || block < _firstCaptured) _firstCaptured = block;
        if (_captured.Count == 0 || block > _lastCaptured) _lastCaptured = block;
        _captured[block] = captured;
    }

    private void Stop(Exception e)
    {
        _stopped = true;
        _emitter?.Dispose();
        _emitter = null;
        Discard();
        if (_logger.IsError) _logger.Error("Archive proof commitment capture at the tip failed and is stopped until restart; the retrofit walk can rebuild the missing range.", e);
    }

    private void Replay()
    {
        ulong first = _firstCaptured;
        ulong last = _lastCaptured;

        EnsureStamp();
        CommitmentEmitter emitter = _emitter ??= CommitmentEmitter.ForTip(history, policy, metadata);
        foreach ((ulong block, CapturedBlock captured) in _captured)
        {
            emitter.BeginBlock(block);
            if (captured.InMemory is { } snapshot) Record(emitter, snapshot);
            else Record(emitter, captured.Persisted!);
            emitter.CompleteBlock();
        }

        emitter.FlushOpenWindows();

        metadata.AdvanceTipSeries(first, last, out bool restarted);
        if (restarted && _logger.IsWarn) _logger.Warn(
            $"Archive proof commitments at the tip resume at block {first} after a gap; the series restarts there and the gap is left to the retrofit walk.");
        reclaimer.PruneBelow(last);
    }

    private void EnsureStamp() => metadata.EnsureLayout(policy, settings.DiscardMismatchedLayout, _logger);

    private static void Record(CommitmentEmitter emitter, Snapshot snapshot)
    {
        foreach ((TreePath path, _, NodeRecord record) in snapshot.StateNodes)
        {
            emitter.RecordAccountNode(path, record.Rlp);
        }

        foreach ((Hash256 accountPath, TreePath path, _, NodeRecord record) in snapshot.StorageNodes)
        {
            emitter.RecordStorageNode(new ValueHash256(accountPath.Bytes), path, record.Rlp);
        }
    }

    private static void Record(CommitmentEmitter emitter, PersistedSnapshot snapshot)
    {
        using WholeReadSession session = snapshot.BeginWholeReadSession();
        WholeReadScanner scanner = PersistedSnapshotScanner.ForWholeRead(session, snapshot);
        foreach (WholeReadScanner.StateNodeEntry entry in scanner.StateNodes)
        {
            emitter.RecordAccountNode(entry.Path, entry.Rlp);
        }

        foreach (WholeReadScanner.StorageNodeEntry entry in scanner.StorageNodes)
        {
            emitter.RecordStorageNode(entry.AddressHash, entry.Path, entry.Rlp);
        }
    }

    private readonly record struct CapturedBlock(Snapshot? InMemory, PersistedSnapshot? Persisted)
    {
        public void Release()
        {
            InMemory?.Dispose();
            Persisted?.Dispose();
        }
    }
}
