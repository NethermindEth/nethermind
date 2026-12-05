// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    // Untraced entries record the body they run while DescribeBodies builds a table, so a frame code runner sees the
    // interpreter's own per-fork choice of bodies.

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        OpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag>);
        if (TOpcode.HasUntracedFastPath && CarriesExecutionGas<TTracingInst>()
            && GetFastPathFallback<TOpcode, TTracingInst, TCancelable>() == 0)
            ThrowUnmappedFastPathFallback<TOpcode>();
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
            AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OffFlag>);
        if (TOpcode.HasUntracedFastPath && CarriesExecutionGas<TTracingInst>())
            ThrowUnsupportedTerminatingFastPath<TOpcode>();
        if (!TTracingInst.IsActive)
            RecordBody<TOpcode>((nint)handler, OpcodeFlow.Terminates);
        return handler;
    }

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        JumpIfOpcodeHandler<TTracingInst, TCancelable>()
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<TTracingInst, TCancelable>);
        if (!TTracingInst.IsActive)
            RecordJumpIf((nint)handler);
        return handler;
    }

    /// <summary>Returns the named handler pointer without recording into <c>DescribeBodies</c>, so it inlines into fast-path misses.</summary>
    /// <remarks>Matched by name in <c>Nethermind.Evm.Fody.ModuleWeaver</c> and rewritten to the per-opcode named handler.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        RawOpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag =>
        AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag>);

    /// <summary>Returns the plain handler for a fast-path opcode body without a table lookup.</summary>
    /// <remarks>Matched by name in <c>Nethermind.Evm.Fody.ModuleWeaver</c> so fallback targets are validated separately from table coverage.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint GetFastPathFallback<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if (typeof(TOpcode) == typeof(MLoadOpcode<TTracingInst, OnFlag>))
            return (nint)RawOpcodeHandler<MLoadOpcode<TTracingInst, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(MStoreOpcode<TTracingInst, OnFlag>))
            return (nint)RawOpcodeHandler<MStoreOpcode<TTracingInst, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(MStore8Opcode<TTracingInst, OnFlag>))
            return (nint)RawOpcodeHandler<MStore8Opcode<TTracingInst, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(MCopyOpcode<TTracingInst, OnFlag>))
            return (nint)RawOpcodeHandler<MCopyOpcode<TTracingInst, OffFlag>, TTracingInst, TCancelable>();

        return 0;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnmappedFastPathFallback<TOpcode>() =>
        throw new InvalidOperationException($"Fast-path opcode body {typeof(TOpcode).Name} has no mapped plain fallback handler.");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnsupportedTerminatingFastPath<TOpcode>() =>
        throw new InvalidOperationException($"Terminating opcode body {typeof(TOpcode).Name} cannot use an untraced fast path.");
}
