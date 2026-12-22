// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Arkiv;

public sealed partial class ArkivChain
{
    /// <summary>The shortest time between the starts of two state files, whatever peers ask for: each reads the whole store.</summary>
    internal static readonly TimeSpan ServedStateInterval = TimeSpan.FromMinutes(10);
    private const int ServedStatesKept = 2;

    private string ServedRoot => StoreDirectoryPath + ".served";
    private readonly Lock _servedLock = new();
    // Newest first. Under _servedLock, as are the two below.
    private readonly List<ArkivServedState> _served = [];
    private Task _serving = Task.CompletedTask;
    private long? _servingStarted;
    // Cancelled as the chain is disposed; stops a store copy or a state file being made.
    private readonly CancellationTokenSource _stopping = new();
    private readonly ArkivNativeControl _exportControl = new();

    /// <summary>The clock <see cref="ServedStateInterval"/> is measured on.</summary>
    internal TimeProvider ServingClock { get; init; } = TimeProvider.System;

    /// <summary>The state file being made for peers, or the last one made.</summary>
    internal Task Serving
    {
        get
        {
            lock (_servedLock) return _serving;
        }
    }

    // ---- serving --------------------------------------------------------------------------------------------------

    /// <summary>
    /// The newest state file at block <paramref name="minNumber"/> or later, of a block on the chain this node follows.
    /// With none, returns null and has one made in the background, at most one per <see cref="ServedStateInterval"/>: the
    /// peer asks again.
    /// </summary>
    public ArkivServedState? ServedState(ulong minNumber)
    {
        if (!_config.ServeState) return null;
        lock (_servedLock)
        {
            foreach (ArkivServedState state in _served)
            {
                if (state.Number >= minNumber && IsCanonical(state.Number, state.Hash)) return state;
            }

            bool due = _servingStarted is not { } last || ServingClock.GetElapsedTime(last) >= ServedStateInterval;
            if (due && _serving.IsCompleted && !_stopping.IsCancellationRequested && Head.Number is var head && head > 0 && head >= minNumber)
            {
                _servingStarted = ServingClock.GetTimestamp();
                _serving = Task.Run(() => MakeServedState(minNumber));
            }
            return null;
        }
    }

    /// <summary>
    /// Up to <paramref name="length"/> bytes at <paramref name="offset"/> of the served state file of block
    /// <paramref name="hash"/>; none past its end or when it is no longer served.
    /// </summary>
    public byte[] ReadServedState(Hash256 hash, long offset, int length)
    {
        ArkivServedState? state;
        lock (_servedLock) state = _served.Find(s => s.Hash == hash);
        if (state is null || offset < 0 || offset >= state.Bytes || length <= 0) return [];
        byte[] data = new byte[Math.Min(length, state.Bytes - offset)];
        try
        {
            using SafeFileHandle file = File.OpenHandle(state.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            for (int total = 0; total < data.Length;)
            {
                int read = RandomAccess.Read(file, data.AsSpan(total), offset + total);
                if (read == 0) return [];
                total += read;
            }
            return data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Replaced by a newer one between the lookup and the read, or damaged: the peer asks elsewhere.
            if (_logger.IsDebug) _logger.Debug($"Arkiv: cannot read the served state file {state.File}: {e.Message}");
            return [];
        }
    }

    /// <summary>
    /// Writes the state file of the block the open store's files hold. Only the second pass of the copy it is made from
    /// holds the execution lock (<see cref="TwoPassCopy"/>).
    /// </summary>
    private void MakeServedState(ulong minNumber)
    {
        string database = Path.Combine(ServedRoot, "database");
        string? unfinished = null;
        try
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            ulong store;
            lock (_lock)
            {
                ReopenAfterFailedRollback(paced: true);
                store = _handle;
                if (CommittedBlock().Number < minNumber)
                {
                    // The blocks since changed nothing, so the store has no later state to serve yet: this start does not count.
                    lock (_servedLock) _servingStarted = null;
                    return;
                }
            }

            Directory.CreateDirectory(ServedRoot);
            // The copy, and the state file written from it, which holds only a part of what the store does.
            EnsureSpace(ServedRoot, 2 * new FileInfo(Path.Combine(_storeDirectory, StoreDataFile)).Length, "a state file for peers");
            TwoPassCopy copy = new(_storeDirectory, database, static file => file == StoreDataFile);
            copy.CopyAll(_stopping.Token);

            BlockHeader block;
            int changed;
            TimeSpan locked;
            lock (_lock)
            {
                long taken = Stopwatch.GetTimestamp();
                EnsureStillOpen(store);
                block = CommittedBlock();
                changed = copy.CopyChanged();
                locked = Stopwatch.GetElapsedTime(taken);
            }

            string file = Path.Combine(ServedRoot, $"{block.Number:D12}-{block.Hash}");
            unfinished = file + PartialSuffix;
            byte[] exported = ExportState(database, unfinished);
            // commit | state root | rows | bytes
            Hash256 root = new(exported.AsSpan(sizeof(ulong), Hash256.Size));
            ulong rows = BinaryPrimitives.ReadUInt64LittleEndian(exported.AsSpan(sizeof(ulong) + Hash256.Size));
            long bytes = BinaryPrimitives.ReadInt64LittleEndian(exported.AsSpan(2 * sizeof(ulong) + Hash256.Size));
            if (root != block.StateRoot) throw new InvalidDataException($"the copy has root {root}, not that of block {block.ToString(BlockHeader.Format.Short)}");
            File.Move(unfinished, file, overwrite: true);

            lock (_servedLock)
            {
                _served.RemoveAll(s => s.Hash == block.Hash);
                _served.Insert(0, new ArkivServedState(block.Number, block.Hash!, file, bytes));
                while (_served.Count > ServedStatesKept)
                {
                    File.Delete(_served[^1].File);
                    _served.RemoveAt(_served.Count - 1);
                }
            }
            if (_logger.IsInfo) _logger.Info($"Arkiv: serving the state of block {block.ToString(BlockHeader.Format.Short)} to peers: {rows} rows, {bytes / (1024 * 1024)} MiB, made in {elapsed.Elapsed.TotalSeconds:N1} s; block import waited {locked.TotalMilliseconds:N0} ms while {changed * (long)TwoPassCopy.BlockSize / (1024 * 1024)} MiB changed meanwhile were copied again");
        }
        catch (Exception e)
        {
            if (_logger.IsError && !_stopping.IsCancellationRequested) _logger.Error("Arkiv: making a state file for peers failed", e);
        }
        finally
        {
            DeleteStaging(database);
            if (unfinished is not null) File.Delete(unfinished);
        }
    }

    private unsafe byte[] ExportState(string directory, string file) => ArkivNative.ExportState(directory, file, _exportControl.Pointer);

    /// <summary>
    /// The block whose state the store's files hold: the head or, after blocks that changed nothing, an earlier one with
    /// the same state root. The caller holds the execution lock.
    /// </summary>
    private BlockHeader CommittedBlock()
    {
        byte[] head = ArkivNative.Head(_handle);
        Hash256 hash = NativeCommittedHash(head);
        return _blockTree.Value.FindHeader(hash, BlockTreeLookupOptions.None) is { Number: > 0 } header && header.StateRoot == NativeHeadRoot(head)
            ? header
            : throw new InvalidOperationException($"the store's files hold block {hash}, which is not a block after genesis in the block tree with the store's root {NativeHeadRoot(head)}");
    }

    private const BlockTreeLookupOptions CanonicalLookup =
        BlockTreeLookupOptions.RequireCanonical | BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing;

    /// <summary>
    /// Whether block <paramref name="number"/> (<paramref name="hash"/>) is on the chain this node follows: the main
    /// chain of its block tree or, at a height where the tree has no main-chain block (a joining node's headers before
    /// it has processed any block), the beacon chain its consensus client selected.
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

    // ---- joining --------------------------------------------------------------------------------------------------

    private const byte InstallUnreported = 1;
    private const byte InstallReported = 2;

    /// <summary>What a state sync works in: the downloaded file and the store built from it. A start removes it.</summary>
    private string IncomingDirectory => StoreDirectoryPath + ".incoming";
    private string IncomingStoreDirectory => Path.Combine(IncomingDirectory, "store");
    internal string IncomingStateFile => Path.Combine(IncomingDirectory, "state");

    /// <summary>The free bytes where <see cref="IncomingStateFile"/> and the store built from it go, or null when unknown.</summary>
    internal long? IncomingSpace => _availableSpace(Path.GetDirectoryName(IncomingDirectory)!);

    /// <summary>An empty directory for <see cref="IncomingStateFile"/>, whatever an earlier attempt left.</summary>
    internal void PrepareIncoming()
    {
        RemoveIncoming();
        Directory.CreateDirectory(IncomingDirectory);
    }

    internal void RemoveIncoming() => DeleteStaging(IncomingDirectory);

    /// <summary>
    /// Builds a store from <see cref="IncomingStateFile"/> beside the live one, without any lock, and checks that its state
    /// is that of <paramref name="header"/>'s block, by the root it computes from the file's rows.
    /// </summary>
    /// <returns>Every account of that state: address (20 bytes), balance (32, big-endian), nonce (8, little-endian).</returns>
    /// <exception cref="ArkivNativeException"><see cref="ArkivStatus.BadInput"/> for a file that is not that state.</exception>
    internal unsafe byte[] ImportState(BlockHeader header, ArkivNativeControl control) =>
        ArkivNative.ImportState(_genesisJson, IncomingStateFile, IncomingStoreDirectory, header.Hash!.Bytes, header.StateRoot!.Bytes, control.Pointer)[sizeof(ulong)..];

    /// <summary>
    /// Whether the state of <paramref name="header"/>'s block can still become this node's: its store is at genesis with no
    /// accepted block over it, and the block is on the chain it follows.
    /// </summary>
    internal bool CanInstall(BlockHeader header)
    {
        lock (_lock) return Head.Number == 0 && !AdoptionUnrecorded() && !_held.Values.Any(static h => h.Accepted) && IsCanonical(header.Number, header.Hash!);
    }

    /// <summary>
    /// Makes the store <see cref="ImportState"/> built this node's store, at <paramref name="header"/>'s block, whose local
    /// account trie has root <paramref name="trieRoot"/>; false, with nothing changed, unless <see cref="CanInstall"/>. A
    /// failure or a stop leaves the genesis store in place or the installed one with its record
    /// (<see cref="InstalledState"/>), never anything between.
    /// </summary>
    internal bool InstallState(BlockHeader header, Hash256 trieRoot)
    {
        lock (_lock)
        {
            ReopenAfterFailedRollback();
            RecoverPending();
            if (!CanInstall(header)) return false;
            string backup = Path.GetFullPath(RestoreBackupPath(_storeDirectory));
            if (Directory.Exists(backup)) throw new IOException($"Arkiv: restore backup already exists at {backup}");
            string staging = Path.GetFullPath(RestoreStagingPath(_storeDirectory));
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);

            try
            {
                PersistRestoreJournal();
                Directory.Move(IncomingStoreDirectory, staging);
            }
            catch
            {
                DiscardUnpublishedRestore(staging, backup);
                throw;
            }
            SwapInStaged(header, () => PublishInstalledHead(header, trieRoot));
            return true;
        }
    }

    /// <summary>
    /// The block whose state this node took from a peer, and whether that was reported to Nethermind; null for a node that
    /// executed every block itself. It stays for good: it is how a later start tells the two apart.
    /// </summary>
    internal (ulong Number, Hash256 Hash, bool Reported)? InstalledState =>
        _db.Get(InstallKey) is { Length: sizeof(ulong) + Hash256.Size + 1 } record && BinaryPrimitives.ReadUInt64BigEndian(record) is var number && Head.Number >= number
            ? (number, new Hash256(record.AsSpan(sizeof(ulong), Hash256.Size)), record[^1] == InstallReported)
            : null;

    internal void MarkInstalledStateReported()
    {
        if (InstalledState is { } installed) _db.Set(InstallKey, InstallValue(installed.Number, installed.Hash, InstallReported));
    }

    private static byte[] InstallValue(ulong number, Hash256 hash, byte phase) => [.. HeadValue(number, hash), phase];
}

/// <summary>A file with the state of block <see cref="Number"/> (<see cref="Hash"/>), served to peers that state-sync.</summary>
public sealed record ArkivServedState(ulong Number, Hash256 Hash, string File, long Bytes);

/// <summary>Two values a long native call shares with its caller: a request to stop, and the rows processed so far.</summary>
internal sealed class ArkivNativeControl
{
    // Pinned, as the native side keeps the pointer for the whole call.
    private readonly long[] _values = GC.AllocateArray<long>(2, pinned: true);

    public unsafe long* Pointer => (long*)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(_values, 0);

    public long Rows => Volatile.Read(ref _values[1]);

    public void Stop() => Volatile.Write(ref _values[0], 1);
}
