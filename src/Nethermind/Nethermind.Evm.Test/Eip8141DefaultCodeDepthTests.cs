// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>The depth at which the EIP-8141 default code of a keyed account and its call to the Keystore run.</summary>
public class Eip8141DefaultCodeDepthTests : VirtualMachineTestsBase
{
    private static readonly Address KeyedAccount = TestItem.AddressC;

    [TestCase(VirtualMachineStatics.MaxCallDepth - 4, true, true)]
    [TestCase(VirtualMachineStatics.MaxCallDepth - 3, true, false)]
    [TestCase(VirtualMachineStatics.MaxCallDepth - 1, true, false)]
    [TestCase(VirtualMachineStatics.MaxCallDepth, false, false)]
    public void Call_IsValidSignatureAtDepth_RunsTheKeystoreTwoLevelsBelowTheCaller(int callerDepth, bool callSucceeds, bool isValid)
    {
        OverridableReleaseSpec spec = new(Bogota.Instance) { IsEip8141Enabled = true, IsEip7851Enabled = true };
        Eip8141KeystoreContracts.Deploy(TestState, spec);
        Eip8141KeystoreContracts.DeployContract(TestState, spec, KeyedAccount,
            [.. Eip7851Constants.DelegationHeader, .. Eip8141Constants.DefaultAccountAddress.Bytes]);
        Eip8141KeystoreContracts.AddRow(TestState, spec, KeyedAccount, Eip8141KeystoreContracts.KeyId(SenderKey.Address));
        byte[] input = IsValidSignatureData(KeyedAccount);
        int outputOffset = (input.Length + 31) / 32 * 32;
        byte[] code = Prepare.EvmCode.StoreDataInMemory(0, input)
            .PushData(32).PushData(outputOffset).PushData(input.Length).PushData(0).PushData(0).PushData(KeyedAccount).PushData(5_000_000)
            .Op(Instruction.CALL).PushData(outputOffset + 32).Op(Instruction.MSTORE)
            .Return(64, outputOffset).Done;
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(new CodeInfo(code), executingAccount: Contract, caller: Sender,
            codeSource: Contract, callDepth: callerDepth, value: UInt256.Zero, inputData: ReadOnlyMemory<byte>.Empty);
        StackAccessTracker accessTracker = new();
        using VmState<EthereumGasPolicy> vmState = VmState<EthereumGasPolicy>.RentTopLevel(new EthereumGasPolicy { Value = 10_000_000 },
            ExecutionType.CALL, env, in accessTracker, Snapshot.Empty);
        Machine.SetBlockExecutionContext(new BlockExecutionContext(Build.A.Block.TestObject.Header, spec));
        Machine.SetTxExecutionContext(new TxExecutionContext(Sender, CodeInfoRepository, null, UInt256.Zero));

        TransactionSubstate substate = Machine.ExecuteTransaction<OffFlag>(vmState, TestState, NullTxTracer.Instance);

        byte[] expectedAnswer = new byte[32];
        if (callSucceeds) BinaryPrimitives.WriteUInt32BigEndian(expectedAnswer, isValid ? 0x1626ba7eu : 0xffffffffu);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError, Is.False);
            Assert.That(substate.Output.Span[..32].ToArray(), Is.EqualTo(expectedAnswer), "answer");
            Assert.That(substate.Output.Span[63], Is.EqualTo(callSucceeds ? 1 : 0), "call succeeded");
        }
    }

    private static byte[] IsValidSignatureData(Address account)
    {
        byte[] hash = Keccak.Compute("permit"u8).BytesToArray();
        Signature signature = new Ecdsa().Sign(SenderKey, Eip8141DefaultCode.ComputeCallMessage(account, hash));
        byte[] auth = Eip8141KeystoreContracts.SignatureAuth([.. signature.Bytes, (byte)(signature.RecoveryId + 27)]);
        byte[] data = new byte[4 + 96 + (auth.Length + 31) / 32 * 32];
        BinaryPrimitives.WriteUInt32BigEndian(data, 0x1626ba7e);
        hash.CopyTo(data, 4);
        data[4 + 32 + 31] = 64;
        data[4 + 64 + 31] = (byte)auth.Length;
        auth.CopyTo(data, 4 + 96);
        return data;
    }
}
