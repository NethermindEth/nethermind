// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    private static nint GetPrepaidHandler<TOpcode>() where TOpcode : struct, IOpcodeBody
    {
        if (typeof(TGasPolicy) != typeof(EthereumGasPolicy)) return 0;
        if (typeof(TOpcode) != typeof(Push2Opcode<OffFlag, OffFlag>) &&
            (!TOpcode.HasCheckedBody || TOpcode.MayJump || TOpcode.FixedGasCost == ulong.MaxValue))
            return 0;

        delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType> entry =
            typeof(TOpcode) == typeof(Math2Opcode<EvmInstructions.OpMul, OffFlag>) ? &RawCalliHelper.ExecutePrepaidArithmetic<EvmInstructions.OpMul> :
            typeof(TOpcode) == typeof(Math2Opcode<EvmInstructions.OpDiv, OffFlag>) ? &RawCalliHelper.ExecutePrepaidArithmetic<EvmInstructions.OpDiv> :
            typeof(TOpcode) == typeof(Math2Opcode<EvmInstructions.OpMod, OffFlag>) ? &RawCalliHelper.ExecutePrepaidArithmetic<EvmInstructions.OpMod> :
            &RawCalliHelper.ExecutePrepaid<TOpcode>;
        nint handler = (nint)entry;
        if (!RuntimeFeature.IsDynamicCodeSupported)
            EnsureThinHandler(handler);
        return handler;
    }

    internal static nint MultiplyAddHandler =>
        (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteMultiplyAdd<OffFlag>;

    private static partial class RawCalliHelper
    {
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMultiplyAdd<TWide>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TWide : struct, IFlag
        {
            ref byte slot = ref Unsafe.Add(ref stack.StackBase, (stack.Head - 3) * EvmStack.WordSize);
            ref UInt256 accumulator = ref Unsafe.As<byte, UInt256>(ref slot);
            ref UInt256 right = ref Unsafe.Add(ref accumulator, 1);
            ref UInt256 left = ref Unsafe.Add(ref accumulator, 2);
            nint next;
            if (TWide.IsActive || (right.u1 | right.u2 | right.u3 | left.u1 | left.u2 | left.u3 | accumulator.u1 | accumulator.u2 | accumulator.u3) == 0)
            {
                if (TWide.IsActive)
                {
                    UInt256.Multiply(in left, in right, out UInt256 product);
                    UInt256.Add(in accumulator, in product, out accumulator);
                }
                else
                {
                    // The largest sum is 2^128 - 2^64. The accumulator's upper half is already zero.
                    Unsafe.WriteUnaligned(ref slot, Math.BigMul(left.u0, right.u0) + accumulator.u0);
                }

                stack.Head -= 2;
                pc += 2;
                next = *(nint*)cursor;
                cursor += sizeof(nint);
            }
            else
            {
                next = (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ExecuteMultiplyAdd<OnFlag>;
            }

            return TailDispatch(ref stack, gas, ref state, pc, cursor, next);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePrepaidArithmetic<TOpMath>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TOpMath : struct, EvmInstructions.IOpMath2Param
        {
            nint next;
            if (TryNarrowArithmetic<TOpMath>(ref stack, gas, pc, prepaid: true, out _))
            {
                pc++;
                next = *(nint*)cursor;
                cursor += sizeof(nint);
            }
            else
            {
                next = (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ExecutePrepaid<Math2Opcode<TOpMath, OffFlag>>;
            }

            return TailDispatch(ref stack, gas, ref state, pc, cursor, next);
        }

        /// <summary>Runs one instruction after the run's gas and stack checks have passed.</summary>
        /// <remarks>
        /// The driver keeps the handler stream pinned through its final transfer. The cursor points to the next
        /// handler. GAS can only end a run because the carried gas reflects the entire charge.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePrepaid<TOpcode>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TOpcode : struct, IOpcodeBody
        {
            nint next;
            if (typeof(TOpcode) == typeof(CallDataLoadOpcode<OffFlag, OnFlag>) && TOpcode.HasUntracedFastPath)
            {
                if (!CallDataLoadOpcode<OffFlag, OnFlag>.TryLoad(ref stack))
                {
                    next = (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ExecutePrepaid<CallDataLoadOpcode<OffFlag, OffFlag>>;
                    goto Dispatch;
                }
                pc++;
            }
            else if (typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>))
            {
                _ = stack.Push2Bytes<OffFlag, OffFlag>(ref Unsafe.Add(ref stack.Code, pc + 1));
                pc += 3;
            }
            else
            {
                pc++;
                LoadFixedGas(out TGasPolicy localGas, gas);
                ExecuteCheckedBodyAfterChecks<TOpcode>(ref stack, ref localGas, ref state, ref pc);
            }

            next = *(nint*)cursor;
            cursor += sizeof(nint);
        Dispatch:
            return TailDispatch(ref stack, gas, ref state, pc, cursor, next);
        }
    }
}
