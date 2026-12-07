// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;
using InlineIL;
using Nethermind.Core;
using Nethermind.Core.Crypto;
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

    public object? ReturnData { get; set; }

    private StackSlab? _activeStackSlab;
    private Type? _lastSlabSafeTxTracerType;
    private bool _topLevelSlabAttached;
    private byte _isNonStockVirtualMachine;

    internal void EnableStackSlabForTestSubclass() => _isNonStockVirtualMachine = 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsNonStockVirtualMachine()
    {
        byte cached = _isNonStockVirtualMachine;
        return cached != 0 ? cached == 2 : CheckIsNonStockVirtualMachine();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsStockVirtualMachine(Type type) =>
        type == typeof(VirtualMachine<TGasPolicy>)
        || type == typeof(EthereumVirtualMachine)
        || type == typeof(VirtualMachine);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CheckIsNonStockVirtualMachine()
    {
        bool nonStock = !IsStockVirtualMachine(GetType());
        _isNonStockVirtualMachine = nonStock ? (byte)2 : (byte)1;
        return nonStock;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial EvmExceptionType ExecuteFrameCode<TTracingInst, TCancelable>(
        scoped ref EvmStack stack,
        scoped ref TGasPolicy gas,
        ref nint programCounter)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        try
        {
            return RunFrameCode<TTracingInst, TCancelable>(ref stack, ref gas, ref programCounter);
        }
        catch
        {
            VmState.EndFailureOnSlab((int)stack.Head);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void AcquireStackSlab<TTracingInst>(VmState<TGasPolicy> topLevel)
        where TTracingInst : struct, IFlag
    {
        _topLevelSlabAttached = false;
        // Traced transactions, tracers that may dynamically enable mid-dispatch reporting or custom cancellation
        // polling, custom IGasPolicy hooks, frame code runners, and non-stock VM subclasses stay on managed
        // StackPool backing.
        bool skipSlab = typeof(TGasPolicy) != typeof(EthereumGasPolicy)
            || TTracingInst.IsActive
            || _tracerFlags.IsTracingInstructions
            || _tracerFlags.IsTracingActions
            || _tracerFlags.IsTracingLogs
            || _tracerFlags.IsTracingRefunds
            || _tracerFlags.IsTracingOpLevelStorage
            || _txTracer.IsTracingBlockHash
            || _txTracer.IsTracingCallOutputMemory
            || !SlabTracerSupport.IsCompatible(_txTracer, _tracerFlags.IsCancelable, ref _lastSlabSafeTxTracerType)
            || HasOpcodeHooks
            || HasFrameCodeRunner
            || IsNonStockVirtualMachine();
        StackSlab? slab = skipSlab ? null : StackSlab.TryAcquire();
        _activeStackSlab = slab;
        if (slab is not null)
        {
            topLevel.AttachStackSlab(slab, 0);
        }
        else
        {
            topLevel.DetachFromSlab();
        }

        _topLevelSlabAttached = true;

        if (topLevel.IsContinuation)
        {
            topLevel.EnsureContinuationStackReady();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void AttachChildStackSlab(VmState<TGasPolicy> parent, VmState<TGasPolicy> child)
    {
        StackSlab? slab = _activeStackSlab;
        if (slab is not null)
        {
            int childOffset = parent.BeginChildSuspension();
            child.AttachStackSlab(slab, childOffset);
        }
    }

    partial void FinishUnwindStackSlab(VmState<TGasPolicy> topLevel)
    {
        try
        {
            DetachRemainingFramesFromSlab(topLevel);
        }
        finally
        {
            ReleaseStackSlab(topLevel);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void OnFrameExecutionCompleted(VmState<TGasPolicy> state) => state.EndExecutionOnSlab();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void OnFrameExecutionFailed(ref EvmStack stack) => VmState.EndFailureOnSlab((int)stack.Head);

    private void DetachRemainingFramesFromSlab(VmState<TGasPolicy> topLevel)
    {
        try
        {
            while (_stateStack.Count != 0)
            {
                VmState<TGasPolicy> parent = _stateStack.Pop();
                if (!ReferenceEquals(parent, topLevel))
                {
                    if (parent.NeedsMaterializationOnRelease)
                    {
                        parent.MaterializeFromSlab();
                    }
                    else
                    {
                        parent.DetachFromSlab();
                    }
                }
            }
        }
        finally
        {
            while (_stateStack.Count != 0)
            {
                VmState<TGasPolicy> parent = _stateStack.Pop();
                if (!ReferenceEquals(parent, topLevel))
                {
                    parent.DetachFromSlab();
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void ReleaseStackSlab(VmState<TGasPolicy> topLevel)
    {
        StackSlab? slab = _activeStackSlab;
        bool attached = _topLevelSlabAttached;
        _activeStackSlab = null;
        _topLevelSlabAttached = false;

        if (attached && slab is not null && topLevel.NeedsMaterializationOnRelease)
        {
            ReleaseStackSlabWithLiveTopLevel(slab, topLevel);
            return;
        }

        topLevel.FinishTransactionOnSlab();
        slab?.ReleaseTransaction();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReleaseStackSlabWithLiveTopLevel(StackSlab slab, VmState<TGasPolicy> topLevel)
    {
        try
        {
            topLevel.MaterializeFromSlab();
        }
        finally
        {
            slab.ReleaseTransaction();
        }
    }
}

file static class SlabTracerSupport
{
    private sealed class BaseTxTracer : TxTracer;

    private static readonly TxTracer BaseTxTracerInstance = new BaseTxTracer();
    private static readonly ConcurrentDictionary<Type, bool> StaticBlockHashCache = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsCompatible(ITxTracer tracer, bool isCancelable, ref Type? lastSafeTxTracerType) =>
        ReferenceEquals(tracer, NullTxTracer.Instance)
            || IsCompatibleSlow(tracer, isCancelable, ref lastSafeTxTracerType);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsCompatibleSlow(ITxTracer tracer, bool isCancelable, ref Type? lastSafeTxTracerType)
    {
        ITxTracer current = tracer;
        bool sawKnownCancelWrapper = false;
        for (int depth = 0; depth < 8; depth++)
        {
            if (ReferenceEquals(current, NullTxTracer.Instance))
            {
                return !isCancelable || sawKnownCancelWrapper;
            }

            if (current is IStackSlabForwardingTxTracer { IsPureForwarder: true } forwarder)
            {
                if (current.GetType() == typeof(CancellationTxTracer))
                {
                    sawKnownCancelWrapper = true;
                }

                ITxTracer inner = forwarder.InnerTracer;
                if (ReferenceEquals(inner, current))
                {
                    return false;
                }

                current = inner;
                continue;
            }

            if (current.GetType() == typeof(CompositeTxTracer))
            {
                CompositeTxTracer composite = (CompositeTxTracer)current;
                // CompositeTxTracer.IsTracingBlockHash is a readonly property computed once in its constructor
                // (already checked false at entry). When cancellation is active, verify every cancelable child.
                if (!isCancelable)
                {
                    return true;
                }

                foreach (ITxTracer child in composite._txTracers)
                {
                    if (child.IsCancelable && !IsCompatibleSlow(child, isCancelable: true, ref lastSafeTxTracerType))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (current is TxTracer txTracer)
            {
                // Only CancellationTxTracer may supply cancellation polling while on the slab.
                if (current.IsCancelable)
                {
                    return false;
                }

                Type type = current.GetType();
                if (ReferenceEquals(type, lastSafeTxTracerType))
                {
                    return true;
                }

                if (StaticBlockHashCache.TryGetValue(type, out bool cached))
                {
                    if (cached)
                    {
                        lastSafeTxTracerType = type;
                    }

                    return cached;
                }

                bool safe = HasNoBlockHashOverride(txTracer);
                StaticBlockHashCache[type] = safe;
                if (safe)
                {
                    lastSafeTxTracerType = type;
                }

                return safe;
            }

            // Unknown custom ITxTracer implementation: keep on managed StackPool backing so dynamic
            // reporting flags (e.g. IsTracingBlockHash) and custom callbacks remain compatible.
            return false;
        }

        return false;
    }

    private static bool HasNoBlockHashOverride(TxTracer tracer) =>
        GetReportBlockHashSlot(tracer) == GetReportBlockHashSlot(BaseTxTracerInstance)
        && GetIsTracingBlockHashSlot(tracer) == GetIsTracingBlockHashSlot(BaseTxTracerInstance);

    private static nint GetReportBlockHashSlot(TxTracer tracer)
    {
        IL.Emit.Ldarg(nameof(tracer));
        IL.Emit.Ldvirtftn(new MethodRef(typeof(TxTracer), nameof(TxTracer.ReportBlockHash), typeof(Hash256)));
        return IL.Return<nint>();
    }

    private static nint GetIsTracingBlockHashSlot(TxTracer tracer)
    {
        IL.Emit.Ldarg(nameof(tracer));
        IL.Emit.Ldvirtftn(MethodRef.PropertyGet(typeof(TxTracer), nameof(TxTracer.IsTracingBlockHash)));
        return IL.Return<nint>();
    }
}
