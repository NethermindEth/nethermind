// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy> where TGasPolicy : struct, IGasPolicy<TGasPolicy>
{
    private const MethodImplOptions ExecutionHandlersInlining = MethodImplOptions.AggressiveInlining;

    public TransactionSubstate ExecuteTransaction(VmState<TGasPolicy> vmState, IWorldState worldState, ITxTracer txTracer) =>
        ExecuteTransaction<OffFlag>(vmState, worldState, txTracer);

    // Weak keys: transient state-override specs in eth_simulateV1 must not be retained forever by this
    // process-wide cache.
    private static readonly ConditionalWeakTable<IReleaseSpec, OpcodeTable> _opcodeTablesBySpec = [];
    private static readonly ConditionalWeakTable<IReleaseSpec, OpcodeTable> _hookedOpcodeTablesBySpec = [];

    private OpcodeTable? _cachedOpcodeTable;

    /// <remarks>
    /// Remembers the current spec's table so a run of transactions on one fork skips the weak-table lookup.
    /// <see cref="ResetSpecCaches"/> drops it when the spec changes, so it never outlives the block context that chose it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private OpcodeTable GetOpcodeTable() =>
        _cachedOpcodeTable ??= HasOpcodeHooks
            ? _hookedOpcodeTablesBySpec.GetValue(Spec, static _ => new OpcodeTable(opcodeHooks: true))
            : _opcodeTablesBySpec.GetValue(Spec, static _ => new OpcodeTable());

    partial void ResetSpecCaches()
    {
        _cachedOpcodeTable = null;
        _frameCodeBodies = null;
    }

    private const long OpcodeRefreshInterval = 10_000;
    private const long OpcodeRefreshLimit = 500_000;

    private static long _txCount;
    private static long _actionTxCount;

    /// <inheritdoc/>
    /// <remarks>
    /// Startup heuristic for re-capturing opcode entry points as the runtime warms up.
    /// The transaction limits bound rebuild overhead; they do not detect JIT tier changes.
    /// </remarks>
    private partial bool ShouldRefreshOpcodes()
    {
        if (_txCount >= OpcodeRefreshLimit || Interlocked.Increment(ref _txCount) % OpcodeRefreshInterval != 0)
            return false;

        if (_logger.IsDebug) _logger.Debug("Refreshing EVM instruction cache");
        return true;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Separate counter from <see cref="_txCount"/> so action-only RPC traffic that starts after the main
    /// refresh window still re-captures promoted tier-1 entry points on its own schedule.
    /// </remarks>
    private partial bool ShouldRefreshActionOpcodes()
    {
        if (_actionTxCount >= OpcodeRefreshLimit || Interlocked.Increment(ref _actionTxCount) % OpcodeRefreshInterval != 0)
            return false;

        if (_logger.IsDebug) _logger.Debug("Refreshing action-tracing EVM instruction cache");
        return true;
    }

    static partial void EnsureOpcodeStubResolverInitialized() => PrecodeStubResolver.EnsureInitialized();

    static partial void OnOpcodeTransactionPrepared() => PrecodeStubResolver.OnTransactionPrepared(OpcodeRefreshLimit);

    private object? _filteredTracedResolved;
    private object? _filteredSilentResolved;

    partial void CheckFilteredOpcodesStale<TTracingInst, TCancelable>(OpcodeTable table, ref bool rebuild)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if (!rebuild
            && (!ReferenceEquals(_filteredTracedResolved, table.GetResolvedSlotToken<TTracingInst, TCancelable>())
                || !ReferenceEquals(_filteredSilentResolved, table.GetResolvedSlotToken<SilentInstructionFlag, TCancelable>())))
        {
            rebuild = true;
        }
    }

    partial void CaptureFilteredOpcodesResolved<TTracingInst, TCancelable>(OpcodeTable table)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        _filteredTracedResolved = table.GetResolvedSlotToken<TTracingInst, TCancelable>();
        _filteredSilentResolved = table.GetResolvedSlotToken<SilentInstructionFlag, TCancelable>();
    }

    private sealed unsafe partial class OpcodeTable
    {
        private PrecodeStubResolver.ResolvedSlot? _noTraceResolved;
        private PrecodeStubResolver.ResolvedSlot? _noTraceCancelableResolved;
        private PrecodeStubResolver.ResolvedSlot? _actionsResolved;
        private PrecodeStubResolver.ResolvedSlot? _actionsCancelableResolved;
        private PrecodeStubResolver.ResolvedSlot? _tracedResolved;
        private PrecodeStubResolver.ResolvedSlot? _tracedCancelableResolved;
        private PrecodeStubResolver.ResolvedSlot? _silentResolved;
        private PrecodeStubResolver.ResolvedSlot? _silentCancelableResolved;

        public object? GetResolvedSlotToken<TTracingInst, TCancelable>()
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag =>
            Volatile.Read(ref GetResolvedSlot<TTracingInst, TCancelable>());

        private ref PrecodeStubResolver.ResolvedSlot? GetResolvedSlot<TTracingInst, TCancelable>()
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag =>
            ref typeof(TTracingInst) == typeof(SilentInstructionFlag)
                ? ref (TCancelable.IsActive ? ref _silentCancelableResolved : ref _silentResolved)
                : ref typeof(TTracingInst) == typeof(ActionTracingFlag)
                ? ref (TCancelable.IsActive ? ref _actionsCancelableResolved : ref _actionsResolved)
                : ref TTracingInst.IsActive
                ? ref (TCancelable.IsActive ? ref _tracedCancelableResolved : ref _tracedResolved)
                : ref (TCancelable.IsActive ? ref _noTraceCancelableResolved : ref _noTraceResolved);

        partial void ResolveHandlersIfNeeded<TTracingInst, TCancelable>(
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag =>
            PrecodeStubResolver.ResolveIfNeeded(ref GetResolvedSlot<TTracingInst, TCancelable>(), handlers);
    }

    /// <summary>The largest nested RETURN/REVERT output the VM keeps a scratch buffer for between transactions.</summary>
    private const int MaxRetainedReturnDataLength = 32 * 1024;

    /// <inheritdoc/>
    /// <remarks>Every create output gets its own array.</remarks>
    private partial bool IsUndeployableCreateOutput(int length, bool isRevert) => false;

    public object? ReturnData { get; set; }
}
