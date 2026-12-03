// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;

/// <summary>What a sync-committee member needs from the beacon node: its duties, its subnets joined, and where it submits its messages and contributions.</summary>
/// <remarks>Under the contract of <see cref="IBeaconNodeValidatorApi"/>: thread safety, failures and the duties covered.</remarks>
public interface ISyncCommitteeApi
{
    /// <summary><c>POST /eth/v1/validator/duties/sync/{epoch}</c>: the sync-committee positions of each given validator.</summary>
    /// <param name="epoch">An epoch in the current or the next sync-committee period.</param>
    /// <returns>One duty for each given validator that is in the committee; the result has no dependent root.</returns>
    ValueTask<DutiesResult<SyncDuty>> GetSyncDuties(ulong epoch, IReadOnlyList<ulong> validatorIndices, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v1/validator/sync_committee_subscriptions</c>: prepares the node's sync-committee subnets for the given validators.</summary>
    ValueTask SubscribeToSyncCommittees(IReadOnlyList<SyncCommitteeSubscription> subscriptions, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v1/beacon/pool/sync_committees</c>: validates the messages as gossip and publishes each on its sync-committee subnets.</summary>
    /// <returns>The messages refused; empty when all were published.</returns>
    ValueTask<IReadOnlyList<SubmissionFailure>> SubmitSyncCommitteeMessages(IReadOnlyList<SyncCommitteeMessage> messages, CancellationToken cancellationToken);

    /// <summary><c>GET /eth/v1/validator/sync_committee_contribution</c>: the best contribution the node holds for one subcommittee's vote.</summary>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotFound"/> when the node holds no matching message.</exception>
    ValueTask<SyncCommitteeContribution> ProduceSyncCommitteeContribution(ulong slot, ulong subcommitteeIndex, Hash256 beaconBlockRoot, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v1/validator/contribution_and_proofs</c>: validates the contributions as gossip and publishes them on <c>sync_committee_contribution_and_proof</c>.</summary>
    /// <returns>The contributions refused; empty when all were published.</returns>
    ValueTask<IReadOnlyList<SubmissionFailure>> SubmitContributionAndProofs(IReadOnlyList<SignedContributionAndProof> contributions, CancellationToken cancellationToken);
}
