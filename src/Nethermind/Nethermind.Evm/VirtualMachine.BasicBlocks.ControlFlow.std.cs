// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Nethermind.Core;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    private static partial class RawCalliHelper
    {
        /// <summary>Tests a GT pivot or one or three consecutive EQ arms, leaving the selector on the stack.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType DirectSelect<TArms>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TArms : struct, EvmInstructions.IOpCount
        {
            int arms = TArms.Count == 3 ? 3 : 1;
            if (!FitsStack(stack.Head, 1, 2) || gas < (ulong)arms * BasicBlockProgram.SelectorGas + GasCostOf.JumpDest)
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            ref readonly UInt256 selector = ref Unsafe.As<byte, UInt256>(ref stack.PeekBytesByRefUnchecked());
            ulong low = selector.u0;
            if (((low >> 32) | selector.u1 | selector.u2 | selector.u3) != 0) goto Miss;

            int used = 1;
            ref byte immediate = ref Unsafe.Add(ref stack.Code, pc + 2);
            uint first = Unsafe.ReadUnaligned<uint>(ref immediate);
            if (TArms.Count == 0)
            {
                // PUSH4 is on top, so GT branches only when the selector is strictly below the pivot.
                if (BinaryPrimitives.ReverseEndianness(first) <= low) goto Miss;
            }
            else
            {
                uint key = BinaryPrimitives.ReverseEndianness((uint)low);
                if (key != first)
                {
                    if (arms == 1) goto Miss;
                    if (key == Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref immediate, BasicBlockProgram.SelectorBytes))) used = 2;
                    else if (key == Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref immediate, 2 * BasicBlockProgram.SelectorBytes))) used = 3;
                    else goto Miss;
                }
            }

            pc = (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref stack.Code, pc + (used - 1) * BasicBlockProgram.SelectorBytes + 8)) + 1;
            gas -= (ulong)used * BasicBlockProgram.SelectorGas + GasCostOf.JumpDest;
            count += used * BasicBlockProgram.SelectorOps + 1;
            if (count >= state.CancellationPollAt)
                return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));

        Miss:
            pc += arms * BasicBlockProgram.SelectorBytes;
            gas -= (ulong)arms * BasicBlockProgram.SelectorGas;
            count += arms * BasicBlockProgram.SelectorOps;
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));
        }

        /// <summary>Pushes the first four bytes of CALLDATALOAD(0), right-padded with zeros for short input.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType DirectExtract(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            bool push0 = Unsafe.Add(ref stack.Code, pc) == (byte)Instruction.PUSH0;
            ulong cost = 3 * GasCostOf.VeryLow + (push0 ? GasCostOf.Base : GasCostOf.VeryLow);
            if (!FitsStack(stack.Head, 0, 2) || gas < cost)
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            ref byte input = ref Unsafe.AsRef(in stack.InputData);
            nint length = stack.InputDataLength;
            uint selector;
            if (length >= sizeof(uint))
                selector = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref input));
            else if (length >= 2)
            {
                selector = (uint)EvmStack.ReadPush2(ref input) << 16;
                if (length == 3) selector |= (uint)Unsafe.Add(ref input, 2) << 8;
            }
            else
                selector = length == 0 ? 0u : (uint)input << 24;

            _ = stack.PushUInt32<OffFlag, OffFlag>(selector);
            pc += push0 ? 5 : 6;
            return TailDispatch(ref stack, gas - cost, ref state, pc, count + 4, NextHandler(ref stack, ref state, pc));
        }

        /// <summary>Replaces a dynamic return address with the top word and jumps past the landed marker.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType DirectReturn<TShape>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TShape : struct, EvmInstructions.IOpCount
        {
            // The PUSH/DUP2 prefixes need two temporary slots even though they return just the original top value.
            int depth = TShape.Count switch { 5 or 6 => 1, 7 => 3, _ => TShape.Count };
            int peak = TShape.Count is 5 or 6 ? 2 : 0;
            int shuffleOps = TShape.Count switch { 1 => 1, 5 or 6 => 7, 7 => 5, _ => TShape.Count + 1 };
            ulong cost = GasCostOf.Jump + GasCostOf.JumpDest + (TShape.Count switch
            {
                1 => GasCostOf.VeryLow,
                5 => 4 * GasCostOf.VeryLow + 3 * GasCostOf.Base,
                6 => 5 * GasCostOf.VeryLow + 2 * GasCostOf.Base,
                7 => 3 * GasCostOf.VeryLow + 2 * GasCostOf.Base,
                _ => 2 * GasCostOf.VeryLow + (ulong)(TShape.Count - 1) * GasCostOf.Base
            });
            nint head = stack.Head;
            nint targetSlot = head - depth - 1;
            if ((nuint)targetSlot >= (uint)(EvmStack.MaxStackSize - depth - 1 - peak) || gas < cost) goto Plain;

            ref byte slot = ref Unsafe.Add(ref stack.StackBase, targetSlot * EvmStack.WordSize);
            ref readonly UInt256 target = ref Unsafe.As<byte, UInt256>(ref slot);
            ulong destination = target.u0;
            if (((destination >> 32) | target.u1 | target.u2 | target.u3) != 0) goto Plain;
            long[] bitmap = stack.JumpDestinationBitmap;
            uint index = (uint)destination >> 6;
            if (index >= (uint)bitmap.Length || (bitmap[index] & (1L << (int)destination)) == 0) goto Plain;

            Unsafe.WriteUnaligned(ref slot, Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Add(ref slot, depth * EvmStack.WordSize)));
            stack.Head = targetSlot + 1;
            pc = (nint)destination + 1;
            gas -= cost;
            count += shuffleOps + 2;
            if (count >= state.CancellationPollAt)
                return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        /// <summary>Runs a complete PUSH2 known not to precede a jump.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType Push2(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            if (stack.Head >= EvmStack.MaxStackSize - 1 || gas < GasCostOf.VeryLow)
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            _ = stack.PushUInt64<OffFlag, OffFlag>(EvmStack.ReadPush2(ref Unsafe.Add(ref stack.Code, pc + 1)));
            pc += 3;
            return TailDispatch(ref stack, gas - GasCostOf.VeryLow, ref state, pc, count + 1, NextHandler(ref stack, ref state, pc));
        }

        /// <summary>Runs a PUSH1 or PUSH2 jump, optionally preceded by a discarded push.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ImmediateJump<TWidth, TConditional>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TWidth : struct, EvmInstructions.IOpCount
            where TConditional : struct, IFlag
        {
            nint jumpPc = TWidth.Count == 0
                ? pc + (nint)Unsafe.Add(ref stack.Code, pc) + (2 - (byte)Instruction.PUSH0)
                : pc;
            ref byte jumpPush = ref Unsafe.Add(ref stack.Code, jumpPc);

            // Discarded PUSH and POP prefixes share a dispatch slot for both jump kinds.
            bool conditional = TWidth.Count == 0
                ? Unsafe.Add(ref jumpPush, (nint)jumpPush + (1 - (byte)Instruction.PUSH0)) == (byte)Instruction.JUMPI
                : TConditional.IsActive;
            ulong cost = GasCostOf.VeryLow + (conditional ? GasCostOf.JumpI : GasCostOf.Jump) + GasCostOf.JumpDest
                + (TWidth.Count == 0 ? GasCostOf.VeryLow + GasCostOf.Base : 0);
            if (!FitsStack(stack.Head, conditional ? 1 : 0, 1) || gas < cost)
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            if (conditional && EvmStack.IsSlotZero(ref stack.PopBytesByRefUnchecked()))
            {
                pc = jumpPc + (TWidth.Count == 0
                    ? (nint)jumpPush + (2 - (byte)Instruction.PUSH0)
                    : TWidth.Count + 2);
                return TailDispatch(ref stack, gas - (cost - GasCostOf.JumpDest), ref state, pc,
                    count + (TWidth.Count == 0 ? 4 : 2), NextHandler(ref stack, ref state, pc));
            }

            gas -= cost;
            count += TWidth.Count == 0 ? 5 : 3;
            pc = (TWidth.Count == 2 || (TWidth.Count == 0 && jumpPush == (byte)Instruction.PUSH2)
                ? (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref jumpPush, 1))
                : Unsafe.Add(ref jumpPush, 1)) + 1;
            if (count >= state.CancellationPollAt)
                return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));
        }

        /// <summary>Runs a prevalidated PUSH2 jump preceded by a return PC and optional arguments, or a PUSH1 ADD.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType DirectCall<TShape>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TShape : struct, EvmInstructions.IOpCount
        {
            int prefixBytes = TShape.Count switch { 3 => 1, 4 => 2, _ => 0 };
            bool duplicate = TShape.Count is 2 or 3 or 4;
            int setupOps = TShape.Count switch { 1 => 1, 2 or 5 => 2, _ => 3 };
            int setupBytes = duplicate ? 4 + prefixBytes : 3;
            ref byte code = ref stack.Code;
            int dupOffset = duplicate ? Unsafe.Add(ref code, pc + prefixBytes + 3) & 15 : 0;
            // DUP may read the return PC or the preceding literal instead of an incoming stack word.
            int inputs = duplicate
                ? (prefixBytes == 0 ? dupOffset : Math.Max(0, dupOffset - 1))
                : TShape.Count == 5 ? 1 : 0;
            int peak = TShape.Count == 5 ? 1 : setupOps + 1;
            ulong cost = (ulong)(setupOps + 1) * GasCostOf.VeryLow + GasCostOf.Jump + GasCostOf.JumpDest
                - (prefixBytes == 1 ? GasCostOf.VeryLow - GasCostOf.Base : 0);
            nint head = stack.Head;
            if (head < inputs || (nuint)head >= (uint)(EvmStack.MaxStackSize - peak) || gas < cost)
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            if (TShape.Count == 5)
            {
                ref byte top = ref Unsafe.Add(ref stack.StackBase, (head - 1) * EvmStack.WordSize);
                AddByte(ref top, ref top, Unsafe.Add(ref code, pc + 1), inPlace: true);
            }
            else
            {
                ref byte dest = ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize);
                if (prefixBytes != 0)
                {
                    EvmStack.WriteSmallWordToSlot(ref dest, prefixBytes == 1 ? 0UL : Unsafe.Add(ref code, pc + 1));
                    dest = ref Unsafe.Add(ref dest, EvmStack.WordSize);
                }
                EvmStack.WriteSmallWordToSlot(ref dest, EvmStack.ReadPush2(ref Unsafe.Add(ref code, pc + prefixBytes + 1)));
                if (duplicate)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dest, EvmStack.WordSize),
                        Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Subtract(ref dest, dupOffset * EvmStack.WordSize)));
                }
                stack.Head = head + setupOps;
            }

            pc = (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref code, pc + setupBytes + 1)) + 1;
            gas -= cost;
            count += setupOps + 3;
            if (count >= state.CancellationPollAt)
                return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));
        }

        // Without SIMD the byte vector comparison tests each byte separately.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool EqualWords(ref byte left, ref byte right)
        {
            if (Avx.IsSupported)
            {
                Vector256<byte> diff = Vector256.LoadUnsafe(ref left) ^ Vector256.LoadUnsafe(ref right);
                return Avx.TestZ(diff, diff);
            }
            return Vector128.IsHardwareAccelerated
                ? Unsafe.ReadUnaligned<EvmWord>(ref left) == Unsafe.ReadUnaligned<EvmWord>(ref right)
                : Unsafe.As<byte, UInt256>(ref left) == Unsafe.As<byte, UInt256>(ref right);
        }

        /// <summary>Tests up to two DUP operands and an optional comparison and ISZERO before PUSH2 (or PUSH1 when enabled) JUMPI.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType DirectBranch<TDups, TTest, TInvert, TAllowPush1>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TDups : struct, EvmInstructions.IOpCount
            where TTest : struct
            where TInvert : struct, IFlag
            where TAllowPush1 : struct, IFlag
        {
            bool compare = typeof(TTest) != typeof(OffFlag);
            int operands = compare ? 2 : 1;
            int setupOps = TDups.Count + (compare ? 1 : 0) + (TInvert.IsActive ? 1 : 0);
            ulong cost = (ulong)(setupOps + 1) * GasCostOf.VeryLow + GasCostOf.JumpI + GasCostOf.JumpDest;
            int peak = TDups.Count + (compare ? 0 : 1);
            nint head = stack.Head;
            bool take;
            if (TDups.Count == 0)
            {
                if (gas < cost || !FitsStack(head, operands, peak)) goto Plain;
                nint newHead = head - operands;
                stack.Head = newHead;
                ref byte right = ref Unsafe.Add(ref stack.StackBase, newHead * EvmStack.WordSize);
                if (compare)
                {
                    ref byte left = ref Unsafe.Add(ref right, EvmStack.WordSize);
                    take = typeof(TTest) == typeof(EvmInstructions.OpBitwiseEq)
                        ? EqualWords(ref left, ref right)
                        : typeof(TTest) == typeof(EvmInstructions.OpLt)
                            ? EvmInstructions.CompareWords<EvmInstructions.OpLt>(ref Unsafe.As<byte, ulong>(ref left), ref Unsafe.As<byte, ulong>(ref right))
                            : EvmInstructions.CompareWords<EvmInstructions.OpGt>(ref Unsafe.As<byte, ulong>(ref left), ref Unsafe.As<byte, ulong>(ref right));
                }
                else
                {
                    take = !EvmStack.IsSlotZero(ref right);
                }
            }
            else
            {
                nint leftSlot;
                nint rightSlot = 0;
                if (TDups.Count == 1 && compare)
                {
                    leftSlot = head - 1 - (Unsafe.Add(ref stack.Code, pc) & 15);
                    if (gas < cost || (nuint)(leftSlot | head) >= EvmStack.MaxStackSize - 1) goto Plain;
                }
                else
                {
                    if (gas < cost || (nuint)head >= (uint)(EvmStack.MaxStackSize - peak)) goto Plain;
                    if (TDups.Count == 1)
                    {
                        leftSlot = head - 1 - (Unsafe.Add(ref stack.Code, pc) & 15);
                        if (leftSlot < 0) goto Plain;
                    }
                    else
                    {
                        // The second DUP reads past the first copy. DUP2 now selects the original top.
                        ushort pair = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, pc));
                        rightSlot = head - 1 - (pair & 15);
                        leftSlot = head - ((pair >> 8) & 15);
                        if ((leftSlot | rightSlot) < 0) goto Plain;
                    }
                }

                if (TDups.Count != operands) stack.Head = head - (operands - TDups.Count);

                ref byte left = ref Unsafe.Add(ref stack.StackBase, leftSlot * EvmStack.WordSize);
                if (compare)
                {
                    nint actualRight = TDups.Count == 2 ? rightSlot : head - (2 - TDups.Count);
                    ref byte right = ref Unsafe.Add(ref stack.StackBase, actualRight * EvmStack.WordSize);
                    take = typeof(TTest) == typeof(EvmInstructions.OpBitwiseEq)
                        ? EqualWords(ref left, ref right)
                        : typeof(TTest) == typeof(EvmInstructions.OpLt)
                            ? EvmInstructions.CompareWords<EvmInstructions.OpLt>(ref Unsafe.As<byte, ulong>(ref left), ref Unsafe.As<byte, ulong>(ref right))
                            : EvmInstructions.CompareWords<EvmInstructions.OpGt>(ref Unsafe.As<byte, ulong>(ref left), ref Unsafe.As<byte, ulong>(ref right));
                }
                else take = !EvmStack.IsSlotZero(ref left);
            }

            if (TInvert.IsActive ? !take : take)
            {
                gas -= cost;
                count += setupOps + 3;
                if (TAllowPush1.IsActive)
                {
                    ref byte push = ref Unsafe.Add(ref stack.Code, pc + setupOps);
                    pc = (push == (byte)Instruction.PUSH2
                        ? (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref push, 1))
                        : Unsafe.Add(ref push, 1)) + 1;
                }
                else
                {
                    pc = (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref stack.Code, pc + setupOps + 1)) + 1;
                }
                if (count >= state.CancellationPollAt)
                    return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
            }
            else
            {
                gas -= cost - GasCostOf.JumpDest;
                count += setupOps + 2;
                if (TAllowPush1.IsActive)
                {
                    // PUSH1 (0x60) advances by setupOps + 3; PUSH2 (0x61) advances by setupOps + 4.
                    pc += (nint)Unsafe.Add(ref stack.Code, pc + setupOps) + (setupOps + 2 - (byte)Instruction.PUSH0);
                }
                else
                {
                    pc += setupOps + 4;
                }
            }
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }
    }
}
