// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// Reads ABI words at absolute positions with the rules of the upstream decoder (alloy-sol-types, not strict): dynamic
/// data is found through its offset, bytes padding and trailing data are not read, and a value word is truncated to its
/// type. With <c>validate</c>, a value word whose unused bits are not clean is rejected, as upstream
/// <c>abi_decode_validate</c> does. Every element and every byte decoded is charged to the upstream memory limit, so
/// offsets that alias one tail cannot drive an unbounded decode. With <c>canonical</c>, the limit is twice the data
/// length: a canonical encoding holds every element it decodes, so only aliased offsets exceed it, and the decode stops
/// before it allocates more than the data.
/// </summary>
internal ref struct AbiReader(ReadOnlySpan<byte> data, bool validate = false, bool canonical = false)
{
    private const int Word = AbiWord.Size;
    private const int OffsetBytes = sizeof(ulong);
    private const long MemoryLimit = 1L << 30;

    private readonly ReadOnlySpan<byte> _data = data;
    private readonly bool _validate = validate;
    private readonly long _memoryLimit = canonical ? Math.Min(MemoryLimit, 2L * data.Length) : MemoryLimit;
    private long _memoryUsed;

    public readonly int Length => _data.Length;

    public readonly ValueHash256 ReadHash(int position) => new(WordAt(position));

    public readonly ulong ReadUInt64(int position) => ReadUnsigned(position, sizeof(ulong), "uint64");

    public readonly ushort ReadUInt16(int position) => (ushort)ReadUnsigned(position, sizeof(ushort), "uint16");

    public readonly bool ReadBool(int position)
    {
        ReadOnlySpan<byte> word = WordAt(position);
        if (_validate && (word[Word - 1] > 1 || !word[..(Word - 1)].IsZero()))
        {
            throw new EezAbiException($"Invalid bool at {position}.");
        }

        return !word.IsZero();
    }

    public readonly Address ReadAddress(int position)
    {
        ReadOnlySpan<byte> word = WordAt(position);
        EnsureClean(word[..(Word - Address.Size)], 0x00, position, "address");
        return new Address(word[(Word - Address.Size)..]);
    }

    public readonly UInt256 ReadUInt256(int position) => new(WordAt(position), isBigEndian: true);

    /// <summary>Reads an <c>int192</c>: its low 24 bytes, sign-extended from bit 191.</summary>
    public readonly Int256.Int256 ReadInt192(int position)
    {
        ReadOnlySpan<byte> word = WordAt(position);
        byte extension = (word[Word - 24] & 0x80) == 0 ? (byte)0x00 : (byte)0xff;
        EnsureClean(word[..(Word - 24)], extension, position, "int192");
        Span<byte> extended = stackalloc byte[Word];
        extended[..(Word - 24)].Fill(extension);
        word[(Word - 24)..].CopyTo(extended[(Word - 24)..]);
        return new Int256.Int256(new UInt256(extended, isBigEndian: true));
    }

    public readonly int ReadOffset(int position, int tupleStart)
    {
        int offset = ReadSize(position);
        return offset <= _data.Length - tupleStart
            ? tupleStart + offset
            : throw new EezAbiException($"Offset {offset} at {position} points past the data.");
    }

    public int ReadCount(int position, int minWords, int tokenSize)
    {
        int count = ReadSize(position);
        if ((long)count * minWords > (_data.Length - position - Word) / Word)
        {
            throw new EezAbiException($"Count {count} at {position} exceeds the data.");
        }

        Reserve((long)count * tokenSize, position);
        return count;
    }

    public byte[] ReadBytes(int position)
    {
        int length = ReadSize(position);
        EnsureAvailable(position + Word, length);
        Reserve(length, position);
        return _data.Slice(position + Word, length).ToArray();
    }

    /// <summary>Checks that the offset at <paramref name="position"/>, relative to <paramref name="tupleStart"/>, is <paramref name="tail"/>.</summary>
    public readonly void ExpectOffset(int position, int tupleStart, int tail)
    {
        if (ReadSize(position) != tail - tupleStart)
        {
            throw new EezAbiException($"Non-canonical offset at {position}: expected {tail - tupleStart}.");
        }
    }

    public readonly byte[] ReadPaddedBytes(int position, out int size)
    {
        int length = ReadSize(position);
        int padded = AbiWord.PaddedLength(length);
        int start = position + Word;
        EnsureAvailable(start, padded);
        if (!_data.Slice(start + length, padded - length).IsZero())
        {
            throw new EezAbiException($"Non-canonical bytes padding at {start + length}.");
        }

        size = Word + padded;
        return _data.Slice(start, length).ToArray();
    }

    /// <summary>Reads an element count or byte length, bounded by the data so it cannot drive a large allocation.</summary>
    private readonly int ReadSize(int position)
    {
        ReadOnlySpan<byte> word = WordAt(position);
        if (!word[..(Word - OffsetBytes)].IsZero())
        {
            throw new EezAbiException($"Invalid offset or length at {position}.");
        }

        ulong value = BinaryPrimitives.ReadUInt64BigEndian(word[(Word - OffsetBytes)..]);
        return value <= (ulong)_data.Length
            ? (int)value
            : throw new EezAbiException($"Length {value} at {position} exceeds the data.");
    }

    private readonly ulong ReadUnsigned(int position, int size, string type)
    {
        ReadOnlySpan<byte> word = WordAt(position);
        EnsureClean(word[..(Word - size)], 0x00, position, type);
        ulong value = 0;
        foreach (byte b in word[(Word - size)..])
        {
            value = (value << 8) | b;
        }

        return value;
    }

    private void Reserve(long bytes, int position)
    {
        _memoryUsed += bytes;
        if (_memoryUsed > _memoryLimit)
        {
            throw new EezAbiException($"Decoding at {position} exceeds the memory limit of {_memoryLimit} bytes.");
        }
    }

    private readonly ReadOnlySpan<byte> WordAt(int position)
    {
        EnsureAvailable(position, Word);
        return _data.Slice(position, Word);
    }

    private readonly void EnsureAvailable(int position, long length)
    {
        if (position < 0 || length < 0 || (long)position + length > _data.Length)
        {
            throw new EezAbiException($"ABI data ends before {(long)position + length}.");
        }
    }

    private readonly void EnsureClean(ReadOnlySpan<byte> unused, byte extension, int position, string type)
    {
        if (_validate && unused.IndexOfAnyExcept(extension) >= 0)
        {
            throw new EezAbiException($"Invalid {type} at {position}.");
        }
    }
}
