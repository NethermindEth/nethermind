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
        _useCallDestinations = spec.IsEip7979Enabled;
        // Per transaction, not per table build: a cached table would otherwise let a later block
        // outside the compiled fork range run against rules that do not describe it.
        SpecFlags.Validate(spec);
        OnOpcodeTransactionPrepared();
        OpcodeTable table = GetOpcodeTable();

        // Instruction-traced tables are left alone: such runs are short, and rebuilding them would cost more
        // than the promoted code they could pick up.
        if (DispatchFlags.ConstTracing && !TTracingInst.IsActive && _tracerFlags.IsTracingActions)
        {
            if (ShouldRefreshActionOpcodes())
                table.RefreshActions();

            _opcodeHandlers = table.GetHandlers<ActionTracingFlag, TCancelable>(spec);
        }
        else
        {
            if (!TTracingInst.IsActive && ShouldRefreshOpcodes())
                table.RefreshNonTraced(spec);

            _opcodeHandlers = table.GetHandlers<TTracingInst, TCancelable>(spec);
        }
        _executionHandlers = table.GetExecutionHandlers(spec);
        PrepareFrameCodeRunner<TTracingInst>(spec);
        if (TTracingInst.IsActive && _txTracer is IInstructionTracingFilter filter)
        {
            UInt256 mask = filter.InstructionMask;
            if (mask != UInt256.MaxValue)
                PrepareFilteredOpcodes<TTracingInst, TCancelable>(table, mask, table.GetHandlers<SilentInstructionFlag, TCancelable>(spec));
        }
    }

    /// <summary>Resolves what an attached frame code runner needs for the coming transaction; nothing in builds without one.</summary>
    partial void PrepareFrameCodeRunner<TTracingInst>(IReleaseSpec spec) where TTracingInst : struct, IFlag;

    partial void CheckFilteredOpcodesStale<TTracingInst, TCancelable>(OpcodeTable table, ref bool rebuild)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag;

    partial void CaptureFilteredOpcodesResolved<TTracingInst, TCancelable>(OpcodeTable table)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag;

    private void PrepareFilteredOpcodes<TTracingInst, TCancelable>(OpcodeTable table, UInt256 mask,
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] silent)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        bool rebuild = _filteredTracedSource != _opcodeHandlers || _filteredSilentSource != silent || _filteredInstructionMask != mask;
        CheckFilteredOpcodesStale<TTracingInst, TCancelable>(table, ref rebuild);
        if (rebuild)
        {
            _filteredOpcodeHandlers ??= new delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[256];
            _filteredTracedSource = _opcodeHandlers;
            _filteredSilentSource = silent;
            _filteredInstructionMask = mask;
            CaptureFilteredOpcodesResolved<TTracingInst, TCancelable>(table);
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
    /// Fully instruction-traced runs call the tracer on every instruction, which dwarfs the extra jump through a stub,
    /// and their rarely run handlers would otherwise keep the JIT listener running.
    /// </remarks>
    private static bool ResolvesPrecodeStubs<TTracingInst>() where TTracingInst : struct, IFlag =>
        typeof(TTracingInst) == typeof(SilentInstructionFlag) || !TTracingInst.IsActive;

    /// <param name="opcodeHooks">Whether the CALL, creation and SELFDESTRUCT handlers consult the machine's opcode hooks.</param>
    private sealed unsafe partial class OpcodeTable(bool opcodeHooks)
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
            if (ResolvesPrecodeStubs<TTracingInst>())
                EnsureOpcodeStubResolverInitialized();
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers =
                GenerateOpcodeHandlers<TTracingInst, TCancelable>(spec, opcodeHooks);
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
