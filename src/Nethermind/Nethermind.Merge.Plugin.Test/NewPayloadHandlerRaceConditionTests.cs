// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.Synchronization;
using NSubstitute;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

/// <summary>
/// Tests for race condition handling in NewPayloadHandler event processing
/// </summary>
[TestFixture]
public class NewPayloadHandlerRaceConditionTests : BaseEngineModuleTests
{
    private sealed class TrackingExecutionPayload : ExecutionPayload
    {
        public Action<ParallelUnbalancedWork.WorkerGroup?>? OnDecoding { get; set; }

        public new static TrackingExecutionPayload Create(Block block) => Create<TrackingExecutionPayload>(block);

        public override Result<Block> TryGetBlock()
        {
            OnDecoding?.Invoke(ParallelUnbalancedWork.GetCurrentGroup());
            return base.TryGetBlock();
        }
    }

    private static readonly FieldInfo? QueuedCopiesField =
        typeof(NewPayloadHandler).GetField("_queuedCopies", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? TimeoutField =
        typeof(NewPayloadHandler).GetField("_timeout", BindingFlags.Instance | BindingFlags.NonPublic);

    // The long budget outlasts the answer wait, so a runner stall cannot turn the answer into Syncing,
    // and a handler that waits for the wrong event is still pending when the wait gives up.
    private const int LongRequestBudgetMs = 60_000;
    // Only the request that is meant to give up gets this budget. The handler reads `_timeout` once per request, so
    // the tests switch it around that request, and a stalled runner cannot answer the other requests SYNCING.
    private const int TimedOutRequestBudgetMs = 3_000;
    private static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(30);

    [Test]
    public async Task Sender_recovery_uses_the_payload_worker_group([Values] bool invalidHash)
    {
        using ManualResetEventSlim finishRecovery = new();
        TaskCompletionSource<ParallelUnbalancedWork.WorkerGroup?> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IEthereumEcdsa ecdsa = Substitute.For<IEthereumEcdsa>();
        ecdsa.RecoverAddress(Arg.Any<Signature>(), Arg.Any<ValueHash256>()).Returns(_ =>
        {
            entered.TrySetResult(ParallelUnbalancedWork.GetCurrentGroup());
            if (ParallelUnbalancedWork.GetCurrentGroup()?.Concurrency > 1 && !finishRecovery.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Recovery was not released");
            return TestItem.AddressA;
        });
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEthereumEcdsa>(ecdsa)
            .Build();
        RecoverSignatures recovery = container.Resolve<RecoverSignatures>();
        // A fresh signer, so the process-wide sender cache cannot answer before the gated ecdsa.
        Transaction tx = Build.A.Transaction.SignedAndResolved(Build.A.PrivateKey.TestObject).WithSenderAddress(null).TestObject;
        Block block = Build.A.Block.WithParentHash(TestItem.KeccakC).WithNumber(1)
            .WithDifficulty(0).WithNonce(0).WithTransactions(tx).TestObject;
        block.Header.IsPostMerge = true;
        TrackingExecutionPayload payload = TrackingExecutionPayload.Create(block);
        ParallelUnbalancedWork.WorkerGroup? decodingWorkers = null;
        bool singleProcessor = Nethermind.Core.Cpu.RuntimeInformation.IsSingleProcessor;
        payload.OnDecoding = workers =>
        {
            decodingWorkers = workers;
            // An invalid hash cancels recovery right after decoding, which could otherwise stop it before its first sender.
            if (invalidHash && !singleProcessor) Assert.That(entered.Task.Wait(TimeSpan.FromSeconds(10)), Is.True, "Recovery did not start before decoding finished");
        };
        Transaction[] transactions = payload.TryGetTransactions().Data!;
        if (invalidHash) payload.BlockHash = TestItem.KeccakB;
        NewPayloadHandler handler = CreateHandler(block, AddBlockResult.AlreadyKnown,
            wasProcessed: true, validateSuggestedBlock: true, senderRecovery: recovery,
            specProvider: container.Resolve<ISpecProvider>());
        ISenderRecoveryProgress? progress = null;
        try
        {
            ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(payload);
            progress = recovery.GetInFlight(transactions);
            ParallelUnbalancedWork.WorkerGroup? observed = singleProcessor
                ? null : await entered.Task.WaitAsync(AnswerWait);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(decodingWorkers, Is.Not.Null);
                Assert.That(observed, singleProcessor ? Is.Null : Is.SameAs(decodingWorkers));
                Assert.That(entered.Task.IsCompleted, Is.EqualTo(!singleProcessor));
                Assert.That(result.Data.Status, Is.EqualTo(invalidHash ? PayloadStatus.Invalid : PayloadStatus.Valid));
                Assert.That(progress, singleProcessor ? Is.Null : Is.Not.Null);
            }
        }
        finally
        {
            finishRecovery.Set();
            progress ??= recovery.GetInFlight(transactions);
            if (progress is not null)
                Assert.That(progress.WaitForCompletion(10_000), Is.True);
        }
    }

    /// <summary>
    /// The Received line is written once per payload, after the block is handed to the processing queue and before
    /// the verdict.
    /// </summary>
    [Test]
    public async Task Received_line_is_written_once_on_the_normal_path()
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        int receivedBeforeHandOff = -1;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            // The suggest is the request's last step on its own thread before the hand-off.
            configure: (blockTree, stateReader) => blockTree.SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(_ =>
                {
                    receivedBeforeHandOff = logger.ReceivedCount;
                    return ValueTask.FromResult(AddBlockResult.Added);
                }),
            logManager: new OneLoggerLogManager(new ILogger(logger)));

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        HeldVerdict copy = await verdicts.Queued(1).WaitAsync(AnswerWait);
        // The line must not wait for the verdict, which lands only once it is written.
        await logger.FirstReceived.WaitAsync(AnswerWait);
        copy.Executed();
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(receivedBeforeHandOff, Is.EqualTo(0));
            Assert.That(logger.ReceivedCount, Is.EqualTo(1));
        }
    }

    /// <summary>
    /// A request that ends before the hand-off still writes its Received line, once: on an invalid hash, or when the
    /// block validator turns the block down.
    /// </summary>
    [Test]
    public async Task Received_line_is_written_once_when_the_request_ends_before_the_hand_off([Values] bool invalidHash)
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: invalidHash,
            processingQueue: processingQueue,
            logManager: new OneLoggerLogManager(new ILogger(logger)));
        ExecutionPayload payload = ExecutionPayload.Create(block);
        if (invalidHash) payload.BlockHash = TestItem.KeccakB;

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(payload).WaitAsync(AnswerWait);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(logger.ReceivedCount, Is.EqualTo(1));
        }
        await processingQueue.DidNotReceive().EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// A block that cannot be executed yet, because its parent has no state, and that the block validator turns down
    /// is INVALID whether or not the validator gave a reason; the reason is optional in the Engine API.
    /// </summary>
    [TestCase(null)]
    [TestCase("")]
    [TestCase("invalid")]
    public async Task Unexecutable_block_turned_down_by_the_validator_is_invalid_with_or_without_a_reason(string? error)
    {
        Block block = PostMergeBlock();
        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: false,
            configure: (_, stateReader) => stateReader.HasStateForBlock(Arg.Is<BlockHeader>(h => h != null && h.Hash == block.ParentHash)).Returns(false),
            suggestedBlockError: error);

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block)).WaitAsync(AnswerWait);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(result.Data.LatestValidHash, Is.Null);
            Assert.That(result.Data.ValidationError, Is.EqualTo(error));
        }
    }

    /// <summary>
    /// A request that has to wait before the hand-off writes its Received line as the wait starts, not once it is
    /// over, so a wait on our side does not read like a late payload; here, for a parent still committing.
    /// </summary>
    [Test]
    public async Task Received_line_is_written_once_while_the_request_waits_for_a_parent_still_committing()
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        bool parentCommitted = false;
        TaskCompletionSource parentWaitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource parentRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilExecutedCopyRemovedAsync(block.ParentHash!).Returns(_ =>
        {
            parentWaitRequested.TrySetResult();
            return new ValueTask(parentRemoved.Task);
        });
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            parentProcessedNow: () => parentCommitted,
            logManager: new OneLoggerLogManager(new ILogger(logger)));

        await AssertReceivedWrittenWhileHeld(
            handler.HandleAsync(ExecutionPayload.Create(block)), logger,
            reachedWait: parentWaitRequested.Task, waitsFor: "the parent",
            release: async () =>
            {
                parentCommitted = true;
                parentRemoved.SetResult();
                (await verdicts.Queued(1).WaitAsync(AnswerWait)).Executed();
            });
    }

    [Test]
    public async Task Received_line_is_written_once_while_the_request_waits_for_an_earlier_copy()
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        bool committed = false;
        TaskCompletionSource waitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(firstCopyRemoved.Task);
        });

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            wasProcessedNow: () => committed,
            logManager: new OneLoggerLogManager(new ILogger(logger)));

        await AssertReceivedWrittenWhileHeld(
            handler.HandleAsync(ExecutionPayload.Create(block)), logger,
            reachedWait: waitRequested.Task, waitsFor: "the first copy",
            release: () =>
            {
                committed = true;
                firstCopyRemoved.SetResult();
                return Task.CompletedTask;
            });
        await processingQueue.DidNotReceive().EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    [Test]
    public async Task Received_line_is_written_once_while_the_suggest_is_pending()
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        TaskCompletionSource<AddBlockResult> suggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource suggestRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            configure: (blockTree, _) => blockTree
                .SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(_ =>
                {
                    suggestRequested.TrySetResult();
                    return new ValueTask<AddBlockResult>(suggest.Task);
                }),
            logManager: new OneLoggerLogManager(new ILogger(logger)));

        await AssertReceivedWrittenWhileHeld(
            handler.HandleAsync(ExecutionPayload.Create(block)), logger,
            reachedWait: suggestRequested.Task, waitsFor: "the suggest",
            release: async () =>
            {
                suggest.SetResult(AddBlockResult.Added);
                (await verdicts.Queued(1).WaitAsync(AnswerWait)).Executed();
            });
    }

    /// <summary>A canonical payload behind the head whose re-executed copy is still committing.</summary>
    [Test]
    public async Task Received_line_is_written_once_while_a_canonical_payload_waits_for_its_executed_copy()
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        bool committed = false;
        TaskCompletionSource waitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource executedCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilExecutedCopyRemovedAsync(block.Hash!).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(executedCopyRemoved.Task);
        });

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: true,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            configure: (blockTree, stateReader) =>
            {
                blockTree.Head.Returns(block);
                blockTree.IsMainChain(Arg.Any<BlockHeader>()).Returns(true);
                stateReader.HasStateForBlock(Arg.Is<BlockHeader>(h => h != null && h.Hash == block.Hash)).Returns(_ => committed);
            },
            logManager: new OneLoggerLogManager(new ILogger(logger)));

        await AssertReceivedWrittenWhileHeld(
            handler.HandleAsync(ExecutionPayload.Create(block)), logger,
            reachedWait: waitRequested.Task, waitsFor: "the commit",
            release: () =>
            {
                committed = true;
                executedCopyRemoved.SetResult();
                return Task.CompletedTask;
            });
        await processingQueue.DidNotReceive().EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    [Test]
    public async Task Received_line_is_written_once_while_a_known_invalid_payload_waits_for_its_ancestor()
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        TaskCompletionSource waitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource ancestorRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.ParentHash!, false).Returns(_ => new ValueTask(ancestorRemoved.Task));
        processingQueue.WaitUntilExecutedCopyRemovedAsync(block.ParentHash!).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(ancestorRemoved.Task);
        });
        IInvalidChainTracker invalidChainTracker = Substitute.For<IInvalidChainTracker>();
        invalidChainTracker.IsOnKnownInvalidChain(block.Hash!, out Arg.Any<Hash256?>()).Returns(call =>
        {
            call[1] = block.ParentHash;
            return true;
        });
        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            logManager: new OneLoggerLogManager(new ILogger(logger)),
            invalidChainTracker: invalidChainTracker);

        await AssertReceivedWrittenWhileHeld(
            handler.HandleAsync(ExecutionPayload.Create(block)), logger,
            reachedWait: waitRequested.Task, waitsFor: "the last valid ancestor",
            release: () =>
            {
                ancestorRemoved.SetResult();
                return Task.CompletedTask;
            },
            expectedStatus: PayloadStatus.Invalid);
        await processingQueue.DidNotReceive().EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// Drives a request held at a wait before the hand-off: once it has reached the wait, its Received line must be
    /// written while it is still held there; <paramref name="release"/> then lets it go on, and it must end with
    /// <paramref name="expectedStatus"/> and that one line and no other.
    /// </summary>
    private static async Task AssertReceivedWrittenWhileHeld(
        Task<ResultWrapper<PayloadStatusV1>> request,
        ReceivedLineLogger logger,
        Task reachedWait,
        string waitsFor,
        Func<Task> release,
        string expectedStatus = PayloadStatus.Valid)
    {
        // Awaited first, so the checks below see the request on the wait rather than at an earlier step.
        await reachedWait.WaitAsync(AnswerWait);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await Task.WhenAny(logger.FirstReceived, Task.Delay(AnswerWait)), Is.SameAs(logger.FirstReceived),
            $"no Received line while the request waits for {waitsFor}");
#pragma warning restore NUnit2045
        Assert.That(request.IsCompleted, Is.False, $"the line is written while the request still waits for {waitsFor}");

        await release();
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(expectedStatus));
            Assert.That(logger.ReceivedCount, Is.EqualTo(1), "exactly one Received line for the request");
        }
    }

    [Test]
    public async Task Canonical_payload_far_behind_head_does_not_walk_the_full_ancestry()
    {
        Block block = PostMergeBlock();
        int parentLookups = 0;
        NewPayloadHandler handler = CreateHandler(
            block, AddBlockResult.AlreadyKnown, wasProcessed: false, validateSuggestedBlock: true,
            configure: (blockTree, stateReader) =>
            {
                BlockHeader head = Build.A.BlockHeader.WithNumber(1000).WithParentHash(TestItem.KeccakC).TestObject;
                blockTree.Head.Returns(Build.A.Block.WithHeader(head).TestObject);
                blockTree.IsMainChain(Arg.Any<BlockHeader>()).Returns(true);
                stateReader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(true);
                blockTree.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
                    .Returns(call =>
                    {
                        ulong? number = call.ArgAt<ulong?>(2);
                        if (number is null)
                        {
                            return Build.A.BlockHeader.WithHash(block.ParentHash!).WithNumber(0).WithDifficulty(UInt256.Zero).TestObject;
                        }

                        Interlocked.Increment(ref parentLookups);
                        return Build.A.BlockHeader.WithNumber(number.Value).WithParentHash(TestItem.KeccakC).TestObject;
                    });
            });

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(parentLookups, Is.Zero, "an archive node may retain state thousands of blocks behind head");
        }
    }

    [Test]
    public async Task NewPayloadV1_RaceCondition_EventHandling_Should_Not_Throw_When_Multiple_Completions()
    {
        // This test simulates the race condition that was fixed:
        // Multiple threads trying to complete the same TaskCompletionSource
        // and unsubscribe the same event handler multiple times

        using MergeTestBlockchain chain = await CreateBlockchain();

        // Create a block to process that will trigger the event handling mechanism
        Block block = Build.A.Block
            .WithNumber(1)
            .WithParent(chain.BlockTree.Head!)
            .WithDifficulty(0)
            .WithNonce(0)
            .WithExtraData(new byte[32])
            .TestObject;

        block.Header.IsPostMerge = true;

        ExecutionPayload payload = ExecutionPayload.Create(block);

        // Create multiple concurrent calls to simulate race condition
        List<Task<ResultWrapper<PayloadStatusV1>>> tasks = [];
        const int concurrentCalls = 10;

        for (int i = 0; i < concurrentCalls; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    // Each task tries to process the same payload concurrently through the RPC module
                    return await chain.EngineRpcModule.engine_newPayloadV1(payload);
                }
                catch (Exception ex)
                {
                    // Before the fix, this would throw exceptions like:
                    // - InvalidOperationException from TaskCompletionSource.SetResult when already completed
                    // - InvalidOperationException from TaskCompletionSource.SetException when already completed
                    // - Potential ObjectDisposedException from event handler cleanup issues
                    TestContext.Out.WriteLine($"Exception caught: {ex.GetType().Name}: {ex.Message}");
                    throw;
                }
            }));
        }

        // Wait for all tasks to complete
        // Before the fix, some tasks would throw exceptions due to race conditions
        // After the fix, all tasks should complete without throwing
        ResultWrapper<PayloadStatusV1>[] results = await Task.WhenAll(tasks);

        // All tasks should complete successfully without throwing exceptions
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Length, Is.EqualTo(concurrentCalls));
            Assert.That(Array.TrueForAll(results, static r => r is not null), Is.True);
        }

        // The results should be consistent (all should have the same status)
        ResultWrapper<PayloadStatusV1> firstResult = results[0];
        Assert.That(Array.TrueForAll(results, r => r.Data.Status == firstResult.Data.Status), Is.True);
    }

    [Test]
    public async Task ValidateBlockAndProcess_answers_invalid_without_queueing_when_block_tree_rejects_the_block()
    {
        Block block = Build.A.Block
            .WithParentHash(TestItem.KeccakB)
            .WithNumber(1)
            .WithDifficulty(0)
            .WithNonce(0)
            .TestObject;
        block.Header.IsPostMerge = true;

        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.InvalidBlock,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue);

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block));

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
        await processingQueue.DidNotReceive().EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    [Test]
    public async Task ValidateBlockAndProcess_answers_syncing_when_the_verdict_does_not_arrive_in_time()
    {
        Block block = PostMergeBlock();

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            timeoutMs: 100);

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block));

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
    }

    [Test]
    public async Task Sync_validation_uses_the_payload_worker_group([Values] bool orphan)
    {
        Block block = PostMergeBlock();
        ParallelUnbalancedWork.WorkerGroup? validationWorkers = null;
        NewPayloadHandler handler = CreateHandler(block, AddBlockResult.Added, wasProcessed: false,
            validateSuggestedBlock: false, timeoutMs: LongRequestBudgetMs,
            configure: (tree, state) =>
            {
                if (orphan)
                    tree.FindHeader(block.ParentHash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns((BlockHeader?)null);
                else
                    state.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(false);
            },
            onValidation: workers => validationWorkers = workers);

        TrackingExecutionPayload payload = TrackingExecutionPayload.Create(block);
        ParallelUnbalancedWork.WorkerGroup? decodingWorkers = null;
        payload.OnDecoding = workers => decodingWorkers = workers;
        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(payload);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(validationWorkers, Is.Not.Null.And.SameAs(decodingWorkers));
        }
    }

    /// <summary>
    /// The verdict is final once the block is executed and validated; the commit and the chain update that follow
    /// do not change it, so newPayload answers on the copy's verdict and does not wait for the copy to leave the queue.
    /// </summary>
    /// <remarks>
    /// No wall-clock limit: a stalled runner must not fail a request that was answered correctly. The budget is
    /// long enough that only the verdict can answer the request, and a handler that waited for the removal would
    /// leave it pending, so the bounded wait for the answer fails it.
    /// </remarks>
    [Test]
    public async Task ValidateBlockAndProcess_answers_on_the_verdict_without_waiting_for_removal()
    {
        Block block = PostMergeBlock();
        ParallelUnbalancedWork.WorkerGroup? validationWorkers = null;

        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            onValidation: workers => validationWorkers = workers);

        TrackingExecutionPayload payload = TrackingExecutionPayload.Create(block);
        ParallelUnbalancedWork.WorkerGroup? decodingWorkers = null;
        payload.OnDecoding = workers => decodingWorkers = workers;
        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(payload);
        HeldVerdict copy = await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10));
        // The verdict lands; the removal never does, as if the commit were still running.
        copy.Executed();
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(copy.Workers, Is.Not.Null.And.SameAs(decodingWorkers));
            Assert.That(validationWorkers, Is.SameAs(decodingWorkers));
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        }
    }

    /// <summary>A failed block is invalid, while a skipped one has not been judged and so is answered SYNCING.</summary>
    [TestCase(ProcessingResult.ProcessingError, PayloadStatus.Invalid)]
    [TestCase(ProcessingResult.Skipped, PayloadStatus.Syncing)]
    public async Task ValidateBlockAndProcess_answers_a_copy_removed_without_execution(ProcessingResult removal, string expectedStatus)
    {
        Block block = PostMergeBlock();
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        HeldVerdicts verdicts = new(processingQueue);
        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        (await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10))).Removed(removal);

        Assert.That((await request.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(expectedStatus));
    }

    [Test]
    public async Task ValidateBlockAndProcess_times_out_while_queue_admission_is_blocked_and_keeps_the_copy_for_a_resend()
    {
        Block block = PostMergeBlock();
        using ManualResetEventSlim finishAdmission = new();
        TaskCompletionSource admissionEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HeldVerdict copy = new(null);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>()).Returns(_ =>
        {
            admissionEntered.TrySetResult();
            if (!finishAdmission.Wait(TimeSpan.FromSeconds(45))) throw new TimeoutException("Queue admission was not released");
            return copy.Verdict;
        });
        int suggests = 0;
        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: TimedOutRequestBudgetMs,
            configure: (blockTree, _) => blockTree
                .SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(_ => ValueTask.FromResult(Interlocked.Increment(ref suggests) == 1
                    ? AddBlockResult.Added : AddBlockResult.AlreadyKnown)));

        Task<ResultWrapper<PayloadStatusV1>> request = Task.Run(() => handler.HandleAsync(ExecutionPayload.Create(block)));
        try
        {
            await admissionEntered.Task.WaitAsync(AnswerWait);
            ResultWrapper<PayloadStatusV1> timedOut = await request.WaitAsync(AnswerWait);
            Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the request budget includes queue admission");
            TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(LongRequestBudgetMs));

            Task<ResultWrapper<PayloadStatusV1>> resent = handler.HandleAsync(ExecutionPayload.Create(block));
            Task removed = WaitForEarlierCopies(handler, block.Hash!);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(resent.IsCompleted, Is.False, "the resend waits for the first copy's verdict");
                Assert.That(removed.IsCompleted, Is.False, "the copy remains tracked while admission is pending");
            }

            finishAdmission.Set();
            copy.Executed();
            ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
                Assert.That(removed.IsCompleted, Is.False, "the copy remains tracked after its verdict until removal");
            }
            copy.Removed();
            await removed.WaitAsync(AnswerWait);
            await processingQueue.Received(1).EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
        }
        finally
        {
            finishAdmission.Set();
            copy.Removed();
            await request.WaitAsync(AnswerWait);
        }
    }

    /// <summary>
    /// A queue that cannot take the block fails its verdict, and the request fails with it at once instead of waiting
    /// out its budget while holding the engine API's lock.
    /// </summary>
    [Test]
    public void HandleAsync_fails_at_once_when_the_block_cannot_be_enqueued()
    {
        Block block = PostMergeBlock();

        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ => Task.FromException<BlockVerdict>(new InvalidOperationException("queue refused the block")));

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        Assert.That(async () => await handler.HandleAsync(ExecutionPayload.Create(block)).WaitAsync(AnswerWait),
            Throws.InstanceOf<InvalidOperationException>().With.Message.EqualTo("queue refused the block"),
            "the failure reaches the request well inside its budget");
    }

    /// <summary>
    /// A payload sent again while its first copy is between verdict and commit is known to the tree but not yet
    /// marked processed. Queued again it would be executed a second time, so the handler waits for the first copy
    /// instead of enqueueing.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_waits_for_a_known_copy_still_in_the_queue_instead_of_enqueueing_again()
    {
        Block block = PostMergeBlock();

        // The first copy is between verdict and commit: the tree knows the block but has not marked it processed.
        bool committed = false;
        TaskCompletionSource waitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(firstCopyRemoved.Task);
        });

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            wasProcessedNow: () => committed);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        // Awaited first, so the assertion means the request is on the wait rather than parked at an earlier await.
        await waitRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(request.IsCompleted, Is.False, "the request must wait for the first copy rather than answer");

        committed = true;
        firstCopyRemoved.SetResult();
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid), "once the first copy is committed the tree's answer is the block's");
        await processingQueue.DidNotReceive().EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// A re-sent payload waits for a copy it did not queue, here sync's, to leave the queue. When that copy did not
    /// commit the block, the request queues a copy of its own and answers on that copy's verdict.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_queues_its_own_copy_once_another_leaves_without_committing()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource waitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource otherCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(otherCopyRemoved.Task);
        });
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        // Awaited first, so the assertion below means the request is on the wait, not at an earlier await.
        await waitRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(request.IsCompleted, Is.False, "the request waits for the other copy to leave");
        otherCopyRemoved.SetResult();

        HeldVerdict copy = await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(request.IsCompleted, Is.False, "the request must wait for its own copy's verdict");
        copy.Executed();
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid), "the answer is the request's own copy's verdict");
        await processingQueue.Received(1).EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// The first copy is marked processed part way through its removal, so a re-submission can find the flag set while
    /// the copy is still in flight. A re-submission with an inclusion list of its own waits for the copy to be gone and
    /// then judges its own list.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_waits_for_a_processed_first_copy_still_in_flight_before_judging_a_new_inclusion_list()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource waitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(firstCopyRemoved.Task);
        });
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: true,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        ExecutionPayloadV3 payload = ExecutionPayloadV3.Create(block);
        payload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];
        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(payload);
        // Awaited first, so the assertion below means the request is on the wait, not at an earlier await.
        await waitRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(request.IsCompleted, Is.False, "the request waits for the first copy to be gone");
        firstCopyRemoved.SetResult();

        (await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10))).Executed(ProcessingResult.InclusionListUnsatisfied);
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    /// <summary>
    /// A payload re-sent with the same inclusion list after its request timed out takes the verdict of the copy that
    /// request queued while that copy has none yet, rather than queue another. Once the copy has had its verdict, the
    /// re-submission waits for it to leave and is judged on a copy of its own.
    /// </summary>
    /// <remarks>
    /// The re-submission's Received line is written as it starts to wait, on the copy's verdict or on its removal, so
    /// the test acts on the first copy only once the re-submission has looked for it.
    /// </remarks>
    [Test]
    public async Task ValidateBlockAndProcess_takes_the_verdict_of_a_same_list_copy_only_while_it_has_none([Values] bool firstCopyAnswered)
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        int suggests = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: TimedOutRequestBudgetMs,
            configure: (blockTree, _) => blockTree
                .SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(_ => ValueTask.FromResult(Interlocked.Increment(ref suggests) == 1 ? AddBlockResult.Added : AddBlockResult.AlreadyKnown)),
            logManager: new OneLoggerLogManager(new ILogger(logger)));

        ExecutionPayloadV3 payload = ExecutionPayloadV3.Create(block);
        payload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];

        ResultWrapper<PayloadStatusV1> timedOut = await handler.HandleAsync(payload).WaitAsync(AnswerWait);
        Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the first request gives up while its copy waits for a verdict");
        TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(LongRequestBudgetMs));
        HeldVerdict first = await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10));
        if (firstCopyAnswered)
        {
            first.Executed();
            // Enqueue runs via Task.Run, so the tracked verdict task completes asynchronously after first.Executed().
            await GetQueuedCopyVerdict(handler, block.Hash!).WaitAsync(AnswerWait);
        }

        Task<ResultWrapper<PayloadStatusV1>> resent = handler.HandleAsync(payload);
        await logger.Received(2).WaitAsync(AnswerWait);
        if (firstCopyAnswered)
        {
            first.Removed();
            (await verdicts.Queued(2).WaitAsync(TimeSpan.FromSeconds(10))).Executed(ProcessingResult.InclusionListUnsatisfied);
        }
        else
        {
            first.Executed(ProcessingResult.InclusionListUnsatisfied);
        }

        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied));
        await processingQueue.Received(firstCopyAnswered ? 2 : 1).EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    [Test]
    public async Task ValidateBlockAndProcess_waits_for_a_copy_with_another_inclusion_list_whose_request_timed_out_in_suggest()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource<AddBlockResult> timedOutSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AddBlockResult> resentSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resentReachedTheWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int suggests = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ =>
        {
            resentReachedTheWait.TrySetResult();
            return ValueTask.CompletedTask;
        });
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: TimedOutRequestBudgetMs,
            configure: (blockTree, _) => blockTree
                .SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(_ => new ValueTask<AddBlockResult>((Interlocked.Increment(ref suggests) == 1 ? timedOutSuggest : resentSuggest).Task)));

        ExecutionPayloadV3 timedOutPayload = ExecutionPayloadV3.Create(block);
        timedOutPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];
        ExecutionPayloadV3 resentPayload = ExecutionPayloadV3.Create(block);
        resentPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyC).TestObject)];

        ResultWrapper<PayloadStatusV1> timedOut = await handler.HandleAsync(timedOutPayload).WaitAsync(AnswerWait);
        Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the first request gives up while its suggest is still pending");
        TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(LongRequestBudgetMs));

        Task<ResultWrapper<PayloadStatusV1>> resent = handler.HandleAsync(resentPayload);
        resentSuggest.SetResult(AddBlockResult.AlreadyKnown);

        try
        {
            await resentReachedTheWait.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(WaitForEarlierCopies(handler, block.Hash!).IsCompleted, Is.False, "the re-submission must wait for the copy the timed-out request is still to queue");
        }
        finally
        {
            timedOutSuggest.TrySetResult(AddBlockResult.Added);
        }

        // That copy's verdict is not the re-submission's: it waits for the copy to leave and queues its own.
        (await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10))).Removed();
        (await verdicts.Queued(2).WaitAsync(TimeSpan.FromSeconds(10))).Executed(ProcessingResult.InclusionListUnsatisfied);
        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    [Test]
    public async Task ValidateBlockAndProcess_keeps_waiting_for_a_queued_copy_when_a_request_with_another_inclusion_list_times_out_in_suggest()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource<AddBlockResult> timedOutSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resentReachedTheWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int suggests = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ =>
        {
            resentReachedTheWait.TrySetResult();
            return ValueTask.CompletedTask;
        });
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            configure: (blockTree, _) => blockTree
                .SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(_ => Interlocked.Increment(ref suggests) switch
                {
                    1 => ValueTask.FromResult(AddBlockResult.Added),
                    2 => new ValueTask<AddBlockResult>(timedOutSuggest.Task),
                    _ => ValueTask.FromResult(AddBlockResult.AlreadyKnown)
                }));

        ExecutionPayloadV3 queuedPayload = ExecutionPayloadV3.Create(block);
        queuedPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];
        ExecutionPayloadV3 timedOutPayload = ExecutionPayloadV3.Create(block);
        timedOutPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyC).TestObject)];
        ExecutionPayloadV3 resentPayload = ExecutionPayloadV3.Create(block);
        resentPayload.InclusionListTransactions = timedOutPayload.InclusionListTransactions;

        Task<ResultWrapper<PayloadStatusV1>> queuedRequest = handler.HandleAsync(queuedPayload);
        HeldVerdict queuedCopy = await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10));
        queuedCopy.Executed();
        Assert.That((await queuedRequest.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(TimedOutRequestBudgetMs));
        ResultWrapper<PayloadStatusV1> timedOut = await handler.HandleAsync(timedOutPayload).WaitAsync(AnswerWait);
        Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the second request gives up while its suggest is still pending");
        TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(LongRequestBudgetMs));

        Task<ResultWrapper<PayloadStatusV1>> resent = handler.HandleAsync(resentPayload);

        try
        {
            await resentReachedTheWait.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(WaitForEarlierCopies(handler, block.Hash!).IsCompleted, Is.False, "a different-list wait must remain pending until the queued copy leaves");
        }
        finally
        {
            timedOutSuggest.TrySetResult(AddBlockResult.AlreadyKnown);
            queuedCopy.Removed();
        }

        (await verdicts.Queued(2).WaitAsync(TimeSpan.FromSeconds(10))).Executed(ProcessingResult.InclusionListUnsatisfied);
        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    [Test]
    public async Task ValidateBlockAndProcess_does_not_share_the_verdict_of_a_sync_copy_queued_while_a_same_list_suggest_is_still_pending()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource<AddBlockResult> timedOutSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource syncCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resentReachedTheWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int suggests = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ =>
        {
            resentReachedTheWait.TrySetResult();
            return new ValueTask(syncCopyRemoved.Task);
        });
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: TimedOutRequestBudgetMs,
            configure: (blockTree, _) => blockTree
                .SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(_ => Interlocked.Increment(ref suggests) == 1
                    ? new ValueTask<AddBlockResult>(timedOutSuggest.Task)
                    : ValueTask.FromResult(AddBlockResult.AlreadyKnown)));

        ExecutionPayloadV3 timedOutPayload = ExecutionPayloadV3.Create(block);
        timedOutPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];
        ExecutionPayloadV3 resentPayload = ExecutionPayloadV3.Create(block);
        resentPayload.InclusionListTransactions = timedOutPayload.InclusionListTransactions;

        ResultWrapper<PayloadStatusV1> timedOut = await handler.HandleAsync(timedOutPayload).WaitAsync(AnswerWait);
        Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the first request gives up while its suggest is still pending");
        TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(LongRequestBudgetMs));

        Task<ResultWrapper<PayloadStatusV1>> resent = handler.HandleAsync(resentPayload);

        try
        {
            await resentReachedTheWait.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(resent.IsCompleted, Is.False, "the copy in the queue is sync's and carries no list, so the re-submission must wait for it to leave");
        }
        finally
        {
            timedOutSuggest.TrySetResult(AddBlockResult.AlreadyKnown);
            syncCopyRemoved.TrySetResult();
        }

        (await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10))).Executed(ProcessingResult.InclusionListUnsatisfied);
        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    [Test]
    public async Task ValidateBlockAndProcess_keeps_the_entry_of_a_queued_copy_when_a_suggest_that_timed_out_adds_the_block()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource<AddBlockResult> timedOutSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int suggests = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            configure: (blockTree, _) => blockTree
                .SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(_ => Interlocked.Increment(ref suggests) == 1
                    ? ValueTask.FromResult(AddBlockResult.Added)
                    : new ValueTask<AddBlockResult>(timedOutSuggest.Task)));

        ExecutionPayloadV3 queuedPayload = ExecutionPayloadV3.Create(block);
        queuedPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];
        ExecutionPayloadV3 timedOutPayload = ExecutionPayloadV3.Create(block);
        timedOutPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyC).TestObject)];

        HeldVerdict? queuedCopy = null;
        try
        {
            Task<ResultWrapper<PayloadStatusV1>> queuedRequest = handler.HandleAsync(queuedPayload);
            queuedCopy = await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10));
            queuedCopy.Executed();
            Assert.That((await queuedRequest.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
            object[] queuedCopies = GetQueuedCopies(handler, block.Hash!);
            Assert.That(queuedCopies, Has.Length.EqualTo(1), "the copy still in the queue keeps its entry");
            object trackedCopy = queuedCopies[0];

            TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(TimedOutRequestBudgetMs));
            ResultWrapper<PayloadStatusV1> timedOut = await handler.HandleAsync(timedOutPayload).WaitAsync(AnswerWait);
            Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the second request gives up while its suggest is still pending");

            timedOutSuggest.SetResult(AddBlockResult.Added);
            await verdicts.Queued(2).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(GetQueuedCopies(handler, block.Hash!), Has.Member(trackedCopy), "the copy queued first must keep its entry while it is still queued");
        }
        finally
        {
            timedOutSuggest.TrySetResult(AddBlockResult.AlreadyKnown);
            queuedCopy?.Removed();
        }
    }

    /// <summary>
    /// The verdict is given before the block is committed, so the commit can still fail. The answer must not stay
    /// cached then: a block that never committed has to be processed again when the consensus client re-sends it, not
    /// answered VALID from the cache while every forkchoice update says SYNCING. A block another copy committed keeps
    /// its answer: it is in the chain, and the next payload for it is entitled to be answered from what was established.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_drops_the_cached_verdict_of_a_copy_that_fails_to_commit_unless_the_block_is_committed([Values] bool committedByAnotherCopy)
    {
        Block block = PostMergeBlock();

        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: committedByAnotherCopy,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        // The verdict, and then a commit that throws, both before the request takes the verdict and caches it.
        (await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10))).ExecutedThenRemoved(ProcessingResult.Exception);
        Assert.That((await request.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        Task<ResultWrapper<PayloadStatusV1>> again = handler.HandleAsync(ExecutionPayload.Create(block));
        if (!committedByAnotherCopy) (await verdicts.Queued(2).WaitAsync(TimeSpan.FromSeconds(10))).Executed();

        Assert.That((await again.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await processingQueue.Received(committedByAnotherCopy ? 1 : 2).EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// A payload whose parent was answered VALID a moment ago finds the parent not yet marked processed. It must wait
    /// for the parent to leave the queue rather than be inserted for beacon sync and answered SYNCING.
    /// </summary>
    [Test]
    public async Task HandleAsync_waits_for_a_parent_still_committing_instead_of_answering_syncing()
    {
        Block block = PostMergeBlock();

        bool parentCommitted = false;
        TaskCompletionSource parentWaitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource parentRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilExecutedCopyRemovedAsync(block.ParentHash!).Returns(_ =>
        {
            parentWaitRequested.TrySetResult();
            return new ValueTask(parentRemoved.Task);
        });
        HeldVerdicts verdicts = new(processingQueue);

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            parentProcessedNow: () => parentCommitted);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));

        await parentWaitRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(request.IsCompleted, Is.False, "the request waits for the parent rather than answer from its stale flag");
        await processingQueue.DidNotReceive().EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());

        parentCommitted = true;
        parentRemoved.SetResult();
        (await verdicts.Queued(1).WaitAsync(TimeSpan.FromSeconds(10))).Executed();
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    [Test]
    public async Task ValidateBlockAndProcess_gives_up_on_a_known_copy_that_never_finishes()
    {
        Block block = PostMergeBlock();

        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(new ValueTask(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task));

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: 100);

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block)).WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the request times out the way a pending block does");
        await processingQueue.DidNotReceive().EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// A spent budget and a queue with no copy in flight both hand out <see cref="Task.CompletedTask"/>, so the known
    /// block's verdict must not be taken for a timeout.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_answers_a_known_processed_block_once_the_budget_is_spent()
    {
        Block block = PostMergeBlock();

        NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: true,
            validateSuggestedBlock: true,
            timeoutMs: 0);

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block)).WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    /// <summary>
    /// Tracking a copy drops the copies that have left the queue and keeps the others in the order they were queued,
    /// with the new copy last.
    /// </summary>
    [Test]
    public void TrackQueuedCopy_drops_copies_that_left_and_keeps_order()
    {
        MethodInfo? trackMethod = typeof(NewPayloadHandler).GetMethod("TrackQueuedCopy", BindingFlags.Instance | BindingFlags.NonPublic);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trackMethod, Is.Not.Null, "TrackQueuedCopy method not found - was it renamed?");
            Assert.That(QueuedCopiesField, Is.Not.Null, "_queuedCopies field not found - was it renamed?");
        }

        NewPayloadHandler handler = CreateHandler(PostMergeBlock(), AddBlockResult.Added, wasProcessed: false, validateSuggestedBlock: true);
        Action<Hash256, ValueHash256?, Task<BlockVerdict>?, Task> track = trackMethod!.CreateDelegate<Action<Hash256, ValueHash256?, Task<BlockVerdict>?, Task>>(handler);
        IList queuedCopies = (IList)QueuedCopiesField!.GetValue(handler)!;
        PropertyInfo blockHashProperty = QueuedCopiesField.FieldType.GetGenericArguments()[0].GetProperty("BlockHash")!;

        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        track(TestItem.KeccakA, null, null, first.Task);
        track(TestItem.KeccakB, null, null, Task.CompletedTask);
        track(TestItem.KeccakC, null, null, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        track(TestItem.KeccakD, null, null, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        Hash256[] afterD = [.. queuedCopies.Cast<object>().Select(copy => (Hash256)blockHashProperty.GetValue(copy)!)];

        first.SetResult();
        track(TestItem.KeccakE, null, null, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        Hash256[] afterE = [.. queuedCopies.Cast<object>().Select(copy => (Hash256)blockHashProperty.GetValue(copy)!)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterD, Is.EqualTo(new[] { TestItem.KeccakA, TestItem.KeccakC, TestItem.KeccakD }), "the completed copy is dropped, the rest keep their order");
            Assert.That(afterE, Is.EqualTo(new[] { TestItem.KeccakC, TestItem.KeccakD, TestItem.KeccakE }), "a copy that left since the last call is dropped");
        }
    }

    private static object[] GetQueuedCopies(NewPayloadHandler handler, Hash256 blockHash)
    {
        Assert.That(QueuedCopiesField, Is.Not.Null, "_queuedCopies field not found - was it renamed?");

        return [.. ((IList)QueuedCopiesField!.GetValue(handler)!).Cast<object>().Where(copy =>
            (Hash256)copy.GetType().GetProperty("BlockHash")!.GetValue(copy)! == blockHash
            && !((Task)copy.GetType().GetProperty("Left")!.GetValue(copy)!).IsCompleted)];
    }

    private static Task GetQueuedCopyVerdict(NewPayloadHandler handler, Hash256 blockHash)
    {
        object copy = GetQueuedCopies(handler, blockHash).Single();
        Task? verdict = (Task?)copy.GetType().GetProperty("Verdict")?.GetValue(copy);
        Assert.That(verdict, Is.Not.Null, "QueuedCopy.Verdict property not found - was it renamed?");

        return verdict!;
    }

    private static Task WaitForEarlierCopies(NewPayloadHandler handler, Hash256 blockHash)
    {
        MethodInfo? waitMethod = typeof(NewPayloadHandler).GetMethod("WaitForEarlierCopiesAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(waitMethod, Is.Not.Null, "WaitForEarlierCopiesAsync method not found - was it renamed?");

        return (Task)waitMethod!.Invoke(handler, [blockHash])!;
    }

    /// <summary>Holds the verdict on every copy the handler queues, for the test to give when it chooses.</summary>
    private sealed class HeldVerdicts
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource<HeldVerdict>> _queued = new();
        private int _count;

        public HeldVerdicts(IBlockProcessingQueue processingQueue) =>
            processingQueue.EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>()).Returns(_ =>
            {
                HeldVerdict copy = new(ParallelUnbalancedWork.GetCurrentGroup());
                Source(Interlocked.Increment(ref _count)).TrySetResult(copy);
                return copy.Verdict;
            });

        /// <summary>Completes with the <paramref name="count"/>-th copy once the handler has queued it.</summary>
        public Task<HeldVerdict> Queued(int count) => Source(count).Task;

        private TaskCompletionSource<HeldVerdict> Source(int count) =>
            _queued.GetOrAdd(count, static _ => new TaskCompletionSource<HeldVerdict>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    /// <summary>One copy the handler queued, answered only when the test says so.</summary>
    /// <param name="workers">The worker group the copy was queued under.</param>
    private sealed class HeldVerdict(ParallelUnbalancedWork.WorkerGroup? workers)
    {
        private readonly TaskCompletionSource<BlockVerdict> _verdict = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ProcessingResult> _removed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ParallelUnbalancedWork.WorkerGroup? Workers { get; } = workers;

        public Task<BlockVerdict> Verdict => _verdict.Task;

        /// <summary>The verdict execution gives, before the commit.</summary>
        public void Executed(ProcessingResult result = ProcessingResult.Success) =>
            _verdict.TrySetResult(new BlockVerdict(result, null, null, _removed.Task));

        /// <summary>A verdict of success whose copy has already left the queue with <paramref name="removal"/> by the time it is read.</summary>
        public void ExecutedThenRemoved(ProcessingResult removal)
        {
            _removed.TrySetResult(removal);
            Executed();
        }

        /// <summary>The copy leaves the queue, which answers it if execution has not.</summary>
        public void Removed(ProcessingResult result = ProcessingResult.Success)
        {
            _removed.TrySetResult(result);
            _verdict.TrySetResult(new BlockVerdict(result, null, null, _removed.Task));
        }
    }

    /// <summary>The block every case here drives: post-merge, one past a parent none of them have.</summary>
    private static Block PostMergeBlock()
    {
        Block block = Build.A.Block
            .WithParentHash(TestItem.KeccakC)
            .WithNumber(1)
            .WithDifficulty(0)
            .WithNonce(0)
            .TestObject;
        block.Header.IsPostMerge = true;
        return block;
    }

    private static NewPayloadHandler CreateHandler(
        Block block,
        AddBlockResult suggestBlockResult,
        bool wasProcessed,
        bool validateSuggestedBlock,
        IBlockProcessingQueue? processingQueue = null,
        int timeoutMs = 50,
        Func<bool>? wasProcessedNow = null,
        Func<bool>? parentProcessedNow = null,
        Action<IBlockTree, IStateReader>? configure = null,
        RecoverSignatures? senderRecovery = null,
        ISpecProvider? specProvider = null,
        ILogManager? logManager = null,
        IInvalidChainTracker? invalidChainTracker = null,
        string? suggestedBlockError = "invalid",
        Action<ParallelUnbalancedWork.WorkerGroup?>? onValidation = null)
    {
        IPayloadPreparationService payloadPreparationService = Substitute.For<IPayloadPreparationService>();
        IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        IBeaconSyncStrategy beaconSyncStrategy = Substitute.For<IBeaconSyncStrategy>();
        IBeaconPivot beaconPivot = Substitute.For<IBeaconPivot>();
        IBlockCacheService blockCacheService = Substitute.For<IBlockCacheService>();
        IBlockProcessingQueue effectiveProcessingQueue = processingQueue ?? Substitute.For<IBlockProcessingQueue>();
        IMergeSyncController mergeSyncController = Substitute.For<IMergeSyncController>();
        IStateReader stateReader = Substitute.For<IStateReader>();
        IMergeConfig mergeConfig = new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadBlockProcessingTimeout = timeoutMs };
        IReceiptConfig receiptConfig = new ReceiptConfig();

        BlockHeader parent = Build.A.BlockHeader
            .WithHash(block.ParentHash!)
            .WithNumber(block.Number - 1)
            .WithDifficulty(UInt256.Zero)
            .TestObject;

        Block head = Build.A.Block.WithHeader(parent).TestObject;
        // The block builder recomputes its header's hash; the parent keeps the one the block names.
        parent.Hash = block.ParentHash;
        blockTree.Head.Returns(head);
        blockTree.SyncPivot.Returns((0UL, Keccak.Zero));
        blockTree.FindHeader(block.ParentHash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(parent);
        // The tree has the block itself once it is suggested, which is how a removal tells a committed block from one that is not.
        blockTree.FindHeader(block.Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(block.Header);
        blockTree.IsMainChain(Arg.Any<BlockHeader>()).Returns(false);
        blockTree.GetInfo(parent.Number, parent.GetOrCalculateHash()).Returns(_ => (new BlockInfo(parent.Hash!, UInt256.Zero) { WasProcessed = parentProcessedNow?.Invoke() ?? true, BlockNumber = parent.Number }, null));
        blockTree.SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
            .Returns(ValueTask.FromResult(suggestBlockResult));
        blockTree.WasProcessed(block.Number, block.Hash!).Returns(_ => wasProcessedNow?.Invoke() ?? wasProcessed);
        // The AlreadyKnown shortcut reads the block's own info and the state it committed, not just the flag.
        blockTree.GetInfo(block.Number, block.Hash!).Returns(_ =>
            (new BlockInfo(block.Hash!, UInt256.Zero) { WasProcessed = wasProcessedNow?.Invoke() ?? wasProcessed, BlockNumber = block.Number }, null));

        blockValidator.ValidateOrphanedBlock(Arg.Any<Block>(), out Arg.Any<string?>())
            .Returns(callInfo =>
            {
                onValidation?.Invoke(ParallelUnbalancedWork.GetCurrentGroup());
                callInfo[1] = validateSuggestedBlock ? null : suggestedBlockError;
                return validateSuggestedBlock;
            });

        blockValidator.ValidateSuggestedBlock(Arg.Any<Block>(), Arg.Any<BlockHeader>(), out Arg.Any<string?>(), false)
            .Returns(callInfo =>
            {
                onValidation?.Invoke(ParallelUnbalancedWork.GetCurrentGroup());
                callInfo[2] = validateSuggestedBlock ? null : suggestedBlockError;
                return validateSuggestedBlock;
            });

        poSSwitcher.FinalTotalDifficulty.Returns((UInt256?)UInt256.Zero);
        poSSwitcher.TerminalTotalDifficulty.Returns((UInt256?)UInt256.Zero);
        poSSwitcher.TransitionFinished.Returns(true);
        beaconSyncStrategy.IsBeaconSyncFinished(Arg.Any<BlockHeader?>()).Returns(true);
        stateReader.HasStateForBlock(parent).Returns(true);
        // The handler re-decodes the payload, so match by hash; an expression tree cannot use `is not null`.
        stateReader.HasStateForBlock(Arg.Is<BlockHeader>(h => h != null && h.Hash == block.Hash)).Returns(true);
        if (processingQueue is null)
        {
            effectiveProcessingQueue.Count.Returns(0);
            effectiveProcessingQueue.EnqueueAndWaitForVerdictAsync(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
                .Returns(_ => new TaskCompletionSource<BlockVerdict>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        }

        configure?.Invoke(blockTree, stateReader);

        return new NewPayloadHandler(
            payloadPreparationService,
            blockValidator,
            blockTree,
            poSSwitcher,
            beaconSyncStrategy,
            beaconPivot,
            blockCacheService,
            effectiveProcessingQueue,
            invalidChainTracker ?? new NoopInvalidChainTracker(),
            mergeSyncController,
            mergeConfig,
            receiptConfig,
            stateReader,
            senderRecovery ?? new RecoverSignatures(Substitute.For<IEthereumEcdsa>(), Substitute.For<ISpecProvider>(), LimboLogs.Instance),
            specProvider ?? Substitute.For<ISpecProvider>(),
            Substitute.For<ITxValidator>(),
            logManager ?? LimboLogs.Instance);
    }
}
