// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.Evm;

public static partial class EvmInstructions
{
    /// <summary>Whether a <c>CALL</c> or <c>STATICCALL</c> to <paramref name="codeSource"/>, delegated to <paramref name="delegated"/>,
    /// is an EIP-8141 call to the default code: the account holds <c>0xef0101 || DEFAULT_ACCOUNT</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CallsDefaultCode<TGasPolicy, TOpCall>(VirtualMachine<TGasPolicy> vm, Address codeSource, Address? delegated)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall =>
        TOpCall.ExecutionType is ExecutionType.CALL or ExecutionType.STATICCALL
        && delegated == Eip8141Constants.DefaultAccountAddress
        && vm.Spec.IsEip8141Enabled
        && Eip7851Constants.IsEcdsaDisabledDelegatedCode(vm.CodeInfoRepository.GetCachedCodeInfoNoDelegation(codeSource, vm.Spec).CodeSpan);

    /// <summary>
    /// EIP-8141 call to the default code of <paramref name="account"/>, evaluated natively in the caller on the call's gas: an ERC-1271
    /// <c>isValidSignature</c>, the vouch operation, or otherwise a call to empty code.
    /// </summary>
    /// <remarks>
    /// The value moves first, as in any call. A revert gives back the gas left, a halt consumes it, and both undo the value, the
    /// vouch and the accesses warmed on the way.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvmExceptionType CallDefaultCode<TGasPolicy, TOpCall, TTracingInst, TEip7708>(
        VirtualMachine<TGasPolicy> vm,
        ref EvmStack stack,
        ref TGasPolicy gas,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        in UInt256 outputOffset,
        UInt256 outputLength,
        Address caller,
        Address account,
        in UInt256 callValue,
        ulong gasLimitUl)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
        where TTracingInst : struct, IFlag
        where TEip7708 : struct, IFlag
    {
        IReleaseSpec spec = vm.Spec;
        IWorldState state = vm.WorldState;
        ReadOnlyMemory<byte> input = vm.VmState.Memory.LoadAfterGas(in dataOffset, in dataLength);
        ReadOnlySpan<byte> data = input.Span;
        TGasPolicy childGas = TGasPolicy.CreateChildFrameGas(ref gas, gasLimitUl);
        bool reportsAction = vm.IsTracingActions;
        if (TTracingInst.IsActive) vm.EndInstructionTrace(TGasPolicy.GetRemainingGas(in gas));
        if (reportsAction) vm.TxTracer.ReportAction(gasLimitUl, callValue, caller, account, input, TOpCall.ExecutionType);
        Snapshot snapshot = state.TakeSnapshot();
        StackAccessTracker accessTracker = vm.VmState.AccessTracker;
        accessTracker.TakeSnapshot();
        VmState<TGasPolicy> vmState = vm.VmState;
        long savedRefund = vmState.Refund;
        long savedStateGasRefundAdvanced = vmState.StateGasRefundAdvanced;
        vmState.StateGasRefundAdvanced = 0;
        EvmExceptionType outcome = EvmExceptionType.None;

        if (TOpCall.ExecutionType == ExecutionType.CALL && !callValue.IsZero && caller != account)
        {
            state.SubtractFromBalance(caller, in callValue, spec);
            vm.AddTransferLog<TEip7708>(caller, account, in callValue);
            if (accessTracker.TransientCreates is not null
                && !vm.TryChargeTransientCreateTransfer(vmState, ref childGas, caller, account, in callValue, isNewTransientCreate: false))
            {
                outcome = EvmExceptionType.OutOfGas;
            }
            else
            {
                state.AddToBalanceAndCreateIfNotEmpty(account, TOpCall.ExecutionType, in callValue, spec);
            }
        }

        long childStateGasRefundAdvanced = vmState.StateGasRefundAdvanced;
        vmState.StateGasRefundAdvanced = savedStateGasRefundAdvanced;
        FrameTxContext? frameContext = vm.TxExecutionContext.FrameTxContext;
        BalDataMeter? balDataMeter = vm.TxExecutionContext.BalDataMeter;
        byte[]? output = null;
        if (outcome == EvmExceptionType.None && data.Length >= sizeof(uint) && BinaryPrimitives.ReadUInt32BigEndian(data) == Eip8141Constants.Erc1271Selector)
        {
            outcome = TGasPolicy.TryConsume(ref childGas, Eip8141Constants.CallClaimGas)
                ? Eip8141DefaultCode.IsValidSignature(state, balDataMeter, frameContext, account, data, ref childGas, in accessTracker, spec)
                : EvmExceptionType.OutOfGas;
            if (outcome != EvmExceptionType.OutOfGas)
            {
                output = Eip8141DefaultCode.Erc1271Output(outcome == EvmExceptionType.None);
                outcome = EvmExceptionType.None;
            }
        }
        else if (outcome == EvmExceptionType.None && data.Length >= 1 && data[0] == Eip8141Constants.VouchSelector)
        {
            outcome = data.Length < Eip8141Constants.VouchDataLength ? EvmExceptionType.Revert
                : vm.VmState.IsStatic || TOpCall.ExecutionType == ExecutionType.STATICCALL ? EvmExceptionType.StaticCallViolation
                : !TGasPolicy.TryConsume(ref childGas, Eip8141Constants.CallClaimGas) ? EvmExceptionType.OutOfGas
                : Eip8141DefaultCode.ProvesCall(state, balDataMeter, frameContext, account, data[Eip8141Constants.VouchDataLength..],
                    data[..Eip8141Constants.VouchDataLength], ref childGas, in accessTracker, spec);
            if (outcome == EvmExceptionType.None)
            {
                if (TGasPolicy.TryConsume(ref childGas, Eip8141Constants.VouchGas)) Eip8141DefaultCode.WriteVouch(in accessTracker, account, data);
                else outcome = EvmExceptionType.OutOfGas;
            }
        }

        if (outcome != EvmExceptionType.None)
        {
            state.Restore(snapshot);
            accessTracker.Restore();
            vmState.Refund = savedRefund;
            if (childStateGasRefundAdvanced > 0) TGasPolicy.RemoveStateGasRefundFromReservoir(ref childGas, childStateGasRefundAdvanced);
            ulong returnedGas = 0;
            if (outcome == EvmExceptionType.Revert)
            {
                returnedGas = TGasPolicy.GetRemainingGas(in childGas);
                if (reportsAction) vm.TxTracer.ReportActionRevert(returnedGas, default);
                TGasPolicy.UpdateGasUp(ref gas, returnedGas);
                TGasPolicy.RestoreChildStateGas(ref gas, in childGas);
            }
            else
            {
                if (reportsAction) vm.TxTracer.ReportActionError(outcome);
                TGasPolicy.ClearExecutionGas(ref childGas);
                TGasPolicy.RestoreChildStateGasOnHalt(ref gas, in childGas);
            }

            vm.ReturnDataBuffer = default;
            EvmExceptionType failedPush = stack.PushZero<TTracingInst, OnFlag>();
            if (TTracingInst.IsActive) vm.TxTracer.ReportGasUpdateForVmTrace(returnedGas, TGasPolicy.GetRemainingGas(in gas));
            return failedPush;
        }

        ulong gasLeft = TGasPolicy.GetRemainingGas(in childGas);
        if (reportsAction) vm.TxTracer.ReportActionEnd(gasLeft, output ?? default(ReadOnlyMemory<byte>));
        if (childStateGasRefundAdvanced > 0)
            vmState.StateGasRefundAdvanced += TGasPolicy.DiscardStateGas(ref gas, childStateGasRefundAdvanced, vmState.InitialStateGasUsed);
        TGasPolicy.Refund(ref gas, in childGas);
        TGasPolicy.RepayStateGasSpill(ref gas);
        vm.ReturnDataBuffer = output ?? default(ReadOnlyMemory<byte>);
        if (output is not null)
        {
            int copyLength = outputLength < (UInt256)output.Length ? (int)outputLength.ToLong() : output.Length;
            vm.VmState.Memory.SaveAfterGas(in outputOffset, output.AsSpan(0, copyLength));
        }

        EvmExceptionType pushResult = stack.PushBytes<TTracingInst>(StatusCode.SuccessBytes.Span);
        if (TTracingInst.IsActive) vm.TxTracer.ReportGasUpdateForVmTrace(gasLeft, TGasPolicy.GetRemainingGas(in gas));
        return pushResult;
    }
}
