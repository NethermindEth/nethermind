// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Core.Timers;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.BlockProduction.Boost;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

public class PayloadPreparationServiceTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TimePerSlot = TimeSpan.FromSeconds(12);
    private static readonly BlockHeader ParentHeader = Build.A.BlockHeader.TestObject;
    private static readonly PayloadAttributes Attributes = new()
    {
        Timestamp = 100,
        PrevRandao = TestItem.KeccakA,
        SuggestedFeeRecipient = TestItem.AddressA
    };

    [Test]
    [CancelAfter(30000)]
    public async Task GetPayload_keeps_returning_the_block_it_handed_out_when_a_late_build_finishes([Values] bool boost)
    {
        Block empty = Build.A.Block.WithNumber(1).TestObject;
        TaskCompletionSource<Block?> build = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using TestPayloadPreparationService service = CreateLateBuildService(boost, empty, build.Task, Substitute.For<IBoostRelay>());
        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);

        Block? handedOut = (await service.GetPayload(payloadId))!.CurrentBestBlock;
        build.SetResult(FullBlock());
        Assert.That(() => service.Stored(payloadId)!.ImprovementTask.IsCompletedSuccessfully, Is.True.After(5000, 10));
        Block? again = (await service.GetPayload(payloadId))!.CurrentBestBlock;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handedOut, Is.SameAs(empty));
            Assert.That(again, Is.SameAs(handedOut), "a second getPayload must return the payload the first one committed to");
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task Concurrent_getPayloads_return_the_same_block_when_a_late_build_passed_its_disposed_check([Values] bool boost)
    {
        Block empty = Build.A.Block.WithNumber(1).TestObject;
        TaskCompletionSource<Block?> build = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBoostRelay relay = Substitute.For<IBoostRelay>();
        using TestPayloadPreparationService service = CreateLateBuildService(boost, empty, build.Task, relay);
        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);
        Assert.That(() => service.Stored(payloadId), Is.Not.Null.After(5000, 10));
        IBlockImprovementContext context = service.Stored(payloadId)!;

        using ManualResetEventSlim buildChecked = new(), firstPinning = new(), resumeBuild = new(), resumeFirst = new();
        int pins = 0;
        SetRaceSeams(context,
            passedDisposedCheck: () =>
            {
                buildChecked.Set();
                resumeBuild.Wait(WaitTimeout);
            },
            pinning: () =>
            {
                if (Interlocked.Increment(ref pins) != 1) return;
                firstPinning.Set();
                resumeFirst.Wait(WaitTimeout);
            });

        // The late build passes its disposed check, then the first getPayload marks the context disposed but has yet to pin.
        build.SetResult(FullBlock());
        Assert.That(buildChecked.Wait(WaitTimeout), Is.True, "build did not reach its CAS");
        Task<IBlockProductionContext?> first = Task.Run(async () => await service.GetPayload(payloadId));
        Assert.That(firstPinning.Wait(WaitTimeout), Is.True, "first getPayload did not start pinning");

        Block? second = (await service.GetPayload(payloadId))!.CurrentBestBlock;
        resumeBuild.Set();
        Block? built = await context.ImprovementTask;
        resumeFirst.Set();
        Block? handedOut = (await first)!.CurrentBestBlock;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.SameAs(empty));
            Assert.That(handedOut, Is.SameAs(second), "concurrent getPayloads must return the same payload");
            Assert.That(built, Is.SameAs(empty), "the late build must not become the best block");
            Assert.That(context.Best.CurrentBestBlock, Is.SameAs(empty));
            _ = relay.DidNotReceiveWithAnyArgs().SendPayload(default!, default);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task GetPayload_stops_the_context_before_reading_the_payload_it_hands_out()
    {
        Block handedOut = Build.A.Block.WithNumber(1).TestObject;
        using TestPayloadPreparationService service = CreateService(Substitute.For<IBlockImprovementContextFactory>());
        string payloadId = Attributes.GetPayloadId(ParentHeader);
        service.Store(payloadId, new BuildLandingAfterSecondReadContext(handedOut, Build.A.Block.WithNumber(1).WithTransactions(Build.A.Transaction.TestObject).TestObject));

        Block? first = (await service.GetPayload(payloadId))!.CurrentBestBlock;
        Block? second = (await service.GetPayload(payloadId))!.CurrentBestBlock;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.SameAs(handedOut));
            Assert.That(second, Is.SameAs(handedOut));
        }
    }

    [Test]
    [CancelAfter(30000)]
    public void GetPayload_disposes_the_replacement_published_after_it_cancelled()
    {
        RecordingBlockImprovementContextFactory factory = new();
        using TestPayloadPreparationService service = CreateService(factory);
        string payloadId = Attributes.GetPayloadId(ParentHeader);

        factory.OnFirstContextDispose = () => Retrieve(service, payloadId);

        service.StartPreparingPayload(ParentHeader, Attributes);

        Assert.That(() => factory.Contexts.Count, Is.EqualTo(2).After(10000, 10));
        Assert.That(() => factory.Contexts[1].Disposed, Is.True.After(5000, 10));
    }

    [Test]
    [CancelAfter(30000)]
    public void GetPayload_disposes_the_replacement_published_before_it_cancelled()
    {
        RecordingBlockImprovementContextFactory factory = new();
        using TestPayloadPreparationService service = CreateService(factory);
        string payloadId = Attributes.GetPayloadId(ParentHeader);
        TaskCompletionSource retrievalCancelling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource replacementPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        factory.OnFirstContextCancelling = () =>
        {
            retrievalCancelling.TrySetResult();
            replacementPublished.Task.Wait(WaitTimeout);
        };
        service.BeforeImprove = improvement =>
        {
            if (improvement > 1) retrievalCancelling.Task.Wait(WaitTimeout);
        };
        service.AfterImprove = improvement =>
        {
            if (improvement > 1) replacementPublished.TrySetResult();
        };

        service.StartPreparingPayload(ParentHeader, Attributes);
        Retrieve(service, payloadId);

        IReadOnlyList<IBlockImprovementContext> contexts = factory.Contexts;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(contexts, Has.Count.EqualTo(2));
            Assert.That(contexts[1].Disposed, Is.True);
            Assert.That(service.Stored(payloadId), Is.SameAs(contexts[0]));
        }
    }

    [Test]
    [CancelAfter(30000)]
    public void ImproveBlock_leaves_the_context_of_a_later_round_alone_when_its_own_round_was_cancelled()
    {
        RecordingBlockImprovementContextFactory factory = new();
        using TestPayloadPreparationService service = CreateService(factory);
        string payloadId = Attributes.GetPayloadId(ParentHeader);

        // A later round owns the storage entry, with a cancellation source of its own.
        (MockBlockImprovementContext laterContext, SharedCancellationTokenSource laterRound) = CreateRound(DateTimeOffset.UtcNow);
        service.Store(payloadId, laterContext);

        // A stale improvement from an earlier round, whose source has already been cancelled.
        SharedCancellationTokenSource earlierRound = new(new CancellationTokenSource());
        earlierRound.CancelAndDispose();
        service.Improve(payloadId, earlierRound);

        AssertLaterRoundUntouched(service, payloadId, laterContext, laterRound);
    }

    [Test]
    [CancelAfter(30000)]
    public void GetPayload_leaves_the_context_of_a_later_round_stored()
    {
        RecordingBlockImprovementContextFactory factory = new();
        using TestPayloadPreparationService service = CreateService(factory);
        string payloadId = Attributes.GetPayloadId(ParentHeader);

        // The entry ages out and a forkchoice request restarts the payload while the retrieval is in flight,
        // so what the retrieval finds stored is a later round rather than its own replacement.
        (MockBlockImprovementContext laterContext, SharedCancellationTokenSource laterRound) = CreateRound(DateTimeOffset.UtcNow + 3 * TimePerSlot);
        (MockBlockImprovementContext retrieved, _) = CreateRound(DateTimeOffset.UtcNow, onCancelling: () => service.Store(payloadId, laterContext));
        service.Store(payloadId, retrieved);

        Retrieve(service, payloadId);

        AssertLaterRoundUntouched(service, payloadId, laterContext, laterRound);
    }

    [Test]
    [CancelAfter(30000)]
    public void ImproveBlock_stores_nothing_when_its_round_was_cancelled_and_the_entry_is_gone()
    {
        RecordingBlockImprovementContextFactory factory = new();
        using TestPayloadPreparationService service = CreateService(factory);
        string payloadId = Attributes.GetPayloadId(ParentHeader);

        // Shutdown or the cleanup timer took the entry away and cancelled the round it belonged to.
        SharedCancellationTokenSource round = new(new CancellationTokenSource());
        round.CancelAndDispose();

        service.Improve(payloadId, round);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(factory.Contexts, Is.Empty, "a dead round starts no build");
            Assert.That(service.Stored(payloadId), Is.Null, "and does not re-add the id it was removed under");
        }
    }

    [Test]
    [CancelAfter(30000)]
    public void ImproveBlock_publishes_the_same_candidate_when_the_entry_moves_under_it()
    {
        RecordingBlockImprovementContextFactory factory = new();
        using TestPayloadPreparationService service = CreateService(factory);
        string payloadId = Attributes.GetPayloadId(ParentHeader);

        (MockBlockImprovementContext current, SharedCancellationTokenSource round) = CreateRound(DateTimeOffset.UtcNow);
        service.Store(payloadId, current);

        // The cleanup timer evicts the entry between the candidate's creation and its publication.
        factory.OnContextCreated = () => service.Remove(payloadId);

        // A round that started before the slot window makes the published candidate's own follow-up
        // improvement skip itself, so what this call leaves behind is what the assertions observe.
        service.Improve(payloadId, round, DateTimeOffset.UtcNow - 2 * TimePerSlot);

        IReadOnlyList<IBlockImprovementContext> contexts = factory.Contexts;
        IBlockImprovementContext? stored = service.Stored(payloadId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(contexts, Has.Count.EqualTo(1), "the candidate is re-offered, not rebuilt and orphaned");
            Assert.That(stored, Is.SameAs(contexts[0]));
            Assert.That(contexts[0].Disposed, Is.False);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public void Improvement_logs_an_error_when_a_follow_up_improvement_throws([Values] bool timeout)
    {
        TestErrorLogManager logManager = new();
        using TestPayloadPreparationService service = CreateService(new RecordingBlockImprovementContextFactory(), logManager);
        Exception failure = timeout ? new TimeoutException() : new InvalidOperationException();
        // The first improvement starts from the empty block; the second one runs in the improvement loop.
        service.BeforeImprove = improvement =>
        {
            if (improvement == 2) throw failure;
        };

        service.StartPreparingPayload(ParentHeader, Attributes);

        Assert.That(() => logManager.Errors.Any(e => e.Exception == failure), Is.True.After(10000, 10));
    }

    [Test]
    public async Task Pool_change_arriving_after_the_slot_deadline_does_not_log_a_build_error()
    {
        ITxPool pool = Substitute.For<ITxPool>();
        TaskCompletionSource unsubscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.NewPending -= Arg.Do<EventHandler<TxEventArgs>>(_ => unsubscribed.TrySetResult());
        TestErrorLogManager logs = new();
        RecordingBlockImprovementContextFactory factory = new();
        using TestPayloadPreparationService service = new(Substitute.For<IBlockProducer>(), pool, factory,
            Substitute.For<ITimerFactory>(), logs, TimeSpan.FromSeconds(1), TimeSpan.Zero);
        TxEventArgs arrival = new(Build.A.Transaction.TestObject);
        AsyncLocal<bool> inScheduler = new();
        bool signalled = false;
        // Deliver the arrival after WaitAsync has thrown, before the scheduler handles the timeout.
        void OnException(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (inScheduler.Value && !signalled && args.Exception is TimeoutException)
            {
                signalled = true;
                pool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(pool, arrival);
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += OnException;
        try
        {
            inScheduler.Value = true;
            service.Improve("payload", new SharedCancellationTokenSource(new CancellationTokenSource()));
            inScheduler.Value = false;
            await unsubscribed.Task.WaitAsync(WaitTimeout);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= OnException; }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(signalled, Is.True);
            Assert.That(logs.Errors, Is.Empty);
            Assert.That(factory.Contexts, Has.Count.EqualTo(1));
        }
    }

    [TestCase(0, 10000)]
    [TestCase(200, 100)]
    [CancelAfter(30000)]
    public async Task Improvement_rebuilds_without_new_transactions_once_the_tx_pool_has_processed_the_parent(int catchUpDelayMs, int improvementDelayMs)
    {
        ITxPool txPool = Substitute.For<ITxPool>();
        RecordingBlockImprovementContextFactory factory = new();
        TaskCompletionSource firstBuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource rebuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnContextCreated = () =>
        {
            if (factory.Contexts.Count == 1) firstBuild.TrySetResult();
            else rebuild.TrySetResult();
        };
        using TestPayloadPreparationService service = new(Substitute.For<IBlockProducer>(), txPool, factory,
            Substitute.For<ITimerFactory>(), LimboLogs.Instance, TimePerSlot, TimeSpan.FromMilliseconds(improvementDelayMs));

        service.StartPreparingPayload(ParentHeader, Attributes);
        await firstBuild.Task.WaitAsync(WaitTimeout);
        txPool.TxPoolHeadChanged += Raise.Event<EventHandler<Block>>(txPool, Build.A.Block.WithNumber(5).TestObject);
        await Task.Delay(catchUpDelayMs);
        Assert.That(rebuild.Task.IsCompleted, Is.False);
        txPool.TxPoolHeadChanged += Raise.Event<EventHandler<Block>>(txPool, Build.A.Block.WithHeader(ParentHeader).TestObject);
        await rebuild.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestCase(9, 21000, true, false)]   // Below base fee
    [TestCase(11, 21001, true, false)]  // Lower than every considered tip and too large for the tail
    [TestCase(11, 21000, true, true)]   // Fits the tail
    [TestCase(20, 21001, true, true)]   // Equal tip can win a tie in the producer's order
    [TestCase(11, 21001, false, true)]  // Replaces or unblocks a sender's existing transaction
    public void Marginal_arrivals_respect_the_fee_order_and_tail_capacity(int price, int gas, bool extendsQueue, bool rebuild)
    {
        BlockHeader header = Build.A.BlockHeader.WithGasLimit(42000).WithGasUsed(21000).WithBaseFee(10).TestObject;
        Transaction included = Build.A.Transaction.WithGasPrice(30).WithHash(TestItem.KeccakA).TestObject;
        BlockMarginalWatermark watermark = new(header, Prague.Instance, new BlocksConfig());
        watermark.Observe(included);
        watermark.Observe(Build.A.Transaction.WithGasPrice(20).TestObject);
        watermark.Complete(new BlockToProduce(header), [included], false);

        Transaction arrival = Build.A.Transaction.WithGasPrice((ulong)price).WithGasLimit((ulong)gas).TestObject;
        Assert.That(watermark.MayImprove(arrival, extendsQueue), Is.EqualTo(rebuild));
    }

    [Test]
    public void Maximum_priority_fee_keeps_its_place_in_the_pool_and_the_watermark()
    {
        BlockHeader header = Build.A.BlockHeader.WithGasLimit(21000).WithGasUsed(21000).WithBaseFee(10).TestObject;
        Transaction maximum = Build.A.Transaction.WithType(TxType.EIP1559).WithMaxFeePerGas(UInt256.MaxValue)
            .WithMaxPriorityFeePerGas(UInt256.MaxValue).WithHash(TestItem.KeccakA).TestObject;
        Transaction dust = Build.A.Transaction.WithGasPrice(11).WithGasLimit(21000).TestObject;
        BlockMarginalWatermark watermark = new(header, Prague.Instance, new BlocksConfig());
        watermark.Observe(maximum);
        watermark.Complete(new BlockToProduce(header), [maximum], false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GasPriceTxComparerHelper.Compare(maximum, dust, header.BaseFeePerGas, true), Is.Negative);
            Assert.That(watermark.MayImprove(dust, true), Is.False);
        }
    }

    [TestCase(21000, 21000, false, true)]
    [TestCase(64000, 21000, false, false)]
    [TestCase(64000, 64000, false, false)]
    [TestCase(64000, 64000, true, true)]
    public void Gas_estimates_must_preserve_the_next_pool_order(int before, int after, bool measured, bool stable)
    {
        BlockMarginalWatermark watermark = new(ParentHeader, Prague.Instance, new BlocksConfig());
        Transaction tx = Build.A.Transaction.WithGasLimit((ulong)before).TestObject;
        tx.BlockGasUsed = (ulong)after;
        Assert.That(watermark.HasStableGasEstimate(tx, (ulong)before, measured), Is.EqualTo(stable));
    }

    [Test]
    public async Task Discarded_candidate_publishes_only_a_completed_watermark([Values] bool stable)
    {
        Block best = FullBlock();
        BlockToProduce candidate = new(best.Header) { ArrivalWatermark = new(best.Header, Prague.Instance, new BlocksConfig()) };
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        BuildCall(producer, IBlockProducer.Flags.None).Returns(call =>
        {
            PayloadImprovementTracer tracer = (PayloadImprovementTracer)call.Arg<IBlockTracer>();
            tracer.Discarded = true;
            tracer.DiscardedWatermark = stable ? candidate.ArrivalWatermark : null;
            return Task.FromResult<Block?>(null);
        });
        using BlockImprovementContext context = new(best, producer, TimePerSlot, ParentHeader, Attributes, DateTimeOffset.UtcNow,
            UInt256.Zero, new(new CancellationTokenSource()));
        try
        {
            Block? result = await context.ImprovementTask.WaitAsync(WaitTimeout);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.SameAs(best));
                Assert.That(context.ArrivalWatermark, Is.SameAs(stable ? candidate.ArrivalWatermark : null));
            }
        }
        finally { context.CancelOngoingImprovements(); }
    }

    [Test]
    public async Task Slot_expiry_detaches_pool_events_while_the_builder_is_still_running()
    {
        ITxPool pool = Substitute.For<ITxPool>();
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        TaskCompletionSource<Block?> stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BuildCall(producer, IBlockProducer.Flags.None).Returns(stalled.Task);
        using TestPayloadPreparationService service = new(producer, pool, new BlockImprovementContextFactory(producer, TimePerSlot),
            Substitute.For<ITimerFactory>(), LimboLogs.Instance, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(1));
        SharedCancellationTokenSource round = new(new CancellationTokenSource());
        try
        {
            service.Improve("payload", round);
            Assert.That(() => pool.ReceivedCalls().Any(c => c.GetMethodInfo().Name == "remove_NewPending"), Is.True.After(5000, 10));
            Assert.That(round.IsCancellationRequested, Is.False);
        }
        finally
        {
            stalled.TrySetResult(null);
            await service.Stored("payload")!.ImprovementTask.WaitAsync(WaitTimeout);
            round.CancelAndDispose();
        }
    }

    [TestCase(1, 1, true)]
    [TestCase(1, 0, false)]
    [TestCase(2, 1, false)]
    public void Blob_arrivals_can_repack_a_full_block_within_the_producer_limit(int count, int blobFeeCap, bool rebuild)
    {
        BlockHeader header = Build.A.BlockHeader.WithGasLimit(21000).WithGasUsed(21000).WithBaseFee(10).WithExcessBlobGas(0).TestObject;
        Transaction included = Build.A.Transaction.WithGasPrice(30).WithHash(TestItem.KeccakA).TestObject;
        BlockMarginalWatermark watermark = new(header, Prague.Instance, new BlocksConfig { BlockProductionBlobLimit = 1 });
        watermark.Observe(included);
        watermark.Complete(new BlockToProduce(header), [included], false);

        Transaction arrival = Build.A.Transaction.WithType(TxType.Blob).WithMaxFeePerGas(11)
            .WithMaxFeePerBlobGas((ulong)blobFeeCap).WithBlobVersionedHashes(count).TestObject;
        Assert.That(watermark.MayImprove(arrival, true), Is.EqualTo(rebuild));
    }

    [Test]
    public void A_lower_tip_transaction_must_fit_the_gas_and_access_list_budgets([Values] bool stateGasFits, [Values] bool senderInAccessList)
    {
        BlockHeader header = Build.A.BlockHeader.WithGasLimit(42000).WithBaseFee(10).TestObject;
        header.GasUsedPerDimension = (21000, stateGasFits ? 21000UL : 21001UL);
        Transaction included = Build.A.Transaction.WithGasPrice(30).WithHash(TestItem.KeccakA).TestObject;
        BlockMarginalWatermark watermark = new(header, Amsterdam.Instance, new BlocksConfig());
        watermark.Observe(included);
        watermark.Complete(new BlockToProduce(header), [included], false);
        BlockAccessListAtIndex slice = new();
        slice.RecordReadAndGet(TestItem.AddressA);
        GeneratedBlockAccessList accessList = new();
        accessList.Merge(slice);
        watermark.RecordFullAccessList(accessList);
        accessList.Clear();

        Transaction arrival = Build.A.Transaction.WithGasPrice(11).WithGasLimit(21000)
            .WithSenderAddress(senderInAccessList ? TestItem.AddressA : TestItem.AddressB).TestObject;
        Assert.That(watermark.MayImprove(arrival, true), Is.EqualTo(stateGasFits && senderInAccessList));
    }

    [Test]
    [CancelAfter(30000)]
    public async Task Full_payload_rebuilds_once_for_a_higher_bid_after_eight_separate_lower_bids()
    {
        const int lowerBids = 8;
        int arrival = 0;
        ITxPool pool = Substitute.For<ITxPool>();
        Transaction included = Build.A.Transaction.WithGasPrice(30).WithHash(TestItem.KeccakA).TestObject;
        BlockHeader header = Build.A.BlockHeader.WithGasLimit(21000).WithGasUsed(21000).WithBaseFee(10).TestObject;
        BlockToProduce full = new(header, [(MempoolTransaction)included], []);
        full.ArrivalWatermark = new(header, Prague.Instance, new BlocksConfig());
        full.ArrivalWatermark.Observe(included);
        full.ArrivalWatermark.Complete(full, [included], false);

        ConcurrentQueue<int> unfilteredCalls = new(), gatedCalls = new();
        using SemaphoreSlim unfilteredBuilt = new(0), gatedBuilt = new(0);
        using TestPayloadPreparationService unfiltered = StartProducer(new Block(header, [included], []), unfilteredCalls, unfilteredBuilt);
        using TestPayloadPreparationService gated = StartProducer(full, gatedCalls, gatedBuilt);
        await WaitForBuild(unfilteredBuilt);
        await WaitForBuild(gatedBuilt);

        for (int i = 1; i <= lowerBids + 1; i++)
        {
            Volatile.Write(ref arrival, i);
            Transaction tx = Build.A.Transaction.WithSenderAddress(Address.FromNumber((uint)(1000 + i)))
                .WithGasPrice(i <= lowerBids ? 11UL : 31UL).TestObject;
            pool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(pool, new TxEventArgs(tx) { ChangesOnlySenderTail = true });
            // Separate scheduling windows: the unfiltered producer begins a build before the next admission.
            await WaitForBuild(unfilteredBuilt);
        }
        await WaitForBuild(gatedBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unfilteredCalls.ToArray(), Is.EqualTo(Enumerable.Range(0, lowerBids + 2)));
            Assert.That(gatedCalls.ToArray(), Is.EqualTo(new[] { 0, lowerBids + 1 }));
        }

        TestPayloadPreparationService StartProducer(Block result, ConcurrentQueue<int> calls, SemaphoreSlim built)
        {
            IBlockProducer producer = Substitute.For<IBlockProducer>();
            BuildCall(producer, IBlockProducer.Flags.PrepareEmptyBlock).Returns(Task.FromResult<Block?>(Build.A.Block.TestObject));
            BuildCall(producer, IBlockProducer.Flags.None).Returns(_ =>
            {
                calls.Enqueue(Volatile.Read(ref arrival));
                built.Release();
                return Task.FromResult<Block?>(result);
            });
            TestPayloadPreparationService service = new(producer, pool, new BlockImprovementContextFactory(producer, TimePerSlot),
                Substitute.For<ITimerFactory>(), LimboLogs.Instance, TimePerSlot, TimeSpan.FromMilliseconds(1));
            service.StartPreparingPayload(ParentHeader, Attributes);
            return service;
        }

        static async Task WaitForBuild(SemaphoreSlim signal) =>
            Assert.That(await signal.WaitAsync(WaitTimeout), Is.True, "the producer did not begin its next build");
    }

    private static (MockBlockImprovementContext Context, SharedCancellationTokenSource Cts) CreateRound(DateTimeOffset startDateTime, Action? onCancelling = null)
    {
        SharedCancellationTokenSource cts = new(new CancellationTokenSource());
        return (new MockBlockImprovementContext(Build.A.Block.TestObject, startDateTime, cts, onCancelling: onCancelling), cts);
    }

    private static void AssertLaterRoundUntouched(TestPayloadPreparationService service, string payloadId, MockBlockImprovementContext laterContext, SharedCancellationTokenSource laterRound)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.Stored(payloadId), Is.SameAs(laterContext));
            Assert.That(laterContext.Disposed, Is.False);
            Assert.That(laterRound.IsCancellationRequested, Is.False);
        }
    }

    private static void Retrieve(PayloadPreparationService service, string payloadId) =>
        service.GetPayload(payloadId).AsTask().GetAwaiter().GetResult();

    private static Block FullBlock() =>
        Build.A.Block.WithNumber(1).WithGasUsed(21000).WithTransactions(Build.A.Transaction.TestObject).TestObject;

    /// <summary>A service whose empty block is <paramref name="empty"/> and whose improvement build finishes with <paramref name="build"/>.</summary>
    private static TestPayloadPreparationService CreateLateBuildService(bool boost, Block? empty, Task<Block?> build, IBoostRelay relay)
    {
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        producer.BuildBlock(Arg.Any<BlockHeader>(), Arg.Any<IBlockTracer>(), Arg.Any<PayloadAttributes>(), IBlockProducer.Flags.PrepareEmptyBlock, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Block?>(empty));
        // A build past its last cancellation check finishes anyway.
        producer.BuildBlock(Arg.Any<BlockHeader>(), Arg.Any<IBlockTracer>(), Arg.Any<PayloadAttributes>(), IBlockProducer.Flags.None, Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(build);
        relay.GetPayloadAttributes(Arg.Any<PayloadAttributes>(), Arg.Any<CancellationToken>())
            .Returns(new BoostPayloadAttributes { Timestamp = Attributes.Timestamp, PrevRandao = Attributes.PrevRandao, SuggestedFeeRecipient = Attributes.SuggestedFeeRecipient });
        IBlockImprovementContextFactory factory = boost
            ? new BoostBlockImprovementContextFactory(producer, TimePerSlot, relay, Substitute.For<IStateReader>())
            : new BlockImprovementContextFactory(producer, TimePerSlot);
        return new TestPayloadPreparationService(producer, Substitute.For<ITxPool>(),
            factory, Substitute.For<ITimerFactory>(), LimboLogs.Instance, TimePerSlot, TimeSpan.FromMilliseconds(1));
    }

    private static void SetRaceSeams(IBlockImprovementContext context, Action passedDisposedCheck, Action pinning)
    {
        switch (context)
        {
            case BlockImprovementContext plain:
                plain.PassedDisposedCheck = passedDisposedCheck;
                plain.Pinning = pinning;
                break;
            case BoostBlockImprovementContext boost:
                boost.PassedDisposedCheck = passedDisposedCheck;
                boost.Pinning = pinning;
                break;
            default:
                Assert.Fail($"Unexpected context {context.GetType().Name}");
                break;
        }
    }

    private static TestPayloadPreparationService CreateService(IBlockImprovementContextFactory factory, ILogManager? logManager = null)
    {
        IBlockProducer blockProducer = Substitute.For<IBlockProducer>();
        blockProducer
            .BuildBlock(Arg.Any<BlockHeader>(), Arg.Any<IBlockTracer>(), Arg.Any<PayloadAttributes>(), Arg.Any<IBlockProducer.Flags>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Block?>(Build.A.Block.TestObject));
        blockProducer
            .BuildBlock(Arg.Any<BlockHeader>(), Arg.Any<IBlockTracer>(), Arg.Any<PayloadAttributes>(), Arg.Any<IBlockProducer.Flags>(), Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Block?>(Build.A.Block.TestObject));

        ITxPool txPool = Substitute.For<ITxPool>();
        int subscriptions = 0;
        txPool.NewPending += Arg.Do<EventHandler<TxEventArgs>>(handler =>
        {
            if (Interlocked.Increment(ref subscriptions) == 1) handler(txPool, new(Build.A.Transaction.TestObject));
        });

        return new TestPayloadPreparationService(
            blockProducer,
            txPool,
            factory,
            Substitute.For<ITimerFactory>(),
            logManager ?? LimboLogs.Instance,
            TimePerSlot,
            TimeSpan.FromMilliseconds(1));
    }

    private static TestPayloadPreparationService CreateService(IBlockProducer producer) =>
        new(producer, Substitute.For<ITxPool>(), new BlockImprovementContextFactory(producer, TimePerSlot),
            Substitute.For<ITimerFactory>(), LimboLogs.Instance, TimePerSlot, TimeSpan.FromMilliseconds(1));

    private static Task<Block?> BuildCall(IBlockProducer producer, IBlockProducer.Flags flags, Action<CancellationToken>? onToken = null) =>
        flags == IBlockProducer.Flags.None
            ? producer.BuildBlock(Arg.Any<BlockHeader>(), Arg.Any<IBlockTracer>(), Arg.Any<PayloadAttributes>(), flags,
                onToken is null ? Arg.Any<CancellationToken>() : Arg.Do(onToken), Arg.Any<CancellationToken>())
            : producer.BuildBlock(Arg.Any<BlockHeader>(), Arg.Any<IBlockTracer>(), Arg.Any<PayloadAttributes>(), flags,
                onToken is null ? Arg.Any<CancellationToken>() : Arg.Do(onToken));

    [Test]
    [CancelAfter(30000)]
    public async Task StartPreparingPayload_does_not_wait_for_the_empty_block()
    {
        Block empty = Build.A.Block.WithNumber(1).WithTransactions(Build.A.Transaction.TestObject).TestObject;
        TaskCompletionSource<Block?> emptyBuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        BuildCall(producer, IBlockProducer.Flags.PrepareEmptyBlock)
            .Returns(emptyBuild.Task);
        BuildCall(producer, IBlockProducer.Flags.None)
            .Returns(new TaskCompletionSource<Block?>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        using TestPayloadPreparationService service = CreateService(producer);

        try
        {
            string payloadId = await Task.Run(() => service.StartPreparingPayload(ParentHeader, Attributes)).WaitAsync(WaitTimeout);
            ValueTask<IBlockProductionContext?> payload = service.GetPayload(payloadId);
            bool waitedForEmptyBlock = !payload.IsCompleted;
            emptyBuild.SetResult(empty);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(waitedForEmptyBlock, Is.True);
                Assert.That((await payload)?.CurrentBestBlock, Is.SameAs(empty));
            }
        }
        finally
        {
            emptyBuild.TrySetResult(empty);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task Failed_empty_block_still_starts_the_improvement()
    {
        Block improved = Build.A.Block.WithNumber(1).WithTransactions(Build.A.Transaction.TestObject).TestObject;
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        BuildCall(producer, IBlockProducer.Flags.PrepareEmptyBlock)
            .Returns(Task.FromException<Block?>(new InvalidOperationException()));
        BuildCall(producer, IBlockProducer.Flags.None)
            .Returns(improved);
        using TestPayloadPreparationService service = CreateService(producer);

        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);

        Assert.That((await service.GetPayload(payloadId, skipCancel: true))?.CurrentBestBlock, Is.SameAs(improved));
    }

    [Test]
    [CancelAfter(30000)]
    public async Task Cancel_or_dispose_stops_a_build_whose_empty_block_is_pending([Values] bool dispose)
    {
        TaskCompletionSource<Block?> emptyBuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<CancellationToken> emptyBuildToken = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        BuildCall(producer, IBlockProducer.Flags.PrepareEmptyBlock, t => emptyBuildToken.TrySetResult(t))
            .Returns(emptyBuild.Task);
        using TestPayloadPreparationService service = CreateService(producer);

        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);
        CancellationToken token = await emptyBuildToken.Task.WaitAsync(WaitTimeout);
        if (dispose) service.Dispose();
        else service.CancelBlockProduction(payloadId);
        bool emptyBuildCancelled = token.IsCancellationRequested;
        emptyBuild.SetResult(Build.A.Block.WithNumber(1).TestObject);
        IBlockProductionContext? payload = await service.GetPayload(payloadId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(emptyBuildCancelled, Is.True);
            Assert.That(payload, Is.Null);
            Assert.That(service.Stored(payloadId), Is.Null);
            _ = BuildCall(producer.DidNotReceive(), IBlockProducer.Flags.None);
        }
    }

    /// <summary>A cancelled build reads the state until its next cancellation check, so the state must not be closed before it returns.</summary>
    [Test]
    [CancelAfter(30000)]
    public async Task Stop_cancels_and_waits_for_a_running_build([Values] bool emptyBlockPending, [Values] bool cancelledBefore)
    {
        Block block = Build.A.Block.WithNumber(1).TestObject;
        TaskCompletionSource<Block?> build = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<CancellationToken> buildToken = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        if (!emptyBlockPending) BuildCall(producer, IBlockProducer.Flags.PrepareEmptyBlock).Returns(block);
        BuildCall(producer, emptyBlockPending ? IBlockProducer.Flags.PrepareEmptyBlock : IBlockProducer.Flags.None, t => buildToken.TrySetResult(t))
            .Returns(build.Task);
        using TestPayloadPreparationService service = CreateService(producer);

        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);
        CancellationToken token = await buildToken.Task.WaitAsync(WaitTimeout);
        if (cancelledBefore) service.CancelBlockProduction(payloadId);
        Task stop = service.StopAsync();
        bool cancelled = token.IsCancellationRequested;
        bool stoppedDuringBuild = await Task.WhenAny(stop, Task.Delay(200)) == stop;
        build.SetResult(block);
        await stop.WaitAsync(WaitTimeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelled, Is.True);
            Assert.That(stoppedDuringBuild, Is.False);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task Dispose_before_publishing_the_context_leaves_nothing_stored()
    {
        RecordingBlockImprovementContextFactory factory = new();
        using TestPayloadPreparationService service = CreateService(factory);
        factory.OnContextCreated = () => service.Dispose();

        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);
        await service.GetPayload(payloadId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(factory.Contexts, Has.Count.EqualTo(1));
            Assert.That(service.Stored(payloadId), Is.Null);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task StartPreparingPayload_after_dispose_returns_an_id_without_a_payload([Values] bool disposedAfterShutdownRead)
    {
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        producer.BuildBlock(Arg.Any<BlockHeader>(), Arg.Any<IBlockTracer>(), Arg.Any<PayloadAttributes>(), Arg.Any<IBlockProducer.Flags>(), Arg.Any<CancellationToken>())
            .Returns(Build.A.Block.WithNumber(1).TestObject);
        producer.BuildBlock(Arg.Any<BlockHeader>(), Arg.Any<IBlockTracer>(), Arg.Any<PayloadAttributes>(), Arg.Any<IBlockProducer.Flags>(), Arg.Any<CancellationToken>(), Arg.Any<CancellationToken>())
            .Returns(Build.A.Block.WithNumber(1).TestObject);
        using TestPayloadPreparationService service = CreateService(producer);
        FieldInfo shutdownField = typeof(PayloadPreparationService).GetField("_shutdown", BindingFlags.NonPublic | BindingFlags.Instance)!;
        CancellationTokenSource shutdown = (CancellationTokenSource)shutdownField.GetValue(service)!;
        if (disposedAfterShutdownRead)
        {
            // Dispose ran after StartPreparingPayload read the source, so the source is still visible but disposed.
            shutdown.Cancel();
            shutdown.Dispose();
        }
        else
        {
            service.Dispose();
        }

        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);
        shutdownField.SetValue(service, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await service.GetPayload(payloadId), Is.Null);
            _ = BuildCall(producer.DidNotReceive(), IBlockProducer.Flags.None);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task StartPreparingPayload_does_not_build_a_published_payload_again()
    {
        IBlockProducer producer = Substitute.For<IBlockProducer>();
        BuildCall(producer, IBlockProducer.Flags.PrepareEmptyBlock)
            .Returns(Build.A.Block.WithNumber(1).TestObject);
        BuildCall(producer, IBlockProducer.Flags.None)
            .Returns(new TaskCompletionSource<Block?>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        using TestPayloadPreparationService service = CreateService(producer);

        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);
        Assert.That(() => service.Stored(payloadId), Is.Not.Null.After(5000, 10));
        service.StartPreparingPayload(ParentHeader, Attributes);
        await service.GetPayload(payloadId);

        _ = BuildCall(producer.Received(1), IBlockProducer.Flags.PrepareEmptyBlock);
    }

    [Test]
    [CancelAfter(30000)]
    public async Task GetPayload_returns_the_empty_block_immediately_while_a_build_is_in_progress()
    {
        Block empty = Build.A.Block.WithNumber(1).TestObject;
        TaskCompletionSource<Block?> build = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using TestPayloadPreparationService service = CreateLateBuildService(false, empty, build.Task, Substitute.For<IBoostRelay>());
        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);
        await service.WaitForPreparation(payloadId).WaitAsync(WaitTimeout);
        IBlockImprovementContext context = service.Stored(payloadId)!;

        ValueTask<IBlockProductionContext?> payload = service.GetPayload(payloadId);
        bool returnedImmediately = payload.IsCompleted;
        build.SetResult(FullBlock());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(returnedImmediately, Is.True);
            Assert.That((await payload)?.CurrentBestBlock, Is.SameAs(empty));
            Assert.That(context.Disposed, Is.True);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task GetPayload_leaves_a_missing_block_available_for_a_later_request([Values] bool boost)
    {
        TaskCompletionSource<Block?> improvement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using TestPayloadPreparationService service = CreateLateBuildService(boost, null, improvement.Task, Substitute.For<IBoostRelay>());
        string payloadId = service.StartPreparingPayload(ParentHeader, Attributes);
        await service.WaitForPreparation(payloadId).WaitAsync(WaitTimeout);
        IBlockImprovementContext context = service.Stored(payloadId)!;

        ValueTask<IBlockProductionContext?> payload = service.GetPayload(payloadId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.IsCompleted, Is.True);
            Assert.That(await payload, Is.Null);
            Assert.That(context.Disposed, Is.False);
        }

        Block improved = FullBlock();
        improvement.SetResult(improved);
        await context.ImprovementTask.WaitAsync(WaitTimeout);
        string retriedId = service.StartPreparingPayload(ParentHeader, Attributes);
        IBlockProductionContext? retrieved = await service.GetPayload(retriedId);
        IBlockProductionContext? again = await service.GetPayload(retriedId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retriedId, Is.EqualTo(payloadId));
            Assert.That(retrieved?.CurrentBestBlock, Is.SameAs(improved));
            Assert.That(again?.CurrentBestBlock, Is.SameAs(improved));
            Assert.That(context.Disposed, Is.True);
        }
    }

    [Test]
    [CancelAfter(30000)]
    public async Task GetPayload_with_skipCancel_waits_for_the_improvement_when_there_is_no_empty_block()
    {
        using TestPayloadPreparationService service = CreateService(new RecordingBlockImprovementContextFactory());
        TaskCompletionSource<Block?> improvement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Block improved = Build.A.Block.WithTransactions(Build.A.Transaction.TestObject).TestObject;
        BlockProductionSnapshot best = new(null, UInt256.Zero);
        IBlockImprovementContext context = Substitute.For<IBlockImprovementContext>();
        context.Best.Returns(_ => best);
        context.ImprovementTask.Returns(improvement.Task);
        service.Store("payload", context);

        ValueTask<IBlockProductionContext?> payload = service.GetPayload("payload", skipCancel: true);
        bool returnedEarly = payload.IsCompleted;
        best = new(improved, UInt256.One);
        improvement.TrySetResult(improved);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(returnedEarly, Is.False);
            Assert.That((await payload)?.CurrentBestBlock, Is.SameAs(improved));
        }
    }

    [Test]
    [CancelAfter(30000)]
    public void CancelBlockProduction_does_not_wait_for_a_missing_block()
    {
        using TestPayloadPreparationService service = CreateService(new RecordingBlockImprovementContextFactory());
        TaskCompletionSource<Block?> improvement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool disposed = false;
        IBlockImprovementContext context = Substitute.For<IBlockImprovementContext>();
        context.Best.Returns(new BlockProductionSnapshot(null, UInt256.Zero));
        context.ImprovementTask.Returns(improvement.Task);
        context.When(c => c.Dispose()).Do(_ => disposed = true);
        context.When(c => c.DisposeAndCancelOngoingImprovements()).Do(_ => disposed = true);
        service.Store("payload", context);

        service.CancelBlockProduction("payload");

        Assert.That(disposed, Is.True);
    }

    [Test]
    public void Retrieval_prepares_each_large_access_list_for_only_one_consumer()
    {
        if (Environment.ProcessorCount == 1) Assert.Ignore("Background preparation requires a second processor.");
        using TestPayloadPreparationService service = CreateService(Substitute.For<IBlockImprovementContextFactory>());
        PayloadBlockAccessList first = StoreLargeAccessList(service, "first", TestItem.KeccakA, TestItem.AddressA);
        PayloadBlockAccessList second = StoreLargeAccessList(service, "second", TestItem.KeccakB, TestItem.AddressB);

        Retrieve(service, "first");

        Assert.That(() => first.IsDecoded, Is.True.After((int)WaitTimeout.TotalMilliseconds, 10));
        Assert.That(first.TakeDecoded(), Is.Not.Null);
        Assert.That(first.TakeDecoded(), Is.Null);
        // The first job can still hold the single job slot, so a skipped request must not stop a later one.
        Assert.That(() =>
        {
            Retrieve(service, "second");
            return second.IsDecoded;
        }, Is.True.After((int)WaitTimeout.TotalMilliseconds, 10));
        Assert.That(first.TryClaimPreparation(), Is.False);
    }

    [TestCase(24 * 1024, false)]
    [TestCase(64 * 1024, true)]
    public void Retrieval_prepares_only_lists_from_the_background_cutoff(int codeLength, bool prepared)
    {
        if (Environment.ProcessorCount == 1) Assert.Ignore("Background preparation requires a second processor.");
        using TestPayloadPreparationService service = CreateService(Substitute.For<IBlockImprovementContextFactory>());
        PayloadBlockAccessList list = StoreLargeAccessList(service, "payload", TestItem.KeccakA, TestItem.AddressA, codeLength);

        Retrieve(service, "payload");

        // The list is claimed before its decode is queued, so no wait is needed.
        Assert.That(list.TryClaimPreparation(), Is.EqualTo(!prepared));
    }

    private static PayloadBlockAccessList StoreLargeAccessList(TestPayloadPreparationService service, string payloadId, Hash256 blockHash, Address address, int codeLength = 64 * 1024)
    {
        ReadOnlyAccountChanges account = new(address, [], [], [], [], [new CodeChange(1, new byte[codeLength])]);
        byte[] bytes = BlockAccessListDecoder.EncodeToBytes(new ReadOnlyBlockAccessList([account], 1));
        PayloadBlockAccessList commitment = new(bytes, Keccak.Compute(bytes), 1);
        BlockToProduce winner = new(ParentHeader.Clone()) { CommittedTransactions = new([]) { AccessList = commitment } };
        winner.Header.Hash = blockHash;
        service.Store(payloadId, new MockBlockImprovementContext(winner, DateTimeOffset.UtcNow));
        return commitment;
    }

    [Test]
    public void GetCommittedTransactions_looks_up_the_winner_by_its_served_hash()
    {
        using TestPayloadPreparationService service = CreateService(Substitute.For<IBlockImprovementContextFactory>());
        string payloadId = Attributes.GetPayloadId(ParentHeader);
        BlockToProduce winner = new(ParentHeader.Clone()) { CommittedTransactions = new([]) };
        winner.Header.Hash = new(TestItem.KeccakA.ValueHash256);
        service.Store(payloadId, new MockBlockImprovementContext(winner, DateTimeOffset.UtcNow));
        Retrieve(service, payloadId);
        winner.Header.Hash.Bytes.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.GetCommittedTransactions(TestItem.KeccakA), Is.SameAs(winner.CommittedTransactions));
            Assert.That(service.GetCommittedTransactions(winner.Header.Hash), Is.Null);
        }
    }

    private sealed class TestPayloadPreparationService(
        IBlockProducer blockProducer,
        ITxPool txPool,
        IBlockImprovementContextFactory blockImprovementContextFactory,
        ITimerFactory timerFactory,
        ILogManager logManager,
        TimeSpan timePerSlot,
        TimeSpan improvementDelay)
        : PayloadPreparationService(blockProducer, txPool, blockImprovementContextFactory, timerFactory, logManager, timePerSlot, improvementDelay: improvementDelay)
    {
        private int _improvements;

        public Action<int>? BeforeImprove { get; set; }
        public Action<int>? AfterImprove { get; set; }

        public IBlockImprovementContext? Stored(string payloadId) =>
            _payloadStorage.TryGetValue(payloadId, out IBlockImprovementContext? context) ? context : null;

        public void Store(string payloadId, IBlockImprovementContext context) => _payloadStorage[payloadId] = context;

        public void Remove(string payloadId) => _payloadStorage.TryRemove(payloadId, out _);

        public void Improve(string payloadId, SharedCancellationTokenSource cts, DateTimeOffset? startDateTime = null) =>
            ImproveBlock(payloadId, ParentHeader, Attributes, Build.A.Block.TestObject, startDateTime ?? DateTimeOffset.UtcNow, UInt256.Zero, cts);

        protected override void ImproveBlock(string payloadId, BlockHeader parentHeader, PayloadAttributes payloadAttributes, Block? currentBestBlock, DateTimeOffset startDateTime, UInt256 currentBlockFees, SharedCancellationTokenSource cts)
        {
            int improvement = Interlocked.Increment(ref _improvements);
            BeforeImprove?.Invoke(improvement);
            base.ImproveBlock(payloadId, parentHeader, payloadAttributes, currentBestBlock, startDateTime, currentBlockFees, cts);
            AfterImprove?.Invoke(improvement);
        }
    }

    /// <summary>
    /// A context whose build lands, unless disposed, right after <see cref="Best"/> is read for the second time:
    /// the read getPayload hands out when the build has completed.
    /// </summary>
    private sealed class BuildLandingAfterSecondReadContext(Block current, Block late) : IBlockImprovementContext
    {
        private BlockProductionSnapshot _best = new(current, UInt256.Zero);
        private int _reads;

        public BlockProductionSnapshot Best
        {
            get
            {
                BlockProductionSnapshot best = _best;
                if (++_reads == 2 && !Disposed) _best = new(late, UInt256.Zero);
                return best;
            }
        }

        public Task<Block?> ImprovementTask { get; } = Task.FromResult<Block?>(current);
        public bool Disposed { get; private set; }
        public DateTimeOffset StartDateTime { get; } = DateTimeOffset.UtcNow;
        public void CancelOngoingImprovements() { }
        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingBlockImprovementContextFactory : IBlockImprovementContextFactory
    {
        private readonly List<IBlockImprovementContext> _contexts = [];

        public Action? OnFirstContextDispose { get; set; }
        public Action? OnFirstContextCancelling { get; set; }

        /// <summary>Invoked once a context has been created, before the service gets a chance to publish it.</summary>
        public Action? OnContextCreated { get; set; }

        public IReadOnlyList<IBlockImprovementContext> Contexts
        {
            get
            {
                lock (_contexts)
                {
                    return _contexts.ToArray();
                }
            }
        }

        public IBlockImprovementContext StartBlockImprovementContext(Block? currentBestBlock, BlockHeader parentHeader, PayloadAttributes payloadAttributes, DateTimeOffset startDateTime, UInt256 currentBlockFees, SharedCancellationTokenSource cts)
        {
            MockBlockImprovementContext context;
            lock (_contexts)
            {
                bool isFirst = _contexts.Count == 0;
                context = new(
                    currentBestBlock,
                    startDateTime,
                    cts,
                    isFirst ? () => OnFirstContextDispose?.Invoke() : null,
                    isFirst ? () => OnFirstContextCancelling?.Invoke() : null);
                _contexts.Add(context);
            }

            OnContextCreated?.Invoke();
            return context;
        }
    }
}
