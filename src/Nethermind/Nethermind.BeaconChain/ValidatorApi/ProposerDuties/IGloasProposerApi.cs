// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.BeaconChain.ValidatorApi.ProposerDuties;

/// <summary>What a proposer needs from Gloas on, where the block carries only a bid and the payload follows in its own envelope.</summary>
/// <remarks>Under the contract of <see cref="IBeaconNodeValidatorApi"/>: thread safety and failures. Duties and fee recipients stay in <see cref="IProposerApi"/>.</remarks>
public interface IGloasProposerApi
{
    /// <summary><c>POST /eth/v4/validator/blocks/{slot}</c>: builds an unsigned block on the current head with a self-built payload.</summary>
    /// <param name="randaoReveal">The proposer's signature over the slot's epoch.</param>
    /// <param name="graffiti">The 32 bytes to place in the block body.</param>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotReady"/> while the node is syncing or its head is optimistic.</exception>
    ValueTask<ProducedGloasBlock> ProduceGloasBlock(ulong slot, BlsSignature randaoReveal, Hash256 graffiti, CancellationToken cancellationToken);

    /// <summary>The block <see cref="ProduceGloasBlock"/> built last, whose envelope and blobs the node keeps for its proposer.</summary>
    /// <returns><c>null</c> when that block is not <paramref name="blockRoot"/>.</returns>
    ProducedGloasBlock? GetProducedBlock(Hash256 blockRoot);

    /// <summary><c>POST /eth/v2/beacon/blocks</c>: validates the block as gossip, imports it and publishes it.</summary>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.InvalidRequest"/> when the block fails validation; it is not published.</exception>
    ValueTask PublishGloasBlock(SignedBeaconBlockGloas block, CancellationToken cancellationToken);

    /// <summary><c>POST /eth/v1/beacon/execution_payload_envelopes</c>: validates the envelope as gossip, publishes it with the data column sidecars of its blobs, and imports it.</summary>
    /// <param name="kzgProofs">The cell proofs of <paramref name="blobs"/> (EIP-7594), <c>CELLS_PER_EXT_BLOB</c> for each blob.</param>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.InvalidRequest"/> when the envelope or its blobs fail validation; nothing is published. <see cref="BeaconNodeApiError.ColumnsUnpublished"/>
    /// when the envelope was published without some of its sidecars; publishing it again publishes those.</exception>
    ValueTask PublishExecutionPayloadEnvelope(SignedExecutionPayloadEnvelope envelope, IReadOnlyList<byte[]> blobs, IReadOnlyList<byte[]> kzgProofs, CancellationToken cancellationToken);
}

/// <summary>An unsigned Gloas block, the unsigned envelope of its payload, and the payload's blobs.</summary>
/// <param name="KzgProofs">The cell proofs of <paramref name="Blobs"/> (EIP-7594), <c>CELLS_PER_EXT_BLOB</c> for each blob.</param>
/// <param name="ExecutionPayloadValue">The payload's value to the fee recipient, in Wei.</param>
/// <param name="ConsensusBlockValue">The block's consensus-layer rewards to the proposer, in Wei.</param>
public sealed record ProducedGloasBlock(
    BeaconBlockGloas Block,
    ExecutionPayloadEnvelope Envelope,
    IReadOnlyList<byte[]> Blobs,
    IReadOnlyList<byte[]> KzgProofs,
    UInt256 ExecutionPayloadValue,
    UInt256 ConsensusBlockValue);
