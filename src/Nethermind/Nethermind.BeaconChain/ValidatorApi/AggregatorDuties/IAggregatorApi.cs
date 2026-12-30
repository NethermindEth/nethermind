// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;

/// <summary>What an aggregator needs from the beacon node: its committee subnets joined, the aggregate it signs, and where it submits the signed aggregate.</summary>
/// <remarks>Under the contract of <see cref="IBeaconNodeValidatorApi"/>: thread safety, failures and the duties covered.</remarks>
public interface IAggregatorApi
{
    /// <summary><c>POST /eth/v1/validator/beacon_committee_subscriptions</c>: prepares the node's attestation subnets for upcoming duties.</summary>
    ValueTask SubscribeToBeaconCommittees(IReadOnlyList<BeaconCommitteeSubscription> subscriptions, CancellationToken cancellationToken);

    /// <summary><c>GET /eth/v2/validator/aggregate_attestation</c>: the best aggregate the node holds for the given vote.</summary>
    /// <param name="attestationDataRoot">The <c>hash_tree_root</c> of the <see cref="AttestationData"/> to aggregate.</param>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotFound"/> when the node holds no matching attestation.</exception>
    ValueTask<Attestation> GetAggregateAttestation(ulong slot, Hash256 attestationDataRoot, ulong committeeIndex, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v2/validator/aggregate_and_proofs</c>: validates the aggregates as gossip and publishes them on <c>beacon_aggregate_and_proof</c>.</summary>
    /// <returns>The aggregates refused; empty when all were published.</returns>
    ValueTask<IReadOnlyList<SubmissionFailure>> SubmitAggregateAndProofs(IReadOnlyList<SignedAggregateAndProof> aggregates, CancellationToken cancellationToken);
}
