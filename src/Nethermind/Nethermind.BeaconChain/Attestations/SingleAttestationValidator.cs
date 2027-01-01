// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Attributes;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Metric;
using Nethermind.Libp2p.Protocols.Pubsub;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>
/// The electra and, for a Gloas slot, gloas/p2p-interface.md <c>beacon_attestation_{subnet_id}</c> rules for a <see cref="SingleAttestation"/>, checked against the
/// published head, for attestations received on a subnet and those submitted through the validator API alike.
/// </summary>
/// <remarks>
/// <para>
/// Every check reads one <see cref="HeadSnapshot"/>, whose post-state and fork-choice copy are never mutated after publication, so it runs
/// on the calling thread and never waits for the import worker. The committees and the signature domain come from the head state; fork choice
/// checks the vote again on the worker against its target state. The spec takes the committees from the vote's target state, which is not
/// held, so a vote on a chain whose shuffling differs from the head's is ignored rather than rejected by the head's committees.
/// </para>
/// <para>
/// The rules run in the spec's order, so a REJECT is returned only once every IGNORE ordered before it passed. The committees are those of
/// the slot's epoch, which the target epoch must match anyway. An accepted attestation marks its (target epoch, attester) pair seen and is
/// added to <see cref="AttestationPool"/>.
/// </para>
/// </remarks>
public sealed class SingleAttestationValidator(
    BeaconChainSpec spec,
    SlotClock slotClock,
    HeadSnapshotHolder headSnapshots,
    PubkeyCache pubkeys,
    CommitteeCacheLru committees,
    FailedBlockRoots failedBlocks,
    AttestationPool pool)
{
    /// <summary>The (target epoch, attester) pairs remembered: two epochs of two subnets with mainnet-sized committees of about 512; an evicted pair only has a later copy of its vote checked again.</summary>
    internal const int SeenAttesterCapacity = 1 << 16;

    private readonly LruKeyCache<(ulong TargetEpoch, ulong AttesterIndex)> _seenAttesters = new(SeenAttesterCapacity, "beacon gossip seen attesters");
    private volatile SnapshotNodes? _nodes;

    /// <summary>The slots the wall clock may be in, allowing <c>MAXIMUM_GOSSIP_CLOCK_DISPARITY</c> either way.</summary>
    internal (ulong Earliest, ulong Latest) CurrentSlots()
    {
        ulong currentSlot = slotClock.CurrentSlot;
        long now = slotClock.UnixMilliseconds;
        ulong latest = now + GossipRouter.MaximumGossipClockDisparityMs >= slotClock.SlotStartMilliseconds(currentSlot + 1) ? currentSlot + 1 : currentSlot;
        ulong earliest = currentSlot > 0 && now - GossipRouter.MaximumGossipClockDisparityMs <= slotClock.SlotStartMilliseconds(currentSlot) ? currentSlot - 1 : currentSlot;
        return (earliest, latest);
    }

    /// <summary>Checks <paramref name="attestation"/> and, when it passes, marks its attester seen for the target epoch and adds it to the pool.</summary>
    /// <param name="subnet">
    /// The subnet a gossip attestation arrived on, or <c>null</c> for one submitted locally. A local one skips the already-seen IGNORE, so a
    /// validator's own vote is accepted however the node saw it before, and the subnet REJECT: its subnet is computed instead.
    /// </param>
    /// <param name="verifySignature"><c>false</c> for a vote whose signature the caller verified before; every other rule still runs, and the vote is not pooled.</param>
    internal AttestationCheck Check(SingleAttestation attestation, ulong? subnet, bool verifySignature)
    {
        long started = Stopwatch.GetTimestamp();
        AttestationCheck check = CheckRules(attestation, subnet, verifySignature);
        if (Metrics.BeaconChainSingleAttestationCheckMicros is not NoopMetricObserver)
        {
            Metrics.ObserveMicros(Metrics.BeaconChainSingleAttestationCheckMicros, started, StableStringLabel.Get(check.Validity.ToString()));
        }
        return check;
    }

    private AttestationCheck CheckRules(SingleAttestation attestation, ulong? subnet, bool verifySignature)
    {
        if (attestation.Data is not { BeaconBlockRoot: { } blockRoot, Source: not null, Target: { Root: { } targetRoot } target } data)
            return AttestationCheck.Reject(GossipDropReason.InvalidField, "The attestation has no data.");

        (ulong, ulong) seenKey = (target.Epoch, attestation.AttesterIndex);
        if (subnet is not null && _seenAttesters.Get(seenKey))
            return AttestationCheck.Ignore(GossipDropReason.Duplicate, $"An attestation of validator {attestation.AttesterIndex} for target epoch {target.Epoch} was already seen.");
        BeaconFork fork = spec.GetFork(data.Slot);
        if (data.Index > fork.MaxAttestationDataIndex) return AttestationCheck.Reject(GossipDropReason.InvalidField, $"The attestation data index {data.Index} is above {fork.MaxAttestationDataIndex}.");
        if (headSnapshots.Current is not { Status.HeadRoot: { } headRoot, ForkChoice: { } forkChoice, State: { } state })
            return AttestationCheck.Ignore(GossipDropReason.Unverifiable, "The head state is not captured yet.");

        SnapshotNodes snapshot = NodesOf(forkChoice);
        Dictionary<Hash256, ForkChoiceSnapshotNode> nodes = snapshot.Nodes;
        if (!nodes.TryGetValue(blockRoot, out ForkChoiceSnapshotNode? block))
            return failedBlocks.Contains(blockRoot)
                ? AttestationCheck.Reject(GossipDropReason.InvalidField, $"Block {blockRoot} failed validation.")
                : AttestationCheck.Ignore(GossipDropReason.UnknownBlock, $"Block {blockRoot} is not known.");
        if (block.ExecutionStatus == ExecutionStatus.Invalid)
            return AttestationCheck.Reject(GossipDropReason.InvalidField, $"Block {blockRoot}'s execution payload is invalid.");

        ulong epoch = spec.GetEpoch(data.Slot);
        ulong headEpoch = state.GetCurrentEpoch();
        // MIN_SEED_LOOKAHEAD: a state knows the shufflings of its previous, current and next epochs.
        if (epoch > headEpoch + 1 || epoch + 1 < headEpoch)
            return AttestationCheck.Ignore(GossipDropReason.Unverifiable, $"The head at epoch {headEpoch} does not know the committees of epoch {epoch}.");
        // The shuffling of an epoch is fixed by the last block before the previous epoch; at epoch 0 and 1 every chain shares genesis.
        if (epoch > 1)
        {
            ulong dependentSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch - 1) - 1;
            if (snapshot.AncestorAtSlot(blockRoot, dependentSlot) is { } dependentRoot && dependentRoot != snapshot.AncestorAtSlot(headRoot, dependentSlot))
                return AttestationCheck.Ignore(GossipDropReason.Unverifiable, $"Block {blockRoot} is on a chain whose shuffling of epoch {epoch} differs from the head's.");
        }

        CommitteeCache epochCommittees = committees.GetOrBuild(state, epoch);
        if (attestation.CommitteeIndex >= (ulong)epochCommittees.CommitteesPerSlot)
            return AttestationCheck.Reject(GossipDropReason.InvalidField, $"Committee index {attestation.CommitteeIndex} is out of range ({epochCommittees.CommitteesPerSlot} committees per slot).");
        ulong expectedSubnet = GossipTopics.ComputeSubnetForAttestation((ulong)epochCommittees.CommitteesPerSlot, data.Slot, attestation.CommitteeIndex);
        if (subnet is { } receivedOn && receivedOn != expectedSubnet)
            return AttestationCheck.Reject(GossipDropReason.InvalidField, $"The attestation belongs on subnet {expectedSubnet}, not {receivedOn}.");

        (ulong earliestSlot, ulong latestSlot) = CurrentSlots();
        if (data.Slot > latestSlot) return AttestationCheck.Ignore(GossipDropReason.FutureSlot, $"Slot {data.Slot} is in the future.");
        if (epoch + 1 < spec.GetEpoch(earliestSlot)) return AttestationCheck.Ignore(GossipDropReason.StaleSlot, $"Epoch {epoch} is neither the current nor the previous epoch.");
        if (target.Epoch != epoch) return AttestationCheck.Reject(GossipDropReason.InvalidField, $"Target epoch {target.Epoch} is not the epoch {epoch} of the slot.");

        ReadOnlySpan<int> committee = epochCommittees.GetBeaconCommittee(data.Slot, (int)attestation.CommitteeIndex);
        int position = attestation.AttesterIndex < int.MaxValue ? committee.IndexOf((int)attestation.AttesterIndex) : -1;
        if (position < 0)
            return AttestationCheck.Reject(GossipDropReason.InvalidField, $"Validator {attestation.AttesterIndex} is not in committee {attestation.CommitteeIndex} at slot {data.Slot}.");

        Hash256 dataRoot = SszRoots.HashTreeRoot(data);
        if (verifySignature && !IsSignatureValid(state, attestation.AttesterIndex, dataRoot, target.Epoch, attestation.Signature))
            return AttestationCheck.Reject(GossipDropReason.InvalidSignature, "The signature is invalid.");
        if (snapshot.CheckpointBlock(blockRoot, epoch, null) != targetRoot)
            return AttestationCheck.Reject(GossipDropReason.InvalidField, $"Target {targetRoot} is not the checkpoint block of {blockRoot}.");
        CheckpointRef finalized = forkChoice.FinalizedCheckpoint;
        CheckpointRef? trusted = finalized == forkChoice.BootstrapCheckpoint ? forkChoice.BootstrapCheckpoint : null;
        if (snapshot.CheckpointBlock(blockRoot, finalized.Epoch, trusted) != finalized.Root)
            return AttestationCheck.Ignore(GossipDropReason.NotFinalizedDescendant, $"Block {blockRoot} does not descend from the finalized checkpoint {finalized}.");
        if (CheckPayloadStatus(data, block) is { } payloadRefusal) return payloadRefusal;

        // Set is false when a concurrent copy of the vote was accepted first.
        if (!_seenAttesters.Set(seenKey) && subnet is not null)
            return AttestationCheck.Ignore(GossipDropReason.Duplicate, $"An attestation of validator {attestation.AttesterIndex} for target epoch {target.Epoch} was already seen.");

        if (verifySignature) pool.Add(data, dataRoot, attestation.CommitteeIndex, committee.Length, position, attestation.Signature);
        return new AttestationCheck(MessageValidity.Accepted, default, null, expectedSubnet, new Attestation
        {
            AggregationBits = new BitArray(committee.Length) { [position] = true },
            Data = data,
            Signature = attestation.Signature,
            CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [(int)attestation.CommitteeIndex] = true },
        });
    }

    /// <summary>gloas/p2p-interface.md <c>verify_attestation_payload_status</c>, with the verdict fork choice gives an aggregate: a payload found invalid is refused though it is no longer held.</summary>
    /// <returns>What refuses the attestation, or <c>null</c>.</returns>
    private static AttestationCheck? CheckPayloadStatus(AttestationData data, ForkChoiceSnapshotNode block)
    {
        if (data.Index == 0) return null;
        if (block.Slot == data.Slot) return AttestationCheck.Reject(GossipDropReason.InvalidField, $"The attestation votes for the payload of block {block.Root} in the block's own slot.");
        if (block.PayloadInvalid) return AttestationCheck.Reject(GossipDropReason.InvalidField, $"The execution payload voted for of block {block.Root} is invalid.");
        if (!block.PayloadHeld) return AttestationCheck.Ignore(GossipDropReason.Unverifiable, $"The execution payload voted for of block {block.Root} was not seen.");
        if (!block.PayloadValid) return AttestationCheck.Ignore(GossipDropReason.Unverifiable, $"The execution payload voted for of block {block.Root} is optimistic.");
        return null;
    }

    private bool IsSignatureValid(ForkedBeaconState state, ulong validatorIndex, Hash256 dataRoot, ulong targetEpoch, BlsSignature signature)
    {
        long started = Stopwatch.GetTimestamp();
        if (!SignatureSets.TryGetValidatorKey(pubkeys, state.ReadOnlyValidators, validatorIndex, out G1Affine key)) return false;
        // Not get_domain of the head state: before the first block of a fork, that state still names the earlier fork's version.
        Hash256 domain = Domains.ComputeDomain(DomainType.BeaconAttester, spec.VersionForEpoch(targetEpoch), spec.GenesisValidatorsRoot);
        bool valid = BlockSignatureBatch.Verify(pubkeys.SignatureVerifier, key, signature, Domains.ComputeSigningRoot(dataRoot, domain), null);
        Metrics.ObserveMicros(Metrics.BeaconChainSingleAttestationSignatureMicros, started);
        return valid;
    }

    private SnapshotNodes NodesOf(ForkChoiceSnapshot forkChoice)
    {
        SnapshotNodes? indexed = _nodes;
        if (!ReferenceEquals(indexed?.Snapshot, forkChoice))
        {
            Dictionary<Hash256, ForkChoiceSnapshotNode> nodes = [with(forkChoice.Nodes.Count)];
            foreach (ForkChoiceSnapshotNode node in forkChoice.Nodes) nodes[node.Root] = node;
            _nodes = indexed = new SnapshotNodes(forkChoice, nodes);
        }

        return indexed!;
    }

    /// <returns>The latest block of <paramref name="blockRoot"/>'s chain at or before <paramref name="slot"/>, or <c>null</c> when that block is below the snapshot.</returns>
    private static Hash256? AncestorAtSlot(Dictionary<Hash256, ForkChoiceSnapshotNode> nodes, Hash256 blockRoot, ulong slot)
    {
        for (ForkChoiceSnapshotNode? node = nodes.GetValueOrDefault(blockRoot); node is not null; node = node.ParentRoot is { } parent ? nodes.GetValueOrDefault(parent) : null)
        {
            if (node.Slot <= slot) return node.Root;
        }

        return null;
    }

    /// <summary>fork-choice.md <c>get_checkpoint_block</c> over the snapshot: the latest block of <paramref name="blockRoot"/>'s chain at or before the first slot of <paramref name="epoch"/>.</summary>
    /// <param name="trusted">The bootstrap checkpoint, whose parentless block counts as the checkpoint block of its epoch though it may be after the epoch's first slot.</param>
    /// <returns><c>null</c> when that block is below the snapshot.</returns>
    private static Hash256? CheckpointBlock(Dictionary<Hash256, ForkChoiceSnapshotNode> nodes, Hash256 blockRoot, ulong epoch, CheckpointRef? trusted)
    {
        ulong startSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch);
        for (ForkChoiceSnapshotNode? node = nodes.GetValueOrDefault(blockRoot); node is not null; node = node.ParentRoot is { } parent ? nodes.GetValueOrDefault(parent) : null)
        {
            if (node.Slot <= startSlot) return node.Root;
            if (node.ParentRoot is null && trusted is { } checkpoint && node.Root == checkpoint.Root && epoch == checkpoint.Epoch)
                return node.Root;
        }

        return null;
    }

    private sealed record SnapshotNodes(ForkChoiceSnapshot Snapshot, Dictionary<Hash256, ForkChoiceSnapshotNode> Nodes)
    {
        // The votes of a slot name few blocks, and without finality a walk is as long as the unfinalized chain, so each is done once for a snapshot.
        private readonly ConcurrentDictionary<(Hash256 BlockRoot, ulong Slot), Hash256?> _ancestors = new();
        private readonly ConcurrentDictionary<(Hash256 BlockRoot, ulong Epoch, CheckpointRef? Trusted), Hash256?> _checkpointBlocks = new();

        public Hash256? AncestorAtSlot(Hash256 blockRoot, ulong slot) =>
            _ancestors.GetOrAdd((blockRoot, slot), static (key, nodes) => SingleAttestationValidator.AncestorAtSlot(nodes, key.BlockRoot, key.Slot), Nodes);

        public Hash256? CheckpointBlock(Hash256 blockRoot, ulong epoch, CheckpointRef? trusted) =>
            _checkpointBlocks.GetOrAdd((blockRoot, epoch, trusted), static (key, nodes) => SingleAttestationValidator.CheckpointBlock(nodes, key.BlockRoot, key.Epoch, key.Trusted), Nodes);
    }
}

/// <summary>The outcome of <see cref="SingleAttestationValidator.Check"/>.</summary>
/// <param name="Reason">Why an attestation that is not accepted was dropped.</param>
/// <param name="Refusal">What refused an attestation that is not accepted, for the one who submitted it.</param>
/// <param name="Subnet">The subnet an accepted attestation is published on.</param>
/// <param name="Vote">An accepted attestation in the form fork choice takes.</param>
internal readonly record struct AttestationCheck(MessageValidity Validity, GossipDropReason Reason, string? Refusal, ulong Subnet, Attestation? Vote)
{
    public static AttestationCheck Reject(GossipDropReason reason, string refusal) => new(MessageValidity.Rejected, reason, refusal, 0, null);
    public static AttestationCheck Ignore(GossipDropReason reason, string refusal) => new(MessageValidity.Ignored, reason, refusal, 0, null);
}
