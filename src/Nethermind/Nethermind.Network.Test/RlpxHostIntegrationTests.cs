// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Enr;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Handshake;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test;

[NonParallelizable]
[TestFixture]
public class RlpxHostIntegrationTests
{
    internal static Session CreateInitializedSession(IPAddress remoteIp)
    {
        Session session = new(30303, new Node(TestItem.PublicKeyA, remoteIp.ToString(), 30303), Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
        session.Handshake(TestItem.PublicKeyA);
        session.Init(5, Substitute.For<IPacketSender>());
        IProtocolHandler p2p = Substitute.For<IProtocolHandler>();
        p2p.Name.Returns("p2p");
        p2p.ProtocolCode.Returns("p2p");
        p2p.MessageIdSpaceSize.Returns(16);
        session.AddProtocolHandler(p2p);
        return session;
    }

    private static IEnumerable<TestCaseData> InboundBindAddressCases()
    {
        yield return new TestCaseData("0.0.0.0", null, true, "::");
        yield return new TestCaseData("0.0.0.0", "0.0.0.0", true, "0.0.0.0");
        yield return new TestCaseData("0.0.0.0", "0", true, "0.0.0.0");
        yield return new TestCaseData("0.0.0.0", " 0.0.0.0 ", true, "0.0.0.0");
        yield return new TestCaseData("::", null, true, "::");
        yield return new TestCaseData("::", "::", true, "::");
        yield return new TestCaseData("127.0.0.1", null, true, "127.0.0.1");
        yield return new TestCaseData("192.168.1.5", null, true, "192.168.1.5");
        yield return new TestCaseData("192.168.1.5", "192.168.1.5", true, "192.168.1.5");
        yield return new TestCaseData("2001:db8::1", null, true, "2001:db8::1");
        yield return new TestCaseData("2001:db8::1", null, false, "2001:db8::1");
        yield return new TestCaseData("0.0.0.0", null, false, "0.0.0.0");
        yield return new TestCaseData("::", null, false, "::");
    }

    [Parallelizable(ParallelScope.Self)]
    [TestCaseSource(nameof(InboundBindAddressCases))]
    public void GetInboundBindAddress_honors_explicit_configuration_and_dual_stack_support(string localIp, string? localIpConfig, bool supportsDualStack, string expectedIp)
    {
        IPAddress result = NetworkHelper.GetInboundBindAddress(IPAddress.Parse(localIp), localIpConfig, supportsDualStack);

        Assert.That(result, Is.EqualTo(IPAddress.Parse(expectedIp)));
    }

    [Test]
    [Parallelizable(ParallelScope.Self)]
    public void GetInboundBindAddress_uses_automatic_dual_stack_only_where_wildcard_bind_is_exclusive()
    {
        IPAddress expected = (OperatingSystem.IsMacOS(), Socket.OSSupportsIPv6) switch
        {
            // macOS wildcards can share a port, so a successful IPv6 bind does not prove IPv4 ownership.
            (true, _) => IPAddress.Any,
            (false, false) => IPAddress.Any,
            (false, true) => IPAddress.IPv6Any
        };

        Assert.That(NetworkHelper.GetInboundBindAddress(IPAddress.Any, null), Is.EqualTo(expected));
    }

    [Parallelizable(ParallelScope.Self)]
    [TestCase("::ffff:192.168.1.5", "192.168.1.5")]
    [TestCase("::ffff:7f00:1", "127.0.0.1")]
    [TestCase("2001:db8::1", "2001:db8::1")]
    [TestCase("127.0.0.1", "127.0.0.1")]
    public void NormalizeMappedIPv4_reduces_mapped_addresses_to_ipv4(string input, string expectedIp)
        => Assert.That(IPAddress.Parse(input).NormalizeMappedIPv4(), Is.EqualTo(IPAddress.Parse(expectedIp)));

    [Test]
    public async Task ListenerState_DoesNotClearReplacementWhenPreviousChannelCloses([Values] bool rlpx, [Values] bool sameAddress)
    {
        NetworkListenerState listenerState = new(IPAddress.Any, IPAddress.Any, LimboLogs.Instance);
        TaskCompletionSource closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IPAddress replacementAddress = sameAddress ? IPAddress.Any : IPAddress.IPv6Any;
        Task closeObserver;
        if (rlpx)
        {
            closeObserver = listenerState.TrackRlpxAddress(IPAddress.Any, closeCompletion.Task);
            listenerState.SetRlpxAddress(replacementAddress);
        }
        else
        {
            closeObserver = listenerState.TrackDiscoveryAddress(IPAddress.Any, closeCompletion.Task);
            listenerState.SetDiscoveryAddress(replacementAddress);
        }

        closeCompletion.SetResult();
        await closeObserver;

        Assert.That(
            rlpx ? listenerState.RlpxAddress : listenerState.DiscoveryAddress,
            Is.EqualTo(replacementAddress));
    }

    [Test]
    public async Task ConnectAsync_FallsBackToVerifiedIpv6EndpointWithoutPublishingFailedAttempt()
    {
        if (!Socket.OSSupportsIPv6)
        {
            Assert.Ignore("IPv6 is not supported on this host.");
        }

        using TcpListener ipv6Listener = new(IPAddress.IPv6Loopback, 0);
        ipv6Listener.Start();
        int listeningPort = ((IPEndPoint)ipv6Listener.LocalEndpoint).Port;
        using Socket refused = ReserveRefusedPort(IPAddress.Loopback);
        int refusedPort = ((IPEndPoint)refused.LocalEndPoint!).Port;
        await using IContainer container = CreateListenerContainer("127.0.0.1", IPAddress.Loopback, GetAvailablePort());
        IRlpxHost host = container.Resolve<IRlpxHost>();
        TaskCompletionSource<ISession> sessionCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int sessionCount = 0;
        host.SessionCreated += (_, args) =>
        {
            Interlocked.Increment(ref sessionCount);
            sessionCreated.TrySetResult(args.Session);
        };
        Node node = CreateDualStackNode(refusedPort, listeningPort);
        IPEndPoint originalAddress = node.Address;
        int originalDiscoveryPort = node.DiscoveryPort;
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(node, allowNonRoutable: true, out Node? alternate), Is.True);
#pragma warning restore NUnit2045
        Assert.That(alternate!.Address, Is.EqualTo(new IPEndPoint(IPAddress.IPv6Loopback, listeningPort)));

        try
        {
            await host.Init();
            Task<Socket> acceptTask = ipv6Listener.AcceptSocketAsync();

            Assert.That(await host.ConnectAsync(node), Is.True);

            using Socket accepted = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
            ISession session = await sessionCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sessionCount, Is.EqualTo(1), "a failed TCP attempt must not become a published session");
                Assert.That(session.RemoteNodeId, Is.EqualTo(node.Id));
                Assert.That(session.RemoteHost, Is.EqualTo(IPAddress.IPv6Loopback.ToString()));
                Assert.That(session.RemotePort, Is.EqualTo(listeningPort));
                Assert.That(session.Node.Address, Is.EqualTo(new IPEndPoint(IPAddress.IPv6Loopback, listeningPort)));
                Assert.That(node.Address, Is.EqualTo(originalAddress), "dial fallback must not mutate the shared node endpoint");
                Assert.That(node.DiscoveryPort, Is.EqualTo(originalDiscoveryPort), "dial fallback must not mutate discovery state");
                Assert.That(host.ShouldContact(IPAddress.IPv6Loopback), Is.False,
                    "a connected fallback must be recorded in the peer filter");
            }
        }
        finally
        {
            await host.Shutdown();
            ipv6Listener.Stop();
        }
    }

    [TestCase("8.8.8.8", false, true)]
    [TestCase("10.0.0.1", false, false)]
    [TestCase("10.0.0.1", true, true)]
    [TestCase("100.64.0.1", false, false)]
    [TestCase("fc00::1", false, false)]
    [TestCase("fc00::1", true, true)]
    [TestCase("0.0.0.0", true, false)]
    [TestCase("224.0.0.1", true, false)]
    [TestCase("192.0.2.1", true, false)]
    [TestCase("2001:db8::1", true, false)]
    public void Dial_address_policy_rejects_invalid_and_public_to_private_transitions(
        string address,
        bool allowNonRoutable,
        bool expected) =>
        Assert.That(RlpxDialPolicy.IsDialAddressAcceptable(IPAddress.Parse(address), allowNonRoutable), Is.EqualTo(expected));

    [Test]
    public void Alternate_dial_requires_current_verified_record()
    {
        Node unverified = CreateDualStackNode(
            IPAddress.Parse("8.8.8.8"), 30303,
            IPAddress.Parse("2606:4700:4700::1111"), 30304,
            verified: false);
        unverified.IsStatic = true;
        unverified.IsTrusted = true;
        unverified.IsBootnode = true;
        Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(unverified, allowNonRoutable: false, out _), Is.False,
            "peer role flags must not authenticate an ENR");

        Node stale = CreateDualStackNode(
            IPAddress.Parse("8.8.8.8"), 30303,
            IPAddress.Parse("2606:4700:4700::1111"), 30304,
            verified: true,
            sequence: 1);
        stale.ObserveEnrSequence(2);
        Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(stale, allowNonRoutable: false, out _), Is.False);
    }

    [TestCase("10.0.0.1", "::1", false)]
    [TestCase("fc00::1", "127.0.0.1", false)]
    [TestCase("127.0.0.1", "::1", true)]
    [TestCase("::1", "127.0.0.1", true)]
    [TestCase("10.0.0.1", "fc00::1", true)]
    [TestCase("fc00::1", "10.0.0.1", true)]
    public void Alternate_dial_only_allows_loopback_from_loopback(string primaryAddress, string alternateAddress, bool expected)
    {
        IPAddress primary = IPAddress.Parse(primaryAddress);
        IPAddress alternate = IPAddress.Parse(alternateAddress);
        bool ipv4Primary = primary.AddressFamily == AddressFamily.InterNetwork;
        NodeRecord record = CreateDualStackRecord(
            ipv4Primary ? primary : alternate, 30303,
            ipv4Primary ? alternate : primary, 30304,
            sequence: 0);
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(Node.TryFromEnr(record, primary.AddressFamily, out Node? node), Is.True);
#pragma warning restore NUnit2045
        Assert.That(node!.SetVerifiedEnr(record), Is.True);

        Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(node, allowNonRoutable: true, out _), Is.EqualTo(expected));
    }

    [Test]
    public void Alternate_dial_obeys_withdrawal_family_validation_and_routability()
    {
        Node publicToPrivate = CreateDualStackNode(
            IPAddress.Parse("8.8.8.8"), 30303,
            IPAddress.Parse("fc00::1"), 30304,
            verified: true);
        Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(publicToPrivate, allowNonRoutable: false, out _), Is.False);

        Node privateToPrivate = CreateDualStackNode(
            IPAddress.Parse("10.0.0.1"), 30303,
            IPAddress.Parse("fc00::1"), 30304,
            verified: true);
        Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(privateToPrivate, allowNonRoutable: true, out _), Is.True);

        NodeRecord mappedRecord = CreateDualStackRecord(
            IPAddress.Parse("8.8.8.8"), 30303,
            IPAddress.Parse("::ffff:8.8.4.4"), 30304,
            sequence: 0);
        Node mapped = CreateNode(mappedRecord, verified: true);
        Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(mapped, allowNonRoutable: false, out _), Is.False);

        NodeRecord withdrawal = CreateDualStackRecord(
            IPAddress.Parse("8.8.8.8"), 30303,
            ipv6: null, ipv6Port: 30304,
            sequence: 1);
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
        Assert.That(publicToPrivate.SetVerifiedEnr(withdrawal), Is.True);
#pragma warning restore NUnit2045
        Assert.That(RlpxDialPolicy.TryCreateAlternateDialNode(publicToPrivate, allowNonRoutable: false, out _), Is.False);
    }

    internal static Node CreateDualStackNode(int ipv4Port, int ipv6Port)
        => CreateDualStackNode(IPAddress.Loopback, ipv4Port, IPAddress.IPv6Loopback, ipv6Port, verified: true);

    internal static Node CreateDualStackNode(
        IPAddress ipv4,
        int ipv4Port,
        IPAddress ipv6,
        int ipv6Port,
        bool verified,
        ulong sequence = 0) =>
        CreateNode(CreateDualStackRecord(ipv4, ipv4Port, ipv6, ipv6Port, sequence), verified);

    internal static NodeRecord CreateDualStackRecord(
        IPAddress ipv4,
        int ipv4Port,
        IPAddress? ipv6,
        int ipv6Port,
        ulong sequence)
    {
        NodeRecord record = new() { EnrSequence = sequence };
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new IpEntry(ipv4));
        record.SetEntry(new TcpEntry(ipv4Port));
        record.SetEntry(new UdpEntry(ipv4Port));
        if (ipv6 is not null)
        {
            record.SetEntry(new Ip6Entry(ipv6));
            record.SetEntry(new Tcp6Entry(ipv6Port));
            record.SetEntry(new Udp6Entry(ipv6Port));
        }

        new NodeRecordSigner(new EthereumEcdsa(0), TestItem.PrivateKeyA).Sign(record);
        return record;
    }

    internal static Node CreateNode(NodeRecord record, bool verified)
    {
        Assert.That(Node.TryFromEnr(record, out Node? node), Is.True);
        if (verified)
        {
            Assert.That(node!.SetVerifiedEnr(record), Is.True);
        }

        return node!;
    }

    internal static IContainer CreateFilterContainer(bool filterEnabled, bool subnetBucketing, string? externalIp = null,
        IPrivilegedIpProvider? privilegedIpProvider = null, int connectTimeoutMs = 2000)
    {
        NetworkConfig networkConfig = new()
        {
            ProcessingThreadCount = 1,
            P2PPort = GetAvailablePort(),
            FilterPeersByRecentIp = filterEnabled,
            FilterPeersBySameSubnet = subnetBucketing,
            ExternalIp = externalIp,
            MaxActivePeers = 50,
            ConnectTimeoutMs = connectTimeoutMs
        };

        IIPResolver ipResolver = Substitute.For<IIPResolver>();
        ipResolver.Resolve(Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IIPResolver.NethermindIp>(new IIPResolver.NethermindIp(IPAddress.Loopback, externalIp is null ? IPAddress.None : IPAddress.Parse(externalIp))));

        return CreateContainer(networkConfig, ipResolver, privilegedIpProvider: privilegedIpProvider);
    }

    internal static IContainer CreateListenerContainer(
        string? localIpConfig,
        IPAddress resolvedLocalIp,
        int port,
        NetworkListenerState? listenerState = null,
        IChannelFactory? channelFactory = null,
        IPrivilegedIpProvider? privilegedIpProvider = null,
        ILogManager? logManager = null)
    {
        NetworkConfig networkConfig = new()
        {
            ProcessingThreadCount = 1,
            P2PPort = port,
            LocalIp = localIpConfig,
            MaxActivePeers = 50,
            RlpxHostShutdownCloseTimeoutMs = 100
        };
        IIPResolver ipResolver = Substitute.For<IIPResolver>();
        ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(
            new ValueTask<IIPResolver.NethermindIp>(new IIPResolver.NethermindIp(resolvedLocalIp, IPAddress.Loopback)));
        return CreateContainer(networkConfig, ipResolver, listenerState, channelFactory, privilegedIpProvider, logManager);
    }

    private static IContainer CreateContainer(
        INetworkConfig networkConfig,
        IIPResolver ipResolver,
        NetworkListenerState? listenerState = null,
        IChannelFactory? channelFactory = null,
        IPrivilegedIpProvider? privilegedIpProvider = null,
        ILogManager? logManager = null)
    {
        ContainerBuilder builder = new();
        builder.RegisterModule(new NetworkModule(new ConfigProvider(networkConfig)));
        builder.RegisterInstance(networkConfig);
        builder.RegisterInstance(ipResolver);
        builder.RegisterInstance(logManager ?? LimboLogs.Instance).As<ILogManager>();
        builder.RegisterInstance(Substitute.For<IMessageSerializationService>());
        builder.RegisterInstance<IHandshakeService>(new StubHandshakeService());
        builder.RegisterInstance(Substitute.For<ISessionMonitor>());
        builder.RegisterInstance(NullDisconnectsAnalyzer.Instance).As<IDisconnectsAnalyzer>();
        builder.RegisterInstance(privilegedIpProvider ?? Substitute.For<IPrivilegedIpProvider>());
        if (listenerState is not null)
        {
            builder.RegisterInstance(listenerState);
        }

        if (channelFactory is not null)
        {
            builder.RegisterInstance(channelFactory);
        }

        return builder.Build();
    }

    internal static async Task<bool> CanConnect(AddressFamily addressFamily, int port)
    {
        if (addressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6)
        {
            return false;
        }

        using Socket socket = new(addressFamily, SocketType.Stream, ProtocolType.Tcp);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
        try
        {
            IPAddress address = addressFamily == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback;
            await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    internal static Socket CreateTcpListenerSocket(IPAddress address, int port, bool exclusiveAddressUse = true)
    {
        Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.ExclusiveAddressUse = exclusiveAddressUse;
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                socket.DualMode = false;
            }

            socket.Bind(new IPEndPoint(address, port));
            socket.Listen();
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private sealed class StubHandshakeService : IHandshakeService
    {
        public Packet Auth(PublicKey remoteNodeId, EncryptionHandshake handshake, bool preEip8Format = false)
            => new([]);

        public Packet Ack(EncryptionHandshake handshake, Packet auth) => new([]);

        public void Agree(EncryptionHandshake handshake, Packet ack)
        {
        }
    }

    /// <summary>
    /// A port that refuses connections for as long as the returned socket lives: it is bound but never listens.
    /// </summary>
    /// <remarks>
    /// A port from <see cref="GetAvailablePort"/> is free again once returned, so a later pick, such as the host's own
    /// listener port, can be the same one and turn the dial that should be refused into a connection. Exclusive, so no
    /// address-reusing bind can share it either.
    /// </remarks>
    internal static Socket ReserveRefusedPort(IPAddress address)
    {
        Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        socket.Bind(new IPEndPoint(address, 0));
        return socket;
    }

    internal static int GetAvailablePort()
    {
        using System.Net.Sockets.TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
