// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Int256;
using System.Runtime.CompilerServices;
using Nethermind.Core;

namespace Nethermind.Evm;

/// <summary>
/// Cache reusing <see cref="Address"/> instances popped from the EVM stack: the most recent address, then a
/// two-way table so that a pair of hot addresses mapping to the same set can both stay cached.
/// Not thread-safe; owned by a single
/// <see cref="VirtualMachine{TGasPolicy}"/>.
/// </summary>
public sealed class PoppedAddressCache
{
    private const int SetBits = 5;
    private const int TableSize = 2 << SetBits;
    private int _front;
    private uint _nextWay;
    private Table _table;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Address GetOrCreate(ReadOnlySpan<byte> addressBytes)
    {
        if (addressBytes.Length != Address.Size)
            throw new ArgumentException("An address must contain 20 bytes.", nameof(addressBytes));

        return GetOrCreate(
            BinaryPrimitives.ReadUInt64BigEndian(addressBytes[12..]),
            BinaryPrimitives.ReadUInt64BigEndian(addressBytes[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(addressBytes));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Address GetOrCreate(in UInt256 word)
        => GetOrCreate(word.u0, word.u1, word.u2 & uint.MaxValue);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Address GetOrCreate(ulong low, ulong middle, ulong high)
    {
        ref Entry front = ref _table[_front];
        if (front.Matches(low, middle, high)) return front.Address;
        return GetOrCreateBehindFront(low, middle, high);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Address GetOrCreateBehindFront(ulong low, ulong middle, ulong high)
    {
        int set = Slot(low, middle, high);
        int index = set * 2;
        ref Entry slot = ref _table[index];
        if (!slot.Matches(low, middle, high))
        {
            ref Entry other = ref _table[index + 1];
            if (other.Matches(low, middle, high))
            {
                _front = index + 1;
                return other.Address;
            }

            return Insert(set, low, middle, high);
        }

        _front = index;
        return slot.Address;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Address Insert(int set, ulong low, ulong middle, ulong high)
    {
        // One bit per set alternates replacements without moving either entry on a hit.
        int index = (set * 2) + ((int)(_nextWay >> set) & 1);
        _nextWay ^= 1u << set;
        Span<byte> bytes = stackalloc byte[Address.Size];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)high);
        BinaryPrimitives.WriteUInt64BigEndian(bytes[4..], middle);
        BinaryPrimitives.WriteUInt64BigEndian(bytes[12..], low);
        Address address = new(bytes);
        _table[index] = new Entry(address, low, middle, high);
        _front = index;
        return address;
    }

    /// <summary>The table slot of an address: the top bits of a multiplicative hash, so sequential and precompile addresses spread.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Slot(ulong low, ulong middle, ulong high) =>
        (int)(((low ^ (middle * 0xC2B2AE3D27D4EB4FUL) ^ (high << 17)) * 0x9E3779B97F4A7C15UL) >> (64 - SetBits));

    [InlineArray(TableSize)]
    private struct Table
    {
        private Entry _element0;
    }

    private readonly struct Entry(Address address, ulong low, ulong middle, ulong high)
    {
        public readonly Address Address = address;
        private readonly ulong _low = low;
        private readonly ulong _middle = middle;
        private readonly ulong _high = high;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Matches(ulong low, ulong middle, ulong high)
            => _low == low && _middle == middle && _high == high && Address is not null;
    }
}
