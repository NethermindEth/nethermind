// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P.SyncCommittee;

/// <summary>The <c>sync_committee_{subnet_id}</c> topic of <paramref name="subnet"/>, whose rules <see cref="SyncCommitteeValidator"/> checks.</summary>
public sealed class SyncCommitteeMessageHandler(SyncCommitteeValidator validator, ulong subnet) : IGossipMessageHandler<SyncCommitteeMessage>
{
    // Fixed-size SSZ: slot (8), beacon_block_root (32), validator_index (8) and the BLS signature (96).
    public int MaxSize => 144;

    public SyncCommitteeMessage Decode(ReadOnlySpan<byte> payload, string topic) => GossipRules.Decode<SyncCommitteeMessage>(payload);

    public GossipCheck? Check(SyncCommitteeMessage message, PeerId? source) => validator.CheckMessage(message, subnet).ToGossipCheck();

    /// <inheritdoc/>
    /// <remarks>The check consumed it already.</remarks>
    public bool Handle(SyncCommitteeMessage message, GossipVerdict verdict) => true;
}
