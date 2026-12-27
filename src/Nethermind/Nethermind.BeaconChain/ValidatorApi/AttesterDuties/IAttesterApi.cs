// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.ValidatorApi.AttesterDuties;

/// <summary>What an attester needs from the beacon node: its duties, the data it signs, and where it submits the signed attestation.</summary>
/// <remarks>Under the contract of <see cref="IBeaconNodeValidatorApi"/>: thread safety, failures and the duties covered.</remarks>
public interface IAttesterApi
{
    /// <summary><c>POST /eth/v1/validator/duties/attester/{epoch}</c>: the attestation slot and committee of each given validator.</summary>
    /// <param name="epoch">At most the epoch after the current one.</param>
    /// <returns>
    /// One duty for each given validator that is active in <paramref name="epoch"/>. The dependent root is
    /// <c>get_block_root_at_slot(state, compute_start_slot_at_epoch(epoch - 1) - 1)</c>.
    /// </returns>
    ValueTask<DutiesResult<AttesterDuty>> GetAttesterDuties(ulong epoch, IReadOnlyList<ulong> validatorIndices, CancellationToken cancellationToken);

    /// <summary><c>GET /eth/v1/validator/attestation_data</c>: what a validator attesting in <paramref name="slot"/> signs (phase0/validator.md "Attestation data").</summary>
    /// <param name="slot">The current slot, or one within the gossip clock allowance of it.</param>
    /// <param name="committeeIndex">Kept for the route's shape; since Electra (EIP-7549) the returned <c>data.index</c> is 0 for every committee.</param>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotReady"/> while the node is syncing or its head is optimistic.</exception>
    ValueTask<AttestationData> ProduceAttestationData(ulong slot, ulong committeeIndex, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v2/beacon/pool/attestations</c>: validates the attestations as gossip, publishes each on its subnet and feeds it to fork choice.</summary>
    /// <returns>The attestations refused; empty when all were published.</returns>
    ValueTask<IReadOnlyList<SubmissionFailure>> SubmitAttestations(IReadOnlyList<SingleAttestation> attestations, CancellationToken cancellationToken);
}
