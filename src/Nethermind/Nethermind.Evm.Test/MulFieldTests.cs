// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.PQ.Ethereum.LeanVm;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>The leanPCS draft's MULFIELD opcode, on the vectors of <c>eip-draft-mulfield.md</c>.</summary>
public class MulFieldTests : VirtualMachineTestsBase
{
    private const string General = "89abcdef012345670123456789abcdef1122334455667788";
    private OverridableReleaseSpec _spec = null!;

    protected override ISpecProvider SpecProvider => new TestSpecProvider(_spec);
    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.OsakaBlockTimestamp;

    public override void Setup()
    {
        _spec = new OverridableReleaseSpec(Osaka.Instance) { IsMulFieldEnabled = true };
        base.Setup();
    }

    [TestCase("00", "ffffffffffffffffffffffffffffffff", "00", TestName = "MulField_Zero")]
    [TestCase("01", General, General, TestName = "MulField_Identity")]
    [TestCase("8000000000000000", "02", "1b", TestName = "MulField_ReducesY64")]
    [TestCase("010000000000000000", "010000000000000000", "0100000000000000000000000000000000", TestName = "MulField_XTimesX")]
    [TestCase("0100000000000000000000000000000000", "010000000000000000", "010000000000000001", TestName = "MulField_ReducesX3")]
    [TestCase("0100000000000000000000000000000000", "0100000000000000000000000000000000", "0100000000000000010000000000000000", TestName = "MulField_ReducesX4")]
    [TestCase("deadbeefcafebabe000000000000000000000000000000000000000000000003", "ffffffffffffffff000000000000000000000000000000000000000000000005", "0f", TestName = "MulField_IgnoresTheTop64Bits")]
    [TestCase(General, "76543210fedcba98fedcba98765432108877665544332211", "9b5b56e683333f9a34fe0837b98372ec0582f07534f387ac", TestName = "MulField_General")]
    [TestCase(General, "77a03c15498943f1e174884492d38e2a9140e3533b154f69", "01", TestName = "MulField_Inverse")]
    public void MulField_MatchesTheDraftVectors(string a, string b, string product)
    {
        UInt256 expected = new(Bytes.FromHexString(product), isBigEndian: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new UInt256(Execute(ReturnProduct(a, b)).ReturnValue, isBigEndian: true), Is.EqualTo(expected));
            Assert.That(new UInt256(Execute(ReturnProduct(b, a)).ReturnValue, isBigEndian: true), Is.EqualTo(expected));
        }
    }

    /// <summary>The product must not depend on whether the processor has a carry-less multiply.</summary>
    [Test]
    public void Clmul_WithoutVectorInstructions_GivesTheSameProduct()
    {
        Random random = new(1);
        for (int i = 0; i < 1_000; i++)
        {
            ulong a = (ulong)random.NextInt64(long.MinValue, long.MaxValue), b = (ulong)random.NextInt64(long.MinValue, long.MaxValue);
            Assert.That(Gf2.ClmulPlain(a, b), Is.EqualTo(Gf2.Clmul(a, b)));
        }
    }

    [TestCase(16UL, StatusCode.Success)]
    [TestCase(15UL, StatusCode.Failure)]
    public void MulField_Costs10Gas(ulong gas, byte status)
    {
        byte[] code = Prepare.EvmCode.PushData(2).PushData(3).Op(Instruction.MULFIELD).Done;

        Assert.That(Execute(BlockNumber, GasCostOf.Transaction + gas, code, Timestamp).StatusCode, Is.EqualTo(status));
    }

    [Test]
    public void MulField_OneOperand_Underflows() =>
        Assert.That(Execute(Prepare.EvmCode.PushData(2).Op(Instruction.MULFIELD).Done).StatusCode, Is.EqualTo(StatusCode.Failure));

    [Test]
    public void MulField_FlagOff_IsAnInvalidOpcode()
    {
        // Opcode tables are cached per spec instance, so the flag has to be off before the first run.
        _spec.IsMulFieldEnabled = false;

        Assert.That(Execute(ReturnProduct("02", "03")).StatusCode, Is.EqualTo(StatusCode.Failure));
    }

    private static byte[] ReturnProduct(string a, string b) => Prepare.EvmCode
        .PushData(Bytes.FromHexString(b)).PushData(Bytes.FromHexString(a)).Op(Instruction.MULFIELD)
        .PushData(0).Op(Instruction.MSTORE).PushData(32).PushData(0).Op(Instruction.RETURN).Done;
}
