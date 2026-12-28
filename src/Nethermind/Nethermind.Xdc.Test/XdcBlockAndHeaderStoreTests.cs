// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Builder;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Historical;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Serialization.Rlp;
using Nethermind.Xdc.RLP;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

internal class XdcBlockAndHeaderStoreTests
{
    IXdcHeaderStore _headerStore = null!;
    IBlockStore _blockStore = null!;

    IDb headerDb = null!;
    IDb blockNumDb = null!;
    IDb blockDb = null!;


    [SetUp]
    public void Setup()
    {
        headerDb = new MemDb();
        blockNumDb = new MemDb();
        blockDb = new MemDb();

        _headerStore = new XdcHeaderStore(headerDb, blockNumDb, new XdcHeaderDecoder());
        _blockStore = new XdcBlockStore(blockDb, TestTieredBlockDataStore.DatabaseOnly(blockDb), new XdcHeaderDecoder());
    }

    [Test]
    public void XdcHeaderStore_ShouldInheritFromHeaderStore() =>
        Assert.That(_headerStore, Is.InstanceOf<HeaderStore>());

    [Test]
    public void Persistence_barrier_makes_blocks_durable()
    {
        TestMemDb headers = new(), numbers = new(), blocks = new();
        StatePersistenceBarrier barrier = new();
        using IContainer container = new ContainerBuilder()
            .AddModule(new XdcModule())
            .AddKeyedSingleton<IDb>(DbNames.Headers, headers)
            .AddKeyedSingleton<IDb>(DbNames.BlockNumbers, numbers)
            .AddKeyedSingleton<IDb>(DbNames.Blocks, blocks)
            .AddKeyedSingleton(DbNames.Blocks, TestTieredBlockDataStore.DatabaseOnly(blocks))
            .AddSingleton<IHeaderDecoder>(new XdcHeaderDecoder())
            .AddSingleton<IStatePersistenceBarrier>(barrier)
            .Build(ContainerBuildOptions.IgnoreStartableComponents);
        container.Resolve<IHeaderStore>();
        container.Resolve<IBlockStore>();

        barrier.FlushDeferred();

        Assert.That(new[] { headers.FlushCount, numbers.FlushCount, blocks.FlushCount }, Is.All.EqualTo(1));
    }

    [Test]
    public void XdcHeaderStore_InsertAndGetHeader_ShouldWorkCorrectly()
    {
        // Arrange
        XdcBlockHeaderBuilder headerBuilder = Build.A.XdcBlockHeader().WithGeneratedExtraConsensusData();
        XdcBlockHeader header = headerBuilder.TestObject;

        // Act
        _headerStore.Insert(header);
        XdcBlockHeader? retrievedHeader = _headerStore.Get(header.Hash!, false);
        // Assert
        Assert.That(retrievedHeader, Is.EqualTo(header).UsingXdcComparer());
    }

    [Test]
    public void XdcBlockStore_InsertAndGetBlock_ShouldWorkCorrectly()
    {
        // Arrange
        XdcBlockHeaderBuilder headerBuilder = Build.A.XdcBlockHeader().WithGeneratedExtraConsensusData();
        XdcBlockHeader header = headerBuilder.TestObject;
        BlockBuilder blockBuilder = Build.A.Block.WithHeader(header);
        Block block = blockBuilder.TestObject;
        // Act
        _blockStore.Insert(block);
        Block? retrievedBlock = _blockStore.Get(block.Number, block.Hash!);
        // Assert
        Assert.That(retrievedBlock, Is.EqualTo(block).UsingXdcComparer());
    }

    [Test]
    public void XdcBlockHeader_CreateSimulatedChild_ShouldKeepXdcHeaderTypeWithExplicitDefaults()
    {
        XdcBlockHeader parent = Build.A.XdcBlockHeader()
            .WithHash(TestItem.KeccakA)
            .WithGeneratedExtraConsensusData()
            .TestObject;
        parent.Validators = [1, 2, 3];
        parent.Validator = [4, 5, 6];
        parent.Penalties = [7, 8, 9];
        parent.SlotNumber = 3;

        BlockHeader child = parent.CreateSimulatedChild(parent.Timestamp + 12);

        Assert.That(child, Is.TypeOf<XdcBlockHeader>());
        XdcBlockHeader xdcChild = (XdcBlockHeader)child;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(xdcChild.ParentHash, Is.EqualTo(parent.Hash!));
            Assert.That(xdcChild.Number, Is.EqualTo(parent.Number + 1));
            Assert.That(xdcChild.Timestamp, Is.EqualTo(parent.Timestamp + 12));
            Assert.That(xdcChild.ExtraData, Is.Empty);
            Assert.That(xdcChild.MixHash, Is.EqualTo(Hash256.Zero));
            Assert.That(xdcChild.RequestsHash, Is.EqualTo(parent.RequestsHash!));
            Assert.That(xdcChild.SlotNumber, Is.EqualTo(parent.SlotNumber + 1));
            Assert.That(xdcChild.Validators, Is.Null);
            Assert.That(xdcChild.Validator, Is.Null);
            Assert.That(xdcChild.Penalties, Is.Null);
            Assert.That(xdcChild.ExtraConsensusData, Is.Null);
        }
    }

    // FromBlockHeader builds the genesis header, which carries a slot of its own once EIP-7843 is active.
    [Test]
    public void FromBlockHeader_ShouldCarrySlotNumber()
    {
        BlockHeader src = Build.A.BlockHeader.WithSlotNumber(3).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(XdcBlockHeader.FromBlockHeader(src).SlotNumber, Is.EqualTo(3));
            Assert.That(XdcSubnetBlockHeader.FromBlockHeader(src).SlotNumber, Is.EqualTo(3));
        }
    }

    [Test]
    public void XdcSubnetBlockHeader_CreateSimulatedChild_ShouldKeepSubnetHeaderType()
    {
        XdcSubnetBlockHeader parent = Build.A.XdcSubnetBlockHeader().WithGeneratedExtraConsensusData().TestObject;
        parent.Hash = TestItem.KeccakA;
        parent.NextValidators = [1, 2, 3];
        parent.SlotNumber = 3;

        BlockHeader child = parent.CreateSimulatedChild(parent.Timestamp + 12);

        Assert.That(child, Is.TypeOf<XdcSubnetBlockHeader>());
        XdcSubnetBlockHeader subnetChild = (XdcSubnetBlockHeader)child;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(subnetChild.ParentHash, Is.EqualTo(parent.Hash));
            Assert.That(subnetChild.Number, Is.EqualTo(parent.Number + 1));
            Assert.That(subnetChild.Timestamp, Is.EqualTo(parent.Timestamp + 12));
            Assert.That(subnetChild.ExtraData, Is.Empty);
            Assert.That(subnetChild.MixHash, Is.EqualTo(Hash256.Zero));
            Assert.That(subnetChild.SlotNumber, Is.EqualTo(parent.SlotNumber + 1));
            Assert.That(subnetChild.NextValidators, Is.Null);
        }
    }
}
