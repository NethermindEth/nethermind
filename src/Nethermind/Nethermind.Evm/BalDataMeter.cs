// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Int256;

namespace Nethermind.Evm;

/// <summary>
/// Per-transaction EIP-8279 meter of the bytes execution adds to the block access list, and the floor they extend.
/// </summary>
/// <remarks>
/// Every byte is counted before the matching block access list insertion, so an operation that cannot pay for its
/// bytes aborts first. The count is an upper bound: nothing is ever given back, and neither the count nor the sets of
/// metered accounts and slots is rewound when a frame reverts, since the block access list keeps what a reverted frame
/// touched. Instances are reused across transactions through <see cref="Reset"/>; not thread safe.
/// </remarks>
public sealed class BalDataMeter
{
    private readonly HashSet<AddressAsKey> _meteredAddresses = [with(AddressAsKey.EqualityComparer)];
    private HashSet<StorageCell>? _meteredStorageKeys;
    [InlineArray(16)]
    private struct AddressHints
    {
        private Address? _first;
    }

    // Populate hints only on a duplicate. A scan of distinct accounts only touches the set.
    private AddressHints _addressHints;
    private Address? _firstRepeatedAddress;
    // The first storage account uses slot indexes alone for both low and mapping slots.
    private Address? _storageAccount;
    private OptimizedHashSet<StorageSlotKey>? _accountSlots;
    private UInt256 _firstKey;
    private UInt256 _secondKey;
    // The third distinct mapping key moves both inline keys into the set for the rest of the transaction.
    private nuint _keyCount;
    private ulong _smallSlots;

#if !ZK_EVM
    // A bucket stays with its first account for the transaction. Replacing it would lose paid keys.
    private LowSlotAccounts _secondaryAccounts;
#endif
    private ulong _staticFloor;
    private ulong _floorLimit;

    /// <summary>Block access list bytes metered so far.</summary>
    public ulong BalDataBytes { get; private set; }

    /// <summary>The static floor extended by the metered bytes; the transaction's gas used cannot fall below it.</summary>
    public ulong FloorGas => _staticFloor + BalDataBytes * Eip8131Constants.FloorGasPerByte;

    /// <summary>Starts metering a transaction.</summary>
    /// <param name="staticFloor">The floor fixed before execution (EIP-8131 content floor plus the per-authorization term).</param>
    /// <param name="gasLimit">The transaction gas limit.</param>
    /// <returns>This meter.</returns>
    /// <remarks>
    /// The floor binds the execution dimension, which a transaction can use at most EIP-7825's cap of, so the
    /// extended floor is held to that cap as well as to the gas limit.
    /// </remarks>
    public BalDataMeter Reset(ulong staticFloor, ulong gasLimit)
    {
        _staticFloor = staticFloor;
        _floorLimit = Math.Min(gasLimit, Eip7825Constants.DefaultTxGasLimitCap);
        BalDataBytes = 0;
        if (_firstRepeatedAddress is not null) _addressHints = default;
        _firstRepeatedAddress = null;
        _storageAccount = null;
        _accountSlots?.ClearAndTrim();
        _keyCount = 0;
        _smallSlots = 0;
#if !ZK_EVM
        _secondaryAccounts = default;
#endif
        // Trimmed after a large transaction so later resets do not keep walking its buckets.
        _meteredAddresses.ClearAndTrim();
        _meteredStorageKeys?.ClearAndTrim();
        return this;
    }

    /// <summary>Counts <paramref name="bytes"/> about to enter the block access list.</summary>
    /// <returns><see langword="false"/> (out of gas, nothing counted) when the extended floor would exceed the limit.</returns>
    public bool TryMeter(ulong bytes)
    {
        ulong balDataBytes = BalDataBytes + bytes;
        if (_staticFloor + balDataBytes * Eip8131Constants.FloorGasPerByte > _floorLimit) return false;
        BalDataBytes = balDataBytes;
        return true;
    }

    /// <summary>Meters an account's address bytes on the transaction's first access to it.</summary>
    /// <returns><see langword="false"/> when metering the address runs out of gas.</returns>
    /// <remarks>
    /// First access is tracked per transaction, not by the frame's warm set: the block access list keeps an account
    /// touched by a frame that later reverts, and an account pre-warmed by the access list, the transaction itself or
    /// as a precompile still enters it when first touched.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMeterAddress(Address address)
    {
        if (ReferenceEquals(_firstRepeatedAddress, address)) return true;
        if (_firstRepeatedAddress is not null && ReferenceEquals(_addressHints[address.Bytes[Address.Size - 1] & 15], address)) return true;
        if (_meteredAddresses.Add(address))
        {
            if (TryMeter(Eip8279Constants.AddressBytes)) return true;
            _meteredAddresses.Remove(address);
            return false;
        }

        _addressHints[address.Bytes[Address.Size - 1] & 15] = address;
        _firstRepeatedAddress ??= address;
        return true;
    }

    /// <summary>Meters a storage slot's key bytes on the transaction's first access to it.</summary>
    /// <returns><see langword="false"/> when metering the key runs out of gas.</returns>
    /// <remarks>Tracked per transaction like <see cref="TryMeterAddress"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMeterStorageKey(in StorageCell cell)
    {
        Address account = cell.Address;
        ref ulong slots = ref _smallSlots;
        if (!ReferenceEquals(_storageAccount, account) && !IsStorageAccount(account))
        {
#if !ZK_EVM
            if (!cell.Index.IsUint64 || cell.Index.u0 >= 64) return TryMeterOtherSlot(in cell);
            ref LowSlotAccounts.Entry entry = ref _secondaryAccounts.For(account);
            if (entry.Account is null) entry.Account = account;
            else if (entry.Account != account) return TryMeterOtherSlot(in cell);
            slots = ref entry.Slots;
#else
            return TryMeterOtherSlot(in cell);
#endif
        }
        else if (!cell.Index.IsUint64 || cell.Index.u0 >= 64)
        {
            return TryMeterAccountSlot(in cell.Index);
        }

        ulong bit = 1UL << (int)cell.Index.u0;
        if ((slots & bit) != 0) return true;
        if (!TryMeter(Eip8279Constants.StorageKeyBytes)) return false;
        slots |= bit;
        return true;
    }

    private bool IsStorageAccount(Address account) => (_storageAccount ??= account) == account;

    private bool TryMeterAccountSlot(in UInt256 index)
    {
        if (_keyCount <= 2)
        {
            if ((_keyCount >= 1 && _firstKey.Equals(in index)) || (_keyCount == 2 && _secondKey.Equals(in index))) return true;
            if (!TryMeter(Eip8279Constants.StorageKeyBytes)) return false;
            switch (_keyCount++)
            {
                case 0: _firstKey = index; break;
                case 1: _secondKey = index; break;
                default:
                    OptimizedHashSet<StorageSlotKey> overflow = _accountSlots ??= [];
                    overflow.Add(StorageSlotKey.Of(in _firstKey));
                    overflow.Add(StorageSlotKey.Of(in _secondKey));
                    overflow.Add(StorageSlotKey.Of(in index));
                    break;
            }

            return true;
        }

        OptimizedHashSet<StorageSlotKey> slots = _accountSlots!;
        if (!slots.Add(StorageSlotKey.Of(in index))) return true;
        if (TryMeter(Eip8279Constants.StorageKeyBytes)) return true;
        slots.Remove(StorageSlotKey.Of(in index));
        return false;
    }

    private bool TryMeterOtherSlot(in StorageCell cell)
    {
        HashSet<StorageCell> keys = _meteredStorageKeys ??= [with(StorageCell.EqualityComparer)];
        if (!keys.Add(cell)) return true;
        if (TryMeter(Eip8279Constants.StorageKeyBytes)) return true;
        keys.Remove(cell);
        return false;
    }
}
