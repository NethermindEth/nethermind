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
using Nethermind.Logging;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>Joins the node's long-lived <c>beacon_attestation_{subnet_id}</c> topics and advertises them.</summary>
/// <remarks>
/// <para>
/// phase0/p2p-interface.md "Attestation subnet subscription": every node stays on <see cref="SubnetsPerNode"/> subnets chosen by its node id
/// for <see cref="EpochsPerSubnetSubscription"/> epochs, as a stable backbone for the subnets, and advertises them in <c>MetaData.attnets</c>,
/// which takes a new sequence number on every change, and in the ENR <c>attnets</c> entry.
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
/// <para>Thread safety: <see cref="Update"/> is called by the slot tick only.</para>
/// </remarks>
public sealed class AttestationSubnets(BeaconChainSpec spec, GossipRouter gossip, LocalMetadataSource metadata, BeaconDiscovery discovery, HeadSnapshotHolder headSnapshots, CommitteeCacheLru committees, ILogManager logManager)
{
    /// <summary>phase0/p2p-interface.md <c>SUBNETS_PER_NODE</c>.</summary>
    public const int SubnetsPerNode = 2;

    /// <summary>phase0/p2p-interface.md <c>EPOCHS_PER_SUBNET_SUBSCRIPTION</c>.</summary>
    public const ulong EpochsPerSubnetSubscription = 256;

    // phase0/p2p-interface.md ATTESTATION_SUBNET_PREFIX_BITS: ceillog2(ATTESTATION_SUBNET_COUNT) + ATTESTATION_SUBNET_EXTRA_BITS.
    private const int AttestationSubnetPrefixBits = 6;

    private readonly ILogger _logger = logManager.GetClassLogger<AttestationSubnets>();
    private Attnets _joined = Attnets.None;

    /// <summary>Joins the long-lived subnets of the epoch of <paramref name="currentSlot"/>, leaves the others, and advertises the change.</summary>
    /// <remarks>Nothing is joined before <see cref="BeaconDiscovery.Start"/> has loaded the node id.</remarks>
    internal void Update(ulong currentSlot)
    {
        if (discovery.LocalCustody?.NodeId is not { } nodeId) return;

        ulong epoch = spec.GetEpoch(currentSlot);
        Attnets wanted = epoch >= spec.GloasForkEpoch ? Attnets.None : ComputeSubscribedSubnets(nodeId, epoch);
        if (!wanted.IsEmpty && headSnapshots.Current?.State is ForkedBeaconState.OfFulu { State: { } headState })
        {
            ulong headEpoch = headState.GetCurrentEpoch();
            committees.GetOrBuild(headState, headEpoch);
            committees.GetOrBuild(headState, headEpoch + 1);
        }

        if (wanted == _joined) return;

        if (!wanted.IsEmpty) headSnapshots.CaptureState = true;
        gossip.SetAttestationSubnets(wanted);
        metadata.SetAttnets(wanted);
        discovery.UpdateLocalAttnets(wanted);
        // Last, so the next slot tick tries again when one of the updates threw.
        _joined = wanted;
        if (_logger.IsInfo) _logger.Info($"Joined long-lived attestation subnets {wanted} at epoch {epoch}");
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
}
