// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    // Untraced entries record the body they run while DescribeBodies builds a table, so a frame code runner sees the
    // interpreter's own per-fork choice of bodies.

    /// <summary>Set only while <see cref="GenerateHeadroomHandlers{TCancelable}"/> builds a table, which then records each headroom entry here.</summary>
    /// <remarks>
    /// While it is set, every factory that hands out a continuing handler hands out its headroom form instead; a
    /// terminating handler never dispatches, so the tables share it.
    /// </remarks>
    [System.ThreadStatic]
    private static HeadroomBuild? _headroomBuild;

    /// <summary>What the build of a headroom table records about the continuing handlers it hands out.</summary>
    private sealed class HeadroomBuild(bool uncheckedStack)
    {
        /// <summary>Whether the build is of the table that leaves out the stack checks; see <see cref="UncheckedStackFlag"/>.</summary>
        public bool UncheckedStack { get; } = uncheckedStack;

        /// <summary>Every continuing handler handed out.</summary>
        public HashSet<nint> Entries { get; } = [];

        /// <summary>The handlers that leave out a stack check, with what they leave out.</summary>
        public Dictionary<nint, UncheckedStackEntry> Unchecked { get; } = [];
    }

    /// <summary>What an unchecked-stack handler relies on the stack analysis for.</summary>
    /// <param name="Kind">Which check it leaves out.</param>
    /// <param name="Inputs">The inputs it no longer tests for.</param>
    /// <param name="Growth">The net change a checked body makes, whose bound it no longer tests.</param>
    private readonly record struct UncheckedStackEntry(UncheckedStackKind Kind, int Inputs, int Growth);

    private enum UncheckedStackKind : byte
    {
        /// <summary>A checked body run without its gas and stack checks.</summary>
        CheckedBody,
        /// <summary>A checked body that keeps its checks, whose effect the analysis still counts on.</summary>
        CheckedStack,
        /// <summary>A fast path that no longer tests for its inputs.</summary>
        FastPath,
        /// <summary>PUSH2, unfused or fused with the jump after it.</summary>
        Push2,
        /// <summary>JUMP.</summary>
        Jump,
        /// <summary>JUMPI.</summary>
        JumpIf,
    }

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        OpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if (CarriesExecutionGas<TTracingInst>() && _headroomBuild is { } build)
        {
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> headroom;
            if (!build.UncheckedStack)
            {
                headroom = RawCalliHelper.RunsUntested<TOpcode>()
                    ? AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, UntestedHeadroomFlag>)
                    : AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, OnFlag>);
            }
            else if (RawCalliHelper.RunsUntested<TOpcode>()
                || TOpcode.HasUntracedFastPath
                || typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>)
                || typeof(TOpcode) == typeof(JumpOpcode<OffFlag>))
            {
                headroom = AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, UncheckedStackFlag>);
                UncheckedStackKind kind =
                    typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>) ? UncheckedStackKind.Push2
                    : typeof(TOpcode) == typeof(JumpOpcode<OffFlag>) ? UncheckedStackKind.Jump
                    : TOpcode.HasUntracedFastPath ? UncheckedStackKind.FastPath
                    : UncheckedStackKind.CheckedBody;
                build.Unchecked[(nint)headroom] = new UncheckedStackEntry(kind, TOpcode.StackInputs, TOpcode.StackGrowth);
            }
            else if (TOpcode.MayJump)
            {
                // A jump the stack analysis does not follow; the frame goes on in the headroom table.
                headroom = AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, LeaveUncheckedStackFlag>);
            }
            else
            {
                // The headroom handler, shared with the headroom table: it tests its gas and checks the stack itself.
                headroom = AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag, OnFlag>);
                if (TOpcode.HasCheckedBody)
                    build.Unchecked[(nint)headroom] = new UncheckedStackEntry(UncheckedStackKind.CheckedStack, TOpcode.StackInputs, TOpcode.StackGrowth);
            }

            build.Entries.Add((nint)headroom);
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
        if (CarriesExecutionGas<TTracingInst>() && _headroomBuild is { } build)
        {
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> headroom = build.UncheckedStack
                ? AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<TTracingInst, TCancelable, UncheckedStackFlag>)
                : AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<TTracingInst, TCancelable, OnFlag>);
            if (build.UncheckedStack)
                build.Unchecked[(nint)headroom] = new UncheckedStackEntry(UncheckedStackKind.JumpIf, 2, -2);
            build.Entries.Add((nint)headroom);
            return headroom;
        }

        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> handler =
            AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<TTracingInst, TCancelable, OffFlag>);
        if (!TTracingInst.IsActive)
            RecordJumpIf((nint)handler);
        return handler;
    }
}
