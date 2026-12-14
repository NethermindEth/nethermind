// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm;

public static partial class EvmInstructions
{
    /// <summary>
    /// Interface for series of items based operations.
    /// The <c>Count</c> property specifies the expected number of items.
    /// </summary>
    public interface IOpCount
    {
        /// <summary>
        /// The number of items expected.
        /// </summary>
        abstract static int Count { get; }

        /// <summary>
        /// This is the default implementation for push operations.
        /// Pushes immediate data from the code onto the stack.
        /// If insufficient bytes are available, pads the value to the expected length.
        /// </summary>
        /// <remarks>When TCheckCode is inactive, the caller must have verified that the complete immediate is available.</remarks>
        /// <param name="stack">The execution stack.</param>
        /// <param name="programCounter">The program counter.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        abstract static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag;
    }

    // Some push operations override the default Push method to handle fixed-size optimizations.

    /// <summary>
    /// 0 item operations.
    /// </summary>
    public struct Op0 : IOpCount
    {
        public static int Count => 0;

        /// <summary>
        /// Push operation for zero
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        => stack.PushZero<TTracingInst, TCheckDepth>();
    }

    /// <summary>
    /// 1 item operations.
    /// </summary>
    public struct Op1 : IOpCount
    {
        const int Size = sizeof(byte);
        public static int Count => Size;

        /// <summary>
        /// Push operation for a single byte.
        /// If exactly one byte is available, it is pushed; otherwise, zero is pushed.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            // Determine how many bytes can be used from the code.
            nint usedFromCode = stack.CodeLength - programCounter;
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                stack.PushByte<TTracingInst, TCheckDepth>(Unsafe.Add(ref stack.Code, programCounter)) :
                stack.PushZero<TTracingInst, TCheckDepth>();
        }
    }

    /// <summary>
    /// 2 item operations.
    /// </summary>
    public struct Op2 : IOpCount
    {
        public static int Count => 2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        => throw new NotSupportedException($"Use the {nameof(InstructionPush2)} opcode instead");
    }

    /// <summary>
    /// Push operation for two bytes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    public static EvmExceptionType InstructionPush2<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        nint fusedOpCodeCount = 0;
        return InstructionPush2Core<TGasPolicy, TTracingInst, OnFlag, OffFlag, OffFlag>(ref stack, ref gas, ref vm, ref programCounter, ref fusedOpCodeCount);
    }

    /// <typeparam name="TCallSub">Whether an untraced EIP-7979 <c>CALLSUB</c> after the push runs fused with it.</typeparam>
    /// <typeparam name="TCarriedGas">Whether <paramref name="gas"/> holds only dispatch's carried gas; see <see cref="ChargeFixedGas"/>.</typeparam>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    internal static EvmExceptionType InstructionPush2Core<TGasPolicy, TTracingInst, TUseVmCounter, TCallSub, TCarriedGas>(ref EvmStack stack, ref TGasPolicy gas, ref VirtualMachine<TGasPolicy> vm, ref nint programCounter, ref nint fusedOpCodeCount)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TUseVmCounter : struct, IFlag
        where TCallSub : struct, IFlag
        where TCarriedGas : struct, IFlag =>
        InstructionPush2Core<TGasPolicy, TTracingInst, TUseVmCounter, TCallSub, TCarriedGas>(ref stack, ref gas, ref vm, ref programCounter, ref fusedOpCodeCount, out _);

    /// <typeparam name="TCallSub">Whether an untraced EIP-7979 <c>CALLSUB</c> after the push runs fused with it.</typeparam>
    /// <typeparam name="TCarriedGas">Whether <paramref name="gas"/> holds only dispatch's carried gas; see <see cref="ChargeFixedGas"/>.</typeparam>
    /// <param name="tookJump">When the call returns <see cref="EvmExceptionType.None"/>, <see langword="true"/> if a fused jump or <c>CALLSUB</c> transferred control; <see langword="false"/> for an unfused push or untaken <c>JUMPI</c>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    internal static EvmExceptionType InstructionPush2Core<TGasPolicy, TTracingInst, TUseVmCounter, TCallSub, TCarriedGas>(ref EvmStack stack, ref TGasPolicy gas, ref VirtualMachine<TGasPolicy> vm, ref nint programCounter, ref nint fusedOpCodeCount, out bool tookJump)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TUseVmCounter : struct, IFlag
        where TCallSub : struct, IFlag
        where TCarriedGas : struct, IFlag
    {
        const int Size = sizeof(ushort);
        tookJump = false;
        // Deduct a very low gas cost for the push operation.
        if (!ChargeFixedGas<TGasPolicy, VeryLowGasCost, TCarriedGas>(ref gas)) return EvmExceptionType.OutOfGas;
        // Retrieve the code segment containing immediate data. Untraced code is padded, so the immediate and
        // the next opcode are readable even past the end: a truncated immediate reads zeros and is followed by STOP.
        ref byte bytes = ref stack.Code;
        nint remainingCode = stack.CodeLength - programCounter;
        Instruction nextInstruction;
        // A following jump or implicit STOP does not exempt PUSH2 from the stack limit.
        if (!TTracingInst.IsActive && stack.Head >= EvmStack.MaxStackSize - 1)
        {
            programCounter += Size;
            return EvmExceptionType.StackOverflow;
        }
        if (!TTracingInst.IsActive &&
            (TCallSub.IsActive
                // Non-short-circuit so the common unfused case takes one branch. The flag-off arm stays short-circuit,
                // which the JIT compiles to tighter code there.
                ? ((nextInstruction = (Instruction)Unsafe.Add(ref bytes, programCounter + Size)) is Instruction.JUMP or Instruction.JUMPI)
                    | nextInstruction == Instruction.CALLSUB
                : (nextInstruction = (Instruction)Unsafe.Add(ref bytes, programCounter + Size)) is Instruction.JUMP or Instruction.JUMPI))
        {
            // If next instruction is a JUMP we can skip the PUSH+POP from stack
            ushort destination = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref bytes, programCounter));
            destination = BinaryPrimitives.ReverseEndianness(destination);
            // With lazy analysis the destination may not be analyzed yet, and analyzing it here would put a call into
            // this handler, so unless a JUMPI will not be taken, and so never validates it, the push and the jump run
            // unfused and the jump handler does the analysis. Either way the gas, the stack and the outcome are the
            // same.
            if (EvmStack.AnalyzesJumpDestinationsLazily && !stack.IsKnownJumpDestination(destination)
                && !(nextInstruction == Instruction.JUMPI && stack.PeekUInt256IsZero()))
                goto Unfused;

            if (nextInstruction == Instruction.JUMP)
            {
                IncrementFusedOpCodeCount<TGasPolicy, TUseVmCounter>(ref vm, ref fusedOpCodeCount);
                if (!ChargeFixedGas<TGasPolicy, JumpGasCost, TCarriedGas>(ref gas)) return EvmExceptionType.OutOfGas;
            }
            else if (TCallSub.IsActive && nextInstruction == Instruction.CALLSUB)
            {
                IncrementFusedOpCodeCount<TGasPolicy, TUseVmCounter>(ref vm, ref fusedOpCodeCount);
                if (!ChargeFixedGas<TGasPolicy, CallSubGasCost, TCarriedGas>(ref gas)) return EvmExceptionType.OutOfGas;
                // The return address is the instruction after CALLSUB.
                programCounter += Size + 1;
                tookJump = true;
                return CallSubTo<TGasPolicy, OnFlag, TUseVmCounter, TCarriedGas>(
                    ref stack, ref gas, vm, JumpDestination((int)destination, ref stack), ref programCounter, ref fusedOpCodeCount);
            }
            else
            {
                IncrementFusedOpCodeCount<TGasPolicy, TUseVmCounter>(ref vm, ref fusedOpCodeCount);
                if (!ChargeFixedGas<TGasPolicy, JumpIGasCost, TCarriedGas>(ref gas)) return EvmExceptionType.OutOfGas;
                if (!stack.EnsureDepth(1)) goto StackUnderflow;
                if (EvmStack.IsSlotZero(ref stack.PopBytesByRefUnchecked()))
                {
                    // Move forward by 2 bytes + JUMPI
                    programCounter += Size + 1;
                    goto Success;
                }
            }

            // Validate the jump destination and update the program counter if valid.
            // With lazy analysis it was validated before fusing.
            nint jumpTarget = EvmStack.AnalyzesJumpDestinationsLazily ? destination : JumpDestination((int)destination, ref stack);
            if (jumpTarget < 0)
                goto InvalidJumpDestination;
            // Skip the JUMPDEST byte we just validated, charging its gas and count here.
            programCounter = jumpTarget + 1;
            IncrementFusedOpCodeCount<TGasPolicy, TUseVmCounter>(ref vm, ref fusedOpCodeCount);
            if (!ChargeFixedGas<TGasPolicy, JumpDestGasCost, TCarriedGas>(ref gas)) return EvmExceptionType.OutOfGas;

            tookJump = true;
            goto Success;
        }

    Unfused:
        ref byte start = ref Unsafe.Add(ref bytes, programCounter);
        EvmExceptionType result;
        if (!TTracingInst.IsActive || remainingCode >= Size)
        {
            // The untraced prelude already checked capacity; only traced execution needs the push's depth check.
            result = stack.Push2Bytes<TTracingInst, TTracingInst>(ref start);
        }
        else if (remainingCode == Op1.Count)
        {
            result = stack.PushUInt32<TTracingInst, OnFlag>((uint)start << 8);
        }
        else
        {
            // Fallback when immediate data is incomplete.
            result = stack.PushZero<TTracingInst, OnFlag>();
        }
        programCounter += Size;
        return result;
    Success:
        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    InvalidJumpDestination:
        return EvmExceptionType.InvalidJumpDestination;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void IncrementFusedOpCodeCount<TGasPolicy, TUseVmCounter>(ref VirtualMachine<TGasPolicy> vm, ref nint fusedOpCodeCount)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TUseVmCounter : struct, IFlag
    {
        if (DispatchFlags.CountOpcodes)
        {
            if (TUseVmCounter.IsActive)
                vm.OpCodeCount++;
            else
                fusedOpCodeCount++;
        }
    }

    /// <summary>
    /// 3 item operations.
    /// </summary>
    public struct Op3 : IOpCount
    {
        const int Size = 3;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 3-byte value (common case); otherwise padded push.
                stack.Push3Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 4 item operations.
    /// </summary>
    public struct Op4 : IOpCount
    {
        const int Size = 4;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 4-byte value (common case); otherwise padded push.
                stack.Push4Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 5 item operations.
    /// </summary>
    public struct Op5 : IOpCount
    {
        const int Size = 5;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 5-byte value (common case); otherwise padded push.
                stack.Push5Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 6 item operations.
    /// </summary>
    public struct Op6 : IOpCount
    {
        const int Size = 6;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 6-byte value (common case); otherwise padded push.
                stack.Push6Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 7 item operations.
    /// </summary>
    public struct Op7 : IOpCount
    {
        const int Size = 7;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 7-byte value (common case); otherwise padded push.
                stack.Push7Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 8 item operations.
    /// </summary>
    public struct Op8 : IOpCount
    {
        const int Size = 8;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 8-byte value (common case); otherwise padded push.
                stack.Push8Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 9 item operations.
    /// </summary>
    public struct Op9 : IOpCount
    {
        const int Size = 9;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                stack.Push9Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 10 item operations.
    /// </summary>
    public struct Op10 : IOpCount
    {
        const int Size = 10;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 10-byte value.
                stack.Push10Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 11 item operations.
    /// </summary>
    public struct Op11 : IOpCount
    {
        const int Size = 11;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 11-byte value.
                stack.Push11Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 12 item operations.
    /// </summary>
    public struct Op12 : IOpCount
    {
        const int Size = 12;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 12-byte value.
                stack.Push12Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 13 item operations.
    /// </summary>
    public struct Op13 : IOpCount
    {
        const int Size = 13;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 13-byte value.
                stack.Push13Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 14 item operations.
    /// </summary>
    public struct Op14 : IOpCount
    {
        const int Size = 14;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 14-byte value.
                stack.Push14Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 15 item operations.
    /// </summary>
    public struct Op15 : IOpCount
    {
        const int Size = 15;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 15-byte value.
                stack.Push15Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 16 item operations.
    /// </summary>
    public struct Op16 : IOpCount
    {
        const int Size = 16;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 16-byte value.
                stack.Push16Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 17 item operations.
    /// </summary>
    public struct Op17 : IOpCount
    {
        const int Size = 17;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 17-byte value.
                stack.Push17Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 18 item operations.
    /// </summary>
    public struct Op18 : IOpCount
    {
        const int Size = 18;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 18-byte value.
                stack.Push18Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 19 item operations.
    /// </summary>
    public struct Op19 : IOpCount
    {
        const int Size = 19;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 19-byte value.
                stack.Push19Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 20 item operations.
    /// </summary>
    public struct Op20 : IOpCount
    {
        const int Size = 20;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 20-byte value.
                stack.Push20Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 21 item operations.
    /// </summary>
    public struct Op21 : IOpCount
    {
        const int Size = 21;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 21-byte value.
                stack.Push21Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 22 item operations.
    /// </summary>
    public struct Op22 : IOpCount
    {
        const int Size = 22;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 22-byte value.
                stack.Push22Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 23 item operations.
    /// </summary>
    public struct Op23 : IOpCount
    {
        const int Size = 23;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 23-byte value.
                stack.Push23Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 24 item operations.
    /// </summary>
    public struct Op24 : IOpCount
    {
        const int Size = 24;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 24-byte value.
                stack.Push24Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 25 item operations.
    /// </summary>
    public struct Op25 : IOpCount
    {
        const int Size = 25;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 25-byte value.
                stack.Push25Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 26 item operations.
    /// </summary>
    public struct Op26 : IOpCount
    {
        const int Size = 26;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 26-byte value.
                stack.Push26Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 27 item operations.
    /// </summary>
    public struct Op27 : IOpCount
    {
        const int Size = 27;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 27-byte value.
                stack.Push27Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 28 item operations.
    /// </summary>
    public struct Op28 : IOpCount
    {
        const int Size = 28;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 28-byte value.
                stack.Push28Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 29 item operations.
    /// </summary>
    public struct Op29 : IOpCount
    {
        const int Size = 29;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 29-byte value.
                stack.Push29Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 30 item operations.
    /// </summary>
    public struct Op30 : IOpCount
    {
        const int Size = 30;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 30-byte value.
                stack.Push30Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 31 item operations.
    /// </summary>
    public struct Op31 : IOpCount
    {
        const int Size = 31;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 31-byte value.
                stack.Push31Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// 32 item operations.
    /// </summary>
    public struct Op32 : IOpCount
    {
        const int Size = 32;
        public static int Count => Size;

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Push<TTracingInst, TCheckDepth, TCheckCode>(ref EvmStack stack, nint programCounter)
            where TTracingInst : struct, IFlag
            where TCheckDepth : struct, IFlag
            where TCheckCode : struct, IFlag
        {
            nint usedFromCode = stack.CodeLength - programCounter;
            ref byte start = ref Unsafe.Add(ref stack.Code, programCounter);
            return !TCheckCode.IsActive || usedFromCode >= Size ?
                // Direct push of a 32-byte value.
                stack.Push32Bytes<TTracingInst, TCheckDepth>(ref start) :
                stack.PushBothPaddedBytes<TTracingInst, TCheckDepth>(ref start, (int)usedFromCode, Size);
        }
    }

    /// <summary>
    /// Handles the PUSH0 opcode which pushes a zero onto the stack.
    /// </summary>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">The gas state which is reduced by the operation's cost.</param>
    /// <returns><see cref="EvmExceptionType.None"/> on success.</returns>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionPush0<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        return stack.PushZero<TTracingInst, OnFlag>();
    }

    // ExecutionPadding leaves two readable bytes even after a truncated PUSH32.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ushort ReadPair(ref EvmStack stack, nint pc) =>
        Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, pc));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsDupMultiply(ushort pair)
    {
        const int dup1Mul = (byte)Instruction.DUP1 | (byte)Instruction.MUL << 8;
        return pair - dup1Mul is >= 1 and <= 15;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void MultiplyAfterPush32(ref EvmStack stack, ref ulong gas, ref nint pc, ref nint opCodeCount)
    {
        do
        {
            int offset = Unsafe.Add(ref stack.Code, pc) - (byte)Instruction.DUP1;
            // DUP still needs a free slot even though the fused path never writes it.
            const ulong cost = GasCostOf.VeryLow + GasCostOf.Low;
            if (stack.Head <= offset || stack.Head >= EvmStack.MaxStackSize - 1 || gas < cost) return;

            gas -= cost;
            pc += 2;
            opCodeCount += 2;

            byte consumer = Unsafe.Add(ref stack.Code, pc);
            if (consumer == (byte)Instruction.POP && gas >= GasCostOf.Base)
            {
                // POP discards the entire product. Only the stack height and accounting change.
                stack.Head--;
                gas -= GasCostOf.Base;
                pc++;
                opCodeCount++;
            }
            else
            {
                ref byte slot = ref stack.PeekBytesByRefUnchecked();
                ref UInt256 factor = ref Unsafe.As<byte, UInt256>(ref slot);
                UInt256.Multiply(in Unsafe.Subtract(ref factor, offset), in factor, out UInt256 product);
                if (consumer == (byte)Instruction.ADD && gas >= GasCostOf.VeryLow)
                {
                    ref UInt256 accumulator = ref Unsafe.As<byte, UInt256>(ref stack.Pop1Peek32BytesUnchecked());
                    UInt256.Add(in accumulator, in product, out accumulator);
                    gas -= GasCostOf.VeryLow;
                    pc++;
                    opCodeCount++;
                }
                else
                {
                    EvmStack.WriteUInt256ToSlot(ref slot, in product);
                }
            }

            // The product either kept the PUSH32 slot or freed it. DUP already checked room for one more.
            if (Unsafe.Add(ref stack.Code, pc) != (byte)Instruction.PUSH32 || gas < GasCostOf.VeryLow) return;

            _ = Op32.Push<OffFlag, OffFlag, OffFlag>(ref stack, pc + 1);
            gas -= GasCostOf.VeryLow;
            pc += 1 + Op32.Count;
            opCodeCount++;
        } while (IsDupMultiply(ReadPair(ref stack, pc)));
    }

    /// <summary>
    /// Executes a PUSH instruction.
    /// Reads immediate data of a fixed length from the code and pushes it onto the stack.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy implementation.</typeparam>
    /// <typeparam name="TOpCount">The push operation implementation defining the byte count.</typeparam>
    /// <typeparam name="TTracingInst">The tracing flag.</typeparam>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">The gas state which is reduced by the operation's cost.</param>
    /// <param name="programCounter">The program counter, advanced past the pushed bytes.</param>
    /// <returns><see cref="EvmExceptionType.None"/> on success.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionPush<TGasPolicy, TOpCount, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, ref nint programCounter)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCount : struct, IOpCount
        where TTracingInst : struct, IFlag
    {
        // Deduct a very low gas cost for the push operation.
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        // Use the push method defined by the specific push operation.
        EvmExceptionType result = TOpCount.Push<TTracingInst, OnFlag, OnFlag>(ref stack, programCounter);
        // Advance the program counter by the number of bytes consumed.
        programCounter += TOpCount.Count;
        return result;
    }

    /// <summary>
    /// Executes a DUP operation which duplicates the nth stack element.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy implementation.</typeparam>
    /// <typeparam name="TOpCount">The duplicate operation implementation that defines which element to duplicate.</typeparam>
    /// <typeparam name="TTracingInst">The tracing flag.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">The gas state which is reduced by the operation's cost.</param>
    /// <returns><see cref="EvmExceptionType.None"/> on success or <see cref="EvmExceptionType.StackUnderflow"/> if insufficient stack elements.</returns>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionDup<TGasPolicy, TOpCount, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCount : struct, IOpCount
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        return stack.Dup<TTracingInst, OnFlag>(TOpCount.Count);
    }

    /// <summary>
    /// Executes a SWAP operation which swaps the top element with the (n+1)th element.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy implementation.</typeparam>
    /// <typeparam name="TOpCount">The swap operation implementation that defines the swap depth.</typeparam>
    /// <typeparam name="TTracingInst">The tracing flag.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">The gas state which is reduced by the operation's cost.</param>
    /// <returns><see cref="EvmExceptionType.None"/> on success or <see cref="EvmExceptionType.StackUnderflow"/> if insufficient elements.</returns>
    [SkipLocalsInit]
    // Pinned: the dispatch loop stops inlining this two-statement body without the hint.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionSwap<TGasPolicy, TOpCount, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCount : struct, IOpCount
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        // Swap the top element with the (n+1)th element; ensure adequate stack depth.
        return stack.Swap<TTracingInst, OnFlag>(TOpCount.Count + 1);
    }

    /// <summary>
    /// EIP-8024: DUPN instruction.
    /// Duplicates a stack item based on an immediate operand with extended encoding.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionDupN<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, ref nint programCounter)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        return !TryDecodeSingle(ref stack, ref programCounter, out int depth)
            ? EvmExceptionType.BadInstruction
            : stack.Dup<TTracingInst, OnFlag>(depth);
    }

    /// <summary>
    /// EIP-8024: SWAPN instruction.
    /// Swaps top of stack with the Nth element, where N is decoded from the immediate.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionSwapN<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, ref nint programCounter)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        return !TryDecodeSingle(ref stack, ref programCounter, out int depth)
            ? EvmExceptionType.BadInstruction
            : stack.Swap<TTracingInst, OnFlag>(depth + 1);
    }

    /// <summary>
    /// EIP-8024: EXCHANGE instruction.
    /// Exchanges stack items at positions n and m from the top.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionExchange<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, ref nint programCounter)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        return !TryDecodePair(ref stack, ref programCounter, out int n, out int m)
            ? EvmExceptionType.BadInstruction
            : stack.Exchange<TTracingInst>(n, m);
    }

    /// <summary>Whether <paramref name="immediate"/> is a valid EIP-8024 <c>DUPN</c>/<c>SWAPN</c> immediate; 0x5b-0x7f are disallowed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsValidEip8024SingleImmediate(byte immediate) => (uint)(immediate - 0x5B) > 0x24;

    /// <summary>Whether <paramref name="immediate"/> is a valid EIP-8024 <c>EXCHANGE</c> immediate; 0x52-0x7f are disallowed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsValidEip8024PairImmediate(byte immediate) => (uint)(immediate - 0x52) > 0x2D;

    // EIP-8024 specifies that a missing immediate beyond end of code evaluates to zero.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ReadEip8024ImmediateOrZero(ref byte code, nint codeLength, nint programCounter)
        => programCounter < codeLength ? Unsafe.Add(ref code, programCounter) : (byte)0;

    /// <summary>
    /// Reads and decodes an immediate for EIP-8024 DUPN/SWAPN instructions.
    /// </summary>
    /// <remarks>
    /// Handles reading the immediate and advancing the program counter.
    /// Branchless formula: n = (x + 145) % 256.
    /// Valid range: 0-90 (n=145-235) and 128-255 (n=17-144).
    /// Disallowed range: 0x5b-0x7f (91-127) to avoid JUMPDEST/PUSH patterns.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDecodeSingle(ref EvmStack stack, ref nint programCounter, out int depth)
    {
        byte imm = ReadEip8024ImmediateOrZero(ref stack.Code, stack.CodeLength, programCounter);
        depth = (imm + 145) & 0xFF;

        if (!IsValidEip8024SingleImmediate(imm))
            return false;

        programCounter++;
        return true;
    }

    /// <summary>
    /// Reads and decodes an immediate for EIP-8024 EXCHANGE instruction.
    /// </summary>
    /// <remarks>
    /// Handles reading the immediate and advancing the program counter.
    /// Branchless formula: k = x ^ 143 (XOR with 0x8F).
    /// Valid range: 0-81 (k mapped via XOR) and 128-255. Invalid range: 82-127.
    /// Returns stack indices ready for direct use with stack.Exchange.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDecodePair(ref EvmStack stack, ref nint programCounter, out int n, out int m)
    {
        byte imm = ReadEip8024ImmediateOrZero(ref stack.Code, stack.CodeLength, programCounter);

        int k = imm ^ 0x8F;
        int q = k >> 4;
        int r = k & 0x0F;

        // mask = -1 if q < r, 0 otherwise
        int mask = (q - r) >> 31;

        // EIP-8024 base mapping (0-based stack): if (q < r) n=q+1, m=r+1 else n=r+1, m=29-q
        // Add +1 for 1-indexed stack positions used by Exchange: if (q < r) final_n=q+2, final_m=r+2; else final_n=r+2, final_m=30-q
        n = ((q & mask) | (r & ~mask)) + 2;
        m = (((r + 1) & mask) | ((29 - q) & ~mask)) + 1;

        if (!IsValidEip8024PairImmediate(imm))
            return false;

        programCounter++;
        return true;
    }

    /// <summary>
    /// Executes a LOG operation which records a log entry with topics and data.
    /// Pops data offset and length, then pops a fixed number of topics from the stack.
    /// Validates memory expansion and deducts gas accordingly.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy implementation.</typeparam>
    /// <typeparam name="TOpCount">Specifies the number of log topics (as defined by its Count property).</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">The gas state which is reduced by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if the log is successfully recorded; otherwise, an appropriate exception type such as
    /// <see cref="EvmExceptionType.StackUnderflow"/>, <see cref="EvmExceptionType.StaticCallViolation"/>, or <see cref="EvmExceptionType.OutOfGas"/>.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionLog<TGasPolicy, TOpCount>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCount : struct, IOpCount
    {
        VmState<TGasPolicy> vmState = vm.VmState;
        // Logging is not permitted in static call contexts.
        if (vmState.IsStatic)
        {
            // Geth raises write protection while executing LOG, after it prices the step.
            // Geth checks the stack first, but a static LOG missing operands halts with write protection here, as REVM does:
            // Taiko's zk gas (RevmFailedStepGas) charges a static violation REVM's static gas, and an underflow the LOG body.
            if (stack.Head < 2 + TOpCount.Count)
                vm.TraceOperationReady(0);
            else if (DispatchFlags.ConstTracing && (vm.IsTracingOperationGasCost || vm.IsTracingOperationStart))
                TraceStaticLogGasCost<TGasPolicy, TOpCount>(vm, in stack);
            goto StaticCallViolation;
        }

        // Pop memory offset and length for the log data.
        if (!stack.PopMemoryPositionAndUInt256(out UInt256 position, out UInt256 length)) goto StackUnderflow;

        // The number of topics is defined by the generic parameter.
        ulong topicsCount = (ulong)TOpCount.Count;
        ulong emissionCost = GasCostOf.Log + topicsCount * GasCostOf.LogTopic;
        if (DispatchFlags.ConstTracing && (vm.IsTracingOperationGasCost || vm.IsTracingOperationStart)
            && length <= (ulong.MaxValue - emissionCost) / GasCostOf.LogData)
            vm.TraceMemoryOperationGasCost(in position, in length, emissionCost + (ulong)length * GasCostOf.LogData);

        // Ensure that the memory expansion for the log data is accounted for.
        if (!TGasPolicy.UpdateMemoryCost(ref gas, in position, length, ref vmState.Memory)) goto OutOfGas;
        // Deduct gas for the log entry itself, including per-topic and per-byte data costs.
        ulong dataSize = (ulong)length;
        if (!TGasPolicy.TryConsumeLogEmission(ref gas, topicsCount, dataSize)) goto OutOfGas;

        if (vm.TxExecutionContext.SuppressLogs)
        {
            // Instruction tracers can inspect the expanded memory even when they do not collect logs.
            if (DispatchFlags.ConstTracing && vm.TxExecutionContext.MaterializeLogMemory)
                vmState.Memory.LoadSpanAfterGas(in position, in length);
            for (int i = 0; i < TOpCount.Count; i++)
                if (!stack.PopLimbo()) return TopicStackUnderflow(ref stack, i);
            return EvmExceptionType.None;
        }

        // Load the log data from memory, as the memory holds it: it is copied out below.
        Span<byte> data = vmState.Memory.LoadLaidOutSpanAfterGas(in position, in length);

        // Prepare the topics array by popping the corresponding number of words from the stack.
        Hash256[] topics = topicsCount == 0 ? [] : new Hash256[topicsCount];
        // Written through a span: an element store to a reference array checks its type at run time.
        Span<Hash256> topicsSpan = topics;
        for (int i = 0; i < topicsSpan.Length; i++)
        {
            if (!stack.PopWord256(out Span<byte> topic)) return TopicStackUnderflow(ref stack, i);
            // Topic 0 is the event signature, which repeats across logs, so its instance is shared.
            topicsSpan[i] = i == 0 ? LogTopicCache.Get(topic) : new Hash256(topic);
        }

        // Create a new log entry with the executing account, log data, and topics.
        LogEntry logEntry = new(
            vmState.Env.ExecutingAccount,
            data.Length == 0 ? []
                : EvmPooledMemory.IsSwizzled ? SwizzledMemory.ToArray(ref MemoryMarshal.GetReference(data), data.Length)
                : data.ToArray(),
            topics);

        vm.AddLog(logEntry);

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    StaticCallViolation:
        return EvmExceptionType.StaticCallViolation;
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    }

    /// <summary>Restores the depth a LOG started with when a topic is missing, so underflow diagnostics report it.</summary>
    /// <remarks>A topic pop fails only on an empty stack, after the data position and length and <paramref name="topicIndex"/> topics.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvmExceptionType TopicStackUnderflow(ref EvmStack stack, int topicIndex)
    {
        stack.Head = 2 + topicIndex;
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>Reports a static LOG's cost from the step, as Geth's dynamic gas function prices it before write protection.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceStaticLogGasCost<TGasPolicy, TOpCount>(VirtualMachine<TGasPolicy> vm, in EvmStack stack)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCount : struct, IOpCount
    {
        // Reads a copy, so the stack keeps its operands; the caller checked they are all there.
        EvmStack operands = stack;
        if (!operands.PopMemoryPositionAndUInt256(out UInt256 position, out UInt256 length))
            return;

        ulong emissionCost = GasCostOf.Log + (ulong)TOpCount.Count * GasCostOf.LogTopic;
        // Geth sizes the memory before its gas function prices it, and no gas limit pays an expansion past the
        // allocation cap, so such a step runs out of gas before it reaches write protection.
        if (!TryGetTraceMemorySize(in position, in length, out ulong size))
            vm.TraceOperationReady(emissionCost, "gas uint64 overflow");
        else if (size > 0x1FFFFFFFE0UL)
            vm.TraceOperationReady(emissionCost, "out of gas: gas uint64 overflow");
        else if (size > EvmPooledMemory.MaxMemorySize)
            vm.TraceOperationReady(emissionCost, "out of gas");
        else
            vm.TraceMemoryOperationGasCost(in position, in length, emissionCost + (ulong)length * GasCostOf.LogData);
    }
}
