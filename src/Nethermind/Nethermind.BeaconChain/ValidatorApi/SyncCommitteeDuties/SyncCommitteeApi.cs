// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;

/// <summary>Serves <see cref="ISyncCommitteeApi"/> from the head the import worker last published (<see cref="ValidatorApiHead"/>).</summary>
/// <remarks>Only the sync-committee duties are served; subscriptions, messages and contributions are refused as not supported.</remarks>
public sealed class SyncCommitteeApi(SlotClock slotClock, ValidatorApiHead apiHead) : ISyncCommitteeApi
{
    /// <inheritdoc/>
    public ValueTask<DutiesResult<SyncDuty>> GetSyncDuties(ulong epoch, IReadOnlyList<ulong> validatorIndices, CancellationToken cancellationToken)
    {
        ulong period = epoch / Presets.EpochsPerSyncCommitteePeriod;
        ulong currentPeriod = slotClock.CurrentEpoch / Presets.EpochsPerSyncCommitteePeriod;
        if (period > currentPeriod + 1) throw ValidatorApiHead.InvalidRequest($"Epoch {epoch} is in sync-committee period {period}, after the next period {currentPeriod + 1}.");
        apiHead.RefuseGloas(epoch);
        (HeadSnapshot head, BeaconStateFulu state) = apiHead.RequireHeadState();
        ulong headPeriod = state.GetCurrentEpoch() / Presets.EpochsPerSyncCommitteePeriod;
        SyncCommittee committee = period == headPeriod ? state.CurrentSyncCommittee!
            : period == headPeriod + 1 ? state.NextSyncCommittee!
            : period > headPeriod ? throw ValidatorApiHead.NotReady($"The head in sync-committee period {headPeriod} is too far behind to know period {period}.")
            : throw ValidatorApiHead.InvalidRequest($"Sync-committee period {period} is before the period {headPeriod} of the head.");

        BlsPublicKey[] members = committee.Pubkeys!;
        ReadOnlySpan<Validator> validators = state.ReadOnlyValidators;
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
    public ValueTask SubscribeToSyncCommittees(IReadOnlyList<SyncCommitteeSubscription> subscriptions, CancellationToken cancellationToken) =>
        throw ValidatorApiHead.NotServed("POST /eth/v1/validator/sync_committee_subscriptions");

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SubmissionFailure>> SubmitSyncCommitteeMessages(IReadOnlyList<SyncCommitteeMessage> messages, CancellationToken cancellationToken) =>
        throw ValidatorApiHead.NotServed("POST /eth/v1/beacon/pool/sync_committees");

    /// <inheritdoc/>
    public ValueTask<SyncCommitteeContribution> ProduceSyncCommitteeContribution(ulong slot, ulong subcommitteeIndex, Hash256 beaconBlockRoot, CancellationToken cancellationToken) =>
        throw ValidatorApiHead.NotServed("GET /eth/v1/validator/sync_committee_contribution");

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SubmissionFailure>> SubmitContributionAndProofs(IReadOnlyList<SignedContributionAndProof> contributions, CancellationToken cancellationToken) =>
        throw ValidatorApiHead.NotServed("POST /eth/v1/validator/contribution_and_proofs");
}
