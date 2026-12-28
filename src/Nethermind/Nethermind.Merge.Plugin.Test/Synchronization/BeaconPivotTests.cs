// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.Synchronization;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test.Synchronization;

[TestFixture]
public class BeaconPivotTests
{
    private ISyncConfig _syncConfig = null!;
    private IBlockTree _blockTree = null!;

    [SetUp]
    public void Setup()
    {
        _syncConfig = new SyncConfig
        {
            FastSync = true,
            PivotNumber = 1000,
            PivotHash = Keccak.Zero.ToString(),
            PivotTotalDifficulty = "1000"
        };
        _blockTree = Substitute.For<IBlockTree>();
        _blockTree.SyncPivot.Returns((1000UL, Keccak.Zero));
    }

    [Test]
    public void Beacon_pivot_defaults_to_block_tree_values_when_there_is_no_pivot()
    {
        IBeaconPivot pivot = new BeaconPivot(_syncConfig, new MemDb(), _blockTree, AlwaysPoS.Instance, LimboLogs.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pivot.PivotHash, Is.EqualTo(_blockTree.SyncPivot.BlockHash));
            Assert.That(pivot.PivotNumber, Is.EqualTo(_blockTree.SyncPivot.BlockNumber));
            Assert.That(pivot.PivotDestinationNumber, Is.EqualTo(0));
            Assert.That(pivot.PivotParentHash, Is.Null);
        }
    }

    [TestCase(0, 1001)]
    [TestCase(500, 436)]
    public void Beacon_pivot_set_to_pivot_when_set(int processedBlocks, int expectedPivotDestinationNumber)
    {
        IBlockTree blockTree = Build.A.BlockTree()
            .WithSyncConfig(_syncConfig)
            .WithOnlySomeBlocksProcessed(1000, processedBlocks)
            .TestObject;
        IBeaconPivot pivot = new BeaconPivot(_syncConfig, new MemDb(), blockTree, AlwaysPoS.Instance, LimboLogs.Instance);

        BlockHeader pivotHeader = blockTree.FindHeader(10, BlockTreeLookupOptions.AllowInvalid)!;
        pivot.EnsurePivot(pivotHeader);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pivot.PivotHash, Is.EqualTo(pivotHeader.GetOrCalculateHash()));
            Assert.That(pivot.PivotNumber, Is.EqualTo(pivotHeader.Number));
            Assert.That(pivot.PivotParentHash, Is.EqualTo(pivotHeader.ParentHash));
            Assert.That(pivot.PivotDestinationNumber, Is.EqualTo(expectedPivotDestinationNumber));
        }
    }

    [Test]
    public void Beacon_pivot_ignores_a_header_numbered_as_genesis()
    {
        IBlockTree blockTree = Build.A.BlockTree().OfChainLength(3).TestObject;
        IBeaconPivot pivot = new BeaconPivot(_syncConfig, new MemDb(), blockTree, AlwaysPoS.Instance, LimboLogs.Instance);
        BlockHeader header = Build.A.BlockHeader.WithNumber(0).WithParentHash(TestItem.KeccakA).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.DoesNotThrow(() => pivot.EnsurePivot(header));
            Assert.That(pivot.BeaconPivotExists(), Is.False);
        }
    }

    [Test]
    public void Forkchoice_can_restart_beacon_sync_from_a_lower_header()
    {
        using MemDb db = new();
        BeaconPivot pivot = new(_syncConfig, db, _blockTree, AlwaysPoS.Instance, LimboLogs.Instance);
        BeaconSync sync = new(pivot, _blockTree, _syncConfig, Substitute.For<IBlockCacheService>(), AlwaysPoS.Instance, LimboLogs.Instance);
        BlockHeader provisional = Build.A.BlockHeader.WithNumber(1002).WithHash(TestItem.KeccakA).TestObject;
        BlockHeader selected = Build.A.BlockHeader.WithNumber(1001).WithHash(TestItem.KeccakB).TestObject;
        pivot.EnsurePivot(provisional, updateOnlyIfNull: true);

        sync.InitBeaconHeaderSync(selected);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pivot.PivotHash, Is.EqualTo(selected.Hash));
            Assert.That(pivot.PivotNumber, Is.EqualTo(selected.Number));
            Assert.That(_blockTree.LowestInsertedBeaconHeader, Is.SameAs(selected));
        }
    }

    [Test]
    public void Forkchoice_for_the_same_pivot_restarts_beacon_sync_only_when_forced([Values] bool forced)
    {
        using MemDb db = new();
        BeaconPivot pivot = new(_syncConfig, db, _blockTree, AlwaysPoS.Instance, LimboLogs.Instance);
        BeaconSync sync = new(pivot, _blockTree, _syncConfig, Substitute.For<IBlockCacheService>(), AlwaysPoS.Instance, LimboLogs.Instance);
        BlockHeader head = Build.A.BlockHeader.WithNumber(1300).WithHash(TestItem.KeccakA).TestObject;
        BlockHeader synced = Build.A.BlockHeader.WithNumber(1173).WithHash(TestItem.KeccakB).TestObject;
        pivot.EnsurePivot(head);
        _blockTree.LowestInsertedBeaconHeader = synced;
        pivot.ShouldForceStartNewSync = forced;

        sync.InitBeaconHeaderSync(head);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_blockTree.LowestInsertedBeaconHeader, Is.SameAs(forced ? head : synced));
            Assert.That(pivot.ShouldForceStartNewSync, Is.False);
        }
    }

    /// <summary>The destination stays close to the head until the lowest beacon header is there, then it stays below that header, at most down to the sync pivot.</summary>
    [TestCase(5000UL, 1000UL, false, 5100UL, 4937UL)]
    [TestCase(5000UL, 1000UL, false, 4938UL, 4937UL)]
    [TestCase(5000UL, 1000UL, false, 4937UL, 3913UL)]
    [TestCase(5000UL, 1000UL, false, 3913UL, 2889UL)]
    [TestCase(5000UL, 1000UL, false, 1500UL, 1001UL)]
    [TestCase(5000UL, 1000UL, false, 1001UL, 1001UL)]
    [TestCase(5000UL, 1000UL, true, 4937UL, 4937UL)]
    [TestCase(500UL, 1000UL, false, 437UL, 437UL)]
    public void Beacon_pivot_destination_goes_below_the_reorg_depth_in_steps(ulong head, ulong syncPivot, bool strictMode, ulong lowestInserted, ulong expected)
    {
        _syncConfig.StrictMode = strictMode;
        Block headBlock = Build.A.Block.WithNumber(head).TestObject;
        _blockTree.Head.Returns(headBlock);
        _blockTree.SyncPivot.Returns((syncPivot, Keccak.Zero));
        IBeaconPivot pivot = new BeaconPivot(_syncConfig, new MemDb(), _blockTree, AlwaysPoS.Instance, LimboLogs.Instance);
        pivot.EnsurePivot(Build.A.BlockHeader.WithNumber(head + 100).TestObject);
        _blockTree.LowestInsertedBeaconHeader = Build.A.BlockHeader.WithNumber(lowestInserted).TestObject;

        Assert.That(pivot.PivotDestinationNumber, Is.EqualTo(expected));
    }
}
