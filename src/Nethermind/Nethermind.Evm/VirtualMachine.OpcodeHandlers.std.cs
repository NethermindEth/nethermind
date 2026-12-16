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

    /// <summary>Whether <typeparamref name="TOpcode"/> under <see cref="ActionTracingFlag"/> can reuse the warmed <see cref="OffFlag"/> handler.</summary>
    /// <remarks>
    /// Dedicated <see cref="ActionTracingFlag"/> handlers are needed only when dispatch emits action-underflow details
    /// or tail-calls a fast-path fallback that does: unchecked fast-path bodies, unchecked bodies whose dispatch reports underflow
    /// (not <c>ReportsOwnUnderflow</c>, with <c>StackInputs &gt; 0</c> or continuing <c>TraceStackInputs</c>), and checked
    /// bodies with stack inputs under gas policies that do not carry execution gas. Under <see cref="GasPolicy.EthereumGasPolicy"/>,
    /// checked opcodes fail through <c>FailCheckedOpcode</c> and <c>ReportsOwnUnderflow</c> bodies (such as the CALL family)
    /// report dynamically inside the body, so they and all non-reporting unchecked opcodes reuse the warmed <see cref="OffFlag"/> handlers.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SharesOffFlagHandler<TOpcode, TTracingInst, TContinuable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TContinuable : struct, IFlag =>
        typeof(TTracingInst) == typeof(ActionTracingFlag)
        && !((TOpcode.HasUntracedFastPath && !TOpcode.HasCheckedBody)
            || (!TOpcode.HasCheckedBody && !TOpcode.ReportsOwnUnderflow && (TOpcode.StackInputs > 0 || (TContinuable.IsActive && TOpcode.TraceStackInputs is not null)))
            || (TOpcode.HasCheckedBody && !CarriesExecutionGas<TTracingInst>() && TOpcode.StackInputs > 0));

    /// <summary>Whether the table being built may let <typeparamref name="TOpcode"/> defer its fixed-gas check.</summary>
    /// <remarks>
    /// Only a fixed-gas body under carried gas runs differently in a table that checks every charge
    /// (<see cref="ObservesHaltGas"/>); every other body keeps one handler for both kinds of table.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UsesDeferringHandler<TOpcode, TTracingInst>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag =>
        TOpcode.FixedGasCost == ulong.MaxValue || !CarriesExecutionGas<TTracingInst>() || !_buildsChargeCheckedTable;

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        OpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        // Only jump-capable handlers poll cancellation; action-only opcodes without unchecked underflow details reuse OffFlag.
        bool shareOffFlag = SharesOffFlagHandler<TOpcode, TTracingInst, OnFlag>();
        bool deferring = UsesDeferringHandler<TOpcode, TTracingInst>();
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            shareOffFlag
                ? deferring
                    ? RawOpcodeHandler<TOpcode, OffFlag, TCancelable, OnFlag>()
                    : RawOpcodeHandler<TOpcode, OffFlag, TCancelable, OffFlag>()
                : deferring
                    ? RawOpcodeHandler<TOpcode, TTracingInst, TCancelable, OnFlag>()
                    : RawOpcodeHandler<TOpcode, TTracingInst, TCancelable, OffFlag>();
        if (TOpcode.HasUntracedFastPath && CarriesExecutionGas<TTracingInst>()
            && (shareOffFlag
                ? GetFastPathFallback<TOpcode, OffFlag, TCancelable, OnFlag>()
                : GetFastPathFallback<TOpcode, TTracingInst, TCancelable, OnFlag>()) == 0)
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
        // Terminating handlers never continue the chain, so they never reach the cancellation poll.
        bool shareOffFlag = SharesOffFlagHandler<TOpcode, TTracingInst, OffFlag>();
        bool deferring = UsesDeferringHandler<TOpcode, TTracingInst>();
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            shareOffFlag
                ? deferring
                    ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, OffFlag, OffFlag, OffFlag, OnFlag>)
                    : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, OffFlag, OffFlag, OffFlag, OffFlag>)
                : deferring
                    ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, OffFlag, OffFlag, OnFlag>)
                    : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, OffFlag, OffFlag, OffFlag>);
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
        // ExecuteJumpIfOpcode never reports action-underflow details, so untraced modes share one instantiation.
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            !TTracingInst.IsActive
                ? AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<OffFlag, TCancelable>)
                : AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<TTracingInst, TCancelable>);
        if (!TTracingInst.IsActive)
            RecordJumpIf((nint)handler);
        return handler;
    }

    /// <summary>Returns the named handler pointer without recording into <c>DescribeBodies</c>, so it inlines into fast-path misses.</summary>
    /// <typeparam name="TDeferredGas">Whether a fixed-gas body may defer its check; see <see cref="UsesDeferringHandler"/>.</typeparam>
    /// <remarks>Matched by name in <c>Nethermind.Evm.Fody.ModuleWeaver</c> and rewritten to the per-opcode named handler.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        RawOpcodeHandler<TOpcode, TTracingInst, TCancelable, TDeferredGas>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
        where TDeferredGas : struct, IFlag =>
        TOpcode.MayJump
            ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, TDeferredGas>)
            : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, OffFlag, OnFlag, TDeferredGas>);

    /// <summary>Returns the plain handler for a fast-path opcode body without a table lookup.</summary>
    /// <typeparam name="TDeferredGas">
    /// The fast handler's own: the plain body is a fixed-gas one exactly when the fast one is, so the two defer alike.
    /// </typeparam>
    /// <remarks>Matched by name in <c>Nethermind.Evm.Fody.ModuleWeaver</c> so fallback targets are validated separately from table coverage.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint GetFastPathFallback<TOpcode, TTracingInst, TCancelable, TDeferredGas>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
        where TDeferredGas : struct, IFlag
    {
        if (typeof(TOpcode) == typeof(CallDataLoadOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<CallDataLoadOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable, TDeferredGas>();
        if (typeof(TOpcode) == typeof(MLoadOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<MLoadOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable, TDeferredGas>();
        if (typeof(TOpcode) == typeof(MStoreOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<MStoreOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable, TDeferredGas>();
        if (typeof(TOpcode) == typeof(MStore8Opcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<MStore8Opcode<OffFlag, OffFlag>, TTracingInst, TCancelable, TDeferredGas>();
        if (typeof(TOpcode) == typeof(MCopyOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<MCopyOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable, TDeferredGas>();

        return 0;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnmappedFastPathFallback<TOpcode>() =>
        throw new InvalidOperationException($"Fast-path opcode body {typeof(TOpcode).Name} has no mapped plain fallback handler.");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnsupportedTerminatingFastPath<TOpcode>() =>
        throw new InvalidOperationException($"Terminating opcode body {typeof(TOpcode).Name} cannot use an untraced fast path.");
}
