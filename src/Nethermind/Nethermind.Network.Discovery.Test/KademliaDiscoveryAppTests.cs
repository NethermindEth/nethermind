// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Network.Discovery.Test;

[Parallelizable(ParallelScope.Self)]
[TestFixture]
public class KademliaDiscoveryAppTests
{
    [Test]
    public async Task DisposeAsync_StopsRunningDiscovery()
    {
        TestKademliaDiscoveryApp app = new();

        app.ActivateChannel();
        await app.StartAsync();
        await app.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await app.DisposeAsync();
        await app.DisposeAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(app.Stopped.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(app.StopAsyncCoreCalls, Is.EqualTo(1));
            Assert.That(app.DisposeAsyncCoreCalls, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task DisposeAsync_DisposesCore_WhenStopFails()
    {
        TestKademliaDiscoveryApp app = new(throwOnStop: true);

        app.ActivateChannel();
        await app.StartAsync();
        await app.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.DisposeAsync());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception?.Message, Is.EqualTo("Stop failed"));
            Assert.That(app.Stopped.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(app.StopAsyncCoreCalls, Is.EqualTo(1));
            Assert.That(app.DisposeAsyncCoreCalls, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Activation_WaitsForInitializationAfterChannelActivates()
    {
        await using TestKademliaDiscoveryApp app = new(pauseInitialization: true);
        app.ActivateChannel();

        Task startTask = app.StartAsync();
        await app.InitializationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(app.Started.Task.IsCompleted, Is.False);

        app.AllowInitialization();
        await startTask;
        await app.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Activation_WaitsForChannelAfterInitializationCompletes()
    {
        await using TestKademliaDiscoveryApp app = new();

        await app.StartAsync();
        Assert.That(app.Started.Task.IsCompleted, Is.False);

        app.ActivateChannel();
        await app.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Activation_DoesNotStartAfterStop()
    {
        await using TestKademliaDiscoveryApp app = new();

        await app.StartAsync();
        await app.StopAsync();
        app.ActivateChannel();

        Assert.That(app.Started.Task.IsCompleted, Is.False);
    }

    [TestCase(BucketAddResult.Added, true)]
    [TestCase(BucketAddResult.Refreshed, true)]
    [TestCase(BucketAddResult.Full, false)]
    [TestCase(BucketAddResult.Rejected, false)]
    public async Task AddNodeToDiscovery_reports_only_active_admissions(BucketAddResult result, bool expected)
    {
        await using TestKademliaDiscoveryApp app = new();
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        Node node = new(TestItem.PublicKeyA, "192.0.2.1", 30303);
        kademlia.AddOrRefresh(node).Returns(result);
        app.AttachKademlia(kademlia);

        Assert.That(app.AddNodeToDiscovery(node), Is.EqualTo(expected));
    }

    private sealed class TestKademliaDiscoveryApp(
        bool throwOnStop = false,
        bool pauseInitialization = false) : KademliaDiscoveryApp(
        "test discovery",
        new NetworkConfig { ExternalIp = "127.0.0.1" },
        new FixedIpResolver(new NetworkConfig { ExternalIp = "127.0.0.1" }),
        new ProcessExitSource(CancellationToken.None),
        LimboLogs.Instance.GetClassLogger<TestKademliaDiscoveryApp>())
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource InitializationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TaskCompletionSource ContinueInitialization { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int StopAsyncCoreCalls { get; private set; }

        public int DisposeAsyncCoreCalls { get; private set; }

        public void ActivateChannel() => OnChannelActivated();

        public void AllowInitialization() => ContinueInitialization.TrySetResult();

        public void AttachKademlia(IKademlia<PublicKey, Node> kademlia) =>
            UseKademliaServices(Substitute.For<IKademliaNodeSource>(), kademlia);

        internal override void InitializeChannel(IDatagramSocket socket, Action<PooledUdpReceiveResult> forward)
        {
        }

        internal override void Receive(PooledUdpReceiveResult datagram) => datagram.Dispose();

        protected override async Task Initialize(CancellationToken cancellationToken)
        {
            InitializationStarted.TrySetResult();
            if (pauseInitialization)
            {
                await ContinueInitialization.Task.WaitAsync(cancellationToken);
            }

            await base.Initialize(cancellationToken);
        }

        protected override async Task RunDiscoveryAsync(CancellationToken cancellationToken)
        {
            Started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally
            {
                Stopped.SetResult();
            }
        }

        protected override Task StopAsyncCore()
        {
            StopAsyncCoreCalls++;
            if (throwOnStop)
            {
                throw new InvalidOperationException("Stop failed");
            }

            return Task.CompletedTask;
        }

        protected override ValueTask DisposeAsyncCore()
        {
            DisposeAsyncCoreCalls++;
            return ValueTask.CompletedTask;
        }
    }
}
