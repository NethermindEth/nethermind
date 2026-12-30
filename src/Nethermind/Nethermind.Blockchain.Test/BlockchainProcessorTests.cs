// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using ConcurrentCollections;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Attributes;
using Nethermind.Core.Collections;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using Module = Autofac.Module;

namespace Nethermind.Blockchain.Test;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class BlockchainProcessorTests
{
    private readonly record struct ProducerThreadState(
        int BeforeThreadId,
        int AfterThreadId,
        ThreadPriority BeforePriority,
        ThreadPriority AfterPriority,
        bool BeforeIsMainProcessingThread,
        bool AfterIsMainProcessingThread);

    [Test]
    public void LogDiagnosticTrace_does_not_throw_for_edge_cases([Values("null_hash", "default_either")] string variant)
    {
        ILogger logger = LimboLogs.Instance.GetClassLogger<BlockchainProcessorTests>();
        Either<Hash256, IList<Block>> input = variant == "null_hash"
            ? (Hash256)null!  // intentionally null to test null-safety
            : default!;

        Assert.DoesNotThrow(() =>
            BlockTraceDumper.LogDiagnosticTrace(NullBlockTracer.Instance, input, logger));
    }

    [Test]
    public async Task Failed_enqueue_reports_an_empty_queue()
    {
        Block block = Build.A.Block.WithNumber(1).TestObject;
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddDecorator<IBlockTree>((_, blockTree) => new FailingLookupBlockTree(blockTree, block.Hash!))
            .Build();
        BlockchainProcessor processor = (BlockchainProcessor)container.Resolve<IMainProcessingContext>().BlockchainProcessor;
        processor.SoftMaxRecoveryQueueSizeInTx = 0;
        int queueEmptyCount = 0;
        processor.ProcessingQueueEmpty += (_, _) => queueEmptyCount++;

        await Assert.ThrowsAsync<IOException>(async () => await processor.Enqueue(block, ProcessingOptions.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(processor.IsEmpty, Is.True);
            Assert.That(queueEmptyCount, Is.EqualTo(1));
        }
    }

    private sealed class FailingLookupBlockTree(IBlockTree inner, Hash256 failingHash) : BlockTreeTestDouble(inner)
    {
        public override Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) =>
            blockHash == failingHash ? throw new IOException() : base.FindBlock(blockHash, options, blockNumber);
    }

    public enum OverLimitBlock { Recovers, IsDeletedWhileQueued, FailsToLoad, FailsToRecover }

    [Test]
    public async Task Block_over_the_recovery_limit_is_loaded_only_when_its_recovery_starts([Values] OverLimitBlock firstOverLimitBlock)
    {
        TimeSpan hangGuard = TimeSpan.FromMinutes(1);
        ConcurrentDictionary<Hash256, int> loads = new();
        FailingReadBlockTree? failingReads = null;
        HeldRecoveryStep recovery = new(loads);
        IBranchProcessor branchProcessor = Substitute.For<IBranchProcessor>();
        branchProcessor.Process(Arg.Any<BlockHeader>(), Arg.Any<IReadOnlyList<Block>>(), Arg.Any<ProcessingOptions>(), Arg.Any<IBlockTracer>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyList<Block>>().ToArray());
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddDecorator<IBlockTree>((_, blockTree) => new LoadCountingBlockTree(failingReads = new FailingReadBlockTree(blockTree), loads))
            .AddLast<IBlockPreprocessorStep>(_ => recovery)
            .AddSingleton(branchProcessor)
            .Build();
        // Released before the container is disposed: stopping the processor waits for the recovery loop.
        using HeldRecoveryStep releasedOnExit = recovery;
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        BlockchainProcessor processor = (BlockchainProcessor)container.Resolve<IMainProcessingContext>().BlockchainProcessor;
        processor.SoftMaxRecoveryQueueSizeInTx = 2;
        ConcurrentQueue<Hash256> removed = new();
        processor.BlockRemoved += (_, args) => removed.Enqueue(args.BlockHash);

        // The first block skips the recovery queue, the second is held in recovery and the next two fill the queue.
        const int firstOverLimit = 4;
        Block[] blocks = new Block[6];
        for (int i = 0; i < blocks.Length; i++)
        {
            BlockBuilder builder = Build.A.Block.WithNumber((ulong)i).WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject);
            blocks[i] = (i == 0 ? builder : builder.WithParent(blocks[i - 1])).TestObject;
            blockTree.SuggestBlock(blocks[i], BlockTreeSuggestOptions.None);
        }

        Hash256[] hashes = [.. blocks.Select(static block => block.GetOrCalculateHash())];
        processor.Start();
        // The second round fails if the first left the recovery queue's size off.
        for (int round = 0; round < 2; round++)
        {
            processor.Pause();
            Task recoveryHeld = recovery.Hold();
            loads.Clear();
            removed.Clear();

            List<Task<BlockVerdict>> verdicts = [];
            foreach (Block block in blocks)
            {
                verdicts.Add(processor.EnqueueAndWaitForVerdictAsync(block, ProcessingOptions.ForceProcessing | ProcessingOptions.ReadOnlyChain));
                if (verdicts.Count == 2) await recoveryHeld.WaitAsync(hangGuard);
            }

            Task[] removals = [.. hashes.Select(hash => processor.WaitUntilRemovedAsync(hash).AsTask())];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hashes.Where(loads.ContainsKey), Is.Empty, "loaded while queued");
                Assert.That(removals.Any(removal => removal.IsCompleted), Is.False, "every block is queued, so every wait is pending");
            }

            // Only a deletion outlasts the first round.
            OverLimitBlock expected = round == 0 || firstOverLimitBlock == OverLimitBlock.IsDeletedWhileQueued ? firstOverLimitBlock : OverLimitBlock.Recovers;
            if (round == 0)
            {
                switch (firstOverLimitBlock)
                {
                    case OverLimitBlock.IsDeletedWhileQueued: blockTree.DeleteBranchWithoutBadBlockReport(blocks[firstOverLimit].Header); break;
                    case OverLimitBlock.FailsToLoad: failingReads?.FailNextRead(hashes[firstOverLimit]); break;
                    case OverLimitBlock.FailsToRecover: recovery.FailRecovery(hashes[firstOverLimit]); break;
                }
            }

            recovery.Release();
            if (expected != OverLimitBlock.Recovers)
            {
                // Read before processing resumes: a processed block clears the failure.
                await removals[firstOverLimit].WaitAsync(hangGuard);
                Assert.That(processor.FirstFailureSinceLastProcessedBlock.HasValue, Is.EqualTo(expected == OverLimitBlock.FailsToRecover), "only a failed recovery counts as a processing failure");
            }

            processor.Resume();

            BlockVerdict[] answers = await Task.WhenAll(verdicts).WaitAsync(hangGuard);
            await Task.WhenAll(removals).WaitAsync(hangGuard);
            Assert.That(() => processor.Count, Is.Zero.After((int)hangGuard.TotalMilliseconds, 10));
            (ProcessingResult[] overLimitResults, int?[] overLimitLoads) = ExpectedOverLimit(expected);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(answers[..firstOverLimit].Select(answer => answer.Result), Is.All.EqualTo(ProcessingResult.Success));
                Assert.That(answers[firstOverLimit..].Select(answer => answer.Result), Is.EqualTo(overLimitResults));
                Assert.That(removed, Is.EquivalentTo(hashes), "each copy is removed once");
                Assert.That(hashes[1..].Select(recovery.LoadsAtRecovery), Is.EqualTo((int?[])[0, 0, 0, .. overLimitLoads]), "loaded once when recovery starts, and only over the limit");
            }
        }
    }

    /// <summary>What the first block over the limit and its child end as, and their loads when recovery started.</summary>
    private static (ProcessingResult[] Results, int?[] LoadsAtRecovery) ExpectedOverLimit(OverLimitBlock first) => first switch
    {
        OverLimitBlock.IsDeletedWhileQueued => ([ProcessingResult.MissingBlock, ProcessingResult.MissingBlock], [null, null]),
        OverLimitBlock.FailsToLoad => ([ProcessingResult.QueueException, ProcessingResult.Success], [null, 1]),
        OverLimitBlock.FailsToRecover => ([ProcessingResult.Exception, ProcessingResult.Success], [1, 1]),
        _ => ([ProcessingResult.Success, ProcessingResult.Success], [1, 1])
    };

    private sealed class LoadCountingBlockTree(IBlockTree inner, ConcurrentDictionary<Hash256, int> loads) : BlockTreeTestDouble(inner)
    {
        public override Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
        {
            loads.AddOrUpdate(blockHash, 1, static (_, count) => count + 1);
            return base.FindBlock(blockHash, options, blockNumber);
        }
    }

    private sealed class HeldRecoveryStep(ConcurrentDictionary<Hash256, int> loads) : IBlockPreprocessorStep, IDisposable
    {
        private readonly ManualResetEventSlim _released = new(true);
        private readonly ConcurrentDictionary<Hash256, int> _loadsAtRecovery = new();
        private TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Hash256? _failing;

        /// <summary><c>null</c> when the block's recovery has not started.</summary>
        public int? LoadsAtRecovery(Hash256 blockHash) => _loadsAtRecovery.TryGetValue(blockHash, out int count) ? count : null;

        /// <summary>Holds the next recovery; the task completes once the loop has reached it.</summary>
        public Task Hold()
        {
            _loadsAtRecovery.Clear();
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _released.Reset();
            return _held.Task;
        }

        /// <summary>Must be called while a recovery is held.</summary>
        public void FailRecovery(Hash256 blockHash) => _failing = blockHash;

        public void Release() => _released.Set();

        public void Dispose() => Release();

        public void RecoverData(Block block) { }

        public void RecoverDataForQueuedProcessing(Block block)
        {
            // Processing a block runs this step again; its recovery came first.
            Hash256 blockHash = block.GetOrCalculateHash();
            _loadsAtRecovery.TryAdd(blockHash, loads.GetValueOrDefault(blockHash));
            _held.TrySetResult();
            _released.Wait();
            if (blockHash != _failing) return;
            _failing = null;
            throw new InvalidOperationException();
        }
    }

    [Test]
    public async Task Refused_branch_is_deleted_and_the_best_suggested_block_reset_only_when_it_forks_below_the_head([Values] bool forkBelowHead)
    {
        RefusedBranch branch = CreateRefusedBranch(mainChainLength: forkBelowHead ? 2 : 1);
        await using IContainer container = CreateRefusedBranchContainer();
        IBlockTree blockTree = SuggestRefusedBranch(container, branch);

        ProcessRefused(container, branch.Refused);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.BestSuggestedHeader?.Hash, Is.EqualTo(forkBelowHead ? branch.Head.Hash : branch.Refused.Hash));
            Assert.That(blockTree.FindBlock(branch.Refused.Hash!, BlockTreeLookupOptions.None), forkBelowHead ? Is.Null : Is.Not.Null);
            Assert.That(container.Resolve<IBadBlockStore>().GetAll(), Is.Empty);
        }
    }

    [Test]
    public async Task Refused_branch_from_a_different_fork_is_deleted()
    {
        RefusedBranch branch = CreateRefusedBranch(mainChainLength: 1);
        await using IContainer container = CreateRefusedBranchContainer(hiddenHeader: branch.BodylessParent!.Hash);
        IBlockTree blockTree = SuggestRefusedBranch(container, branch);

        ProcessRefused(container, branch.Refused);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.BestSuggestedHeader?.Hash, Is.EqualTo(branch.Head.Hash));
            Assert.That(blockTree.FindBlock(branch.Refused.Hash!, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(container.Resolve<IBadBlockStore>().GetAll(), Is.Empty);
        }
    }

    [Test]
    public async Task Refused_branch_is_kept_when_the_block_is_post_merge_or_on_the_main_chain([Values] bool postMerge)
    {
        RefusedBranch branch = CreateRefusedBranch(mainChainLength: 2, postMerge: postMerge);
        await using IContainer container = CreateRefusedBranchContainer(mainChainBlock: postMerge ? null : branch.Refused.Hash);
        IBlockTree blockTree = SuggestRefusedBranch(container, branch);

        ProcessRefused(container, branch.Refused);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.BestSuggestedHeader?.Hash, Is.EqualTo(branch.Refused.Hash));
            Assert.That(blockTree.FindBlock(branch.Refused.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    [Test]
    public async Task Refused_branch_on_a_main_chain_block_without_state_keeps_the_main_chain()
    {
        RefusedBranch branch = CreateRefusedBranch(mainChainLength: 3, mainChainStateRoot: TestItem.KeccakA, refusedParentIndex: 1);
        await using IContainer container = CreateRefusedBranchContainer(hiddenHeader: branch.MainChain[0].Hash);
        IBlockTree blockTree = SuggestRefusedBranch(container, branch);

        ProcessRefused(container, branch.Refused);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.FindBlock(branch.Refused.Hash!, BlockTreeLookupOptions.None), Is.Null);
            Assert.That(blockTree.FindBlock(branch.MainChain[1].Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(blockTree.FindBlock(branch.Head.Hash!, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(blockTree.Head?.Hash, Is.EqualTo(branch.Head.Hash));
            Assert.That(blockTree.IsMainChain(branch.Head.Header), Is.True);
            Assert.That(container.Resolve<IBadBlockStore>().GetAll(), Is.Empty);
        }
    }

    private sealed record RefusedBranch(Block Genesis, Block[] MainChain, BlockHeader? BodylessParent, Block Refused)
    {
        public Block Head => MainChain[^1];
    }

    private static RefusedBranch CreateRefusedBranch(int mainChainLength, Hash256? mainChainStateRoot = null, int? refusedParentIndex = null, bool postMerge = false)
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        Block[] mainChain = new Block[mainChainLength];
        Block parent = genesis;
        for (int i = 0; i < mainChain.Length; i++)
        {
            parent = mainChain[i] = Build.A.Block.WithParent(parent).WithNonce((ulong)i + 1).WithDifficulty(2).WithStateRoot(mainChainStateRoot ?? Keccak.EmptyTreeHash).TestObject;
        }

        BlockHeader? bodylessParent = refusedParentIndex is null
            ? Build.A.BlockHeader.WithParent(genesis.Header).WithNonce(100).WithDifficulty(1).WithStateRoot(TestItem.KeccakA).TestObject
            : null;
        Block refused = Build.A.Block.WithParent(bodylessParent ?? mainChain[refusedParentIndex!.Value].Header).WithNonce(101).WithDifficulty(10).TestObject;
        refused.Header.IsPostMerge = postMerge;
        return new RefusedBranch(genesis, mainChain, bodylessParent, refused);
    }

    private static IContainer CreateRefusedBranchContainer(Hash256? hiddenHeader = null, Hash256? mainChainBlock = null)
    {
        ContainerBuilder builder = new ContainerBuilder().AddModule(new TestNethermindModule());
        if (hiddenHeader is not null || mainChainBlock is not null)
        {
            builder.AddSingleton<IMainProcessingModule>(new RefusedBranchProcessingModule(hiddenHeader, mainChainBlock));
        }

        return builder.Build();
    }

    private static IBlockTree SuggestRefusedBranch(IContainer container, RefusedBranch branch)
    {
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        blockTree.SuggestBlock(branch.Genesis);
        blockTree.TryUpdateMainChain(branch.Genesis.Header, wereProcessed: true, preloadedBlocks: [branch.Genesis]);
        foreach (Block block in branch.MainChain)
        {
            blockTree.SuggestBlock(block);
            blockTree.TryUpdateMainChain(block.Header, wereProcessed: true, preloadedBlocks: [block]);
        }

        if (branch.BodylessParent is not null)
        {
            blockTree.SuggestHeader(branch.BodylessParent);
        }

        blockTree.SuggestBlock(branch.Refused, BlockTreeSuggestOptions.ForceDontSetAsMain);
        Assert.That(blockTree.BestSuggestedHeader?.Hash, Is.EqualTo(branch.Refused.Hash));
        return blockTree;
    }

    private static void ProcessRefused(IContainer container, Block refused)
    {
        IBlockchainProcessor processor = container.Resolve<IMainProcessingContext>().BlockchainProcessor;

        Assert.Throws<InvalidBlockException>(() => processor.Process(refused, ProcessingOptions.None, NullBlockTracer.Instance));
    }

    private sealed class RefusedBranchProcessingModule(Hash256? hiddenHeader, Hash256? mainChainBlock) : Module, IMainProcessingModule
    {
        protected override void Load(ContainerBuilder builder) =>
            builder.AddDecorator<IBlockTree>((_, blockTree) => new RefusedBranchBlockTree(blockTree, hiddenHeader, mainChainBlock));
    }

    private sealed class RefusedBranchBlockTree(IBlockTree inner, Hash256? hiddenHeader, Hash256? mainChainBlock) : BlockTreeTestDouble(inner)
    {
        public override BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) =>
            blockHash == hiddenHeader ? null : base.FindHeader(blockHash, options, blockNumber);

        public override bool IsMainChain(BlockHeader blockHeader) =>
            blockHeader.Hash == mainChainBlock || base.IsMainChain(blockHeader);
    }

    private class ProcessingTestContext : IAsyncDisposable
    {
        private readonly ILogManager _logManager = LimboLogs.Instance;

        private class BranchProcessorMock : IBranchProcessor
        {
            private readonly ILogger _logger;

            private readonly ConcurrentHashSet<Hash256> _allowed = [];

            internal readonly HashSet<Hash256> Processed = [];

            // The instance actually handed to the branch processor, so tests can assert that transient
            // non-RLP data survived recovery-queue resolution.
            internal readonly ConcurrentDictionary<Hash256, Block> ProcessedBlockByHash = new();

            private readonly ConcurrentHashSet<Hash256> _allowedToFail = [];

            private readonly HashSet<Hash256> _rootProcessed = [];

            // Blocks that raise BlockExecuted as soon as they reach the processor and then wait for Allow, which
            // stands for the commit still ahead of a block that has had its verdict.
            private readonly ConcurrentHashSet<Hash256> _executeBeforeAllowed = [];

            private readonly object _gate = new(); // Must be object — Monitor.PulseAll/Wait require it

            public BranchProcessorMock(ILogManager logManager, IStateReader stateReader)
            {
                _logger = logManager.GetClassLogger<BranchProcessorMock>();
                stateReader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(x => _rootProcessed.Contains(((BlockHeader?)x[0])?.StateRoot!));
            }

            public void Allow(Hash256 hash)
            {
                _logger.Info($"Allowing {hash} to process");
                lock (_gate)
                {
                    _allowed.Add(hash);
                    Monitor.PulseAll(_gate);
                }
            }

            public void ExecuteBeforeAllowed(Hash256 hash)
            {
                lock (_gate)
                {
                    _executeBeforeAllowed.Add(hash);
                    Monitor.PulseAll(_gate);
                }
            }

            public void AllowToFail(Hash256 hash)
            {
                _logger.Info($"Allowing {hash} to fail");
                lock (_gate)
                {
                    _allowedToFail.Add(hash);
                    Monitor.PulseAll(_gate);
                }
            }

            public Block[] Process(BlockHeader? baseBlock, IReadOnlyList<Block> suggestedBlocks, ProcessingOptions processingOptions, IBlockTracer blockTracer, CancellationToken token)
            {
                if (blockTracer != NullBlockTracer.Instance)
                {
                    // this is for block reruns on failure for diag tracing
                    throw new InvalidBlockException(suggestedBlocks[0], "wrong tracer");
                }

                Processed.AddRange(suggestedBlocks.Select(x => x.Hash!));
                foreach (Block suggested in suggestedBlocks) ProcessedBlockByHash[suggested.Hash!] = suggested;

                _logger.Info($"Processing {suggestedBlocks.Last().ToString(Block.Format.Short)}");
                int nextBlock = 0;
                int nextAnnounced = 0;
                BlocksProcessing?.Invoke(this, new BlocksProcessingEventArgs(suggestedBlocks));
                int processedBlocksCount = 0;
                Exception? processingException = null;

                try
                {
                    while (true)
                    {
                        lock (_gate)
                        {
                            bool done = true;
                            for (int i = nextBlock; i < suggestedBlocks.Count; i++)
                            {
                                Block suggestedBlock = suggestedBlocks[i];
                                // Once per block, as the real processor raises it, however often a held block is rechecked.
                                if (i == nextAnnounced)
                                {
                                    BlockProcessing?.Invoke(this, new BlockEventArgs(suggestedBlock));
                                    nextAnnounced++;
                                    token.ThrowIfCancellationRequested();
                                }
                                Hash256 hash = suggestedBlock.Hash!;
                                if (_executeBeforeAllowed.TryRemove(hash)) BlockExecuted?.Invoke(this, new BlockExecutedEventArgs(suggestedBlock));
                                if (!_allowed.Contains(hash))
                                {
                                    if (_allowedToFail.TryRemove(hash))
                                    {
                                        // Not BlockProcessed: the real processor raises that only for a block that completed.
                                        BlockFailed?.Invoke(this, new BlockEventArgs(suggestedBlock));
                                        throw new InvalidBlockException(suggestedBlock, "allowed to fail");
                                    }

                                    done = false;
                                    break;
                                }

                                BlockProcessed?.Invoke(this, new BlockProcessedEventArgs(suggestedBlock, []));
                                processedBlocksCount = i + 1;
                                nextBlock = i + 1;
                            }

                            if (done)
                            {
                                _rootProcessed.Add(suggestedBlocks.Last().StateRoot!);
                                return suggestedBlocks.ToArray();
                            }

                            Monitor.Wait(_gate, MockRecheckInterval);
                            token.ThrowIfCancellationRequested();
                        }
                    }
                }
                catch (Exception ex)
                {
                    processingException = ex;
                    throw;
                }
                finally
                {
                    BranchProcessingCompleted?.Invoke(
                        this,
                        new BranchProcessingCompletedEventArgs(suggestedBlocks, processedBlocksCount, processingException));
                }
            }

            public event EventHandler<BlocksProcessingEventArgs>? BlocksProcessing;

            public event EventHandler<BranchProcessingCompletedEventArgs>? BranchProcessingCompleted;

            public event EventHandler<BlockEventArgs>? BlockProcessing;

            public event EventHandler<BlockExecutedEventArgs>? BlockExecuted;

            public event EventHandler<BlockProcessedEventArgs>? BlockProcessed;
            public event EventHandler<BlockEventArgs>? BlockFailed;
        }

        private class RecoveryStepMock(ILogManager logManager) : IBlockPreprocessorStep
        {
            private readonly ILogger _logger = logManager.GetClassLogger<RecoveryStepMock>();
            private readonly ConcurrentDictionary<Hash256, object> _allowed = new();
            private readonly ConcurrentDictionary<Hash256, object> _allowedToFail = new();
            private readonly object _gate = new(); // Must be object — Monitor.PulseAll/Wait require it

            public event Action<Block>? Recovering;

            public void Allow(Hash256 hash)
            {
                _logger.Info($"Allowing {hash} to recover");
                lock (_gate)
                {
                    _allowed[hash] = new object();
                    Monitor.PulseAll(_gate);
                }
            }

            public void AllowToFail(Hash256 hash)
            {
                lock (_gate)
                {
                    _allowedToFail[hash] = new object();
                    Monitor.PulseAll(_gate);
                }
            }

            public void RecoverData(Block block)
            {
                _logger.Info($"Recovering data for {block.ToString(Block.Format.Short)}");
                if (block.Author is not null)
                {
                    _logger.Info($"Data was already there for {block.ToString(Block.Format.Short)}");
                    return;
                }

                Recovering?.Invoke(block);

                while (true)
                {
                    lock (_gate)
                    {
                        Hash256 blockHash = block.Hash!;
                        if (!_allowed.ContainsKey(blockHash))
                        {
                            if (_allowedToFail.ContainsKey(blockHash))
                            {
                                _allowedToFail.Remove(blockHash, out _);
                                throw new Exception();
                            }

                            Monitor.Wait(_gate, MockRecheckInterval);
                            continue;
                        }

                        block.Header.Author = Address.Zero;
                        _allowed.Remove(blockHash, out _);
                        return;
                    }
                }
            }
        }

        private readonly BlockTree _blockTree;
        private readonly AutoResetEvent _resetEvent;
        private readonly AutoResetEvent _queueEmptyResetEvent;
        private readonly IStateReader _stateReader;
        private readonly BranchProcessorMock _branchProcessor;
        private readonly RecoveryStepMock _recoveryStep;
        private readonly BlockchainProcessor _processor;
        private readonly ILogger _logger;

        private Hash256? _headBefore;
        private int _processingQueueEmptyFired;
        private readonly ConcurrentDictionary<Hash256, TaskCompletionSource<ProcessingResult>> _removedBlocks = new();
        private const int ProcessingWait = 10_000;
        private const int MockRecheckInterval = 200;

        public ProcessingTestContext(bool startProcessor, int blockProcessingTimeoutMs = 0, TimeProvider? timeProvider = null, bool startProcessorOnThreadPool = false)
        {
            _logger = _logManager.GetClassLogger<ProcessingTestContext>();
            _stateReader = Substitute.For<IStateReader>();

            _blockTree = Build.A.BlockTree()
                .WithoutSettingHead
                .TestObject;
            _branchProcessor = new BranchProcessorMock(_logManager, _stateReader);
            _recoveryStep = new RecoveryStepMock(_logManager);
            _processor = new BlockchainProcessor(_blockTree, _branchProcessor, [_recoveryStep], _stateReader, LimboLogs.Instance,
                new BlockchainProcessor.Options { BlockProcessingTimeoutMs = blockProcessingTimeoutMs, TimeProvider = timeProvider ?? TimeProvider.System }, Substitute.For<IProcessingStats>(), new BlockTreeMutationLock(), new BlockProcessingTracker());
            _resetEvent = new AutoResetEvent(false);
            _queueEmptyResetEvent = new AutoResetEvent(false);
            _processor.BlockRemoved += (_, args) => Removal(args.BlockHash).TrySetResult(args.ProcessingResult);

            _processor.ProcessingQueueEmpty += (_, _) =>
            {
                _processingQueueEmptyFired++;
                _queueEmptyResetEvent.Set();
            };

            _blockTree.NewHeadBlock += (_, args) =>
            {
                _logger.Info($"Finished waiting for {args.Block.ToString(Block.Format.Short)} as block became the new head block");
                _resetEvent.Set();
            };

            if (startProcessor)
            {
                if (startProcessorOnThreadPool)
                    Task.Run(_processor.Start).GetAwaiter().GetResult();
                else
                    _processor.Start();
            }
        }

        private TaskCompletionSource<ProcessingResult> Removal(Hash256 blockHash) =>
            _removedBlocks.GetOrAdd(blockHash, static _ => new TaskCompletionSource<ProcessingResult>(TaskCreationOptions.RunContinuationsAsynchronously));

        public async ValueTask DisposeAsync()
        {
            await _processor.DisposeAsync();
            _resetEvent.Dispose();
            _queueEmptyResetEvent.Dispose();
        }

        public ProcessingTestContext IsProcessingBlocks(bool expectedIsProcessingBlocks, ulong maxInterval)
        {
            if (expectedIsProcessingBlocks)
            {
                // The test learns of a new head before the processor has noted it, so the answer can lag by a moment.
                Assert.That(() => _processor.IsProcessingBlocks(maxInterval), Is.True.After(ProcessingWait, 10));
            }
            else
            {
                Assert.That(_processor.IsProcessingBlocks(maxInterval), Is.False);
            }

            return this;
        }

        public DateTime? FirstFailureSinceLastProcessedBlock => _processor.FirstFailureSinceLastProcessedBlock;

        public ProcessingTestContext HasFailedSinceLastProcessedBlock(bool expected)
        {
            Assert.That(() => _processor.FirstFailureSinceLastProcessedBlock.HasValue, Is.EqualTo(expected).After(ProcessingWait, 10));
            return this;
        }

        public ProcessingTestContext Paused()
        {
            _processor.Pause();
            return this;
        }

        public ProcessingTestContext Resumed()
        {
            _processor.Resume();
            return this;
        }

        public ProcessingTestContext AndRecoveryQueueLimitHasBeenReached()
        {
            _processor.SoftMaxRecoveryQueueSizeInTx = 0;
            return this;
        }

        public ProcessingTestContext InclusionListPreservedFor(Block block)
        {
#pragma warning disable NUnit2045 // The successful prerequisite is required before accessing its result.
            Assert.That(_branchProcessor.ProcessedBlockByHash.TryGetValue(block.Hash!, out Block? processed), Is.True,
                $"Block {block.ToString(Block.Format.Short)} was not processed");
#pragma warning restore NUnit2045
            Assert.That(processed!.InclusionListTransactions, Is.Not.Null,
                "Inclusion list was dropped before validation (recovery-queue re-resolve stripped it)");
            Assert.That(processed.InclusionListTransactions!, Has.Length.EqualTo(block.InclusionListTransactions!.Length));
            return this;
        }

        public AfterBlock Processed(Block block)
        {
            _headBefore = _blockTree.Head?.Hash;
            ManualResetEvent processedEvent = new(false);
            bool wasProcessed = false;
            _branchProcessor.BlockProcessed += (_, args) =>
            {
                if (args.Block.Hash == block.Hash)
                {
                    wasProcessed = true;
                    processedEvent.Set();
                }
            };

            _logger.Info($"Waiting for {block.ToString(Block.Format.Short)} to process");
            _branchProcessor.Allow(block.Hash!);
            processedEvent.WaitOne(ProcessingWait);
            Assert.That(wasProcessed, Is.True, $"Expected this block to get processed but it was not: {block.ToString(Block.Format.Short)}");

            return new AfterBlock(_logManager, this, block);
        }

        public AfterBlock ProcessedSkipped(Block block)
        {
            _headBefore = _blockTree.Head?.Hash;
            _logger.Info($"Waiting for {block.ToString(Block.Format.Short)} to be skipped");
            _branchProcessor.Allow(block.Hash!);
            return new AfterBlock(_logManager, this, block);
        }

        public AfterBlock ProcessedFail(Block block)
        {
            _headBefore = _blockTree.Head?.Hash;
            ManualResetEvent processedEvent = new(false);
            bool wasProcessed = false;
            _branchProcessor.BlockFailed += (_, args) =>
            {
                if (args.Block.Hash == block.Hash)
                {
                    wasProcessed = true;
                    processedEvent.Set();
                }
            };

            _logger.Info($"Waiting for {block.ToString(Block.Format.Short)} to fail processing");
            _branchProcessor.AllowToFail(block.Hash!);
            processedEvent.WaitOne(ProcessingWait);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(wasProcessed, Is.True, $"Block was never processed {block.ToString(Block.Format.Short)}");
                Assert.That(_blockTree.Head?.Hash, Is.EqualTo(_headBefore), $"Processing did not fail - {block.ToString(Block.Format.Short)} became a new head block");
            }
            _logger.Info($"Finished waiting for {block.ToString(Block.Format.Short)} to fail processing");
            return new AfterBlock(_logManager, this, block);
        }

        public ProcessingTestContext Suggested(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess)
        {
            if ((options & BlockTreeSuggestOptions.ShouldProcess) != 0)
            {
                // Use Task.Run to avoid blocking when AllowSynchronousContinuations
                // causes inline processing on the calling thread.
                //
                // We wait for either BlockAdded (enqueued to processor) or SuggestBlock
                // completion (non-best blocks that aren't enqueued) before returning. This
                // prevents a race where two concurrent Enqueue calls both see _queueCount > 1
                // and go to the recovery queue in non-deterministic order, causing the
                // processor to batch blocks together and deadlock the test.
                //
                // TaskCompletionSource is used instead of ManualResetEventSlim because the
                // background Task.Run may outlive this method (when AllowSynchronousContinuations
                // causes SuggestBlock to block indefinitely) and TrySetResult is safe to call
                // on a completed TCS without disposal concerns.
                TaskCompletionSource suggestCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnBlockAdded(object? sender, BlockEventArgs args)
                {
                    if (args.Block.Hash == block.Hash)
                        suggestCompleted.TrySetResult();
                }

                _processor.BlockAdded += OnBlockAdded;
                try
                {
                    Task suggestTask = Task.Run(() =>
                    {
                        try
                        {
                            AddBlockResult result = _blockTree.SuggestBlock(block, options);
                            if (result != AddBlockResult.Added)
                            {
                                _logger.Info($"Finished waiting for {block.ToString(Block.Format.Short)} as block was ignored");
                                _resetEvent.Set();
                            }
                        }
                        finally
                        {
                            suggestCompleted.TrySetResult();
                        }
                    });
                    Assert.That(
                        suggestCompleted.Task.Wait(ProcessingWait),
                        Is.True,
                        $"Timed out waiting for {block.ToString(Block.Format.Short)} to complete suggestion");
                    // Give the Task.Run time to finish the queue write inside
                    // Enqueue(). BlockAdded fires before the recovery queue write,
                    // so suggestCompleted resolving does not mean the block is in
                    // the queue yet. Without this, consecutive Suggested() calls
                    // can race their Task.Run threads to TryWrite, reordering
                    // blocks in the recovery queue.
                    //
                    // Bounded to 100ms to avoid deadlock: when _queueCount == 1,
                    // AllowSynchronousContinuations can inline ProcessBlocks() on
                    // the Task.Run thread, which blocks until the test calls
                    // Allow(). An infinite wait would deadlock. The timeout
                    // expiring is harmless — single-block enqueues have no
                    // ordering concern.
                    suggestTask.Wait(100);
                }
                finally
                {
                    _processor.BlockAdded -= OnBlockAdded;
                }
            }
            else
            {
                AddBlockResult result = _blockTree.SuggestBlock(block, options);
                if (result != AddBlockResult.Added)
                {
                    _logger.Info($"Finished waiting for {block.ToString(Block.Format.Short)} as block was ignored");
                    _resetEvent.Set();
                }
            }

            return this;
        }

        public Task SuggestAsync(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess) =>
            Task.Run(() => _blockTree.SuggestBlock(block, options));

        public Task<ProducerThreadState> SuggestAsyncWithProducerState(Block block, BlockTreeSuggestOptions options) =>
            Task.Run(() =>
            {
                Thread producer = Thread.CurrentThread;
                ThreadPriority beforePriority = producer.Priority;
                bool beforeIsMainProcessingThread = BlockchainProcessor.IsMainProcessingThread;
                _blockTree.SuggestBlock(block, options);
                return new ProducerThreadState(
                    producer.ManagedThreadId,
                    Thread.CurrentThread.ManagedThreadId,
                    beforePriority,
                    producer.Priority,
                    beforeIsMainProcessingThread,
                    BlockchainProcessor.IsMainProcessingThread);
            });

        public ProcessingTestContext SuggestedWithoutProcessingAndMoveToMain(Block block)
        {
            AddBlockResult result = _blockTree.SuggestBlock(block, BlockTreeSuggestOptions.None);
            if (result != AddBlockResult.Added)
            {
                Assert.Fail($"Block {block} was expected to be added");
            }

            _blockTree.TryUpdateMainChain(block.Header, false, preloadedBlocks: new[] { block });
            _branchProcessor.Allow(block.Hash!);
            _recoveryStep.Allow(block.Hash!);

            return this;
        }

        public ProcessingTestContext Suggested(BlockHeader block)
        {
            AddBlockResult result = _blockTree.SuggestHeader(block);
            if (result != AddBlockResult.Added)
            {
                _logger.Info($"Finished waiting for {block.ToString(BlockHeader.Format.Short)} as block was ignored");
                _resetEvent.Set();
            }

            return this;
        }

        public ProcessingTestContext Recovered(Block block)
        {
            _recoveryStep.Allow(block.Hash!);
            return this;
        }

        public ProcessingTestContext OnRecovery(Action<Block> action)
        {
            _recoveryStep.Recovering += action;
            return this;
        }

        public ProcessingTestContext AllowedToProcess(Block block)
        {
            _branchProcessor.Allow(block.Hash!);
            return this;
        }

        /// <summary>Queues <paramref name="second"/> so its branch processes <paramref name="first"/> too.</summary>
        public ProcessingTestContext QueuedAsBranch(Block first, Block second) =>
            Suggested(first, BlockTreeSuggestOptions.None).Suggested(second).Recovered(first).Recovered(second);

        public ProcessingTestContext IsInTree(Block block)
        {
            Assert.That(_blockTree.FindBlock(block.Hash, BlockTreeLookupOptions.None), Is.Not.Null, $"{block.ToString(Block.Format.Short)} should still be in the tree");
            return this;
        }

        public Task WaitUntilRemoved(Block block) => _processor.WaitUntilRemovedAsync(block.Hash!).AsTask();

        public ProcessingTestContext OnBlockAdded(Action<Block> action)
        {
            _processor.BlockAdded += (_, args) => action(args.Block);
            return this;
        }

        public ProcessingTestContext OnBlockProcessing(Action<Block> action)
        {
            _branchProcessor.BlockProcessing += (_, args) => action(args.Block);
            return this;
        }

        /// <summary>Runs <paramref name="action"/> on every state lookup, as the branch builder makes walking back through unprocessed ancestors.</summary>
        public ProcessingTestContext OnStateLookup(Action<BlockHeader> action)
        {
            _stateReader.When(x => x.HasStateForBlock(Arg.Any<BlockHeader>())).Do(call => action(call.Arg<BlockHeader>()));
            return this;
        }

        public ProcessingTestContext OnBlockProcessed(Action<Block> action)
        {
            _branchProcessor.BlockProcessed += (_, args) => action(args.Block);
            return this;
        }

        public Task WaitUntilExecutedCopyRemoved(Block block) => _processor.WaitUntilExecutedCopyRemovedAsync(block.Hash!).AsTask();

        /// <summary>Lets the queued block have its verdict and holds it there, before its commit, until it is processed.</summary>
        public ProcessingTestContext HeldAfterVerdict(Block block)
        {
            using ManualResetEventSlim executed = new(false);
            void OnExecuted(object? sender, BlockExecutedEventArgs args)
            {
                if (args.Block.Hash == block.Hash) executed.Set();
            }

            _branchProcessor.BlockExecuted += OnExecuted;
            try
            {
                _branchProcessor.ExecuteBeforeAllowed(block.Hash!);
                Assert.That(executed.Wait(ProcessingWait), Is.True, $"{block.ToString(Block.Format.Short)} never had its verdict");
            }
            finally
            {
                _branchProcessor.BlockExecuted -= OnExecuted;
            }

            return this;
        }

        /// <summary>Queues another copy of a block that is already in the queue, as sync can.</summary>
        public ProcessingTestContext EnqueuedAgain(Block copy)
        {
            Task enqueue = Task.Run(async () => await _processor.Enqueue(copy, ProcessingOptions.None));
            Assert.That(enqueue.Wait(ProcessingWait), Is.True, $"{copy.ToString(Block.Format.Short)} was not queued");
            return this;
        }

        public Task EnqueueDirectly(Block block) => Task.Run(async () => await _processor.Enqueue(block, ProcessingOptions.None));

        public Task<BlockVerdict> EnqueueForVerdict(Block block, ProcessingOptions options = ProcessingOptions.None) => _processor.EnqueueAndWaitForVerdictAsync(block, options);

        public ProcessingTestContext OnBlockExecuted(Action<BlockExecutedEventArgs> action)
        {
            _branchProcessor.BlockExecuted += (_, args) => action(args);
            return this;
        }

        public ProcessingTestContext RecoveryFails(Block block)
        {
            _recoveryStep.AllowToFail(block.Hash!);
            return this;
        }

        public ProcessingTestContext OnBlockRemoved(EventHandler<BlockRemovedEventArgs> handler)
        {
            _processor.BlockRemoved += handler;
            return this;
        }

        public ProcessingTestContext CountIs(int expectedCount)
        {
            Assert.That(() => _processor.Count, Is.EqualTo(expectedCount).After(ProcessingWait, 10));
            return this;
        }

        public AfterBlock FullyProcessed(Block block) => Suggested(block)
                .Recovered(block)
                .Processed(block);

        public AfterBlock FullyProcessedSkipped(Block block) => Suggested(block)
                .Recovered(block)
                .ProcessedSkipped(block);

        public AfterBlock FullyProcessedFail(Block block) => Suggested(block)
                .Recovered(block)
                .ProcessedFail(block);

        public ProcessingTestContext QueueIsEmpty(int count)
        {
            _queueEmptyResetEvent.WaitOne(ProcessingWait);
            Assert.That(_processingQueueEmptyFired, Is.EqualTo(count), $"Processing queue fired {_processingQueueEmptyFired} times.");
            return this;
        }

        public ProcessingTestContext AssertGenesis(Block block)
        {
            Assert.That(_blockTree.Genesis?.Hash, Is.EqualTo(block.Hash), "genesis");
            return this;
        }

        public class AfterBlock(ILogManager logManager, ProcessingTestContext processingTestContext, Block block)
        {
            private const int IgnoreWait = 200;

            private readonly ILogger _logger = logManager.GetClassLogger<AfterBlock>();

            public ProcessingTestContext BecomesGenesis()
            {
                _logger.Info($"Waiting for {block.ToString(Block.Format.Short)} to become genesis block");
                processingTestContext._resetEvent.WaitOne(ProcessingWait);
                Assert.That(processingTestContext._blockTree.Genesis!.Hash, Is.EqualTo(block.Header.Hash), "genesis");
                return processingTestContext;
            }

            public ProcessingTestContext BecomesNewHead()
            {
                _logger.Info($"Waiting for {block.ToString(Block.Format.Short)} to become the new head block");
                // Loop on the auto-reset event: a single WaitOne may consume a stale or
                // unrelated NewHeadBlock signal, so keep waiting until the expected block
                // is the head or the overall timeout expires.
                long deadline = Environment.TickCount64 + ProcessingWait;
                while (processingTestContext._blockTree.Head?.Hash != block.Header.Hash)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                        break;
                    processingTestContext._resetEvent.WaitOne((int)remaining);
                }

                Assert.That(processingTestContext._blockTree.Head!.Hash, Is.EqualTo(block.Header.Hash),
                    $"Expected {block.ToString(Block.Format.Short)} to become the head");
                return processingTestContext;
            }

            public ProcessingTestContext IsKeptOnBranch()
            {
                _logger.Info($"Waiting for {block.ToString(Block.Format.Short)} to be ignored");
                processingTestContext._resetEvent.WaitOne(IgnoreWait);
                Assert.That(processingTestContext._blockTree.Head!.Hash, Is.EqualTo(processingTestContext._headBefore), "head");
                _logger.Info($"Finished waiting for {block.ToString(Block.Format.Short)} to be ignored");
                return processingTestContext;
            }

            public ProcessingTestContext IsDeletedAsInvalid()
            {
                _logger.Info($"Waiting for {block.ToString(Block.Format.Short)} to be deleted as invalid");

                // BlockchainProcessor.BlockRemoved fires after ProcessBranch's finally block runs DeleteInvalidBlocks,
                // and the context records it from the start, so an earlier removal counts too. The block missing from
                // the tree is not enough: the processing thread deletes it long before the tree accepts blocks again,
                // and a block suggested in between is refused.
                Task<ProcessingResult> removal = processingTestContext.Removal(block.Hash!).Task;
                Assert.That(removal.Wait(ProcessingWait), Is.True, $"block {block.ToString(Block.Format.Short)} should be deleted as invalid");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(removal.Result, Is.Not.EqualTo(ProcessingResult.Success), $"block {block.ToString(Block.Format.Short)} should not have been processed");
                    // Safe to read now: the deletion is over by the time the block leaves the queue.
                    Assert.That(processingTestContext._blockTree.FindBlock(block.Hash, BlockTreeLookupOptions.None), Is.Null, $"block {block.ToString(Block.Format.Short)} should be gone from the tree");
                }

                Assert.That(processingTestContext._blockTree.Head?.Hash, Is.EqualTo(processingTestContext._headBefore), "head");
                _logger.Info($"Finished waiting for {block.ToString(Block.Format.Short)} to be deleted as invalid");
                return processingTestContext;
            }
        }

        public ProcessingTestContext Sleep(int milliseconds)
        {
            Thread.Sleep(milliseconds);
            return this;
        }

        public ProcessingTestContext AssertProcessedBlocks(params IEnumerable<Block> blocks)
        {
            Assert.That(_branchProcessor.Processed, Is.EqualTo(blocks.Select(b => b.Hash)));
            return this;
        }

        public ProcessingTestContext StateSyncedTo(Block block4D8)
        {
            _stateReader.HasStateForBlock(block4D8.Header).Returns(true);
            return this;
        }
    }

    private static class When
    {
        public static ProcessingTestContext ProcessingBlocks => new(true);

        public static ProcessingTestContext ProcessorIsNotStarted => new(false);
    }

    private sealed class BlockDeadlineTimeProvider : TimeProvider
    {
        private long _elapsedTicks;
        private DeadlineTimer? _timer;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.That(period, Is.EqualTo(global::System.Threading.Timeout.InfiniteTimeSpan));
            _timer = new DeadlineTimer(this, callback, state);
            _timer.Change(dueTime, period);
            return _timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            _elapsedTicks += elapsed.Ticks;
            _timer?.FireIfDue();
        }

        private sealed class DeadlineTimer(BlockDeadlineTimeProvider time, TimerCallback callback, object? state) : ITimer
        {
            private long _dueTicks = long.MaxValue;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _dueTicks = dueTime == global::System.Threading.Timeout.InfiniteTimeSpan ? long.MaxValue : time._elapsedTicks + dueTime.Ticks;
                return true;
            }

            public void FireIfDue()
            {
                if (time._elapsedTicks < _dueTicks) return;
                _dueTicks = long.MaxValue;
                callback(state);
            }

            public void Dispose() => _dueTicks = long.MaxValue;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    // Instance fields — not static — so that parallel test instances do not share
    // mutable Block objects (RecoverData mutates Header.Author).
    private readonly Block _block0 = Build.A.Block.WithNumber(0).WithNonce(0).WithDifficulty(0).TestObject;
    private readonly Block _block1D2;
    private readonly Block _block2D4;
    private readonly Block _block3D6;
    private readonly Block _block4D8;
    private readonly Block _block5D10;
    private readonly Block _blockB2D4;
    private readonly Block _blockB3D8;
    private readonly Block _blockC2D100;
    private readonly Block _blockD2D200;
    private readonly Block _blockE2D300;

    public BlockchainProcessorTests()
    {
        _block1D2 = Build.A.Block.WithNumber(1).WithNonce(1).WithParent(_block0).WithDifficulty(2).TestObject;
        _block2D4 = Build.A.Block.WithNumber(2).WithNonce(2).WithParent(_block1D2).WithDifficulty(2).TestObject;
        _block3D6 = Build.A.Block.WithNumber(3).WithNonce(3).WithParent(_block2D4).WithDifficulty(2).TestObject;
        _block4D8 = Build.A.Block.WithNumber(4).WithNonce(4).WithParent(_block3D6).WithDifficulty(2).TestObject;
        _block5D10 = Build.A.Block.WithNumber(5).WithNonce(5).WithParent(_block4D8).WithDifficulty(2).TestObject;
        _blockB2D4 = Build.A.Block.WithNumber(2).WithNonce(6).WithParent(_block1D2).WithDifficulty(2).TestObject;
        _blockB3D8 = Build.A.Block.WithNumber(3).WithNonce(7).WithParent(_blockB2D4).WithDifficulty(4).TestObject;
        _blockC2D100 = Build.A.Block.WithNumber(3).WithNonce(8).WithParent(_block1D2).WithDifficulty(98).TestObject;
        _blockD2D200 = Build.A.Block.WithNumber(3).WithNonce(8).WithParent(_block1D2).WithDifficulty(198).TestObject;
        _blockE2D300 = Build.A.Block.WithNumber(3).WithNonce(8).WithParent(_block1D2).WithDifficulty(298).TestObject;
    }

    /// <summary>
    /// A waiter follows the block from enqueue to removal: pending while it is queued or processing, released when
    /// the queue lets it go, and never held for a block the queue has not seen.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Wait_until_removed_follows_the_block_through_the_queue()
    {
        ProcessingTestContext context = When.ProcessingBlocks.FullyProcessed(_block0).BecomesGenesis().Suggested(_block1D2);

        Task waiting = context.WaitUntilRemoved(_block1D2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(waiting.IsCompleted, Is.False, "the block is queued, so the wait is pending");
            Assert.That(context.WaitUntilRemoved(_blockB2D4).IsCompleted, Is.True, "a block the queue never saw holds nobody");
        }
        bool pendingWhenRemovalPublished = false;
        context.OnBlockRemoved((_, args) =>
        {
            if (args.BlockHash == _block1D2.Hash) pendingWhenRemovalPublished = !waiting.IsCompleted;
        });

        context.Recovered(_block1D2).Processed(_block1D2).BecomesNewHead();

        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingWhenRemovalPublished, Is.True, "the removal is published before the waiters are released");
            Assert.That(context.WaitUntilRemoved(_block1D2).IsCompleted, Is.True, "once removed, the block holds nobody either");
        }
    }

    /// <summary>
    /// Several blocks are queued at once; a waiter for a later one is released by that block's own removal, not by
    /// the removal of the block ahead of it.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Wait_until_removed_is_released_by_the_blocks_own_removal_not_the_one_ahead()
    {
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .Suggested(_block1D2)
            .Suggested(_block2D4)
            .Recovered(_block1D2)
            .Recovered(_block2D4);

        Task first = context.WaitUntilRemoved(_block1D2);
        Task second = context.WaitUntilRemoved(_block2D4);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.IsCompleted, Is.False, "the first block is queued, so its wait is pending");
            Assert.That(second.IsCompleted, Is.False, "the second block is queued, so its wait is pending");
        }

        context.Processed(_block1D2).BecomesNewHead();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(second.IsCompleted, Is.False, "the block behind is still queued; its waiters stay");

        context.Processed(_block2D4).BecomesNewHead();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task Last_copy_removal_completes_all_removed_before_executed_copy_waiters([Values] bool processed)
    {
        (Func<bool, bool> removeCopy, Task removed, Task<bool> removedWhenExecutedCopyCompletes) = ObserveInFlightRemoval(copies: 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed.IsCompleted, Is.False);
            Assert.That(removedWhenExecutedCopyCompletes.IsCompleted, Is.False);
        }

        bool lastCopyRemoved = removeCopy(processed);

        bool removedWhenExecutedCopyCompleted = await removedWhenExecutedCopyCompletes.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lastCopyRemoved, Is.True);
            Assert.That(removedWhenExecutedCopyCompleted, Is.True,
                "a last-copy executed waiter must already observe all copies removed when it resumes");
        }
    }

    [Test]
    public async Task Processed_copy_removal_releases_executed_waiters_while_another_copy_remains()
    {
        (Func<bool, bool> removeCopy, Task removed, Task<bool> removedWhenExecutedCopyCompletes) = ObserveInFlightRemoval(copies: 2);

        Assert.That(removeCopy(true), Is.False);

        bool removedWhenExecutedCopyCompleted = await removedWhenExecutedCopyCompletes.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(removedWhenExecutedCopyCompleted, Is.False,
                "the processed copy releases its waiter without waiting for the duplicate");
            Assert.That(removed.IsCompleted, Is.False);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(removeCopy(false), Is.True);
            Assert.That(removed.IsCompleted, Is.True);
        }
    }

    [Test]
    public void Removal_without_a_tracked_copy_preserves_the_count([Values] bool completed)
    {
        (Func<bool, bool> removeCopy, Task removed, Task<bool> observation) = ObserveInFlightRemoval(copies: completed ? 1 : 0);
        if (completed) Assert.That(removeCopy(false), Is.True);

        Assert.That(removeCopy(true), Is.False);

        object inFlight = removeCopy.Target!;
        FieldInfo copies = inFlight.GetType().GetField("_copies", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)copies.GetValue(inFlight)!, Is.EqualTo(completed ? -1 : 0));
            Assert.That(removed.IsCompleted, Is.EqualTo(completed));
            Assert.That(observation.IsCompleted, Is.EqualTo(completed));
        }

        Func<bool> addCopy = inFlight.GetType().GetMethod("TryAddCopy")!.CreateDelegate<Func<bool>>(inFlight);
        Assert.That(addCopy(), Is.EqualTo(!completed));
    }

    [Test]
    public async Task Last_copy_removal_keeps_late_executed_waiters_parked_until_release()
    {
        (Func<bool, bool> removeCopy, Task removed, Task<bool> lateGetterWaited) = ObserveInFlightRemoval(copies: 1, observeLateGetter: true);

        Assert.That(removeCopy(true), Is.True);

        bool lateGetterWasWaiting = await lateGetterWaited.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lateGetterWasWaiting, Is.True,
                "a getter arriving before the executed source is released must still wait on that source");
            Assert.That(removed.IsCompleted, Is.True);
        }
    }

    private static (Func<bool, bool> RemoveCopy, Task Removed, Task<bool> Observation) ObserveInFlightRemoval(int copies, bool observeLateGetter = false)
    {
        Type type = typeof(BlockchainProcessor).GetNestedType("InFlightBlock", BindingFlags.NonPublic)!;
        object inFlight = Activator.CreateInstance(type, nonPublic: true)!;
        Func<bool> addCopy = type.GetMethod("TryAddCopy")!.CreateDelegate<Func<bool>>(inFlight);
        for (int i = 0; i < copies; i++) Assert.That(addCopy(), Is.True);
        type.GetMethod("MarkExecuted")!.Invoke(inFlight, null);
        if (observeLateGetter)
            type.GetField("_removed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(inFlight, CreateSynchronousSource());
        Task removed = (Task)type.GetProperty("Removed")!.GetValue(inFlight)!;

        TaskCompletionSource executedCopyRemoved = CreateSynchronousSource();
        type.GetField("_executedCopyRemoved", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(inFlight, executedCopyRemoved);
        Task<bool> observation = observeLateGetter
            ? removed.ContinueWith(_ => !((Task)type.GetProperty("ExecutedCopyRemoved")!.GetValue(inFlight)!).IsCompleted,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
            : executedCopyRemoved.Task.ContinueWith(_ => removed.IsCompleted,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return (type.GetMethod("RemoveCopy")!.CreateDelegate<Func<bool, bool>>(inFlight), removed, observation);

#pragma warning disable NETH006 // Inline continuations observe the publication boundary deterministically.
        static TaskCompletionSource CreateSynchronousSource() => new();
#pragma warning restore NETH006
    }

    /// <summary>
    /// With a second copy of a block queued behind the one that had its verdict, the executed-copy wait is released
    /// when that copy commits, while the wait for every copy holds until the second one is gone too.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Wait_until_executed_copy_removed_does_not_wait_for_another_copy_behind_it()
    {
        Block secondCopy = UnrecoveredCopy(_block1D2);
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .Suggested(_block1D2)
            .Recovered(_block1D2)
            .HeldAfterVerdict(_block1D2)
            .EnqueuedAgain(secondCopy);

        Task executedCopy = context.WaitUntilExecutedCopyRemoved(_block1D2);
        Task everyCopy = context.WaitUntilRemoved(_block1D2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executedCopy.IsCompleted, Is.False, "the copy with its verdict is still committing");
            Assert.That(everyCopy.IsCompleted, Is.False, "both copies are in the queue");
        }

        context.Processed(_block1D2).BecomesNewHead();
        await executedCopy.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(everyCopy.IsCompleted, Is.False, "the second copy is still waiting for its recovery");

        context.Recovered(secondCopy);
        await everyCopy.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// A second copy that fails before it reaches the processor is removed by the recovery loop while the first copy
    /// is still committing; that removal is not the committing copy's, so its waiters stay until the commit.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Wait_until_executed_copy_removed_is_not_released_by_another_copy_failing_recovery()
    {
        Block secondCopy = UnrecoveredCopy(_block1D2);
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .CountIs(0)
            .Suggested(_block1D2)
            .Recovered(_block1D2)
            .HeldAfterVerdict(_block1D2);

        Task executedCopy = context.WaitUntilExecutedCopyRemoved(_block1D2);
        TaskCompletionSource secondCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        context.OnBlockRemoved((_, args) =>
        {
            if (args.BlockHash == _block1D2.Hash && args.ProcessingResult == ProcessingResult.Exception) secondCopyRemoved.TrySetResult();
        });

        context.RecoveryFails(secondCopy).EnqueuedAgain(secondCopy);
        await secondCopyRemoved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(executedCopy.IsCompleted, Is.False, "the committing copy is still committing");

        context.Processed(_block1D2).BecomesNewHead();
        await executedCopy.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// A copy queued for its verdict is answered by its own execution, before its commit, or by its own removal, and
    /// never by another copy of the same block. A copy stranded by a stop, and one queued after it, are answered too.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Verdict_answers_each_copy_by_its_own_execution_removal_or_the_stop()
    {
        bool answered = false;
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .CountIs(0)
            .Suggested(_block1D2, BlockTreeSuggestOptions.None)
            .Suggested(_block2D4, BlockTreeSuggestOptions.None)
            .Recovered(_block1D2)
            .Recovered(_block2D4)
            .OnBlockProcessing(block =>
            {
                if (block.Hash == _block1D2.Hash) processing.TrySetResult();
            })
            .OnBlockExecuted(args => answered |= args.Block.Hash == _block1D2.Hash && args.Answered);
        // Taken once the block is suggested, so it carries the total difficulty the tree gave it.
        Block secondCopy = UnrecoveredCopy(_block1D2);

        Task<BlockVerdict> first = context.EnqueueForVerdict(_block1D2);
        await processing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task<BlockVerdict> second = context.EnqueueForVerdict(secondCopy);
        context.Recovered(secondCopy).HeldAfterVerdict(_block1D2);
        BlockVerdict firstVerdict = await first.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstVerdict.Result, Is.EqualTo(ProcessingResult.Success));
            Assert.That(firstVerdict.Removed.IsCompleted, Is.False, "the verdict comes before the commit");
            Assert.That(answered, Is.True, "a verdict handed out makes a later failure the commit's");
            Assert.That(second.IsCompleted, Is.False, "the first copy's verdict is not the second copy's");
        }

        context.Processed(_block1D2).BecomesNewHead();
        ProcessingResult firstRemoval = await firstVerdict.Removed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(firstRemoval, Is.EqualTo(ProcessingResult.Success));

        BlockVerdict secondVerdict = await second.WaitAsync(TimeSpan.FromSeconds(10));

        Task<BlockVerdict> stranded = context.EnqueueForVerdict(_block2D4);
        await context.DisposeAsync();
        BlockVerdict strandedVerdict = await stranded.WaitAsync(TimeSpan.FromSeconds(10));
        BlockVerdict lateVerdict = await context.EnqueueForVerdict(_block2D4).WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondVerdict.Result, Is.EqualTo(ProcessingResult.ProcessingError), "skipped as no better than the head the first copy became");
            Assert.That(secondVerdict.Removed.IsCompleted, Is.True, "a removal verdict arrives with its removal done");
            Assert.That(strandedVerdict.Result, Is.EqualTo(ProcessingResult.QueueException));
            Assert.That(lateVerdict.Result, Is.EqualTo(ProcessingResult.QueueException));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Verdict_and_in_flight_copy_are_removed_when_a_block_added_subscriber_throws()
    {
        Exception exception = new("BlockAdded failed");
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .CountIs(0)
            .Suggested(_block1D2, BlockTreeSuggestOptions.None)
            .OnBlockAdded(_ => throw exception);

        BlockVerdict verdict = await context.EnqueueForVerdict(_block1D2).WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verdict.Result, Is.EqualTo(ProcessingResult.QueueException));
            Assert.That(verdict.Exception, Is.SameAs(exception));
            Assert.That(verdict.Removed.IsCompleted, Is.True);
            Assert.That(context.WaitUntilRemoved(_block1D2).IsCompleted, Is.True);
        }
        context.CountIs(0);
    }

    /// <summary>
    /// A block that throws while recovering is degraded like a processing failure and the recovery loop keeps going,
    /// so a block queued behind the failed one is still recovered and processed into the head.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Recovery_loop_continues_after_a_block_throws_during_recovery()
    {
        // A block held in the processor keeps the queue non-empty, so the next two blocks go through the recovery
        // queue. The second has the higher difficulty so it is suggested behind the first rather than ignored.
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .CountIs(0)
            .Suggested(_block1D2)
            .Recovered(_block1D2)
            .HeldAfterVerdict(_block1D2)
            .Suggested(_block2D4, BlockTreeSuggestOptions.None);

        Task<BlockVerdict> failed = context.EnqueueForVerdict(_block2D4);
        context.Suggested(_blockC2D100);
        Task failedRemoved = context.WaitUntilRemoved(_block2D4);
        Assert.That(failedRemoved.IsCompleted, Is.False, "the failing block is still queued for recovery");

        context.RecoveryFails(_block2D4).Recovered(_blockC2D100);

        // The failed block is released rather than left for a caller to wait on forever.
        await failedRemoved.WaitAsync(TimeSpan.FromSeconds(10));
        BlockVerdict failedVerdict = await failed.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failedVerdict.Result, Is.EqualTo(ProcessingResult.Exception));
            Assert.That(failedVerdict.Removed.IsCompleted, Is.True);
        }

        context.HasFailedSinceLastProcessedBlock(true);

        // The loop survived the failure: the block queued behind it is recovered and processed into the head.
        context.Processed(_block1D2).BecomesNewHead()
            .Processed(_blockC2D100).BecomesNewHead()
            .IsProcessingBlocks(true, 60)
            .HasFailedSinceLastProcessedBlock(false);
    }

    // Same hash, but a header of its own without the author recovery sets, so the recovery step sees it afresh.
    private static Block UnrecoveredCopy(Block block)
    {
        BlockHeader header = block.Header.Clone();
        header.Author = null;
        return new Block(header, block.Body);
    }

    // A subscriber that throws must not make the loop report the removal a second time: a second report takes a copy
    // off whatever entry the hash names by then, which with another copy queued is a live one, and releases its
    // waiters while it is still queued.
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Wait_until_removed_survives_a_throwing_removal_subscriber()
    {
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .Suggested(_block1D2)
            .Suggested(_block2D4)
            .Recovered(_block1D2)
            .Recovered(_block2D4);

        Task first = context.WaitUntilRemoved(_block1D2);
        Task second = context.WaitUntilRemoved(_block2D4);
        context.OnBlockRemoved((_, _) => throw new InvalidOperationException("subscriber"));

        context.Processed(_block1D2).BecomesNewHead();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(second.IsCompleted, Is.False, "the block behind is still queued; the throw must not release it");

        context.Processed(_block2D4).BecomesNewHead();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// A block still processing when its time runs out leaves the queue without a verdict: it is not deleted as
    /// invalid, the loop keeps going, and queued again it gets twice the time, so a block that is just slow is reached.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Block_over_the_processing_timeout_is_abandoned_without_a_verdict()
    {
        const int timeoutMs = 1_000;
        BlockDeadlineTimeProvider time = new();
        await using ProcessingTestContext context = new ProcessingTestContext(true, timeoutMs, time)
            .FullyProcessed(_block0).BecomesGenesis()
            .OnBlockProcessing(_ => time.Advance(TimeSpan.FromMilliseconds(timeoutMs * 3 / 2)));
        ProcessingResult? result = null;
        context.OnBlockRemoved((_, args) =>
        {
            if (args.BlockHash == _block1D2.Hash) result ??= args.ProcessingResult;
        });

        Task removed = context.Suggested(_block1D2).Recovered(_block1D2).WaitUntilRemoved(_block1D2);
        await removed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(result, Is.EqualTo(ProcessingResult.Exception));
        context.IsInTree(_block1D2);
        Task retry = Task.Run(() => context.EnqueuedAgain(_block1D2));
        context.Processed(_block1D2).BecomesNewHead();
        await retry;
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Processing_timeout_backs_off_each_of_two_alternating_slow_siblings()
    {
        const int timeoutMs = 1_000;
        Block sibling = Build.A.Block.WithNumber(1).WithNonce(7).WithParent(_block0).WithDifficulty(3).TestObject;
        BlockDeadlineTimeProvider time = new();
        await using ProcessingTestContext context = new ProcessingTestContext(true, timeoutMs, time)
            .FullyProcessed(_block0).BecomesGenesis()
            .OnBlockProcessing(_ => time.Advance(TimeSpan.FromMilliseconds(timeoutMs * 3 / 2)));

        foreach (Block block in new[] { _block1D2, sibling })
        {
            Task removed = context.Suggested(block).Recovered(block).WaitUntilRemoved(block);
            await removed.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Task retry = Task.Run(() => context.EnqueuedAgain(_block1D2));
        context.Processed(_block1D2).BecomesNewHead();
        await retry;

        Task siblingRetry = Task.Run(() => context.EnqueuedAgain(sibling));
        context.Processed(sibling).BecomesNewHead();
        await siblingRetry;
    }

    /// <summary>
    /// The limit is per block: a branch whose blocks each finish in time is processed even when the branch as a whole
    /// takes longer than the limit.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Processing_timeout_applies_to_each_block_of_a_branch()
    {
        const int timeoutMs = 2_000;
        (Block block1, Block block2) = BuildTwoBlockBranch();
        BlockDeadlineTimeProvider time = new();
        await using ProcessingTestContext context = new ProcessingTestContext(true, timeoutMs, time)
            .FullyProcessed(_block0).BecomesGenesis()
            .OnBlockProcessing(_ => time.Advance(TimeSpan.FromMilliseconds(timeoutMs * 3 / 5)))
            .QueuedAsBranch(block1, block2);

        context.Processed(block1);
        context.Processed(block2).BecomesNewHead();
    }

    /// <summary>
    /// Loading and preparing a branch is not charged to its first block: a branch whose preparation alone takes longer
    /// than one block's limit is processed when each of its blocks fits.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Processing_timeout_does_not_charge_branch_preparation_to_the_first_block()
    {
        const int timeoutMs = 1_000;
        (Block block1, Block block2) = BuildTwoBlockBranch();
        BlockDeadlineTimeProvider time = new();
        bool blockStarted = false;
        await using ProcessingTestContext context = new ProcessingTestContext(true, timeoutMs, time)
            .FullyProcessed(_block0).BecomesGenesis()
            .OnStateLookup(_ =>
            {
                if (!blockStarted) time.Advance(TimeSpan.FromMilliseconds(timeoutMs * 3 / 5));
            })
            .OnBlockProcessing(_ => blockStarted = true)
            .QueuedAsBranch(block1, block2);

        context.Processed(block1);
        context.Processed(block2).BecomesNewHead();
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Processing_timeout_during_commit_backs_off_the_completed_block()
    {
        const int timeoutMs = 1_000;
        (Block block1, Block block2) = BuildTwoBlockBranch();
        BlockDeadlineTimeProvider time = new();
        await using ProcessingTestContext context = new ProcessingTestContext(true, timeoutMs, time)
            .FullyProcessed(_block0).BecomesGenesis()
            .OnBlockProcessed(block =>
            {
                if (block.Hash == block1.Hash) time.Advance(TimeSpan.FromMilliseconds(timeoutMs * 3 / 2));
            })
            .QueuedAsBranch(block1, block2);

        Task removed = context.WaitUntilRemoved(block2);
        context.Processed(block1);
        await removed.WaitAsync(TimeSpan.FromSeconds(10));
        context.IsInTree(block1).IsInTree(block2);

        Task retry = Task.Run(() => context.EnqueuedAgain(block2));
        context.Processed(block2).BecomesNewHead();
        await retry;
    }

    [TestCase(false, false, TestName = "Default_event_driven_suggestion_keeps_inline_processing_when_queue_is_empty")]
    [TestCase(false, true, TestName = "Opted_in_event_driven_suggestion_does_not_block_on_processing")]
    [TestCase(true, false, TestName = "Direct_enqueue_keeps_inline_processing_when_queue_is_empty")]
    [MaxTime(Timeout.MaxTestTime)]
    public async Task Enqueue_path_preserves_expected_processing_scheduling(bool directEnqueue, bool nonBlockingProcessing)
    {
        Block first = _block0;
        using ManualResetEventSlim processing = new(false);
        await using ProcessingTestContext context = new ProcessingTestContext(true, startProcessorOnThreadPool: true)
            .QueueIsEmpty(1)
            .OnBlockProcessing(block =>
            {
                if (block.Hash == first.Hash) processing.Set();
            });

        if (directEnqueue)
            context.Suggested(first, BlockTreeSuggestOptions.None);

        Task? enqueue = null;
        try
        {
            context.Recovered(first);
            enqueue = directEnqueue
                ? context.EnqueueDirectly(first)
                : context.SuggestAsync(first, nonBlockingProcessing
                    ? BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.NonBlockingProcessing
                    : BlockTreeSuggestOptions.ShouldProcess);
            Assert.That(processing.Wait(TimeSpan.FromSeconds(10)), Is.True, "the first block never started processing");
            Task removed = context.WaitUntilRemoved(first);
            if (directEnqueue || !nonBlockingProcessing)
            {
                Assert.That(enqueue.IsCompleted, Is.False, "synchronous processing completed while processing was gated");
            }
            else
            {
                await enqueue.WaitAsync(TimeSpan.FromSeconds(10));
            }
            context.AllowedToProcess(first);
            await enqueue.WaitAsync(TimeSpan.FromSeconds(10));
            await removed.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            context.Recovered(first);
            context.AllowedToProcess(first);
            if (enqueue is not null)
                await enqueue.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestCase(false, TestName = "Default_event_driven_suggestion_restores_producer_thread_state")]
    [TestCase(true, TestName = "Opted_in_event_driven_suggestion_preserves_producer_thread_state")]
    [MaxTime(Timeout.MaxTestTime)]
    public async Task Event_driven_suggestion_preserves_producer_thread_state(bool nonBlockingProcessing)
    {
        Block first = _block0;
        using ManualResetEventSlim processing = new(false);
        await using ProcessingTestContext context = new ProcessingTestContext(true, startProcessorOnThreadPool: true)
            .OnBlockProcessing(block =>
            {
                if (block.Hash == first.Hash) processing.Set();
            });

        Task<ProducerThreadState>? suggestion = null;
        bool recoveryReleased = false;
        try
        {
            context.QueueIsEmpty(1);
            Task<ProducerThreadState> producerSuggestion = context.SuggestAsyncWithProducerState(
                first,
                nonBlockingProcessing
                    ? BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.NonBlockingProcessing
                    : BlockTreeSuggestOptions.ShouldProcess);
            suggestion = producerSuggestion;
            context.Recovered(first);
            recoveryReleased = true;
            Assert.That(processing.Wait(TimeSpan.FromSeconds(10)), Is.True, "the first block never started processing");
            Task removed = context.WaitUntilRemoved(first);
            if (!nonBlockingProcessing) context.AllowedToProcess(first);
            ProducerThreadState state = await producerSuggestion.WaitAsync(TimeSpan.FromSeconds(10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(state.BeforeThreadId, Is.EqualTo(state.AfterThreadId));
                Assert.That(state.BeforePriority, Is.EqualTo(state.AfterPriority));
                Assert.That(state.BeforeIsMainProcessingThread, Is.EqualTo(state.AfterIsMainProcessingThread));
            }

            context.AllowedToProcess(first);
            await removed.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (!recoveryReleased) context.Recovered(first);
            context.AllowedToProcess(first);
            if (suggestion is not null) await suggestion.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Non_blocking_suggestion_remains_async_when_recovery_releases_the_queue()
    {
        Block prior = _block1D2;
        Block recovered = _block2D4;
        Block recoveredBehindIt = _block3D6;
        using ManualResetEventSlim priorProcessing = new(false);
        using ManualResetEventSlim recoveredProcessing = new(false);
        using ManualResetEventSlim laterRecovery = new(false);

        await using ProcessingTestContext context = new ProcessingTestContext(true, startProcessorOnThreadPool: true)
            .OnRecovery(block =>
            {
                if (block.Hash == recoveredBehindIt.Hash) laterRecovery.Set();
            })
            .OnBlockProcessing(block =>
            {
                if (block.Hash == prior.Hash) priorProcessing.Set();
                if (block.Hash == recovered.Hash) recoveredProcessing.Set();
            });

        Task? genesisSuggestion = null;
        Task? priorSuggestion = null;
        try
        {
            context.QueueIsEmpty(1);
            context.Recovered(_block0).AllowedToProcess(_block0);
            genesisSuggestion = context.SuggestAsync(_block0);
            await genesisSuggestion.WaitAsync(TimeSpan.FromSeconds(10));
            await context.WaitUntilRemoved(_block0).WaitAsync(TimeSpan.FromSeconds(10));
            context.AssertGenesis(_block0).QueueIsEmpty(2);

            context.Recovered(prior);
            priorSuggestion = context.SuggestAsync(prior);
            Assert.That(priorProcessing.Wait(TimeSpan.FromSeconds(10)), Is.True, "the prior block never started processing");
            context.Suggested(recovered, BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.NonBlockingProcessing);
            context.Suggested(recoveredBehindIt, BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.NonBlockingProcessing);
            context.CountIs(3);
            Task priorRemoved = context.WaitUntilRemoved(prior);
            context.AllowedToProcess(prior);
            await priorSuggestion.WaitAsync(TimeSpan.FromSeconds(10));
            await priorRemoved.WaitAsync(TimeSpan.FromSeconds(10));

            context.Recovered(recovered);
            Assert.That(recoveredProcessing.Wait(TimeSpan.FromSeconds(10)), Is.True, "the recovered block never started processing");

            // The recovered block is held at the branch processor gate. If it ran inline on the recovery writer,
            // that writer could not reach the block behind it. Reaching the later recovery callback proves the loop
            // continued while processing the first recovered block was still blocked.
            context.Recovered(recoveredBehindIt);
            Assert.That(laterRecovery.Wait(TimeSpan.FromSeconds(10)), Is.True,
                "the recovery writer was blocked by processing the preceding non-blocking suggestion");

            context.AllowedToProcess(recovered);
            await context.WaitUntilRemoved(recovered).WaitAsync(TimeSpan.FromSeconds(10));
            context.AllowedToProcess(recoveredBehindIt);
            await context.WaitUntilRemoved(recoveredBehindIt).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            context.Recovered(_block0);
            context.Recovered(recovered);
            context.Recovered(recoveredBehindIt);
            context.AllowedToProcess(_block0);
            context.AllowedToProcess(prior);
            context.AllowedToProcess(recovered);
            context.AllowedToProcess(recoveredBehindIt);
            if (genesisSuggestion is not null) await genesisSuggestion.WaitAsync(TimeSpan.FromSeconds(10));
            if (priorSuggestion is not null) await priorSuggestion.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>
    /// Shutdown cancels the block in progress through the same deadline token, but it is not a timeout: nothing is
    /// reported for the block.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Shutdown_mid_block_is_not_reported_as_a_processing_timeout()
    {
        using ManualResetEventSlim processing = new(false);
        ProcessingTestContext context = new ProcessingTestContext(true, 1_000, new BlockDeadlineTimeProvider())
            .FullyProcessed(_block0).BecomesGenesis()
            .OnBlockProcessing(block =>
            {
                if (block.Hash == _block1D2.Hash) processing.Set();
            });
        bool reported = false;
        context.OnBlockRemoved((_, args) => reported |= args.BlockHash == _block1D2.Hash);

        context.Suggested(_block1D2).Recovered(_block1D2);
        Assert.That(processing.Wait(TimeSpan.FromSeconds(10)), Is.True, "the block never started processing");
        await context.DisposeAsync();

        Assert.That(reported, Is.False);
    }

    /// <summary>Two blocks with distinct state roots, so the branch builder finds no state for the first and processes both.</summary>
    private (Block First, Block Second) BuildTwoBlockBranch()
    {
        Block first = Build.A.Block.WithNumber(1).WithParent(_block0).WithDifficulty(2).WithStateRoot(TestItem.KeccakA).TestObject;
        Block second = Build.A.Block.WithNumber(2).WithParent(first).WithDifficulty(2).WithStateRoot(TestItem.KeccakB).TestObject;
        return (first, second);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_ignore_lower_difficulty() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_blockB2D4).BecomesNewHead()
            .FullyProcessed(_blockB3D8).BecomesNewHead()
            .FullyProcessedSkipped(_block2D4).IsKeptOnBranch()
            .FullyProcessedSkipped(_block3D6).IsKeptOnBranch();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_ignore_same_difficulty() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_block2D4).BecomesNewHead()
            .FullyProcessedSkipped(_blockB2D4).IsKeptOnBranch();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_process_sequence() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_block2D4).BecomesNewHead()
            .FullyProcessed(_block3D6).BecomesNewHead()
            .FullyProcessed(_block4D8).BecomesNewHead();

    [Test, MaxTime(Timeout.MaxTestTime)]
    [Explicit("Does not work on CI")]
    public void Will_update_metrics_on_processing()
    {
        long metricsBefore = Metrics.LastBlockProcessingTimeInMs;

        When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis();

        long metricsAfter = Metrics.LastBlockProcessingTimeInMs;
        Assert.That(metricsAfter, Is.Not.EqualTo(metricsBefore));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_process_fast_sync_transition() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_block2D4).BecomesNewHead()
            .Suggested(_block3D6.Header)
            .FullyProcessed(_block4D8).BecomesNewHead();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task Can_process_fast_sync()
    {
        BasicTestBlockchain testBlockchain = await BasicTestBlockchain.Create(configurer: builder =>
        {
            // Need the release spec to be fixed
            builder.AddSingleton<IChainHeadInfoProvider, IComponentContext>((ctx) =>
            {
                ISpecProvider specProvider = ctx.Resolve<ISpecProvider>();
                IBlockTree blockTree = ctx.Resolve<IBlockTree>();
                IStateReader stateReader = ctx.Resolve<IStateReader>();
                return new ChainHeadInfoProvider(
                    new FixedForkActivationChainHeadSpecProvider(specProvider, fixedBlock: 10_000_000),
                    blockTree,
                    new ChainHeadReadOnlyStateProvider(blockTree, stateReader), ctx.Resolve<BlockProcessingTracker>()) // Need to use the non  ChainHeadSpecProvider constructor.
                {
                    HasSynced = true
                };
            });
        });
        await testBlockchain.BuildSomeBlocks(5);

        When.ProcessingBlocks
            .FullyProcessed(testBlockchain.BlockTree.FindBlock(0)!).BecomesGenesis()
            .SuggestedWithoutProcessingAndMoveToMain(testBlockchain.BlockTree.FindBlock(1)!)
            .SuggestedWithoutProcessingAndMoveToMain(testBlockchain.BlockTree.FindBlock(2)!)
            .SuggestedWithoutProcessingAndMoveToMain(testBlockchain.BlockTree.FindBlock(3)!)
            .SuggestedWithoutProcessingAndMoveToMain(testBlockchain.BlockTree.FindBlock(4)!)
            .FullyProcessed(testBlockchain.BlockTree.FindBlock(5)!).BecomesNewHead()
            .AssertProcessedBlocks(
                testBlockchain.BlockTree.FindBlock(0)!,
                testBlockchain.BlockTree.FindBlock(1)!,
                testBlockchain.BlockTree.FindBlock(2)!,
                testBlockchain.BlockTree.FindBlock(3)!,
                testBlockchain.BlockTree.FindBlock(4)!,
                testBlockchain.BlockTree.FindBlock(5)!
            );
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_reorganize_just_head_block_twice() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_block2D4).BecomesNewHead()
            .FullyProcessed(_blockC2D100).BecomesNewHead()
            .FullyProcessed(_blockD2D200).BecomesNewHead()
            .FullyProcessed(_blockE2D300).BecomesNewHead();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_reorganize_there_and_back() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_block2D4).BecomesNewHead()
            .FullyProcessed(_block3D6).BecomesNewHead()
            .FullyProcessedSkipped(_blockB2D4).IsKeptOnBranch()
            .FullyProcessed(_blockB3D8).BecomesNewHead()
            .FullyProcessedSkipped(_block4D8).IsKeptOnBranch()
            .FullyProcessed(_block5D10).BecomesNewHead();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_reorganize_to_longer_path() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_blockB2D4).BecomesNewHead()
            .FullyProcessed(_blockB3D8).BecomesNewHead()
            .FullyProcessedSkipped(_block2D4).IsKeptOnBranch()
            .FullyProcessedSkipped(_block3D6).IsKeptOnBranch()
            .FullyProcessedSkipped(_block4D8).IsKeptOnBranch()
            .FullyProcessed(_block5D10).BecomesNewHead();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_reorganize_to_same_length() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_block2D4).BecomesNewHead()
            .FullyProcessed(_block3D6).BecomesNewHead()
            .FullyProcessedSkipped(_blockB2D4).IsKeptOnBranch()
            .FullyProcessed(_blockB3D8).BecomesNewHead();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_reorganize_to_shorter_path() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessed(_block2D4).BecomesNewHead()
            .FullyProcessed(_block3D6).BecomesNewHead()
            .FullyProcessed(_blockC2D100).BecomesNewHead();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_change_branch_on_invalid_block() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .FullyProcessedFail(_block2D4).IsDeletedAsInvalid()
            .FullyProcessed(_blockB2D4).BecomesNewHead();

    [Test(Description = "Covering scenario when we have an invalid block followed by its descendants." +
                        "All the descendant blocks should get discarded and an alternative branch should get selected." +
                        "BRANCH A | BLOCK 2 | INVALID |  DISCARD" +
                        "BRANCH A | BLOCK 3 |   VALID |  DISCARD" +
                        "BRANCH A | BLOCK 4 |   VALID |  DISCARD" +
                        "BRANCH B | BLOCK 2 |   VALID | NEW HEAD"), MaxTime(Timeout.MaxTestTime)]
    public void Can_change_branch_on_invalid_block_when_invalid_branch_is_in_the_queue() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .Suggested(_block1D2)
            .Suggested(_block2D4)
            .Suggested(_block3D6)
            .Suggested(_block4D8)
            .Recovered(_block1D2)
            .Recovered(_block2D4)
            .Recovered(_block3D6)
            .Recovered(_block4D8)
            .Processed(_block1D2).BecomesNewHead()
            .ProcessedFail(_block2D4).IsDeletedAsInvalid()
            .ProcessedSkipped(_block3D6).IsDeletedAsInvalid()
            .ProcessedSkipped(_block4D8).IsDeletedAsInvalid()
            .FullyProcessed(_blockB2D4).BecomesNewHead();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_change_branch_on_invalid_block_when_invalid_branch_is_in_the_queue_and_recovery_queue_max_has_been_reached() =>
        When.ProcessingBlocks
            .AndRecoveryQueueLimitHasBeenReached()
            .FullyProcessed(_block0).BecomesGenesis()
            .Suggested(_block1D2)
            .Suggested(_block2D4)
            .Suggested(_block3D6)
            .Suggested(_block4D8)
            .Recovered(_block1D2)
            .Recovered(_block2D4)
            .Processed(_block1D2).BecomesNewHead()
            .ProcessedFail(_block2D4).IsDeletedAsInvalid()
            .Recovered(_block3D6)
            .Recovered(_block4D8)
            .ProcessedSkipped(_block3D6).IsDeletedAsInvalid()
            .ProcessedSkipped(_block4D8).IsDeletedAsInvalid()
            .FullyProcessed(_blockB2D4).BecomesNewHead();

    // A hash-only BlockRef re-resolved from the DB would lose the non-RLP inclusion list before validation.
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Inclusion_list_survives_recovery_queue_backlog()
    {
        Transaction ilTx = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block ilBlock = Build.A.Block.WithNumber(1).WithNonce(111).WithParent(_block0).WithDifficulty(2)
            .WithInclusionListTransactions([ilTx]).TestObject;

        When.ProcessingBlocks
            .AndRecoveryQueueLimitHasBeenReached()
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(ilBlock).BecomesNewHead()
            .InclusionListPreservedFor(ilBlock);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    [Ignore("Not implemented yet - scenario when from suggested blocks we can see that previously suggested will not be winning")]
    [Todo(Improve.Performance, "We can skip processing losing branches by implementing code to pass this test")]
    public void Never_process_branches_that_are_known_to_lose_in_the_future() =>
        // this can be solved easily by resetting the hash to follow whenever suggesting a block that is not a child of the previously suggested block
        When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .Suggested(_block1D2)
            .Suggested(_block2D4)
            .Suggested(_block3D6)
            .Suggested(_blockB2D4)
            .Suggested(_blockB3D8)
            .Recovered(_block1D2)
            .Recovered(_block2D4)
            .Recovered(_block3D6)
            .Recovered(_blockB2D4)
            .Recovered(_blockB3D8)
            .Processed(_block1D2).BecomesNewHead()
            .ProcessedSkipped(_block2D4).IsKeptOnBranch();

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void IsProcessingBlocks_returns_true_when_processing_blocks() => When.ProcessingBlocks
            .IsProcessingBlocks(true, 1)
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .IsProcessingBlocks(true, 1)
            .FullyProcessed(_block2D4).BecomesNewHead()
            .IsProcessingBlocks(true, 1)
            .FullyProcessed(_block3D6).BecomesNewHead()
            .IsProcessingBlocks(true, 1);

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void IsProcessingBlocks_returns_false_when_max_interval_elapsed() => When.ProcessingBlocks
            .IsProcessingBlocks(true, 1)
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .IsProcessingBlocks(true, 1)
            .FullyProcessed(_block2D4).BecomesNewHead()
            .Sleep(2000)
            .IsProcessingBlocks(false, 1)
            .FullyProcessed(_block3D6).BecomesNewHead()
            .IsProcessingBlocks(true, 1);

    /// <summary>
    /// A block that arrives and fails is not a processed block: a node that fails every block it is given must not
    /// look as if it were processing, however often blocks arrive.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void IsProcessingBlocks_returns_false_when_arriving_blocks_only_fail() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .Sleep(2000)
            .IsProcessingBlocks(false, 1)
            .FullyProcessedFail(_block2D4).IsDeletedAsInvalid()
            .IsProcessingBlocks(false, 1)
            .FullyProcessed(_blockB2D4).BecomesNewHead()
            .IsProcessingBlocks(true, 1);

    /// <summary>
    /// One queue entry can be a whole branch, as in a reorg or catching up. Its blocks count as they complete, so a
    /// branch that takes longer than the interval does not read as a stopped processor.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void IsProcessingBlocks_returns_true_while_blocks_of_a_branch_complete()
    {
        (Block block1, Block block2) = BuildTwoBlockBranch();
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .Sleep(2000)
            .IsProcessingBlocks(false, 1)
            .QueuedAsBranch(block1, block2);

        context.Processed(block1);
        context.IsProcessingBlocks(true, 1);
        context.Processed(block2).BecomesNewHead();
    }

    /// <summary>
    /// The blocks of a branch that fails are not kept as processed, so a retry of the branch runs them again. They do
    /// not count then: a node that only ever fails the last block of its branch must not look as if it were
    /// processing on every retry.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task IsProcessingBlocks_returns_false_while_a_retried_branch_runs_its_first_blocks_again()
    {
        const int timeoutMs = 1_000;
        (Block block1, Block block2) = BuildTwoBlockBranch();
        BlockDeadlineTimeProvider time = new();
        int block1Runs = 0;
        using ManualResetEventSlim ranAgain = new(false);
        await using ProcessingTestContext context = new ProcessingTestContext(true, timeoutMs, time)
            .FullyProcessed(_block0).BecomesGenesis()
            .OnBlockProcessed(block =>
            {
                if (block.Hash != block1.Hash) return;
                // The first run uses up the time of the block after it, so the branch fails without a verdict.
                if (++block1Runs == 1) time.Advance(TimeSpan.FromMilliseconds(timeoutMs * 3 / 2));
                else ranAgain.Set();
            })
            .QueuedAsBranch(block1, block2);

        Task removed = context.WaitUntilRemoved(block2);
        context.Processed(block1);
        await removed.WaitAsync(TimeSpan.FromSeconds(10));
        context.Sleep(2000).IsProcessingBlocks(false, 1).HasFailedSinceLastProcessedBlock(true);

        Task retry = Task.Run(() => context.EnqueuedAgain(block2));
        Assert.That(ranAgain.Wait(10_000), Is.True, "the retry should run the first block of the branch again");
        context.IsProcessingBlocks(false, 1);

        context.Processed(block2).BecomesNewHead().IsProcessingBlocks(true, 1).HasFailedSinceLastProcessedBlock(false);
        await retry;
    }

    /// <summary>
    /// The engine API queues a payload to be processed without moving the head, which a later fork choice does. Such
    /// a block is processed all the same, so it counts without waiting for a new head.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task IsProcessingBlocks_returns_true_when_block_is_processed_without_becoming_head()
    {
        ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .Sleep(2000)
            .IsProcessingBlocks(false, 1)
            .Suggested(_block2D4, BlockTreeSuggestOptions.None);

        Task<BlockVerdict> processed = context.EnqueueForVerdict(_block2D4, ProcessingOptions.DoNotUpdateHead);
        ProcessingTestContext.AfterBlock afterBlock = context.Recovered(_block2D4).Processed(_block2D4);
        BlockVerdict verdict = await processed.WaitAsync(TimeSpan.FromSeconds(10));
        await verdict.Removed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(verdict.Result, Is.EqualTo(ProcessingResult.Success));
        context.IsProcessingBlocks(true, 1);
        afterBlock.IsKeptOnBranch();
    }

    /// <summary>
    /// Time spent paused is not time without a processed block: a processor resumed after a pause longer than the
    /// interval is working through what arrived meanwhile, not stalled.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void IsProcessingBlocks_returns_true_when_processing_is_resumed() => When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .Paused()
            .Sleep(2000)
            .IsProcessingBlocks(true, 1)
            .Suggested(_block2D4)
            .Resumed()
            .IsProcessingBlocks(true, 1)
            .Recovered(_block2D4)
            .Processed(_block2D4).BecomesNewHead();

    /// <summary>
    /// What the health check reads to tell a syncing node that fails every block from one that waits for blocks: the
    /// first failed block sets the time, a skipped block and a further failure leave it where it is, and only a
    /// processed block clears it.
    /// </summary>
    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task First_failure_since_last_processed_block_is_kept_until_a_block_is_processed()
    {
        DateTime start = DateTime.UtcNow;
        await using ProcessingTestContext context = When.ProcessingBlocks
            .FullyProcessed(_block0).BecomesGenesis()
            .FullyProcessed(_block1D2).BecomesNewHead()
            .HasFailedSinceLastProcessedBlock(false)
            .FullyProcessedFail(_block2D4).IsDeletedAsInvalid()
            .HasFailedSinceLastProcessedBlock(true);
        DateTime? firstFailure = context.FirstFailureSinceLastProcessedBlock;
        Assert.That(firstFailure, Is.InRange(start, DateTime.UtcNow));

        BlockVerdict skipped = await context.EnqueueForVerdict(_block1D2).WaitAsync(TimeSpan.FromSeconds(10));
        await skipped.Removed.WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(skipped.Result, Is.EqualTo(ProcessingResult.ProcessingError), "skipped as no better than the head");
            Assert.That(context.FirstFailureSinceLastProcessedBlock, Is.EqualTo(firstFailure), "a skipped block does not move it");
        }

        context.FullyProcessedFail(_blockC2D100).IsDeletedAsInvalid();
        Assert.That(context.FirstFailureSinceLastProcessedBlock, Is.EqualTo(firstFailure), "a further failure does not move it");

        context.FullyProcessed(_blockB2D4).BecomesNewHead()
            .HasFailedSinceLastProcessedBlock(false);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void ProcessorIsNotStarted_returns_false() => When.ProcessorIsNotStarted
            .IsProcessingBlocks(false, 10)
            .Sleep(1000)
            .IsProcessingBlocks(false, 10);

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void QueueCount_returns_correctly() => When.ProcessingBlocks
            .QueueIsEmpty(1)
            .FullyProcessed(_block0)
            .BecomesGenesis()
            .QueueIsEmpty(2)


            .Suggested(_block1D2)
            .Recovered(_block1D2)
            .CountIs(1)

            .Suggested(_block2D4)
            .Suggested(_block3D6)
            .Recovered(_block2D4)
            .Recovered(_block3D6)
            .CountIs(3)

            .Processed(_block1D2)
            .BecomesNewHead()
            .Sleep(10)
            .CountIs(2)
            .ProcessedFail(_block2D4)
            .IsDeletedAsInvalid()
            .ProcessedSkipped(_block3D6)
            .IsDeletedAsInvalid()
            .Sleep(10)
            .CountIs(0)
            .QueueIsEmpty(3);

    [Test]
    [NonParallelizable] // Metrics.TotalDifficulty is static
    public async Task Total_difficulty_metric_is_looked_up_unless_a_zero_difficulty_tip_extends_the_last_one()
    {
        Block powBlock = Build.A.Block.WithNumber(1).WithDifficulty(2).TestObject;
        Block terminalBlock = Build.A.Block.WithParent(powBlock).WithDifficulty(2).TestObject;
        Block firstPosBlock = Build.A.Block.WithParent(terminalBlock).WithDifficulty(0).TestObject;
        Block secondPosBlock = Build.A.Block.WithParent(firstPosBlock).WithDifficulty(0).TestObject;
        Block positiveDifficultyChild = Build.A.Block.WithParent(secondPosBlock).WithDifficulty(3).TestObject;
        Block firstDescendant = Build.A.Block.WithParent(positiveDifficultyChild).WithDifficulty(0).TestObject;
        Block secondDescendant = Build.A.Block.WithParent(firstDescendant).WithDifficulty(0).TestObject;
        Block otherTerminalBlock = Build.A.Block.WithParent(powBlock).WithDifficulty(3).TestObject;
        Block otherPosBlock = Build.A.Block.WithParent(otherTerminalBlock).WithDifficulty(0).TestObject;
        Block unknownPosBlock = Build.A.Block.WithParentHash(TestItem.KeccakA).WithNumber(5).WithDifficulty(0).TestObject;
        Block unknownPosChild = Build.A.Block.WithParent(unknownPosBlock).WithDifficulty(0).TestObject;

        (Block[] Batch, UInt256? TotalDifficulty, bool IsLookedUp)[] steps =
        [
            ([powBlock], 2, true),
            ([terminalBlock, firstPosBlock], 4, true),
            ([secondPosBlock], 4, false),
            ([positiveDifficultyChild], 7, true),
            ([firstDescendant], 7, false),
            ([secondDescendant], 7, false),
            ([otherPosBlock], 5, true),
            ([unknownPosBlock], null, true),
            ([unknownPosChild], 6, true),
        ];

        List<Hash256> lookedUp = [];
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.GetTotalDifficulty(Arg.Any<BlockHeader>()).Returns(call =>
        {
            Hash256 hash = call.Arg<BlockHeader>().Hash!;
            lookedUp.Add(hash);
            return steps.Single(step => step.Batch[^1].Hash == hash).TotalDifficulty;
        });
        blockTree.IsKnownBlock(default, default!).ReturnsForAnyArgs(true);
        IBranchProcessor branchProcessor = Substitute.For<IBranchProcessor>();
        await using BlockchainProcessor processor = new(blockTree, branchProcessor, [], Substitute.For<IStateReader>(), LimboLogs.Instance,
            new BlockchainProcessor.Options(), Substitute.For<IProcessingStats>(), new BlockTreeMutationLock(), new BlockProcessingTracker());

        UInt256 originalTotalDifficulty = Metrics.TotalDifficulty;
        try
        {
            foreach ((Block[] batch, UInt256? totalDifficulty, bool isLookedUp) in steps)
            {
                Block tip = batch[^1];
                branchProcessor.Process(default, default!, default, default!, default).ReturnsForAnyArgs(batch);
                lookedUp.Clear();
                Metrics.TotalDifficulty = 1000; // as another processor in the same process would

                processor.Process(tip, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Metrics.TotalDifficulty, Is.EqualTo(totalDifficulty ?? UInt256.Zero), tip.ToString(Block.Format.Short));
                    Assert.That(lookedUp, Is.EqualTo(isLookedUp ? new[] { tip.Hash! } : []), tip.ToString(Block.Format.Short));
                }
            }
        }
        finally
        {
            Metrics.TotalDifficulty = originalTotalDifficulty;
        }
    }

    [Test]
    public void ProcessingLongRangeFastSync_ProcessOnlyLastBlock() => When.ProcessingBlocks
            .QueueIsEmpty(1)

            .FullyProcessed(_block0).BecomesNewHead()
            .FullyProcessed(_block1D2).BecomesNewHead()

            .Suggested(_block2D4, BlockTreeSuggestOptions.None)
            .Suggested(_block3D6, BlockTreeSuggestOptions.None)
            .Suggested(_block4D8, BlockTreeSuggestOptions.None)
            .StateSyncedTo(_block4D8)

            .FullyProcessed(_block5D10).BecomesNewHead()

            .AssertProcessedBlocks(
                _block0,
                _block1D2,
                _block5D10
            );
}
