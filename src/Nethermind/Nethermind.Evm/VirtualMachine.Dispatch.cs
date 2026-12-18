// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    // Poll cancellation at the first taken jump once 1024 opcodes have run since the last poll. Code that
    // takes no jump only moves forward, so 1024 is not the bound between polls: one frame's straight-line
    // code is, up to the code (or initcode) size limit in opcodes, each of which may be expensive (an inline
    // precompile STATICCALL, a large KECCAK256 or MCOPY). Gas still bounds the total work; only the
    // cancellation latency grows.
    internal const int CancellationPollInterval = 1024;

    /// <summary>The dispatch table the running transaction uses, resolved once by <c>PrepareOpcodes</c>.</summary>
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _opcodeHandlers = null!;
#if !ZK_EVM
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _chargeCheckedOpcodeHandlers;
#endif

    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _filteredOpcodeHandlers;
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _filteredTracedSource;
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _filteredSilentSource;
    private UInt256 _filteredInstructionMask;
    private bool _useCallDestinations;

    private struct SilentInstructionFlag : IFlag
    {
        public static bool IsActive => true;
    }

    /// <summary>Untraced instruction execution that still emits action-level stack-underflow error details.</summary>
    private struct ActionTracingFlag : IFlag
    {
        public static bool IsActive => false;
    }

    /// <summary>The execution gas a handler carries in its scalar argument, read back from <paramref name="gas"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong GetExecutionGas(ref TGasPolicy gas) => TGasPolicy.GetRemainingGas(in gas);

    /// <summary>A policy that holds only the carried execution <paramref name="gas"/>, for a body that charges nothing else.</summary>
    /// <remarks>
    /// Such a body never reads the rest of the policy, so it stays uninitialized, and a local policy can stay in registers.
    /// A body that may touch the rest runs on the frame's policy instead: the carried gas is written to it with
    /// <c>SetExecutionGas</c> before the body and read back with <see cref="GetExecutionGas"/> after, and written to it
    /// once more as the chain leaves.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadFixedGas(out TGasPolicy fixedGas, ulong gas)
    {
        Unsafe.SkipInit(out fixedGas);
        SetExecutionGas(ref fixedGas, gas);
    }

    /// <summary>Passes an out-of-gas halt of a <see cref="LoadFixedGas"/> body to the frame's policy.</summary>
    /// <param name="frameGas">The frame's policy.</param>
    /// <param name="unspentGas">The gas left when the failed charge was attempted; see the overloads below for fused bodies.</param>
    /// <param name="exceptionType">How the body ended; anything but out of gas reports nothing.</param>
    /// <remarks>Only on the exceptional exit; see <see cref="IGasPolicy{TSelf}.OnFixedGasOutOfGas"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReportFixedGasHalt(ref TGasPolicy frameGas, ulong unspentGas, EvmExceptionType exceptionType)
    {
        if (exceptionType == EvmExceptionType.OutOfGas)
            TGasPolicy.OnFixedGasOutOfGas(ref frameGas, unspentGas);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]
        GetOpcodeHandlers<TTracingInst, TCancelable>()
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag =>
        GetOpcodeTable().GetHandlers<TTracingInst, TCancelable>(Spec);

    /// <summary>Whether the dispatch table should be rebuilt before the coming transaction.</summary>
    private partial bool ShouldRefreshOpcodes();

    /// <summary>Whether the lazy action-tracing tables should be cleared before the coming action-only transaction.</summary>
    private partial bool ShouldRefreshActionOpcodes();

    /// <summary>Ensures any runtime JIT event listener for precode-stub resolution is attached before handlers compile.</summary>
    static partial void EnsureOpcodeStubResolverInitialized();

    /// <summary>Notifies the precode-stub resolver that a transaction is starting, bounding its listener lifetime across all tracing modes.</summary>
    static partial void OnOpcodeTransactionPrepared();

    /// <summary>Resolves the dispatch table the coming transaction runs on.</summary>
    /// <remarks>
    /// Once per transaction rather than once per frame: the tracing and cancellation flags hold for the
    /// whole transaction and the spec for the whole block, so every frame the transaction enters or
    /// resumes would resolve the same table, and the per-spec lookup behind it is not free.
    /// </remarks>
    private void PrepareOpcodes<TTracingInst>()
        where TTracingInst : struct, IFlag
    {
        if (DispatchFlags.Cancelable(_tracerFlags.IsCancelable))
            PrepareOpcodes<TTracingInst, OnFlag>();
        else
            PrepareOpcodes<TTracingInst, OffFlag>();
    }

    private void PrepareOpcodes<TTracingInst, TCancelable>()
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        // The fork comes from Spec here and in GetOpcodeTable, so the cache key and the table contents
        // cannot describe different forks.
        IReleaseSpec spec = Spec;
        _useCallDestinations = SpecFlags.Eip7979(spec);
        // Per transaction, not per table build: a cached table would otherwise let a later block
        // outside the compiled fork range run against rules that do not describe it.
        SpecFlags.Validate(spec);
        OnOpcodeTransactionPrepared();
        bool pureContext = _txExecutionContext.IsPureContext;
        OpcodeTable table = GetOpcodeTable();
#if !ZK_EVM
        bool carriesExecutionGas = CarriesExecutionGas<TTracingInst>();
        if (carriesExecutionGas && pureContext)
            table = GetChargeCheckedOpcodeTable();
        OpcodeTable? chargeCheckedTable = !pureContext && carriesExecutionGas ? GetChargeCheckedOpcodeTable() : null;
        if (ReferenceEquals(table, chargeCheckedTable))
            chargeCheckedTable = null;
#else
        OpcodeTable? chargeCheckedTable = null;
#endif

        // Instruction-traced tables are left alone: such runs are short, and rebuilding them would cost more
        // than the promoted code they could pick up.
        if (DispatchFlags.ConstTracing && !TTracingInst.IsActive && _tracerFlags.IsTracingActions)
        {
            if (ShouldRefreshActionOpcodes())
            {
                table.RefreshActions();
                if (chargeCheckedTable is not null)
                    chargeCheckedTable.RefreshActions();
            }

            _opcodeHandlers = table.GetHandlers<ActionTracingFlag, TCancelable>(spec);
#if !ZK_EVM
            _chargeCheckedOpcodeHandlers = chargeCheckedTable?.GetHandlers<ActionTracingFlag, TCancelable>(spec);
#endif
        }
        else
        {
            if (!TTracingInst.IsActive && ShouldRefreshOpcodes())
            {
                table.RefreshNonTraced(spec);
                if (chargeCheckedTable is not null)
                    chargeCheckedTable.RefreshNonTraced(spec);
            }

            _opcodeHandlers = table.GetHandlers<TTracingInst, TCancelable>(spec);
#if !ZK_EVM
            _chargeCheckedOpcodeHandlers = chargeCheckedTable?.GetHandlers<TTracingInst, TCancelable>(spec);
#endif
        }
        _executionHandlers = table.GetExecutionHandlers(spec);
        PrepareFrameCodeRunner<TTracingInst>(spec);
        if (TTracingInst.IsActive && _txTracer is IInstructionTracingFilter filter)
        {
            UInt256 mask = filter.InstructionMask;
            if (mask != UInt256.MaxValue)
                PrepareFilteredOpcodes(mask, table.GetHandlers<SilentInstructionFlag, TCancelable>(spec));
        }

        if (pureContext)
            PreparePureOpcodes<TTracingInst, TCancelable>(spec);
    }

    /// <summary>
    /// EIP-8141 pure context: every opcode that reads the call's context, another account, the chain, the block or the
    /// transaction, and every opcode the pure context does not admit, halts exceptionally.
    /// </summary>
    /// <remarks>Rebuilt only when the source table changes; a filtered source refilled in place drops the cached build.
    /// <c>STATICCALL</c> stays and refuses non-precompile targets. <c>PUSH2</c> runs unfused, as the untraced one otherwise
    /// runs a following EIP-7979 <c>CALLSUB</c> without dispatching it.</remarks>
    private void PreparePureOpcodes<TTracingInst, TCancelable>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] source = _opcodeHandlers;
        bool unfusePush2 = !TTracingInst.IsActive && spec.IsEip7979Enabled;
        if (_pureOpcodeHandlers is not null && _pureSource == source && _pureUnfusedPush2 == unfusePush2)
        {
            _opcodeHandlers = _pureOpcodeHandlers;
            return;
        }

        if (_pureOpcodeHandlers is null || _pureOpcodeHandlers.Length != source.Length)
            _pureOpcodeHandlers = new delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[source.Length];
        _pureSource = source;
        _pureUnfusedPush2 = unfusePush2;

        // Every undefined opcode holds the one bad-instruction entry; 0x0c is never assigned.
        const int NeverAssigned = 0x0c;
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> badInstruction = source[NeverAssigned];
        for (int i = 0; i < source.Length; i++)
            _pureOpcodeHandlers[i] = IsAdmittedInPureContext((Instruction)i) ? source[i] : badInstruction;

        if (unfusePush2)
        {
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> push2 =
                OpcodeHandler<Push2Opcode<TTracingInst, OffFlag>, TTracingInst, TCancelable>();
            _pureOpcodeHandlers[(int)Instruction.PUSH2] = push2;
        }

        _opcodeHandlers = _pureOpcodeHandlers;
    }

    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _pureOpcodeHandlers;
    private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? _pureSource;
    private bool _pureUnfusedPush2;

    /// <summary>Whether <paramref name="opcode"/> may run in the EIP-8141 pure context.</summary>
    /// <remarks>An allowlist, so an opcode a later EIP introduces halts until that EIP admits it.</remarks>
    internal static bool IsAdmittedInPureContext(Instruction opcode) => opcode switch
    {
        <= Instruction.SIGNEXTEND => true,
        >= Instruction.LT and <= Instruction.CLZ => true,
        Instruction.KECCAK256 => true,
        >= Instruction.CALLVALUE and <= Instruction.CODECOPY => true,
        Instruction.RETURNDATASIZE or Instruction.RETURNDATACOPY => true,
        >= Instruction.POP and <= Instruction.MSTORE8 => true,
        Instruction.SSTORE or Instruction.TSTORE or Instruction.MCOPY => true,
        >= Instruction.JUMP and <= Instruction.JUMPDEST => true,
        >= Instruction.PUSH0 and <= Instruction.LOG4 => true,
        Instruction.DUPN or Instruction.SWAPN or Instruction.EXCHANGE => true,
        Instruction.CREATE or Instruction.CREATE2 or Instruction.RETURN or Instruction.STATICCALL => true,
        Instruction.REVERT or Instruction.INVALID or Instruction.SELFDESTRUCT => true,
        _ => false,
    };

    /// <summary>Resolves what an attached frame code runner needs for the coming transaction; nothing in builds without one.</summary>
    partial void PrepareFrameCodeRunner<TTracingInst>(IReleaseSpec spec) where TTracingInst : struct, IFlag;

    private void PrepareFilteredOpcodes(UInt256 mask,
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] silent)
    {
        if (_filteredTracedSource != _opcodeHandlers || _filteredSilentSource != silent || _filteredInstructionMask != mask)
        {
            _filteredOpcodeHandlers ??= new delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[256];
            _filteredTracedSource = _opcodeHandlers;
            _filteredSilentSource = silent;
            _filteredInstructionMask = mask;
            if (_pureSource == _filteredOpcodeHandlers) _pureSource = null;
            for (int opcode = 0; opcode < _filteredOpcodeHandlers.Length; opcode++)
            {
                _filteredOpcodeHandlers[opcode] = (mask & (UInt256.One << opcode)) != UInt256.Zero
                    ? _opcodeHandlers[opcode]
                    : silent[opcode];
            }
        }
        _opcodeHandlers = _filteredOpcodeHandlers!;
    }

    /// <summary>Whether tables of this tracing mode have their precode stubs resolved.</summary>
    /// <remarks>
    /// Instruction-traced runs call the tracer on traced instructions, which dwarfs the extra jump through a stub. Filtered
    /// runs copy their silent entries when the filtered table is built, so resolving the silent source later would not
    /// reach the copy, and silent handlers are never warmed.
    /// </remarks>
    private static bool ResolvesPrecodeStubs<TTracingInst>() where TTracingInst : struct, IFlag => !TTracingInst.IsActive;

    /// <summary>Whether tables of this tracing mode start the JIT listener and keep it running while they hold a stub whose target is unverified.</summary>
    /// <remarks>Action-tracing tables share most handlers with the warmed untraced ones, but their own may never run.</remarks>
    private static bool TracksPrecodeStubs<TTracingInst>() where TTracingInst : struct, IFlag =>
        ResolvesPrecodeStubs<TTracingInst>() && typeof(TTracingInst) != typeof(ActionTracingFlag);

    /// <param name="opcodeHooks">Whether the CALL, creation and SELFDESTRUCT handlers consult the machine's opcode hooks.</param>
    /// <param name="checksEveryCharge">Whether fixed-gas bodies check each charge, for a defensive fallback or a machine that <see cref="ObservesHaltGas"/>.</param>
    private sealed unsafe partial class OpcodeTable(bool opcodeHooks, bool checksEveryCharge = false)
    {
        public OpcodeTable() : this(opcodeHooks: false) { }

        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? NoTrace;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? NoTraceCancelable;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? Actions;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? ActionsCancelable;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? Traced;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? TracedCancelable;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? Silent;
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? SilentCancelable;

        private ExecutionHandlers? _executionHandlers;

        public ExecutionHandlers GetExecutionHandlers(IReleaseSpec spec)
        {
            ExecutionHandlers? handlers = System.Threading.Volatile.Read(ref _executionHandlers);
            if (handlers is not null) return handlers;
            handlers = new ExecutionHandlers(spec);
            return System.Threading.Interlocked.CompareExchange(ref _executionHandlers, handlers, null) ?? handlers;
        }

        partial void ResolveHandlersIfNeeded<TTracingInst, TCancelable>(
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag;

        private delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]
            BuildHandlers<TTracingInst, TCancelable>(IReleaseSpec spec)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
        {
            if (TracksPrecodeStubs<TTracingInst>())
                EnsureOpcodeStubResolverInitialized();
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers =
                GenerateOpcodeHandlers<TTracingInst, TCancelable>(spec, opcodeHooks, checksEveryCharge);
            ResolveHandlersIfNeeded<TTracingInst, TCancelable>(handlers);
            return handlers;
        }

        /// <summary>The table for this combination of flags, built on first use.</summary>
        /// <param name="spec">The fork whose opcode set the table describes.</param>
        public delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]
            GetHandlers<TTracingInst, TCancelable>(IReleaseSpec spec)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
        {
            ref delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? table =
                ref typeof(TTracingInst) == typeof(SilentInstructionFlag)
                    ? ref (TCancelable.IsActive ? ref SilentCancelable : ref Silent)
                    : ref typeof(TTracingInst) == typeof(ActionTracingFlag)
                    ? ref (TCancelable.IsActive ? ref ActionsCancelable : ref Actions)
                    : ref TTracingInst.IsActive
                    ? ref (TCancelable.IsActive ? ref TracedCancelable : ref Traced)
                    : ref (TCancelable.IsActive ? ref NoTraceCancelable : ref NoTrace);

            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]? handlers = table;
            if (handlers is not null)
            {
                ResolveHandlersIfNeeded<TTracingInst, TCancelable>(handlers);
                return handlers;
            }

            handlers = BuildHandlers<TTracingInst, TCancelable>(spec);
            Volatile.Write(ref table, handlers);
            return handlers;
        }

        /// <summary>Rebuilds both ordinary non-traced tables and clears lazy action-tracing tables so subsequent runs pick up newly promoted JIT code.</summary>
        /// <remarks>
        /// A captured function pointer keeps pointing at the code it was taken from. Both ordinary non-traced
        /// tables share one cadence, so a rebuild covers both: which one a given transaction asks for follows
        /// the node's mix of block processing and RPC, and block processing is what the cadence exists for.
        /// Rebuilding also serves as the periodic backstop for precode-stub resolution and recaptures frame-level
        /// <see cref="ExecutionHandlers"/> after Tier-1 promotion.
        /// Action-tracing tables are cleared rather than eagerly rebuilt so nodes that never trace actions pay
        /// nothing, while action-tracing runs also clear them on their own cadence via <see cref="RefreshActions"/>.
        /// The tracing flag is fixed to off here rather than taken from the caller, so a caller inside a
        /// traced run cannot fill the non-traced tables with tracing handlers.
        /// </remarks>
        public void RefreshNonTraced(IReleaseSpec spec)
        {
            Volatile.Write(ref NoTrace, BuildHandlers<OffFlag, OffFlag>(spec));
            Volatile.Write(ref NoTraceCancelable, BuildHandlers<OffFlag, OnFlag>(spec));
            Actions = null;
            ActionsCancelable = null;
            System.Threading.Volatile.Write(ref _executionHandlers, null);
        }

        /// <summary>Clears lazy action-tracing tables and frame handlers so subsequent action-only runs pick up newly promoted JIT code.</summary>
        public void RefreshActions()
        {
            Actions = null;
            ActionsCancelable = null;
            System.Threading.Volatile.Write(ref _executionHandlers, null);
        }
    }
}
