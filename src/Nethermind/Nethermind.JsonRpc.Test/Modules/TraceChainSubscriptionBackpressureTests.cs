// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

[TestFixture]
public class TraceChainSubscriptionBackpressureTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Same_connection_waits_before_renting_and_releases_after_failure(bool cancelOwner)
    {
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        BlockingRentalPool firstPool = new();
        BlockingRentalPool secondPool = new();
        using TraceChainSubscription first = CreateSubscription(client, firstPool);
        using TraceChainSubscription second = CreateSubscription(client, secondPool);
        using CancellationTokenSource firstCancellation = new();
        using CancellationTokenSource secondCancellation = new();

        Task<bool> firstReplay = Replay(first, firstCancellation.Token);
        await firstPool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<bool> secondReplay = Replay(second, secondCancellation.Token);
        try
        {
            Assert.That(secondPool.Entered.Task.IsCompleted, Is.False);
            if (cancelOwner)
            {
                firstCancellation.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () => await firstReplay.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                firstPool.Release.SetResult();
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await firstReplay.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            await secondPool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            firstCancellation.Cancel();
            secondCancellation.Cancel();
            await ObserveReplay(firstReplay);
            await ObserveReplay(secondReplay);
        }
    }

    [Test]
    public async Task Cancelled_waiter_does_not_release_the_active_blocks_permit()
    {
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        BlockingRentalPool ownerPool = new();
        BlockingRentalPool waiterPool = new();
        BlockingRentalPool nextPool = new();
        using TraceChainSubscription owner = CreateSubscription(client, ownerPool);
        using TraceChainSubscription waiter = CreateSubscription(client, waiterPool);
        using TraceChainSubscription next = CreateSubscription(client, nextPool);
        using CancellationTokenSource cancellation = new();
        using CancellationTokenSource waiterCancellation = new();
        Task<bool> ownerReplay = Replay(owner, cancellation.Token);
        await ownerPool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<bool> waiterReplay = Replay(waiter, waiterCancellation.Token);
        waiterCancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await waiterReplay.WaitAsync(TimeSpan.FromSeconds(5)));
        Task<bool> nextReplay = Replay(next, cancellation.Token);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(waiterPool.Entered.Task.IsCompleted, Is.False);
                Assert.That(nextPool.Entered.Task.IsCompleted, Is.False);
            }
        }
        finally
        {
            cancellation.Cancel();
            await ObserveReplay(ownerReplay);
            await ObserveReplay(nextReplay);
        }
    }

    [Test]
    public async Task Different_connections_can_rent_independently()
    {
        BlockingRentalPool firstPool = new();
        BlockingRentalPool secondPool = new();
        using TraceChainSubscription first = CreateSubscription(Substitute.For<IJsonRpcDuplexClient>(), firstPool);
        using TraceChainSubscription second = CreateSubscription(Substitute.For<IJsonRpcDuplexClient>(), secondPool);
        using CancellationTokenSource cancellation = new();
        Task<bool> firstReplay = Replay(first, cancellation.Token);
        Task<bool> secondReplay = Replay(second, cancellation.Token);
        try
        {
            await Task.WhenAll(firstPool.Entered.Task, secondPool.Entered.Task).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            cancellation.Cancel();
            await ObserveReplay(firstReplay);
            await ObserveReplay(secondReplay);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Only_closed_connection_send_disposal_is_translated_to_cancellation(bool closed)
    {
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        client.IsClosed.Returns(closed);
        client.SendJsonRpcResult(Arg.Any<JsonRpcResult>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<int>(new ObjectDisposedException("socket")));
        using TraceChainSubscription subscription = CreateSubscription(client, new BlockingRentalPool());

        if (closed)
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await subscription.SendAsync(new TraceChainBlock(1, TestItem.KeccakA, []), CancellationToken.None));
        else
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await subscription.SendAsync(new TraceChainBlock(1, TestItem.KeccakA, []), CancellationToken.None));
    }

    private static TraceChainSubscription CreateSubscription(IJsonRpcDuplexClient client, BlockingRentalPool pool)
    {
        TraceChainSubscription subscription = new(client, Substitute.For<ISubscriptionRegistration>(), LimboLogs.Instance,
            static (_, _) => Task.CompletedTask);
        subscription.ConfigureRental(pool, static _ => throw new AssertionException("No rental should succeed."));
        return subscription;
    }

    private static Task<bool> Replay(TraceChainSubscription subscription, CancellationToken token) =>
        subscription.ReplayBlockAsync(Build.A.Block.TestObject, new TraceChainOptions(), new GethTraceOptions(), token);

    private static async Task ObserveReplay(Task<bool> replay)
    {
        try
        {
            await replay.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
            // Every blocked test replay is cancelled during cleanup.
        }
        catch (InvalidOperationException)
        {
            // The test pool fails instead of producing a module.
        }
    }

    private sealed class BlockingRentalPool : IExclusiveRpcModulePool
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SupportsExclusiveRental => true;

        public async ValueTask<IRpcModule> RentExclusive(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            throw new InvalidOperationException("Test rental failure.");
        }
    }
}
