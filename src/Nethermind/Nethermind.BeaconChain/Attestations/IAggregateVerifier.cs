// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>Runs the p2p-interface.md <c>beacon_aggregate_and_proof</c> rules that need fork choice, then applies the aggregate. Not thread-safe: use it only on the beacon sync worker.</summary>
public interface IAggregateVerifier
{
    /// <summary>Authenticates the aggregator and the aggregate against the head's committees, then applies the aggregate with <c>on_attestation</c>.</summary>
    /// <exception cref="ForkChoiceException">The aggregate breaks a gossip rule, cannot be checked now, or is refused by fork choice; nothing is applied.</exception>
    void Apply(IForkChoiceState state, SignedAggregateAndProof signed);

    /// <inheritdoc cref="Apply(IForkChoiceState, SignedAggregateAndProof)"/>
    void Apply(IForkChoiceState state, SignedAggregateAndProofGloas signed);
}
