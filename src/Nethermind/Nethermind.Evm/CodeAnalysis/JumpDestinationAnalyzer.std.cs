// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;

namespace Nethermind.Evm.CodeAnalysis;

/// <remarks>
/// The word-at-a-time scan the standard build takes. The zkEVM build compiles its own
/// <c>PopulateJumpDestinationBitmap_Scalar</c> and <c>ProcessJumpDestinationBitmap_Byte</c> instead - see
/// <c>JumpDestinationAnalyzer.zkevm.cs</c>, kept honest by <c>GuestJumpDestinationTests</c>.
/// </remarks>
public sealed partial class JumpDestinationAnalyzer
{
    // Volatile so a thread reading a bitmap another thread built sees it complete; threads that use shared code first
    // at the same time each build it, and the bitmaps are identical.
    private volatile long[]? _jumpDestinationBitmap = (codeInfo.CodeLength == 0 || skipAnalysis) ? _emptyJumpDestinationBitmap : null;

    /// <summary>The bitmap jumps are checked against when EIP-7979 adds no destination.</summary>
    private long[] PlainJumpBitmap => JumpDestinationBitmap;

    private const int BytesPerUInt64 = sizeof(ulong);
    private const int ScalarWordThreshold = 64;
    private const ulong ByteHighBits = 0x8080808080808080UL;
    private const ulong ByteLowBits = 0x7f7f7f7f7f7f7f7fUL;
    private const ulong JumpDestBytes = 0x5b5b5b5b5b5b5b5bUL;
    private const ulong PackByteHighBits = 0x0002040810204081UL;

    [SkipLocalsInit]
    internal static long[] PopulateJumpDestinationBitmap_Scalar(long[] bitmap, ReadOnlySpan<byte> code)
    {
        if (code.Length < ScalarWordThreshold)
        {
            ProcessJumpDestinationBitmap_Byte(programCounter: 0, bitmap, code);
        }
        // A PUSH in the first word predicts code where the byte scanner is cheaper on the JIT.
        else if (ContainsPushByte(Unsafe.As<byte, ulong>(ref MemoryMarshal.GetReference(code))))
        {
            ProcessJumpDestinationBitmap_Byte(programCounter: 0, bitmap, code);
        }
        else
        {
            ProcessJumpDestinationBitmap_Scalar(bitmap, code);
        }

        return bitmap;
    }

    [SkipLocalsInit]
    private static void ProcessJumpDestinationBitmap_Scalar(Span<long> bitmap, ReadOnlySpan<byte> code)
    {
        long currentFlags = 0;
        nuint flagsPosition = 0;
        nuint length = (nuint)code.Length;
        nuint wordEnd = length & ~(nuint)(BytesPerUInt64 - 1);
        ref byte codeRef = ref MemoryMarshal.GetReference(code);
        nuint programCounter = 0;
        ulong byteHighBits = ByteHighBits;
        ulong jumpDestBytes = JumpDestBytes;
        ulong byteOnes = 0x0101010101010101UL;

        while (programCounter < wordEnd)
        {
            int firstLane = (int)(programCounter & (BytesPerUInt64 - 1));
            nuint wordStart = programCounter;
            ulong opCodes;
            ulong remainingOpCodes;
            if (firstLane == 0)
            {
                opCodes = Unsafe.As<byte, ulong>(ref Unsafe.AddByteOffset(ref codeRef, programCounter));
                remainingOpCodes = opCodes;
            }
            else
            {
                // Keep loads aligned after a PUSH by re-reading the containing word and discarding consumed lanes.
                wordStart -= (nuint)firstLane;
                opCodes = Unsafe.As<byte, ulong>(ref Unsafe.AddByteOffset(ref codeRef, wordStart));
                remainingOpCodes = opCodes >> (firstLane * 8);
            }

            ulong pushHighBits = ~remainingOpCodes & (remainingOpCodes << 1) & (remainingOpCodes << 2) & byteHighBits;
            int endLane = BytesPerUInt64;
            if (pushHighBits != 0)
            {
                int currentOp = (byte)remainingOpCodes;
                if ((uint)(currentOp - PUSH1) <= PUSH32 - PUSH1)
                {
                    programCounter += (nuint)currentOp - PUSH1 + 2;
                    continue;
                }

                endLane = firstLane + FirstSetBit((byte)((pushHighBits * PackByteHighBits) >> 56));
            }

            ulong jumpCandidates = opCodes ^ jumpDestBytes;
            if (((jumpCandidates - byteOnes) & ~jumpCandidates & byteHighBits) != 0)
            {
                uint activeLanes = ((1U << endLane) - 1U) & ~((1U << firstLane) - 1U);
                uint jumpMask = MatchBytes(jumpCandidates) & activeLanes;
                if (jumpMask != 0)
                {
                    if ((wordStart ^ flagsPosition) >> BitShiftPerInt64 != 0 && currentFlags != 0)
                    {
                        MarkJumpDestinations(bitmap, flagsPosition, currentFlags);
                        currentFlags = 0;
                    }

                    currentFlags |= (long)jumpMask << (int)wordStart;
                    flagsPosition = wordStart;
                }
            }

            if (pushHighBits == 0)
            {
                programCounter = wordStart + BytesPerUInt64;
            }
            else
            {
                int pushOp = (byte)(opCodes >> (endLane * 8));
                programCounter = wordStart + (nuint)(endLane + pushOp - PUSH1 + 2);
            }
        }

        while (programCounter < length)
        {
            int op = Unsafe.AddByteOffset(ref codeRef, programCounter);
            if (op == JUMPDEST)
            {
                if ((programCounter ^ flagsPosition) >> BitShiftPerInt64 != 0 && currentFlags != 0)
                {
                    MarkJumpDestinations(bitmap, flagsPosition, currentFlags);
                    currentFlags = 0;
                }

                currentFlags |= 1L << (int)programCounter;
                flagsPosition = programCounter;
                programCounter++;
            }
            else if ((uint)(op - PUSH1) <= PUSH32 - PUSH1)
            {
                programCounter += (nuint)op - PUSH1 + 2;
            }
            else
            {
                programCounter++;
            }
        }

        if (currentFlags != 0)
        {
            MarkJumpDestinations(bitmap, flagsPosition, currentFlags);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MatchBytes(ulong value)
    {
        ulong matches = ~(value | ((value & ByteLowBits) + ByteLowBits)) & ByteHighBits;
        return (uint)((matches * PackByteHighBits) >> 56);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsPushByte(ulong opCodes)
        => (~opCodes & (opCodes << 1) & (opCodes << 2) & ByteHighBits) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FirstSetBit(byte value)
    {
        int index = 0;
        if ((value & 0x0f) == 0)
        {
            index = 4;
            value >>= 4;
        }

        if ((value & 0x03) == 0)
        {
            index += 2;
            value >>= 2;
        }

        return index + 1 - (value & 1);
    }

    [SkipLocalsInit]
    private static void ProcessJumpDestinationBitmap_Byte(nuint programCounter, Span<long> bitmap, ReadOnlySpan<byte> code)
    {
        long currentFlags = 0;
        nuint flagsPosition = 0;
        nuint length = (nuint)code.Length;
        ref byte codeRef = ref MemoryMarshal.GetReference(code);
        while (programCounter < length)
        {
            int op = Unsafe.AddByteOffset(ref codeRef, programCounter);
            if ((uint)(op - JUMPDEST) > PUSH32 - JUMPDEST)
            {
                programCounter++;
                continue;
            }

            if (op == JUMPDEST)
            {
                if ((programCounter ^ flagsPosition) >> BitShiftPerInt64 != 0 && currentFlags != 0)
                {
                    MarkJumpDestinations(bitmap, flagsPosition, currentFlags);
                    currentFlags = 0;
                }

                currentFlags |= 1L << (int)programCounter;
                flagsPosition = programCounter;
                programCounter++;
            }
            else if (op >= PUSH1)
            {
                programCounter += (nuint)op - PUSH1 + 2;
            }
            else
            {
                programCounter++;
            }
        }

        if (currentFlags != 0)
        {
            MarkJumpDestinations(bitmap, flagsPosition, currentFlags);
        }
    }

    private const int STOP = (int)Instruction.STOP;
    private const int JUMP = (int)Instruction.JUMP;
    private const int JUMPI = (int)Instruction.JUMPI;
    private const int RETURN = (int)Instruction.RETURN;
    private const int REVERT = (int)Instruction.REVERT;
    private const int INVALID = (int)Instruction.INVALID;
    private const int SELFDESTRUCT = (int)Instruction.SELFDESTRUCT;

    /// <summary>The most an opcode that the headroom dispatch table runs without a gas test may charge.</summary>
    /// <remarks>The costliest such opcodes are ADDMOD and MULMOD; the table tests any costlier one as the checked table does.</remarks>
    internal const ulong HeadroomGasPerOpcode = GasCostOf.Mid;

    /// <summary>What a jump charges before the next gas test: its own cost and that of the JUMPDEST it steps past.</summary>
    /// <remarks>Covers JUMPI, the costlier of the two jumps.</remarks>
    internal const ulong HeadroomGasPerJump = GasCostOf.JumpI + GasCostOf.JumpDest;

    // Negative until computed. Threads that compute it at the same time compute the same value.
    private long _headroomGas = -1;

    /// <summary>
    /// Gas that pays for every charge the headroom dispatch table leaves untested between two of its gas tests, from
    /// wherever execution can enter the code; computed on first use.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The headroom table runs opcodes whose only charge is a fixed one of at most <see cref="HeadroomGasPerOpcode"/>
    /// without testing it, and the jumps charge themselves and the JUMPDEST they step past without testing either. Every
    /// other opcode that continues tests its own charges as the checked table does. The jumps and those opcodes then
    /// compare the gas left with this headroom and move the frame to the checked table once it falls below, and the
    /// dispatch loop compares it each time it enters the chain. So whenever a run of untested charges starts under the
    /// headroom table, at least this much gas is left.
    /// </para>
    /// <para>
    /// A run ends at a JUMP or a JUMPI, both of which compare after them, and at STOP, RETURN, REVERT, INVALID and
    /// SELFDESTRUCT, which halt in every fork. Execution enters code only at its start, at a JUMPDEST, at an EIP-7979
    /// CALLDEST or after a CALLSUB, and moves on past instructions that it ran, so after a JUMP or a halt it can only
    /// resume at a JUMPDEST or CALLDEST byte, and the bytes before one count nothing. Every other opcode counts
    /// <see cref="HeadroomGasPerOpcode"/>. The decoding steps over PUSH data, as the jump analysis does, and over valid
    /// EIP-8024 immediates, which hold no JUMPDEST or PUSH byte, so both decodings stay aligned.
    /// </para>
    /// </remarks>
    internal ulong HeadroomGas
    {
        get
        {
            long headroomGas = _headroomGas;
            if (headroomGas < 0)
                _headroomGas = headroomGas = (long)ComputeHeadroomGas(MachineCode.Span);
            return (ulong)headroomGas;
        }
    }

    /// <summary>The largest sum of untested charges any run of <paramref name="code"/> can make; see <see cref="HeadroomGas"/>.</summary>
    internal static ulong ComputeHeadroomGas(ReadOnlySpan<byte> code)
    {
        ulong headroom = 0;
        ulong run = 0;
        bool reachable = true;
        for (int pc = 0; pc < code.Length; pc++)
        {
            int op = code[pc];
            if ((uint)(op - PUSH1) <= PUSH32 - PUSH1)
            {
                if (reachable)
                    run += HeadroomGasPerOpcode;
                pc += op - PUSHx;
            }
            else if (!reachable)
            {
                if (op is JUMPDEST or CALLDEST)
                {
                    reachable = true;
                    run = HeadroomGasPerOpcode;
                }
            }
            else if (op is JUMP or JUMPI)
            {
                headroom = Math.Max(headroom, run + HeadroomGasPerJump);
                run = 0;
                reachable = op == JUMPI;
            }
            else if (HaltsInEveryFork(op))
            {
                headroom = Math.Max(headroom, run);
                run = 0;
                reachable = false;
            }
            else
            {
                run += HeadroomGasPerOpcode;
                if (pc + 1 < code.Length && IsEip8024Immediate(op, code[pc + 1]))
                    pc++;
            }
        }

        return Math.Max(headroom, run);
    }

    /// <summary>Whether <paramref name="op"/> halts the frame in every fork, ending a run of <see cref="HeadroomGas"/>.</summary>
    internal static bool HaltsInEveryFork(int op) => op is STOP or RETURN or REVERT or INVALID or SELFDESTRUCT;

    // Volatile for the same cross-thread publication as the bitmaps. One per bitmap a frame may validate its jumps
    // against: the plain one, and the EIP-7979 one where the code holds a CALLDEST. Each is built once, by the thread
    // that claims it; until it is published, frames run as if the code had none.
    private volatile StackEntryMap? _stackEntryMap;
    private volatile StackEntryMap? _callStackEntryMap;
    private int _stackEntryMapClaimed;
    private int _callStackEntryMapClaimed;

    /// <summary>
    /// The stack fits of the code's stretches, indexed by <paramref name="bitmap"/>, the jump destinations the frame
    /// validates against; null while no map over it is built. Never builds one.
    /// </summary>
    internal StackEntryMap? FindStackEntryMap(long[] bitmap)
    {
        StackEntryMap? map = _stackEntryMap;
        if (map is not null && ReferenceEquals(map.Bitmap, bitmap))
            return map;
        map = _callStackEntryMap;
        if (map is not null && ReferenceEquals(map.Bitmap, bitmap))
            return map;
        return ReferenceEquals(bitmap, _emptyJumpDestinationBitmap) ? StackEntryMap.None : null;
    }

    /// <summary>Builds and publishes the map over <paramref name="bitmap"/>, unless a thread already claimed it.</summary>
    /// <returns>Whether this call built it.</returns>
    internal bool TryBuildStackEntryMap(long[] bitmap)
    {
        if (ReferenceEquals(bitmap, _emptyJumpDestinationBitmap))
            return false;

        bool plain = ReferenceEquals(bitmap, JumpDestinationBitmap);
        if (Interlocked.CompareExchange(ref plain ? ref _stackEntryMapClaimed : ref _callStackEntryMapClaimed, 1, 0) != 0)
            return false;

        StackEntryMap map = StackEntryMap.Create(MachineCode.Span, bitmap);
        if (plain)
            _stackEntryMap = map;
        else
            _callStackEntryMap = map;
        return true;
    }
}
