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
    private static readonly ConditionalWeakTable<IReleaseSpec, OpcodeTable> _chargeCheckedOpcodeTablesBySpec = [];
    private static readonly ConditionalWeakTable<IReleaseSpec, OpcodeTable> _hookedChargeCheckedOpcodeTablesBySpec = [];

    private OpcodeTable? _cachedOpcodeTable;
    private OpcodeTable? _cachedChargeCheckedOpcodeTable;

    /// <remarks>
    /// Remembers the current spec's table so a run of transactions on one fork skips the weak-table lookup.
    /// <see cref="ResetSpecCaches"/> drops it when the spec changes, so it never outlives the block context that chose it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private OpcodeTable GetOpcodeTable() => _cachedOpcodeTable ??= ResolveOpcodeTable();

    /// <summary>Gets the same-fork table whose fixed-gas bodies check every charge.</summary>
    /// <remarks>
    /// The stock dispatcher uses this as a fallback once the remaining code-byte budget no longer proves a deferred
    /// fallthrough run affordable. Hooked machines keep their hook-specialized table, and machines that already
    /// observe halt gas reuse their ordinary table.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private OpcodeTable GetChargeCheckedOpcodeTable() => _cachedChargeCheckedOpcodeTable ??= ResolveChargeCheckedOpcodeTable();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private OpcodeTable ResolveOpcodeTable() => (HasOpcodeHooks, ObservesHaltGas) switch
    {
        (false, false) => _opcodeTablesBySpec.GetValue(Spec, static _ => new OpcodeTable()),
        (true, false) => _hookedOpcodeTablesBySpec.GetValue(Spec, static _ => new OpcodeTable(opcodeHooks: true)),
        (false, true) => _chargeCheckedOpcodeTablesBySpec.GetValue(Spec, static _ => new OpcodeTable(opcodeHooks: false, checksEveryCharge: true)),
        (true, true) => _hookedChargeCheckedOpcodeTablesBySpec.GetValue(Spec, static _ => new OpcodeTable(opcodeHooks: true, checksEveryCharge: true)),
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private OpcodeTable ResolveChargeCheckedOpcodeTable() => ObservesHaltGas
        ? GetOpcodeTable()
        : HasOpcodeHooks
            ? _hookedChargeCheckedOpcodeTablesBySpec.GetValue(Spec, static _ => new OpcodeTable(opcodeHooks: true, checksEveryCharge: true))
            : _chargeCheckedOpcodeTablesBySpec.GetValue(Spec, static _ => new OpcodeTable(opcodeHooks: false, checksEveryCharge: true));

    partial void ResetSpecCaches()
    {
        _cachedOpcodeTable = null;
        _cachedChargeCheckedOpcodeTable = null;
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

    private sealed unsafe partial class OpcodeTable
    {
        private PrecodeStubResolver.ResolvedSlot? _noTraceResolved;
        private PrecodeStubResolver.ResolvedSlot? _noTraceCancelableResolved;
        private PrecodeStubResolver.ResolvedSlot? _actionsResolved;
        private PrecodeStubResolver.ResolvedSlot? _actionsCancelableResolved;

        /// <remarks>Only flags that <see cref="ResolvesPrecodeStubs{TTracingInst}"/> accepts have a slot of their own.</remarks>
        private ref PrecodeStubResolver.ResolvedSlot? GetResolvedSlot<TTracingInst, TCancelable>()
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag =>
            ref typeof(TTracingInst) == typeof(ActionTracingFlag)
                ? ref (TCancelable.IsActive ? ref _actionsCancelableResolved : ref _actionsResolved)
                : ref (TCancelable.IsActive ? ref _noTraceCancelableResolved : ref _noTraceResolved);

        partial void ResolveHandlersIfNeeded<TTracingInst, TCancelable>(
            delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers)
            where TTracingInst : struct, IFlag
            where TCancelable : struct, IFlag
        {
            if (ResolvesPrecodeStubs<TTracingInst>())
                PrecodeStubResolver.ResolveIfNeeded(ref GetResolvedSlot<TTracingInst, TCancelable>(), handlers, TracksPrecodeStubs<TTracingInst>());
        }
    }

    /// <summary>The largest nested RETURN/REVERT output the VM keeps a scratch buffer for between transactions.</summary>
    private const int MaxRetainedReturnDataLength = 32 * 1024;

    /// <inheritdoc/>
    /// <remarks>Every create output gets its own array.</remarks>
    private partial bool IsUndeployableCreateOutput(int length, bool isRevert) => false;

    public object? ReturnData { get; set; }

    private StackSlab? _activeStackSlab;
    private Type? _lastSlabSafeTxTracerType;
    private Type? _lastSlabSafeCancellationTracerType;
    private bool _topLevelSlabAttached;
    private byte _isNonStockMachine;

    internal void EnableStackSlabForTestSubclass() => _isNonStockMachine = 1;

    /// <summary>Whether this machine is a VM subclass or uses a block-hash provider that may read the operand stack.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsNonStockMachine()
    {
        byte cached = _isNonStockMachine;
        return cached != 0 ? cached == 2 : CheckIsNonStockMachine();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsStockVirtualMachine(Type type) =>
        type == typeof(VirtualMachine<TGasPolicy>)
        || type == typeof(EthereumVirtualMachine)
        || type == typeof(VirtualMachine);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CheckIsNonStockMachine()
    {
        bool nonStock = !IsStockVirtualMachine(GetType())
            || !IStackIndependentBlockhashLookup.Declares(_blockHashProvider);
        _isNonStockMachine = nonStock ? (byte)2 : (byte)1;
        return nonStock;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void AcquireStackSlab<TTracingInst>(VmState<TGasPolicy> topLevel)
        where TTracingInst : struct, IFlag
    {
        _topLevelSlabAttached = false;
        // Traced transactions, tracers that may dynamically enable mid-dispatch reporting or poll cancellation through
        // unknown code, custom IGasPolicy hooks, frame code runners, non-stock VM subclasses, and block-hash providers
        // that may read the operand stack stay on managed StackPool backing.
        bool skipSlab = typeof(TGasPolicy) != typeof(EthereumGasPolicy)
            || TTracingInst.IsActive
            || _tracerFlags.IsTracingInstructions
            || _tracerFlags.IsTracingActions
            || _tracerFlags.IsTracingLogs
            || _tracerFlags.IsTracingRefunds
            || _tracerFlags.IsTracingOpLevelStorage
            // Only a compatible tracer has a stock IsTracingBlockHash getter, so reading it after the check has no side effects.
            || !SlabTracerSupport.IsCompatible(_txTracer, _tracerFlags.IsCancelable, ref _lastSlabSafeTxTracerType, ref _lastSlabSafeCancellationTracerType)
            || _txTracer.IsTracingBlockHash
            || HasOpcodeHooks
            || HasFrameCodeRunner
            || IsNonStockMachine();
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
    [Flags]
    private enum StockSlots : byte
    {
        None = 0,
        BlockHash = 1,
        CancellationPoll = 2,
        All = BlockHash | CancellationPoll,
    }

    private sealed class BaseTxTracer : TxTracer;

    private static readonly ITxTracer BaseTxTracerInstance = new BaseTxTracer();
    private static readonly ITxTracer BaseCancellationTracerInstance = new CancellationTxTracer(NullTxTracer.Instance);
    private static readonly ConcurrentDictionary<Type, StockSlots> StockSlotsCache = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsCompatible(ITxTracer tracer, bool isCancelable, ref Type? lastSafeTxTracerType, ref Type? lastSafeCancellationTracerType) =>
        ReferenceEquals(tracer, NullTxTracer.Instance)
            || IsCompatibleSlow(tracer, isCancelable, ref lastSafeTxTracerType, ref lastSafeCancellationTracerType);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsCompatibleSlow(ITxTracer tracer, bool isCancelable, ref Type? lastSafeTxTracerType, ref Type? lastSafeCancellationTracerType)
    {
        // The VM polls IsCancelled during dispatch only when the tracer is cancelable.
        int budget = 16;
        return IsCompatibleChain(tracer, isCancelable ? StockSlots.All : StockSlots.BlockHash, ref lastSafeTxTracerType, ref lastSafeCancellationTracerType, ref budget);
    }

    /// <remarks>
    /// Each memo slot holds the last type found safe under every requirement. Separate slots for cancellation wrappers and
    /// <see cref="TxTracer"/> subclasses keep a wrapper and the tracer it wraps from evicting each other on every transaction.
    /// </remarks>
    private static bool IsCompatibleChain(ITxTracer tracer, StockSlots required, ref Type? lastSafeTxTracerType, ref Type? lastSafeCancellationTracerType, ref int budget)
    {
        ITxTracer current = tracer;
        while (budget-- > 0)
        {
            if (ReferenceEquals(current, NullTxTracer.Instance))
            {
                return true;
            }

            if (current is CancellationTxTracer cancelWrapper)
            {
                // An exact CancellationTxTracer has the baseline's own slots, so only a subclass needs classifying.
                Type wrapperType = cancelWrapper.GetType();
                if (wrapperType != typeof(CancellationTxTracer) && !ReferenceEquals(wrapperType, lastSafeCancellationTracerType))
                {
                    StockSlots wrapperStock = GetStockSlots(cancelWrapper, BaseCancellationTracerInstance);
                    if (wrapperStock == StockSlots.All && !wrapperType.IsCollectible)
                    {
                        lastSafeCancellationTracerType = wrapperType;
                    }

                    if ((wrapperStock & required) != required)
                    {
                        return false;
                    }
                }

                ITxTracer inner = cancelWrapper.InnerTracer;
                if (ReferenceEquals(inner, current))
                {
                    return false;
                }

                // The wrapper's own poll answers IsCancelled, so the inner tracer is never polled.
                required &= ~StockSlots.CancellationPoll;
                if (required == StockSlots.None)
                {
                    return true;
                }

                current = inner;
                continue;
            }

            if (current is IStackSlabForwardingTxTracer { IsPureForwarder: true } forwarder)
            {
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
                // CompositeTxTracer.IsTracingBlockHash is a readonly property computed once in its constructor
                // (already checked false at entry), but its IsCancelled polls every child, cancelable or not.
                if ((required & StockSlots.CancellationPoll) == 0)
                {
                    return true;
                }

                foreach (ITxTracer child in ((CompositeTxTracer)current)._txTracers)
                {
                    if (!IsCompatibleChain(child, StockSlots.CancellationPoll, ref lastSafeTxTracerType, ref lastSafeCancellationTracerType, ref budget))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (current is TxTracer)
            {
                Type type = current.GetType();
                if (ReferenceEquals(type, lastSafeTxTracerType))
                {
                    return true;
                }

                StockSlots stock = GetStockSlots(current, BaseTxTracerInstance);
                // Only a type that is safe under every requirement may skip classification on a later transaction.
                if (stock == StockSlots.All && !type.IsCollectible)
                {
                    lastSafeTxTracerType = type;
                }

                return (stock & required) == required;
            }

            // Unknown custom ITxTracer implementation: keep on managed StackPool backing so dynamic
            // reporting flags (e.g. IsTracingBlockHash) and custom callbacks remain compatible.
            return false;
        }

        return false;
    }

    private static StockSlots GetStockSlots(ITxTracer tracer, ITxTracer baseline)
    {
        Type type = tracer.GetType();
        if (StockSlotsCache.TryGetValue(type, out StockSlots cached))
        {
            return cached;
        }

        StockSlots stock = StockSlots.None;
        if (GetReportBlockHashSlot(tracer) == GetReportBlockHashSlot(baseline)
            && GetIsTracingBlockHashSlot(tracer) == GetIsTracingBlockHashSlot(baseline))
        {
            stock |= StockSlots.BlockHash;
        }

        if (tracer is IStackIndependentCancellationPoll || GetIsCancelledSlot(tracer) == GetIsCancelledSlot(baseline))
        {
            stock |= StockSlots.CancellationPoll;
        }

        // A cached collectible type would keep its assembly from unloading.
        if (!type.IsCollectible)
        {
            StockSlotsCache[type] = stock;
        }

        return stock;
    }

    private static nint GetReportBlockHashSlot(ITxTracer tracer)
    {
        IL.Emit.Ldarg(nameof(tracer));
        IL.Emit.Ldvirtftn(new MethodRef(typeof(ITxTracer), nameof(ITxTracer.ReportBlockHash), typeof(Hash256)));
        return IL.Return<nint>();
    }

    private static nint GetIsTracingBlockHashSlot(ITxTracer tracer)
    {
        IL.Emit.Ldarg(nameof(tracer));
        IL.Emit.Ldvirtftn(MethodRef.PropertyGet(typeof(ITxTracer), nameof(ITxTracer.IsTracingBlockHash)));
        return IL.Return<nint>();
    }

    private static nint GetIsCancelledSlot(ITxTracer tracer)
    {
        IL.Emit.Ldarg(nameof(tracer));
        IL.Emit.Ldvirtftn(MethodRef.PropertyGet(typeof(ITxTracer), nameof(ITxTracer.IsCancelled)));
        return IL.Return<nint>();
    }
}
