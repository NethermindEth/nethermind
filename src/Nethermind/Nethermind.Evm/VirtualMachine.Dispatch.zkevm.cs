// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InlineIL;
using Nethermind.Core;
using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    internal ref struct DispatchState
    {
        /// <summary>The frame's gas.</summary>
        /// <remarks>
        /// Its remaining execution gas is stale while the chain runs: the chain carries that value in the
        /// dispatch signature and writes it back before any body that takes this policy, and as it leaves.
        /// </remarks>
        public ref TGasPolicy Gas;

        /// <summary>The table the chain dispatches through, for handlers that reload it after their body.</summary>
        /// <remarks>
        /// In the form <see cref="RawCalliHelper.DispatchTable"/> gives, or the handler cache's bias where
        /// <see cref="RawCalliHelper.CachesHandlers"/> is on, so read only through the chain's table helpers.
        /// </remarks>
        public nint* OpcodeHandlers;

        /// <summary>The paired table in the form <see cref="RawCalliHelper.DispatchTable"/> gives, where the chain carries a handler cache instead.</summary>
        public nint* PairedHandlers;

        /// <summary>Whether handlers may write the handler cache the chain carries: not the shared one past the caches' memory bound.</summary>
        public bool HandlerCacheWritable;

        public VirtualMachine<TGasPolicy> Vm;

        /// <summary>The running frame's memory, which handlers that stay in line reach without going through <see cref="Vm"/>.</summary>
        /// <remarks>
        /// Captured as the chain starts, so it holds for that frame only: a handler that changes the running frame must
        /// leave the chain, as every call, create and halt does, or refresh this field.
        /// </remarks>
        public ref EvmPooledMemory Memory;

        /// <summary>Where the chain stopped. Written only as the chain leaves.</summary>
        public nint FinalProgramCounter;

        /// <summary>The stack head the chain stopped at. Written only as the chain leaves.</summary>
        /// <remarks>
        /// Every handler's <c>head</c> argument carries the head, and the frame's <see cref="EvmStack.Head"/> is stale
        /// while the chain runs: any handler in the table must take the head from the argument, store it before code
        /// that reads <see cref="EvmStack.Head"/>, and reload it after.
        /// </remarks>
        public nint Head;
    }

    /// <summary>The gas left at the failed charge of a jump that started with <paramref name="gas"/> and may skip its JUMPDEST.</summary>
    /// <remarks>
    /// Either the jump's own charge failed, leaving all of <paramref name="gas"/>, or the skipped JUMPDEST's single unit
    /// did, which only happens with nothing left.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FusedJumpHaltGas<TCost>(ulong gas) where TCost : struct, GasPolicy.IGasCost =>
        gas < TCost.GasCost ? gas : 0;

    /// <summary>The gas left at the failed charge of a PUSH2 that started with <paramref name="gas"/> and may fuse a jump.</summary>
    /// <param name="gas">The carried gas the PUSH2 started with.</param>
    /// <param name="code">The frame's code.</param>
    /// <param name="pc">The program counter the body halted with.</param>
    /// <remarks>
    /// The push's charge fails with all of <paramref name="gas"/> left. A fused jump's charge fails before the counter
    /// moves, so it still follows the PUSH2 opcode, with the push paid. A skipped JUMPDEST or CALLDEST fails after the
    /// counter moved past it, and only with nothing left.
    /// </remarks>
    private static ulong FusedPush2HaltGas(ulong gas, ref byte code, nint pc) =>
        gas < GasPolicy.VeryLowGasCost.GasCost ? gas
        : Unsafe.Add(ref code, pc - 1) == (byte)Instruction.PUSH2 ? gas - GasPolicy.VeryLowGasCost.GasCost
        : 0;

    // The shared table code declares its entries with the host's dispatch signature. The guest's handlers take the
    // wider one of RawCalliHelper below, so these factories cast them in and every guest call site casts them back.
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        OpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag =>
        AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OnFlag>);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        TerminatingOpcodeHandler<TOpcode, TTracingInst, TCancelable>()
        where TOpcode : struct, IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag =>
        AsTableEntry(&RawCalliHelper.ExecuteOpcode<TOpcode, TTracingInst, TCancelable, OffFlag>);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        JumpIfOpcodeHandler<TTracingInst, TCancelable>()
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag =>
        AsTableEntry(&RawCalliHelper.ExecuteJumpIfOpcode<TTracingInst, TCancelable>);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> AsTableEntry(
        delegate*<ref EvmStack, nuint, ref DispatchState, ref byte, nint, nint*, ref byte, ref byte, EvmExceptionType> handler) =>
        (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)handler;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetExecutionGas(ref TGasPolicy gas, ulong value) => TGasPolicy.SetRemainingGas(ref gas, value);

    /// <summary>The execution gas as the dispatch chain carries it: pointer-sized, in one register on a 32-bit guest.</summary>
    /// <remarks>
    /// A frame's gas never exceeds its transaction's gas limit: 2^24 at most under EIP-7825, and below 2^31 before it
    /// unless the block gas limit is above that. A 32-bit guest stops on gas it cannot carry, rather than run the frame
    /// with a different amount, and so rejects such a block (README of the Airbender guest).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint ChainGas(ulong gas)
    {
        if (IntPtr.Size == sizeof(uint) && gas > int.MaxValue)
            ThrowGasOutOfRange();
        return (nuint)gas;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowGasOutOfRange() => throw new InvalidOperationException("The frame's gas does not fit the 32-bit dispatch chain.");

    /// <summary>The table <see cref="GetCheckedPairedHandlers"/> paired last.</summary>
    private static PairedHandlers? _checkedPairedHandlers;

    private static CodeInfo.HandlerCaches HandlerCaches => field ??= new(writableSlot: RawCalliHelper.InitialSlot(false), readOnlySlot: RawCalliHelper.InitialSlot(true))
    {
        // Only ZisK is measured with compiled segments; they come from the build's guest profile.
        InstallCompiledSegments = ZiskFlag.IsActive && AotSegments.CodeLengths.Length != 0 ? &RawCalliHelper.InstallCompiledSegments : null
    };

    /// <summary>Whether the chain <see cref="RunDispatchLoop{TTracingInst, TCancelable}"/> entered last runs on <see cref="GetCheckedPairedHandlers"/>.</summary>
    private bool _chainTestsEveryCharge;

    /// <summary>The entries of the untraced table (<see cref="OpcodeTable.NoTrace"/>) before the guest's handlers replaced them.</summary>
    /// <remarks>Null when the guest's handlers replace none, as under a gas policy other than <see cref="EthereumGasPolicy"/>.</remarks>
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _sharedHandlers;

    /// <summary>The paired table of the shared handlers only, which test the gas before every charge.</summary>
    /// <remarks>
    /// The entries are those the untraced table had before the guest's handlers replaced them, so the shared handlers
    /// are the instantiations the guest table falls back to: a table of other instantiations would add a copy of every
    /// handler to the guest image. Only the untraced table runs a frame here, as the traced and cancelable ones hold
    /// only the shared handlers already.
    /// </remarks>
    private nint[] GetCheckedPairedHandlers() =>
        PairHandlersOnce<OffFlag>(_sharedHandlers ?? _opcodeHandlers, ref _checkedPairedHandlers);

    /// <summary>Whether a frame with <paramref name="executionGas"/> left must run on <see cref="GetCheckedPairedHandlers"/>.</summary>
    /// <remarks>
    /// The guest's handlers charge some opcodes untested, so past a shortfall they run on to the next test, at the
    /// latest the end of the code. Without this test a frame called with no gas would run all of its code, for the
    /// cost of the call. With it, the frame has at least one unit of gas for each opcode it can run past a shortfall,
    /// and it consumes all of that gas as it halts: no more than any code buys, as every opcode that does not halt
    /// costs at least one unit. The bound is the whole code, not the bytes after the program counter: a frame can jump
    /// back before its shortfall.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TestsEveryCharge(ulong executionGas, nint codeLength) => executionGas < (ulong)codeLength;

    /// <summary>Runs the current frame on the dispatch chain.</summary>
    /// <remarks>
    /// The guest never consults a frame code runner, so a frame always runs on the dispatch chain. A chain that leaves
    /// with <c>Suspend</c> and no staged child ran that child nested, and the frame continues on the handlers its gas
    /// now allows (<see cref="TryRunStagedFrameNested"/>).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EvmExceptionType RunFrameCode<TTracingInst, TCancelable>(
        scoped ref EvmStack stack,
        scoped ref TGasPolicy gas,
        ref nint programCounter)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        EvmExceptionType exceptionType;
        do exceptionType = RunDispatchLoop<TTracingInst, TCancelable>(ref stack, ref gas, ref programCounter);
        while (exceptionType == EvmExceptionType.Suspend && ReturnData is null);
        return exceptionType;
    }

    /// <summary>Runs the current frame's bytecode until it halts, faults, or yields a child frame.</summary>
    /// <param name="programCounter">On entry the offset to resume from; on exit the offset reached.</param>
    /// <returns>
    /// The halting reason; <c>None</c>, <c>Stop</c> and <c>Revert</c> are normal halts, while <c>Suspend</c>
    /// indicates a yielded child frame.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The guest cannot be cancelled (<see cref="DispatchFlags.ConstCancelable"/>), so a cancelable table runs the
    /// chain to its end like any other.
    /// </para>
    /// <para>
    /// A frame with less gas than its code has bytes runs on the shared handlers (<see cref="TestsEveryCharge"/>). The
    /// traced and cancelable tables hold only those already.
    /// </para>
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EvmExceptionType RunDispatchLoop<TTracingInst, TCancelable>(
        scoped ref EvmStack stack,
        scoped ref TGasPolicy gas,
        ref nint programCounter)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if ((nuint)programCounter >= (nuint)stack.CodeLength)
            return EvmExceptionType.None;

        ulong executionGas = GetExecutionGas(ref gas);
        bool testsEveryCharge = !TTracingInst.IsActive && !TCancelable.IsActive && TestsEveryCharge(executionGas, stack.CodeLength);
        _chainTestsEveryCharge = testsEveryCharge;
        nint[] handlers = testsEveryCharge
            ? GetCheckedPairedHandlers()
            : GetPairedHandlers<TTracingInst>(_opcodeHandlers);

        // Safety: PairHandlers allocates the table pinned. Every bytecode read lands in the code or in the padding that
        // follows CodeInfo.ExecutionCodeSpan, and any two bytes are a valid table index.
        {
            nint* entries = (nint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(handlers));
            nint* table = CompactsHandlers ? (nint*)((uint*)entries + FollowerHandlersLength) : entries + FollowerHandlersLength;
            nint* dispatched = RawCalliHelper.DispatchTable(table);
            nint* carried = dispatched;
            nint uncached = 0;
            nint outerUncached = 0;
            bool readOnly = true;
            if (RawCalliHelper.CachesHandlers)
            {
                // The code's own cache serves one table; a frame on the shared handlers reads the shared read-only cache instead.
                CodeInfo.HandlerCaches caches = HandlerCaches;
                nint[] cache = testsEveryCharge
                    ? caches.ReadOnly((int)stack.CodeLength)
                    : stack.GetHandlerCache(handlers, caches, compiled: !TTracingInst.IsActive && !TCancelable.IsActive, out readOnly);
                outerUncached = RawCalliHelper.ResolveEmptySlots(readOnly, out uncached);
                carried = RawCalliHelper.HandlerCacheBias(cache, ref stack.Code);
            }
            // Unscoped because a function pointer cannot declare its parameters scoped; the chain ends before this call does.
            DispatchState state = new()
            {
                Gas = ref Unsafe.AsRef(in gas),
                OpcodeHandlers = carried,
                PairedHandlers = dispatched,
                HandlerCacheWritable = !readOnly,
                Vm = this,
                Memory = ref VmState.Memory
            };

            // The cache resolves the entries the paired table tags (see RawCalliHelper.ResolveHandler).
            nint first = RawCalliHelper.CachesHandlers
                ? RawCalliHelper.FirstHandler(carried, ref Unsafe.Add(ref stack.Code, programCounter), uncached)
                : CompactsHandlers
                    ? (nint)((uint*)table)[Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, programCounter))]
                    : table[Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, programCounter))];
            EvmExceptionType exceptionType =
                ((delegate*<ref EvmStack, nuint, ref DispatchState, ref byte, nint, nint*, ref byte, ref byte, EvmExceptionType>)first)(
                    ref stack, ChainGas(executionGas), ref state, ref Unsafe.Add(ref stack.Code, programCounter), stack.Head, carried, ref stack.Code, ref Unsafe.Add(ref stack.Bottom, stack.Head * EvmStack.WordSize));
            // The guest fails fast on any exception, so the chain always returns here.
            if (RawCalliHelper.CachesHandlers)
                RawCalliHelper.RestoreEmptySlots(outerUncached);
            stack.Head = state.Head;
            programCounter = state.FinalProgramCounter;
            return exceptionType;
        }
    }

    /// <summary>The guest's dispatch handlers, each of which ends in a tail call through the opcode table.</summary>
    /// <remarks>
    /// See the host's <c>RawCalliHelper</c> in <c>VirtualMachine.Dispatch.std.cs</c> for the name. The handlers take eight
    /// arguments, all of which RV64 passes in registers: the remaining execution gas, the instruction's address, the
    /// stack head, the table, the bytecode and the slot above the top word ride from handler to handler, so a handler whose
    /// body stays inline neither loads nor stores them. Jumps read the code length from the stack. x64 passes only four (Windows) or six (SysV) in registers, which is why the host keeps five.
    /// <para>
    /// A checked body pays its fixed cost from the carried gas and runs on a copy of the stack that holds the carried
    /// head and bytecode, and dispatch moves the head by the body's declared growth, so neither reaches memory on the
    /// way. The frame's gas policy and head are current only around bodies that take them, and once the chain leaves.
    /// Every code is padded (<see cref="CodeAnalysis.CodeInfo.ExecutionCodeSpan"/>), so no handler tests the program
    /// counter against the code length, and the guest neither counts opcodes nor polls for cancellation.
    /// </para>
    /// </remarks>
    private static partial class RawCalliHelper
    {
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteOpcode<TOpcode, TTracingInst, TCancelable, TContinuable>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOpcode : struct, IOpcodeBody
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
            where TContinuable : struct, IFlag
        {
            // The chain carries the instruction's address; the shared bodies count in offsets.
            nint pc = (nint)Unsafe.ByteOffset(ref code, ref ip);
            // A shortfall the guest's handlers left untested ends here, before a body reads the gas. An untraced checked
            // body tests the sign as it charges its fixed cost, which a shortfall fails as well.
            if ((!TOpcode.HasCheckedBody || TTracingInst.IsActive) && (nint)gas < 0)
                return ExitChain(ref state, 0, pc, head, EvmExceptionType.OutOfGas);
            nint entryHead = head;
            // Only a traced run reads the opcode out of the bytecode, and the tracer reads the head from memory.
            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
            {
                stack.Head = head;
                Instruction instruction = (Instruction)Unsafe.Add(ref code, pc);
                state.Vm.StartInstructionTrace(instruction, gas, (int)pc, in stack,
                    TOpcode.TraceGasCost ?? TOpcode.GetSpecTraceGasCost(state.Vm.Spec), TOpcode.TraceStackInputs ?? TOpcode.StackInputs, TOpcode.StackGrowth);
            }

            pc++;
            nint traceStackHead = head;
            EvmExceptionType exceptionType;
            if (TOpcode.HasCheckedBody)
            {
                // Sign-extended, so a 32-bit guest's shortfall also reads as negative to the charge.
                LoadFixedGas(out TGasPolicy fixedGas, (ulong)(nint)gas);
                if (!TOpcode.TryConsumeGas(ref fixedGas))
                {
                    ReportFixedGasHalt(ref state.Gas, gas, EvmExceptionType.OutOfGas);
                    return ExitChain(ref state, GetExecutionGas(ref fixedGas), pc, head, EvmExceptionType.OutOfGas);
                }
                gas = ChainGas(GetExecutionGas(ref fixedGas));

                if (TOpcode.StackInputs != 0 && TOpcode.StackGrowth > 0)
                {
                    // One unsigned test bounds the depth on both sides: below the inputs the difference wraps past the limit.
                    nint aboveInputs = head - TOpcode.StackInputs;
                    if ((nuint)aboveInputs >= (nuint)(EvmStack.MaxStackSize - TOpcode.StackGrowth - TOpcode.StackInputs))
                    {
                        EvmExceptionType stackFailure = aboveInputs < 0 ? EvmExceptionType.StackUnderflow : EvmExceptionType.StackOverflow;
                        if (DispatchFlags.ConstTracing && state.Vm.IsTracingActions && stackFailure == EvmExceptionType.StackUnderflow)
                            state.Vm.TraceActionErrorDetails($"stack underflow ({traceStackHead} <=> {TOpcode.StackInputs})");
                        return ExitChain(ref state, gas, pc, head, stackFailure);
                    }
                }
                else
                {
                    if (TOpcode.StackInputs != 0 && head < TOpcode.StackInputs)
                    {
                        if (DispatchFlags.ConstTracing && state.Vm.IsTracingActions)
                            state.Vm.TraceActionErrorDetails($"stack underflow ({traceStackHead} <=> {TOpcode.StackInputs})");
                        return ExitChain(ref state, gas, pc, head, EvmExceptionType.StackUnderflow);
                    }
                    if (TOpcode.StackGrowth > 0 && head >= EvmStack.MaxStackSize - TOpcode.StackGrowth)
                        return ExitChain(ref state, gas, pc, head, EvmExceptionType.StackOverflow);
                }

                EvmExceptionType checkedResult = EvmExceptionType.None;
                if (TOpcode.MovesHeadOnly)
                {
                    head += TOpcode.StackGrowth;
                    sp = ref Moved(ref sp, TOpcode.StackGrowth);
                }
                else if (!TOpcode.CallsOutOfLine)
                {
                    EvmStack local = new(in stack, head, ref code);
                    checkedResult = TOpcode.Execute(ref local, ref fixedGas, TOpcode.UsesVm ? state.Vm : null!, ref pc);
                    head += TOpcode.StackGrowth;
                    sp = ref Moved(ref sp, TOpcode.StackGrowth);
                    Debug.Assert(local.Head == head, "StackGrowth must be the net change the checked body makes.");
                }
                else
                {
                    stack.Head = head;
                    checkedResult = TOpcode.Execute(ref stack, ref fixedGas, TOpcode.UsesVm ? state.Vm : null!, ref pc);
                    head = stack.Head;
                }
                Debug.Assert(checkedResult == EvmExceptionType.None, "HasCheckedBody must not fail after dispatch validates its preconditions.");
                exceptionType = EvmExceptionType.None;
            }
            else if (TOpcode.ChargesFixedGas)
            {
                LoadFixedGas(out TGasPolicy fixedGas, gas);
                stack.Head = head;
                exceptionType = TOpcode.Execute(ref stack, ref fixedGas, TOpcode.UsesVm ? state.Vm : null!, ref pc);
                head = stack.Head;
                if (exceptionType == EvmExceptionType.OutOfGas)
                {
                    ReportFixedGasHalt(ref state.Gas,
                        typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>) || typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OnFlag>)
                            ? FusedPush2HaltGas(gas, ref code, pc)
                            : gas,
                        exceptionType);
                }
                gas = ChainGas(GetExecutionGas(ref fixedGas));
            }
            else
            {
                SetExecutionGas(ref state.Gas, gas);
                stack.Head = head;
                exceptionType = TOpcode.Execute(ref stack, ref state.Gas, state.Vm, ref pc);
                if (exceptionType == EvmExceptionType.Suspend && typeof(TTracingInst) == typeof(OffFlag))
                    state.Vm.TryRunStagedFrameNested(ref stack, out exceptionType);
                head = stack.Head;
                gas = ChainGas(GetExecutionGas(ref state.Gas));
            }

            if (DispatchFlags.ConstTracing && state.Vm.IsTracingActions &&
                !TOpcode.HasCheckedBody && exceptionType == EvmExceptionType.StackUnderflow && TOpcode.StackInputs > 0)
                state.Vm.TraceActionErrorDetails($"stack underflow ({traceStackHead} <=> {TOpcode.StackInputs})");

            if ((!TOpcode.HasCheckedBody && !TOpcode.StaysInline) || TOpcode.CallsOutOfLine)
            {
                // Reloaded, not held: live across an out-of-line call they would each take a callee-saved register.
                handlers = state.OpcodeHandlers;
                code = ref stack.Code;
                sp = ref SlotAt(ref stack.Bottom, head);
            }
            else if (!TOpcode.HasCheckedBody)
            {
                sp = ref Moved(ref sp, head - entryHead);
            }

            if (!TContinuable.IsActive)
                goto Exit;

            if (!TOpcode.HasCheckedBody && exceptionType != EvmExceptionType.None)
                goto Exit;

            // Padded code reads STOP past its end, so wherever a successful opcode leaves the counter it resolves to a
            // handler. A failed one can leave it anywhere, so this read waits for the status.
            ip = ref Unsafe.Add(ref code, pc);
            nint next = NextHandler(handlers, ref ip);

            Debug.Assert(state.Vm.ReturnData is null,
                "A handler that stages ReturnData must report a non-None status, or dispatch will continue past the halt");

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
                state.Vm.EndInstructionTrace(gas);

            // Keep the target in a real local so InlineIL can place it above the outgoing arguments.
            IL.EnsureLocal(in next);

            IL.Emit.Ldarg(nameof(stack));
            IL.Emit.Ldarg(nameof(gas));
            IL.Emit.Ldarg(nameof(state));
            IL.Emit.Ldarg(nameof(ip));
            IL.Emit.Ldarg(nameof(head));
            IL.Emit.Ldarg(nameof(handlers));
            IL.Emit.Ldarg(nameof(code));
            IL.Emit.Ldarg(nameof(sp));
            IL.Push(next);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<EvmStack>().MakeByRefType(),
                TypeRef.Type<nuint>(),
                TypeRef.Type<DispatchState>().MakeByRefType(),
                TypeRef.Type<byte>().MakeByRefType(),
                TypeRef.Type<nint>(),
                TypeRef.Type<nint>().MakePointerType(),
                TypeRef.Type<byte>().MakeByRefType(),
                TypeRef.Type<byte>().MakeByRefType()));
            IL.Emit.Ret();
            throw IL.Unreachable();

        Exit:
            return ExitChain(ref state, gas, pc, head, exceptionType);
        }

        /// <summary>Writes back what the chain carries, and leaves it with <paramref name="exceptionType"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static EvmExceptionType ExitChain(ref DispatchState state, ulong gas, nint pc, nint head, EvmExceptionType exceptionType)
        {
            SetExecutionGas(ref state.Gas, gas);
            state.Head = head;
            state.FinalProgramCounter = pc;
            return exceptionType;
        }

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteJumpIfOpcode<TTracingInst, TCancelable>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
        {
            VirtualMachine<TGasPolicy> vm = state.Vm;
            nint pc = (nint)Unsafe.ByteOffset(ref code, ref ip);
            if ((nint)gas < 0)
                return ExitChain(ref state, 0, pc, head, EvmExceptionType.OutOfGas);

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
            {
                stack.Head = head;
                Instruction instruction = (Instruction)Unsafe.Add(ref code, pc);
                vm.StartInstructionTrace(instruction, gas, (int)pc, in stack,
                    GasPolicy.JumpIGasCost.GasCost, stackInputs: 2);
            }

            pc++;
            nint fallthroughPc = pc;
            // Every JUMPI charge is fixed, as for a ChargesFixedGas body.
            LoadFixedGas(out TGasPolicy fixedGas, gas);
            stack.Head = head;
            OpcodeResult result = TTracingInst.IsActive
                ? EvmInstructions.InstructionJumpIf(ref stack, ref fixedGas, vm, pc)
                : EvmInstructions.InstructionJumpIfAndSkipJumpDest(ref stack, ref fixedGas, vm, pc);
            head = stack.Head;
            if (result.Exception == EvmExceptionType.OutOfGas)
                ReportFixedGasHalt(ref state.Gas, FusedJumpHaltGas<GasPolicy.JumpIGasCost>(gas), result.Exception);
            gas = ChainGas(GetExecutionGas(ref fixedGas));
            pc = result.ProgramCounter;
            handlers = state.OpcodeHandlers;
            code = ref stack.Code;
            sp = ref SlotAt(ref stack.Bottom, head);

            if (result.Exception != EvmExceptionType.None)
                return ExitChain(ref state, gas, pc, head, result.Exception);

            Debug.Assert(vm.ReturnData is null,
                "A handler that stages ReturnData must report a non-None status, or dispatch will continue past the halt");

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
                vm.EndInstructionTrace(gas);

            // Each outcome resolves its own successor and transfers from its own site, so the predictor gets
            // a taken entry and a fall-through entry to learn separately. Sharing one lookup would let the
            // JIT fold the two transfers back into a single indirect branch.
            if (pc != fallthroughPc)
            {
                ip = ref Unsafe.Add(ref code, pc);
                nint taken = NextHandler(handlers, ref ip, ip);
                IL.EnsureLocal(in taken);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(ip));
                IL.Emit.Ldarg(nameof(head));
                IL.Emit.Ldarg(nameof(handlers));
                IL.Emit.Ldarg(nameof(code));
                IL.Emit.Ldarg(nameof(sp));
                IL.Push(taken);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<EvmStack>().MakeByRefType(),
                    TypeRef.Type<nuint>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<byte>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>().MakePointerType(),
                    TypeRef.Type<byte>().MakeByRefType(),
                    TypeRef.Type<byte>().MakeByRefType()));
                IL.Emit.Ret();
            }
            else
            {
                ip = ref Unsafe.Add(ref code, fallthroughPc);
                nint notTaken = NextHandler(handlers, ref ip, ip);
                IL.EnsureLocal(in notTaken);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(ip));
                IL.Emit.Ldarg(nameof(head));
                IL.Emit.Ldarg(nameof(handlers));
                IL.Emit.Ldarg(nameof(code));
                IL.Emit.Ldarg(nameof(sp));
                IL.Push(notTaken);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<EvmStack>().MakeByRefType(),
                    TypeRef.Type<nuint>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<byte>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>().MakePointerType(),
                    TypeRef.Type<byte>().MakeByRefType(),
                    TypeRef.Type<byte>().MakeByRefType()));
                IL.Emit.Ret();
            }

            throw IL.Unreachable();
        }
    }
}
