// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Diagnostics;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Snap;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Sync.Snap;

/// <summary>
/// ISnapTrieFactory implementation for flat state storage.
/// Uses IPersistence to create reader/writeBatch per tree for proper resource management.
/// EnsureInitialize/FinalizeSync are driven by the snap-sync runner at start/end of the run,
/// so they don't need internal locking — they're never called concurrently with CreateXxxTree.
/// </summary>
/// <param name="trieLayout">The persisted trie layout; the storage trie node double-write check is off when it rebuilds storage
/// leaves, as a leaf rebuilt from a slot an earlier range wrote reads as stored.</param>
/// <param name="sstIngestion">Ingests snap writes as SST files between initialization and finalization; the
/// double-write check, which reads leaves not yet ingested, keeps it off.</param>
public class FlatSnapTrieFactory(
    IPersistence persistence,
    IPersistenceManager persistenceManager,
    IColumnsDb<FlatDbColumns> flatDb,
    [KeyFilter(DbNames.Code)] IDb codeDb,
    ISyncConfig syncConfig,
    SnapSstIngestion sstIngestion,
    ILogManager logManager,
    FlatTrieLayout? trieLayout = null) : ISnapTrieFactory
{
    private const int AccountKeyLength = 20;
    private const int MaxNodePathLength = 64;

    private readonly ILogger _logger = logManager.GetClassLogger<FlatSnapTrieFactory>();

    public void EnsureInitialize()
    {
        Initialize();
        if (!syncConfig.EnableSnapDoubleWriteCheck) sstIngestion.Begin();
    }

    private void Initialize()
    {
        if (syncConfig.SnapResume && LoadCheckpoint() is { } checkpoint)
        {
            DiscardWritesAfter(checkpoint);
            persistenceManager.ResetPersistedStateId();
            return;
        }

        // Log before probing: on a database holding only tombstones from an earlier wipe, the probe itself can take a while.
        if (_logger.IsInfo) _logger.Info("Clearing database");
        if (_logger.IsWarn && HasAccounts())
            _logger.Warn("Flat snap sync cannot resume a previous run: discarding the state already in the database and restarting from scratch. Clearing a large database can take several minutes.");

        long startTime = Stopwatch.GetTimestamp();
        persistence.Clear();
        // The wipe drops the persisted state pointer; without this, HasStateForBlock keeps answering from the cached
        // pre-wipe pointer (genesis on a fresh node) for the whole sync, though no reader can serve that state anymore.
        persistenceManager.ResetPersistedStateId();
        if (_logger.IsInfo) _logger.Info($"Cleared database in {Stopwatch.GetElapsedTime(startTime).TotalSeconds:N1}s");
    }

    private bool HasAccounts()
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using IPersistence.IFlatIterator accounts = reader.CreateAccountIterator(ValueKeccak.Zero, ValueKeccak.MaxValue);
        return accounts.MoveNext();
    }

    public void FinalizeSync()
    {
        sstIngestion.End();
        persistence.Flush();
    }

    public bool SupportsCheckpoints => true;

    /// <inheritdoc/>
    /// <remarks>
    /// A checkpoint that cannot be read, was saved with a different number of account range partitions, or outlived a
    /// wipe of the data it describes, is not returned, so every caller, including those ahead of
    /// <see cref="EnsureInitialize"/>, treats it as gone.
    /// </remarks>
    public SnapCheckpoint? LoadCheckpoint()
    {
        byte[]? record = BasePersistence.ReadSnapCheckpoint(flatDb.GetColumnDb(FlatDbColumns.Metadata));
        if (record is null) return null;

        if (!BasePersistence.HasSnapCheckpointSentinel(flatDb))
        {
            if (_logger.IsWarn) _logger.Warn("Ignoring the snap sync checkpoint: the data it describes was wiped after it was saved, likely by an older Nethermind version.");
            return null;
        }

        SnapCheckpoint checkpoint;
        try
        {
            checkpoint = SnapCheckpoint.Decode(record);
        }
        catch (InvalidDataException e)
        {
            if (_logger.IsWarn) _logger.Warn($"Ignoring the snap sync checkpoint, which cannot be read: {e.Message}");
            return null;
        }

        if (checkpoint.Partitions.Length != syncConfig.SnapSyncAccountRangePartitionCount)
        {
            if (_logger.IsWarn) _logger.Warn($"Ignoring the snap sync checkpoint, saved with {checkpoint.Partitions.Length} account range partitions while {nameof(ISyncConfig.SnapSyncAccountRangePartitionCount)} is now {syncConfig.SnapSyncAccountRangePartitionCount}.");
            return null;
        }

        return checkpoint;
    }

    public void SaveCheckpoint(SnapCheckpoint? checkpoint)
    {
        if (checkpoint is not null)
        {
            sstIngestion.Drain();
            // Snap writes skip the WAL, so only a flush makes the data the checkpoint covers durable. The persistence
            // flush drains the trie node log but only logs a column that fails to flush, so each column is flushed
            // again, throwing, before a checkpoint can claim the data. Codes are written with the WAL.
            persistence.Flush();
            foreach (FlatDbColumns column in Enum.GetValues<FlatDbColumns>()) flatDb.GetColumnDb(column).FlushOrThrow();
            codeDb.SyncWal();
        }

        BasePersistence.WriteSnapCheckpoint(flatDb, checkpoint?.Encode());
    }

    /// <summary>Deletes everything snap sync wrote after <paramref name="checkpoint"/> was saved, keeping what it covers.</summary>
    /// <remarks>
    /// Writes made after the checkpoint may come from an older root, and part of them may be lost with the unflushed
    /// memtables. Downloading over them again would leave entries the newer root no longer has, so whatever the resumed
    /// run requests again is deleted first: the rest of each unfinished account partition with the storage of those
    /// accounts, and the queued storage ranges. What is left is what an uninterrupted run held at the checkpoint.
    /// <para>
    /// A trie node whose position lies within such a range is deleted with it. One whose position only overlaps the
    /// range lies on the path to one of its ends, and is deleted when the keys under it reach into the range: a range
    /// commit never persists a node whose keys reach past the committed range, so such a node was written after the
    /// checkpoint. A leaf or an extension on that path whose keys lie wholly outside the range is kept, as it may well
    /// predate the checkpoint, and trie reassembly can rebuild a missing branch from the flat entries but not a leaf.
    /// In a storage trie such a leaf or extension is deleted too: a range commit persists no storage node whose path
    /// reaches past the range, and reassembly rebuilds a missing slot leaf from the flat entries.
    /// </para>
    /// </remarks>
    private void DiscardWritesAfter(SnapCheckpoint checkpoint)
    {
        long startTime = Stopwatch.GetTimestamp();
        using (IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync))
        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            foreach (AccountRangeProgress partition in checkpoint.Partitions)
            {
                if (!partition.MoreAccountsToRight) continue;

                batch.DeleteStateTrieNodeRange(partition.NextAccountPath, partition.AccountPathLimit);
                DeleteNodesReachingInto(reader, batch, address: null, partition.NextAccountPath, partition.AccountPathLimit, wholePath: false);

                if (TryGetFirstAccountKeyAtOrAfter(partition.NextAccountPath, out ValueHash256 firstAccount))
                {
                    batch.DeleteAccountRange(firstAccount, partition.AccountPathLimit);
                    batch.SelfDestructRange(firstAccount, partition.AccountPathLimit, null);
                }
            }

            foreach ((ValueHash256 accountPath, ValueHash256 from, ValueHash256 to) in checkpoint.StorageRangesToRefetch())
            {
                batch.DeleteStorageRange(accountPath, from, to);
                batch.DeleteStorageTrieNodeRange(accountPath, from, to);
                // Over the whole trie, every node is within the range deleted above.
                if (from == ValueKeccak.Zero && to == ValueKeccak.MaxValue) continue;

                DeleteNodesReachingInto(reader, batch, accountPath.ToCommitment(), from, to, wholePath: true);
            }
        }

        if (_logger.IsInfo) _logger.Info($"Resuming the snap sync from a checkpoint; discarded what was written after it in {Stopwatch.GetElapsedTime(startTime).TotalSeconds:N1}s.");
    }

    /// <summary>
    /// Deletes the nodes on the paths to <paramref name="from"/> and <paramref name="to"/> whose keys reach into
    /// <c>[<paramref name="from"/>, <paramref name="to"/>]</c>, or whose path does when <paramref name="wholePath"/> is
    /// set, in the storage trie of <paramref name="address"/>, or in the state trie when it is <c>null</c>.
    /// </summary>
    private static void DeleteNodesReachingInto(IPersistence.IPersistenceReader reader, IPersistence.IWriteBatch batch, Hash256? address, in ValueHash256 from, in ValueHash256 to, bool wholePath)
    {
        DeleteNodesReachingInto(reader, batch, address, new TreePath(from, MaxNodePathLength), from, to, wholePath);
        DeleteNodesReachingInto(reader, batch, address, new TreePath(to, MaxNodePathLength), from, to, wholePath);
    }

    private static void DeleteNodesReachingInto(IPersistence.IPersistenceReader reader, IPersistence.IWriteBatch batch, Hash256? address, in TreePath boundary, in ValueHash256 from, in ValueHash256 to, bool wholePath)
    {
        IStoredTrieNodeReader? stored = PersistenceTrieStoreAdapter.UnwrapOwnedReader(reader) as IStoredTrieNodeReader;
        Span<byte> stub = stackalloc byte[StateLeafElision.StubLength];
        for (int length = 0; length < MaxNodePathLength; length++)
        {
            TreePath path = boundary.Truncate(length);
            TreePath keys = path;
            // A rebuilt storage leaf has no key to delete.
            bool found = address is null
                ? reader.TryLoadStateRlp(path, ReadFlags.None, AppendNodeKey, new Span<TreePath>(ref keys))
                    || TryReadStubKey(stored, path, stub, ref keys)
                : wholePath && stored is not null
                    ? stored.CopyStoredStorageNode(address.ValueHash256, path, stub) != IStoredTrieNodeReader.NotStored
                    : reader.TryLoadStorageRlp(address, path, ReadFlags.None, AppendNodeKey, new Span<TreePath>(ref keys));
            if (!found) continue;

            if (!wholePath && (keys.ToUpperBoundPath().CompareTo(from) < 0 || keys.ToLowerBoundPath().CompareTo(to) > 0)) continue;

            // A null span deletes the key.
            if (address is null) batch.SetStateTrieNode(path, default);
            else batch.SetStorageTrieNode(address, path, default);
        }
    }

    /// <summary>Sets <paramref name="keys"/> to the account hash of the stub stored at <paramref name="path"/>.</summary>
    /// <remarks>An incomplete sync may leave a stub whose flat account is gone, so the stub cannot be rebuilt.</remarks>
    private static bool TryReadStubKey(IStoredTrieNodeReader? stored, in TreePath path, Span<byte> stub, ref TreePath keys)
    {
        if (stored?.CopyStoredStateNode(path, stub) != stub.Length || !StateLeafElision.IsStub(stub)) return false;

        keys = new TreePath(StateLeafElision.Key(stub), MaxNodePathLength);
        return true;
    }

    /// <summary>Appends the key nibbles of the leaf or extension node <paramref name="rlp"/> to the path in <paramref name="keys"/>; a branch has no key.</summary>
    private static void AppendNodeKey(ReadOnlySpan<byte> rlp, Span<TreePath> keys)
    {
        NodeRlpReader reader = new(rlp);
        int position = 0;
        reader.ReadSequenceLength(ref position, out _);
        int keyPosition = position;
        reader.SkipItems(ref position, 2);
        if (position != rlp.Length) return;

        reader.DecodeByteArraySpan(ref keyPosition, out ReadOnlySpan<byte> hexPrefix);
        Span<byte> nibbles = stackalloc byte[NodeRlp.HexPrefixNibbleCount(hexPrefix)];
        NodeRlp.ReadHexPrefix(hexPrefix, 0, nibbles);
        keys[0] = keys[0].Append(nibbles);
    }

    /// <summary>Finds the lowest path whose 20-byte account key no account below <paramref name="path"/> can share.</summary>
    /// <remarks>
    /// Accounts and their storage are keyed by the first 20 bytes of the path, so a range deleted from
    /// <paramref name="path"/> itself would also take the account just below it, which shares those bytes.
    /// </remarks>
    /// <returns><c>false</c> when no such path exists.</returns>
    private static bool TryGetFirstAccountKeyAtOrAfter(in ValueHash256 path, out ValueHash256 firstAccount)
    {
        firstAccount = path;
        Span<byte> bytes = firstAccount.BytesAsSpan;
        if (!bytes[AccountKeyLength..].ContainsAnyExcept((byte)0)) return true;

        bytes[AccountKeyLength..].Clear();
        for (int i = AccountKeyLength - 1; i >= 0; i--)
        {
            if (++bytes[i] != 0) return true;
        }

        return false;
    }

    public ISnapTree<PathWithAccount> CreateStateTree()
    {
        IPersistence.IPersistenceReader reader = new LazyReader(persistence, ReaderFlags.Sync);
        IPersistence.IWriteBatch writeBatch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL | WriteFlags.Bulk);
        return new FlatSnapStateTree(reader, writeBatch, syncConfig.EnableSnapDoubleWriteCheck);
    }

    public ISnapTree<PathWithStorageSlot> CreateStorageTree(in ValueHash256 accountPath)
    {
        IPersistence.IPersistenceReader reader = new LazyReader(persistence, ReaderFlags.Sync);
        IPersistence.IWriteBatch writeBatch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL | WriteFlags.Bulk);
        return new FlatSnapStorageTree(reader, writeBatch, accountPath.ToCommitment(), syncConfig.EnableSnapDoubleWriteCheck,
            syncConfig.EnableSnapDoubleWriteCheck && trieLayout is not { ElideStorageLeaves: true });
    }

    /// <summary>
    /// Defers reader (and its underlying DB snapshot) creation until first use.
    /// </summary>
    /// <remarks>
    /// A snap tree is created once per account per storage response, but its reader is only ever
    /// touched on the proof/boundary-stitching and double-write-check paths — never in the dominant
    /// proofless path — so creating the snapshot eagerly is wasted work.
    /// <para>
    /// Deferral moves the snapshot point from tree creation to the first read, so concurrent
    /// responses committed in between become visible. This is safe because tree creation was never
    /// ordered with respect to sibling commits: any state observable through the later snapshot is
    /// exactly the state an eager snapshot would have observed under a legal alternative scheduling,
    /// so no reader can depend on the earlier point. One visible consequence: the debug-only
    /// <see cref="ISyncConfig.EnableSnapDoubleWriteCheck"/> is now more likely to observe a write
    /// committed by a concurrent sibling range of the same account (benign, but it throws).
    /// </para>
    /// Not thread-safe, matching the single-threaded use of each snap tree — a racing first read
    /// would create two inner readers and leak one native snapshot, not just return a stale value.
    /// Disposes the inner reader only if it was created.
    /// </remarks>
    private sealed class LazyReader(IPersistence persistence, ReaderFlags readerFlags) : IPersistence.IPersistenceReader
    {
        private IPersistence.IPersistenceReader? _inner;
        private bool _disposed;

        private IPersistence.IPersistenceReader Inner
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _inner ??= persistence.CreateReader(readerFlags);
            }
        }

        public StateId CurrentState => Inner.CurrentState;
        public bool IsPreimageMode => Inner.IsPreimageMode;
        public Account? GetAccount(Address address) => Inner.GetAccount(address);
        public bool TryGetSlot(Address address, in UInt256 slot, ref UInt256 outValue) => Inner.TryGetSlot(address, slot, ref outValue);
        public MigrationCursor? GetMigrationCursor() => Inner.GetMigrationCursor();
        public bool TryLoadStateRlp<TArg>(in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => Inner.TryLoadStateRlp(path, flags, action, arg);
        public bool TryLoadStorageRlp<TArg>(Hash256 address, in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => Inner.TryLoadStorageRlp(address, path, flags, action, arg);
        public bool TryLoadStateRlp<TArg>(in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => Inner.TryLoadStateRlp(path, hash, flags, action, arg);
        public bool TryLoadStorageRlp<TArg>(in ValueHash256 address, in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => Inner.TryLoadStorageRlp(address, path, hash, flags, action, arg);
        public byte[]? GetAccountRaw(in ValueHash256 addrHash) => Inner.GetAccountRaw(addrHash);
        public bool TryGetStorageRaw(in ValueHash256 addrHash, in ValueHash256 slotHash, ref UInt256 value) => Inner.TryGetStorageRaw(addrHash, slotHash, ref value);
        public IPersistence.IFlatIterator CreateAccountIterator(in ValueHash256 startKey, in ValueHash256 endKey) => Inner.CreateAccountIterator(startKey, endKey);
        public IPersistence.IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey) => Inner.CreateStorageIterator(accountKey, startSlotKey, endSlotKey);
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _inner?.Dispose();
        }
    }
}
