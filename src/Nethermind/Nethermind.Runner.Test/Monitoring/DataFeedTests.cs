// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Runner.Monitoring;
using Nethermind.Specs.Forks;
using Nethermind.Synchronization.Peers;
using Nethermind.TxPool;
using NSubstitute;
using NSubstitute.Core;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Monitoring;

[NonParallelizable]
public class DataFeedTests
{
    [SetUp]
    public void Setup() => SubstitutionContext.Current?.ThreadContext?.DequeueAllArgumentSpecifications();

    [Test]
    public async Task Does_not_prepare_system_stats_without_subscribers()
    {
        using CancellationTokenSource lifetime = new();
        lifetime.Cancel();

        IMainProcessingContext mainProcessingContext = Substitute.For<IMainProcessingContext>();

        using DataFeed dataFeed = new(
            Substitute.For<ITxPool>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            mainProcessingContext,
            LimboLogs.Instance,
            lifetime.Token);

        byte[]? data = await dataFeed.GetStatsTask(delayMs: 0);

        Assert.That(data, Is.Null);
    }

    [Test]
    public async Task Processing_feed_does_not_start_after_lifetime_cancellation()
    {
        CancellationToken lifetimeToken;
        using (CancellationTokenSource lifetime = new())
        {
            lifetime.Cancel();
            lifetimeToken = lifetime.Token;
        }

        IMainProcessingContext mainProcessingContext = Substitute.For<IMainProcessingContext>();
        using DataFeed dataFeed = new(
            Substitute.For<ITxPool>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptFinder>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISyncPeerPool>(),
            mainProcessingContext,
            LimboLogs.Instance,
            lifetimeToken);
        using RecordingResponseBody responseBody = new();
        DefaultHttpContext context = new();
        context.Request.QueryString = new QueryString("?events=processed");
        context.Response.Body = responseBody;

        await dataFeed.ProcessingFeedAsync(context, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lifetimeToken.IsCancellationRequested, Is.True);
            Assert.That(context.Response.ContentType, Is.Null);
            Assert.That(responseBody.EventCount("event:"), Is.Zero);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Processing_feed_stops_when_shared_lifetime_is_cancelled(CancellationToken cancellationToken)
    {
        await using FeedHarness harness = await FeedHarness.OpenAsync("?events=processed", cancellationToken);

        await harness.ResponseBody.ProcessedWritten.Task.WaitAsync(cancellationToken);
        await harness.CancelLifetimeAndWaitAsync(cancellationToken);

        Assert.That(harness.SubscriberCounts, Is.All.EqualTo(0));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task MapDataFeeds_uses_legacy_dependencies_and_stops_standalone_feed(CancellationToken cancellationToken)
    {
        IBlockProcessingQueue processingQueue = Substitute.For<IBlockProcessingQueue>();
        IMainProcessingContext mainProcessingContext = Substitute.For<IMainProcessingContext>();
        mainProcessingContext.BlockProcessingQueue.Returns(processingQueue);
        ApplicationLifetime lifetime = new(Substitute.For<Microsoft.Extensions.Logging.ILogger<ApplicationLifetime>>());
        LineInterceptingTextWriter? installedConsoleWriter = InstallConsoleWriterIfMissing();

        try
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddRouting();
            builder.Services.AddSingleton(Substitute.For<ITxPool>());
            builder.Services.AddSingleton(Substitute.For<ISpecProvider>());
            builder.Services.AddSingleton(Substitute.For<IReceiptFinder>());
            builder.Services.AddSingleton(Substitute.For<IBlockTree>());
            builder.Services.AddSingleton(Substitute.For<ISyncPeerPool>());
            builder.Services.AddSingleton(mainProcessingContext);
            await using WebApplication application = builder.Build();

            Task? feed = null;
            using CancellationTokenSource requestCancellation = new();
            using RecordingResponseBody responseBody = new();
            try
            {
                application.MapDataFeeds(lifetime, localLogFeedEnabled: false);
                Assert.That(application.Services.GetService<DataFeedFactory>(), Is.Null);

                RouteEndpoint endpoint = ((IEndpointRouteBuilder)application).DataSources
                    .SelectMany(static source => source.Endpoints)
                    .OfType<RouteEndpoint>()
                    .Single(item => item.RoutePattern.RawText == "data/events");
                DefaultHttpContext request = new()
                {
                    RequestServices = application.Services,
                    RequestAborted = requestCancellation.Token,
                };
                request.Request.QueryString = new QueryString("?events=processed");
                request.Response.Body = responseBody;
                feed = endpoint.RequestDelegate!(request);

                Assert.That(feed.IsCompleted, Is.False);
                processingQueue.Received(1).NewProcessingStatistics += Arg.Any<EventHandler<BlockStatistics>>();

                lifetime.StopApplication();
                await feed.WaitAsync(cancellationToken);
                processingQueue.Received(1).NewProcessingStatistics -= Arg.Any<EventHandler<BlockStatistics>>();
            }
            finally
            {
                requestCancellation.Cancel();
                lifetime.StopApplication();
                if (feed is not null) await feed.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
        }
        finally
        {
            if (installedConsoleWriter is not null)
            {
                ConsoleWriterField.SetValue(null, null);
                installedConsoleWriter.Dispose();
            }
        }
    }

    [TestCase(null, "processed,log,forkChoice,txLinks,system,peers")]
    [TestCase("", "processed,log,forkChoice,txLinks,system,peers")]
    [TestCase("processed", "processed")]
    [TestCase(" Processed , forkchoice,processed", "processed,forkChoice")]
    [TestCase("nodeData,bogus", "processed,log,forkChoice,txLinks,system,peers")]
    public void Requested_events_resolve_to_streamed_entry_types(string? events, string expected) =>
        Assert.That(string.Join(',', DataFeed.ParseRequestedEvents(events)), Is.EqualTo(expected));

    [TestCase(null, "processed,forkChoice,txLinks,system,peers")]
    [TestCase("log,processed", "processed")]
    [TestCase("log", "")]
    public void Console_events_are_excluded_when_unavailable(string? events, string expected) =>
        Assert.That(string.Join(',', DataFeed.ParseRequestedEvents(events, includeLogs: false)), Is.EqualTo(expected));

    [Test]
    [CancelAfter(30_000)]
    public async Task Remote_dashboard_subscriber_receives_no_console_backlog(CancellationToken cancellationToken)
    {
        await using FeedHarness harness = await FeedHarness.OpenAsync("?events=processed,log", cancellationToken,
            localLogFeedEnabled: true, remoteAddress: IPAddress.Parse("192.0.2.1"));
        await harness.CloseFeedAsync(cancellationToken);

        Assert.That(harness.ResponseBody.EventCount("event: log"), Is.Zero);
    }

    [Test]
    public void Channel_subscription_stops_when_cancelled_before_data_arrives()
    {
        TaskCompletionSource<byte[]> source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<DataFeed.ChannelEntry> channel = Channel.CreateUnbounded<DataFeed.ChannelEntry>();
        using CancellationTokenSource cancellation = new();

        Task subscription = DataFeed.ChannelSubscribe(
            DataFeed.EntryType.system,
            () => source.Task,
            channel,
            cancellation.Token);

        cancellation.Cancel();

        Assert.That(async () => await subscription.WaitAsync(TimeSpan.FromSeconds(1)), Throws.Nothing);
    }

    [Test]
    public void Fork_choice_receipt_preserves_status_fees_and_logs([Values] bool legacy)
    {
        TxReceipt receipt = new()
        {
            GasUsed = 21_000,
            EffectiveGasPrice = 5,
            ContractAddress = TestItem.AddressA,
            StatusCode = 1,
            PostTransactionState = legacy ? TestItem.KeccakA : null,
            Logs = legacy ? null : [new LogEntry(TestItem.AddressB, [1], [TestItem.KeccakB])]
        };
        TxGasInfo gas = legacy ? default : new TxGasInfo(7, 11, 13);

        DataFeed.ReceiptForWeb result = DataFeed.ReceiptForWeb.FromReceipt(receipt, gas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GasUsed, Is.EqualTo(receipt.GasUsed));
            Assert.That(result.ContractAddress, Is.EqualTo(receipt.ContractAddress));
            Assert.That(result.Status, Is.EqualTo(legacy ? (long?)null : 1));
            Assert.That(result.EffectiveGasPrice, Is.EqualTo(gas.EffectiveGasPrice ?? receipt.EffectiveGasPrice));
            Assert.That(result.BlobGasPrice, Is.EqualTo(gas.BlobGasPrice ?? UInt256.Zero));
            Assert.That(result.BlobGasUsed, Is.EqualTo(gas.BlobGasUsed ?? 0));
            Assert.That(result.Logs, Has.Length.EqualTo(legacy ? 0 : 1));
            if (!legacy)
            {
                LogEntry expected = receipt.Logs![0];
                Assert.That(result.Logs[0].Address, Is.EqualTo(expected.Address));
                Assert.That(result.Logs[0].Data, Is.EqualTo(expected.Data));
                Assert.That(result.Logs[0].Topics, Is.EqualTo(expected.Topics));
            }
        }
    }

    [TestCase("?events=processed", false)]
    [TestCase(null, true)]
    [CancelAfter(30_000)]
    public async Task Event_subscriptions_only_prepare_requested_data(string? query, bool expectForkChoice, CancellationToken cancellationToken)
    {
        await using FeedHarness harness = await FeedHarness.OpenAsync(query, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.BlockTree.Head!.Number, Is.Zero, "feed readiness must not depend on mining blocks");
            Assert.That(harness.ResponseBody.EventCount("event: processed"), Is.EqualTo(1));
        }

        Block head = harness.BlockTree.Head!;
        object forkChoiceBeforeRaise = harness.ForkChoiceCompletion;
        harness.BlockTree.ForkChoiceUpdated(head.Hash, head.Hash);

        if (expectForkChoice)
        {
            Assert.That(harness.ForkChoiceCompletion, Is.Not.SameAs(forkChoiceBeforeRaise));
            await harness.ResponseBody.ForkChoiceWritten.Task.WaitAsync(cancellationToken);
            harness.ReceiptFinder.Received(1).Get(head, Arg.Any<bool>(), Arg.Any<bool>());
        }
        else
        {
            // The handler swaps the completion source before it queues any work, so an unchanged source proves the
            // raise returned at the subscriber gate with nothing left in flight.
            Assert.That(harness.ForkChoiceCompletion, Is.SameAs(forkChoiceBeforeRaise));
            harness.ReceiptFinder.DidNotReceive().Get(head, Arg.Any<bool>(), Arg.Any<bool>());
        }

        await harness.CloseFeedAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.SubscriberCounts, Is.All.EqualTo(0));
            Assert.That(harness.ResponseBody.EventCount("event: forkChoice"), expectForkChoice ? Is.GreaterThan(0) : Is.Zero);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Failed_fork_choice_preparation_is_skipped_by_subscribers(CancellationToken cancellationToken)
    {
        await using FeedHarness harness = await FeedHarness.OpenAsync(null, cancellationToken);

        Block failing = harness.BlockTree.Head!;
        harness.ReceiptFinder.Get(failing, Arg.Any<bool>(), Arg.Any<bool>()).Throws<InvalidOperationException>();
        harness.BlockTree.ForkChoiceUpdated(failing.Hash, failing.Hash);

        Block next = await harness.BlockchainUtil.AddBlockAndWaitForHead(false, cancellationToken);
        harness.BlockTree.ForkChoiceUpdated(next.Hash, next.Hash);

        await harness.ResponseBody.ForkChoiceWritten.Task.WaitAsync(cancellationToken);
        await harness.CloseFeedAsync(cancellationToken);

        harness.ReceiptFinder.Received(1).Get(failing, Arg.Any<bool>(), Arg.Any<bool>());
        harness.ReceiptFinder.Received(1).Get(next, Arg.Any<bool>(), Arg.Any<bool>());
        Assert.That(harness.ResponseBody.EventCount("event: forkChoice"), Is.EqualTo(1));
    }

    private static readonly FieldInfo ConsoleWriterField =
        typeof(ConsoleHelpers).GetField("_interceptingWriter", BindingFlags.Static | BindingFlags.NonPublic)!;

    // The feed replays recent console lines on connect, which needs the interceptor the runner installs at startup.
    private static LineInterceptingTextWriter? InstallConsoleWriterIfMissing()
    {
        if (ConsoleWriterField.GetValue(null) is not null) return null;

        LineInterceptingTextWriter installed = new(TextWriter.Null);
        ConsoleWriterField.SetValue(null, installed);
        return installed;
    }

    /// <summary>A data feed over the production modules, with substituted receipts and processing statistics, opened as an SSE subscription.</summary>
    private sealed class FeedHarness : IAsyncDisposable
    {
        private readonly IProcessingStats _processingStats = Substitute.For<IProcessingStats>();
        private readonly LineInterceptingTextWriter? _installedConsoleWriter = InstallConsoleWriterIfMissing();
        private readonly IContainer _container;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationTokenSource _feedCancellation = new();
        private readonly DefaultHttpContext _httpContext = new();
        private Task? _feed;

        private FeedHarness(string? query, bool localLogFeedEnabled, IPAddress? remoteAddress)
        {
            ReceiptFinder = Substitute.For<IReceiptFinder>();
            ReceiptFinder.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns([]);
            _container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(Cancun.Instance))
                .AddSingleton<IReceiptFinder>(ReceiptFinder)
                .AddSingleton<IProcessingStats>(_processingStats)
                .Build();
            BlockTree = _container.Resolve<IBlockTree>();
            BlockchainUtil = _container.Resolve<TestBlockchainUtil>();

            DataFeed = new DataFeed(
                _container.Resolve<ITxPool>(),
                _container.Resolve<ISpecProvider>(),
                ReceiptFinder,
                BlockTree,
                _container.Resolve<ISyncPeerPool>(),
                _container.Resolve<IMainProcessingContext>(),
                LimboLogs.Instance,
                _lifetime.Token,
                localLogFeedEnabled);

            _httpContext.Request.QueryString = query is null ? QueryString.Empty : new QueryString(query);
            _httpContext.Connection.RemoteIpAddress = remoteAddress;
            _httpContext.Response.Body = ResponseBody;
        }

        public IBlockTree BlockTree { get; }
        public TestBlockchainUtil BlockchainUtil { get; }
        public IReceiptFinder ReceiptFinder { get; }
        public DataFeed DataFeed { get; }
        public RecordingResponseBody ResponseBody { get; } = new();

        public object ForkChoiceCompletion =>
            typeof(DataFeed).GetField("_forkChoice", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(DataFeed)!;

        public long[] SubscriberCounts =>
            (long[])typeof(DataFeed).GetField("_subscribersByType", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(DataFeed)!;

        /// <summary>Opens the feed for <paramref name="query"/> and returns once a processing report has reached it.</summary>
        public static async Task<FeedHarness> OpenAsync(string? query, CancellationToken cancellationToken,
            bool localLogFeedEnabled = false, IPAddress? remoteAddress = null)
        {
            FeedHarness harness = new(query, localLogFeedEnabled, remoteAddress);
            try
            {
                await harness.StartAsync(cancellationToken);
                return harness;
            }
            catch
            {
                await harness.DisposeAsync();
                throw;
            }
        }

        public async Task CloseFeedAsync(CancellationToken cancellationToken)
        {
            _feedCancellation.Cancel();
            await _feed!.WaitAsync(cancellationToken);
        }

        public async Task CancelLifetimeAndWaitAsync(CancellationToken cancellationToken)
        {
            _lifetime.Cancel();
            await _feed!.WaitAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            _feedCancellation.Cancel();
            try
            {
                if (_feed is not null) await _feed.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                DataFeed.Dispose();
                if (_installedConsoleWriter is not null)
                {
                    ConsoleWriterField.SetValue(null, null);
                    _installedConsoleWriter.Dispose();
                }

                await _container.DisposeAsync();
                ResponseBody.Dispose();
                _feedCancellation.Dispose();
                _lifetime.Dispose();
            }
        }

        private async Task StartAsync(CancellationToken cancellationToken)
        {
            await _container.Resolve<PseudoNethermindRunner>().StartBlockProcessing(cancellationToken);
            _feed = DataFeed.ProcessingFeedAsync(_httpContext, _feedCancellation.Token);

            // The in-memory response writes complete synchronously, so the feed has subscribed before returning.
            Assert.That(_feed.IsCompleted, Is.False, "the feed ended before a processed event reached it");
            _processingStats.NewProcessingStatistics += Raise.Event<EventHandler<BlockStatistics>>(this, new BlockStatistics());
            await ResponseBody.ProcessedWritten.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
    }

    private sealed class RecordingResponseBody : Stream
    {
        private readonly Lock _lock = new();
        private readonly StringBuilder _content = new();

        public TaskCompletionSource ProcessedWritten { get; } = NewSignal();
        public TaskCompletionSource ForkChoiceWritten { get; } = NewSignal();

        public int EventCount(string eventName)
        {
            string content;
            lock (_lock) content = _content.ToString();

            int count = 0;
            int start = 0;
            while ((start = content.IndexOf(eventName, start, StringComparison.Ordinal)) >= 0)
            {
                count++;
                start += eventName.Length;
            }

            return count;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Record(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => Record(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Record(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Record(buffer.Span);
            return ValueTask.CompletedTask;
        }

        private void Record(ReadOnlySpan<byte> buffer)
        {
            lock (_lock)
            {
                _content.Append(Encoding.UTF8.GetString(buffer));
                if (ProcessedWritten.Task.IsCompleted && ForkChoiceWritten.Task.IsCompleted) return;

                string content = _content.ToString();
                if (content.Contains("event: processed\ndata: {", StringComparison.Ordinal)) ProcessedWritten.TrySetResult();
                if (content.Contains("event: forkChoice\ndata: {", StringComparison.Ordinal)) ForkChoiceWritten.TrySetResult();
            }
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
