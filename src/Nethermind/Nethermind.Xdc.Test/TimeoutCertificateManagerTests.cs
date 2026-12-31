// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Synchronization.Peers;
using Nethermind.Network.P2P;
using Nethermind.Xdc.P2P;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Xdc.Test.Helpers;

namespace Nethermind.Xdc.Test;

[Parallelizable(ParallelScope.All)]
public class TimeoutCertificateManagerTests
{
    [Test]
    public void VerifyTC_NullCert_Throws()
    {
        TimeoutCertificateManager tcManager = BuildTimeoutCertificateManager();
        Assert.That(() => tcManager.VerifyTimeoutCertificate(null!, out _), Throws.ArgumentNullException);
    }

    [Test]
    public void VerifyTC_NullSignatures_Throws()
    {
        TimeoutCertificateManager tcManager = BuildTimeoutCertificateManager();
        TimeoutCertificate tc = new(1, null!, 0);
        Assert.That(() => tcManager.VerifyTimeoutCertificate(tc, out _), Throws.ArgumentNullException);
    }

    [Test]
    public void VerifyTC_RequiresSignatureBeforeLookingUpSnapshot()
    {
        TimeoutCertificateManager manager = BuildTimeoutCertificateManager();
        TimeoutCertificate tc = new(1, [], 0);

        bool valid = manager.VerifyTimeoutCertificate(tc, out string? error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False);
            Assert.That(error, Is.EqualTo("Timeout certificate must have a signature."));
        }
    }

    // headNumber=3000, epoch=900, gap=450
    [TestCase(2250UL, true, TestName = "VerifyTC_LatestGapNumber_LooksUpSnapshot")]
    [TestCase(450UL, true, TestName = "VerifyTC_GapNumberWithinThreeEpochs_LooksUpSnapshot")]
    [TestCase(2251UL, false, TestName = "VerifyTC_GapNumberNotAGapBlock_SkipsSnapshotLookup")]
    [TestCase(0UL, false, TestName = "VerifyTC_GapNumberTooFarBelowHead_SkipsSnapshotLookup")]
    [TestCase(3150UL, false, TestName = "VerifyTC_GapNumberAboveHead_SkipsSnapshotLookup")]
    public void VerifyTC_SnapshotMissing_ReturnsFalse(ulong gapNumber, bool expectedLookup)
    {
        TimeoutCertificate tc = new(1, [TestItem.RandomSignatureA], gapNumber);
        ISnapshotManager snapshotManager = Substitute.For<ISnapshotManager>();
        snapshotManager.GetSnapshotByGapNumber(Arg.Any<ulong>())
                    .Returns((Snapshot?)null);
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcBlockHeader header = Build.A.XdcBlockHeader().WithNumber(3000).TestObject;
        blockTree.Head.Returns(new Block(header));
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(new XdcReleaseSpec() { EpochLength = 900, Gap = 450, V2Configs = [new V2ConfigParams()] });
        TimeoutCertificateManager tcManager = new(
            new XdcConsensusContext(),
            Substitute.For<ITimeoutTimer>(),
            Substitute.For<ISyncPeerPool>(),
            snapshotManager,
            Substitute.For<IEpochSwitchManager>(),
            specProvider,
            blockTree,

            Substitute.For<ISigner>(),
            NullLogManager.Instance);

        bool ok = tcManager.VerifyTimeoutCertificate(tc, out string? err);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.False);
            Assert.That(err, Does.Contain(expectedLookup ? "Failed to get snapshot" : "cannot back a timeout certificate"));
            snapshotManager.Received(expectedLookup ? 1 : 0).GetSnapshotByGapNumber(gapNumber);
        }
    }

    [Test]
    public void VerifyTC_EmptyCandidates_ReturnsFalse()
    {
        TimeoutCertificate tc = new(1, [TestItem.RandomSignatureA], 0);
        ISnapshotManager snapshotManager = Substitute.For<ISnapshotManager>();
        snapshotManager.GetSnapshotByGapNumber(Arg.Any<ulong>())
            .Returns(new Snapshot(0, Hash256.Zero, Array.Empty<Address>()));
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        blockTree
            .Head
            .Returns(new Block(header));
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(new XdcReleaseSpec() { EpochLength = 900, Gap = 450, V2Configs = [new V2ConfigParams()] });
        TimeoutCertificateManager tcManager = new(
            new XdcConsensusContext(),
            Substitute.For<ITimeoutTimer>(),
            Substitute.For<ISyncPeerPool>(),
            snapshotManager,
            Substitute.For<IEpochSwitchManager>(),
            specProvider,
            blockTree,

            Substitute.For<ISigner>(),
            NullLogManager.Instance);

        bool ok = tcManager.VerifyTimeoutCertificate(tc, out string? err);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.False);
            Assert.That(err, Does.Contain("Empty master node"));
        }
    }

    public static IEnumerable<TestCaseData> TcCases()
    {
        PrivateKeyGenerator keyBuilder = new();
        PrivateKey[] keys = keyBuilder.Generate(20).ToArray();
        IEnumerable<Address> masterNodes = keys.Select(k => k.Address);
        int quorumCount = (int)Math.Ceiling(keys.Length * 0.667);

        // Base case
        yield return new TestCaseData(BuildTimeoutCertificate(keys), masterNodes, true)
            .SetName("BaseCase");

        // Insufficient signature count
        PrivateKey[] notEnoughKeys = [.. keys.Take(quorumCount - 1)];
        yield return new TestCaseData(BuildTimeoutCertificate(notEnoughKeys), masterNodes, false)
            .SetName("InsufficientSignatureCount");

        // Duplicated signatures still should fail if not enough
        yield return new TestCaseData(BuildTimeoutCertificate([.. notEnoughKeys, .. notEnoughKeys]), masterNodes, false)
            .SetName("DuplicatedSignaturesNotEnough");

        PrivateKey[] quorumKeys = [.. keys.Take(quorumCount)];
        yield return new TestCaseData(BuildTimeoutCertificate([.. quorumKeys, quorumKeys[0]]), masterNodes, true)
            .SetName("RepeatedSignerWithQuorum");

        // Sufficient signature count
        yield return new TestCaseData(BuildTimeoutCertificate([.. keys.Take(quorumCount)]), masterNodes, true)
            .SetName("SufficientSignatureCount");

        // Signer not in master nodes
        yield return new TestCaseData(BuildTimeoutCertificate(keys), keys.Skip(1).Select(k => k.Address), false)
            .SetName("SignerNotInMasterNodes");

        //N byte-distinct signatures but only N-1 unique signer addresses (keys[0] signs twice via ECDSA malleability)
        EthereumEcdsa ecdsa = new(0);
        ValueHash256 msgHash = TimeoutCertificateManager.ComputeTimeoutMsgHash(1, 0);
        Signature[] sigs = [.. keys.Take(quorumCount - 1).Select(k => ecdsa.Sign(k, msgHash))];
        Signature malleable = XdcTestHelper.CreateMalleableSignature(sigs[0]);
        yield return new TestCaseData(new TimeoutCertificate(1, [.. sigs, malleable], 0), masterNodes, false)
            .SetName("MalleableDuplicateSigner");

        Signature[] highOnlySigs = sigs.Select(XdcTestHelper.CreateMalleableSignature).ToArray();
        yield return new TestCaseData(new TimeoutCertificate(1, highOnlySigs, 0), masterNodes, false)
            .SetName("MalleableHighSOnly");

        Signature[] quorumSigs = [.. keys.Take(quorumCount).Select(k => ecdsa.Sign(k, msgHash))];
        Signature[] foldedRecoveryIdSigs = [XdcTestHelper.CreateFoldedRecoveryIdSignature(quorumSigs[0]), .. quorumSigs[1..]];
        yield return new TestCaseData(new TimeoutCertificate(1, foldedRecoveryIdSigs, 0), masterNodes, false)
            .SetName("RecoveryIdAboveOne");
    }

    [TestCaseSource(nameof(TcCases))]
    public void VerifyTCWithDifferentParameters_ReturnsExpected(TimeoutCertificate timeoutCertificate, IEnumerable<Address> masternodesList, bool expected)
    {
        Address[] masternodes = masternodesList.ToArray();
        TimeoutCertificateManager tcManager = BuildVerifyingManager(masternodes, masternodes);
        Assert.That(tcManager.VerifyTimeoutCertificate(timeoutCertificate, out _), Is.EqualTo(expected));
    }

    [Test]
    public void VerifyTC_SignerIsCandidateButNotMasternode_ReturnsFalse()
    {
        PrivateKey[] keys = new PrivateKeyGenerator().Generate(20).ToArray();
        Address[] candidates = keys.Select(k => k.Address).ToArray();
        TimeoutCertificateManager tcManager = BuildVerifyingManager(candidates, candidates[1..]);

        // As many signatures as masternodes, so the non-masternode signer is what fails.
        bool ok = tcManager.VerifyTimeoutCertificate(BuildTimeoutCertificate(keys[..^1]), out string? err);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.False);
            Assert.That(err, Does.Contain("invalid signature"));
        }
    }

    [Test]
    public void VerifyTC_SignerNotCandidate_RejectedBeforeEpochLookup()
    {
        PrivateKey[] keys = new PrivateKeyGenerator().Generate(20).ToArray();
        Address[] candidates = keys[1..].Select(k => k.Address).ToArray();
        TimeoutCertificateManager tcManager = BuildVerifyingManager(candidates, candidates, out IEpochSwitchManager epochSwitchManager);

        bool ok = tcManager.VerifyTimeoutCertificate(BuildTimeoutCertificate(keys[..^1]), out string? err);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.False);
            Assert.That(err, Does.Contain("invalid signature"));
            Assert.That(epochSwitchManager.ReceivedCalls(), Is.Empty);
        }
    }

    private static TimeoutCertificateManager BuildVerifyingManager(Address[] candidates, Address[] masternodes) =>
        BuildVerifyingManager(candidates, masternodes, out _);

    private static TimeoutCertificateManager BuildVerifyingManager(Address[] candidates, Address[] masternodes, out IEpochSwitchManager epochSwitchManager)
    {
        ISnapshotManager snapshotManager = Substitute.For<ISnapshotManager>();
        snapshotManager.GetSnapshotByGapNumber(Arg.Any<ulong>())
            .Returns(new Snapshot(0, Hash256.Zero, candidates));

        epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        EpochSwitchInfo epochSwitchInfo = new(masternodes, [], [], new BlockRoundInfo(Hash256.Zero, 1, 10));
        epochSwitchManager
            .GetEpochSwitchInfo(Arg.Any<XdcBlockHeader>())
            .Returns(epochSwitchInfo);
        epochSwitchManager
            .GetEpochSwitchInfo(Arg.Any<Hash256>())
            .Returns(epochSwitchInfo);
        epochSwitchManager.GetTimeoutCertificateEpochInfo(Arg.Any<TimeoutCertificate>()).Returns(epochSwitchInfo);

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        xdcReleaseSpec.EpochLength.Returns(900UL);
        xdcReleaseSpec.SwitchEpoch.Returns(89300UL);
        xdcReleaseSpec.CertificateThreshold.Returns(0.667);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);

        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        blockTree.Head.Returns(new Block(header, new BlockBody()));
        blockTree.FindHeader(Arg.Any<ulong>()).Returns(header);

        XdcConsensusContext context = new();
        ISigner signer = Substitute.For<ISigner>();

        return new(context, Substitute.For<ITimeoutTimer>(),
            Substitute.For<ISyncPeerPool>(), snapshotManager, epochSwitchManager, specProvider,
            blockTree, signer, NullLogManager.Instance);
    }

    // XDPoSChain does not pool a timeout for another round, but it still relays it.
    [Test]
    public async Task HandleTimeoutVote_RoundDoesNotMatchCurrentRound_IsRelayedButNotPooled([Values(4UL, 6UL)] ulong round)
    {
        XdcConsensusContext ctx = new() { CurrentRound = 5 };
        (XdcProtocolHandler peer, ISession peerSession) = XdcTestPeer.Create();
        using XdcProtocolHandler _ = peer;
        TimeoutCertificateManager tcManager = BuildTimeoutCertificateManager(ctx, SyncPeerPoolOf(peer));
        Timeout timeout = XdcTestHelper.BuildSignedTimeout(TestItem.PrivateKeyA, round, 0);
        await tcManager.HandleTimeoutVote(timeout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tcManager.GetTimeoutsCount(timeout), Is.EqualTo(0));
            peerSession.Received(1).DeliverMessage(Arg.Is<TimeoutMsg>(m => m.Timeout == timeout));
        }
    }

    [TestCase(5UL, 0UL, false, 1, TestName = "A re-signed timeout is not relayed")]
    [TestCase(6UL, 0UL, false, 1, TestName = "A re-signed timeout for the next round is not relayed")]
    [TestCase(5UL, 450UL, false, 2, TestName = "A timeout for another gap is relayed")]
    [TestCase(5UL, 0UL, true, 2, TestName = "The node's own timeout is always sent")]
    [TestCase(16UL, 0UL, false, 0, TestName = "A timeout for a far-ahead round is not relayed")]
    public async Task HandleTimeoutVote_SecondTimeoutOfASigner_IsRelayedOnlyWhenNeeded(ulong round, ulong secondGap, bool isMine, int expectedRelays)
    {
        XdcConsensusContext ctx = new() { CurrentRound = 5 };
        (XdcProtocolHandler peer, ISession peerSession) = XdcTestPeer.Create();
        using XdcProtocolHandler _ = peer;
        TimeoutCertificateManager tcManager = BuildTimeoutCertificateManager(ctx, SyncPeerPoolOf(peer));

        await tcManager.HandleTimeoutVote(XdcTestHelper.BuildSignedTimeout(TestItem.PrivateKeyA, round, 0));
        // Stands in for a second valid signature by the same key, which a random nonce would give.
        await tcManager.HandleTimeoutVote(new Timeout(round, XdcTestHelper.BuildSignedTimeout(TestItem.PrivateKeyA, round + 1, 0).Signature, secondGap, isMine) { Signer = TestItem.AddressA });

        peerSession.Received(expectedRelays).DeliverMessage(Arg.Any<TimeoutMsg>());
    }

    [Test]
    public async Task HandleTimeoutVote_ThresholdReached_RetainsRecentTimeouts()
    {
        PrivateKey[] keys = new PrivateKeyGenerator().Generate(3).ToArray();
        Address[] masternodes = keys.Select(key => key.Address).ToArray();
        const ulong round = 1;
        const ulong gap = 0;

        XdcConsensusContext context = new() { CurrentRound = round };
        TimeoutCertificateManager manager = BuildPoolingManager(context, masternodes, masternodes);

        foreach (PrivateKey key in keys)
            await manager.HandleTimeoutVote(XdcTestHelper.BuildSignedTimeout(key, round, gap));

        IDictionary<(ulong Round, Hash256 Hash), Dictionary<Address, Timeout>> retainedTimeouts = manager.GetReceivedTimeouts();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.CurrentRound, Is.EqualTo(round + 1));
            Assert.That(retainedTimeouts, Has.Count.EqualTo(1));
            Assert.That(retainedTimeouts.Single().Value, Has.Count.EqualTo(keys.Length));
        }
    }

    // Rounds that end with a QC build no TC, so timeouts below the quorum must not wait for one to be dropped.
    [TestCase(11UL, 1)]
    [TestCase(12UL, 0)]
    public async Task HandleTimeoutVote_RoundAdvancesWithoutTc_DropsTimeoutsPastRetention(ulong newRound, int expectedCount)
    {
        Address[] masternodes = [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC];
        XdcConsensusContext context = new() { CurrentRound = 1 };
        TimeoutCertificateManager manager = BuildPoolingManager(context, masternodes, masternodes);
        await manager.HandleTimeoutVote(XdcTestHelper.BuildSignedTimeout(TestItem.PrivateKeyA, 1, 0));

        context.SetNewRound(newRound);

        Assert.That(manager.GetReceivedTimeouts(), Has.Count.EqualTo(expectedCount));
    }

    // As in XDPoSChain, a TC formed from the local pool is announced with a SyncInfo, so peers that missed timeouts advance too.
    [Test]
    public async Task HandleTimeoutVote_ThresholdReached_BroadcastsSyncInfoWithNewTc()
    {
        PrivateKey[] keys = new PrivateKeyGenerator().Generate(3).ToArray();
        Address[] masternodes = keys.Select(key => key.Address).ToArray();
        const ulong round = 1;

        XdcConsensusContext context = new() { CurrentRound = round };
        (XdcProtocolHandler peer, ISession peerSession) = XdcTestPeer.Create();
        using XdcProtocolHandler _ = peer;
        TimeoutCertificateManager manager = BuildPoolingManager(context, masternodes, masternodes, SyncPeerPoolOf(peer));

        foreach (PrivateKey key in keys)
            await manager.HandleTimeoutVote(XdcTestHelper.BuildSignedTimeout(key, round, 0));

        peerSession.Received(1).DeliverMessage(Arg.Is<SyncInfoMsg>(m => m.SyncInfo!.HighestTimeoutCert!.Round == round));
    }

    [Test]
    public async Task HandleTimeoutVote_PoolHasNonMasternodeSigners_BuildsTcOnlyFromMasternodes()
    {
        PrivateKey[] keys = new PrivateKeyGenerator().Generate(6).ToArray();
        Address[] currentEpochMasternodes = keys[..3].Select(key => key.Address).ToArray();
        Address[] tcEpochMasternodes = keys[3..].Select(key => key.Address).ToArray();
        const ulong round = 1;
        const ulong gap = 0;

        XdcConsensusContext context = new() { CurrentRound = round };
        TimeoutCertificateManager manager = BuildPoolingManager(context, currentEpochMasternodes, tcEpochMasternodes);

        foreach (PrivateKey key in keys[..3])
            await manager.HandleTimeoutVote(XdcTestHelper.BuildSignedTimeout(key, round, gap));
        Assert.That(context.CurrentRound, Is.EqualTo(round), "TC must not be built from non-masternode signers");

        foreach (PrivateKey key in keys[3..])
            await manager.HandleTimeoutVote(XdcTestHelper.BuildSignedTimeout(key, round, gap));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.CurrentRound, Is.EqualTo(round + 1));
            ValueHash256 msgHash = TimeoutCertificateManager.ComputeTimeoutMsgHash(round, gap);
            EthereumEcdsa ecdsa = new(0);
            Assert.That(context.HighestTC.Signatures!.Select(sig => ecdsa.RecoverAddress(sig, msgHash)), Is.SubsetOf(tcEpochMasternodes));
        }
    }

    private static ISyncPeerPool SyncPeerPoolOf(XdcProtocolHandler peer)
    {
        ISyncPeerPool syncPeerPool = Substitute.For<ISyncPeerPool>();
        syncPeerPool.AllPeers.Returns([new PeerInfo(peer)]);
        return syncPeerPool;
    }

    private static TimeoutCertificateManager BuildPoolingManager(XdcConsensusContext context, Address[] currentEpochMasternodes, Address[] tcEpochMasternodes, ISyncPeerPool? syncPeerPool = null)
    {
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(new Block(header, new BlockBody()));

        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.GetEpochSwitchInfo(header)
            .Returns(new EpochSwitchInfo(currentEpochMasternodes, [], [], new BlockRoundInfo(header.Hash!, context.CurrentRound, header.Number)));
        epochSwitchManager.GetEpochSwitchInfo(context.CurrentRound)
            .Returns(new EpochSwitchInfo(tcEpochMasternodes, [], [], new BlockRoundInfo(header.Hash!, context.CurrentRound, header.Number)));

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        xdcReleaseSpec.CertificateThreshold.Returns(0.667);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);

        return new(
            context,
            Substitute.For<ITimeoutTimer>(),
            syncPeerPool ?? Substitute.For<ISyncPeerPool>(),
            Substitute.For<ISnapshotManager>(),
            epochSwitchManager,
            specProvider,
            blockTree,
            Substitute.For<ISigner>(),
            NullLogManager.Instance);
    }

    [TestCase(99UL, 0UL, true, false)]     // Round smaller than current round
    [TestCase(100UL, 1000UL, true, false)] // Incorrect gap number, snapshot is null
    [TestCase(100UL, 0UL, false, false)]   // Signer not in masternodes candidates
    [TestCase(500UL, 0UL, true, true)]     // Far away round but should get filtered in
    public void FilterTimeout_DifferentCases_ReturnsExpected(ulong round, ulong gap, bool correctSigner, bool expected)
    {
        PrivateKeyGenerator keyBuilder = new();
        PrivateKey[] keys = keyBuilder.Generate(21).ToArray();
        Address[] masternodes = keys.Take(20).Select(k => k.Address).ToArray();
        ISnapshotManager snapshotManager = Substitute.For<ISnapshotManager>();
        snapshotManager.GetSnapshotByGapNumber(0)
            .Returns(new Snapshot(0, Hash256.Zero, masternodes));

        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IXdcReleaseSpec xdcReleaseSpec = Substitute.For<IXdcReleaseSpec>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(xdcReleaseSpec);
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcBlockHeader header = Build.A.XdcBlockHeader().TestObject;
        blockTree.Head.Returns(new Block(header, new BlockBody()));

        XdcConsensusContext context = new() { CurrentRound = 100 };
        ISigner signer = Substitute.For<ISigner>();

        TimeoutCertificateManager tcManager = new(context,
            Substitute.For<ITimeoutTimer>(),
            Substitute.For<ISyncPeerPool>(), snapshotManager, epochSwitchManager, specProvider,
            blockTree, signer, NullLogManager.Instance);

        PrivateKey key = correctSigner ? keys.First() : keys.Last();
        Timeout timeout = XdcTestHelper.BuildSignedTimeout(key, round, gap);
        Assert.That(tcManager.FilterTimeout(timeout), Is.EqualTo(expected));
    }

    private TimeoutCertificateManager BuildTimeoutCertificateManager(XdcConsensusContext? ctx = null, ISyncPeerPool? syncPeerPool = null) =>
        new(
            ctx ?? new XdcConsensusContext(),
            Substitute.For<ITimeoutTimer>(),
            syncPeerPool ?? Substitute.For<ISyncPeerPool>(),
            Substitute.For<ISnapshotManager>(),
            Substitute.For<IEpochSwitchManager>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IBlockTree>(),

            Substitute.For<ISigner>(),
            NullLogManager.Instance);

    private static TimeoutCertificate BuildTimeoutCertificate(PrivateKey[] keys, ulong round = 1, ulong gap = 0)
    {
        EthereumEcdsa ecdsa = new(0);
        ValueHash256 msgHash = TimeoutCertificateManager.ComputeTimeoutMsgHash(round, gap);
        Signature[] signatures = keys.Select(k => ecdsa.Sign(k, msgHash)).ToArray();
        return new TimeoutCertificate(round, signatures, gap);
    }
}
