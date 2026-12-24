// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence.TrieNodeLog;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Preimage means that instead of hashing the address and slot and using the address as a key, it uses the address and
/// slot directly as a key. This implementation simply fakes the hash by copying the bytes directly.
/// This has some benefits:
/// - Skipping hash calculation, address and slot (around 0.3 micros).
/// - Improved compression ratio, lower storage db size by about 15%, and therefore better os cache utilization.
/// - Related slot values tend to be closer together, resulting in a better block cache.
/// However, it has some major downsides.
/// - Cannot snap sync.
/// - Cannot import without a complete preimage db.
/// </summary>
public class PreimageRocksdbPersistence(IColumnsDb<FlatDbColumns> db, ILogManager logManager, FlatLayout layout, ITrieNodeLog trieNodeLog) : IPersistence
{
    private static readonly AccountDecoder SlimAccountDecoder = AccountDecoder.Slim;
    private readonly WriteBufferAdjuster _adjuster = new(db);
    private readonly bool _fullAddressStorageKey = layout switch
    {
        FlatLayout.PreimageFlat => true,
        FlatLayout.PreimageFlatV1 => false,
        _ => throw new ArgumentOutOfRangeException(nameof(layout), layout, "Not a preimage layout")
    };
    private int _layoutPersisted = BasePersistence.ValidateLayoutReturnFlag(db, layout);
    private readonly bool _rlpWrapSlots = BasePersistence.ResolveSlotEncoding(db, (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage), logManager.GetClassLogger<PreimageRocksdbPersistence>());

    public void Flush()
    {
        trieNodeLog.Drain();
        db.Flush();
    }

    public void Clear()
    {
        // The wipe is on record before the log drops generations the database still counts on.
        BasePersistence.MarkWipeStarted(db);
        trieNodeLog.Clear();
        BasePersistence.ClearAllColumns(db);
    }

    public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None)
    {
        ITrieNodeLog.IView view = trieNodeLog.OpenView(db, flags);
        try
        {
            IColumnDbSnapshot<FlatDbColumns> snapshot = view.Snapshot;
            BaseTriePersistence.Reader trieReader = new(
                view.GetColumn(FlatDbColumns.StateTopNodes),
                view.GetColumn(FlatDbColumns.StateNodes),
                view.GetColumn(FlatDbColumns.StorageNodes),
                view.GetColumn(FlatDbColumns.FallbackNodes)
            );

            StateId currentState = BasePersistence.ReadCurrentState(snapshot.GetColumn(FlatDbColumns.Metadata));

            ISortedKeyValueStore state = (ISortedKeyValueStore)snapshot.GetColumn(FlatDbColumns.Account);
            ISortedKeyValueStore storage = (ISortedKeyValueStore)snapshot.GetColumn(FlatDbColumns.Storage);

            FakeHashFlatReader<BaseFlatPersistence.Reader> flatReader = new(
                new BaseFlatPersistence.Reader(
                    state,
                    storage,
                    isPreimageMode: true,
                    rlpWrapSlots: _rlpWrapSlots,
                    fullAddressStorageKey: _fullAddressStorageKey
                )
            );

            return new BasePersistence.Reader<FakeHashFlatReader<BaseFlatPersistence.Reader>, BaseTriePersistence.Reader>(
                flatReader,
                trieReader,
                currentState,
                view
            );
        }
        catch
        {
            view.Dispose();
            throw;
        }
    }

    public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags)
    {
        // Sync and import batches scan the trie columns for range deletes, so the log is merged into RocksDB before
        // the snapshot they scan is taken, and they bypass it.
        bool bypass = from == StateId.Sync || to == StateId.Sync || flags.HasFlag(WriteFlags.DisableWAL);
        if (bypass) trieNodeLog.Drain();

        IColumnDbSnapshot<FlatDbColumns> dbSnap = db.CreateSnapshot();
        StateId currentState = BasePersistence.ReadCurrentState(dbSnap.GetColumn(FlatDbColumns.Metadata));
        if (from != StateId.Sync && to != StateId.Sync && currentState != from)
        {
            dbSnap.Dispose();
            throw new InvalidOperationException(
                $"Attempted to apply snapshot on top of wrong state. Snapshot from: {from}, Db state: {currentState}");
        }

        IColumnsWriteBatch<FlatDbColumns> batch = db.StartWriteBatch();
        ITrieNodeLog.IWriteBatch logBatch;
        try
        {
            logBatch = trieNodeLog.StartWriteBatch(batch, bypass);
        }
        catch
        {
            batch.Clear();
            batch.Dispose();
            dbSnap.Dispose();
            throw;
        }

        IWriteBatch accountBatch = _adjuster.Wrap(batch, FlatDbColumns.Account, flags);
        IWriteBatch storageBatch = _adjuster.Wrap(batch, FlatDbColumns.Storage, flags);
        IWriteBatch stateTopNodesBatch = logBatch.Wrap(FlatDbColumns.StateTopNodes, _adjuster.Wrap(batch, FlatDbColumns.StateTopNodes, flags));
        IWriteBatch stateNodesBatch = logBatch.Wrap(FlatDbColumns.StateNodes, _adjuster.Wrap(batch, FlatDbColumns.StateNodes, flags));
        IWriteBatch storageNodesBatch = logBatch.Wrap(FlatDbColumns.StorageNodes, _adjuster.Wrap(batch, FlatDbColumns.StorageNodes, flags));
        IWriteBatch fallbackNodesBatch = logBatch.Wrap(FlatDbColumns.FallbackNodes, _adjuster.Wrap(batch, FlatDbColumns.FallbackNodes, flags));

        FakeHashWriter<BaseFlatPersistence.WriteBatch> flatWriter = new(
            new BaseFlatPersistence.WriteBatch(
                (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Account),
                (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Storage),
                accountBatch,
                storageBatch,
                flags,
                rlpWrapSlots: _rlpWrapSlots,
                fullAddressStorageKey: _fullAddressStorageKey
            )
        );

        BaseTriePersistence.WriteBatch trieWriteBatch = new(
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateTopNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StorageNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.FallbackNodes),
            stateTopNodesBatch,
            stateNodesBatch,
            storageNodesBatch,
            fallbackNodesBatch,
            flags);

        StateId fromCopy = from;
        StateId toCopy = to;

        // Read by the disposer below, which runs only after the assignment.
        BasePersistence.WriteBatch<FakeHashWriter<BaseFlatPersistence.WriteBatch>, BaseTriePersistence.WriteBatch> writeBatch = null!;
        writeBatch = new(
            flatWriter,
            trieWriteBatch,
            batch.GetColumnBatch(FlatDbColumns.Metadata),
            new Reactive.AnonymousDisposable(() =>
            {
                // The log is made durable and its version put into this batch's metadata before RocksDB commits, and
                // confirmed to the log only once RocksDB has committed and flushed its WAL.
                bool batchWritten = false;
                try
                {
                    // Before anything is committed or recorded: the finally clears the RocksDB batch, and the log batch,
                    // disposed without a commit, truncates what it appended.
                    if (writeBatch.IsAborted) return;

                    logBatch.Commit();
                    if (fromCopy != StateId.Sync && toCopy != StateId.Sync)
                        BasePersistence.SetCurrentState(batch.GetColumnBatch(FlatDbColumns.Metadata), toCopy);
                    if (_rlpWrapSlots)
                        BasePersistence.RecordLayoutOnFirstBatch(batch.GetColumnBatch(FlatDbColumns.Metadata), ref _layoutPersisted, layout);
                    batchWritten = true;
                    batch.Dispose();
                    if (!flags.HasFlag(WriteFlags.DisableWAL))
                    {
                        // A log-backed batch needs the sync to throw, so a version RocksDB did not make durable is never confirmed;
                        // without the log the WAL flush keeps its previous error handling.
                        if (bypass || trieNodeLog is NullTrieNodeLog) db.Flush(onlyWal: true);
                        else db.SyncWal();
                    }
                    logBatch.Confirm();
                }
                finally
                {
                    if (!batchWritten)
                    {
                        // Aborted, or the log side failed, so nothing of this batch may reach RocksDB.
                        batch.Clear();
                        batch.Dispose();
                    }
                    dbSnap.Dispose();
                    _adjuster.OnBatchDisposed();
                    logBatch.Dispose();
                }
            })
        );
        return writeBatch;
    }

    private struct FakeHashWriter<TWriteBatch>(
        TWriteBatch flatWriteBatch
    ) : BasePersistence.IFlatWriteBatch
        where TWriteBatch : struct, BasePersistence.IHashedFlatWriteBatch
    {
        private TWriteBatch _flatWriteBatch = flatWriteBatch;

        public void SelfDestruct(Address addr)
        {
            ValueHash256 fakeAddrHash = ValueKeccak.Zero;
            addr.Bytes.CopyTo(fakeAddrHash.BytesAsSpan);
            _flatWriteBatch.SelfDestruct(fakeAddrHash);
        }

        public void SetAccount(Address addr, Account? account)
        {
            ValueHash256 fakeAddrHash = ValueKeccak.Zero;
            addr.Bytes.CopyTo(fakeAddrHash.BytesAsSpan);

            if (account is null)
            {
                _flatWriteBatch.RemoveAccount(fakeAddrHash);
                return;
            }

            using ArrayPoolSpan<byte> rlp = SlimAccountDecoder.EncodeToArrayPoolSpan(account);
            _flatWriteBatch.SetAccount(fakeAddrHash, rlp);
        }

        public void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp)
        {
            ValueHash256 fakeAddrHash = ValueKeccak.Zero;
            addr.Bytes.CopyTo(fakeAddrHash.BytesAsSpan);
            _flatWriteBatch.SetAccount(fakeAddrHash, slimRlp);
        }

        public void SetStorage(Address addr, in UInt256 slot, in UInt256? value)
        {
            ValueHash256 fakeAddrHash = ValueKeccak.Zero;
            addr.Bytes.CopyTo(fakeAddrHash.BytesAsSpan);

            ValueHash256 fakeSlotHash = ValueKeccak.Zero;
            slot.ToBigEndian(fakeSlotHash.BytesAsSpan);

            _flatWriteBatch.SetStorage(fakeAddrHash, fakeSlotHash, value);
        }

        public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) =>
            throw new InvalidOperationException("Raw operations not available in preimage mode");

        public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) =>
            throw new InvalidOperationException("Raw operations not available in preimage mode");

        public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) =>
            throw new NotSupportedException("Snap sync not supported in preimage mode");

        public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) =>
            throw new NotSupportedException("Snap sync not supported in preimage mode");

        public bool IsStorageRangeEmpty(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) =>
            throw new NotSupportedException("Snap sync not supported in preimage mode");

        public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount) =>
            throw new NotSupportedException("Snap sync not supported in preimage mode");
    }

    public struct FakeHashFlatReader<TFlatReader>(
        TFlatReader flatReader
    ) : BasePersistence.IFlatReader
        where TFlatReader : struct, BasePersistence.IHashedFlatReader
    {
        private const int AccountSpanBufferSize = 256;
        private TFlatReader _flatReader = flatReader;

        public Account? GetAccount(Address address)
        {
            ValueHash256 fakeHash = ValueKeccak.Zero;
            address.Bytes.CopyTo(fakeHash.BytesAsSpan);

            Span<byte> valueBuffer = stackalloc byte[AccountSpanBufferSize];
            int responseSize = _flatReader.GetAccount(fakeHash, valueBuffer);
            if (responseSize == 0)
            {
                return null;
            }

            RlpReader ctx = new(valueBuffer[..responseSize]);
            return AccountDecoder.Slim.Decode(ref ctx, RlpBehaviors.TrustedInput);
        }

        public bool TryGetSlot(Address address, in UInt256 slot, ref UInt256 outValue)
        {
            ValueHash256 fakeHash = ValueKeccak.Zero;
            address.Bytes.CopyTo(fakeHash.BytesAsSpan);

            ValueHash256 fakeSlotHash = ValueKeccak.Zero;
            slot.ToBigEndian(fakeSlotHash.BytesAsSpan);

            return TryGetSlotRaw(fakeHash, fakeSlotHash, ref outValue);
        }

        public byte[]? GetAccountRaw(in ValueHash256 addrHash) =>
            throw new InvalidOperationException("Raw operation not available in preimage mode");

        public bool TryGetAccountStruct(in ValueHash256 addrHash, out AccountStruct account) =>
            throw new InvalidOperationException("Raw operation not available in preimage mode");

        public bool TryGetSlotRaw(in ValueHash256 address, in ValueHash256 slotHash, ref UInt256 outValue) =>
            _flatReader.TryGetStorage(address, slotHash, ref outValue);

        public IPersistence.IFlatIterator CreateAccountIterator(in ValueHash256 startKey, in ValueHash256 endKey) =>
            _flatReader.CreateAccountIterator(startKey, endKey);

        public IPersistence.IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey) =>
            _flatReader.CreateStorageIterator(accountKey, startSlotKey, endSlotKey);

        public bool IsPreimageMode => _flatReader.IsPreimageMode;
    }
}
