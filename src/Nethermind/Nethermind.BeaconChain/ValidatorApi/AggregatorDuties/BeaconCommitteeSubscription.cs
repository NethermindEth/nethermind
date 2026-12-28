// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;

/// <summary>Beacon API <c>BeaconCommitteeSubscription</c>: asks the node to be ready on a committee's attestation subnet for one slot.</summary>
/// <param name="IsAggregator">Whether the node must also collect that committee's attestations, to serve <see cref="IAggregatorApi.GetAggregateAttestation"/>.</param>
public sealed record BeaconCommitteeSubscription(ulong ValidatorIndex, ulong CommitteeIndex, ulong CommitteesAtSlot, ulong Slot, bool IsAggregator);
