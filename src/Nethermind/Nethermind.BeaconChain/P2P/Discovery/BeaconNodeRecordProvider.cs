// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Network;
using Nethermind.Network.Enr;

namespace Nethermind.BeaconChain.P2P.Discovery;

/// <summary>Builds and re-signs the local beacon chain discv5 ENR with the <c>eth2</c> and <c>nfd</c> entries.</summary>
/// <remarks>
/// The TCP and optional QUIC ports advertise the libp2p host while the UDP port advertises discv5, all signed with the
/// persisted p2p identity so the ENR's secp256k1 key matches the libp2p peer id. <see cref="Update"/>
/// bumps the sequence number, which is how peers learn about an EIP-7892 BPO digest rotation.
/// </remarks>
public sealed class BeaconNodeRecordProvider : INodeRecordProvider
{
    private readonly PrivateKey _key;
    private readonly IPAddress? _externalIp;
    private readonly int _tcpPort;
    private readonly int _udpPort;
    private readonly int _quicPort;
    private readonly ulong _custodyGroupCount;
    private readonly NodeRecordSigner _signer;
    private readonly Lock _updateLock = new();
    private volatile NodeRecord _current;
    private EnrForkId _forkId;
    private byte[] _nextForkDigest;
    private Attnets _attnets = Attnets.None;
    private byte[]? _syncnets;

    /// <param name="externalIp">The advertised address, under <c>ip</c>/<c>tcp</c>/<c>udp</c> when IPv4 and <c>ip6</c>/<c>tcp6</c>/<c>udp6</c> when IPv6; <c>null</c> advertises no endpoint.</param>
    /// <param name="sequence">The sequence of the first record, above any this identity published before.</param>
    public BeaconNodeRecordProvider(PrivateKey key, IPAddress? externalIp, int tcpPort, int udpPort, EnrForkId forkId, ulong custodyGroupCount, byte[]? nextForkDigest = null, ulong sequence = 1, int quicPort = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(quicPort);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quicPort, ushort.MaxValue);
        _key = key;
        _externalIp = externalIp is { IsIPv4MappedToIPv6: true } ? externalIp.MapToIPv4() : externalIp;
        _tcpPort = tcpPort;
        _udpPort = udpPort;
        _quicPort = quicPort;
        _custodyGroupCount = custodyGroupCount;
        _signer = new NodeRecordSigner(new Ecdsa(), key);
        _forkId = forkId;
        _nextForkDigest = nextForkDigest ?? NfdEntry.NoneScheduled;
        _current = Build(forkId, _nextForkDigest, sequence);
    }

    public NodeRecord Current => _current;

    /// <inheritdoc/>
    /// <remarks>The record is built and signed eagerly, so there is nothing to await here.</remarks>
    public ValueTask<NodeRecord> GetCurrentAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_current);

    public EnrForkId ForkId
    {
        get
        {
            lock (_updateLock)
            {
                return _forkId;
            }
        }
    }

    /// <summary>The currently advertised <c>nfd</c> value: <see cref="NfdEntry.NoneScheduled"/> when no fork is upcoming.</summary>
    public byte[] NextForkDigest
    {
        get
        {
            lock (_updateLock)
            {
                return _nextForkDigest;
            }
        }
    }

    /// <summary>Publishes <paramref name="attnets"/> under the <c>attnets</c> entry, and bumps the ENR sequence when it changed.</summary>
    /// <remarks>The entry is left out while no subnet is set, which phase0/p2p-interface.md allows.</remarks>
    /// <returns><see langword="true"/> when a new record was published; <see langword="false"/> when unchanged.</returns>
    public bool UpdateAttnets(Attnets attnets)
    {
        lock (_updateLock)
        {
            if (attnets == _attnets)
            {
                return false;
            }

            _attnets = attnets;
            _current = Build(_forkId, _nextForkDigest, _current.EnrSequence + 1);
            return true;
        }
    }

    /// <summary>Publishes <paramref name="syncnets"/> under the <c>syncnets</c> entry, or drops the entry for <c>null</c>, and bumps the ENR sequence when it changed.</summary>
    /// <param name="syncnets">The SSZ sync committee subnet bitvector, <c>null</c> when no bit is set.</param>
    /// <returns><see langword="true"/> when a new record was published; <see langword="false"/> when unchanged.</returns>
    internal bool UpdateSyncnets(byte[]? syncnets)
    {
        lock (_updateLock)
        {
            if (syncnets is null ? _syncnets is null : _syncnets is not null && Bytes.AreEqual(syncnets, _syncnets))
            {
                return false;
            }

            _syncnets = syncnets;
            _current = Build(_forkId, _nextForkDigest, _current.EnrSequence + 1);
            return true;
        }
    }

    /// <summary>
    /// Replaces the <c>eth2</c> and <c>nfd</c> entries and bumps the ENR sequence when either changed.
    /// </summary>
    /// <param name="nextForkDigest">
    /// The digest to advertise under <c>nfd</c>, or <see langword="null"/> when no fork is scheduled
    /// (published as <see cref="NfdEntry.NoneScheduled"/>).
    /// </param>
    /// <returns><see langword="true"/> when a new record was published; <see langword="false"/> when unchanged.</returns>
    public bool Update(EnrForkId forkId, byte[]? nextForkDigest = null)
    {
        byte[] normalizedNextDigest = nextForkDigest ?? NfdEntry.NoneScheduled;
        lock (_updateLock)
        {
            if (forkId.Equals(_forkId) && Bytes.AreEqual(normalizedNextDigest, _nextForkDigest))
            {
                return false;
            }

            NodeRecord updated = Build(forkId, normalizedNextDigest, checked(_current.EnrSequence + 1));
            _forkId = forkId;
            _nextForkDigest = normalizedNextDigest;
            _current = updated;
            return true;
        }
    }

    private NodeRecord Build(EnrForkId forkId, byte[] nextForkDigest, ulong sequence)
    {
        NodeRecord record = new();
        // EIP-778: ip/tcp/udp hold an IPv4 endpoint and ip6/tcp6/udp6 an IPv6 one; an IPv6 address in ip would be read as another IPv4 address.
        if (_externalIp is { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: false } ipv6)
        {
            record.SetEntry(new Ip6Entry(ipv6));
            record.SetEntry(new Tcp6Entry(_tcpPort));
            record.SetEntry(new Udp6Entry(_udpPort));
            if (_quicPort > 0) record.SetEntry(new Quic6Entry(_quicPort));
        }
        else if (_externalIp is not null)
        {
            record.SetEntry(new IpEntry(_externalIp));
            record.SetEntry(new TcpEntry(_tcpPort));
            record.SetEntry(new UdpEntry(_udpPort));
            if (_quicPort > 0) record.SetEntry(new QuicEntry(_quicPort));
        }

        record.SetEntry(new SecP256k1Entry(_key.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(forkId.Encode()));
        record.SetEntry(new CustodyGroupCountEntry(_custodyGroupCount));
        record.SetEntry(new NfdEntry(nextForkDigest));
        if (!_attnets.IsEmpty) record.SetEntry(new AttnetsEntry(_attnets));
        if (_syncnets is not null) record.SetEntry(new SyncnetsEntry(_syncnets));
        record.EnrSequence = sequence;
        _signer.Sign(record);
        return record;
    }
}
