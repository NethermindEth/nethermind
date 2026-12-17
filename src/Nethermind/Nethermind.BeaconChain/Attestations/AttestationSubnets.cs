// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>
/// Joins the node's long-lived <c>beacon_attestation_{subnet_id}</c> topics and advertises them, and joins the topics local aggregators
/// collect from for the slots they aggregate in. Queues the attestations received on them that pass every gossip rule for fork choice.
/// </summary>
/// <remarks>
/// <para>
/// phase0/p2p-interface.md "Attestation subnet subscription": every node stays on <see cref="SubnetsPerNode"/> subnets chosen by its node id
/// for <see cref="EpochsPerSubnetSubscription"/> epochs, as a stable backbone for the subnets, and advertises them in <c>MetaData.attnets</c>,
/// which takes a new sequence number on every change, and in the ENR <c>attnets</c> entry.
/// </para>
/// <para>
/// phase0/validator.md "Lookahead": an aggregator subscribes to its committee's subnet, while an attester that does not aggregate only
/// publishes there, by fanout. A subnet is joined <see cref="JoinLeadSlots"/> before the first aggregation slot that needs it, so its mesh
/// forms before the attestations are sent, and left once that slot has passed. These short-lived subnets are not advertised.
/// </para>
/// <para>
/// Attestations on a joined subnet are checked against the head state, so joining turns <see cref="HeadSnapshotHolder.CaptureState"/> on.
/// The Beacon API and the validator API share that flag, so it stays on once the subnets are left.
/// Attestation topics are not joined on a Gloas digest, so no subnet is advertised from the Gloas fork on.
/// </para>
/// <para>
/// While a subnet is joined, every <see cref="Update"/> builds the committees of the head's epoch and the next one, so the first attestation
/// of an epoch does not build them on a peer's read loop while holding the lock of the shared <see cref="CommitteeCacheLru"/>.
/// </para>
/// <para>Thread safety: every member may be called from any thread and concurrently.</para>
/// </remarks>
public sealed class AttestationSubnets
{
    /// <summary>phase0/p2p-interface.md <c>SUBNETS_PER_NODE</c>.</summary>
    public const int SubnetsPerNode = 2;

    /// <summary>phase0/p2p-interface.md <c>EPOCHS_PER_SUBNET_SUBSCRIPTION</c>.</summary>
    public const ulong EpochsPerSubnetSubscription = 256;

    /// <summary>The slots before an aggregation slot at which its subnet is joined: enough heartbeats for the mesh to graft.</summary>
    internal const ulong JoinLeadSlots = 2;

    // phase0/p2p-interface.md ATTESTATION_SUBNET_PREFIX_BITS: ceillog2(ATTESTATION_SUBNET_COUNT) + ATTESTATION_SUBNET_EXTRA_BITS.
    private const int AttestationSubnetPrefixBits = 6;

    /// <summary>The most attestations from joined subnets queued for fork choice per wall slot, so they cannot take the room of aggregates.</summary>
    /// <remarks>Each costs the worker a second signature check against its target state; one past the budget still reaches fork choice in the aggregates that include it.</remarks>
    private const int SubnetAttestationsPerSlot = BeaconSyncOrchestrator.VoteQueueCapacity / 4;

    private readonly BeaconChainSpec _spec;
    private readonly SlotClock _slotClock;
    private readonly IGossipRouter _gossip;
    private readonly IBeaconSyncOrchestrator _orchestrator;
    private readonly LocalMetadataSource _metadata;
    private readonly BeaconDiscovery _discovery;
    private readonly HeadSnapshotHolder _headSnapshots;
    private readonly CommitteeCacheLru _committees;
    private readonly SingleAttestationValidator _validator;
    private readonly ILogger _logger;
    private readonly PerSlotBudget _subnetAttestations = new(SubnetAttestationsPerSlot);
    private readonly Lock _lock = new();
    private readonly HashSet<(ulong Subnet, ulong Slot)> _aggregations = [];
    private Attnets _longLived = Attnets.None;
    // Null after a change that threw, when the topics joined are not known.
    private Attnets? _joined = Attnets.None;
    private Attnets _advertised = Attnets.None;

    public AttestationSubnets(BeaconChainSpec spec, SlotClock slotClock, IGossipRouter gossip, IBeaconSyncOrchestrator orchestrator, LocalMetadataSource metadata, BeaconDiscovery discovery,
        HeadSnapshotHolder headSnapshots, CommitteeCacheLru committees, SingleAttestationValidator validator, ILogManager logManager)
    {
        _spec = spec;
        _slotClock = slotClock;
        _gossip = gossip;
        _orchestrator = orchestrator;
        _metadata = metadata;
        _discovery = discovery;
        _headSnapshots = headSnapshots;
        _committees = committees;
        _validator = validator;
        _logger = logManager.GetClassLogger<AttestationSubnets>();
        orchestrator.GossipSlotStarted += Update;
    }

    /// <summary>Records that a local aggregator collects the attestations of <paramref name="subnet"/> in <paramref name="slot"/>.</summary>
    /// <remarks>The caller bounds <paramref name="slot"/>, so at most one entry for each subnet and slot of the lookahead is held.</remarks>
    internal void Add(ulong subnet, ulong slot)
    {
        lock (_lock) _aggregations.Add((subnet, slot));
    }

    /// <summary>Joins the long-lived subnets of the epoch of <paramref name="currentSlot"/> and the aggregation subnets near it, leaves the others, and advertises the change.</summary>
    /// <remarks>
    /// Called on <see cref="IBeaconSyncOrchestrator.GossipSlotStarted"/>, so a long-lived subnet is advertised only once its topics are joined. No long-lived
    /// subnet is joined before <see cref="BeaconDiscovery.Start"/> has loaded the node id.
    /// </remarks>
    internal void Update(ulong currentSlot)
    {
        if (_discovery.LocalCustody?.NodeId is { } nodeId)
        {
            ulong epoch = _spec.GetEpoch(currentSlot);
            Attnets longLived = epoch >= _spec.GloasForkEpoch ? Attnets.None : ComputeSubscribedSubnets(nodeId, epoch);
            if (!longLived.IsEmpty && _headSnapshots.Current?.State is ForkedBeaconState.OfFulu { State: { } headState })
            {
                ulong headEpoch = headState.GetCurrentEpoch();
                _committees.GetOrBuild(headState, headEpoch);
                _committees.GetOrBuild(headState, headEpoch + 1);
            }

            lock (_lock) _longLived = longLived;
        }

        JoinAggregations(currentSlot);
    }

    /// <summary>Joins the long-lived subnets last set by <see cref="Update"/> and the subnets an aggregation within <see cref="JoinLeadSlots"/> of <paramref name="currentSlot"/> needs, and leaves the others.</summary>
    internal void JoinAggregations(ulong currentSlot)
    {
        lock (_lock)
        {
            Attnets wanted = _longLived;
            _aggregations.RemoveWhere(aggregation => aggregation.Slot < currentSlot);
            foreach ((ulong subnet, ulong slot) in _aggregations)
            {
                if (slot <= currentSlot + JoinLeadSlots) wanted = wanted.With(subnet);
            }

            if (wanted != _joined)
            {
                if (!wanted.IsEmpty) _headSnapshots.CaptureState = true;
                Attnets? joined = _joined;
                _joined = null;
                for (ulong subnet = 0; subnet < GossipTopics.AttestationSubnetCount; subnet++)
                {
                    bool join = wanted.Contains(subnet);
                    if (joined is not null && join == joined.Contains(subnet)) continue;
                    string name = GossipTopics.BeaconAttestationTopicNames[subnet];
                    if (join) _gossip.AddTopic(name, BeaconFork.Fulu, new SubnetHandler(this, subnet));
                    else _gossip.RemoveTopic(name, BeaconFork.Fulu);
                }

                _joined = wanted;
                if (_logger.IsDebug) _logger.Debug($"Joined attestation subnets {wanted} at slot {currentSlot}");
            }

            if (_longLived != _advertised)
            {
                _metadata.SetAttnets(_longLived);
                _discovery.UpdateLocalAttnets(_longLived);
                _advertised = _longLived;
                if (_logger.IsInfo) _logger.Info($"Joined long-lived attestation subnets {_longLived} at epoch {_spec.GetEpoch(currentSlot)}");
            }
        }
    }

    /// <summary>phase0/p2p-interface.md <c>compute_subscribed_subnets</c>.</summary>
    /// <param name="nodeId">The node's raw discv5 node id, the big-endian encoding of the spec's <c>NodeID</c> integer.</param>
    public static Attnets ComputeSubscribedSubnets(Hash256 nodeId, ulong epoch)
    {
        ReadOnlySpan<byte> nodeIdBytes = nodeId.Bytes;
        int nodeIdPrefix = nodeIdBytes[0] >> (8 - AttestationSubnetPrefixBits);
        // node_id % EPOCHS_PER_SUBNET_SUBSCRIPTION: the lowest byte.
        ulong nodeOffset = nodeIdBytes[^1];

        Span<byte> period = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(period, (epoch + nodeOffset) / EpochsPerSubnetSubscription);
        Span<byte> permutationSeed = stackalloc byte[Hash256.Size];
        ThreadSha256.HashData(period, permutationSeed);
        int permutatedPrefix = SwapOrNotShuffle.ComputeShuffledIndex(nodeIdPrefix, 1 << AttestationSubnetPrefixBits, permutationSeed);

        Attnets subnets = Attnets.None;
        for (int index = 0; index < SubnetsPerNode; index++)
        {
            subnets = subnets.With((ulong)(permutatedPrefix + index) % GossipTopics.AttestationSubnetCount);
        }

        return subnets;
    }

    private GossipTopicResult HandleAttestation(ulong subnet, ReadOnlySpan<byte> payload)
    {
        SingleAttestation attestation;
        try
        {
            SingleAttestation.Decode(payload, out attestation);
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Malformed attestation on subnet {subnet}: {e.Message}");
            return GossipTopicResult.Drop(MessageValidity.Rejected, GossipDropReason.InvalidSsz);
        }

        AttestationCheck check = _validator.Check(attestation, subnet, verifySignature: true);
        // Already accepted and forwarded on its subnet, so a vote fork choice cannot take now is dropped without a verdict to give.
        // One the full vote queue refuses still counts against the slot's budget: the worker is behind as it is.
        if (check.Vote is { } vote && _subnetAttestations.TryTake(_slotClock.CurrentSlot)) _orchestrator.QueueGossipAttestation(vote);
        return check.Validity == MessageValidity.Accepted ? GossipTopicResult.Accept() : GossipTopicResult.Drop(check.Validity, check.Reason);
    }

    private sealed class SubnetHandler(AttestationSubnets subnets, ulong subnet) : IGossipTopicHandler
    {
        // Fixed-size SSZ: committee_index and attester_index (8 + 8), AttestationData (8 + 8 + 32 + 40 + 40) and the BLS signature (96).
        public int MaxMessageSize => 240;

        public GossipTopicResult Handle(ReadOnlySpan<byte> payload) => subnets.HandleAttestation(subnet, payload);
    }
}
