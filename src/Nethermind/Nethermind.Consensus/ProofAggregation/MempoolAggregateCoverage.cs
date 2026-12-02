// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Core;
using Nethermind.TxPool;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>Covers a transaction's stripped proof frames with the EIP-8288 proofs <see cref="DependencyProofCache"/> holds, on a
/// node aggregating its mempool, which can build such a transaction into a block.</summary>
/// <remarks>A stripped frame, as an EIP-8437 proof wrapper or a reorged block hands it, is admitted only while that coverage is
/// held: EIP-8437 readmits a reorged transaction with omitted proofs only with it.</remarks>
public sealed class MempoolAggregateCoverage(DependencyProofCache proofCache, IBlocksConfig blocksConfig) : IAggregatedProofCoverage
{
    /// <inheritdoc/>
    public bool Covers(Transaction tx) =>
        blocksConfig.DependencyProofAggregation == DependencyProofAggregation.Mempool
        && proofCache.HasProvenAll(ProofWrapperCodec.AggregatedDependencies(tx));
}
