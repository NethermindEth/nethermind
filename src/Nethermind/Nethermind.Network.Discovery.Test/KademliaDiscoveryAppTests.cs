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
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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

    [Test]
    public async Task StopAsync_WaitsForLookupsButNotForTheirConsumer()
    {
        await using TestKademliaDiscoveryApp app = new();
        EndlessNodeSource nodeSource = new();
        app.UseNodeSource(nodeSource);
        await app.StartAsync();
        await using IAsyncEnumerator<Node> nodes = app.DiscoverNodes(CancellationToken.None).GetAsyncEnumerator();
        Assert.That(await nodes.MoveNextAsync(), Is.True);

        await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(nodeSource.Ended, Is.True);
    }

    private sealed class EndlessNodeSource : IKademliaNodeSource
    {
        private volatile bool _ended;

        public bool Ended => _ended;

        public async IAsyncEnumerable<Node> DiscoverNodes([EnumeratorCancellation] CancellationToken token)
        {
            try
            {
                while (true)
                {
                    yield return new Node(TestItem.PublicKeyA, "8.8.4.4", 30303);
                }
            }
            finally
            {
                // Time for a stop that does not wait for this source to finish first.
                await Task.Delay(100, CancellationToken.None);
                _ended = true;
            }
        }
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

        public void UseNodeSource(IKademliaNodeSource nodeSource)
            => UseKademliaServices(nodeSource, Substitute.For<IKademlia<PublicKey, Node>>());

        public void ActivateChannel() => OnChannelActivated();

        public void AllowInitialization() => ContinueInitialization.TrySetResult();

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
