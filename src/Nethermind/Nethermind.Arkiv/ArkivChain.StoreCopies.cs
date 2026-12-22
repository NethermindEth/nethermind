// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Testably.Abstractions;

namespace Nethermind.Arkiv;

public sealed partial class ArkivChain
{
    private string CheckpointRoot => _storeDirectory + ".checkpoints";

    private Task _checkpointing = Task.CompletedTask;
    // Copies a restore tried and could not use: the next copy made replaces them, whatever their block. Under the execution lock.
    private readonly HashSet<string> _unusableCheckpoints = [];

    // The block of the newest store copy, or of the last try at one. Under the execution lock.
    private ulong? _lastCheckpoint;

    internal Task Checkpointing => _checkpointing;

    /// <summary>Starts a store copy in the background at the first block of an interval that has none. The caller holds the execution lock.</summary>
    private void MaybeCheckpoint(ulong number)
    {
        ulong interval = _config.CheckpointInterval;
        if (interval == 0 || _stopping.IsCancellationRequested) return;
        if (_lastCheckpoint is null)
        {
            string[] directories = Directory.Exists(CheckpointRoot) ? Directory.GetDirectories(CheckpointRoot) : [];
            _lastCheckpoint = directories.Where(IsCheckpoint).Select(CheckpointNumber).DefaultIfEmpty().Max();
        }
        if (number / interval == _lastCheckpoint / interval) return;
        _lastCheckpoint = number;
        if (!_checkpointing.IsCompleted)
        {
            if (_logger.IsInfo) _logger.Info($"Arkiv: no store copy at block {number}: the one before is still being made");
            return;
        }
        ulong store = _handle;
        _checkpointing = Task.Run(() => Checkpoint(store));
    }

    /// <summary>Copies the open store for a later reorg to restore; imports go on meanwhile, except during the second pass (<see cref="TwoPassCopy"/>).</summary>
    private void Checkpoint(ulong store)
    {
        string staging = Path.Combine(CheckpointRoot, CheckpointStaging);
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(CheckpointRoot);
            EnsureSpace(CheckpointRoot, StoreBytes(_storeDirectory), "a store copy");
            TwoPassCopy copy = CopyOf(_storeDirectory, staging);
            copy.CopyAll(_stopping.Token);

            ulong number;
            Hash256 hash;
            lock (_lock)
            {
                EnsureStillOpen(store);
                // After blocks that changed nothing the files hold an earlier block with the same state root, which a
                // restore accepts (ValidateCheckpointStore).
                (number, hash) = AdoptionUnrecorded() ? throw new InvalidOperationException("the arkiv database has not recorded the store's head yet") : Head;
                copy.CopyChanged();
            }
            copy.Flush();

            string? older = OlderCheckpoint(number, hash);
            List<string> retired;
            // A restore holds this lock, so it never finds a copy that is only partly there.
            lock (_lock)
            {
                // After a restore this copy is of the branch the node has left, and would retire the one the restore used.
                EnsureStillOpen(store);
                retired = PublishCheckpoint(staging, number, hash, older);
            }
            foreach (string directory in retired) DeleteStaging(directory);
            if (_logger.IsInfo) _logger.Info($"Arkiv: store copy at block {number} ({hash.ToShortString()})");
        }
        catch (Exception e)
        {
            // A copy is a recovery aid: the blocks are committed whether or not it succeeds.
            DeleteStaging(staging);
            if (_logger.IsError && !_stopping.IsCancellationRequested) _logger.Error("Arkiv: making a store copy failed", e);
        }
    }

    private void EnsureStillOpen(ulong store)
    {
        if (_handle == 0 || _handle != store) throw new InvalidOperationException("the store was closed or replaced while it was being copied");
    }

    private void EnsureSpace(string directory, long required, string what)
    {
        if (_availableSpace(directory) is { } available && available < required)
            throw new IOException($"Arkiv: {what} needs {required} bytes, but {directory} has {available} bytes free");
    }

    /// <summary>The copy to keep beside a new one, for a reorg that reaches behind it: the newest below it on its own branch or, with none there, the newest below it.</summary>
    /// <remarks>Not under the execution lock, as the walk down the branch can be several intervals long. Only the caller's task publishes and retires copies.</remarks>
    private string? OlderCheckpoint(ulong number, Hash256 hash)
    {
        string[] below;
        lock (_lock) below = [.. Directory.GetDirectories(CheckpointRoot).Where(c => IsCheckpoint(c) && CheckpointNumber(c) < number && !_unusableCheckpoints.Contains(c)).OrderDescending(StringComparer.Ordinal)];
        if (below.Length < 2) return below.FirstOrDefault();
        IBlockTree tree = _blockTree.Value;
        BlockHeader? ancestor = tree.FindHeader(hash, BlockTreeLookupOptions.None, number);
        foreach (string directory in below)
        {
            ancestor = FindAncestor(tree, ancestor, CheckpointNumber(directory));
            if (Path.GetFileName(directory) == $"{ancestor?.Number:D12}-{ancestor?.Hash}") return directory;
        }
        return below[0];
    }

    /// <summary>Gives the complete copy in <paramref name="staging"/> its name and retires the others, except <paramref name="older"/> if it is still usable.</summary>
    /// <returns>The retired copies, under names no restore reads, for the caller to delete.</returns>
    private List<string> PublishCheckpoint(string staging, ulong number, Hash256 hash, string? older)
    {
        List<string> retired = [];
        string target = Path.Combine(CheckpointRoot, $"{number:D12}-{hash}");
        // A copy of the same block made before a restore that could not use it.
        if (Directory.Exists(target)) Retire(target);
        Directory.Move(staging, target);

        foreach (string directory in Directory.GetDirectories(CheckpointRoot))
        {
            if (directory == target || !IsCheckpoint(directory)) continue;
            if (directory != older || _unusableCheckpoints.Contains(directory)) Retire(directory);
        }
        _unusableCheckpoints.Clear();
        return retired;

        void Retire(string directory)
        {
            string name = directory + PartialSuffix;
            if (Directory.Exists(name)) Directory.Delete(name, recursive: true);
            Directory.Move(directory, name);
            retired.Add(name);
        }
    }

    /// <summary>Removes what a stopped process left beside the store: a state download, served state files, unfinished or retired store copies.</summary>
    private void SweepLeftovers()
    {
        DeleteStaging(IncomingDirectory);
        DeleteStaging(ServedRoot);
        if (!Directory.Exists(CheckpointRoot)) return;
        foreach (string directory in Directory.GetDirectories(CheckpointRoot, "*" + PartialSuffix))
        {
            if (Path.GetFileName(directory) == CheckpointStaging || IsCheckpoint(directory[..^PartialSuffix.Length])) DeleteStaging(directory);
        }
    }

    /// <summary>Whether <paramref name="path"/> has the name of a store copy: nothing else beside them is ever removed.</summary>
    private static bool IsCheckpoint(string path)
    {
        ReadOnlySpan<char> name = Path.GetFileName(path.AsSpan());
        return name.Length == 12 + 1 + 2 + 2 * Hash256.Size
            && !name[..12].ContainsAnyExceptInRange('0', '9')
            && name[12..15] is "-0x"
            && !name[15..].ContainsAnyExcept(LowerHexDigits);
    }

    /// <summary>The block number in the name of a store copy.</summary>
    private static ulong CheckpointNumber(string path) => ulong.Parse(Path.GetFileName(path.AsSpan())[..12]);

    private const string PartialSuffix = ".partial";
    private const string CheckpointStaging = "next" + PartialSuffix;
    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");

    /// <summary>Puts the newest usable store copy on the new branch's ancestry in the live store's place.</summary>
    /// <remarks>A copy that does not fit, cannot be read or does not hold its block is logged and the next older one tried; when none is left, the last failure is thrown.</remarks>
    /// <returns>The block the restored store holds.</returns>
    private BlockHeader RestoreCheckpointOnAncestry(BlockHeader forkCursor, List<BlockHeader> ancestry)
    {
        IBlockTree tree = _blockTree.Value;
        List<(string Copy, BlockHeader Header)> candidates = CheckpointsOnAncestry(tree, forkCursor, ancestry);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                "Arkiv: a reorg reaches below the GolemDB store's head and no store copy lies on the new branch. GolemDB cannot rewind; " +
                $"resync the Arkiv store, or restore a backup taken on the new branch. Arkiv.{nameof(IArkivConfig.CheckpointInterval)} " +
                "makes copies for later reorgs.");
        }

        RefuseLeftoverBackup();

        BlockHeader restored;
        for (int i = 0; ; i++)
        {
            (string copy, BlockHeader header) = candidates[i];
            try
            {
                restored = StageCheckpoint(copy, header, tree);
                break;
            }
            catch (Exception e)
            {
                DeleteStaging(RestoreStaging);
                bool last = i == candidates.Count - 1;
                if (_logger.IsWarn) _logger.Warn($"Arkiv: could not restore the store copy at {copy}{(last ? string.Empty : "; trying an older one")}: {e}");
                if (last) throw;
            }
        }

        try
        {
            EntityHistoryRepair historyRepair = BuildEntityHistoryRepair(Head.Hash, restored, tree);
            RefuseLeftoverBackup();
            PersistRestoreJournal();

            SwapInStaged(restored, () => PublishReplacementHead(restored.Number, restored.Hash!, historyRepair,
                $"restoring the store copy at block {restored.Number} could not rebuild every restored block's entity history from cached results"));
            _lastCheckpoint = restored.Number;
            return restored;
        }
        catch
        {
            // With the live store still open nothing was renamed, or the swap was undone. A journal whose write failed may
            // still have been written.
            if (_handle != 0) DiscardUnpublishedRestore(RestoreStaging, RestoreBackup);
            throw;
        }
    }

    /// <summary>Refuses a swap while the store an earlier one replaced is still there: only the operator removes it.</summary>
    private void RefuseLeftoverBackup()
    {
        if (Directory.Exists(RestoreBackup)) throw new IOException($"Arkiv: restore backup already exists at {RestoreBackup}");
    }

    /// <summary>The store copies whose block is on the new branch's ancestry, newest first.</summary>
    private List<(string Copy, BlockHeader Header)> CheckpointsOnAncestry(IBlockTree tree, BlockHeader forkCursor, List<BlockHeader> ancestry)
    {
        List<(string, BlockHeader)> candidates = [];
        if (!Directory.Exists(CheckpointRoot)) return candidates;
        foreach (string copy in Directory.GetDirectories(CheckpointRoot).Where(IsCheckpoint).OrderDescending(StringComparer.Ordinal))
        {
            ulong number = CheckpointNumber(copy);
            BlockHeader? onAncestry = number <= forkCursor.Number ? FindAncestor(tree, forkCursor, number) : ancestry.Find(h => h.Number == number);
            if (onAncestry is not null && onAncestry.Hash == new Hash256(Path.GetFileName(copy)[13..])) candidates.Add((copy, onAncestry));
        }
        return candidates;
    }

    /// <summary>Copies <paramref name="copy"/> beside the live store, which stays open, and checks that it holds block <paramref name="expected"/>.</summary>
    /// <returns>The block it holds: <paramref name="expected"/> or, after blocks that changed nothing, an earlier one with its state root.</returns>
    private BlockHeader StageCheckpoint(string copy, BlockHeader expected, IBlockTree tree)
    {
        string staging = RestoreStaging;
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        EnsureSpace(Path.GetDirectoryName(staging)!, StoreBytes(copy), $"the store copy at {copy}");

        _unusableCheckpoints.Add(copy);
        TwoPassCopy staged = CopyOf(copy, staging);
        staged.CopyAll(CancellationToken.None);
        // The swap removes the old store, so a power loss after it must find this one on the disk.
        staged.Flush();
        BlockHeader actual = ValidateCheckpointStore(staging, expected, tree);
        _unusableCheckpoints.Remove(copy);
        return actual;
    }

    private static TwoPassCopy CopyOf(string store, string target) => new(store, target, static file => !IsLockFile(Path.GetFileName(file)));

    /// <summary>Puts the staged store in the live one's place; <paramref name="publish"/> writes in one batch what the arkiv database says of it.</summary>
    /// <remarks>
    /// Under the execution lock, with the journal written. A failure before the batch puts the old store back, one after it
    /// keeps the new store.
    /// </remarks>
    private void SwapInStaged(BlockHeader expected, Action publish)
    {
        CloseNative();
        try
        {
            Directory.Move(_storeDirectory, RestoreBackup);
            Directory.Move(RestoreStaging, _storeDirectory);
            // Without startup recovery, so that nothing is written to the arkiv database before the batch.
            OpenNative(recoverStartup: false);
            byte[] head = ArkivNative.Head(_handle);
            Hash256 tag = NativeHeadHash(head);
            if (tag != expected.Hash || NativeHeadRoot(head) != expected.StateRoot)
            {
                throw new InvalidDataException(
                    $"Arkiv: the swapped store's head is block {tag} with root {NativeHeadRoot(head)}, not block {expected.ToString(BlockHeader.Format.Short)} with root {expected.StateRoot}");
            }
            publish();
            CompletePublishedRestore(tag);
        }
        catch
        {
            ReopenAfterRestoreFailure();
            throw;
        }
    }

    /// <summary>Removes what a restore that failed before any rename left: its staging and, if one was written, its pending journal.</summary>
    /// <remarks>Any other journal is left to the next start. A failure here is only logged: it must not replace the one that ended the restore.</remarks>
    private void DiscardUnpublishedRestore(string staging, string backup)
    {
        try
        {
            byte[]? journal = _db.Get(RestoreKey);
            if (journal is null) DeleteStaging(staging);
            else if (journal is [RestoreJournalPending] && !Directory.Exists(backup)) RecoverRestore();
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not undo the unpublished restore; the node finishes it when it next starts: {e.Message}");
        }
    }

    private BlockHeader ValidateCheckpointStore(string directory, BlockHeader expected, IBlockTree tree)
    {
        // The native open refuses the store of another chain.
        ulong candidate = BinaryPrimitives.ReadUInt64LittleEndian(ArkivNative.Open(_genesisJson, directory));
        try
        {
            byte[] head = ArkivNative.Head(candidate);
            Hash256 tag = NativeHeadHash(head);
            Hash256 root = NativeHeadRoot(head);
            if (expected.Hash is null || expected.StateRoot is not { } expectedRoot || root != expectedRoot)
            {
                throw new InvalidDataException(
                    $"Arkiv: checkpoint store at {directory} has head ({tag}) with root {root}, not " +
                    $"block {expected.ToString(BlockHeader.Format.Short)} with root {expected.StateRoot}");
            }
            BlockHeader actual = tree.FindHeader(tag, BlockTreeLookupOptions.None)
                ?? throw new InvalidDataException($"Arkiv: checkpoint store head {tag} is not in the block tree");
            BlockHeader? expectedAncestor = actual.Number <= expected.Number ? FindAncestor(tree, expected, actual.Number) : null;
            if (actual.Hash is not { } actualHash || actualHash != tag || expectedAncestor?.Hash != actualHash || actual.StateRoot != root)
            {
                throw new InvalidDataException($"Arkiv: checkpoint store head {tag} is not the persisted head of checkpoint {expected.Hash}");
            }
            return actual;
        }
        finally
        {
            ArkivNative.Close(candidate);
        }
    }

    /// <summary>Recovers a failed swap as its journal says and opens the store again; if that fails too, the store stays closed (<see cref="ReopenAfterFailedRollback"/>).</summary>
    private void ReopenAfterRestoreFailure()
    {
        CloseNative();
        try
        {
            RecoverAndOpen();
        }
        catch (Exception e)
        {
            _failedRollback = e;
            _failedRetry = null;
            if (_logger.IsError) _logger.Error($"Arkiv: failed to roll back the store swap (a checkpoint restore or a state sync's install); the store stays closed, and operations that need it try again, reads for requests and the serving worker not within {RollbackRetryInterval.TotalSeconds:0} s of a failed try by either", e);
        }
    }

    /// <summary>Tries the recovery and the reopen again when a failed swap left the store closed, and throws if they still fail. Under the execution lock.</summary>
    /// <param name="paced">For reads and the serving worker: within <see cref="RollbackRetryInterval"/> of their last failed try, its failure is thrown instead of another try.</param>
    private void ReopenAfterFailedRollback(bool paced = false)
    {
        if (_failedRollback is not { } failed) return;
        if (paced && _failedRetry is { } last && RollbackRetryClock.GetElapsedTime(last.At) < RollbackRetryInterval)
        {
            throw new IOException(
                $"Arkiv: the store has been closed since a failed swap could not be rolled back ({failed.Message}); trying the rollback again failed too: {last.Error.Message}; reads for requests and the serving worker can try it again on their next use once {RollbackRetryInterval.TotalSeconds:0} s have passed since that try, other operations each time they need the store", last.Error);
        }
        try
        {
            RecoverAndOpen();
        }
        catch (Exception e)
        {
            if (paced) _failedRetry = (e, RollbackRetryClock.GetTimestamp());
            throw new IOException(
                $"Arkiv: the store has been closed since a failed swap could not be rolled back ({failed.Message}); trying the rollback again failed too: {e.Message}", e);
        }
        _failedRollback = null;
        _failedRetry = null;
        if (_logger.IsInfo) _logger.Info("Arkiv: the store, closed since a failed swap could not be rolled back, was recovered and reopened");
    }

    private static BlockHeader? FindAncestor(IBlockTree tree, BlockHeader? from, ulong number)
    {
        while (from is not null && from.Number > number) from = tree.FindHeader(from.ParentHash!, BlockTreeLookupOptions.None, from.Number - 1);
        return from;
    }

    private void DeleteStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not remove {staging}: {e.Message}");
        }
    }

    /// <summary>The bytes a copy of the store takes: every file but the lock files, which are not copied.</summary>
    private static long StoreBytes(string directory)
    {
        long total = 0;
        foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (!IsLockFile(file.Name)) total += file.Length;
        }
        return total;
    }

    private static readonly IFileSystem Disk = new RealFileSystem();

    private static long? AvailableFreeSpace(string directory) =>
        Disk.GetDriveInfos(directory).FirstOrDefault()?.AvailableFreeSpace;

    private static bool IsLockFile(string name) => name is ".lock" or "mdbx.lck";
}
