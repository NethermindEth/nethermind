// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The <c>sync_committee_{subnet_id}</c> topic of <paramref name="subnet"/>, whose rules <see cref="SyncCommitteeValidator"/> checks.</summary>
public sealed class SyncCommitteeMessageHandler(SyncCommitteeValidator validator, ulong subnet) : IGossipTopicHandler<SyncCommitteeMessage>
{
    // Fixed-size SSZ: slot (8), beacon_block_root (32), validator_index (8) and the BLS signature (96).
    public int MaxSize => 144;

    public SyncCommitteeMessage Decode(byte[] payload)
    {
        SyncCommitteeMessage.Decode(payload, out SyncCommitteeMessage message);
        return message;
    }

    public (MessageValidity Validity, GossipDropReason Reason) Check(SyncCommitteeMessage message)
    {
        SyncCommitteeCheck check = validator.CheckMessage(message, subnet);
        return (check.Validity, check.Reason);
    }
}
