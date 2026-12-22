// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Int256;

namespace Nethermind.Arkiv;

public sealed partial class ArkivChain
{
    private string ServedRoot => StoreDirectoryPath + ".served";
    // Beside each served copy's directory: written once the copy was made from files shown to hold its block, and again
    // whenever it becomes the newest, with the number of that publication (WriteServedLabel).
    private const string ServedLabelSuffix = ".label";
    // A label is written in full under its name with this suffix added, then renamed over the label it replaces.
    private const string ServedLabelPartialSuffix = ServedLabelSuffix + PartialSuffix;
    private readonly object _servedLock = new();
    // The copy published last.
    private ArkivStoreCopy? _served;
    // The copy published before it, kept readable for peers still fetching it; after a reorg it can be at the higher
    // block of the two.
    private ArkivStoreCopy? _servedBefore;
    private bool _servedLoaded;
    // The number of the last publication: the highest in the labels on disk at the first request, then one more for
    // each copy labelled. An attempt that fails while it labels its copy has taken its number too: the numbers only
    // need to grow, and a gap between two of them changes no order.
    private ulong _servedPublication;
    // Where the last copy attempt is charged: the head it was queued at, then the block it copied or tried to copy, or
    // the charge before it again when it was refused off the canonical view.
    private ulong? _lastCopyAttempt;
    // The recorded head and canonical tip the last attempt was refused at for not being the canonical view, if it was.
    private (ulong Number, Hash256 Hash, Hash256? Tip)? _refusedView;
    private Task _copying = Task.CompletedTask;

    /// <summary>
    /// The copy of the store this node serves to peers that state-sync, or null when it has none at
    /// <paramref name="minNumber"/> or later yet. A copy whose block a reorg has taken off the chain this node follows
    /// is not offered.
    /// </summary>
    /// <remarks>
    /// A copy older than an asker can use is replaced by one made at the head in the background, and the asker asks again.
    /// A copy is several gigabytes, so a new one is started at most once every <see cref="IArkivConfig.ServedCopyAge"/>
    /// blocks, whether the last one succeeded or failed, and only one runs at a time: peers asking for ever newer ones, or
    /// asking again after a failure, cannot keep the node copying. An attempt is charged at the head when it is queued.
    /// One the head checks admit is charged instead, as it ends, at the block it copied or tried to copy, which a reorg
    /// can have taken below the queued head, even when the free-space check then refused it: that copies no store data,
    /// though preparing the target can already have removed an unlabelled or unfinished copy under its name and created
    /// the copies' directory. One refused because the recorded head is neither the canonical tip nor the parent of a held
    /// one is not charged, as nothing was tried: the charge before it stays, that recorded head and canonical tip are not
    /// checked again, and a request once either has changed can start one if it passes the other gates (the block asked
    /// for, the interval, no copy running). Any other refusal by the head checks keeps its queued charge. That gate lives
    /// as long as the process: the first serving request after a restart rebuilds it from the labelled copy on disk that
    /// was published last alone, so a failed attempt before the restart does not delay the next.
    /// </remarks>
    public ArkivStoreCopy? ServedCopy(ulong minNumber)
    {
        if (!_config.ServeState) return null;
        lock (_servedLock)
        {
            if (!_servedLoaded)
            {
                LoadServedCopies();
                _servedLoaded = true;
            }
            if (OfferedCopy(minNumber) is { } offered) return offered;

            (ulong head, Hash256 headHash) = Head;
            // A copy is made at the head, so one asked for past it could not serve the asker: neither start nor charge it.
            bool couldServe = head > 0 && minNumber <= head;
            bool intervalPassed = _lastCopyAttempt is not { } last || (head >= last && head - last >= _config.ServedCopyAge);
            if (couldServe && intervalPassed && _copying.IsCompleted && !RefusedAtThisView(head, headHash))
            {
                ulong? charged = _lastCopyAttempt;
                _lastCopyAttempt = head;
                _refusedView = null;
                _copying = Task.Run(() => CopyForServing(minNumber, charged));
            }
            return null;
        }
    }

    /// <summary>
    /// Whether the last attempt was refused off the canonical view at this recorded head and the canonical tip it saw then,
    /// which the same check would refuse again.
    /// </summary>
    private bool RefusedAtThisView(ulong number, Hash256 hash) =>
        _refusedView is { } refused && refused.Number == number && refused.Hash == hash && refused.Tip == _blockTree.Value.Head?.Hash;

    /// <summary>
    /// The newest copy, the one published last, that a peer asking for <paramref name="minNumber"/> can use: at that
    /// block or later, and of a block still on the chain this node follows (<see cref="IsCanonical"/>), which a reorg can
    /// take a copy off. Each of the two copies kept is checked on its own: a reorg can have made the newest one at a lower
    /// block than the one before it, so the newest being too low does not rule out the other. Of two that both qualify,
    /// the newest is offered, as the one the next copy keeps for peers still fetching it. After a start, the two are the
    /// ones the labels on disk say were published last (<see cref="LoadServedCopies"/>).
    /// </summary>
    private ArkivStoreCopy? OfferedCopy(ulong minNumber) =>
        Serves(_served, minNumber) ? _served : Serves(_servedBefore, minNumber) ? _servedBefore : null;

    private bool Serves(ArkivStoreCopy? copy, ulong minNumber) =>
        copy is not null && copy.Number >= minNumber && IsCanonical(copy.Number, copy.Hash);

    private const BlockTreeLookupOptions CanonicalLookup =
        BlockTreeLookupOptions.RequireCanonical | BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing;

    /// <summary>
    /// Whether block <paramref name="number"/> (<paramref name="hash"/>) is on the chain this node follows: the main
    /// chain of its block tree or, at a height where the tree has no main-chain block (a joining node's headers before
    /// it has processed any block), the beacon chain its consensus client selected. Read from the block tree each
    /// time, so a forkchoice change shows at the next call.
    /// </summary>
    internal bool IsCanonical(ulong number, Hash256 hash)
    {
        IBlockTree tree = _blockTree.Value;
        if (tree.FindHeader(hash, CanonicalLookup, number) is { } header && header.Number == number) return true;
        if (tree.FindLevel(number) is not { HasBlockOnMainChain: false } level) return false;
        foreach (BlockInfo info in level.BlockInfos)
        {
            if ((info.Metadata & BlockMetadata.BeaconMainChain) != 0) return info.BlockHash == hash;
        }
        return false;
    }

    /// <param name="minNumber">The block the request asked for at least.</param>
    /// <param name="charged">Where the attempt before this one was charged, which a refusal off the canonical view keeps.</param>
    private void CopyForServing(ulong minNumber, ulong? charged)
    {
        ulong? attempted = null;
        (ulong, Hash256, Hash256?)? refusedView = null;
        // The two copies kept, which only this attempt changes while it runs.
        string? newest, before;
        lock (_servedLock) (newest, before) = (_served?.Directory, _servedBefore?.Directory);
        try
        {
            // Copies a start or the last rotation could not remove, and labels left without their copies, are tried
            // again first, outside the execution lock: a copy is checked against the free space.
            RemoveServedCopiesBut(newest, before);
            string target;
            lock (_lock)
            {
                ReopenAfterFailedRollback(paced: true);
                // The execution lock keeps native writes out while the files are copied; the checks below make sure
                // they hold a block the copy may be offered for, which the copy is then named and labelled after.
                (ulong number, Hash256 hash) = Head;
                if (number < minNumber)
                {
                    // A reorg took the head below the request since it was queued: a copy here could not serve it.
                    if (_logger.IsDebug) _logger.Debug($"Arkiv: not copying the store to serve: its head {number} is below the requested block {minNumber}");
                    return;
                }
                // A copy reopens at the block the store's head commit is tagged with: the recorded head or, after blocks
                // that changed nothing (the native side keeps unchanged blocks in memory only), an earlier block. The
                // copy is named after that block and made only when it is at least the one asked for, on the chain
                // this node follows, at its header's state root, no adoption is unrecorded, and the recorded head is
                // the canonical tip or the parent of a held canonical tip (as for the registered reads). The staged
                // copy is opened before it takes the name, to check that its files hold that block too. These checks
                // admit the copy once, as it starts: a forkchoice change while it is made neither stops nor relabels
                // it, and it is offered only while its block stays on the chain this node follows (OfferedCopy).
                byte[] native = ArkivNative.Head(_handle);
                Hash256 committed = NativeCommittedHash(native);
                Hash256 root = NativeHeadRoot(native);
                BlockHeader? held = _blockTree.Value.FindHeader(committed, BlockTreeLookupOptions.None);
                Block? tip = _blockTree.Value.Head;
                bool adoptionUnrecorded = AdoptionUnrecorded();
                bool offView = !adoptionUnrecorded && !IsCanonicalView(tip, number, hash);
                string? refusal = adoptionUnrecorded ? "the arkiv database has not recorded the block the store adopted yet"
                    : offView ? $"the recorded head {number} ({hash}) is not the canonical tip or the parent of a held canonical tip"
                    : committed != hash && (held is null || held.Number < minNumber || held.Number == 0 || !IsCanonical(held.Number, committed))
                        ? $"its files hold block {committed}, not the recorded head {number} ({hash}), and that is no block at or after the requested {minNumber} on the chain this node follows"
                    : held?.StateRoot != root ? $"its state root is not the one block {held?.Number ?? number} ({committed}) names"
                    : null;
                if (refusal is not null)
                {
                    if (_logger.IsInfo) _logger.Info($"Arkiv: not copying the store to serve: {refusal}");
                    // Only a refusal off the canonical view gives back the charge: nothing was tried, and the same check
                    // refuses again until a block or a forkchoice change moves the recorded head or the canonical tip, so
                    // that view is not checked again. A later request still needs the minimum, the interval and no copy
                    // running. Any other refusal keeps the charge at the head it was queued at.
                    if (offView) refusedView = (number, hash, tip?.Hash);
                    return;
                }
                attempted = held!.Number;
                target = Path.Combine(ServedRoot, $"{held.Number:D12}-{committed}");
                if (!File.Exists(target + ServedLabelSuffix) || !Directory.Exists(target))
                {
                    // A directory without the label file was not shown to hold its block (an earlier build made it, or
                    // the process stopped before labelling it): it is made again. So is a copy whose label stayed when
                    // its directory went (one of the two kept, whose labels the removals above leave): the label alone
                    // does not make a copy, and the new one replaces it below.
                    if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                    CopyStore(ServedRoot, target, inspect: staged => InspectCopy(staged, committed, root));
                }
                // Labelled with the number of this publication, as is a copy already there that becomes the newest again,
                // so that a start finds the copies in the order the rotation below keeps them in.
                WriteServedLabel(target, committed, ++_servedPublication);
            }
            ArkivStoreCopy copy = DescribeCopy(target);
            lock (_servedLock)
            {
                if (_served?.Hash != copy.Hash) _servedBefore = _served;
                _served = copy;
                _lastCopyAttempt = copy.Number;
                // The copy published last and the one published before it stay.
                RemoveServedCopiesBut(_served.Directory, _servedBefore?.Directory);
            }
            if (_logger.IsInfo) _logger.Info($"Arkiv: serving a store copy at block {copy.Number} ({copy.Hash}) to peers that state-sync");
        }
        catch (Exception e)
        {
            // Charged at the block it tried to copy, past the head it was queued at or, after a reorg, below it: the next
            // attempt waits ServedCopyAge blocks from there. Set before this attempt ends, so no request in between starts
            // another. One that failed before it reached the copy keeps the head it was queued at; a failed free-space
            // check has reached it.
            if (attempted is { } height)
            {
                lock (_servedLock) _lastCopyAttempt = height;
            }
            if (_logger.IsError) _logger.Error($"Arkiv: making a store copy to serve{(attempted is { } at ? $" at block {at}" : string.Empty)} failed", e);
        }
        finally
        {
            // Outside the execution lock, as the served lock is never taken inside it; before this attempt ends, so no
            // request in between starts another.
            if (refusedView is { } view)
            {
                lock (_servedLock)
                {
                    _lastCopyAttempt = charged;
                    _refusedView = view;
                }
            }
        }
    }

    /// <summary>
    /// Opens the store copy staged in <paramref name="directory"/> to check that its files hold block
    /// <paramref name="tag"/> at <paramref name="root"/>, as the name it takes will say, then removes the lock files the
    /// open made there, which are not served.
    /// </summary>
    private void InspectCopy(string directory, Hash256 tag, Hash256 root)
    {
        ulong copy = 0;
        try
        {
            copy = BinaryPrimitives.ReadUInt64LittleEndian(ArkivNative.Open(_genesisJson, directory));
            byte[] head = ArkivNative.Head(copy);
            if (NativeCommittedHash(head) != tag || NativeHeadRoot(head) != root)
            {
                throw new InvalidDataException(
                    $"Arkiv: the store copy at {directory} holds block {NativeCommittedHash(head)} with root {NativeHeadRoot(head)}, not block {tag} with root {root}");
            }
        }
        finally
        {
            if (copy != 0) ArkivNative.arkiv_close(copy);
        }
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (IsLockFile(Path.GetFileName(file))) File.Delete(file);
        }
    }

    /// <summary>
    /// At the first serving request after a start, offers the two copies on disk with a label file (which a copy gets
    /// once it was shown to hold its block) that were published last, as the rotation kept them: by the publication
    /// numbers in their labels, not by height, as a reorg can have made the copy published last the lower one, or one of
    /// several at a height. A label is replaced whole (<see cref="WriteServedLabel"/>): a stop while a copy is labelled
    /// again leaves it the number it had or the new one. Older labelled copies are removed with their labels (a stop
    /// after a new copy's label and before the rotation leaves three, and the third would take the space the next copy
    /// is checked against), but only when every label holds its number. A label an earlier build wrote holds none and
    /// counts as published before any that does; labels without a number, and labels with the same one, are ordered by
    /// name. With a label holding none, the copy published last is not known for sure, so none is removed here: the next
    /// copy attempt removes the extra ones as it starts, before its checks, whether or not it then makes a copy. A
    /// staging directory, or a copy without its label file (published by an earlier build, which labelled a copy by the
    /// live head, or left by a process that stopped before labelling it), is removed, and so are the label of a copy
    /// whose directory is gone and a new label a stop left before it took its place
    /// (<see cref="RemoveLeftoverServedLabels"/>). A removal that fails is reported and leaves the copies offered as they
    /// are (<see cref="TryRemoveServedCopy"/>). Only names <see cref="IsCopyGeneration"/> recognizes, and the labels of
    /// finished copies, new ones not yet in place included, are touched: anything else under the directory stays, a
    /// label beside a staging name included, which the node never writes.
    /// </summary>
    private void LoadServedCopies()
    {
        if (!Directory.Exists(ServedRoot)) return;
        List<(ulong? Publication, string Directory)> copies = [];
        foreach (string directory in Directory.GetDirectories(ServedRoot))
        {
            if (!IsCopyGeneration(directory, out bool staging)) continue;
            if (!staging && File.Exists(directory + ServedLabelSuffix)) copies.Add((ServedPublication(directory), directory));
            else TryRemoveServedCopy(directory, staging);
        }
        RemoveLeftoverServedLabels(newest: null, before: null);
        copies.Sort((a, b) => a.Publication != b.Publication
            ? Nullable.Compare(a.Publication, b.Publication)
            : StringComparer.Ordinal.Compare(a.Directory, b.Directory));
        if (copies.TrueForAll(copy => copy.Publication is not null))
        {
            for (int i = 0; i < copies.Count - 2; i++) TryRemoveServedCopy(copies[i].Directory, staging: false);
        }
        if (copies.Count > 0) _served = DescribeCopy(copies[^1].Directory);
        if (copies.Count > 1) _servedBefore = DescribeCopy(copies[^2].Directory);
        _servedPublication = copies.Count > 0 ? copies[^1].Publication ?? 0 : 0;
        _lastCopyAttempt = _served?.Number;
    }

    /// <summary>
    /// Labels the copy in <paramref name="directory"/>, of block <paramref name="hash"/>, as publication
    /// <paramref name="publication"/>: the label holds the block hash and that number, each on its own line. The label
    /// is written in full under another name first, then renamed over the one it replaces, so that a stop or a failure
    /// at any point leaves the copy its old label or the new one, whole: the old one, the only record of when the copy
    /// was published before, is never written into. What a stop leaves under the other name is removed
    /// (<see cref="RemoveLeftoverServedLabels"/>).
    /// </summary>
    private static void WriteServedLabel(string directory, Hash256 hash, ulong publication)
    {
        string written = directory + ServedLabelPartialSuffix;
        File.WriteAllText(written, $"{hash}\n{publication}\n");
        File.Move(written, directory + ServedLabelSuffix, overwrite: true);
    }

    /// <summary>
    /// The publication number the label of the copy in <paramref name="directory"/> holds; null when it holds none (an
    /// earlier build wrote it), only part of one, or cannot be read.
    /// </summary>
    private static ulong? ServedPublication(string directory)
    {
        try
        {
            string text = File.ReadAllText(directory + ServedLabelSuffix);
            int start = text.IndexOf('\n') + 1;
            int end = text.Length - 1;
            return start > 0 && end > start && text[end] == '\n'
                && ulong.TryParse(text.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out ulong publication)
                ? publication
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the served copies but <paramref name="newest"/> and <paramref name="before"/>, finished or not
    /// (<see cref="TryRemoveServedCopy"/>), then the labels left without their copies or not yet in place
    /// (<see cref="RemoveLeftoverServedLabels"/>).
    /// </summary>
    private void RemoveServedCopiesBut(string? newest, string? before)
    {
        if (!Directory.Exists(ServedRoot)) return;
        foreach (string directory in Directory.GetDirectories(ServedRoot))
        {
            if (directory == newest || directory == before || !IsCopyGeneration(directory, out bool staging)) continue;
            TryRemoveServedCopy(directory, staging);
        }
        RemoveLeftoverServedLabels(newest, before);
    }

    /// <summary>
    /// Removes a served copy that is not offered: the label of a finished one first, so that whatever a failed removal
    /// leaves is never offered again, then its directory. A failure is reported, not thrown, as the copies offered stay
    /// usable: the next copy tries again before it starts.
    /// </summary>
    private void TryRemoveServedCopy(string directory, bool staging)
    {
        try
        {
            // The node labels finished copies only: a label beside a staging name is not its own.
            if (!staging) File.Delete(directory + ServedLabelSuffix);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not remove the served store copy {directory}, tried again before the next copy: {e.Message}");
        }
    }

    /// <summary>
    /// Removes the labels a stop or a failed removal left beside the served copies: the label of a copy whose directory
    /// is gone, but those of <paramref name="newest"/> and <paramref name="before"/>, the two kept, which a copy made
    /// under the same name again replaces (<see cref="CopyForServing"/>), and a new label a stop or a failure left
    /// before it took the place of the one it replaces, which the copy keeps (<see cref="WriteServedLabel"/>). Only the
    /// copy attempt running writes labels, and this runs before any attempt, as one starts, or once it has published
    /// its copy. A failure is reported, not thrown, and the next copy attempt tries again as it starts
    /// (<see cref="TryRemoveServedFile"/>).
    /// </summary>
    private void RemoveLeftoverServedLabels(string? newest, string? before)
    {
        foreach (string file in Directory.GetFiles(ServedRoot))
        {
            if (LabelledCopy(file, out bool pending) is not { } copy) continue;
            if (pending || (copy != newest && copy != before && !Directory.Exists(copy))) TryRemoveServedFile(file);
        }
    }

    /// <summary>
    /// The served copy <paramref name="file"/> is the label of or, when <paramref name="pending"/> is set, the new label
    /// of before it takes its place; null for any other file, a label beside a staging name included.
    /// </summary>
    private static string? LabelledCopy(string file, out bool pending)
    {
        pending = file.EndsWith(ServedLabelPartialSuffix, StringComparison.Ordinal);
        string copy = pending ? file[..^ServedLabelPartialSuffix.Length]
            : file.EndsWith(ServedLabelSuffix, StringComparison.Ordinal) ? file[..^ServedLabelSuffix.Length]
            : string.Empty;
        return IsCopyGeneration(copy, out bool staging) && !staging ? copy : null;
    }

    /// <summary>Removes <paramref name="file"/>, a label beside the served copies; a failure is reported, not thrown.</summary>
    private void TryRemoveServedFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsWarn) _logger.Warn($"Arkiv: could not remove {file} beside the served store copies, tried again before the next copy: {e.Message}");
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> names a store copy, served or checkpoint, or its staging directory when
    /// <paramref name="staging"/> is set: exactly 12 decimal digits of height, <c>-0x</c>, the 64 lowercase hex digits
    /// of the block hash, and <c>.partial</c> for the staging directory. With the labels of finished served copies, and a
    /// new label beside one before it takes its place, these are the only entries under the copies' directories this
    /// node creates or removes.
    /// </summary>
    /// <remarks>
    /// A copy is named <c>{number:D12}-{hash}</c>, and 12 digits is that format's minimum width, not its maximum: a copy
    /// at block 1,000,000,000,000 or above would get a longer name, which this does not recognize: a start would not
    /// offer it as a served copy, and neither cleanup nor rotation would remove it. No chain is near that height.
    /// </remarks>
    private static bool IsCopyGeneration(string path, out bool staging)
    {
        ReadOnlySpan<char> name = Path.GetFileName(path.AsSpan());
        staging = name.EndsWith(PartialSuffix, StringComparison.Ordinal);
        if (staging) name = name[..^PartialSuffix.Length];
        return name.Length == 12 + 1 + 2 + 2 * Hash256.Size
            && !name[..12].ContainsAnyExceptInRange('0', '9')
            && name[12..15] is "-0x"
            && !name[15..].ContainsAnyExcept(LowerHexDigits);
    }

    private const string PartialSuffix = ".partial";
    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");

    private static ArkivStoreCopy DescribeCopy(string directory)
    {
        string[] parts = Path.GetFileName(directory).Split('-', 2);
        List<(string, long)> files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(directory, f).Replace(Path.DirectorySeparatorChar, '/'), new FileInfo(f).Length))
            .OrderBy(f => f.Item1, StringComparer.Ordinal)
            .ToList();
        return new ArkivStoreCopy(ulong.Parse(parts[0]), new Hash256(parts[1]), directory, files);
    }

    /// <summary>
    /// Up to <paramref name="length"/> bytes at <paramref name="offset"/> of file <paramref name="file"/> of the served copy
    /// at block <paramref name="hash"/>; null when this node no longer serves that copy, the range is outside the file, or
    /// the file cannot be read (an access error is logged as a warning).
    /// </summary>
    public byte[]? ReadServedChunk(Hash256 hash, int file, long offset, int length)
    {
        ArkivStoreCopy? copy;
        lock (_servedLock) copy = _served?.Hash == hash ? _served : _servedBefore?.Hash == hash ? _servedBefore : null;
        if (copy is null || (uint)file >= (uint)copy.Files.Count) return null;
        (string path, long size) = copy.Files[file];
        if (offset < 0 || offset > size) return null;
        int count = (int)Math.Min(length, size - offset);
        byte[] data = new byte[count];
        try
        {
            using FileStream stream = new(Path.Combine(copy.Directory, path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(offset, SeekOrigin.Begin);
            stream.ReadExactly(data);
        }
        catch (IOException)
        {
            // Replaced between the lookup and the read.
            return null;
        }
        catch (UnauthorizedAccessException e)
        {
            // Made unreadable after the copy was described (its mode or owner changed): the peer gets no data, as for a
            // copy no longer served, rather than an error that would disconnect it.
            if (_logger.IsWarn) _logger.Warn($"Arkiv: cannot read {path} of the served store copy at block {copy.Number} ({copy.Hash}) for a peer: {e.Message}");
            return null;
        }
        return data;
    }

    /// <summary>
    /// Replaces the store with the peer copy downloaded to <see cref="IncomingStoreDirectory"/>, as the store at
    /// <paramref name="header"/>'s block, and publishes it with the local trie root <paramref name="prepare"/> builds and
    /// the install records (<see cref="PublishedInstall"/>, <see cref="InstalledPeerStore"/>). The block must be on the
    /// chain this node follows (<see cref="IsCanonical"/>) as the install starts and again once every write of the
    /// publication is prepared, just before its batch opens; otherwise it throws <see cref="InvalidOperationException"/>.
    /// At that second point <paramref name="ensureWanted"/>, when given, is called under the execution lock and refuses
    /// the install by throwing. Those are the points checked: a change after the second is left to the caller (the
    /// state-sync runner checks the chain again before it finishes the install). A copy of another genesis, block or root
    /// throws <see cref="InvalidDataException"/>. A failure or refusal before publication, including one after the stores
    /// were swapped, rolls back to the previous store and head and is thrown on; a rollback that fails too is tried again
    /// by the operations that need the native store (<see cref="ReopenAfterFailedRollback"/>), and at the latest when the
    /// node next starts.
    /// </summary>
    internal IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> InstallStore(
        BlockHeader header,
        Func<IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)>, Hash256> prepare,
        Action? ensureWanted = null)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        if (header.Hash is not { } expectedTag || header.StateRoot is not { } expectedRoot)
            throw new InvalidDataException("Arkiv: state-sync header has no hash or state root");

        string live = StoreDirectoryPath;
        string incoming = IncomingStoreDirectory;

        string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
        string staging = Path.GetFullPath(RestoreStagingPath(_storeDirectory));
        Hash256 expectedGenesisHash = GenesisHash;
        Hash256 expectedGenesisRoot = GenesisRoot;
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            // The chain this node follows can change while a copy downloads: checked again just before publication.
            EnsureCanonical(header);
            (ulong previousManagedNumber, Hash256 previousManagedHash) = Head;
            EntityHistoryRepair historyCoverage = BuildInstalledEntityHistoryCoverage((previousManagedNumber, previousManagedHash), header);

            // A backup is evidence for a different restore. Never reinterpret it as this install's predecessor.
            if (Directory.Exists(backup)) throw new IOException($"Arkiv: restore backup already exists at {backup}");
            if (Directory.Exists(staging)) throw new IOException($"Arkiv: restore staging already exists at {staging}");

            // StoreAccounts requires the candidate to be closed. Keep the current native handle and live directory
            // untouched while the candidate is opened, checked, and materialized.
            byte[] listed = StoreAccounts(incoming);
            IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> accounts = ReadCandidateAccounts(
                incoming,
                expectedTag,
                expectedRoot,
                listed);
            Hash256 trieRoot = prepare(accounts);
            bool nativeClosed = false;

            try
            {
                // The journal is durable before any directory rename. Moving the downloaded sibling to the deterministic
                // restore staging name makes the subsequent swap recoverable by the same startup path as local restores.
                PersistRestoreJournal();
                Directory.Move(incoming, staging);
                if (_handle != 0) ArkivNative.arkiv_close(_handle);
                _handle = 0;
                nativeClosed = true;

                Directory.Move(live, backup);
                Directory.Move(staging, live);
                OpenNative(recoverStartup: false);
                Hash256 reopenedTag = ValidateInstalledStore(header, expectedRoot, expectedGenesisHash, expectedGenesisRoot);
                // The publication checks the followed chain and the caller's decision again once its writes are
                // prepared, after the archive scan; refused there, the swap is rolled back below like any failure before
                // publication.
                PublishReplacementHead(header.Number, expectedTag, trieRoot, historyCoverage,
                    $"the state-sync store installed at block {header.Number} carries no entity history of the blocks it skips",
                    followed: header, ensureWanted: ensureWanted);
                CompletePublishedRestore(reopenedTag);
                CheckInstalledStore();
            }
            catch
            {
                // Before the live handle is closed, the candidate is still only the downloaded sibling. After a
                // failed swap ReopenAfterRestoreFailure has recovered the store as the journal says (the old one back
                // before publication, the new one kept after it) and reopened it, or left the store closed for the
                // operations that need it to try again (ReopenAfterFailedRollback) or the next start; the journal may
                // already be cleared by then.
                if (nativeClosed) ReopenAfterRestoreFailure();
                else RecoverRestore();
                if (_handle != 0 && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                throw;
            }

            return accounts;
        }
    }

    private void EnsureCanonical(BlockHeader header)
    {
        if (!IsCanonical(header.Number, header.Hash!))
        {
            throw new InvalidOperationException(
                $"Arkiv: block {header.ToString(BlockHeader.Format.Short)} is no longer on the chain this node follows; its state-sync store is not installed");
        }
    }

    /// <summary>
    /// The block a peer's store copy was installed at (<see cref="InstallStore"/>), with the local account trie root
    /// prepared for it, while that block is still the recorded head and the root mapping written for it is that root (a
    /// mapping staged for the block since, which <see cref="TrieRootOf"/> may read first, does not count). The record is
    /// published in one batch with the store's head, the mapping and the journal's published phase, so it is there
    /// exactly when the install was published, whether or not the node has finished syncing from it since. Null when
    /// no install was recorded (stores installed by earlier versions record none), once the head has moved on or a
    /// store copy was restored, and after <see cref="FinishInstall"/>.
    /// </summary>
    internal (ulong Number, Hash256 Hash, Hash256 TrieRoot)? PublishedInstall
    {
        get
        {
            lock (_lock)
            {
                if (_db.Get(InstallKey) is not { Length: sizeof(ulong) + 2 * Hash256.Size } record) return null;
                ulong number = BinaryPrimitives.ReadUInt64BigEndian(record);
                Hash256 hash = new(record.AsSpan(sizeof(ulong), Hash256.Size));
                Hash256 trieRoot = new(record.AsSpan(sizeof(ulong) + Hash256.Size, Hash256.Size));
                return Head == (number, hash) && WrittenRoot(hash) == trieRoot ? (number, hash, trieRoot) : null;
            }
        }
    }

    /// <summary>
    /// The block of the last peer's store copy installed (<see cref="InstallStore"/>), with the local trie root written
    /// for that block last (an acceptance of the block after the install writes its own over the install's, and the
    /// root here follows it), while the open native store is that copy at that block. That is checked as the store opens at a start, or
    /// again after a failed swap, and as an install publishes, not on each read: the native head and the recorded head
    /// must both name the block, and the written root mapping must be there (a mapping only staged for the block does
    /// not count). The answer belongs to the native handle it was checked on: it is null from the moment another handle,
    /// or none, is open (a swap in progress, a closed chain), and from the moment a block is adopted on the store (its
    /// native head moves first, its recorded head after), until a store is checked again. A start on another store than
    /// the copy finds another head, and gets null; so does a start whose recorded head is past the store's native head.
    /// Unlike <see cref="PublishedInstall"/> it stays after <see cref="FinishInstall"/>. Read without the execution lock
    /// and without allocating.
    /// </summary>
    internal (ulong Number, Hash256 Hash, Hash256 TrieRoot)? InstalledPeerStore =>
        _installedStore is { } store && store.Handle == System.Threading.Volatile.Read(ref _handle) ? (store.Number, store.Hash, store.TrieRoot) : null;

    /// <summary>
    /// Sets <see cref="InstalledPeerStore"/> to the last installed peer store, if the open native store is it at its block,
    /// and to none otherwise. The root is read and the answer set under the lock every write of a mapping takes
    /// (<see cref="WriteRoot"/>): a write of the block's mapping lands before the read, or after the answer is set, and
    /// then replaces its root.
    /// </summary>
    private void CheckInstalledStore()
    {
        (ulong Number, Hash256 Hash)? open = null;
        if (_db.Get(InstalledStoreKey) is { Length: sizeof(ulong) + Hash256.Size } record)
        {
            ulong number = BinaryPrimitives.ReadUInt64BigEndian(record);
            Hash256 hash = new(record.AsSpan(sizeof(ulong), Hash256.Size));
            if (NativeHeadHash(ArkivNative.Head(_handle)) == hash && Head == (number, hash)) open = (number, hash);
        }
        lock (_stagedLock)
        {
            _installedStore = open is { } at && WrittenRoot(at.Hash) is { } trieRoot
                ? new InstalledStoreState(at.Number, at.Hash, trieRoot, _handle)
                : null;
        }
    }

    private static byte[] InstalledStoreValue(ulong number, Hash256 hash)
    {
        byte[] value = new byte[sizeof(ulong) + Hash256.Size];
        BinaryPrimitives.WriteUInt64BigEndian(value, number);
        hash.Bytes.CopyTo(value.AsSpan(sizeof(ulong)));
        return value;
    }

    /// <summary>
    /// Forgets the install record of block <paramref name="hash"/>, once the node has finished syncing from it. Any
    /// other record, or none, is left as it is, so a repeated call changes nothing.
    /// </summary>
    internal void FinishInstall(Hash256 hash)
    {
        lock (_lock)
        {
            if (_db.Get(InstallKey) is not { Length: sizeof(ulong) + 2 * Hash256.Size } record ||
                !record.AsSpan(sizeof(ulong), Hash256.Size).SequenceEqual(hash.Bytes))
            {
                return;
            }
            using IWriteBatch batch = _db.StartWriteBatch();
            batch.Set(InstallKey, null);
        }
    }

    /// <summary>
    /// Forgets the install record of <paramref name="install"/>, once the node has finished syncing from it, only while
    /// the record reads as that install (<see cref="PublishedInstall"/>: its block still the recorded head and the root
    /// written for the block last still its root). A record hidden by a later acceptance of the block with another root,
    /// another install's record, or none, is left as it is. The record is read and dropped under the lock every write of
    /// a mapping takes, so an acceptance of the block lands before the read or after the record is dropped: one with
    /// another root, before the read, hides the record and keeps it; one with the install's own root leaves the record
    /// reading as the install, and it is dropped.
    /// </summary>
    /// <returns>Whether the record was dropped.</returns>
    internal bool FinishInstall((ulong Number, Hash256 Hash, Hash256 TrieRoot) install)
    {
        lock (_lock)
        {
            lock (_stagedLock)
            {
                if (PublishedInstall != install) return false;
                using IWriteBatch batch = _db.StartWriteBatch();
                batch.Set(InstallKey, null);
                return true;
            }
        }
    }

    /// <summary>
    /// Whether the install record of block <paramref name="hash"/> is kept: the node has not finished syncing from that
    /// install (<see cref="FinishInstall"/>), whether or not <see cref="PublishedInstall"/> reads the record.
    /// </summary>
    internal bool KeepsInstallRecord(Hash256 hash)
    {
        lock (_lock)
        {
            return _db.Get(InstallKey) is { Length: sizeof(ulong) + 2 * Hash256.Size } record &&
                record.AsSpan(sizeof(ulong), Hash256.Size).SequenceEqual(hash.Bytes);
        }
    }

    /// <summary>
    /// Whether the open native store is another store than the one installed at block <paramref name="hash"/>, as the
    /// store's own head tells: true when that head is of another block; false when it is of that block, whether or not
    /// the store was checked to be the installed one (<see cref="InstalledPeerStore"/>); null when no store is open. As
    /// an operation that needs the native store, it first tries again a reopen that failed after a failed swap
    /// (<see cref="ReopenAfterFailedRollback"/>), each time it is asked, as state sync paces it; the reopen checks the
    /// installed store again; when that fails again the store stays closed, and the answer is null. Under the execution
    /// lock.
    /// </summary>
    internal bool? OpenStoreIsAnotherThan(Hash256 hash)
    {
        lock (_lock)
        {
            try
            {
                ReopenAfterFailedRollback();
            }
            catch (IOException e)
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv: the store is still closed: {e.Message}");
                return null;
            }
            return _handle == 0 ? null : NativeHeadHash(ArkivNative.Head(_handle)) != hash;
        }
    }

    private static byte[] InstallValue(ulong number, Hash256 hash, Hash256 trieRoot)
    {
        byte[] value = new byte[sizeof(ulong) + 2 * Hash256.Size];
        BinaryPrimitives.WriteUInt64BigEndian(value, number);
        hash.Bytes.CopyTo(value.AsSpan(sizeof(ulong)));
        trieRoot.Bytes.CopyTo(value.AsSpan(sizeof(ulong) + Hash256.Size));
        return value;
    }

    private static byte[] StoreAccounts(string directory) =>
        throw new NotSupportedException($"Arkiv: the accounts of {directory} come from {nameof(ArkivNative.ImportState)}");

    private IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> ReadCandidateAccounts(
        string directory,
        Hash256 expectedTag,
        Hash256 expectedRoot,
        byte[] listed)
    {
        if (listed.Length % Address.Size != 0)
            throw new InvalidDataException($"Arkiv: native store account listing has {listed.Length} bytes");

        ulong candidate = 0;
        try
        {
            byte[] opened = ArkivNative.Open(_genesisJson, directory);
            candidate = BinaryPrimitives.ReadUInt64LittleEndian(opened);
            Hash256 candidateGenesisRoot = new(opened.AsSpan(sizeof(ulong), Hash256.Size));
            Hash256 candidateGenesisHash = new(opened.AsSpan(sizeof(ulong) + Hash256.Size, Hash256.Size));
            if (candidateGenesisHash != GenesisHash || candidateGenesisRoot != GenesisRoot)
                throw new InvalidDataException($"Arkiv: state-sync store at {directory} belongs to another genesis");

            byte[] head = ArkivNative.Head(candidate);
            Hash256 tag = NativeHeadHash(head);
            Hash256 root = NativeHeadRoot(head);
            if (tag != expectedTag || root != expectedRoot)
            {
                throw new InvalidDataException(
                    $"Arkiv: state-sync store's head is block {tag} with root {root}, not block {expectedTag} with root {expectedRoot}");
            }

            List<(Address, UInt256, ulong)> accounts = [with(listed.Length / Address.Size)];
            for (int i = 0; i < listed.Length; i += Address.Size)
            {
                Address address = new(listed.AsSpan(i, Address.Size));
                byte[] account = ArkivNative.Account(candidate, NativeCommit(candidate), address.Bytes);
                if (account.Length != 1 + 32 + sizeof(ulong))
                    throw new InvalidDataException($"Arkiv: native account {address} has {account.Length} bytes");
                if (account[0] == 0) continue;
                accounts.Add((address, new UInt256(account.AsSpan(1, 32), isBigEndian: true), BinaryPrimitives.ReadUInt64LittleEndian(account.AsSpan(33))));
            }
            return accounts;
        }
        finally
        {
            if (candidate != 0) ArkivNative.arkiv_close(candidate);
        }
    }

    private Hash256 ValidateInstalledStore(BlockHeader expected, Hash256 expectedRoot, Hash256 expectedGenesisHash, Hash256 expectedGenesisRoot)
    {
        if (GenesisHash != expectedGenesisHash || GenesisRoot != expectedGenesisRoot)
            throw new InvalidDataException("Arkiv: installed state-sync store belongs to another genesis");
        byte[] head = ArkivNative.Head(_handle);
        Hash256 tag = NativeHeadHash(head);
        Hash256 root = NativeHeadRoot(head);
        if (tag != expected.Hash! || root != expectedRoot)
        {
            throw new InvalidDataException(
                $"Arkiv: installed state-sync store's head is block {tag} with root {root}, not block {expected.ToString(BlockHeader.Format.Short)} with root {expectedRoot}");
        }
        return tag;
    }
}
