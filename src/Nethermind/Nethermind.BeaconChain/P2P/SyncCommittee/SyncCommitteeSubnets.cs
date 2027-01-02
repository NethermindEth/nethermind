// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.P2P.SyncCommittee;

/// <summary>Joins the <c>sync_committee_{subnet_id}</c> topics of the local validators in a sync committee, until their subscriptions end, and advertises them.</summary>
/// <remarks>
/// <para>
/// A subnet is joined as soon as a subscription names it and left at the subscription's <c>until_epoch</c>; when the validator client
/// subscribes ahead of a period is its choice (altair/validator.md "Sync committee subnet stability"). While any subnet is joined,
/// or a validator is prepared to propose (<see cref="ProposerPreparations"/>), whose block's sync aggregate is built from the
/// contributions, so is <c>sync_committee_contribution_and_proof</c>: checking a contribution needs the head state, which is captured
/// only while a validator client uses the node.
/// </para>
/// <para>
/// The joined subnets are advertised in <c>MetaData.syncnets</c>, which takes a new sequence number on every change, and in the ENR
/// <c>syncnets</c> entry. Unlike attestation subnets these are long-lived by definition, so the spec has a node advertise every one its
/// validators are assigned to.
/// </para>
/// <para>Thread safety: every member may be called from any thread and concurrently.</para>
/// </remarks>
public sealed class SyncCommitteeSubnets(IGossipRouter gossip, SyncCommitteeValidator validator, LocalMetadataSource metadata, BeaconDiscovery discovery, ProposerPreparations preparations, ILogManager logManager)
{
    private readonly ILogger _logger = logManager.GetClassLogger<SyncCommitteeSubnets>();
    private readonly Lock _lock = new();

    // The first epoch each subnet is no longer needed in; zero when no subscription named it.
    private readonly ulong[] _untilEpochs = new ulong[SyncCommitteeContribution.SubnetCount];
    // Null after a change that threw, when the topics joined are not known.
    private Syncnets? _joined = Syncnets.None;
    private bool? _contributionsJoined = false;

    /// <summary>Records that a local validator needs <paramref name="subnet"/> until <paramref name="untilEpoch"/>, exclusive.</summary>
    /// <remarks>At most one entry is held for each subnet, the latest end asked for.</remarks>
    public void Add(ulong subnet, ulong untilEpoch)
    {
        lock (_lock) _untilEpochs[subnet] = Math.Max(_untilEpochs[subnet], untilEpoch);
    }

    /// <summary>Joins the subnets a subscription still needs at <paramref name="currentEpoch"/>, leaves the others, and advertises the change.</summary>
    public void Update(ulong currentEpoch)
    {
        lock (_lock)
        {
            Syncnets wanted = Syncnets.None;
            for (ulong subnet = 0; subnet < SyncCommitteeContribution.SubnetCount; subnet++)
            {
                if (_untilEpochs[subnet] > currentEpoch) wanted = wanted.With(subnet);
            }

            bool contributionsWanted = !wanted.IsEmpty || !preparations.IsEmpty;
            bool subnetsChanged = wanted != _joined;
            if (!subnetsChanged && contributionsWanted == _contributionsJoined) return;
            _contributionsJoined = null;
            if (subnetsChanged)
            {
                _joined = null;
                for (ulong subnet = 0; subnet < SyncCommitteeContribution.SubnetCount; subnet++)
                {
                    SetJoined(GossipTopics.SyncCommitteeTopicNames[subnet], _untilEpochs[subnet] > currentEpoch, new SyncCommitteeMessageHandler(validator, subnet));
                }
            }

            SetJoined(GossipTopics.SyncCommitteeContributionAndProof, contributionsWanted, new SyncCommitteeContributionHandler(validator));
            _contributionsJoined = contributionsWanted;
            if (!subnetsChanged) return;
            metadata.SetSyncnets(wanted);
            discovery.UpdateLocalSyncnets(wanted);
            _joined = wanted;
            if (_logger.IsDebug) _logger.Debug($"Joined sync committee subnets {wanted} at epoch {currentEpoch}");
        }
    }

    private void SetJoined<T>(string topicName, bool join, IGossipMessageHandler<T> handler) where T : class
    {
        if (join) gossip.JoinTopic(topicName, handler);
        else gossip.LeaveTopic(topicName);
    }
}
