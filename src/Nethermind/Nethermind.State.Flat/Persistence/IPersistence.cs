// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Migration;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

[Flags]
public enum ReaderFlags
{
    None = 0,
    Sync = 1,

    /// <summary>
    /// The reader serves long sequential scans (e.g. flat-trie verification, snap range serving): backing
    /// snapshots may enable readahead iterators for <see cref="ReadFlags.HintReadAhead"/> reads, which do not
    /// fill the block cache, and the shared reader cache in <see cref="CachedReaderPersistence"/> is bypassed so
    /// the hint reaches the storage layer.
    /// </summary>
    FullScan = 2,
}

public interface IPersistence
{
    IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None);
    IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None);

    /// <summary>Creates a batch which publishes atomically on commit and aborts on disposal.</summary>
    /// <exception cref="NotSupportedException">The persistence backend cannot publish atomically.</exception>
    IAtomicPersistenceBatch CreateAtomicWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) =>
        ThrowAtomicWritesNotSupported();

    // Note: RocksdbPersistence already flush WAL on writing batch dispose. You don't need this unless you are skipping WAL.
    void Flush();
    void Clear();

    public interface IPersistenceReader : IDisposable
    {
        Account? GetAccount(Address address);

        // Note: It can return true while setting outValue to zero. This is because there is a distinction between
        // zero and missing to conform to a potential verkle need.
        bool TryGetSlot(Address address, in UInt256 slot, ref UInt256 outValue);

        /// <summary>How far the migration into flat had copied when this reader's snapshot was taken, or <c>null</c> when its flat state is complete.</summary>
        /// <remarks>
        /// An account or slot the cursor has not passed must be read by walking the trie, as <see cref="GetAccount"/> and
        /// <see cref="TryGetSlot"/> may miss it; the trie nodes are still read through this reader. It is fixed for the reader's
        /// lifetime, so a caller can read it once.
        /// </remarks>
        MigrationCursor? GetMigrationCursor();

        StateId CurrentState { get; }

        /// <summary>Passes the RLP of the state trie node at <paramref name="path"/> to <paramref name="action"/>, which must not keep it.</summary>
        /// <returns>Whether the node was found.</returns>
        bool TryLoadStateRlp<TArg>(in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct;

        /// <summary>Passes the RLP of the storage trie node at <paramref name="path"/> to <paramref name="action"/>, which must not keep it.</summary>
        /// <returns>Whether the node was found.</returns>
        bool TryLoadStorageRlp<TArg>(Hash256 address, in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct;

        /// <summary>Passes the RLP of the state trie node at <paramref name="path"/> whose hash is <paramref name="hash"/> to <paramref name="action"/>, which must not keep it.</summary>
        /// <remarks>A store keyed by path alone may ignore <paramref name="hash"/>; a hash-keyed fallback needs it to find the node.</remarks>
        /// <returns>Whether the node was found.</returns>
        bool TryLoadStateRlp<TArg>(in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct;

        /// <summary>Passes the RLP of the storage trie node at <paramref name="path"/> whose hash is <paramref name="hash"/> to <paramref name="action"/>, which must not keep it.</summary>
        /// <inheritdoc cref="TryLoadStateRlp{TArg}(in TreePath, in ValueHash256, ReadFlags, ReadOnlySpanAction{byte, TArg}, TArg)" path="/remarks"/>
        /// <returns>Whether the node was found.</returns>
        bool TryLoadStorageRlp<TArg>(in ValueHash256 address, in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct;

        // Raw operations are used in importer
        byte[]? GetAccountRaw(in ValueHash256 addrHash);
        bool TryGetStorageRaw(in ValueHash256 addrHash, in ValueHash256 slotHash, ref UInt256 value);

        IFlatIterator CreateAccountIterator(in ValueHash256 startKey, in ValueHash256 endKey);
        IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey);
        bool IsPreimageMode { get; }
    }

    /// <summary>An explicit atomic persistence transaction.</summary>
    public interface IAtomicPersistenceBatch : IWriteBatch
    {
        /// <summary>Publishes all pending changes atomically.</summary>
        void Commit();

        /// <inheritdoc cref="IWriteBatch.IsStorageRangeEmpty"/>
        /// <remarks>
        /// Abstract here, unlike on <see cref="IWriteBatch"/>: snap sync writes every storage range through an atomic
        /// batch, and a batch or wrapper that fell back to the default <c>false</c> would make it clean up every
        /// boundary, which is several times slower. Every implementation must answer, or forward to the batch it wraps.
        /// </remarks>
        abstract bool IWriteBatch.IsStorageRangeEmpty(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to);
    }

    /// <summary>A persistence reader that can start reading accounts and slots from its store ahead of use.</summary>
    /// <remarks>
    /// An optional capability, so readers that cannot prefetch, test doubles included, need not implement it. The spans
    /// are the caller's scratch: readers filter them in place, so their contents may change.
    /// </remarks>
    public interface IPrefetchingReader
    {
        /// <summary>
        /// Decides from a few sampled keys which columns of a block are worth prefetching, before the caller collects
        /// every key, so a block that needs no prefetch pays only for the samples.
        /// </summary>
        /// <param name="accountSamples">Up to <see cref="BasePersistence.PrefetchSamples"/> accounts spread over the block's accounts; may be filtered in place.</param>
        /// <param name="slotSamples">Up to <see cref="BasePersistence.PrefetchSamples"/> slots spread over the block's slots; may be filtered in place.</param>
        PrefetchColumns PlanPrefetch(Span<Address> accountSamples, Span<StorageCell> slotSamples);

        /// <summary>Starts reading the <paramref name="columns"/> of <paramref name="accounts"/> and <paramref name="slots"/> from the store so later reads find them in memory.</summary>
        /// <param name="columns">The columns <see cref="PlanPrefetch"/> chose; the others are not read.</param>
        /// <param name="accounts">The accounts to read ahead. The reader may reorder, filter or overwrite them in place.</param>
        /// <param name="slots">The slots to read ahead. The reader may reorder, filter or overwrite them in place.</param>
        /// <remarks>
        /// Best effort: the call returns without waiting for the reads, never reports a failed read, and does not change
        /// what later reads return. The spans are used only during the call and are not kept.
        /// </remarks>
        void Prefetch(PrefetchColumns columns, Span<Address> accounts, Span<StorageCell> slots, CancellationToken cancellationToken);

        /// <summary>Starts reading the persisted trie nodes on the path to <paramref name="key"/> at path lengths <paramref name="minLength"/> to <paramref name="maxLength"/>, without waiting for them.</summary>
        /// <param name="address">The storage trie's address hash, or null for the state trie.</param>
        /// <remarks>Best effort, like <see cref="Prefetch"/>; a length past the end of the path reads a key that is absent.</remarks>
        void PrefetchTriePath(Hash256? address, in ValueHash256 key, int minLength, int maxLength) { }

        /// <summary>Whether <see cref="Prefetch"/> reads anything ahead. A wrapper reports what the reader it wraps reports,
        /// so a caller that gets false skips collecting the keys.</summary>
        bool SupportsPrefetch { get; }
    }

    /// <summary>The columns of one block that <see cref="IPrefetchingReader.PlanPrefetch"/> decided to prefetch.</summary>
    [Flags]
    public enum PrefetchColumns
    {
        None = 0,
        Accounts = 1,
        Slots = 2,
        All = Accounts | Slots,
    }

    public interface IWriteBatch : IDisposable
    {
        void SelfDestruct(Address addr);
        void SetAccount(Address addr, Account? account);

        /// <summary>Writes an account that is already in the slim account encoding, as persisted snapshots hold it.</summary>
        /// <remarks>Lets a store that keeps accounts in this encoding write the bytes as they are, without decoding them.</remarks>
        void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp) => SetAccount(addr, AccountDecoder.Slim.Decode(slimRlp));

        void SetStorage(Address addr, in UInt256 slot, in UInt256? value);
        void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp);
        void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp);

        /// <summary>Deletes the state trie node stored at <paramref name="path"/>, and only that node.</summary>
        /// <exception cref="NotSupportedException">The write batch cannot delete a single trie node. This is the default.</exception>
        void DeleteStateTrieNode(in TreePath path) => throw new NotSupportedException();

        /// <summary>Deletes the node stored at <paramref name="path"/> in the storage trie of <paramref name="address"/>, and only that node.</summary>
        /// <exception cref="NotSupportedException">The write batch cannot delete a single trie node. This is the default.</exception>
        void DeleteStorageTrieNode(in ValueHash256 address, in TreePath path) => throw new NotSupportedException();

        /// <summary>
        /// Writes a slot whose value is already the trie-leaf RLP byte string (<c>RLP(stripped)</c>), as produced
        /// during sync. When slot values are RLP-wrapped the bytes are stored verbatim; in raw mode the value is
        /// unwrapped to its stripped bytes.
        /// </summary>
        void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue);
        void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account);

        void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath);
        void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath);

        /// <summary>
        /// Does what <see cref="SelfDestruct"/> does, deleting the storage slots and storage trie nodes, for every
        /// account whose path is within <c>[<paramref name="fromPath"/>, <paramref name="toPath"/>]</c>, except
        /// <paramref name="keptAccount"/> when it is given.
        /// </summary>
        /// <remarks>
        /// Storage is keyed by the first 20 bytes of the account path, so the bounds are compared on those bytes only,
        /// as in <see cref="DeleteAccountRange"/>.
        /// </remarks>
        void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount);

        /// <summary>
        /// Deletes every state trie node whose node and subtree are entirely contained within the value range
        /// <c>[<paramref name="from"/>, <paramref name="to"/>]</c> — i.e. every node at path P for which
        /// <c><paramref name="from"/> &lt;= P.ToLowerBoundPath()</c> and <c>P.ToUpperBoundPath() &lt;= <paramref name="to"/></c>.
        /// A node whose subtree only partially overlaps the range (an ancestor of the range) is left intact.
        /// </summary>
        void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to);

        /// <inheritdoc cref="DeleteStateTrieNodeRange"/>
        /// <remarks>Restricted to the storage trie of the account identified by <paramref name="addressHash"/>.</remarks>
        void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to);

        /// <inheritdoc cref="DeleteStorageTrieNodeRange(in ValueHash256, in ValueHash256, in ValueHash256)"/>
        /// <param name="beforeDelete">Called before removing any matching nodes.</param>
        /// <remarks>
        /// Restricted to the storage trie of the account identified by <paramref name="addressHash"/>. By default
        /// <paramref name="beforeDelete"/> is called first whether or not a node matches.
        /// </remarks>
        void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to, Action? beforeDelete)
        {
            beforeDelete?.Invoke();
            DeleteStorageTrieNodeRange(addressHash, from, to);
        }

        /// <summary>
        /// Whether <see cref="DeleteStorageRange"/> and <see cref="DeleteStorageTrieNodeRange(in ValueHash256, in ValueHash256, in ValueHash256)"/> over the same range would
        /// both find nothing to delete, as seen by the data this batch's range deletes scan. Then no node stored at a path
        /// whose subtree is within the range exists there either.
        /// </summary>
        /// <remarks>
        /// False when the batch cannot tell, the default, so a caller skips only deletes the batch proves are no-ops.
        /// The answer comes from the snapshot the batch's range deletes scan, which the batch takes once, so it does not
        /// change while the batch lives, and keys another batch writes after that snapshot are not seen. The range
        /// deletes miss those keys too; only a blind single-node tombstone would have removed one, and only when that
        /// other batch committed first.
        /// </remarks>
        bool IsStorageRangeEmpty(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) => false;

        /// <summary>Saves the cursor of the HalfPath to flat migration with this batch's writes, or deletes it when <paramref name="cursor"/> is <c>null</c>.</summary>
        void SetMigrationCursor(in MigrationCursor? cursor);

        /// <summary>
        /// Discards this batch: <see cref="IDisposable.Dispose"/> then commits none of its writes and leaves the persisted
        /// state where it was.
        /// </summary>
        /// <remarks>
        /// For a caller whose writes did not complete, such as one unwinding an exception; without it
        /// <see cref="IDisposable.Dispose"/> commits what was written so far. Call it before
        /// <see cref="IDisposable.Dispose"/>; it does not throw, and calling it again does nothing more. The default does
        /// nothing, so a batch that does not override it still commits on dispose. A <see cref="WriteFlags.DisableWAL"/>
        /// batch may be written to the database in parts while it is filled, so only the part not yet written is discarded.
        /// </remarks>
        void Abort() { }
    }

    /// <summary>
    /// Iterator for iterating over flat storage key-value pairs. This is mainly used in verifytrie.
    /// </summary>
    /// <remarks>
    /// <see cref="CurrentValue"/> may point into the underlying store's buffer and is only valid
    /// until the next <see cref="MoveNext"/> or <see cref="IDisposable.Dispose"/> call.
    /// Reading <see cref="CurrentKey"/> or <see cref="CurrentValue"/> before the first
    /// <see cref="MoveNext"/>, or after one returned <c>false</c>, is undefined.
    /// </remarks>
    public interface IFlatIterator : IDisposable
    {
        bool MoveNext();
        ValueHash256 CurrentKey { get; }
        ReadOnlySpan<byte> CurrentValue { get; }
    }

    [DoesNotReturn, StackTraceHidden]
    private static IAtomicPersistenceBatch ThrowAtomicWritesNotSupported() =>
        throw new NotSupportedException("Atomic persistence batches are not supported by this backend.");
}
