// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Xdc.RLP;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Nethermind.Xdc.Test;

[Parallelizable(ParallelScope.All)]
public class XdcHeaderValidatorTests
{
    [Test]
    public void Validate_NotAnXdcHeader_ThrowsArgumentException()
    {
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        BlockHeader header = Build.A.BlockHeader.WithParent(parent).TestObject;
        XdcHeaderValidator validator = new(Substitute.For<IBlockTree>(), Substitute.For<IQuorumCertificateManager>(), Substitute.For<ISealValidator>(), Substitute.For<ISpecProvider>(), Timestamper.Default, Substitute.For<ILogManager>());

        Assert.That(() => validator.Validate(header, parent, false, out _), Throws.TypeOf<ArgumentException>());
    }

    public static IEnumerable<TestCaseData> HeaderTestCases()
    {
        XdcBlockHeaderBuilder blockHeaderBuilder = CreateValidHeader();

        yield return new TestCaseData(blockHeaderBuilder, true).SetName("Valid header");

        blockHeaderBuilder = CreateValidHeader().WithValidator([]);
        yield return new TestCaseData(blockHeaderBuilder, false).SetName("Missing block seal");

        blockHeaderBuilder = CreateValidHeader();
        blockHeaderBuilder.WithExtraData([]);
        yield return new TestCaseData(blockHeaderBuilder, false).SetName("No consensus data");

        blockHeaderBuilder = CreateValidHeader();
        blockHeaderBuilder.WithNonce(XdcConstants.NonceDropVoteValue + 1);
        yield return new TestCaseData(blockHeaderBuilder, false).SetName("Invalid nonce above drop vote");

        blockHeaderBuilder = CreateValidHeader();
        blockHeaderBuilder.WithNonce(XdcConstants.NonceAuthVoteValue - 1);
        yield return new TestCaseData(blockHeaderBuilder, false).SetName("Invalid nonce below auth vote");

        blockHeaderBuilder = CreateValidHeader();
        blockHeaderBuilder.WithMixHash(Hash256.FromBytesWithPadding([0x01]));
        yield return new TestCaseData(blockHeaderBuilder, false).SetName("Invalid mix hash");

        blockHeaderBuilder = CreateValidHeader();
        blockHeaderBuilder.WithUnclesHash(Hash256.FromBytesWithPadding([0x01]));
        yield return new TestCaseData(blockHeaderBuilder, false).SetName("Invalid uncles hash");

        blockHeaderBuilder = CreateValidHeader();
        blockHeaderBuilder.WithDifficulty(2);
        yield return new TestCaseData(blockHeaderBuilder, false).SetName("Invalid difficulty");

        blockHeaderBuilder = CreateValidHeader();
        blockHeaderBuilder.WithDifficulty(2);
        blockHeaderBuilder.WithTotalDifficulty(1);
        yield return new TestCaseData(blockHeaderBuilder, false).SetName("Invalid total difficulty");

        static XdcBlockHeaderBuilder CreateValidHeader()
        {
            XdcBlockHeaderBuilder blockHeaderBuilder = (XdcBlockHeaderBuilder)Build.A
                .XdcBlockHeader()
                .WithGeneratedExtraConsensusData()
                .WithMixHash(Hash256.Zero);
            return blockHeaderBuilder;
        }
    }

    [TestCaseSource(nameof(HeaderTestCases))]
    public void Validate_HeaderWithDifferentValues_ReturnsExpected(XdcBlockHeaderBuilder headerBuilder, bool expected)
    {
        BlockHeader headerParent = Build.A
            .XdcBlockHeader()
            .WithMixHash(Hash256.Zero)
            .TestObject;
        headerBuilder.WithParent(headerParent);

        XdcHeaderValidator validator = CreateValidator(false, false);

        Assert.That(validator.Validate(headerBuilder.TestObject, headerParent, false, out string? error), Is.EqualTo(expected), "Error was: " + error);
    }

    [Test]
    public void Validate_HeaderWithoutEthereumRoots_IgnoresEnabledEips([Values] bool withdrawalsEnabled, [Values] bool beaconRootEnabled)
    {
        BlockHeader parent = Build.A.XdcBlockHeader().WithMixHash(Hash256.Zero).TestObject;
        BlockHeader header = Build.A.XdcBlockHeader()
            .WithGeneratedExtraConsensusData()
            .WithMixHash(Hash256.Zero)
            .WithParent(parent)
            .TestObject;
        XdcHeaderValidator validator = CreateValidator(withdrawalsEnabled, beaconRootEnabled);

        bool valid = validator.Validate(header, parent, false, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(header.WithdrawalsRoot, Is.Null);
            Assert.That(header.ParentBeaconBlockRoot, Is.Null);
            Assert.That(valid, Is.True, error);
        }
    }

    [TestCase(15UL, true)]
    [TestCase(16UL, false)]
    public void Validate_HeaderAheadOfTheClock_AcceptsOnlyTheAllowance(ulong secondsAhead, bool expected)
    {
        const ulong now = 1_000_000;
        BlockHeader parent = Build.A.XdcBlockHeader().WithMixHash(Hash256.Zero).WithTimestamp(now).TestObject;
        BlockHeader header = Build.A.XdcBlockHeader()
            .WithGeneratedExtraConsensusData()
            .WithMixHash(Hash256.Zero)
            .WithParent(parent)
            .WithTimestamp(now + secondsAhead)
            .TestObject;
        XdcHeaderValidator validator = CreateValidator(false, false, new ManualTimestamper(DateTime.UnixEpoch.AddSeconds(now)));

        bool result = validator.Validate(header, parent, false, out string? error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(expected), error);
            if (!expected) Assert.That(error, Is.EqualTo(BlockErrorMessages.FutureSealParameters));
        }
    }

    public static IEnumerable<TestCaseData> MalformedExtraDataCases()
    {
        byte[] blockInfo = RlpList(Rlp.Encode(Hash256.Zero), Rlp.Encode(1UL), Rlp.Encode(1UL));
        byte[] quorumCert = RlpList(blockInfo, RlpList(), Rlp.Encode(450UL));

        yield return new TestCaseData(ExtraData(RlpList(Rlp.Encode(1UL), quorumCert)), true).SetName("Well-formed extra data");
        yield return new TestCaseData(ExtraData([.. RlpList(Rlp.Encode(1UL), quorumCert), 0x80]), false).SetName("Trailing bytes after extra fields");
        yield return new TestCaseData(ExtraData(RlpList(Rlp.Encode(1UL), quorumCert, Rlp.Encode(0UL))), false).SetName("Extra item in extra fields");
        yield return new TestCaseData(ExtraData(RlpList(Rlp.Encode(1UL), RlpList(blockInfo, RlpList(), Rlp.Encode(450UL), Rlp.Encode(0UL)))), false).SetName("Extra item in quorum certificate");
        yield return new TestCaseData(ExtraData(RlpList(Rlp.Encode(1UL), RlpList(RlpList(Rlp.Encode(Hash256.Zero), Rlp.Encode(1UL), Rlp.Encode(1UL), Rlp.Encode(0UL)), RlpList(), Rlp.Encode(450UL)))), false).SetName("Extra item in block info");
        yield return new TestCaseData(ExtraData(RlpList(Rlp.Encode(1UL), RlpList(RlpList(Rlp.Encode(new byte[31]), Rlp.Encode(1UL), Rlp.Encode(1UL)), RlpList(), Rlp.Encode(450UL)))), false).SetName("Short block info hash");
        yield return new TestCaseData(ExtraData(RlpList(Rlp.Encode(1UL), RlpList())), false).SetName("Empty quorum certificate");
        yield return new TestCaseData(ExtraData(RlpList(Rlp.Encode(1UL), RlpList(RlpList(), RlpList(), Rlp.Encode(450UL)))), false).SetName("Empty block info");
        yield return new TestCaseData(ExtraData([0xc5, 0x01]), false).SetName("Truncated extra fields");

        static byte[] ExtraData(byte[] fields) => [XdcConstants.ConsensusVersion, .. fields];
    }

    [TestCaseSource(nameof(MalformedExtraDataCases))]
    public void Validate_ExtraDataEncoding_ReturnsExpected(byte[] extraData, bool expected)
    {
        BlockHeader parent = Build.A.XdcBlockHeader().WithMixHash(Hash256.Zero).TestObject;
        BlockHeader header = Build.A.XdcBlockHeader()
            .WithMixHash(Hash256.Zero)
            .WithExtraData(extraData)
            .WithParent(parent)
            .TestObject;

        bool valid = CreateValidator(false, false).Validate(header, parent, false, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.EqualTo(expected), error);
            Assert.That(error, expected ? Is.Null : Is.Not.Null);
        }
    }

    [TestCase(304, true)]
    [TestCase(305, false)]
    public void Validate_ExtraDataSize_CappedAt20KiB(int signatureCount, bool expected)
    {
        BlockHeader parent = Build.A.XdcBlockHeader().WithMixHash(Hash256.Zero).TestObject;
        BlockHeader header = Build.A.XdcBlockHeader()
            .WithGeneratedExtraConsensusData(signatureCount)
            .WithMixHash(Hash256.Zero)
            .WithParent(parent)
            .TestObject;
        Assume.That(header.ExtraData.Length, expected ? Is.InRange(20_001, 20 * 1024) : Is.GreaterThan(20 * 1024));

        bool valid = CreateValidator(false, false).Validate(header, parent, false, out string? error);

        Assert.That(valid, Is.EqualTo(expected), error);
    }

    [TestCase(0UL, true)]
    [TestCase(1UL, false)]
    public void Validate_BaseFeeBeforeEip1559_ReturnsExpected(ulong baseFee, bool expected)
    {
        BlockHeader parent = Build.A.XdcBlockHeader().WithMixHash(Hash256.Zero).TestObject;
        BlockHeader header = Build.A.XdcBlockHeader()
            .WithBaseFee(baseFee)
            .WithGeneratedExtraConsensusData()
            .WithMixHash(Hash256.Zero)
            .WithParent(parent)
            .TestObject;

        bool valid = CreateValidator(false, false).Validate(header, parent, false, out string? error);

        Assert.That(valid, Is.EqualTo(expected), error);
    }

    [Test]
    public void Validate_ExplicitZeroBaseFeeBeforeEip1559_FailsHashCheck()
    {
        BlockHeader parent = Build.A.XdcBlockHeader().WithMixHash(Hash256.Zero).TestObject;
        BlockHeader withBaseFee = Build.A.XdcBlockHeader()
            .WithBaseFee(1)
            .WithGeneratedExtraConsensusData()
            .WithMixHash(Hash256.Zero)
            .WithParent(parent)
            .TestObject;
        XdcHeaderDecoder decoder = new();
        byte[] encoded = decoder.Encode(withBaseFee);
        Assume.That(encoded[^1], Is.EqualTo(0x01));
        encoded[^1] = 0x80;
        RlpReader reader = new(encoded);
        BlockHeader header = decoder.Decode(ref reader)!;
        Assume.That(header.BaseFeePerGas.IsZero);

        bool valid = CreateValidator(false, false).Validate(header, parent, false, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False);
            Assert.That(error, Does.StartWith("InvalidHeaderHash"));
        }
    }

    private static byte[] RlpList(params byte[][] items)
    {
        byte[] content = [.. items.SelectMany(static item => item)];
        byte[] result = new byte[Rlp.LengthOfSequence(content.Length)];
        int position = Rlp.StartSequence(result, 0, content.Length);
        content.CopyTo(result, position);
        return result;
    }

    private static XdcHeaderValidator CreateValidator(bool withdrawalsEnabled, bool beaconRootEnabled, ITimestamper? timestamper = null)
    {
        ISealValidator sealValidator = Substitute.For<ISealValidator>();
        sealValidator.ValidateSeal(Arg.Any<BlockHeader>(), Arg.Any<bool>()).Returns(true);
        sealValidator.ValidateParams(Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<bool>()).Returns(true);
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec releaseSpec = Substitute.For<IXdcReleaseSpec>();
        releaseSpec.IsEip4895Enabled.Returns(withdrawalsEnabled);
        releaseSpec.IsEip4788Enabled.Returns(beaconRootEnabled);
        releaseSpec.GasLimitBoundDivisor.Returns(1UL);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        IQuorumCertificateManager quorumCertificateManager = Substitute.For<IQuorumCertificateManager>();
        quorumCertificateManager.VerifyCertificate(Arg.Any<QuorumCertificate>(), Arg.Any<XdcBlockHeader>(), out _).Returns(true);
        return new XdcHeaderValidator(Substitute.For<IBlockTree>(), quorumCertificateManager, sealValidator, specProvider, timestamper ?? Timestamper.Default, Substitute.For<ILogManager>());
    }
}
