// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.Evm.State;

using static Nethermind.Evm.VirtualMachineStatics;

[assembly: InternalsVisibleTo("Nethermind.Evm.Test")]
[assembly: InternalsVisibleTo("Nethermind.Evm.Precompiles")]
[assembly: InternalsVisibleTo("Nethermind.Evm.Benchmark")]
[assembly: InternalsVisibleTo("Nethermind.Blockchain")]
namespace Nethermind.Evm;

using Int256;

[method: Experimental("NMEVM0001")]
public sealed class EthereumVirtualMachine(
    IBlockhashProvider? blockHashProvider,
    ISpecProvider? specProvider,
    ILogManager? logManager,
    FrameCodeRunner<EthereumGasPolicy>? frameCodeRunner = null,
    StorageReadCallRegistry? storageReadCallRegistry = null
) : VirtualMachine<EthereumGasPolicy>(blockHashProvider, specProvider, logManager, frameCodeRunner, storageReadCallRegistry), IVirtualMachine
{
    /// <summary>Constructs a machine with a frame code runner and no storage-read registrations.</summary>
    public EthereumVirtualMachine(
        IBlockhashProvider? blockHashProvider,
        ISpecProvider? specProvider,
        ILogManager? logManager,
        FrameCodeRunner<EthereumGasPolicy>? frameCodeRunner)
        : this(blockHashProvider, specProvider, logManager, frameCodeRunner, null)
    {
    }

    /// <summary>A machine without a frame code runner.</summary>
    public EthereumVirtualMachine(IBlockhashProvider? blockHashProvider, ISpecProvider? specProvider, ILogManager? logManager)
        : this(blockHashProvider, specProvider, logManager, null, null)
    {
    }
}

/// <summary>
/// Static fields shared across all VirtualMachine generic instantiations.
/// Moved out of the generic class to avoid duplication per type parameter.
/// </summary>
public static class VirtualMachineStatics
{
    public const int MaxCallDepth = 1024;

    /// <summary>Smallest buffer the VM keeps for an ID precompile output.</summary>
    public const int MinPrecompileScratch = 4 * 1024;

    /// <summary>Largest ID precompile output the VM keeps its own buffer for; a longer one comes from the pool.</summary>
    /// <remarks>Below the 85,000-byte large object heap threshold, because this is what every VM holds between
    /// transactions and VMs are themselves pooled — the block cache pre-warmer and the block access list manager
    /// each keep a scope per core — so it is multiplied by tens on a node. Sizes above it are rare enough to be
    /// worth a pool round-trip and too large to hold that many times over.</remarks>
    public const int MaxRetainedPrecompileScratch = 64 * 1024;

    /// <summary>Deepest child call frame a VM keeps for reuse; deeper frames and the top-level frame use the pools.</summary>
    /// <remarks>On host builds, stock-VM transactions without mid-dispatch tracing or hooks (including untraced,
    /// receipt-only, and <see cref="Tracing.CancellationTxTracer"/> runs) keep operand stacks on the executing
    /// thread's lazily committed <c>StackSlab</c>, so a kept frame holds only its 1 KiB inline memory and its
    /// environment. On <see cref="StackPool"/> fallback paths (mid-dispatch tracing, custom cancelable tracers, opcode
    /// hooks, frame code runners, custom-<c>IGasPolicy</c>, or non-stock-VM transactions, and when the slab is
    /// unavailable or re-entered), a kept frame still retains its pinned 32 KiB data stack (about 34 KiB in all, or
    /// ~550 KiB across 16 frames) until a subsequent slab attach or VM disposal returns those stacks to the shared
    /// pool.</remarks>
    internal const int MaxCachedFrameDepth = 16;

    public static readonly UInt256 P255Int = new(0, 0, 0, 9223372036854775808); // 2^255
    public static ref readonly UInt256 P255 => ref P255Int;
    public static readonly UInt256 BigInt256 = 256;
    public static readonly UInt256 BigInt32 = 32;

    public static readonly byte[] BytesZero = [0];

    public static readonly byte[] BytesZero32 =
    {
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0
    };

    public static readonly byte[] BytesMax32 =
    {
        255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255
    };

    public static PrecompileExecutionFailureException PrecompileExecutionFailureException => field ??= new();
    public static OutOfGasException PrecompileOutOfGasException => field ??= new();
    internal static readonly Address Ripemd160Address = PrecompiledAddresses.Ripemd160;
    internal const string EcRecoverPrecompileName = "ECREC";

    /// <summary>
    /// Restores the RIPEMD-160 empty-account touch after a world-state snapshot rollback.
    /// </summary>
    /// <remarks>
    /// The historical <see href="https://eips.ethereum.org/EIPS/eip-161">EIP-161</see> exception keeps
    /// this touch alive for the rest of the transaction, matching Geth's non-revertible dirty marker.
    /// </remarks>
    internal static void RestoreRipemdTouch(IWorldState worldState, IReleaseSpec spec, bool shouldRestore)
    {
        if (shouldRestore && worldState.AccountExists(Ripemd160Address))
        {
            worldState.AddToBalance(Ripemd160Address, UInt256.Zero, spec);
        }
    }

    [DoesNotReturn]
    internal static void ThrowOperationCanceledException() => throw new OperationCanceledException("Cancellation Requested");

    /// <summary>Finds the exception, if any, saying that a native library is missing, built for another platform or lacks an export.</summary>
    /// <remarks>Searches the <see cref="Exception.InnerException"/> chain from the outside in and returns the first match.
    /// Such a failure says nothing about the input of the call that met it, so it must not become a failed precompile call.</remarks>
    public static Exception? FindNativeLoadFailure(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
                return exception;
        }

        return null;
    }
}

/// <summary>Retains nested return scratch and tracks the logical length of the currently staged output.</summary>
internal struct ReturnDataScratch
{
    private byte[] _retained;
    private byte[]? _staged;
    private int _stagedLength;

    public ReturnDataScratch() => _retained = [];

    internal int RetainedLength => _retained.Length;

    /// <param name="laidOut">Whether <paramref name="returnData"/> is swizzled memory, which this then copies out in natural order.</param>
    internal byte[] Stage(ReadOnlySpan<byte> returnData, bool allowReuse, bool laidOut = false)
    {
        _stagedLength = returnData.Length;

        byte[] output;
        if (returnData.IsEmpty)
        {
            output = Array.Empty<byte>();
        }
        else if (allowReuse)
        {
            byte[] scratch = _retained;
            if (scratch.Length < returnData.Length)
            {
                int size = (int)BitOperations.RoundUpToPowerOf2((uint)returnData.Length);
                _retained = scratch = GC.AllocateUninitializedArray<byte>(size);
            }

            if (laidOut)
                SwizzledMemory.Read(ref MemoryMarshal.GetReference(returnData), scratch.AsSpan(0, returnData.Length));
            else
                Bytes.Copy(returnData, scratch);
            output = scratch;
        }
        else
        {
            output = laidOut ? SwizzledMemory.ToArray(ref MemoryMarshal.GetReference(returnData), returnData.Length) : returnData.ToArray();
        }

        _staged = output;
        return output;
    }

    internal void ResetStaged()
    {
        _staged = null;
        _stagedLength = 0;
    }

    internal int GetLength(byte[] output) => ReferenceEquals(output, _staged) ? _stagedLength : output.Length;
}

[method: Experimental("NMEVM0001")]
public partial class VirtualMachine<TGasPolicy>(
    IBlockhashProvider? blockHashProvider,
    ISpecProvider? specProvider,
    ILogManager? logManager,
    FrameCodeRunner<TGasPolicy>? frameCodeRunner = null,
    StorageReadCallRegistry? storageReadCallRegistry = null) : IVirtualMachine<TGasPolicy>, IDisposable
    where TGasPolicy : struct, IGasPolicy<TGasPolicy>
{
    /// <summary>Constructs a machine with a frame code runner and no storage-read registrations.</summary>
    public VirtualMachine(
        IBlockhashProvider? blockHashProvider,
        ISpecProvider? specProvider,
        ILogManager? logManager,
        FrameCodeRunner<TGasPolicy>? frameCodeRunner)
        : this(blockHashProvider, specProvider, logManager, frameCodeRunner, null)
    {
    }

    /// <summary>A machine without a frame code runner.</summary>
    public VirtualMachine(IBlockhashProvider? blockHashProvider, ISpecProvider? specProvider, ILogManager? logManager)
        : this(blockHashProvider, specProvider, logManager, null, null)
    {
    }

    /// <summary>Offered every frame the machine runs without an instruction tracer, when set; see <see cref="FrameCodeRunner{TGasPolicy}"/>.</summary>
    private readonly FrameCodeRunner<TGasPolicy>? _frameCodeRunner = frameCodeRunner;
    private readonly StorageReadCallRegistry? _storageReadCalls = storageReadCallRegistry;

    /// <summary>Storage-read registrations scoped to this machine; absent for machines that do not opt into the shortcut.</summary>
    internal StorageReadCallRegistry? StorageReadCalls => _storageReadCalls;

    /// <summary>Whether this machine offers frames to a runner; the storage-read shortcut must not bypass those offers.</summary>
    internal bool HasFrameCodeRunner => _frameCodeRunner is not null;

    private readonly UInt256 _chainId = (specProvider ?? throw new ArgumentNullException(nameof(specProvider))).ChainId;

    private readonly IBlockhashProvider _blockHashProvider = blockHashProvider ?? throw new ArgumentNullException(nameof(blockHashProvider));
    protected readonly ISpecProvider _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
    protected readonly ILogger _logger = logManager?.GetClassLogger<VirtualMachine>() ?? throw new ArgumentNullException(nameof(logManager));
    protected readonly VmStateStack<TGasPolicy> _stateStack = new(MaxCallDepth + 1);

    // Child frames and their environments by call depth (slot 0, the top level, stays empty). A VM runs one
    // transaction at a time and child frames nest strictly, so each slot is free again before its depth is
    // re-entered; this replaces the thread-static pool round-trip (VmState, environment and data stack) per frame.
    // Not readonly: Dispose swaps both for empty arrays.
    internal VmState<TGasPolicy>?[] FrameCache = new VmState<TGasPolicy>?[MaxCachedFrameDepth + 1];
    internal ExecutionEnvironment?[] EnvironmentCache = new ExecutionEnvironment?[MaxCachedFrameDepth + 1];

    // These execution-scoped fields are initialized before opcode dispatch; current state is cleared between executions.
    protected IWorldState _worldState = null!;
    private bool _shouldRestoreRipemdTouch;

    protected ITxTracer _txTracer = NullTxTracer.Instance;

    private ICodeInfoRepository _codeInfoRepository = null!;

    private ReadOnlyMemory<byte> _returnDataBuffer;
    private ReturnDataScratch _returnDataScratch = new();

    /// <summary>Scratch for the big-endian words <see cref="TraceStack"/> hands a tracer.</summary>
    /// <remarks>Reused across instructions, like the stack it mirrors; only a stack-tracing run allocates it.</remarks>
    private byte[] _tracedStackWords = [];
    private bool _isInstructionTraceActive;

    /// <summary>Scratch for ID and storage-read call output, and for precompile inputs converted from swizzled
    /// guest memory.</summary>
    /// <remarks>Only guaranteed until the next call that uses the scratch. That is safe because
    /// <see cref="ReturnDataBuffer"/> is replaced by every call, and both paths refuse to run when an action or
    /// instruction tracer is attached, so nothing can retain the previous contents.</remarks>
    private byte[] _precompileScratch = [];

    /// <summary>Pooled scratch for a precompile buffer too large to hold on the VM between transactions.</summary>
    /// <remarks>Rented on first use and handed back when the transaction ends, so the buffer a single outsized
    /// call needs is borrowed for that transaction rather than kept for the life of this instance.</remarks>
    private byte[]? _pooledPrecompileScratch;

    /// <summary>Whether a pooled precompile scratch is currently borrowed. Always false between transactions.</summary>
    internal bool HoldsPooledPrecompileScratch => _pooledPrecompileScratch is not null;

    /// <summary>The retained (per-instance) precompile scratch length: the capacity that every caller of
    /// <see cref="RentPrecompileScratch"/> shares.</summary>
    internal int RetainedPrecompileScratchLength => _precompileScratch.Length;

    /// <summary>The retained nested RETURN/REVERT scratch length. Zero until that path runs.</summary>
    internal int RetainedReturnDataScratchLength => _returnDataScratch.RetainedLength;

    protected VmState<TGasPolicy> _currentState = null!;
    protected (Address? CreatedAddress, bool? Success) _previousCallResult;
    protected UInt256 _previousCallOutputDestination;
    protected ulong _previousCallOutputWindowLength;

    public ILogger Logger => _logger;
    public ICodeInfoRepository CodeInfoRepository => _codeInfoRepository;
    public IReleaseSpec Spec => _blockExecutionContext.Spec;
    public ITxTracer TxTracer => _txTracer;
    public IWorldState WorldState => _worldState;
    public ref readonly UInt256 ChainId => ref _chainId;
    public ref ReadOnlyMemory<byte> ReturnDataBuffer => ref _returnDataBuffer;

    /// <param name="laidOut">Whether <paramref name="returnData"/> is swizzled memory (see <see cref="EvmPooledMemory.LoadLaidOutSpanAfterGas"/>).</param>
    internal void StageReturnData(ReadOnlySpan<byte> returnData, bool isRevert, bool laidOut = false)
    {
        // Nested outputs are consumed before this buffer can be reused by a later child call, and a create's
        // output may become the deployed code. A top-level call output may reuse it only when the tracer reads no
        // transaction output: the substate is then consumed before this VM runs again.
        bool allowReuse = !returnData.IsEmpty
            && returnData.Length <= MaxRetainedReturnDataLength
            && (_currentState.IsTopLevel
                ? _tracerFlags.AllowsTopLevelReturnScratch && !_currentState.ExecutionType.IsAnyCreate()
                : _tracerFlags.AllowsReturnScratch
                    && (!_currentState.ExecutionType.IsAnyCreate() || IsUndeployableCreateOutput(returnData.Length, isRevert)));

        ReturnData = _returnDataScratch.Stage(returnData, allowReuse, laidOut);
    }

    /// <summary>Whether a create frame's output of <paramref name="length"/> bytes, reverted or returned, is never deployed, so nothing reads it once the frame returns.</summary>
    private partial bool IsUndeployableCreateOutput(int length, bool isRevert);

    public PoppedAddressCache AddressCache { get; } = new();
    public IBlockhashProvider BlockHashProvider => _blockHashProvider;
    protected VmStateStack<TGasPolicy> StateStack => _stateStack;
    // Tracer capabilities are fixed for one execution. IsCancelable also selects both the dispatch table
    // and its matching loop specialization; IsTracingImplicitStop avoids walking the tracer graph at frame exit,
    // and IsTracingOperationGasCost, IsTracingOperationStart and IsTracingOperationStateGas avoid walking it per traced
    // opcode, as IsTracingOperationRemainingStateGas does per traced opcode end and IsTracingActionStateGas and
    // IsTracingActionStateGasUsed do per traced action. _stackPushTracer,
    // null when no tracer observes stack pushes, saves resolving that for each frame's stack.
    private VmTracerFlags _tracerFlags;
    internal bool IsTracingActions => _tracerFlags.IsTracingActions;
    internal bool IsTracingRefunds => _tracerFlags.IsTracingRefunds;
    internal bool IsTracingAccess => _tracerFlags.IsTracingAccess;
    internal bool IsTracingOpLevelStorage => _tracerFlags.IsTracingOpLevelStorage;
    private bool IsTracingImplicitStop { get => DispatchFlags.Tracing(field); set; }
    internal bool IsTracingOperationGasCost { get => DispatchFlags.Tracing(field); private set; }
    internal bool IsTracingOperationStart { get => DispatchFlags.Tracing(field); private set; }
    private bool IsTracingOperationStateGas { get => DispatchFlags.Tracing(field); set; }
    private bool IsTracingActionStateGas { get => DispatchFlags.Tracing(field); set; }
    private bool IsTracingOperationRemainingStateGas { get => DispatchFlags.Tracing(field); set; }
    private bool IsTracingActionStateGasUsed { get => DispatchFlags.Tracing(field); set; }
    // Traced only: state gas the transaction charged its top-level frame before entering it, such as a creation's,
    // which the frame's InitialStateGasUsed precedes because it is also the frame's refund floor.
    private long _topLevelPreFrameStateGas;
    private ITxTracer? _stackPushTracer;

    private BlockExecutionContext _blockExecutionContext;
    public virtual void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
    {
        if (!ReferenceEquals(_blockExecutionContext.Spec, blockExecutionContext.Spec))
        {
            _executionHandlers = null;
            ResetSpecCaches();
        }
        _blockExecutionContext = blockExecutionContext;
        OnBlockExecutionContextSet();
    }

    /// <summary>Drops state cached for the previous block's spec.</summary>
    partial void ResetSpecCaches();

    /// <summary>Derives what the build keeps from the block context just set.</summary>
    partial void OnBlockExecutionContextSet();
    public ref readonly BlockExecutionContext BlockExecutionContext => ref _blockExecutionContext;

    /// <summary>The block context fields opcodes read since the caller last reset it.</summary>
    internal BlockContextReads BlockContextReads { get; set; }

    private TxExecutionContext _txExecutionContext;
    public ref readonly TxExecutionContext TxExecutionContext => ref _txExecutionContext;
    /// <summary>
    /// Transaction context
    /// </summary>
    public void SetTxExecutionContext(in TxExecutionContext txExecutionContext) => _txExecutionContext = txExecutionContext;

    /// <summary>Counts EIP-8279 block access list bytes; <see langword="false"/> means out of gas.</summary>
    /// <remarks>Always succeeds for a transaction that is not metered (system calls, frame transactions).</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMeterBalData(ulong bytes) => _txExecutionContext.BalDataMeter?.TryMeter(bytes) ?? true;

    /// <summary>Meters the address bytes the transaction's first access to <paramref name="address"/> adds.</summary>
    /// <returns><see langword="false"/> when metering the address runs out of gas.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMeterBalAddress(Address address) => _txExecutionContext.BalDataMeter?.TryMeterAddress(address) ?? true;

    /// <summary>Meters the key bytes the transaction's first access to <paramref name="storageCell"/> adds.</summary>
    /// <returns><see langword="false"/> when metering the key runs out of gas.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMeterBalStorageKey(in StorageCell storageCell) => _txExecutionContext.BalDataMeter?.TryMeterStorageKey(in storageCell) ?? true;

    public VmState<TGasPolicy> VmState { get => _currentState; protected set => _currentState = value; }
    public int OpCodeCount { get; set; }

    /// <summary>Adds <paramref name="count"/> opcodes to <see cref="OpCodeCount"/>, for a frame code runner reporting the opcodes it ran.</summary>
    [Experimental("NMEVM0001")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddOpCodes(int count) => OpCodeCount += count;
    internal ExecutionMetricsCounters MetricsCounters;

    /// <summary>
    /// Executes a transaction by iteratively processing call frames until a top-level call returns
    /// or a failure condition is reached. This method handles both precompiled contracts and regular
    /// EVM calls, along with proper state management, tracing, and error handling.
    /// </summary>
    /// <typeparam name="TTracingInst">
    /// The type of tracing instructions flag used to conditionally trace execution actions.
    /// </typeparam>
    /// <param name="vmState">The initial EVM state to begin transaction execution.</param>
    /// <param name="worldState">The current world state that may be modified during execution.</param>
    /// <param name="txTracer">An object used to record execution details and trace transaction actions.</param>
    /// <returns>
    /// A <see cref="TransactionSubstate"/> representing the final state of the transaction execution.
    /// </returns>
    /// <exception cref="EvmException">
    /// Thrown when an EVM-specific error occurs during execution.
    /// </exception>
    public virtual TransactionSubstate ExecuteTransaction<TTracingInst>(
        VmState<TGasPolicy> vmState,
        IWorldState worldState,
        ITxTracer txTracer)
        where TTracingInst : struct, IFlag
        => ExecuteTransactionCore<TTracingInst>(vmState, worldState, txTracer);

    /// <inheritdoc cref="ExecuteTransaction{TTracingInst}"/>
    /// <remarks>Not virtual, so a build can run a transaction without a generic virtual call.</remarks>
    [SkipLocalsInit]
    private TransactionSubstate ExecuteTransactionCore<TTracingInst>(

        VmState<TGasPolicy> vmState,
        IWorldState worldState,
        ITxTracer txTracer)
        where TTracingInst : struct, IFlag
    {
        // Initialize dependencies for transaction tracing and state access.
        _txTracer = txTracer;
        _tracerFlags = new(txTracer);
        IsTracingImplicitStop = TTracingInst.IsActive && txTracer.Any<ITraceImplicitStop>(static tracer => tracer.IsTracingInstructions);
        IsTracingOperationGasCost = TTracingInst.IsActive && txTracer.Any<ITraceOperationGasCost>(static tracer => tracer.IsTracingInstructions);
        IsTracingOperationStart = TTracingInst.IsActive && txTracer.Any<ITraceOperationStart>(static tracer => tracer.IsTracingInstructions);
        IsTracingOperationStateGas = TTracingInst.IsActive && Spec.IsEip8037Enabled && txTracer.Any<ITraceOperationStateGas>(static tracer => tracer.IsTracingInstructions);
        IsTracingActionStateGas = Spec.IsEip8037Enabled && txTracer.Any<ITraceActionStateGas>(static tracer => tracer.IsTracingActions);
        IsTracingOperationRemainingStateGas = TTracingInst.IsActive && Spec.IsEip8037Enabled && txTracer.Any<ITraceOperationRemainingStateGas>(static tracer => tracer.IsTracingInstructions);
        IsTracingActionStateGasUsed = Spec.IsEip8037Enabled && txTracer.Any<ITraceActionStateGasUsed>(static tracer => tracer.IsTracingActions);
        _topLevelPreFrameStateGas = 0;
        _stackPushTracer = txTracer.IsTracingStackPushes ? txTracer : null;
        DispatchFlags.Validate(txTracer);
        _worldState = worldState;
        _isInstructionTraceActive = false;

        _shouldRestoreRipemdTouch = false;

        PrepareOpcodes<TTracingInst>();
        OpCodeCount = 0;
        MetricsCounters = default;
        // Initialize the code repository and set up the initial execution state.
        _codeInfoRepository = TxExecutionContext.CodeInfoRepository;
        _currentState = vmState;
        using FrameCleanupScope _ = new(this, vmState);
        AcquireStackSlab<TTracingInst>(vmState);
        _previousCallResult = default;
        _previousCallOutputDestination = UInt256.Zero;
        _previousCallOutputWindowLength = 0;
        nuint previousCallOutputLength = 0;
        RunFrames<TTracingInst>(baseDepth: 0, ref previousCallOutputLength, out TransactionSubstate substate);
        Metrics.IncrementOpCodes(OpCodeCount);
        MetricsCounters.Flush();
        return substate;
    }

    /// <summary>
    /// Processes call frames until the top-level call completes or, when the frames above <paramref name="baseDepth"/>
    /// on the state stack have all finished, their caller resumes.
    /// </summary>
    /// <param name="baseDepth">The state stack depth below which the caller of the frames run here sits; zero for a transaction.</param>
    /// <param name="previousCallOutputLength">The length of the output the resumed frame still has to copy.</param>
    /// <param name="substate">The transaction's substate, once the top-level call completes.</param>
    /// <returns>Whether the top-level call completed; otherwise the caller of the frames above the base resumes.</returns>
    [SkipLocalsInit]
    private bool RunFrames<TTracingInst>(int baseDepth, scoped ref nuint previousCallOutputLength, out TransactionSubstate substate)
        where TTracingInst : struct, IFlag
    {
        // Main execution loop: processes call frames until the top-level transaction completes.
        while (true)
        {
            // Every frame above the base has finished, so the caller that ran them resumes itself.
            if (_stateStack.Count < baseDepth)
            {
                substate = default;
                return false;
            }

            // For non-continuation frames, clear any previously stored return data.
            if (!_currentState.IsContinuation)
            {
                ReturnDataBuffer = default;
            }

            Exception? failure = null;
            string? substateError = null;
            try
            {
                bool frameInitialized = TryExecuteFrameInitialization(_currentState, out CallResult callResult);
                if (!frameInitialized)
                {
                    // If the current state represents a precompiled contract, handle it separately.
                    if (_currentState.IsPrecompile)
                    {
                        callResult = ExecutePrecompile(_currentState, IsTracingActions, out failure, out substateError);
                        if (failure is not null)
                        {
                            // Jump to the failure handler if a precompile error occurred.
                            goto Failure;
                        }
                    }
                    else
                    {
                        if (!_currentState.IsContinuation)
                        {
                            // Report frame start before the EIP-7708 transfer log so it attaches to the frame being entered
                            if (IsTracingActions) TraceTransactionActionStart(_currentState);
                            AddTransferLog(_currentState);
                        }

                        // Execute the regular EVM call if valid code is present; otherwise, mark as invalid.
                        if (_currentState.Env.CodeInfo is not null)
                        {
                            callResult = ExecuteCall<TTracingInst>(
                                _previousCallResult,
                                previousCallOutputLength,
                                _previousCallOutputDestination);
                        }
                        else
                        {
                            callResult = new(EvmExceptionType.InvalidCode);
                        }

                    }
                }

                // Both regular calls and specialized frame adapters may stage a child frame or return
                // an exceptional result. Keep their lifecycle handling in one place.
                if (!callResult.IsReturn)
                {
                    PrepareNextCallFrame(in callResult, ref previousCallOutputLength);
                    continue;
                }

                // Handle exceptions raised during the call execution.
                // ExecutePrecompile handles its own failures and jumps to Failure before this point;
                // only intercepted precompile results and regular frames reach the common handler.
                if (callResult.IsException && (frameInitialized || !_currentState.IsPrecompile))
                {
                    substate = HandleException(in callResult, ref previousCallOutputLength, out bool terminate);
                    if (terminate)
                    {
                        _currentState = null!;
                        return true;
                    }
                    // Continue execution if the exception did not immediately finalize the transaction.
                    continue;
                }

                // If the current execution state is the top-level call, finalize tracing and return the result.
                if (_currentState.IsTopLevel)
                {
                    // Restore reverted EIP-8037 state gas before the tracer observes the final gas remaining.
                    substate = PrepareTopLevelSubstate(in callResult);
                    if (IsTracingActions)
                    {
                        TraceTransactionActionEnd(_currentState, callResult);
                    }
                    _currentState = null!;
                    return true;
                }

                // For nested call frames, merge the results and restore the previous execution state.
#pragma warning disable IDE0063 // Cannot simplify: the `goto Failure` above jumps past this scope, which a `using` declaration would forbid (CS8648)
                OnChildFrameCompleted(_currentState, callResult.ExceptionType, callResult.ShouldRevert, callResult.Output);
                using (VmState<TGasPolicy> previousState = _currentState)
                {
                    // Restore the previous state from the stack and mark it as a continuation.
                    _currentState = _stateStack.Pop();
                    _currentState.IsContinuation = true;
                    bool previousStateSucceeded = true;

                    if (!callResult.ShouldRevert)
                    {
                        bool isCreate = previousState.ExecutionType.IsAnyCreate();
                        if (!isCreate)
                        {
                            TraceActionStateGasUsed(previousState);
                            IncorporateChildStateGasRefunds(previousState);
                        }

                        // Refund the remaining gas from the completed call frame (success path).
                        TGasPolicy.Refund(ref _currentState.Gas, in previousState.Gas);

                        // Process contract creation calls differently from regular calls.
                        if (isCreate)
                        {
                            ulong gasAvailableForCodeDeposit = TGasPolicy.GetRemainingGas(previousState.Gas);
                            PrepareCreateData(previousState, ref previousCallOutputLength);
                            HandleCreate(
                                in callResult,
                                previousState,
                                gasAvailableForCodeDeposit,
                                ref previousStateSucceeded);
                        }
                        else
                        {
                            // Process a standard call return.
                            previousCallOutputLength = HandleRegularReturn(in callResult, previousState);
                        }

                        // Commit the changes from the completed call frame if execution was successful.
                        if (previousStateSucceeded)
                        {
                            previousState.CommitToParent(_currentState);
                            if (isCreate)
                            {
                                IncorporateChildStateGasRefunds(previousState);
                            }

                            TGasPolicy.RepayStateGasSpill(ref _currentState.Gas);
                        }
                    }
                    else
                    {
                        // On revert, return remaining execution gas and restore state gas to parent reservoir.
                        TGasPolicy.UpdateGasUp(ref _currentState.Gas, TGasPolicy.GetRemainingGas(in previousState.Gas));
                        RemoveAdvancedStateGasRefund(previousState, ref previousState.Gas);
                        TGasPolicy.RestoreChildStateGas(ref _currentState.Gas, in previousState.Gas);
                        if (previousState.ExecutionType.IsAnyCreate() && previousState.IsCreateStateGasCharged)
                        {
                            CreditStateGasRefund(ref _currentState.Gas, TGasPolicy.GetCreateStateCost());
                        }
                        else if (previousState.NewAccountCharged)
                        {
                            // EIP-8037: the reverted *CALL did not create its (dead) recipient, so refund
                            // the NEW_ACCOUNT state gas the parent charged up-front for the value transfer.
                            CreditStateGasRefund(ref _currentState.Gas, TGasPolicy.GetNewAccountStateCost());
                        }
                        // Revert state changes for the previous call frame when a revert condition is signaled.
                        HandleRevert(previousState, callResult, ref previousCallOutputLength);
                    }
                }
#pragma warning restore IDE0063
            }
            // Handle specific EVM or overflow exceptions by routing to the failure handling block.
            catch (Exception ex) when ((ex is EvmException or OverflowException) && !IsFatalExecutionException(ex))
            {
                failure = ex;
                substateError = null;
                goto Failure;
            }

            // Continue with the next iteration of the execution loop.
            continue;

            // Failure handling: attempts to process and possibly finalize the transaction after an error.
        Failure:
            substate = HandleFailure<TTracingInst>(failure, substateError, ref previousCallOutputLength, out bool shouldExit);
            if (shouldExit)
            {
                _currentState = null!;
                return true;
            }
        }
    }

    /// <summary>
    /// Gives a specialized virtual machine an opportunity to finish frame initialization before the
    /// regular EVM or precompile path runs.
    /// </summary>
    /// <param name="currentState">The current frame, which may be newly entered or a continuation.</param>
    /// <param name="result">The result to process when the frame is intercepted.</param>
    /// <returns><c>true</c> when <paramref name="result"/> replaces normal frame execution.</returns>
    /// <remarks>
    /// The hook runs on each frame loop iteration before standard frame-entry side effects. An implementation
    /// that returns <c>true</c> for a newly entered frame owns the action-trace start needed to balance the
    /// common completion callbacks, the EIP-7708 transfer log, and precompile value credit that normal
    /// execution would perform. Use <see cref="VmState{TGasPolicy}.IsContinuation"/> to avoid repeating
    /// entry-only effects on continuations. Override <see cref="CanExecutePrecompileCallDirectly"/> to force
    /// an inline precompile call through this hook, and pair it with <see cref="ShouldSkipEoaCallFastPath"/>
    /// when the full frame path must also observe calls to empty accounts. The default implementation
    /// preserves Ethereum execution exactly.
    /// </remarks>
    protected virtual bool TryExecuteFrameInitialization(VmState<TGasPolicy> currentState, out CallResult result)
    {
        result = default;
        return false;
    }

    /// <summary>
    /// Determines whether an exception represents a fatal execution dependency failure that must leave
    /// the virtual-machine loop unchanged.
    /// </summary>
    /// <param name="exception">The exception observed by the execution loop.</param>
    /// <returns><c>true</c> when the exception must propagate to the caller.</returns>
    /// <remarks>The default routes EVM and overflow exceptions through Ethereum failure handling.</remarks>
    protected virtual bool IsFatalExecutionException(Exception exception) => false;

    /// <summary>Whether this machine's CALL, creation and SELFDESTRUCT handlers consult its opcode hooks.</summary>
    /// <remarks>
    /// The opcode hooks are <see cref="ShouldSkipEoaCallFastPath"/>, <see cref="OnValueTransferCallPrecheck"/>,
    /// <see cref="OnValueTransferCreatePrecheck"/>, <see cref="ResolveDelegatedCodeInfo"/> (for code entered from an EVM frame)
    /// and <see cref="TryExecuteSelfDestruct"/>. A machine that overrides any of them sets this as well: the machine then
    /// dispatches to handlers compiled with the hooks, cached apart from the handlers every other machine shares, which
    /// are compiled without them and so run as if the hooks were absent. Read when the machine resolves its dispatch
    /// table, so it must not change over the machine's lifetime. The zkEVM guest build compiles no opcode hooks.
    /// </remarks>
    protected virtual bool HasOpcodeHooks => false;

    /// <summary>
    /// Determines whether the externally owned account call optimization should be skipped.
    /// </summary>
    /// <param name="executionType">The call opcode entering the target.</param>
    /// <param name="caller">The account supplying the call value.</param>
    /// <param name="target">The account receiving the call.</param>
    /// <param name="codeSource">The account whose code is being entered.</param>
    /// <param name="value">The value supplied by the call.</param>
    /// <returns><c>true</c> when the full child frame path must be used.</returns>
    /// <remarks>An opcode hook: consulted only when <see cref="HasOpcodeHooks"/> is set. The default keeps the
    /// empty-account fast path enabled.</remarks>
    protected internal virtual bool ShouldSkipEoaCallFastPath(
        ExecutionType executionType,
        Address caller,
        Address target,
        Address codeSource,
        in UInt256 value) => false;

    /// <summary>Lets a specialized virtual machine observe or reject a value-bearing CALL before it is prechecked.</summary>
    /// <param name="from">The account supplying the call value.</param>
    /// <param name="to">The account receiving the call value.</param>
    /// <param name="value">The nonzero value supplied by the call.</param>
    /// <param name="gasUsed">
    /// Gas a rejected call consumes from the gas reserved for it, stipend included; ignored when the call continues.
    /// </param>
    /// <returns>Revert data that rejects the call, or <see langword="null"/> to continue.</returns>
    /// <remarks>
    /// An opcode hook: raised only when <see cref="HasOpcodeHooks"/> is set.
    /// The hook runs after child gas reservation and the value stipend, but before depth and balance rejection.
    /// It is raised only for CALL operations and before a child snapshot or frame exists. A rejection is handled
    /// like a failed precheck: it pushes zero and returns the reserved gas less <paramref name="gasUsed"/>, none of it
    /// when <paramref name="gasUsed"/> exceeds the reservation, and also stages the revert data as return data and
    /// copies it into the output window. The hook is not told the size of the reservation: a <paramref name="gasUsed"/>
    /// above it is clamped to the reservation, and the excess is not charged to the caller. State and access-list
    /// changes made by the hook persist whether the call is then rejected or proceeds. The default continues.
    /// </remarks>
    protected internal virtual byte[]? OnValueTransferCallPrecheck(Address from, Address to, in UInt256 value, out ulong gasUsed)
    {
        gasUsed = 0;
        return null;
    }

    /// <summary>Lets a specialized virtual machine observe or reject a value-bearing creation before it is prechecked.</summary>
    /// <param name="creator">The account creating the contract and supplying the value.</param>
    /// <param name="contractAddress">The address derived for the new contract.</param>
    /// <param name="value">The nonzero endowment.</param>
    /// <returns>Revert data that rejects the creation, or <see langword="null"/> to continue.</returns>
    /// <remarks>
    /// An opcode hook: raised only when <see cref="HasOpcodeHooks"/> is set.
    /// The hook runs for CREATE, CREATE2 and TCREATE after the operation's own gas is charged, and before the
    /// depth, balance and nonce checks, the child gas reservation, the nonce increment and the address warm-up.
    /// A rejection pushes zero, stages the revert data as return data and leaves the remaining gas with the
    /// caller, so the nonce and the address warmth are unchanged. Unlike <see cref="OnValueTransferCallPrecheck"/>,
    /// the hook reports no consumed gas: it runs before any gas is reserved for the creation, so a rejection has no
    /// reservation to charge and costs the caller the operation's own gas only. The address is derived from the creator's
    /// nonce before the hook. If the hook changes the nonce or salted init-code bytes, execution reloads and rehashes the
    /// input. If the resulting destination differs from the approved address,
    /// creation returns zero with empty return data and keeps the existing no-child-gas rejection accounting. State and
    /// access-list changes made by the hook are journaled and persist whether creation is rejected, fails a later check or
    /// proceeds. The default continues.
    /// </remarks>
    protected internal virtual byte[]? OnValueTransferCreatePrecheck(Address creator, Address contractAddress, in UInt256 value) => null;

    /// <summary>Reports the completed result of a nested frame to a specialized virtual machine.</summary>
    /// <remarks>
    /// The callback runs before the frame is merged or disposed and is a no-op for Ethereum. For CREATE and
    /// CREATE2, it reports the initialization result before <see cref="HandleCreate"/> performs code-deposit
    /// gas charging and code validation; those checks can still turn an otherwise successful initialization
    /// into a failed creation.
    /// </remarks>
    protected virtual void OnChildFrameCompleted(
        VmState<TGasPolicy> childState,
        EvmExceptionType exceptionType,
        bool shouldRevert,
        ReadOnlyMemory<byte> output)
    {
    }

    /// <summary>
    /// Resolves code after an EIP-7702 delegation target has been charged and identified.
    /// </summary>
    /// <param name="codeSource">The original account whose code was entered.</param>
    /// <param name="delegated">The account named by the delegation designator.</param>
    /// <param name="spec">The active release specification.</param>
    /// <returns>The code to execute for the delegated call.</returns>
    /// <remarks>
    /// Ethereum resolves the delegated account directly. Specialized VMs can use the original source
    /// to preserve chain-specific code-repository decorators while retaining the same default behavior. This
    /// hook applies to delegated code entered from an EVM frame, and only when <see cref="HasOpcodeHooks"/> is set;
    /// top-level transactions resolve their delegated target in the transaction processor, and frame transactions
    /// resolve it directly.
    /// </remarks>
    protected internal virtual CodeInfo ResolveDelegatedCodeInfo(Address codeSource, Address delegated, IReleaseSpec spec) =>
        CodeInfoRepository.GetDelegatedCodeInfo(delegated, spec);

    /// <summary>
    /// Gives a specialized virtual machine an opportunity to execute SELFDESTRUCT rules after the
    /// standard fork-specific base cost has been charged.
    /// </summary>
    /// <param name="stack">The current EVM stack.</param>
    /// <param name="gas">The current frame gas policy.</param>
    /// <param name="result">The custom opcode result.</param>
    /// <returns><c>true</c> when the specialized implementation handled the opcode.</returns>
    /// <remarks>
    /// An opcode hook: called only when <see cref="HasOpcodeHooks"/> is set.
    /// Not called in a static frame, which fails write protection after the same charge. Before Berlin the
    /// constant charge follows write protection, so the hook then runs before it.
    /// The default preserves the standard Ethereum SELFDESTRUCT implementation. When returning <c>true</c>
    /// with <see cref="EvmExceptionType.Revert"/>, the implementation must stage <see cref="ReturnData"/>
    /// as a byte array before returning so dispatch can stop at the opcode.
    /// </remarks>
    protected internal virtual bool TryExecuteSelfDestruct(
        ref EvmStack stack,
        ref TGasPolicy gas,
        out EvmExceptionType result)
    {
        result = EvmExceptionType.None;
        return false;
    }

    private void DisposeActiveFrames(VmState<TGasPolicy> topLevel)
    {
        VmState<TGasPolicy>? current = _currentState;
        _currentState = null!;
        if (!ReferenceEquals(current, topLevel))
        {
            current?.Dispose();
        }

        while (_stateStack.Count != 0)
        {
            VmState<TGasPolicy> parent = _stateStack.Pop();
            if (!ReferenceEquals(parent, topLevel))
            {
                parent.Dispose();
            }
        }
    }

    private readonly struct FrameCleanupScope(
        VirtualMachine<TGasPolicy> vm,
        VmState<TGasPolicy> topLevel) : IDisposable
    {
        public void Dispose()
        {
            vm.ReleasePooledPrecompileScratch();
            // Normal exits clear both fields; populated frame state therefore means exceptional unwind.
            if (vm._currentState is not null || vm._stateStack.Count != 0)
            {
                vm.UnwindActiveFrames(topLevel);
            }
            else
            {
                vm.ReleaseStackSlab(topLevel);
            }
        }
    }

    // Out of FrameCleanupScope.Dispose: a try/finally there stops the JIT inlining it into every execution.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void UnwindActiveFrames(VmState<TGasPolicy> topLevel)
    {
        try
        {
            DisposeActiveFrames(topLevel);
        }
        finally
        {
            ForgetOrphanedFrames();
            FinishUnwindStackSlab(topLevel);
        }
    }

    partial void AcquireStackSlab<TTracingInst>(VmState<TGasPolicy> topLevel) where TTracingInst : struct, IFlag;

    partial void AttachChildStackSlab(VmState<TGasPolicy> parent, VmState<TGasPolicy> child);

    partial void FinishUnwindStackSlab(VmState<TGasPolicy> topLevel);

    partial void ReleaseStackSlab(VmState<TGasPolicy> topLevel);

    partial void OnFrameExecutionCompleted(VmState<TGasPolicy> state);

    partial void OnFrameExecutionFailed(ref EvmStack stack);

    /// <summary>
    /// Drops what an exceptional unwind leaves claimed: the cache slots, so the next transaction gets fresh frames
    /// there, and <see cref="ReturnData"/>, which may still hold a staged child frame.
    /// </summary>
    /// <remarks>
    /// Such a slot holds a child frame that CALL or CREATE staged and the loop never entered - a tracer threw in
    /// between, as a cancelled <c>CancellationTxTracer</c> does from <c>ReportActionRemainingGas</c> - or its
    /// environment, or a frame whose disposal threw. Nothing disposes them, and such a frame must not be disposed
    /// now: the unwind has already restored the access journals to before its snapshot, and the transaction
    /// processor recycles those journals next, so its restore would throw or undo another transaction's accesses.
    /// Its environment stays referenced by it, so that is not put back into service either. Once the slots and
    /// <see cref="ReturnData"/> are cleared, this VM holds no reference to the frame or its environment, so the GC
    /// collects both, with their data stack, code and input, instead of the VM keeping them until it runs again.
    /// </remarks>
    private void ForgetOrphanedFrames()
    {
        ReturnData = null;
        VmState<TGasPolicy>.ForgetUnreleased(FrameCache);
        ExecutionEnvironment.ForgetInUse(EnvironmentCache);
    }

    /// <summary>
    /// Returns the data stacks of the cached child frames to the shared tier of the stack pool and empties the frame
    /// and environment caches.
    /// </summary>
    /// <remarks>
    /// The owner calls this once it is done with the VM, on any thread: the stacks go to the tier every thread rents
    /// from, not to the calling thread's own, which may never run an EVM frame again. The caches are swapped out
    /// atomically, so a second call returns nothing, and a VM used after disposal takes every child frame from the
    /// pools. A frame that is not released keeps its stack, see <see cref="VmState{TGasPolicy}.ReturnCachedStacks"/>.
    /// Disposal must not race a transaction on this VM; one that finds a transaction running leaves the stacks to the
    /// GC rather than hand back a stack the transaction may still enter.
    /// </remarks>
    public void Dispose()
    {
        VmState<TGasPolicy>?[] frames = Interlocked.Exchange(ref FrameCache, Array.Empty<VmState<TGasPolicy>?>());
        EnvironmentCache = Array.Empty<ExecutionEnvironment?>();
        if (_currentState is null && _stateStack.Count == 0)
        {
            VmState<TGasPolicy>.ReturnCachedStacks(frames);
        }
    }

    private void SetPreviousCallOutputWindow(VmState<TGasPolicy> childState)
    {
        _previousCallOutputDestination = (ulong)childState.OutputDestination;
        _previousCallOutputWindowLength = (ulong)childState.OutputLength;
    }

    /// <summary>
    /// Reports a call's whole output window, after any returned bytes were copied into it, as the memory
    /// change of the CALL-family operation, whether or not the call entered a frame or succeeded. Only tracers
    /// that ask for it pay for the read.
    /// </summary>
    internal void TraceCallOutputWindow(in UInt256 offset, in UInt256 length)
    {
        if (!length.IsZero && _txTracer.IsTracingCallOutputMemory)
        {
            // The call already paid to expand memory over the window; untouched bytes read as zero.
            _txTracer.ReportMemoryChange(offset, VmState.Memory.LoadSpanAfterGas(in offset, length.u0));
        }
    }

    protected void PrepareCreateData(VmState<TGasPolicy> previousState, ref nuint previousCallOutputLength)
    {
        _previousCallResult = (previousState.Env.ExecutingAccount, true);
        _previousCallOutputDestination = UInt256.Zero;
        _previousCallOutputWindowLength = 0;
        ReturnDataBuffer = default;
        previousCallOutputLength = 0;
    }

    protected nuint HandleRegularReturn(scoped in CallResult callResult, VmState<TGasPolicy> previousState)
    {
        ReturnDataBuffer = callResult.Output;
        _previousCallResult = (null, callResult.PrecompileSuccess != false);
        nuint previousCallOutputLength = (nuint)Math.Min(ReturnDataBuffer.Length, (int)previousState.OutputLength);
        SetPreviousCallOutputWindow(previousState);

        if (IsTracingActions)
        {
            _txTracer.ReportActionEnd(TGasPolicy.GetRemainingGas(previousState.Gas), ReturnDataBuffer);
        }

        return previousCallOutputLength;
    }
    /// <summary>
    /// Handles the code deposit for a contract creation operation.
    /// This method calculates code deposit gas,
    /// validates the code, and either deposits the code or reverts the world state if the deposit fails.
    /// </summary>
    /// <param name="callResult">
    /// The result of the contract creation call, which includes the output code intended for deposit.
    /// </param>
    /// <param name="previousState">
    /// The EVM state prior to the current call frame. It provides access to the snapshot, the executing account,
    /// and flags indicating if the account pre-existed.
    /// </param>
    /// <param name="gasAvailableForCodeDeposit">
    /// The amount of gas available for covering the cost of code deposit.
    /// </param>
    /// <param name="previousStateSucceeded">
    /// A reference flag indicating whether the previous call frame executed successfully. This flag is set to false if the deposit fails.
    /// </param>
    protected void HandleCreate(
        in CallResult callResult,
        VmState<TGasPolicy> previousState,
        ulong gasAvailableForCodeDeposit,
        ref bool previousStateSucceeded)
    {
        IReleaseSpec spec = BlockExecutionContext.Spec;
        if (CodeDepositHandler.HasAdoptedCode(spec, _worldState, previousState.Env.ExecutingAccount))
        {
            if (IsTracingActions)
            {
                Address createdAccount = previousState.Env.ExecutingAccount;
                TraceActionStateGasUsed(previousState);
                _txTracer.ReportActionEnd(TGasPolicy.GetRemainingGas(previousState.Gas), createdAccount, _worldState.GetCode(createdAccount));
            }
            return;
        }

        if (!CodeDepositHandler.CalculateCost(spec, callResult.Output.Length, in previousState.Gas, out ulong executionDepositCost, out long stateDepositCost))
        {
            executionDepositCost = ulong.MaxValue;
            stateDepositCost = long.MaxValue;
        }
        else if (previousState.ExecutionType == ExecutionType.TCREATE)
        {
            // EIP-8360: TCREATE code is discarded at the end of the transaction, so it pays no code-deposit cost.
            executionDepositCost = 0;
            stateDepositCost = 0;
        }

        bool invalidCode = CodeDepositHandler.CodeIsInvalid(spec, callResult.Output);
        TryChargeAndDepositCode(previousState, gasAvailableForCodeDeposit, ref previousStateSucceeded,
            executionDepositCost, stateDepositCost, invalidCode, callResult.Output);
    }

    [SkipLocalsInit]
    protected TransactionSubstate PrepareTopLevelSubstate(scoped in CallResult callResult)
    {
        if (callResult.ShouldRevert)
        {
            RefundRevertedTopLevelStateGas();
        }

        return new TransactionSubstate(
            callResult.Output,
            _currentState.Refund,
            _currentState.AccessTracker.DestroyList,
            _currentState.AccessTracker.Logs,
            callResult.ShouldRevert,
            isTracerConnected: _txTracer.IsTracing,
            callResult.ExceptionType,
            _logger)
        {
            ShouldRestoreRipemdTouch = _shouldRestoreRipemdTouch,
        };
    }

    private void TryChargeAndDepositCode(
        VmState<TGasPolicy> previousState,
        ulong gasAvailableForCodeDeposit,
        ref bool previousStateSucceeded,
        ulong executionDepositCost,
        long stateDepositCost,
        bool invalidCode,
        ReadOnlyMemory<byte> code)
    {
        IReleaseSpec spec = BlockExecutionContext.Spec;
        Address callCodeOwner = previousState.Env.ExecutingAccount;

        ulong stateSpill = TGasPolicy.CalculateStateGasSpill(in previousState.Gas, stateDepositCost);
        ulong codeDepositGasCost = executionDepositCost + stateSpill;
        bool hasEnoughGas = gasAvailableForCodeDeposit >= executionDepositCost
            && gasAvailableForCodeDeposit - executionDepositCost >= stateSpill;
        bool chargedCodeDeposit = false;

        if (hasEnoughGas && !invalidCode)
        {
            TGasPolicy gasAfterCodeDeposit = _currentState.Gas;
            // EIP-8279: the deployed code joins the block access list once its deposit is paid for; an out-of-gas
            // there fails the deposit. EIP-8360 TCREATE code is discarded at the end of the transaction.
            chargedCodeDeposit = TGasPolicy.TryConsumeStateAndExecutionGas(ref gasAfterCodeDeposit, stateDepositCost, executionDepositCost)
                && (previousState.ExecutionType == ExecutionType.TCREATE || TryMeterBalData((ulong)code.Length));
            if (chargedCodeDeposit)
            {
                _currentState.Gas = gasAfterCodeDeposit;
                if (previousState.ExecutionType == ExecutionType.TCREATE)
                {
                    // EIP-8360: paid no deposit, so the code must not reach the code database.
                    _codeInfoRepository.InsertTransientCode(_worldState, code, callCodeOwner, spec);
                }
                else
                {
                    _codeInfoRepository.InsertCode(_worldState, code, callCodeOwner, spec);
                }
                if (IsTracingActions)
                {
                    TraceActionStateGasUsed(previousState, stateDepositCost);
                    _txTracer.ReportActionEnd(TGasPolicy.GetRemainingGas(previousState.Gas) - codeDepositGasCost, callCodeOwner, code);
                }
            }
        }

        if (!chargedCodeDeposit && (spec.FailOnOutOfGasCodeDeposit || invalidCode))
        {
            bool charged = TGasPolicy.UpdateGas(ref _currentState.Gas, gasAvailableForCodeDeposit);
            Debug.Assert(charged, "Refund already merged the child's remaining gas into the parent.");
            // Code deposit failure is an exceptional halt of the child CREATE frame.
            // Refund already merged the child's state gas (reservoir, stateGasUsed) into the parent,
            // but halt semantics require restoring the full initial state reservoir and discarding
            // the child's stateGasUsed (since the child's state changes are being reverted).
            TGasPolicy.RevertRefundToHalt(ref _currentState.Gas, in previousState.Gas);
            // The parent's up-front create state charge is refunded LIFO: a spilled charge
            // returns to gas_left (burned by a later halt), not the reservoir (which survives it).
            if (previousState.IsCreateStateGasCharged)
            {
                CreditStateGasRefund(ref _currentState.Gas, TGasPolicy.GetCreateStateCost());
            }
            RemoveAdvancedStateGasRefund(previousState, ref _currentState.Gas);
            _worldState.Restore(previousState.Snapshot);
            _txExecutionContext.FrameTxContext?.RestoreFrameJournal(previousState.FrameJournalCheckpoint);
            if (!previousState.IsCreateOnPreExistingAccount)
            {
                _worldState.DeleteAccount(callCodeOwner);
            }
            RestoreRipemdTouch(_worldState, spec, _shouldRestoreRipemdTouch);

            _previousCallResult = (null, false);
            previousStateSucceeded = false;

            if (IsTracingActions)
            {
                // The deposit failure consumed the gas the frame returned, so it ends with none left.
                _txTracer.ReportActionRemainingGas(0);
                if (!invalidCode)
                {
                    TraceCodeDepositError(spec, code.Length, gasAvailableForCodeDeposit, hasEnoughGas);
                }
                _txTracer.ReportActionError(invalidCode ? EvmExceptionType.InvalidCode : EvmExceptionType.OutOfGas);
            }
        }
        else if (!chargedCodeDeposit && IsTracingActions)
        {
            _txTracer.ReportActionEnd(TGasPolicy.GetRemainingGas(previousState.Gas), callCodeOwner, code);
        }
    }

    /// <summary>
    /// Reverts the state changes made during the execution of a call frame.
    /// This method restores the world state to a previous snapshot, sets appropriate
    /// failure indicators and output data, and reports the revert action via the tracer.
    /// </summary>
    /// <param name="previousState">
    /// The EVM state prior to the current call, which contains the snapshot for restoration,
    /// output length, output destination, and execution type.
    /// </param>
    /// <param name="callResult">
    /// The result of the call that triggered the revert, containing output data and flags
    /// indicating precompile success.
    /// </param>
    /// <param name="previousCallOutputLength">
    /// The bounded number of reverted output bytes to copy into parent memory.
    /// </param>
    protected void HandleRevert(VmState<TGasPolicy> previousState, in CallResult callResult, ref nuint previousCallOutputLength)
    {
        // Restore the world state to the snapshot taken before the execution of the call.
        _worldState.Restore(previousState.Snapshot);
        _txExecutionContext.FrameTxContext?.RestoreFrameJournal(previousState.FrameJournalCheckpoint);
        RestoreRipemdTouch(_worldState, BlockExecutionContext.Spec, _shouldRestoreRipemdTouch);

        // Cache the output bytes from the call result to avoid multiple property accesses.
        ReadOnlyMemory<byte> outputBytes = callResult.Output;

        // Set the return data buffer to the output bytes from the failed call.
        ReturnDataBuffer = outputBytes;

        _previousCallResult = (null, false);

        previousCallOutputLength = (nuint)Math.Min(ReturnDataBuffer.Length, (int)previousState.OutputLength);

        // Record the output window for subsequent operations.
        SetPreviousCallOutputWindow(previousState);

        // If transaction tracing is enabled, report the revert action along with the available gas and output bytes.
        if (IsTracingActions)
        {
            TraceActionStateGasUsed(previousState);
            _txTracer.ReportActionRevert(TGasPolicy.GetRemainingGas(previousState.Gas), outputBytes);
        }
    }

    /// <summary>
    /// Handles a failure during transaction execution by restoring the world state,
    /// reporting error details via the tracer, and either finalizing the top-level transaction
    /// or preparing to revert to the parent call frame.
    /// </summary>
    /// <typeparam name="TTracingInst">
    /// A type parameter representing tracing instructions. It must be a struct implementing <see cref="IFlag"/>.
    /// </typeparam>
    /// <param name="failure">The exception that caused the failure during execution.</param>
    /// <param name="previousCallOutputLength">
    /// The pending output copy length, reset upon failure.
    /// </param>
    /// <returns>
    /// A <see cref="TransactionSubstate"/> if the failure occurs in the top-level call; otherwise, <c>null</c>
    /// to indicate that execution should continue with the parent call frame.
    /// </returns>
    protected TransactionSubstate HandleFailure<TTracingInst>(Exception failure, string? substateError, scoped ref nuint previousCallOutputLength, out bool shouldExit)
        where TTracingInst : struct, IFlag
    {
        // Log the exception if trace logging is enabled.
        if (_logger.IsTrace)
        {
            _logger.Trace($"exception ({failure.GetType().Name}) in {_currentState.ExecutionType} at depth {_currentState.Env.CallDepth} - restoring snapshot");
        }

        // Revert the world state to the snapshot taken at the start of the current state's execution.
        _worldState.Restore(_currentState.Snapshot);

        RestoreRipemdTouch(_worldState, BlockExecutionContext.Spec, _shouldRestoreRipemdTouch);

        // Cache the transaction tracer for local use.
        ITxTracer txTracer = _txTracer;

        // Attempt to cast the exception to EvmException to extract a specific error type.
        EvmException? evmException = failure as EvmException;
        EvmExceptionType errorType = evmException?.ExceptionType ?? EvmExceptionType.Other;

        if (!_currentState.IsTopLevel)
        {
            OnChildFrameCompleted(_currentState, errorType, shouldRevert: false, default);
        }

        // Errors are reported even when no instruction start is open, except a nested precompile's: it runs no
        // instructions, and its failure is the result of the caller's already completed call instruction.
        if (TTracingInst.IsActive && (_currentState.IsTopLevel || !_currentState.IsPrecompile))
        {
            EndInstructionTrace(0, errorType);
        }

        // If action-level tracing is enabled, report the error associated with the action.
        if (IsTracingActions)
        {
            txTracer.ReportActionRemainingGas(0);
            txTracer.ReportActionError(errorType);
        }

        // For a top-level call, immediately return a final transaction substate.
        // The state-gas reset (ResetForHalt) is performed by TransactionProcessor.Refund,
        // after reverted execution state-gas has been returned to the transaction frame.
        if (_currentState.IsTopLevel)
        {
            // For an OverflowException, force the error type to a generic Other error.
            EvmExceptionType finalErrorType = failure is OverflowException ? EvmExceptionType.Other : errorType;
            shouldExit = true;
            return new TransactionSubstate(finalErrorType, txTracer.IsTracing, substateError)
            {
                ShouldRestoreRipemdTouch = _shouldRestoreRipemdTouch,
            };
        }

        UnwindHaltedChild(ref previousCallOutputLength);
        shouldExit = false;
        return default;
    }

    private void UnwindHaltedChild(scoped ref nuint previousCallOutputLength)
    {
        _previousCallResult = (null, false);
        bool failedCreate = _currentState.ExecutionType.IsAnyCreate();
        // Captured before the pop: the parent refunds NEW_ACCOUNT for the failed *CALL's uncreated recipient.
        bool childNewAccountCharged = _currentState.NewAccountCharged;
        bool childCreateStateGasCharged = _currentState.IsCreateStateGasCharged;

        // Nothing is copied back, but the output window is still reported to instruction tracers.
        SetPreviousCallOutputWindow(_currentState);
        ReturnDataBuffer = default;
        previousCallOutputLength = 0;

        PopAndRestoreParentState();
        if (failedCreate && childCreateStateGasCharged)
        {
            // State-gas refunds are LIFO: spilled state gas returns to gas_left first, then
            // the reservoir; refunding straight to the reservoir would survive a later halt.
            CreditStateGasRefund(ref _currentState.Gas, TGasPolicy.GetCreateStateCost());
        }
        else if (childNewAccountCharged)
        {
            CreditStateGasRefund(ref _currentState.Gas, TGasPolicy.GetNewAccountStateCost());
        }
    }

    /// <summary>
    /// Pops the exceptionally halted child state, restores state gas to the parent frame, and disposes the child.
    /// Must be called before the child <see cref="VmState{TGasPolicy}"/> is disposed so that
    /// spill/usage accounting is not lost.
    /// </summary>
    private void PopAndRestoreParentState()
    {
        VmState<TGasPolicy> childState = _currentState;
        _txExecutionContext.FrameTxContext?.RestoreFrameJournal(childState.FrameJournalCheckpoint);
        _currentState = _stateStack.Pop();
        RemoveAdvancedStateGasRefund(childState, ref childState.Gas);
        TGasPolicy.RestoreChildStateGasOnHalt(ref _currentState.Gas, in childState.Gas);
        _currentState.IsContinuation = true;
        childState.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RefundRevertedTopLevelStateGas()
    {
        // EIP-8037 top-level REVERT: gas_left is preserved, so the spilled portion of
        // state_gas_used (originally drawn from gas_left) is still in the user's pocket.
        // Refund the full state_gas_used — reservoir-portion AND spilled-portion — to the
        // reservoir. The user is billed only the execution component.
        long stateGasFloor = _currentState.InitialStateGasUsed;
        long revertedStateGas = TGasPolicy.GetStateGasUsed(in _currentState.Gas);
        if (revertedStateGas > stateGasFloor)
        {
            TGasPolicy.RefundStateGas(ref _currentState.Gas, revertedStateGas, stateGasFloor);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal unsafe void CreditStateGasRefund(ref TGasPolicy gas, long amount, bool trackSpillRefund = true) =>
        GetExecutionHandlers().CreditStateGasRefund(this, ref gas, amount, trackSpillRefund);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    internal void CreditStateGasRefund<Eip8037>(ref TGasPolicy gas, long amount, bool trackSpillRefund = true)
        where Eip8037 : struct, IFlag
    {
        if (!Eip8037.IsActive || amount == 0)
        {
            return;
        }

        VmState<TGasPolicy> vmState = VmState;
        long stateGasFloor = vmState.InitialStateGasUsed;
        long refundableStateGas = Math.Max(0, TGasPolicy.GetStateGasUsed(in gas) - stateGasFloor);
        long appliedRefund = Math.Min(amount, refundableStateGas);

        if (appliedRefund > 0)
        {
            TGasPolicy.RefundStateGas(ref gas, appliedRefund, stateGasFloor, trackSpillRefund);
        }

        long pendingRefund = amount - appliedRefund;
        if (pendingRefund > 0)
        {
            // Restored state gas paid by an ancestor frame stays spendable here; the
            // state-gas-used reduction must propagate upward separately.
            TGasPolicy.AddStateGasRefundToReservoir(ref gas, pendingRefund, trackSpillRefund);
            vmState.StateGasRefundAdvanced += pendingRefund;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void IncorporateChildStateGasRefunds(VmState<TGasPolicy> childState)
    {
        if (childState.StateGasRefundAdvanced > 0)
        {
            long unappliedRefund = TGasPolicy.DiscardStateGas(
                ref _currentState.Gas,
                childState.StateGasRefundAdvanced,
                _currentState.InitialStateGasUsed);

            if (unappliedRefund > 0)
            {
                _currentState.StateGasRefundAdvanced += unappliedRefund;
            }

            childState.StateGasRefundAdvanced = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RemoveAdvancedStateGasRefund(VmState<TGasPolicy> vmState, ref TGasPolicy gas)
    {
        if (vmState.StateGasRefundAdvanced > 0)
        {
            TGasPolicy.RemoveStateGasRefundFromReservoir(ref gas, vmState.StateGasRefundAdvanced);
            vmState.StateGasRefundAdvanced = 0;
        }
    }

    /// <summary>
    /// Prepares the execution environment for the next call frame by updating the current state
    /// and resetting relevant output fields.
    /// </summary>
    /// <param name="callResult">
    /// The result object from the current call, which contains the state to be executed next.
    /// </param>
    /// <param name="previousCallOutputLength">
    /// The pending memory-copy length, cleared before entering the new frame.
    /// </param>
    protected void PrepareNextCallFrame(in CallResult callResult, ref nuint previousCallOutputLength)
    {
        Debug.Assert(callResult.StateToExecute is not null, "A non-returning call result must carry its next frame.");
        AttachChildStackSlab(_currentState, callResult.StateToExecute);

        // Push the current execution state onto the state stack so it can be restored later.
        _stateStack.Push(_currentState);

        // Transition to the next call frame's state provided by the call result.
        _currentState = callResult.StateToExecute;

        // Clear the previous call result as the execution context is moving to a new frame.
        _previousCallResult = default;

        previousCallOutputLength = 0;
    }

    /// <summary>
    /// Handles exceptions that occur during the execution of a call frame by restoring the world state,
    /// reverting known side effects, and either finalizing the transaction (for top-level calls) or
    /// preparing to resume execution in a parent call frame (for nested calls).
    /// </summary>
    /// <param name="callResult">
    /// The result object that contains the exception type and any output data from the failed call.
    /// </param>
    /// <param name="previousCallOutputLength">
    /// The pending output copy length, reset on exception.
    /// </param>
    /// <returns>
    /// A <see cref="TransactionSubstate"/> instance if the failure occurred in a top-level call,
    /// otherwise <c>null</c> to indicate that execution should continue in the parent frame.
    /// </returns>
    protected TransactionSubstate HandleException(scoped in CallResult callResult, scoped ref nuint previousCallOutputLength, out bool shouldExit)
    {
        // Cache the tracer to minimize repeated field accesses.
        ITxTracer txTracer = _txTracer;

        // Report the error for action-level tracing if enabled. An exceptional halt consumes all the
        // frame's gas, as in HandleFailure, so none is left whatever the frame held when it halted.
        if (IsTracingActions)
        {
            txTracer.ReportActionRemainingGas(0);
            txTracer.ReportActionError(callResult.ExceptionType);
        }

        // Restore the world state to its snapshot before the current call execution.
        _worldState.Restore(_currentState.Snapshot);

        RestoreRipemdTouch(_worldState, BlockExecutionContext.Spec, _shouldRestoreRipemdTouch);

        if (!_currentState.IsTopLevel)
        {
            OnChildFrameCompleted(_currentState, callResult.ExceptionType, shouldRevert: false, default);
        }

        // If this is the top-level call, return a final transaction substate encapsulating the error.
        // The state-gas reset is performed by TransactionProcessor.Refund (see top-level halt
        // path above for rationale).
        if (_currentState.IsTopLevel)
        {
            shouldExit = true;
            return new TransactionSubstate(callResult.ExceptionType, txTracer.IsTracing)
            {
                ShouldRestoreRipemdTouch = _shouldRestoreRipemdTouch,
            };
        }

        UnwindHaltedChild(ref previousCallOutputLength);
        shouldExit = false;
        return default;
    }

    /// <summary>
    /// Executes a precompiled contract operation based on the current execution state.
    /// If tracing is enabled, reports the precompile action. It then runs the precompile operation,
    /// checks for failure conditions, and adjusts the execution state accordingly.
    /// </summary>
    /// <param name="currentState">The current EVM state containing execution parameters for the precompile.</param>
    /// <param name="isTracingActions">
    /// A boolean indicating whether detailed tracing actions should be reported during execution.
    /// </param>
    /// <param name="failure">
    /// An output parameter that is set to the encountered exception if the precompile fails; otherwise, <c>null</c>.
    /// </param>
    /// <param name="substateError">
    /// An output parameter that is set to detailed error if the precompile fails; otherwise, <c>null</c>.
    /// </param>
    /// <returns>
    /// A <see cref="CallResult"/> containing the results of the precompile execution. In case of a failure,
    /// returns the default value of <see cref="CallResult"/>.
    /// </returns>
    protected CallResult ExecutePrecompile(VmState<TGasPolicy> currentState, bool isTracingActions, out Exception? failure, out string? substateError)
    {
        // Report the precompile action if tracing is enabled.
        if (isTracingActions)
        {
            TraceActionStateGasReservoir(in currentState.Gas);
            _txTracer.ReportAction(
                TGasPolicy.GetRemainingGas(currentState.Gas),
                currentState.Env.Value,
                currentState.From,
                currentState.To,
                currentState.Env.InputData,
                currentState.ExecutionType,
                true);
        }

        AddTransferLog(currentState);

        // Execute the precompile operation with the current state.
        CallResult callResult = RunPrecompile(currentState);

        // If the precompile did not succeed, handle the failure conditions.
        if (callResult.PrecompileSuccess == false)
        {
            substateError = callResult.SubstateError;

            // If the failure is due to an exception (e.g., out-of-gas), set the corresponding failure exception.
            if (callResult.IsException)
            {
                failure = PrecompileOutOfGasException;
                goto Failure;
            }

            // If running a precompile on a top-level call frame, and it fails, assign a general execution failure.
            if (currentState.IsPrecompile && currentState.IsTopLevel)
            {
                failure = VirtualMachineStatics.PrecompileExecutionFailureException;
                goto Failure;
            }

            // Otherwise, if no exception but precompile did not succeed, exhaust the remaining gas.
            TGasPolicy.ClearExecutionGas(ref currentState.Gas);
        }

        // If execution reaches here, the precompile operation is considered successful.
        failure = null;
        substateError = null;
        return callResult;

    Failure:
        // Return the default CallResult to signal failure, with the failure exception set via the out parameter.
        return default;
    }

    /// <summary>
    /// Whether a call to <paramref name="precompile"/> may be executed inline
    /// instead of building a full child call frame.
    /// </summary>
    /// <param name="codeSource">The account the call touches: the precompile's address, or the executing account
    /// for a DELEGATECALL or CALLCODE that the zkEVM guest runs in the caller.</param>
    /// <remarks>
    /// The Parity touch-bug account (RIPEMD-160) is excluded because <see cref="RunPrecompile"/> records its
    /// EIP-161 empty-account deletion, which the inline path does not replay. EIP-8151 ecRecover is excluded
    /// so its account warming rolls back if it runs out of gas.
    /// </remarks>
    protected internal virtual bool CanExecutePrecompileCallDirectly(IPrecompile precompile, Address codeSource) =>
        !codeSource.Equals(Ripemd160Address) && !IsEip8151EcRecover(precompile, Spec);

    /// <summary>Returns a buffer of <paramref name="length"/> bytes for the current precompile call.</summary>
    /// <remarks>Buffers up to <see cref="VirtualMachineStatics.MaxRetainedPrecompileScratch"/> live on this
    /// instance and are reused for the rest of its life. A larger one is borrowed from the pool and handed back
    /// when the transaction ends, so what an outsized call needs is bounded by the transaction that asked for it
    /// rather than kept per VM — of which a node holds tens. The pool-grow path replaces the retained buffer via
    /// <see cref="ReleasePooledPrecompileScratch"/>, which clears <see cref="ReturnDataBuffer"/> as a side
    /// effect, so the caller must reassign it before any later read.</remarks>
    private Memory<byte> RentPrecompileScratch(int length)
    {
        byte[] buffer = _precompileScratch;
        if (buffer.Length >= length) return buffer.AsMemory(0, length);

        if (length <= MaxRetainedPrecompileScratch)
        {
            int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(length, MinPrecompileScratch));
            _precompileScratch = buffer = GC.AllocateUninitializedArray<byte>(size);
            return buffer.AsMemory(0, length);
        }

        byte[]? pooled = _pooledPrecompileScratch;
        if (pooled is null || pooled.Length < length)
        {
            ReleasePooledPrecompileScratch();
            _pooledPrecompileScratch = pooled = SafeArrayPool<byte>.Shared.Rent(length);
        }

        return pooled.AsMemory(0, length);
    }

    /// <summary>Copies the ID precompile's input into the reusable scratch and returns it as the output.</summary>
    internal Memory<byte> CopyToPrecompileScratch(ReadOnlySpan<byte> input)
    {
        Memory<byte> scratch = RentPrecompileScratch(input.Length);
        input.CopyTo(scratch.Span);
        return scratch;
    }

    /// <summary>Hands the pooled precompile scratch back, if this instance is holding one.</summary>
    /// <remarks>Clears <see cref="ReturnDataBuffer"/> first: it is the only field that can still point into the
    /// buffer, and the pool may hand the array to another thread the instant it is returned. The field is cleared
    /// before the return so an exception cannot leave a rental that is returned a second time.</remarks>
    private void ReleasePooledPrecompileScratch()
    {
        byte[]? pooled = _pooledPrecompileScratch;
        if (pooled is null) return;

        _pooledPrecompileScratch = null;
        _returnDataBuffer = default;
        SafeArrayPool<byte>.Shared.Return(pooled);
    }

    /// <summary>
    /// Runs a precompile outside of a call frame for the inline STATICCALL fast path, applying the same
    /// exception handling as <see cref="ExecutePrecompileCall"/>.
    /// </summary>
    /// <returns><c>false</c> when the precompile threw a non-fatal exception; otherwise <c>true</c> with its result in <paramref name="output"/>.</returns>
    internal bool TryRunPrecompileDirectly(IPrecompile precompile, ReadOnlyMemory<byte> callData, IReleaseSpec spec, out Result<byte[]> output)
    {
        try
        {
            output = precompile.Run(callData, spec);
            return true;
        }
        catch (Exception exception) when (GetFatalLoadFailure(exception) is { } loadFailure)
        {
            ExitOnMissingDependency(precompile, loadFailure);
            throw; // Unreachable
        }
        catch (Exception exception) when (!IsNodeFault(exception))
        {
            if (_logger.IsError) LogExecutionException(precompile, exception);
            output = default;
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    protected void TraceTransactionActionStart(VmState<TGasPolicy> currentState)
    {
        if (currentState.IsTopLevel && IsTracingActionStateGasUsed)
            _topLevelPreFrameStateGas = TGasPolicy.GetStateGasUsed(in currentState.Gas) - currentState.InitialStateGasUsed;
        TraceActionStateGasReservoir(in currentState.Gas);
        _txTracer.ReportAction(TGasPolicy.GetRemainingGas(currentState.Gas),
            currentState.Env.Value,
            currentState.From,
            currentState.To,
            currentState.ExecutionType.IsAnyCreate()
                ? currentState.Env.CodeInfo.Code
                : currentState.Env.InputData,
            currentState.ExecutionType);

        if (_txTracer.IsTracingCode) _txTracer.ReportByteCode(currentState.Env.CodeInfo?.Code ?? default);
    }

    /// <summary>
    /// Reports the final outcome of a transaction action to the transaction tracer, taking into account
    /// various conditions such as exceptions, reverts, and contract creation flows. For successful contract
    /// creation, the method adjusts the available gas by the code deposit cost and validates the deployed code.
    /// </summary>
    /// <param name="currentState">
    /// The current EVM state, which contains the available gas, execution type, and target address.
    /// </param>
    /// <param name="spec">
    /// The release specification that provides rules and parameters such as code deposit cost and code validation.
    /// </param>
    /// <param name="callResult">
    /// The result of the executed call, including output bytes, exception and revert flags, and additional metadata.
    /// </param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    protected void TraceTransactionActionEnd(VmState<TGasPolicy> currentState, in CallResult callResult)
    {
        IReleaseSpec spec = BlockExecutionContext.Spec;
        bool isCreateSuccess = currentState.ExecutionType.IsAnyCreate() && !callResult.IsException && !callResult.ShouldRevert;
        // Adopted code (EIP-8298) has no return data to deposit, but is reported as the created code.
        bool hasAdoptedCode = isCreateSuccess && CodeDepositHandler.HasAdoptedCode(spec, _worldState, currentState.Env.ExecutingAccount);
        ReadOnlyMemory<byte> outputBytes = hasAdoptedCode ? ReadOnlyMemory<byte>.Empty : callResult.Output;

        // Calculate the gas cost required for depositing the contract code based on the length of the output.
        ulong codeDepositGasCost = 0;
        long codeDepositStateGas = 0;
        bool hasEnoughGasForCodeDeposit = true;
        if (isCreateSuccess)
        {
            if (CodeDepositHandler.CalculateCost(spec, outputBytes.Length, in currentState.Gas, out ulong executionDepositCost, out long stateDepositCost))
            {
                codeDepositStateGas = stateDepositCost;
                ulong remainingGas = TGasPolicy.GetRemainingGas(currentState.Gas);
                ulong stateSpill = TGasPolicy.CalculateStateGasSpill(in currentState.Gas, stateDepositCost);
                codeDepositGasCost = executionDepositCost + stateSpill;
                hasEnoughGasForCodeDeposit = remainingGas >= executionDepositCost
                    && remainingGas - executionDepositCost >= stateSpill;
            }
            else
            {
                codeDepositGasCost = ulong.MaxValue;
                hasEnoughGasForCodeDeposit = false;
            }
        }

        // If an exception occurred during execution, report the error immediately.
        if (callResult.IsException)
        {
            _txTracer.ReportActionError(callResult.ExceptionType);
        }
        else if (callResult.ShouldRevert)
        {
            TraceActionStateGasUsed(currentState);
            _txTracer.ReportActionRevert(TGasPolicy.GetRemainingGas(currentState.Gas), outputBytes);
        }
        // Process contract creation flows.
        else if (currentState.ExecutionType.IsAnyCreate())
        {
            ulong gasAvailable = TGasPolicy.GetRemainingGas(currentState.Gas);
            // EIP-3541 prefix validation precedes the EIP-170 size limit and deposit gas.
            if (CodeDepositHandler.CodeIsInvalid(spec, outputBytes))
            {
                _txTracer.ReportActionRemainingGas(0);
                _txTracer.ReportActionError(EvmExceptionType.InvalidCode);
            }
            // If available gas is insufficient to cover the code deposit cost...
            else if (!hasEnoughGasForCodeDeposit)
            {
                // When the spec mandates charging for top-level creation, report an out-of-gas error,
                // which consumes all the frame's gas.
                if (spec.ChargeForTopLevelCreate)
                {
                    _txTracer.ReportActionRemainingGas(0);
                    TraceCodeDepositError(spec, outputBytes.Length, gasAvailable, hasEnoughGas: false);
                    _txTracer.ReportActionError(EvmExceptionType.OutOfGas);
                }
                // Otherwise, report a successful action end with the remaining gas.
                else
                {
                    _txTracer.ReportActionEnd(gasAvailable, currentState.To, outputBytes);
                }
            }
            // In the successful contract creation case, deduct the code deposit gas cost and report a normal action end.
            else
            {
                ReadOnlyMemory<byte> createdCode = hasAdoptedCode ? _worldState.GetCode(currentState.Env.ExecutingAccount) : outputBytes;
                TraceActionStateGasUsed(currentState, codeDepositStateGas);
                _txTracer.ReportActionEnd(gasAvailable - codeDepositGasCost, currentState.To, createdCode);
            }
        }
        else
        {
            TraceActionStateGasUsed(currentState);
            _txTracer.ReportActionEnd(TGasPolicy.GetRemainingGas(currentState.Gas), outputBytes);
        }
    }

    /// <summary>Reports Geth's error for a code deposit that fails its size limit or its deposit gas.</summary>
    /// <remarks>
    /// Before EIP-8037, Geth charges the deposit before it checks the EIP-170 size (go-ethereum #33601), so oversized
    /// code the frame cannot pay for runs out of code storage gas; from EIP-8037 the size is checked first. Every order
    /// fails the frame alike, so it changes only the reported error. The pre-EIP-8037 price repeats
    /// <see cref="CodeDepositHandler.CalculateCost(IReleaseSpec, int)"/>, which prices no oversized code.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceCodeDepositError(IReleaseSpec spec, int codeLength, ulong gasAvailable, bool hasEnoughGas)
    {
        if (spec.LimitCodeSize && codeLength > spec.MaxCodeSize
            && (spec.IsEip8037Enabled || gasAvailable >= GasCostOf.CodeDeposit * (ulong)codeLength))
        {
            _txTracer.ReportCodeDepositError(string.Create(CultureInfo.InvariantCulture,
                $"max code size exceeded: code size {codeLength} limit {spec.MaxCodeSize}"));
        }
        else if (!hasEnoughGas)
        {
            _txTracer.ReportCodeDepositError("contract creation code storage out of gas");
        }
    }

    private unsafe CallResult RunPrecompile(VmState<TGasPolicy> state) =>
        GetExecutionHandlers().RunPrecompile(this, state);

    [SkipLocalsInit]
    private CallResult RunPrecompile<Eip158, Eip8360>(VmState<TGasPolicy> state)
        where Eip158 : struct, IFlag
        where Eip8360 : struct, IFlag
    {
        if (Eip8360.IsActive && state.AccessTracker.TransientCreates is not null && !TryChargeTransientCreateTransfer(state, isNewTransientCreate: false))
        {
            return new(default, precompileSuccess: false, shouldRevert: true, EvmExceptionType.OutOfGas);
        }

        // Precompiles take their input in natural order, where a guest's call input is laid out as its memory.
        ReadOnlyMemory<byte> callData = EvmPooledMemory.IsSwizzled ? SwizzledMemory.ToNatural(state.Env.InputData) : state.Env.InputData;
        ref readonly UInt256 transferValue = ref state.ExecutionType.GetBalanceCredit(in state.Env.Value);
        TGasPolicy gas = state.Gas;

        IPrecompile precompile = state.Env.CodeInfo.Precompile!;

        IReleaseSpec spec = BlockExecutionContext.Spec;

        // Under EIP-158 a zero credit only matters to an existing empty account, which it touches: an absent one it creates
        // would be deleted with the transaction, and a non-empty one it leaves as it is.
        if (!Eip158.IsActive || !transferValue.IsZero ||
            (_worldState.AccountExists(state.Env.ExecutingAccount) && _worldState.IsDeadAccount(state.Env.ExecutingAccount)))
        {
            bool wasCreated = _worldState.AddToBalanceAndCreateIfNotExists(state.Env.ExecutingAccount, in transferValue, spec);

            // https://github.com/ethereum/EIPs/blob/master/EIPS/eip-161.md
            // An additional issue was found in Parity,
            // where the Parity client incorrectly failed
            // to revert empty account deletions in a more limited set of contexts
            // involving out-of-gas calls to precompiled contracts;
            // the new Geth behavior matches Parity's,
            // and empty accounts will cease to be a source of concern in general
            // in about one week once the state clearing process finishes.
            if (!wasCreated &&
                transferValue.IsZero &&
                Eip158.IsActive &&
                state.Env.ExecutingAccount.Equals(Ripemd160Address) &&
                _worldState.IsDeadAccount(Ripemd160Address))
            {
                _shouldRestoreRipemdTouch = true;
            }
        }

        // The policy reads the precompile's own base/data cost (with the overflow guard inside).
        if (!TGasPolicy.TryConsumePrecompileGas(ref gas, precompile, callData, spec))
        {
            return new(default, precompileSuccess: false, shouldRevert: true, EvmExceptionType.OutOfGas);
        }

        state.Gas = gas;

        return ExecutePrecompileCall(state, precompile, callData, spec);
    }

    /// <summary>
    /// Executes a precompile's <see cref="IPrecompile.Run"/> method after base and data gas have been deducted.
    /// Subclasses may override this to support precompile variants that compute and report their own dynamic
    /// gas consumption after execution.
    /// </summary>
    /// <remarks>
    /// An exception from <see cref="IPrecompile.Run"/> is handled in this order. A native library that cannot be used
    /// (<see cref="GetFatalLoadFailure"/>) ends the process. A missing KZG setup and running out of memory (even as an inner
    /// exception) are node faults with no counterpart in the execution spec, so they propagate. Any other exception fails
    /// the call. Within a node fault only a missing library directly in it or one level down ends the process: a KZG setup
    /// failure caused directly by a missing library exits, one caused directly by a library built for another platform propagates.
    /// </remarks>
    protected virtual CallResult ExecutePrecompileCall(
        VmState<TGasPolicy> state,
        IPrecompile precompile,
        ReadOnlyMemory<byte> callData,
        IReleaseSpec spec)
    {
        if (precompile is IdentityPrecompile && CanReturnIdentityOutputInScratch(state))
        {
            return new(CopyToPrecompileScratch(callData.Span), precompileSuccess: true);
        }

        CallResult result;
        string? error;
        try
        {
            Result<byte[]> output = precompile.Run(callData, spec);
            bool success = output;
            byte[] data = success ? output.Data! : [];
            if (success && IsEip8151EcRecover(precompile, spec) && !TryRestrictEcRecoverOutput(state, spec, callData.Span, ref data))
            {
                return new(default, precompileSuccess: false, shouldRevert: true, EvmExceptionType.OutOfGas);
            }

            error = success ? null : output.Error;
            result = new(
                data,
                precompileSuccess: success,
                shouldRevert: !success,
                exceptionType: !success ? EvmExceptionType.PrecompileFailure : EvmExceptionType.None
            )
            {
                SubstateError = success || !state.IsTopLevel ? null : GetErrorString(output.Error)
            };
        }
        catch (Exception exception) when (GetFatalLoadFailure(exception) is { } loadFailure)
        {
            ExitOnMissingDependency(precompile, loadFailure);
            throw; // Unreachable
        }
        catch (Exception exception) when (!IsNodeFault(exception))
        {
            if (_logger.IsError) LogExecutionException(precompile, exception);
            return new(default, precompileSuccess: false, shouldRevert: true);
        }

        // Outside the try, so a tracer's own exception, such as a cancellation, is not taken for a precompile fault.
        if (error is not null && IsTracingActions)
        {
            TracePrecompileError(error);
        }

        return result;
    }

    /// <remarks>Like Geth, a precompile that rejects its input after charging gas fails its frame with the precompile's
    /// own error rather than out of gas. Action-only, so struct logs keep the caller's call step unchanged.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TracePrecompileError(string error) => _txTracer.ReportActionErrorDetails(error, actionOnly: true);

    private bool CanReturnIdentityOutputInScratch(VmState<TGasPolicy> state) =>
        !state.IsTopLevel && !IsTracingActions && !_tracerFlags.IsTracingInstructions;

    /// <remarks>By name, not type or address: the result cache wraps ecRecover, a state override can move it, and this
    /// assembly cannot reference its type. The constant is interned, so a match is a reference comparison.</remarks>
    private static bool IsEip8151EcRecover(IPrecompile precompile, IReleaseSpec spec) =>
        spec.IsEip8151Enabled && precompile.Name == EcRecoverPrecompileName;

    /// <summary>Withholds ecRecover's output unless the recovered account's code is empty or an EIP-7702 delegation,
    /// or the account vouches for this exact input in its transient storage.</summary>
    /// <remarks>Runs after <see cref="IPrecompile.Run"/> so the result cache never holds a code-dependent answer. A
    /// recovered address pays the account access plus a warm code read, whatever its code, and the EIP-8279 address
    /// bytes, all before the account is read so running out of gas leaves it cold and out of the BAL. A failed recovery
    /// pays neither. Withheld and failed recoveries both return empty output, so <c>RETURNDATASIZE</c> cannot tell them
    /// apart. The vouch read costs no gas and records nothing, as the EIP specifies.</remarks>
    /// <returns><c>false</c> when the frame cannot pay the access and code read or the floor cannot take the address bytes.</returns>
    private bool TryRestrictEcRecoverOutput(VmState<TGasPolicy> state, IReleaseSpec spec, ReadOnlySpan<byte> input, ref byte[] output)
    {
        if (output.Length == 0)
        {
            return true;
        }

        Address recovered = new(output.AsSpan(output.Length - Address.Size));
        if (!TGasPolicy.TryConsumeAccountAccessGas(ref state.Gas, spec, in state.AccessTracker, recovered)
            || !TGasPolicy.UpdateGas(ref state.Gas, GasCostOf.WarmStateRead)
            || (spec.IsEip8279Enabled && !TryMeterBalAddress(recovered)))
        {
            return false;
        }

        _worldState.AddAccountRead(recovered);
        if (IsTracingActions) _txTracer.ReportPrecompileAccountRead(recovered);
        ReadOnlySpan<byte> code = _codeInfoRepository.GetCachedCodeInfo(recovered, followDelegation: false, spec, out _).CodeSpan;
        if (!code.IsEmpty && !Eip7702Constants.IsDelegatedCode(code)
            && !IsEcRecoverVouched(recovered, input))
        {
            output = [];
        }

        return true;
    }

    /// <remarks>The slot hashes the vouch prefix and the four 32-byte words recovery used: a short input is zero-padded and a
    /// long one cut to 128 bytes, as <c>ECRecoverPrecompile</c> reads it.</remarks>
    [SkipLocalsInit]
    private bool IsEcRecoverVouched(Address recovered, ReadOnlySpan<byte> input)
    {
        Span<byte> preimage = stackalloc byte[Eip8151Constants.VouchPrefix.Length + Eip8151Constants.InputLength];
        Eip8151Constants.VouchPrefix.CopyTo(preimage);
        int copied = Math.Min(input.Length, Eip8151Constants.InputLength);
        input[..copied].CopyTo(preimage[Eip8151Constants.VouchPrefix.Length..]);
        if (copied < Eip8151Constants.InputLength)
        {
            preimage[(Eip8151Constants.VouchPrefix.Length + copied)..].Clear();
        }

        UInt256 slot = new(ValueKeccak.Compute(preimage).Bytes, isBigEndian: true);
        _worldState.GetTransientState(new StorageCell(recovered, in slot), out UInt256 value);
        return !value.IsZero;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    protected void LogExecutionException(IPrecompile precompile, Exception exception)
        => _logger.Error($"Precompiled contract ({precompile.GetType()}) execution exception", exception);

    [MethodImpl(MethodImplOptions.NoInlining)]
    protected void LogMissingDependency(IPrecompile precompile, DllNotFoundException exception)
        => LogMissingDependency(precompile, (Exception)exception);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LogMissingDependency(IPrecompile precompile, Exception loadFailure)
        => _logger.Error($"Failed to load one of the dependencies of {precompile.GetType()} precompile", loadFailure);

    /// <summary>Finds the native load failure, if any, that must end the process instead of failing the call.</summary>
    /// <remarks>A node fault keeps the narrower rule it had before: a missing library, directly or one level down.
    /// Anything else uses <see cref="VirtualMachineStatics.FindNativeLoadFailure"/>.</remarks>
    protected static Exception? GetFatalLoadFailure(Exception exception) =>
        IsNodeFault(exception)
            ? exception as DllNotFoundException ?? exception.InnerException as DllNotFoundException
            : FindNativeLoadFailure(exception);

    /// <summary>Logs <paramref name="loadFailure"/> and ends the process with <see cref="ExitCodes.MissingPrecompile"/>.</summary>
    /// <remarks>The process ends whether or not errors are logged: a node that cannot run the precompile cannot know the
    /// result of the call.</remarks>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    protected void ExitOnMissingDependency(IPrecompile precompile, Exception loadFailure)
    {
        if (_logger.IsError) LogMissingDependency(precompile, loadFailure);
        Environment.Exit(ExitCodes.MissingPrecompile);
    }

    private static bool IsNodeFault(Exception exception) =>
        exception is KzgSetupUnavailableException or OutOfMemoryException or { InnerException: OutOfMemoryException };

    /// <summary>The error of a call whose precompile rejected its input: the precompile's own reason, as go-ethereum reports it.</summary>
    protected static string GetErrorString(string? error)
        => error ?? EvmExceptionType.PrecompileFailure.GetEvmExceptionDescription()!;

    /// <summary>
    /// Executes an EVM call by preparing the execution environment, including account balance adjustments,
    /// stack initialization, and memory updates. It then dispatches the bytecode execution using a
    /// specialized interpreter that is optimized at compile time based on the tracing instructions flag.
    /// </summary>
    /// <typeparam name="TTracingInst">
    /// A struct implementing <see cref="IFlag"/> that indicates, via a compile-time constant,
    /// whether tracing-specific opcodes and behavior should be used.
    /// </typeparam>
    /// <param name="vmState">
    /// The current EVM state containing the execution environment, gas, memory, and stack information.
    /// </param>
    /// <param name="previousCallResult">
    /// The pending call status or created address to push onto the resumed frame's stack.
    /// </param>
    /// <param name="previousCallOutputLength">
    /// The bounded number of return bytes to copy into parent memory.
    /// </param>
    /// <param name="previousCallOutputDestination">
    /// The memory destination address where the previous call's output should be stored.
    /// </param>
    /// <returns>
    /// A <see cref="CallResult"/> that encapsulates the result of executing the EVM call, including success,
    /// failure, or out-of-gas conditions.
    /// </returns>
    /// <remarks>
    /// The generic struct parameter is used to eliminate runtime if-statements via compile-time evaluation
    /// of <c>TTracingInst.IsActive</c>.
    /// </remarks>
    [SkipLocalsInit]
    protected unsafe CallResult ExecuteCall<TTracingInst>(
        in (Address? CreatedAddress, bool? Success) previousCallResult,
        nuint previousCallOutputLength,
        scoped in UInt256 previousCallOutputDestination)
        where TTracingInst : struct, IFlag
    {
        VmState<TGasPolicy> vmState = _currentState;
        // Obtain a reference to the execution environment for convenience.
        ExecutionEnvironment env = vmState.Env;

        // If this is the first call frame (not a continuation), adjust account balances and nonces.
        if (!vmState.IsContinuation)
        {
            if (!GetExecutionHandlers().InitializeFrame(this, vmState))
            {
                return new CallResult(EvmExceptionType.OutOfGas);
            }
        }

        // If no machine code is present, treat the call as empty.
        if (env.CodeInfo.CodeLength == 0)
        {
            if (!vmState.IsTopLevel)
            {
                MetricsCounters.IncrementEmptyCalls();
            }
            goto Empty;
        }

        // Initialize the internal stacks for the current call frame.
        ReadOnlySpan<byte> codeSpan = env.CodeInfo.ExecutionCodeSpan;
        EvmStack stack;
        if (vmState.IsContinuation)
        {
            vmState.RestoreStack<TTracingInst>(_stackPushTracer, codeSpan, out stack);
        }
        else
        {
            vmState.InitializeExecutionStacks<TTracingInst>(_stackPushTracer, codeSpan, out stack);
        }

        if (_useCallDestinations)
        {
            stack.UseCallDestinations();
        }

        // Operate on the frame gas by reference so exceptional halts keep the latest
        // gas/state-gas accounting without needing interpreter-wide exception handling.
        ref TGasPolicy gas = ref vmState.Gas;

        // If a previous call result exists, push it onto the stack.
        if (previousCallResult.Success.HasValue)
        {
            EvmExceptionType pushResult;
            if (previousCallResult.CreatedAddress is { } createdAddress)
            {
                pushResult = stack.PushAddress<TTracingInst>(createdAddress);
            }
            else if (TTracingInst.IsActive)
            {
                pushResult = previousCallResult.Success.GetValueOrDefault()
                    ? stack.PushOne<TTracingInst>()
                    : stack.PushZero<TTracingInst, OnFlag>();
            }
            else
            {
                pushResult = stack.PushUInt32<TTracingInst, OnFlag>(previousCallResult.Success.GetValueOrDefault() ? 1u : 0u);
            }
            if (pushResult != EvmExceptionType.None) return new(pushResult);

            if (TTracingInst.IsActive)
            {
                TraceOperationRemainingStateGas(in vmState.Gas);
                _txTracer.ReportGasUpdateForVmTrace(0, TGasPolicy.GetRemainingGas(vmState.Gas));
            }
            if (IsTracingActions)
            {
                _txTracer.ReportActionRemainingGas(TGasPolicy.GetRemainingGas(vmState.Gas));
            }
        }

        // CALL already expanded this range; returned output is clipped to the requested length.
        if (previousCallOutputLength > 0)
        {
            vmState.Memory.SaveAfterGas(in previousCallOutputDestination, ReturnDataBuffer.Span[..(int)previousCallOutputLength]);
        }

        if (TTracingInst.IsActive && previousCallResult.Success.HasValue)
        {
            TraceCallOutputWindow(in previousCallOutputDestination, _previousCallOutputWindowLength);
        }

        // Dispatch the bytecode interpreter.
        // The second generic parameter is selected based on whether the transaction tracer is cancelable:
        // - OffFlag is used when cancellation is not needed.
        // - OnFlag is used when cancellation is enabled.
        // This leverages the compile-time evaluation of TTracingInst to optimize away runtime checks.
        // Read from the value pinned at transaction start, which is also what chose the dispatch table.
        // Each arm returns its call directly, so the result is written into this method's return buffer rather than
        // into a temporary the switch expression's value would be copied from.
        if (DispatchFlags.Cancelable(_tracerFlags.IsCancelable))
            return RunByteCode<TTracingInst, OnFlag>(ref stack, ref gas);

        return RunByteCode<TTracingInst, OffFlag>(ref stack, ref gas);

    Empty:
        // Return an empty CallResult if there is no machine code to execute.
        return CallResult.Empty();
    }

    /// <summary>Runs the frame's bytecode through the opcode dispatch loop.</summary>
    [SkipLocalsInit]
    private CallResult RunByteCode<TTracingInst, TCancelable>(
        scoped ref EvmStack stack,
        scoped ref TGasPolicy gas)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        ReturnData = null;
        _returnDataScratch.ResetStaged();

        // May not be zero when resuming after a call.
        nint programCounter = VmState.ProgramCounter;
        EvmExceptionType exceptionType;
#if !ZK_EVM
        // A catch, not a filter: it runs only once dispatch has unwound, so callers' filters see the frame's operands.
        try
        {
#endif
            exceptionType = RunFrameCode<TTracingInst, TCancelable>(ref stack, ref gas, ref programCounter);
#if !ZK_EVM
        }
        catch
        {
            OnFrameExecutionFailed(ref stack);
            throw;
        }
#endif

        if (TTracingInst.IsActive
            && exceptionType == EvmExceptionType.None
            && ReturnData is null
            && stack.CodeLength != 0
            && (nuint)programCounter >= (nuint)stack.CodeLength
            && IsTracingImplicitStop)
        {
            if (TCancelable.IsActive && _txTracer.IsCancelled)
                ThrowOperationCanceledException();

            // Reading past non-empty code yields the zero byte, so trace its implicit STOP.
            TraceImplicitStop(_txTracer, TGasPolicy.GetRemainingGas(in gas), (int)programCounter, (int)stack.Head);
        }

        if (exceptionType is EvmExceptionType.None or EvmExceptionType.Stop or EvmExceptionType.Revert or EvmExceptionType.Suspend)
        {
            if (TTracingInst.IsActive && exceptionType == EvmExceptionType.Revert)
                _txTracer.ForEach<ITraceRevertFault, EvmExceptionType>(
                    static tracer => tracer.IsTracingInstructions, EvmExceptionType.Revert,
                    static (tracer, error) => tracer.ReportOperationError(error));
            if (TTracingInst.IsActive)
            {
                TraceOperationRemainingStateGas(in gas);
                EndInstructionTrace(TGasPolicy.GetRemainingGas(in gas));
            }
            if (IsTracingActions)
                _txTracer.ReportActionRemainingGas(TGasPolicy.GetRemainingGas(in gas));
            int stackHead = (int)stack.Head;
            VmState<TGasPolicy> state = VmState;
            state.ProgramCounter = (int)programCounter;
            state.DataStackHead = stackHead;
            OnFrameExecutionCompleted(state);
        }
        else
        {
            OnFrameExecutionFailed(ref stack);
            goto ReturnFailure;
        }

        Debug.Assert((exceptionType == EvmExceptionType.Suspend) == (ReturnData is VmState<TGasPolicy>),
            "CALL/CREATE stage a child frame exactly when they return Suspend.");
        if (exceptionType == EvmExceptionType.Suspend)
            return new CallResult(Unsafe.As<VmState<TGasPolicy>>(ReturnData!));
        if (exceptionType == EvmExceptionType.Revert)
            goto Revert;
        if (ReturnData is not null)
            goto DataReturn;

        return CallResult.Empty();

    DataReturn:
        Debug.Assert(ReturnData is byte[], "RETURN stages a byte array before stopping dispatch.");
        byte[] dataReturn = Unsafe.As<byte[]>(ReturnData);
        int dataReturnLength = _returnDataScratch.GetLength(dataReturn);
        return new CallResult(dataReturn.AsMemory(0, dataReturnLength), null);

    Revert:
        Debug.Assert(ReturnData is byte[], "REVERT stages a byte array before stopping dispatch.");
        byte[] revertData = Unsafe.As<byte[]>(ReturnData);
        int revertDataLength = _returnDataScratch.GetLength(revertData);
        return new CallResult(revertData.AsMemory(0, revertDataLength), null, shouldRevert: true, exceptionType);

    ReturnFailure:
        if (exceptionType == EvmExceptionType.OutOfGas)
        {
            TGasPolicy.ClearExecutionGas(ref gas);
            BlockContextReads |= BlockContextReads.OutOfGas;
        }

        return GetFailureReturn(TGasPolicy.GetRemainingGas(in gas), exceptionType);
    }


    private CallResult GetFailureReturn(ulong gasAvailable, EvmExceptionType exceptionType)
    {
        if (_tracerFlags.IsTracingInstructions) EndInstructionTrace(gasAvailable, exceptionType);

        return exceptionType switch
        {
            EvmExceptionType.OutOfGas or
            EvmExceptionType.BadInstruction or
            EvmExceptionType.StaticCallViolation or
            EvmExceptionType.StackOverflow or
            EvmExceptionType.StackUnderflow or
            EvmExceptionType.InvalidJumpDestination or
            EvmExceptionType.AccessViolation or
            EvmExceptionType.ReturnStackOverflow or
            EvmExceptionType.ReturnStackUnderflow => new(exceptionType),
            _ => throw new ArgumentOutOfRangeException(nameof(exceptionType), exceptionType, "")
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void StartInstructionTrace(Instruction instruction, ulong gasAvailable, int programCounter, in EvmStack stackValue, ulong? gasCost = null, int stackInputs = 0, int stackGrowth = 0)
        => StartInstructionTrace(_txTracer, instruction, gasAvailable, programCounter, (int)stackValue.Head, gasCost, stackInputs, stackGrowth);

    private void StartInstructionTrace(ITxTracer tracer, Instruction instruction, ulong gasAvailable, int programCounter, int stackHead, ulong? gasCost = null, int stackInputs = 0, int stackGrowth = 0)
    {
        VmState<TGasPolicy> vmState = VmState;
        _isInstructionTraceActive = true;
        tracer.StartOperation(programCounter, instruction, gasAvailable, vmState.Env);
        if (IsTracingOperationStateGas)
            tracer.ForEach<ITraceOperationStateGas, ulong>(
                static inner => inner.IsTracingInstructions, (ulong)Math.Max(0, TGasPolicy.GetStateReservoir(in vmState.Gas)),
                static (inner, reservoir) => inner.ReportOperationStateGasReservoir(reservoir));
        if (gasCost is ulong cost && IsTracingOperationStart)
            tracer.ForEach<ITraceOperationStart, (ulong Cost, int Head, int Inputs, int Growth)>(
                static inner => inner.IsTracingInstructions, (cost, stackHead, stackInputs, stackGrowth),
                static (inner, operation) => inner.ReportOperationStart(operation.Cost, operation.Head, operation.Inputs, operation.Growth));
        if (tracer.IsTracingMemory)
        {
            tracer.SetOperationMemory(vmState.Memory.GetTrace());
            tracer.SetOperationMemorySize(vmState.Memory.Size);
        }

        if (tracer.IsTracingStack)
        {
            // Slots hold words in limb layout; TraceStack reverses the ones the tracer reads into the
            // big-endian words the EVM shows.
            Memory<byte> slots = vmState.GetTracingStackMemory(stackHead);
            if (_tracedStackWords.Length < slots.Length)
            {
                _tracedStackWords = new byte[EvmStack.MaxStackSize * EvmStack.WordSize];
            }
            tracer.SetOperationStack(new TraceStack(slots, _tracedStackWords.AsMemory(0, slots.Length)));
        }

        if (tracer.IsTracingReturnData)
        {
            tracer.SetOperationReturnData(ReturnDataBuffer.Span);
        }
    }

    // Only opted-in inner tracers receive implicit STOP; the caller checks cancellation before unwrapping.
    private void TraceImplicitStop(ITxTracer tracer, ulong gasAvailable, int programCounter, int stackHead) =>
        tracer.ForEach<ITraceImplicitStop, (VirtualMachine<TGasPolicy> Machine, ulong Gas, int ProgramCounter, int StackHead)>(
            static implicitStopTracer => implicitStopTracer.IsTracingInstructions,
            (this, gasAvailable, programCounter, stackHead),
            static (implicitStopTracer, state) =>
            {
                state.Machine.StartInstructionTrace(implicitStopTracer, Instruction.STOP, state.Gas, state.ProgramCounter, state.StackHead);
                state.Machine.EndInstructionTrace(implicitStopTracer, state.Gas);
            });

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TraceStorageRefund(long refund)
    {
        if (DispatchFlags.ConstTracing && _txTracer.IsTracingInstructions)
            TraceStorageRefundCore(refund);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceStorageRefundCore(long refund) =>
        _txTracer.ForEach<ITraceOperationStorage, long>(
            static tracer => tracer.IsTracingInstructions, refund,
            static (tracer, value) => tracer.ReportStorageRefund(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TraceOperationGasCost(ulong gasCost)
    {
        if (DispatchFlags.ConstTracing && IsTracingOperationGasCost)
            TraceOperationGasCostCore(gasCost);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceOperationGasCostCore(ulong gasCost) =>
        _txTracer.ForEach<ITraceOperationGasCost, ulong>(
            static tracer => tracer.IsTracingInstructions, gasCost,
            static (tracer, cost) => tracer.ReportOperationGasCost(cost));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TraceOperationStateGasCost(long stateGasCost)
    {
        if (DispatchFlags.ConstTracing && IsTracingOperationStateGas)
            TraceOperationStateGasCostCore(stateGasCost);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceOperationStateGasCostCore(long stateGasCost) =>
        _txTracer.ForEach<ITraceOperationStateGas, long>(
            static tracer => tracer.IsTracingInstructions, stateGasCost,
            static (tracer, cost) => tracer.ReportOperationStateGasCost(cost));

    /// <summary>Reports the EIP-8037 state-gas reservoir that the action reported next is entered with.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void TraceActionStateGasReservoir(in TGasPolicy gas)
    {
        if (DispatchFlags.ConstTracing && IsTracingActionStateGas)
            _txTracer.ReportActionStateGasReservoir(TGasPolicy.GetStateReservoir(in gas));
    }

    /// <summary>Reports the EIP-8037 state-gas reservoir that the current opcode leaves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TraceOperationRemainingStateGas(in TGasPolicy gas)
    {
        if (DispatchFlags.ConstTracing && IsTracingOperationRemainingStateGas)
            TraceOperationRemainingStateGasCore(TGasPolicy.GetStateReservoir(in gas));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceOperationRemainingStateGasCore(long reservoir) =>
        _txTracer.ForEach<ITraceOperationRemainingStateGas, ulong>(
            static tracer => tracer.IsTracingInstructions, (ulong)Math.Max(0, reservoir),
            static (tracer, value) => tracer.ReportOperationRemainingStateGas(value));

    /// <summary>Reports the EIP-8037 state gas of <paramref name="frame"/>, which returns or reverts next.</summary>
    /// <param name="frame">The ending frame, before its state-gas refunds advanced to its parent are incorporated.</param>
    /// <param name="depositStateGas">
    /// The state gas a creation pays for its code deposit once its frame returns, from its reservoir first.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TraceActionStateGasUsed(VmState<TGasPolicy> frame, long depositStateGas = 0)
    {
        if (DispatchFlags.ConstTracing && IsTracingActionStateGasUsed)
            TraceActionStateGasUsedCore(
                TGasPolicy.GetStateGasUsed(in frame.Gas) - frame.InitialStateGasUsed - (frame.IsTopLevel ? _topLevelPreFrameStateGas : 0)
                - frame.StateGasRefundAdvanced + depositStateGas,
                TGasPolicy.GetStateReservoir(in frame.Gas) - depositStateGas);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceActionStateGasUsedCore(long stateGasUsed, long stateGasReservoir) =>
        _txTracer.ForEach<ITraceActionStateGasUsed, (long Used, ulong Reservoir)>(
            static tracer => tracer.IsTracingActions, (stateGasUsed, (ulong)Math.Max(0, stateGasReservoir)),
            static (tracer, state) => tracer.ReportActionStateGasUsed(state.Used, state.Reservoir));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TraceMemoryOperationGasCost(in UInt256 position, in UInt256 length, ulong additionalGas = 0)
    {
        if (DispatchFlags.ConstTracing && (IsTracingOperationGasCost || IsTracingOperationStart))
            TraceMemoryOperationGasCostCore(in position, in length, additionalGas);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceMemoryOperationGasCostCore(in UInt256 position, in UInt256 length, ulong additionalGas)
    {
        // Cost calculation changes Size, so diagnostics must not consume the execution's expansion.
        EvmPooledMemory memory = VmState.Memory;
        ulong memoryCost = memory.CalculateMemoryCost(in position, in length, out bool overflow);
        if (!overflow && memoryCost <= ulong.MaxValue - additionalGas)
        {
            TraceOperationGasCost(additionalGas + memoryCost);
            TraceOperationReady(additionalGas + memoryCost);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TraceOperationReady(ulong gasCost, string? error = null)
    {
        if (DispatchFlags.ConstTracing && IsTracingOperationStart)
            TraceOperationReadyCore(gasCost, error);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceOperationReadyCore(ulong gasCost, string? error) =>
        _txTracer.ForEach<ITraceOperationStart, (ulong Cost, string? Error)>(
            static tracer => tracer.IsTracingInstructions, (gasCost, error),
            static (tracer, operation) => tracer.ReportOperationReady(operation.Cost, operation.Error));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal ulong GetAccountAccessTraceGasCost(Address address, ulong baseCost, ulong extraCost = 0)
    {
        if (!Spec.UseHotAndColdStorage)
            return baseCost + extraCost;

        bool isCold = VmState.AccessTracker.IsCold(address) && !VmState.AccessTracker.IsPrewarmedPrecompile(address, Spec);
        ulong accessCost = isCold
            ? Spec.IsEip8038Enabled ? Eip8038Constants.ColdAccountAccess : GasCostOf.ColdAccountAccess
            : GasCostOf.WarmStateRead;
        return baseCost + accessCost + extraCost;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal ulong GetStorageLoadTraceGasCost(in StorageCell cell)
    {
        if (!Spec.UseHotAndColdStorage)
            return Spec.GasCosts.SLoadCost;

        return VmState.AccessTracker.IsCold(in cell)
            ? Spec.IsEip8038Enabled ? Eip8038Constants.ColdStorageAccess : GasCostOf.ColdSLoad
            : GasCostOf.WarmStateRead;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TraceActionErrorDetails(string error)
    {
        if (DispatchFlags.ConstTracing && IsTracingActions)
            TraceActionErrorDetailsCore(error);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceActionErrorDetailsCore(string error) => _txTracer.ReportActionErrorDetails(error);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void TraceInvalidOpcode(Instruction opcode) =>
        _txTracer.ReportActionErrorDetails($"invalid opcode: {InstructionNames.GetName(opcode)}", actionOnly: true);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void EndInstructionTrace(ulong gasAvailable, EvmExceptionType? evmExceptionType = null)
        => EndInstructionTrace(_txTracer, gasAvailable, evmExceptionType);

    private void EndInstructionTrace(ITxTracer tracer, ulong gasAvailable, EvmExceptionType? evmExceptionType = null)
    {
        if (!_isInstructionTraceActive)
        {
            if (evmExceptionType is not null)
            {
                tracer.ReportGasUpdateForVmTrace(0, gasAvailable);
                tracer.ReportOperationError(evmExceptionType.Value);
            }
            return;
        }

        _isInstructionTraceActive = false;
        tracer.ReportOperationRemainingGas(gasAvailable);
        if (evmExceptionType is not null)
            tracer.ReportOperationError(evmExceptionType.Value);
    }

    internal void AddLog(LogEntry logEntry)
    {
        VmState.AccessTracker.Logs.Add(logEntry);

        if (_tracerFlags.IsTracingLogs)
        {
            TxTracer.ReportLog(logEntry);
        }
    }

    /// <summary>Emits the standard EIP-7708 transfer log for a newly entered frame.</summary>
    /// <param name="currentState">The frame whose value transfer should be logged.</param>
    /// <remarks>
    /// An implementation that intercepts frame initialization can call this for a non-continuation frame
    /// when it takes responsibility for the normal frame-entry side effects.
    /// </remarks>
    protected unsafe void AddTransferLog(VmState<TGasPolicy> currentState) =>
        GetExecutionHandlers().TransferLog(this, currentState);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddTransferLog<TEip7708>(Address from, Address to, in UInt256 value)
        where TEip7708 : struct, IFlag
    {
        if (TEip7708.IsActive && !value.IsZero && from != to)
            AddLog(TransferLog.CreateTransfer(from, to, value));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddSelfDestructLog<TEip8037, TEip7708>(Address executingAccount, Address inheritor, in UInt256 value)
        where TEip8037 : struct, IFlag
        where TEip7708 : struct, IFlag
    {
        if (!TEip7708.IsActive || value.IsZero) return;

        if (executingAccount == inheritor)
        {
            AddLog(TEip8037.IsActive
                ? TransferLog.CreateBurn(executingAccount, value)
                : TransferLog.CreateSelfDestruct(executingAccount, value));
        }
        else
        {
            AddLog(TransferLog.CreateTransfer(executingAccount, inheritor, value));
        }
    }
}

/// <summary>
/// Non-generic VirtualMachine for backward compatibility with EthereumGasPolicy.
/// </summary>
[method: Experimental("NMEVM0001")]
public sealed class VirtualMachine(
    IBlockhashProvider? blockHashProvider,
    ISpecProvider? specProvider,
    ILogManager? logManager,
    FrameCodeRunner<EthereumGasPolicy>? frameCodeRunner = null,
    StorageReadCallRegistry? storageReadCallRegistry = null) : VirtualMachine<EthereumGasPolicy>(blockHashProvider, specProvider, logManager, frameCodeRunner, storageReadCallRegistry), IVirtualMachine
{
    /// <summary>Constructs a machine with a frame code runner and no storage-read registrations.</summary>
    public VirtualMachine(
        IBlockhashProvider? blockHashProvider,
        ISpecProvider? specProvider,
        ILogManager? logManager,
        FrameCodeRunner<EthereumGasPolicy>? frameCodeRunner)
        : this(blockHashProvider, specProvider, logManager, frameCodeRunner, null)
    {
    }

    /// <summary>A machine without a frame code runner.</summary>
    public VirtualMachine(IBlockhashProvider? blockHashProvider, ISpecProvider? specProvider, ILogManager? logManager)
        : this(blockHashProvider, specProvider, logManager, null, null)
    {
    }
}
