// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy> where TGasPolicy : struct, IGasPolicy<TGasPolicy>
{
    // Keeping this call boundary reduces guest execution cost.
    private const MethodImplOptions ExecutionHandlersInlining = MethodImplOptions.NoInlining;

    /// <remarks>
    /// Calls the body directly: a generic virtual call resolves through reflection metadata, which a guest built
    /// without reflection data does not have. An override of <see cref="ExecuteTransaction{TTracingInst}"/> is therefore
    /// not reached here.
    /// </remarks>
    public TransactionSubstate ExecuteTransaction(VmState<TGasPolicy> vmState, IWorldState worldState, ITxTracer txTracer) =>
        ExecuteTransactionCore<OffFlag>(vmState, worldState, txTracer);

    private IWorldState? _guestSlotsSource;
    private IGuestSlotStore? _guestSlots;

    /// <summary>The limbs of the beneficiary that COINBASE last pushed.</summary>
    internal AddressWordCache CoinbaseWordCache;

    /// <summary>The block's blob base fee and RANDAO mix in limb layout, which BLOBBASEFEE and PREVRANDAO push.</summary>
    /// <remarks>The block context holds them big-endian, which takes four byte reverses to push.</remarks>
    internal UInt256 BlobBaseFeeLimbs, PrevRandaoLimbs;

    partial void OnBlockExecutionContextSet()
    {
        BlobBaseFeeLimbs = new UInt256(_blockExecutionContext.BlobBaseFee.Bytes, isBigEndian: true);
        PrevRandaoLimbs = new UInt256(_blockExecutionContext.PrevRandao.Bytes, isBigEndian: true);
    }

    /// <summary>The world state as a <see cref="IGuestSlotStore"/>, or null when it is not one.</summary>
    /// <remarks>Resolved once per world state: a type test against an interface walks the type's interfaces.</remarks>
    internal IGuestSlotStore? GuestSlots
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            IWorldState worldState = _worldState;
            if (!ReferenceEquals(worldState, _guestSlotsSource))
            {
                _guestSlots = worldState as IGuestSlotStore;
                _guestSlotsSource = worldState;
            }

            return _guestSlots;
        }
    }

    // Cache the dispatch tables in plain per-TGasPolicy statics: the guest executes a single fork, and
    // ConditionalWeakTable (used by the std build) relies on GC dependent-handles the zkEVM guest can't map.
    private static OpcodeTable? _opcodeTable;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static OpcodeTable GetOpcodeTable() => _opcodeTable ??= new();

    /// <inheritdoc/>
    /// <remarks>The guest is compiled ahead of time, so a rebuilt table has no promoted code to capture.</remarks>
    private partial bool ShouldRefreshOpcodes() => false;

    /// <inheritdoc/>
    /// <remarks>The guest compiles no action-tracing dispatch tables.</remarks>
    private partial bool ShouldRefreshActionOpcodes() => false;

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs SLOAD on the guest handler.</summary>
    /// <remarks>Built apart from the shared table, which keeps the handlers of the first fork it prepares.</remarks>
    internal static bool LoadsStorageThroughGuestHandlerForTests(IReleaseSpec spec) =>
        UsesGuestStorageHandlerForTests(spec, Instruction.SLOAD);

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs BLOBHASH on the guest handler.</summary>
    internal static bool ReadsBlobHashesThroughGuestHandlerForTests(IReleaseSpec spec) =>
        (nint)GenerateOpcodeHandlers<OffFlag, OffFlag>(spec)[(int)Instruction.BLOBHASH] == (nint)AsTableEntry(&RawCalliHelper.ExecuteBlobHash);

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs SSTORE on the guest handler.</summary>
    internal static bool StoresStorageThroughGuestHandlerForTests(IReleaseSpec spec) =>
        UsesGuestStorageHandlerForTests(spec, Instruction.SSTORE);

    private static bool UsesGuestStorageHandlerForTests(IReleaseSpec spec, Instruction opcode)
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers = GenerateOpcodeHandlers<OffFlag, OffFlag>(spec);
        nint expected = (opcode, spec.IsEip8038Enabled, spec.IsEip8360Enabled) switch
        {
            (Instruction.SSTORE, true, _) => (nint)AsTableEntry(&RawCalliHelper.ExecuteSStore<Eip8038On>),
            (Instruction.SSTORE, false, _) => (nint)AsTableEntry(&RawCalliHelper.ExecuteSStore<Eip8038Off>),
            (Instruction.SLOAD, true, true) => (nint)AsTableEntry(&RawCalliHelper.ExecuteSLoad<Eip8038On, OnFlag>),
            (Instruction.SLOAD, true, false) => (nint)AsTableEntry(&RawCalliHelper.ExecuteSLoad<Eip8038On, OffFlag>),
            (Instruction.SLOAD, false, true) => (nint)AsTableEntry(&RawCalliHelper.ExecuteSLoad<Eip8038Off, OnFlag>),
            (Instruction.SLOAD, false, false) => (nint)AsTableEntry(&RawCalliHelper.ExecuteSLoad<Eip8038Off, OffFlag>),
            _ => 0
        };
        return expected != 0 && (nint)handlers[(int)opcode] == expected;
    }

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs MCOPY on the guest handler.</summary>
    internal static bool CopiesMemoryThroughGuestHandlerForTests(IReleaseSpec spec) =>
        (nint)GenerateOpcodeHandlers<OffFlag, OffFlag>(spec)[(int)Instruction.MCOPY] == (nint)AsTableEntry(&RawCalliHelper.ExecuteMCopyInsideMemory);

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs SELFBALANCE on the guest handler.</summary>
    internal static bool ReadsSelfBalanceThroughGuestHandlerForTests(IReleaseSpec spec) =>
        (nint)GenerateOpcodeHandlers<OffFlag, OffFlag>(spec)[(int)Instruction.SELFBALANCE] == (nint)AsTableEntry(&RawCalliHelper.ExecuteSelfBalance);

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs <paramref name="opcode"/>, a context word, on the guest handler.</summary>
    /// <remarks>The guest handler falls back to the shared one, so only the table shows that it is installed.</remarks>
    internal static bool PushesContextWordThroughGuestHandlerForTests(IReleaseSpec spec, Instruction opcode) =>
        (nint)GenerateOpcodeHandlers<OffFlag, OffFlag>(spec)[(int)opcode] == opcode switch
        {
            Instruction.COINBASE => (nint)AsTableEntry(&RawCalliHelper.ExecutePushAddressWord<RawCalliHelper.CoinbaseWord>),
            Instruction.TIMESTAMP => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.TimestampWord>),
            Instruction.NUMBER => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.NumberWord>),
            Instruction.PREVRANDAO => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.PrevRandaoWord>),
            Instruction.GASLIMIT => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.GasLimitWord>),
            Instruction.CHAINID => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.ChainIdWord>),
            Instruction.BASEFEE => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.BaseFeeWord>),
            Instruction.BLOBBASEFEE => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.BlobBaseFeeWord>),
            Instruction.SLOTNUM => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.SlotNumWord>),
            Instruction.ADDRESS => (nint)AsTableEntry(&RawCalliHelper.ExecutePushAddressWord<RawCalliHelper.AddressWord>),
            Instruction.ORIGIN => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.OriginWord>),
            Instruction.CALLER => (nint)AsTableEntry(&RawCalliHelper.ExecutePushAddressWord<RawCalliHelper.CallerWord>),
            Instruction.CALLVALUE => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.CallValueWord>),
            Instruction.GASPRICE => (nint)AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.GasPriceWord>),
            _ => throw new ArgumentOutOfRangeException(nameof(opcode))
        };

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs BLOCKHASH on the guest handler.</summary>
    /// <remarks>The guest handler falls back to the shared one, so only the table shows that it is installed.</remarks>
    internal static bool HashesBlockThroughGuestHandlerForTests(IReleaseSpec spec) =>
        (nint)GenerateOpcodeHandlers<OffFlag, OffFlag>(spec)[(int)Instruction.BLOCKHASH] == (nint)AsTableEntry(&RawCalliHelper.ExecuteBlockHash);

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs CALL, CALLCODE, STATICCALL and DELEGATECALL on the guest handler.</summary>
    /// <remarks>Built apart from the shared table, which keeps the handlers of the first fork it prepares.</remarks>
    internal static bool CallsThroughGuestHandlerForTests(IReleaseSpec spec)
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers = GenerateOpcodeHandlers<OffFlag, OffFlag>(spec);
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] guest = new delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[handlers.Length];
        if (SpecFlags.Eip8038(spec))
            SetCallHandlers<OnFlag, Eip8038On>(guest);
        else
            SetCallHandlers<OffFlag, Eip8038Off>(guest);

        foreach (Instruction opcode in (ReadOnlySpan<Instruction>)[Instruction.CALL, Instruction.CALLCODE, Instruction.STATICCALL, Instruction.DELEGATECALL])
        {
            if ((nint)handlers[(int)opcode] != (nint)guest[(int)opcode]) return false;
        }

        return true;
    }

    /// <summary>Whether a fresh untraced table for <paramref name="spec"/> runs DUPN, SWAPN and EXCHANGE on the guest handlers.</summary>
    internal static bool RunsEip8024StackOpsThroughGuestHandlersForTests(IReleaseSpec spec)
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers = GenerateOpcodeHandlers<OffFlag, OffFlag>(spec);
        return (nint)handlers[(int)Instruction.DUPN] == (nint)AsTableEntry(&RawCalliHelper.ExecuteDupN)
            && (nint)handlers[(int)Instruction.SWAPN] == (nint)AsTableEntry(&RawCalliHelper.ExecuteSwapN)
            && (nint)handlers[(int)Instruction.EXCHANGE] == (nint)AsTableEntry(&RawCalliHelper.ExecuteExchange);
    }

    public object? ReturnData;

    /// <summary>The largest nested RETURN/REVERT output staged in the reused scratch buffer.</summary>
    /// <remarks>
    /// The guest has no GC, so a copy per output would grow the heap with the gas spent on outputs rather than with the
    /// largest one. Memory gas keeps every output far below this; it only keeps the power-of-two growth in range.
    /// </remarks>
    private const int MaxRetainedReturnDataLength = 1 << 30;

    /// <inheritdoc/>
    /// <remarks>A reverted output, or code above the EIP-170 limit, is never deposited, so it can share the nested-output scratch.</remarks>
    private partial bool IsUndeployableCreateOutput(int length, bool isRevert) => isRevert || (Spec.LimitCodeSize && length > Spec.MaxCodeSize);

    /// <summary>
    /// Inline handling of a CALL whose target is a precompile. Precompiles run
    /// no bytecode, so instead of handing a child frame to the ExecuteTransaction
    /// dispatch loop we run the precompile and resume the calling frame here.
    /// Mirrors the loop's frame-finished handling for the (non-create) case.
    /// </summary>
    /// <remarks>Omits the action-end/revert tracing the mainline return does; the guest never action-traces.</remarks>
    [SkipLocalsInit]
    internal EvmExceptionType InlinePrecompileCall<TTracingInst>(
        ExecutionEnvironment callEnv,
        TGasPolicy childGas,
        long outputDestination,
        long outputLength,
        ExecutionType executionType,
        bool isStatic,
        scoped in Snapshot snapshot,
        scoped ref EvmStack stack,
        bool newAccountCharged)
        where TTracingInst : struct, IFlag
    {
        VmState<TGasPolicy> parent = _currentState;
        VmState<TGasPolicy> child = VmState<TGasPolicy>.RentFrame(
            FrameCache,
            gas: childGas,
            outputDestination: outputDestination,
            outputLength: outputLength,
            executionType: executionType,
            isStatic: isStatic,
            isCreateOnPreExistingAccount: false,
            env: callEnv,
            stateForAccessLists: in parent.AccessTracker,
            snapshot: in snapshot,
            newAccountCharged: newAccountCharged);

        CallResult callResult = ExecutePrecompile(child, isTracingActions: false, out Exception? failure, out _);

        if (failure is not null)
        {
            // Precompile hard failure (out of gas): mirror HandleFailure + PopAndRestoreParentState.
            _worldState.Restore(child.Snapshot);
            VirtualMachineStatics.RestoreRipemdTouch(_worldState, BlockExecutionContext.Spec, _shouldRestoreRipemdTouch);
            RemoveAdvancedStateGasRefund(child, ref child.Gas);
            TGasPolicy.RestoreChildStateGasOnHalt(ref parent.Gas, in child.Gas);
            // EIP-8037: the failed call did not create its (dead) recipient; refund NEW_ACCOUNT.
            if (child.NewAccountCharged)
                CreditStateGasRefund(ref parent.Gas, TGasPolicy.GetNewAccountStateCost());
            child.Dispose();
            ReturnDataBuffer = default;
            return stack.PushZero<TTracingInst, OnFlag>();
        }

        bool reverted = callResult.ShouldRevert;
        if (!reverted)
        {
            IncorporateChildStateGasRefunds(child);
            TGasPolicy.Refund(ref parent.Gas, in child.Gas);
            TGasPolicy.RepayStateGasSpill(ref parent.Gas);
        }
        else
        {
            TGasPolicy.UpdateGasUp(ref parent.Gas, TGasPolicy.GetRemainingGas(in child.Gas));
            RemoveAdvancedStateGasRefund(child, ref child.Gas);
            TGasPolicy.RestoreChildStateGas(ref parent.Gas, in child.Gas);
            // EIP-8037: the reverted call did not create its (dead) recipient; refund NEW_ACCOUNT.
            if (child.NewAccountCharged)
                CreditStateGasRefund(ref parent.Gas, TGasPolicy.GetNewAccountStateCost());
        }

        ReturnDataBuffer = callResult.Output;
        EvmExceptionType push = stack.PushBytes<TTracingInst>(
            (reverted ? StatusCode.FailureBytes : StatusCode.SuccessBytes).Span);

        if (push == EvmExceptionType.None && outputLength > 0 && callResult.Output.Length > 0)
        {
            ReadOnlySpan<byte> output = callResult.Output.Span[..Math.Min(callResult.Output.Length, (int)outputLength)];
            UInt256 dest = (ulong)outputDestination;
            if (!TGasPolicy.UpdateMemoryCost(ref parent.Gas, in dest, (ulong)output.Length, ref parent.Memory))
            {
                push = EvmExceptionType.OutOfGas;
            }
            else
            {
                parent.Memory.SaveAfterGas(in dest, output);
            }
        }

        if (reverted)
        {
            _worldState.Restore(child.Snapshot);
            VirtualMachineStatics.RestoreRipemdTouch(_worldState, BlockExecutionContext.Spec, _shouldRestoreRipemdTouch);
        }
        else
        {
            // The precompile succeeded, so its state is committed even when `push` was just set to
            // OutOfGas by the output-copy memory expansion above. Per EIP-2929 the warm/cold access
            // set is not reverted on call failure, and any account-state changes are still guarded by
            // the enclosing transaction snapshot, which unwinds them if the parent frame later halts.
            child.CommitToParent(parent);
        }
        child.Dispose();
        return push;
    }

    /// <summary>
    /// Runs a STATICCALL, a DELEGATECALL or a value-less CALL or CALLCODE to <paramref name="precompile"/> in the calling frame, with no child frame,
    /// environment or snapshot, as the host's inline STATICCALL does.
    /// </summary>
    /// <typeparam name="TTargetIsExecuting">Whether <paramref name="target"/> is the executing account, which is never dead: it has code, or a nonce while its code is created (EIP-161).</typeparam>
    /// <param name="target">The account the call runs as: the precompile itself, or the calling account for DELEGATECALL and CALLCODE.</param>
    /// <param name="succeeded">Whether the precompile succeeded, which the call's status reports.</param>
    /// <returns>Whether the call ran here; if not, nothing was charged or changed and it takes the frame path.</returns>
    /// <remarks>
    /// A value-less call changes no state but the touch of its target, which matters only to an existing empty account
    /// (EIP-158), and only once the precompile succeeds: a failed call would revert it. The block access list entry
    /// comes from the code lookup. The EIP-8151 ecrecover takes the frame path.
    /// <see cref="CanExecutePrecompileCallDirectly"/> also excludes every RIPEMD-160 call, for the touch of an empty
    /// account at its address, which outlives a failed call (EIP-161) as the frame path replays it; here only a call
    /// that touches such an account takes the frame path. This method does not call
    /// <see cref="CanExecutePrecompileCallDirectly"/>, so an override of it does not apply here.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRunPrecompileInCaller<TTargetIsExecuting>(
        IPrecompile precompile,
        Address target,
        ref TGasPolicy gas,
        ulong childGasLimit,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        in UInt256 outputOffset,
        in UInt256 outputLength,
        out bool succeeded)
        where TTargetIsExecuting : struct, IFlag
    {
        if (IsTracingActions || IsEip8151EcRecover(precompile, Spec))
        {
            succeeded = false;
            return false;
        }

        IReleaseSpec spec = Spec;
        // Read before the precompile runs, as the frame path reads it.
        bool touches = !spec.IsEip158Enabled || (!TTargetIsExecuting.IsActive && _worldState.AccountExists(target) && _worldState.IsDeadAccount(target));
        if (touches && target.Equals(VirtualMachineStatics.Ripemd160Address))
        {
            succeeded = false;
            return false;
        }

        ref EvmPooledMemory memory = ref VmState.Memory;
        ReadOnlyMemory<byte> callData = LoadPrecompileInput(ref memory, in dataOffset, in dataLength);
        TGasPolicy childGas = TGasPolicy.CreateChildFrameGas(ref gas, childGasLimit);
        ReadOnlyMemory<byte> outputData;
        if (!TGasPolicy.TryConsumePrecompileGas(ref childGas, precompile, callData, spec))
        {
            goto Failed;
        }

        if (precompile is IdentityPrecompile)
        {
            outputData = EvmPooledMemory.IsSwizzled ? callData : CopyToPrecompileScratch(callData.Span);
        }
        else
        {
            if (!(TryRunPrecompileDirectly(precompile, callData, spec, out Result<byte[]> output) && output))
            {
                TGasPolicy.ClearExecutionGas(ref childGas);
                goto Failed;
            }

            outputData = output.Data;
        }

        if (touches)
            _worldState.AddToBalanceAndCreateIfNotExists(target, UInt256.Zero, spec);

        TGasPolicy.Refund(ref gas, in childGas);
        ReturnDataBuffer = outputData;
        int copyLength = outputData.Length;
        if (outputLength < (UInt256)copyLength)
            copyLength = (int)outputLength.u0;
        if (copyLength > 0)
            memory.SaveAfterGas(in outputOffset, outputData.Span[..copyLength]);

        succeeded = true;
        return true;

    Failed:
        TGasPolicy.RestoreChildStateGasOnHalt(ref gas, in childGas);
        ReturnDataBuffer = default;
        succeeded = false;
        return true;
    }

    /// <summary>
    /// Runs a CALL or CALLCODE that moves <paramref name="callValue"/> from <paramref name="caller"/> to <paramref name="precompile"/>
    /// at <paramref name="target"/> in the calling frame, with no child frame, environment or snapshot.
    /// </summary>
    /// <returns>Whether the call ran here, with its status pushed; if not, nothing was charged or changed and it takes the frame path.</returns>
    /// <remarks>
    /// The precompile reads no state, so it runs first, and the transfer, its EIP-7708 log and the credit of the target are
    /// made only once it succeeds. That is the state the frame path leaves, which makes them first and reverts them all
    /// when the precompile fails. A failed call gives back the new-account state gas the call charged for the target
    /// (EIP-8037). A CALLCODE moves the value from the executing account to itself, which the log leaves out as the
    /// frame path does. The precompiles <see cref="CanExecutePrecompileCallDirectly"/> excludes and traced runs take
    /// the frame path.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRunValuePrecompileInCaller<TTracingInst>(
        IPrecompile precompile,
        Address caller,
        Address target,
        in UInt256 callValue,
        ref TGasPolicy gas,
        ulong childGasLimit,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        in UInt256 outputOffset,
        in UInt256 outputLength,
        bool newAccountCharged,
        ref EvmStack stack,
        out EvmExceptionType result)
        where TTracingInst : struct, IFlag
    {
        IReleaseSpec spec = Spec;
        if (TTracingInst.IsActive || IsTracingActions || !CanExecutePrecompileCallDirectly(precompile, target))
        {
            result = default;
            return false;
        }

        ref EvmPooledMemory memory = ref VmState.Memory;
        ReadOnlyMemory<byte> callData = LoadPrecompileInput(ref memory, in dataOffset, in dataLength);
        TGasPolicy childGas = TGasPolicy.CreateChildFrameGas(ref gas, childGasLimit);
        ReadOnlyMemory<byte> outputData;
        if (!TGasPolicy.TryConsumePrecompileGas(ref childGas, precompile, callData, spec))
            goto Failed;

        if (precompile is IdentityPrecompile)
        {
            outputData = EvmPooledMemory.IsSwizzled ? callData : CopyToPrecompileScratch(callData.Span);
        }
        else
        {
            if (!(TryRunPrecompileDirectly(precompile, callData, spec, out Result<byte[]> output) && output))
            {
                TGasPolicy.ClearExecutionGas(ref childGas);
                goto Failed;
            }

            outputData = output.Data;
        }

        _worldState.SubtractFromBalance(caller, in callValue, spec);
        if (spec.IsEip7708Enabled) AddTransferLog<OnFlag>(caller, target, in callValue);
        _worldState.AddToBalanceAndCreateIfNotExists(target, in callValue, spec);

        TGasPolicy.Refund(ref gas, in childGas);
        TGasPolicy.RepayStateGasSpill(ref gas);
        ReturnDataBuffer = outputData;
        int copyLength = outputData.Length;
        if (outputLength < (UInt256)copyLength)
            copyLength = (int)outputLength.u0;
        result = stack.PushBytes<TTracingInst>(StatusCode.SuccessBytes.Span);
        if (result == EvmExceptionType.None && copyLength > 0)
            memory.SaveAfterGas(in outputOffset, outputData.Span[..copyLength]);
        return true;

    Failed:
        TGasPolicy.RestoreChildStateGasOnHalt(ref gas, in childGas);
        if (newAccountCharged)
            CreditStateGasRefund(ref gas, TGasPolicy.GetNewAccountStateCost());
        ReturnDataBuffer = default;
        result = stack.PushZero<TTracingInst, OnFlag>();
        return true;
    }

    /// <summary>Reads call input in the natural byte order that precompiles consume.</summary>
    /// <remarks>Converting swizzled input into the VM's reusable scratch also gives ID a return buffer independent of EVM memory.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlyMemory<byte> LoadPrecompileInput(ref EvmPooledMemory memory, in UInt256 offset, in UInt256 length)
    {
        if (!EvmPooledMemory.IsSwizzled) return memory.LoadAfterGas(in offset, in length);
        Span<byte> source = memory.LoadLaidOutSpanAfterGas(in offset, in length);
        Memory<byte> input = RentPrecompileScratch(source.Length);
        SwizzledMemory.Read(ref MemoryMarshal.GetReference(source), input.Span);
        return input;
    }

    /// <summary>The deepest frame <see cref="TryRunStagedFrameNested"/> runs; a deeper one goes through the frame loop.</summary>
    /// <remarks>Each nested frame holds a few native frames of its caller, so the depth bounds the native stack.</remarks>
    private const int MaxNestedCallDepth = 16;

    /// <summary>
    /// Runs the frame a CALL or CREATE staged to completion inside its caller's dispatch chain, then resumes the caller
    /// as <see cref="ExecuteCall{TTracingInst}"/> would: the result pushed and the output copied.
    /// </summary>
    /// <param name="stack">The caller's stack, its head current.</param>
    /// <param name="resumeResult">What resuming the caller came to; anything but <c>None</c> halts it.</param>
    /// <returns>Whether the child ran here; if not, the caller's chain leaves with the child staged, as without nesting.</returns>
    /// <remarks>
    /// The frame loop would otherwise take the caller off its chain, enter the child, and on its return restore the
    /// caller's stack and enter its chain again. Only an untraced run nests: tracers observe the loop's order of events.
    /// The caller's chain chose its handlers for the gas it had before the call. If they skip gas tests and it now has
    /// too little for them (<see cref="TestsEveryCharge"/>), the chain leaves with <c>Suspend</c> and nothing staged, and
    /// <see cref="RunFrameCode{TTracingInst, TCancelable}"/> enters it again on the handlers that gas allows. A chain on
    /// the shared handlers continues on them: the call leaves it no more gas than it had.
    /// </remarks>
    internal bool TryRunStagedFrameNested(ref EvmStack stack, out EvmExceptionType resumeResult)
    {
        VmState<TGasPolicy> child = Unsafe.As<VmState<TGasPolicy>>(ReturnData!);
        if (IsTracingActions || child.Env.CallDepth > MaxNestedCallDepth)
        {
            resumeResult = EvmExceptionType.Suspend;
            return false;
        }

        bool callerTestsEveryCharge = _chainTestsEveryCharge;
        ReturnData = null;
        _stateStack.Push(_currentState);
        _currentState = child;
        _previousCallResult = default;
        nuint previousCallOutputLength = 0;
        RunFrames<OffFlag>(_stateStack.Count, ref previousCallOutputLength, out _);

        // As RunByteCode starts the caller again: nothing staged yet.
        ReturnData = null;
        _returnDataScratch.ResetStaged();

        resumeResult = EvmExceptionType.None;
        if (_previousCallResult.Success.HasValue)
        {
            resumeResult = _previousCallResult.CreatedAddress is { } createdAddress
                ? stack.PushAddress<OffFlag>(createdAddress)
                : stack.PushUInt32<OffFlag, OnFlag>(_previousCallResult.Success.GetValueOrDefault() ? 1u : 0u);
            if (resumeResult != EvmExceptionType.None)
                return true;
        }

        // CALL already expanded this range; returned output is clipped to the requested length.
        if (previousCallOutputLength > 0)
            _currentState.Memory.SaveAfterGas(in _previousCallOutputDestination, ReturnDataBuffer.Span[..(int)previousCallOutputLength]);

        _chainTestsEveryCharge = callerTestsEveryCharge;
        if (!callerTestsEveryCharge && TestsEveryCharge(GetExecutionGas(ref _currentState.Gas), stack.CodeLength))
            resumeResult = EvmExceptionType.Suspend;

        return true;
    }
}
