// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Builder;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Contracts;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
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
    public void GetGapBlocks_OnSubnet_StoresTheSnapshotsCarriedByTheGapPlusOneHeadersAndReturnsNoGapBlocks()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcSubnetBlockHeader firstGapHeader = AddGapBlock(blockTree, 5, [TestItem.AddressA, TestItem.AddressB], [TestItem.AddressC]);
        XdcSubnetBlockHeader secondGapHeader = AddGapBlock(blockTree, 15, [TestItem.AddressD], []);
        XdcSubnetBlockHeader pivotHeader = Build.A.XdcSubnetBlockHeader().WithNumber(20).TestObject;
        (IXdcStateSyncSnapshotManager manager, ISnapshotManager snapshotManager) = CreateSubnetStateSyncSnapshotManager(blockTree, pivotHeader, firstGapHeader, secondGapHeader);

        XdcBlockHeader[]? gapBlockHeaders = manager.GetGapBlocks(pivotHeader);

        SubnetSnapshot? firstSnapshot = snapshotManager.GetSnapshotByGapNumber(firstGapHeader.Number) as SubnetSnapshot;
        SubnetSnapshot? secondSnapshot = snapshotManager.GetSnapshotByGapNumber(secondGapHeader.Number) as SubnetSnapshot;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gapBlockHeaders, Is.Empty);
            Assert.That(firstSnapshot?.NextEpochCandidates, Is.EqualTo(new[] { TestItem.AddressA, TestItem.AddressB }));
            Assert.That(firstSnapshot?.NextEpochPenalties, Is.EqualTo(new[] { TestItem.AddressC }));
            Assert.That(secondSnapshot?.NextEpochCandidates, Is.EqualTo(new[] { TestItem.AddressD }));
            Assert.That(secondSnapshot?.NextEpochPenalties, Is.Empty);
        }
    }

    [Test]
    public void GetGapBlocks_OnSubnet_WhenGapBlocksAreNotDownloadedYet_ReturnsNull()
    {
        XdcSubnetBlockHeader pivotHeader = Build.A.XdcSubnetBlockHeader().WithNumber(20).TestObject;
        (IXdcStateSyncSnapshotManager manager, _) = CreateSubnetStateSyncSnapshotManager(Substitute.For<IBlockTree>(), pivotHeader, null);

        Assert.That(manager.GetGapBlocks(pivotHeader), Is.Null);
    }

    [Test]
    public void GetPivotHeader_OnSubnet_WaitsForTheGapPlusOneHeaderThenStoresTheSnapshot()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcSubnetBlockHeader gapHeader = AddGapBlock(blockTree, 15, [TestItem.AddressA], []);
        BlockHeader gapPlusOneHeader = blockTree.FindHeader(gapHeader.Number + 1)!;
        blockTree.FindHeader(gapHeader.Number + 1).Returns((BlockHeader?)null);
        XdcSubnetBlockHeader pivotHeader = Build.A.XdcSubnetBlockHeader().WithNumber(20).TestObject;
        blockTree.FindHeader(pivotHeader.Number).Returns(pivotHeader);
        (IXdcStateSyncSnapshotManager manager, ISnapshotManager snapshotManager) = CreateSubnetStateSyncSnapshotManager(blockTree, pivotHeader, gapHeader);
        XdcStateSyncPivot pivot = new(blockTree, new SyncConfig { FastSync = true, PivotNumber = pivotHeader.Number }, manager, LimboLogs.Instance);

        BlockHeader? pivotBeforeArrival = pivot.GetPivotHeader();
        blockTree.FindHeader(gapHeader.Number + 1).Returns(gapPlusOneHeader);
        BlockHeader? pivotAfterArrival = pivot.GetPivotHeader();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pivotBeforeArrival, Is.Null);
            Assert.That(pivotAfterArrival, Is.SameAs(pivotHeader));
            Assert.That(snapshotManager.GetSnapshotByGapNumber(gapHeader.Number)?.NextEpochCandidates, Is.EqualTo(new[] { TestItem.AddressA }));
        }
    }

    [Test]
    public void GetPivotHeader_OnSubnet_WhenThePivotIsAGapBlock_ThrowsOnEveryCall()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcSubnetBlockHeader pivotHeader = AddGapBlock(blockTree, 25, [TestItem.AddressA], []);
        blockTree.FindHeader(pivotHeader.Number + 1).Returns((BlockHeader?)null);
        (IXdcStateSyncSnapshotManager manager, _) = CreateSubnetStateSyncSnapshotManager(blockTree, pivotHeader, pivotHeader);
        XdcStateSyncPivot pivot = new(blockTree, new SyncConfig { FastSync = true, PivotNumber = pivotHeader.Number }, manager, LimboLogs.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => pivot.GetPivotHeader(), Throws.InvalidOperationException);
            Assert.That(() => pivot.GetPivotHeader(), Throws.InvalidOperationException);
        }
    }

    [Test]
    public void GetGapBlocks_OnSubnet_ReturnsAGapBlockAsAStateTargetOnlyWhenItsCandidatesAfterPenaltiesExceedTheLimit([Values] bool penalised)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcSubnetBlockHeader gapHeader = AddGapBlock(blockTree, 15, [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC], penalised ? [TestItem.AddressC] : []);
        XdcSubnetBlockHeader pivotHeader = Build.A.XdcSubnetBlockHeader().WithNumber(20).TestObject;
        (IXdcStateSyncSnapshotManager manager, ISnapshotManager snapshotManager) = CreateSubnetStateSyncSnapshotManager(blockTree, pivotHeader, gapHeader);

        XdcBlockHeader[]? gapBlockHeaders = manager.GetGapBlocks(pivotHeader);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gapBlockHeaders, penalised ? Is.Empty : Is.EqualTo(new[] { gapHeader }));
            Assert.That(snapshotManager.GetSnapshotByGapNumber(gapHeader.Number), penalised ? Is.Not.Null : Is.Null);
        }
    }

    [Test]
    public void GetPivotHeader_OnSubnet_WhenTheMasternodeLimitBinds_SelectsTheMasternodesInStakeOrderNotTheHeaderOrder()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcSubnetBlockHeader gapHeader = AddGapBlock(blockTree, 15, [TestItem.AddressC, TestItem.AddressB, TestItem.AddressA], []);
        XdcSubnetBlockHeader pivotHeader = Build.A.XdcSubnetBlockHeader().WithNumber(20).TestObject;
        blockTree.FindHeader(pivotHeader.Number).Returns(pivotHeader);
        IMasternodeVotingContract votingContract = Substitute.For<IMasternodeVotingContract>();
        votingContract.GetCandidatesByStake(gapHeader).Returns([TestItem.AddressA, TestItem.AddressB, TestItem.AddressC]);
        (IXdcStateSyncSnapshotManager manager, ISnapshotManager snapshotManager) = CreateSubnetStateSyncSnapshotManager(blockTree, votingContract, pivotHeader, gapHeader);
        XdcStateSyncPivot pivot = new(blockTree, new SyncConfig { FastSync = true, PivotNumber = pivotHeader.Number }, manager, LimboLogs.Instance);

        BlockHeader? stateTarget = pivot.GetPivotHeader();
        pivot.OnStateSynced(gapHeader);
        BlockHeader? pivotAfterGapState = pivot.GetPivotHeader();
        (Address[] masternodes, _) = new SubnetMasternodesCalculator((ISubnetSnapshotManager)snapshotManager)
            .CalculateNextEpochMasternodes(gapHeader.Number + 5, TestItem.KeccakA, CreateSubnetSpec());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stateTarget, Is.SameAs(gapHeader));
            Assert.That(pivotAfterGapState, Is.SameAs(pivotHeader));
            Assert.That(masternodes, Is.EqualTo(new[] { TestItem.AddressA, TestItem.AddressB }));
        }
    }

    public enum MalformedGapPlusOneHeader { Missing, WrongParent, TruncatedNextValidators, TruncatedPenalties, CandidatesNotInState }

    [Test]
    public void StoreSnapshot_OnSubnet_WhenTheGapPlusOneHeaderIsMissingOrMalformed_Throws([Values] MalformedGapPlusOneHeader malformation)
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        XdcSubnetBlockHeader gapHeader = AddGapBlock(blockTree, 5, [TestItem.AddressA], []);
        IMasternodeVotingContract votingContract = Substitute.For<IMasternodeVotingContract>();
        votingContract.GetCandidatesByStake(gapHeader).Returns(
            malformation == MalformedGapPlusOneHeader.CandidatesNotInState ? [TestItem.AddressB] : [TestItem.AddressA]);
        XdcSubnetBlockHeader gapPlusOneHeader = (XdcSubnetBlockHeader)blockTree.FindHeader(gapHeader.Number + 1)!;
        switch (malformation)
        {
            case MalformedGapPlusOneHeader.Missing:
                blockTree.FindHeader(gapHeader.Number + 1).Returns((BlockHeader?)null);
                break;
            case MalformedGapPlusOneHeader.WrongParent:
                gapPlusOneHeader.ParentHash = TestItem.KeccakA;
                break;
            case MalformedGapPlusOneHeader.TruncatedNextValidators:
                gapPlusOneHeader.NextValidators = new byte[Address.Size - 1];
                break;
            case MalformedGapPlusOneHeader.TruncatedPenalties:
                gapPlusOneHeader.Penalties = new byte[Address.Size - 1];
                break;
        }
        (IXdcStateSyncSnapshotManager manager, _) = CreateSubnetStateSyncSnapshotManager(blockTree, votingContract, gapHeader, null);

        Assert.That(() => manager.StoreSnapshot(gapHeader), Throws.InvalidOperationException);
    }

    [Test]
    public void Container_OnSubnetOnly_DecoratesTheStateSyncSnapshotManager([Values] bool subnet)
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(subnet ? new XdcSubnetModule() : new XdcModule())
            .AddSingleton<ISpecProvider>(Substitute.For<ISpecProvider>())
            .AddSingleton<IEpochSwitchManager>(Substitute.For<IEpochSwitchManager>())
            .AddSingleton<IBlockTree>(Substitute.For<IBlockTree>())
            .AddSingleton<ISnapshotManager>(Substitute.For<ISnapshotManager>())
            .AddSingleton<IMasternodeVotingContract>(Substitute.For<IMasternodeVotingContract>())
            .Build(ContainerBuildOptions.IgnoreStartableComponents);

        Assert.That(
            container.Resolve<IXdcStateSyncSnapshotManager>(),
            subnet ? Is.TypeOf<SubnetStateSyncSnapshotManager>() : Is.TypeOf<XdcStateSyncSnapshotManager>());
    }

    private static XdcSubnetBlockHeader AddGapBlock(IBlockTree blockTree, ulong number, Address[] candidates, Address[] penalties)
    {
        XdcSubnetBlockHeader gapHeader = Build.A.XdcSubnetBlockHeader().WithNumber(number).TestObject;
        XdcSubnetBlockHeader gapPlusOneHeader = Build.A.XdcSubnetBlockHeader().WithNumber(number + 1).WithNextValidators(candidates).TestObject;
        gapPlusOneHeader.ParentHash = gapHeader.Hash;
        gapPlusOneHeader.Penalties = [.. penalties.SelectMany(static a => a.Bytes.ToArray())];
        blockTree.FindHeader(gapHeader.Number).Returns(gapHeader);
        blockTree.FindHeader(gapPlusOneHeader.Number).Returns(gapPlusOneHeader);
        return gapHeader;
    }

    private static (IXdcStateSyncSnapshotManager Manager, ISnapshotManager SnapshotManager) CreateSubnetStateSyncSnapshotManager(
        IBlockTree blockTree, XdcBlockHeader pivotHeader, params XdcBlockHeader[]? innerGapBlocks) =>
        CreateSubnetStateSyncSnapshotManager(blockTree, Substitute.For<IMasternodeVotingContract>(), pivotHeader, innerGapBlocks);

    private static (IXdcStateSyncSnapshotManager Manager, ISnapshotManager SnapshotManager) CreateSubnetStateSyncSnapshotManager(
        IBlockTree blockTree, IMasternodeVotingContract votingContract, XdcBlockHeader pivotHeader, params XdcBlockHeader[]? innerGapBlocks)
    {
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(CreateSubnetSpec());

        ISnapshotManager snapshotManager = new SubnetSnapshotManager(
            new MemDb(), blockTree, Substitute.For<IMasternodeVotingContract>(), specProvider, Substitute.For<IStateReader>(), LimboLogs.Instance, Substitute.For<IPenaltyHandler>());
        IXdcStateSyncSnapshotManager inner = Substitute.For<IXdcStateSyncSnapshotManager>();
        inner.GetGapBlocks(pivotHeader).Returns(innerGapBlocks);

        return (new SubnetStateSyncSnapshotManager(inner, blockTree, snapshotManager, specProvider, votingContract), snapshotManager);
    }

    private static XdcReleaseSpec CreateSubnetSpec() => new()
    {
        EpochLength = 10,
        Gap = 5,
        SwitchBlock = 0,
        MaxMasternodes = MasternodeLimit,
        // Only a later round has the lowest limit, which is the one a gap block is checked against.
        V2Configs =
        [
            new V2ConfigParams { SwitchRound = 0, MaxMasternodes = MasternodeLimit + 3 },
            new V2ConfigParams { SwitchRound = 100, MaxMasternodes = MasternodeLimit }
        ]
    };

    private const int MasternodeLimit = 2;
}
