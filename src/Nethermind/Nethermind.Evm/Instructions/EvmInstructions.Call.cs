// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;
using Nethermind.Evm.State;
using static Nethermind.Evm.VirtualMachineStatics;

namespace Nethermind.Evm;

public static partial class EvmInstructions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAtLeast(IWorldState state, Address account, in UInt256 value)
    {
        if (state.GetBalance(account) < value) return false;
        state.NoteMinimumBalance(account, in value);
        return true;
    }

    /// <summary>
    /// Interface defining the execution type for a call-like opcode.
    /// </summary>
    public interface IOpCall
    {
        /// <summary>
        /// Returns the specific execution type of the call.
        /// </summary>
        abstract static ExecutionType ExecutionType { get; }

        /// <summary>Whether the handler consults the opcode hooks of the virtual machine it runs on.</summary>
        /// <remarks>
        /// Only <see cref="CallWithOpcodeHooks{TOpCall}"/> sets it, and only a machine whose
        /// <see cref="VirtualMachine{TGasPolicy}.HasOpcodeHooks"/> is set dispatches to it, so the handlers of every other
        /// machine are compiled without the hooks.
        /// </remarks>
        static virtual bool HasOpcodeHooks => false;
    }

    /// <summary>A call opcode whose handler consults the opcode hooks of the virtual machine it runs on.</summary>
    /// <typeparam name="TOpCall">The call opcode the handler runs.</typeparam>
    internal struct CallWithOpcodeHooks<TOpCall> : IOpCall
        where TOpCall : struct, IOpCall
    {
        public static ExecutionType ExecutionType => TOpCall.ExecutionType;
        public static bool HasOpcodeHooks => true;
    }

    /// <summary>
    /// Represents a normal CALL opcode.
    /// </summary>
    public struct OpCall : IOpCall
    {
        public static ExecutionType ExecutionType => ExecutionType.CALL;
    }

    /// <summary>
    /// Represents a CALLCODE opcode.
    /// </summary>
    public struct OpCallCode : IOpCall
    {
        public static ExecutionType ExecutionType => ExecutionType.CALLCODE;
    }

    /// <summary>
    /// Represents a DELEGATECALL opcode.
    /// </summary>
    public struct OpDelegateCall : IOpCall
    {
        public static ExecutionType ExecutionType => ExecutionType.DELEGATECALL;
    }

    /// <summary>
    /// Represents a STATICCALL opcode.
    /// </summary>
    public struct OpStaticCall : IOpCall
    {
        public static ExecutionType ExecutionType => ExecutionType.STATICCALL;
    }

    /// <summary>
    /// Executes a call-like operation.
    /// This method handles various call types (CALL, CALLCODE, DELEGATECALL, STATICCALL) by:
    /// - Popping call parameters from the stack,
    /// - Charging appropriate gas for the call and memory expansion,
    /// - Validating call conditions (such as static call restrictions and call depth),
    /// - Performing balance transfers,
    /// - Creating a new execution frame for the call.
    /// </summary>
    /// <typeparam name="TOpCall">
    /// The call opcode type (e.g. <see cref="OpCall"/>, <see cref="OpStaticCall"/>).
    /// </typeparam>
    /// <typeparam name="TTracingInst">
    /// A type implementing <see cref="IFlag"/> that indicates whether instruction tracing is active.
    /// </typeparam>
    /// <typeparam name="TSpec">The fork rules the opcode table specialized this handler on.</typeparam>
    /// <param name="vm">The current virtual machine instance containing execution state.</param>
    /// <param name="stack">The EVM stack for retrieving call parameters and pushing results.</param>
    /// <param name="gas">The gas which is updated by the operation's cost.</param>
    /// <returns>
    /// An <see cref="EvmExceptionType"/> value indicating success or the type of error encountered.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType InstructionCall<TGasPolicy, TOpCall, TTracingInst, TEip8037, TEip7708, TSpec>(
        ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
        where TTracingInst : struct, IFlag
        where TEip8037 : struct, IFlag
        where TEip7708 : struct, IFlag
        where TSpec : struct, ICallSpec
    {
        vm.MetricsCounters.IncrementCalls();

        Debug.Assert(vm.ReturnData is null, "Dispatch clears staged output before entering an opcode chain.");

        int traceStackHead;
        // The operands are read in place in their popped slots, which stay intact until the next push.
        const int MemoryOperands = 4;
        int valueOperands = TOpCall.ExecutionType is ExecutionType.CALL or ExecutionType.CALLCODE ? 1 : 0;
        int operands = 2 + valueOperands + MemoryOperands;
        if (!stack.EnsureDepth(operands))
        {
            // As popping one operand at a time would leave it: the leading operands popped, the memory ones not.
            traceStackHead = (int)stack.Head;
            stack.Head = Math.Max(0, stack.Head - 2 - valueOperands);
            goto StackUnderflow;
        }

        ref byte deepest = ref stack.PopBytesByRefUnchecked(operands);
        ref readonly UInt256 gasLimit = ref Operand(ref deepest, operands, 0);
        Address codeSource = vm.AddressCache.GetOrCreate(in Operand(ref deepest, operands, 1));

        // EIP-8141 pure context: a proof frame's verifier may call nothing but an active precompile, and not ecRecover
        // under EIP-8151, whose output then depends on the recovered account's state.
        if (TOpCall.ExecutionType == ExecutionType.STATICCALL && vm.TxExecutionContext.IsPureContext
            && (!vm.Spec.IsPrecompile(codeSource) || (vm.Spec.IsEip8151Enabled && codeSource == PrecompiledAddresses.ECRecover)))
        {
            return EvmExceptionType.BadInstruction;
        }

        ExecutionEnvironment env = vm.VmState.Env;
        // Static calls cannot transfer value; delegate calls use the value from the current execution context.
        ref readonly UInt256 callValue = ref TOpCall.ExecutionType == ExecutionType.STATICCALL
            ? ref UInt256.Zero
            : ref TOpCall.ExecutionType == ExecutionType.DELEGATECALL
                ? ref env.Value
                : ref Operand(ref deepest, operands, 2);

        ref readonly UInt256 dataOffset = ref Operand(ref deepest, operands, 2 + valueOperands);
        ref readonly UInt256 dataLength = ref Operand(ref deepest, operands, 3 + valueOperands);
        ref readonly UInt256 outputOffset = ref Operand(ref deepest, operands, 4 + valueOperands);
        // The slot a push takes first: copy it before any push that it outlives.
        ref readonly UInt256 outputLength = ref AsWord(ref deepest);

        bool hasValueTransfer = TOpCall.ExecutionType != ExecutionType.DELEGATECALL && !callValue.IsZero;
        // Enforce static call restrictions: no value transfer allowed unless it's a CALLCODE.
        if (vm.VmState.IsStatic && hasValueTransfer && TOpCall.ExecutionType != ExecutionType.CALLCODE)
        {
            if (TTracingInst.IsActive)
                TraceCallWriteProtection(vm, TGasPolicy.GetRemainingGas(in gas), codeSource, in dataOffset, in dataLength, in outputOffset, in outputLength);
            return EvmExceptionType.StaticCallViolation;
        }

        // Determine caller and target based on the call type.
        Address caller = TOpCall.ExecutionType == ExecutionType.DELEGATECALL ? env.Caller : env.ExecutingAccount;
        Address target = TOpCall.ExecutionType != ExecutionType.DELEGATECALL && TOpCall.ExecutionType != ExecutionType.CALLCODE
            ? codeSource
            : env.ExecutingAccount;

        IReleaseSpec spec = vm.Spec;
        IWorldState state = vm.WorldState;
        bool traceNewAccountCharge = false;
        ulong initialGas = DispatchFlags.ConstTracing && (vm.IsTracingActions || TTracingInst.IsActive) ? TGasPolicy.GetRemainingGas(in gas) : 0;
        long initialStateSpill = TTracingInst.IsActive && TEip8037.IsActive ? TGasPolicy.GetStateGasSpill(in gas) : 0;
        ulong traceMemorySize = DispatchFlags.ConstTracing && vm.IsTracingActions ? vm.VmState.Memory.Size : 0;
        bool traceColdAccess = DispatchFlags.ConstTracing && vm.IsTracingActions && TSpec.UseHotAndColdStorage &&
            vm.VmState.AccessTracker.IsCold(codeSource) && !vm.VmState.AccessTracker.IsPrewarmedPrecompile(codeSource, spec);

        if (hasValueTransfer)
        {
            // EIP-2780 charges a flat value-move cost with no state read: the spec performs the
            // static gas check before any target access, so an OOG here must not touch the BAL.
            bool valueOutOfGas = TSpec.IsEip2780Enabled
                ? !TGasPolicy.TryConsumeCallValueTransferEip2780(ref gas)
                : !TGasPolicy.TryConsumeCallValueTransfer(ref gas);
            if (valueOutOfGas)
            {
                goto OutOfGasTraced;
            }
        }

        // Update gas: call cost and memory expansion for input and output.
        if (!TGasPolicy.TryConsumeCallBaseGas(ref gas, spec) ||
            !TGasPolicy.UpdateMemoryCost(ref gas, in dataOffset, dataLength, ref vm.VmState.Memory) ||
            !TGasPolicy.UpdateMemoryCost(ref gas, in outputOffset, outputLength, ref vm.VmState.Memory))
        {
            goto OutOfGasTraced;
        }

        // Charge gas for accessing the account's code (including delegation logic if applicable).
        if (!TSpec.TryConsumeAccountAccessGas<TGasPolicy>(ref gas, vm.Spec, in vm.VmState.AccessTracker, codeSource))
        {
            goto OutOfGasTraced;
        }

        // EIP-8279: the account enters the block access list on the transaction's first touch.
        if (TSpec.IsEip8279Enabled && !vm.TryMeterBalAddress(codeSource)) goto OutOfGas;

        CodeInfo codeInfo = ProtocolVerifiers.IsActive(codeSource, spec)
            ? ProtocolVerifiers.GetHaltingCode(codeSource, state, out Address? delegated)
            : vm.CodeInfoRepository.GetCachedCodeInfo(codeSource, followDelegation: false, spec, out delegated);

        if (TSpec.UseHotAndColdStorage && delegated is not null)
        {
            if (!TSpec.TryConsumeAccountAccessGas<TGasPolicy>(ref gas, vm.Spec, in vm.VmState.AccessTracker, delegated))
                goto OutOfGasTraced;

            // EIP-8279: the delegation target enters the block access list on the transaction's first touch.
            if (TSpec.IsEip8279Enabled && !vm.TryMeterBalAddress(delegated)) goto OutOfGas;
        }

        bool chargesNewAccount = ChargesNewAccount<TSpec>(state, target, hasValueTransfer);

        traceNewAccountCharge = chargesNewAccount;
        bool newAccountOutOfGas = chargesNewAccount && !TGasPolicy.TryConsumeNewAccountCreation<TEip8037>(ref gas);

        if (newAccountOutOfGas)
        {
            goto OutOfGasTraced;
        }

        // EIP-8279: a CALL moving value to another account puts the caller's and the recipient's post balances in the
        // block access list, metered even if the call then fails on depth or balance.
        if (TSpec.IsEip8279Enabled && TOpCall.ExecutionType == ExecutionType.CALL && hasValueTransfer && target != env.ExecutingAccount
            && !vm.TryMeterBalData(2 * Eip8279Constants.BalanceBytes))
            goto OutOfGas;

        // EIP-7702: load delegated code after cold-access charge above.
        if (delegated is not null)
        {
            // EIP-7928: decorator fast-path skips world-state reads; record explicitly.
            state.AddAccountRead(delegated);

            codeInfo = TOpCall.HasOpcodeHooks
                ? vm.ResolveDelegatedCodeInfo(codeSource, delegated, spec)
                : vm.CodeInfoRepository.GetDelegatedCodeInfo(delegated, spec);
        }

        // EIP-150: forward the requested gas to the child frame, capped at 63/64 of remaining.
        if (!TSpec.TryReserveChildGas<TGasPolicy>(ref gas, in gasLimit, spec, out ulong gasLimitUl)) goto OutOfGasTraced;

        if (TTracingInst.IsActive)
        {
            // EIP-8037: as in Geth, the step's cost leaves out the new-account state gas spilled into gas_left.
            ulong stateSpill = TEip8037.IsActive ? (ulong)(TGasPolicy.GetStateGasSpill(in gas) - initialStateSpill) : 0;
            ulong traceGasCost = initialGas - TGasPolicy.GetRemainingGas(in gas) - stateSpill;
            if (TEip8037.IsActive)
            {
                vm.TraceOperationGasCost(traceGasCost);
                if (chargesNewAccount) vm.TraceOperationStateGasCost(TGasPolicy.GetNewAccountStateCost());
            }
            vm.TraceOperationReady(traceGasCost);
        }

        // Add call stipend if value is being transferred.
        if (hasValueTransfer)
        {
            if (vm.IsTracingRefunds)
                vm.TxTracer.ReportExtraGasPressure(GasCostOf.CallStipend);
            gasLimitUl += GasCostOf.CallStipend;
        }

        // A machine with opcode hooks may reject a value-bearing CALL before its depth and balance checks.
        if (TOpCall.HasOpcodeHooks && TOpCall.ExecutionType == ExecutionType.CALL && hasValueTransfer &&
            vm.OnValueTransferCallPrecheck(env.ExecutingAccount, target, in callValue, out ulong precheckGasUsed) is { } precheckRevert)
        {
            return RejectCallByPrecheck<TGasPolicy, TOpCall, TTracingInst, TEip8037>(vm, ref stack, ref gas,
                in dataOffset, in dataLength, in outputOffset, outputLength, codeSource, in callValue, gasLimitUl,
                codeInfo.IsPrecompile, chargesNewAccount, precheckRevert, precheckGasUsed);
        }

        // Check call depth and balance of the caller.
        if (env.CallDepth >= MaxCallDepth ||
            (hasValueTransfer && !HasAtLeast(state, env.ExecutingAccount, in callValue)))
        {
            EvmExceptionType precheckError = env.CallDepth >= MaxCallDepth ? EvmExceptionType.CallDepthExceeded : EvmExceptionType.NotEnoughBalance;
            if (DispatchFlags.ConstTracing && vm.IsTracingActions)
                TraceRejectedCall<TGasPolicy, TOpCall>(vm, in dataOffset, in dataLength, codeSource, in callValue, gasLimitUl, codeInfo.IsPrecompile, precheckError);

            // If the call cannot proceed, return an empty response and push zero on the stack.
            vm.ReturnDataBuffer = default;
            UInt256 tracedOutputLength = TTracingInst.IsActive ? outputLength : default;
            EvmExceptionType pushResult = stack.PushZero<TTracingInst, OnFlag>();

            if (TTracingInst.IsActive)
            {
                vm.TraceCallOutputWindow(in outputOffset, in tracedOutputLength);
                vm.EndInstructionTrace(TGasPolicy.GetRemainingGas(in gas), precheckError);
            }

            // Refund the remaining gas to the caller.
            TGasPolicy.UpdateGasUp(ref gas, gasLimitUl);
            // EIP-8037: no account is created when the call cannot proceed (depth exceeded or
            // balance too low), so refund the up-front NEW_ACCOUNT state charge.
            if (chargesNewAccount)
                vm.CreditStateGasRefund<TEip8037>(ref gas, TGasPolicy.GetNewAccountStateCost());
            if (TTracingInst.IsActive)
            {
                vm.TxTracer.ReportGasUpdateForVmTrace(gasLimitUl, TGasPolicy.GetRemainingGas(in gas));
            }
            return pushResult;
        }

        // Fast-path for calls to externally owned accounts (non-contracts); EIP-8360 transfers need a frame to charge in.
        if (codeInfo.IsEmpty && !TTracingInst.IsActive && !vm.IsTracingActions
            && (!TOpCall.HasOpcodeHooks || !vm.ShouldSkipEoaCallFastPath(TOpCall.ExecutionType, caller, target, codeSource, in callValue))
            && (!TSpec.IsEip8360Enabled || !hasValueTransfer || vm.VmState.AccessTracker.TransientCreates is null))
        {
            vm.ReturnDataBuffer = default;
            // Mutate balances only after the success byte is on the stack; this fast path has no snapshot to roll back a failed push.
            EvmExceptionType pushResult = stack.PushBytes<TTracingInst>(StatusCode.SuccessBytes.Span);
            if (pushResult != EvmExceptionType.None) return pushResult;
            TGasPolicy.UpdateGasUp(ref gas, gasLimitUl);
            // Self-call (always true for CALLCODE; runtime for CALL/STATICCALL when target == executing account):
            // the +/- value balance ops cancel and target is the currently-executing account (alive),
            // so skip both writes. AddTransferLog already no-ops when from == to.
            bool isSelfCall = caller == target;
            if (!isSelfCall)
            {
                if (hasValueTransfer)
                {
                    state.SubtractFromBalance(caller, in callValue, spec);
                    vm.AddTransferLog<TEip7708>(caller, target, in callValue);
                }
                state.AddToBalanceAndCreateIfNotEmpty(target, TOpCall.ExecutionType, in callValue, spec);
            }
            vm.MetricsCounters.IncrementEmptyCalls();
            return EvmExceptionType.None;
        }

        if (TOpCall.ExecutionType == ExecutionType.STATICCALL && codeInfo.Precompile is { } precompile &&
            TryInlineStaticPrecompileCall<TGasPolicy, TTracingInst>(
                vm, ref stack, ref gas, in dataOffset, dataLength, in outputOffset, outputLength,
                precompile, target, codeSource, gasLimitUl, out EvmExceptionType inlineResult))
        {
            return inlineResult;
        }

        // A registered storage-read function, served as its SLOAD without a frame where its charges hold.
        if (TOpCall.ExecutionType == ExecutionType.STATICCALL && vm.StorageReadCalls is { Any: true } && delegated is null &&
            TSpec.UseHotAndColdStorage && !TSpec.IsEip8038Enabled && !TSpec.IsEip8279Enabled && !TSpec.IsEip8360Enabled &&
            TryServeStorageReadCall<TGasPolicy, TTracingInst>(vm, ref stack, ref gas, in dataOffset, in dataLength, in outputOffset,
                in outputLength, codeInfo, target, gasLimitUl, out EvmExceptionType storageReadResult))
        {
            return storageReadResult;
        }

        return TSpec.IsEip8360Enabled
            ? CreateFullCallFrame<TGasPolicy, TOpCall, TTracingInst, OnFlag>(vm, ref stack, ref gas, in dataOffset, in dataLength, in outputOffset, in outputLength, codeInfo, target, caller, codeSource, env, in callValue, gasLimitUl, chargesNewAccount)
            : CreateFullCallFrame<TGasPolicy, TOpCall, TTracingInst, OffFlag>(vm, ref stack, ref gas, in dataOffset, in dataLength, in outputOffset, in outputLength, codeInfo, target, caller, codeSource, env, in callValue, gasLimitUl, chargesNewAccount);

        // Jump forward to be unpredicted by the branch predictor.
    StackUnderflow:
        if (DispatchFlags.ConstTracing && vm.IsTracingActions)
            vm.TraceActionErrorDetails($"stack underflow ({traceStackHead} <=> {(TOpCall.ExecutionType is ExecutionType.CALL or ExecutionType.CALLCODE ? 7 : 6)})");
        return EvmExceptionType.StackUnderflow;
    OutOfGasTraced:
        if (DispatchFlags.ConstTracing && vm.IsTracingActions)
            TraceCallGasError<TGasPolicy, TOpCall>(vm, initialGas, traceColdAccess, hasValueTransfer, in gasLimit, traceMemorySize,
                in dataOffset, in dataLength, in outputOffset, in outputLength, traceNewAccountCharge);
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    }

    /// <summary>The word in a stack slot, which holds it in limb layout.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref UInt256 AsWord(ref byte slot) => ref Unsafe.As<byte, UInt256>(ref slot);

    /// <summary>The <paramref name="index"/>-th of <paramref name="count"/> popped operands, the first having been on top.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref UInt256 Operand(ref byte deepest, int count, int index) =>
        ref AsWord(ref Unsafe.Add(ref deepest, (count - 1 - index) * EvmStack.WordSize));

    /// <summary>Whether a transfer to <paramref name="target"/> pays the new-account charge under the given fork rules.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ChargesNewAccount<TSpec>(IWorldState state, Address target, bool hasValueTransfer)
        where TSpec : struct, ICallSpec =>
        TSpec.IsEip8038Enabled
            ? hasValueTransfer && state.IsDeadAccount(target)
            : !TSpec.IsEip2780Enabled && (TSpec.ClearEmptyAccountWhenTouched switch
            {
                false => !state.AccountExists(target),
                true => hasValueTransfer && state.IsDeadAccount(target),
            });

    /// <summary>EIP-5920 PAY: transfers value to an address without executing its code.</summary>
    [SkipLocalsInit]
    internal static EvmExceptionType InstructionPay<TGasPolicy, TTracingInst, TEip8037, TEip7708, TSpec>(
        ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TEip8037 : struct, IFlag
        where TEip7708 : struct, IFlag
        where TSpec : struct, ICallSpec
    {
        VmState<TGasPolicy> vmState = vm.VmState;
        if (vmState.IsStatic) return EvmExceptionType.StaticCallViolation;

        if (!stack.PopUInt256(out UInt256 addressWord, out UInt256 value)) return EvmExceptionType.StackUnderflow;
        // EIP-5920: halt, rather than truncate, on non-zero high address bytes.
        if (addressWord.u3 != 0 || (addressWord.u2 >> 32) != 0) return EvmExceptionType.BadInstruction;

        Address target = vm.AddressCache.GetOrCreate(in addressWord);
        bool hasValueTransfer = !value.IsZero;
        IReleaseSpec spec = vm.Spec;
        IWorldState state = vm.WorldState;

        // EIP-8037: the step's execution charge, summed apart from the state gas the step may draw from gas_left or refill it with.
        ulong traceGasCost = TTracingInst.IsActive && TEip8037.IsActive ? TGasPolicy.GetRemainingGas(in gas) : 0;
        if (hasValueTransfer && !TGasPolicy.UpdateGas(ref gas, TSpec.IsEip8038Enabled ? Eip8038Constants.AccountWrite : GasCostOf.CallValue))
            goto OutOfGas;
        if (!TSpec.TryConsumeAccountAccessGas<TGasPolicy>(ref gas, spec, in vmState.AccessTracker, target))
            goto OutOfGas;
        if (TTracingInst.IsActive && TEip8037.IsActive) traceGasCost -= TGasPolicy.GetRemainingGas(in gas);

        // EIP-8279: meter the target's block access list entry.
        if (TSpec.IsEip8279Enabled && !vm.TryMeterBalAddress(target)) goto OutOfGas;

        // EIP-7928: the target is read even for a zero value.
        state.AddAccountRead(target);
        bool chargesNewAccount = ChargesNewAccount<TSpec>(state, target, hasValueTransfer);
        if (chargesNewAccount && !TGasPolicy.TryConsumeNewAccountCreation<TEip8037>(ref gas)) goto OutOfGas;
        // A later halt drops the step's state gas cost, and a refill on low balance does not lower it, as for CALL.
        long traceStateGasCost = TTracingInst.IsActive && TEip8037.IsActive && chargesNewAccount ? TGasPolicy.GetNewAccountStateCost() : 0;
        if (traceStateGasCost != 0) vm.TraceOperationStateGasCost(traceStateGasCost);

        // EIP-8279: both post balances, as for a value CALL.
        Address executingAccount = vmState.Env.ExecutingAccount;
        if (TSpec.IsEip8279Enabled && hasValueTransfer && target != executingAccount
            && !vm.TryMeterBalData(2 * Eip8279Constants.BalanceBytes))
            goto OutOfGas;
        if (hasValueTransfer && state.GetBalance(executingAccount) < value)
        {
            if (vm.IsTracingActions)
            {
                vm.TraceActionStateGasReservoir(in gas);
                vm.TxTracer.ReportRejectedAction(0, 0, value, executingAccount, target, default, ExecutionType.CALL, EvmExceptionType.NotEnoughBalance);
            }
            if (chargesNewAccount)
                vm.CreditStateGasRefund<TEip8037>(ref gas, TGasPolicy.GetNewAccountStateCost());
            return stack.PushZero<TTracingInst, OnFlag>();
        }

        // EIP-8360: price the balance changes of TCREATE accounts on either side of the transfer, charged to the current frame as SELFDESTRUCT does.
        if (TSpec.IsEip8360Enabled && hasValueTransfer && vmState.AccessTracker.TransientCreates is not null && target != executingAccount)
        {
            if (vmState.IsTransientCreateContext
                && vmState.AccessTracker.IsTransientCreate(state, executingAccount, out UInt256 original))
            {
                UInt256 executingBalance = state.GetBalance(executingAccount);
                if (!vm.TryChargeTransientCreateBalanceChange(vmState, ref gas, in original, in executingBalance, executingBalance - value))
                    goto OutOfGas;
                if (TTracingInst.IsActive && TEip8037.IsActive)
                {
                    traceGasCost += TransientCreateBalanceWriteCost(TSpec.IsEip8038Enabled, in original, in executingBalance);
                    traceStateGasCost += TransientCreateBalanceStateCost<TGasPolicy>(in original, in executingBalance, executingBalance - value);
                }
            }

            if (vmState.AccessTracker.IsTransientCreate(state, target, out original))
            {
                UInt256 targetBalance = state.GetBalance(target);
                if (!vm.TryChargeTransientCreateBalanceChange(vmState, ref gas, in original, in targetBalance, targetBalance + value))
                    goto OutOfGas;
                if (TTracingInst.IsActive && TEip8037.IsActive)
                {
                    traceGasCost += TransientCreateBalanceWriteCost(TSpec.IsEip8038Enabled, in original, in targetBalance);
                    traceStateGasCost += TransientCreateBalanceStateCost<TGasPolicy>(in original, in targetBalance, targetBalance + value);
                }
            }

            if (TTracingInst.IsActive && TEip8037.IsActive) vm.TraceOperationStateGasCost(traceStateGasCost);
        }

        // EIP-8037: as for CALL, the step's cost is its execution charge alone. No charge can fail past this point, so a
        // halting step reports none.
        if (TTracingInst.IsActive && TEip8037.IsActive)
        {
            vm.TraceOperationGasCost(traceGasCost);
            vm.TraceOperationReady(traceGasCost);
        }

        // Traced as a zero-gas CALL that runs no code.
        bool reportsAction = vm.IsTracingActions;
        if (reportsAction)
        {
            if (TTracingInst.IsActive) vm.EndInstructionTrace(TGasPolicy.GetRemainingGas(in gas));
            vm.TraceActionStateGasReservoir(in gas);
            vm.TxTracer.ReportAction(0, value, executingAccount, target, default, ExecutionType.CALL);
        }

        // Like a self-CALL, a self-payment writes no balance.
        if (hasValueTransfer && target != executingAccount)
        {
            state.SubtractFromBalance(executingAccount, in value, spec);
            state.AddToBalanceAndCreateIfNotExists(target, in value, spec);
            vm.AddTransferLog<TEip7708>(executingAccount, target, in value);
        }

        if (reportsAction) vm.TxTracer.ReportActionEnd(0, default);

        // Two words were popped, so the push cannot overflow.
        EvmExceptionType pushResult = stack.PushOne<TTracingInst>();
        if (TTracingInst.IsActive && reportsAction)
            vm.TxTracer.ReportGasUpdateForVmTrace(0, TGasPolicy.GetRemainingGas(in gas));
        return pushResult;

    OutOfGas:
        return EvmExceptionType.OutOfGas;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceCallWriteProtection<TGasPolicy>(VirtualMachine<TGasPolicy> vm, ulong gas, Address target,
        in UInt256 inputOffset, in UInt256 inputLength, in UInt256 outputOffset, in UInt256 outputLength)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        IReleaseSpec spec = vm.Spec;
        ulong constantCost = spec.UseHotAndColdStorage ? GasCostOf.WarmStateRead : spec.GasCosts.CallCost;
        ulong coldCost = spec.IsEip8038Enabled ? Eip8038Constants.ColdAccountAccess : GasCostOf.ColdAccountAccess;
        string error = gas < constantCost ? "out of gas"
            : !TryGetTraceMemorySize(in inputOffset, in inputLength, out _) || !TryGetTraceMemorySize(in outputOffset, in outputLength, out _)
                ? "gas uint64 overflow"
                : spec.UseHotAndColdStorage && !spec.IsEip7702Enabled && vm.VmState.AccessTracker.IsCold(target) && !vm.VmState.AccessTracker.IsPrewarmedPrecompile(target, spec) && gas < coldCost
                    ? "out of gas: out of gas"
                    : "out of gas: write protection";
        vm.TraceOperationReady(constantCost, error);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceCallGasError<TGasPolicy, TOpCall>(VirtualMachine<TGasPolicy> vm, ulong initialGas, bool coldAccess, bool hasValueTransfer, in UInt256 requestedGas, ulong initialMemorySize,
        in UInt256 dataOffset, in UInt256 dataLength, in UInt256 outputOffset, in UInt256 outputLength, bool newAccountCharge)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
    {
        IReleaseSpec spec = vm.Spec;
        ulong coldCost = spec.IsEip8038Enabled ? Eip8038Constants.ColdAccountAccess : GasCostOf.ColdAccountAccess;
        ulong constantCost = spec.UseHotAndColdStorage ? GasCostOf.WarmStateRead : spec.GasCosts.CallCost;
        if (initialGas < constantCost)
        {
            vm.TraceOperationGasCost(constantCost);
            vm.TraceOperationReady(constantCost, "out of gas");
            return;
        }

        if (!TryGetTraceMemorySize(in dataOffset, in dataLength, out ulong inputSize) ||
            !TryGetTraceMemorySize(in outputOffset, in outputLength, out ulong outputSize))
        {
            vm.TraceOperationGasCost(constantCost);
            vm.TraceActionErrorDetails("gas uint64 overflow");
            vm.TraceOperationReady(constantCost, "gas uint64 overflow");
            return;
        }

        // Geth checks memory range overflow before cold access, but memory gas overflow after it.
        if ((!coldAccess || initialGas >= coldCost) && Math.Max(inputSize, outputSize) > 0x1FFFFFFFE0UL)
        {
            vm.TraceOperationGasCost(constantCost);
            vm.TraceActionErrorDetails("out of gas: gas uint64 overflow");
            vm.TraceOperationReady(constantCost, "out of gas: gas uint64 overflow");
            return;
        }

        ulong oldWords = initialMemorySize / 32;
        ulong newWords = Math.Max(oldWords, (Math.Max(inputSize, outputSize) + 31) / 32);
        ulong memoryCost = (newWords - oldWords) * GasCostOf.Memory +
            newWords * newWords / 512 - oldWords * oldWords / 512;
        ulong transferCost = hasValueTransfer ? GasCostOf.CallValue : 0;
        ulong accessCost = coldAccess ? coldCost - constantCost : 0;

        // Geth checks CALL memory/value affordability before account creation; EIP-7702 checks all intrinsic costs.
        if (spec.IsEip7702Enabled || coldAccess && initialGas < coldCost ||
            TOpCall.ExecutionType == ExecutionType.CALL && initialGas - constantCost - accessCost < memoryCost + transferCost)
        {
            vm.TraceOperationGasCost(constantCost);
            vm.TraceActionErrorDetails("out of gas: out of gas");
            vm.TraceOperationReady(constantCost, "out of gas: out of gas");
            return;
        }

        ulong intrinsicCost = memoryCost + transferCost + (newAccountCharge ? GasCostOf.NewAccount : 0);
        ulong forwardedGas;
        if (spec.Use63Over64Rule)
        {
            // Geth's pre-EIP-7702 calculator subtracts before checking intrinsic affordability.
            ulong availableGas = unchecked(initialGas - constantCost - accessCost - intrinsicCost);
            ulong cap = availableGas - availableGas / 64;
            forwardedGas = requestedGas.IsUint64 ? Math.Min(requestedGas.u0, cap) : cap;
        }
        else if (requestedGas.IsUint64)
        {
            forwardedGas = requestedGas.u0;
        }
        else
        {
            vm.TraceOperationGasCost(constantCost);
            vm.TraceActionErrorDetails("out of gas: gas uint64 overflow");
            vm.TraceOperationReady(constantCost, "out of gas: gas uint64 overflow");
            return;
        }

        ulong baseCost = intrinsicCost + accessCost;
        if (forwardedGas > ulong.MaxValue - baseCost)
        {
            vm.TraceOperationGasCost(constantCost);
            vm.TraceActionErrorDetails("out of gas: gas uint64 overflow");
            vm.TraceOperationReady(constantCost, "out of gas: gas uint64 overflow");
            return;
        }
        vm.TraceOperationGasCost(unchecked(constantCost + baseCost + forwardedGas));
        vm.TraceOperationReady(unchecked(constantCost + baseCost + forwardedGas), "out of gas");
    }

    private static bool TryGetTraceMemorySize(in UInt256 offset, in UInt256 length, out ulong size)
    {
        size = 0;
        if (length.IsZero) return true;
        if (!offset.IsUint64 || !length.IsUint64 || length.u0 > ulong.MaxValue - 31 ||
            offset.u0 > ulong.MaxValue - 31 - length.u0)
            return false;
        size = offset.u0 + length.u0;
        return true;
    }

    /// <summary>
    /// Reports a call that failed its depth or balance precheck as an action that entered no frame; the gas it
    /// would have forwarded, including the stipend, returns at once.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceRejectedCall<TGasPolicy, TOpCall>(
        VirtualMachine<TGasPolicy> vm,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        Address codeSource,
        in UInt256 callValue,
        ulong gas,
        bool isPrecompile,
        EvmExceptionType error)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
    {
        ExecutionEnvironment env = vm.VmState.Env;
        // The call already paid to expand memory over its input.
        bool loaded = vm.VmState.Memory.TryLoad(in dataOffset, in dataLength, out ReadOnlyMemory<byte> input);
        Debug.Assert(loaded, "The rejected call input was validated and expanded before its precheck.");
        vm.TraceActionStateGasReservoir(in vm.VmState.Gas);
        vm.TxTracer.ReportRejectedAction(gas, gas, callValue, env.ExecutingAccount, codeSource, input, TOpCall.ExecutionType, error, isPrecompile);
    }

    /// <summary>
    /// Ends a CALL that <see cref="VirtualMachine{TGasPolicy}.OnValueTransferCallPrecheck"/> rejected: pushes zero, stages
    /// <paramref name="revertData"/> as return data and copies it into the output window, and returns the reserved gas
    /// less <paramref name="gasUsed"/>, none of it when <paramref name="gasUsed"/> exceeds the reservation.
    /// </summary>
    /// <remarks>Only handlers compiled with <see cref="IOpCall.HasOpcodeHooks"/> reach it; it runs where the depth and
    /// balance checks would, so neither a child snapshot nor a frame exists yet.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvmExceptionType RejectCallByPrecheck<TGasPolicy, TOpCall, TTracingInst, TEip8037>(
        VirtualMachine<TGasPolicy> vm,
        ref EvmStack stack,
        ref TGasPolicy gas,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        in UInt256 outputOffset,
        UInt256 outputLength,
        Address codeSource,
        in UInt256 callValue,
        ulong gasLimit,
        bool isPrecompile,
        bool chargesNewAccount,
        byte[] revertData,
        ulong gasUsed)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
        where TTracingInst : struct, IFlag
        where TEip8037 : struct, IFlag
    {
        ulong returnedGas = gasLimit - Math.Min(gasUsed, gasLimit);
        if (DispatchFlags.ConstTracing && vm.IsTracingActions)
            TraceRevertedCallPrecheck<TGasPolicy, TOpCall>(vm, in dataOffset, in dataLength, codeSource, in callValue, gasLimit, returnedGas, isPrecompile, revertData);

        vm.ReturnDataBuffer = revertData;
        int copyLength = outputLength < (UInt256)revertData.Length ? (int)outputLength.u0 : revertData.Length;
        vm.VmState.Memory.SaveAfterGas(in outputOffset, revertData.AsSpan(0, copyLength));
        EvmExceptionType pushResult = stack.PushZero<TTracingInst, OnFlag>();

        if (TTracingInst.IsActive)
        {
            vm.TraceCallOutputWindow(in outputOffset, in outputLength);
            vm.EndInstructionTrace(TGasPolicy.GetRemainingGas(in gas));
        }

        TGasPolicy.UpdateGasUp(ref gas, returnedGas);
        // EIP-8037: no account is created for a rejected call, so refund the up-front NEW_ACCOUNT state charge.
        if (chargesNewAccount)
            vm.CreditStateGasRefund<TEip8037>(ref gas, TGasPolicy.GetNewAccountStateCost());
        if (TTracingInst.IsActive)
            vm.TxTracer.ReportGasUpdateForVmTrace(returnedGas, TGasPolicy.GetRemainingGas(in gas));
        return pushResult;
    }

    /// <summary>
    /// Reports a CALL that <see cref="VirtualMachine{TGasPolicy}.OnValueTransferCallPrecheck"/> rejected as an action that
    /// reverted at once with the precheck's revert data and <paramref name="gasLeft"/> of its gas left.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceRevertedCallPrecheck<TGasPolicy, TOpCall>(
        VirtualMachine<TGasPolicy> vm,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        Address codeSource,
        in UInt256 callValue,
        ulong gas,
        ulong gasLeft,
        bool isPrecompile,
        byte[] revertData)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
    {
        ExecutionEnvironment env = vm.VmState.Env;
        bool loaded = vm.VmState.Memory.TryLoad(in dataOffset, in dataLength, out ReadOnlyMemory<byte> input);
        Debug.Assert(loaded, "The rejected call input was validated and expanded before its precheck.");
        vm.TraceActionStateGasReservoir(in vm.VmState.Gas);
        vm.TxTracer.ReportAction(gas, callValue, env.ExecutingAccount, codeSource, input, TOpCall.ExecutionType, isPrecompile);
        vm.TxTracer.ReportActionRevert(gasLeft, revertData);
    }

    [MethodImpl(FullCallFrameInlining)]
    [SkipLocalsInit]
    internal static EvmExceptionType CreateFullCallFrame<TGasPolicy, TOpCall, TTracingInst, Eip8360>(
        VirtualMachine<TGasPolicy> vm,
        ref EvmStack stack,
        ref TGasPolicy gas,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        in UInt256 outputOffset,
        in UInt256 outputLength,
        CodeInfo codeInfo,
        Address target,
        Address caller,
        Address codeSource,
        ExecutionEnvironment env,
        in UInt256 callValue,
        ulong gasLimitUl,
        bool newAccountCharged)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
        where TTracingInst : struct, IFlag
        where Eip8360 : struct, IFlag
    {
        IWorldState state = vm.WorldState;
        if (InlinesPrecompileFrames && (TOpCall.ExecutionType == ExecutionType.CALL || TOpCall.ExecutionType == ExecutionType.CALLCODE) && !callValue.IsZero && codeInfo.Precompile is { } precompile
            && (!Eip8360.IsActive || vm.VmState.AccessTracker.TransientCreates is null)
            && TryRunValuePrecompileInCaller<TGasPolicy, TTracingInst>(vm, ref stack, ref gas, precompile, caller, target, in callValue, gasLimitUl,
                in dataOffset, in dataLength, in outputOffset, in outputLength, newAccountCharged, out EvmExceptionType inCallerResult))
        {
            return inCallerResult;
        }

        // Take a snapshot of the state for potential rollback.
        Snapshot snapshot = state.TakeSnapshot();
        // Subtract the transfer value from the caller's balance.
        if (TOpCall.ExecutionType != ExecutionType.DELEGATECALL && !callValue.IsZero) state.SubtractFromBalance(caller, in callValue, vm.Spec);

        // Load call data from memory.
        ReadOnlyMemory<byte> callData = vm.VmState.Memory.LoadInputAfterGas(in dataOffset, in dataLength);
        // Construct the execution environment for the call.
        ExecutionEnvironment callEnv = ExecutionEnvironment.Rent(
            vm.EnvironmentCache,
            codeInfo: codeInfo,
            executingAccount: target,
            caller: caller,
            codeSource: codeSource,
            callDepth: env.CallDepth + 1,
            value: in callValue,
            inputData: in callData);

        // Output offset is inconsequential when output length is 0.
        long outputDestination = outputLength.IsZero ? 0 : outputOffset.ToLong();

        TGasPolicy childGas = TGasPolicy.CreateChildFrameGas(ref gas, gasLimitUl);

        // Precompiles run no bytecode: where the build supports it, handle them inline, skipping the child
        // frame's round trip through the ExecuteTransaction dispatch loop.
        // EIP-8360 transfers take the full frame so its entry prices the TCREATE balance change.
        if (InlinesPrecompileFrames && codeInfo.IsPrecompile
            && (!Eip8360.IsActive || callValue.IsZero || vm.VmState.AccessTracker.TransientCreates is null))
        {
            return InlinePrecompileFrame<TGasPolicy, TOpCall, TTracingInst>(
                vm, callEnv, childGas, outputDestination, outputLength.ToLong(), in snapshot, ref stack, newAccountCharged);
        }

        // Rent a new call frame for executing the call.
        vm.ReturnData = VmState<TGasPolicy>.RentFrame(
            vm.FrameCache,
            gas: childGas,
            outputDestination: outputDestination,
            outputLength: outputLength.ToLong(),
            executionType: TOpCall.ExecutionType,
            isStatic: TOpCall.ExecutionType == ExecutionType.STATICCALL || vm.VmState.IsStatic,
            isCreateOnPreExistingAccount: false,
            env: callEnv,
            stateForAccessLists: in vm.VmState.AccessTracker,
            snapshot: in snapshot,
            newAccountCharged: newAccountCharged,
            frameJournalCheckpoint: vm.TxExecutionContext.FrameTxContext?.FrameJournalCheckpoint ?? 0);

        return EvmExceptionType.Suspend;
    }

    /// <summary>
    /// Attempts to execute a STATICCALL into a precompile inline, without renting a full child call frame.
    /// </summary>
    /// <remarks>
    /// The implementation is build-specific: mainline runs the precompile directly, while the zkEVM guest
    /// declines (returns <c>false</c>) so the call flows through its dedicated <c>InlinePrecompileCall</c> path.
    /// </remarks>
    /// <returns><c>true</c> when the call was handled inline (with the outcome in <paramref name="result"/>); otherwise <c>false</c>.</returns>
    [SkipLocalsInit]
    private static partial bool TryInlineStaticPrecompileCall<TGasPolicy, TTracingInst>(
        VirtualMachine<TGasPolicy> vm,
        ref EvmStack stack,
        ref TGasPolicy gas,
        in UInt256 dataOffset,
        UInt256 dataLength,
        in UInt256 outputOffset,
        UInt256 outputLength,
        IPrecompile precompile,
        Address target,
        Address codeSource,
        ulong gasLimitUl,
        out EvmExceptionType result)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag;

    /// <summary>Attempts to run a CALL or CALLCODE that moves value to a precompile in the calling frame, with no snapshot.</summary>
    /// <remarks>Only builds where <c>InlinesPrecompileFrames</c> is set, the zkEVM guest's, run it; the others decline.</remarks>
    /// <returns><c>true</c> when the call ran (with the outcome in <paramref name="result"/>); otherwise <c>false</c>, with nothing charged or changed.</returns>
    private static partial bool TryRunValuePrecompileInCaller<TGasPolicy, TTracingInst>(
        VirtualMachine<TGasPolicy> vm,
        ref EvmStack stack,
        ref TGasPolicy gas,
        IPrecompile precompile,
        Address caller,
        Address target,
        in UInt256 callValue,
        ulong gasLimitUl,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        in UInt256 outputOffset,
        in UInt256 outputLength,
        bool newAccountCharged,
        out EvmExceptionType result)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag;

    /// <summary>
    /// Runs a CALL to a precompile within the calling frame, without renting a child frame for the
    /// <c>ExecuteTransaction</c> dispatch loop.
    /// </summary>
    /// <remarks>Only builds where <c>InlinesPrecompileFrames</c> is set, the zkEVM guest's, call this.</remarks>
    private static partial EvmExceptionType InlinePrecompileFrame<TGasPolicy, TOpCall, TTracingInst>(
        VirtualMachine<TGasPolicy> vm,
        ExecutionEnvironment callEnv,
        TGasPolicy childGas,
        long outputOffset,
        long outputLength,
        in Snapshot snapshot,
        ref EvmStack stack,
        bool newAccountCharged)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
        where TTracingInst : struct, IFlag;

    /// <summary>
    /// Executes the RETURN opcode.
    /// Pops a memory offset and a length from the stack, updates memory cost, and sets the return data.
    /// Returns an error if the opcode is executed in an invalid context.
    /// </summary>
    /// <param name="vm">The current virtual machine instance.</param>
    /// <param name="stack">The EVM stack from which the offset and length are popped.</param>
    /// <param name="gas">The gas which is updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.Stop"/> on success, with the frame's output staged in
    /// <see cref="VirtualMachine{TGasPolicy}.ReturnData"/>; otherwise, an error such as
    /// <see cref="EvmExceptionType.StackUnderflow"/> or <see cref="EvmExceptionType.OutOfGas"/>.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionReturn<TGasPolicy, TTracingInst>(
        ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Pop memory position and length for the return data.
        if (!stack.PopMemoryPositionAndUInt256(out UInt256 position, out UInt256 length))
            goto StackUnderflow;

        // Update the memory cost for the region being returned.
        if (DispatchFlags.ConstTracing && TTracingInst.IsActive)
            vm.TraceMemoryOperationGasCost(in position, in length);

        if (!TGasPolicy.UpdateMemoryCost(ref gas, in position, in length, ref vm.VmState.Memory))
        {
            goto OutOfGas;
        }

        vm.StageReturnData(vm.VmState.Memory.LoadLaidOutSpanAfterGas(in position, in length), isRevert: false, EvmPooledMemory.IsSwizzled);

        return EvmExceptionType.Stop;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }
}
