// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Evm;

public partial struct EvmPooledMemory
{
    // Above this, a cache miss rents from the shared pool instead of allocating (pow2 sizes from
    // here up are LOH-sized).
    private const int MaxNewAllocLength = 1 << 16;
    private const int MaxSharedArrayLength = 1 << 20;
    // Buffers above this limit are allocated directly and are never returned to a pool.
    private const int MaxLargePooledArrayLength = 1 << 22;
    private static readonly System.Buffers.ArrayPool<byte> _largeArrayPool =
        System.Buffers.ArrayPool<byte>.Create(maxArrayLength: MaxLargePooledArrayLength, maxArraysPerBucket: 16);

    private static readonly TraceMemory EmptyTraceMemory = new(0, default);

    internal static partial bool IsSwizzled => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlyMemory<byte> LoadInitCodeAfterGas(in UInt256 location, in UInt256 length, out byte[]? executionBuffer)
    {
        executionBuffer = null;
        if (length.IsZero) return default;

        Debug.Assert(location.IsUint64);
        Debug.Assert(length.IsUint64);
        PrepareAccessAfterGas(location.u0 + length.u0);
        int offset = TruncateToInt32(location.u0);
        int count = TruncateToInt32(length.u0);
        if (_memory is { } pooled) return new ReadOnlyMemory<byte>(pooled, offset, count);

        executionBuffer = CodeInfo.CreatePaddedCode(GetInlineSpan().Slice(offset, count));
        return new ReadOnlyMemory<byte>(executionBuffer, 0, count);
    }

    /// <summary>
    /// Returns the first of the <paramref name="length"/> bytes at <paramref name="offset"/> when all of them lie inside both
    /// the active and the initialized memory, or a null reference when they do not.
    /// </summary>
    /// <param name="offset">The start, which the caller must keep at most <see cref="uint.MaxValue"/>, as for <see cref="GetActiveInitializedByte"/>.</param>
    /// <param name="length">The length, which the caller must keep at most <see cref="uint.MaxValue"/> as well.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref byte GetActiveInitializedRange(ulong offset, ulong length) => ref GetActiveInitialized(offset, length);

    /// <summary>Loads a growing word within the existing backing. A partially initialized word takes the plain path.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryLoadExpandingWord(ulong offset, ref byte slot, ref ulong gas)
    {
        Debug.Assert(offset <= uint.MaxValue);
        ulong end = offset + WordSize;
        ulong size = Size;
        if (end <= size || (end > _initializedSize && (offset < _initializedSize || end > GetBackingCapacity())))
            return false;

        Debug.Assert(end <= MaxMemorySize);
        ulong newSize = (end + WordSize - 1) & ~(WordSize - 1UL);
        ulong cost = GasCostOf.VeryLow + ExpansionCostInBytes(size, newSize);
        if (gas < cost) return false;

        gas -= cost;
        Size = newSize;
        // A word wholly beyond the old size is zero even if the backing was cleared ahead of the active memory.
        if (offset >= size || offset >= _initializedSize)
            EvmStack.WriteSmallWordToSlot(ref slot, 0);
        else
            EvmStack.WriteReversedWord(ref slot, ref Unsafe.Add(ref GetBackingReference(), (nint)offset));
        return true;
    }

    /// <summary>Copies words in ascending order if the current backing and gas cover the full range.</summary>
    /// <remarks>
    /// Memory grows monotonically to the farther endpoint. Only the source needs clearing,
    /// since the loop writes every destination byte. A later load may read an earlier store.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryCopyWords(ulong source, ulong destination, ulong length, scoped ref ulong gas)
    {
        Debug.Assert(source <= uint.MaxValue && destination <= uint.MaxValue && gas < ulong.MaxValue);
        Debug.Assert(length is > 0 and <= 64 * WordSize && length % WordSize == 0);
        ulong last = Math.Max(source, destination);
        ulong expansion = GetRangeOverwriteCost(last, length);
        if (gas < expansion) return false;

        ulong initialized = _initializedSize;
        gas -= expansion;
        CommitRangeOverwrite(last, length);
        ref byte start = ref GetBackingReference();
        ulong readEnd = source + length;
        if (readEnd > initialized)
            Unsafe.InitBlockUnaligned(ref Unsafe.Add(ref start, (nint)initialized), 0, (uint)(readEnd - initialized));
        ref byte input = ref Unsafe.Add(ref start, (nint)source);
        ref byte output = ref Unsafe.Add(ref start, (nint)destination);
        for (nint offset = 0; offset < (nint)length; offset += WordSize)
            MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref input, offset), WordSize)
                .CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref output, offset), WordSize));
        return true;
    }

    /// <summary>Charges the memory setup and any folded instructions, setting Solidity's free memory pointer to 0x80.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryInitializeFreeMemoryPointer(ref ulong gas, ulong additionalGas)
    {
        const int End = 3 * WordSize;
        if (Size != 0 || _initializedSize is > 0 and < End ||
            _memory is not null || _inlineMemoryManager is not { BackingArray: null } manager)
            return false;

        Debug.Assert(End <= InlineCapacity);
        ref byte start = ref manager.GetReference();
        ulong cost = 3 * GasCostOf.VeryLow + ExpansionCostInBytes(0, End) + additionalGas;
        if (gas < cost) return false;

        gas -= cost;
        if (_initializedSize == 0)
        {
            Unsafe.InitBlockUnaligned(ref start, 0, End - WordSize);
            _initializedSize = End;
        }

        Unsafe.InitBlockUnaligned(ref Unsafe.Add(ref start, End - WordSize), 0, WordSize);
        Unsafe.Add(ref start, End - 1) = 0x80;
        Size = End;
        return true;
    }

    private static byte[] RentLarge(int minLength, out ulong initializedSize)
    {
        if (minLength > MaxLargePooledArrayLength)
        {
            byte[] fresh = new byte[ArrayPoolUtilities.GetPowerOfTwoCapacity(minLength)];
            initializedSize = (ulong)fresh.Length;
            return fresh;
        }

        initializedSize = 0;
        return minLength > MaxSharedArrayLength
            ? _largeArrayPool.Rent(minLength)
            : SafeArrayPool<byte>.Shared.Rent(minLength);
    }

    private static void ReturnLarge(byte[] array)
    {
        if (array.Length > MaxLargePooledArrayLength)
        {
            return;
        }

        if (array.Length > MaxSharedArrayLength)
            _largeArrayPool.Return(array);
        else
            SafeArrayPool<byte>.Shared.Return(array);
    }
}
