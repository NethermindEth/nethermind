// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Xdc.Errors;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Xdc.Test.Helpers;

namespace Nethermind.Xdc.Test;

[Parallelizable(ParallelScope.All)]
public class QuorumCertificateManagerTest
{
    [Test]
    public void VerifyCertificate_CertificateIsNull_ThrowsArgumentNullException()
    {
        QuorumCertificateManager quorumCertificateManager = new(
            new XdcConsensusContext(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IEpochSwitchManager>(),
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());

        Assert.That(() => quorumCertificateManager.VerifyCertificate(null!, Build.A.XdcBlockHeader().TestObject, out _), Throws.ArgumentNullException);
    }

    [Test]
    public void VerifyCertificate_HeaderIsNull_ThrowsArgumentNullException()
    {
        QuorumCertificateManager quorumCertificateManager = new(
            new XdcConsensusContext(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IEpochSwitchManager>(),
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());

        Assert.That(() => quorumCertificateManager.VerifyCertificate(Build.A.QuorumCertificate().TestObject, null!, out _), Throws.ArgumentNullException);
    }

    public static IEnumerable<TestCaseData> QcCases()
    {
        XdcBlockHeaderBuilder headerBuilder = Build.A.XdcBlockHeader().WithGeneratedExtraConsensusData();
        PrivateKeyGenerator keyBuilder = new();
        PrivateKey[] keys = keyBuilder.Generate(20).ToArray();
        IEnumerable<Address> masterNodes = keys.Select(k => k.Address);
        int quorumCount = (int)Math.Ceiling(keys.Length * 0.667);

        //Base valid control case
        yield return new TestCaseData(XdcTestHelper.CreateQc(new BlockRoundInfo(headerBuilder.TestObject.Hash!, 1, 1), 0, keys), headerBuilder, keys.Select(k => k.Address), true)
            .SetName("BaseValidControlCase");

        //Not enough signatures
        yield return new TestCaseData(XdcTestHelper.CreateQc(new BlockRoundInfo(headerBuilder.TestObject.Hash!, 1, 1), 0, [.. keys.Take(quorumCount - 1)]), headerBuilder, keys.Select(k => k.Address), false)
            .SetName("NotEnoughSignatures");

        //1 Vote is not master node
        yield return new TestCaseData(XdcTestHelper.CreateQc(new BlockRoundInfo(headerBuilder.TestObject.Hash!, 1, 1), 0, keys), headerBuilder, keys.Skip(1).Select(k => k.Address), false)
            .SetName("VoteIsNotMasterNode");

        //Wrong gap number
        yield return new TestCaseData(XdcTestHelper.CreateQc(new BlockRoundInfo(headerBuilder.TestObject.Hash!, 1, 1), 1, keys), headerBuilder, masterNodes, false)
            .SetName("WrongGapNumber");

        //Wrong block number in QC
        yield return new TestCaseData(XdcTestHelper.CreateQc(new BlockRoundInfo(headerBuilder.TestObject.Hash!, 1, 2), 0, keys), headerBuilder, masterNodes, false)
            .SetName("WrongBlockNumber");

        //Wrong hash in QC
        yield return new TestCaseData(XdcTestHelper.CreateQc(new BlockRoundInfo(Hash256.Zero, 1, 1), 0, keys), headerBuilder, masterNodes, false)
            .SetName("WrongHash");

        //Wrong round number in QC
        yield return new TestCaseData(XdcTestHelper.CreateQc(new BlockRoundInfo(headerBuilder.TestObject.Hash!, 0, 1), 0, keys), headerBuilder, masterNodes, false)
            .SetName("WrongRoundNumber");

        //N byte-distinct signatures but only N-1 unique signer addresses (keys[0] signs twice via ECDSA malleability)
        BlockRoundInfo roundInfo = new(headerBuilder.TestObject.Hash!, 1, 1);
        Signature[] sigs = XdcTestHelper.CreateVoteSignatures(roundInfo, 0, [.. keys.Take(quorumCount - 1)]);
        Signature malleable = XdcTestHelper.CreateMalleableSignature(sigs[0]);
        yield return new TestCaseData(new QuorumCertificate(roundInfo, [.. sigs, malleable], 0), headerBuilder, masterNodes, false)
            .SetName("MalleableDuplicateSigner");

        Signature[] quorumSigs = XdcTestHelper.CreateVoteSignatures(roundInfo, 0, [.. keys.Take(quorumCount)]);
        yield return new TestCaseData(new QuorumCertificate(roundInfo, [.. quorumSigs, quorumSigs[0]], 0), headerBuilder, masterNodes, true)
            .SetName("RepeatedSignerWithQuorum");

        Signature[] foldedRecoveryIdSigs = [XdcTestHelper.CreateFoldedRecoveryIdSignature(quorumSigs[0]), .. quorumSigs[1..]];
        yield return new TestCaseData(new QuorumCertificate(roundInfo, foldedRecoveryIdSigs, 0), headerBuilder, masterNodes, false)
            .SetName("RecoveryIdAboveOne");

        Signature[] highOnlySigs = XdcTestHelper.CreateVoteSignatures(roundInfo, 0, [.. keys.Take(quorumCount)])
            .Select(XdcTestHelper.CreateMalleableSignature)
            .ToArray();
        yield return new TestCaseData(new QuorumCertificate(roundInfo, highOnlySigs, 0), headerBuilder, masterNodes, false)
            .SetName("MalleableHighSOnly");
    }

    [TestCaseSource(nameof(QcCases))]
    public void VerifyCertificate_QcWithDifferentParameters_ReturnsExpected(QuorumCertificate quorumCert, XdcBlockHeaderBuilder xdcBlockHeaderBuilder, IEnumerable<Address> masternodes, bool expected)
    {
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager
            .GetEpochSwitchInfo(Arg.Any<XdcBlockHeader>())
            .Returns(new EpochSwitchInfo(masternodes.ToArray(), [], [], new BlockRoundInfo(Hash256.Zero, 1, 10)));
        epochSwitchManager
            .GetEpochSwitchInfo(Arg.Any<Hash256>())
            .Returns(new EpochSwitchInfo(masternodes.ToArray(), [], [], new BlockRoundInfo(Hash256.Zero, 1, 10)));
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        xdcReleaseSpec.EpochLength.Returns(900UL);
        xdcReleaseSpec.Gap.Returns(450UL);
        xdcReleaseSpec.CertificateThreshold.Returns(0.667);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        QuorumCertificateManager quorumCertificateManager = new(
            new XdcConsensusContext(),
            Substitute.For<IBlockTree>(),
            specProvider,
            epochSwitchManager,
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());

        Assert.That(quorumCertificateManager.VerifyCertificate(quorumCert, xdcBlockHeaderBuilder.TestObject, out _), Is.EqualTo(expected));
    }

    [Test]
    public void Initialize_GenesisBlockWithNoConsensusData_SetsHighestQCAndRound()
    {
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        xdcReleaseSpec.SwitchBlock.Returns(900UL);
        xdcReleaseSpec.Gap.Returns(450UL);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        XdcConsensusContext context = new();
        QuorumCertificateManager quorumCertificateManager = new(
            context,
            Substitute.For<IBlockTree>(),
            specProvider,
            Substitute.For<IEpochSwitchManager>(),
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());

        XdcBlockHeader genesisBlock = Build.A.XdcBlockHeader().WithNumber(0).TestObject;

        Assert.That(() => quorumCertificateManager.Initialize(genesisBlock), Throws.Nothing);
        Assert.That(context.HighestQC, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.HighestQC.ProposedBlockInfo.BlockNumber, Is.EqualTo(0));
            Assert.That(context.HighestQC.ProposedBlockInfo.Round, Is.EqualTo(0UL));
            Assert.That(context.CurrentRound, Is.EqualTo(1UL));
        }
    }

    [Test]
    public void CommitCertificate_HeaderDoesNotExists_ThrowInvalidOperationException()
    {
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        XdcConsensusContext context = new();
        QuorumCertificateManager quorumCertificateManager = new(
            context,
            Substitute.For<IBlockTree>(),
            specProvider,
            epochSwitchManager,
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());
        QuorumCertificate qc = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(Hash256.Zero, 1, 0)).TestObject;

        Assert.That(() => quorumCertificateManager.CommitCertificate(qc), Throws.TypeOf<IncomingMessageBlockNotFoundException>());
    }

    [Test]
    public void CommitCertificate_QcHasHigherRound_HighestQCIsSet()
    {
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        XdcConsensusContext context = new();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcBlockHeader targetHeader = Build.A.XdcBlockHeader().WithGeneratedExtraConsensusData().TestObject;
        blockTree.FindHeader(Arg.Any<Hash256>()).Returns(targetHeader);
        QuorumCertificateManager quorumCertificateManager = new(
            context,
            blockTree,
            specProvider,
            epochSwitchManager,
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());
        context.HighestQC = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(Hash256.Zero, 0, 1)).TestObject;
        QuorumCertificate qc = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(targetHeader.Hash!, 1, 0)).TestObject;
        quorumCertificateManager.CommitCertificate(qc);

        Assert.That(context.HighestQC, Is.EqualTo(qc));
    }

    [Test]
    public void CommitCertificate_TargetHeaderDoesNotHaveQc_ThrowBlockchainException()
    {
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        XdcConsensusContext context = new();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcBlockHeader targetHeader = Build.A.XdcBlockHeader().TestObject;
        blockTree.FindHeader(Arg.Any<Hash256>()).Returns(targetHeader);
        QuorumCertificateManager quorumCertificateManager = new(
            context,
            blockTree,
            specProvider,
            epochSwitchManager,
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());
        QuorumCertificate qc = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(targetHeader.Hash!, 1, 0)).TestObject;

        Assert.That(() => quorumCertificateManager.CommitCertificate(qc), Throws.TypeOf<BlockchainException>());
    }

    [Test]
    public void CommitCertificate_ParentQcHasHigherRound_LockQCIsSetToParent([Values] bool lockQcIsNull)
    {
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        XdcConsensusContext context = new();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcBlockHeader targetHeader = Build.A.XdcBlockHeader().WithGeneratedExtraConsensusData().TestObject;
        blockTree.FindHeader(Arg.Any<Hash256>()).Returns(targetHeader);
        QuorumCertificateManager quorumCertificateManager = new(
            context,
            blockTree,
            specProvider,
            epochSwitchManager,
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());

        if (lockQcIsNull)
            context.LockQC = null;
        else
            context.LockQC = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(Hash256.Zero, 0, 1)).TestObject;
        QuorumCertificate qc = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(targetHeader.Hash!, 2, 0)).TestObject;
        quorumCertificateManager.CommitCertificate(qc);

        Assert.That(context.LockQC, Is.EqualTo(targetHeader.ExtraConsensusData!.QuorumCert));
    }

    [Test]
    public void CommitCertificate_QcHasHigherRoundThanCurrent_CurrentRoundIsAdvancedByQcRoundPlusOne()
    {
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        XdcConsensusContext context = new();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcBlockHeader targetHeader = Build.A.XdcBlockHeader().WithGeneratedExtraConsensusData().TestObject;
        blockTree.FindHeader(Arg.Any<Hash256>()).Returns(targetHeader);
        QuorumCertificateManager quorumCertificateManager = new(
            context,
            blockTree,
            specProvider,
            epochSwitchManager,
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());
        context.HighestQC = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(Hash256.Zero, 0, 1)).TestObject;
        QuorumCertificate qc = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(targetHeader.Hash!, 1, 0)).TestObject;
        quorumCertificateManager.CommitCertificate(qc);

        Assert.That(context.CurrentRound, Is.EqualTo(qc.ProposedBlockInfo.Round + 1));
    }


    public enum CommitFailure { None, Forensics, ForkChoice }

    [Test]
    public void CommitCertificate_RoundsAreContinuous_GrandParentHeaderIsFinalized([Values] CommitFailure firstCallFailure)
    {
        XdcBlockHeader[] chain = BuildConsecutiveRounds(3);
        Hash256 committed = chain[0].Hash!;
        IForensicsProcessor forensics = Substitute.For<IForensicsProcessor>();
        (QuorumCertificateManager manager, IBlockTree blockTree, XdcConsensusContext context) = CreateManager(chain, forensics);
        QuorumCertificate qc = CreateQcFor(chain[2]);

        Callback failOnce = Callback.FirstThrow(new IOException());
        if (firstCallFailure == CommitFailure.Forensics)
            forensics.When(f => f.ForensicsMonitoring(Arg.Any<IEnumerable<XdcBlockHeader>>(), qc)).Do(failOnce);
        if (firstCallFailure == CommitFailure.ForkChoice)
            blockTree.When(t => t.ForkChoiceUpdated(committed, committed)).Do(failOnce);

        if (firstCallFailure != CommitFailure.None)
        {
            Assert.That(() => manager.CommitCertificate(qc), Throws.TypeOf<IOException>());
            Assert.That(context.HighestCommitBlock!.Hash, Is.EqualTo(committed), "a failed write must not move the committed block back");
        }

        manager.CommitCertificate(qc);
        manager.CommitCertificate(qc);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.HighestCommitBlock!.Hash, Is.EqualTo(committed));
            blockTree.Received(firstCallFailure == CommitFailure.ForkChoice ? 2 : 1).ForkChoiceUpdated(committed, committed);
            blockTree.Received(firstCallFailure == CommitFailure.None ? 2 : 3).FindHeader(chain[1].Hash!);
        }
    }

    [Test]
    public async Task CommitCertificate_NewerBlockIsCommittedDuringFailingWrite_NewerBlockIsWritten()
    {
        XdcBlockHeader[] chain = BuildConsecutiveRounds(4);
        (Hash256 first, Hash256 second) = (chain[0].Hash!, chain[1].Hash!);
        (QuorumCertificateManager manager, IBlockTree blockTree, XdcConsensusContext context) = CreateManager(chain, Substitute.For<IForensicsProcessor>());

        using ManualResetEventSlim firstWriteStarted = new();
        using ManualResetEventSlim failFirstWrite = new();
        blockTree.When(t => t.ForkChoiceUpdated(first, first)).Do(_ =>
        {
            firstWriteStarted.Set();
            failFirstWrite.Wait(TimeSpan.FromSeconds(10));
            throw new IOException();
        });
        blockTree.When(t => t.ForkChoiceUpdated(second, second)).Do(Callback.FirstThrow(new IOException()));

        Task firstCommit = Task.Run(() => manager.CommitCertificate(CreateQcFor(chain[2])));
        Assert.That(firstWriteStarted.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Task secondCommit = Task.Run(() => manager.CommitCertificate(CreateQcFor(chain[3])));
        Assert.That(() => context.HighestCommitBlock!.Hash, Is.EqualTo(second).After(10_000, 10));
        failFirstWrite.Set();

        Assert.That(async () => await firstCommit, Throws.TypeOf<IOException>());
        Assert.That(async () => await secondCommit, Throws.TypeOf<IOException>());
        Assert.That(context.HighestCommitBlock!.Hash, Is.EqualTo(second));

        // An older certificate commits nothing itself, but writes the block that is still pending
        await Task.Run(() => manager.CommitCertificate(CreateQcFor(chain[2])));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.HighestCommitBlock!.Hash, Is.EqualTo(second));
            blockTree.Received(1).ForkChoiceUpdated(first, first);
            blockTree.Received(2).ForkChoiceUpdated(second, second);
        }
    }

    private static XdcBlockHeader[] BuildConsecutiveRounds(int count)
    {
        XdcBlockHeader[] chain = new XdcBlockHeader[count];
        BlockRoundInfo parent = new(Hash256.Zero, 0, 0);
        for (int i = 0; i < count; i++)
        {
            ulong round = (ulong)i + 1;
            chain[i] = Build.A.XdcBlockHeader()
                .WithParentHash(parent.Hash)
                .WithExtraFieldsV2(new ExtraFieldsV2(round, Build.A.QuorumCertificate().WithBlockInfo(parent).TestObject))
                .WithNumber(round).TestObject;
            parent = new BlockRoundInfo(chain[i].Hash!, round, round);
        }
        return chain;
    }

    private static QuorumCertificate CreateQcFor(XdcBlockHeader header) =>
        Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(header.Hash!, header.ExtraConsensusData!.BlockRound, header.Number)).TestObject;

    private static (QuorumCertificateManager, IBlockTree, XdcConsensusContext) CreateManager(XdcBlockHeader[] chain, IForensicsProcessor forensics)
    {
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        foreach (XdcBlockHeader header in chain)
            blockTree.FindHeader(header.Hash!).Returns(header);

        XdcConsensusContext context = new() { HighestCommitBlock = new BlockRoundInfo(Hash256.Zero, 0, 0) };
        QuorumCertificateManager manager = new(context, blockTree, specProvider, Substitute.For<IEpochSwitchManager>(), Substitute.For<ILogManager>(), forensics);
        return (manager, blockTree, context);
    }

    [Test]
    public void OnUpdateMainChain_GenesisBlock_CallsInitialize()
    {
        XdcConsensusContext context = new();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        xdcReleaseSpec.SwitchBlock.Returns(900UL);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        _ = new QuorumCertificateManager(
            context,
            blockTree,
            specProvider,
            Substitute.For<IEpochSwitchManager>(),
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());

        XdcBlockHeader genesisHeader = Build.A.XdcBlockHeader().WithNumber(0).TestObject;

        blockTree.OnUpdateMainChain += Raise.EventWith(blockTree, new OnUpdateMainChainArgs([genesisHeader], true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.HighestQC.ProposedBlockInfo.BlockNumber, Is.EqualTo(0));
            Assert.That(context.CurrentRound, Is.EqualTo(1UL));
        }
    }

    [Test]
    public void OnUpdateMainChain_NonGenesisBlockWithValidQc_UpdatesHighestQc()
    {
        XdcConsensusContext context = new();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        xdcReleaseSpec.SwitchBlock.Returns(100UL);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        blockTree.FindHeader(Arg.Any<Hash256>()).Returns(Build.A.XdcBlockHeader().WithNumber(1).TestObject);
        context.HighestQC = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(Hash256.Zero, 0, 0)).TestObject;

        _ = new QuorumCertificateManager(
            context,
            blockTree,
            specProvider,
            Substitute.For<IEpochSwitchManager>(),
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());

        XdcBlockHeader blockHeader = Build.A.XdcBlockHeader().WithNumber(5).WithGeneratedExtraConsensusData().TestObject;
        QuorumCertificate qc = blockHeader.ExtraConsensusData!.QuorumCert!;

        blockTree.OnUpdateMainChain += Raise.EventWith(blockTree, new OnUpdateMainChainArgs([blockHeader], true));

        Assert.That(context.HighestQC, Is.SameAs(qc));
    }

    [Test]
    public void CommitCertificate_RoundsAreNotContinuous_GrandParentHeaderIsNotFinalized()
    {
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);

        XdcBlockHeader grandParentHeader = Build.A.XdcBlockHeader().WithExtraFieldsV2(
            new ExtraFieldsV2(1, Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(Hash256.Zero, 0, 3)).TestObject)
            ).TestObject;
        XdcBlockHeader parentHeader = Build.A.XdcBlockHeader()
            .WithParentHash(grandParentHeader.Hash!)
            .WithExtraFieldsV2(
            new ExtraFieldsV2(3, Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(grandParentHeader.Hash!, 1, 4)).TestObject)
            ).TestObject;
        XdcBlockHeader targetHeader = Build.A.XdcBlockHeader()
            .WithParentHash(parentHeader.Hash!)
            .WithExtraFieldsV2(
            new ExtraFieldsV2(4, Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(parentHeader.Hash!, 3, 5)).TestObject)
            ).WithNumber(3).TestObject;

        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindHeader(grandParentHeader.Hash!).Returns(grandParentHeader);
        blockTree.FindHeader(parentHeader.Hash!).Returns(parentHeader);
        blockTree.FindHeader(targetHeader.Hash!).Returns(targetHeader);

        XdcConsensusContext context = new();
        BlockRoundInfo startFinalizedBlock = new(Hash256.Zero, 0, 1);
        context.HighestCommitBlock = startFinalizedBlock;

        QuorumCertificateManager quorumCertificateManager = new(
            context,
            blockTree,
            specProvider,
            epochSwitchManager,
            Substitute.For<ILogManager>(),
            Substitute.For<IForensicsProcessor>());
        QuorumCertificate qc = Build.A.QuorumCertificate().WithBlockInfo(new BlockRoundInfo(targetHeader.Hash!, 4, 6)).TestObject;
        quorumCertificateManager.CommitCertificate(qc);

        Assert.That(context.HighestCommitBlock, Is.EqualTo(startFinalizedBlock));
    }

}
