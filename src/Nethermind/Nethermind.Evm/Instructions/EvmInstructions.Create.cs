// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.Evm.State;
using static Nethermind.Evm.VirtualMachineStatics;

namespace Nethermind.Evm;

/// <summary>
/// Contains implementations for EVM instructions including contract creation (CREATE and CREATE2).
/// </summary>
public static partial class EvmInstructions
{
    private static readonly ReadOnlyMemory<byte> _emptyMemory = default;
    /// <summary>
    /// Interface for CREATE opcode types.
    /// Implementations must specify the <see cref="ExecutionType"/> to distinguish between CREATE and CREATE2.
    /// </summary>
    public interface IOpCreate
    {
        /// <summary>
        /// Gets the execution type corresponding to the create operation.
        /// </summary>
        abstract static ExecutionType ExecutionType { get; }

        /// <summary>
        /// Whether the address derives from a salt and the init-code hash, so the opcode pops a salt and pays
        /// <see cref="GasCostOf.Sha3Word"/> per init-code word.
        /// </summary>
        abstract static bool IsSalted { get; }

        /// <summary>Whether the creation is an EIP-8360 <c>TCREATE</c>, whose account lasts for one transaction.</summary>
        abstract static bool IsTransient { get; }

        /// <summary>Whether the handler consults the opcode hooks of the virtual machine it runs on.</summary>
        /// <remarks>
        /// Only <see cref="CreateWithOpcodeHooks{TOpCreate}"/> sets it, and only a machine whose
        /// <see cref="VirtualMachine{TGasPolicy}.HasOpcodeHooks"/> is set dispatches to it, so the handlers of every other
        /// machine are compiled without the hooks.
        /// </remarks>
        static virtual bool HasOpcodeHooks => false;
    }

    /// <summary>A creation opcode whose handler consults the opcode hooks of the virtual machine it runs on.</summary>
    /// <typeparam name="TOpCreate">The creation opcode the handler runs.</typeparam>
    internal struct CreateWithOpcodeHooks<TOpCreate> : IOpCreate
        where TOpCreate : struct, IOpCreate
    {
        public static ExecutionType ExecutionType => TOpCreate.ExecutionType;
        public static bool IsSalted => TOpCreate.IsSalted;
        public static bool IsTransient => TOpCreate.IsTransient;
        public static bool HasOpcodeHooks => true;
    }

    /// <summary>
    /// Implements the basic contract creation opcode.
    /// </summary>
    public struct OpCreate : IOpCreate
    {
        /// <summary>
        /// Gets the execution type for the CREATE opcode.
        /// </summary>
        public static ExecutionType ExecutionType => ExecutionType.CREATE;
        public static bool IsSalted => false;
        public static bool IsTransient => false;
    }

    /// <summary>
    /// Implements the CREATE2 opcode, which allows for deterministic contract address generation.
    /// </summary>
    public struct OpCreate2 : IOpCreate
    {
        /// <summary>
        /// Gets the execution type for the CREATE2 opcode.
        /// </summary>
        public static ExecutionType ExecutionType => ExecutionType.CREATE2;
        public static bool IsSalted => true;
        public static bool IsTransient => false;
    }

    /// <summary>
    /// Implements the EIP-8360 TCREATE opcode, which creates a contract whose code, nonce and storage last for one transaction.
    /// </summary>
    public struct OpTCreate : IOpCreate
    {
        /// <summary>
        /// Gets the execution type for the TCREATE opcode.
        /// </summary>
        public static ExecutionType ExecutionType => ExecutionType.TCREATE;
        public static bool IsSalted => true;
        public static bool IsTransient => true;
    }

    /// <summary>
    /// Implements the CREATE/CREATE2/TCREATE opcode, handling new contract deployment.
    /// This method performs validation, gas and memory cost calculations, state updates,
    /// and delegates execution to a new call frame for the contract's initialization code.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy implementation.</typeparam>
    /// <typeparam name="TOpCreate">The type of create operation (<see cref="OpCreate"/>, <see cref="OpCreate2"/> or <see cref="OpTCreate"/>).</typeparam>
    /// <typeparam name="TTracingInst">Tracing instructions type used for instrumentation if active.</typeparam>
    /// <typeparam name="TSpec">The fork rules the opcode table specialized this handler on.</typeparam>
    /// <param name="vm">The current virtual machine instance.</param>
    /// <param name="stack">Reference to the EVM stack.</param>
    /// <param name="gas">Reference to the gas state.</param>
    /// <returns>An <see cref="EvmExceptionType"/> indicating success or the type of exception encountered.</returns>
    [SkipLocalsInit]
    internal static EvmExceptionType InstructionCreate<TGasPolicy, TOpCreate, TTracingInst, TEip8037, TSpec>(
        ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCreate : struct, IOpCreate
        where TTracingInst : struct, IFlag
        where TEip8037 : struct, IFlag
        where TSpec : struct, ICreateSpec
    {
        vm.MetricsCounters.IncrementCreates();

        bool isTransientCreate = TOpCreate.IsTransient;

        // EIP-8360: CREATE2 halts in the context of a TCREATE account, before any check that could push zero.
        if (TSpec.IsEip8360Enabled && TOpCreate.ExecutionType == ExecutionType.CREATE2 && vm.VmState.IsTransientCreateContext)
        {
            goto BadInstruction;
        }

        // Obtain the current EVM specification and check if the call is static (static calls cannot create contracts).
        IReleaseSpec spec = vm.Spec;
        if (vm.VmState.IsStatic)
        {
            if (TTracingInst.IsActive) TraceCreateWriteProtection<TGasPolicy, TOpCreate>(vm, in stack, TEip8037.IsActive);
            goto StaticCallViolation;
        }

        Debug.Assert(vm.ReturnData is null, "Dispatch clears staged output before entering an opcode chain.");
        ExecutionEnvironment env = vm.VmState.Env;
        IWorldState state = vm.WorldState;

        // Pop parameters off the stack: value to transfer, memory position for the initialization code,
        // and the length of the initialization code.
        if (!stack.PopUInt256(out UInt256 value, out UInt256 memoryPositionOfInitCode, out UInt256 initCodeLength))
            goto StackUnderflow;

        Span<byte> salt = default;
        // For CREATE2 and TCREATE, an extra salt value is required. Use type check to differentiate.
        if (TOpCreate.IsSalted)
        {
            if (!stack.PopWord256(out salt))
                goto StackUnderflow;
        }

        // EIP-3860: Limit the maximum size of the initialization code.
        bool isEip3860 = TSpec.IsEip3860Enabled;
        if (isEip3860)
        {
            if (initCodeLength > spec.MaxInitCodeSize)
            {
                if (TTracingInst.IsActive)
                    TraceCreateInitCodeSizeError<TGasPolicy, TOpCreate>(vm, in memoryPositionOfInitCode, in initCodeLength, TEip8037.IsActive);
                goto OutOfGas;
            }
        }

        ulong initCodeWords = EvmCalculations.Div32Ceiling(in initCodeLength, out bool outOfGas);
        if (outOfGas)
            goto OutOfGas;

        if (TTracingInst.IsActive)
            TraceCreateGasCost<TGasPolicy, TOpCreate>(vm, in gas, TEip8037.IsActive, in memoryPositionOfInitCode, in initCodeLength, initCodeWords);

        if (!TSpec.TryConsumeCreateGas<TGasPolicy, TEip8037, TOpCreate>(ref gas, spec, initCodeWords))
            goto OutOfGas;

        // Update memory gas cost based on the required memory expansion for the init code.
        if (!TGasPolicy.UpdateMemoryCost(ref gas, in memoryPositionOfInitCode, in initCodeLength, ref vm.VmState.Memory))
            goto OutOfGas;

        CreatePrecheck precheck = default;

        // A machine with opcode hooks sees a value-bearing creation, with the address it derives, before the depth,
        // balance and nonce checks, so its init code is loaded and its address derived ahead of them. A zero-value
        // creation raises no precheck and keeps those rejections ahead of the load and the address hashing.
        if (TOpCreate.HasOpcodeHooks && !value.IsZero)
        {
            if (!TryPrepareCreatePrecheck<TGasPolicy, TOpCreate>(
                vm,
                state,
                env.ExecutingAccount,
                in value,
                in memoryPositionOfInitCode,
                in initCodeLength,
                salt,
                out precheck))
                goto OutOfGas;

            if (precheck.RevertData is { } precheckRevert)
            {
                if (!TEip8037.IsActive && vm.IsTracingActions)
                    TraceRevertedCreatePrecheck<TGasPolicy, TOpCreate, TSpec>(vm, gas, in value, precheck.Address!, precheck.InitCode, precheckRevert);

                vm.ReturnDataBuffer = precheckRevert;
                return stack.PushZero<TTracingInst, OnFlag>();
            }
        }

        // Verify call depth does not exceed the maximum allowed. If exceeded, return early with empty data.
        // This guard ensures we do not create nested contract calls beyond EVM limits.
        if (env.CallDepth >= MaxCallDepth)
        {
            if (!TEip8037.IsActive && vm.IsTracingActions)
                TraceRejectedCreate<TGasPolicy, TOpCreate, TSpec>(vm, gas, in value, in memoryPositionOfInitCode, in initCodeLength, salt, EvmExceptionType.CallDepthExceeded);

            vm.ReturnDataBuffer = default;
            return stack.PushZero<TTracingInst, OnFlag>();
        }

        // Check that the executing account has sufficient balance to transfer the specified value.
        UInt256 balance = state.GetBalance(env.ExecutingAccount);
        if (value <= balance) state.NoteMinimumBalance(env.ExecutingAccount, in value);
        if (value > balance)
        {
            if (!TEip8037.IsActive && vm.IsTracingActions)
                TraceRejectedCreate<TGasPolicy, TOpCreate, TSpec>(vm, gas, in value, in memoryPositionOfInitCode, in initCodeLength, salt, EvmExceptionType.NotEnoughBalance);

            vm.ReturnDataBuffer = default;
            return stack.PushZero<TTracingInst, OnFlag>();
        }

        // Retrieve the nonce of the executing account to ensure it hasn't reached the maximum.
        ulong accountNonce = state.GetNonce(env.ExecutingAccount);
        if (accountNonce >= ulong.MaxValue)
        {
            if (!TEip8037.IsActive && vm.IsTracingActions)
                TraceRejectedCreate<TGasPolicy, TOpCreate, TSpec>(vm, gas, in value, in memoryPositionOfInitCode, in initCodeLength, salt, EvmExceptionType.NonceOverflow);

            vm.ReturnDataBuffer = default;
            return stack.PushZero<TTracingInst, OnFlag>();
        }

        // Load the initialization code from memory based on the specified position and length. A value-bearing hooked
        // CREATE2/TCREATE already loaded and hashed the input for the precheck. Reuse that snapshot when the hook left
        // memory unchanged. A nonce or input change recomputes the target below. A different target is rejected with
        // zero and empty return data instead of following an address the hook did not approve.
        ReadOnlyMemory<byte> initCode;
        byte[]? executionBuffer = null;
        bool reusedPrecheckInitCode = false;
        if (TOpCreate.HasOpcodeHooks && precheck.Snapshot is not null
            && TryReuseCreateInitCode(vm, in memoryPositionOfInitCode, in initCodeLength, precheck.Snapshot))
        {
            initCode = precheck.InitCode;
            reusedPrecheckInitCode = true;
        }
        else
        {
            initCode = CodeInfo.LoadInitCode(ref vm.VmState.Memory, in memoryPositionOfInitCode, in initCodeLength, env.CallDepth + 1, out executionBuffer);
        }

        // Compute the contract address:
        // - For CREATE: based on the executing account and its current nonce.
        // - For CREATE2: based on the executing account, the provided salt, and the init code.
        // - For TCREATE: as CREATE2 with the EIP-8360 0xfe prefix.
        Address contractAddress = TOpCreate.HasOpcodeHooks && reusedPrecheckInitCode && accountNonce == precheck.Nonce
            ? precheck.Address!
            : GetContractAddress<TOpCreate>(env.ExecutingAccount, accountNonce, salt, initCode);

        // Do not let a hook-approved value transfer follow a target changed after the hook returned.
        if (TOpCreate.HasOpcodeHooks && precheck.Address is { } approvedAddress && contractAddress != approvedAddress)
        {
            if (!TEip8037.IsActive && vm.IsTracingActions)
                TraceRevertedCreatePrecheck<TGasPolicy, TOpCreate, TSpec>(vm, gas, in value, approvedAddress, precheck.InitCode, []);

            vm.ReturnDataBuffer = default;
            return stack.PushZero<TTracingInst, OnFlag>();
        }

        if (isTransientCreate)
        {
            // EIP-8360: no account-creation charge; the target access is priced as an EIP-8038 account access.
            if (!TSpec.TryConsumeAccountAccessGas(ref gas, spec, in vm.VmState.AccessTracker, contractAddress))
                goto OutOfGas;
            if (TSpec.IsEip8279Enabled && !vm.TryMeterBalAddress(contractAddress))
                goto OutOfGas;
        }
        // For EIP-2929 support, pre-warm the contract address in the access tracker to account for hot/cold storage costs.
        else if (TSpec.UseHotAndColdStorage)
        {
            // EIP-8279: the new address enters the block access list on the transaction's first touch.
            if (TSpec.IsEip8279Enabled && !vm.TryMeterBalAddress(contractAddress))
                goto OutOfGas;
            vm.VmState.AccessTracker.WarmUp(contractAddress);
        }

        bool isNonZeroAccount = state.IsNonZeroAccount(contractAddress, out bool accountExists);
        bool isAliveAccount = !state.IsDeadAccount(contractAddress);
        bool chargeCreateStateGas = TEip8037.IsActive && !isAliveAccount && !isTransientCreate;

        if (chargeCreateStateGas && !TGasPolicy.TryConsumeCreateStateGas(ref gas))
            goto OutOfGas;

        ulong traceGasLeft = TTracingInst.IsActive ? TGasPolicy.GetRemainingGas(in gas) : 0;

        // EIP-150: forward all remaining gas (capped at 63/64) to the creation frame.
        if (!TSpec.TryReserveChildGas<TGasPolicy>(ref gas, spec, out ulong callGas))
            goto OutOfGas;

        // Increment the nonce of the executing account to reflect the contract creation; EIP-8360 TCREATE does not.
        if (!isTransientCreate)
        {
            // EIP-8279: the creating account's nonce advances whether or not the creation goes ahead.
            if (TSpec.IsEip8279Enabled && !vm.TryMeterBalData(Eip8279Constants.NonceBytes))
                goto OutOfGas;

            state.IncrementNonce(env.ExecutingAccount);
        }

        // Take a snapshot of the current state. This allows the state to be reverted if contract creation fails.
        Snapshot snapshot = state.TakeSnapshot();

        // EIP-684: if the account already exists with code or a non-zero nonce, the creation fails.
        // Collision behaves as an immediate exceptional halt - burned callGas counts as block_execution.
        // EIP-8360: a TCREATE that targets the transaction sender fails the same way.
        if (isNonZeroAccount || (isTransientCreate && contractAddress == vm.TxExecutionContext.FrameTxContext?.Sender))
        {
            if (TTracingInst.IsActive) TraceCreateCharged(vm, chargeCreateStateGas, traceGasLeft);
            if (chargeCreateStateGas)
            {
                vm.CreditStateGasRefund<TEip8037>(ref gas, TGasPolicy.GetCreateStateCost());
            }

            if (vm.IsTracingActions)
            {
                vm.TraceActionStateGasReservoir(in gas);
                vm.TxTracer.ReportRejectedAction(callGas, 0, value, env.ExecutingAccount, contractAddress, initCode, TOpCreate.ExecutionType, EvmExceptionType.TransactionCollision);
            }

            vm.ReturnDataBuffer = default;
            EvmExceptionType pushResult = stack.PushZero<TTracingInst, OnFlag>();

            // The instruction trace ended before the creation's gas was reserved and the 0 was pushed, and the
            // collision consumed that gas.
            if (TTracingInst.IsActive)
                vm.TxTracer.ReportGasUpdateForVmTrace(0, TGasPolicy.GetRemainingGas(in gas));

            return pushResult;
        }

        // EIP-8279: the new contract's nonce, and both balances when endowed, join the block access list.
        // A TCREATE account's nonce is reset at the end of the transaction, so only its balance remains.
        if (TSpec.IsEip8279Enabled
            && ((!isTransientCreate && !vm.TryMeterBalData(Eip8279Constants.NonceBytes))
                || (!value.IsZero && !vm.TryMeterBalData(2 * Eip8279Constants.BalanceBytes))))
            goto OutOfGas;

        if (TTracingInst.IsActive) TraceCreateCharged(vm, chargeCreateStateGas, traceGasLeft);

        state.ClearStorage(contractAddress);

        // Deduct the transfer value from the executing account's balance.
        state.SubtractFromBalance(env.ExecutingAccount, value, spec);

        // Construct a new execution environment for the contract creation call.
        // This environment sets up the call frame for executing the contract's initialization code.
        ExecutionEnvironment callEnv = ExecutionEnvironment.Rent(
            vm.EnvironmentCache,
            codeInfo: CodeInfo.ForInitCode(initCode, env.CallDepth + 1, executionBuffer),
            executingAccount: contractAddress,
            caller: env.ExecutingAccount,
            codeSource: null,
            callDepth: env.CallDepth + 1,
            value: in value,
            inputData: in _emptyMemory);

        // Rent a new frame to run the initialization code in the new execution environment.
        vm.ReturnData = VmState<TGasPolicy>.RentFrame(
            vm.FrameCache,
            gas: TGasPolicy.CreateChildFrameGas(ref gas, callGas),
            outputDestination: 0,
            outputLength: 0,
            executionType: TOpCreate.ExecutionType,
            isStatic: vm.VmState.IsStatic,
            isCreateOnPreExistingAccount: accountExists,
            env: callEnv,
            stateForAccessLists: in vm.VmState.AccessTracker,
            snapshot: in snapshot,
            isCreateStateGasCharged: chargeCreateStateGas,
            frameJournalCheckpoint: vm.TxExecutionContext.FrameTxContext?.FrameJournalCheckpoint ?? 0);

        return EvmExceptionType.Suspend;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    StaticCallViolation:
        return EvmExceptionType.StaticCallViolation;
    BadInstruction:
        return EvmExceptionType.BadInstruction;
    }

    /// <summary>Ends the trace of a creation's step after its last charge that can fail, as a halting step reports no state gas.</summary>
    /// <param name="gasLeft">The gas left before the creation's own gas was reserved.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceCreateCharged<TGasPolicy>(VirtualMachine<TGasPolicy> vm, bool chargedStateGas, ulong gasLeft)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        if (chargedStateGas) vm.TraceOperationStateGasCost(TGasPolicy.GetCreateStateCost());
        vm.EndInstructionTrace(gasLeft);
    }

    private readonly struct CreatePrecheck(
        Address? address,
        ulong nonce,
        ReadOnlyMemory<byte> initCode,
        byte[]? snapshot,
        byte[]? revertData)
    {
        public readonly Address? Address = address;
        public readonly ulong Nonce = nonce;
        public readonly ReadOnlyMemory<byte> InitCode = initCode;
        public readonly byte[]? Snapshot = snapshot;
        public readonly byte[]? RevertData = revertData;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryPrepareCreatePrecheck<TGasPolicy, TOpCreate>(
        VirtualMachine<TGasPolicy> vm,
        IWorldState state,
        Address creator,
        in UInt256 value,
        in UInt256 memoryPositionOfInitCode,
        in UInt256 initCodeLength,
        ReadOnlySpan<byte> salt,
        out CreatePrecheck precheck)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCreate : struct, IOpCreate
    {
        bool loaded = TOpCreate.IsSalted
            ? vm.VmState.Memory.TryLoad(in memoryPositionOfInitCode, in initCodeLength, out ReadOnlyMemory<byte> initCode)
            : vm.VmState.Memory.TryLoadOwned(in memoryPositionOfInitCode, in initCodeLength, out initCode);
        if (!loaded)
        {
            precheck = default;
            return false;
        }

        ulong nonce = state.GetNonce(creator);
        Address address = GetContractAddress<TOpCreate>(creator, nonce, salt, initCode);
        byte[]? snapshot = null;
        if (TOpCreate.IsSalted)
        {
            snapshot = initCode.ToArray();
            initCode = snapshot;
        }

        byte[]? revertData = vm.OnValueTransferCreatePrecheck(creator, address, in value);
        precheck = new CreatePrecheck(address, nonce, initCode, snapshot, revertData);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReuseCreateInitCode<TGasPolicy>(
        VirtualMachine<TGasPolicy> vm,
        in UInt256 memoryPositionOfInitCode,
        in UInt256 initCodeLength,
        byte[] precheckInitCodeSnapshot)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        => vm.VmState.Memory.TryLoadSpan(in memoryPositionOfInitCode, in initCodeLength, out Span<byte> currentInitCode)
            && currentInitCode.SequenceEqual(precheckInitCodeSnapshot);

    /// <summary>Reports the gas the creation is about to charge, before init-code memory is expanded.</summary>
    /// <remarks>As in Geth, a creation that cannot pay the base charge reports that charge alone.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceCreateGasCost<TGasPolicy, TOpCreate>(
        VirtualMachine<TGasPolicy> vm,
        in TGasPolicy gas,
        bool eip8037,
        in UInt256 initCodePosition,
        in UInt256 initCodeLength,
        ulong initCodeWords)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCreate : struct, IOpCreate
    {
        IReleaseSpec spec = vm.Spec;
        ulong baseCost = CreateGasCost.Base<TOpCreate>(spec.IsEip8038Enabled, eip8037);
        if (TGasPolicy.GetRemainingGas(in gas) < baseCost)
        {
            vm.TraceOperationGasCost(baseCost);
            return;
        }

        if (initCodeWords > (ulong.MaxValue - baseCost) / (GasCostOf.InitCodeWord + GasCostOf.Sha3Word))
            return;

        ulong initCodeWordCost = spec.IsEip3860Enabled ? GasCostOf.InitCodeWord * initCodeWords : 0;
        vm.TraceMemoryOperationGasCost(in initCodePosition, in initCodeLength,
            baseCost + initCodeWordCost + CreateGasCost.InitCodeHashing<TOpCreate>(initCodeWords));
    }

    /// <summary>Reports a static creation's write protection from the step, as Geth's dynamic gas function raises it.</summary>
    /// <remarks>
    /// Geth sizes the init-code memory first, then fails the gas function on write protection before pricing that
    /// memory, and reports the error as out of gas. The step carries the base charge alone.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceCreateWriteProtection<TGasPolicy, TOpCreate>(VirtualMachine<TGasPolicy> vm, in EvmStack stack, bool eip8037)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCreate : struct, IOpCreate
    {
        // Reads a copy, so the stack keeps its operands; an underflow was already reported when the step started.
        EvmStack operands = stack;
        if (!operands.PopUInt256(out _, out UInt256 initCodePosition, out UInt256 initCodeLength))
            return;

        vm.TraceOperationReady(CreateGasCost.Base<TOpCreate>(vm.Spec.IsEip8038Enabled, eip8037),
            TryGetTraceMemorySize(in initCodePosition, in initCodeLength, out _) ? "out of gas: write protection" : "gas uint64 overflow");
    }

    /// <summary>Reports an init code over the EIP-3860 limit from the step, as Geth's dynamic gas function rejects it.</summary>
    /// <remarks>
    /// Geth sizes and prices the init-code memory before it checks the init-code size, and reports a gas function
    /// error as out of gas. The step carries the base charge alone.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceCreateInitCodeSizeError<TGasPolicy, TOpCreate>(VirtualMachine<TGasPolicy> vm, in UInt256 initCodePosition, in UInt256 initCodeLength, bool eip8037)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCreate : struct, IOpCreate
    {
        string error = !TryGetTraceMemorySize(in initCodePosition, in initCodeLength, out ulong size) ? "gas uint64 overflow"
            : size > 0x1FFFFFFFE0UL ? "out of gas: gas uint64 overflow"
            : "out of gas: max initcode size exceeded";
        vm.TraceOperationReady(CreateGasCost.Base<TOpCreate>(vm.Spec.IsEip8038Enabled, eip8037), error);
    }

    /// <summary>
    /// Reports a creation that failed its depth, balance or nonce precheck as an action that entered no frame, with the
    /// gas it would have forwarded, which returns at once. Only used before EIP-8037, which moves the precheck into
    /// the creating operation, so the creation has no frame of its own.
    /// </summary>
    /// <remarks>
    /// See the <c>CREATE</c>/<c>CREATE2</c> paragraph of
    /// <see href="https://eips.ethereum.org/EIPS/eip-8037#gas-accounting-for-new-accounts">EIP-8037, gas accounting for new accounts</see>.
    /// </remarks>
    /// <param name="gas">A copy of the caller's gas, before any is reserved for the creation.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceRejectedCreate<TGasPolicy, TOpCreate, TSpec>(
        VirtualMachine<TGasPolicy> vm,
        TGasPolicy gas,
        in UInt256 value,
        in UInt256 initCodePosition,
        in UInt256 initCodeLength,
        ReadOnlySpan<byte> salt,
        EvmExceptionType error)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCreate : struct, IOpCreate
        where TSpec : struct, ICreateSpec
    {
        TSpec.TryReserveChildGas<TGasPolicy>(ref gas, vm.Spec, out ulong callGas);
        // The creation already paid to expand memory over its init code.
        vm.VmState.Memory.TryLoad(in initCodePosition, in initCodeLength, out ReadOnlyMemory<byte> initCode);
        Address creator = vm.VmState.Env.ExecutingAccount;
        // Like Geth, report the address the creation would have used; a failed precheck leaves the nonce unchanged.
        ulong nonce = TOpCreate.IsSalted ? 0 : vm.WorldState.GetNonce(creator);
        Address contractAddress = GetContractAddress<TOpCreate>(creator, nonce, salt, initCode);
        vm.TxTracer.ReportRejectedAction(callGas, callGas, value, creator, contractAddress, initCode, TOpCreate.ExecutionType, error);
    }

    /// <summary>
    /// Reports a creation that <see cref="VirtualMachine{TGasPolicy}.OnValueTransferCreatePrecheck"/> rejected as an
    /// action that reverted at once with the precheck's revert data and all of the gas it would have forwarded left.
    /// </summary>
    /// <param name="gas">A copy of the caller's gas, before any is reserved for the creation.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceRevertedCreatePrecheck<TGasPolicy, TOpCreate, TSpec>(
        VirtualMachine<TGasPolicy> vm,
        TGasPolicy gas,
        in UInt256 value,
        Address contractAddress,
        ReadOnlyMemory<byte> initCode,
        byte[] revertData)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCreate : struct, IOpCreate
        where TSpec : struct, ICreateSpec
    {
        TSpec.TryReserveChildGas<TGasPolicy>(ref gas, vm.Spec, out ulong callGas);
        vm.TxTracer.ReportAction(callGas, value, vm.VmState.Env.ExecutingAccount, contractAddress, initCode, TOpCreate.ExecutionType);
        vm.TxTracer.ReportActionRevert(callGas, revertData);
    }

    private static Address GetContractAddress<TOpCreate>(Address creator, ulong nonce, ReadOnlySpan<byte> salt, ReadOnlyMemory<byte> initCode)
        where TOpCreate : struct, IOpCreate =>
        !TOpCreate.IsSalted
            ? ContractAddress.From(creator, nonce)
            : TOpCreate.IsTransient
                ? ContractAddress.FromTransientCreate(creator, salt, initCode.Span)
                : ContractAddress.From(creator, salt, initCode.Span);
}
