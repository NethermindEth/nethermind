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
    private readonly IPeerStore _store;
    // Discovery can evict a snapshot. Serialize it with mutations that transfer a passive record to a new snapshot,
    // but keep signature verification outside the lock used by session registration and metadata readers.
    private readonly Lock _discoveryLock = new();
    private readonly Lock _storeLock = new();
    // Key by the current retained snapshot so passive records follow the underlying store's eviction.
    private readonly ConditionalWeakTable<PeerMetadata, PeerMetadata> _identifyRecords = [];
    private Action<Multiaddress[]>? _onNewPeer;
    private AddressChange _addressChange;

    private readonly struct AddressChange(Action<Multiaddress[]>? subscribers, Multiaddress[] addresses)
    {
        public void Publish() => subscribers?.Invoke(addresses);
    }

    public BeaconPeerStore() : this(new PeerStore()) { }

    internal BeaconPeerStore(int maxPeers) : this(new PeerStore(maxPeers)) { }

    internal BeaconPeerStore(IPeerStore store)
    {
        _store = store;
        // Later subscribers get this update through replay. Capture the live recipients before releasing _discoveryLock.
        _store.OnNewPeer += addresses => _addressChange = new(_onNewPeer, addresses);
    }

    /// <inheritdoc/>
    public event Action<Multiaddress[]>? OnNewPeer
    {
        add
        {
            if (value is null) return;
            List<Multiaddress[]> retained = [];
            lock (_discoveryLock)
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
            lock (_discoveryLock) _onNewPeer -= value;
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

    internal readonly struct PushSource(ISessionContext context, Func<PeerId, CancellationToken, bool> canAccept)
    {
        public Libp2pState State => context.State;
        public bool IsAdmitted(PeerId peerId) => !context.Token.IsCancellationRequested && canAccept(peerId, context.Token);
    }

    internal void RecordIdentify(PeerId peerId, IReadOnlyList<string> protocols, IdentifyResult answer, PushSource? push)
    {
        AddressChange changed = default;
        lock (_discoveryLock)
        {
            PeerMetadata? prior;
            lock (_storeLock)
            {
                // Admission can be revoked before Goodbye closes the session. A replacement records Identify under the same lock.
                if (push is { } source && !source.IsAdmitted(peerId)) return;
                prior = PassiveRecord(peerId);
                // A Push may omit either field. An empty repeated field has no presence bit.
                if (push is null || answer.Protocols.Count != 0) _store.SetSupportedProtocols(peerId, protocols);
                if (push is null || answer.AgentVersion is not null) _store.SetAgentVersion(peerId, answer.AgentVersion);
                if (push is null && answer.PeerRecordSequence is { } sequence && !(prior?.PeerRecordSequence >= sequence))
                {
                    RetainRecord(peerId, answer.SignedPeerRecord, sequence);
                }
                else
                {
                    RetainRecord(peerId, prior?.SignedPeerRecord, prior?.PeerRecordSequence);
                }
            }

            if (push is { } sender && answer.SignedPeerRecord is { } envelope && answer.PeerRecordSequence is { } verified)
            {
                changed = DiscoverSignedRecord(peerId, envelope, verified, prior, sender.State);
            }
        }
        changed.Publish();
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

        AddressChange changed;
        lock (_discoveryLock)
        {
            using Lock.Scope metadataScope = _storeLock.EnterScope();
            _addressChange = default;
            PeerMetadata? prior = peerId is null ? null : PassiveRecord(peerId);
            _store.Discover(addrs, isTrusted);
            if (peerId is not null) RetainRecord(peerId, prior?.SignedPeerRecord, prior?.PeerRecordSequence);
            changed = TakeAddressChange();
        }
        changed.Publish();
    }

    /// <inheritdoc/>
    public void Discover(ByteString signedPeerRecord, Libp2pState? state = null)
    {
        ByteString id;
        ulong sequence;
        try
        {
            (id, sequence) = ReadRecordHeader(signedPeerRecord);
        }
        catch (InvalidProtocolBufferException)
        {
            return;
        }

        if (id.IsEmpty) return;
        PeerId peerId = new(id.ToByteArray());
        AddressChange changed;
        lock (_discoveryLock)
        {
            PeerMetadata? passive;
            lock (_storeLock) passive = PassiveRecord(peerId);
            changed = DiscoverSignedRecord(peerId, signedPeerRecord, sequence, passive, state);
        }
        changed.Publish();
    }

    // Only the passive sequence check needs these fields. Leave address decoding and verification to PeerStore.
    private static (ByteString PeerId, ulong Sequence) ReadRecordHeader(ByteString signedPeerRecord)
    {
        using CodedInputStream envelope = signedPeerRecord.CreateCodedInput();
        ByteString payload = ByteString.Empty;
        uint tag;
        while ((tag = envelope.ReadTag()) != 0)
        {
            if (tag == WireFormat.MakeTag(SignedEnvelope.PayloadFieldNumber, WireFormat.WireType.LengthDelimited))
                payload = envelope.ReadBytes();
            else
                envelope.SkipLastField();
        }

        using CodedInputStream input = payload.CreateCodedInput();
        ByteString peerId = ByteString.Empty;
        ulong sequence = 0;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag), WireFormat.GetTagWireType(tag))
            {
                case (SignedPeerRecord.PeerIdFieldNumber, WireFormat.WireType.LengthDelimited):
                    peerId = input.ReadBytes();
                    break;
                case (SignedPeerRecord.SeqFieldNumber, WireFormat.WireType.Varint):
                    sequence = input.ReadUInt64();
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }
        return (peerId, sequence);
    }

    // Called under _discoveryLock. The underlying store verifies the envelope and applies address precedence.
    private AddressChange DiscoverSignedRecord(PeerId peerId, ByteString envelope, ulong sequence, PeerMetadata? passive, Libp2pState? state)
    {
        _addressChange = default;
        if (passive?.PeerRecordSequence is { } prior)
        {
            if (state is not null && state.RemotePeerId == peerId) state.RecordVerifiedPeerRecordSequence(prior);
            if (prior >= sequence) return default;
        }
        _store.Discover(envelope, state);
        return TakeAddressChange();
    }

    /// <inheritdoc/>
    public void SetAgentVersion(PeerId peerId, string? agentVersion)
    {
        lock (_discoveryLock)
        {
            using Lock.Scope metadataScope = _storeLock.EnterScope();
            PeerMetadata? prior = PassiveRecord(peerId);
            _store.SetAgentVersion(peerId, agentVersion);
            RetainRecord(peerId, prior?.SignedPeerRecord, prior?.PeerRecordSequence);
        }
    }

    /// <inheritdoc/>
    public void SetSupportedProtocols(PeerId peerId, IReadOnlyList<string> protocols)
    {
        lock (_discoveryLock)
        {
            using Lock.Scope metadataScope = _storeLock.EnterScope();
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

    private AddressChange TakeAddressChange()
    {
        AddressChange changed = _addressChange;
        _addressChange = default;
        return changed;
    }
}
