// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Common persistence logic for flat state storage. Uses 2 database columns:
/// - State: Account data keyed by truncated address hash (20 bytes)
/// - Storage: Contract storage keyed by split address hash + slot hash (52 bytes)
///
/// For storage, the address hash is split: first 4 bytes as prefix, remaining 16 bytes as suffix.
/// This helps RocksDB's comparator skip bytes during comparison and enables index shortening,
/// reducing memory usage. The tradeoff is that SelfDestruct must verify the 16-byte suffix.
///
/// The <c>fullAddressStorageKey</c> flag switches to the unsplit shape, where the whole address leads the key.
/// That is required whenever the address is not a hash — see <see cref="Nethermind.Db.FlatLayout.PreimageFlat"/>,
/// where a split prefix is attacker-chosen and collapses per-account scans into whole-range scans — and whenever
/// storage trie leaves are rebuilt from per-account scans; see <see cref="FlatTrieLayout.FullAddressStorageKeys"/>.
///
/// <code>
/// ┌─────────────────────────────────────────────────────────────────────────────────────────────────────────────┐
/// │ State Key (Account)                                                                       Total: 20 bytes  │
/// ├─────────────────────────────────────────────────────────────────────────────────────────────────────────────┤
/// │ Bytes 0-19                                                                                                 │
/// │ AddressHash[0..20]                                                                                         │
/// └─────────────────────────────────────────────────────────────────────────────────────────────────────────────┘
///
/// ┌─────────────────────────────────────────────────────────────────────────────────────────────────────────────┐
/// │ Storage Key                                                                               Total: 52 bytes  │
/// ├──────────────────────────┬────────────────────────────────────────┬─────────────────────────────────────────┤
/// │ Bytes 0-3                │ Bytes 4-35                             │ Bytes 36-51                             │
/// │ AddressHash[0..4]        │ SlotHash[0..32]                        │ AddressHash[4..20]                      │
/// └──────────────────────────┴────────────────────────────────────────┴─────────────────────────────────────────┘
/// </code>
/// </summary>
public static class BaseFlatPersistence
{
    internal const int AccountKeyLength = 20;
    internal const int StorageValueSize = 32;

    private const int StoragePrefixPortion = BasePersistence.StoragePrefixPortion;
    private const int StorageSlotKeySize = 32;
    private const int StoragePostfixPortion = 16;
    internal const int StorageKeyLength = StoragePrefixPortion + StorageSlotKeySize + StoragePostfixPortion;

    // Largest RLP encoding of a slot value: a 32-byte string is a 1-byte prefix (0xa0) plus 32 bytes.
    internal const int RlpSlotValueBufferSize = StorageValueSize + 1;

    internal static ReadOnlySpan<byte> EncodeAccountKeyHashed(Span<byte> buffer, in ValueHash256 address)
    {
        address.Bytes[..AccountKeyLength].CopyTo(buffer);
        return buffer[..AccountKeyLength];
    }

    private static ReadOnlySpan<byte> EncodeStorageKey(Span<byte> buffer, in ValueHash256 addrHash, in ValueHash256 slotHash, bool fullAddressStorageKey)
    {
        if (fullAddressStorageKey)
        {
            // <20-byte-address><32-byte-slot>
            addrHash.Bytes[..AccountKeyLength].CopyTo(buffer);
            slotHash.Bytes.CopyTo(buffer[AccountKeyLength..StorageKeyLength]);
        }
        else
        {
            // So we store the key with only a small part of the addr early then put the rest at the end.
            // This helps with rocksdb comparator skipping 16 bytes during comparison, and with index shortening, which reduces
            // memory usage. The downside is that during selfdestruct, it will need to double-check the 16 byte postfix.
            // <4-byte-address><32-byte-slot><16-byte-address>
            addrHash.Bytes[..StoragePrefixPortion].CopyTo(buffer);
            slotHash.Bytes.CopyTo(buffer[StoragePrefixPortion..(StoragePrefixPortion + StorageSlotKeySize)]);
            addrHash.Bytes[StoragePrefixPortion..(StoragePrefixPortion + StoragePostfixPortion)].CopyTo(buffer[(StoragePrefixPortion + StorageSlotKeySize)..StorageKeyLength]);
        }

        return buffer[..StorageKeyLength];
    }

    /// <summary>
    /// Hashed-layout storage key (<c>[4B addrHash | 32B slotHash | 16B addrHash]</c>) — the encoding the history
    /// columns capture and read.
    /// </summary>
    internal static ReadOnlySpan<byte> EncodeStorageKeyHashedWithShortPrefix(Span<byte> buffer, in ValueHash256 addrHash, in ValueHash256 slotHash) =>
        EncodeStorageKey(buffer, addrHash, slotHash, fullAddressStorageKey: false);

    /// <summary>Length of the leading address portion of a storage key, which is also the slot offset.</summary>
    private static int StoragePrefixLength(bool fullAddressStorageKey) =>
        fullAddressStorageKey ? AccountKeyLength : StoragePrefixPortion;

    /// <summary>
    /// The trailing address bytes that a range scan must re-verify, since keys of other addresses sharing the
    /// leading portion fall inside the scanned range. Empty when the whole address leads the key.
    /// </summary>
    private static ReadOnlySpan<byte> StorageAddressSuffix(in ValueHash256 addrHash, bool fullAddressStorageKey) =>
        fullAddressStorageKey ? default : addrHash.Bytes[StoragePrefixPortion..(StoragePrefixPortion + StoragePostfixPortion)];

    internal static UInt256 DecodeSlotValue(ReadOnlySpan<byte> data)
    {
        if (data.Length > StorageValueSize) ThrowInvalidLength();
        return new UInt256(data, isBigEndian: true);

        [DoesNotReturn, StackTraceHidden]
        static void ThrowInvalidLength() => throw new ArgumentException("Slot value cannot exceed 32 bytes", nameof(data));
    }

    /// <summary>
    /// Encodes a storage slot value into <paramref name="buffer"/> exactly as the flat Storage column stores it:
    /// the stripped (leading-zeros-removed) bytes, RLP-wrapped when <paramref name="rlpWrapSlots"/> is set.
    /// <paramref name="buffer"/> must be at least <see cref="RlpSlotValueBufferSize"/> bytes. Returns the number
    /// of bytes written. Shared so callers (flat writes and the history changeset) produce byte-identical values.
    /// </summary>
    [SkipLocalsInit]
    internal static int EncodeSlotValue(in UInt256 slot, bool rlpWrapSlots, Span<byte> buffer)
    {
        Unsafe.SkipInit(out EvmWord word);
        ReadOnlySpan<byte> withoutLeadingZeros = slot.ToMinimalBigEndian(ref word);
        if (!rlpWrapSlots)
        {
            withoutLeadingZeros.CopyTo(buffer);
            return withoutLeadingZeros.Length;
        }

        return Rlp.Encode(withoutLeadingZeros, buffer);
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowSlotValueTooLong(int length, bool rlpWrapSlots) =>
        throw new InvalidConfigurationException(
            $"Flat DB storage slot value is {length} bytes, exceeding the {StorageValueSize}-byte maximum " +
            $"(rlpWrapSlots={rlpWrapSlots}). The slot-encoding metadata is likely missing or mismatched " +
            $"(RLP-wrapped values read as raw). Re-sync the flat DB to recover.", -1);

    public readonly struct Reader(
        ISortedKeyValueStore state,
        ISortedKeyValueStore storage,
        bool isPreimageMode = false,
        bool rlpWrapSlots = false,
        bool fullAddressStorageKey = false
    ) : BasePersistence.IHashedFlatReader
    {
        // One native batch per this many keys keeps the key scratch on the stack.
        private const int PrefetchBatchSize = 64;

        public bool IsPreimageMode => isPreimageMode;

        /// <summary>True when a store reads ahead; preimage keys are not hashed, so the hashed prefetch keys do not apply.</summary>
        public bool SupportsPrefetch => !isPreimageMode && (state is IReadPrefetcher || storage is IReadPrefetcher);

        [SkipLocalsInit]
        public bool IsAccountCached(in ValueHash256 account) =>
            state is not IReadPrefetcher prefetcher || prefetcher.IsCached(EncodeAccountKeyHashed(stackalloc byte[AccountKeyLength], account));

        [SkipLocalsInit]
        public bool IsSlotCached(in ValueHash256 account, in ValueHash256 slot) =>
            storage is not IReadPrefetcher prefetcher || prefetcher.IsCached(EncodeStorageKey(stackalloc byte[StorageKeyLength], account, slot, fullAddressStorageKey));

        [SkipLocalsInit]
        public void Prefetch<TKeys>(ref TKeys keys, CancellationToken cancellationToken) where TKeys : struct, BasePersistence.IHashedPrefetchKeys, allows ref struct
        {
            int accounts = keys.AccountCount;
            if (accounts != 0 && state is IReadPrefetcher accountPrefetcher)
            {
                Span<byte> batch = stackalloc byte[PrefetchBatchSize * AccountKeyLength];
                for (int start = 0; start < accounts; start += PrefetchBatchSize)
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    int count = Math.Min(PrefetchBatchSize, accounts - start);
                    for (int i = 0; i < count; i++)
                    {
                        keys.GetAccount(start + i, out ValueHash256 account);
                        EncodeAccountKeyHashed(batch.Slice(i * AccountKeyLength, AccountKeyLength), account);
                    }
                    accountPrefetcher.Prefetch(batch[..(count * AccountKeyLength)], AccountKeyLength);
                }
            }

            int slots = keys.SlotCount;
            if (slots != 0 && storage is IReadPrefetcher storagePrefetcher)
            {
                Span<byte> batch = stackalloc byte[PrefetchBatchSize * StorageKeyLength];
                for (int start = 0; start < slots; start += PrefetchBatchSize)
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    int count = Math.Min(PrefetchBatchSize, slots - start);
                    for (int i = 0; i < count; i++)
                    {
                        keys.GetSlot(start + i, out ValueHash256 account, out ValueHash256 slot);
                        EncodeStorageKey(batch.Slice(i * StorageKeyLength, StorageKeyLength), account, slot, fullAddressStorageKey);
                    }
                    storagePrefetcher.Prefetch(batch[..(count * StorageKeyLength)], StorageKeyLength);
                }
            }
        }

        [SkipLocalsInit]
        public int GetAccount(in ValueHash256 address, Span<byte> outBuffer)
        {
            ReadOnlySpan<byte> key = EncodeAccountKeyHashed(stackalloc byte[AccountKeyLength], address);
            return state.Get(key, outBuffer);
        }

        [SkipLocalsInit]
        public bool TryGetStorage(in ValueHash256 address, in ValueHash256 slot, ref UInt256 outValue)
        {
            ReadOnlySpan<byte> storageKey = EncodeStorageKey(stackalloc byte[StorageKeyLength], address, slot, fullAddressStorageKey);

            Span<byte> buffer = stackalloc byte[RlpSlotValueBufferSize];
            int resultSize = GetStorageBuffer(storageKey, buffer);
            if (resultSize == 0) return false;

            ReadOnlySpan<byte> value = buffer[..resultSize];
            if (rlpWrapSlots)
            {
                RlpReader ctx = new(value);
                value = ctx.DecodeByteArraySpan<OffFlag>();
            }

            if (value.Length > StorageValueSize) ThrowSlotValueTooLong(value.Length, rlpWrapSlots);
            outValue = new UInt256(value, isBigEndian: true);

            return true;
        }

        private int GetStorageBuffer(ReadOnlySpan<byte> key, Span<byte> outBuffer) => storage.Get(key, outBuffer);

        public IPersistence.IFlatIterator CreateAccountIterator(in ValueHash256 startKey, in ValueHash256 endKey)
        {
            // Need to copy to arrays since spans from Value.Bytes might not survive the call
            byte[] start = new byte[AccountKeyLength];
            startKey.Bytes[..AccountKeyLength].CopyTo(start);

            // An account key is the first 20 bytes of a 32-byte path. An end whose last 12 bytes are not zero, such as
            // ValueKeccak.MaxValue, is above the key made of its own first 20 bytes, so that key stays in the range.
            bool keepsEndPrefix = endKey.Bytes[AccountKeyLength..].ContainsAnyExcept((byte)0);
            byte[] end = new byte[keepsEndPrefix ? AccountKeyLength + 1 : AccountKeyLength];
            endKey.Bytes[..AccountKeyLength].CopyTo(end);

            return new AccountIterator(state.GetViewBetween(start, end));
        }

        [SkipLocalsInit]
        public IPersistence.IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey)
        {
            // Storage key layout: <4-byte-addr><32-byte-slot><16-byte-addr>
            // We need to iterate all keys with the same 4-byte prefix and 16-byte suffix
            // With the full address leading instead, the range holds only this account's slots, so there is no
            // suffix left to re-check and the scan no longer walks addresses that merely share a prefix.
            Span<byte> firstKey = stackalloc byte[StorageKeyLength];
            Span<byte> lastKey = stackalloc byte[StorageKeyLength + 1];
            EncodeStorageKey(firstKey, accountKey, startSlotKey, fullAddressStorageKey);
            EncodeStorageKey(lastKey[..StorageKeyLength], accountKey, endSlotKey, fullAddressStorageKey);
            lastKey[StorageKeyLength] = 0; // Exclusive upper bound

            return new StorageIterator(
                storage.GetViewBetween(firstKey, lastKey),
                StorageAddressSuffix(accountKey, fullAddressStorageKey).ToArray(),
                StoragePrefixLength(fullAddressStorageKey),
                rlpWrapSlots);
        }

        [SkipLocalsInit]
        public IPersistence.IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey, ref ISortedView? reusable)
        {
            Span<byte> firstKey = stackalloc byte[StorageKeyLength];
            Span<byte> lastKey = stackalloc byte[StorageKeyLength + 1];
            EncodeStorageKey(firstKey, accountKey, startSlotKey, fullAddressStorageKey);
            EncodeStorageKey(lastKey[..StorageKeyLength], accountKey, endSlotKey, fullAddressStorageKey);
            lastKey[StorageKeyLength] = 0; // Exclusive upper bound

            if (reusable is not IRebindableSortedView rebindable || !rebindable.TryResetBounds(firstKey, lastKey))
            {
                reusable?.Dispose();
                reusable = storage.GetViewBetween(firstKey, lastKey, ReadFlags.HintRepeatedReads);
            }

            return new StorageIterator(
                reusable,
                StorageAddressSuffix(accountKey, fullAddressStorageKey).ToArray(),
                StoragePrefixLength(fullAddressStorageKey),
                rlpWrapSlots,
                ownsView: false);
        }
    }

    public struct AccountIterator(ISortedView view) : IPersistence.IFlatIterator
    {
        private ValueHash256 _currentKey = default;

        public bool MoveNext()
        {
            if (!view.MoveNext()) return false;

            // Account keys are 20 bytes (truncated hash)
            if (view.CurrentKey.Length != AccountKeyLength) return MoveNext();

            // Build 32-byte ValueHash256 from 20-byte key (zero-padded)
            _currentKey = ValueKeccak.Zero;
            view.CurrentKey.CopyTo(_currentKey.BytesAsSpan);
            return true;
        }

        public ValueHash256 CurrentKey => _currentKey;

        // Not copied: valid only until the next MoveNext, per IFlatIterator contract.
        public ReadOnlySpan<byte> CurrentValue => view.CurrentValue;

        public void Dispose() => view.Dispose();
    }

    public struct StorageIterator(ISortedView view, byte[] addressSuffix, int slotOffset, bool rlpWrapSlots, bool ownsView = true) : IPersistence.IFlatIterator
    {
        // 16-byte suffix to match
        private ValueHash256 _currentKey = default;

        public bool MoveNext()
        {
            while (view.MoveNext())
            {
                // Storage keys are 52 bytes: <4-byte-addr><32-byte-slot><16-byte-addr>
                if (view.CurrentKey.Length != StorageKeyLength) continue;

                // Verify the 16-byte address suffix matches
                if (!Bytes.AreEqual(view.CurrentKey[(slotOffset + StorageSlotKeySize)..], addressSuffix))
                    continue;

                // Extract the 32-byte slot hash from the middle of the key
                _currentKey = new ValueHash256(view.CurrentKey.Slice(slotOffset, StorageSlotKeySize));
                ReadOnlySpan<byte> slotValue = DecodeCurrentValue();
                // Mirror TryGetStorage: a slot value over 32 bytes means the encoding is mismatched (e.g. a
                // marker-less DB read as raw). Fail loudly here too, rather than handing snap-sync healing a
                // bad value that would build wrong trie nodes.
                if (slotValue.Length > StorageValueSize) ThrowSlotValueTooLong(slotValue.Length, rlpWrapSlots);
                return true;
            }
            return false;
        }

        public ValueHash256 CurrentKey => _currentKey;

        // Re-derived per access instead of copied per slot; valid only until the next MoveNext,
        // per IFlatIterator contract.
        public ReadOnlySpan<byte> CurrentValue => DecodeCurrentValue();

        private readonly ReadOnlySpan<byte> DecodeCurrentValue() =>
            rlpWrapSlots
                ? new RlpReader(view.CurrentValue).ReadBytes<OffFlag>()
                : view.CurrentValue;

        public void Dispose()
        {
            if (ownsView) view.Dispose();
        }
    }

    public struct WriteBatch(
        ISortedKeyValueStore stateSnap,
        ISortedKeyValueStore storageSnap,
        IWriteBatch state,
        IWriteBatch storage,
        WriteFlags flags,
        bool rlpWrapSlots = false,
        bool fullAddressStorageKey = false
    ) : BasePersistence.IHashedFlatWriteBatch
    {
        [SkipLocalsInit]
        public void SelfDestruct(in ValueHash256 accountPath)
        {
            Span<byte> firstKey = stackalloc byte[StoragePrefixLength(fullAddressStorageKey)];
            Span<byte> lastKey = stackalloc byte[StorageKeyLength + 1];
            BasePersistence.CreateStorageRange(accountPath.Bytes, firstKey, lastKey, StoragePrefixLength(fullAddressStorageKey));
            BasePersistence.DeleteMatchingKeys(storageSnap, storage, firstKey, lastKey,
                StoragePrefixLength(fullAddressStorageKey) + StorageSlotKeySize, StorageAddressSuffix(accountPath, fullAddressStorageKey), flags);
        }

        [SkipLocalsInit]
        public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount)
        {
            int prefixLength = StoragePrefixLength(fullAddressStorageKey);
            Span<byte> lastKey = stackalloc byte[StorageKeyLength + 1];
            toPath.Bytes[..prefixLength].CopyTo(lastKey);
            lastKey[prefixLength..].Fill(0xff);
            BasePersistence.DeleteKeysOfAccountRange(storageSnap, storage, fromPath.Bytes[..prefixLength], lastKey,
                StorageKeyLength, prefixOffset: 0, prefixLength, suffixOffset: prefixLength + StorageSlotKeySize,
                fromPath.Bytes[..AccountKeyLength], toPath.Bytes[..AccountKeyLength],
                keptAccount is { } kept ? kept.Bytes[..AccountKeyLength] : default, flags);
        }

        public void RemoveAccount(in ValueHash256 addrHash)
        {
            ReadOnlySpan<byte> key = addrHash.Bytes[..AccountKeyLength];
            state.Remove(key);
        }

        [SkipLocalsInit]
        public void SetStorage(in ValueHash256 addrHash, in ValueHash256 slotHash, in UInt256? slot)
        {
            ReadOnlySpan<byte> theKey = EncodeStorageKey(stackalloc byte[StorageKeyLength], addrHash, slotHash, fullAddressStorageKey);

            if (slot.HasValue)
            {
                Span<byte> valueBuffer = stackalloc byte[RlpSlotValueBufferSize];
                int written = EncodeSlotValue(slot.Value, rlpWrapSlots, valueBuffer);
                storage.PutSpan(theKey, valueBuffer[..written], flags);
            }
            else
            {
                storage.Remove(theKey);
            }
        }

        [SkipLocalsInit]
        public void SetStorageEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue)
        {
            // The input is the trie leaf value, i.e. RLP(stripped), which is byte-identical to our on-disk format
            // only when wrapping is on. In raw mode there is no verbatim shortcut, so this path is unsupported.
            if (!rlpWrapSlots) throw new NotSupportedException("Encoded slot writes require RLP slot wrapping");

            ReadOnlySpan<byte> theKey = EncodeStorageKey(stackalloc byte[StorageKeyLength], addrHash, slotHash, fullAddressStorageKey);

            // The bytes are stored verbatim — no decode + re-encode round-trip. The single DecodeByteArraySpan
            // call validates canonical form and bounds the item exactly (trimming any trailing bytes).
            RlpReader ctx = new(rlpValue);
            ctx.DecodeByteArraySpan();
            storage.PutSpan(theKey, rlpValue[..ctx.BytesRead], flags);
        }

        public void SetAccount(in ValueHash256 addrHash, ReadOnlySpan<byte> account)
        {
            ReadOnlySpan<byte> key = addrHash.Bytes[..AccountKeyLength];
            state.PutSpan(key, account, flags);
        }

        [SkipLocalsInit]
        public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath)
        {
            Span<byte> firstKey = stackalloc byte[AccountKeyLength];
            Span<byte> lastKey = stackalloc byte[AccountKeyLength + 1]; // +1 for exclusive upper bound
            fromPath.Bytes[..AccountKeyLength].CopyTo(firstKey);
            toPath.Bytes[..AccountKeyLength].CopyTo(lastKey);
            lastKey[AccountKeyLength] = 0;
            BasePersistence.DeleteMatchingKeys(stateSnap, state, firstKey, lastKey, AccountKeyLength, flags);
        }

        public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) =>
            ScanStorageRange(addressHash, fromPath, toPath, storage);

        /// <inheritdoc cref="BasePersistence.IHashedFlatWriteBatch.IsStorageRangeEmpty"/>
        public bool IsStorageRangeEmpty(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) =>
            !ScanStorageRange(addressHash, fromPath, toPath, batch: null);

        /// <param name="batch">Where the deletes go; null only probes.</param>
        /// <returns>Whether a slot in the range was found.</returns>
        [SkipLocalsInit]
        private bool ScanStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath, IWriteBatch? batch)
        {
            Span<byte> firstKey = stackalloc byte[StorageKeyLength];
            Span<byte> lastKey = stackalloc byte[StorageKeyLength + 1];
            EncodeStorageKey(firstKey, addressHash, fromPath, fullAddressStorageKey);
            EncodeStorageKey(lastKey[..StorageKeyLength], addressHash, toPath, fullAddressStorageKey);
            lastKey[StorageKeyLength] = 0;
            return BasePersistence.DeleteMatchingKeys(storageSnap, batch, firstKey, lastKey,
                StoragePrefixLength(fullAddressStorageKey) + StorageSlotKeySize, StorageAddressSuffix(addressHash, fullAddressStorageKey), flags);
        }
    }
}
