// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ValidatorApi;

/// <summary>Beacon API <c>GET /eth/v1/node/syncing</c>.</summary>
/// <param name="HeadSlot">The slot of the node's current head.</param>
/// <param name="SyncDistance">How many slots the head is behind the wall-clock slot.</param>
/// <param name="IsSyncing">Whether the node is still catching up; duties must not be performed while it is.</param>
/// <param name="IsOptimistic">Whether the head's execution payload is not yet verified (bellatrix/optimistic-sync.md); duties must not be performed while it is.</param>
/// <param name="ExecutionLayerOffline">Whether the execution layer cannot be reached.</param>
public sealed record SyncingStatus(ulong HeadSlot, ulong SyncDistance, bool IsSyncing, bool IsOptimistic, bool ExecutionLayerOffline);

/// <summary>A validator in the head state, as needed to map a public key to its registry index.</summary>
/// <param name="ActivationEpoch"><c>FAR_FUTURE_EPOCH</c> while the validator is not yet scheduled for activation.</param>
/// <param name="ExitEpoch"><c>FAR_FUTURE_EPOCH</c> while the validator has not initiated an exit.</param>
public sealed record ValidatorSummary(BlsPublicKey PublicKey, ulong ValidatorIndex, ulong ActivationEpoch, ulong ExitEpoch, bool Slashed);

/// <summary>The duties of one epoch together with what they depend on.</summary>
/// <param name="DependentRoot">
/// The block root that decided these duties; a head whose chain has a different root at that position has different duties.
/// <c>null</c> where the Beacon API defines none (sync-committee duties).
/// </param>
/// <param name="ExecutionOptimistic">Whether the duties were read from a head whose execution payload is not yet verified.</param>
public sealed record DutiesResult<TDuty>(Hash256? DependentRoot, bool ExecutionOptimistic, IReadOnlyList<TDuty> Duties);

/// <summary>One item of a submitted batch that the node refused.</summary>
/// <param name="Index">The item's position in the submitted list.</param>
public sealed record SubmissionFailure(int Index, string Message);

/// <summary>Why a validator API call could not be served; each maps to one Beacon API status code.</summary>
public enum BeaconNodeApiError
{
    /// <summary>The request itself is wrong, such as an epoch too far ahead (400).</summary>
    InvalidRequest,

    /// <summary>What was asked for is not known to the node (404).</summary>
    NotFound,

    /// <summary>The node does not serve this call yet (501).</summary>
    NotSupported,

    /// <summary>The node is syncing or its head is optimistic, so it must not hand out duty data (503).</summary>
    NotReady,

    /// <summary>The block was published, but not all of its data column sidecars; publishing it again publishes the rest (503).</summary>
    ColumnsUnpublished,
}

/// <summary>A refusal of a validator API call that the caller can act on.</summary>
public sealed class BeaconNodeApiException(BeaconNodeApiError error, string message) : Exception(message)
{
    public BeaconNodeApiError Error { get; } = error;
}
