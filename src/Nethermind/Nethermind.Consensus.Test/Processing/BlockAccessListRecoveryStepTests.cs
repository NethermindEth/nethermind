// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Autofac;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Processing;

[Parallelizable(ParallelScope.All)]
public class BlockAccessListRecoveryStepTests
{
    private const ulong BlockNumber = 7;

    private static readonly ReadOnlyBlockAccessList StoredBal = Build.A.BlockAccessList
        .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithBalanceChanges(new BalanceChange(1, 5)).TestObject)
        .TestObject;

    private static readonly byte[] StoredRlp = Rlp.Encode(StoredBal);
    private static readonly Hash256 StoredHash = Keccak.Compute(StoredRlp);

    public enum Stored { Matching, Mismatching, Undecodable, Missing }

    [TestCase(Stored.Matching, true)]
    [TestCase(Stored.Mismatching, false)]
    [TestCase(Stored.Undecodable, false)]
    [TestCase(Stored.Missing, false)]
    public void Queued_block_gets_the_stored_list_only_when_it_matches_the_header(Stored stored, bool expectAttached)
    {
        TestMemDb db = new();
        Block block = BlockCommittingTo(StoredHash);
        byte[]? payload = stored switch
        {
            Stored.Matching => StoredRlp,
            Stored.Mismatching => Rlp.Encode(new ReadOnlyBlockAccessList()),
            Stored.Undecodable => [0xc5, 0x01],
            _ => null
        };
        if (payload is not null) new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)).Insert(BlockNumber, block.Hash!, payload);

        CreateStep(db).RecoverDataForQueuedProcessing(block);

        Assert.That(block.BlockAccessList?.WireHash, expectAttached ? Is.EqualTo(StoredHash) : Is.Null);
    }

    [TestCase(0, false, true, TestName = "List at the item limit is attached")]
    [TestCase(1, false, false, TestName = "List over the item limit is left off")]
    [TestCase(1, true, true, TestName = "EIP-8483 system items keep a list over gas limit / ITEM_COST attached")]
    public void Stored_list_is_attached_only_within_the_item_limit(int itemsOverLimit, bool eip8483, bool expectAttached)
    {
        TestMemDb db = new();
        ulong gasLimit = (ulong)(StoredBal.ItemCount - itemsOverLimit) * Eip7928Constants.ItemCost;
        Block block = Build.A.Block.WithNumber(BlockNumber).WithGasLimit(gasLimit).WithBlockAccessListHash(StoredHash).TestObject;
        new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)).Insert(BlockNumber, block.Hash!, StoredRlp);

        CreateStep(db, spec: eip8483 ? Eip8483Prototype.Instance : Amsterdam.Instance).RecoverDataForQueuedProcessing(block);

        Assert.That(block.BlockAccessList?.WireHash, expectAttached ? Is.EqualTo(StoredHash) : Is.Null);
    }

    [TestCase(false, false, false, TestName = "No consumer: nothing is looked up")]
    [TestCase(false, true, true, TestName = "Read warming alone still uses the list")]
    [TestCase(true, false, true, TestName = "Parallel execution alone still uses the list")]
    [TestCase(true, true, true, TestName = "Parallel execution and read warming use the list")]
    public void Stored_list_is_attached_only_when_something_consumes_it(bool parallelExecution, bool batchRead, bool expectAttached)
    {
        TestMemDb db = new();
        Block block = BlockCommittingTo(StoredHash);
        new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)).Insert(BlockNumber, block.Hash!, StoredRlp);
        BlocksConfig config = new() { ParallelExecution = parallelExecution, ParallelExecutionBatchRead = batchRead };

        CreateStep(db, config).RecoverDataForQueuedProcessing(block);

        Assert.That(block.BlockAccessList?.WireHash, expectAttached ? Is.EqualTo(StoredHash) : Is.Null);
    }

    [TestCase(1u, true)]
    [TestCase(2u, false)]
    public void Stored_list_is_attached_only_within_index_bounds(uint index, bool expectAttached)
    {
        ReadOnlyBlockAccessList list = Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithBalanceChanges(new BalanceChange(index, 5)).TestObject)
            .TestObject;
        byte[] rlp = Rlp.Encode(list);
        Hash256 hash = Keccak.Compute(rlp);
        Block block = BlockCommittingTo(hash);
        TestMemDb db = new();
        new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)).Insert(BlockNumber, block.Hash!, rlp);

        CreateStep(db).RecoverDataForQueuedProcessing(block);

        Assert.That(block.BlockAccessList?.WireHash, expectAttached ? Is.EqualTo(hash) : Is.Null);
    }

    [Test]
    public void Non_queued_processing_is_left_on_its_own_path()
    {
        TestMemDb db = new();
        Block block = BlockCommittingTo(StoredHash);
        new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)).Insert(BlockNumber, block.Hash!, StoredRlp);

        CreateStep(db).RecoverData(block);

        Assert.That(block.BlockAccessList, Is.Null);
    }

    [Test]
    public void Block_that_already_carries_a_list_keeps_it()
    {
        TestMemDb db = new();
        ReadOnlyBlockAccessList carried = new();
        Block block = Build.A.Block.WithNumber(BlockNumber).WithBlockAccessListHash(StoredHash).WithBlockAccessList(carried).TestObject;
        new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)).Insert(BlockNumber, block.Hash!, StoredRlp);

        CreateStep(db).RecoverDataForQueuedProcessing(block);

        Assert.That(block.BlockAccessList, Is.SameAs(carried));
    }

    [Test]
    public void Is_a_production_preprocessor_step()
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .Build();

        Assert.That(container.Resolve<IReadOnlyList<IBlockPreprocessorStep>>(), Has.Some.InstanceOf<BlockAccessListRecoveryStep>());
    }

    [Test]
    public void Reconstruction_alone_reattaches_the_stored_list()
    {
        TestMemDb db = new();
        Block block = BlockCommittingTo(StoredHash);
        new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)).Insert(BlockNumber, block.Hash!, StoredRlp);
        BlockAccessListRecoveryStep step = new(new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)),
            new BlocksConfig { ParallelExecution = false, ParallelExecutionBatchRead = false }, new TestSpecProvider(Amsterdam.Instance),
            LimboLogs.Instance, new SyncConfig { ReconstructFinalizedStateFromBlockAccessLists = true });
        step.RecoverDataForQueuedProcessing(block);
        Assert.That(block.BlockAccessList?.WireHash, Is.EqualTo(StoredHash));
    }

    private static Block BlockCommittingTo(Hash256 balHash) =>
        Build.A.Block.WithNumber(BlockNumber).WithBlockAccessListHash(balHash).TestObject;

    private static BlockAccessListRecoveryStep CreateStep(TestMemDb db, IBlocksConfig? config = null, IReleaseSpec? spec = null) =>
        new(new BlockAccessListStore(TestTieredBlockDataStore.DatabaseOnly(db)), config ?? new BlocksConfig(), new TestSpecProvider(spec ?? Amsterdam.Instance), LimboLogs.Instance);
}
