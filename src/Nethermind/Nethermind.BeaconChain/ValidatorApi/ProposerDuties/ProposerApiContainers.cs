// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.BeaconChain.ValidatorApi.ProposerDuties;

/// <summary>Beacon API <c>ProposerDuty</c>.</summary>
public sealed record ProposerDuty(BlsPublicKey PublicKey, ulong ValidatorIndex, ulong Slot);

/// <summary>Beacon API <c>prepare_beacon_proposer</c> entry: where a validator's execution rewards go when it proposes.</summary>
public sealed record ProposerPreparation(ulong ValidatorIndex, Address FeeRecipient);

/// <summary>Beacon API <c>BlockContents</c>: an unsigned block and the blob data of its execution payload.</summary>
/// <param name="KzgProofs">The cell proofs of <paramref name="Blobs"/> (EIP-7594), <c>CELLS_PER_EXT_BLOB</c> for each blob.</param>
/// <param name="ExecutionPayloadValue">The payload's value to the fee recipient, in Wei.</param>
/// <param name="ConsensusBlockValue">The block's consensus-layer rewards to the proposer, in Wei.</param>
public sealed record ProducedBlock(
    BeaconBlock Block,
    IReadOnlyList<byte[]> Blobs,
    IReadOnlyList<byte[]> KzgProofs,
    UInt256 ExecutionPayloadValue,
    UInt256 ConsensusBlockValue);

/// <summary>Beacon API <c>SignedBlockContents</c>: a signed block and the blob data its data column sidecars are built from.</summary>
public sealed record SignedBlockContents(SignedBeaconBlock SignedBlock, IReadOnlyList<byte[]> Blobs, IReadOnlyList<byte[]> KzgProofs);
