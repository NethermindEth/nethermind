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

    /// <summary>The largest nested RETURN/REVERT output the VM keeps a scratch buffer for between transactions.</summary>
    private const int MaxRetainedReturnDataLength = 32 * 1024;

    /// <inheritdoc/>
    /// <remarks>Every create output gets its own array.</remarks>
    private partial bool IsUndeployableCreateOutput(int length, bool isRevert) => false;

    /// <summary>Whether <see cref="RunStagedFrameInCaller"/> is running a child, so no frame under it nests one more.</summary>
    private bool _runningStagedFrameInCaller;

    /// <inheritdoc/>
    /// <remarks>
    /// Only a CALL to a leaf (<see cref="CodeAnalysis.CodeInfo.IsLeaf"/>), and only from a frame that does not already run
    /// nested. A leaf stages no frame of its own, but <see cref="TryExecuteFrameInitialization"/> can still stage one for
    /// it; the flag keeps native recursion one level deep in that case too. CREATE stays on the frame loop: its initcode
    /// gets a new <see cref="CodeAnalysis.CodeInfo"/> each time, so the leaf scan would run for every create.
    /// </remarks>
    private partial EvmExceptionType RunStagedFrameInCaller(ref EvmStack stack)
    {
        VmState<TGasPolicy> child = Unsafe.As<VmState<TGasPolicy>>(ReturnData!);
        if (_runningStagedFrameInCaller || IsTracingActions || !child.ExecutionType.IsAnyCall() || !child.Env.CodeInfo.IsLeaf)
            return EvmExceptionType.Suspend;

        _runningStagedFrameInCaller = true;
        try
        {
            return RunStagedFrameNested(ref stack);
        }
        finally
        {
            _runningStagedFrameInCaller = false;
        }
    }

    public object? ReturnData { get; set; }
}
