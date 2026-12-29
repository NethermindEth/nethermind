// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.SyncCommittee;
using System.Collections.Concurrent;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;

namespace Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;

/// <summary>Serves <see cref="ISyncCommitteeApi"/> from the head the import worker last published (<see cref="ValidatorApiHead"/>).</summary>
/// <remarks>
/// Sync committee messages and contributions go through their gossip checks in <see cref="SyncCommitteeValidator"/> on the calling thread
/// against the head snapshot, are published, and are pooled in the <see cref="SyncCommitteePool"/> contributions are served from; they never
/// reach the worker, as fork choice does not count them. An accepted contribution whose publication failed is held until the slot after its
/// own ends, and published when it is submitted again.
/// </remarks>
public sealed class SyncCommitteeApi(
    BeaconChainSpec spec,
    SlotClock slotClock,
    HeadSnapshotHolder headSnapshots,
    SyncCommitteeValidator syncCommitteeValidator,
    SyncCommitteePool syncCommitteePool,
    SyncCommitteeSubnets syncCommitteeSubnets,
    ValidatorApiHead apiHead) : ISyncCommitteeApi
{
    // Accepted contributions whose publication failed, by what gossip marks an aggregator seen by.
    private readonly ConcurrentDictionary<(ulong Slot, ulong AggregatorIndex, ulong SubcommitteeIndex), byte[]> _unpublished = new();

    /// <inheritdoc/>
    public ValueTask<DutiesResult<SyncDuty>> GetSyncDuties(ulong epoch, IReadOnlyList<ulong> validatorIndices, CancellationToken cancellationToken)
    {
        ulong period = epoch / Presets.EpochsPerSyncCommitteePeriod;
        ulong currentPeriod = slotClock.CurrentEpoch / Presets.EpochsPerSyncCommitteePeriod;
        if (period > currentPeriod + 1) throw ValidatorApiHead.InvalidRequest($"Epoch {epoch} is in sync-committee period {period}, after the next period {currentPeriod + 1}.");
        apiHead.RefuseGloas(epoch);
        (HeadSnapshot head, ForkedBeaconState state) = apiHead.RequireHeadState();
        ulong headPeriod = BeaconStateAccessors.ComputeEpochAtSlot(state.Slot) / Presets.EpochsPerSyncCommitteePeriod;
        SyncCommittee committee = period == headPeriod ? state.CurrentSyncCommittee
            : period == headPeriod + 1 ? state.NextSyncCommittee
            : period > headPeriod ? throw ValidatorApiHead.NotReady($"The head in sync-committee period {headPeriod} is too far behind to know period {period}.")
            : throw ValidatorApiHead.InvalidRequest($"Sync-committee period {period} is before the period {headPeriod} of the head.");

        BlsPublicKey[] members = committee.Pubkeys!;
        ReadOnlySpan<Validator> validators = state.Validators;
        Dictionary<BlsPublicKey, List<ulong>?> positions = [with(Math.Min(validatorIndices.Count, members.Length))];
        foreach (ulong validatorIndex in validatorIndices)
        {
            if (validatorIndex < (ulong)validators.Length)
                positions.TryAdd(validators[(int)validatorIndex].Pubkey, null);
        }
        for (int position = 0; position < members.Length; position++)
        {
            if (positions.TryGetValue(members[position], out List<ulong>? held))
            {
                if (held is null) positions[members[position]] = held = [];
                held.Add((ulong)position);
            }
        }

        List<SyncDuty> duties = [];
        foreach (ulong validatorIndex in validatorIndices)
        {
            if (validatorIndex < (ulong)validators.Length && positions.TryGetValue(validators[(int)validatorIndex].Pubkey, out List<ulong>? held) && held is not null)
                duties.Add(new SyncDuty(validators[(int)validatorIndex].Pubkey, validatorIndex, held));
        }

        return new(new DutiesResult<SyncDuty>(null, !head.ExecutionInSync, duties));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The subnet of each position is joined at once, until the subscription's <c>until_epoch</c> (<see cref="SyncCommitteeSubnets"/>): the
    /// validator client chooses how far ahead of its period it subscribes.
    /// </remarks>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> for a position outside the committee or an <c>until_epoch</c> after the next sync
    /// committee period; then nothing is subscribed.
    /// </exception>
    public ValueTask SubscribeToSyncCommittees(IReadOnlyList<SyncCommitteeSubscription> subscriptions, CancellationToken cancellationToken)
    {
        ulong currentEpoch = slotClock.CurrentEpoch;
        ulong endEpoch = (currentEpoch / Presets.EpochsPerSyncCommitteePeriod + 2) * Presets.EpochsPerSyncCommitteePeriod;
        foreach (SyncCommitteeSubscription subscription in subscriptions)
        {
            if (subscription.UntilEpoch > endEpoch) throw ValidatorApiHead.InvalidRequest($"Until epoch {subscription.UntilEpoch} is after the next sync committee period, which ends at epoch {endEpoch}.");
            foreach (ulong position in subscription.SyncCommitteeIndices)
            {
                if (position >= Presets.SyncCommitteeSize) throw ValidatorApiHead.InvalidRequest($"Sync committee index {position} is not below the committee size {Presets.SyncCommitteeSize}.");
            }
        }

        // Checking the messages of a joined subnet needs the head state.
        headSnapshots.CaptureState = true;
        foreach (SyncCommitteeSubscription subscription in subscriptions)
        {
            foreach (ulong position in subscription.SyncCommitteeIndices)
                syncCommitteeSubnets.Add(position / SyncCommitteeContribution.SubcommitteeSize, subscription.UntilEpoch);
        }

        syncCommitteeSubnets.Update(currentEpoch);
        return default;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Applies the altair/p2p-interface.md <c>sync_committee_{subnet_id}</c> checks against the head snapshot for every subnet of the
    /// validator, except the per-subnet "already seen" IGNORE, which guards relays rather than a node's own validators.
    /// </remarks>
    public ValueTask<IReadOnlyList<SubmissionFailure>> SubmitSyncCommitteeMessages(IReadOnlyList<SyncCommitteeMessage> messages, CancellationToken cancellationToken)
    {
        if (messages.Count > Presets.SyncCommitteeSize) throw ValidatorApiHead.InvalidRequest($"At most {Presets.SyncCommitteeSize} sync committee messages may be submitted at once.");
        foreach (SyncCommitteeMessage message in messages) apiHead.RefuseGloas(spec.GetEpoch(message.Slot));
        apiHead.RequireFuluHeadState();

        List<SubmissionFailure> failures = [];
        for (int i = 0; i < messages.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SyncCommitteeCheck check = syncCommitteeValidator.CheckMessage(messages[i], subnet: null);
            if ((check.Refusal ?? Publish(messages[i], check.Subnets)) is { } refusal) failures.Add(new SubmissionFailure(i, refusal));
        }

        return new(failures);
    }

    /// <inheritdoc/>
    /// <remarks>Served from the <see cref="SyncCommitteePool"/>, which aggregates every message the node validated for the vote.</remarks>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.NotReady"/> while the block is optimistic (beacon-APIs <c>produceSyncCommitteeContribution</c>),
    /// <see cref="BeaconNodeApiError.NotFound"/> once its payload is invalid or fork choice no longer holds it, and
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> for a subcommittee index past the last.
    /// </exception>
    public ValueTask<SyncCommitteeContribution> ProduceSyncCommitteeContribution(ulong slot, ulong subcommitteeIndex, Hash256 beaconBlockRoot, CancellationToken cancellationToken)
    {
        apiHead.RefuseGloas(spec.GetEpoch(slot));
        if (subcommitteeIndex >= SyncCommitteeContribution.SubnetCount) throw ValidatorApiHead.InvalidRequest($"Subcommittee index {subcommitteeIndex} is not below {SyncCommitteeContribution.SubnetCount}.");
        ExecutionStatus? status = null;
        foreach (ForkChoiceSnapshotNode node in headSnapshots.Current?.ForkChoice?.Nodes ?? [])
        {
            if (node.Root == beaconBlockRoot) status = node.ExecutionStatus;
        }

        if (status == ExecutionStatus.Optimistic) throw ValidatorApiHead.NotReady($"Block {beaconBlockRoot} is optimistic.");
        if (status is not (ExecutionStatus.Valid or ExecutionStatus.Irrelevant))
            throw new BeaconNodeApiException(BeaconNodeApiError.NotFound, $"Block {beaconBlockRoot} has an invalid execution payload or is no longer held by fork choice.");

        return new(syncCommitteePool.GetContribution(slot, beaconBlockRoot, subcommitteeIndex)
            ?? throw new BeaconNodeApiException(BeaconNodeApiError.NotFound, $"No sync committee message of subcommittee {subcommitteeIndex} at slot {slot} for block {beaconBlockRoot} is held."));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Applies the altair/p2p-interface.md <c>sync_committee_contribution_and_proof</c> checks against the head snapshot. A contribution
    /// ignored because gossip already covers it, by its aggregator or by a superset of its bits, is neither published again nor refused:
    /// the network has it.
    /// </remarks>
    public ValueTask<IReadOnlyList<SubmissionFailure>> SubmitContributionAndProofs(IReadOnlyList<SignedContributionAndProof> contributions, CancellationToken cancellationToken)
    {
        if (contributions.Count > Presets.SyncCommitteeSize) throw ValidatorApiHead.InvalidRequest($"At most {Presets.SyncCommitteeSize} contributions may be submitted at once.");
        foreach (SignedContributionAndProof contribution in contributions)
        {
            if (contribution.Message?.Contribution is { } contributed) apiHead.RefuseGloas(spec.GetEpoch(contributed.Slot));
        }

        apiHead.RequireFuluHeadState();
        foreach (KeyValuePair<(ulong Slot, ulong AggregatorIndex, ulong SubcommitteeIndex), byte[]> held in _unpublished)
        {
            if (held.Key.Slot + 1 < slotClock.CurrentSlot) _unpublished.TryRemove(held.Key, out _);
        }

        List<SubmissionFailure> failures = [];
        for (int i = 0; i < contributions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SignedContributionAndProof contribution = contributions[i];
            SyncCommitteeCheck check = syncCommitteeValidator.CheckContribution(contribution);
            string? refusal = check switch
            {
                { Validity: MessageValidity.Accepted } => Publish(contribution, seen: false),
                { Validity: MessageValidity.Ignored, Reason: GossipDropReason.Duplicate } => Publish(contribution, seen: true),
                _ => check.Refusal,
            };
            if (refusal is not null) failures.Add(new SubmissionFailure(i, refusal));
        }

        return new(failures);
    }

    /// <summary>Publishes <paramref name="signed"/>, or when it was already <paramref name="seen"/>, only if its own earlier publication failed.</summary>
    /// <returns>Why the contribution was not published, or <c>null</c>.</returns>
    private string? Publish(SignedContributionAndProof signed, bool seen)
    {
        SyncCommitteeContribution contribution = signed.Message!.Contribution!;
        (ulong, ulong, ulong) held = (contribution.Slot, signed.Message.AggregatorIndex, contribution.SubcommitteeIndex);
        byte[]? unpublished = null;
        if (seen && !_unpublished.TryGetValue(held, out unpublished)) return null;

        byte[] compressed = Snappy.CompressToArray(SignedContributionAndProof.Encode(signed));
        if (unpublished is not null)
        {
            // Claimed, so that an overlapping retry of the same contribution does not publish it too.
            if (!unpublished.AsSpan().SequenceEqual(compressed) || !_unpublished.TryRemove(new(held, unpublished))) return null;
            // The gossip checks of a retry stop at the duplicate, before the slot, which peers still check.
            if (GossipRules.CurrentSlotRefusal(slotClock, contribution.Slot) is not null) return $"Slot {contribution.Slot} has passed.";
        }

        string? refusal = apiHead.Publish(GossipTopics.Topic(ForkDigest.Compute(spec, spec.GetEpoch(contribution.Slot)), GossipTopics.SyncCommitteeContributionAndProof), compressed, "contribution");
        if (refusal is not null) _unpublished[held] = compressed;
        return refusal;
    }

    /// <summary>Publishes <paramref name="message"/> on each sync committee subnet set in <paramref name="subnets"/>.</summary>
    /// <returns>Why the message was not published, or <c>null</c>.</returns>
    private string? Publish(SyncCommitteeMessage message, ulong subnets)
    {
        ForkDigest digest = ForkDigest.Compute(spec, spec.GetEpoch(message.Slot));
        byte[] compressed = Snappy.CompressToArray(SyncCommitteeMessage.Encode(message));
        for (int subnet = 0; subnet < SyncCommitteeContribution.SubnetCount; subnet++)
        {
            if ((subnets >> subnet & 1) != 0 && apiHead.Publish(GossipTopics.Topic(digest, GossipTopics.SyncCommitteeTopicNames[subnet]), compressed, "sync committee message") is { } refusal)
                return refusal;
        }

        return null;
    }
}
