// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Operation = Nethermind.Evm.CodeAnalysis.BasicBlockProgram.Operation;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _blockHandlers;

    internal bool CanRunBasicBlocks => typeof(TGasPolicy) == typeof(EthereumGasPolicy) && _cachedOpcodeTable is { HasHooks: false } && !IsTracingActions;

    internal static bool IsInvalidOpcode(OpcodeBody body) => ReferenceEquals(body, BodyDescriptions<InvalidOpcode>.Terminating);

    internal static bool IsApproveOpcode(OpcodeBody body) =>
        !body.HasCheckedBody && ReferenceEquals(body, BodyDescriptions<ApproveOpcode>.Terminating);

    internal static bool IsRevertOpcode(OpcodeBody body) =>
        !body.HasCheckedBody && ReferenceEquals(body, BodyDescriptions<RevertOpcode<OffFlag>>.Terminating);

    internal static bool IsStandardSLoad(OpcodeBody body) =>
        ReferenceEquals(body, BodyDescriptions<SLoadOpcode<OffFlag, Eip8038Off, OnFlag, OffFlag, OffFlag>>.Continuing) ||
        (Eip8038Constants.ColdStorageAccess == GasCostOf.ColdSLoad &&
         ReferenceEquals(body, BodyDescriptions<SLoadOpcode<OffFlag, Eip8038On, OnFlag, OffFlag, OffFlag>>.Continuing));

    private sealed partial class OpcodeTable
    {
        public bool HasHooks => opcodeHooks;
        private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _blocks;
        private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _cancelableBlocks;
        private PrecodeStubResolver.ResolvedSlot? _blocksResolved;
        private PrecodeStubResolver.ResolvedSlot? _cancelableBlocksResolved;

        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] GetBlockHandlers(
            IReleaseSpec spec, bool cancelable)
        {
            ref delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? slot = ref cancelable ? ref _cancelableBlocks : ref _blocks;
            ref PrecodeStubResolver.ResolvedSlot? resolved = ref cancelable ? ref _cancelableBlocksResolved : ref _blocksResolved;
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? handlers = Volatile.Read(ref slot);
            if (handlers is null)
            {
                handlers = CreateBlockHandlers(spec, cancelable);
                handlers = Interlocked.CompareExchange(ref slot, handlers, null) ?? handlers;
            }

            if (PrecodeStubResolver.IsSupported &&
                !PrecodeStubResolver.ResolvedSlot.IsCurrent(Volatile.Read(ref resolved), PrecodeStubResolver.VerifiedVersion))
                PrecodeStubResolver.ResolveIfNeeded(ref resolved, handlers, tracksPendingStubs: true);
            return handlers;
        }

        private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] CreateBlockHandlers(
            IReleaseSpec spec, bool cancelable)
        {
            EnsureOpcodeStubResolverInitialized();
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers =
                cancelable ? GenerateOpcodeHandlers<OffFlag, OnFlag>(spec) : GenerateOpcodeHandlers<OffFlag, OffFlag>(spec);
            // EIP-8038 retains the same warm and cold SLOAD prices.
            if (SpecFlags.Eip2929(spec) && !SpecFlags.Eip8279(spec) && !SpecFlags.Eip8360(spec)
                && (!SpecFlags.Eip8038(spec) || Eip8038Constants.ColdStorageAccess == GasCostOf.ColdSLoad))
                BindSlot((byte)Instruction.SLOAD, &RawCalliHelper.LoadStorage<EvmInstructions.Op1>);

            Bind(Operation.Decode, &RawCalliHelper.DecodeBlock);
            Bind(Operation.Selector, &RawCalliHelper.DirectSelect<EvmInstructions.Op1>);
            Bind(Operation.ThreeSelectors, &RawCalliHelper.DirectSelect<EvmInstructions.Op3>);
            Bind(Operation.SelectorPivot, &RawCalliHelper.DirectSelect<EvmInstructions.Op0>);
            Bind(Operation.ReadSelector, &RawCalliHelper.DirectExtract);
            Bind(Operation.Jump, &RawCalliHelper.ImmediateJump<EvmInstructions.Op1, OffFlag>);
            Bind(Operation.JumpIf, &RawCalliHelper.ImmediateJump<EvmInstructions.Op1, OnFlag>);
            Bind(Operation.DiscardJump, &RawCalliHelper.ImmediateJump<EvmInstructions.Op0, OffFlag>);
            Bind(Operation.PushSLoad, &RawCalliHelper.LoadStorage<EvmInstructions.Op0>);
            Bind(Operation.SwapSLoad, &RawCalliHelper.LoadStorage<EvmInstructions.Op2>);
            Bind(Operation.Return1, &RawCalliHelper.DirectReturn<EvmInstructions.Op1>);
            Bind(Operation.Return2, &RawCalliHelper.DirectReturn<EvmInstructions.Op2>);
            Bind(Operation.Return3, &RawCalliHelper.DirectReturn<EvmInstructions.Op3>);
            Bind(Operation.Return4, &RawCalliHelper.DirectReturn<EvmInstructions.Op4>);
            Bind(Operation.ReturnZero, &RawCalliHelper.DirectReturn<EvmInstructions.Op5>);
            Bind(Operation.ReturnConstant, &RawCalliHelper.DirectReturn<EvmInstructions.Op6>);
            Bind(Operation.ReturnAfterPop, &RawCalliHelper.DirectReturn<EvmInstructions.Op7>);
            Bind(Operation.Call, &RawCalliHelper.DirectCall<EvmInstructions.Op1>);
            Bind(Operation.CallDup, &RawCalliHelper.DirectCall<EvmInstructions.Op2>);
            Bind(Operation.CallZeroDup, &RawCalliHelper.DirectCall<EvmInstructions.Op3>);
            Bind(Operation.CallConstantDup, &RawCalliHelper.DirectCall<EvmInstructions.Op4>);
            Bind(Operation.AddJump, &RawCalliHelper.DirectCall<EvmInstructions.Op5>);
            Bind(Operation.JumpIfZero, &RawCalliHelper.DirectBranch<EvmInstructions.Op0, OffFlag, OnFlag, OffFlag>);
            Bind(Operation.DupJumpIf, &RawCalliHelper.DirectBranch<EvmInstructions.Op1, OffFlag, OffFlag, OffFlag>);
            Bind(Operation.DupJumpIfZero, &RawCalliHelper.DirectBranch<EvmInstructions.Op1, OffFlag, OnFlag, OffFlag>);
            Bind(Operation.Lt, &RawCalliHelper.DirectBranch<EvmInstructions.Op0, EvmInstructions.OpLt, OffFlag, OnFlag>);
            Bind(Operation.NotLt, &RawCalliHelper.DirectBranch<EvmInstructions.Op0, EvmInstructions.OpLt, OnFlag, OnFlag>);
            Bind(Operation.DupLt, &RawCalliHelper.DirectBranch<EvmInstructions.Op1, EvmInstructions.OpLt, OffFlag, OffFlag>);
            Bind(Operation.DupNotLt, &RawCalliHelper.DirectBranch<EvmInstructions.Op1, EvmInstructions.OpLt, OnFlag, OffFlag>);
            Bind(Operation.DupDupLt, &RawCalliHelper.DirectBranch<EvmInstructions.Op2, EvmInstructions.OpLt, OffFlag, OffFlag>);
            Bind(Operation.DupDupNotLt, &RawCalliHelper.DirectBranch<EvmInstructions.Op2, EvmInstructions.OpLt, OnFlag, OffFlag>);
            Bind(Operation.Gt, &RawCalliHelper.DirectBranch<EvmInstructions.Op0, EvmInstructions.OpGt, OffFlag, OnFlag>);
            Bind(Operation.NotGt, &RawCalliHelper.DirectBranch<EvmInstructions.Op0, EvmInstructions.OpGt, OnFlag, OnFlag>);
            Bind(Operation.DupGt, &RawCalliHelper.DirectBranch<EvmInstructions.Op1, EvmInstructions.OpGt, OffFlag, OffFlag>);
            Bind(Operation.DupNotGt, &RawCalliHelper.DirectBranch<EvmInstructions.Op1, EvmInstructions.OpGt, OnFlag, OffFlag>);
            Bind(Operation.DupDupGt, &RawCalliHelper.DirectBranch<EvmInstructions.Op2, EvmInstructions.OpGt, OffFlag, OffFlag>);
            Bind(Operation.DupDupNotGt, &RawCalliHelper.DirectBranch<EvmInstructions.Op2, EvmInstructions.OpGt, OnFlag, OffFlag>);
            Bind(Operation.Eq, &RawCalliHelper.DirectBranch<EvmInstructions.Op0, EvmInstructions.OpBitwiseEq, OffFlag, OnFlag>);
            Bind(Operation.NotEq, &RawCalliHelper.DirectBranch<EvmInstructions.Op0, EvmInstructions.OpBitwiseEq, OnFlag, OnFlag>);
            Bind(Operation.DupEq, &RawCalliHelper.DirectBranch<EvmInstructions.Op1, EvmInstructions.OpBitwiseEq, OffFlag, OffFlag>);
            Bind(Operation.DupNotEq, &RawCalliHelper.DirectBranch<EvmInstructions.Op1, EvmInstructions.OpBitwiseEq, OnFlag, OffFlag>);
            Bind(Operation.Mask160, &RawCalliHelper.FastMask<EvmInstructions.Op20, EvmInstructions.Op1>);
            Bind(Operation.And160, &RawCalliHelper.FastMask<EvmInstructions.Op20, EvmInstructions.Op2>);
            Bind(Operation.DupAnd160, &RawCalliHelper.FastMask<EvmInstructions.Op20, EvmInstructions.Op3>);
            Bind(Operation.Mask64, &RawCalliHelper.FastMask<EvmInstructions.Op8, EvmInstructions.Op1>);
            Bind(Operation.And64, &RawCalliHelper.FastMask<EvmInstructions.Op8, EvmInstructions.Op2>);
            Bind(Operation.DupAnd64, &RawCalliHelper.FastMask<EvmInstructions.Op8, EvmInstructions.Op3>);
            Bind(Operation.Literal160, &RawCalliHelper.FastMask<EvmInstructions.Op20, EvmInstructions.Op4>);
            Bind(Operation.LiteralDup160, &RawCalliHelper.FastMask<EvmInstructions.Op20, EvmInstructions.Op5>);
            Bind(Operation.Literal64, &RawCalliHelper.FastMask<EvmInstructions.Op8, EvmInstructions.Op4>);
            Bind(Operation.PushAdd, &RawCalliHelper.FastSum<EvmInstructions.Op1>);
            Bind(Operation.PushDupAdd, &RawCalliHelper.FastSum<EvmInstructions.Op2>);
            Bind(Operation.DupAdd, &RawCalliHelper.FastSum<EvmInstructions.Op3>);
            Bind(Operation.DupDupAdd, &RawCalliHelper.FastSum<EvmInstructions.Op4>);
            Bind(Operation.CheckedMultiply, &RawCalliHelper.CheckedMultiply);
            Bind(Operation.CheckedArrayLoad, &RawCalliHelper.CheckedArrayLoad);
            Bind(Operation.PushPush, &RawCalliHelper.FastPair<OnFlag>);
            Bind(Operation.PushDup, &RawCalliHelper.FastPair<OffFlag>);
            Bind(Operation.ImmediateKeccak, &RawCalliHelper.ImmediateKeccak);
            Bind(Operation.Push0MLoad, &RawCalliHelper.ImmediateMemory<EvmInstructions.Op0, OffFlag>);
            Bind(Operation.Push1MLoad, &RawCalliHelper.ImmediateMemory<EvmInstructions.Op1, OffFlag>);
            Bind(Operation.Push2MLoad, &RawCalliHelper.ImmediateMemory<EvmInstructions.Op2, OffFlag>);
            Bind(Operation.Push0MStore, &RawCalliHelper.ImmediateMemory<EvmInstructions.Op0, OnFlag>);
            Bind(Operation.Push1MStore, &RawCalliHelper.ImmediateMemory<EvmInstructions.Op1, OnFlag>);
            Bind(Operation.Push2MStore, &RawCalliHelper.ImmediateMemory<EvmInstructions.Op2, OnFlag>);
            Bind(Operation.DupDup, &RawCalliHelper.ShuffleDups);
            Bind(Operation.SwapDup, &RawCalliHelper.ShuffleSwapDup);
            Bind(Operation.DupSwap, &RawCalliHelper.ShuffleDupSwap<EvmInstructions.Op0>);
            Bind(Operation.DupSwapPop, &RawCalliHelper.ShuffleDupSwap<EvmInstructions.Op1>);
            Bind(Operation.Reverse, &RawCalliHelper.ShuffleReverseBelowTop);
            Bind(Operation.Pop2, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op0, EvmInstructions.Op2>);
            Bind(Operation.Pop3, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op0, EvmInstructions.Op3>);
            Bind(Operation.Pop4, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op0, EvmInstructions.Op4>);
            Bind(Operation.Pop5, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op0, EvmInstructions.Op5>);
            Bind(Operation.SwapPop, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op1, EvmInstructions.Op1>);
            Bind(Operation.SwapPop2, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op1, EvmInstructions.Op2>);
            Bind(Operation.SwapPop3, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op1, EvmInstructions.Op3>);
            Bind(Operation.SwapPop4, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op1, EvmInstructions.Op4>);
            Bind(Operation.SwapPop5, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op1, EvmInstructions.Op5>);
            Bind(Operation.SwapSwap, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op2, EvmInstructions.Op0>);
            Bind(Operation.SwapSwapPop, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op2, EvmInstructions.Op1>);
            Bind(Operation.SwapSwapPop2, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op2, EvmInstructions.Op2>);
            Bind(Operation.SwapSwapPop3, &RawCalliHelper.ShuffleSwaps<EvmInstructions.Op2, EvmInstructions.Op3>);
            Bind(Operation.PushShl, &RawCalliHelper.FastShift<OnFlag>);
            Bind(Operation.PushShr, &RawCalliHelper.FastShift<OffFlag>);
            Bind(Operation.Push2Jump, &RawCalliHelper.ImmediateJump<EvmInstructions.Op2, OffFlag>);
            Bind(Operation.Push2JumpIf, &RawCalliHelper.ImmediateJump<EvmInstructions.Op2, OnFlag>);
            Bind(Operation.Push2, &RawCalliHelper.Push2);
            Bind(Operation.CopyLoop, &RawCalliHelper.CopyLoop);
            Bind(Operation.ReplaceSum, &RawCalliHelper.ReplaceSum);
            Bind(Operation.DupMStore, &RawCalliHelper.DupMStore);
            Bind(Operation.DupLoad, &RawCalliHelper.DupLoad);
            return handlers;

            void Bind(Operation operation, delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType> handler) =>
                BindSlot(BasicBlockProgram.Slot(operation), handler);

            void BindSlot(byte slot, delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType> handler)
            {
                if (!RuntimeFeature.IsDynamicCodeSupported) EnsureThinHandler((nint)handler);
                handlers[slot] = AsTableEntry(handler);
            }
        }
    }

    internal EvmExceptionType RunBasicBlocks<TCancelable>(BasicBlockProgram program, scoped ref EvmStack stack,
        scoped ref TGasPolicy gas, ref nint programCounter)
        where TCancelable : struct, IFlag
    {
        Debug.Assert(CanRunBasicBlocks && program.BodySetId == _frameCodeBodies?.Id);
        Debug.Assert(_cachedOpcodeTable is not null);
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers =
            _blockHandlers ??= _cachedOpcodeTable.GetBlockHandlers(Spec, TCancelable.IsActive);
        stack.DispatchCode = ref MemoryMarshal.GetArrayDataReference(program.Dispatch);
        EvmExceptionType result = RunDispatchLoop<OffFlag, TCancelable>(ref stack, ref gas, ref programCounter, handlers);
        stack.DispatchCode = ref stack.Code;
        return result;
    }

    internal EvmExceptionType RunBasicBlocks(BasicBlockProgram program, scoped ref EvmStack stack, scoped ref TGasPolicy gas,
        ref nint programCounter, FrameRunFlags flags) =>
        (flags & FrameRunFlags.Cancelable) != 0
            ? RunBasicBlocks<OnFlag>(program, ref stack, ref gas, ref programCounter)
            : RunBasicBlocks<OffFlag>(program, ref stack, ref gas, ref programCounter);

    private static partial class RawCalliHelper
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint NextHandler(ref EvmStack stack, ref DispatchState state, nint pc) =>
            (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.DispatchCode, pc)];

        // A failed entry guard retries the first instruction with the original PC, gas and stack.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint OriginalHandler(ref EvmStack stack, ref DispatchState state, nint pc) =>
            (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.Code, pc)];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool FitsStack(nint head, int inputs, int peak) =>
            (nuint)(head - inputs) < (uint)(EvmStack.MaxStackSize - inputs - peak);

        // On EIP-2929 the cold price bounds both paths. Retry before warming the slot on a failed guard.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType LoadStorage<TDepth>(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TDepth : struct, EvmInstructions.IOpCount
        {
            VirtualMachine<TGasPolicy> vm = state.Vm;
            int depth = TDepth.Count;
            int ops = depth switch { 0 => 2, 1 => 1, _ => 3 };
            ulong cost = (ulong)(ops - 1) * GasCostOf.VeryLow;
            nint head = stack.Head;
            bool badStack = depth == 0 ? head >= EvmStack.MaxStackSize - 1 : head < depth;
            if ((gas < GasCostOf.ColdSLoad + cost) | badStack | vm.IsTracingOpLevelStorage)
                return TailDispatch(ref stack, gas, ref state, pc, count, depth == 1
                    ? (nint)vm._opcodeHandlers[(byte)Instruction.SLOAD]
                    : OriginalHandler(ref stack, ref state, pc));

            // PUSH1 puts the result in a new slot. SWAP1 SLOAD SWAP1 replaces the second word.
            ref UInt256 word = ref Unsafe.As<byte, UInt256>(ref Unsafe.Add(ref stack.StackBase, (head - depth) * EvmStack.WordSize));
            VmState<TGasPolicy> frame = vm.VmState;
            StorageCell cell = depth == 0
                ? new(frame.Env.ExecutingAccount, new UInt256(Unsafe.Add(ref stack.Code, pc + 1)))
                : new(frame.Env.ExecutingAccount, in word);
            if (depth == 0) stack.Head = head + 1;
            gas -= cost;
            vm.MetricsCounters.IncrementSLoad();
            gas -= frame.AccessTracker.WarmUp(in cell) ? GasCostOf.ColdSLoad : GasCostOf.WarmStateRead;
            vm.WorldState.Get(in cell, out word);
            pc += depth == 1 ? 1 : 3;
            return TailDispatch(ref stack, gas, ref state, pc, count + ops, NextHandler(ref stack, ref state, pc));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType DecodeBlock(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            Debug.Assert(state.Vm._frameCodeBodies is not null && (nuint)pc < (nuint)stack.CodeLength);
            // INVALID charges gas. Raw private bytes and INVALID must each run their own original handler.
            byte raw = Unsafe.Add(ref stack.Code, pc);
            if (BasicBlockProgram.IsPrivate(raw))
                return TailDispatch(ref stack, gas, ref state, pc, count, (nint)state.Vm._opcodeHandlers[raw]);

            ReadOnlySpan<byte> code = MemoryMarshal.CreateReadOnlySpan(ref stack.Code, (int)stack.CodeLength);
            Operation operation = BasicBlockProgram.Decode(code, (int)pc, state.Vm._frameCodeBodies, stack.JumpDestinationBitmap);
            byte slot = operation == Operation.Ordinary ? raw : BasicBlockProgram.Slot(operation);
            // Every worker decodes the same immutable code and fork. A stale read just repeats this decode.
            Volatile.Write(ref Unsafe.Add(ref stack.DispatchCode, pc), slot);
            return TailDispatch(ref stack, gas, ref state, pc, count, (nint)state.OpcodeHandlers[slot]);
        }
    }
}
