// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm;

using static Nethermind.Evm.VirtualMachineStatics;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    internal bool CanRunBasicBlocks => typeof(TGasPolicy) == typeof(EthereumGasPolicy) && _cachedOpcodeTable is { HasHooks: false } && !IsTracingActions;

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
        public bool HasHooks => opcodeHooks;
        private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _blocks;
        private PrecodeStubResolver.ResolvedSlot? _blocksResolved;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] GetBlockHandlers(
            IReleaseSpec spec, BasicBlockProgram program)
        {
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? handlers = Volatile.Read(ref _blocks);
            if (handlers is null) return PrepareBlockHandlers(spec, program);
            if (PrecodeStubResolver.IsSupported)
            {
                // The table and each program retain one handler buffer for their entire lifetime.
                int version = PrecodeStubResolver.VerifiedVersion;
                if (!PrecodeStubResolver.ResolvedSlot.IsCurrent(Volatile.Read(ref _blocksResolved), version)
                    || !PrecodeStubResolver.ResolvedSlot.IsCurrent(Volatile.Read(ref program.Resolved), version))
                    return PrepareBlockHandlers(spec, program);
            }
            return handlers;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] PrepareBlockHandlers(
            IReleaseSpec spec, BasicBlockProgram program)
        {
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? handlers = Volatile.Read(ref _blocks);
            if (handlers is null)
            {
                EnsureOpcodeStubResolverInitialized();
                handlers = GenerateOpcodeHandlers<OffFlag, BlockFlag>(spec);
                handlers = Interlocked.CompareExchange(ref _blocks, handlers, null) ?? handlers;
            }

            if (PrecodeStubResolver.IsSupported)
            {
                PrecodeStubResolver.ResolveIfNeeded(ref _blocksResolved, handlers, tracksPendingStubs: true);
                PrecodeStubResolver.ResolveIfNeeded(ref program.Resolved, program);
            }
            return handlers;
        }
    }

    internal static nint FinishRunHandler =>
        (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteBlock<OnFlag>;

    internal static nint FinishPlainHandler =>
        (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.FinishPlain;

    private readonly struct InvertedLtFlag : IFlag
    {
        public static bool IsActive => true;
    }

    internal static nint InvertedLtHandler =>
        (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecutePrepaidJump<InvertedLtFlag>;

    internal static nint PrepaidJumpHandler(bool conditional) => conditional
        ? (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecutePrepaidJump<OnFlag>
        : (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecutePrepaidJump<OffFlag>;

    internal static nint SwapPopHandler =>
        (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteSwapPop;

    internal static nint PopsHandler(int count)
    {
        delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType> handler = count switch
        {
            2 => &RawCalliHelper.ExecutePops<EvmInstructions.Op2>,
            3 => &RawCalliHelper.ExecutePops<EvmInstructions.Op3>,
            4 => &RawCalliHelper.ExecutePops<EvmInstructions.Op4>,
            _ => throw new ArgumentOutOfRangeException(nameof(count))
        };
        return (nint)handler;
    }

    internal static nint SelectorLoadHandler(bool push0) => push0
        ? (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteSelectorLoad<OnFlag>
        : (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteSelectorLoad<OffFlag>;

    private readonly struct SingleGtFlag : IFlag
    {
        public static bool IsActive => false;
    }

    internal static nint GreaterSelectorHandler =>
        (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteSelectors<SingleGtFlag>;

    internal static nint SelectorHandler(bool multiple) => multiple
        ? (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteSelectors<OnFlag>
        : (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&RawCalliHelper.ExecuteSelectors<OffFlag>;

    internal EvmExceptionType RunBasicBlocks(BasicBlockProgram program, scoped ref EvmStack stack, scoped ref TGasPolicy gas,
        ref nint programCounter, FrameRunFlags flags)
    {
        Debug.Assert(CanRunBasicBlocks && program.BodySetId == _frameCodeBodies?.Id);
        Debug.Assert(_cachedOpcodeTable is not null);
        bool cancelable = (flags & FrameRunFlags.Cancelable) != 0;
        // The resolver can replace only aligned handler addresses. All four buffers stay pinned across tail calls.
        fixed (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* handlers =
            &_cachedOpcodeTable.GetBlockHandlers(Spec, program)[0])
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

        /// <summary>Moves the top word down by the SWAP depth without copying the discarded word back.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSwapPop(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
        {
            nint depth = (nint)Unsafe.Add(ref stack.Code, pc) - (int)Instruction.SWAP1 + 1;
            ref byte top = ref stack.PeekBytesByRefUnchecked();
            Unsafe.WriteUnaligned(ref Unsafe.Subtract(ref top, depth * EvmStack.WordSize), Unsafe.ReadUnaligned<EvmWord>(ref top));
            stack.Head--;
            return TailDispatch(ref stack, gas, ref state, pc + 2, cursor + sizeof(nint), *(nint*)cursor);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePops<TOpCount>(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            stack.Head -= TOpCount.Count;
            return TailDispatch(ref stack, gas, ref state, pc + TOpCount.Count, cursor + sizeof(nint), *(nint*)cursor);
        }

        /// <summary>Pushes the first four bytes of CALLDATALOAD(0), right-padded with zeros for short input.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSelectorLoad<TPush0>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TPush0 : struct, IFlag
        {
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
            return TailDispatch(ref stack, gas, ref state, pc + (TPush0.IsActive ? 5 : 6), cursor + sizeof(nint), *(nint*)cursor);
        }

        /// <summary>Tests a GT pivot or consecutive EQ selector arms without materializing their temporaries.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSelectors<TMultiple>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TMultiple : struct, IFlag
        {
            ref byte slot = ref Unsafe.Add(ref stack.StackBase, (stack.Head - 1) * EvmStack.WordSize);
            ref readonly UInt256 selector = ref Unsafe.As<byte, UInt256>(ref slot);
            nint count = state.OpCodeCount;
            if (TMultiple.IsActive)
            {
                nint remaining = *(nint*)cursor;
                ulong low = selector.u0;
                if (((low >> 32) | selector.u1 | selector.u2 | selector.u3) != 0)
                {
                    pc += remaining * FixedRun.SelectorBytes;
                    goto Miss;
                }

                uint key = BinaryPrimitives.ReverseEndianness((uint)low);
                while (key != Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stack.Code, pc + 2)))
                {
                    pc += FixedRun.SelectorBytes;
                    if (--remaining == 0) goto Miss;
                }

                // A multi-arm charge reserves every comparison but only one taken marker.
                remaining--;
                gas += (ulong)remaining * FixedRun.SelectorGas;
                count -= remaining * FixedRun.SelectorOps;
                pc = (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref stack.Code, pc + 8)) + 1;
            }
            else
            {
                uint key = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stack.Code, pc + 2)));
                // PUSH4 is on top. GT branches only when the selector is strictly below the pivot.
                ulong mismatch = typeof(TMultiple) == typeof(SingleGtFlag)
                    ? (key > selector.u0 ? 0UL : 1UL)
                    : selector.u0 ^ key;
                if ((mismatch | selector.u1 | selector.u2 | selector.u3) != 0)
                {
                    pc += FixedRun.SelectorBytes;
                    goto Miss;
                }
                pc = *(nint*)cursor;
            }

            if (count >= state.CancellationPollAt)
                return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler<BlockFlag>(ref stack, ref state, pc));

        Miss:
            return TailDispatch(ref stack, gas + GasCostOf.JumpDest, ref state, pc, count - 1,
                NextHandler<BlockFlag>(ref stack, ref state, pc));
        }

        /// <summary>Transfers to the successor of a prevalidated PUSH2 jump.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePrepaidJump<TConditional>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TConditional : struct, IFlag
        {
            nint count = state.OpCodeCount;
            if (TConditional.IsActive)
            {
                bool fallThrough;
                if (typeof(TConditional) == typeof(InvertedLtFlag))
                {
                    nint head = stack.Head - 2;
                    stack.Head = head;
                    ref ulong second = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize));
                    fallThrough = EvmInstructions.CompareWords<EvmInstructions.OpLt>(
                        ref Unsafe.Add(ref second, EvmStack.WordSize / sizeof(ulong)), ref second);
                }
                else
                {
                    ref byte condition = ref Unsafe.Add(ref stack.StackBase, --stack.Head * EvmStack.WordSize);
                    fallThrough = EvmStack.IsSlotZero(ref condition);
                }

                if (fallThrough)
                {
                    // Only the taken edge executes the marker reserved by the entry guard.
                    pc += typeof(TConditional) == typeof(InvertedLtFlag) ? 6 : 4;
                    return TailDispatch(ref stack, gas + GasCostOf.JumpDest, ref state, pc, count - 1,
                        NextHandler<BlockFlag>(ref stack, ref state, pc));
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
