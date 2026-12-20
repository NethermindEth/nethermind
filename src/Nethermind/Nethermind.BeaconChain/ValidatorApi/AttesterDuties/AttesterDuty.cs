// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.ValidatorApi.AttesterDuties;

/// <summary>Beacon API <c>AttesterDuty</c>.</summary>
/// <param name="CommitteeIndex">The index of the committee within its slot.</param>
/// <param name="CommitteeLength">The number of validators in that committee.</param>
/// <param name="CommitteesAtSlot">The number of committees in <paramref name="Slot"/>, needed by <c>compute_subnet_for_attestation</c>.</param>
/// <param name="ValidatorCommitteeIndex">The validator's position within the committee.</param>
public sealed record AttesterDuty(
    BlsPublicKey PublicKey,
    ulong ValidatorIndex,
    ulong CommitteeIndex,
    ulong CommitteeLength,
    ulong CommitteesAtSlot,
    ulong ValidatorCommitteeIndex,
    ulong Slot);
