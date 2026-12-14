// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using InlineIL;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _fusionSource;
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _fusionHandlers;

    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] GetFusionHandlers<TCancelable>(delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] source)
        where TCancelable : struct, IFlag
    {
        if (_fusionSource == source)
            return _fusionHandlers!;

        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers = (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[])source.Clone();
        handlers[0xC0] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.LessThanCondition, OffFlag, TCancelable>);
        handlers[0xC1] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.GreaterThanCondition, OffFlag, TCancelable>);
        handlers[0xC2] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.SignedLessThanCondition, OffFlag, TCancelable>);
        handlers[0xC3] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.SignedGreaterThanCondition, OffFlag, TCancelable>);
        handlers[0xC4] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.EqualCondition, OffFlag, TCancelable>);
        handlers[0xC5] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.IsZeroCondition, OffFlag, TCancelable>);
        handlers[0xC6] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.LessThanCondition, OnFlag, TCancelable>);
        handlers[0xC7] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.GreaterThanCondition, OnFlag, TCancelable>);
        handlers[0xC8] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.SignedLessThanCondition, OnFlag, TCancelable>);
        handlers[0xC9] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.SignedGreaterThanCondition, OnFlag, TCancelable>);
        handlers[0xCA] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.EqualCondition, OnFlag, TCancelable>);
        handlers[0xCB] = AsTableEntry(&RawCalliHelper.ExecuteConditionBranch<RawCalliHelper.IsZeroCondition, OnFlag, TCancelable>);
        handlers[0xCC] = AsTableEntry(&RawCalliHelper.ExecuteSelectorJump<TCancelable>);
        handlers[0xCD] = AsTableEntry(&RawCalliHelper.ExecutePopRun);
        _fusionSource = source;
        return _fusionHandlers = handlers;
    }

    private static partial class RawCalliHelper
    {
        /// <summary>A comparison that a fused handler evaluates in place, before it knows whether its result is pushed.</summary>
        internal interface IBranchCondition
        {
            /// <summary>The opcode the comparison runs as.</summary>
            static abstract Instruction Opcode { get; }

            /// <summary>The words the comparison pops.</summary>
            static abstract int Inputs { get; }

            /// <summary>The comparison of the top word, at <paramref name="top"/>, with the word below it where there is one.</summary>
            static abstract bool Evaluate(ref byte top);
        }

        internal readonly struct IsZeroCondition : IBranchCondition
        {
            public static Instruction Opcode => Instruction.ISZERO;

            public static int Inputs => 1;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref byte top) => EvmStack.IsSlotZero(ref top);
        }

        internal readonly struct EqualCondition : IBranchCondition
        {
            public static Instruction Opcode => Instruction.EQ;

            public static int Inputs => 2;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref byte top) =>
                Unsafe.ReadUnaligned<EvmWord>(ref top) == Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Subtract(ref top, EvmStack.WordSize));
        }

        internal readonly struct LessThanCondition : IBranchCondition
        {
            public static Instruction Opcode => Instruction.LT;

            public static int Inputs => 2;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref byte top) =>
                Unsafe.As<byte, UInt256>(ref top) < Unsafe.As<byte, UInt256>(ref Unsafe.Subtract(ref top, EvmStack.WordSize));
        }

        internal readonly struct GreaterThanCondition : IBranchCondition
        {
            public static Instruction Opcode => Instruction.GT;

            public static int Inputs => 2;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref byte top) =>
                Unsafe.As<byte, UInt256>(ref top) > Unsafe.As<byte, UInt256>(ref Unsafe.Subtract(ref top, EvmStack.WordSize));
        }

        internal readonly struct SignedLessThanCondition : IBranchCondition
        {
            public static Instruction Opcode => Instruction.SLT;

            public static int Inputs => 2;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref byte top) =>
                Unsafe.As<byte, Int256.Int256>(ref top).CompareTo(Unsafe.As<byte, Int256.Int256>(ref Unsafe.Subtract(ref top, EvmStack.WordSize))) < 0;
        }

        internal readonly struct SignedGreaterThanCondition : IBranchCondition
        {
            public static Instruction Opcode => Instruction.SGT;

            public static int Inputs => 2;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref byte top) =>
                Unsafe.As<byte, Int256.Int256>(ref top).CompareTo(Unsafe.As<byte, Int256.Int256>(ref Unsafe.Subtract(ref top, EvmStack.WordSize))) > 0;
        }

        /// <summary>The four code bytes from <paramref name="offset"/>, the first in the low byte.</summary>
        /// <remarks>
        /// A fused handler runs only on an opcode inside the code, and the code is followed by
        /// <see cref="CodeAnalysis.CodeInfo.ExecutionPadding"/> bytes of STOP, so the read stays in the buffer. A shape
        /// that runs into the padding fails to match on its STOP.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ReadCode(ref byte code, nint offset) => Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref code, offset));
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteConditionBranch<TCondition, TInverted, TCancelable>(
            ref EvmStack stack,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount)
            where TCondition : struct, IBranchCondition
            where TInverted : struct, IFlag
            where TCancelable : struct, IFlag
        {
            if (stack.Head < TCondition.Inputs || (TCondition.Inputs == 1 && stack.Head >= EvmStack.MaxStackSize - 1))
                goto Fallback;
            nint skipped = TInverted.IsActive ? 1 : 0;
            ulong cost = (ulong)(2 + skipped) * VeryLowGasCost.GasCost + JumpIGasCost.GasCost;
            bool condition = TCondition.Evaluate(ref stack.PeekBytesByRefUnchecked()) != TInverted.IsActive;
            if (!condition)
            {
                if (gas < cost)
                    goto Fallback;

                gas -= cost;
                stack.Head -= TCondition.Inputs;
                pc += 1 + skipped + 4;
                opCodeCount += 3 + skipped;

                nint next = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.DispatchCode, pc)];
                IL.EnsureLocal(in next);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Push(next);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<EvmStack>().MakeByRefType(),
                    TypeRef.Type<ulong>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>()));
                IL.Emit.Ret();
                throw IL.Unreachable();
            }

            // The taken branch skips the JUMPDEST it lands on, as the unfused JUMPI does, charging it here.
            cost += JumpDestGasCost.GasCost;
            uint branch = ReadCode(ref stack.Code, pc + 1 + skipped);
            int destination = (int)(((branch >> 8) & 0xFF) << 8 | ((branch >> 16) & 0xFF));
            if (gas < cost || !stack.IsJumpDestination(destination))
                goto Fallback;

            gas -= cost;
            stack.Head -= TCondition.Inputs;
            pc = destination + 1;
            opCodeCount += 4 + skipped;

            if (TCancelable.IsActive && opCodeCount >= state.CancellationPollAt)
                return ExitOpcode(ref state, carriesExecutionGas: true, gas, pc, opCodeCount, EvmExceptionType.None);

            nint taken = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.DispatchCode, pc)];
            IL.EnsureLocal(in taken);

            IL.Emit.Ldarg(nameof(stack));
            IL.Emit.Ldarg(nameof(gas));
            IL.Emit.Ldarg(nameof(state));
            IL.Emit.Ldarg(nameof(pc));
            IL.Emit.Ldarg(nameof(opCodeCount));
            IL.Push(taken);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<EvmStack>().MakeByRefType(),
                TypeRef.Type<ulong>(),
                TypeRef.Type<DispatchState>().MakeByRefType(),
                TypeRef.Type<nint>(),
                TypeRef.Type<nint>()));
            IL.Emit.Ret();
            throw IL.Unreachable();

        Fallback:
            // The arguments are unchanged: the unfused handler starts the opcode over.
            nint fallback = (nint)state.OpcodeHandlers[(int)TCondition.Opcode];
            IL.EnsureLocal(in fallback);

            IL.Emit.Ldarg(nameof(stack));
            IL.Emit.Ldarg(nameof(gas));
            IL.Emit.Ldarg(nameof(state));
            IL.Emit.Ldarg(nameof(pc));
            IL.Emit.Ldarg(nameof(opCodeCount));
            IL.Push(fallback);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<EvmStack>().MakeByRefType(),
                TypeRef.Type<ulong>(),
                TypeRef.Type<DispatchState>().MakeByRefType(),
                TypeRef.Type<nint>(),
                TypeRef.Type<nint>()));
            IL.Emit.Ret();
            throw IL.Unreachable();
        }

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSelectorJump<TCancelable>(
            ref EvmStack stack,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount)
            where TCancelable : struct, IFlag
        {
            if (stack.Head < 1 || stack.Head >= EvmStack.MaxStackSize - 2)
                goto Fallback;
            ulong cost = 4 * VeryLowGasCost.GasCost + JumpIGasCost.GasCost;
            // The PUSH4 immediate is big-endian, the stack limbs little-endian.
            uint selector = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stack.Code, pc + 2)));
            // Limb layout: the selector can only equal a word whose low limb holds it and whose other limbs are zero.
            ref ulong limbs = ref Unsafe.As<byte, ulong>(ref stack.PeekBytesByRefUnchecked());
            bool equal = ((limbs ^ selector) | Unsafe.Add(ref limbs, 1) | Unsafe.Add(ref limbs, 2) | Unsafe.Add(ref limbs, 3)) == 0;
            if (!equal)
            {
                if (gas < cost)
                    goto Fallback;

                gas -= cost;
                pc += 11;
                opCodeCount += 5;

                nint next = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.DispatchCode, pc)];
                IL.EnsureLocal(in next);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Push(next);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<EvmStack>().MakeByRefType(),
                    TypeRef.Type<ulong>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>()));
                IL.Emit.Ret();
                throw IL.Unreachable();
            }

            ulong takenCost = cost + JumpDestGasCost.GasCost;
            uint branch = ReadCode(ref stack.Code, pc + 6);
            int destination = (int)(((branch >> 16) & 0xFF) << 8 | ((branch >> 24) & 0xFF));
            if (gas < takenCost || !stack.IsJumpDestination(destination))
                goto Fallback;

            gas -= takenCost;
            pc = destination + 1;
            opCodeCount += 6;

            if (TCancelable.IsActive && opCodeCount >= state.CancellationPollAt)
                return ExitOpcode(ref state, carriesExecutionGas: true, gas, pc, opCodeCount, EvmExceptionType.None);

            nint taken = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.DispatchCode, pc)];
            IL.EnsureLocal(in taken);

            IL.Emit.Ldarg(nameof(stack));
            IL.Emit.Ldarg(nameof(gas));
            IL.Emit.Ldarg(nameof(state));
            IL.Emit.Ldarg(nameof(pc));
            IL.Emit.Ldarg(nameof(opCodeCount));
            IL.Push(taken);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<EvmStack>().MakeByRefType(),
                TypeRef.Type<ulong>(),
                TypeRef.Type<DispatchState>().MakeByRefType(),
                TypeRef.Type<nint>(),
                TypeRef.Type<nint>()));
            IL.Emit.Ret();
            throw IL.Unreachable();

        Fallback:
            nint fallback = (nint)state.OpcodeHandlers[(int)Instruction.DUP1];
            IL.EnsureLocal(in fallback);

            IL.Emit.Ldarg(nameof(stack));
            IL.Emit.Ldarg(nameof(gas));
            IL.Emit.Ldarg(nameof(state));
            IL.Emit.Ldarg(nameof(pc));
            IL.Emit.Ldarg(nameof(opCodeCount));
            IL.Push(fallback);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<EvmStack>().MakeByRefType(),
                TypeRef.Type<ulong>(),
                TypeRef.Type<DispatchState>().MakeByRefType(),
                TypeRef.Type<nint>(),
                TypeRef.Type<nint>()));
            IL.Emit.Ret();
            throw IL.Unreachable();
        }

        /// <summary>POP, run with up to three POPs after it as one opcode.</summary>
        /// <remarks>Compilers drop the words a scope leaves in runs, so a run saves a dispatch per POP after the first.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePopRun(
            ref EvmStack stack,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount)
        {
            uint following = ReadCode(ref stack.Code, pc + 1);
            nint count = (byte)following != (byte)Instruction.POP ? 1
                : (byte)(following >> 8) != (byte)Instruction.POP ? 2
                : (byte)(following >> 16) != (byte)Instruction.POP ? 3
                : 4;
            ulong cost = (ulong)count * BaseGasCost.GasCost;
            nint head = stack.Head;
            if (head < count || gas < cost)
                goto Fallback;

            gas -= cost;
            stack.Head = head - count;
            pc += count;
            opCodeCount += count;

            nint next = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.DispatchCode, pc)];
            IL.EnsureLocal(in next);

            IL.Emit.Ldarg(nameof(stack));
            IL.Emit.Ldarg(nameof(gas));
            IL.Emit.Ldarg(nameof(state));
            IL.Emit.Ldarg(nameof(pc));
            IL.Emit.Ldarg(nameof(opCodeCount));
            IL.Push(next);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<EvmStack>().MakeByRefType(),
                TypeRef.Type<ulong>(),
                TypeRef.Type<DispatchState>().MakeByRefType(),
                TypeRef.Type<nint>(),
                TypeRef.Type<nint>()));
            IL.Emit.Ret();
            throw IL.Unreachable();

        Fallback:
            // Starting over from the first POP: the unfused handler faults on it, or on the POP that runs out. Indexed by the
            // known opcode, as in the branch condition handler.
            nint fallback = (nint)state.OpcodeHandlers[(int)Instruction.POP];
            IL.EnsureLocal(in fallback);

            IL.Emit.Ldarg(nameof(stack));
            IL.Emit.Ldarg(nameof(gas));
            IL.Emit.Ldarg(nameof(state));
            IL.Emit.Ldarg(nameof(pc));
            IL.Emit.Ldarg(nameof(opCodeCount));
            IL.Push(fallback);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<EvmStack>().MakeByRefType(),
                TypeRef.Type<ulong>(),
                TypeRef.Type<DispatchState>().MakeByRefType(),
                TypeRef.Type<nint>(),
                TypeRef.Type<nint>()));
            IL.Emit.Ret();
            throw IL.Unreachable();
        }
    }
}
