// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Evm;

using HalfWord = Vector128<byte>;

[StructLayout(LayoutKind.Auto)]
public ref partial struct EvmStack
{
    public const int RegisterLength = 1;
    public const int MaxStackSize = 1025;
    /// <summary>EIP-7979: the most return addresses a frame's return stack may hold.</summary>
    public const int ReturnStackLimit = 1024;
    public const int WordSize = 32;
    public const int AddressSize = 20;

    public EvmStack(int head, ITxTracer? txTracer, ref byte stack, scoped in ReadOnlySpan<byte> codeSpan, CodeInfo? codeInfo)
    {
        Head = head;
        _tracer = txTracer;
        _codeInfo = codeInfo;
        _stack = ref stack;
        Code = ref MemoryMarshal.GetReference(codeSpan);
        CodeLength = codeSpan.Length;
        InitializeJumpDestinations();
    }

    public EvmStack(int head, ref byte stack, scoped in ReadOnlySpan<byte> codeSpan, CodeInfo? codeInfo)
    {
        Head = head;
        _tracer = null;
        _codeInfo = codeInfo;
        _stack = ref stack;
        Code = ref MemoryMarshal.GetReference(codeSpan);
        CodeLength = codeSpan.Length;
        InitializeJumpDestinations();
    }

    /// <summary>The view <see cref="ViewFrom"/> returns.</summary>
    private EvmStack(scoped in EvmStack origin, ref byte headSlot)
    {
        this = origin;
#if DEBUG
        // A debug build keeps the bottom, so the depth assertions of the unchecked accessors still test the real depth.
        Head = origin.WordsBelow(ref headSlot);
#else
        _stack = ref headSlot;
        Head = 0;
#endif
    }

    // Null for stacks whose compile-time tracing flag eliminates every tracer read, and for traced stacks whose
    // tracers read the stack only from instruction snapshots.
    private readonly ITxTracer? _tracer;
    /// <summary>Whether a traced run reports stack pushes.</summary>
    [MemberNotNullWhen(true, nameof(_tracer))]
    internal readonly bool TracesPushes => _tracer is not null;
    private readonly ref byte _stack;
    internal readonly ref byte Code;
    /// <summary>The index of the next free stack slot.</summary>
    /// <remarks>
    /// Native width for the same reason as <see cref="CodeLength"/>, and more so: this is read and
    /// written by every push and pop, and the zkEVM guest bills a 4-byte read-modify-write at roughly
    /// ten times an aligned one. It occupies padding the struct already had, so nothing grows.
    /// Every accessor keeps the index at this width. A cast to <see cref="uint"/> puts the narrow
    /// access back.
    /// </remarks>
    public nint Head;
    /// <summary>The length of <see cref="Code"/>.</summary>
    /// <remarks>
    /// Native width rather than <see cref="int"/>: the dispatch tests the program counter against it on
    /// every opcode, and the zkEVM guest bills a 4-byte read as an unaligned access, roughly eight times
    /// the cost of an aligned one. Every consumer already widens it to <see cref="nint"/> to combine it
    /// with a program counter.
    /// </remarks>
    internal readonly nint CodeLength;
    /// <summary>The first byte of the frame's input data, set by <see cref="HoistInputData"/>.</summary>
    /// <remarks>Empty until hoisted: a stack built for execution must call <see cref="HoistInputData"/>, or calldata reads return zeros.</remarks>
    internal ref readonly byte InputData;
    /// <summary>The length of <see cref="InputData"/>; native width for the same reason as <see cref="CodeLength"/>.</summary>
    internal nint InputDataLength;
    private readonly CodeInfo? _codeInfo;

    /// <summary>The first byte of the stack's slots; slot <c>i</c> from the bottom is at byte <c>i * WordSize</c>, in the <see cref="UInt256"/> limb layout.</summary>
    /// <remarks>For frame code runners, which read and write stack words in place below <see cref="Head"/>.</remarks>
    [Experimental("NMEVM0001")]
    public readonly ref byte StackBase => ref _stack;

    /// <summary>The slot <paramref name="index"/> words from the bottom, for dispatch that holds the head outside <see cref="Head"/>.</summary>
    /// <remarks>
    /// Unchecked: the caller must have established <c>0 &lt;= index &lt; MaxStackSize</c>, which keeps the address
    /// inside the stack's buffer. The index goes through <see langword="nuint"/> so it needs no sign extension.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly ref byte SlotUnchecked(nint index) => ref Unsafe.Add(ref _stack, (nint)((nuint)index * WordSize));

    /// <summary>The next free slot: the one <see cref="Head"/> indexes.</summary>
    /// <remarks>At most one past the last word the stack can hold, which the buffer's spare word still covers.</remarks>
    internal readonly ref byte HeadSlot
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref SlotUnchecked(Head);
    }

    /// <summary>The bytes of the stack below <paramref name="slot"/>, which must be one of its slots or <see cref="HeadSlot"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly nint BytesBelow(ref byte slot) => Unsafe.ByteOffset(ref _stack, ref slot);

    /// <summary>The words of the stack below <paramref name="slot"/>: the <see cref="Head"/> of a stack whose <see cref="HeadSlot"/> it is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly nint WordsBelow(ref byte slot) => BytesBelow(ref slot) >> 5;

    /// <summary>
    /// A copy of this stack that counts its words from <paramref name="headSlot"/>, for dispatch that holds the head as
    /// the address of the next free slot rather than in <see cref="Head"/>.
    /// </summary>
    /// <remarks>
    /// The copy's bottom is <paramref name="headSlot"/> and its <see cref="Head"/> zero, so every accessor that
    /// addresses a slot from the head, as all the pushes, pops, peeks, DUPs and SWAPs do, addresses it at a constant
    /// offset from <paramref name="headSlot"/> with no load of the bottom and no scaling of an index. After the
    /// accessors have run, the copy's <see cref="HeadSlot"/> is the stack's new next free slot.
    /// <para>
    /// The copy knows no depth: its <see cref="Head"/> is negative below <paramref name="headSlot"/>. It is only for
    /// accessors that leave the depth to the caller, which must have established the words they read and the room
    /// they write, and it must not be handed to a tracer.
    /// </para>
    /// </remarks>
    /// <param name="headSlot">A slot of this stack, or its <see cref="HeadSlot"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly EvmStack ViewFrom(scoped ref byte headSlot) =>
        // Safety: headSlot lies in this stack's buffer, which this stack already references, so the copy may hold it
        // for as long as this stack holds its bottom; the compiler sees only an argument of unknown lifetime.
        new(in this, ref Unsafe.AsRef(in headSlot));

    /// <summary>The <see cref="HeadSlot"/> of a copy <see cref="ViewFrom"/> returned, worked out from the slot it was taken at.</summary>
    /// <remarks>
    /// The copy's head counts from that slot, so the slot moved by the head is the head slot. A caller that still
    /// holds the slot keeps it as its one base this way: the copy's own bottom, though the same address, is a second
    /// value to the JIT and takes a second register for as long as both are needed.
    /// </remarks>
    /// <param name="viewedSlot">The slot this copy was taken at.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly ref byte HeadSlotFrom(ref byte viewedSlot) =>
#if DEBUG
        ref HeadSlot;
#else
        ref Unsafe.Add(ref viewedSlot, Head * WordSize);
#endif

    /// <summary>The first byte of the frame's input data, valid for the <see cref="InputDataSize"/> bytes after it.</summary>
    /// <remarks>For frame code runners; set once the stack is ready to execute.</remarks>
    [Experimental("NMEVM0001")]
    public readonly ref readonly byte InputDataStart => ref InputData;

    /// <summary>The length of the frame's input data in bytes.</summary>
    [Experimental("NMEVM0001")]
    public readonly nint InputDataSize => InputDataLength;
    private long[]? _jumpDestinations;

    /// <summary>Records the frame's input data so CALLDATALOAD and CALLDATACOPY skip resolving it on every opcode.</summary>
    /// <remarks>
    /// The input is the transaction data or a view over the caller's memory. The caller does not run while this
    /// frame does, so that range is neither written nor freed; pinning the view may spill the caller's inline
    /// tier to an identical copy, leaving this reference valid. The stack is rebuilt, and the input hoisted
    /// again, whenever the frame resumes.
    /// </remarks>
    internal void HoistInputData(ReadOnlySpan<byte> inputData)
    {
        InputData = ref MemoryMarshal.GetReference(inputData);
        InputDataLength = inputData.Length;
    }

    /// <summary>Resolves the jump-destination bitmap when the stack is built, where the build flavour wants it.</summary>
    partial void InitializeJumpDestinations();

    /// <summary>Validates jumps against the EIP-7979 bitmap, where a <c>CALLDEST</c> is also a jump destination.</summary>
    /// <remarks>Chosen once per frame, so JUMP and JUMPI keep their single bit test.</remarks>
    internal void UseCallDestinations()
    {
        if (CodeLength != 0 && _codeInfo is not null)
        {
            _jumpDestinations = _codeInfo.JumpAndCallDestinationBitmap;
            OnJumpDestinationsReplaced();
        }
    }

    /// <summary>Lets the build flavour follow a bitmap <see cref="UseCallDestinations"/> swapped in.</summary>
    partial void OnJumpDestinationsReplaced();

    /// <summary>
    /// Reserves the next stack slot and returns a ref to it. On overflow returns <see cref="Unsafe.NullRef{T}"/>;
    /// callers must check with <see cref="Unsafe.IsNullRef{T}"/> before writing.
    /// </summary>
    /// <remarks>The slot holds a word in the <see cref="UInt256"/> limb layout, so a caller writing
    /// big-endian bytes has to reverse them, as <see cref="PushBytes{TTracingInst}"/> does.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref byte PushBytesRef()
    {
        // Workhorse method
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (newOffset >= MaxStackSize)
        {
            return ref Unsafe.NullRef<byte>();
        }

        Head = newOffset;
        return ref Unsafe.Add(ref _stack, headOffset * WordSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static EvmWord CreateAcceleratedWordFromUInt64(ulong value)
        => Vector256.CreateScalar(value).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteScalarWordFromUInt64(ref EvmWord word, ulong value)
    {
        ref ulong parts = ref Unsafe.As<EvmWord, ulong>(ref word);
        parts = value;
        Unsafe.Add(ref parts, 1) = 0;
        Unsafe.Add(ref parts, 2) = 0;
        Unsafe.Add(ref parts, 3) = 0;
    }

    /// <summary>
    /// Writes the <paramref name="length"/> big-endian bytes at <paramref name="value"/> into
    /// <paramref name="word"/>, zero-extended, in the slot's limb layout.
    /// </summary>
    /// <remarks>
    /// Each limb is built in a register and the word stored once. Writing the big-endian bytes first
    /// and reversing the slot afterwards costs a reload that overlaps the stores which just wrote it.
    /// <para>
    /// A limb the value covers is one reversed 8-byte load. The single limb it covers only partly
    /// reads the first 8 bytes - in range for every <paramref name="length"/> here - and keeps the
    /// leading <c>length % 8</c> of them. <paramref name="length"/> is a literal at every call site,
    /// so the tests and shifts below fold away.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteWordFromBigEndianBytes(ref EvmWord word, ref byte value, int length)
    {
        Debug.Assert(length is > sizeof(ulong) and <= WordSize, "Shorter values reach the stack through one limb.");
        if (Vector256.IsHardwareAccelerated && length == WordSize)
        {
            word = Unsafe.ReadUnaligned<EvmWord>(ref value).ByteSwap();
            return;
        }
        if (IntPtr.Size == sizeof(uint))
        {
            WriteWordFromBigEndianBytesIn32BitLimbs(ref word, ref value, length);
            return;
        }
        Bytes.Bswap64Hoist swap = Bytes.HoistBswap64();
        const int limbBytes = sizeof(ulong);
        int fullLimbs = length / limbBytes;
        int partialBytes = length % limbBytes;
        ulong partial = partialBytes == 0
            ? 0
            : swap.Bswap64(Unsafe.ReadUnaligned<ulong>(ref value)) >> ((limbBytes - partialBytes) * 8);

        ulong limb0 = swap.Bswap64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref value, length - limbBytes)));
        ulong limb1 = fullLimbs > 1
            ? swap.Bswap64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref value, length - 2 * limbBytes)))
            : partial;
        ulong limb2 = fullLimbs > 2
            ? swap.Bswap64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref value, length - 3 * limbBytes)))
            : fullLimbs == 2 ? partial : 0;
        ulong limb3 = fullLimbs > 3
            ? swap.Bswap64(Unsafe.ReadUnaligned<ulong>(ref value))
            : fullLimbs == 3 ? partial : 0;

        if (Vector256.IsHardwareAccelerated)
        {
            word = Vector256.Create(limb0, limb1, limb2, limb3).AsByte();
        }
        else
        {
            ref ulong limbs = ref Unsafe.As<EvmWord, ulong>(ref word);
            limbs = limb0;
            Unsafe.Add(ref limbs, 1) = limb1;
            Unsafe.Add(ref limbs, 2) = limb2;
            Unsafe.Add(ref limbs, 3) = limb3;
        }
    }

    /// <summary><see cref="WriteWordFromBigEndianBytes"/> for a 32-bit process.</summary>
    /// <remarks>
    /// Each 32-bit limb is gathered from its four bytes. A 32-bit core reads an unaligned 8-byte limb
    /// through an alignment test and byte gathers, then reverses it in software: several times the
    /// instructions of the gather alone.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteWordFromBigEndianBytesIn32BitLimbs(ref EvmWord word, ref byte value, int length)
    {
        ref uint limbs = ref Unsafe.As<EvmWord, uint>(ref word);
        limbs = BigEndianLimb(ref value, length);
        Unsafe.Add(ref limbs, 1) = BigEndianLimb(ref value, length - 4);
        Unsafe.Add(ref limbs, 2) = BigEndianLimb(ref value, length - 8);
        Unsafe.Add(ref limbs, 3) = BigEndianLimb(ref value, length - 12);
        Unsafe.Add(ref limbs, 4) = BigEndianLimb(ref value, length - 16);
        Unsafe.Add(ref limbs, 5) = BigEndianLimb(ref value, length - 20);
        Unsafe.Add(ref limbs, 6) = BigEndianLimb(ref value, length - 24);
        Unsafe.Add(ref limbs, 7) = BigEndianLimb(ref value, length - 28);
    }

    /// <summary>The 32-bit limb whose last big-endian byte is the one before <paramref name="end"/>.</summary>
    /// <remarks>Spelled out rather than looped so that a literal length folds it to the one gather it needs.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint BigEndianLimb(ref byte value, int end)
    {
        if (end <= 0)
            return 0;
        if (end < sizeof(uint))
        {
            uint partial = value;
            if (end > 1)
                partial = (partial << 8) | Unsafe.Add(ref value, 1);
            if (end > 2)
                partial = (partial << 8) | Unsafe.Add(ref value, 2);
            return partial;
        }

        ref byte bytes = ref Unsafe.Add(ref value, end - sizeof(uint));
        return ((uint)bytes << 24) | ((uint)Unsafe.Add(ref bytes, 1) << 16) |
            ((uint)Unsafe.Add(ref bytes, 2) << 8) | Unsafe.Add(ref bytes, 3);
    }

    /// <summary>
    /// Turns the big-endian bytes a producer wrote into a slot into the word's limb layout, or back.
    /// A slot holds the <see cref="UInt256"/> memory layout — least significant limb first — so
    /// arithmetic reads and writes it as is, and only the byte-oriented boundaries (code immediates,
    /// memory, storage values, hashes, addresses) pay for the reversal.
    /// </summary>
    /// <remarks>
    /// The guest reverses the limbs itself instead of routing a <see cref="EvmWord"/> through
    /// <c>ByteSwap</c>: that form takes the address of both the argument and the result, staging the
    /// word on the frame twice, and re-forms the swap masks for each of the four lanes. Reading every
    /// limb before writing any is what lets the swap run over the slot in place.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SwapSlot(ref byte slot)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            Unsafe.WriteUnaligned(ref slot, Unsafe.ReadUnaligned<EvmWord>(ref slot).ByteSwap());
            return;
        }

        ref ulong limbs = ref Unsafe.As<byte, ulong>(ref slot);
        ulong limb0 = limbs;
        ulong limb1 = Unsafe.Add(ref limbs, 1);
        ulong limb2 = Unsafe.Add(ref limbs, 2);
        ulong limb3 = Unsafe.Add(ref limbs, 3);
        Bytes.Bswap64Hoist swap = Bytes.HoistBswap64();
        limbs = swap.Bswap64(limb3);
        Unsafe.Add(ref limbs, 1) = swap.Bswap64(limb2);
        Unsafe.Add(ref limbs, 2) = swap.Bswap64(limb1);
        Unsafe.Add(ref limbs, 3) = swap.Bswap64(limb0);
    }

    /// <summary>
    /// Writes the slot at <paramref name="slot"/> to <paramref name="word"/> reversed into big-endian
    /// bytes, which is how tracers and their converters read a stack.
    /// </summary>
    /// <remarks>The write is a whole 32-byte word and is not bounds-checked, so both spans must hold one.</remarks>
    internal static void WriteBigEndianWord(ReadOnlySpan<byte> slot, Span<byte> word)
    {
        Debug.Assert(slot.Length >= WordSize && word.Length >= WordSize, "Both sides hold a whole word.");
        Unsafe.WriteUnaligned(
            ref MemoryMarshal.GetReference(word),
            Unsafe.ReadUnaligned<EvmWord>(ref MemoryMarshal.GetReference(slot)).ByteSwap());
    }

    /// <summary><inheritdoc cref="WriteBigEndianWord" path="/summary"/> for every whole slot in <paramref name="slots"/>.</summary>
    /// <remarks><inheritdoc cref="WriteBigEndianWord" path="/remarks"/></remarks>
    internal static void WriteBigEndianWords(ReadOnlySpan<byte> slots, Span<byte> words)
    {
        Debug.Assert(words.Length >= slots.Length, "The destination holds every slot the source does.");
        for (int offset = 0; offset + WordSize <= slots.Length; offset += WordSize)
        {
            WriteBigEndianWord(slots.Slice(offset), words.Slice(offset));
        }
    }


    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType PushBytes<TTracingInst>(scoped ReadOnlySpan<byte> value)
        where TTracingInst : struct, IFlag
    {
        ref byte dst = ref PushBytesRef();
        if (Unsafe.IsNullRef(ref dst)) return EvmExceptionType.StackOverflow;

        if (TTracingInst.IsActive && TracesPushes)
            _tracer.ReportStackPush(value);

        ref byte src = ref MemoryMarshal.GetReference(value);

        if (Vector256.IsHardwareAccelerated && value.Length < WordSize)
        {
            WriteLeftPaddedVector(ref dst, ref src, (nuint)value.Length);
            return EvmExceptionType.None;
        }

        if (value.Length > sizeof(ulong))
        {
            WriteWordFromBigEndianBytes(ref Unsafe.As<byte, EvmWord>(ref dst), ref src, value.Length);
        }
        else
        {
            ulong limb = value.Length switch
            {
                0 => 0,
                1 => src,
                2 => BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ushort>(ref src)),
                3 => ((ulong)BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ushort>(ref src)) << 8) | Unsafe.Add(ref src, 2),
                4 => BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref src)),
                5 => ((ulong)BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref src)) << 8) | Unsafe.Add(ref src, 4),
                6 => ((ulong)BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref src)) << 16) | BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref src, 4))),
                7 => ((ulong)BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref src)) << 24) | ((ulong)BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref src, 4))) << 8) | Unsafe.Add(ref src, 6),
                _ => Bytes.Bswap64(Unsafe.ReadUnaligned<ulong>(ref src))
            };
            WriteUInt256ToSlot(ref dst, new UInt256(limb));
        }
        return EvmExceptionType.None;
    }

    [SkipLocalsInit]
    private static void WriteLeftPaddedVector(ref byte dst, ref byte src, nuint length)
    {
        nuint q = length >> 3;
        nuint r = length & 7;

        ulong partial = r == 0 ? 0UL : PackHiU64(ref src, r);

        ref byte p = ref Unsafe.Add(ref src, (int)r);

        Vector128<ulong> lo, hi;

        if (q == 0)
        {
            lo = default;
            hi = Vector128.Create(0UL, partial);
        }
        else if (q == 1)
        {
            lo = default;
            hi = Vector128.Create(partial, Unsafe.ReadUnaligned<ulong>(ref p));
        }
        else if (q == 2)
        {
            lo = Vector128.Create(0UL, partial);
            hi = Unsafe.ReadUnaligned<Vector128<ulong>>(ref p); // 16B load for lanes 2-3
        }
        else
        {
            // q == 3
            lo = Vector128.Create(partial, Unsafe.ReadUnaligned<ulong>(ref p)); // lane0-1
            hi = Unsafe.ReadUnaligned<Vector128<ulong>>(ref Unsafe.Add(ref p, 8)); // lanes 2-3
        }

        Unsafe.WriteUnaligned(ref dst, Vector256.Create(lo, hi).AsByte().ByteSwap());
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackHiU64(ref byte src, nuint r)
    => (r - 1) switch
    {
        0 => (ulong)src << 56,
        1 => (ulong)Unsafe.ReadUnaligned<ushort>(ref src) << 48,
        2 => ((ulong)Unsafe.ReadUnaligned<ushort>(ref src) << 40) |
            ((ulong)Unsafe.Add(ref src, 2) << 56),
        3 => (ulong)Unsafe.ReadUnaligned<uint>(ref src) << 32,
        4 => ((ulong)Unsafe.ReadUnaligned<uint>(ref src) << 24) |
            ((ulong)Unsafe.Add(ref src, 4) << 56),
        5 => ((ulong)Unsafe.ReadUnaligned<uint>(ref src) << 16) |
            ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref src, 4)) << 48),
        _ => ((ulong)Unsafe.ReadUnaligned<uint>(ref src) << 8) |
            ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref src, 4)) << 40) |
            ((ulong)Unsafe.Add(ref src, 6) << 56),
    };

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType PushRightPaddedBytes<TTracingInst>(ref byte src, uint length)
        where TTracingInst : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        ref byte dst = ref Unsafe.Add(ref _stack, headOffset * WordSize);

        return WriteRightPaddedBytes<TTracingInst>(ref dst, ref src, length);
    }

    /// <summary>Writes <paramref name="length"/> big-endian bytes at <paramref name="dst"/> as a word right-padded with zeros.</summary>
    /// <remarks>
    /// The partial write is static: an instance call that is not inlined takes the stack's address, and a handler
    /// that runs its body on a copy of the stack (see <c>KeepsHeadInArgument</c>) then has to keep the whole copy in
    /// memory on every path, the full-word one included.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal EvmExceptionType WriteRightPaddedBytes<TTracingInst>(ref byte dst, ref byte src, uint length)
        where TTracingInst : struct, IFlag
    {
        if (length != WordSize)
            WriteRightPaddedPartial(ref dst, ref src, length);
        else
            WriteWordFromBigEndianBytes(ref Unsafe.As<byte, EvmWord>(ref dst), ref src, WordSize);

        if (TTracingInst.IsActive)
            ReportPushWord(ref dst);
        return EvmExceptionType.None;
    }

    /// <summary>Writes <paramref name="length"/> (below 32) big-endian bytes as a word right-padded with zeros.</summary>
    /// <remarks>Inlined, so a handler that may take this path still makes no call and saves no registers.</remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRightPaddedPartial(ref byte dst, ref byte src, nuint length)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            WriteRightPaddedVector(ref dst, ref src, length);
            return;
        }

        nuint q = length >> 3;
        nuint r = length & 7;
        Bytes.Bswap64Hoist swap = Bytes.HoistBswap64();
        ref byte tail = ref Unsafe.Add(ref src, (int)(q << 3));
        ulong partial = r == 0 ? 0 : swap.Bswap64(PackLoU64(ref tail, r));

        // The source is right-padded, so its first bytes occupy the most significant limb.
        ulong limb3 = q > 0 ? swap.Bswap64(Unsafe.ReadUnaligned<ulong>(ref src)) : partial;
        ulong limb2 = q > 1 ? swap.Bswap64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 8))) : q == 1 ? partial : 0;
        ulong limb1 = q > 2 ? swap.Bswap64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 16))) : q == 2 ? partial : 0;
        ulong limb0 = q == 3 ? partial : 0;
        WriteUInt256ToSlot(ref dst, new UInt256(limb0, limb1, limb2, limb3));
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRightPaddedVector(ref byte dst, ref byte src, nuint length)
    {
        nuint q = length >> 3; // full 8-byte chunks: 0..3
        nuint r = length & 7;  // remainder: 0..7

        // The partial bytes (if any) live at src + 8*q
        ref byte tail = ref Unsafe.Add(ref src, (int)(q << 3));
        ulong partial = r == 0 ? 0UL : PackLoU64(ref tail, r);

        Vector128<ulong> lo, hi;

        if (q == 0)
        {
            // length 0..7  -> lane0 partial, rest zero
            lo = Vector128.Create(partial, 0UL);
            hi = default;
        }
        else if (q == 1)
        {
            // length 8..15 -> lane0 full, lane1 partial, rest zero
            lo = Vector128.Create(Unsafe.ReadUnaligned<ulong>(ref src), partial);
            hi = default;
        }
        else if (q == 2)
        {
            // length 16..23 -> lanes0..1 full, lane2 partial, lane3 zero
            lo = Unsafe.ReadUnaligned<Vector128<ulong>>(ref src);
            hi = Vector128.Create(partial, 0UL);
        }
        else
        {
            // q == 3, length 24..31 -> lanes0..2 full, lane3 partial
            lo = Unsafe.ReadUnaligned<Vector128<ulong>>(ref src);
            hi = Vector128.Create(
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 16)),
                partial);
        }

        Unsafe.WriteUnaligned(ref dst, Vector256.Create(lo, hi).AsByte().ByteSwap());
    }

    // r is 1..7. Subtract 1 to get 0..6 for contiguous jump table
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackLoU64(ref byte src, nuint r)
    => (r - 1) switch
    {
        0 => (ulong)src,
        1 => Unsafe.ReadUnaligned<ushort>(ref src),
        2 => (ulong)Unsafe.ReadUnaligned<ushort>(ref src) |
           ((ulong)Unsafe.Add(ref src, 2) << 16),
        3 => Unsafe.ReadUnaligned<uint>(ref src),
        4 => (ulong)Unsafe.ReadUnaligned<uint>(ref src) |
           ((ulong)Unsafe.Add(ref src, 4) << 32),
        5 => (ulong)Unsafe.ReadUnaligned<uint>(ref src) |
           ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref src, 4)) << 32),
        _ => (ulong)Unsafe.ReadUnaligned<uint>(ref src) |
           ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref src, 4)) << 32) |
           ((ulong)Unsafe.Add(ref src, 6) << 48),
    };

    /// <summary>
    /// Reports the raw 32-byte word at the given stack slot to the tracer as a stack push
    /// (also used to trace in-place top-of-stack updates).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void ReportPushWord(ref byte slot)
    {
        if (TracesPushes) ReportPushWordCore(ref slot);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void ReportPushWordCore(ref byte slot)
    {
        EvmWord bigEndian = Unsafe.ReadUnaligned<EvmWord>(ref slot).ByteSwap();
        _tracer!.ReportStackPush(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<EvmWord, byte>(ref bigEndian), WordSize));
    }

    /// <summary>
    /// Reads a UInt256 value from a stack slot, which holds the UInt256 limb layout (no bounds check).
    /// Used when the slot was already validated by a previous operation.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt256 ReadUInt256FromSlot(ref byte slot)
        => Unsafe.ReadUnaligned<UInt256>(ref slot);

    /// <summary>
    /// Out-parameter form of <see cref="ReadUInt256FromSlot(ref byte)"/>. Writes directly
    /// into <paramref name="value"/>, bypassing the 32-byte return-value staging buffer
    /// the JIT otherwise emits for a by-value UInt256 return.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ReadUInt256FromSlot(ref byte slot, out UInt256 value)
        => value = Unsafe.ReadUnaligned<UInt256>(ref slot);

    /// <summary>Reads a stack slot as a memory position.</summary>
    /// <remarks>
    /// A position above <see cref="ulong.MaxValue"/> is unreachable, so every consumer reads a
    /// position as <c>IsUint64</c> plus <c>u0</c> and rejects the access when the first is false.
    /// Folding the three high limbs into a single non-zero marker keeps both of those exact while
    /// reading one limb instead of the whole word. The word then never has to be written to
    /// the frame as a vector and read straight back as scalars, which does not forward.
    /// </remarks>
    /// <param name="slot">The stack slot, in limb layout.</param>
    /// <param name="position">The decoded position.</param>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ReadMemoryPositionFromSlot(ref byte slot, out UInt256 position)
    {
        ref ulong limbs = ref Unsafe.As<byte, ulong>(ref slot);
        ulong unreachable = Unsafe.Add(ref limbs, 1) | Unsafe.Add(ref limbs, 2) | Unsafe.Add(ref limbs, 3);
        position = new UInt256(limbs, 0, 0, unreachable);
    }

    /// <summary>
    /// Writes a UInt256 value to a stack slot in its limb layout (no bounds check).
    /// Used when the slot was already validated by a previous pop operation.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteUInt256ToSlot(ref byte slot, in UInt256 value)
        => Unsafe.WriteUnaligned(ref slot, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push10Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 10);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 10);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push11Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 11);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 11);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push12Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 12);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 12);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push13Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 13);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 13);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push14Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 14);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 14);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push15Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 15);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 15);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push16Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 16);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 16);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push17Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 17);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 17);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push18Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 18);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 18);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push19Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 19);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 19);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push20Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 20);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 20);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push21Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 21);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 21);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push22Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 22);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 22);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push23Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 23);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 23);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push24Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 24);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 24);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push25Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 25);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 25);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push26Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 26);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 26);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push27Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 27);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 27);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push28Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 28);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 28);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push29Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 29);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 29);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push2Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 2);
        }

        WriteTwoByteWord(ref Unsafe.Add(ref _stack, headOffset * WordSize), ref value);

        return EvmExceptionType.None;
    }

    /// <summary>Writes the big-endian two bytes at <paramref name="value"/> to <paramref name="slot"/> as a whole word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteTwoByteWord(ref byte slot, ref byte value)
    {
        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref slot);

        // Build the full 32-byte value in a register and emit a single vector store;
        // zero-then-overwrite would be two stores.
        ulong word = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ushort>(ref value));
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(word);
        else
            WriteScalarWordFromUInt64(ref head, word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push30Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 30);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 30);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push31Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 31);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 31);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push32Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 32);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 32);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push3Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 3);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        ulong word =
            ((ulong)Unsafe.ReadUnaligned<ushort>(ref value) << 40) |
            ((ulong)Unsafe.Add(ref value, 2) << 56);
        word = Bytes.Bswap64(word); // the immediate's bytes, read as a lane, reversed into the value
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(word);
        else
            WriteScalarWordFromUInt64(ref head, word);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push4Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 4);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        ulong word = Bytes.Bswap64((ulong)Unsafe.ReadUnaligned<uint>(ref value) << 32);
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(word);
        else
            WriteScalarWordFromUInt64(ref head, word);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push5Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 5);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        ulong word =
            ((ulong)Unsafe.ReadUnaligned<uint>(ref value) << 24) |
            ((ulong)Unsafe.Add(ref value, 4) << 56);
        word = Bytes.Bswap64(word); // the immediate's bytes, read as a lane, reversed into the value
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(word);
        else
            WriteScalarWordFromUInt64(ref head, word);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push6Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 6);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        ulong word =
            ((ulong)Unsafe.ReadUnaligned<uint>(ref value) << 16) |
            ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref value, 4)) << 48);
        word = Bytes.Bswap64(word); // the immediate's bytes, read as a lane, reversed into the value
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(word);
        else
            WriteScalarWordFromUInt64(ref head, word);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push7Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 7);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        ulong word =
            ((ulong)Unsafe.ReadUnaligned<uint>(ref value) << 8) |
            ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref value, 4)) << 40) |
            ((ulong)Unsafe.Add(ref value, 6) << 56);
        word = Bytes.Bswap64(word); // the immediate's bytes, read as a lane, reversed into the value
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(word);
        else
            WriteScalarWordFromUInt64(ref head, word);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push8Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 8);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        ulong word = Bytes.Bswap64(Unsafe.ReadUnaligned<ulong>(ref value));
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(word);
        else
            WriteScalarWordFromUInt64(ref head, word);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push9Bytes<TTracingInst, TCheckDepth>(ref byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.TraceBytes(in value, 9);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        WriteWordFromBigEndianBytes(ref head, ref value, 9);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType PushByte<TTracingInst, TCheckDepth>(byte value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            _tracer.ReportStackPush(value);
        }

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(value);
        else
            WriteScalarWordFromUInt64(ref head, value);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType PushAddress<TTracingInst>(Address address)
        where TTracingInst : struct, IFlag
        => Push20Bytes<TTracingInst, OnFlag>(ref MemoryMarshal.GetReference(address.Bytes));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Push32Bytes<TTracingInst, TCheckDepth>(in ValueHash256 hash)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
        => Push32Bytes<TTracingInst, TCheckDepth>(ref Unsafe.As<ValueHash256, byte>(ref Unsafe.AsRef(in hash)));

    /// <summary>
    /// Fallback writer for truncated PUSH{n} where fewer than <paramref name="pushSize"/> immediate
    /// bytes remain in code. Zero-fills the 32-byte word, copies <paramref name="used"/> bytes
    /// to the leading portion of the n-byte PUSH immediate, then reverses the word into limb layout.
    /// </summary>
    /// <param name="start">Reference to the first immediate byte in code.</param>
    /// <param name="used">Number of immediate bytes available in code (0 <= used <= pushSize).</param>
    /// <param name="pushSize">The PUSH opcode's declared immediate length (2..32).</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public EvmExceptionType PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref byte start, int used, int pushSize)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        ref byte dst = ref Unsafe.Add(ref _stack, headOffset * WordSize);

        // Truncated PUSH32 is just a right-padded partial write, so reuse the tighter helper.
        if (pushSize == WordSize)
        {
            WriteRightPaddedPartial(ref dst, ref start, (uint)used);
            if (TTracingInst.IsActive)
                ReportPushWord(ref dst);
            return EvmExceptionType.None;
        }

        // Zeros on both sides.
        if (Vector256.IsHardwareAccelerated)
        {
            Unsafe.As<byte, EvmWord>(ref dst) = default;
        }
        else
        {
            Unsafe.As<byte, HalfWord>(ref dst) = default;
            Unsafe.As<byte, HalfWord>(ref Unsafe.Add(ref dst, 16)) = default;
        }

        // When no immediate bytes are available (truncated PUSH at end of code), the
        // zero-filled word is already correct.
        if (used != 0)
        {
            CopyUpTo32(ref Unsafe.Add(ref dst, WordSize - pushSize), ref start, (uint)used);
            SwapSlot(ref dst);
        }
        if (TTracingInst.IsActive) ReportPushWord(ref dst);
        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyUpTo32(ref byte dest, ref byte source, uint len)
    {
        // Take local copy to not get weird with refs
        ref byte dst = ref dest;
        ref byte src = ref source;

        if (len >= 16)
        {
            Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<HalfWord>(ref src));
            len -= 16;
            dst = ref Unsafe.Add(ref dst, 16);
            src = ref Unsafe.Add(ref src, 16);
        }

        if (len >= 8)
        {
            Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<ulong>(ref src));
            len -= 8;
            dst = ref Unsafe.Add(ref dst, 8);
            src = ref Unsafe.Add(ref src, 8);
        }

        if (len >= 4)
        {
            Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<uint>(ref src));
            len -= 4;
            dst = ref Unsafe.Add(ref dst, 4);
            src = ref Unsafe.Add(ref src, 4);
        }

        if (len >= 2)
        {
            Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<ushort>(ref src));
            len -= 2;
            dst = ref Unsafe.Add(ref dst, 2);
            src = ref Unsafe.Add(ref src, 2);
        }

        if (len != 0)
        {
            dst = src;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType PushOne<TTracingInst>()
        where TTracingInst : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
            _tracer.ReportStackPush(Bytes.OneByteSpan);

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(1UL);
        else
            WriteScalarWordFromUInt64(ref head, 1UL);
        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    public EvmExceptionType PushZero<TTracingInst, TCheckDepth>()
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
            _tracer.ReportStackPush(Bytes.ZeroByteSpan);

        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));

        if (Vector256.IsHardwareAccelerated)
        {
            // Single 32-byte store
            head = default;
        }
        else
        {
            ref Vector128<uint> head128 = ref Unsafe.As<EvmWord, Vector128<uint>>(ref head);
            head128 = default;
            Unsafe.Add(ref head128, 1) = default;
        }
        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType PushUInt32<TTracingInst, TCheckDepth>(uint value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            uint bigEndian = BinaryPrimitives.ReverseEndianness(value);
            _tracer.TraceBytes(in Unsafe.As<uint, byte>(ref bigEndian), sizeof(uint));
        }
        ulong word = value;
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(word);
        else
            WriteScalarWordFromUInt64(ref head, word);
        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType PushUInt64<TTracingInst, TCheckDepth>(ulong value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        if (TTracingInst.IsActive && TracesPushes)
        {
            ulong bigEndian = Bytes.Bswap64(value);
            _tracer.TraceBytes(in Unsafe.As<ulong, byte>(ref bigEndian), sizeof(ulong));
        }
        if (Vector128.IsHardwareAccelerated)
            head = CreateAcceleratedWordFromUInt64(value);
        else
            WriteScalarWordFromUInt64(ref head, value);
        return EvmExceptionType.None;
    }

    /// <summary>
    /// Pushes an UInt256.
    /// </summary>
    /// <remarks>
    /// This method is a counterpart to <see cref="PopUInt256"/> and uses the same, raw data approach to write data back.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType PushUInt256<TTracingInst>(in UInt256 value)
        where TTracingInst : struct, IFlag
        => PushUInt256<TTracingInst, OnFlag>(in value);

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal EvmExceptionType PushUInt256<TTracingInst, TCheckDepth>(in UInt256 value)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint headOffset = Head;
        nint newOffset = headOffset + 1;
        ref EvmWord head = ref Unsafe.As<byte, EvmWord>(ref Unsafe.Add(ref _stack, headOffset * WordSize));
        if (TCheckDepth.IsActive && newOffset >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }
        Head = newOffset;

        WriteUInt256ToSlot(ref Unsafe.As<EvmWord, byte>(ref head), in value);
        if (TTracingInst.IsActive)
            ReportPushWord(ref Unsafe.As<EvmWord, byte>(ref head));

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PopLimbo()
    {
        nint head = Head - 1;
        if (head < 0)
        {
            return false;
        }
        Head = head;
        return true;
    }

    /// <summary>
    /// Pops an UInt256.
    /// </summary>
    /// <remarks>
    /// This method does its own calculations to create the <paramref name="result"/>. It knows that 32 bytes were popped with <see cref="PopBytesByRef"/>. It doesn't have to check the size of span or slice it.
    /// All it does is <see cref="Unsafe.ReadUnaligned{T}(ref byte)"/>, as the slot already holds the limb layout of <paramref name="result"/>.
    /// </remarks>
    /// <param name="result">The returned value.</param>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PopUInt256(out UInt256 result)
    {
        Unsafe.SkipInit(out result);
        ref byte baseRef = ref _stack;
        nint head = Head - 1;
        if (head < 0)
        {
            return false;
        }
        Head = head;
        ref byte bytes = ref Unsafe.Add(ref baseRef, head * WordSize);

        ReadUInt256FromSlot(ref bytes, out result);

        return true;
    }

    /// <summary>
    /// Pops two UInt256 values, amortising bounds checking
    /// and offset calculation costs.
    /// </summary>
    /// <param name="a">First popped value (was at top of stack).</param>
    /// <param name="b">Second popped value (was deeper).</param>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PopUInt256(out UInt256 a, out UInt256 b)
    {
        Unsafe.SkipInit(out a);
        Unsafe.SkipInit(out b);

        nint head = Head;
        nint newHead = head - 2;
        if (newHead < 0)
        {
            return false;
        }
        Head = newHead;

        ref byte bytes = ref Unsafe.Add(ref _stack, newHead * WordSize);
        // Memory layout: [b @ +0] [a @ +32]

        b = Unsafe.ReadUnaligned<UInt256>(ref bytes);
        a = Unsafe.ReadUnaligned<UInt256>(ref Unsafe.Add(ref bytes, WordSize));
        return true;
    }

    /// <summary>
    /// Pops three UInt256 values, amortising bounds checking
    /// and offset calculation costs.
    /// </summary>
    /// <param name="a">First popped value (was at top of stack).</param>
    /// <param name="b">Second popped value.</param>
    /// <param name="c">Third popped value (was deepest).</param>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PopUInt256(out UInt256 a, out UInt256 b, out UInt256 c)
    {
        Unsafe.SkipInit(out a);
        Unsafe.SkipInit(out b);
        Unsafe.SkipInit(out c);

        nint head = Head;
        nint newHead = head - 3;
        if (newHead < 0)
        {
            return false;
        }
        Head = newHead;

        ref byte bytes = ref Unsafe.Add(ref _stack, newHead * WordSize);
        // Memory layout: [c @ +0] [b @ +32] [a @ +64]

        c = Unsafe.ReadUnaligned<UInt256>(ref bytes);
        b = Unsafe.ReadUnaligned<UInt256>(ref Unsafe.Add(ref bytes, WordSize));
        a = Unsafe.ReadUnaligned<UInt256>(ref Unsafe.Add(ref bytes, 2 * WordSize));
        return true;
    }

    /// <summary>
    /// Pops four UInt256 values, amortising bounds checking
    /// and offset calculation costs.
    /// </summary>
    /// <param name="a">First popped value (was at top of stack).</param>
    /// <param name="b">Second popped value.</param>
    /// <param name="c">Third popped value.</param>
    /// <param name="d">Fourth popped value (was deepest).</param>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PopUInt256(out UInt256 a, out UInt256 b, out UInt256 c, out UInt256 d)
    {
        Unsafe.SkipInit(out a);
        Unsafe.SkipInit(out b);
        Unsafe.SkipInit(out c);
        Unsafe.SkipInit(out d);

        nint head = Head;
        nint newHead = head - 4;
        if (newHead < 0)
        {
            return false;
        }
        Head = newHead;

        ref byte bytes = ref Unsafe.Add(ref _stack, newHead * WordSize);
        // Memory layout: [d @ +0] [c @ +32] [b @ +64] [a @ +96]

        d = Unsafe.ReadUnaligned<UInt256>(ref bytes);
        c = Unsafe.ReadUnaligned<UInt256>(ref Unsafe.Add(ref bytes, WordSize));
        b = Unsafe.ReadUnaligned<UInt256>(ref Unsafe.Add(ref bytes, 2 * WordSize));
        a = Unsafe.ReadUnaligned<UInt256>(ref Unsafe.Add(ref bytes, 3 * WordSize));
        return true;
    }

    public readonly bool PeekUInt256IsZero()
    {
        ref byte baseRef = ref _stack;
        nint head = Head - 1;
        if (head < 0)
        {
            return false;
        }

        return IsSlotZero(ref Unsafe.Add(ref baseRef, head * WordSize));
    }

    /// <summary>Whether the word at <paramref name="slot"/> is below 2^32.</summary>
    /// <remarks>One vector test where there is one, which takes no register the way the four limbs' OR does.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsBelowTwoPow32(ref byte slot)
    {
        ref ulong limbs = ref Unsafe.As<byte, ulong>(ref slot);
        return Vector256.IsHardwareAccelerated
            ? (Vector256.LoadUnsafe(ref limbs) & Vector256.Create(0xFFFF_FFFF_0000_0000UL, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue)) == Vector256<ulong>.Zero
            : (Unsafe.Add(ref limbs, 1) | Unsafe.Add(ref limbs, 2) | Unsafe.Add(ref limbs, 3) | (limbs >> 32)) == 0;
    }

    /// <summary>
    /// The top slot, for callers that have already established <c>Head &gt;= 1</c> with
    /// <see cref="EnsureDepth"/>.
    /// </summary>
    /// <remarks>Same reasoning as <see cref="Pop1Peek32BytesUnchecked()"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly ref byte PeekBytesByRefUnchecked()
    {
        Debug.Assert(Head >= 1, "Caller must establish the depth before peeking unchecked");
        return ref Unsafe.Add(ref _stack, (nint)(((nuint)Head - 1) * WordSize));
    }


    public Address? PopAddress()
    {
        nint head = Head - 1;
        if (head < 0) return null;
        Head = head;
        SwapSlot(ref Unsafe.Add(ref _stack, head * WordSize));
        return new Address(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref _stack, head * WordSize + WordSize - AddressSize), AddressSize));
    }

    /// <summary>
    /// Pops an address, reusing the cached instance when the popped bytes match the previously popped address.
    /// </summary>
    [SkipLocalsInit]
    public Address? PopAddress(PoppedAddressCache cache)
    {
        nint head = Head - 1;
        if (head < 0) return null;
        Head = head;
        ReadUInt256FromSlot(ref Unsafe.Add(ref _stack, head * WordSize), out UInt256 word);
        return cache.GetOrCreate(in word);
    }

    public bool PopAddress([NotNullWhen(true)] out Address? address)
    {
        nint head = Head - 1;
        if (head < 0)
        {
            address = null;
            return false;
        }
        Head = head;
        SwapSlot(ref Unsafe.Add(ref _stack, head * WordSize));
        address = new Address(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref _stack, head * WordSize + WordSize - AddressSize), AddressSize));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref byte PopBytesByRef()
    {
        ref byte baseRef = ref _stack;
        nint head = Head;
        if (head == 0)
        {
            return ref Unsafe.NullRef<byte>();
        }
        Head = --head;
        return ref Unsafe.Add(ref baseRef, head * WordSize);
    }

    /// <summary>
    /// Pops one word for callers that have already established <c>Head &gt;= 1</c> with
    /// <see cref="EnsureDepth"/>.
    /// </summary>
    /// <remarks>Same reasoning as <see cref="Pop1Peek32BytesUnchecked()"/>.</remarks>
    /// <returns>Reference to the popped slot, which stays readable until the next push.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [UnscopedRef]
    internal ref byte PopBytesByRefUnchecked()
    {
        Debug.Assert(Head >= 1, "Caller must establish the depth before popping unchecked");
        nuint head = (nuint)Head - 1;
        Head = (nint)head;
        return ref Unsafe.Add(ref _stack, (nint)(head * WordSize));
    }

    /// <summary>
    /// Pops two words for callers that have already established <c>Head &gt;= 2</c> with
    /// <see cref="EnsureDepth"/>.
    /// </summary>
    /// <remarks>Same reasoning as <see cref="Pop1Peek32BytesUnchecked()"/>.</remarks>
    /// <returns>Reference to the second popped slot; the first sits one word above it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [UnscopedRef]
    internal ref byte Pop2BytesByRefUnchecked()
    {
        Debug.Assert(Head >= 2, "Caller must establish the depth before popping unchecked");
        nuint head = (nuint)Head - 2;
        Head = (nint)head;
        return ref Unsafe.Add(ref _stack, (nint)(head * WordSize));
    }

    /// <summary>
    /// Pops <paramref name="count"/> words for callers that have already established <c>Head &gt;= count</c> with
    /// <see cref="EnsureDepth"/>.
    /// </summary>
    /// <returns>Reference to the deepest popped slot; the first popped sits <c>count - 1</c> words above it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [UnscopedRef]
    internal ref byte PopBytesByRefUnchecked(int count)
    {
        Debug.Assert(Head >= count, "Caller must establish the depth before popping unchecked");
        nuint head = (nuint)(Head - count);
        Head = (nint)head;
        return ref Unsafe.Add(ref _stack, (nint)(head * WordSize));
    }

    /// <summary>Whether a stack slot holds zero.</summary>
    /// <remarks>
    /// Folding a whole word down to one bit is the case where a <see cref="EvmWord"/> value has to be
    /// address-taken on targets that cannot hold one in a register, which spills the slot to the frame
    /// and reads it back. Both widths test the slot where it lies instead.
    /// <para>
    /// There is deliberately no 128-bit middle path. Reducing a pair of <see cref="HalfWord"/>s to a
    /// bool costs a cross-domain move that the limbs do not: on SSE it measured ISZERO at 4.856 ns
    /// against 3.124 ns for the limbs, and on ARM64 it is the <c>umov</c> this branch removes
    /// elsewhere.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSlotZero(ref byte slot)
    {
        if (Vector256.IsHardwareAccelerated)
            return Unsafe.ReadUnaligned<EvmWord>(ref slot) == default;

        ref ulong parts = ref Unsafe.As<byte, ulong>(ref slot);
        return (parts | Unsafe.Add(ref parts, 1) | Unsafe.Add(ref parts, 2) | Unsafe.Add(ref parts, 3)) == 0UL;
    }

    /// <summary>
    /// Pop-1 + peek-top for callers that have already established <c>Head &gt;= 2</c> with
    /// <see cref="EnsureDepth"/>.
    /// </summary>
    /// <remarks>
    /// A helper that reports the depth through a flag has to merge a success and a failure path before
    /// it returns, so the caller branches once on the depth and again on the flag. Checking the depth in
    /// the caller lets it return straight from the failing compare, which is then the only branch on the
    /// path, and lets the head reach the address arithmetic as a single native-width read.
    /// </remarks>
    /// <returns>Reference to the new top slot; the popped word sits one word above it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [UnscopedRef]
    internal ref byte Pop1Peek32BytesUnchecked()
    {
        Debug.Assert(Head >= 2, "Caller must establish the depth before popping unchecked");
        nuint head = (nuint)Head;
        Head = (nint)(head - 1);
        return ref Unsafe.Add(ref _stack, (nint)((head - 2) * WordSize));
    }

    /// <inheritdoc cref="Pop1Peek32BytesUnchecked()"/>
    /// <param name="a">The popped value, decoded from the slot above the returned one.</param>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [UnscopedRef]
    internal ref byte Pop1Peek32BytesUnchecked(out UInt256 a)
    {
        ref byte topRef = ref Pop1Peek32BytesUnchecked();
        ReadUInt256FromSlot(ref Unsafe.Add(ref topRef, WordSize), out a);
        return ref topRef;
    }

    /// <summary>
    /// Pop-2 + peek-top for callers that have already established <c>Head &gt;= 3</c> with
    /// <see cref="EnsureDepth"/>.
    /// </summary>
    /// <remarks>Same reasoning as <see cref="Pop1Peek32BytesUnchecked()"/>.</remarks>
    /// <returns>Reference to the new top slot.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [UnscopedRef]
    internal ref byte Pop2Peek32BytesUnchecked()
    {
        Debug.Assert(Head >= 3, "Caller must establish the depth before popping unchecked");
        nuint head = (nuint)Head;
        Head = (nint)(head - 2);
        return ref Unsafe.Add(ref _stack, (nint)((head - 3) * WordSize));
    }

    /// <summary>
    /// Pops a 32-byte word from the stack. Unlike the other pop operations on this type,
    /// this overload throws <see cref="EvmStackUnderflowException"/> on underflow rather than
    /// signalling via return value.
    /// </summary>
    /// <remarks>The span views the popped slot, which is reversed in place to big-endian bytes to
    /// produce it; the next push over that slot overwrites them.</remarks>
    public Span<byte> PopWord256()
    {
        ref byte bytes = ref PopBytesByRef();
        if (Unsafe.IsNullRef(ref bytes)) ThrowEvmStackUnderflowException();
        SwapSlot(ref bytes);
        return MemoryMarshal.CreateSpan(ref bytes, WordSize);
    }

    /// <summary>
    /// Atomic pop of a memory position + a raw 32-byte word with a single bounds check.
    /// Callers such as MSTORE pop both in sequence; amortising avoids a redundant
    /// underflow check and resolves the mismatched throw/try-pattern on the two reads.
    /// </summary>
    /// <param name="position">The top-of-stack value decoded by <see cref="ReadMemoryPositionFromSlot"/>.</param>
    /// <param name="word">A span over the second slot, its 32 bytes reversed into big-endian order.</param>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PopMemoryPositionAndWord256(out UInt256 position, out Span<byte> word)
    {
        Unsafe.SkipInit(out position);
        nint newHead = Head - 2;
        if (newHead < 0)
        {
            word = default;
            return false;
        }
        Head = newHead;
        ref byte baseRef = ref _stack;
        ReadMemoryPositionFromSlot(ref Unsafe.Add(ref baseRef, (newHead + 1) * WordSize), out position);
        ref byte slot = ref Unsafe.Add(ref baseRef, newHead * WordSize);
        SwapSlot(ref slot);
        word = MemoryMarshal.CreateSpan(ref slot, WordSize);
        return true;
    }

    /// <summary>Pops a memory position and the value beneath it.</summary>
    /// <remarks>
    /// Only the position is folded; the value beneath it keeps every limb because callers measure and
    /// compare it. See <see cref="ReadMemoryPositionFromSlot"/> for what the fold preserves.
    /// </remarks>
    /// <param name="position">The popped position (was at top of stack).</param>
    /// <param name="value">The popped value (was deeper).</param>
    /// <returns><see langword="false"/> on stack underflow.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PopMemoryPositionAndUInt256(out UInt256 position, out UInt256 value)
    {
        Unsafe.SkipInit(out position);
        Unsafe.SkipInit(out value);
        nint newHead = Head - 2;
        if (newHead < 0)
        {
            return false;
        }
        Head = newHead;
        ref byte baseRef = ref Unsafe.Add(ref _stack, newHead * WordSize);
        ReadUInt256FromSlot(ref baseRef, out value);
        ReadMemoryPositionFromSlot(ref Unsafe.Add(ref baseRef, WordSize), out position);
        return true;
    }

    /// <summary>Pops a memory position and the two values beneath it.</summary>
    /// <remarks>
    /// Only the position is folded; a source offset and a length beneath it keep every limb because
    /// callers add and compare them. See <see cref="ReadMemoryPositionFromSlot"/>.
    /// </remarks>
    /// <param name="position">The popped position (was at top of stack).</param>
    /// <param name="b">The second popped value.</param>
    /// <param name="c">The third popped value (was deepest).</param>
    /// <returns><see langword="false"/> on stack underflow.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PopMemoryPositionAndUInt256(out UInt256 position, out UInt256 b, out UInt256 c)
    {
        Unsafe.SkipInit(out position);
        Unsafe.SkipInit(out b);
        Unsafe.SkipInit(out c);
        nint newHead = Head - 3;
        if (newHead < 0)
        {
            return false;
        }
        Head = newHead;
        ref byte baseRef = ref Unsafe.Add(ref _stack, newHead * WordSize);
        ReadUInt256FromSlot(ref baseRef, out c);
        ReadUInt256FromSlot(ref Unsafe.Add(ref baseRef, WordSize), out b);
        ReadMemoryPositionFromSlot(ref Unsafe.Add(ref baseRef, 2 * WordSize), out position);
        return true;
    }

    /// <summary>Pops a 32-byte word from the stack.</summary>
    /// <remarks><inheritdoc cref="PopWord256()" path="/remarks"/></remarks>
    /// <param name="word">The popped word, big-endian.</param>
    /// <returns><see langword="false"/> on stack underflow.</returns>
    [SkipLocalsInit]
    public bool PopWord256(out Span<byte> word)
    {
        nint head = Head - 1;
        if (head < 0)
        {
            word = default;
            return false;
        }
        Head = head;
        ref byte slot = ref Unsafe.Add(ref _stack, head * WordSize);
        SwapSlot(ref slot);
        word = MemoryMarshal.CreateSpan(ref slot, WordSize);
        return true;
    }

    public int PopByte()
    {
        nint head = Head;
        if (head == 0) goto Underflow;

        Head = head - 1;
        return Unsafe.Add(ref _stack, (head - 1) << 5);

    Underflow:
        return -1;
    }

    /// <remarks>When <typeparamref name="TCheckDepth"/> is inactive, the caller must verify <paramref name="depth"/> items and room for one more.</remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EvmExceptionType Dup<TTracingInst, TCheckDepth>(int depth)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint head = Head;
        if (TCheckDepth.IsActive && head < depth)
        {
            return EvmExceptionType.StackUnderflow;
        }

        ref byte bytes = ref _stack;
        // Use nuint to eliminate sign extension; parallel shifts
        nuint headOffset = (nuint)head << 5;
        nuint depthBytes = (nuint)(uint)depth << 5;

        ref byte to = ref Unsafe.Add(ref bytes, headOffset);
        ref byte from = ref Unsafe.Add(ref bytes, headOffset - depthBytes);

        head++;
        if (TCheckDepth.IsActive && head >= MaxStackSize)
        {
            return EvmExceptionType.StackOverflow;
        }

        Head = head;
        Unsafe.WriteUnaligned(ref to, Unsafe.ReadUnaligned<EvmWord>(ref from));

        // Parity reports DUPn as the top n + 1 words after the copy.
        if (TTracingInst.IsActive && TracesPushes) Trace(depth + 1);

        return EvmExceptionType.None;
    }

    public readonly bool EnsureDepth(int depth)
        => Head >= depth;

    /// <remarks>When <typeparamref name="TCheckDepth"/> is inactive, the caller must have verified at least <paramref name="depth"/> stack items.</remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly EvmExceptionType Swap<TTracingInst, TCheckDepth>(int depth)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        nint head = Head;
        if (TCheckDepth.IsActive && head < depth)
        {
            return EvmExceptionType.StackUnderflow;
        }

        ref byte bytes = ref _stack;

        nuint headOffset = (nuint)head << 5;
        nuint depthBytes = (nuint)(uint)depth << 5;

        ref byte bottom = ref Unsafe.Add(ref bytes, headOffset - depthBytes);
        ref byte top = ref Unsafe.Add(ref bytes, headOffset - WordSize);

        SwapWords(ref bottom, ref top);

        if (TTracingInst.IsActive && TracesPushes) Trace(depth);

        return EvmExceptionType.None;
    }

    /// <summary>Exchanges the two 32-byte stack words at <paramref name="bottom"/> and <paramref name="top"/>.</summary>
    /// <remarks>Split per target; see <c>EvmStack.Swap.std.cs</c> and <c>.zkevm.cs</c>.</remarks>
    private static partial void SwapWords(ref byte bottom, ref byte top);

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly EvmExceptionType Exchange<TTracingInst>(int n, int m)
        where TTracingInst : struct, IFlag
    {
        int maxDepth = Math.Max(n, m);
        if (!EnsureDepth(maxDepth)) return EvmExceptionType.StackUnderflow;

        ref byte bytes = ref _stack;

        nuint headOffset = (nuint)Head * WordSize;
        ref byte first = ref Unsafe.Add(ref bytes, headOffset - (nuint)(uint)n * WordSize);
        ref byte second = ref Unsafe.Add(ref bytes, headOffset - (nuint)(uint)m * WordSize);

        EvmWord buffer = Unsafe.ReadUnaligned<EvmWord>(ref first);
        Unsafe.WriteUnaligned(ref first, Unsafe.ReadUnaligned<EvmWord>(ref second));
        Unsafe.WriteUnaligned(ref second, buffer);

        if (TTracingInst.IsActive && TracesPushes) Trace(maxDepth);

        return EvmExceptionType.None;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void Trace(int depth)
    {
        for (int i = depth; i > 0; i--)
        {
            ReportPushWord(ref Unsafe.Add(ref _stack, Head * WordSize - i * WordSize));
        }
    }

    [StackTraceHidden]
    [DoesNotReturn]
    internal static void ThrowEvmStackUnderflowException()
    {
        Metrics.EvmExceptions++;
        throw new EvmStackUnderflowException();
    }

}
