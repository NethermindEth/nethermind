// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

public partial class VmState<TGasPolicy>
    where TGasPolicy : struct, IGasPolicy<TGasPolicy>
{
    private static readonly EvmObjectPool<VmState<TGasPolicy>> _statePool = new(
        maxShared: VirtualMachineStatics.MaxCallDepth * 2);

    private StackSlab? _stackSlab;
    private int _slabOffset;
    private bool _isExecutingOnSlab;
    private bool _discardStackOnCompletion;
    // Live word count present on the slab when a frame halts with an exceptional error or thrown
    // dispatch exit (where RunByteCode does not persist DataStackHead).
    private int _faultLiveWords;
    // Frozen live-word boundary while a child frame is active at _slabOffset + _suspendedLiveWords * WordSize (-1 when not suspended).
    private int _suspendedLiveWords = -1;

    internal bool IsSlabBacked => _stackSlab is not null;

    internal bool HasLiveSlabWords => DataStackHead > 0 || _suspendedLiveWords > 0;

    internal bool NeedsMaterializationOnRelease =>
        _stackSlab is not null && !_discardStackOnCompletion && (HasLiveSlabWords || _faultLiveWords > 0);

    /// <summary>
    /// Marks a top-level frame whose caller invokes a stock VM directly and disposes the frame immediately after
    /// <c>ExecuteTransaction</c> returns without inspecting its stack, skipping end-of-transaction
    /// <see cref="StackPool"/> materialization.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal partial void MarkTopLevelStackEphemeral(IVirtualMachine<TGasPolicy> virtualMachine)
    {
        if (VirtualMachine<TGasPolicy>.IsStockVirtualMachine(virtualMachine.GetType()))
        {
            _discardStackOnCompletion = true;
        }
    }

    /// <summary>
    /// Records the parent's current live word count as its frozen suspension boundary when slab-backed and returns
    /// the byte offset where the child frame begins on the slab.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int BeginChildSuspension()
    {
        _isExecutingOnSlab = false;
        if (_stackSlab is not null)
        {
            int liveWords = Math.Clamp(DataStackHead, 0, EvmStack.MaxStackSize + EvmStack.RegisterLength);
            _suspendedLiveWords = liveWords;
            return _slabOffset + (liveWords * EvmStack.WordSize);
        }

        return _slabOffset;
    }

    /// <summary>
    /// Binds this frame to <paramref name="slab"/> at <paramref name="offset"/> unless it already owns live
    /// managed operands; <paramref name="offset"/> is always recorded so descendant frames still start past any
    /// live ancestor words on the slab.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AttachStackSlab(StackSlab slab, int offset)
    {
        _stackSlab = null;
        _slabOffset = offset;
        _isExecutingOnSlab = false;
        _faultLiveWords = 0;
        _suspendedLiveWords = -1;

        if (DataStack is not null)
        {
            if (_isCached && DataStackHead == 0 && !IsContinuation)
            {
                // Reclaim a cached child's prior StackPool rental from an earlier traced/fallback run into
                // the shared tier so it does not sit idle in this worker's local pool while running on the slab.
                byte[] prior = DataStack;
                DataStack = null;
                StackPool.ReturnStacksShared(prior);
            }
            else
            {
                return;
            }
        }

        _stackSlab = slab;
    }

    /// <summary>
    /// Ensures a top-level frame entering <c>ExecuteTransaction</c> with <see cref="IsContinuation"/> already set
    /// has writable stack backing (either committed slab pages or a pooled <see cref="DataStack"/> array) before
    /// <see cref="RestoreStack{TTracingInst}"/> runs.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void EnsureContinuationStackReady()
    {
        StackSlab? slab = _stackSlab;
        if (slab is not null)
        {
            Debug.Assert(DataStack is null, "Do not assign DataStack directly on a slab-backed VmState.");
            if (slab.TryEnsureCommitted(_slabOffset + StackPool.StackLength))
            {
                return;
            }

            _stackSlab = null;
        }

        _ = GetManagedDataStack();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EndExecutionOnSlab() => _isExecutingOnSlab = false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EndFailureOnSlab(int stackHead)
    {
        _isExecutingOnSlab = false;
        _faultLiveWords = stackHead;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void DetachFromSlab()
    {
        _stackSlab = null;
        _isExecutingOnSlab = false;
        _faultLiveWords = 0;
        _suspendedLiveWords = -1;
        _slabOffset = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void FinishTransactionOnSlab()
    {
        if (_discardStackOnCompletion)
        {
            _discardStackOnCompletion = false;
            if (_stackSlab is not null)
            {
                DataStackHead = 0;
            }
        }

        DetachFromSlab();
    }

    /// <summary>
    /// Copies live words from the slab into a pooled <see cref="DataStack"/> before the transaction releases the slab
    /// lease, preserving operands for top-level callers and any surviving ancestor frames on an aborted unwind.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void MaterializeFromSlab()
    {
        try
        {
            StackSlab? slab = _stackSlab;
            if (slab is not null && !_isDisposed && DataStack is null)
            {
                int offset = _slabOffset;
                int suspended = _suspendedLiveWords;
                int liveWords = suspended >= 0
                    ? suspended
                    : Math.Clamp(Math.Max(DataStackHead, _faultLiveWords), 0, EvmStack.MaxStackSize + EvmStack.RegisterLength);
                int liveBytes = Math.Min(liveWords * EvmStack.WordSize, Math.Max(0, slab.CommittedBytes - offset));
                if (liveBytes > 0)
                {
                    byte[] dataStack = AllocateStacks();
                    slab.GetSlotSpan(offset, liveBytes).CopyTo(AsAligned32Memory(dataStack, liveBytes).Span);
                    ZeroUnusedTail(dataStack, liveBytes);
                    DataStack = dataStack;
                }
            }
        }
        finally
        {
            _discardStackOnCompletion = false;
            DetachFromSlab();
        }
    }

    partial void DetachStackSlab()
    {
        _discardStackOnCompletion = false;
        DetachFromSlab();
    }

    partial void AssertNotSlabBacked() =>
        Debug.Assert(!IsSlabBacked, "Instruction tracing stack memory must never run on a slab-backed frame.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial ref byte GetPublicStackRef()
    {
        if (_stackSlab is not null)
        {
            ref byte slabRef = ref GetPublicStackRefSlow();
            if (!Unsafe.IsNullRef(ref slabRef))
            {
                return ref slabRef;
            }
        }

        return ref As32AlignedRef(GetManagedDataStack());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ZeroUnusedTail(byte[] dataStack, int liveBytes)
    {
        if (liveBytes < StackPool.StackLength)
        {
            AsAligned32Memory(dataStack, StackPool.StackLength).Span[liveBytes..].Clear();
        }
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowForeignThreadSlabAccess() =>
        throw new InvalidOperationException("Cannot inspect a slab-backed VmState from a non-owning thread while the slab lease is active.");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowActiveSlabDispatchAccess() =>
        throw new InvalidOperationException("Cannot inspect or initialize a slab-backed VmState stack during active untraced dispatch.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ref byte GetPublicStackRefSlow()
    {
        byte[]? dataStack = TryMaterializePublicSlabSlow();
        return ref dataStack is not null ? ref As32AlignedRef(dataStack) : ref Unsafe.NullRef<byte>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial bool TryGetPublicSlabMemory(int count, out Memory<byte> memory)
    {
        if (_stackSlab is not null)
        {
            return TryGetPublicSlabMemorySlow(count, out memory);
        }

        memory = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetPublicSlabMemorySlow(int count, out Memory<byte> memory)
    {
        byte[]? dataStack = TryMaterializePublicSlabSlow();
        if (dataStack is null)
        {
            memory = default;
            return false;
        }

        memory = AsAligned32Memory(dataStack, size: count * EvmStack.WordSize);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte[]? TryMaterializePublicSlabSlow()
    {
        StackSlab? slab = _stackSlab;
        if (slab is null)
        {
            return null;
        }

        if (!slab.IsOwnedByCurrentThread)
        {
            ThrowForeignThreadSlabAccess();
        }

        if (_isExecutingOnSlab && slab.IsInUse)
        {
            ThrowActiveSlabDispatchAccess();
        }

        Debug.Assert(DataStack is null, "Do not assign DataStack directly on a slab-backed VmState.");
        int offset = _slabOffset;
        int suspended = _suspendedLiveWords;
        int liveWords = suspended >= 0
            ? suspended
            : Math.Clamp(Math.Max(DataStackHead, _faultLiveWords), 0, EvmStack.MaxStackSize + EvmStack.RegisterLength);
        int liveBytes = Math.Min(liveWords * EvmStack.WordSize, Math.Max(0, slab.CommittedBytes - offset));
        byte[] dataStack = AllocateStacks();
        if (liveBytes > 0)
        {
            slab.GetSlotSpan(offset, liveBytes).CopyTo(AsAligned32Memory(dataStack, liveBytes).Span);
        }

        ZeroUnusedTail(dataStack, liveBytes);
        DataStack = dataStack;
        _suspendedLiveWords = -1;
        _stackSlab = null;
        return dataStack;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial ref byte GetExecutionStackRef()
    {
        StackSlab? slab = _stackSlab;
        if (slab is not null)
        {
            Debug.Assert(DataStack is null, "Do not assign DataStack directly on a slab-backed VmState.");
            int offset = _slabOffset;
            if (slab.TryEnsureCommitted(offset + StackPool.StackLength))
            {
                _isExecutingOnSlab = true;
                return ref slab.GetSlotRef(offset);
            }

            DetachOnCommitFailure();
        }

        return ref As32AlignedRef(GetManagedDataStack());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DetachOnCommitFailure() =>
        // Preserve _slabOffset so child frames still start above any live ancestor words.
        _stackSlab = null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial ref byte GetRestoredStackRef()
    {
        int suspended = _suspendedLiveWords;
        _suspendedLiveWords = -1;
        StackSlab? slab = _stackSlab;
        if (slab is not null)
        {
            Debug.Assert(DataStack is null, "Do not assign DataStack directly on a slab-backed VmState.");
            int offset = _slabOffset;
            if (slab.TryEnsureCommitted(offset + StackPool.StackLength))
            {
                Debug.Assert(suspended < 0 || DataStackHead <= suspended,
                    "Do not widen DataStackHead directly on a suspended slab-backed VmState.");
                _isExecutingOnSlab = true;
                return ref slab.GetSlotRef(offset);
            }

            ref byte fallbackRef = ref FallbackRestoredSlabToManaged(slab, offset, suspended);
            if (!Unsafe.IsNullRef(ref fallbackRef))
            {
                return ref fallbackRef;
            }
        }

        return ref As32AlignedRef(GetManagedDataStack());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ref byte FallbackRestoredSlabToManaged(StackSlab slab, int offset, int suspended)
    {
        if (suspended > 0)
        {
            int liveBytes = Math.Min(suspended * EvmStack.WordSize, Math.Max(0, slab.CommittedBytes - offset));
            byte[] dataStack = AllocateStacks();
            if (liveBytes > 0)
            {
                slab.GetSlotSpan(offset, liveBytes).CopyTo(AsAligned32Memory(dataStack, liveBytes).Span);
            }

            ZeroUnusedTail(dataStack, liveBytes);
            DataStack = dataStack;
            _stackSlab = null;
            return ref As32AlignedRef(dataStack);
        }

        _stackSlab = null;
        return ref Unsafe.NullRef<byte>();
    }
}
