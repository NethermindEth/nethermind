// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Runtime.ExceptionServices;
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
    private string CheckpointRoot => StoreDirectoryPath + ".checkpoints";

    private Task _checkpointing = Task.CompletedTask;
    // Copies a restore found unusable: the next copy replaces them, whatever their block. Under the execution lock.
    private readonly HashSet<string> _unusableCheckpoints = [];

    /// <summary>The checkpoint being made, or the last one made.</summary>
    internal Task Checkpointing => _checkpointing;

    /// <summary>Starts a store copy in the background when block <paramref name="number"/> is due one. The caller holds the execution lock.</summary>
    private void MaybeCheckpoint(ulong number)
    {
        ulong interval = _config.CheckpointInterval;
        if (interval == 0 || number % interval != 0 || _stopping.IsCancellationRequested) return;
        if (!_checkpointing.IsCompleted)
        {
            if (_logger.IsInfo) _logger.Info($"Arkiv: no store copy at block {number}: the one before is still being made");
            return;
        }
        ulong store = _handle;
        _checkpointing = Task.Run(() => Checkpoint(store));
    }

    /// <summary>
    /// Copies the open store (<paramref name="store"/>, its handle) for a later reorg to restore, named after the block it
    /// holds once the copy is complete. Blocks are imported meanwhile, except while the second pass runs
    /// (<see cref="TwoPassCopy"/>).
    /// </summary>
    private void Checkpoint(ulong store)
    {
        string staging = Path.Combine(CheckpointRoot, CheckpointStaging);
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(CheckpointRoot);
            EnsureSpace(CheckpointRoot, StoreBytes(_storeDirectory), "a store copy");
            TwoPassCopy copy = new(_storeDirectory, staging, static file => !IsLockFile(Path.GetFileName(file)));
            copy.CopyAll(_stopping.Token);

            ulong number;
            Hash256 hash;
            lock (_lock)
            {
                EnsureStillOpen(store);
                // The files are those of the store's last commit: this block's or, after blocks that changed nothing, an
                // earlier block's with the same state root, which a restore validates and takes as the block the copy holds.
                (number, hash) = AdoptionUnrecorded() ? throw new InvalidOperationException("the arkiv database has not recorded the store's head yet") : Head;
                copy.CopyChanged();
            }
            copy.Flush();

            List<string> retired;
            // A restore holds this lock, so it never finds a copy that is only partly there.
            lock (_lock) retired = PublishCheckpoint(staging, number, hash);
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

    /// <summary>
    /// Gives the complete copy in <paramref name="staging"/> its name and retires the copies it replaces. Two stay, at
    /// different heights: the new one, and the newest one below it should a reorg reach behind it. Of several at that
    /// height (one per branch), the one on the new copy's ancestry stays, else the one with the greatest name.
    /// </summary>
    /// <returns>The retired copies, under names no restore reads, for the caller to delete.</returns>
    private List<string> PublishCheckpoint(string staging, ulong number, Hash256 hash)
    {
        List<string> retired = [];
        string target = Path.Combine(CheckpointRoot, $"{number:D12}-{hash}");
        // A copy of the same block made before a restore that could not use it.
        if (Directory.Exists(target)) Retire(target);
        Directory.Move(staging, target);

        List<(ulong Number, string Directory)> others = [];
        foreach (string directory in Directory.GetDirectories(CheckpointRoot))
        {
            if (directory == target || !IsCheckpoint(directory)) continue;
            if (_unusableCheckpoints.Contains(directory)) Retire(directory);
            else others.Add((ulong.Parse(Path.GetFileName(directory.AsSpan())[..12]), directory));
        }
        _unusableCheckpoints.Clear();
        string? older = null;
        if (others.Where(c => c.Number < number).Select(c => (ulong?)c.Number).Max() is { } height)
        {
            List<string> atHeight = [.. others.Where(c => c.Number == height).Select(c => c.Directory).Order(StringComparer.Ordinal)];
            older = atHeight[^1];
            if (atHeight.Count > 1)
            {
                // Walks the new copy's ancestry down to that height: only when the choice needs it.
                IBlockTree tree = _blockTree.Value;
                BlockHeader? ancestor = tree.FindHeader(hash, BlockTreeLookupOptions.None) is { } header ? FindAncestor(tree, header, height) : null;
                older = atHeight.Find(d => Path.GetFileName(d) == $"{height:D12}-{ancestor?.Hash}") ?? older;
            }
        }
        foreach ((_, string directory) in others)
        {
            if (directory != older) Retire(directory);
        }
        return retired;

        void Retire(string directory)
        {
            string name = directory + PartialSuffix;
            if (Directory.Exists(name)) Directory.Delete(name, recursive: true);
            Directory.Move(directory, name);
            retired.Add(name);
        }
    }

    /// <summary>
    /// Removes what a stopped process left beside the store: a state download with what was built from it, every state
    /// file it served, and store copies that were unfinished or being deleted. A failure is logged and the start goes on.
    /// </summary>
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

    /// <summary>
    /// Whether <paramref name="path"/> has a name this node gives its store copies: 12 digits of height, <c>-0x</c> and the
    /// 64 lowercase hex digits of the block hash. Nothing else beside them is ever removed.
    /// </summary>
    private static bool IsCheckpoint(string path)
    {
        ReadOnlySpan<char> name = Path.GetFileName(path.AsSpan());
        return name.Length == 12 + 1 + 2 + 2 * Hash256.Size
            && !name[..12].ContainsAnyExceptInRange('0', '9')
            && name[12..15] is "-0x"
            && !name[15..].ContainsAnyExcept(LowerHexDigits);
    }

    private const string PartialSuffix = ".partial";
    private const string CheckpointStaging = "next" + PartialSuffix;
    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");

    /// <summary>
    /// Restores the newest usable store copy on the new branch's ancestry. A copy that is too large for the free space
    /// beside the store is skipped without copying (the check reserves nothing), and one that cannot be read or fails
    /// validation is skipped too: an older copy may serve. A failure to write the staging copy is the node's own and ends
    /// the restore. So does a failed open of the staged copy (other than invalid data) after which a test file cannot be
    /// created, written and flushed in a staged directory, or the staging cannot be listed; any other failed open,
    /// whatever its cause, counts as the copy's. A staging copy that could not be removed after a failure (the removal is
    /// attempted and its failure logged) ends the restore too.
    /// When no copy is restored, the error is that of the last copy that could not be read, prepared or validated, even
    /// when older ones were then skipped for space; only when every copy was skipped for space is it the space the
    /// smallest needs.
    /// </summary>
    private BlockHeader RestoreCheckpointOnAncestry(BlockHeader forkCursor, List<BlockHeader> ancestry)
    {
        IBlockTree tree = _blockTree.Value;
        List<(string Copy, BlockHeader Header)> candidates = CheckpointsOnAncestry(tree, forkCursor, ancestry);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                "Arkiv: a reorg reaches below the GolemDB store's head and no store copy lies on the new branch. GolemDB cannot rewind; " +
                $"resync the Arkiv store, or restore a backup taken on the new branch. {nameof(IArkivConfig)}.{nameof(IArkivConfig.CheckpointInterval)} " +
                "makes copies for later reorgs.");
        }

        string staging = Path.GetFullPath(RestoreStagingPath(_storeDirectory));
        string stagingParent = Path.GetDirectoryName(staging)!;
        // Refused once the copies on the new branch's ancestry are found, before any of them is sized, staged, opened or
        // swapped in: a backup is an earlier restore's, which only the operator removes, and is never this restore's
        // predecessor (RestoreCheckpoint checks again just before the journal).
        string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
        if (Directory.Exists(backup)) throw new IOException($"Arkiv: restore backup already exists at {backup}");
        // A staging directory left by a stopped restore takes the space the copies below are checked against.
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);

        CheckpointCandidateException? lastFailure = null;
        (long Required, long Available)? smallestShortfall = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            (string copy, BlockHeader header) = candidates[i];
            string next = i + 1 < candidates.Count ? "; trying an older store copy" : string.Empty;
            long required;
            try
            {
                required = StoreBytes(copy);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                lastFailure = new CheckpointCandidateException(copy, e);
                if (_logger.IsWarn) _logger.Warn($"{lastFailure.Message}{next}: {e}");
                continue;
            }

            if (_availableSpace(stagingParent) is { } available && available < required)
            {
                if (smallestShortfall is not { } shortfall || required < shortfall.Required) smallestShortfall = (required, available);
                if (_logger.IsWarn) _logger.Warn($"Arkiv: checkpoint store at {copy} needs {required} bytes, but {stagingParent} has {available} bytes free; skipped without copying{next}");
                continue;
            }

            try
            {
                return RestoreCheckpoint(copy, header, tree);
            }
            catch (CheckpointCandidateException e)
            {
                lastFailure = e;
                _unusableCheckpoints.Add(copy);
                // Staging that could not be removed leaves no room to stage another copy.
                bool stagingLeft = Directory.Exists(staging);
                if (_logger.IsWarn) _logger.Warn($"{e.Message}{(stagingLeft ? string.Empty : next)}: {e.InnerException}");
                if (stagingLeft) break;
            }
        }

        // Rethrown with its own stack trace and cause, not one reset here.
        if (lastFailure is not null) ExceptionDispatchInfo.Throw(lastFailure);
        (long smallest, long free) = smallestShortfall!.Value;
        throw new IOException(
            $"Arkiv: no store copy on the new branch's ancestry fits beside the store: the smallest needs {smallest} bytes, but {stagingParent} has {free} bytes free");
    }

    /// <summary>The store copies whose block is on the new branch's ancestry, newest first.</summary>
    private List<(string Copy, BlockHeader Header)> CheckpointsOnAncestry(IBlockTree tree, BlockHeader forkCursor, List<BlockHeader> ancestry)
    {
        List<(string, BlockHeader)> candidates = [];
        if (!Directory.Exists(CheckpointRoot)) return candidates;
        foreach (string copy in Directory.GetDirectories(CheckpointRoot).Where(d => !d.EndsWith(".partial", StringComparison.Ordinal)).OrderByDescending(d => d))
        {
            string[] parts = Path.GetFileName(copy).Split('-', 2);
            if (parts.Length != 2 || !ulong.TryParse(parts[0], out ulong number)) continue;
            Hash256 hash;
            try
            {
                hash = new Hash256(parts[1]);
            }
            catch (Exception e) when (e is FormatException or ArgumentException)
            {
                continue;
            }
            BlockHeader? onAncestry = number <= forkCursor.Number ? FindAncestor(tree, forkCursor, number) : ancestry.Find(h => h.Number == number);
            if (onAncestry is not null && onAncestry.Hash == hash) candidates.Add((copy, onAncestry));
        }
        return candidates;
    }

    private BlockHeader RestoreCheckpoint(string copy, BlockHeader header, IBlockTree tree)
    {
        if (header.Hash is null || header.StateRoot is null)
        {
            throw new InvalidDataException("Arkiv: checkpoint ancestry header has no hash or state root");
        }

        string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
        string staging = Path.GetFullPath(RestoreStagingPath(_storeDirectory));
        Hash256 previousManagedHash = Head.Hash;

        BlockHeader actualHead = PrepareCheckpointCandidate(copy, header, tree, staging);
        try
        {
            EntityHistoryRepair historyRepair = BuildEntityHistoryRepair(previousManagedHash, actualHead, tree);
            // A leftover backup from a previously published restore is never safe to reinterpret as this restore's
            // predecessor. Reject it before the journal or the live handle changes.
            if (Directory.Exists(backup)) throw new IOException($"Arkiv: restore backup already exists at {backup}");
            PersistRestoreJournal();

            SwapInStaged(actualHead, () => PublishReplacementHead(actualHead.Number, actualHead.Hash!, historyRepair,
                $"restoring the store copy at block {actualHead.Number} could not rebuild every restored block's entity history from cached results"));
            return actualHead;
        }
        catch
        {
            // Failures before publication leave the live handle usable. Swap failures are recovered above; a process
            // stop after a rename leaves the journal for the next process start. A journal written by a write that
            // then failed is undone by its own phase, as the next start would, together with the staging.
            if (_handle != 0) DiscardUnpublishedRestore(staging, backup);
            throw;
        }
    }

    /// <summary>
    /// Puts the staged store, checked to hold block <paramref name="expected"/>, in the live one's place, and has
    /// <paramref name="publish"/> write in one batch what the arkiv database says of it. The caller holds the execution
    /// lock and has written the journal; a failure before the batch puts the old store back, one after it keeps the new.
    /// </summary>
    private void SwapInStaged(BlockHeader expected, Action publish)
    {
        CloseNative();
        try
        {
            Directory.Move(StoreDirectoryPath, Path.GetFullPath(RestoreBackupPath(_storeDirectory)));
            Directory.Move(Path.GetFullPath(RestoreStagingPath(_storeDirectory)), StoreDirectoryPath);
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

    /// <summary>Closes the native store. For the integrator: package L's version, which also waits for reads in progress, replaces this one.</summary>
    private void CloseNative()
    {
        if (_handle != 0) ArkivNative.arkiv_close(_handle);
        _handle = 0;
    }

    /// <summary>
    /// Removes what a restore that failed before any rename left, the live handle still open: its staging and, when
    /// its journal was written although writing it failed, that journal, by the journal's own pending phase
    /// (<see cref="RecoverRestore"/>, which removes the staging too). Any other journal is left, with the staging, to
    /// the next start. A failure here is logged and never replaces the error that ended the restore.
    /// </summary>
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

    /// <summary>
    /// Copies <paramref name="copy"/> to <paramref name="staging"/> and validates it. A copy that cannot be read or
    /// fails validation throws <see cref="CheckpointCandidateException"/>; a staging directory that cannot be written
    /// while copying, or a failed open of the staged store after which the staging check fails
    /// (<see cref="StagingRefusesFiles"/>), throws the node's own <see cref="IOException"/>.
    /// Either way the staging is removed; a failure to remove it is logged and never replaces the error that ended the
    /// attempt.
    /// </summary>
    private BlockHeader PrepareCheckpointCandidate(string copy, BlockHeader expected, IBlockTree tree, string staging)
    {
        bool prepared = false;
        try
        {
            // The candidate is copied beside the live directory, so each subsequent Directory.Move is a rename within
            // one filesystem: the live directory is neither a mount point nor a link, as the start refuses both
            // (RefuseUnswappableStoreDirectory). The old live directory remains open and untouched while this copy is
            // completed and checked.
            CopyCandidate(copy, staging);
            try
            {
                BlockHeader actualHead = ValidateCheckpointStore(staging, expected, tree);
                prepared = true;
                return actualHead;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArkivNativeException or ArgumentException or FormatException)
            {
                // Opening the staged store creates its lock files beside its data. When the staging check then fails,
                // listing the staged directories or creating, writing or flushing a test file in one (out of space or
                // inodes, not writable or not listable), the failure is taken as the node's own, as a failed staging
                // write is: the restore ends with a message naming that step and its error, and the open's error as
                // the cause. Invalid data is the copy's without a check. A check that passes does not show why the
                // open failed: a local cause it does not reproduce (descriptor pressure, say) still counts as the
                // copy's, and an older copy is tried.
                if (e is not InvalidDataException && StagingRefusesFiles(staging) is { } refused)
                {
                    throw new IOException(
                        $"Arkiv: the staged copy of the checkpoint store at {copy} could not be opened, and {refused.Failure} ({refused.Error.Message}): {e.Message}", e);
                }
                throw new CheckpointCandidateException(copy, e);
            }
        }
        finally
        {
            if (!prepared) DeleteStaging(staging);
        }
    }

    /// <summary>
    /// The step of the staging check that failed, described, with its error, or null when none did. The check creates a
    /// test file in the staged root (where the store's lock files go), writes 64 KiB to it and flushes it, then lists
    /// the directories under the root and does the same in each. Each test file has a name of its own and is removed as
    /// it is closed; a file already under that name is left alone, and as it says nothing about the directory, the
    /// check then reports none, so the validation error decides. A failure is evidence about its own step only, not
    /// about what made the validation open fail.
    /// </summary>
    private static (string Failure, Exception Error)? StagingRefusesFiles(string staging)
    {
        // Only after a failed validation: the buffer is not worth pooling, and it must not carry stale bytes.
        byte[] contents = new byte[StagingCheckBytes];
        string name = $".arkiv-write-check-{Guid.NewGuid():N}";
        string directory = staging;
        string step = Created;
        IEnumerator<string>? below = null;
        try
        {
            while (true)
            {
                string path = Path.Combine(directory, name);
                step = Created;
                FileStream file;
                try
                {
                    file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.DeleteOnClose);
                }
                catch (IOException) when (File.Exists(path))
                {
                    return null;
                }
                using (file)
                {
                    step = Written;
                    file.Write(contents);
                    step = Flushed;
                    file.Flush(flushToDisk: true);
                }
                step = Listed;
                below ??= Directory.EnumerateDirectories(staging, "*", SearchOption.AllDirectories).GetEnumerator();
                if (!below.MoveNext()) return null;
                directory = below.Current;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (step == Listed ? $"the directories under {staging} could not be listed" : $"a test file could not be {step} in {directory}", e);
        }
        finally
        {
            below?.Dispose();
        }
    }

    private const int StagingCheckBytes = 64 * 1024;
    private const string Created = "created", Written = "written", Flushed = "flushed", Listed = "listed";

    /// <summary>
    /// Copies the store copy <paramref name="copy"/> to <paramref name="staging"/>, telling the two sides apart: a copy
    /// that cannot be read is the candidate's failure (<see cref="CheckpointCandidateException"/>), while a destination
    /// that cannot be created or written, out of space or otherwise, is the node's own and no other copy avoids it.
    /// </summary>
    private static void CopyCandidate(string copy, string staging)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            CopyCandidateTree(copy, copy, staging, buffer);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <remarks>
    /// On Unix each staged file is created asking for its source's read, write and execute bits (special bits are not
    /// copied), so a copy readable by its owner alone stays so; each staged directory asks for its source's plus its
    /// owner's, so its owner can fill it (the copy, then the store's lock files). The process umask can narrow either.
    /// </remarks>
    private static void CopyCandidateTree(string copy, string from, string to, byte[] buffer)
    {
        string[] files, directories;
        UnixFileMode directoryMode = default;
        try
        {
            files = Directory.GetFiles(from);
            directories = Directory.GetDirectories(from);
            if (!OperatingSystem.IsWindows()) directoryMode = (File.GetUnixFileMode(from) & PermissionBits) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CheckpointCandidateException(copy, e);
        }

        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(to);
            else Directory.CreateDirectory(to, directoryMode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw StagingWriteFailure(copy, to, e);
        }

        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            if (IsLockFile(name)) continue;
            FileStreamOptions staged = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0 };
            FileStream source;
            try
            {
                if (!OperatingSystem.IsWindows()) staged.UnixCreateMode = File.GetUnixFileMode(file) & PermissionBits;
                source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0, FileOptions.SequentialScan);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CheckpointCandidateException(copy, e);
            }

            using (source)
            {
                string target = Path.Combine(to, name);
                FileStream destination;
                try
                {
                    destination = new FileStream(target, staged);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw StagingWriteFailure(copy, target, e);
                }

                using (destination)
                {
                    while (true)
                    {
                        int read;
                        try
                        {
                            read = source.Read(buffer);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            throw new CheckpointCandidateException(copy, e);
                        }
                        if (read == 0) break;
                        try
                        {
                            destination.Write(buffer, 0, read);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            throw StagingWriteFailure(copy, target, e);
                        }
                    }
                }
            }
        }

        foreach (string directory in directories) CopyCandidateTree(copy, directory, Path.Combine(to, Path.GetFileName(directory)), buffer);
    }

    private const UnixFileMode PermissionBits =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private static IOException StagingWriteFailure(string copy, string target, Exception e) =>
        new($"Arkiv: could not write {target} while staging the checkpoint store at {copy}: {e.Message}", e);

    private BlockHeader ValidateCheckpointStore(string directory, BlockHeader expected, IBlockTree tree)
    {
        ulong candidate = 0;
        try
        {
            byte[] opened = ArkivNative.Open(_genesisJson, directory);
            candidate = BinaryPrimitives.ReadUInt64LittleEndian(opened);
            Hash256 genesisRoot = new(opened.AsSpan(8, Hash256.Size));
            Hash256 genesisHash = new(opened.AsSpan(8 + Hash256.Size, Hash256.Size));
            byte[] head = ArkivNative.Head(candidate);
            Hash256 tag = NativeHeadHash(head);
            Hash256 root = NativeHeadRoot(head);
            if (expected.Hash is null || expected.StateRoot is not { } expectedRoot || root != expectedRoot)
            {
                throw new InvalidDataException(
                    $"Arkiv: checkpoint store at {directory} has head ({tag}) with root {root}, not " +
                    $"block {expected.ToString(BlockHeader.Format.Short)} with root {expected.StateRoot}");
            }
            if (genesisHash != GenesisHash && GenesisHash != Keccak.Zero || genesisRoot != GenesisRoot && GenesisRoot != Keccak.Zero)
            {
                throw new InvalidDataException($"Arkiv: checkpoint store at {directory} belongs to another genesis");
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
            if (candidate != 0) ArkivNative.arkiv_close(candidate);
        }
    }

    /// <summary>
    /// After a swap failed with the live store closed, recovers it as its journal says and reopens the store
    /// (<see cref="RecoverAndOpen"/>): a pending swap puts the old store back, a published one keeps the new store, and a
    /// journal already cleared leaves the live store as it is. A store directory that no longer holds the store while
    /// the arkiv database records progress is refused there, as at a start. When any of it fails, the store stays closed
    /// and the failure is kept: the first operation that needs the native store tries again
    /// (<see cref="ReopenAfterFailedRollback"/>), later ones as that says, and so does the next start.
    /// </summary>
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

    /// <summary>
    /// Before an operation uses the native store, tries again the recovery and reopen that failed after a failed swap and
    /// left the store closed (<see cref="ReopenAfterRestoreFailure"/>), with the same steps (<see cref="RecoverAndOpen"/>).
    /// The fault that stopped it, a transient I/O error say, may have cleared; otherwise every operation that needs the
    /// store would fail with a native error that does not say why, until a restart. While it still fails, the store stays
    /// closed and the failure stays kept, and the error thrown names both failures; the serving worker, which has no
    /// caller to throw to, logs it. Operations that need no native store, such as offering a copy already made, do not
    /// try. Under the execution lock.
    /// </summary>
    /// <param name="paced">
    /// For a read for a request and the serving worker: within <see cref="RollbackRetryInterval"/> after a failed try by
    /// one of them, the operation does not try, and throws that try's failure again, saying when they can try again:
    /// the interval is checked only as one of them starts, so the first of them after it tries. The first of them after
    /// the swap's failure always tries, and so does every other operation.
    /// </param>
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

    private static BlockHeader? FindAncestor(IBlockTree tree, BlockHeader from, ulong number)
    {
        BlockHeader? cursor = from;
        while (cursor is not null && cursor.Number > number) cursor = tree.FindHeader(cursor.ParentHash!, BlockTreeLookupOptions.None);
        return cursor;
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
