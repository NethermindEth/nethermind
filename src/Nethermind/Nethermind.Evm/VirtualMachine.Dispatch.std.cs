// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using InlineIL;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Int256;

namespace Nethermind.Evm;

using static Nethermind.Evm.VirtualMachineStatics;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    internal ref struct DispatchState
    {
        /// <summary>The authoritative frame gas policy; scalar execution gas is synchronized through this reference.</summary>
        public ref TGasPolicy Gas;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* OpcodeHandlers;
        public VirtualMachine<TGasPolicy> Vm;

        /// <summary>The running frame's memory, which the memory fast paths reach without going through <see cref="Vm"/>.</summary>
        /// <remarks>
        /// Captured as the chain starts, so it holds for that frame only. A handler that stages a call or create frame, or
        /// halts, must leave the chain.
        /// </remarks>
        public ref EvmPooledMemory Memory;

        /// <summary>Where the chain stopped. Valid when the chain returns.</summary>
        /// <remarks>
        /// This and <see cref="OpCodeCount"/> ride the dispatch signature while the chain runs. A counter
        /// in the struct would be a narrow read-modify-write through a byref on every opcode, which the
        /// zkEVM guest charges at roughly twenty times an aligned load.
        /// </remarks>
        public nint FinalProgramCounter;

        /// <summary>How many opcodes the chain ran.</summary>
        /// <remarks>
        /// Held as <see langword="nint"/> rather than <see langword="int"/> so the counter the tail-call
        /// chain threads through every handler is register-width: a 32-bit one makes a target whose
        /// registers are wider sign-extend it on each increment and each hand-off.
        /// </remarks>
        public nint OpCodeCount;

        /// <summary>The opcode count from which a taken jump leaves the chain for a cancellation poll.</summary>
        /// <remarks>Set by the cancelable driver before it enters the chain; the chain reads it only in bodies that may jump.</remarks>
        public nint CancellationPollAt;
    }

    /// <summary>Whether an untraced Ethereum handler may keep execution gas in its scalar argument.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CarriesExecutionGas<TTracingInst>()
        where TTracingInst : struct, IFlag =>
        !TTracingInst.IsActive && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);

    /// <summary>Whether dispatch handlers for <typeparamref name="TTracingInst"/> emit action-level stack-underflow details.</summary>
    /// <remarks>
    /// Only traced and action-tracing tables carry this reporting. Ordinary untraced tables omit it so
    /// unchecked handlers drop the pre-execution stack-head capture and underflow tail call.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TracesActionUnderflow<TTracingInst>()
        where TTracingInst : struct, IFlag =>
        DispatchFlags.ConstTracing && (TTracingInst.IsActive || typeof(TTracingInst) == typeof(ActionTracingFlag));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetExecutionGas(ref TGasPolicy gas, ulong value) =>
        Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value = value;

    /// <summary>Whether <typeparamref name="TOpcode"/> runs untraced as a fused body on the carried gas.</summary>
    /// <remarks>
    /// Its charges leave a failed charge's gas in place (<c>EvmInstructions.ChargeFixedGas</c>), so the handler reports
    /// that gas from the carried gas when it exits; see <see cref="ReportCarriedGasHalt"/>.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RunsFusedOnCarriedGas<TOpcode, TTracingInst>()
        where TTracingInst : struct, IFlag =>
        CarriesExecutionGas<TTracingInst>()
        && (typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>) || typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OnFlag>)
            || typeof(TOpcode) == typeof(JumpOpcode<OffFlag>));

    /// <summary>Passes the out-of-gas halt of a fused body run on the carried gas to the frame's policy.</summary>
    /// <param name="frameGas">The frame's policy.</param>
    /// <param name="gas">The carried gas, which the failed charge left as it found it.</param>
    /// <returns>The execution gas the halted frame keeps: none, as a failed charge on the frame's policy leaves it.</returns>
    /// <remarks>
    /// Reported on the exit path from the gas the handler carries anyway, rather than rebuilt after the body from the gas
    /// the handler started with, which would keep that gas live across the body and cost the hot path a register.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReportCarriedGasHalt(ref TGasPolicy frameGas, ulong gas)
    {
        TGasPolicy.OnFixedGasOutOfGas(ref frameGas, gas);
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HandlerGas<TTracingInst>(ref TGasPolicy gas)
        where TTracingInst : struct, IFlag =>
        CarriesExecutionGas<TTracingInst>() ? GetExecutionGas(ref gas) : 0;

    /// <summary>Stores <paramref name="handler"/> under the table's declared entry type.</summary>
    /// <remarks>
    /// The declared type is shared with the zkEVM tables, but every host handler takes execution gas as a scalar, so
    /// each call site must cast the entry back to the <see langword="ulong"/> signature. Invoked through the declared
    /// type, a handler would read the gas reference as the gas value and never synchronize <see cref="DispatchState.Gas"/>.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> AsTableEntry(
        delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType> handler) =>
        (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)(nint)handler;

    /// <summary>Whether dispatch may read past the end of the code instead of checking the program counter.</summary>
    /// <remarks>
    /// No opcode moves the counter more than <see cref="CodeAnalysis.CodeInfo.ExecutionPadding"/> - 1 bytes past the end,
    /// and the padding is all STOP, so running off the end halts on its own. Traced runs keep the checks because an
    /// implicit STOP is traced at the original end of the code.
    /// </remarks>
    private static bool ReadsPastCodeEnd<TTracingInst>() where TTracingInst : struct, IFlag => !TTracingInst.IsActive;

    /// <summary>Whether the chain halted on a STOP read from the padding rather than from the code.</summary>
    /// <remarks>
    /// A STOP inside the code leaves the counter at most at the code length; one in the padding leaves it past it.
    /// Only the opcode count needs adjusting: <c>RunByteCode</c> treats <c>Stop</c> as it does the <c>None</c> of an
    /// implicit STOP, and the one check that tells them apart runs only when tracing, which never reads the padding.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HaltedInPadding<TTracingInst>(EvmExceptionType exceptionType, nint finalProgramCounter, nint codeLength)
        where TTracingInst : struct, IFlag =>
        ReadsPastCodeEnd<TTracingInst>() && exceptionType == EvmExceptionType.Stop && (nuint)finalProgramCounter > (nuint)codeLength;

    /// <summary>Runs the current frame's bytecode until it halts, faults, or yields a child frame.</summary>
    /// <param name="stack">The frame's operand stack, original bytecode and dispatch bytes.</param>
    /// <param name="gas">The gas policy to update with the frame's remaining gas.</param>
    /// <param name="programCounter">On entry the offset to resume from; on exit the offset reached.</param>
    /// <param name="handlers">The table indexed by <see cref="EvmStack.DispatchCode"/> for this frame.</param>
    /// <param name="opCodesSincePoll">
    /// In a cancelable run, the opcodes of the frame already run since its last poll, by a frame code runner that handed
    /// the frame back; the loop polls at its first taken jump from <see cref="CancellationPollInterval"/> minus these.
    /// </param>
    /// <returns>
    /// The halting reason; <c>None</c>, <c>Stop</c> and <c>Revert</c> are normal halts, while <c>Suspend</c>
    /// indicates a yielded child frame.
    /// </returns>
    [SkipLocalsInit]
    private EvmExceptionType RunDispatchLoop<TTracingInst, TCancelable>(
        scoped ref EvmStack stack,
        scoped ref TGasPolicy gas,
        ref nint programCounter,
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers,
        nint opCodesSincePoll = 0)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        nint pc = programCounter;
        if ((nuint)pc >= (nuint)stack.CodeLength)
            return EvmExceptionType.None;

        Debug.Assert(Unsafe.AreSame(ref stack.Code, ref MemoryMarshal.GetReference(VmState.Env.CodeInfo.ExecutionCodeSpan)),
            "Dispatch must run over CodeInfo's own bytes, which carry the padding it may read into.");

        Debug.Assert(handlers.Length == OpcodeTableSize,
            "Every dispatch table must carry one entry per opcode byte.");

        // Safety: the opcode table remains pinned for the complete tail-call chain. Every bytecode read is
        // preceded by a program-counter bounds check, or lands in the padding that follows
        // CodeInfo.ExecutionCodeSpan, and a byte is a valid index into the 256-entry table.
        fixed (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* opcodeHandlers = &handlers[0])
        {
            DispatchState state = new()
            {
                // Safety: the tail-call chain is fully contained in this invocation, so the reference cannot outlive gas.
                Gas = ref Unsafe.AsRef(in gas),
                OpcodeHandlers = opcodeHandlers,
                Vm = this,
                Memory = ref VmState.Memory,
                // At or below zero once a runner ran a whole interval: the first taken jump then polls.
                CancellationPollAt = TCancelable.IsActive ? CancellationPollInterval - opCodesSincePoll : nint.MaxValue,
            };

            nint opCodeCount = 0;
            // PUSH1 0x80, PUSH1 0x40, MSTORE. The STOP padding makes the lookahead safe even for a truncated prefix.
            if (typeof(TTracingInst) == typeof(OffFlag) && CarriesExecutionGas<TTracingInst>()
                && Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stack.Code, pc)) == 0x4060_8060)
            {
                (pc, opCodeCount) = RunMemorySetup<TCancelable>(pc, ref stack, ref state);
            }

            // The caller polled before entering the loop (RunFrameCode), and a runner that handed the frame back
            // carried its opcodes since then into the poll budget, so a frame polls the same number of times, at the
            // same opcodes, whether a runner ran part of it or not.
            EvmExceptionType exceptionType;
            while (true)
            {
                byte opcode = Unsafe.Add(ref stack.DispatchCode, pc);
                exceptionType = ((delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)(nint)state.OpcodeHandlers[opcode])(
                    ref stack, HandlerGas<TTracingInst>(ref state.Gas), ref state, pc, opCodeCount);

                // A poll unwind is the only successful return with a spent budget and a successor.
                if (!TCancelable.IsActive || exceptionType != EvmExceptionType.None ||
                    state.OpCodeCount < state.CancellationPollAt ||
                    (nuint)state.FinalProgramCounter >= (nuint)stack.CodeLength)
                    break;

                if (_txTracer.IsCancelled)
                    ThrowOperationCanceledException();

                pc = state.FinalProgramCounter;
                opCodeCount = state.OpCodeCount;
                state.CancellationPollAt = opCodeCount + CancellationPollInterval;
            }

            OpCodeCount += (int)state.OpCodeCount;
            programCounter = state.FinalProgramCounter;
            // The padding STOP is not an opcode of the code, so running off the end counts as under checked dispatch.
            if (HaltedInPadding<TTracingInst>(exceptionType, programCounter, stack.CodeLength))
                OpCodeCount--;
            return exceptionType;
        }
    }

    /// <summary>Runs Solidity's memory setup and optional entry guards, or returns the original PC and zero opcodes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (nint Pc, nint OpCodeCount) RunMemorySetup<TCancelable>(
        nint pc, scoped ref EvmStack stack, scoped ref DispatchState state)
        where TCancelable : struct, IFlag
    {
        ref byte code = ref stack.Code;
        if (Unsafe.Add(ref code, pc + 4) != (byte)Instruction.MSTORE || stack.Head >= EvmStack.MaxStackSize - 2) return (pc, 0);

        nint successor;
        nint count;
        ulong additionalGas;
        ulong next = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref code, pc + 5));

        // CALLVALUE, DUP1, ISZERO, PUSH2 d, JUMPI to JUMPDEST, POP. The marker is the ninth opcode.
        if ((next & 0x00ff_0000_ffff_ffff) == 0x0057_0000_6115_8034
            && (!TCancelable.IsActive || state.CancellationPollAt > 9) && stack.Head < EvmStack.MaxStackSize - 3
            && state.Vm.VmState.Env.Value.IsZero)
        {
            const ushort JumpDestPop = (byte)Instruction.JUMPDEST | ((byte)Instruction.POP << 8);
            nint destination = (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref code, pc + 9));
            long[] bitmap = stack.JumpDestinationBitmap;
            uint index = (uint)destination >> 6;
            if (index >= (uint)bitmap.Length || (bitmap[index] & (1L << (int)destination)) == 0
                || Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref code, destination)) != JumpDestPop)
                return (pc, 0);

            successor = destination + 2;
            next = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref code, successor));
            count = 10;
            additionalGas = 2 * GasCostOf.Base + 3 * GasCostOf.VeryLow + GasCostOf.JumpI + GasCostOf.JumpDest;
        }
        else
        {
            successor = pc + 5;
            count = 3;
            additionalGas = 0;
        }

        // PUSH1 4, CALLDATASIZE, LT, PUSH2 d, JUMPI. An untaken jump ignores d.
        if ((next & 0xff00_00ff_ffff_ffff) == 0x5700_0061_1036_0460 && stack.InputDataLength >= 4)
        {
            successor += 8;
            count += 5;
            additionalGas += 3 * GasCostOf.VeryLow + GasCostOf.Base + GasCostOf.JumpI;
        }

        ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref state.Gas).Value;
        return state.Memory.TryInitializeFreeMemoryPointer(ref gasLeft, additionalGas) ? (successor, count) : (pc, 0);
    }

    /// <summary>The dispatch handlers, each of which ends in a tail call through the opcode table.</summary>
    /// <remarks>
    /// The name is NativeAOT's opt-out from fat function pointers (ILC's <c>IsFatPointerCandidate</c>).
    /// Otherwise every managed <c>calli</c> is treated as possibly fat and guarded by a tag test and a second
    /// calling sequence that passes a generic context ahead of the arguments, and the register allocator then
    /// keeps the handler's arguments where that sequence wants them, moving them back for the ordinary call.
    /// The opt-out is sound only while every table entry is exact (unshared) code, hence a thin pointer. The
    /// <c>struct</c> constraints do not guarantee that: a policy such as <c>Policy&lt;string&gt;</c> is shared
    /// through <c>Policy&lt;__Canon&gt;</c>. Table generation therefore rejects fat entries up front
    /// (<see cref="EnsureThinHandler"/>).
    /// </remarks>
    private static partial class RawCalliHelper
    {
        /// <summary>Executes a <see cref="IOpcodeBody.HasCheckedBody"/> opcode against <paramref name="state"/>'s full policy.</summary>
        /// <remarks>Out of line, so the handlers that do not carry execution gas keep the checked body out of their frame.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static OpcodeResult ExecuteCheckedOpcode<TOpcode>(
            ref EvmStack stack,
            ref DispatchState state,
            nint pc)
            where TOpcode : struct, IOpcodeBody =>
            ExecuteCheckedBody<TOpcode>(ref stack, ref state.Gas, ref state, pc);

        /// <summary>
        /// Charges gas, validates the stack and executes a <see cref="IOpcodeBody.HasCheckedBody"/> opcode, which then
        /// cannot fail.
        /// </summary>
        /// <returns>The program counter after the opcode and <c>None</c>, or the unchanged counter and the failure.</returns>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static OpcodeResult ExecuteCheckedBody<TOpcode>(
            ref EvmStack stack,
            ref TGasPolicy gas,
            ref DispatchState state,
            nint pc)
            where TOpcode : struct, IOpcodeBody
        {
            if (!TOpcode.TryConsumeGas(ref gas))
                return new OpcodeResult(pc, EvmExceptionType.OutOfGas);

            if (!CheckedStackFits<TOpcode>(in stack))
                return new OpcodeResult(pc, CheckedStackFailure<TOpcode>(in stack));

            ExecuteCheckedBodyAfterChecks<TOpcode>(ref stack, ref gas, ref state, ref pc);
            return new OpcodeResult(pc, EvmExceptionType.None);
        }

        /// <summary>Whether the stack holds a checked opcode's inputs and has room for its growth.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CheckedStackFits<TOpcode>(in EvmStack stack)
            where TOpcode : struct, IOpcodeBody
        {
            // The head has to lie in [inputs, limit - growth), so one unsigned compare covers both bounds
            // and only the exit works out which one failed.
            if (TOpcode.StackInputs != 0 && TOpcode.StackGrowth > 0)
                return (nuint)(stack.Head - TOpcode.StackInputs) < (nuint)(EvmStack.MaxStackSize - TOpcode.StackGrowth - TOpcode.StackInputs);

            return (TOpcode.StackInputs == 0 || stack.EnsureDepth(TOpcode.StackInputs)) &&
                (TOpcode.StackGrowth <= 0 || stack.Head < EvmStack.MaxStackSize - TOpcode.StackGrowth);
        }

        /// <summary>Which bound a stack that <see cref="CheckedStackFits{TOpcode}"/> rejected failed.</summary>
        /// <remarks>Inlined like everything else in a handler: one out-of-line call anywhere costs a frame on every path.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static EvmExceptionType CheckedStackFailure<TOpcode>(in EvmStack stack)
            where TOpcode : struct, IOpcodeBody =>
            stack.Head < TOpcode.StackInputs ? EvmExceptionType.StackUnderflow : EvmExceptionType.StackOverflow;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecuteCheckedBodyAfterChecks<TOpcode>(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state, ref nint pc)
            where TOpcode : struct, IOpcodeBody
        {
            EvmExceptionType checkedResult;
            if (TOpcode.UsesVm)
                checkedResult = TOpcode.Execute(ref stack, ref gas, state.Vm, ref pc);
            else
                checkedResult = TOpcode.Execute(ref stack, ref gas, null!, ref pc);
            Debug.Assert(checkedResult == EvmExceptionType.None, "HasCheckedBody must not fail after dispatch validates its preconditions.");
        }

        /// <summary>Untraced PUSH2 counting its fused opcodes in the chain's counter.</summary>
        /// <remarks>The machine goes by reference, so only a fused EIP-7979 <c>CALLSUB</c> loads it.</remarks>
        /// <typeparam name="TCarriedGas">Whether <paramref name="gas"/> holds only the carried gas; see <see cref="RunsFusedOnCarriedGas"/>.</typeparam>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static EvmExceptionType ExecuteUntracedPush2<TOpcode, TCarriedGas>(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state, ref nint pc, ref nint opCodeCount, out bool tookJump)
            where TCarriedGas : struct, IFlag =>
            typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OnFlag>)
                ? EvmInstructions.InstructionPush2Core<TGasPolicy, OffFlag, OffFlag, OnFlag, TCarriedGas>(ref stack, ref gas, ref state.Vm, ref pc, ref opCodeCount, out tookJump)
                : EvmInstructions.InstructionPush2Core<TGasPolicy, OffFlag, OffFlag, OffFlag, TCarriedGas>(ref stack, ref gas, ref Unsafe.NullRef<VirtualMachine<TGasPolicy>>(), ref pc, ref opCodeCount, out tookJump);

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteOpcode<TOpcode, TTracingInst, TCancelable, TContinuable>(
            ref EvmStack stack,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount)
            where TOpcode : struct, IOpcodeBody
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
            where TContinuable : struct, IFlag
        {
            bool carriesExecutionGas = CarriesExecutionGas<TTracingInst>();
            nint traceStackHead = TracesActionUnderflow<TTracingInst>() && !TOpcode.HasCheckedBody && !TOpcode.ReportsOwnUnderflow && TOpcode.StackInputs > 0
                ? stack.Head
                : 0;

            // Only a traced run reads the opcode out of the bytecode. The read costs two dependent loads.
            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
            {
                Instruction instruction = (Instruction)Unsafe.Add(ref stack.Code, pc);
                state.Vm.StartInstructionTrace(instruction, TGasPolicy.GetRemainingGas(in state.Gas), (int)pc, in stack,
                    TOpcode.TraceGasCost ?? TOpcode.GetSpecTraceGasCost(state.Vm.Spec), TOpcode.TraceStackInputs ?? TOpcode.StackInputs, TOpcode.StackGrowth);
            }

            if (carriesExecutionGas && TOpcode.HasUntracedFastPath)
            {
                // Fast probes promise to leave the stack and policy untouched when they return false. Keep the
                // probe's policy local so a failed probe cannot touch the authoritative full policy.
                LoadFixedGas(out TGasPolicy fastGas, gas);
                if (TOpcode.TryExecuteFast(ref stack, ref fastGas, ref state))
                {
                    gas = GetExecutionGas(ref fastGas);
                    goto FastPathComplete;
                }

                // The fallback can try another fast path before the plain handler. Each retry receives
                // the original arguments through a direct tail call without another table lookup.
                if (typeof(TOpcode) == typeof(KeccakOpcode))
                    return ExecuteOpcode<KeccakOpcode<OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(CallDataLoadOpcode<OffFlag, OnFlag>))
                    return ExecuteOpcode<CallDataLoadOpcode<OffFlag, OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(CallDataCopyOpcode))
                    return ExecuteOpcode<CallDataCopyOpcode<OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(CodeCopyOpcode<OffFlag, OnFlag>))
                    return ExecuteOpcode<CodeCopyOpcode<OffFlag, OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(ReturnDataCopyOpcode<OffFlag, OnFlag>))
                    return ExecuteOpcode<ReturnDataCopyOpcode, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(ReturnDataCopyOpcode))
                    return ExecuteOpcode<ReturnDataCopyOpcode<OffFlag, OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(MLoadOpcode<OffFlag, OnFlag>))
                    return ExecuteOpcode<MLoadOpcode, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(MLoadOpcode))
                    return ExecuteOpcode<MLoadOpcode<OffFlag, OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(MStoreOpcode<OffFlag, OnFlag>))
                    return ExecuteOpcode<MStoreOpcode<OffFlag, OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(MStore8Opcode<OffFlag, OnFlag>))
                    return ExecuteOpcode<MStore8Opcode<OffFlag, OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
                if (typeof(TOpcode) == typeof(MCopyOpcode<OffFlag, OnFlag>))
                    return ExecuteOpcode<MCopyOpcode<OffFlag, OffFlag>, TTracingInst, OffFlag, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);

                nint fallback = GetFastPathFallback<TOpcode, TTracingInst, TCancelable>();
                Debug.Assert(fallback != 0, "Every HasUntracedFastPath body must map to a fallback handler.");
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

        FastPathComplete:
            pc++;
            opCodeCount++;
            EvmExceptionType exceptionType;
            if (!TTracingInst.IsActive
                && (typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>) || typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OnFlag>)))
            {
                bool tookJump;
                if (carriesExecutionGas)
                {
                    LoadFixedGas(out TGasPolicy localGas, gas);
                    exceptionType = ExecuteUntracedPush2<TOpcode, OnFlag>(ref stack, ref localGas, ref state, ref pc, ref opCodeCount, out tookJump);
                    if (exceptionType != EvmExceptionType.None)
                    {
                        gas = GetExecutionGas(ref localGas);
                        goto Exit;
                    }
                    gas = GetExecutionGas(ref localGas);
                }
                else
                {
                    exceptionType = ExecuteUntracedPush2<TOpcode, OffFlag>(ref stack, ref state.Gas, ref state, ref pc, ref opCodeCount, out tookJump);
                    if (exceptionType != EvmExceptionType.None)
                        goto Exit;
                }

                if (!TContinuable.IsActive)
                    goto Exit;

                Debug.Assert(state.Vm.ReturnData is null,
                    "A handler that stages ReturnData must report a non-None status, or dispatch will continue past the halt");

                // Each outcome resolves its own successor and transfers from its own site, so the predictor gets
                // a taken-jump entry and a fall-through/plain-PUSH2 entry to learn separately (matching ExecuteJumpIfOpcode).
                if (tookJump)
                {
                    if (TCancelable.IsActive && opCodeCount >= state.CancellationPollAt)
                        goto Exit;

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
                }

                nint fallthrough = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.DispatchCode, pc)];
                IL.EnsureLocal(in fallthrough);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Push(fallthrough);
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
            else if (!TTracingInst.IsActive && typeof(TOpcode) == typeof(JumpOpcode<OffFlag>))
            {
                if (carriesExecutionGas)
                {
                    LoadFixedGas(out TGasPolicy localGas, gas);
                    exceptionType = EvmInstructions.InstructionJumpCore<TGasPolicy, OffFlag, OnFlag>(
                        ref stack, ref localGas, null!, ref pc, ref opCodeCount);
                    gas = GetExecutionGas(ref localGas);
                }
                else
                {
                    exceptionType = EvmInstructions.InstructionJumpCore<TGasPolicy, OffFlag, OffFlag>(
                        ref stack, ref state.Gas, null!, ref pc, ref opCodeCount);
                }
            }
            else if (carriesExecutionGas && TOpcode.HasUntracedFastPath)
            {
                exceptionType = EvmExceptionType.None;
            }
            else if (TOpcode.HasCheckedBody)
            {
                if (carriesExecutionGas)
                {
                    Unsafe.SkipInit(out TGasPolicy localGas);
                    bool failed;
                    bool fixedGas = TOpcode.FixedGasCost != ulong.MaxValue;
                    if (X86Base.X64.IsSupported && fixedGas)
                    {
                        // Testing the stack first lets x64 reuse the head in the body. FailCheckedOpcode still charges gas first.
                        if (!CheckedStackFits<TOpcode>(in stack)) goto CheckFailed;
                        failed = gas < TOpcode.FixedGasCost;
                    }
                    else if (fixedGas)
                    {
                        long stackBounds = 0;
                        if (TOpcode.StackInputs > 0)
                            stackBounds = (long)stack.Head - TOpcode.StackInputs;
                        if (TOpcode.StackGrowth > 0)
                            stackBounds |= EvmStack.MaxStackSize - (long)TOpcode.StackGrowth - 1L - (long)stack.Head;
                        failed = (gas < TOpcode.FixedGasCost) | (stackBounds < 0);
                    }
                    else
                    {
                        LoadFixedGas(out localGas, gas);
                        failed = !TOpcode.TryConsumeGas(ref localGas) || !CheckedStackFits<TOpcode>(in stack);
                    }

                    if (!failed) goto ChecksPassed;

                CheckFailed:
                    // A failed check leaves through a direct tail call. Reporting it inline would put a non-tail
                    // call into the handler, causing RyuJIT to save callee-saved registers on the hot path.
                    return FailCheckedOpcode<TOpcode>(ref stack, gas, ref state, pc, opCodeCount);

                ChecksPassed:
                    if (fixedGas)
                        LoadFixedGas(out localGas, gas - TOpcode.FixedGasCost);

                    if (typeof(TOpcode) == typeof(Math2Opcode<EvmInstructions.OpMul, OffFlag>))
                    {
                        gas = GetExecutionGas(ref localGas);
                        EvmInstructions.MultiplyAndAdd(ref stack, ref gas, ref pc, ref opCodeCount);
                    }
                    else
                    {
                        ExecuteCheckedBodyAfterChecks<TOpcode>(ref stack, ref localGas, ref state, ref pc);
                        gas = GetExecutionGas(ref localGas);
                    }
                    exceptionType = EvmExceptionType.None;
                }
                else
                {
                    OpcodeResult checkedResult = ExecuteCheckedOpcode<TOpcode>(ref stack, ref state, pc);
                    pc = checkedResult.ProgramCounter;
                    exceptionType = checkedResult.Exception;
                    if (exceptionType != EvmExceptionType.None)
                    {
                        if (TracesActionUnderflow<TTracingInst>() && state.Vm.IsTracingActions && exceptionType == EvmExceptionType.StackUnderflow)
                            state.Vm.TraceActionErrorDetails($"stack underflow ({stack.Head} <=> {TOpcode.StackInputs})");
                        return ExitOpcode(ref state, carriesExecutionGas, gas, pc, opCodeCount, exceptionType);
                    }
                }
            }
            else if (carriesExecutionGas && TOpcode.ChargesFixedGas)
            {
                LoadFixedGas(out TGasPolicy localGas, gas);
                if (TOpcode.UsesVm)
                    exceptionType = TOpcode.Execute(ref stack, ref localGas, state.Vm, ref pc);
                else
                    exceptionType = TOpcode.Execute(ref stack, ref localGas, null!, ref pc);
                if (exceptionType == EvmExceptionType.OutOfGas) ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                gas = GetExecutionGas(ref localGas);
            }
            else
            {
                if (carriesExecutionGas)
                    SetExecutionGas(ref state.Gas, gas);
                exceptionType = TOpcode.Execute(ref stack, ref state.Gas, state.Vm, ref pc);
                if (carriesExecutionGas)
                    gas = GetExecutionGas(ref state.Gas);
            }

            if (!TContinuable.IsActive)
                goto Exit;

            // The counter is final here, so the target resolves before the halt checks instead of after them.
            // Its load chain then overlaps the rest of the handler. Zero means the counter ran off the end of
            // the code. No table entry is null, so zero cannot mean anything else.
            nint next = 0;
            if (ReadsPastCodeEnd<TTracingInst>() || (nuint)pc < (nuint)stack.CodeLength)
                next = NextHandler(ref stack, ref state, pc);

            if (!TOpcode.HasCheckedBody && exceptionType != EvmExceptionType.None)
                goto Exit;

            Debug.Assert(state.Vm.ReturnData is null,
                "A handler that stages ReturnData must report a non-None status, or dispatch will continue past the halt");

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
                state.Vm.EndInstructionTrace(TGasPolicy.GetRemainingGas(in state.Gas));

            // Reaching here means the halt check passed, so the status is None and gas is valid: the exit
            // block returns exactly that, and one copy of it is smaller than two.
            if (!ReadsPastCodeEnd<TTracingInst>() && next == 0)
                goto Exit;

            if (TCancelable.IsActive && TOpcode.MayJump && opCodeCount >= state.CancellationPollAt)
                goto Exit;

            // Keep the target in a real local so InlineIL can place it above the outgoing arguments.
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

        Exit:
            if (RunsFusedOnCarriedGas<TOpcode, TTracingInst>() && exceptionType == EvmExceptionType.OutOfGas)
                gas = ReportCarriedGasHalt(ref state.Gas, gas);
            Debug.Assert(TracesActionUnderflow<TTracingInst>() || !DispatchFlags.ConstTracing || !state.Vm.IsTracingActions
                || exceptionType != EvmExceptionType.StackUnderflow
                || TOpcode.HasCheckedBody || TOpcode.ReportsOwnUnderflow
                || (TOpcode.StackInputs == 0 && (!TContinuable.IsActive || TOpcode.TraceStackInputs is null)),
                "Action-tracing transactions must dispatch through a table that reports unchecked stack-underflow details.");
            if (TracesActionUnderflow<TTracingInst>() && !TOpcode.HasCheckedBody && !TOpcode.ReportsOwnUnderflow && TOpcode.StackInputs > 0 &&
                exceptionType == EvmExceptionType.StackUnderflow)
            {
                // Reported through a tail call for the same reason as a failed check: the trace string is the only
                // call site in an otherwise leaf unchecked handler such as JUMP.
                ExitOpcode(ref state, carriesExecutionGas, gas, pc, opCodeCount, exceptionType);
                nint underflow = (nint)(delegate*<ref DispatchState, nint, EvmExceptionType>)&ReportUncheckedUnderflow<TOpcode>;
                IL.EnsureLocal(in underflow);
                IL.EnsureLocal(in traceStackHead);

                IL.Emit.Ldarg(nameof(state));
                IL.Push(traceStackHead);
                IL.Push(underflow);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<nint>()));
                IL.Emit.Ret();
                throw IL.Unreachable();
            }
            if (TracesActionUnderflow<TTracingInst>() && TContinuable.IsActive && !TOpcode.ReportsOwnUnderflow && TOpcode.TraceStackInputs is int traceStackInputs &&
                exceptionType == EvmExceptionType.StackUnderflow && state.Vm.IsTracingActions)
            {
                // These bodies keep the depth they started with when they underflow, so it is read on failure rather than before every run.
                state.Vm.TraceActionErrorDetails($"stack underflow ({stack.Head} <=> {traceStackInputs})");
            }
            return ExitOpcode(ref state, carriesExecutionGas, gas, pc, opCodeCount, exceptionType);
        }

        /// <summary>
        /// Emits the action-trace detail for an unchecked opcode that underflowed the stack, after the chain has
        /// already recorded its exit, and returns the underflow status.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ReportUncheckedUnderflow<TOpcode>(
            ref DispatchState state,
            nint traceStackHead)
            where TOpcode : struct, IOpcodeBody
        {
            if (state.Vm.IsTracingActions)
                state.Vm.TraceActionErrorDetails($"stack underflow ({traceStackHead} <=> {TOpcode.StackInputs})");
            return EvmExceptionType.StackUnderflow;
        }

        /// <summary>
        /// Leaves the chain for a checked opcode that failed its gas or stack check under carried execution gas, from
        /// the counters already advanced past it, charging and reporting as the checks do one by one.
        /// </summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType FailCheckedOpcode<TOpcode>(
            ref EvmStack stack,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount)
            where TOpcode : struct, IOpcodeBody
        {
            LoadFixedGas(out TGasPolicy localGas, gas);
            if (!TOpcode.TryConsumeGas(ref localGas))
            {
                ReportFixedGasHalt(ref state.Gas, gas, EvmExceptionType.OutOfGas);
                return ExitOpcode(ref state, carriesExecutionGas: true, GetExecutionGas(ref localGas), pc, opCodeCount, EvmExceptionType.OutOfGas);
            }

            EvmExceptionType stackFailure = CheckedStackFailure<TOpcode>(in stack);
            if (DispatchFlags.ConstTracing && state.Vm.IsTracingActions && stackFailure == EvmExceptionType.StackUnderflow)
                state.Vm.TraceActionErrorDetails($"stack underflow ({stack.Head} <=> {TOpcode.StackInputs})");
            return ExitOpcode(ref state, carriesExecutionGas: true, GetExecutionGas(ref localGas), pc, opCodeCount, stackFailure);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static EvmExceptionType ExitOpcode(ref DispatchState state, bool carriesExecutionGas, ulong gas, nint pc, nint opCodeCount, EvmExceptionType exceptionType)
        {
            if (carriesExecutionGas)
                SetExecutionGas(ref state.Gas, gas);
            state.OpCodeCount = opCodeCount;
            state.FinalProgramCounter = pc;
            return exceptionType;
        }

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteJumpIfOpcode<TTracingInst, TCancelable>(
            ref EvmStack stack,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
        {
            bool carriesExecutionGas = CarriesExecutionGas<TTracingInst>();

            VirtualMachine<TGasPolicy> vm = state.Vm;

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
            {
                Instruction instruction = (Instruction)Unsafe.Add(ref stack.Code, pc);
                vm.StartInstructionTrace(instruction, TGasPolicy.GetRemainingGas(in state.Gas), (int)pc, in stack,
                    GasPolicy.JumpIGasCost.GasCost, stackInputs: 2);
            }

            pc++;
            opCodeCount++;
            nint fallthroughPc = pc;
            EvmExceptionType exceptionType;
            if (carriesExecutionGas)
            {
                LoadFixedGas(out TGasPolicy localGas, gas);
                exceptionType = EvmInstructions.InstructionJumpIfCore(ref stack, ref localGas, ref pc, ref opCodeCount);
                gas = GetExecutionGas(ref localGas);
            }
            else
            {
                OpcodeResult result = TTracingInst.IsActive
                    ? EvmInstructions.InstructionJumpIf(ref stack, ref state.Gas, vm, pc)
                    : EvmInstructions.InstructionJumpIfAndSkipJumpDest(ref stack, ref state.Gas, vm, pc);
                pc = result.ProgramCounter;
                exceptionType = result.Exception;
            }

            if (exceptionType != EvmExceptionType.None)
                goto Exit;

            Debug.Assert(vm.ReturnData is null,
                "A handler that stages ReturnData must report a non-None status, or dispatch will continue past the halt");

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
                vm.EndInstructionTrace(TGasPolicy.GetRemainingGas(in state.Gas));

            // Each outcome resolves its own successor and transfers from its own site, so the predictor gets
            // a taken entry and a fall-through entry to learn separately. Sharing one lookup would let the
            // JIT fold the two transfers back into a single indirect branch.
            if (pc != fallthroughPc)
            {
                if (!ReadsPastCodeEnd<TTracingInst>() && (nuint)pc >= (nuint)stack.CodeLength)
                    goto Exit;

                if (TCancelable.IsActive && opCodeCount >= state.CancellationPollAt)
                    goto Exit;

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
            }
            else
            {
                if (!ReadsPastCodeEnd<TTracingInst>() && (nuint)fallthroughPc >= (nuint)stack.CodeLength)
                    goto Exit;

                nint notTaken = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.DispatchCode, fallthroughPc)];
                IL.EnsureLocal(in notTaken);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Push(notTaken);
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
            }

            throw IL.Unreachable();

        Exit:
            if (carriesExecutionGas && exceptionType == EvmExceptionType.OutOfGas)
                gas = ReportCarriedGasHalt(ref state.Gas, gas);
            return ExitOpcode(ref state, carriesExecutionGas, gas, pc, opCodeCount, exceptionType);
        }

        /// <summary>Marks a direct tail transfer that the opcode weaver emits into the calling handler.</summary>
        private static EvmExceptionType TailDispatch(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount, nint target) =>
            throw new InvalidOperationException("Host tail dispatch was not woven.");

        /// <summary>Executes untraced MUL, DIV or MOD when both operands fit in a single limb, or DIV/MOD by a power of two.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteNarrowArithmetic<TOpMath>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount)
            where TOpMath : struct, EvmInstructions.IOpMath2Param
        {
            if (TryNarrowArithmetic<TOpMath>(ref stack, gas, pc, out byte next))
                return TailDispatch(ref stack, gas - TOpMath.GasCost, ref state, pc + 1, opCodeCount + 1, (nint)state.OpcodeHandlers[next]);

            if (typeof(TOpMath) == typeof(EvmInstructions.OpMul))
                return ExecuteOpcode<Math2Opcode<EvmInstructions.OpMul, OffFlag>, OffFlag, OffFlag, OnFlag>(
                    ref stack, gas, ref state, pc, opCodeCount);
            if (Avx2.IsSupported)
            {
                return typeof(TOpMath) == typeof(EvmInstructions.OpDiv)
                    ? ExecuteWidePowerOfTwo<EvmInstructions.OpDiv>(ref stack, gas, ref state, pc, opCodeCount)
                    : ExecuteWidePowerOfTwo<EvmInstructions.OpMod>(ref stack, gas, ref state, pc, opCodeCount);
            }
            if (typeof(TOpMath) == typeof(EvmInstructions.OpDiv))
                return ExecuteOpcode<Math2Opcode<EvmInstructions.OpDiv, OffFlag>, OffFlag, OffFlag, OnFlag>(
                    ref stack, gas, ref state, pc, opCodeCount);
            return ExecuteOpcode<Math2Opcode<EvmInstructions.OpMod, OffFlag>, OffFlag, OffFlag, OnFlag>(
                ref stack, gas, ref state, pc, opCodeCount);
        }

        /// <summary>Executes untraced 256-bit power-of-two or zero DIV/MOD without a call frame, or forwards to the plain handler.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteWidePowerOfTwo<TOpMath>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount)
            where TOpMath : struct, EvmInstructions.IOpMath2Param
        {
            nint head = stack.Head;
            if (Avx2.IsSupported && head >= 2 && gas >= GasCostOf.Low)
            {
                ref byte slot = ref Unsafe.Add(ref stack.StackBase, (head - 2) * EvmStack.WordSize);
                Vector256<ulong> rightVec = Vector256.LoadUnsafe(ref Unsafe.As<byte, ulong>(ref slot));
                Vector256<ulong> cleared = rightVec & (rightVec - Vector256<ulong>.One);
                if (Avx.TestZ(cleared, cleared))
                {
                    uint nz = Vector256.Equals(rightVec, Vector256<ulong>.Zero).ExtractMostSignificantBits() ^ 0xFu;
                    if ((nz & (nz - 1u)) == 0)
                    {
                        stack.Head = head - 1;
                        if (nz == 0)
                        {
                            EvmStack.WriteSmallWordToSlot(ref slot, 0UL);
                        }
                        else
                        {
                            int limbIndex = BitOperations.TrailingZeroCount(nz);
                            ulong limb = Unsafe.Add(ref Unsafe.As<byte, ulong>(ref slot), limbIndex);
                            if (typeof(TOpMath) == typeof(EvmInstructions.OpDiv))
                            {
                                byte shift = (byte)((limbIndex << 6) + BitOperations.TrailingZeroCount(limb));
                                EvmInstructions.ShiftRightLogicalNeighbor(ref slot, shift);
                            }
                            else
                            {
                                Vector256<long> idx = Vector256.Create((long)limbIndex);
                                Vector256<long> lanes = Vector256.Create(0L, 1L, 2L, 3L);
                                Vector256<ulong> mask = Vector256.GreaterThan(idx, lanes).AsUInt64()
                                    | (Vector256.Equals(idx, lanes).AsUInt64() & Vector256.Create(limb - 1UL));
                                (Vector256.LoadUnsafe(ref Unsafe.As<byte, ulong>(ref slot), 4) & mask).AsByte().StoreUnsafe(ref slot);
                            }
                        }

                        return TailDispatch(ref stack, gas - GasCostOf.Low, ref state, pc + 1, opCodeCount + 1,
                            NextHandler(ref stack, ref state, pc + 1));
                    }
                }
            }

            if (typeof(TOpMath) == typeof(EvmInstructions.OpDiv))
                return ExecuteOpcode<Math2Opcode<EvmInstructions.OpDiv, OffFlag>, OffFlag, OffFlag, OnFlag>(
                    ref stack, gas, ref state, pc, opCodeCount);
            return ExecuteOpcode<Math2Opcode<EvmInstructions.OpMod, OffFlag>, OffFlag, OffFlag, OnFlag>(
                ref stack, gas, ref state, pc, opCodeCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryNarrowArithmetic<TOpMath>(ref EvmStack stack, ulong gas, nint pc, out byte next)
            where TOpMath : struct, EvmInstructions.IOpMath2Param
        {
            next = 0;
            nint head = stack.Head;
            if (head < 2 || gas < TOpMath.GasCost) return false;

            ref byte slot = ref Unsafe.Add(ref stack.StackBase, (head - 2) * EvmStack.WordSize);
            ref ulong limbs = ref Unsafe.As<byte, ulong>(ref slot);
            if (typeof(TOpMath) == typeof(EvmInstructions.OpMul))
            {
                if (Vector256.IsHardwareAccelerated)
                {
                    Vector256<ulong> rightVec = Vector256.LoadUnsafe(ref limbs);
                    Vector256<ulong> leftVec = Vector256.LoadUnsafe(ref limbs, 4);
                    Vector256<ulong> upperMask = Vector256.Create(0UL, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
                    bool narrow = Avx.IsSupported
                        ? Avx.TestZ(rightVec | leftVec, upperMask)
                        : ((rightVec | leftVec) & upperMask) == Vector256<ulong>.Zero;
                    if (!narrow) return false;
                }
                else
                {
                    ref UInt256 right = ref Unsafe.As<byte, UInt256>(ref slot);
                    ref UInt256 left = ref Unsafe.Add(ref right, 1);
                    if ((right.u1 | right.u2 | right.u3 | left.u1 | left.u2 | left.u3) != 0) return false;
                }

                next = Unsafe.Add(ref stack.DispatchCode, pc + 1);
                if (next == (byte)Instruction.ADD) return false;

                stack.Head = head - 1;
                UInt128 product = Math.BigMul(Unsafe.Add(ref limbs, 4), limbs);
                if (Vector128.IsHardwareAccelerated)
                {
                    EvmStack.WriteTwoLimbsToSlot(ref slot, (ulong)product, (ulong)(product >> 64));
                }
                else
                {
                    Unsafe.WriteUnaligned(ref slot, product);
                }
                return true;
            }

            if (X86Base.X64.IsSupported)
            {
                if (Vector256.IsHardwareAccelerated)
                {
                    Vector256<ulong> rightVec = Vector256.LoadUnsafe(ref limbs);
                    Vector256<ulong> leftVec = Vector256.LoadUnsafe(ref limbs, 4);
                    Vector256<ulong> upperMask = Vector256.Create(0UL, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
                    Vector256<ulong> highLimbs = Avx2.IsSupported
                        ? rightVec | Avx2.Permute4x64(leftVec, 0b_11_10_10_00)
                        : rightVec | Vector256.Create(0UL, leftVec.GetElement(2), leftVec.GetElement(2), leftVec.GetElement(3));
                    if (!Avx.TestZ(highLimbs, upperMask)) return false;
                }
                else
                {
                    ref UInt256 right = ref Unsafe.As<byte, UInt256>(ref slot);
                    ref UInt256 left = ref Unsafe.Add(ref right, 1);
                    if ((right.u1 | right.u2 | right.u3 | left.u2 | left.u3) != 0) return false;
                }

                ulong d = limbs;
                ulong l1 = Unsafe.Add(ref limbs, 5);
                // Unsigned l1 < d guarantees both d != 0 and a 64-bit quotient, covering 64/64 and 128/64 in one div.
                if (l1 < d)
                {
                    stack.Head = head - 1;
                    (ulong q0, ulong r0) = EvmInstructions.X64DivRem(Unsafe.Add(ref limbs, 4), l1, d);
                    EvmStack.WriteSmallWordToSlot(ref slot, typeof(TOpMath) == typeof(EvmInstructions.OpDiv) ? q0 : r0);
                    next = Unsafe.Add(ref stack.DispatchCode, pc + 1);
                    return true;
                }

                if (d != 0) return false;

                stack.Head = head - 1;
                EvmStack.WriteSmallWordToSlot(ref slot, 0UL);
                next = Unsafe.Add(ref stack.DispatchCode, pc + 1);
                return true;
            }
            else
            {
                ref UInt256 right = ref Unsafe.As<byte, UInt256>(ref slot);
                ref UInt256 left = ref Unsafe.Add(ref right, 1);
                if ((right.u1 | right.u2 | right.u3 | left.u1 | left.u2 | left.u3) != 0) return false;

                stack.Head = head - 1;
                ulong d = right.u0;
                if (Vector128.IsHardwareAccelerated)
                {
                    ulong value = d == 0 ? 0UL : (typeof(TOpMath) == typeof(EvmInstructions.OpDiv) ? left.u0 / d : left.u0 % d);
                    EvmStack.WriteSmallWordToSlot(ref slot, value);
                }
                else if (d != 0)
                {
                    limbs = typeof(TOpMath) == typeof(EvmInstructions.OpDiv) ? left.u0 / d : left.u0 % d;
                }
                next = Unsafe.Add(ref stack.DispatchCode, pc + 1);
                return true;
            }
        }

        private const ushort SelectorEqual = (byte)Instruction.EQ | ((byte)Instruction.PUSH2 << 8);
        private const ushort SelectorPivot = (byte)Instruction.GT | ((byte)Instruction.PUSH2 << 8);

        /// <summary>Pushes a four-byte literal or enters a chain of selector comparisons.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush4Selectors(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            if (stack.Head >= EvmStack.MaxStackSize - 1 || gas < GasCostOf.VeryLow)
                return ExecuteOpcode<PushOpcode<EvmInstructions.Op4, OffFlag>, OffFlag, OffFlag, OnFlag>(
                    ref stack, gas, ref state, pc, count);

            ref byte immediate = ref Unsafe.Add(ref stack.Code, pc + 1);
            if (Unsafe.Add(ref immediate, 8) == (byte)Instruction.JUMPI
                && Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref immediate, 4)) is SelectorEqual or SelectorPivot)
                return ExecuteSelectorChain(ref stack, gas, ref state, pc, count);

            _ = stack.Push4Bytes<OffFlag, OffFlag>(ref immediate);
            return TailDispatch(ref stack, gas - GasCostOf.VeryLow, ref state, pc + 5, count + 1, NextHandler(ref stack, ref state, pc + 5));
        }

        /// <summary>Executes a PUSH4 comparison and subsequent DUP1 PUSH4 arms until the next ordinary instruction or poll.</summary>
        /// <remarks>The first arm consumes one word. Its checked PUSH4 leaves room for both pushes in later arms.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteSelectorChain(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            const ushort Start = (byte)Instruction.DUP1 | ((byte)Instruction.PUSH4 << 8);
            const ulong FirstCost = BasicBlockProgram.SelectorGas - GasCostOf.VeryLow;
            ref byte immediate = ref Unsafe.Add(ref stack.Code, pc + 1);
            if (stack.Head == 0 || gas < FirstCost + GasCostOf.JumpDest
                || !TrySelectorTarget(ref stack, ref immediate, SelectorOperand(ref stack), out int successor))
                return ExecuteOpcode<PushOpcode<EvmInstructions.Op4, OffFlag>, OffFlag, OffFlag, OnFlag>(
                    ref stack, gas, ref state, pc, count);

            // A standalone PUSH4 can compare a different word from the following DUP1 arms.
            stack.Head--;
            pc += BasicBlockProgram.SelectorBytes - 1;
            gas -= FirstCost;
            count += BasicBlockProgram.SelectorOps - 1;
            ulong operand = stack.Head == 0 ? 0 : SelectorOperand(ref stack);
            while (true)
            {
                if (successor != 0)
                {
                    pc = successor;
                    gas -= GasCostOf.JumpDest;
                    count++;
                    if (count >= state.CancellationPollAt)
                        return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
                }

                if (stack.Head == 0) break;

                ref byte arm = ref Unsafe.Add(ref stack.Code, pc);
                while ((Vector256.IsHardwareAccelerated || AdvSimd.Arm64.IsSupported) && gas >= 3 * BasicBlockProgram.SelectorGas
                    && arm == (byte)Instruction.DUP1 && MissesThreeSelectors(ref arm, operand))
                {
                    pc += 3 * BasicBlockProgram.SelectorBytes;
                    gas -= 3 * BasicBlockProgram.SelectorGas;
                    count += 3 * BasicBlockProgram.SelectorOps;
                    arm = ref Unsafe.Add(ref arm, 3 * BasicBlockProgram.SelectorBytes);
                }

                if (gas < BasicBlockProgram.SelectorGas + GasCostOf.JumpDest
                    || Unsafe.ReadUnaligned<ushort>(ref arm) != Start || Unsafe.Add(ref arm, 10) != (byte)Instruction.JUMPI
                    || Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref arm, 6)) is not (SelectorEqual or SelectorPivot)
                    || !TrySelectorTarget(ref stack, ref Unsafe.Add(ref arm, 2), operand, out successor))
                    break;

                pc += BasicBlockProgram.SelectorBytes;
                gas -= BasicBlockProgram.SelectorGas;
                count += BasicBlockProgram.SelectorOps;
            }

            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong SelectorOperand(ref EvmStack stack)
        {
            ref readonly UInt256 value = ref Unsafe.As<byte, UInt256>(ref stack.PeekBytesByRefUnchecked());
            // Every PUSH4 literal compares below any word wider than 64 bits.
            return value.IsUint64 ? value.u0 : ulong.MaxValue;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TrySelectorTarget(ref EvmStack stack, ref byte immediate, ulong operand, out int successor)
        {
            uint literal = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref immediate));
            successor = 0;
            if (Unsafe.Add(ref immediate, 4) == (byte)Instruction.EQ)
            {
                if (literal != operand) return true;
            }
            else if (literal <= operand) return true;

            int target = (int)EvmStack.ReadPush2(ref Unsafe.Add(ref immediate, 6));
            successor = target + 1;
            return stack.IsJumpDestination(target);
        }

        /// <summary>Checks for three EQ arms with no matching key.</summary>
        /// <remarks>A match in the low 32 bits leaves the full-width comparison and jump validation to the scalar path.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool MissesThreeSelectors(ref byte arm, ulong operand)
        {
            // The remaining 32 bytes of the three arms fit in the execution padding even at the last DUP1.
            Vector256<byte> bytes = Vector256.LoadUnsafe(ref arm, 1);
            Vector256<byte> shape = Vector256.Create(
                (byte)Instruction.PUSH4, 0, 0, 0, 0, (byte)Instruction.EQ, (byte)Instruction.PUSH2, 0, 0, (byte)Instruction.JUMPI,
                (byte)Instruction.DUP1, (byte)Instruction.PUSH4, 0, 0, 0, 0, (byte)Instruction.EQ, (byte)Instruction.PUSH2, 0, 0, (byte)Instruction.JUMPI,
                (byte)Instruction.DUP1, (byte)Instruction.PUSH4, 0, 0, 0, 0, (byte)Instruction.EQ, (byte)Instruction.PUSH2, 0, 0, (byte)Instruction.JUMPI);
            Vector256<byte> mismatch = (bytes ^ shape) & ~Vector256.Equals(shape, Vector256<byte>.Zero);

            if (AdvSimd.Arm64.IsSupported)
            {
                Vector128<byte> packed = AdvSimd.Arm64.VectorTableLookup((bytes.GetLower(), bytes.GetUpper()),
                    Vector128.Create((byte)4, 3, 2, 1, 15, 14, 13, 12, 26, 25, 24, 23, 4, 3, 2, 1));
                return (mismatch.GetLower() | mismatch.GetUpper() | Vector128.Equals(packed.AsUInt32(), Vector128.Create(unchecked((uint)operand))).AsByte()) == Vector128<byte>.Zero;
            }

            // Each key fits in one 128-bit lane. Repeating keys leaves no sentinel that could match an input.
            Vector256<byte> keys = Vector256.Shuffle(bytes, Vector256.Create(
                (byte)4, 3, 2, 1, 15, 14, 13, 12, 4, 3, 2, 1, 15, 14, 13, 12,
                26, 25, 24, 23, 26, 25, 24, 23, 26, 25, 24, 23, 26, 25, 24, 23));
            return (mismatch | Vector256.Equals(keys.AsUInt32(), Vector256.Create(unchecked((uint)operand))).AsByte()) == Vector256<byte>.Zero;
        }

        /// <summary>Executes an untraced JUMP, JUMPI or PUSH2, including a jump immediately after the push.</summary>
        /// <remarks>Each guard fails before any state changes so the plain handler can report the exact fault.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteJumpFast<TPush2, TConditional, TCancelable>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount)
            where TPush2 : struct, IFlag
            where TConditional : struct, IFlag
            where TCancelable : struct, IFlag
        {
            nint head = stack.Head;
            ulong pushCost = TPush2.IsActive ? GasCostOf.VeryLow : 0;
            ulong cost;
            ulong destination;
            if (TPush2.IsActive)
            {
                // Even an elided destination needs room for the temporary push.
                if (head >= EvmStack.MaxStackSize - 1) goto Plain;
                byte next = Unsafe.Add(ref stack.DispatchCode, pc + 3);
                if (next != (byte)Instruction.JUMPI)
                {
                    if (next != (byte)Instruction.JUMP)
                    {
                        if (gas < GasCostOf.VeryLow) goto Plain;
                        _ = stack.PushUInt64<OffFlag, OffFlag>(EvmStack.ReadPush2(ref Unsafe.Add(ref stack.Code, pc + 1)));
                        return TailDispatch(ref stack, gas - GasCostOf.VeryLow, ref state, pc + 3, opCodeCount + 1,
                            (nint)state.OpcodeHandlers[next]);
                    }

                    cost = pushCost + GasCostOf.Jump + GasCostOf.JumpDest;
                    goto Immediate;
                }
            }

            head -= TConditional.IsActive ? 2 : 1;
            if (head < 0) goto Plain;
            ref byte slot = ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize);
            if (TConditional.IsActive || TPush2.IsActive)
            {
                if (EvmStack.IsSlotZero(ref slot)) goto NotTaken;
                cost = pushCost + GasCostOf.JumpI + GasCostOf.JumpDest;
                if (TPush2.IsActive) goto Immediate;
                slot = ref Unsafe.Add(ref slot, EvmStack.WordSize);
            }
            else
            {
                cost = GasCostOf.Jump + GasCostOf.JumpDest;
            }

            ref readonly UInt256 word = ref Unsafe.As<byte, UInt256>(ref slot);
            ulong low = word.u0;
            if (((low >> 32) | word.u1 | word.u2 | word.u3) != 0) goto Plain;
            destination = low;
            goto Taken;

        Immediate:
            destination = EvmStack.ReadPush2(ref Unsafe.Add(ref stack.Code, pc + 1));

        Taken:
            if (gas < cost) goto Plain;
            // Keep both guards in the handler so the JIT can branch directly on the bitmap test.
            long[] bitmap = stack.JumpDestinationBitmap;
            uint index = (uint)destination >> 6;
            if (index >= (uint)bitmap.Length) goto Plain;
            if ((bitmap[index] & (1L << (int)destination)) == 0) goto Plain;

            stack.Head = head;
            gas -= cost;
            pc = (nint)destination + 1;
            opCodeCount += TPush2.IsActive ? 3 : 2;
            if (TCancelable.IsActive && opCodeCount >= state.CancellationPollAt)
                return ExitOpcode(ref state, true, gas, pc, opCodeCount, EvmExceptionType.None);

            return TailDispatch(ref stack, gas, ref state, pc, opCodeCount, NextHandler(ref stack, ref state, pc));

        NotTaken:
            if (gas < pushCost + GasCostOf.JumpI) goto Plain;
            stack.Head = head;
            gas -= pushCost + GasCostOf.JumpI;
            pc += TPush2.IsActive ? 4 : 1;
            opCodeCount += TPush2.IsActive ? 2 : 1;
            return TailDispatch(ref stack, gas, ref state, pc, opCodeCount,
                NextHandler(ref stack, ref state, pc));

        Plain:
            if (TPush2.IsActive)
                return ExecuteOpcode<Push2Opcode<OffFlag, OffFlag>, OffFlag, TCancelable, OnFlag>(
                    ref stack, gas, ref state, pc, opCodeCount);
            if (TConditional.IsActive)
                return ExecuteJumpIfOpcode<OffFlag, TCancelable>(ref stack, gas, ref state, pc, opCodeCount);
            return ExecuteOpcode<JumpOpcode<OffFlag>, OffFlag, TCancelable, OnFlag>(ref stack, gas, ref state, pc, opCodeCount);
        }

        /// <summary>Probes the per-VM limb-order 32/64-byte 2-way memo and delegates misses or plain cases to one fallback.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteKeccakFast(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount)
        {
            nint head = stack.Head;
            if (head < 2) goto Miss;

            ref byte slot = ref Unsafe.Add(ref stack.StackBase, (head - 2) * EvmStack.WordSize);
            ref ulong limbs = ref Unsafe.As<byte, ulong>(ref slot);
            ulong count = limbs;
            if (((count - EvmStack.WordSize) & ~(ulong)EvmStack.WordSize) != 0) goto Miss;

            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ulong> combined = Vector256.LoadUnsafe(ref limbs) | Vector256.LoadUnsafe(ref limbs, 4);
                Vector256<ulong> invalidMask = Vector256.Create(~(ulong)uint.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
                bool valid = Avx.IsSupported
                    ? Avx.TestZ(combined, invalidMask)
                    : (combined & invalidMask) == Vector256<ulong>.Zero;
                if (!valid) goto Miss;
            }
            else
            {
                ref UInt256 lengthWord = ref Unsafe.As<byte, UInt256>(ref slot);
                ref UInt256 offsetWord = ref Unsafe.Add(ref lengthWord, 1);
                if ((lengthWord.u1 | lengthWord.u2 | lengthWord.u3
                    | (offsetWord.u0 >> 32) | offsetWord.u1 | offsetWord.u2 | offsetWord.u3) != 0)
                    goto Miss;
            }

            ulong cost = GasCostOf.Sha3 + (count >> 4) * 3UL;
            if (gas < cost) goto Miss;
            ref byte source = ref state.Memory.GetActiveInitializedRange(Unsafe.Add(ref limbs, 4), count);
            if (Unsafe.IsNullRef(ref source)) goto Miss;

            KeccakMemo? memo = state.Vm._keccakMemo;
            if (memo is null) goto Miss;

            ref ulong hitDigest = ref count == EvmStack.WordSize
                ? ref TryFindKeccak32(memo, ref source)
                : ref TryFindKeccak64(memo, ref source);
            if (Unsafe.IsNullRef(ref hitDigest)) goto Miss;

            WriteKeccakDigest(ref slot, ref hitDigest);
            stack.Head = head - 1;
            gas -= cost;
            pc++;
            return TailDispatch(ref stack, gas, ref state, pc, opCodeCount + 1, NextHandler(ref stack, ref state, pc));

        Miss:
            return ExecuteKeccakMemoMiss(ref stack, gas, ref state, pc, opCodeCount);
        }

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteKeccakMemoMiss(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint opCodeCount)
        {
            nint head = stack.Head;
            if (head < 2) goto Plain;

            ref byte slot = ref Unsafe.Add(ref stack.StackBase, (head - 2) * EvmStack.WordSize);
            ref ulong limbs = ref Unsafe.As<byte, ulong>(ref slot);
            ulong count = limbs;
            if (((count - EvmStack.WordSize) & ~(ulong)EvmStack.WordSize) != 0)
            {
                if (count != 0 || gas < GasCostOf.Sha3 || !EvmStack.IsSlotZero(ref slot)) goto Plain;
                EvmStack.WriteUInt256ToSlot(ref slot, new UInt256(
                    0x7bfad8045d85a470UL, 0xe500b653ca82273bUL, 0x927e7db2dcc703c0UL, 0xc5d2460186f7233cUL));
                stack.Head = head - 1;
                gas -= GasCostOf.Sha3;
                pc++;
                return TailDispatch(ref stack, gas, ref state, pc, opCodeCount + 1, NextHandler(ref stack, ref state, pc));
            }

            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ulong> combined = Vector256.LoadUnsafe(ref limbs) | Vector256.LoadUnsafe(ref limbs, 4);
                Vector256<ulong> invalidMask = Vector256.Create(~(ulong)uint.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
                bool valid = Avx.IsSupported
                    ? Avx.TestZ(combined, invalidMask)
                    : (combined & invalidMask) == Vector256<ulong>.Zero;
                if (!valid) goto Plain;
            }
            else
            {
                ref UInt256 lengthWord = ref Unsafe.As<byte, UInt256>(ref slot);
                ref UInt256 offsetWord = ref Unsafe.Add(ref lengthWord, 1);
                if ((lengthWord.u1 | lengthWord.u2 | lengthWord.u3
                    | (offsetWord.u0 >> 32) | offsetWord.u1 | offsetWord.u2 | offsetWord.u3) != 0)
                    goto Plain;
            }

            ulong cost = GasCostOf.Sha3 + (count >> 4) * 3UL;
            if (gas < cost) goto Plain;
            ref byte source = ref state.Memory.GetActiveInitializedRange(Unsafe.Add(ref limbs, 4), count);
            if (Unsafe.IsNullRef(ref source)) goto Plain;

            EvmWord digest = ComputeAndMemoizeKeccak(state.Vm, ref source, count);
            Unsafe.WriteUnaligned(ref slot, digest);
            stack.Head = head - 1;
            gas -= cost;
            pc++;
            return TailDispatch(ref stack, gas, ref state, pc, opCodeCount + 1, NextHandler(ref stack, ref state, pc));

        Plain:
            return ExecuteOpcode<KeccakOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>(
                ref stack, gas, ref state, pc, opCodeCount);
        }

        /// <summary>Executes PUSH1 (32|64) followed by PUSH0, PUSH1 offset or SWAP1 and KECCAK256.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ImmediateKeccak(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            uint imm = BinaryPrimitives.ReadUInt32LittleEndian(
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref stack.Code, pc + 1), sizeof(uint)));
            uint length = (byte)imm;
            byte second = (byte)(imm >> 8);
            nint head = stack.Head;
            ulong cost;
            ulong offset;
            nint step;
            nint destSlot;
            if (second == (byte)Instruction.SWAP1)
            {
                cost = (2 * GasCostOf.VeryLow + GasCostOf.Sha3) + (ulong)(length >> 4) * 3UL;
                if ((nuint)(head - 1) >= EvmStack.MaxStackSize - 2 || gas < cost) goto Plain;

                destSlot = head - 1;
                ref ulong offsetRef = ref Unsafe.As<byte, ulong>(
                    ref Unsafe.Add(ref stack.StackBase, destSlot * EvmStack.WordSize));
                if (!FitsMemoryOffset(ref offsetRef)) goto Plain;

                offset = offsetRef;
                step = 4;
            }
            else
            {
                if ((nuint)head >= EvmStack.MaxStackSize - 2) goto Plain;

                uint pushWidth = (uint)second - (uint)Instruction.PUSH0;
                cost = (GasCostOf.VeryLow + GasCostOf.Base + GasCostOf.Sha3) + pushWidth + (ulong)(length >> 4) * 3UL;
                if (gas < cost) goto Plain;

                offset = ((imm >> 16) & 0xFFu) & (0u - pushWidth);
                destSlot = head;
                step = 4 + (nint)pushWidth;
            }

            ref byte source = ref state.Memory.GetActiveInitializedRange(offset, length);
            if (Unsafe.IsNullRef(ref source)) goto Plain;

            KeccakMemo? memo = state.Vm._keccakMemo;
            if (memo is null) goto Miss;

            ref ulong hitDigest = ref length == EvmStack.WordSize
                ? ref TryFindKeccak32(memo, ref source)
                : ref TryFindKeccak64(memo, ref source);
            if (Unsafe.IsNullRef(ref hitDigest)) goto Miss;

            WriteKeccakDigest(ref Unsafe.Add(ref stack.StackBase, destSlot * EvmStack.WordSize), ref hitDigest);
            stack.Head = destSlot + 1;
            pc += step;
            return TailDispatch(ref stack, gas - cost, ref state, pc, count + 3, NextHandler(ref stack, ref state, pc));

        Miss:
            return ImmediateKeccakMiss(ref stack, gas, ref state, pc, count);

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ImmediateKeccakMiss(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            uint imm = BinaryPrimitives.ReadUInt32LittleEndian(
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref stack.Code, pc + 1), sizeof(uint)));
            uint length = (byte)imm;
            byte second = (byte)(imm >> 8);
            nint head = stack.Head;
            ulong cost;
            ulong offset;
            nint step;
            nint destSlot;
            if (second == (byte)Instruction.SWAP1)
            {
                cost = (2 * GasCostOf.VeryLow + GasCostOf.Sha3) + (ulong)(length >> 4) * 3UL;
                destSlot = head - 1;
                offset = Unsafe.As<byte, ulong>(ref Unsafe.Add(ref stack.StackBase, destSlot * EvmStack.WordSize));
                step = 4;
            }
            else
            {
                uint pushWidth = (uint)second - (uint)Instruction.PUSH0;
                cost = (GasCostOf.VeryLow + GasCostOf.Base + GasCostOf.Sha3) + pushWidth + (ulong)(length >> 4) * 3UL;
                offset = ((imm >> 16) & 0xFFu) & (0u - pushWidth);
                destSlot = head;
                step = 4 + (nint)pushWidth;
            }

            ref byte source = ref state.Memory.GetActiveInitializedRange(offset, length);
            EvmWord digest = ComputeAndMemoizeKeccak(state.Vm, ref source, length);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref stack.StackBase, destSlot * EvmStack.WordSize), digest);
            stack.Head = destSlot + 1;
            pc += step;
            return TailDispatch(ref stack, gas - cost, ref state, pc, count + 3, NextHandler(ref stack, ref state, pc));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref ulong TryFindKeccak32(KeccakMemo memo, ref byte source)
        {
            if (memo.Entries32 is not { } entries32) return ref Unsafe.NullRef<ulong>();

            uint hash = HashKeccak32(ref source);
            uint set = hash & (KeccakMemo.Sets32 - 1);
            uint tag = (hash >> 16) | 1u;
            uint pair = Unsafe.Add(ref Unsafe.As<KeccakMemo.Tags32Map, uint>(ref memo.Tags32), set);
            if ((ushort)pair == tag)
            {
                ref ulong way0 = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries32), (nuint)set * KeccakMemo.Set32Words);
                if (Matches32(ref source, ref way0))
                    return ref Unsafe.Add(ref way0, 4);
            }
            if ((pair >> 16) == tag)
            {
                ref ulong way1 = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries32), (nuint)set * KeccakMemo.Set32Words + 8);
                if (Matches32(ref source, ref way1))
                    return ref Unsafe.Add(ref way1, 4);
            }
            return ref Unsafe.NullRef<ulong>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref ulong TryFindKeccak64(KeccakMemo memo, ref byte source)
        {
            if (memo.Entries64 is not { } entries64) return ref Unsafe.NullRef<ulong>();

            uint hash = HashKeccak64(ref source);
            uint set = hash & (KeccakMemo.Sets64 - 1);
            uint tag = (hash >> 16) | 1u;
            uint pair = Unsafe.Add(ref Unsafe.As<KeccakMemo.Tags64Map, uint>(ref memo.Tags64), set);
            if ((ushort)pair == tag)
            {
                ref ulong way0 = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries64), (nuint)set * KeccakMemo.Set64Words);
                if (Matches64(ref source, ref way0))
                    return ref Unsafe.Add(ref way0, 8);
            }
            if ((pair >> 16) == tag)
            {
                ref ulong way1 = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries64),
                    (nuint)set * KeccakMemo.Set64Words + KeccakMemo.Way64Words);
                if (Matches64(ref source, ref way1))
                    return ref Unsafe.Add(ref way1, 8);
            }
            return ref Unsafe.NullRef<ulong>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static EvmWord ComputeAndMemoizeKeccak(VirtualMachine<TGasPolicy> vm, ref byte source, ulong count)
        {
            KeccakMemo memo = vm._keccakMemo ?? CreateKeccakMemo(vm);
            KeccakCache.ComputeTo(MemoryMarshal.CreateReadOnlySpan(ref source, (int)count), out ValueHash256 hash);
            EvmWord digest = Unsafe.As<ValueHash256, EvmWord>(ref hash).ByteSwap();

            if (count == EvmStack.WordSize)
            {
                ulong[] entries32 = memo.Entries32 ??= GC.AllocateUninitializedArray<ulong>(KeccakMemo.Sets32 * KeccakMemo.Set32Words);
                uint h = HashKeccak32(ref source);
                uint set = h & (KeccakMemo.Sets32 - 1);
                uint tag = (h >> 16) | 1u;
                ref uint pairRef = ref Unsafe.Add(ref Unsafe.As<KeccakMemo.Tags32Map, uint>(ref memo.Tags32), set);
                uint pair = pairRef;
                uint way;
                if ((ushort)pair == 0)
                {
                    way = 0;
                    pairRef = pair | tag;
                }
                else if ((pair >> 16) == 0)
                {
                    way = 1;
                    pairRef = pair | (tag << 16);
                }
                else
                {
                    if ((++memo.Misses & 15u) != 0)
                        return digest;
                    ref ulong victimWord = ref Unsafe.Add(ref Unsafe.As<KeccakMemo.Victim32Map, ulong>(ref memo.Victim32), set >> 6);
                    way = (uint)((victimWord >> (int)set) & 1UL);
                    victimWord ^= 1UL << (int)set;
                    pairRef = way == 0 ? (pair & 0xFFFF0000u) | tag : (pair & 0x0000FFFFu) | (tag << 16);
                }

                ref ulong target = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries32), (nuint)set * KeccakMemo.Set32Words + way * 8);
                Unsafe.WriteUnaligned(ref Unsafe.As<ulong, byte>(ref target), Unsafe.ReadUnaligned<EvmWord>(ref source));
                Unsafe.WriteUnaligned(ref Unsafe.As<ulong, byte>(ref Unsafe.Add(ref target, 4)), digest);
            }
            else
            {
                ulong[] entries64 = memo.Entries64 ??= GC.AllocateUninitializedArray<ulong>(KeccakMemo.Sets64 * KeccakMemo.Set64Words);
                uint h = HashKeccak64(ref source);
                uint set = h & (KeccakMemo.Sets64 - 1);
                uint tag = (h >> 16) | 1u;
                ref uint pairRef = ref Unsafe.Add(ref Unsafe.As<KeccakMemo.Tags64Map, uint>(ref memo.Tags64), set);
                uint pair = pairRef;
                uint way;
                if ((ushort)pair == 0)
                {
                    way = 0;
                    pairRef = pair | tag;
                }
                else if ((pair >> 16) == 0)
                {
                    way = 1;
                    pairRef = pair | (tag << 16);
                }
                else
                {
                    if ((++memo.Misses & 15u) != 0)
                        return digest;
                    ref ulong victimWord = ref Unsafe.Add(ref Unsafe.As<KeccakMemo.Victim64Map, ulong>(ref memo.Victim64), set >> 6);
                    way = (uint)((victimWord >> (int)set) & 1UL);
                    victimWord ^= 1UL << (int)set;
                    pairRef = way == 0 ? (pair & 0xFFFF0000u) | tag : (pair & 0x0000FFFFu) | (tag << 16);
                }

                ref ulong target = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries64),
                    (nuint)set * KeccakMemo.Set64Words + way * KeccakMemo.Way64Words);
                Unsafe.WriteUnaligned(ref Unsafe.As<ulong, byte>(ref target), Unsafe.ReadUnaligned<EvmWord>(ref source));
                Unsafe.WriteUnaligned(ref Unsafe.As<ulong, byte>(ref Unsafe.Add(ref target, 4)),
                    Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Add(ref source, EvmStack.WordSize)));
                Unsafe.WriteUnaligned(ref Unsafe.As<ulong, byte>(ref Unsafe.Add(ref target, 8)), digest);
            }

            return digest;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static KeccakMemo CreateKeccakMemo(VirtualMachine<TGasPolicy> vm)
        {
            KeccakMemo memo = new();
            vm._keccakMemo = memo;
            return memo;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint HashKeccak32(ref byte source)
        {
            ref ulong words = ref Unsafe.As<byte, ulong>(ref source);
            if (Sse42.X64.IsSupported || Crc32.Arm64.IsSupported)
            {
                uint c0 = BitOperations.Crc32C(0u, words);
                uint c1 = BitOperations.Crc32C(0x9E3779B9u, Unsafe.Add(ref words, 1));
                c0 = BitOperations.Crc32C(c0, Unsafe.Add(ref words, 2));
                c1 = BitOperations.Crc32C(c1, Unsafe.Add(ref words, 3));
                return BitOperations.Crc32C(c0, c1);
            }
            else
            {
                const ulong M0 = 0x9E3779B97F4A7C15UL;
                const ulong M1 = 0xBF58476D1CE4E5B9UL;
                ulong mix = (words + Unsafe.Add(ref words, 2) * M0) ^ (Unsafe.Add(ref words, 1) + Unsafe.Add(ref words, 3) * M1);
                ulong folded = (mix + (mix >> 32)) * M0;
                return (uint)(folded >> 32);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint HashKeccak64(ref byte source)
        {
            ref ulong words = ref Unsafe.As<byte, ulong>(ref source);
            if (Sse42.X64.IsSupported || Crc32.Arm64.IsSupported)
            {
                uint c0 = BitOperations.Crc32C(0u, words);
                uint c1 = BitOperations.Crc32C(0x9E3779B9u, Unsafe.Add(ref words, 1));
                c0 = BitOperations.Crc32C(c0, Unsafe.Add(ref words, 2));
                c1 = BitOperations.Crc32C(c1, Unsafe.Add(ref words, 3));
                c0 = BitOperations.Crc32C(c0, Unsafe.Add(ref words, 4));
                c1 = BitOperations.Crc32C(c1, Unsafe.Add(ref words, 5));
                c0 = BitOperations.Crc32C(c0, Unsafe.Add(ref words, 6));
                c1 = BitOperations.Crc32C(c1, Unsafe.Add(ref words, 7));
                return BitOperations.Crc32C(c0, c1);
            }
            else
            {
                const ulong M0 = 0x9E3779B97F4A7C15UL;
                const ulong M1 = 0xBF58476D1CE4E5B9UL;
                ulong a = words ^ (Unsafe.Add(ref words, 5) * M1);
                ulong b = Unsafe.Add(ref words, 1) ^ Unsafe.Add(ref words, 6);
                ulong c = Unsafe.Add(ref words, 2) ^ Unsafe.Add(ref words, 7);
                ulong d = Unsafe.Add(ref words, 3) ^ (Unsafe.Add(ref words, 4) * M0);
                ulong mix = (a + c * M0) ^ (b + d * M1);
                ulong folded = (mix + (mix >> 32)) * M0;
                return (uint)(folded >> 32);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Matches32(ref byte source, ref ulong entry)
        {
            ref ulong words = ref Unsafe.As<byte, ulong>(ref source);
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ulong> diff = Vector256.LoadUnsafe(ref words) ^ Vector256.LoadUnsafe(ref entry);
                return Avx.IsSupported ? Avx.TestZ(diff, diff) : diff == Vector256<ulong>.Zero;
            }
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<ulong> diff = (Vector128.LoadUnsafe(ref words) ^ Vector128.LoadUnsafe(ref entry))
                    | (Vector128.LoadUnsafe(ref words, 2) ^ Vector128.LoadUnsafe(ref entry, 2));
                return diff == Vector128<ulong>.Zero;
            }
            return ((words ^ entry)
                | (Unsafe.Add(ref words, 1) ^ Unsafe.Add(ref entry, 1))
                | (Unsafe.Add(ref words, 2) ^ Unsafe.Add(ref entry, 2))
                | (Unsafe.Add(ref words, 3) ^ Unsafe.Add(ref entry, 3))) == 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Matches64(ref byte source, ref ulong entry)
        {
            ref ulong words = ref Unsafe.As<byte, ulong>(ref source);
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ulong> diff = (Vector256.LoadUnsafe(ref words) ^ Vector256.LoadUnsafe(ref entry))
                    | (Vector256.LoadUnsafe(ref words, 4) ^ Vector256.LoadUnsafe(ref entry, 4));
                return Avx.IsSupported ? Avx.TestZ(diff, diff) : diff == Vector256<ulong>.Zero;
            }
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<ulong> diff = (Vector128.LoadUnsafe(ref words) ^ Vector128.LoadUnsafe(ref entry))
                    | (Vector128.LoadUnsafe(ref words, 2) ^ Vector128.LoadUnsafe(ref entry, 2))
                    | (Vector128.LoadUnsafe(ref words, 4) ^ Vector128.LoadUnsafe(ref entry, 4))
                    | (Vector128.LoadUnsafe(ref words, 6) ^ Vector128.LoadUnsafe(ref entry, 6));
                return diff == Vector128<ulong>.Zero;
            }
            return ((words ^ entry)
                | (Unsafe.Add(ref words, 1) ^ Unsafe.Add(ref entry, 1))
                | (Unsafe.Add(ref words, 2) ^ Unsafe.Add(ref entry, 2))
                | (Unsafe.Add(ref words, 3) ^ Unsafe.Add(ref entry, 3))
                | (Unsafe.Add(ref words, 4) ^ Unsafe.Add(ref entry, 4))
                | (Unsafe.Add(ref words, 5) ^ Unsafe.Add(ref entry, 5))
                | (Unsafe.Add(ref words, 6) ^ Unsafe.Add(ref entry, 6))
                | (Unsafe.Add(ref words, 7) ^ Unsafe.Add(ref entry, 7))) == 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteKeccakDigest(ref byte slot, ref ulong digestRef)
        {
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256.LoadUnsafe(ref digestRef).AsByte().StoreUnsafe(ref slot);
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                Vector128.LoadUnsafe(ref digestRef).AsByte().StoreUnsafe(ref slot);
                Vector128.LoadUnsafe(ref digestRef, 2).AsByte().StoreUnsafe(ref slot, 16);
            }
            else
            {
                EvmStack.WriteUInt256ToSlot(ref slot, in Unsafe.As<ulong, UInt256>(ref digestRef));
            }
        }
    }
}
