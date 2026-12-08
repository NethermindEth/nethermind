// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols;
using Nethermind.Logging;
using Nethermind.Network.Libp2p;
using Nethermind.BeaconChain.P2P.Gossip;

namespace Nethermind.BeaconChain.Test.P2P;

internal static class PeerSessionNodes
{
    private const ulong AnchorSlot = 13_410_304;
    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet;

    public sealed record Node(BeaconP2P P2P, BeaconChainStatusHolder StatusHolder, BeaconChainConfig Config)
    {
        public PeerManager CreatePeerManager() => BeaconTestServices.CreatePeerManager(P2P, Config, StatusHolder, LimboLogs.Instance);
    }

    public static StatusMessageV2 Status => new()
    {
        ForkDigest = ForkDigest.Compute(Spec, Spec.GetEpoch(AnchorSlot)),
        FinalizedRoot = Hash256.Zero,
        FinalizedEpoch = Spec.GetEpoch(AnchorSlot),
        HeadRoot = Hash256.Zero,
        HeadSlot = AnchorSlot,
        EarliestAvailableSlot = AnchorSlot,
    };

    /// <param name="quic">Whether the node also listens for QUIC, on a UDP port free when it is created.</param>
    public static Node Create(IBeaconChainStatusSource? served = null, byte[]? privateKey = null, Lazy<IInboundPeerPolicy>? inboundPeers = null,
        bool quic = false, TimeProvider? identifyTime = null)
    {
        BeaconChainConfig config = new() { P2PPort = 0, QuicPort = quic ? FreeUdpPort() : 0 };
        BeaconChainStatusHolder statusHolder = new(Spec, Timestamper.Default) { CurrentStatus = Status };
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>());
        if (privateKey is not null)
        {
            store.PutMetadata("p2pIdentityKey", privateKey);
        }

        BeaconP2P p2p = new(config, Spec, store, served ?? statusHolder, BeaconTestServices.CreateLocalMetadataSource(),
            BeaconTestServices.CreateDataColumnSidecarPool(), BeaconTestServices.CreateMemoryExecutionPayloadEnvelopePool(), LoopbackTrace.NewNode() ?? LimboLogs.Instance,
            BeaconTestServices.GenesisClock(Spec), inboundPeers ?? AdmitAllInboundPeers.Instance, NoGossipRouterConfigurer.Instance)
        {
            IdentifyTime = identifyTime ?? TimeProvider.System,
        };
        return new Node(p2p, statusHolder, config);
    }

    public static int FreeUdpPort()
    {
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    // Both sides open identify streams as the session starts, exercising multiplexer stream retention.
    public static async Task<ISession> DialAsync(BeaconP2P from, BeaconP2P to, CancellationToken token, bool quic = false)
    {
        ISession session = await from.DialPeerAsync(LoopbackAddress(to, quic), token);
        if (!await HasIdentifiedSessionAsync(from, to.LocalPeerId!, token) || !await HasIdentifiedSessionAsync(to, from.LocalPeerId!, token))
        {
            Assert.Fail("a node closed the session before its identify completed");
        }

        return session;
    }

    public static async Task<ISession> DialFromPlainPeerAsync(ILocalPeer requester, BeaconP2P server, CancellationToken token)
    {
        ISession session = await requester.DialAsync(LoopbackAddress(server), token).WaitAsync(token);
        if (!await HasIdentifiedSessionAsync(server, requester.Identity.PeerId, token))
        {
            Assert.Fail("the server closed the session before its identify completed");
        }

        return session;
    }

    // The refusing node may close the session before the dialer finishes identify, failing the dial.
    public static async Task DialToBeRefusedAsync(BeaconP2P from, BeaconP2P to, CancellationToken token)
    {
        try
        {
            await from.DialPeerAsync(LoopbackAddress(to), token);
        }
        catch (PeerConnectionException)
        {
        }
    }

    private static async Task<bool> HasIdentifiedSessionAsync(BeaconP2P node, PeerId peerId, CancellationToken token)
    {
        if (SessionWith(node, peerId) is not { } session)
        {
            return false;
        }

        try
        {
            await node.GetSessionInfoAsync(session, token);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static LocalPeer.Session? SessionWith(BeaconP2P node, PeerId peerId)
    {
        if (node.LocalPeerForTest is not { } peer)
        {
            return null;
        }

        // The library adds and removes sessions under a lock on the collection, so an unlocked copy can hold a null slot.
        lock (peer.Sessions)
        {
            return peer.Sessions.FirstOrDefault(session => peerId.Equals(session.State.RemotePeerId));
        }
    }

    public static Multiaddress LoopbackAddress(BeaconP2P node, bool quic = false) => Multiaddress.Decode(LoopbackAddressText(node, quic: quic));

    public static string LoopbackAddressText(BeaconP2P node, bool withPeerId = true, bool quic = false)
    {
        string address = node.ListenAddresses.First(address => address.ToString().Contains(quic ? "/quic-v1" : "/tcp/", StringComparison.Ordinal))
            .ToString().Replace("0.0.0.0", "127.0.0.1");
        int peerIdAt = address.IndexOf("/p2p/", StringComparison.Ordinal);
        if (peerIdAt >= 0)
        {
            address = address[..peerIdAt];
        }

        return withPeerId ? $"{address}/p2p/{node.LocalPeerId}" : address;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string failure, CancellationToken token, TimeSpan? within = null, int pollDelayMilliseconds = 20)
    {
        using CancellationTokenSource bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(within ?? TimeSpan.FromSeconds(20));
        while (!condition())
        {
            if (bounded.IsCancellationRequested)
            {
                Assert.Fail(failure);
            }

            await Task.Delay(pollDelayMilliseconds, CancellationToken.None);
        }
    }
}

internal sealed class ScriptedStatusSource(Func<int, StatusMessageV2> answer) : IBeaconChainStatusSource
{
    private int _requests;

    public int Requests => Volatile.Read(ref _requests);
    public StatusMessageV2 CurrentStatus => answer(Interlocked.Increment(ref _requests));
    public Hash256 JustifiedRoot => Hash256.Zero;
    public bool ExecutionInSync => false;
}

internal sealed class PlainPeer(ServiceProvider services, LocalPeer peer) : IAsyncDisposable
{
    public LocalPeer Peer => peer;
    public Multiaddress Address => peer.ListenAddresses.First();

    public static async Task<PlainPeer> StartAsync(Func<IProtocolStackSettings, IdentifyProtocol> identify, CancellationToken token, IBeaconChainStatusSource? statusSource = null,
        bool pingOnDial = false, Identity? identity = null, IProtocol? additionalProtocol = null)
    {
        ServiceCollection collection = new();
        collection.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(new Logging.Microsoft.NethermindLoggerFactory(LimboLogs.Instance));
        collection.AddSingleton(sp => identify(sp.GetRequiredService<IProtocolStackSettings>()));
        if (statusSource is not null)
        {
            collection.AddSingleton(new StatusProtocolV2(statusSource));
        }

        ServiceProvider services = collection
            .AddLibp2p(builder =>
            {
                if (statusSource is not null) builder.AddProtocol<StatusProtocolV2>();
                if (additionalProtocol is not null) builder.AddProtocol(additionalProtocol);
                return builder;
            })
            .BuildServiceProvider();
        // Building the factory is what fills the stack settings the peer runs on.
        services.GetRequiredService<IPeerFactory>();
        PlainPeer plain = new(services, new NonIdentifyingPeer(services.GetRequiredService<PeerStore>(), services.GetRequiredService<IProtocolStackSettings>(), pingOnDial, identity));
        await plain.Peer.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], token);
        return plain;
    }

    public async ValueTask DisposeAsync()
    {
        await peer.DisposeAsync();
        await services.DisposeAsync();
    }

    private sealed class NonIdentifyingPeer(PeerStore peerStore, IProtocolStackSettings settings, bool pingOnDial, Identity? identity)
        : LocalPeer(identity ?? new Identity(privateKey: null, KeyType.Secp256K1), peerStore, settings, loggerFactory: new Logging.Microsoft.NethermindLoggerFactory(LimboLogs.Instance))
    {
        protected override Task ConnectedTo(ISession session, bool isDialer) => pingOnDial && isDialer
            ? session.DialAsync<PingProtocol>()
            : Task.CompletedTask;
    }
}

internal sealed class StallingMetadataProtocol : ISessionProtocol
{
    public string Id => "/eth2/beacon_chain/req/metadata/3/ssz_snappy";
    public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task DialAsync(IChannel downChannel, ISessionContext context) => throw new InvalidOperationException("The fixture only receives requests.");

    public async Task ListenAsync(IChannel downChannel, ISessionContext context)
    {
        Requested.TrySetResult();
        await downChannel;
    }
}

internal sealed class UnansweredIdentifyProtocol(bool unsupported, IProtocolStackSettings settings) : IdentifyProtocol(settings), ISessionListenerProtocol, IProtocol
{
    internal TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public new string Id => unsupported ? "/test/not-identify/1.0.0" : base.Id;
    public new async Task ListenAsync(IChannel downChannel, ISessionContext context)
    {
        Requested.TrySetResult();
        await downChannel;
    }
}
