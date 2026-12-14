// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Google.Protobuf;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Protocols;
using Libp2pState = Nethermind.Libp2p.Core.State;
using SignedPeerRecord = Nethermind.Libp2p.Core.Dto.PeerRecord;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Retains admitted peers' signed Identify records for peer exchange without importing their addresses.</summary>
internal sealed class BeaconPeerStore : IPeerStore
{
    private readonly PeerStore _store;
    private readonly Lock _storeLock = new();
    // Key by the current retained snapshot so passive records follow the underlying store's eviction.
    private readonly ConditionalWeakTable<PeerMetadata, PeerMetadata> _identifyRecords = [];
    private Action<Multiaddress[]>? _onNewPeer;
    private Multiaddress[]? _addressChange;

    public BeaconPeerStore() : this(new PeerStore()) { }

    internal BeaconPeerStore(int maxPeers) : this(new PeerStore(maxPeers)) { }

    private BeaconPeerStore(PeerStore store)
    {
        _store = store;
        _store.OnNewPeer += addresses => _addressChange = addresses;
    }

    /// <inheritdoc/>
    public event Action<Multiaddress[]>? OnNewPeer
    {
        add
        {
            if (value is null) return;
            List<Multiaddress[]> retained = [];
            lock (_storeLock)
            {
                _onNewPeer += value;
                // PeerStore replays retained addresses synchronously when a subscriber is added.
                _store.OnNewPeer += retained.Add;
                _store.OnNewPeer -= retained.Add;
            }
            foreach (Multiaddress[] addresses in retained)
            {
                value(addresses);
            }
        }
        remove
        {
            lock (_storeLock) _onNewPeer -= value;
        }
    }

    /// <inheritdoc/>
    public bool TryGetPeerInfo(PeerId peerId, [NotNullWhen(true)] out PeerMetadata? metadata)
    {
        lock (_storeLock)
        {
            if (!_store.TryGetPeerInfo(peerId, out metadata)) return false;
            if (_identifyRecords.TryGetValue(metadata, out PeerMetadata? identify)) metadata = identify;
            return true;
        }
    }

    internal void RecordIdentify(PeerId peerId, IReadOnlyList<string> protocols, IdentifyResult answer)
    {
        lock (_storeLock)
        {
            PeerMetadata? prior = PassiveRecord(peerId);
            _store.SetSupportedProtocols(peerId, protocols);
            _store.SetAgentVersion(peerId, answer.AgentVersion);
            if (answer.PeerRecordSequence is { } sequence && !(prior?.PeerRecordSequence >= sequence))
            {
                RetainRecord(peerId, answer.SignedPeerRecord, sequence);
            }
            else
            {
                RetainRecord(peerId, prior?.SignedPeerRecord, prior?.PeerRecordSequence);
            }
        }
    }

    /// <inheritdoc/>
    public void Discover(Multiaddress[] addrs, bool isTrusted = true)
    {
        PeerId? peerId = null;
        foreach (Multiaddress address in addrs)
        {
            peerId = address.GetPeerId();
            if (peerId is not null) break;
        }

        Multiaddress[]? changed;
        lock (_storeLock)
        {
            _addressChange = null;
            PeerMetadata? prior = peerId is null ? null : PassiveRecord(peerId);
            _store.Discover(addrs, isTrusted);
            if (peerId is not null) RetainRecord(peerId, prior?.SignedPeerRecord, prior?.PeerRecordSequence);
            changed = TakeAddressChange();
        }
        if (changed is not null) _onNewPeer?.Invoke(changed);
    }

    /// <inheritdoc/>
    public void Discover(ByteString signedPeerRecord, Libp2pState? state = null)
    {
        SignedPeerRecord record;
        try
        {
            record = SignedPeerRecord.Parser.ParseFrom(SignedEnvelope.Parser.ParseFrom(signedPeerRecord).Payload);
        }
        catch (InvalidProtocolBufferException)
        {
            return;
        }

        PeerId peerId = new(record.PeerId.ToByteArray());
        Multiaddress[]? changed;
        lock (_storeLock)
        {
            _addressChange = null;
            // Sequence checks include the passive record. The underlying store verifies the
            // envelope and applies configured, signed, and ordinary address precedence.
            if (PassiveRecord(peerId)?.PeerRecordSequence is { } prior)
            {
                if (state is not null && state.RemotePeerId == peerId) state.RecordVerifiedPeerRecordSequence(prior);
                if (prior >= record.Seq) return;
            }
            _store.Discover(signedPeerRecord, state);
            changed = TakeAddressChange();
        }
        if (changed is not null) _onNewPeer?.Invoke(changed);
    }

    /// <inheritdoc/>
    public void SetAgentVersion(PeerId peerId, string? agentVersion)
    {
        lock (_storeLock)
        {
            PeerMetadata? prior = PassiveRecord(peerId);
            _store.SetAgentVersion(peerId, agentVersion);
            RetainRecord(peerId, prior?.SignedPeerRecord, prior?.PeerRecordSequence);
        }
    }

    /// <inheritdoc/>
    public void SetSupportedProtocols(PeerId peerId, IReadOnlyList<string> protocols)
    {
        lock (_storeLock)
        {
            PeerMetadata? prior = PassiveRecord(peerId);
            _store.SetSupportedProtocols(peerId, protocols);
            RetainRecord(peerId, prior?.SignedPeerRecord, prior?.PeerRecordSequence);
        }
    }

    /// <inheritdoc/>
    public void Retain(PeerId peerId)
    {
        lock (_storeLock) _store.Retain(peerId);
    }

    /// <inheritdoc/>
    public void Release(PeerId peerId)
    {
        lock (_storeLock) _store.Release(peerId);
    }

    private PeerMetadata? PassiveRecord(PeerId peerId) =>
        _store.TryGetPeerInfo(peerId, out PeerMetadata? metadata) && _identifyRecords.TryGetValue(metadata, out PeerMetadata? identify) ? identify : null;

    private void RetainRecord(PeerId peerId, ByteString? envelope, ulong? sequence)
    {
        if (envelope is not null && sequence is { } verified && _store.TryGetPeerInfo(peerId, out PeerMetadata? metadata) &&
            !(metadata.PeerRecordSequence >= verified))
        {
            _identifyRecords.AddOrUpdate(metadata, new PeerMetadata(metadata.Addresses, metadata.SupportedProtocols, metadata.AgentVersion, envelope, verified));
        }
    }

    private Multiaddress[]? TakeAddressChange()
    {
        Multiaddress[]? changed = _addressChange;
        _addressChange = null;
        return changed;
    }
}
