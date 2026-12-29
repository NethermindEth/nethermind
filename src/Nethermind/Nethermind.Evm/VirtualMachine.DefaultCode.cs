// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Int256;
using static Nethermind.Evm.VirtualMachineStatics;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    /// <summary>
    /// Evaluates the EIP-8141 default code of a keyed account as a frame of its own: it answers the call from its input, and for an
    /// <c>isValidSignature</c> or <c>vouch</c> call asks the Keystore with a <c>STATICCALL</c> frame one level deeper.
    /// </summary>
    /// <remarks>
    /// The frame runs twice, on the dispatch loop's own state stack, so nesting of calls never nests on the .NET stack. The first run
    /// answers at once or stages the Keystore frame; the run that resumes it, once that frame has returned, translates its
    /// outcome into the answer, so the Keystore's output is never return data of the default code.
    /// </remarks>
    private CallResult RunDefaultCode(VmState<TGasPolicy> vmState, in (Address? CreatedAddress, bool? Success) previousCallResult)
    {
        ExecutionEnvironment env = vmState.Env;
        ReadOnlySpan<byte> data = (EvmPooledMemory.IsSwizzled ? SwizzledMemory.ToNatural(env.InputData) : env.InputData).Span;
        uint selector = data.Length >= sizeof(uint) ? BinaryPrimitives.ReadUInt32BigEndian(data) : 0;
        bool isVouchCall = selector == Eip8141Constants.VouchCallSelector;
        if (vmState.IsContinuation)
        {
            bool accepted = Eip8141DefaultCode.KeystoreAccepts(previousCallResult.Success.GetValueOrDefault(), ReturnDataBuffer.Span);
            return isVouchCall ? CompleteVouchCall(vmState, data, accepted) : new CallResult(Eip8141DefaultCode.Erc1271Output(accepted), precompileSuccess: null);
        }

        if (isVouchCall && vmState.IsStatic)
        {
            return new CallResult(EvmExceptionType.StaticCallViolation);
        }

        if (selector != Eip8141Constants.Erc1271Selector && !isVouchCall)
        {
            return new CallResult(Eip8141DefaultCode.ReceiverOutput(selector) ?? [], precompileSuccess: null);
        }

        if (!(isVouchCall
                ? Eip8141DefaultCode.TryReadVouchCall(data, out ReadOnlySpan<byte> signedData, out ReadOnlySpan<byte> auth)
                : Eip8141DefaultCode.TryReadIsValidSignature(data, out signedData, out auth)))
        {
            return UnauthorizedCall(isVouchCall);
        }

        IReleaseSpec spec = BlockExecutionContext.Spec;
        if (!Eip8141DefaultCode.TryChargeKeystoreCall(_worldState, _txExecutionContext.BalDataMeter, ref vmState.Gas, in vmState.AccessTracker,
                spec, Eip8141DefaultCode.AuthenticateInputLength(auth.Length)))
        {
            return new CallResult(EvmExceptionType.OutOfGas);
        }

        if (env.CallDepth >= MaxCallDepth)
        {
            return UnauthorizedCall(isVouchCall);
        }

        byte[] input = Eip8141DefaultCode.EncodeAuthenticate(env.ExecutingAccount, Eip8141DefaultCode.ComputeCallMessage(env.ExecutingAccount, signedData), auth);
        TGasPolicy.TryReserveChildGas(ref vmState.Gas, in UInt256.MaxValue, spec, out ulong childGasLimit);
        TGasPolicy childGas = TGasPolicy.CreateChildFrameGas(ref vmState.Gas, childGasLimit);
        Address keystore = Eip8141Constants.KeystoreAddress;
        ExecutionEnvironment keystoreEnv = ExecutionEnvironment.Rent(
            EnvironmentCache,
            codeInfo: _codeInfoRepository.GetCachedCodeInfoNoDelegation(keystore, spec),
            executingAccount: keystore,
            caller: env.ExecutingAccount,
            codeSource: keystore,
            callDepth: env.CallDepth + 1,
            value: in UInt256.Zero,
            inputData: EvmPooledMemory.IsSwizzled ? SwizzledMemory.FromNatural(input) : input);
        Snapshot snapshot = _worldState.TakeSnapshot();
        return new CallResult(VmState<TGasPolicy>.RentFrame(
            FrameCache,
            gas: childGas,
            outputDestination: 0,
            outputLength: 0,
            executionType: ExecutionType.STATICCALL,
            isStatic: true,
            isCreateOnPreExistingAccount: false,
            env: keystoreEnv,
            stateForAccessLists: in vmState.AccessTracker,
            snapshot: in snapshot,
            frameJournalCheckpoint: _txExecutionContext.FrameTxContext?.FrameJournalCheckpoint ?? 0));
    }

    private static CallResult UnauthorizedCall(bool isVouchCall) => isVouchCall
        ? new CallResult(default, precompileSuccess: null, shouldRevert: true, EvmExceptionType.Revert)
        : new CallResult(Eip8141DefaultCode.Erc1271Output(false), precompileSuccess: null);

    /// <summary>Completes a <c>vouch</c> call once the Keystore has answered: an unauthorized call reverts, an authorized one is charged
    /// <c>VOUCH_GAS</c> and writes the vouch storage of the called account.</summary>
    private static CallResult CompleteVouchCall(VmState<TGasPolicy> vmState, ReadOnlySpan<byte> data, bool authorized)
    {
        if (!authorized) return UnauthorizedCall(isVouchCall: true);
        if (!TGasPolicy.TryConsume(ref vmState.Gas, Eip8141Constants.VouchGas)) return new CallResult(EvmExceptionType.OutOfGas);

        Eip8141DefaultCode.WriteVouch(in vmState.AccessTracker, vmState.Env.ExecutingAccount, data[sizeof(uint)..]);
        return CallResult.Empty();
    }
}
