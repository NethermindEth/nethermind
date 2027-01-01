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

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        OpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        // Only jump-capable handlers poll cancellation; action-only opcodes without unchecked underflow details reuse OffFlag.
        bool shareOffFlag = SharesOffFlagHandler<TOpcode, TTracingInst, OnFlag>();
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            shareOffFlag
                ? TOpcode.MayJump
                    ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, OffFlag, TCancelable, OnFlag>)
                    : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, OffFlag, OffFlag, OnFlag>)
                : TOpcode.MayJump
                    ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag>)
                    : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, OffFlag, OnFlag>);
        if (TOpcode.HasUntracedFastPath && CarriesExecutionGas<TTracingInst>()
            && (shareOffFlag
                ? GetFastPathFallback<TOpcode, OffFlag, TCancelable>()
                : GetFastPathFallback<TOpcode, TTracingInst, TCancelable>()) == 0)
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
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            shareOffFlag
                ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, OffFlag, OffFlag, OffFlag>)
                : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, OffFlag, OffFlag>);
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

    /// <summary>Returns the named handler pointer without recording into <c>DescribeBodies</c>.</summary>
    /// <remarks>Matched by name in <c>Nethermind.Evm.Fody.ModuleWeaver</c> and rewritten to the per-opcode named handler.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        RawOpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag =>
        TOpcode.MayJump
            ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag>)
            : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, OffFlag, OnFlag>);

    /// <summary>Handles variable-length return data copies after the single-word probe misses.</summary>
    /// <remarks>Keeping this body separate lets the JIT compile the common one-word copy without a call.</remarks>
    [SkipLocalsInit]
    private readonly struct ReturnDataCopyOpcode : IOpcodeBody
    {
        public static bool HasUntracedFastPath => ReturnDataCopyOpcode<OffFlag, OnFlag>.HasUntracedFastPath;
        public static int StackInputs => ReturnDataCopyOpcode<OffFlag, OffFlag>.StackInputs;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state) =>
            CallDataCopyOpcode.TryCopyRange(ref stack, ref gas, ref state, returnData: true);

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            ReturnDataCopyOpcode<OffFlag, OffFlag>.Execute(ref stack, ref gas, vm, ref programCounter);
    }

    /// <summary>Handles MLOAD misses separately so active loads need no expansion arithmetic.</summary>
    private readonly struct MLoadOpcode : IOpcodeBody
    {
        public static bool HasUntracedFastPath => MLoadOpcode<OffFlag, OnFlag>.HasUntracedFastPath;
        public static int StackInputs => MLoadOpcode<OffFlag, OffFlag>.StackInputs;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state)
        {
            if (stack.Head < 1) return false;

            ref byte slot = ref stack.PeekBytesByRefUnchecked();
            ref ulong offset = ref Unsafe.As<byte, ulong>(ref slot);
            if (!FitsMemoryOffset(ref offset)) return false;

            ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
            return state.Memory.TryLoadExpandingWord(offset, ref slot, ref gasLeft);
        }

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            MLoadOpcode<OffFlag, OffFlag>.Execute(ref stack, ref gas, vm, ref programCounter);
    }

    /// <summary>Returns the handler that a fast-path opcode body forwards to on a miss, or zero if it has none.</summary>
    /// <remarks>
    /// Matched by name in <c>Nethermind.Evm.Fody.ModuleWeaver</c> so fallback targets are validated separately from table coverage.
    /// <c>RawCalliHelper.ExecuteOpcode</c> makes the direct calls, so every body mapped here must also be listed there.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint GetFastPathFallback<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if (typeof(TOpcode) == typeof(KeccakOpcode))
            return (nint)RawOpcodeHandler<KeccakOpcode<OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(CallDataLoadOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<CallDataLoadOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(CallDataCopyOpcode))
            return (nint)RawOpcodeHandler<CallDataCopyOpcode<OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(CodeCopyOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<CodeCopyOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(ReturnDataCopyOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<ReturnDataCopyOpcode, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(ReturnDataCopyOpcode))
            return (nint)RawOpcodeHandler<ReturnDataCopyOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(MLoadOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<MLoadOpcode, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(MLoadOpcode))
            return (nint)RawOpcodeHandler<MLoadOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(MStoreOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<MStoreOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(MStore8Opcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<MStore8Opcode<OffFlag, OffFlag>, TTracingInst, TCancelable>();
        if (typeof(TOpcode) == typeof(MCopyOpcode<OffFlag, OnFlag>))
            return (nint)RawOpcodeHandler<MCopyOpcode<OffFlag, OffFlag>, TTracingInst, TCancelable>();

        return 0;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnmappedFastPathFallback<TOpcode>() =>
        throw new InvalidOperationException($"Fast-path opcode body {typeof(TOpcode).Name} has no mapped fallback handler.");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnsupportedTerminatingFastPath<TOpcode>() =>
        throw new InvalidOperationException($"Terminating opcode body {typeof(TOpcode).Name} cannot use an untraced fast path.");

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        NarrowArithmeticHandler<TOpMath>()
        where TOpMath : struct, EvmInstructions.IOpMath2Param =>
        AsTableEntry(&RawCalliHelper.ExecuteNarrowArithmetic<TOpMath>);

    static partial void ConfigureFastHandlers<TTracingInst, TCancelable>(
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        lookup[(int)Instruction.MUL] = NarrowArithmeticHandler<EvmInstructions.OpMul>();
        RecordBody<Math2Opcode<EvmInstructions.OpMul, OffFlag>>((nint)lookup[(int)Instruction.MUL], OpcodeFlow.Continues);
        lookup[(int)Instruction.DIV] = NarrowArithmeticHandler<EvmInstructions.OpDiv>();
        RecordBody<Math2Opcode<EvmInstructions.OpDiv, OffFlag>>((nint)lookup[(int)Instruction.DIV], OpcodeFlow.Continues);
        lookup[(int)Instruction.MOD] = NarrowArithmeticHandler<EvmInstructions.OpMod>();
        RecordBody<Math2Opcode<EvmInstructions.OpMod, OffFlag>>((nint)lookup[(int)Instruction.MOD], OpcodeFlow.Continues);

        // Only JUMP and KECCAK256 need dedicated action-tracing handlers for stack underflow.
        if (typeof(TTracingInst) == typeof(OffFlag))
        {
            lookup[(int)Instruction.JUMP] = AsTableEntry(&RawCalliHelper.ExecuteJumpFast<OffFlag, OffFlag, TCancelable>);
            RecordBody<JumpOpcode<OffFlag>>((nint)lookup[(int)Instruction.JUMP], OpcodeFlow.Continues);
            lookup[(int)Instruction.KECCAK256] = AsTableEntry(&RawCalliHelper.ExecuteKeccakFast);
            RecordBody<KeccakOpcode>((nint)lookup[(int)Instruction.KECCAK256], OpcodeFlow.Continues);
        }

        lookup[(int)Instruction.JUMPI] = AsTableEntry(&RawCalliHelper.ExecuteJumpFast<OffFlag, OnFlag, TCancelable>);
        RecordJumpIf((nint)lookup[(int)Instruction.JUMPI]);
        lookup[(int)Instruction.PUSH2] = AsTableEntry(&RawCalliHelper.ExecuteJumpFast<OnFlag, OffFlag, TCancelable>);
        RecordBody<Push2Opcode<OffFlag, OffFlag>>((nint)lookup[(int)Instruction.PUSH2], OpcodeFlow.Continues);
        lookup[(int)Instruction.PUSH4] = AsTableEntry(&RawCalliHelper.ExecutePush4Selectors);
        RecordBody<PushOpcode<EvmInstructions.Op4, OffFlag>>((nint)lookup[(int)Instruction.PUSH4], OpcodeFlow.Continues);
    }
}
