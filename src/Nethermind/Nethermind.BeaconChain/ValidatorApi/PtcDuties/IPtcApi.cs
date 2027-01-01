// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.ValidatorApi.PtcDuties;

/// <summary>What a member of a payload timeliness committee needs from the beacon node: its duties, what to vote, and where it submits its votes.</summary>
/// <remarks>Under the contract of <see cref="IBeaconNodeValidatorApi"/>: thread safety, failures and the duties covered.</remarks>
public interface IPtcApi
{
    /// <summary><c>POST /eth/v1/validator/duties/ptc/{epoch}</c>: the slot in whose payload timeliness committee each given validator is.</summary>
    /// <param name="epoch">A Gloas epoch, at most one after the current one.</param>
    /// <returns>One duty for each given validator that is in a committee of the epoch.</returns>
    ValueTask<DutiesResult<PtcDuty>> GetPtcDuties(ulong epoch, IReadOnlyList<ulong> validatorIndices, CancellationToken cancellationToken);

    /// <summary><c>GET /eth/v1/validator/payload_attestation_data</c>: what the node saw of the payload of the block at <paramref name="slot"/>, the current slot.</summary>
    /// <returns>The vote, or <c>null</c> when the node saw no block for the slot, on which nobody votes.</returns>
    ValueTask<PayloadAttestationData?> ProducePayloadAttestationData(ulong slot, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v1/beacon/pool/payload_attestations</c>: validates the votes as gossip, counts them in fork choice and publishes each on <c>payload_attestation_message</c>.</summary>
    /// <returns>The votes refused; empty when all were published.</returns>
    ValueTask<IReadOnlyList<SubmissionFailure>> SubmitPayloadAttestations(IReadOnlyList<PayloadAttestationMessage> votes, CancellationToken cancellationToken);
}
