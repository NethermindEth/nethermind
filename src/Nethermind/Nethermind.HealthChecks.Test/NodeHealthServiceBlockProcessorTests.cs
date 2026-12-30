// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Services;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using Nethermind.Facade.Eth;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.HealthChecks.Test;

/// <summary>
/// The post-Merge health check against the real <see cref="BlockchainProcessor"/> instead of a substitute for its queue.
/// </summary>
public class NodeHealthServiceBlockProcessorTests
{
    private const int Wait = 10_000;
    private const ulong LimitSeconds = 1;
    private const int PastTheLimitMs = 1_300;

    /// <summary>
    /// A node that fails every block falls behind until it reads as syncing, and its queue is empty between attempts,
    /// which is also what a node waiting for headers or state looks like. Only the second one is healthy.
    /// </summary>
    [Test, MaxTime(60_000)]
    public async Task Syncing_node_is_reported_while_its_last_block_failed_and_not_while_it_only_waits()
    {
        Block genesis = Build.A.Block.WithNumber(0).WithNonce(0).WithDifficulty(0).TestObject;
        Block failing = Build.A.Block.WithNumber(1).WithNonce(1).WithParent(genesis).WithDifficulty(2).TestObject;
        Block valid = Build.A.Block.WithNumber(1).WithNonce(2).WithParent(genesis).WithDifficulty(2).TestObject;

        IBlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.TestObject;
        IStateReader stateReader = Substitute.For<IStateReader>();
        stateReader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(true);
        IBranchProcessor branchProcessor = Substitute.For<IBranchProcessor>();
        branchProcessor.Process(Arg.Any<BlockHeader?>(), Arg.Any<IReadOnlyList<Block>>(), Arg.Any<ProcessingOptions>(), Arg.Any<IBlockTracer>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                IReadOnlyList<Block> blocks = call.Arg<IReadOnlyList<Block>>();
                return blocks[^1].Hash == failing.Hash ? throw new InvalidBlockException(failing, "fails") : blocks.ToArray();
            });

        await using BlockchainProcessor processor = new(blockTree, branchProcessor, [], stateReader, LimboLogs.Instance,
            new BlockchainProcessor.Options(), Substitute.For<IProcessingStats>(), new BlockTreeMutationLock(), new BlockProcessingTracker());
        TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        processor.BlockRemoved += (_, args) =>
        {
            if (args.BlockHash == failing.Hash) failed.TrySetResult();
        };

        ISyncServer syncServer = Substitute.For<ISyncServer>();
        syncServer.GetPeerCount().Returns(10);
        IEthSyncingInfo ethSyncingInfo = Substitute.For<IEthSyncingInfo>();
        ethSyncingInfo.GetFullInfo().Returns(new SyncingResult { IsSyncing = true, CurrentBlock = 0, HighestBlock = 100, SyncMode = SyncMode.Full });
        IClHealthTracker clHealthTracker = Substitute.For<IClHealthTracker>();
        clHealthTracker.CheckClAlive().Returns(true);
        NodeHealthService health = new(syncServer, processor, Substitute.For<IBlockProducerRunner>(),
            new HealthChecksConfig { MaxIntervalWithoutProcessedBlock = LimitSeconds }, Substitute.For<IHealthHintService>(),
            ethSyncingInfo, clHealthTracker, UInt256.Zero, Array.Empty<IDriveInfo>(), false);

        processor.Start();
        blockTree.SuggestBlock(genesis);
        Assert.That(() => blockTree.Head?.Hash, Is.EqualTo(genesis.Hash).After(Wait, 10));

        await Task.Delay(PastTheLimitMs);
        CheckHealthResult waiting = health.CheckHealth();
        Assert.That(waiting.Healthy, Is.True, "a syncing node that has failed no block is not held to the limit");

        blockTree.SuggestBlock(failing);
        await failed.Task.WaitAsync(TimeSpan.FromMilliseconds(Wait));
        Assert.That(() => processor.IsEmpty, Is.True.After(Wait, 10));

        CheckHealthResult afterFailure = health.CheckHealth();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterFailure.Healthy, Is.False, "a syncing node whose last block failed is held to the limit");
            Assert.That(afterFailure.Errors, Is.EqualTo(new[] { "NotProcessingBlocks" }));
            Assert.That(afterFailure.IsSyncing, Is.True);
        }

        blockTree.SuggestBlock(valid);
        Assert.That(() => blockTree.Head?.Hash, Is.EqualTo(valid.Hash).After(Wait, 10));

        await Task.Delay(PastTheLimitMs);
        Assert.That(health.CheckHealth().Healthy, Is.True, "a processed block ends it: the node only waits again");
    }
}
