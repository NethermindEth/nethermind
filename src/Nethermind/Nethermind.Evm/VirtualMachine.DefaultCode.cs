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
    /// <c>isValidSignature</c> call asks the Keystore with a <c>STATICCALL</c> frame one level deeper.
    /// </summary>
    /// <remarks>
    /// The frame runs twice, on the dispatch loop's own state stack, so nesting of calls never nests on the .NET stack. The first run
    /// answers at once or stages the Keystore frame; the run that resumes it, once that frame has returned, translates its
    /// outcome into the answer, so the Keystore's output is never return data of the default code.
    /// </remarks>
    private CallResult RunDefaultCode(VmState<TGasPolicy> vmState, in (Address? CreatedAddress, bool? Success) previousCallResult)
    {
        ExecutionEnvironment env = vmState.Env;
        if (vmState.IsContinuation)
        {
            return new CallResult(Eip8141DefaultCode.Erc1271Output(
                Eip8141DefaultCode.KeystoreAccepts(previousCallResult.Success.GetValueOrDefault(), ReturnDataBuffer.Span)), precompileSuccess: null);
        }

        ReadOnlySpan<byte> data = (EvmPooledMemory.IsSwizzled ? SwizzledMemory.ToNatural(env.InputData) : env.InputData).Span;
        uint selector = data.Length >= sizeof(uint) ? BinaryPrimitives.ReadUInt32BigEndian(data) : 0;
        if (selector != Eip8141Constants.Erc1271Selector)
        {
            return new CallResult(Eip8141DefaultCode.ReceiverOutput(selector) ?? [], precompileSuccess: null);
        }

        if (!Eip8141DefaultCode.TryReadIsValidSignature(data, out ReadOnlySpan<byte> hash, out ReadOnlySpan<byte> signature))
        {
            return new CallResult(Eip8141DefaultCode.Erc1271Output(false), precompileSuccess: null);
        }

        IReleaseSpec spec = BlockExecutionContext.Spec;
        if (!Eip8141DefaultCode.TryChargeKeystoreCall(_worldState, _txExecutionContext.BalDataMeter, ref vmState.Gas, in vmState.AccessTracker,
                spec, Eip8141DefaultCode.AuthenticateInputLength(signature.Length)))
        {
            return new CallResult(EvmExceptionType.OutOfGas);
        }

        if (env.CallDepth >= MaxCallDepth)
        {
            return new CallResult(Eip8141DefaultCode.Erc1271Output(false), precompileSuccess: null);
        }

        byte[] input = Eip8141DefaultCode.EncodeAuthenticate(env.ExecutingAccount, Eip8141DefaultCode.ComputeCallMessage(env.ExecutingAccount, hash), signature);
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
}
