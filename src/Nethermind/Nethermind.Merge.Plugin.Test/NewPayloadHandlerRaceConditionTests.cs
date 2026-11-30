// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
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

        public override Result<Block> TryGetBlock(UInt256? totalDifficulty = null)
        {
            OnDecoding?.Invoke(ParallelUnbalancedWork.GetCurrentGroup());
            return base.TryGetBlock(totalDifficulty);
        }
    }

    private static readonly FieldInfo? BlockValidationTasksField =
        typeof(NewPayloadHandler).GetField("_blockValidationTasks", BindingFlags.Instance | BindingFlags.NonPublic);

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
        using NewPayloadHandler handler = CreateHandler(block, AddBlockResult.AlreadyKnown,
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
        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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
        await enqueued.Task.WaitAsync(AnswerWait);
        // The line must not wait for the verdict, which lands only once it is written.
        await logger.FirstReceived.WaitAsync(AnswerWait);
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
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
        using NewPayloadHandler handler = CreateHandler(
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
        await processingQueue.DidNotReceive().Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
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
        using NewPayloadHandler handler = CreateHandler(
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
        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilExecutedCopyRemovedAsync(block.ParentHash!).Returns(_ =>
        {
            parentWaitRequested.TrySetResult();
            return new ValueTask(parentRemoved.Task);
        });
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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
                await enqueued.Task.WaitAsync(AnswerWait);
                processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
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
        processingQueue.WaitUntilRemovedAsync(block.Hash!, true).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(firstCopyRemoved.Task);
        });

        using NewPayloadHandler handler = CreateHandler(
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
        await processingQueue.DidNotReceive().Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    [Test]
    public async Task Received_line_is_written_once_while_the_suggest_is_pending()
    {
        Block block = PostMergeBlock();
        ReceivedLineLogger logger = new();
        TaskCompletionSource<AddBlockResult> suggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource suggestRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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
                await enqueued.Task.WaitAsync(AnswerWait);
                processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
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

        using NewPayloadHandler handler = CreateHandler(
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
        await processingQueue.DidNotReceive().Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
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
        using NewPayloadHandler handler = CreateHandler(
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
        await processingQueue.DidNotReceive().Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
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

    /// <summary>Counts the handler's Received lines; the request writes them from whichever thread it is on.</summary>
    private sealed class ReceivedLineLogger : InterfaceLogger
    {
        private int _receivedCount;
        private readonly TaskCompletionSource _firstReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ReceivedCount => Volatile.Read(ref _receivedCount);
        public Task FirstReceived => _firstReceived.Task;

        public void Info(string text)
        {
            if (!text.StartsWith("Received ", StringComparison.Ordinal)) return;
            Interlocked.Increment(ref _receivedCount);
            _firstReceived.TrySetResult();
        }

        public void Warn(string text) { }
        public void Debug(string text) { }
        public void Trace(string text) { }
        public void Error(string text, Exception? ex = null) { }

        public bool IsInfo => true;
        public bool IsWarn => true;
        public bool IsDebug => false;
        public bool IsTrace => false;
        public bool IsError => true;
    }

    [Test]
    public async Task Canonical_payload_far_behind_head_does_not_walk_the_full_ancestry()
    {
        Block block = PostMergeBlock();
        int parentLookups = 0;
        using NewPayloadHandler handler = CreateHandler(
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
    public async Task ValidateBlockAndProcess_cleans_up_completion_when_block_tree_rejects_before_enqueue()
    {
        Block block = Build.A.Block
            .WithParentHash(TestItem.KeccakB)
            .WithNumber(1)
            .WithDifficulty(0)
            .WithNonce(0)
            .TestObject;
        block.Header.IsPostMerge = true;

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.InvalidBlock,
            wasProcessed: false,
            validateSuggestedBlock: true);

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(GetPendingValidationTaskCount(handler), Is.EqualTo(0),
                "the completion source must be removed even when SuggestBlockAsync rejects the block before enqueue");
        }
    }

    [Test]
    public async Task ValidateBlockAndProcess_cleans_up_completion_when_timeout_happens_before_block_removed()
    {
        Block block = PostMergeBlock();

        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ => ValueTask.CompletedTask);

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: 100);

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(GetPendingValidationTaskCount(handler), Is.EqualTo(0),
                "timed out requests must not leave stale entries behind when BlockRemoved never arrives");
        }
    }

    /// <summary>
    /// The verdict is final once the block is executed and validated; the commit and the chain update that follow
    /// do not change it, so newPayload answers on <see cref="IBlockProcessingQueue.BlockExecuted"/> and does not
    /// wait for <see cref="IBlockProcessingQueue.BlockRemoved"/>.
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

        TaskCompletionSource<ParallelUnbalancedWork.WorkerGroup?> enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult(ParallelUnbalancedWork.GetCurrentGroup());
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        TrackingExecutionPayload payload = TrackingExecutionPayload.Create(block);
        ParallelUnbalancedWork.WorkerGroup? decodingWorkers = null;
        payload.OnDecoding = workers => decodingWorkers = workers;
        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(payload);
        ParallelUnbalancedWork.WorkerGroup? queuedWorkers = await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The verdict lands; BlockRemoved never does, as if the commit were still running.
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(queuedWorkers, Is.Not.Null.And.SameAs(decodingWorkers));
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(GetPendingValidationTaskCount(handler), Is.EqualTo(0), "an answered request must not leave its completion behind");
        }
    }

    /// <summary>
    /// The branch processor treats a later failure as the commit's only when a request was actually answered VALID,
    /// so the handler marks the verdict answered exactly when a waiting request takes it, and not for a block
    /// nobody is waiting on.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_marks_the_verdict_answered_only_when_a_request_takes_it()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        BlockVerdictEventArgs unwaited = new(TestItem.KeccakB, ProcessingResult.Success);
        processingQueue.BlockExecuted += Raise.EventWith(unwaited);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        BlockVerdictEventArgs verdict = new(block.Hash!, ProcessingResult.Success);
        processingQueue.BlockExecuted += Raise.EventWith(verdict);
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(verdict.Answered, Is.True, "a waiting request took this verdict");
            Assert.That(unwaited.Answered, Is.False, "nobody was waiting on this block");
        }
    }

    /// <summary>
    /// Enqueueing runs off the request thread. A queue that refuses the block before counting it raises no removal,
    /// so the request must fail at once, as it did when Enqueue ran on its own thread, instead of waiting out its
    /// budget while holding the engine API's lock.
    /// </summary>
    [Test]
    public void HandleAsync_fails_at_once_when_the_block_cannot_be_enqueued()
    {
        Block block = PostMergeBlock();

        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("queue refused the block")));

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        Assert.That(async () => await handler.HandleAsync(ExecutionPayload.Create(block)).WaitAsync(AnswerWait),
            Throws.InstanceOf<InvalidOperationException>().With.Message.EqualTo("queue refused the block"),
            "the failure reaches the request well inside its budget");
        Assert.That(GetPendingValidationTaskCount(handler), Is.EqualTo(0));
    }

    /// <summary>
    /// A payload sent again while its first copy is between verdict and commit is known to the tree but not yet
    /// marked processed. Queued again it would be skipped as not better than head and answered INVALID, so the
    /// handler waits for the first copy instead of enqueueing.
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
        processingQueue.WaitUntilRemovedAsync(block.Hash!, true).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(firstCopyRemoved.Task);
        });

        using NewPayloadHandler handler = CreateHandler(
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
        await processingQueue.DidNotReceive().Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// While a re-sent payload waits for its first copy, that copy's own removal lands on the completion registered
    /// for the hash. It must not become the re-submission's answer: the request re-validates the block with its own
    /// queue attempt and answers on that attempt's verdict.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_does_not_take_the_first_copy_removal_for_a_resubmission_answer()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource waitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, true).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(firstCopyRemoved.Task);
        });
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        // Awaited first, so the assertion below means the request is on the wait, not at an earlier await.
        await waitRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The first copy's removal, published before the wait it releases completes.
        processingQueue.BlockRemoved += Raise.EventWith(new BlockRemovedEventArgs(block.Hash!, ProcessingResult.Success));
        Assert.That(request.IsCompleted, Is.False, "the first copy's removal is not this request's answer");
        firstCopyRemoved.SetResult();

        await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(request.IsCompleted, Is.False, "the request must wait for its own attempt's verdict");
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid), "the answer is the re-submission's own verdict");
        await processingQueue.Received(1).Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// The first copy is marked processed part way through its removal, so a re-submission can find the flag set while
    /// the copy is still in flight. Its removal must not answer the re-submission - here one with an inclusion list of
    /// its own - the request waits for the copy to be gone and then judges its own list.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_waits_for_a_processed_first_copy_still_in_flight_before_judging_a_new_inclusion_list()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource waitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ =>
        {
            waitRequested.TrySetResult();
            return new ValueTask(firstCopyRemoved.Task);
        });
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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

        processingQueue.BlockRemoved += Raise.EventWith(new BlockRemovedEventArgs(block.Hash!, ProcessingResult.Success));
        Assert.That(request.IsCompleted, Is.False, "the first copy's removal is not this request's answer");
        firstCopyRemoved.SetResult();

        await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.InclusionListUnsatisfied));
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    /// <summary>
    /// A copy is handed to the queue off the request's thread, so there is a moment when the queue does not have it
    /// yet. A re-submission with another inclusion list must not queue its own copy in that gap: the earlier copy
    /// would then run first and its verdict would answer the re-submission.
    /// </summary>
    [Test, MaxTime(30_000)]
    public async Task ValidateBlockAndProcess_waits_for_a_copy_with_another_inclusion_list_that_the_queue_has_not_taken_yet()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource firstEnqueueEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstEnqueueReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondEnqueueEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int enqueues = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref enqueues) == 1)
                {
                    firstEnqueueEntered.TrySetResult();
                    firstEnqueueReleased.Task.Wait(TimeSpan.FromSeconds(10));
                }
                else
                {
                    secondEnqueueEntered.TrySetResult();
                }

                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: true,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: 20_000);

        ExecutionPayloadV3 firstPayload = ExecutionPayloadV3.Create(block);
        firstPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];
        ExecutionPayloadV3 resentPayload = ExecutionPayloadV3.Create(block);
        resentPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyC).TestObject)];

        Task<ResultWrapper<PayloadStatusV1>> first = handler.HandleAsync(firstPayload);
        await firstEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task<ResultWrapper<PayloadStatusV1>> resent = handler.HandleAsync(resentPayload);

        try
        {
            Task earlierCopyWait = WaitForEarlierCopies(handler, block.Hash!);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(earlierCopyWait.IsCompleted, Is.False, "a different-list wait must remain pending until the held copy leaves");
                Assert.That(WaitForEarlierCopies(handler, TestItem.KeccakD).IsCompleted, Is.True, "a held copy of one block must not hold back a request for another");
            }
        }
        finally
        {
            firstEnqueueReleased.TrySetResult();
        }

        await secondEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.InclusionListUnsatisfied));
        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(TimeSpan.FromSeconds(10));
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    [Test]
    public async Task ValidateBlockAndProcess_does_not_take_a_copy_that_has_left_the_queue_for_one_carrying_the_same_inclusion_list()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        ExecutionPayloadV3 payload = ExecutionPayloadV3.Create(block);
        payload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(payload);
        await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        await request.WaitAsync(AnswerWait);

        object copy = ((IList)QueuedCopiesField!.GetValue(handler)!)[0]!;
        await ((Task)copy.GetType().GetProperty("Left")!.GetValue(copy)!).WaitAsync(TimeSpan.FromSeconds(10));
        ValueHash256 sameList = (ValueHash256)copy.GetType().GetProperty("InclusionListDigest")!.GetValue(copy)!;
        processingQueue.ClearReceivedCalls();

        await WaitForEarlierCopies(handler, block.Hash!, sameList).WaitAsync(TimeSpan.FromSeconds(10));

        await processingQueue.Received(1).WaitUntilRemovedAsync(block.Hash!, false);
    }

    /// <summary>
    /// A request that timed out leaves its copy on the way to the queue, and a retry with the same list queues a
    /// second copy that is answered and gone while the first is still held. A re-submission with another inclusion
    /// list must go on waiting for the held copy, which would otherwise run first and answer it.
    /// </summary>
    /// <remarks>
    /// No wall-clock limit: only the first request needs a short budget, and the later ones get a long one so a
    /// stalled runner cannot answer them SYNCING before their verdicts land. The budget is raised through
    /// `_timeout`, which the handler reads once per request.
    /// </remarks>
    [Test]
    public async Task ValidateBlockAndProcess_waits_for_a_held_copy_with_another_inclusion_list_after_a_same_list_retry_has_finished()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource firstEnqueueEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstEnqueueReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource retryEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource retryEnqueueReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resentEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int enqueues = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                switch (Interlocked.Increment(ref enqueues))
                {
                    case 1:
                        firstEnqueueEntered.TrySetResult();
                        firstEnqueueReleased.Task.Wait(LongRequestBudgetMs);
                        break;
                    case 2:
                        retryEnqueued.TrySetResult();
                        retryEnqueueReleased.Task.Wait(LongRequestBudgetMs);
                        break;
                    default:
                        resentEnqueued.TrySetResult();
                        break;
                }

                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: true,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: TimedOutRequestBudgetMs);

        ExecutionPayloadV3 heldPayload = ExecutionPayloadV3.Create(block);
        heldPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB).TestObject)];
        ExecutionPayloadV3 retryPayload = ExecutionPayloadV3.Create(block);
        retryPayload.InclusionListTransactions = heldPayload.InclusionListTransactions;
        ExecutionPayloadV3 resentPayload = ExecutionPayloadV3.Create(block);
        resentPayload.InclusionListTransactions = [Rlp.Encode(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyC).TestObject)];

        Task<ResultWrapper<PayloadStatusV1>> resent;
        try
        {
            Task<ResultWrapper<PayloadStatusV1>> held = handler.HandleAsync(heldPayload);
            await firstEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That((await held.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the first request gives up while its copy is still on the way to the queue");
            TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(LongRequestBudgetMs));

            Task<ResultWrapper<PayloadStatusV1>> retry = handler.HandleAsync(retryPayload);
            await retryEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task bothCopiesWait = WaitForEarlierCopies(handler, block.Hash!);
            retryEnqueueReleased.SetResult();
            processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
            Assert.That((await retry.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(() => GetQueuedCopies(handler, block.Hash!).Length, Is.EqualTo(1).After(10_000, 10), "the retry's copy has left the queue and the held copy has not");
            Assert.That(bothCopiesWait.IsCompleted, Is.False, "a wait started while both copies were outstanding must outlast the retry's copy");

            resent = handler.HandleAsync(resentPayload);

            Task earlierCopyWait = WaitForEarlierCopies(handler, block.Hash!);
            Assert.That(earlierCopyWait.IsCompleted, Is.False, "a different-list wait must remain pending until the held copy leaves");

            processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        }
        finally
        {
            retryEnqueueReleased.TrySetResult();
            firstEnqueueReleased.TrySetResult();
        }

        await resentEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.InclusionListUnsatisfied));
        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    [Test]
    public async Task ValidateBlockAndProcess_waits_for_a_copy_with_another_inclusion_list_whose_request_timed_out_in_suggest()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource<AddBlockResult> timedOutSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AddBlockResult> resentSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resentReachedTheWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int suggests = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, Arg.Any<bool>()).Returns(_ =>
        {
            resentReachedTheWait.TrySetResult();
            return ValueTask.CompletedTask;
        });
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                if (!firstEnqueued.TrySetResult()) secondEnqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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

        await secondEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.InclusionListUnsatisfied));
        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    [Test]
    public async Task ValidateBlockAndProcess_keeps_waiting_for_a_queued_copy_when_a_request_with_another_inclusion_list_times_out_in_suggest()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource<AddBlockResult> timedOutSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource queuedCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource queuedCopyReachedItsRemovalWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> resentWaitedForExecutedCopiesOnly = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int suggests = 0;
        int removalWaits = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, Arg.Any<bool>()).Returns(call =>
        {
            bool executedOnly = call.ArgAt<bool>(1);
            if (Interlocked.Increment(ref removalWaits) == 1) queuedCopyReachedItsRemovalWait.TrySetResult();
            else resentWaitedForExecutedCopiesOnly.TrySetResult(executedOnly);
            return executedOnly ? ValueTask.CompletedTask : new ValueTask(queuedCopyRemoved.Task);
        });
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                if (!firstEnqueued.TrySetResult()) secondEnqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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
        await firstEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await queuedCopyReachedItsRemovalWait.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        Assert.That((await queuedRequest.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(TimedOutRequestBudgetMs));
        ResultWrapper<PayloadStatusV1> timedOut = await handler.HandleAsync(timedOutPayload).WaitAsync(AnswerWait);
        Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the second request gives up while its suggest is still pending");
        TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(LongRequestBudgetMs));

        Task<ResultWrapper<PayloadStatusV1>> resent = handler.HandleAsync(resentPayload);

        try
        {
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(await resentWaitedForExecutedCopiesOnly.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.False, "the re-submission must still wait for the queued copy carrying another list");
#pragma warning restore NUnit2045
            Assert.That(WaitForEarlierCopies(handler, block.Hash!).IsCompleted, Is.False, "a different-list wait must remain pending until the queued copy leaves");
        }
        finally
        {
            timedOutSuggest.TrySetResult(AddBlockResult.AlreadyKnown);
            queuedCopyRemoved.TrySetResult();
        }

        await secondEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.InclusionListUnsatisfied));
        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    [Test]
    public async Task ValidateBlockAndProcess_does_not_share_the_verdict_of_a_sync_copy_queued_while_a_same_list_suggest_is_still_pending()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource<AddBlockResult> timedOutSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource syncCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> resentWaitedForExecutedCopiesOnly = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int suggests = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, Arg.Any<bool>()).Returns(call =>
        {
            bool executedOnly = call.ArgAt<bool>(1);
            resentWaitedForExecutedCopiesOnly.TrySetResult(executedOnly);
            return executedOnly ? ValueTask.CompletedTask : new ValueTask(syncCopyRemoved.Task);
        });
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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
            Assert.That(await resentWaitedForExecutedCopiesOnly.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.False, "the copy in the queue is sync's and carries no list, so the re-submission must wait for it to leave");
        }
        finally
        {
            timedOutSuggest.TrySetResult(AddBlockResult.AlreadyKnown);
            syncCopyRemoved.TrySetResult();
        }

        await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.InclusionListUnsatisfied));
        ResultWrapper<PayloadStatusV1> result = await resent.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.InclusionListUnsatisfied), "the answer judges this request's own inclusion list");
    }

    [Test]
    public async Task ValidateBlockAndProcess_keeps_the_entry_of_a_queued_copy_when_a_suggest_that_timed_out_adds_the_block()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource<AddBlockResult> timedOutSuggest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource queuedCopyRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int suggests = 0;
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, false).Returns(_ => new ValueTask(queuedCopyRemoved.Task));
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                if (!firstEnqueued.TrySetResult()) secondEnqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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

        try
        {
            Task<ResultWrapper<PayloadStatusV1>> queuedRequest = handler.HandleAsync(queuedPayload);
            await firstEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
            Assert.That((await queuedRequest.WaitAsync(AnswerWait)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
            object[] queuedCopies = GetQueuedCopies(handler, block.Hash!);
            Assert.That(queuedCopies, Has.Length.EqualTo(1), "the copy still in the queue keeps its entry");
            object queuedCopy = queuedCopies[0];

            TimeoutField!.SetValue(handler, TimeSpan.FromMilliseconds(TimedOutRequestBudgetMs));
            ResultWrapper<PayloadStatusV1> timedOut = await handler.HandleAsync(timedOutPayload).WaitAsync(AnswerWait);
            Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the second request gives up while its suggest is still pending");

            timedOutSuggest.SetResult(AddBlockResult.Added);
            await secondEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(GetQueuedCopies(handler, block.Hash!), Has.Member(queuedCopy), "the copy queued first must keep its entry while it is still queued");
        }
        finally
        {
            timedOutSuggest.TrySetResult(AddBlockResult.AlreadyKnown);
            queuedCopyRemoved.TrySetResult();
        }
    }

    /// <summary>
    /// The verdict is published before the block is committed, so a commit that then fails races the request's own
    /// cache write. Whichever of the two lands first, the answer must not stay cached: a block that never committed
    /// has to be processed again when the consensus client re-sends it, not answered VALID from the cache while
    /// every forkchoice update says SYNCING.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_does_not_leave_a_verdict_cached_for_a_block_that_never_commits()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource firstEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                if (!firstEnqueued.TrySetResult()) secondEnqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        await firstEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The verdict, and then a commit that throws: the request is answered VALID either way.
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        processingQueue.BlockRemoved += Raise.EventWith(new BlockRemovedEventArgs(block.Hash!, ProcessingResult.Exception, new Exception("commit failed")));

        ResultWrapper<PayloadStatusV1> answer = await request.WaitAsync(AnswerWait);
        Assert.That(answer.Data.Status, Is.EqualTo(PayloadStatus.Valid));

        Task<ResultWrapper<PayloadStatusV1>> retry = handler.HandleAsync(ExecutionPayload.Create(block));
        await secondEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        await retry.WaitAsync(AnswerWait);

        await processingQueue.Received(2).Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// A second copy of a block that did commit is skipped as no better than the head the first copy became, and its
    /// removal reports a failure. That must not take the first copy's answer out of the cache: the block is in the
    /// chain, and the next payload for it is entitled to be answered from what the first copy established.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_keeps_the_answer_of_a_committed_block_when_another_copy_of_it_fails()
    {
        Block block = PostMergeBlock();

        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        bool committed = false;
        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.Added,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: LongRequestBudgetMs,
            wasProcessedNow: () => committed);

        Task<ResultWrapper<PayloadStatusV1>> request = handler.HandleAsync(ExecutionPayload.Create(block));
        await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        await request.WaitAsync(AnswerWait);

        // The block is in the chain now, and a copy of it that was queued earlier is skipped as no better than head.
        committed = true;
        processingQueue.BlockRemoved += Raise.EventWith(new BlockRemovedEventArgs(block.Hash!, ProcessingResult.ProcessingError, "skipped"));

        ResultWrapper<PayloadStatusV1> again = await handler.HandleAsync(ExecutionPayload.Create(block)).WaitAsync(AnswerWait);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(GetPendingValidationTaskCount(handler), Is.EqualTo(0));
        }
        await processingQueue.Received(1).Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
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
        TaskCompletionSource enqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilExecutedCopyRemovedAsync(block.ParentHash!).Returns(_ =>
        {
            parentWaitRequested.TrySetResult();
            return new ValueTask(parentRemoved.Task);
        });
        processingQueue
            .Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>())
            .Returns(_ =>
            {
                enqueued.TrySetResult();
                return ValueTask.CompletedTask;
            });

        using NewPayloadHandler handler = CreateHandler(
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
        await processingQueue.DidNotReceive().Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());

        parentCommitted = true;
        parentRemoved.SetResult();
        await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        processingQueue.BlockExecuted += Raise.EventWith(new BlockVerdictEventArgs(block.Hash!, ProcessingResult.Success));
        ResultWrapper<PayloadStatusV1> result = await request.WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    [Test]
    public async Task ValidateBlockAndProcess_gives_up_on_a_known_copy_that_never_finishes()
    {
        Block block = PostMergeBlock();

        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        processingQueue.WaitUntilRemovedAsync(block.Hash!, true).Returns(new ValueTask(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task));

        using NewPayloadHandler handler = CreateHandler(
            block,
            suggestBlockResult: AddBlockResult.AlreadyKnown,
            wasProcessed: false,
            validateSuggestedBlock: true,
            processingQueue: processingQueue,
            timeoutMs: 100);

        ResultWrapper<PayloadStatusV1> result = await handler.HandleAsync(ExecutionPayload.Create(block)).WaitAsync(AnswerWait);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the request times out the way a pending block does");
        await processingQueue.DidNotReceive().Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>());
    }

    /// <summary>
    /// A spent budget and a queue with no copy in flight both hand out <see cref="Task.CompletedTask"/>, so the known
    /// block's verdict must not be taken for a timeout.
    /// </summary>
    [Test]
    public async Task ValidateBlockAndProcess_answers_a_known_processed_block_once_the_budget_is_spent()
    {
        Block block = PostMergeBlock();

        using NewPayloadHandler handler = CreateHandler(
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

        using NewPayloadHandler handler = CreateHandler(PostMergeBlock(), AddBlockResult.Added, wasProcessed: false, validateSuggestedBlock: true);
        Action<Hash256, ValueHash256?, Task> track = trackMethod!.CreateDelegate<Action<Hash256, ValueHash256?, Task>>(handler);
        IList queuedCopies = (IList)QueuedCopiesField!.GetValue(handler)!;
        PropertyInfo blockHashProperty = QueuedCopiesField.FieldType.GetGenericArguments()[0].GetProperty("BlockHash")!;

        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        track(TestItem.KeccakA, null, first.Task);
        track(TestItem.KeccakB, null, Task.CompletedTask);
        track(TestItem.KeccakC, null, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        track(TestItem.KeccakD, null, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        Hash256[] afterD = [.. queuedCopies.Cast<object>().Select(copy => (Hash256)blockHashProperty.GetValue(copy)!)];

        first.SetResult();
        track(TestItem.KeccakE, null, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        Hash256[] afterE = [.. queuedCopies.Cast<object>().Select(copy => (Hash256)blockHashProperty.GetValue(copy)!)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterD, Is.EqualTo(new[] { TestItem.KeccakA, TestItem.KeccakC, TestItem.KeccakD }), "the completed copy is dropped, the rest keep their order");
            Assert.That(afterE, Is.EqualTo(new[] { TestItem.KeccakC, TestItem.KeccakD, TestItem.KeccakE }), "a copy that left since the last call is dropped");
        }
    }

    private static int GetPendingValidationTaskCount(NewPayloadHandler handler)
    {
        Assert.That(BlockValidationTasksField, Is.Not.Null, "_blockValidationTasks field not found - was it renamed?");

        return (int)BlockValidationTasksField!.FieldType
            .GetProperty("Count", BindingFlags.Instance | BindingFlags.Public)!
            .GetValue(BlockValidationTasksField.GetValue(handler)!)!;
    }

    private static object[] GetQueuedCopies(NewPayloadHandler handler, Hash256 blockHash)
    {
        Assert.That(QueuedCopiesField, Is.Not.Null, "_queuedCopies field not found - was it renamed?");

        return [.. ((IList)QueuedCopiesField!.GetValue(handler)!).Cast<object>().Where(copy =>
            (Hash256)copy.GetType().GetProperty("BlockHash")!.GetValue(copy)! == blockHash
            && !((Task)copy.GetType().GetProperty("Left")!.GetValue(copy)!).IsCompleted)];
    }

    private static Task WaitForEarlierCopies(NewPayloadHandler handler, Hash256 blockHash, ValueHash256 inclusionListDigest = default)
    {
        MethodInfo? waitMethod = typeof(NewPayloadHandler).GetMethod("WaitForEarlierCopiesAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(waitMethod, Is.Not.Null, "WaitForEarlierCopiesAsync method not found - was it renamed?");

        return (Task)waitMethod!.Invoke(handler, [blockHash, inclusionListDigest])!;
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
        string? suggestedBlockError = "invalid")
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
        parent.TotalDifficulty = UInt256.Zero;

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

        blockValidator.ValidateSuggestedBlock(Arg.Any<Block>(), Arg.Any<BlockHeader>(), out Arg.Any<string?>(), false)
            .Returns(callInfo =>
            {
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
            effectiveProcessingQueue.Enqueue(Arg.Any<Block>(), Arg.Any<ProcessingOptions>()).Returns(_ => ValueTask.CompletedTask);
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
