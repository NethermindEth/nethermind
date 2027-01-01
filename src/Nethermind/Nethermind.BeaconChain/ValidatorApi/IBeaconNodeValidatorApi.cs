// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ValidatorApi;

/// <summary>What a validator client needs from the beacon node: the Beacon API routes a validator client calls, as typed in-process calls.</summary>
/// <remarks>
/// <para>
/// This is the seam between the node, which knows the chain, and validator code, which knows the keys and the schedule.
/// Both the Beacon REST handlers and the embedded duty code consume it; neither reaches past it into the import worker.
/// Each member names the route it corresponds to (ethereum/beacon-APIs).
/// </para>
/// <para>
/// Thread safety: every member may be called from any thread and concurrently; the implementation marshals to the import
/// worker or reads immutable snapshots.
/// </para>
/// <para>
/// Failures the caller can act on are thrown as <see cref="BeaconNodeApiException"/>. A batch submission instead returns
/// the items it refused, and still publishes the others.
/// </para>
/// <para>
/// Holds what every duty needs; each duty's own routes are in <see cref="AttesterDuties.IAttesterApi"/>, <see cref="AggregatorDuties.IAggregatorApi"/>,
/// <see cref="ProposerDuties.IProposerApi"/>, <see cref="SyncCommitteeDuties.ISyncCommitteeApi"/> and <see cref="PtcDuties.IPtcApi"/>, under the same
/// contract. Covers the duties up to Gloas, but proposing up to Fulu only.
/// Signing is not part of it: the node never sees a key.
/// </para>
/// </remarks>
public interface IBeaconNodeValidatorApi
{
    /// <summary>Reports consensus catch-up and execution readiness for validator requests.</summary>
    /// <remarks>Allows up to one epoch of head lag for missed slots, independently of the REST node-syncing diagnostic.</remarks>
    ValueTask<SyncingStatus> GetSyncingStatus(CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v1/beacon/states/head/validators</c>, filtered by public key: the registry entries of the given keys in the head state.</summary>
    /// <returns>One entry for each key found; a key not in the registry has none.</returns>
    ValueTask<IReadOnlyList<ValidatorSummary>> GetValidators(IReadOnlyList<BlsPublicKey> publicKeys, CancellationToken cancellationToken);

    /// <summary><c>GET /eth/v1/beacon/blocks/head/root</c>: the head block root, which a sync-committee message signs.</summary>
    ValueTask<Hash256> GetHeadBlockRoot(CancellationToken cancellationToken);
}
