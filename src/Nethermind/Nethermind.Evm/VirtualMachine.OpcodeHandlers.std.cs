// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    // Untraced entries record the body they run while DescribeBodies builds a table, so a frame code runner sees the
    // interpreter's own per-fork choice of bodies.

    /// <summary>Set only while <see cref="GenerateHeadroomHandlers{TCancelable}"/> builds its table, which then records each headroom entry here.</summary>
    /// <remarks>
    /// While it is set, every factory that hands out a continuing handler hands out its headroom form instead; a
    /// terminating handler never dispatches, so the two tables share it.
    /// </remarks>
    [System.ThreadStatic]
    private static HashSet<nint>? _headroomEntries;

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        OpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if (CarriesExecutionGas<TTracingInst>() && _headroomEntries is { } headroomEntries)
        {
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> headroom = RawCalliHelper.RunsUntested<TOpcode>()
                ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, UntestedHeadroomFlag>)
                : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, OnFlag>);
            headroomEntries.Add((nint)headroom);
            return headroom;
        }

        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, OffFlag>);
        if (!TTracingInst.IsActive)
            RecordBody<TOpcode>((nint)handler, OpcodeFlow.Continues);
        return handler;
    }

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        TerminatingOpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OffFlag, OffFlag>);
        if (!TTracingInst.IsActive)
            RecordBody<TOpcode>((nint)handler, OpcodeFlow.Terminates);
        return handler;
    }

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        JumpIfOpcodeHandler<TTracingInst, TCancelable>()
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if (CarriesExecutionGas<TTracingInst>() && _headroomEntries is { } headroomEntries)
        {
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> headroom =
                AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<TTracingInst, TCancelable, OnFlag>);
            headroomEntries.Add((nint)headroom);
            return headroom;
        }

        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<TTracingInst, TCancelable, OffFlag>);
        if (!TTracingInst.IsActive)
            RecordJumpIf((nint)handler);
        return handler;
    }
}
