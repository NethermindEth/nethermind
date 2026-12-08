// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class Eip7851Tests : VirtualMachineTestsBase
{
    private static readonly Address Implementation = TestItem.AddressC;
    private static readonly Address NewDelegate = TestItem.AddressD;

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.BogotaBlockTimestamp;
    protected override ISpecProvider SpecProvider => new TestSpecProvider(new OverridableReleaseSpec(Eip7805Prototype.Instance) { IsEip7851Enabled = true });

    private static byte[] Indicator(byte version, Address target) => Bytes.Concat([0xef, 0x01, version], target.Bytes);

    private TestAllTracerWithOutput ExecuteAsDelegated(byte[] accountCode, Address target)
    {
        TestState.CreateAccount(Implementation, 0);
        TestState.InsertCode(Implementation, Prepare.EvmCode.PushData(target).Op(Instruction.SETSELFDELEGATE).MSTORE(0).Return(32, 0).Done, Spec);
        return Execute(accountCode);
    }

    [TestCase((byte)0x00)]
    [TestCase((byte)0x01)]
    public void Delegated_account_gets_an_ecdsa_disabled_indicator(byte version)
    {
        TestAllTracerWithOutput result = ExecuteAsDelegated(Indicator(version, Implementation), NewDelegate);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(UInt256.One));
            AssertCodeHash(Recipient, Keccak.Compute(Indicator(0x01, NewDelegate)));
        }
    }

    [Test]
    public void Zero_delegate_pushes_zero_and_keeps_the_code()
    {
        byte[] accountCode = Indicator(0x00, Implementation);

        TestAllTracerWithOutput result = ExecuteAsDelegated(accountCode, Address.Zero);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(UInt256.Zero));
            AssertCodeHash(Recipient, Keccak.Compute(accountCode));
        }
    }

    [Test]
    public void Account_without_a_delegation_halts()
    {
        byte[] code = Prepare.EvmCode.PushData(NewDelegate).Op(Instruction.SETSELFDELEGATE).MSTORE(0).Return(32, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
            AssertCodeHash(Recipient, Keccak.Compute(code));
        }
    }

    [Test]
    public void Reverted_top_level_frame_keeps_the_code()
    {
        byte[] accountCode = Indicator(0x00, Implementation);
        TestState.CreateAccount(Implementation, 0);
        TestState.InsertCode(Implementation, Prepare.EvmCode.PushData(NewDelegate).Op(Instruction.SETSELFDELEGATE).Op(Instruction.POP).Revert(0, 0).Done, Spec);

        Execute(accountCode);

        AssertCodeHash(Recipient, Keccak.Compute(accountCode));
    }

    [Test]
    public void Ecdsa_transaction_from_an_ecdsa_disabled_sender_is_rejected()
    {
        (Block block, Transaction tx) = PrepareTx(Activation, 100_000UL, Prepare.EvmCode.STOP().Done);
        TestState.InsertCode(Sender, Indicator(0x01, Implementation), Spec);

        TransactionResult result = _processor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance);

        Assert.That(result.TransactionExecuted, Is.False);
    }
}
