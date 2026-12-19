// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>The <c>beacon_aggregate_and_proof</c> aggregates gossip has seen.</summary>
public interface IAggregateAttestations
{
    /// <summary>Whether a valid aggregate of <paramref name="aggregatorIndex"/> for the target epoch, or one covering the same bits for the same vote, was seen.</summary>
    bool IsSeen(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex);
}
