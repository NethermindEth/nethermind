// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InlineIL;
using Nethermind.Core;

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

        /// <summary>The running frame's code, so the next handler resolves without going through <see cref="Stack"/>.</summary>
        public ref byte Code;

        /// <summary>The running frame's stack, as a reference to its first byte; see <see cref="Stack"/>.</summary>
        /// <remarks>A ref field cannot refer to a ref struct, so the reference is typed as <see langword="byte"/>.</remarks>
        public ref byte FrameStack;

        /// <summary>The running frame's stack.</summary>
        /// <remarks>
        /// The handlers carry the stack head in their first argument, so <see cref="EvmStack.Head"/> is current only
        /// around the bodies that take this stack, and once the chain leaves.
        /// </remarks>
        public readonly ref EvmStack Stack => ref Unsafe.As<byte, EvmStack>(ref FrameStack);

        /// <summary>Where the chain stopped. Written only as the chain leaves.</summary>
        /// <remarks>
        /// This and <see cref="OpCodeCount"/> ride the dispatch signature while the chain runs. A counter
        /// in the struct would be a narrow read-modify-write through a byref on every opcode, which the
        /// zkEVM guest charges at roughly twenty times an aligned load.
        /// </remarks>
        public nint FinalProgramCounter;

        /// <summary>How many opcodes the chain ran. Written only as the chain leaves.</summary>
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
    /// The declared type is shared with the zkEVM tables, but every host handler takes the stack head and execution gas
    /// as scalars, so each call site must cast the entry back to the host signature. Invoked through the declared type,
    /// a handler would read the stack reference as the head and the gas reference as the gas value.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> AsTableEntry(
        delegate*<nint, ulong, ref DispatchState, nint, nint, EvmExceptionType> handler) =>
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
    /// <param name="programCounter">On entry the offset to resume from; on exit the offset reached.</param>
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
        nint opCodesSincePoll = 0)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if ((nuint)programCounter >= (nuint)stack.CodeLength)
            return EvmExceptionType.None;

        Debug.Assert(Unsafe.AreSame(ref stack.Code, ref MemoryMarshal.GetReference(VmState.Env.CodeInfo.ExecutionCodeSpan)),
            "Dispatch must run over CodeInfo's own bytes, which carry the padding it may read into.");

        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers = _opcodeHandlers;
        Debug.Assert(handlers.Length == OpcodeTableSize,
            "Every dispatch table must carry one entry per opcode byte.");

        // Safety: the opcode table remains pinned for the complete tail-call chain. Every bytecode read is
        // preceded by a program-counter bounds check, or lands in the padding that follows
        // CodeInfo.ExecutionCodeSpan, and a byte is a valid index into the 256-entry table.
        fixed (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* opcodeHandlers = &handlers[0])
        {
            if (!TCancelable.IsActive)
            {
                DispatchState state = new()
                {
                    // Safety: the tail-call chain is fully contained in this invocation, so the reference cannot outlive gas.
                    Gas = ref Unsafe.AsRef(in gas),
                    OpcodeHandlers = opcodeHandlers,
                    Vm = this,
                    Memory = ref VmState.Memory,
                    FrameStack = ref Unsafe.As<EvmStack, byte>(ref stack),
                    Code = ref stack.Code,
                };

                byte opcode = Unsafe.Add(ref stack.Code, programCounter);
                EvmExceptionType ordinaryExceptionType = ((delegate*<nint, ulong, ref DispatchState, nint, nint, EvmExceptionType>)(nint)opcodeHandlers[opcode])(
                    stack.Head, HandlerGas<TTracingInst>(ref gas), ref state, programCounter, 0);
                OpCodeCount += (int)state.OpCodeCount;
                programCounter = state.FinalProgramCounter;
                // The padding STOP is not an opcode of the code, so running off the end counts as under checked dispatch.
                if (HaltedInPadding<TTracingInst>(ordinaryExceptionType, programCounter, stack.CodeLength))
                    OpCodeCount--;
                return ordinaryExceptionType;
            }

            DispatchState cancelableState = new()
            {
                // Safety: the tail-call chain is fully contained in this invocation, so the reference cannot outlive gas.
                Gas = ref Unsafe.AsRef(in gas),
                OpcodeHandlers = opcodeHandlers,
                Vm = this,
                Memory = ref VmState.Memory,
                FrameStack = ref Unsafe.As<EvmStack, byte>(ref stack),
                Code = ref stack.Code,
                // At or below zero once a runner ran a whole interval: the first taken jump then polls.
                CancellationPollAt = CancellationPollInterval - opCodesSincePoll,
            };

            // The caller polled before entering the loop (RunFrameCode), and a runner that handed the frame back
            // carried its opcodes since then into the poll budget, so a frame polls the same number of times, at the
            // same opcodes, whether a runner ran part of it or not.
            nint pc = programCounter;
            nint opCodeCount = 0;
            EvmExceptionType exceptionType;
            while (true)
            {
                byte opcode = Unsafe.Add(ref stack.Code, pc);
                exceptionType = ((delegate*<nint, ulong, ref DispatchState, nint, nint, EvmExceptionType>)(nint)opcodeHandlers[opcode])(
                    stack.Head, HandlerGas<TTracingInst>(ref gas), ref cancelableState, pc, opCodeCount);

                // A poll unwind is the only successful return with a spent budget and a successor.
                if (exceptionType != EvmExceptionType.None ||
                    cancelableState.OpCodeCount < cancelableState.CancellationPollAt ||
                    (nuint)cancelableState.FinalProgramCounter >= (nuint)stack.CodeLength)
                    break;

                if (_txTracer.IsCancelled)
                    ThrowOperationCanceledException();

                pc = cancelableState.FinalProgramCounter;
                opCodeCount = cancelableState.OpCodeCount;
                cancelableState.CancellationPollAt = opCodeCount + CancellationPollInterval;
            }

            OpCodeCount += (int)cancelableState.OpCodeCount;
            programCounter = cancelableState.FinalProgramCounter;
            if (HaltedInPadding<TTracingInst>(exceptionType, programCounter, stack.CodeLength))
                OpCodeCount--;
            return exceptionType;
        }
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
    private static class RawCalliHelper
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

            if (!CheckedStackFits<TOpcode>(stack.Head))
                return new OpcodeResult(pc, CheckedStackFailure<TOpcode>(stack.Head));

            ExecuteCheckedBodyAfterChecks<TOpcode>(ref stack, ref gas, ref state, ref pc);
            return new OpcodeResult(pc, EvmExceptionType.None);
        }

        /// <summary>Whether the stack holds a checked opcode's inputs and has room for its growth.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CheckedStackFits<TOpcode>(nint stackHead)
            where TOpcode : struct, IOpcodeBody
        {
            // The head has to lie in [inputs, limit - growth), so one unsigned compare covers both bounds
            // and only the exit works out which one failed.
            if (TOpcode.StackInputs != 0 && TOpcode.StackGrowth > 0)
                return (nuint)(stackHead - TOpcode.StackInputs) < (nuint)(EvmStack.MaxStackSize - TOpcode.StackGrowth - TOpcode.StackInputs);

            return (TOpcode.StackInputs == 0 || stackHead >= TOpcode.StackInputs) &&
                (TOpcode.StackGrowth <= 0 || stackHead < EvmStack.MaxStackSize - TOpcode.StackGrowth);
        }

        /// <summary>Which bound a stack that <see cref="CheckedStackFits{TOpcode}"/> rejected failed.</summary>
        /// <remarks>Inlined like everything else in a handler: one out-of-line call anywhere costs a frame on every path.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static EvmExceptionType CheckedStackFailure<TOpcode>(nint stackHead)
            where TOpcode : struct, IOpcodeBody =>
            stackHead < TOpcode.StackInputs ? EvmExceptionType.StackUnderflow : EvmExceptionType.StackOverflow;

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
            nint stackHead,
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
            ref EvmStack stack = ref state.Stack;
            nint traceStackHead = TracesActionUnderflow<TTracingInst>() && !TOpcode.HasCheckedBody && !TOpcode.ReportsOwnUnderflow && TOpcode.StackInputs > 0
                ? stackHead
                : 0;

            // Only a traced run reads the opcode out of the bytecode. The read costs two dependent loads.
            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
            {
                stack.Head = stackHead;
                Instruction instruction = (Instruction)Unsafe.Add(ref stack.Code, pc);
                state.Vm.StartInstructionTrace(instruction, TGasPolicy.GetRemainingGas(in state.Gas), (int)pc, in stack,
                    TOpcode.TraceGasCost ?? TOpcode.GetSpecTraceGasCost(state.Vm.Spec), TOpcode.TraceStackInputs ?? TOpcode.StackInputs, TOpcode.StackGrowth);
            }

            if (carriesExecutionGas && TOpcode.HasUntracedFastPath)
            {
                // Fast probes promise to leave the stack and policy untouched when they return false. Keep the
                // probe's policy local so a failed probe cannot touch the authoritative full policy.
                LoadFixedGas(out TGasPolicy fastGas, gas);
                EvmStack fastStack = new(in stack, stackHead);
                if (TOpcode.TryExecuteFast(ref fastStack, ref fastGas, ref state))
                {
                    stackHead = fastStack.Head;
                    gas = GetExecutionGas(ref fastGas);
                    goto FastPathComplete;
                }

                // A direct tail call to the named plain handler adds no call or table lookup to the fast handler.
                // The plain handler starts the opcode over from the unchanged arguments and dispatches its successor through the same table.
                nint fallback = GetFastPathFallback<TOpcode, TTracingInst, TCancelable>();
                Debug.Assert(fallback != 0, "Every HasUntracedFastPath body must map to a plain fallback handler.");
                IL.EnsureLocal(in fallback);

                IL.Emit.Ldarg(nameof(stackHead));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Push(fallback);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<nint>(),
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
                // CALLSUB can allocate the return stack, which may throw past ExitOpcode.
                if (typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OnFlag>))
                    stack.Head = stackHead;

                EvmStack local = new(in stack, stackHead);
                if (carriesExecutionGas)
                {
                    LoadFixedGas(out TGasPolicy localGas, gas);
                    exceptionType = ExecuteUntracedPush2<TOpcode, OnFlag>(ref local, ref localGas, ref state, ref pc, ref opCodeCount, out tookJump);
                    stackHead = local.Head;
                    gas = GetExecutionGas(ref localGas);
                    if (exceptionType != EvmExceptionType.None)
                        goto Exit;
                }
                else
                {
                    exceptionType = ExecuteUntracedPush2<TOpcode, OffFlag>(ref local, ref state.Gas, ref state, ref pc, ref opCodeCount, out tookJump);
                    stackHead = local.Head;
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

                    nint taken = (nint)state.OpcodeHandlers[Unsafe.Add(ref state.Code, pc)];
                    IL.EnsureLocal(in taken);

                    IL.Emit.Ldarg(nameof(stackHead));
                    IL.Emit.Ldarg(nameof(gas));
                    IL.Emit.Ldarg(nameof(state));
                    IL.Emit.Ldarg(nameof(pc));
                    IL.Emit.Ldarg(nameof(opCodeCount));
                    IL.Push(taken);
                    IL.Emit.Tail();
                    IL.Emit.Calli(new StandAloneMethodSig(
                        CallingConventions.Standard,
                        TypeRef.Type<EvmExceptionType>(),
                        TypeRef.Type<nint>(),
                        TypeRef.Type<ulong>(),
                        TypeRef.Type<DispatchState>().MakeByRefType(),
                        TypeRef.Type<nint>(),
                        TypeRef.Type<nint>()));
                    IL.Emit.Ret();
                    throw IL.Unreachable();
                }

                nint fallthrough = (nint)state.OpcodeHandlers[Unsafe.Add(ref state.Code, pc)];
                IL.EnsureLocal(in fallthrough);

                IL.Emit.Ldarg(nameof(stackHead));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Push(fallthrough);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<ulong>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>()));
                IL.Emit.Ret();
                throw IL.Unreachable();
            }
            else if (!TTracingInst.IsActive && typeof(TOpcode) == typeof(JumpOpcode<OffFlag>))
            {
                EvmStack local = new(in stack, stackHead);
                if (carriesExecutionGas)
                {
                    LoadFixedGas(out TGasPolicy localGas, gas);
                    exceptionType = EvmInstructions.InstructionJumpCore<TGasPolicy, OffFlag, OnFlag>(
                        ref local, ref localGas, null!, ref pc, ref opCodeCount);
                    gas = GetExecutionGas(ref localGas);
                }
                else
                {
                    exceptionType = EvmInstructions.InstructionJumpCore<TGasPolicy, OffFlag, OffFlag>(
                        ref local, ref state.Gas, null!, ref pc, ref opCodeCount);
                }
                stackHead = local.Head;
            }
            else if (carriesExecutionGas && TOpcode.HasUntracedFastPath)
            {
                exceptionType = EvmExceptionType.None;
            }
            else if (TOpcode.HasCheckedBody)
            {
                if (carriesExecutionGas)
                {
                    LoadFixedGas(out TGasPolicy localGas, gas);
                    if (!TOpcode.TryConsumeGas(ref localGas) || !CheckedStackFits<TOpcode>(stackHead))
                    {
                        // A failed check leaves through a tail call. Reporting it here would put a call into the
                        // handler, and RyuJIT then saves callee-saved registers on every path, including the one
                        // every checked opcode takes.
                        nint failure = (nint)(delegate*<nint, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&FailCheckedOpcode<TOpcode>;
                        IL.EnsureLocal(in failure);

                        IL.Emit.Ldarg(nameof(stackHead));
                        IL.Emit.Ldarg(nameof(gas));
                        IL.Emit.Ldarg(nameof(state));
                        IL.Emit.Ldarg(nameof(pc));
                        IL.Emit.Ldarg(nameof(opCodeCount));
                        IL.Push(failure);
                        IL.Emit.Tail();
                        IL.Emit.Calli(new StandAloneMethodSig(
                            CallingConventions.Standard,
                            TypeRef.Type<EvmExceptionType>(),
                            TypeRef.Type<nint>(),
                            TypeRef.Type<ulong>(),
                            TypeRef.Type<DispatchState>().MakeByRefType(),
                            TypeRef.Type<nint>(),
                            TypeRef.Type<nint>()));
                        IL.Emit.Ret();
                        throw IL.Unreachable();
                    }

                    // A body that calls out through the virtual machine can reach state reads that throw past ExitOpcode,
                    // and the frame's stack then reports the head. The other out-of-line bodies call pure helpers.
                    if (TOpcode.CallsOutOfLine && TOpcode.UsesVm)
                        stack.Head = stackHead;

                    EvmStack local = new(in stack, stackHead);
                    ExecuteCheckedBodyAfterChecks<TOpcode>(ref local, ref localGas, ref state, ref pc);
                    Debug.Assert(local.Head == stackHead + TOpcode.StackGrowth, "StackGrowth must be the net change the checked body makes.");
                    stackHead += TOpcode.StackGrowth;
                    gas = GetExecutionGas(ref localGas);
                    exceptionType = EvmExceptionType.None;
                }
                else
                {
                    stack.Head = stackHead;
                    OpcodeResult checkedResult = ExecuteCheckedOpcode<TOpcode>(ref stack, ref state, pc);
                    stackHead = stack.Head;
                    pc = checkedResult.ProgramCounter;
                    exceptionType = checkedResult.Exception;
                    if (exceptionType != EvmExceptionType.None)
                    {
                        if (TracesActionUnderflow<TTracingInst>() && state.Vm.IsTracingActions && exceptionType == EvmExceptionType.StackUnderflow)
                            state.Vm.TraceActionErrorDetails($"stack underflow ({stackHead} <=> {TOpcode.StackInputs})");
                        return ExitOpcode(ref state, carriesExecutionGas, stackHead, gas, pc, opCodeCount, exceptionType);
                    }
                }
            }
            else if (carriesExecutionGas && TOpcode.ChargesFixedGas)
            {
                LoadFixedGas(out TGasPolicy localGas, gas);
                stack.Head = stackHead;
                if (TOpcode.UsesVm)
                    exceptionType = TOpcode.Execute(ref stack, ref localGas, state.Vm, ref pc);
                else
                    exceptionType = TOpcode.Execute(ref stack, ref localGas, null!, ref pc);
                stackHead = stack.Head;
                if (exceptionType == EvmExceptionType.OutOfGas) ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                gas = GetExecutionGas(ref localGas);
            }
            else
            {
                if (carriesExecutionGas)
                    SetExecutionGas(ref state.Gas, gas);
                stack.Head = stackHead;
                exceptionType = TOpcode.Execute(ref stack, ref state.Gas, state.Vm, ref pc);
                stackHead = stack.Head;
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
                next = (nint)state.OpcodeHandlers[Unsafe.Add(ref state.Code, pc)];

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

            IL.Emit.Ldarg(nameof(stackHead));
            IL.Emit.Ldarg(nameof(gas));
            IL.Emit.Ldarg(nameof(state));
            IL.Emit.Ldarg(nameof(pc));
            IL.Emit.Ldarg(nameof(opCodeCount));
            IL.Push(next);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<nint>(),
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
                ExitOpcode(ref state, carriesExecutionGas, stackHead, gas, pc, opCodeCount, exceptionType);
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
            ExitOpcode(ref state, carriesExecutionGas, stackHead, gas, pc, opCodeCount, exceptionType);
            if (TracesActionUnderflow<TTracingInst>() && TContinuable.IsActive && !TOpcode.ReportsOwnUnderflow && TOpcode.TraceStackInputs is int traceStackInputs &&
                exceptionType == EvmExceptionType.StackUnderflow && state.Vm.IsTracingActions)
            {
                // These bodies keep the depth they started with when they underflow, so it is read on failure rather than before every run.
                state.Vm.TraceActionErrorDetails($"stack underflow ({stackHead} <=> {traceStackInputs})");
            }
            return exceptionType;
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
            nint stackHead,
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
                return ExitOpcode(ref state, carriesExecutionGas: true, stackHead, GetExecutionGas(ref localGas), pc, opCodeCount, EvmExceptionType.OutOfGas);
            }

            // Written back before the tracer runs, so a tracer that throws leaves the frame's stack head current.
            EvmExceptionType stackFailure = ExitOpcode(ref state, carriesExecutionGas: true, stackHead, GetExecutionGas(ref localGas), pc, opCodeCount,
                CheckedStackFailure<TOpcode>(stackHead));
            if (DispatchFlags.ConstTracing && state.Vm.IsTracingActions && stackFailure == EvmExceptionType.StackUnderflow)
                state.Vm.TraceActionErrorDetails($"stack underflow ({stackHead} <=> {TOpcode.StackInputs})");
            return stackFailure;
        }

        /// <summary>Writes back what the chain carries, and leaves it with <paramref name="exceptionType"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static EvmExceptionType ExitOpcode(ref DispatchState state, bool carriesExecutionGas, nint stackHead, ulong gas, nint pc, nint opCodeCount, EvmExceptionType exceptionType)
        {
            if (carriesExecutionGas)
                SetExecutionGas(ref state.Gas, gas);
            state.Stack.Head = stackHead;
            state.OpCodeCount = opCodeCount;
            state.FinalProgramCounter = pc;
            return exceptionType;
        }

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteJumpIfOpcode<TTracingInst, TCancelable>(
            nint stackHead,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
        {
            bool carriesExecutionGas = CarriesExecutionGas<TTracingInst>();
            ref EvmStack stack = ref state.Stack;

            VirtualMachine<TGasPolicy> vm = state.Vm;

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
            {
                stack.Head = stackHead;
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
                EvmStack local = new(in stack, stackHead);
                exceptionType = EvmInstructions.InstructionJumpIfCore(ref local, ref localGas, ref pc, ref opCodeCount);
                stackHead = local.Head;
                gas = GetExecutionGas(ref localGas);
            }
            else
            {
                stack.Head = stackHead;
                OpcodeResult result = TTracingInst.IsActive
                    ? EvmInstructions.InstructionJumpIf(ref stack, ref state.Gas, vm, pc)
                    : EvmInstructions.InstructionJumpIfAndSkipJumpDest(ref stack, ref state.Gas, vm, pc);
                stackHead = stack.Head;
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

                nint taken = (nint)state.OpcodeHandlers[Unsafe.Add(ref state.Code, pc)];
                IL.EnsureLocal(in taken);

                IL.Emit.Ldarg(nameof(stackHead));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Push(taken);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<nint>(),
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

                nint notTaken = (nint)state.OpcodeHandlers[Unsafe.Add(ref state.Code, fallthroughPc)];
                IL.EnsureLocal(in notTaken);

                IL.Emit.Ldarg(nameof(stackHead));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Push(notTaken);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<nint>(),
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
            return ExitOpcode(ref state, carriesExecutionGas, stackHead, gas, pc, opCodeCount, exceptionType);
        }
    }
}
