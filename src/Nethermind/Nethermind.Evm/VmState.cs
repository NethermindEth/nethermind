// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;

namespace Nethermind.Evm;

/// <summary>
/// State for EVM Calls
/// </summary>
[DebuggerDisplay("{ExecutionType} to {Env.ExecutingAccount}, G {GasAvailable} R {Refund} PC {ProgramCounter} OUT {OutputDestination}:{OutputLength}")]
public partial class VmState<TGasPolicy> : IDisposable
    where TGasPolicy : struct, IGasPolicy<TGasPolicy>
{
    /// <summary>Managed operand stack backing array, or <see langword="null"/> while uninitialized or backed by a per-thread native stack slab.</summary>
    /// <remarks>
    /// Untraced stock-VM frames execute directly on the thread's native <c>StackSlab</c> without renting a pooled array,
    /// leaving this field <see langword="null"/> during dispatch; callers inspecting stack words should use
    /// <see cref="MemoryStacks"/> or <see cref="InitializeStacks(ReadOnlySpan{byte}, out EvmStack)"/>. Non-ephemeral top-level frames materialize live
    /// operands into this field before <c>ExecuteTransaction</c> returns.
    /// </remarks>
    public byte[]? DataStack;
    // Tracks the StackPool-rented array owned by this frame so caller-supplied DataStack arrays are never returned to StackPool,
    // and keeps a cached child's prior rental private between activations until claimed or returned on slab attachment.
    private byte[]? _ownedDataStack;

    internal byte[]? CachedDataStack => _ownedDataStack;
    public TGasPolicy Gas;
    public long InitialStateGasUsed;
    // State-gas refund already made spendable in this frame while its accounting correction
    // still has to reach the ancestor frame that originally paid the state gas.
    public long StateGasRefundAdvanced;
    /// <summary>
    /// EIP-8141 approval/outstanding-charge/receipt journal position at this call frame's entry; the
    /// same boundary that restores world state on revert/halt restores the journal to here.
    /// </summary>
    public int FrameJournalCheckpoint;
    internal long OutputDestination { get; private set; } // TODO: move to CallEnv
    internal long OutputLength { get; private set; } // TODO: move to CallEnv
    public long Refund { get; set; }
    public int DataStackHead;
    public ExecutionType ExecutionType { get; private set; } // TODO: move to CallEnv
    public int ProgramCounter { get; set; }
    public bool IsTopLevel { get; private set; } // TODO: move to CallEnv
    private bool _canRestore;
    public bool IsStatic { get; private set; } // TODO: move to CallEnv
    public bool IsContinuation { get; set; } // TODO: move to CallEnv
    public bool IsCreateOnPreExistingAccount { get; private set; } // TODO: move to CallEnv
    public bool IsCreateStateGasCharged { get; private set; } // TODO: move to CallEnv

    /// <summary>
    /// EIP-8037: the parent <c>*CALL</c> charged NEW_ACCOUNT state gas up-front for this (dead)
    /// recipient; on this frame's error/revert no account is created, so the parent refunds it.
    /// </summary>
    public bool NewAccountCharged { get; private set; } // TODO: move to CallEnv

    /// <summary>
    /// EIP-8360: the executing account is a <c>TCREATE</c> account, so storage opcodes act on transient storage
    /// and <c>CREATE2</c> halts. Also true for code it runs through <c>DELEGATECALL</c> or <c>CALLCODE</c>.
    /// </summary>
    /// <remarks>Set on frame entry only under specs that enable EIP-8360; handlers for other specs never read it.</remarks>
    public bool IsTransientCreateContext { get; internal set; } // TODO: move to CallEnv

    // EIP-7979 return addresses: allocated on the first CALLSUB, then kept with the pooled state.
    private int[]? _returnStack;
    private int _returnStackHead;

    private bool _isDisposed = true;

    /// <summary>
    /// Owned by a <see cref="VirtualMachine{TGasPolicy}"/> call-frame cache slot: disposal keeps the data stack
    /// attached and never hands the frame to the pool.
    /// </summary>
    private bool _isCached;

    /// <summary>
    /// Not rented, or <see cref="Dispose"/> has run to the end: it marks the frame released as its last step, after
    /// every call that can throw. <see cref="_isDisposed"/> cannot tell this apart from a disposal that threw
    /// midway, with memory not reset, because <see cref="Dispose"/> sets it first as its re-entrancy guard.
    /// </summary>
    private bool IsReleased { get; set; } = true;

    private EvmPooledMemory _memory;
    private readonly EvmFrameMemory _inlineMemory = new();
    private ExecutionEnvironment? _env;
    private StackAccessTracker _accessTracker;
    private Snapshot _snapshot;
    public VmState() => _memory = new(_inlineMemory, isFresh: true);

    /// <summary>
    /// Rent a top level <see cref="VmState{TGasPolicy}"/>.
    /// </summary>
    public static VmState<TGasPolicy> RentTopLevel(
        TGasPolicy gas,
        ExecutionType executionType,
        ExecutionEnvironment env,
        in StackAccessTracker accessedItems,
        in Snapshot snapshot,
        bool isStatic = false)
    {
        VmState<TGasPolicy> state = Rent();
        state.Initialize(
            gas,
            outputDestination: 0L,
            outputLength: 0L,
            executionType: executionType,
            isTopLevel: true,
            isStatic: isStatic,
            isCreateOnPreExistingAccount: false,
            isCreateStateGasCharged: false,
            newAccountCharged: false,
            env: env,
            stateForAccessLists: accessedItems,
            snapshot: snapshot);
        return state;
    }

    /// <summary>
    /// Constructor for a frame <see cref="VmState{TGasPolicy}"/> beneath top level.
    /// </summary>
    public static VmState<TGasPolicy> RentFrame(
        TGasPolicy gas,
        long outputDestination,
        long outputLength,
        ExecutionType executionType,
        bool isStatic,
        bool isCreateOnPreExistingAccount,
        ExecutionEnvironment env,
        in StackAccessTracker stateForAccessLists,
        in Snapshot snapshot,
        bool isTopLevel = false,
        bool newAccountCharged = false,
        bool isCreateStateGasCharged = false,
        int frameJournalCheckpoint = 0)
    {
        VmState<TGasPolicy> state = Rent();
        state.Initialize(
            gas,
            outputDestination,
            outputLength,
            executionType,
            isTopLevel: isTopLevel,
            isStatic: isStatic,
            isCreateOnPreExistingAccount: isCreateOnPreExistingAccount,
            isCreateStateGasCharged: isCreateStateGasCharged,
            newAccountCharged: newAccountCharged,
            env: env,
            stateForAccessLists: stateForAccessLists,
            snapshot: snapshot,
            frameJournalCheckpoint: frameJournalCheckpoint);
        return state;
    }

    /// <summary>
    /// Rents a child frame from <paramref name="frameCache"/>, indexed by the call depth of <paramref name="env"/>,
    /// falling back to the pool beyond its length. A cached frame keeps its data stack across uses.
    /// </summary>
    /// <remarks>
    /// Child frames nest strictly, so the frame at a given depth has been disposed by the time its parent opens
    /// the next one. A slot is still reused only once its frame is released (<see cref="IsReleased"/>): a frame
    /// still in use - one staged by CALL or CREATE and then orphaned by an exception before it was entered - or one
    /// whose disposal threw before it finished is abandoned to the GC and replaced, so a live or half-reset frame
    /// is never handed out.
    /// </remarks>
    internal static VmState<TGasPolicy> RentFrame(
        VmState<TGasPolicy>?[] frameCache,
        TGasPolicy gas,
        long outputDestination,
        long outputLength,
        ExecutionType executionType,
        bool isStatic,
        bool isCreateOnPreExistingAccount,
        ExecutionEnvironment env,
        in StackAccessTracker stateForAccessLists,
        in Snapshot snapshot,
        bool newAccountCharged = false,
        bool isCreateStateGasCharged = false,
        int frameJournalCheckpoint = 0)
    {
        int depth = env.CallDepth;
        VmState<TGasPolicy> state = (uint)depth < (uint)frameCache.Length && frameCache[depth] is { IsReleased: true } cached
            ? cached
            : RentUncached(frameCache, depth);
        state.Initialize(
            gas,
            outputDestination,
            outputLength,
            executionType,
            isTopLevel: false,
            isStatic: isStatic,
            isCreateOnPreExistingAccount: isCreateOnPreExistingAccount,
            isCreateStateGasCharged: isCreateStateGasCharged,
            newAccountCharged: newAccountCharged,
            env: env,
            stateForAccessLists: stateForAccessLists,
            snapshot: snapshot,
            frameJournalCheckpoint: frameJournalCheckpoint);
        return state;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static VmState<TGasPolicy> RentUncached(VmState<TGasPolicy>?[] frameCache, int depth)
    {
        if ((uint)depth >= (uint)frameCache.Length)
        {
            return Rent();
        }

        VmState<TGasPolicy> state = new() { _isCached = true };
        frameCache[depth] = state;
        return state;
    }

    /// <summary>Empties the slots of <paramref name="frameCache"/> whose frame is not released, without disposing it.</summary>
    internal static void ForgetUnreleased(VmState<TGasPolicy>?[] frameCache)
    {
        for (int depth = 0; depth < frameCache.Length; depth++)
        {
            if (frameCache[depth] is { IsReleased: false })
            {
                frameCache[depth] = null;
            }
        }
    }

    /// <summary>
    /// Hands the data stacks of the released frames in <paramref name="frameCache"/> to the shared tier of the stack
    /// pool. A frame that is not released keeps its stack and goes to the GC with it.
    /// </summary>
    internal static void ReturnCachedStacks(VmState<TGasPolicy>?[] frameCache)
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

    private static VmState<TGasPolicy> Rent()
    {
        if (_statePool.TryDequeue(out VmState<TGasPolicy>? state)) return state;
        return new VmState<TGasPolicy>();
    }

    [SkipLocalsInit]
    private void Initialize(
        TGasPolicy gas,
        long outputDestination,
        long outputLength,
        ExecutionType executionType,
        bool isTopLevel,
        bool isStatic,
        bool isCreateOnPreExistingAccount,
        bool isCreateStateGasCharged,
        bool newAccountCharged,
        ExecutionEnvironment env,
        in StackAccessTracker stateForAccessLists,
        in Snapshot snapshot,
        int frameJournalCheckpoint = 0)
    {
        if (!ExecutionEnvironment.KeepsCachedReferences || !ReferenceEquals(_env, env)) _env = env;
        IsReleased = false;
        _snapshot = snapshot;
        _accessTracker.ShareStateWith(in stateForAccessLists);
        ResetMemoryFromPriorTransaction();
        if (executionType.IsAnyCreate())
        {
            _accessTracker.WasCreated(env.ExecutingAccount);
        }
        _accessTracker.TakeSnapshot();
        Debug.Assert(StateGasRefundAdvanced == 0, "Pooled VmState returned with uncleared StateGasRefundAdvanced.");
        Gas = gas;
        InitialStateGasUsed = TGasPolicy.GetStateGasUsed(in gas);
        StateGasRefundAdvanced = 0;
        FrameJournalCheckpoint = frameJournalCheckpoint;
        OutputDestination = outputDestination;
        OutputLength = outputLength;
        Refund = 0;
        DataStackHead = 0;
        _returnStackHead = 0;
        ProgramCounter = 0;
        ExecutionType = executionType;
        IsTopLevel = isTopLevel;
        _canRestore = !isTopLevel;
        IsStatic = isStatic;
        IsContinuation = false;
        IsCreateOnPreExistingAccount = isCreateOnPreExistingAccount;
        IsCreateStateGasCharged = isCreateStateGasCharged;
        NewAccountCharged = newAccountCharged;

        if (!_isDisposed)
        {
            ThrowIsInUse();
        }
        _isDisposed = false;

        PooledObjectLeakDetector.OnRent(this, nameof(VmState<>));
        [DoesNotReturn, StackTraceHidden]
        static void ThrowIsInUse() => throw new InvalidOperationException("Already in use");
    }

    /// <summary>Drops the memory a frame kept from its previous transaction; only the guest needs to.</summary>
    partial void ResetMemoryFromPriorTransaction();

    public Address From => ExecutionType switch
    {
        ExecutionType.STATICCALL or ExecutionType.CALL or ExecutionType.CALLCODE or ExecutionType.CREATE
            or ExecutionType.CREATE2 or ExecutionType.TCREATE or ExecutionType.TRANSACTION => Env.Caller,
        ExecutionType.DELEGATECALL => Env.ExecutingAccount,
        _ => throw new ArgumentOutOfRangeException(),
    };

    public Address To => Env.CodeSource ?? Env.ExecutingAccount;
    public bool IsPrecompile => Env.CodeInfo?.IsPrecompile ?? false;

    public ref readonly StackAccessTracker AccessTracker => ref _accessTracker;
    public ExecutionEnvironment Env => _env!;
    public ref EvmPooledMemory Memory => ref _memory;
    public ref readonly Snapshot Snapshot => ref _snapshot;

    /// <summary>Moves this frame's access-journal rollback boundary past synthetic call preloads.</summary>
    /// <remarks>
    /// Call only before child execution and before adding logs or destruction entries. A rejected synthetic
    /// call then retains its preloaded accounts, while an enclosing frame's rollback still drops them.
    /// Does not move the world-state snapshot.
    /// </remarks>
    public void TakeAccessSnapshot() => _accessTracker.TakeSnapshot();

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }
        _isDisposed = true;
        DetachStackSlab();
        PooledObjectLeakDetector.OnReturn(this);

        if (!_isCached && _ownedDataStack is { } ownedDataStack)
        {
            // Only return arrays rented by this frame from StackPool (never caller-supplied DataStack arrays).
            StackPool.ReturnStacks(ownedDataStack);
            _ownedDataStack = null;
        }

        // Always clear public DataStack on disposal: cached frames keep their prior rental private in _ownedDataStack
        // until the next activation explicitly claims it (pooled path) or returns it to StackPool (slab path).
        DataStack = null;

        if (_canRestore)
        {
            // if we didn't commit and we are not top level, then we need to restore and drop the changes done in this call
            _accessTracker.Restore();
        }
        _memory.Dispose();
        if (!IsTopLevel) _env?.Dispose();
        _snapshot = default;
        StateGasRefundAdvanced = 0;
        if (!_isCached || !ExecutionEnvironment.KeepsCachedReferences)
        {
            _accessTracker = default;
            _env = null;
        }

        // Last, after everything that can throw: this is what releases a cached frame for reuse (IsReleased).
        IsReleased = true;

        if (!_isCached) _statePool.Enqueue(this);
    }

    /// <summary>Builds the frame's EVM stack over <paramref name="codeSpan"/>, backed by frame-owned storage.</summary>
    /// <remarks>
    /// If this frame is attached to a thread stack slab, calls outside active slab dispatch (such as suspended parent
    /// frames, fault/cancellation filters, or completed non-ephemeral frames) materialize live words into a pooled
    /// <see cref="DataStack"/> array so edits write through. Calls during active untraced slab dispatch, or from a
    /// non-owning thread while slab-backed, throw <see cref="InvalidOperationException"/>.
    /// </remarks>
    /// <param name="codeSpan">
    /// Must be <c>Env.CodeInfo.ExecutionCodeSpan</c>: untraced dispatch reads past the end of the code into the
    /// padding that follows it, which a span of any other buffer does not carry.
    /// </param>
    /// <param name="stack">The stack of this frame.</param>
    public void InitializeStacks(ReadOnlySpan<byte> codeSpan, out EvmStack stack)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ref byte dataStack = ref TryGetPublicStackRef();
        if (Unsafe.IsNullRef(ref dataStack))
        {
            dataStack = ref GetPooledStackRef();
        }

        stack = new(DataStackHead, ref dataStack, codeSpan, Env.CodeInfo);
        stack.HoistInputData(Env.InputData.Span);
    }

    /// <inheritdoc cref="InitializeStacks(ReadOnlySpan{byte}, out EvmStack)"/>
    /// <param name="txTracer">The tracer the stack reports pushes to, or <c>null</c> when no tracer observes them.</param>
    public void InitializeStacks(ITxTracer? txTracer, ReadOnlySpan<byte> codeSpan, out EvmStack stack)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ref byte dataStack = ref TryGetPublicStackRef();
        if (Unsafe.IsNullRef(ref dataStack))
        {
            dataStack = ref GetPooledStackRef();
        }

        stack = new(DataStackHead, txTracer, ref dataStack, codeSpan, Env.CodeInfo);
        stack.HoistInputData(Env.InputData.Span);
    }

    /// <summary>
    /// Builds the frame's EVM stack for synchronous VM dispatch, using the active thread stack slab when attached.
    /// </summary>
    internal void InitializeExecutionStacks<TTracingInst>(ITxTracer? txTracer, ReadOnlySpan<byte> codeSpan, out EvmStack stack)
        where TTracingInst : struct, IFlag
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ref byte dataStack = ref TryGetSlabStackRef();
        if (Unsafe.IsNullRef(ref dataStack))
        {
            dataStack = ref GetPooledStackRef();
        }

        stack = TTracingInst.IsActive
            ? new(DataStackHead, txTracer, ref dataStack, codeSpan, Env.CodeInfo)
            : new(DataStackHead, ref dataStack, codeSpan, Env.CodeInfo);
        stack.HoistInputData(Env.InputData.Span);
    }

    /// <summary>Rebuilds a resumed frame's EVM stack over <paramref name="codeSpan"/>.</summary>
    /// <inheritdoc cref="InitializeStacks(ITxTracer, ReadOnlySpan{byte}, out EvmStack)" path="/param"/>
    internal void RestoreStack<TTracingInst>(ITxTracer? txTracer, ReadOnlySpan<byte> codeSpan, out EvmStack stack)
        where TTracingInst : struct, IFlag
    {
        Debug.Assert(IsContinuation && !_isDisposed,
            "A resumed frame retains its initialized stack until disposal.");
        ref byte dataStack = ref TryGetRestoredSlabStackRef();
        if (Unsafe.IsNullRef(ref dataStack))
        {
            dataStack = ref GetPooledStackRef();
        }

        stack = TTracingInst.IsActive
            ? new(DataStackHead, txTracer, ref dataStack, codeSpan, Env.CodeInfo)
            : new(DataStackHead, ref dataStack, codeSpan, Env.CodeInfo);
        stack.HoistInputData(Env.InputData.Span);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref byte GetPooledStackRef() => ref As32AlignedRef(GetManagedDataStack());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte[] GetManagedDataStack(int requiredBytes = StackPool.StackLength)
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

    partial void DetachStackSlab();

    partial void AssertNotSlabBacked();

    internal partial void MarkTopLevelStackEphemeral(IVirtualMachine<TGasPolicy> virtualMachine);

    internal partial void EndExecutionOnSlab();

    internal partial void EndFailureOnSlab(int stackHead);

    private partial ref byte TryGetPublicStackRef();

    private partial bool TryGetPublicSlabMemory(int count, out Memory<byte> memory);

    private partial ref byte TryGetSlabStackRef();

    private partial ref byte TryGetRestoredSlabStackRef();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] AllocateStacks() => StackPool.RentStacks();

    private static ref byte As32AlignedRef(byte[] array)
    {
        nuint offset = GetAlignmentOffset32(array);
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(array), offset);
    }

    /// <summary>Returns a writable view over the first <paramref name="count"/> stack words.</summary>
    /// <remarks>
    /// Managed-backed frames and slab-backed frames outside active dispatch return a writable view over
    /// <see cref="DataStack"/> (materializing a slab-backed frame into its own pooled array if needed). Calls during
    /// active untraced slab dispatch, or from a non-owning thread while slab-backed, throw
    /// <see cref="InvalidOperationException"/>.
    /// </remarks>
    public Memory<byte> MemoryStacks(int count)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, EvmStack.MaxStackSize + EvmStack.RegisterLength);
        if (count == 0)
        {
            return Memory<byte>.Empty;
        }

        if (TryGetPublicSlabMemory(count, out Memory<byte> slabMemory))
        {
            return slabMemory;
        }

        int byteLength = count * EvmStack.WordSize;
        byte[] dataStack = GetManagedDataStack(byteLength);
        return AsAligned32Memory(dataStack, size: byteLength);
    }

    /// <summary>
    /// Returns a transient stack view for synchronous instruction tracing over the frame's managed
    /// <see cref="DataStack"/> without copying.
    /// </summary>
    internal Memory<byte> GetTracingStackMemory(int count)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, EvmStack.MaxStackSize + EvmStack.RegisterLength);
        if (count == 0)
        {
            return Memory<byte>.Empty;
        }

        AssertNotSlabBacked();
        int byteLength = count * EvmStack.WordSize;
        byte[] dataStack = GetManagedDataStack(byteLength);
        return AsAligned32Memory(dataStack, size: byteLength);
    }

    private static Memory<byte> AsAligned32Memory(byte[] array, int size)
    {
        nuint offset = GetAlignmentOffset32(array);
        return array.AsMemory((int)(uint)offset, size);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private unsafe static nuint GetAlignmentOffset32(byte[] array)
    {
        // The input array should be pinned and we are just using the Pointer to
        // calculate alignment, not using data so not creating memory hole.
        Debug.Assert(array is not null);
        nint addr = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));
        return (nuint)((-addr) & 31);
    }

    /// <summary>Pushes an EIP-7979 return address onto this frame's return stack.</summary>
    /// <returns><c>false</c> when the return stack already holds <see cref="EvmStack.ReturnStackLimit"/> addresses.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryPushReturnAddress(int address)
    {
        int head = _returnStackHead;
        if (head >= EvmStack.ReturnStackLimit) return false;
        int[] returnStack = _returnStack ??= new int[EvmStack.ReturnStackLimit];
        returnStack[head] = address;
        _returnStackHead = head + 1;
        return true;
    }

    /// <summary>Pops the most recent EIP-7979 return address off this frame's return stack.</summary>
    /// <returns><c>false</c> when the return stack is empty.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryPopReturnAddress(out int address)
    {
        int head = _returnStackHead - 1;
        if (head < 0)
        {
            address = 0;
            return false;
        }

        address = _returnStack![head];
        _returnStackHead = head;
        return true;
    }

    public void CommitToParent(VmState<TGasPolicy> parentState)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        // `checked` traps a buggy refund propagation that would otherwise wrap silently.
        parentState.Refund = checked(parentState.Refund + Refund);
        _canRestore = false; // we can't restore if we committed
    }
}
