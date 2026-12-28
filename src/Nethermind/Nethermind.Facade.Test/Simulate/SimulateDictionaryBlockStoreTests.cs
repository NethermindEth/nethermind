// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Historical;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Facade.Simulate;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Nethermind.Core.Test;

namespace Nethermind.Facade.Test.Simulate;

[Parallelizable(ParallelScope.All)]
public class SimulateDictionaryBlockStoreTests
{
    [Test]
    public void HasBlock_finds_block_present_only_in_base_store()
    {
        Block block = Build.A.Block.WithNumber(1).TestObject;
        BlockStore baseStore = TestTieredBlockDataStore.BlockStoreOver(new MemDb());
        baseStore.Insert(block);

        SimulateDictionaryBlockStore store = new(baseStore);

        Assert.That(store.HasBlock(block.Number, block.Hash!), Is.True);
    }

    [Test]
    public void HasBlock_finds_block_cached_in_overlay()
    {
        Block block = Build.A.Block.WithNumber(1).TestObject;
        SimulateDictionaryBlockStore store = new(TestTieredBlockDataStore.BlockStoreOver(new MemDb()));
        store.Cache(block);

        Assert.That(store.HasBlock(block.Number, block.Hash!), Is.True);
    }

    [Test]
    public void HasBlock_returns_false_when_block_is_in_neither_store()
    {
        Block block = Build.A.Block.WithNumber(1).TestObject;
        SimulateDictionaryBlockStore store = new(TestTieredBlockDataStore.BlockStoreOver(new MemDb()));

        Assert.That(store.HasBlock(block.Number, block.Hash!), Is.False);
    }

    [Test]
    public void Block_at_the_height_of_an_overlay_block_is_looked_up_by_hash([Values] bool inBase)
    {
        Block simulated = Build.A.Block.WithNumber(1).WithExtraData([1]).TestObject;
        Block other = Build.A.Block.WithNumber(1).WithExtraData([2]).TestObject;
        BlockStore baseStore = TestTieredBlockDataStore.BlockStoreOver(new MemDb());
        if (inBase) baseStore.Insert(other);
        IBlockStore store = new SimulateDictionaryBlockStore(baseStore);
        store.Insert(simulated);

        using MemoryManager<byte>? rlp = store.GetOwnedRlp(other.Number, other.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.HasBlock(other.Number, other.Hash!), Is.EqualTo(inBase));
            Assert.That(store.GetReceiptRecoveryBlock(other.Number, other.Hash!) is not null, Is.EqualTo(inBase));
            Assert.That(rlp?.Memory.ToArray(), Is.EqualTo(inBase ? new BlockDecoder().Encode(other) : null));
            Assert.That(store.Get(other.Number, other.Hash!)?.Hash, Is.EqualTo(inBase ? other.Hash : null));
            Assert.That(store.Get(simulated.Number, simulated.Hash!), Is.SameAs(simulated));
        }
    }

    [Test]
    public void DeleteRange_drops_only_the_covered_overlay_blocks()
    {
        Block[] blocks = [Build.A.Block.WithNumber(1).TestObject, Build.A.Block.WithNumber(2).TestObject, Build.A.Block.WithNumber(3).TestObject];
        SimulateDictionaryBlockStore store = new(TestTieredBlockDataStore.BlockStoreOver(new MemDb()));
        foreach (Block block in blocks) store.Insert(block);

        store.DeleteRange(2, 3);

        Assert.That(Array.ConvertAll(blocks, block => store.HasBlock(block.Number, block.Hash!)), Is.EqualTo(new[] { true, false, true }));
    }

    [Test]
    public void GetRlps_reads_overlay_and_base_blocks_and_null_for_missing()
    {
        Block inBase = Build.A.Block.WithNumber(1).TestObject;
        Block cached = Build.A.Block.WithNumber(2).TestObject;
        Block missing = Build.A.Block.WithNumber(3).TestObject;
        BlockStore baseStore = TestTieredBlockDataStore.BlockStoreOver(new MemDb());
        baseStore.Insert(inBase);
        SimulateDictionaryBlockStore store = new(baseStore);
        store.Cache(cached);

        using PooledSegmentedBuffer destination = new(1024);
        ReadOnlyMemory<byte>?[] rlps = new ReadOnlyMemory<byte>?[3];
        ((IBlockStore)store).GetRlps(
            [(missing.Number, missing.Hash!.ValueHash256), (inBase.Number, inBase.Hash!.ValueHash256), (cached.Number, cached.Hash!.ValueHash256)],
            destination,
            rlps);

        BlockDecoder decoder = new();
        Assert.That(Array.ConvertAll(rlps, static rlp => rlp?.ToArray()), Is.EqualTo(new[] { null, decoder.Encode(inBase), decoder.Encode(cached) }));
    }
}
