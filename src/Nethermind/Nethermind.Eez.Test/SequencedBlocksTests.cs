// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class SequencedBlocksTests
{
    [Test]
    public async Task Sync_DerivedBlock_ExecutesItOnTheParentAndCommitsItAsTheHead()
    {
        BlockHeader parent = Build.A.BlockHeader.WithNumber(4).TestObject;
        Block block = Build.A.Block.WithNumber(5).WithParent(parent).TestObject;
        DerivedBlock sync = new(TestItem.AddressA, [1, 2], [[3]]);
        IDerivedBlockSession session = Substitute.For<IDerivedBlockSession>();
        session.ExecuteAsync(parent, sync).Returns(new ValueTask<Block>(block));
        IDerivedBlockExecutor derived = Substitute.For<IDerivedBlockExecutor>();
        derived.BeginSession().Returns(session);
        IEezL2Engine engine = Substitute.For<IEezL2Engine>();
        IWitnessRecorder witnesses = Substitute.For<IWitnessRecorder>();
        FollowerHeads heads = new(engine, Substitute.For<IBlockTree>(), parent);
        SequencedBlocks blocks = new(new LiveBlockProducer(Substitute.For<IBlockProducerEnvFactory>(), Substitute.For<IDerivedHeaderRules>(), TestItem.AddressF, 1),
            new SequencedBlockCommitter(derived, engine, witnesses, LimboLogs.Instance));
        BlockHeader head = await blocks.Sync(parent, sync, heads);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(head, Is.SameAs(block.Header));
        Assert.That(heads.Head, Is.SameAs(block.Header), "the Sync block is the new head");
        _ = session.Received(1).ExecuteAsync(parent, sync);
        session.Received(1).Dispose();
        _ = engine.Received(1).Insert(block);
        witnesses.Received(1).Capture(parent, block);
    }
}
