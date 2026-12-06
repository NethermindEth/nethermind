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

    // Tracks the StackPool-rented array owned by this frame so caller-supplied DataStack arrays are never returned to StackPool,
    // and keeps a cached child's prior rental private between activations until claimed or returned on slab attachment.
    private byte[]? _ownedDataStack;
    private StackSlab? _stackSlab;
    private int _slabOffset;
    private bool _isExecutingOnSlab;
    private bool _discardStackOnCompletion;
    // Live word count present on the slab when a frame halts with an exceptional error or thrown
    // dispatch exit (where RunByteCode does not persist DataStackHead).
    private int _faultLiveWords;
    // Frozen live-word boundary while a child frame is active at _slabOffset + _suspendedLiveWords * WordSize (-1 when not suspended).
    private int _suspendedLiveWords = -1;

    internal byte[]? CachedDataStack => _ownedDataStack;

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
        Type vmType = virtualMachine.GetType();
        if (vmType == typeof(EthereumVirtualMachine)
            || vmType == typeof(VirtualMachine)
            || vmType == typeof(VirtualMachine<TGasPolicy>))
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

        if (DataStack is not null || (_ownedDataStack is not null && (!_isCached || DataStackHead > 0)))
        {
            DataStack ??= _ownedDataStack;
            return;
        }

        if (_ownedDataStack is { } priorOwned)
        {
            _ownedDataStack = null;
            StackPool.ReturnStacks(priorOwned);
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
            if (DataStack is not null)
            {
                DetachSlabForExternalDataStack();
            }
            else if (slab.TryEnsureCommitted(_slabOffset + StackPool.StackLength))
            {
                return;
            }
            else
            {
                _stackSlab = null;
            }
        }

        if (DataStack is null)
        {
            _ = GetManagedDataStack();
        }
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DetachSlabForExternalDataStack()
    {
        // Preserve _slabOffset so child frames still start above any live ancestor words on the slab.
        _stackSlab = null;
        _isExecutingOnSlab = false;
        _suspendedLiveWords = -1;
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
                bool hasWidenedHead = DataStackHead > 0;
                if (liveBytes > 0 || hasWidenedHead)
                {
                    byte[] dataStack = _ownedDataStack ?? AllocateStacks();
                    if (liveBytes > 0)
                    {
                        slab.GetSlotSpan(offset, liveBytes).CopyTo(AsAligned32Memory(dataStack, liveBytes).Span);
                    }

                    if (suspended >= 0 || liveBytes == 0)
                    {
                        // Exceptional unwind while suspended or before slab commit: clear tail so former child words
                        // or stale pooled bytes cannot leak if DataStackHead was widened.
                        ZeroUnusedTail(dataStack, liveBytes);
                    }

                    _ownedDataStack = dataStack;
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

    internal static partial void ReturnCachedStacks(VmState<TGasPolicy>?[] frameCache)
    {
        foreach (VmState<TGasPolicy>? frame in frameCache)
        {
            if (frame is { IsReleased: true })
            {
                byte[]? ownedDataStack = frame._ownedDataStack;
                frame._ownedDataStack = null;
                frame.DataStack = null;
                if (ownedDataStack is not null)
                {
                    StackPool.ReturnStacksShared(ownedDataStack);
                }
            }
        }
    }

    partial void DetachStackSlab()
    {
        _discardStackOnCompletion = false;
        DetachFromSlab();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void DisposeDataStack()
    {
        if (!_isCached && _ownedDataStack is { } ownedDataStack)
        {
            // Only return arrays rented by this frame from StackPool (never caller-supplied DataStack arrays).
            StackPool.ReturnStacks(ownedDataStack);
            _ownedDataStack = null;
        }

        // Always clear public DataStack on disposal: cached frames keep their prior rental private in _ownedDataStack
        // until the next activation explicitly claims it (pooled path) or returns it to StackPool (slab path).
        DataStack = null;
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

        return ref GetPooledStackRef();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref byte GetPooledStackRef() => ref As32AlignedRef(GetManagedDataStack());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial byte[] GetManagedDataStack(int requiredBytes)
    {
        byte[]? dataStack = DataStack;
        if (dataStack is null)
        {
            dataStack = _ownedDataStack ??= AllocateStacks();
            DataStack = dataStack;
        }
        else if (!ReferenceEquals(dataStack, _ownedDataStack))
        {
            ValidateExternalDataStack(dataStack, requiredBytes);
        }

        return dataStack;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ValidateExternalDataStack(byte[] externalStack, int requiredBytes)
    {
        nuint offset = GetAlignmentOffset32(externalStack);
        if ((nuint)externalStack.Length < offset + (nuint)requiredBytes)
        {
            ThrowShortDataStack();
        }
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowShortDataStack() =>
        throw new ArgumentOutOfRangeException(nameof(DataStack), "DataStack does not have sufficient capacity for an aligned EVM stack.");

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

        if (DataStack is not null)
        {
            DetachSlabForExternalDataStack();
            return null;
        }

        int offset = _slabOffset;
        int suspended = _suspendedLiveWords;
        int liveWords = suspended >= 0
            ? suspended
            : Math.Clamp(Math.Max(DataStackHead, _faultLiveWords), 0, EvmStack.MaxStackSize + EvmStack.RegisterLength);
        int liveBytes = Math.Min(liveWords * EvmStack.WordSize, Math.Max(0, slab.CommittedBytes - offset));
        return MaterializeActiveSlabToManaged(slab, offset, liveBytes);
    }

    private byte[] MaterializeActiveSlabToManaged(StackSlab slab, int offset, int liveBytes)
    {
        byte[] dataStack = _ownedDataStack ?? AllocateStacks();
        if (liveBytes > 0)
        {
            slab.GetSlotSpan(offset, liveBytes).CopyTo(AsAligned32Memory(dataStack, liveBytes).Span);
        }

        ZeroUnusedTail(dataStack, liveBytes);
        _ownedDataStack = dataStack;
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
            if (DataStack is not null)
            {
                DetachSlabForExternalDataStack();
                return ref GetPooledStackRef();
            }

            int offset = _slabOffset;
            if (slab.TryEnsureCommitted(offset + StackPool.StackLength))
            {
                _isExecutingOnSlab = true;
                return ref slab.GetSlotRef(offset);
            }

            DetachOnCommitFailure();
        }

        return ref GetPooledStackRef();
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
            if (DataStack is not null)
            {
                DetachSlabForExternalDataStack();
                return ref GetPooledStackRef();
            }

            int offset = _slabOffset;
            if (slab.TryEnsureCommitted(offset + StackPool.StackLength))
            {
                if (suspended >= 0 && DataStackHead > suspended)
                {
                    ClearWidenedSlabSlots(slab, offset, suspended);
                }

                _isExecutingOnSlab = true;
                return ref slab.GetSlotRef(offset);
            }

            ref byte fallbackRef = ref FallbackRestoredSlabToManaged(slab, offset, suspended);
            if (!Unsafe.IsNullRef(ref fallbackRef))
            {
                return ref fallbackRef;
            }
        }

        return ref GetPooledStackRef();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ClearWidenedSlabSlots(StackSlab slab, int offset, int suspended)
    {
        // Zero any newly admitted slots above the frozen suspension boundary so former child words
        // cannot leak into the resumed parent's operands.
        int widenedWords = Math.Min(DataStackHead, EvmStack.MaxStackSize + EvmStack.RegisterLength);
        slab.ClearSlotRange(offset + (suspended * EvmStack.WordSize), (widenedWords - suspended) * EvmStack.WordSize);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ref byte FallbackRestoredSlabToManaged(StackSlab slab, int offset, int suspended)
    {
        if (suspended > 0 || (suspended == 0 && DataStackHead > 0))
        {
            int liveBytes = Math.Min(suspended * EvmStack.WordSize, Math.Max(0, slab.CommittedBytes - offset));
            byte[] dataStack = _ownedDataStack ?? AllocateStacks();
            if (liveBytes > 0)
            {
                slab.GetSlotSpan(offset, liveBytes).CopyTo(AsAligned32Memory(dataStack, liveBytes).Span);
            }

            ZeroUnusedTail(dataStack, liveBytes);
            _ownedDataStack = dataStack;
            DataStack = dataStack;
            _stackSlab = null;
            return ref As32AlignedRef(dataStack);
        }

        _stackSlab = null;
        return ref Unsafe.NullRef<byte>();
    }
}
