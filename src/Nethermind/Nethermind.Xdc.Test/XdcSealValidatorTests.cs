// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Nethermind.Xdc.Test;

[Parallelizable(ParallelScope.All)]
internal class XdcSealValidatorTests
{
    private static bool IsEpochSwitch(XdcBlockHeader header, IXdcReleaseSpec spec)
    {
        if (spec.SwitchBlock == header.Number)
        {
            return true;
        }
        ExtraFieldsV2? extraFields = header.ExtraConsensusData;
        if (extraFields is null)
        {
            //Should this throw instead?
            return false;
        }
        ulong parentRound = extraFields.QuorumCert!.ProposedBlockInfo.Round;
        ulong epochStart = extraFields.BlockRound - extraFields.BlockRound % spec.EpochLength;

        return parentRound < epochStart;
    }

    [Test]
    public void ValidateSeal_NotXdcHeader_ThrowArgumentException()
    {
        XdcSealValidator validator = new(Substitute.For<IMasternodesCalculator>(), Substitute.For<IEpochSwitchManager>(), Substitute.For<ISpecProvider>());
        BlockHeader header = Build.A.BlockHeader.TestObject;

        Assert.That(() => validator.ValidateSeal(header), Throws.InstanceOf<ArgumentException>());
    }

    [TestCase(9UL, (byte)2, true)]
    [TestCase(10UL, (byte)0, true)]
    [TestCase(10UL, (byte)1, true)]
    [TestCase(10UL, (byte)2, false)]
    public void should_validate_seal_encoding_from_activation(ulong number, byte recoveryByte, bool expected)
    {
        XdcSealValidator validator = new(
            Substitute.For<IMasternodesCalculator>(),
            Substitute.For<IEpochSwitchManager>(),
            Substitute.For<ISpecProvider>(),
            new XdcChainSpecEngineParameters { CanonicalSealTransition = 10 });
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Number = number;
        header.Author = header.Beneficiary = TestItem.AddressA;
        byte[] signature = new byte[Signature.Size];
        signature[^1] = recoveryByte;
        header.Validator = signature;

        Assert.That(validator.ValidateSeal(header), Is.EqualTo(expected));
    }

    [Test]
    public void ValidateSeal_ValidSeal_ReturnsTrue()
    {
        EthereumEcdsa ecdsa = new(0);
        XdcSealValidator validator = new(Substitute.For<IMasternodesCalculator>(), Substitute.For<IEpochSwitchManager>(), Substitute.For<ISpecProvider>());
        XdcBlockHeader header = Build.A.XdcBlockHeader()
        .TestObject;
        header.Beneficiary = TestItem.AddressA;
        header.Validator = ecdsa.Sign(TestItem.PrivateKeyA, header).BytesWithRecovery;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validator.ValidateSeal(header), Is.True);
            Assert.That(header.Author, Is.EqualTo(TestItem.AddressA));
        }
    }

    public static IEnumerable<TestCaseData> InvalidSignatureCases()
    {
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        header.Beneficiary = TestItem.AddressA;
        yield return new TestCaseData(header, Array.Empty<byte>())
            .SetName("EmptySignature");

        header = Build.A.XdcBlockHeader().TestObject;
        header.Beneficiary = TestItem.AddressA;
        yield return new TestCaseData(header, new byte[65])
            .SetName("ZeroSignature65Bytes");

        header = Build.A.XdcBlockHeader().TestObject;
        header.Beneficiary = TestItem.AddressA;
        yield return new TestCaseData(header, new byte[66])
            .SetName("ZeroSignature66Bytes");

        header = Build.A.XdcBlockHeader().TestObject;
        header.Beneficiary = TestItem.AddressA;
        byte[] extraLongSignature = new byte[66];
        byte[] keyASig = new EthereumEcdsa(0).Sign(TestItem.PrivateKeyA, header).BytesWithRecovery;
        keyASig.CopyTo(extraLongSignature, 0);
        yield return new TestCaseData(header, extraLongSignature)
            .SetName("ValidSignatureExtraLong");

        header = Build.A.XdcBlockHeader().TestObject;
        header.Beneficiary = TestItem.AddressA;
        byte[] keyBSig = new EthereumEcdsa(0).Sign(TestItem.PrivateKeyB, header).BytesWithRecovery;
        yield return new TestCaseData(header, keyBSig)
            .SetName("WrongSignerSignature");

        header = Build.A.XdcBlockHeader().TestObject;
        header.Beneficiary = TestItem.AddressA;
        byte[] foldedRecoveryIdSig = new EthereumEcdsa(0).Sign(TestItem.PrivateKeyA, header).BytesWithRecovery;
        foldedRecoveryIdSig[64] += 2;
        yield return new TestCaseData(header, foldedRecoveryIdSig)
            .SetName("RecoveryIdAboveOne");

        header = Build.A.XdcBlockHeader().TestObject;
        header.Beneficiary = TestItem.AddressA;
        Signature keyASeal = new EthereumEcdsa(0).Sign(TestItem.PrivateKeyA, header);
        yield return new TestCaseData(header, XdcTestHelper.CreateMalleableSignature(keyASeal).BytesWithRecovery)
            .SetName("HighS");
    }

    [TestCaseSource(nameof(InvalidSignatureCases))]
    public void ValidateSeal_SignatureIsInvalid_ReturnsFalse(XdcBlockHeader header, byte[] validatorSig)
    {
        XdcSealValidator validator = new(Substitute.For<IMasternodesCalculator>(), Substitute.For<IEpochSwitchManager>(), Substitute.For<ISpecProvider>());
        header.Validator = validatorSig;

        Assert.That(validator.ValidateSeal(header), Is.False);
    }

    [Test]
    public void ValidateParams_NotXdcHeader_ThrowArgumentException()
    {
        XdcSealValidator validator = new(Substitute.For<IMasternodesCalculator>(), Substitute.For<IEpochSwitchManager>(), Substitute.For<ISpecProvider>());
        BlockHeader header = Build.A.BlockHeader.TestObject;

        Assert.That(() => validator.ValidateSeal(header), Throws.InstanceOf<ArgumentException>());
    }

    public static IEnumerable<TestCaseData> SealParameterCases()
    {
        (XdcBlockHeaderBuilder headerBuilder, PrivateKey[] masterSigners) = CreateValidEpochSwitchHeader();
        //Base valid control case
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), true)
            .SetName("EpochSwitchValidControlCase");

        (headerBuilder, masterSigners) = CreateValidEpochSwitchHeader();
        headerBuilder.WithExtraData(Array.Empty<byte>());
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), false)
            .SetName("MissingExtraData");

        (headerBuilder, masterSigners) = CreateValidEpochSwitchHeader();
        //Current round is same as QC round
        headerBuilder.WithExtraFieldsV2(new ExtraFieldsV2(1, CreateQc(new BlockRoundInfo(Hash256.Zero, 1, 1), masterSigners, 1)));
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), false)
            .SetName("CurrentRoundSameAsQcRound");

        (headerBuilder, masterSigners) = CreateValidEpochSwitchHeader();
        //Invalid nonce for epoch switch
        headerBuilder.WithNonce(1);
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), false)
            .SetName("InvalidEpochSwitchNonce");

        (headerBuilder, masterSigners) = CreateValidEpochSwitchHeader();
        //Remove one from validator list
        headerBuilder.WithValidators(masterSigners.Select(m => m.Address).Take(masterSigners.Length - 1).ToArray());
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), false)
            .SetName("ValidatorListMissingOne");

        (headerBuilder, masterSigners) = CreateValidEpochSwitchHeader();
        //Remove one from epoch candidates
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address).Take(masterSigners.Length - 1), Array.Empty<Address>(), false)
            .SetName("EpochCandidatesMissingOne");

        (headerBuilder, masterSigners) = CreateValidEpochSwitchHeader();
        //Header penalties not matching epoch snapshot
        headerBuilder.WithPenalties(new[] { Address.Zero });
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), false)
            .SetName("HeaderPenaltiesNotInSnapshot");

        (headerBuilder, masterSigners) = CreateValidEpochSwitchHeader();
        //Header penalties not matching epoch snapshot
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), new[] { Address.Zero }, false)
            .SetName("SnapshotPenaltiesNotInHeader");

        (headerBuilder, masterSigners) = CreateValidEpochSwitchHeader();
        //Block sealer is not the leader in this round
        headerBuilder.WithAuthor(masterSigners[1].Address);
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), false)
            .SetName("BlockSealerIsNotLeader");

        (headerBuilder, masterSigners) = CreateValidNonEpochSwitchHeader();
        //Non-epoch switch valid control case
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), true)
            .SetName("NonEpochSwitchValidControlCase");

        (headerBuilder, masterSigners) = CreateValidNonEpochSwitchHeader();
        //Validators is not empty
        headerBuilder.WithValidators([Address.Zero]);
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), false)
            .SetName("NonEpochSwitchValidatorsNotEmpty");

        (headerBuilder, masterSigners) = CreateValidNonEpochSwitchHeader();
        //Penalties is not empty
        headerBuilder.WithPenalties([Address.Zero]);
        yield return new TestCaseData(headerBuilder, masterSigners.Select(m => m.Address), Array.Empty<Address>(), false)
            .SetName("NonEpochSwitchPenaltiesNotEmpty");


        (XdcBlockHeaderBuilder headerBuilder, PrivateKey[] masterSigners) CreateValidEpochSwitchHeader()
        {
            XdcBlockHeaderBuilder headerBuilder = Build.A.XdcBlockHeader();

            PrivateKeyGenerator keyBuilder = new();
            PrivateKey[] masterSigners = Enumerable.Range(0, 108).Select(i => keyBuilder.Generate()).ToArray();
            PrivateKey[] qcSigners = masterSigners.Take(72).ToArray();

            ExtraFieldsV2 extraFieldsV2 = new(1800, CreateQc(new BlockRoundInfo(Hash256.Zero, 1, 1), masterSigners, 1));
            headerBuilder.WithExtraFieldsV2(extraFieldsV2);
            headerBuilder.WithValidators(masterSigners.Select(m => m.Address).ToArray());
            headerBuilder.WithAuthor(masterSigners[0].Address);
            return (headerBuilder, masterSigners);
        }

        (XdcBlockHeaderBuilder headerBuilder, PrivateKey[] masterSigners) CreateValidNonEpochSwitchHeader()
        {
            XdcBlockHeaderBuilder headerBuilder = Build.A.XdcBlockHeader();

            PrivateKeyGenerator keyBuilder = new();
            PrivateKey[] masterSigners = Enumerable.Range(0, 108).Select(i => keyBuilder.Generate()).ToArray();
            PrivateKey[] qcSigners = masterSigners.Take(72).ToArray();

            ExtraFieldsV2 extraFieldsV2 = new(901, CreateQc(new BlockRoundInfo(Hash256.Zero, 900, 1), masterSigners, 1));
            headerBuilder.WithExtraFieldsV2(extraFieldsV2);
            headerBuilder.WithValidators(Array.Empty<byte>());
            headerBuilder.WithAuthor(masterSigners[1].Address);
            return (headerBuilder, masterSigners);
        }
    }

    [TestCaseSource(nameof(SealParameterCases))]
    public void ValidateParams_HeaderHasDifferentSealParameters_ReturnsExpected(XdcBlockHeaderBuilder headerBuilder, IEnumerable<Address> epochCandidates, IEnumerable<Address> penalties, bool expected)
    {
        XdcBlockHeader parent =
            Build.A.XdcBlockHeader()
            .TestObject;
        headerBuilder.WithParent(parent);

        XdcBlockHeader header = headerBuilder.TestObject;

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec releaseSpec = Substitute.For<IXdcReleaseSpec>();
        releaseSpec.EpochLength.Returns(900UL);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);

        IMasternodesCalculator masternodesCalculator = Substitute.For<IMasternodesCalculator>();
        masternodesCalculator.CalculateNextEpochMasternodes(Arg.Any<ulong>(), Arg.Any<Hash256>(), Arg.Any<IXdcReleaseSpec>())
            .Returns((epochCandidates.ToArray(), penalties.ToArray()));
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.GetEpochSwitchInfo(Arg.Any<XdcBlockHeader>()).Returns(new EpochSwitchInfo(epochCandidates.ToArray(), [], [], new BlockRoundInfo(Hash256.Zero, 0, 0)));
        epochSwitchManager.GetEpochSwitchInfo(Arg.Any<Hash256>()).Returns(new EpochSwitchInfo(epochCandidates.ToArray(), [], [], new BlockRoundInfo(Hash256.Zero, 0, 0)));

        bool isEpochSwitch = IsEpochSwitch(header, releaseSpec);
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>()).Returns(isEpochSwitch);

        XdcSealValidator validator = new(masternodesCalculator, epochSwitchManager, specProvider);

        Assert.That(validator.ValidateParams(parent, header), Is.EqualTo(expected));
    }

    [Test]
    public void ValidateParams_ReorderedEpochSwitchValidators_AreRejectedFromTheFork([Values] bool forkActive, [Values] bool reordered)
    {
        Address[] masternodes = [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC];
        Address[] inHeader = reordered ? [TestItem.AddressA, TestItem.AddressC, TestItem.AddressB] : masternodes;
        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithValidators(inHeader)
            .WithExtraFieldsV2(new ExtraFieldsV2(900, new QuorumCertificate(new BlockRoundInfo(Hash256.Zero, 899, 1), [], 1)))
            .TestObject;
        header.Author = masternodes[0];

        IXdcReleaseSpec releaseSpec = Substitute.For<IXdcReleaseSpec>();
        releaseSpec.EpochLength.Returns(900UL);
        releaseSpec.IsTipValidatorOrderEnabled.Returns(forkActive);
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        IMasternodesCalculator masternodesCalculator = Substitute.For<IMasternodesCalculator>();
        masternodesCalculator.CalculateNextEpochMasternodes(Arg.Any<ulong>(), Arg.Any<Hash256>(), Arg.Any<IXdcReleaseSpec>())
            .Returns((masternodes, Array.Empty<Address>()));
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>()).Returns(true);
        XdcSealValidator validator = new(masternodesCalculator, epochSwitchManager, specProvider);

        Assert.That(validator.ValidateParams(Build.A.XdcBlockHeader().TestObject, header, out string? error), Is.EqualTo(!(forkActive && reordered)), error);
    }

    // Snapshots exist only once their gap block is processed, so forward sync must defer such a header, not reject it.
    [Test]
    public void ValidateParams_SnapshotOrEpochInfoMissing_ThrowsNotReady([Values] bool isEpochSwitch)
    {
        XdcBlockHeader parent = Build.A.XdcBlockHeader().TestObject;
        XdcBlockHeaderBuilder headerBuilder = Build.A.XdcBlockHeader()
            .WithExtraFieldsV2(new ExtraFieldsV2(901, new QuorumCertificate(new BlockRoundInfo(Hash256.Zero, 900, 1), [], 1)))
            .WithValidators(Array.Empty<byte>());
        headerBuilder.WithParent(parent);
        XdcBlockHeader header = headerBuilder.TestObject;

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec releaseSpec = Substitute.For<IXdcReleaseSpec>();
        releaseSpec.EpochLength.Returns(900UL);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);

        IMasternodesCalculator masternodesCalculator = Substitute.For<IMasternodesCalculator>();
        masternodesCalculator.CalculateNextEpochMasternodes(Arg.Any<ulong>(), Arg.Any<Hash256>(), Arg.Any<IXdcReleaseSpec>())
            .Returns(((Address[], Address[])?)null);
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>()).Returns(isEpochSwitch);
        epochSwitchManager.GetEpochSwitchInfo(Arg.Any<XdcBlockHeader>()).Returns((EpochSwitchInfo?)null);

        XdcSealValidator validator = new(masternodesCalculator, epochSwitchManager, specProvider);

        Assert.That(() => validator.ValidateParams(parent, header, out _), Throws.TypeOf<BlockTreeNotReadyException>());
    }

    private static QuorumCertificate CreateQc(BlockRoundInfo roundInfo, PrivateKey[] keys, ulong gapNumber)
    {
        EthereumEcdsa ecdsa = new(0);

        //Fake the sigs by signing empty hash
        IEnumerable<Signature> signatures = keys.Select(k => ecdsa.Sign(k, Keccak.Compute(Hash256.Zero.Bytes)));

        return new QuorumCertificate(roundInfo, signatures.ToArray(), gapNumber);
    }
}
