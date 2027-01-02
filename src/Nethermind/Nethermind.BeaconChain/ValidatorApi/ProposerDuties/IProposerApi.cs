// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ValidatorApi.ProposerDuties;

/// <summary>What a block proposer needs from the beacon node: its duties, the block it signs, and where it publishes the signed block.</summary>
/// <remarks>Under the contract of <see cref="IBeaconNodeValidatorApi"/>: thread safety, failures and the duties covered.</remarks>
public interface IProposerApi
{
    /// <summary><c>GET /eth/v2/validator/duties/proposer/{epoch}</c>: the proposer of every slot in the epoch, for all validators.</summary>
    /// <param name="epoch">At most the epoch after the current one (EIP-7917 proposer lookahead).</param>
    /// <returns>The dependent root is <c>get_block_root_at_slot(state, compute_start_slot_at_epoch(epoch - 1) - 1)</c>.</returns>
    ValueTask<DutiesResult<ProposerDuty>> GetProposerDuties(ulong epoch, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v1/validator/prepare_beacon_proposer</c>: sets the fee recipient the node builds payloads with for each validator.</summary>
    ValueTask PrepareBeaconProposers(IReadOnlyList<ProposerPreparation> preparations, CancellationToken cancellationToken);

    /// <summary><c>GET /eth/v3/validator/blocks/{slot}</c>: builds an unsigned block on the current head for the slot's proposer to sign.</summary>
    /// <param name="randaoReveal">The proposer's signature over the slot's epoch.</param>
    /// <param name="graffiti">The 32 bytes to place in the block body.</param>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotReady"/> while the node is syncing or its head is optimistic.</exception>
    ValueTask<ProducedBlock> ProduceBlock(ulong slot, BlsSignature randaoReveal, Hash256 graffiti, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v2/beacon/blocks</c>: validates the block as gossip, publishes it and its data column sidecars, and imports it.</summary>
    /// <returns>Whether the published block was imported, for the route's 200, or failed its import, for its 202.</returns>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> when the block fails validation; it is not published. <see cref="BeaconNodeApiError.ColumnsUnpublished"/>
    /// when the block was published but some of its data column sidecars were not; publishing the block again publishes them.
    /// </exception>
    ValueTask<bool> PublishBlock(SignedBlockContents contents, CancellationToken cancellationToken);
}
