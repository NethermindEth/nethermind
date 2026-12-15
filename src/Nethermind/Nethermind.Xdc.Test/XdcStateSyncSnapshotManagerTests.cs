// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Contracts;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Blockchain;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Xdc.Types;

namespace Nethermind.Xdc.Test;

internal class XdcStateSyncSnapshotManagerTests
{
    // Gap blocks start at the epoch before the pivot's: the first checkpoint after the pivot rewards it.
    [
        TestCase(24UL, 10UL, 5UL, new int[] { 0, 9, 18, 23 }, new int[] { 5, 15 }),
        TestCase(25UL, 10UL, 5UL, new int[] { 0, 9, 18, 23 }, new int[] { 5, 15, 25 }),
        TestCase(26UL, 10UL, 5UL, new int[] { 0, 9, 18, 23 }, new int[] { 5, 15, 25 }),
        TestCase(26UL, 10UL, 5UL, new int[] { 0, 9, 18, 28 }, new int[] { 5, 15, 25 }),
        TestCase(11UL, 10UL, 5UL, new int[] { 0, 9 }, new int[] { 5 }),
        TestCase(4UL, 10UL, 5UL, new int[] { 0 }, new int[] { }),
        TestCase(26UL, 10UL, 5UL, new int[] { 0, 9, 18, 23 }, new int[] { 5, 25 }, true),
    ]
    public async Task GetGapBlocks_ReturnsExpectedGapBlockNumbers(
        ulong pivotNumber,
        ulong epochLength,
        ulong gap,
        int[] epochSwitchNumbers,
        int[] expectedGapBlockNumbers,
        bool hasStoredSnapshot = false
    )
    {
        XdcTestBlockchain xdcTestBlockchain = await XdcTestBlockchain.Create(pivotNumber);
        xdcTestBlockchain.ChangeReleaseSpec(spec =>
        {
            spec.EpochLength = epochLength;
            spec.Gap = gap;
        });

        XdcBlockHeader pivotHeader = (XdcBlockHeader)xdcTestBlockchain.BlockTree.FindHeader(pivotNumber)!;

        Assert.That(pivotHeader.Number, Is.EqualTo(pivotNumber));

        ISnapshotManager snapshotManager = Substitute.For<ISnapshotManager>();
        if (hasStoredSnapshot)
            snapshotManager.HasSnapshot(xdcTestBlockchain.BlockTree.FindHeader(15)!.Hash!).Returns(true);
        IMasternodeVotingContract masternodeVotingContract = Substitute.For<IMasternodeVotingContract>();
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>()).Returns(number => epochSwitchNumbers.Contains((int)number.Arg<XdcBlockHeader>().Number));

        XdcStateSyncSnapshotManager manager = new(
            xdcTestBlockchain.SpecProvider,
            epochSwitchManager,
            xdcTestBlockchain.BlockTree,
            snapshotManager,
            masternodeVotingContract
        );

        XdcBlockHeader[]? result = manager.GetGapBlocks(pivotHeader);
        Assert.That(result, Is.Not.Null);

        int[] resultNumbers = result.Select(r => (int)r.Number).ToArray();

        Assert.That(resultNumbers, Is.EqualTo(expectedGapBlockNumbers));
    }

    // gapBlockNum = Max(switchBlock - switchBlock%epochLength, epochLength) - gap
    // V1 branch triggers when gapBlockNum + gap == switchBlock
    [TestCase(27UL, 10UL, 10UL, 5UL, new int[] { 10, 19 }, new int[] { 15, 25 })]
    [TestCase(14UL, 10UL, 10UL, 5UL, new int[] { 10 }, new int[] { })]
    [TestCase(20UL, 20UL, 10UL, 5UL, new int[] { 0, 10, 20 }, new int[] { 5 })]
    public async Task GetGapBlocks_WhenGapLandsOnSwitchBlock_StoresV1Snapshot(
        ulong pivotNumber,
        ulong switchBlock,
        ulong epochLength,
        ulong gap,
        int[] epochSwitchNumbers,
        int[] expectedGapBlockNumbers
    )
    {
        XdcTestBlockchain xdcTestBlockchain = await XdcTestBlockchain.Create(pivotNumber);
        xdcTestBlockchain.ChangeReleaseSpec(spec =>
        {
            spec.EpochLength = epochLength;
            spec.Gap = gap;
            spec.SwitchBlock = switchBlock;
        });

        Address[] masternodeAddresses = { TestItem.AddressA, TestItem.AddressB };
        XdcBlockHeader switchHeader = (XdcBlockHeader)xdcTestBlockchain.BlockTree.FindHeader(switchBlock)!;
        switchHeader.ExtraData = XdcTestHelper.BuildV1ExtraData(masternodeAddresses);

        XdcBlockHeader pivotHeader = (XdcBlockHeader)xdcTestBlockchain.BlockTree.FindHeader(pivotNumber)!;
        Assert.That(pivotHeader.Number, Is.EqualTo(pivotNumber));

        ISnapshotManager snapshotManager = Substitute.For<ISnapshotManager>();
        IMasternodeVotingContract masternodeVotingContract = Substitute.For<IMasternodeVotingContract>();
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>()).Returns(ci => epochSwitchNumbers.Contains((int)ci.Arg<XdcBlockHeader>().Number));

        XdcStateSyncSnapshotManager manager = new(
            xdcTestBlockchain.SpecProvider,
            epochSwitchManager,
            xdcTestBlockchain.BlockTree,
            snapshotManager,
            masternodeVotingContract
        );

        XdcBlockHeader[]? result = manager.GetGapBlocks(pivotHeader);
        Assert.That(result, Is.Not.Null);
        int[] resultNumbers = result.Select(r => (int)r.Number).ToArray();

        Assert.That(resultNumbers, Is.EqualTo(expectedGapBlockNumbers));
        snapshotManager.Received(1).StoreSnapshot(Arg.Is<Snapshot>(s =>
            s.BlockNumber == switchBlock - gap &&
            s.NextEpochCandidates.SequenceEqual(masternodeAddresses)));
    }

    [Test]
    public void GetGapBlocks_WhenHeadersBelowPivotAreNotDownloadedYet_ReturnsNull()
    {
        XdcReleaseSpec spec = new() { EpochLength = 10, Gap = 5, SwitchBlock = 0, V2Configs = [new V2ConfigParams()] };
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        XdcBlockHeader pivotHeader = new XdcBlockHeaderBuilder().WithNumber(100).TestObject;

        // Headers are downloaded descending from the pivot, so the gap blocks below it are not inserted yet
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        epochSwitchManager.IsEpochSwitchAtBlock(pivotHeader).Returns(true);

        XdcStateSyncSnapshotManager manager = new(
            specProvider,
            epochSwitchManager,
            blockTree,
            Substitute.For<ISnapshotManager>(),
            Substitute.For<IMasternodeVotingContract>()
        );

        Assert.That(manager.GetGapBlocks(pivotHeader), Is.Null);
    }

    [Test]
    public void StoreSnapshot_OnSubnet_StoresTheSnapshotCarriedByTheGapPlusOneHeader()
    {
        XdcSubnetBlockHeader gapHeader = Build.A.XdcSubnetBlockHeader().WithNumber(5).TestObject;
        XdcSubnetBlockHeader gapPlusOneHeader = Build.A.XdcSubnetBlockHeader()
            .WithNumber(6)
            .WithNextValidators([TestItem.AddressA, TestItem.AddressB])
            .TestObject;
        gapPlusOneHeader.ParentHash = gapHeader.Hash;
        gapPlusOneHeader.Penalties = TestItem.AddressC.Bytes.ToArray();

        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindHeader(gapHeader.Number).Returns(gapHeader);
        blockTree.FindHeader(gapPlusOneHeader.Number).Returns(gapPlusOneHeader);
        (IXdcStateSyncSnapshotManager manager, ISnapshotManager snapshotManager) = CreateSubnetStateSyncSnapshotManager(blockTree);

        manager.StoreSnapshot(gapHeader);

        SubnetSnapshot? snapshot = snapshotManager.GetSnapshotByGapNumber(gapHeader.Number) as SubnetSnapshot;
        Assert.That(snapshot, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot!.NextEpochCandidates, Is.EqualTo(new[] { TestItem.AddressA, TestItem.AddressB }));
            Assert.That(snapshot.NextEpochPenalties, Is.EqualTo(new[] { TestItem.AddressC }));
        }
    }

    [Test]
    public void StoreSnapshot_OnSubnet_WhenGapPlusOneHeaderIsMissing_Throws()
    {
        XdcSubnetBlockHeader gapHeader = Build.A.XdcSubnetBlockHeader().WithNumber(5).TestObject;
        (IXdcStateSyncSnapshotManager manager, _) = CreateSubnetStateSyncSnapshotManager(Substitute.For<IBlockTree>());

        Assert.That(() => manager.StoreSnapshot(gapHeader), Throws.InvalidOperationException);
    }

    private static (IXdcStateSyncSnapshotManager Manager, ISnapshotManager SnapshotManager) CreateSubnetStateSyncSnapshotManager(IBlockTree blockTree)
    {
        XdcReleaseSpec spec = new() { EpochLength = 10, Gap = 5, SwitchBlock = 0, V2Configs = [new V2ConfigParams()] };
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        IMasternodeVotingContract votingContract = Substitute.For<IMasternodeVotingContract>();

        ISnapshotManager snapshotManager = new SubnetSnapshotManager(
            new MemDb(), blockTree, votingContract, specProvider, Substitute.For<IStateReader>(), LimboLogs.Instance, Substitute.For<IPenaltyHandler>());
        XdcStateSyncSnapshotManager inner = new(specProvider, Substitute.For<IEpochSwitchManager>(), blockTree, snapshotManager, votingContract);

        return (new SubnetStateSyncSnapshotManager(inner, blockTree, snapshotManager), snapshotManager);
    }
}
