// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;

/// <summary>Beacon API <c>SyncDuty</c>.</summary>
/// <param name="ValidatorSyncCommitteeIndices">Every position the validator holds in the sync committee; a validator can hold several.</param>
public sealed record SyncDuty(BlsPublicKey PublicKey, ulong ValidatorIndex, IReadOnlyList<ulong> ValidatorSyncCommitteeIndices);

/// <summary>Beacon API <c>SyncCommitteeSubscription</c>.</summary>
/// <param name="UntilEpoch">The first epoch the subscription no longer covers.</param>
public sealed record SyncCommitteeSubscription(ulong ValidatorIndex, IReadOnlyList<ulong> SyncCommitteeIndices, ulong UntilEpoch);
