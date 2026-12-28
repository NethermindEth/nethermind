// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    private static nint GetPrepaidHandler<TOpcode>() where TOpcode : struct, IOpcodeBody
    {
        if (typeof(TGasPolicy) != typeof(EthereumGasPolicy)) return 0;
        if (typeof(TOpcode) != typeof(Push2Opcode<OffFlag, OffFlag>) &&
            (!TOpcode.HasCheckedBody || TOpcode.MayJump || TOpcode.FixedGasCost == ulong.MaxValue))
            return 0;

        nint handler = (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecutePrepaid<TOpcode>;
        if (!RuntimeFeature.IsDynamicCodeSupported)
            EnsureThinHandler(handler);
        return handler;
    }

    private static partial class RawCalliHelper
    {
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
