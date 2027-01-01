// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Sockets;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Network.Test.RlpxHostIntegrationTests;

namespace Nethermind.Network.Test.Rlpx.Sockets;

[NonParallelizable]
public class RlpxHostTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private bool _diagTracerWasEnabled;

    /// <remarks>
    /// Other tests leave the tracer on, and it makes <see cref="P2P.Session.MarkDisconnected"/> throw for an inbound
    /// session that has not completed its handshake, before the disconnect is reported.
    /// </remarks>
    [SetUp]
    public void DisableDiagTracer()
    {
        _diagTracerWasEnabled = NetworkDiagTracer.IsEnabled;
        NetworkDiagTracer.IsEnabled = false;
    }

    [TearDown]
    public void RestoreDiagTracer() => NetworkDiagTracer.IsEnabled = _diagTracerWasEnabled;

    [Test]
    public async Task Is_the_rlpx_host()
    {
        await using IContainer container = CreateListenerContainer("127.0.0.1", IPAddress.Loopback, GetAvailablePort());
        IRlpxHost host = container.Resolve<IRlpxHost>();
        try
        {
            Assert.That(host, Is.TypeOf<RlpxHost>());
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [TestCase("0.0.0.0", true, false)]
    [TestCase("127.0.0.1", true, false)]
    [TestCase("::1", false, true)]
    [TestCase("::", true, true)]
    public async Task Listens_on_the_configured_address_until_shut_down(string configuredIp, bool acceptsIpv4, bool acceptsIpv6)
    {
        IPAddress address = IPAddress.Parse(configuredIp);
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6)
        {
            Assert.Ignore("IPv6 is not supported on this host.");
        }

        int port = GetAvailablePort(address);
        await using IContainer container = CreateListenerContainer(configuredIp, address, port);
        IRlpxHost host = container.Resolve<IRlpxHost>();
        NetworkListenerState listenerState = container.Resolve<NetworkListenerState>();
        try
        {
            await host.Init();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(listenerState.RlpxAddress, Is.EqualTo(address));
                Assert.That(await CanConnect(AddressFamily.InterNetwork, port), Is.EqualTo(acceptsIpv4));
                Assert.That(await CanConnect(AddressFamily.InterNetworkV6, port), Is.EqualTo(acceptsIpv6));
            }

            await host.Shutdown();
            Assert.That(() => listenerState.RlpxAddress, Is.Null.After(5000, 10));
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task DefaultListener_UsesSupportedFamiliesAndNormalizesIpv4Session()
    {
        int port = GetAvailablePort(IPAddress.Any);
        IPrivilegedIpProvider privilegedIpProvider = Substitute.For<IPrivilegedIpProvider>();
        await using IContainer container = CreateListenerContainer(null, IPAddress.Any, port, privilegedIpProvider: privilegedIpProvider);
        IRlpxHost host = container.Resolve<IRlpxHost>();
        NetworkListenerState listenerState = container.Resolve<NetworkListenerState>();
        TaskCompletionSource<string?> remoteHost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SessionCreated += (_, args) => remoteHost.TrySetResult(args.Session.RemoteHost);
        bool acceptsIpv6 = Socket.OSSupportsIPv6 && !OperatingSystem.IsMacOS();
        try
        {
            await host.Init();

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(listenerState.RlpxAddress, Is.EqualTo(acceptsIpv6 ? IPAddress.IPv6Any : IPAddress.Any));
#pragma warning restore NUnit2045
            Assert.That(await CanConnect(AddressFamily.InterNetwork, port), Is.True);
            Assert.That(await remoteHost.Task.WaitAsync(Timeout), Is.EqualTo(IPAddress.Loopback.ToString()));
            privilegedIpProvider.Received().IsPrivileged(Arg.Is<IPAddress>(ip => ip.Equals(IPAddress.Loopback)));
            Assert.That(await CanConnect(AddressFamily.InterNetworkV6, port), Is.EqualTo(acceptsIpv6));
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task Falls_back_to_ipv4_when_the_widened_bind_fails([Values] bool portInUse)
    {
        if (!Socket.OSSupportsIPv6)
        {
            Assert.Ignore("IPv6 is not supported on this host.");
        }

        using Socket? ipv6Blocker = portInUse ? CreateTcpListenerSocket(IPAddress.IPv6Any, 0) : null;
        int port = ipv6Blocker is null ? GetAvailablePort(IPAddress.Any) : ((IPEndPoint)ipv6Blocker.LocalEndPoint!).Port;
        IStreamListener? failedListener = null;
        IChannelFactory? channelFactory = null;
        if (!portInUse)
        {
            // Fails the IPv6 bind for another reason than the port being taken.
            failedListener = Substitute.For<IStreamListener>();
            failedListener.When(static l => l.Listen(Arg.Any<IPEndPoint>(), Arg.Any<int>()))
                .Do(static _ => throw new SocketException((int)SocketError.AddressFamilyNotSupported));
            channelFactory = Substitute.For<IChannelFactory>();
            channelFactory.CreateStreamListener().Returns(failedListener, new TcpStreamListener(RlpxListener.CreateSocket(IPAddress.Any)));
        }

        TestLogger logger = new() { IsTrace = false, IsDebug = false, IsInfo = false, IsError = false };
        NetworkListenerState listenerState = new(IPAddress.Any, IPAddress.IPv6Any, LimboLogs.Instance);
        await using IContainer container = CreateListenerContainer(null, IPAddress.Any, port, listenerState, channelFactory,
            logManager: new OneLoggerLogManager(new ILogger(logger)));
        IRlpxHost host = container.Resolve<IRlpxHost>();
        try
        {
            await host.Init();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(listenerState.RlpxAddress, Is.EqualTo(IPAddress.Any));
                Assert.That(await CanConnect(AddressFamily.InterNetwork, port), Is.True);
                Assert.That(logger.GetSnapshot(), Has.Some.StartsWith($"Failed to bind {nameof(RlpxHost)} on"), "the failed bind is logged as a warning");
                failedListener?.Received(1).Dispose();
            }
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [TestCase(null, "0.0.0.0", "0.0.0.0", false, Description = "Default listener with a reuse-enabled IPv4 blocker")]
    [TestCase(null, "0.0.0.0", "0.0.0.0", true, Description = "Default listener with an exclusive IPv4 blocker")]
    [TestCase("127.0.0.1", "127.0.0.1", "127.0.0.1", false, Description = "Explicit IPv4 listener")]
    [TestCase("127.0.0.1", "127.0.0.1", "127.0.0.1", true, Description = "Explicit IPv4 listener with an exclusive blocker")]
    [TestCase("::1", "::1", "::1", false, Description = "Explicit IPv6 listener")]
    [TestCase("::", "::", "::", true, Description = "Explicit dual-stack listener")]
    public async Task Reports_a_port_in_use(
        string? configuredIp,
        string listenerAddressText,
        string blockerAddressText,
        bool blockerExclusiveAddressUse)
    {
        IPAddress listenerAddress = IPAddress.Parse(listenerAddressText);
        IPAddress blockerAddress = IPAddress.Parse(blockerAddressText);
        if ((listenerAddress.AddressFamily == AddressFamily.InterNetworkV6 || blockerAddress.AddressFamily == AddressFamily.InterNetworkV6) &&
            !Socket.OSSupportsIPv6)
        {
            Assert.Ignore("IPv6 is not supported on this host.");
        }

        int port;
        using (Socket blocker = CreateTcpListenerSocket(blockerAddress, 0, blockerExclusiveAddressUse))
        {
            port = ((IPEndPoint)blocker.LocalEndPoint!).Port;
            await using IContainer container = CreateListenerContainer(configuredIp, listenerAddress, port);
            IRlpxHost host = container.Resolve<IRlpxHost>();
            NetworkListenerState listenerState = container.Resolve<NetworkListenerState>();
            try
            {
                Assert.That(async () => await host.Init(), Throws.TypeOf<PortInUseException>());
                Assert.That(listenerState.RlpxAddress, Is.Null);
            }
            finally
            {
                await host.Shutdown();
            }
        }

        using Socket released = CreateTcpListenerSocket(blockerAddress, port);
    }

    [Test]
    public async Task Reports_an_unassigned_address()
    {
        // RFC 5737 documentation address, never assigned to a local interface.
        const string unassignedIp = "192.0.2.1";
        await using IContainer container = CreateListenerContainer(unassignedIp, IPAddress.Parse(unassignedIp), GetAvailablePort());
        IRlpxHost host = container.Resolve<IRlpxHost>();
        try
        {
            Assert.That(async () => await host.Init(), Throws.TypeOf<ListenerBindException>().With.InnerException.TypeOf<SocketException>());
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task Connects_through_the_channel_factory_on_addresses_that_cannot_be_bound()
    {
        // Private addresses, which the dial policy accepts, that no local interface normally has, so a real socket
        // can't bind them.
        IPEndPoint listenerEndpoint = new(IPAddress.Parse("10.255.255.1"), 1);
        IPEndPoint dialerEndpoint = new(IPAddress.Parse("10.255.255.2"), 2);
        string networkGroup = TestContext.CurrentContext.Test.ID;
        await using IContainer listenerContainer = CreateInMemoryContainer(listenerEndpoint);
        await using IContainer dialerContainer = CreateInMemoryContainer(dialerEndpoint);
        IRlpxHost listener = listenerContainer.Resolve<IRlpxHost>();
        IRlpxHost dialer = dialerContainer.Resolve<IRlpxHost>();
        TaskCompletionSource<ISession> inbound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SessionCreated += (_, e) => inbound.TrySetResult(e.Session);
        try
        {
            await listener.Init();
            await dialer.Init();

            Assert.That(await dialer.ConnectAsync(new Node(TestItem.PublicKeyA, listenerEndpoint)), Is.True);
            ISession session = await inbound.Task.WaitAsync(Timeout);
            Assert.That((session.RemoteHost, session.RemotePort), Is.EqualTo((dialerEndpoint.Address.ToString(), dialerEndpoint.Port)));
        }
        finally
        {
            await dialer.Shutdown();
            await listener.Shutdown();
        }

        IContainer CreateInMemoryContainer(IPEndPoint endpoint)
        {
            string ip = endpoint.Address.ToString();
            LocalChannelFactory channelFactory = new(networkGroup, new NetworkConfig { LocalIp = ip, P2PPort = endpoint.Port });
            return CreateListenerContainer(ip, endpoint.Address, endpoint.Port, channelFactory: channelFactory);
        }
    }

    [Test]
    public async Task Closes_only_the_inbound_connection_whose_setup_fails([Values] bool inSessionSubscriber)
    {
        // The inbound filter asks the privileged IP provider first, so it fails before the session is activated.
        IPrivilegedIpProvider privilegedIps = Substitute.For<IPrivilegedIpProvider>();
        int filterCalls = 0;
        privilegedIps.IsPrivileged(Arg.Any<IPAddress>()).Returns(_ =>
            !inSessionSubscriber && Interlocked.Increment(ref filterCalls) == 1 ? throw new InvalidOperationException("Filter failure") : false);
        await using IContainer container = CreateFilterContainer(filterEnabled: false, subnetBucketing: false, privilegedIpProvider: privilegedIps);
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();
        int sessions = 0;
        host.SessionCreated += (_, _) =>
        {
            if (Interlocked.Increment(ref sessions) == 1 && inSessionSubscriber) throw new InvalidOperationException("Subscriber failure");
        };
        try
        {
            await host.Init();
            IPEndPoint listener = new(IPAddress.Loopback, host.ListenerEndPoint!.Port);
            using Socket first = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await first.ConnectAsync(listener);
            using CancellationTokenSource timeout = new(Timeout);
            Assert.That(await ReceiveAsync(first, timeout.Token), Is.Zero, "the failed connection is closed");

            using Socket second = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await second.ConnectAsync(listener);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => Volatile.Read(ref sessions), Is.EqualTo(inSessionSubscriber ? 2 : 1).After(5000, 10), "the listener still accepts");
                Assert.That(host.ConnectionCount, Is.EqualTo(1), "the failed connection is no longer tracked");
            }
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task Returns_false_for_a_refused_dial()
    {
        await using IContainer container = CreateFilterContainer(filterEnabled: false, subnetBucketing: false, externalIp: "127.0.0.1");
        IRlpxHost host = container.Resolve<IRlpxHost>();
        using Socket refused = ReserveRefusedPort(IPAddress.Loopback);
        try
        {
            await host.Init();
            Assert.That(await host.ConnectAsync(new Node(TestItem.PublicKeyA, (IPEndPoint)refused.LocalEndPoint!)), Is.False);
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task Throws_when_the_caller_cancels_a_dial()
    {
        await using IContainer container = CreateFilterContainer(filterEnabled: false, subnetBucketing: false, externalIp: "127.0.0.1");
        IRlpxHost host = container.Resolve<IRlpxHost>();
        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        try
        {
            await host.Init();
            Assert.That(async () => await host.ConnectAsync(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Loopback, 30303)), canceled.Token),
                Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [TestCase(0, 2000)]
    [TestCase(500, 500)]
    public async Task Gives_a_dial_the_connect_timeout_or_two_seconds_for_zero(int connectTimeoutMs, int expectedMs)
    {
        await using IContainer container = CreateFilterContainer(filterEnabled: false, subnetBucketing: false, connectTimeoutMs: connectTimeoutMs);
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();
        try
        {
            Assert.That(host.ConnectTimeout, Is.EqualTo(TimeSpan.FromMilliseconds(expectedMs)));
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task Every_shutdown_call_waits_for_the_first()
    {
        await using IContainer container = CreateFilterContainer(filterEnabled: false, subnetBucketing: false);
        IRlpxHost host = container.Resolve<IRlpxHost>();
        await host.Init();

        Task first = host.Shutdown();
        Task second = host.Shutdown();

        Assert.That(second, Is.SameAs(first));
        await first;
    }

    [Test]
    public async Task Closes_a_listener_bound_after_shutdown_started()
    {
        await using IContainer container = CreateFilterContainer(filterEnabled: false, subnetBucketing: false);
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();

        await host.Shutdown();
        await host.Init();

        using Socket probe = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.ListenerEndPoint, Is.Null, "the listener isn't published");
            Assert.That(() => probe.Bind(new IPEndPoint(IPAddress.Any, host.LocalPort)), Throws.Nothing, "the port is free");
        }
    }

    [Test]
    public async Task Releases_the_listener_and_does_not_dial_when_its_endpoint_cannot_be_read()
    {
        IStreamListener listener = Substitute.For<IStreamListener>();
        listener.LocalEndpoint.Returns(static _ => throw new IOException("endpoint"));
        IStreamSocket dialed = Substitute.For<IStreamSocket>();
        await using IContainer container = CreateScriptedContainer(listener, dialed);
        IRlpxHost host = container.Resolve<IRlpxHost>();

        Assert.That(host.Init, Throws.InstanceOf<IOException>());

        listener.Received(1).Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await host.ConnectAsync(new Node(TestItem.PublicKeyB, new IPEndPoint(IPAddress.Loopback, 30303))), Is.False);
            Assert.That(dialed.ReceivedCalls(), Is.Empty);
        }

        await host.Shutdown();
    }

    [Test]
    public async Task Reports_a_port_in_use_when_the_listener_also_fails_to_dispose()
    {
        IStreamListener listener = Substitute.For<IStreamListener>();
        listener.When(static l => l.Listen(Arg.Any<IPEndPoint>(), Arg.Any<int>())).Do(static _ => throw new SocketException((int)SocketError.AddressAlreadyInUse));
        listener.When(static l => l.Dispose()).Do(static _ => throw new IOException("dispose"));
        await using IContainer container = CreateScriptedContainer(listener);
        IRlpxHost host = container.Resolve<IRlpxHost>();

        Assert.That(host.Init, Throws.TypeOf<PortInUseException>());

        await host.Shutdown();
    }

    [Test]
    public async Task Shutdown_waits_for_a_pending_dial_which_publishes_nothing()
    {
        await using IContainer container = CreateFilterContainer(filterEnabled: false, subnetBucketing: false, externalIp: "127.0.0.1");
        IRlpxHost host = container.Resolve<IRlpxHost>();
        int sessions = 0;
        host.SessionCreated += (_, _) => Interlocked.Increment(ref sessions);
        await host.Init();
        try
        {
            // A private address that answers nothing, so the dial stays pending until it is canceled.
            Task<bool> dial = host.ConnectAsync(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Parse("10.255.255.1"), 30303)));
            await Task.Delay(100);
            Assume.That(dial.IsCompleted, Is.False, "the network refused the address at once, so there is no pending dial to test");
            await host.Shutdown();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(dial.IsCompleted, Is.True, "shutdown waits for the dial");
                Assert.That(await dial, Is.False);
                Assert.That(sessions, Is.Zero);
            }
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task Shutdown_closes_the_connections_and_waits_for_them([Values] bool outbound)
    {
        await using IContainer container = CreateFilterContainer(filterEnabled: false, subnetBucketing: false, externalIp: "127.0.0.1");
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();
        TaskCompletionSource<DisconnectEventArgs> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SessionDisconnected += (_, _, args) => disconnected.TrySetResult(args);
        await host.Init();

        using Socket peer = await ConnectPeerAsync(host, outbound);
        Assert.That(() => host.ConnectionCount, Is.EqualTo(1).After(5000, 10));
        await host.Shutdown();

        using CancellationTokenSource timeout = new(Timeout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.ConnectionCount, Is.Zero);
            // The closed connection or the final sweep of shutdown reports it, whichever comes first.
            Assert.That(await disconnected.Task.WaitAsync(timeout.Token), Is.Not.Null, "the session is reported disconnected");
            Assert.That(await ReceiveAsync(peer, timeout.Token), Is.Zero, "the peer sees the connection close");
        }
    }

    [Test]
    public async Task Closes_a_connection_accepted_while_shutting_down_without_publishing_a_session()
    {
        IStreamSocket accepted = Substitute.For<IStreamSocket>();
        accepted.RemoteEndpoint.Returns(new IPEndPoint(IPAddress.Loopback, 30303));
        ScriptedListener listener = new(acceptedOnShutdown: accepted);
        await using IContainer container = CreateScriptedContainer(listener);
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();
        int sessions = 0;
        host.SessionCreated += (_, _) => Interlocked.Increment(ref sessions);
        await host.Init();
        await listener.Accepting.Task.WaitAsync(Timeout);

        await host.Shutdown();

        using (Assert.EnterMultipleScope())
        {
            accepted.Received().Dispose();
            Assert.That(sessions, Is.Zero);
            Assert.That(host.ConnectionCount, Is.Zero);
        }
    }

    [Test]
    public async Task Clears_the_listener_address_when_the_listener_fails_while_running()
    {
        ScriptedListener listener = new();
        await using IContainer container = CreateScriptedContainer(listener);
        IRlpxHost host = container.Resolve<IRlpxHost>();
        NetworkListenerState listenerState = container.Resolve<NetworkListenerState>();
        try
        {
            await host.Init();
            Assert.That(listenerState.RlpxAddress, Is.EqualTo(IPAddress.Loopback));

            listener.Fail(new ObjectDisposedException("listener"));

            Assert.That(() => listenerState.RlpxAddress, Is.Null.After(5000, 10));
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task Shutdown_closes_the_connections_after_the_listener_fails_unexpectedly()
    {
        ScriptedListener listener = new();
        TcpStreamSocket dialed = new(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
        await using IContainer container = CreateScriptedContainer(listener, dialed);
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();
        NetworkListenerState listenerState = container.Resolve<NetworkListenerState>();
        await host.Init();
        using Socket peer = await ConnectPeerAsync(host, outbound: true);
        Assert.That(() => host.ConnectionCount, Is.EqualTo(1).After(5000, 10));

        listener.Fail(new IOException("listener"));
        Assert.That(() => listenerState.RlpxAddress, Is.Null.After(5000, 10));
        Assert.That(listener.Disposals, Is.EqualTo(1), "the failed listener is released without waiting for the shutdown");
        await host.Shutdown();

        using CancellationTokenSource timeout = new(Timeout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.ConnectionCount, Is.Zero);
            Assert.That(await ReceiveAsync(peer, timeout.Token), Is.Zero, "the peer sees the connection close");
            Assert.That(listener.Disposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Shutdown_completes_when_the_socket_of_a_pending_inbound_connection_fails_to_dispose()
    {
        ScriptedListener listener = new();
        await using IContainer container = CreateScriptedContainer(listener);
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();
        IStreamSocket socket = CreateSilentSocket();
        socket.When(static s => s.Dispose()).Do(static _ => throw new IOException("dispose"));
        await host.Init();
        await listener.Accepting.Task.WaitAsync(Timeout);

        listener.Accept(socket);
        Assert.That(() => host.PendingInboundConnections, Is.EqualTo(1).After(5000, 10));
        await host.Shutdown().WaitAsync(Timeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.PendingInboundConnections, Is.Zero);
            Assert.That(host.ConnectionCount, Is.Zero);
            socket.Received(1).Dispose();
        }
    }

    [Test]
    public async Task Keeps_accepting_after_the_endpoint_of_an_accepted_socket_fails([Values] bool disposeFails, [Values] bool peerLeft)
    {
        ScriptedListener listener = new();
        await using IContainer container = CreateScriptedContainer(listener);
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();
        IStreamSocket failing = Substitute.For<IStreamSocket>();
        failing.RemoteEndpoint.Returns(_ => throw (peerLeft ? new SocketException((int)SocketError.NotConnected) : new IOException("endpoint")));
        if (disposeFails) failing.When(static s => s.Dispose()).Do(static _ => throw new IOException("dispose"));
        try
        {
            await host.Init();
            await listener.Accepting.Task.WaitAsync(Timeout);

            listener.Accept(failing);
            Assert.That(() => listener.Accepts, Is.EqualTo(2).After(5000, 10), "the host waits for the next connection");
            listener.Accept(CreateSilentSocket());

            Assert.That(() => host.PendingInboundConnections, Is.EqualTo(1).After(5000, 10));
            using (Assert.EnterMultipleScope())
            {
                failing.Received(1).Dispose();
                Assert.That(listener.Disposals, Is.Zero);
            }
        }
        finally
        {
            await host.Shutdown().WaitAsync(Timeout);
        }
    }

    /// <summary>Creates the socket of a connected peer that never sends anything.</summary>
    private static IStreamSocket CreateSilentSocket()
    {
        IStreamSocket socket = Substitute.For<IStreamSocket>();
        socket.RemoteEndpoint.Returns(new IPEndPoint(IPAddress.Parse("203.0.113.1"), 30303));
        socket.ReceiveAsync(Arg.Any<Memory<byte>>(), Arg.Any<CancellationToken>()).Returns(static call => WaitForCancellation(call.Arg<CancellationToken>()));
        return socket;

        static async ValueTask<int> WaitForCancellation(CancellationToken cancellationToken)
        {
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [TestCase(true, false, null, "203.0.113.1", "203.0.113.1", false, Description = "Exact match: blocks same IP")]
    [TestCase(true, true, null, "203.0.113.1", "203.0.113.50", false, Description = "Subnet bucketing: blocks same subnet")]
    [TestCase(false, false, null, "203.0.113.1", "203.0.113.1", true, Description = "Filtering disabled: always accepts")]
    [TestCase(true, true, "::1", "::2", "::3", true, Description = "Subnet bucketing: exact matching in the external IP's local subnet")]
    public async Task Filters_peers_as_configured(bool filterEnabled, bool subnetBucketing, string? externalIp, string first, string second, bool secondAccepted)
    {
        await using IContainer container = CreateFilterContainer(filterEnabled, subnetBucketing, externalIp);
        IRlpxHost host = container.Resolve<IRlpxHost>();
        try
        {
            bool firstContacted = host.ShouldContact(IPAddress.Parse(first));
            bool secondContacted = host.ShouldContact(IPAddress.Parse(second));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstContacted, Is.True);
                Assert.That(secondContacted, Is.EqualTo(secondAccepted));
            }
        }
        finally
        {
            await host.Shutdown();
        }
    }

    [Test]
    public async Task Does_not_dial_after_shutdown()
    {
        IStreamSocket dialed = Substitute.For<IStreamSocket>();
        await using IContainer container = CreateScriptedContainer(new ScriptedListener(), dialed);
        IRlpxHost host = container.Resolve<IRlpxHost>();
        await host.Init();
        await host.Shutdown();

        bool connected = await host.ConnectAsync(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Loopback, 30303)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connected, Is.False);
            await dialed.DidNotReceiveWithAnyArgs().ConnectAsync(default!, default);
        }
    }

    [Test]
    public async Task Releases_the_socket_of_a_dial_that_fails_to_connect()
    {
        IStreamSocket dialed = Substitute.For<IStreamSocket>();
        dialed.ConnectAsync(Arg.Any<IPEndPoint>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException(new SocketException((int)SocketError.ConnectionRefused)));
        await using IContainer container = CreateScriptedContainer(new ScriptedListener(), dialed);
        RlpxHost host = (RlpxHost)container.Resolve<IRlpxHost>();
        try
        {
            await host.Init();

            bool connected = await host.ConnectAsync(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Loopback, 30303)));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(connected, Is.False);
                dialed.Received(1).Dispose();
                Assert.That(host.ConnectionCount, Is.Zero);
            }
        }
        finally
        {
            await host.Shutdown();
        }
    }

    /// <summary>Connects a socket to the host's listener, or has the host dial one.</summary>
    /// <returns>The peer's end of the connection.</returns>
    private static async Task<Socket> ConnectPeerAsync(RlpxHost host, bool outbound)
    {
        if (outbound)
        {
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            Assert.That(await host.ConnectAsync(new Node(TestItem.PublicKeyA, (IPEndPoint)listener.LocalEndpoint)), Is.True);
            return await listener.AcceptSocketAsync().WaitAsync(Timeout);
        }

        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, host.ListenerEndPoint!.Port));
        return client;
    }

    /// <summary>Creates a host that listens with <paramref name="listener"/> and dials with <paramref name="dialed"/>.</summary>
    private static IContainer CreateScriptedContainer(IStreamListener listener, IStreamSocket? dialed = null)
    {
        IChannelFactory channelFactory = Substitute.For<IChannelFactory>();
        channelFactory.CreateStreamListener().Returns(listener);
        if (dialed is not null)
        {
            channelFactory.CreateStreamSocket().Returns(dialed);
        }

        return CreateListenerContainer("127.0.0.1", IPAddress.Loopback, GetAvailablePort(), channelFactory: channelFactory);
    }

    /// <returns>The bytes received, or zero once the remote end closed or reset the connection.</returns>
    private static async Task<int> ReceiveAsync(Socket socket, CancellationToken cancellationToken)
    {
        try
        {
            return await socket.ReceiveAsync(new byte[256], SocketFlags.None, cancellationToken);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
        {
            return 0;
        }
    }

    /// <summary>A listener whose one pending accept ends when the test fails it or the host shuts down.</summary>
    /// <param name="acceptedOnShutdown">The connection that the accept returns when the host shuts down, if any.</param>
    private sealed class ScriptedListener(IStreamSocket? acceptedOnShutdown = null) : IStreamListener
    {
        private TaskCompletionSource<IStreamSocket> _accept = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposals;
        private int _accepts;

        public int Disposals => Volatile.Read(ref _disposals);

        /// <summary>Gets how many times the host has waited for a connection.</summary>
        public int Accepts => Volatile.Read(ref _accepts);

        /// <summary>Completes once the host waits for a connection.</summary>
        public TaskCompletionSource Accepting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IPEndPoint? LocalEndpoint { get; private set; }

        public void Listen(IPEndPoint localEndpoint, int backlog) => LocalEndpoint = localEndpoint;

        public async ValueTask<IStreamSocket> AcceptAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<IStreamSocket> accept = _accept;
            Interlocked.Increment(ref _accepts);
            // The shutdown cancels the accept after the host is marked as shutting down, so the connection arrives then.
            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            {
                if (acceptedOnShutdown is null) accept.TrySetCanceled(cancellationToken);
                else accept.TrySetResult(acceptedOnShutdown);
            });
            Accepting.TrySetResult();
            return await accept.Task;
        }

        /// <summary>Ends the pending accept with a connection; the next accept waits again.</summary>
        public void Accept(IStreamSocket socket) =>
            Interlocked.Exchange(ref _accept, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(socket);

        /// <summary>Ends the pending accept with an error, as a listener that fails while the host runs.</summary>
        public void Fail(Exception exception) => _accept.TrySetException(exception);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposals);
            _accept.TrySetException(new ObjectDisposedException(nameof(ScriptedListener)));
        }
    }
}
