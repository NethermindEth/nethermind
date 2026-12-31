// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Services;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using Nethermind.Facade.Eth;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization;
using Nethermind.Synchronization.Blocks;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Core.Extensions;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.HealthChecks.Test;

public class NodeHealthServiceTests
{
    private static readonly long _freeSpaceBytes = (int)(1.GiB * 1.5);

    [Test]
    public void CheckHealth_returns_expected_results([ValueSource(nameof(CheckHealthTestCases))] CheckHealthTest test)
    {
        IBlockTree blockFinder = Substitute.For<IBlockTree>();
        ISyncServer syncServer = Substitute.For<ISyncServer>();
        IReceiptStorage receiptStorage = Substitute.For<IReceiptStorage>();
        IBlockProcessingQueue blockProcessingQueue = Substitute.For<IBlockProcessingQueue>();
        IBlockProducerRunner blockProducerRunner = Substitute.For<IBlockProducerRunner>();
        ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
        syncConfig.SynchronizationEnabled.Returns(true);
        IHealthHintService healthHintService = Substitute.For<IHealthHintService>();
        blockProcessingQueue.IsProcessingBlocks(Arg.Any<ulong?>()).Returns(test.IsProcessingBlocks);
        blockProducerRunner.IsProducingBlocks(Arg.Any<ulong?>()).Returns(test.IsProducingBlocks);
        syncServer.GetPeerCount().Returns(test.PeerCount);

        IDriveInfo drive = Substitute.For<IDriveInfo>();
        drive.AvailableFreeSpace.Returns(_freeSpaceBytes);
        drive.TotalSize.Returns((long)(_freeSpaceBytes * 100.0 / test.AvailableDiskSpacePercent));
        drive.RootDirectory.FullName.Returns("C:/");

        static BlockHeaderBuilder GetBlockHeader(ulong blockNumber) => Build.A.BlockHeader.WithNumber(blockNumber);
        blockFinder.Head.Returns(new Block(GetBlockHeader(4).TestObject));
        if (test.IsSyncing)
        {
            blockFinder.FindBestSuggestedHeader().Returns(GetBlockHeader(15).TestObject);
        }
        else
        {
            blockFinder.FindBestSuggestedHeader().Returns(GetBlockHeader(2).TestObject);
        }

        IEthSyncingInfo ethSyncingInfo = new EthSyncingInfo(blockFinder, Substitute.For<ISyncPointers>(), syncConfig, Substitute.For<ISyncModeSelector>(), Substitute.For<ISyncProgressResolver>(), Synchronization.No.BeaconSync, LimboLogs.Instance);
        IClHealthTracker tracker = Substitute.For<IClHealthTracker>();
        NodeHealthService nodeHealthService =
            new(syncServer, blockProcessingQueue, blockProducerRunner, new HealthChecksConfig(),
                healthHintService, ethSyncingInfo, Substitute.For<IForwardSyncController>(), tracker, null, new[] { drive }, test.IsMining);
        CheckHealthResult result = nodeHealthService.CheckHealth();
        AssertHealth(result, test.ExpectedHealthy, test.ExpectedMessage, test.ExpectedLongMessage, test.IsSyncing, test.ExpectedErrors);
    }

    [Test]
    public void post_merge_health_checks([ValueSource(nameof(CheckHealthPostMergeTestCases))] CheckHealthPostMergeTest test)
    {
        IBlockTree blockFinder = Substitute.For<IBlockTree>();
        ISyncServer syncServer = Substitute.For<ISyncServer>();
        IBlockProcessingQueue blockProcessingQueue = Substitute.For<IBlockProcessingQueue>();
        IBlockProducerRunner blockProducerRunner = Substitute.For<IBlockProducerRunner>();
        IHealthHintService healthHintService = Substitute.For<IHealthHintService>();
        // What MergeHealthHintService suggests after the Merge with 12-second slots.
        healthHintService.MaxSecondsIntervalForProcessingBlocksHint().Returns(72UL);
        // As BlockchainProcessor answers that long after its last block, and never once its loops have ended.
        blockProcessingQueue.IsProcessingBlocks(Arg.Any<ulong?>())
            .Returns(call => !test.ProcessorStopped && (call.Arg<ulong?>() is not { } limit || test.SecondsSinceProcessedBlock < limit));
        blockProcessingQueue.Count.Returns(test.QueuedBlocks);
        blockProcessingQueue.IsEmpty.Returns(test.QueuedBlocks == 0);
        blockProcessingQueue.FirstFailureSinceLastProcessedBlock.Returns(
            test.SecondsSinceFirstFailedBlock is { } seconds ? DateTime.UtcNow.AddSeconds(-(double)seconds) : null);
        IForwardSyncController forwardSyncController = Substitute.For<IForwardSyncController>();
        forwardSyncController.FirstRejectionSinceLastAcceptedBlock.Returns(
            test.SecondsSinceFirstRejectedBlock is { } rejectedSecondsAgo ? DateTime.UtcNow.AddSeconds(-(double)rejectedSecondsAgo) : null);
        ISyncModeSelector syncModeSelector = new StaticSelector(test.SyncMode);
        syncServer.GetPeerCount().Returns(test.PeerCount);
        IDriveInfo drive = Substitute.For<IDriveInfo>();
        drive.AvailableFreeSpace.Returns(_freeSpaceBytes);
        drive.TotalSize.Returns((long)(_freeSpaceBytes * 100.0 / test.AvailableDiskSpacePercent));
        drive.RootDirectory.FullName.Returns("C:/");

        static BlockHeaderBuilder GetBlockHeader(ulong blockNumber) => Build.A.BlockHeader.WithNumber(blockNumber);

        blockFinder.Head.Returns(new Block(GetBlockHeader(test.HeadNumber).WithDifficulty(0).TestObject));
        blockFinder.FindBestSuggestedHeader().Returns(GetBlockHeader(test.BestSuggestedNumber ?? (test.IsSyncing ? 15UL : 2UL)).TestObject);
        if (test.BestSuggestedAbandoned)
        {
            // Processed, and no longer the block of the main chain at its height.
            BlockHeader abandoned = blockFinder.FindBestSuggestedHeader()!;
            blockFinder.FindLevel(abandoned.Number).Returns(new ChainLevelInfo(false, new BlockInfo(abandoned.Hash!, 0) { WasProcessed = true }));
        }

        SyncConfig syncConfig = new();
        if (test.OldReceiptsPending)
        {
            // As a node that synced from a pivot and has not downloaded the receipts below it yet.
            syncConfig.FastSync = true;
            blockFinder.SyncPivot.Returns((2UL, Keccak.Zero));
        }

        IEthSyncingInfo ethSyncingInfo = new EthSyncingInfo(blockFinder, Substitute.For<ISyncPointers>(),
            syncConfig, syncModeSelector, Substitute.For<ISyncProgressResolver>(), Synchronization.No.BeaconSync, new TestLogManager());
        IClHealthTracker tracker = Substitute.For<IClHealthTracker>();
        tracker.CheckClAlive().Returns(test.ClAlive);
        NodeHealthService nodeHealthService =
            new(syncServer, blockProcessingQueue, blockProducerRunner,
                new HealthChecksConfig { MaxIntervalWithoutProcessedBlock = test.MaxIntervalWithoutProcessedBlock },
                healthHintService, ethSyncingInfo, forwardSyncController, tracker, UInt256.Zero, new[] { drive }, false);

        CheckHealthResult result = nodeHealthService.CheckHealth();
        AssertHealth(result, test.ExpectedHealthy, test.ExpectedMessage, test.ExpectedLongMessage, test.IsSyncing, test.ExpectedErrors);
    }

    /// <summary>
    /// The post-Merge health check against a real <see cref="BlockchainProcessor"/> instead of a substitute for its
    /// queue. A node that fails every block falls behind until it reads as syncing, and its queue is empty between
    /// attempts, which is also what a node waiting for headers or state looks like. Only the second one is healthy.
    /// </summary>
    [Test, MaxTime(TestTimeouts.MaxTestTime)]
    public async Task Syncing_node_is_reported_while_its_last_block_failed_and_not_while_it_only_waits()
    {
        const int waitMs = 10_000;
        const ulong limitSeconds = 1;
        TimeSpan pastTheLimit = TimeSpan.FromMilliseconds(1_300);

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

        ISyncServer syncServer = Substitute.For<ISyncServer>();
        syncServer.GetPeerCount().Returns(10);
        IEthSyncingInfo ethSyncingInfo = Substitute.For<IEthSyncingInfo>();
        ethSyncingInfo.GetFullInfo().Returns(new SyncingResult { IsSyncing = true, CurrentBlock = 0, HighestBlock = 100, SyncMode = SyncMode.Full });
        IClHealthTracker clHealthTracker = Substitute.For<IClHealthTracker>();
        clHealthTracker.CheckClAlive().Returns(true);
        NodeHealthService health = new(syncServer, processor, Substitute.For<IBlockProducerRunner>(),
            new HealthChecksConfig { MaxIntervalWithoutProcessedBlock = limitSeconds }, Substitute.For<IHealthHintService>(),
            ethSyncingInfo, Substitute.For<IForwardSyncController>(), clHealthTracker, UInt256.Zero, [], false);

        // A block leaves the queue after the processor has noted how it went, so time measured from here on is time
        // since it was processed or failed.
        Task SuggestAndWaitUntilRemoved(Block block)
        {
            TaskCompletionSource removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            processor.BlockRemoved += (_, args) =>
            {
                if (args.BlockHash == block.Hash) removed.TrySetResult();
            };
            Assert.That(blockTree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
            return removed.Task.WaitAsync(TimeSpan.FromMilliseconds(waitMs));
        }

        processor.Start();
        await SuggestAndWaitUntilRemoved(genesis);
        Assert.That(blockTree.Head?.Hash, Is.EqualTo(genesis.Hash));

        await Task.Delay(pastTheLimit);
        CheckHealthResult waiting = health.CheckHealth();
        Assert.That(waiting.Healthy, Is.True, "a syncing node that has failed no block is not held to the limit");

        await SuggestAndWaitUntilRemoved(failing);

        await Task.Delay(pastTheLimit);
        CheckHealthResult afterFailure = health.CheckHealth();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(processor.IsEmpty, Is.True);
            Assert.That(afterFailure.Healthy, Is.False, "a syncing node whose last block failed is held to the limit");
            Assert.That(afterFailure.Errors, Is.EqualTo(new[] { "NotProcessingBlocks" }));
            Assert.That(afterFailure.IsSyncing, Is.True);
        }

        await SuggestAndWaitUntilRemoved(valid);
        Assert.That(blockTree.Head?.Hash, Is.EqualTo(valid.Hash));

        await Task.Delay(pastTheLimit);
        Assert.That(health.CheckHealth().Healthy, Is.True, "a processed block ends it: the node only waits again");
    }

    private static void AssertHealth(CheckHealthResult result, bool expectedHealthy, string expectedMessage, string expectedLongMessage, bool expectedIsSyncing, IEnumerable<string> expectedErrors)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Healthy, Is.EqualTo(expectedHealthy));
            Assert.That(FormatMessages(result.Messages.Select(static x => x.Message)), Is.EqualTo(expectedMessage));
            Assert.That(FormatMessages(result.Messages.Select(static x => x.LongMessage)), Is.EqualTo(expectedLongMessage));
            Assert.That(result.IsSyncing, Is.EqualTo(expectedIsSyncing));
            Assert.That(expectedErrors, Is.EqualTo(result.Errors).AsCollection);
        }
    }

    public class CheckHealthPostMergeTest
    {
        public int Lp { get; set; }
        public int PeerCount { get; set; }
        public bool IsSyncing { get; set; }
        public bool ExpectedHealthy { get; set; }
        public string ExpectedMessage { get; set; } = null!;
        public string ExpectedLongMessage { get; set; } = null!;
        public string[] ExpectedErrors { get; set; } = null!;
        public bool ClAlive { get; set; } = true;
        public SyncMode SyncMode { get; set; }
        public double AvailableDiskSpacePercent { get; set; } = 11;
        public ulong? MaxIntervalWithoutProcessedBlock { get; set; }
        public ulong SecondsSinceProcessedBlock { get; set; }
        public int QueuedBlocks { get; set; }
        public bool ProcessorStopped { get; set; }
        public ulong? SecondsSinceFirstFailedBlock { get; set; }
        public ulong? SecondsSinceFirstRejectedBlock { get; set; }
        public ulong HeadNumber { get; set; } = 4;
        public ulong? BestSuggestedNumber { get; set; }
        public bool OldReceiptsPending { get; set; }
        public bool BestSuggestedAbandoned { get; set; }

        public override string ToString() =>
            $"Lp: {Lp} ExpectedHealthy: {ExpectedHealthy}, ExpectedDescription: {ExpectedMessage}, ExpectedLongDescription: {ExpectedLongMessage}";
    }

    public class CheckHealthTest
    {
        public int Lp { get; set; }
        public int PeerCount { get; set; }
        public bool IsSyncing { get; set; }
        public bool IsMining { get; set; }
        public bool IsProducingBlocks { get; set; }
        public bool IsProcessingBlocks { get; set; }
        public double AvailableDiskSpacePercent { get; set; } = 11;
        public bool ExpectedHealthy { get; set; }
        public string ExpectedMessage { get; set; } = null!;
        public string ExpectedLongMessage { get; set; } = null!;
        public List<string> ExpectedErrors { get; set; } = null!;

        public override string ToString() =>
            $"Lp: {Lp} ExpectedHealthy: {ExpectedHealthy}, ExpectedDescription: {ExpectedMessage}, ExpectedLongDescription: {ExpectedLongMessage}";
    }

    public static IEnumerable<CheckHealthTest> CheckHealthTestCases
    {
        get
        {
            yield return new CheckHealthTest()
            {
                Lp = 1,
                IsSyncing = false,
                IsProcessingBlocks = true,
                PeerCount = 10,
                ExpectedHealthy = true,
                ExpectedErrors = [],
                ExpectedMessage = "Fully synced. Peers: 10.",
                ExpectedLongMessage = $"The node is now fully synced with a network. Peers: 10."
            };
            yield return new CheckHealthTest()
            {
                Lp = 2,
                IsSyncing = false,
                IsProcessingBlocks = true,
                PeerCount = 0,
                ExpectedHealthy = false,
                ExpectedErrors = ["NoPeers"],
                ExpectedMessage = "Fully synced. Node is not connected to any peers.",
                ExpectedLongMessage = "The node is now fully synced with a network. Node is not connected to any peers."
            };
            yield return new CheckHealthTest()
            {
                Lp = 3,
                IsSyncing = true,
                PeerCount = 7,
                ExpectedHealthy = false,
                ExpectedErrors = [],
                ExpectedMessage = "Still syncing. Peers: 7.",
                ExpectedLongMessage = $"The node is still syncing, CurrentBlock: 4, HighestBlock: 15. The status will change to healthy once synced. Peers: 7."
            };
            yield return new CheckHealthTest()
            {
                Lp = 4,
                IsSyncing = false,
                IsProcessingBlocks = false,
                PeerCount = 7,
                ExpectedHealthy = false,
                ExpectedErrors = ["NotProcessingBlocks"],
                ExpectedMessage = "Fully synced. Peers: 7. Stopped processing blocks.",
                ExpectedLongMessage = $"The node is now fully synced with a network. Peers: 7. The node stopped processing blocks."
            };
            yield return new CheckHealthTest()
            {
                Lp = 5,
                IsSyncing = true,
                IsMining = true,
                IsProducingBlocks = false,
                IsProcessingBlocks = false,
                PeerCount = 4,
                ExpectedHealthy = true,
                ExpectedErrors = [],
                ExpectedMessage = "Still syncing. Peers: 4.",
                ExpectedLongMessage = $"The node is still syncing, CurrentBlock: 4, HighestBlock: 15. The status will change to healthy once synced. Peers: 4."
            };
            yield return new CheckHealthTest()
            {
                Lp = 6,
                IsSyncing = true,
                IsMining = true,
                IsProducingBlocks = false,
                IsProcessingBlocks = false,
                PeerCount = 0,
                ExpectedHealthy = false,
                ExpectedErrors = ["NoPeers"],
                ExpectedMessage = "Still syncing. Node is not connected to any peers.",
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. The status will change to healthy once synced. Node is not connected to any peers."
            };
            yield return new CheckHealthTest()
            {
                Lp = 7,
                IsSyncing = false,
                IsMining = true,
                IsProducingBlocks = false,
                IsProcessingBlocks = false,
                PeerCount = 1,
                ExpectedHealthy = false,
                ExpectedErrors = ["NotProcessingBlocks", "NotProducingBlocks"],
                ExpectedMessage = "Fully synced. Peers: 1. Stopped processing blocks. Stopped producing blocks.",
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 1. The node stopped processing blocks. The node stopped producing blocks."
            };
            yield return new CheckHealthTest()
            {
                Lp = 8,
                IsSyncing = false,
                IsMining = true,
                IsProducingBlocks = true,
                IsProcessingBlocks = true,
                PeerCount = 1,
                ExpectedHealthy = true,
                ExpectedErrors = [],
                ExpectedMessage = "Fully synced. Peers: 1.",
                ExpectedLongMessage = $"The node is now fully synced with a network. Peers: 1."
            };
            yield return new CheckHealthTest()
            {
                Lp = 9,
                IsSyncing = false,
                IsMining = true,
                IsProducingBlocks = true,
                IsProcessingBlocks = true,
                PeerCount = 1,
                AvailableDiskSpacePercent = 4.73,
                ExpectedHealthy = false,
                ExpectedErrors = ["LowDiskSpace"],
                ExpectedMessage = "Fully synced. Peers: 1. Low free disk space.",
                ExpectedLongMessage = $"The node is now fully synced with a network. Peers: 1. The node is running out of free disk space in 'C:/' - only {1.5:F2} GB ({4.73:F2}%) left."
            };
        }
    }

    public static IEnumerable<CheckHealthPostMergeTest> CheckHealthPostMergeTestCases
    {
        get
        {
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 1,
                IsSyncing = false,
                PeerCount = 10,
                ClAlive = false,
                ExpectedHealthy = false,
                ExpectedMessage = "Fully synced. Peers: 10. No messages from CL.",
                ExpectedErrors = new[] { "ClUnavailable" },
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10. No new messages from CL after last check."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 2,
                IsSyncing = false,
                PeerCount = 10,
                ExpectedHealthy = true,
                ExpectedMessage = "Fully synced. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 3,
                IsSyncing = false,
                PeerCount = 10,
                ExpectedHealthy = true,
                ExpectedMessage = "Fully synced. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 4,
                IsSyncing = false,
                PeerCount = 10,
                ExpectedHealthy = true,
                ExpectedMessage = "Fully synced. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 5,
                IsSyncing = false,
                PeerCount = 10,
                ClAlive = false,
                ExpectedHealthy = false,
                ExpectedMessage = "Fully synced. Peers: 10. No messages from CL.",
                ExpectedErrors = new[] { "ClUnavailable" },
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10. No new messages from CL after last check."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 6,
                IsSyncing = false,
                PeerCount = 10,
                ExpectedHealthy = true,
                ExpectedMessage = "Fully synced. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 7,
                IsSyncing = true,
                PeerCount = 10,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 8,
                IsSyncing = false,
                PeerCount = 10,
                ExpectedHealthy = true,
                ExpectedMessage = "Fully synced. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 9,
                IsSyncing = false,
                PeerCount = 10,
                ExpectedHealthy = false,
                ExpectedMessage = "Fully synced. Peers: 10. Low free disk space.",
                ExpectedErrors = new[] { "LowDiskSpace" },
                AvailableDiskSpacePercent = 4.73,
                ExpectedLongMessage = $"The node is now fully synced with a network. Peers: 10. The node is running out of free disk space in 'C:/' - only {1.50:F2} GB ({4.73:F2}%) left."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 10,
                IsSyncing = true,
                PeerCount = 10,
                ExpectedHealthy = false,
                ExpectedMessage = "Sync degraded. Peers: 10.",
                ExpectedErrors = new[] { "SyncDegraded" },
                SyncMode = SyncMode.Disconnected,
                ExpectedLongMessage = "Sync degraded(no useful peers), CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 11,
                IsSyncing = false,
                PeerCount = 10,
                // Past the configured limit, within the network's hint.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 65,
                ExpectedHealthy = false,
                ExpectedMessage = "Fully synced. Peers: 10. Stopped processing blocks.",
                ExpectedErrors = new[] { "NotProcessingBlocks" },
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10. The node stopped processing blocks."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 12,
                IsSyncing = false,
                PeerCount = 10,
                // Within the configured limit, past the network's hint.
                MaxIntervalWithoutProcessedBlock = 600,
                SecondsSinceProcessedBlock = 100,
                ExpectedHealthy = true,
                ExpectedMessage = "Fully synced. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 13,
                IsSyncing = false,
                PeerCount = 10,
                SecondsSinceProcessedBlock = 600,
                ExpectedHealthy = true,
                ExpectedMessage = "Fully synced. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 14,
                IsSyncing = true,
                PeerCount = 10,
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 15,
                IsSyncing = false,
                PeerCount = 10,
                ClAlive = false,
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 65,
                ExpectedHealthy = false,
                ExpectedMessage = "Fully synced. Peers: 10. No messages from CL. Stopped processing blocks.",
                ExpectedErrors = new[] { "ClUnavailable", "NotProcessingBlocks" },
                ExpectedLongMessage = "The node is now fully synced with a network. Peers: 10. No new messages from CL after last check. The node stopped processing blocks."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 16,
                IsSyncing = true,
                PeerCount = 10,
                // A processor stuck on a block leaves the node behind, so it reads as syncing.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                QueuedBlocks = 1,
                ExpectedHealthy = false,
                ExpectedMessage = "Still syncing. Peers: 10. Stopped processing blocks.",
                ExpectedErrors = new[] { "NotProcessingBlocks" },
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10. The node stopped processing blocks."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 17,
                IsSyncing = true,
                PeerCount = 10,
                // The same with the processor's loops ended: nothing is queued, and nothing will be processed.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 10,
                ProcessorStopped = true,
                ExpectedHealthy = false,
                ExpectedMessage = "Still syncing. Peers: 10. Stopped processing blocks.",
                ExpectedErrors = new[] { "NotProcessingBlocks" },
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10. The node stopped processing blocks."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 18,
                IsSyncing = true,
                PeerCount = 10,
                // Catching up: blocks are queued and are being processed.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 1,
                QueuedBlocks = 30,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 19,
                IsSyncing = true,
                PeerCount = 10,
                // No limit set: a syncing node is not judged by its processor at all, as before.
                SecondsSinceProcessedBlock = 600,
                QueuedBlocks = 1,
                ProcessorStopped = true,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 20,
                IsSyncing = true,
                PeerCount = 10,
                // A node that fails every block falls behind too, and its queue is empty between attempts.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                SecondsSinceFirstFailedBlock = 100,
                ExpectedHealthy = false,
                ExpectedMessage = "Still syncing. Peers: 10. Stopped processing blocks.",
                ExpectedErrors = new[] { "NotProcessingBlocks" },
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10. The node stopped processing blocks."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 21,
                IsSyncing = true,
                PeerCount = 10,
                // One failed block is not a stopped processor: the limit has to pass after it without a processed
                // one, however long the node waited for blocks before it.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                SecondsSinceFirstFailedBlock = 30,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 22,
                IsSyncing = true,
                PeerCount = 10,
                // No limit set: failed blocks are not reported either.
                SecondsSinceProcessedBlock = 600,
                SecondsSinceFirstFailedBlock = 600,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 23,
                IsSyncing = true,
                PeerCount = 10,
                // A node that finds a block of the chain it syncs to invalid stays below it: the block never reaches
                // the queue, so nothing is queued and nothing fails.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                SecondsSinceFirstRejectedBlock = 100,
                ExpectedHealthy = false,
                ExpectedMessage = "Still syncing. Peers: 10. Stopped processing blocks.",
                ExpectedErrors = new[] { "NotProcessingBlocks" },
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10. The node stopped processing blocks."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 24,
                IsSyncing = true,
                PeerCount = 10,
                // One rejected block is not a node left behind: the limit has to pass after it with no block
                // accepted at its height, however long the node waited for blocks before it.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                SecondsSinceFirstRejectedBlock = 30,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 25,
                IsSyncing = true,
                PeerCount = 10,
                // A node that processes blocks is past the rejected block or on another branch.
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 1,
                SecondsSinceFirstRejectedBlock = 600,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 26,
                IsSyncing = true,
                PeerCount = 10,
                // No limit set: rejected blocks are not reported either.
                SecondsSinceProcessedBlock = 600,
                SecondsSinceFirstRejectedBlock = 600,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 15. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 27,
                IsSyncing = true,
                PeerCount = 10,
                // A node at the head that still downloads old receipts reads as syncing, but it has blocks to
                // process every slot: when the consensus client offers it none that it accepts, nothing is queued,
                // nothing fails and sync rejects nothing.
                BestSuggestedNumber = 4,
                OldReceiptsPending = true,
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                ExpectedHealthy = false,
                ExpectedMessage = "Still syncing. Peers: 10. Stopped processing blocks.",
                ExpectedErrors = new[] { "NotProcessingBlocks" },
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 4. Peers: 10. The node stopped processing blocks."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 28,
                IsSyncing = true,
                PeerCount = 10,
                BestSuggestedNumber = 4,
                OldReceiptsPending = true,
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 1,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 4. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 29,
                IsSyncing = true,
                PeerCount = 10,
                // A new node that the consensus client has given no target yet has nothing to process.
                HeadNumber = 0,
                BestSuggestedNumber = 0,
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                ExpectedHealthy = true,
                ExpectedMessage = "Still syncing. Peers: 10.",
                ExpectedErrors = [],
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 0, HighestBlock: 0. Peers: 10."
            };
            yield return new CheckHealthPostMergeTest()
            {
                Lp = 30,
                IsSyncing = true,
                PeerCount = 10,
                // As 27, after a switch to a shorter branch: the header left behind is not a block to catch up to.
                BestSuggestedNumber = 15,
                BestSuggestedAbandoned = true,
                OldReceiptsPending = true,
                MaxIntervalWithoutProcessedBlock = 60,
                SecondsSinceProcessedBlock = 600,
                ExpectedHealthy = false,
                ExpectedMessage = "Still syncing. Peers: 10. Stopped processing blocks.",
                ExpectedErrors = new[] { "NotProcessingBlocks" },
                ExpectedLongMessage = "The node is still syncing, CurrentBlock: 4, HighestBlock: 4. Peers: 10. The node stopped processing blocks."
            };
        }
    }

    private static string FormatMessages(IEnumerable<string> messages)
    {
        if (messages.Any(static x => !string.IsNullOrWhiteSpace(x)))
        {
            string joined = string.Join(". ", messages.Where(static x => !string.IsNullOrWhiteSpace(x)));
            if (!string.IsNullOrWhiteSpace(joined))
            {
                return joined + ".";
            }
        }

        return string.Empty;
    }

    private class CustomRpcCapabilitiesProvider : IRpcCapabilitiesProvider
    {
        private readonly Dictionary<string, RpcCapabilityOptions> _capabilities = [];

        public CustomRpcCapabilitiesProvider(IReadOnlyList<string> enabledCapabilities, IReadOnlyList<string> disabledCapabilities)
        {
            foreach (string capability in enabledCapabilities)
                _capabilities[capability] = RpcCapabilityOptions.Enabled | RpcCapabilityOptions.WarnIfMissing;

            foreach (string capability in disabledCapabilities)
                _capabilities[capability] = RpcCapabilityOptions.None;
        }

        public FrozenDictionary<string, RpcCapabilityOptions> GetEngineCapabilities() => _capabilities.ToFrozenDictionary();
    }
}
