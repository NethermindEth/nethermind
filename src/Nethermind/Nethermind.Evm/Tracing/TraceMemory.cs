// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Numerics;
using Nethermind.Core;
using Nethermind.Core.Extensions;

namespace Nethermind.Evm.Tracing;

public readonly struct TraceMemory(ulong size, ReadOnlyMemory<byte> memory)
{
    public ulong Size { get; } = size;
    private readonly ReadOnlyMemory<byte> _memory = memory;

    public string[] ToHexWordList()
    {
        string[] memory = new string[(int)Size / EvmPooledMemory.WordSize + (Size % EvmPooledMemory.WordSize == 0 ? 0 : 1)];
        int traceLocation = 0;

        int i = 0;
        while ((ulong)traceLocation < Size)
        {
            int sizeAvailable = Math.Min(EvmPooledMemory.WordSize, _memory.Length - traceLocation);
            if (sizeAvailable > 0)
            {
                ReadOnlySpan<byte> bytes = _memory.Slice(traceLocation, sizeAvailable).Span;
                memory[i] = bytes.ToHexString();
            }
            else // Memory might not be initialized
            {
                memory[i] = Bytes.Zero32.ToHexString();
            }

            traceLocation += EvmPooledMemory.WordSize;
            i++;
        }

        return memory;
    }

    /// <summary>Returns a copy of the raw memory bytes padded to a whole number of 32-byte words.
    /// Returns an empty array for zero-size memory. The EVM reuses its internal buffer across opcodes, so a copy is required.</summary>
    public byte[] ToRawWordBytes()
    {
        if (Size == 0) return Array.Empty<byte>();
        byte[] raw = new byte[RawWordByteLength];
        int copyLength = Math.Min((int)Size, _memory.Length);
        if (copyLength > 0)
            _memory.Span.Slice(0, copyLength).CopyTo(raw);
        // remainder is zero-initialised by the array constructor
        return raw;
    }

    /// <summary>Length in bytes of <see cref="ToRawWordBytes"/>: <see cref="Size"/> rounded up to whole 32-byte words.</summary>
    public int RawWordByteLength => (int)((Size + EvmPooledMemory.WordSize - 1) / EvmPooledMemory.WordSize) * EvmPooledMemory.WordSize;

    /// <summary>Writes the same bytes as <see cref="ToRawWordBytes"/> into the first <see cref="RawWordByteLength"/> bytes of <paramref name="destination"/>.</summary>
    /// <remarks>The padding is cleared explicitly, so <paramref name="destination"/> can be a reused buffer.</remarks>
    public void CopyRawWordBytesTo(Span<byte> destination)
    {
        int length = RawWordByteLength;
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, length, nameof(destination));
        int copyLength = Math.Min((int)Size, _memory.Length);
        _memory.Span.Slice(0, copyLength).CopyTo(destination);
        destination.Slice(copyLength, length - copyLength).Clear();
    }

    private const int MemoryPadLimit = MemorySizes.MiB;
    public ReadOnlySpan<byte> Slice(int start, int length, bool limit = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start, nameof(start));
        ArgumentOutOfRangeException.ThrowIfNegative(length, nameof(length));

        ReadOnlySpan<byte> span = _memory.Span;

        if (start + length > span.Length)
        {
            if (limit)
            {
                int paddingNeeded = start + length - span.Length;
                if (paddingNeeded > MemoryPadLimit) throw new InvalidOperationException($"reached limit for padding memory slice: {paddingNeeded}");
            }
            return CopyPaddedSlice(start, length);
        }

        return span.Slice(start, length);
    }

    /// <summary>Returns an owned copy, zero-padded past the visible memory.</summary>
    public byte[] CopyPaddedSlice(int start, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0) return [];

        byte[] result = new byte[length];
        int overlap = Math.Min(length, _memory.Length - start);
        if (overlap > 0) _memory.Span.Slice(start, overlap).CopyTo(result);
        return result;
    }

    public BigInteger GetUint(int offset) =>
        offset < 0 || (ulong)(offset + EvmPooledMemory.WordSize) > Size
            ? throw new ArgumentOutOfRangeException(nameof(offset), $"tracer accessed out of bound memory: available {Size}, offset {offset}, size {EvmPooledMemory.WordSize}")
            : new BigInteger(Slice(offset, EvmPooledMemory.WordSize), true, true);
}
