// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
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
    // Buffers above this limit (up to MaxHugePooledArrayLength) live in the huge-buffer slots below.
    private const int MaxLargePooledArrayLength = 1 << 22;
    // Buffers above this limit are allocated directly and are never returned to a pool. A 16 MiB buffer holds the memory
    // of a transaction of over 500M gas; without a pool, each frame that grew past 4 MiB allocated its buffer fresh,
    // which the GC zeroes and the kernel faults in page by page, and freed it to the large object heap.
    private const int MaxHugePooledArrayLength = 1 << 24;
    private static readonly System.Buffers.ArrayPool<byte> _largeArrayPool =
        System.Buffers.ArrayPool<byte>.Create(maxArrayLength: MaxLargePooledArrayLength, maxArraysPerBucket: 16);
    // Two slots per size, 8 MiB (0, 1) and 16 MiB (2, 3), shared by all threads: at most 48 MiB retained process-wide.
    // Slots are taken and filled with interlocked exchanges, so a rent can find out without allocating that none is free.
    private const int HugeSlotsPerSize = 2;
    private static readonly byte[]?[] _hugeSlots = new byte[2 * HugeSlotsPerSize][];

    private static int HugeSlotBase(int length) => length > MaxHugePooledArrayLength / 2 ? HugeSlotsPerSize : 0;

    /// <summary>Takes a free huge buffer of exactly <paramref name="length"/> (8 or 16 MiB), or returns null without allocating.</summary>
    private static byte[]? TryTakeHuge(int length)
    {
        int start = HugeSlotBase(length);
        for (int i = start; i < start + HugeSlotsPerSize; i++)
        {
            if (Volatile.Read(ref _hugeSlots[i]) is not null && Interlocked.Exchange(ref _hugeSlots[i], null) is { } array)
                return array;
        }

        return null;
    }

    private static void PutHuge(byte[] array)
    {
        int start = HugeSlotBase(array.Length);
        for (int i = start; i < start + HugeSlotsPerSize; i++)
        {
            if (Interlocked.CompareExchange(ref _hugeSlots[i], array, null) is null)
                return;
        }
    }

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

    /// <summary>
    /// The power-of-two size (512 KiB to 16 MiB) of the memory the last frame on this thread that outgrew the thread cache
    /// actually used, or 0 when that frame used more than 16 MiB; cleared when a rent takes it.
    /// </summary>
    [ThreadStatic] private static int _frameSizeHint;

    static partial void OnFrameReleased(ulong size)
    {
        // Frames that fit the thread cache leave the hint alone, so the small nested frames of a transaction do not
        // erase what its large top frame used; any larger frame replaces it, so the hint follows the last such frame.
        if (size <= MaxThreadCachedArrayLength) return;
        _frameSizeHint = size <= MaxHugePooledArrayLength
            ? ArrayPoolUtilities.GetPowerOfTwoCapacity((int)size)
            : 0;
    }

    static partial void RentForExpectedGrowth(int minLength, ref byte[]? array)
    {
        // Memory that grows past the plainly allocated sizes tends to keep growing, and each doubling on the way copies
        // all of it. When the last frame on this thread that outgrew the thread cache used more, such a frame takes a
        // pooled buffer of that size at once, so a run of similar transactions grows each frame's memory once rather
        // than through every power of two up to it. The huge sizes never allocate for the hint: with no free buffer,
        // growth is as usual. The other sizes rent from the same bounded pools that growth reaches.
        int hint = _frameSizeHint;
        if (hint < minLength) return;

        _frameSizeHint = 0;
        array = hint > MaxLargePooledArrayLength
            ? TryTakeHuge(hint)
            : hint > MaxSharedArrayLength
                ? _largeArrayPool.Rent(hint)
                : SafeArrayPool<byte>.Shared.Rent(hint);
    }

    private static byte[] RentLarge(int minLength, out ulong initializedSize)
    {
        if (minLength > MaxLargePooledArrayLength)
        {
            int length = ArrayPoolUtilities.GetPowerOfTwoCapacity(minLength);
            if (length <= MaxHugePooledArrayLength && TryTakeHuge(length) is { } pooled)
            {
                initializedSize = 0;
                return pooled;
            }

            byte[] fresh = new byte[length];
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
        if (array.Length > MaxHugePooledArrayLength)
        {
            return;
        }

        // Arrays above MaxLargePooledArrayLength come only from RentLarge, which sizes them to a power of two.
        if (array.Length > MaxLargePooledArrayLength)
            PutHuge(array);
        else if (array.Length > MaxSharedArrayLength)
            _largeArrayPool.Return(array);
        else
            SafeArrayPool<byte>.Shared.Return(array);
    }
}
