// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using InlineIL;
using Nethermind.Core;
using Nethermind.Core.Specs;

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

        /// <summary>
        /// The gas below which the headroom table cannot run the frame's code, its <c>CodeInfo.HeadroomGas</c>; zero
        /// when the run has no headroom table.
        /// </summary>
        public ulong HeadroomGas;

        /// <summary>The checked table, which a headroom handler moves <see cref="OpcodeHandlers"/> to once the gas falls below <see cref="HeadroomGas"/>.</summary>
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* CheckedHandlers;

        /// <summary>The headroom table, which runs a stretch whose stack fit is unknown or not met; null when the run has none.</summary>
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* HeadroomHandlers;

        /// <summary>
        /// The headroom table that leaves out the stack checks, which runs a stretch the stack fits; see
        /// <see cref="UncheckedStackFlag"/>. The headroom table itself while the code has no stack map of its own.
        /// </summary>
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* UncheckedStackHandlers;

        /// <summary>The first of the <see cref="CodeAnalysis.StackEntryMap.Ranks"/> of the frame's map; read only by headroom handlers.</summary>
        public ref int StackRanks;

        /// <summary>The first of the <see cref="CodeAnalysis.StackEntryMap.Entries"/> of the frame's map; read only by headroom handlers.</summary>
        public ref uint StackEntries;
    }

    /// <summary>The headroom counterpart of <see cref="_opcodeHandlers"/> for the running transaction, or null when it has none.</summary>
    /// <remarks>
    /// Only untraced Ethereum runs have one. Its continuing handlers run the opcodes whose only charge is a small fixed
    /// one, and the jumps, without testing the gas, as the frame's gas covers everything they charge before the next
    /// test; see <see cref="CodeAnalysis.JumpDestinationAnalyzer.HeadroomGas"/>. Every charge still comes off the gas
    /// one opcode at a time, so the gas each opcode sees and leaves is the same under either table.
    /// </remarks>
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _headroomHandlers;

    /// <summary>The headroom flag of a handler that runs its opcode without testing its charge; see <see cref="RawCalliHelper.RunsUntested{TOpcode}"/>.</summary>
    private struct UntestedHeadroomFlag : IFlag
    {
        public static bool IsActive => true;
    }

    /// <summary>
    /// The headroom flag of a handler of <see cref="_uncheckedStackHandlers"/> that leaves out its stack checks: it runs
    /// only within a stretch the stack fits (<see cref="CodeAnalysis.StackEntryMap"/>), so every check it leaves out
    /// passes.
    /// </summary>
    /// <remarks>
    /// The opcodes that run untested in the headroom table run without any check, the fast paths without testing for
    /// their inputs, and PUSH2, JUMP and JUMPI without their stack checks. The jumps, in both headroom tables, then pick
    /// the table for the stretch they land in (<see cref="EnterStretch"/>), except a static one on this table, fused
    /// into the PUSH2 before it or after a PUSH1 (<see cref="FollowsPush1"/>), which stays on it. Every other opcode
    /// runs its headroom handler.
    /// </remarks>
    private struct UncheckedStackFlag : IFlag
    {
        public static bool IsActive => true;
    }

    /// <summary>The headroom flag of a handler of <see cref="_uncheckedStackHandlers"/> that may jump where the stack analysis does not follow, so moves the frame to the headroom table.</summary>
    /// <remarks>The EIP-7979 subroutine opcodes, and PUSH2 where it fuses with a CALLSUB after it.</remarks>
    private struct LeaveUncheckedStackFlag : IFlag
    {
        public static bool IsActive => true;
    }

    /// <summary>Whether a fast path run under <typeparamref name="THeadroom"/> leaves out testing for its inputs.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ElidesStackChecks<THeadroom>() where THeadroom : struct, IFlag => typeof(THeadroom) == typeof(UncheckedStackFlag);

    /// <summary>The counterpart of <see cref="_headroomHandlers"/> that leaves out the stack checks, or null when the transaction has no headroom table.</summary>
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _uncheckedStackHandlers;

    partial void PrepareHeadroomHandlers<TTracingInst, TCancelable>(OpcodeTable table, IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        _stackMapCreditCodeLength = Math.Min(spec.MaxCodeSize, CodeAnalysis.StackEntryMap.MaxCodeLength);
        if (CarriesExecutionGas<TTracingInst>() && typeof(TTracingInst) != typeof(SilentInstructionFlag))
        {
            _headroomHandlers = table.GetHeadroomHandlers<TCancelable>(spec, uncheckedStack: false);
            _uncheckedStackHandlers = table.GetHeadroomHandlers<TCancelable>(spec, uncheckedStack: true);
        }
        else
        {
            _headroomHandlers = null;
            _uncheckedStackHandlers = null;
        }
    }

    partial void DropHeadroomHandlers()
    {
        _headroomHandlers = null;
        _uncheckedStackHandlers = null;
    }

    partial void DropUncheckedStackHandlers() => _uncheckedStackHandlers = _headroomHandlers;

    static partial void MarkHot(CodeAnalysis.CodeInfo codeInfo) => codeInfo.TryBuildStackEntryMap(codeInfo.JumpDestinationBitmap);

    /// <summary>
    /// The opcodes this VM has dispatched in code with no stack map, up to what a map of the longest code the fork lets a
    /// contract deploy costs, which pay for the maps its frames build: a map of n bytes costs n times
    /// <see cref="CodeAnalysis.CodeInfo.StackMapOpcodesPerByte"/>.
    /// </summary>
    /// <remarks>
    /// A code's count can have been raised on another thread or long before, so it alone does not bound the maps one
    /// transaction or block builds; the credit does. The maps a VM builds over a run of opcodes cost no more than those
    /// opcodes and one map of the longest deployable code. Every opcode that does not halt costs at least one gas. Code
    /// longer than that, from genesis, an older fork or a state override, never gets a map.
    /// </remarks>
    private long _stackMapCredit;

    /// <summary>The length of the longest code the transaction's fork lets a contract deploy, capped at <see cref="CodeAnalysis.StackEntryMap.MaxCodeLength"/>, whose map <see cref="_stackMapCredit"/> pays for at most.</summary>
    private long _stackMapCreditCodeLength;

    /// <summary>
    /// Counts the <paramref name="opcodes"/> a frame ran with no stack map toward its code and the credit, and builds
    /// the map over the frame's <paramref name="bitmap"/> once the code has run enough and the credit covers it.
    /// </summary>
    /// <remarks>
    /// The frame that brings the count up builds it as it ends, so the cost lands on the run that heated the code; no
    /// frame builds one as it starts. A thread that loses the claim to another builds nothing.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CountColdOpcodes(CodeAnalysis.CodeInfo codeInfo, long[] bitmap, nint codeLength, long opcodes)
    {
        long perByte = CodeAnalysis.CodeInfo.StackMapOpcodesPerByte;
        long cost = codeLength * perByte;
        long credit = Math.Min(_stackMapCredit + opcodes, _stackMapCreditCodeLength * perByte);
        if ((codeInfo.DispatchedOpcodes += opcodes) >= cost && credit >= cost && codeInfo.TryBuildStackEntryMap(bitmap))
            credit -= cost;
        _stackMapCredit = credit;
    }

    /// <summary>
    /// The table a chain entered with <paramref name="gas"/> at <paramref name="programCounter"/> starts on: the headroom
    /// table while the gas covers the code's headroom, and its unchecked-stack form where the stack also fits the stretch.
    /// </summary>
    /// <remarks>
    /// Gas never grows within a chain: the gas a call hands back arrives when the frame resumes, which starts a new chain.
    /// So a chain that starts on the checked table stays on it, and one that starts on a headroom table leaves them for
    /// good once a handler finds the gas below the headroom.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* EntryHandlers(
        ref DispatchState state,
        CodeAnalysis.StackEntryMap? stackMap,
        ulong gas,
        nint programCounter,
        nint head) =>
        state.HeadroomHandlers is null || gas < state.HeadroomGas ? state.CheckedHandlers
        : CodeAnalysis.StackEntryMap.Fits(stackMap!.EntryAt(programCounter), head) ? state.UncheckedStackHandlers
        : state.HeadroomHandlers;

    /// <summary>
    /// Moves a headroom chain that has jumped to <paramref name="destination"/> onto the table for the stretch there: the
    /// checked table once the gas falls below the headroom, else the unchecked-stack table where the stack up to
    /// <paramref name="head"/> fits the stretch, else the headroom table.
    /// </summary>
    /// <param name="word">The word of the frame's jump-destination bitmap that holds <paramref name="destination"/>'s bit, which is set.</param>
    /// <remarks>
    /// A loop mostly lands on the table it left, so the table is written only when it changes: the successor's lookup
    /// then reads a table that is already there instead of waiting on the stretch's fit, and the branch predicts.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnterStretch(ref DispatchState state, ulong gas, nuint destination, long word, ref EvmStack stack, ref byte head)
    {
        if (gas < state.HeadroomGas)
        {
            state.OpcodeHandlers = state.CheckedHandlers;
            return;
        }

        // Safety: the caller found destination's bit set in word, word destination >> 6 of the frame's bitmap, which is
        // the bitmap the frame's map was built over (RunDispatchLoop). Ranks has an element per bitmap word, so
        // destination >> 6 indexes it, and Entries one per set bit in bit order, so the count of set bits before
        // destination's indexes it.
        nuint index = destination >> 6;
        nuint rank = CountBitsBelow((ulong)word, destination) + (uint)Unsafe.Add(ref state.StackRanks, index);
        // The depth is worked out here, after the rank, rather than handed in: an argument is evaluated ahead of all
        // of the above and held through it.
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* handlers =
            CodeAnalysis.StackEntryMap.Fits(Unsafe.Add(ref state.StackEntries, rank), stack.WordsBelow(ref head)) ? state.UncheckedStackHandlers : state.HeadroomHandlers;
        if (handlers != state.OpcodeHandlers)
            state.OpcodeHandlers = handlers;
    }

    /// <summary>The count of the bits set in <paramref name="word"/> below bit <paramref name="index"/> modulo 64.</summary>
    /// <remarks>
    /// Without the bit itself as an operand: a jump tests its destination's bit with one instruction on the bitmap's
    /// word while nothing else shares that bit, and with a mask held in a register through to here once this does.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint CountBitsBelow(ulong word, nuint index) =>
        Bmi2.X64.IsSupported && Popcnt.X64.IsSupported
            ? (nuint)Popcnt.X64.PopCount(Bmi2.X64.ZeroHighBits(word, index & 63))
            : (nuint)(uint)BitOperations.PopCount(word & ~(ulong.MaxValue << (int)index));

    /// <summary>
    /// Whether the JUMP or JUMPI that ends at <paramref name="nextPc"/> follows a PUSH1 opcode byte, which an
    /// unchecked-stack chain takes as a static jump: one whose destination's stretch the stack analysis took into the
    /// stretch that fits.
    /// </summary>
    /// <remarks>
    /// Where the PUSH1 is an instruction, the analysis counts the jump as static (or it fails, its destination being
    /// none). Where the byte is PUSH data instead, the analysis lets no stretch through the jump fit, so no
    /// unchecked-stack chain reaches it (see <see cref="CodeAnalysis.StackEntryMap"/>).
    /// </remarks>
    /// <param name="nextPc">
    /// The program counter past the jump, which is the one its handler holds by then; asked by the jump's own, the
    /// handler would step back to it first.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FollowsPush1(ref EvmStack stack, nint nextPc) =>
        nextPc >= 3 && Unsafe.Add(ref stack.Code, nextPc - 3) == (byte)Instruction.PUSH1;

    /// <summary>Builds a headroom counterpart of the untraced table for <paramref name="spec"/>.</summary>
    /// <remarks>
    /// The same build as the untraced table's, with each continuing handler swapped for its headroom form, or with
    /// <paramref name="uncheckedStack"/> its unchecked-stack form; terminating handlers never dispatch, so the tables
    /// share them. The headroom analysis ends a run at each opcode it promises halts, and the stack analysis counts on
    /// the effect it gives each opcode, so the build holds the table against both.
    /// </remarks>
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] GenerateHeadroomHandlers<TCancelable>(
        IReleaseSpec spec, bool opcodeHooks, bool uncheckedStack)
        where TCancelable : struct, IFlag
    {
        HeadroomBuild build = new(uncheckedStack);
        _headroomBuild = build;
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] table;
        try
        {
            table = GenerateOpcodeHandlers<OffFlag, TCancelable>(spec, opcodeHooks);
        }
        finally
        {
            _headroomBuild = null;
        }

        for (int opcode = 0; opcode < 256; opcode++)
        {
            nint entry = (nint)table[opcode];
            if (CodeAnalysis.JumpDestinationAnalyzer.HaltsInEveryFork(opcode) && build.Entries.Contains(entry))
                throw new InvalidOperationException($"The headroom analysis ends a run at {(Instruction)opcode}, but {spec} dispatches it to a handler that continues.");
            if (uncheckedStack)
                ValidateUncheckedStackEntry(spec, build, opcode, entry);
        }

        return table;
    }

    /// <summary>Throws unless the unchecked-stack table's entry for <paramref name="opcode"/> keeps to the effect the stack analysis gives it.</summary>
    /// <remarks>
    /// An opcode the analysis does not count makes every stretch through it fit no stack, so the table never runs it,
    /// whatever its entry.
    /// </remarks>
    private static void ValidateUncheckedStackEntry(IReleaseSpec spec, HeadroomBuild build, int opcode, nint entry)
    {
        bool counted = CodeAnalysis.StackEntryMap.TryGetEffect(opcode, out int inputs, out int delta);
        bool continues = build.Entries.Contains(entry);
        bool known = build.Unchecked.TryGetValue(entry, out UncheckedStackEntry uncheckedEntry);
        bool keeps = !known || uncheckedEntry.Kind switch
        {
            UncheckedStackKind.CheckedBody or UncheckedStackKind.CheckedStack => uncheckedEntry.Inputs == inputs && uncheckedEntry.Growth == delta,
            UncheckedStackKind.FastPath => uncheckedEntry.Inputs <= inputs,
            UncheckedStackKind.Push2 => opcode == (int)Instruction.PUSH2,
            UncheckedStackKind.JumpIf => opcode == (int)Instruction.JUMPI,
            _ => false,
        };
        bool valid = (CodeAnalysis.StackEntryMap.EndsAsHalt(opcode) && !continues)
            || (CodeAnalysis.StackEntryMap.EndsAsJump(opcode) && known && uncheckedEntry.Kind == UncheckedStackKind.Jump)
            || (!counted && !CodeAnalysis.StackEntryMap.EndsAsHalt(opcode) && !CodeAnalysis.StackEntryMap.EndsAsJump(opcode))
            || (counted && keeps);
        if (!valid)
            throw new InvalidOperationException($"The stack analysis counts {(Instruction)opcode} as ({inputs} in, {delta:+0;-0;0}), which {spec}'s unchecked-stack entry does not keep to.");
    }

    private sealed unsafe partial class OpcodeTable
    {
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? NoTraceHeadroom;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? NoTraceCancelableHeadroom;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? NoTraceUncheckedStack;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? NoTraceCancelableUncheckedStack;

        /// <summary>A headroom counterpart of the untraced table, built and resolved on first use as that table is.</summary>
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] GetHeadroomHandlers<TCancelable>(IReleaseSpec spec, bool uncheckedStack)
            where TCancelable : struct, IFlag
        {
            ref delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? table =
                ref uncheckedStack
                    ? ref TCancelable.IsActive ? ref NoTraceCancelableUncheckedStack : ref NoTraceUncheckedStack
                    : ref TCancelable.IsActive ? ref NoTraceCancelableHeadroom : ref NoTraceHeadroom;
            if (table is null)
            {
                delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] built =
                    GenerateHeadroomHandlers<TCancelable>(spec, OpcodeHooks, uncheckedStack);
                ResolveCompiledEntries(built);
                table = built;
            }

            return table;
        }

        partial void ResolveHeadroomTables()
        {
            if (NoTraceHeadroom is { } noTraceHeadroom)
                ResolveCompiledEntries(noTraceHeadroom);
            if (NoTraceCancelableHeadroom is { } noTraceCancelableHeadroom)
                ResolveCompiledEntries(noTraceCancelableHeadroom);
            if (NoTraceUncheckedStack is { } noTraceUncheckedStack)
                ResolveCompiledEntries(noTraceUncheckedStack);
            if (NoTraceCancelableUncheckedStack is { } noTraceCancelableUncheckedStack)
                ResolveCompiledEntries(noTraceCancelableUncheckedStack);
        }
    }

    /// <summary>Whether an untraced Ethereum handler may keep execution gas in its scalar argument.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CarriesExecutionGas<TTracingInst>()
        where TTracingInst : struct, IFlag =>
        !TTracingInst.IsActive && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetExecutionGas(ref TGasPolicy gas, ulong value) =>
        Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value = value;

    /// <summary>Whether <typeparamref name="TOpcode"/> uses the shared fused CALLSUB-capable PUSH2 body on carried gas.</summary>
    /// <remarks>
    /// Its charges leave a failed charge's gas in place (<c>EvmInstructions.ChargeFixedGas</c>), so the handler reports
    /// that gas from the carried gas when it exits; see <see cref="ReportCarriedGasHalt"/>.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RunsFusedOnCarriedGas<TOpcode, TTracingInst>()
        where TTracingInst : struct, IFlag =>
        CarriesExecutionGas<TTracingInst>()
        && typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OnFlag>);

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
        delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, ref byte, EvmExceptionType> handler) =>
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
        nint opCodesSincePoll = 0,
        bool sample = false,
        bool usePollingTable = false)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if ((nuint)programCounter >= (nuint)stack.CodeLength)
            return EvmExceptionType.None;

        Debug.Assert(Unsafe.AreSame(ref stack.Code, ref MemoryMarshal.GetReference(VmState.Env.CodeInfo.ExecutionCodeSpan)),
            "Dispatch must run over CodeInfo's own bytes, which carry the padding it may read into.");

        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers = _opcodeHandlers;
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? headroom = _headroomHandlers;
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? uncheckedStack = _uncheckedStackHandlers;
        if (usePollingTable)
        {
            OpcodeTable table = GetOpcodeTable();
            handlers = table.GetHandlers<TTracingInst, OnFlag>(Spec);
            if (headroom is not null)
            {
                bool checksStack = uncheckedStack == headroom;
                headroom = table.GetHeadroomHandlers<OnFlag>(Spec, uncheckedStack: false);
                uncheckedStack = checksStack ? headroom : table.GetHeadroomHandlers<OnFlag>(Spec, uncheckedStack: true);
            }
        }
        Debug.Assert(!TablesHaveFastPaths<TTracingInst>() || handlers.Length == 2 * FallbackHandlersOffset,
            "A table with fast paths must carry the plain handlers its fallbacks read.");
        Debug.Assert(headroom is null || headroom.Length == handlers.Length, "The headroom table must mirror the checked one.");
        Debug.Assert((headroom is null) == (uncheckedStack is null) && (uncheckedStack is null || uncheckedStack.Length == handlers.Length),
            "The unchecked-stack table must stand beside the headroom table and mirror the checked one.");
        CodeAnalysis.CodeInfo codeInfo = VmState.Env.CodeInfo;
        ulong headroomGas = 0;
        CodeAnalysis.StackEntryMap? stackMap = null;
        // The bitmap of a frame whose opcodes count toward its code's map; see CountColdOpcodes.
        long[]? coldBitmap = null;
        if (headroom is not null)
        {
            if (stack.CodeLength > CodeAnalysis.StackEntryMap.MaxColdCodeLength)
            {
                headroom = null;
                uncheckedStack = null;
            }
            else
            {
                headroomGas = codeInfo.HeadroomGas;
                // Over the bitmap the frame validates its jumps against, so a set bit there indexes the map; see EnterStretch.
                long[] bitmap = stack.JumpDestinationBitmap ?? CodeAnalysis.JumpDestinationAnalyzer.EmptyBitmap;
                stackMap = codeInfo.FindStackEntryMap(bitmap);
                if (stackMap is null && stack.CodeLength <= CodeAnalysis.StackEntryMap.MaxCodeLength)
                {
                    if (CodeAnalysis.CodeInfo.StackMapOpcodesPerByte == 0)
                    {
                        codeInfo.TryBuildStackEntryMap(bitmap);
                        stackMap = codeInfo.FindStackEntryMap(bitmap);
                    }
                    else
                    {
                        coldBitmap = bitmap;
                    }
                }

                if (stackMap is null)
                {
                    // The headroom table without the unchecked-stack one: Cold indexes the frame's bitmap and fits nowhere.
                    stackMap = CodeAnalysis.StackEntryMap.Cold;
                    uncheckedStack = headroom;
                }
            }
        }

        // Safety: the opcode tables remain pinned for the complete tail-call chain. Every bytecode read is
        // preceded by a program-counter bounds check, or lands in the padding that follows
        // CodeInfo.ExecutionCodeSpan, and a byte is a valid index into its first 256 entries.
        // A table that holds a fast path carries the plain handlers its fallbacks read in the 256 entries
        // from FallbackHandlersOffset; a 256-entry table must hold none. The headroom tables, pinned as null
        // when there are none, have the checked table's layout.
        fixed (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* opcodeHandlers = &handlers[0])
        fixed (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* headroomHandlers = headroom)
        fixed (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* uncheckedStackHandlers = uncheckedStack)
        {
            if (!TCancelable.IsActive)
            {
                ulong entryGas = HandlerGas<TTracingInst>(ref gas);
                DispatchState state = new()
                {
                    // Safety: the tail-call chain is fully contained in this invocation, so the reference cannot outlive gas.
                    Gas = ref Unsafe.AsRef(in gas),
                    Vm = this,
                    HeadroomGas = headroomGas,
                    CheckedHandlers = opcodeHandlers,
                    HeadroomHandlers = headroomHandlers,
                    UncheckedStackHandlers = uncheckedStackHandlers,
                    StackRanks = ref stackMap is null ? ref Unsafe.NullRef<int>() : ref MemoryMarshal.GetArrayDataReference(stackMap.Ranks),
                    StackEntries = ref stackMap is null ? ref Unsafe.NullRef<uint>() : ref MemoryMarshal.GetArrayDataReference(stackMap.Entries),
                };
                state.OpcodeHandlers = EntryHandlers(ref state, stackMap, entryGas, programCounter, stack.Head);

                byte opcode = Unsafe.Add(ref stack.Code, programCounter);
                EvmExceptionType ordinaryExceptionType = ((delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, ref byte, EvmExceptionType>)(nint)state.OpcodeHandlers[opcode])(
                    ref stack, entryGas, ref state, programCounter, 0, ref stack.HeadSlot);
                OpCodeCount += (int)state.OpCodeCount;
                if (coldBitmap is not null)
                    CountColdOpcodes(codeInfo, coldBitmap, stack.CodeLength, state.OpCodeCount);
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
                // At or below zero once a runner ran a whole interval: the first taken jump then polls.
                CancellationPollAt = usePollingTable ? FrameCodeRunner<TGasPolicy>.LoopSampleInterval : CancellationPollInterval - opCodesSincePoll,
                HeadroomGas = headroomGas,
                CheckedHandlers = opcodeHandlers,
                HeadroomHandlers = headroomHandlers,
                UncheckedStackHandlers = uncheckedStackHandlers,
                StackRanks = ref stackMap is null ? ref Unsafe.NullRef<int>() : ref MemoryMarshal.GetArrayDataReference(stackMap.Ranks),
                StackEntries = ref stackMap is null ? ref Unsafe.NullRef<uint>() : ref MemoryMarshal.GetArrayDataReference(stackMap.Entries),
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
                ulong entryGas = HandlerGas<TTracingInst>(ref gas);
                cancelableState.OpcodeHandlers = EntryHandlers(ref cancelableState, stackMap, entryGas, pc, stack.Head);
                exceptionType = ((delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, ref byte, EvmExceptionType>)(nint)cancelableState.OpcodeHandlers[opcode])(
                    ref stack, entryGas, ref cancelableState, pc, opCodeCount, ref stack.HeadSlot);

                // A poll unwind is the only successful return with a spent budget and a successor.
                if (exceptionType != EvmExceptionType.None ||
                    cancelableState.OpCodeCount < cancelableState.CancellationPollAt ||
                    (nuint)cancelableState.FinalProgramCounter >= (nuint)stack.CodeLength)
                    break;

                if (!usePollingTable && _txTracer.IsCancelled)
                    ThrowOperationCanceledException();

                if (sample && cancelableState.OpCodeCount >= FrameCodeRunner<TGasPolicy>.LoopSampleInterval)
                {
                    exceptionType = FrameCodeRunner<TGasPolicy>.SampleInterpretedLoop;
                    break;
                }

                pc = cancelableState.FinalProgramCounter;
                opCodeCount = cancelableState.OpCodeCount;
                cancelableState.CancellationPollAt = opCodeCount + CancellationPollInterval;
            }

            OpCodeCount += (int)cancelableState.OpCodeCount;
            if (coldBitmap is not null)
                CountColdOpcodes(codeInfo, coldBitmap, stack.CodeLength, cancelableState.OpCodeCount);
            programCounter = cancelableState.FinalProgramCounter;
            if (HaltedInPadding<TTracingInst>(exceptionType, programCounter, stack.CodeLength))
                OpCodeCount--;
            return exceptionType;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static partial void LeaveHeadroomWhenShort(ref DispatchState state, ulong gas)
    {
        if (gas < state.HeadroomGas)
            state.OpcodeHandlers = state.CheckedHandlers;
    }

    /// <remarks>
    /// <para>
    /// Under the JIT, a function pointer taken with <c>&amp;</c> is the method's FixupPrecode, a stub that jumps through a
    /// data slot to the code once it exists, and <see cref="RuntimeMethodHandle.GetFunctionPointer"/> returns the same
    /// stub. Dispatching through it takes two indirect jumps per opcode: the handler's tail call, then the stub's.
    /// </para>
    /// <para>
    /// The handlers opt out of tiering (<see cref="RawCalliHelper.TableHandlerOptions"/>), so a compiled handler has one
    /// body for the life of the process: the JIT compiles it once, fully optimized, and the runtime never replaces it or
    /// routes it through a call-counting stub. The stub's slot is written once, from the not-yet-compiled path to that
    /// body, and a resolved entry calls exactly what the stub would have forwarded to. A handler not yet compiled keeps
    /// its stub, which compiles it on first use, and a later pass resolves it.
    /// </para>
    /// <para>
    /// Only on x64 under the JIT, and only for an entry with the stub's exact layout: <c>jmp [slot]</c>,
    /// <c>mov r10, [slot + 8]</c>, <c>jmp [slot + 16]</c>. Any other entry, NativeAOT's direct code pointers included,
    /// is left as it is.
    /// </para>
    /// </remarks>
    static partial void ResolveCompiledEntries(delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] table)
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        for (int i = 0; i < table.Length; i++)
        {
            nint code = FixupPrecodeTarget((nint)table[i]);
            if (code != 0)
                table[i] = (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)code;
        }
    }

    /// <summary>The code the x64 FixupPrecode at <paramref name="entry"/> jumps to.</summary>
    /// <returns>0 when <paramref name="entry"/> is not such a stub or its method is not compiled yet.</returns>
    private static nint FixupPrecodeTarget(nint entry)
    {
        byte* stub = (byte*)entry;
        // jmp qword ptr [rip + disp32] through the target slot. Compiled code never starts with it, so a resolved
        // entry stops here without reading further.
        if (stub[0] != 0xFF || stub[1] != 0x25)
            return 0;

        byte* slot = stub + 6 + Unsafe.ReadUnaligned<int>(stub + 2);
        // mov r10, qword ptr [rip + disp32] from the MethodDesc slot that follows it, then
        // jmp qword ptr [rip + disp32] through the fixup slot after that.
        if (stub[6] != 0x4C || stub[7] != 0x8B || stub[8] != 0x15 || stub + 13 + Unsafe.ReadUnaligned<int>(stub + 9) != slot + sizeof(nint) ||
            stub[13] != 0xFF || stub[14] != 0x25 || stub + 19 + Unsafe.ReadUnaligned<int>(stub + 15) != slot + 2 * sizeof(nint))
            return 0;

        nint target = Volatile.Read(ref *(nint*)slot);
        // Until its method is compiled, the stub jumps to its own second instruction.
        return target == (nint)(stub + 6) ? 0 : target;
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
        /// <summary>How every table handler is compiled.</summary>
        /// <remarks>
        /// Fully optimized on first call and never tiered, so its code is final as soon as it exists, which lets
        /// <see cref="ResolveCompiledEntries"/> put that code in the table. The explicit tail calls already made the JIT
        /// skip Tier0 for these methods, so the code is the same; the option makes it a contract of the method.
        /// </remarks>
        internal const MethodImplOptions TableHandlerOptions = MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization;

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

            if (!CheckedStackFits<TOpcode>(stack.Head * EvmStack.WordSize))
                return new OpcodeResult(pc, CheckedStackFailure<TOpcode>(in stack));

            ExecuteCheckedBodyAfterChecks<TOpcode>(ref stack, ref gas, ref state, ref pc);
            return new OpcodeResult(pc, EvmExceptionType.None);
        }

        /// <summary>Whether a stack of <paramref name="depth"/> bytes holds a checked opcode's inputs and has room for its growth.</summary>
        /// <remarks>In bytes, which is what a handler reads off the head slot it carries (<see cref="EvmStack.BytesBelow"/>).</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CheckedStackFits<TOpcode>(nint depth)
            where TOpcode : struct, IOpcodeBody
        {
            // The depth has to lie in [inputs, limit - growth), so one unsigned compare covers both bounds
            // and only the exit works out which one failed.
            if (TOpcode.StackInputs != 0 && TOpcode.StackGrowth > 0)
                return (nuint)(depth - TOpcode.StackInputs * EvmStack.WordSize) <
                    (nuint)((EvmStack.MaxStackSize - TOpcode.StackGrowth - TOpcode.StackInputs) * EvmStack.WordSize);

            return (TOpcode.StackInputs == 0 || depth >= TOpcode.StackInputs * EvmStack.WordSize) &&
                (TOpcode.StackGrowth <= 0 || depth < (EvmStack.MaxStackSize - TOpcode.StackGrowth) * EvmStack.WordSize);
        }

        /// <summary>
        /// Whether a handler holds the stack head in its <c>head</c> argument for the whole opcode, leaving
        /// <see cref="EvmStack.Head"/> stale until the chain leaves.
        /// </summary>
        /// <remarks>
        /// The chain hands the head from handler to handler in the sixth argument register, which the other five
        /// leave free on System V x64, as the address of the next free slot (<see cref="EvmStack.HeadSlot"/>). A
        /// handler that keeps it there moves the head without a load or a store and reaches its operands at constant
        /// offsets from it, and its successor finds it already in a register. Every other handler stores the head the
        /// address stands for to the stack on entry and passes the stack's head slot on, so its body runs against an
        /// exact stack. A path that keeps the head runs on a view of the stack from the argument
        /// (<see cref="EvmStack.ViewFrom"/>): where no call takes the view, it lives in registers and only the fields
        /// the path reads are loaded. The view knows no depth, so the handler tests the depth itself, off the address.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool KeepsHeadInArgument<TOpcode, TTracingInst>()
            where TOpcode : struct, IOpcodeBody
            where TTracingInst : struct, IFlag =>
            CarriesExecutionGas<TTracingInst>() &&
            (TOpcode.HasUntracedFastPath ||
             TOpcode.HasCheckedBody ||
             typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>) ||
             typeof(TOpcode) == typeof(JumpOpcode<OffFlag>));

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
        private static EvmExceptionType ExecuteUntracedPush2<TOpcode, TCarriedGas>(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state, ref nint pc, ref nint opCodeCount)
            where TCarriedGas : struct, IFlag =>
            typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OnFlag>)
                ? EvmInstructions.InstructionPush2Core<TGasPolicy, OffFlag, OffFlag, OnFlag, TCarriedGas>(ref stack, ref gas, ref state.Vm, ref pc, ref opCodeCount)
                : EvmInstructions.InstructionPush2Core<TGasPolicy, OffFlag, OffFlag, OffFlag, TCarriedGas>(ref stack, ref gas, ref Unsafe.NullRef<VirtualMachine<TGasPolicy>>(), ref pc, ref opCodeCount);

        /// <summary>The fixed charge of a <see cref="IOpcodeBody.HasCheckedBody"/> opcode; a constant once inlined.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong FixedGas<TOpcode>()
            where TOpcode : struct, IOpcodeBody
        {
            LoadFixedGas(out TGasPolicy probe, ulong.MaxValue);
            TOpcode.TryConsumeGas(ref probe);
            return ulong.MaxValue - GetExecutionGas(ref probe);
        }

        /// <summary>Whether the headroom table runs <typeparamref name="TOpcode"/> under <see cref="UntestedHeadroomFlag"/>, without testing its charge.</summary>
        /// <remarks>
        /// The opcodes that charge only a fixed cost <see cref="CodeAnalysis.JumpDestinationAnalyzer.HeadroomGasPerOpcode"/>
        /// covers, can fail only on the stack and move on to the next instruction. They do not compare the headroom
        /// either: the run they belong to ends at a handler that does, or at a halt. The table build decides it, so the
        /// handlers themselves only test their flag's type.
        /// </remarks>
        internal static bool RunsUntested<TOpcode>()
            where TOpcode : struct, IOpcodeBody =>
            TOpcode.HasCheckedBody && !TOpcode.MayJump && FixedGas<TOpcode>() <= CodeAnalysis.JumpDestinationAnalyzer.HeadroomGasPerOpcode;

        /// <summary>Whether a headroom handler for <typeparamref name="TOpcode"/> compares the headroom on its own paths instead of at the common tail.</summary>
        /// <remarks>A fast path reaches the tail only once it has run, and compares only after a charge the analysis does not cover.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ComparesHeadroomItself<TOpcode>()
            where TOpcode : struct, IOpcodeBody =>
            typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>) || typeof(TOpcode) == typeof(JumpOpcode<OffFlag>) || TOpcode.HasUntracedFastPath;

        /// <typeparam name="THeadroom">
        /// Whether this is the handler of the headroom table, which runs while the gas covers the code's headroom; see
        /// <see cref="CodeAnalysis.JumpDestinationAnalyzer.HeadroomGas"/>.
        /// </typeparam>
        [SkipLocalsInit]
        [MethodImpl(TableHandlerOptions)]
        internal static EvmExceptionType ExecuteOpcode<TOpcode, TTracingInst, TCancelable, TContinuable, THeadroom>(
            ref EvmStack stack,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount,
            ref byte head)
            where TOpcode : struct, IOpcodeBody
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
            where TContinuable : struct, IFlag
            where THeadroom : struct, IFlag
        {
            bool carriesExecutionGas = CarriesExecutionGas<TTracingInst>();
            bool headInArgument = KeepsHeadInArgument<TOpcode, TTracingInst>();
            bool tracesUnderflow = DispatchFlags.ConstTracing && !TOpcode.HasCheckedBody && TOpcode.StackInputs > 0;
            // The head the opcode started from, for the detail of an underflow.
            nint traceStackHead = 0;
            // The code's base as a view of the stack holds it; see IOpcodeBody.KeepsCodeBase.
            ref byte viewCode = ref Unsafe.NullRef<byte>();
            if (!headInArgument)
            {
                stack.Head = stack.WordsBelow(ref head);
                if (tracesUnderflow)
                    traceStackHead = stack.Head;
            }

            // Only a traced run reads the opcode out of the bytecode. The read costs two dependent loads.
            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
            {
                Instruction instruction = (Instruction)Unsafe.Add(ref stack.Code, pc);
                state.Vm.StartInstructionTrace(instruction, TGasPolicy.GetRemainingGas(in state.Gas), (int)pc, in stack,
                    TOpcode.TraceGasCost ?? TOpcode.GetSpecTraceGasCost(state.Vm.Spec), TOpcode.TraceStackInputs ?? TOpcode.StackInputs, TOpcode.StackGrowth);
            }

            if (carriesExecutionGas && TOpcode.HasUntracedFastPath)
            {
                // Fast probes promise to leave the stack and the gas untouched when they return false. The probe
                // charges the gas argument itself: a copy for it to charge is a second value to the JIT, which keeps
                // it in a register of its own for as long as the plain handler may still be handed the argument.
                ulong carriedGas = gas;
                // A view from the argument, which has no depth to test; see KeepsHeadInArgument. An unchecked-stack
                // handler's stretch covers the inputs.
                EvmStack fastStack = stack.ViewFrom(ref head);
                if ((ElidesStackChecks<THeadroom>() || stack.BytesBelow(ref head) >= TOpcode.FastPathStackInputs * EvmStack.WordSize)
                    && TOpcode.TryExecuteFast<THeadroom>(ref fastStack, ref gas, ref state))
                {
                    // From the argument rather than the view's own base; see EvmStack.HeadSlotFrom.
                    head = ref fastStack.HeadSlotFrom(ref head);
                    viewCode = ref fastStack.Code;
                    goto FastPathComplete;
                }

                Debug.Assert(gas == carriedGas, "A fast path that declines leaves the gas as it found it.");
                // A tail call, so the fast case stays frameless. The plain handler starts the opcode over from the
                // unchanged arguments, and it and this handler both dispatch their successor through the same table.
                nint fallback = (nint)(state.OpcodeHandlers + FallbackHandlersOffset)[Unsafe.Add(ref stack.Code, pc)];
                IL.EnsureLocal(in fallback);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Emit.Ldarg(nameof(head));
                IL.Push(fallback);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<EvmStack>().MakeByRefType(),
                    TypeRef.Type<ulong>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<byte>().MakeByRefType()));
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
                if (carriesExecutionGas && typeof(TOpcode) == typeof(Push2Opcode<OffFlag, OffFlag>))
                {
                    // EvmInstructions.InstructionPush2Core spelled out with a branch at each outcome, as for JUMPI: run
                    // as one body, its outcomes merge into a status that the handler then tests again. Each charge runs
                    // on a local policy holding only the carried gas and goes straight back to the gas argument; a
                    // failed charge reports the gas it found before the local policy clears it.
                    if (THeadroom.IsActive)
                    {
                        // The headroom pays for it; see JumpDestinationAnalyzer.HeadroomGas.
                        gas -= GasPolicy.VeryLowGasCost.GasCost;
                    }
                    else
                    {
                        LoadFixedGas(out TGasPolicy pushGas, gas);
                        if (!TGasPolicy.UpdateGas<GasPolicy.VeryLowGasCost>(ref pushGas))
                        {
                            exceptionType = EvmExceptionType.OutOfGas;
                            ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                            gas = GetExecutionGas(ref pushGas);
                            goto Exit;
                        }
                        gas = GetExecutionGas(ref pushGas);
                    }

                    // A following jump does not exempt PUSH2 from the stack limit.
                    if (typeof(THeadroom) != typeof(UncheckedStackFlag) && stack.BytesBelow(ref head) >= (EvmStack.MaxStackSize - 1) * EvmStack.WordSize)
                    {
                        pc += sizeof(ushort);
                        exceptionType = EvmExceptionType.StackOverflow;
                        goto Exit;
                    }

                    // Untraced code is padded, so the immediate and the next opcode are readable even past the end:
                    // a truncated immediate reads zeros and is followed by STOP.
                    ref byte immediate = ref Unsafe.Add(ref stack.Code, pc);
                    Instruction fused = (Instruction)Unsafe.Add(ref immediate, sizeof(ushort));
                    // JUMP and JUMPI are neighbours, so one test tells both from every other opcode.
                    if ((uint)((int)fused - (int)Instruction.JUMP) > Instruction.JUMPI - Instruction.JUMP)
                    {
                        // The prelude checked capacity, so the push needs no depth check.
                        EvmStack.WriteTwoByteWord(ref head, ref immediate);
                        head = ref Unsafe.Add(ref head, EvmStack.WordSize);
                        pc += sizeof(ushort);
                    }
                    else
                    {
                        // The jump consumes the pushed destination, so it is never pushed.
                        if (DispatchFlags.CountOpcodes)
                            opCodeCount++;
                        if (!THeadroom.IsActive)
                        {
                            LoadFixedGas(out TGasPolicy jumpGas, gas);
                            if (fused == Instruction.JUMP
                                ? !TGasPolicy.UpdateGas<GasPolicy.JumpGasCost>(ref jumpGas)
                                : !TGasPolicy.UpdateGas<GasPolicy.JumpIGasCost>(ref jumpGas))
                            {
                                exceptionType = EvmExceptionType.OutOfGas;
                                ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                                gas = GetExecutionGas(ref jumpGas);
                                goto Exit;
                            }
                            gas = GetExecutionGas(ref jumpGas);
                        }

                        // The headroom pays for either jump: both are charged as a JUMP here and a JUMPI makes up the
                        // difference on its own side of the branch that tells them apart, so that a JUMP has nothing
                        // left to do there and goes straight on to its destination. A charge picked by the opcode
                        // ahead of the branch takes two registers to pick.
                        if (THeadroom.IsActive)
                            gas -= GasPolicy.JumpGasCost.GasCost;
                        if (fused != Instruction.JUMPI)
                            goto FusedDestination;

                        if (THeadroom.IsActive)
                            gas -= GasPolicy.JumpIGasCost.GasCost - GasPolicy.JumpGasCost.GasCost;

                        if (typeof(THeadroom) != typeof(UncheckedStackFlag) && stack.BytesBelow(ref head) < EvmStack.WordSize)
                        {
                            exceptionType = EvmExceptionType.StackUnderflow;
                            goto Exit;
                        }

                        head = ref Unsafe.Subtract(ref head, EvmStack.WordSize);
                        if (EvmStack.IsSlotZero(ref head))
                            goto FusedNotTaken;

                    FusedDestination:
                        // A two-byte destination always fits.
                        nuint destination = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ushort>(ref immediate));
                        if (!IsJumpDestination(stack.JumpDestinationBitmap, destination, out long destinationWord))
                            goto InvalidDestination;

                        // Steps past the landed-on JUMPDEST, counting and charging it here.
                        pc = (nint)destination + 1;
                        if (DispatchFlags.CountOpcodes)
                            opCodeCount++;
                        if (THeadroom.IsActive)
                        {
                            gas -= GasPolicy.JumpDestGasCost.GasCost;
                            // A static jump: the stack analysis took the destination's stretch into the one that
                            // fits here, so an unchecked chain stays on its table (see StackEntryMap).
                            if (typeof(THeadroom) == typeof(UncheckedStackFlag))
                                LeaveHeadroomWhenShort(ref state, gas);
                            else
                                EnterStretch(ref state, gas, destination, destinationWord, ref stack, ref head);
                        }
                        else
                        {
                            LoadFixedGas(out TGasPolicy jumpDestGas, gas);
                            if (!TGasPolicy.UpdateGas<GasPolicy.JumpDestGasCost>(ref jumpDestGas))
                            {
                                exceptionType = EvmExceptionType.OutOfGas;
                                ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                                gas = GetExecutionGas(ref jumpDestGas);
                                goto Exit;
                            }
                            gas = GetExecutionGas(ref jumpDestGas);
                        }
                        goto Push2Complete;

                    FusedNotTaken:
                        // Past the immediate and the JUMPI.
                        pc += sizeof(ushort) + 1;
                        if (THeadroom.IsActive)
                            LeaveHeadroomWhenShort(ref state, gas);
                    }

                Push2Complete:
                    exceptionType = EvmExceptionType.None;
                }
                else if (carriesExecutionGas)
                {
                    LoadFixedGas(out TGasPolicy localGas, gas);
                    exceptionType = ExecuteUntracedPush2<TOpcode, OnFlag>(ref stack, ref localGas, ref state, ref pc, ref opCodeCount);
                    gas = GetExecutionGas(ref localGas);
                }
                else
                {
                    exceptionType = ExecuteUntracedPush2<TOpcode, OffFlag>(ref stack, ref state.Gas, ref state, ref pc, ref opCodeCount);
                }
            }
            else if (!TTracingInst.IsActive && typeof(TOpcode) == typeof(JumpOpcode<OffFlag>))
            {
                if (carriesExecutionGas)
                {
                    // EvmInstructions.InstructionJumpCore spelled out with a branch at each outcome, charging as the
                    // fused PUSH2 jump above does.
                    if (THeadroom.IsActive)
                    {
                        // The headroom pays for it; see JumpDestinationAnalyzer.HeadroomGas.
                        gas -= GasPolicy.JumpGasCost.GasCost;
                    }
                    else
                    {
                        LoadFixedGas(out TGasPolicy jumpGas, gas);
                        if (!TGasPolicy.UpdateGas<GasPolicy.JumpGasCost>(ref jumpGas))
                        {
                            exceptionType = EvmExceptionType.OutOfGas;
                            ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                            gas = GetExecutionGas(ref jumpGas);
                            goto Exit;
                        }
                        gas = GetExecutionGas(ref jumpGas);
                    }

                    if (typeof(THeadroom) != typeof(UncheckedStackFlag) && stack.BytesBelow(ref head) < EvmStack.WordSize)
                    {
                        exceptionType = EvmExceptionType.StackUnderflow;
                        goto Exit;
                    }

                    head = ref Unsafe.Subtract(ref head, EvmStack.WordSize);
                    nuint destination = Unsafe.As<byte, uint>(ref head);
                    if (!EvmStack.IsBelowTwoPow32(ref head) || !IsJumpDestination(stack.JumpDestinationBitmap, destination, out long destinationWord))
                        goto InvalidDestination;

                    // Steps past the landed-on JUMPDEST, counting and charging it here.
                    if (DispatchFlags.CountOpcodes)
                        opCodeCount++;
                    if (THeadroom.IsActive)
                    {
                        gas -= GasPolicy.JumpDestGasCost.GasCost;
                        // Asked while the program counter is still the one past the jump, and branched on at once:
                        // the answer kept as a bool, or the counter kept to ask later, holds a register through the rest.
                        if (typeof(THeadroom) == typeof(UncheckedStackFlag) && FollowsPush1(ref stack, pc))
                        {
                            pc = (nint)destination + 1;
                            LeaveHeadroomWhenShort(ref state, gas);
                        }
                        else
                        {
                            pc = (nint)destination + 1;
                            EnterStretch(ref state, gas, destination, destinationWord, ref stack, ref head);
                        }
                    }
                    else
                    {
                        pc = (nint)destination + 1;
                        LoadFixedGas(out TGasPolicy jumpDestGas, gas);
                        if (!TGasPolicy.UpdateGas<GasPolicy.JumpDestGasCost>(ref jumpDestGas))
                        {
                            exceptionType = EvmExceptionType.OutOfGas;
                            ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                            gas = GetExecutionGas(ref jumpDestGas);
                            goto Exit;
                        }
                        gas = GetExecutionGas(ref jumpDestGas);
                    }
                    exceptionType = EvmExceptionType.None;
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
                    // An untested headroom handler takes the charge off unchecked; FailCheckedOpcode charges it again
                    // from the gas argument, so a failed stack check halts with the charge and status of the checked
                    // handler. The type tests fold as the handler is imported, so no other handler takes in the probe.
                    bool untestedGas = typeof(THeadroom) == typeof(UntestedHeadroomFlag) || typeof(THeadroom) == typeof(UncheckedStackFlag);
                    LoadFixedGas(out TGasPolicy localGas, untestedGas ? gas - FixedGas<TOpcode>() : gas);
                    // An unchecked-stack handler runs within a stretch the stack fits, so it has no check to fail.
                    if (typeof(THeadroom) != typeof(UncheckedStackFlag)
                        && ((!untestedGas && !TOpcode.TryConsumeGas(ref localGas)) || !CheckedStackFits<TOpcode>(stack.BytesBelow(ref head))))
                    {
                        // A failed check leaves through a tail call. Reporting it here would put a call into the
                        // handler, and RyuJIT then saves callee-saved registers on every path, including the one
                        // every checked opcode takes.
                        nint failure = (nint)(delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, ref byte, EvmExceptionType>)&FailCheckedOpcode<TOpcode>;
                        IL.EnsureLocal(in failure);

                        IL.Emit.Ldarg(nameof(stack));
                        IL.Emit.Ldarg(nameof(gas));
                        IL.Emit.Ldarg(nameof(state));
                        IL.Emit.Ldarg(nameof(pc));
                        IL.Emit.Ldarg(nameof(opCodeCount));
                        IL.Emit.Ldarg(nameof(head));
                        IL.Push(failure);
                        IL.Emit.Tail();
                        IL.Emit.Calli(new StandAloneMethodSig(
                            CallingConventions.Standard,
                            TypeRef.Type<EvmExceptionType>(),
                            TypeRef.Type<EvmStack>().MakeByRefType(),
                            TypeRef.Type<ulong>(),
                            TypeRef.Type<DispatchState>().MakeByRefType(),
                            TypeRef.Type<nint>(),
                            TypeRef.Type<nint>(),
                            TypeRef.Type<byte>().MakeByRefType()));
                        IL.Emit.Ret();
                        throw IL.Unreachable();
                    }

                    // A view from the argument; see KeepsHeadInArgument. The checks above established its inputs and room.
                    EvmStack checkedStack = stack.ViewFrom(ref head);
                    ExecuteCheckedBodyAfterChecks<TOpcode>(ref checkedStack, ref localGas, ref state, ref pc);
                    head = ref checkedStack.HeadSlot;
                    viewCode = ref checkedStack.Code;
                    gas = GetExecutionGas(ref localGas);
                    exceptionType = EvmExceptionType.None;
                }
                else
                {
                    OpcodeResult checkedResult = ExecuteCheckedOpcode<TOpcode>(ref stack, ref state, pc);
                    pc = checkedResult.ProgramCounter;
                    exceptionType = checkedResult.Exception;
                    if (exceptionType != EvmExceptionType.None)
                    {
                        if (DispatchFlags.ConstTracing && state.Vm.IsTracingActions && exceptionType == EvmExceptionType.StackUnderflow)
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

            if (!headInArgument)
                head = ref stack.HeadSlot;

            if (!TContinuable.IsActive)
                goto Exit;

            // Every other continuing headroom handler compares once its own charges are in; see LeaveHeadroomWhenShort.
            // The unchecked-stack handlers of opcodes that cannot jump run untested or compare on their fast paths;
            // those of PUSH2 and the jumps compare as their headroom handlers do, a jump having picked its table.
            if (typeof(THeadroom) == typeof(LeaveUncheckedStackFlag))
                state.OpcodeHandlers = gas < state.HeadroomGas ? state.CheckedHandlers : state.HeadroomHandlers;
            else if (THeadroom.IsActive && typeof(THeadroom) != typeof(UntestedHeadroomFlag)
                && (typeof(THeadroom) != typeof(UncheckedStackFlag) || TOpcode.MayJump)
                && !ComparesHeadroomItself<TOpcode>())
                LeaveHeadroomWhenShort(ref state, gas);

            // The counter is final here, so the target resolves before the halt checks instead of after them.
            // Its load chain then overlaps the rest of the handler. Zero means the counter ran off the end of
            // the code. No table entry is null, so zero cannot mean anything else.
            ref byte code = ref (headInArgument && TOpcode.KeepsCodeBase ? ref viewCode : ref stack.Code);
            Debug.Assert(!Unsafe.IsNullRef(ref code), "Only a body that runs on a view may keep the code's base");
            nint next = 0;
            if (ReadsPastCodeEnd<TTracingInst>() || (nuint)pc < (nuint)stack.CodeLength)
                next = (nint)state.OpcodeHandlers[Unsafe.Add(ref code, pc)];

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
            IL.Emit.Ldarg(nameof(head));
            IL.Push(next);
            IL.Emit.Tail();
            IL.Emit.Calli(new StandAloneMethodSig(
                CallingConventions.Standard,
                TypeRef.Type<EvmExceptionType>(),
                TypeRef.Type<EvmStack>().MakeByRefType(),
                TypeRef.Type<ulong>(),
                TypeRef.Type<DispatchState>().MakeByRefType(),
                TypeRef.Type<nint>(),
                TypeRef.Type<nint>(),
                TypeRef.Type<byte>().MakeByRefType()));
            IL.Emit.Ret();
            throw IL.Unreachable();

            // The exits a jump tests for lie here, behind everything it runs: a test whose failure is the next block
            // makes the jump branch over it on its way to landing.
        InvalidDestination:
            exceptionType = EvmExceptionType.InvalidJumpDestination;

        Exit:
            if (RunsFusedOnCarriedGas<TOpcode, TTracingInst>() && exceptionType == EvmExceptionType.OutOfGas)
                gas = ReportCarriedGasHalt(ref state.Gas, gas);
            if (headInArgument)
            {
                stack.Head = stack.WordsBelow(ref head);
                // A handler that keeps the head underflows before it moves it.
                if (tracesUnderflow)
                    traceStackHead = stack.Head;
            }
            if (tracesUnderflow && exceptionType == EvmExceptionType.StackUnderflow)
            {
                // Reported through a tail call for the same reason as a failed check: the trace string is the only
                // call site in an otherwise leaf unchecked handler such as JUMP.
                ExitOpcode(ref state, carriesExecutionGas, gas, pc, opCodeCount, exceptionType);
                nint underflow = (nint)(delegate*<ref EvmStack, ref DispatchState, nint, nint, EvmExceptionType>)&ReportUncheckedUnderflow<TOpcode>;
                IL.EnsureLocal(in underflow);
                IL.EnsureLocal(in traceStackHead);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(state));
                IL.Push(traceStackHead);
                IL.Emit.Ldarg(nameof(pc));
                IL.Push(underflow);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<EvmStack>().MakeByRefType(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>()));
                IL.Emit.Ret();
                throw IL.Unreachable();
            }
            if (DispatchFlags.ConstTracing && TContinuable.IsActive && TOpcode.TraceStackInputs is int traceStackInputs &&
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
            ref EvmStack stack,
            ref DispatchState state,
            nint traceStackHead,
            nint pc)
            where TOpcode : struct, IOpcodeBody
        {
            if (state.Vm.IsTracingActions)
            {
                Instruction opcode = (Instruction)Unsafe.Add(ref stack.Code, pc - 1);
                if (opcode is not (Instruction.CALL or Instruction.CALLCODE or Instruction.DELEGATECALL or Instruction.STATICCALL))
                    state.Vm.TraceActionErrorDetails($"stack underflow ({traceStackHead} <=> {TOpcode.StackInputs})");
            }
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
            nint opCodeCount,
            ref byte head)
            where TOpcode : struct, IOpcodeBody
        {
            // A handler that keeps the head in its argument leaves through here, so the stack takes it back first.
            stack.Head = stack.WordsBelow(ref head);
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

        /// <summary>
        /// <c>EvmStack.IsJumpDestination</c> as one condition: a bitmap whose test of
        /// <c>JumpDestinationAnalyzer.IsJumpDestination</c> passes.
        /// </summary>
        /// <remarks>
        /// Inlined, the nested tests' early returns leave a bool the handler tests again; as one condition each test
        /// branches straight to the handler's exit.
        /// </remarks>
        /// <param name="word">The bitmap word that holds the destination's bit, for <see cref="EnterStretch"/>; meaningful only on success.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsJumpDestination(long[]? bitmap, nuint destination, out long word)
        {
            Debug.Assert(destination <= uint.MaxValue);
            word = 0;
            // Safety: the word is read only once its index has tested below the length. The index is narrowed for
            // that test, which loses nothing of a destination below 2^32, and indexes at full width, which a
            // narrowed one would have to be widened again for.
            nuint index = destination >> 6;
            return bitmap is not null
                && (uint)index < (uint)bitmap.Length
                && ((word = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bitmap), index)) & (1L << (int)destination)) != 0;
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

        /// <typeparam name="THeadroom">Whether this is the handler of the headroom table; see <see cref="ExecuteOpcode{TOpcode, TTracingInst, TCancelable, TContinuable, THeadroom}"/>.</typeparam>
        [SkipLocalsInit]
        [MethodImpl(TableHandlerOptions)]
        internal static EvmExceptionType ExecuteJumpIfOpcode<TTracingInst, TCancelable, THeadroom>(
            ref EvmStack stack,
            ulong gas,
            ref DispatchState state,
            nint pc,
            nint opCodeCount,
            ref byte head)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
            where THeadroom : struct, IFlag
        {
            bool carriesExecutionGas = CarriesExecutionGas<TTracingInst>();
            // The untraced path below keeps the head in its argument; the shared bodies read it from the stack.
            if (!carriesExecutionGas)
                stack.Head = stack.WordsBelow(ref head);

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
            {
                Instruction instruction = (Instruction)Unsafe.Add(ref stack.Code, pc);
                state.Vm.StartInstructionTrace(instruction, TGasPolicy.GetRemainingGas(in state.Gas), (int)pc, in stack,
                    GasPolicy.JumpIGasCost.GasCost, stackInputs: 2);
            }

            pc++;
            opCodeCount++;
            nint fallthroughPc = pc;
            EvmExceptionType exceptionType;
            if (carriesExecutionGas)
            {
                // The JUMPI body spelled out with a branch at each outcome: run as one body, its outcomes merge into
                // a status that the handler then tests again, case by case, on the way to its successor. Each charge
                // runs on a local policy holding only the carried gas, as for any fixed-gas body, and its result goes
                // straight back to the gas argument; a failed charge reports the gas it found.
                if (THeadroom.IsActive)
                {
                    // The headroom pays for it; see JumpDestinationAnalyzer.HeadroomGas.
                    gas -= GasPolicy.JumpIGasCost.GasCost;
                }
                else
                {
                    LoadFixedGas(out TGasPolicy jumpGas, gas);
                    if (!TGasPolicy.UpdateGas<GasPolicy.JumpIGasCost>(ref jumpGas))
                    {
                        exceptionType = EvmExceptionType.OutOfGas;
                        ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                        gas = GetExecutionGas(ref jumpGas);
                        goto Exit;
                    }
                    gas = GetExecutionGas(ref jumpGas);
                }

                // The condition sits directly below the destination, so one depth check covers both.
                if (typeof(THeadroom) != typeof(UncheckedStackFlag) && stack.BytesBelow(ref head) < 2 * EvmStack.WordSize)
                {
                    exceptionType = EvmExceptionType.StackUnderflow;
                    goto Exit;
                }

                head = ref Unsafe.Subtract(ref head, 2 * EvmStack.WordSize);
                if (EvmStack.IsSlotZero(ref head))
                {
                    exceptionType = EvmExceptionType.None;
                    if (THeadroom.IsActive)
                        LeaveHeadroomWhenShort(ref state, gas);
                    goto NotTaken;
                }

                // EvmInstructions.JumpDestination and the bitmap test of JumpDestinationAnalyzer.IsJumpDestination,
                // branching to the exit from each test instead of through a sentinel and a bool. The destination's
                // slot is named from the head at each use; a reference to it kept in a local is a register held.
                nuint destination = Unsafe.As<byte, uint>(ref Unsafe.Add(ref head, EvmStack.WordSize));
                if (!EvmStack.IsBelowTwoPow32(ref Unsafe.Add(ref head, EvmStack.WordSize))
                    || !IsJumpDestination(stack.JumpDestinationBitmap, destination, out long destinationWord))
                    goto InvalidDestination;

                // Steps past the landed-on JUMPDEST, counting it before charging it as the dispatch loop would. The
                // successor's lookup reads the code there next, so the shared body's prefetch of it is left out.
                if (DispatchFlags.CountOpcodes)
                    opCodeCount++;
                if (THeadroom.IsActive)
                {
                    gas -= GasPolicy.JumpDestGasCost.GasCost;
                    // Asked while the program counter is still the fall-through, and branched on at once, as for
                    // JUMP. A static jump then runs straight on to its transfer, the counter moved last: the other
                    // jump and the leaving of the headroom are named apart, since as the two sides of one test the
                    // JIT either lays the leaving out as a block for the static jump to branch over, or, with the
                    // counter moved first on both sides, joins the moves ahead of the test and keeps its answer as
                    // a bool.
                    if (typeof(THeadroom) != typeof(UncheckedStackFlag) || !FollowsPush1(ref stack, pc))
                        goto TakenDynamic;
                    if (gas < state.HeadroomGas)
                        goto TakenShort;
                    pc = (nint)destination + 1;
                    exceptionType = EvmExceptionType.None;
                    goto Taken;
                }

                pc = (nint)destination + 1;

                LoadFixedGas(out TGasPolicy jumpDestGas, gas);
                if (!TGasPolicy.UpdateGas<GasPolicy.JumpDestGasCost>(ref jumpDestGas))
                {
                    exceptionType = EvmExceptionType.OutOfGas;
                    ReportFixedGasHalt(ref state.Gas, gas, exceptionType);
                    gas = GetExecutionGas(ref jumpDestGas);
                    goto Exit;
                }

                exceptionType = EvmExceptionType.None;
                gas = GetExecutionGas(ref jumpDestGas);
                goto Taken;

            TakenShort:
                // LeaveHeadroomWhenShort, its test made above.
                state.OpcodeHandlers = state.CheckedHandlers;
                pc = (nint)destination + 1;
                exceptionType = EvmExceptionType.None;
                goto Taken;

            TakenDynamic:
                pc = (nint)destination + 1;
                EnterStretch(ref state, gas, destination, destinationWord, ref stack, ref head);
                exceptionType = EvmExceptionType.None;
                goto Taken;
            }

            OpcodeResult result = TTracingInst.IsActive
                ? EvmInstructions.InstructionJumpIf(ref stack, ref state.Gas, state.Vm, pc)
                : EvmInstructions.InstructionJumpIfAndSkipJumpDest(ref stack, ref state.Gas, state.Vm, pc);
            pc = result.ProgramCounter;
            exceptionType = result.Exception;
            head = ref stack.HeadSlot;

            if (exceptionType != EvmExceptionType.None)
                goto Exit;

            Debug.Assert(state.Vm.ReturnData is null,
                "A handler that stages ReturnData must report a non-None status, or dispatch will continue past the halt");

            if (TTracingInst.IsActive && typeof(TTracingInst) != typeof(SilentInstructionFlag))
                state.Vm.EndInstructionTrace(TGasPolicy.GetRemainingGas(in state.Gas));

            // Each outcome resolves its own successor and transfers from its own site, so the predictor gets
            // a taken entry and a fall-through entry to learn separately. Sharing one lookup would let the
            // JIT fold the two transfers back into a single indirect branch.
            if (pc == fallthroughPc)
                goto NotTaken;

        Taken:
            {
                if (!ReadsPastCodeEnd<TTracingInst>() && (nuint)pc >= (nuint)stack.CodeLength)
                    goto Exit;

                if (TCancelable.IsActive && opCodeCount >= state.CancellationPollAt)
                    goto Exit;

                nint taken = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.Code, pc)];
                IL.EnsureLocal(in taken);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Emit.Ldarg(nameof(head));
                IL.Push(taken);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<EvmStack>().MakeByRefType(),
                    TypeRef.Type<ulong>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<byte>().MakeByRefType()));
                IL.Emit.Ret();
            }

        NotTaken:
            {
                if (!ReadsPastCodeEnd<TTracingInst>() && (nuint)fallthroughPc >= (nuint)stack.CodeLength)
                    goto Exit;

                nint notTaken = (nint)state.OpcodeHandlers[Unsafe.Add(ref stack.Code, fallthroughPc)];
                IL.EnsureLocal(in notTaken);

                IL.Emit.Ldarg(nameof(stack));
                IL.Emit.Ldarg(nameof(gas));
                IL.Emit.Ldarg(nameof(state));
                IL.Emit.Ldarg(nameof(pc));
                IL.Emit.Ldarg(nameof(opCodeCount));
                IL.Emit.Ldarg(nameof(head));
                IL.Push(notTaken);
                IL.Emit.Tail();
                IL.Emit.Calli(new StandAloneMethodSig(
                    CallingConventions.Standard,
                    TypeRef.Type<EvmExceptionType>(),
                    TypeRef.Type<EvmStack>().MakeByRefType(),
                    TypeRef.Type<ulong>(),
                    TypeRef.Type<DispatchState>().MakeByRefType(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<nint>(),
                    TypeRef.Type<byte>().MakeByRefType()));
                IL.Emit.Ret();
            }

            throw IL.Unreachable();

            // Behind everything the jump runs, as for JUMP.
        InvalidDestination:
            exceptionType = EvmExceptionType.InvalidJumpDestination;

        Exit:
            if (carriesExecutionGas)
                stack.Head = stack.WordsBelow(ref head);
            return ExitOpcode(ref state, carriesExecutionGas, gas, pc, opCodeCount, exceptionType);
        }
    }
}
