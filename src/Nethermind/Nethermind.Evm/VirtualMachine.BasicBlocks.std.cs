// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

using static Nethermind.Evm.VirtualMachineStatics;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    internal bool CanRunBasicBlocks => typeof(TGasPolicy) == typeof(EthereumGasPolicy) && !HasOpcodeHooks && !IsTracingActions;

    // A block table rejoins a run after a jump or a variable-cost body. Other tables have no block lookup.
    private readonly struct BlockFlag : IFlag
    {
        public static bool IsActive => true;
    }

    internal readonly struct BlockExecution(ushort* index, BasicBlockProgram.Entry* entries, nint* handlers)
    {
        public readonly ushort* Index = index;
        public readonly BasicBlockProgram.Entry* Entries = entries;
        public readonly nint* Handlers = handlers;
    }

    private sealed partial class OpcodeTable
    {
        private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _blocks;

        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] GetBlockHandlers(IReleaseSpec spec) =>
            Volatile.Read(ref _blocks) ?? BuildBlockHandlers(spec);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] BuildBlockHandlers(IReleaseSpec spec)
        {
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers =
                GenerateOpcodeHandlers<OffFlag, BlockFlag>(spec);
            Volatile.Write(ref _blocks, handlers);
            return handlers;
        }
    }

    internal static nint FinishRunHandler =>
        (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteBlock<OnFlag>;

    internal static nint FinishPlainHandler =>
        (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.FinishPlain;

    internal static nint PrepaidJumpHandler(bool conditional) => conditional
        ? (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecutePrepaidJump<OnFlag>
        : (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecutePrepaidJump<OffFlag>;

    internal EvmExceptionType RunBasicBlocks(BasicBlockProgram program, scoped ref EvmStack stack, scoped ref TGasPolicy gas,
        ref nint programCounter, FrameRunFlags flags)
    {
        Debug.Assert(CanRunBasicBlocks && program.BodySetId == _frameCodeBodies?.Id);
        Debug.Assert(_cachedOpcodeTable is not null);
        bool cancelable = (flags & FrameRunFlags.Cancelable) != 0;
        // All four buffers are immutable. The pointers stay within this invocation, including tail transfers.
        fixed (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* handlers =
            &_cachedOpcodeTable.GetBlockHandlers(Spec)[0])
        fixed (ushort* index = &MemoryMarshal.GetArrayDataReference(program.Index))
        fixed (BasicBlockProgram.Entry* entries = &MemoryMarshal.GetArrayDataReference(program.Entries))
        fixed (nint* stream = &MemoryMarshal.GetArrayDataReference(program.Handlers))
        {
            BlockExecution blocks = new(index, entries, stream);
            DispatchState state = new()
            {
                Gas = ref Unsafe.AsRef(in gas),
                OpcodeHandlers = handlers,
                Vm = this,
                Memory = ref VmState.Memory,
                CancellationPollAt = cancelable ? CancellationPollInterval : nint.MaxValue
            };

            nint pc = programCounter;
            nint count = 0;
            if (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stack.Code, pc)) == 0x4060_8060)
                (pc, count) = RunMemorySetup<OffFlag>(pc, ref stack, ref state);

            while (true)
            {
                state.Blocks = &blocks;
                EvmExceptionType result = RawCalliHelper.ExecuteBlock<OffFlag>(ref stack, GetExecutionGas(ref state.Gas), ref state, pc, count);
                pc = state.FinalProgramCounter;
                count = state.OpCodeCount;
                if (!cancelable || result != EvmExceptionType.None || count < state.CancellationPollAt || (nuint)pc >= (nuint)stack.CodeLength)
                {
                    OpCodeCount += (int)count;
                    if (HaltedInPadding<OffFlag>(result, pc, stack.CodeLength)) OpCodeCount--;
                    programCounter = pc;
                    return result;
                }

                if (_txTracer.IsCancelled) ThrowOperationCanceledException();
                state.CancellationPollAt = count + CancellationPollInterval;
            }
        }
    }

    private static partial class RawCalliHelper
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint NextHandler<TCancelable>(ref EvmStack stack, ref DispatchState state, nint pc)
            where TCancelable : struct, IFlag =>
            typeof(TCancelable) == typeof(BlockFlag)
                ? (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&ExecuteBlock<OffFlag>
                : (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.Code, pc)];

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType FinishPlain(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor) =>
            TailDispatch(ref stack, gas, ref state, pc, state.OpCodeCount, (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.Code, pc)]);

        /// <summary>Transfers to the successor of a prevalidated PUSH2 jump.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePrepaidJump<TConditional>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TConditional : struct, IFlag
        {
            nint count = state.OpCodeCount;
            if (TConditional.IsActive)
            {
                ref byte condition = ref Unsafe.Add(ref stack.StackBase, --stack.Head * EvmStack.WordSize);
                if (EvmStack.IsSlotZero(ref condition))
                {
                    // Only the taken edge executes the marker reserved by the entry guard.
                    return TailDispatch(ref stack, gas + GasCostOf.JumpDest, ref state, pc + 4, count - 1,
                        NextHandler<BlockFlag>(ref stack, ref state, pc + 4));
                }
            }

            // The builder stores the PC after the paid marker in the slot following this handler.
            pc = *(nint*)cursor;
            if (count >= state.CancellationPollAt)
                return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler<BlockFlag>(ref stack, ref state, pc));
        }

        /// <summary>Charges a fixed run once or dispatches its first original instruction with all state intact.</summary>
        /// <remarks>
        /// The fifth argument carries a cursor only inside a prepaid run. Its final entry restores the opcode
        /// count saved at the guard. A miss transfers to a normal body, so the fault path never retries this guard.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteBlock<TFinish>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TFinish : struct, IFlag
        {
            if (TFinish.IsActive) count = state.OpCodeCount;
            BlockExecution* blocks = state.Blocks;
            // The index covers the execution padding. Only the builder supplies nonzero ordinals and stream offsets.
            int ordinal = blocks->Index[pc];
            if (ordinal != 0)
            {
                ref readonly BasicBlockProgram.Entry entry = ref blocks->Entries[ordinal];
                if (entry.CanEnter(stack.Head, gas))
                {
                    gas -= entry.Cost;
                    state.OpCodeCount = count + entry.Count;
                    nint* cursor = blocks->Handlers + entry.Offset;
                    return TailDispatch(ref stack, gas, ref state, pc, (nint)(cursor + 1), *cursor);
                }
            }

            return TailDispatch(ref stack, gas, ref state, pc, count, (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.Code, pc)]);
        }
    }
}
