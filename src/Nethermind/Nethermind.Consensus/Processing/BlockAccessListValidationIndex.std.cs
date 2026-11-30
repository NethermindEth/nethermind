// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;

namespace Nethermind.Consensus.Processing;

internal sealed partial class BlockAccessListValidationIndex
{
    // Generated index only: ordinals below this are frozen (declared by the suggested BAL) and live in the
    // pre-sized _hasAccountWords, which concurrent slice writers set atomically; ordinals added during
    // validation live in _extraAccountWords, which only the in-order validator touches.
    private int _sharedAccountBits;
    private ulong[] _extraAccountWords = [];
    private readonly Lock _overflowLock = new();

    private partial ulong[] ExtraAccountWords => _extraAccountWords;

    partial void ShareSuggestedAccounts(AddressIndex addressIndex)
    {
        // Addresses known now are the suggested ones; freezing lets concurrent slice writers look them up while
        // the in-order validator still adds undeclared ones. The shared bitmap covers exactly those ordinals.
        addressIndex.Freeze();
        _sharedAccountBits = addressIndex.Count;
        int sharedWords = WordCount(_sharedAccountBits);
        if (sharedWords != 0) _hasAccountWords = RentBitmap(sharedWords);
    }

    partial void ReturnExtraAccountWords()
    {
        if (_extraAccountWords.Length > 0) PooledArrays.Return(_extraAccountWords);
        _extraAccountWords = [];
    }

    private void RecordIfOverflow(bool added, uint index, Address address)
    {
        if (added) return;
        // Slices are indexed by workers out of order, so keep the lowest index: once the validator reaches index i,
        // every slice up to i has been indexed and any overflow at or below i is recorded.
        lock (_overflowLock)
        {
            if (_generatedOverflow is { } recorded && recorded.Index <= index) return;
            Volatile.Write(ref _generatedOverflow, new GeneratedOverflow(address, index));
        }
    }

    /// <summary>
    /// Indexes <paramref name="slice"/> from the worker that produced it, concurrently with other workers and with
    /// the in-order validator's <see cref="Add(BlockAccessListAtIndex)"/>.
    /// </summary>
    /// <returns>
    /// False, having written nothing, when the slice needs the in-order <see cref="Add(BlockAccessListAtIndex)"/>:
    /// it touches an address the suggested BAL does not declare (only the validator may assign ordinals), carries
    /// storage changes or reads (their accumulators are single-writer), or a change outside its own row.
    /// </returns>
    /// <remarks>
    /// Safe because each transaction slice writes only its own row: per-row lane bookkeeping has a single writer, the
    /// row is sorted here rather than through the shared touched-row list, and account bits are set atomically.
    /// The validator reads the row only after the worker publishes the transaction's gas result.
    /// </remarks>
    public bool TryAddConcurrent(BlockAccessListAtIndex slice)
    {
        if (!_isMutable) throw new InvalidOperationException("Only generated validation indexes can be appended.");
        uint index = slice.Index;
        if (index > _lastIndex) return false;

        foreach (AccountChangesAtIndex accountChanges in slice.AccountChanges)
        {
            if (!_addressIndex.TryGetFrozen(accountChanges.Address, out _)) return false;
            if (accountChanges.StorageChangeCount != 0 || accountChanges.StorageReads.Count != 0) return false;
            if (accountChanges.BalanceChange is { } b && b.Index != index) return false;
            if (accountChanges.NonceChange is { } n && n.Index != index) return false;
            if (accountChanges.CodeChange is { } c && c.Index != index) return false;
        }

        int row = (int)index;
        foreach (AccountChangesAtIndex accountChanges in slice.AccountChanges)
        {
            _addressIndex.TryGetFrozen(accountChanges.Address, out int accountOrdinal);
            SetSharedAccountBit(accountOrdinal);

            if (accountChanges.BalanceChange is { } balance)
                RecordIfOverflow(_lanes.TryAddBalanceUntracked(row, accountOrdinal, balance.Value), index, accountChanges.Address);
            if (accountChanges.NonceChange is { } nonce)
                RecordIfOverflow(_lanes.TryAddNonceUntracked(row, accountOrdinal, nonce.Value), index, accountChanges.Address);
            if (accountChanges.CodeChange is { } code)
                RecordIfOverflow(_lanes.TryAddCodeUntracked(row, accountOrdinal, in code), index, accountChanges.Address);
        }

        _lanes.SortScalarRow(row);
        return true;
    }

    private bool HasAccountOrdinal(int accountOrdinal) =>
        _isMutable && accountOrdinal >= _sharedAccountBits
            ? TestBit(_extraAccountWords, accountOrdinal)
            : TestBit(_hasAccountWords, accountOrdinal);

    /// <summary>Sets an account's bit in the bitmap part shared with concurrent slice writers.</summary>
    /// <remarks>
    /// Atomic on the 32-bit half of the word that holds the bit: 64-bit <see cref="Interlocked.Or(ref ulong, ulong)"/>
    /// does not compile for the RV32 zkVM guests.
    /// </remarks>
    private void SetSharedAccountBit(int accountOrdinal)
    {
        Span<uint> halves = MemoryMarshal.Cast<ulong, uint>(_hasAccountWords.AsSpan());
        ref uint word = ref halves[accountOrdinal >> 5];
        uint mask = 1u << (accountOrdinal & 31);
        if ((Volatile.Read(ref word) & mask) == 0) Interlocked.Or(ref word, mask);
    }

    private void MarkAccount(int accountOrdinal)
    {
        if (accountOrdinal < _sharedAccountBits)
        {
            SetSharedAccountBit(accountOrdinal);
            return;
        }

        int word = accountOrdinal >> WordShift;
        if ((uint)word >= (uint)_extraAccountWords.Length) PooledArrays.Grow(ref _extraAccountWords, word + 1);
        _extraAccountWords[word] |= 1UL << (accountOrdinal & BitMask);
    }

    internal sealed partial class AddressIndex
    {
        // Addresses added after Freeze. Kept apart so _ordinals is never written once frozen and concurrent
        // TryGetFrozen readers need no lock; only the single writer reads or writes this one.
        private Dictionary<AddressAsKey, int>? _added;
        private bool _frozen;

        /// <summary>Stops writes to the current addresses so <see cref="TryGetFrozen"/> may run concurrently.</summary>
        public void Freeze() => _frozen = true;

        public int GetOrAdd(Address address)
        {
            if (!_frozen) return GetOrAdd(_ordinals, address);
            return _ordinals.TryGetValue(address, out int frozenOrdinal)
                ? frozenOrdinal
                : GetOrAdd(_added ??= [with(AddressAsKey.EqualityComparer)], address);
        }

        public bool TryGet(Address address, out int ordinal) =>
            _ordinals.TryGetValue(address, out ordinal) || (_added is not null && _added.TryGetValue(address, out ordinal));

        /// <summary>Looks up an address added before <see cref="Freeze"/>; safe concurrently with <see cref="GetOrAdd(Address)"/>.</summary>
        public bool TryGetFrozen(Address address, out int ordinal) =>
            _ordinals.TryGetValue(address, out ordinal);
    }
}
