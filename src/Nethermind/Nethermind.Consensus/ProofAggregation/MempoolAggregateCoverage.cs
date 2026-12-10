// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Core;
using Nethermind.TxPool;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>Covers a transaction's stripped proof frames with the EIP-8288 proofs <see cref="DependencyProofCache"/> holds,
/// on a node aggregating its mempool.</summary>
/// <remarks>EIP-8437 readmits a reorged transaction with omitted proofs only while that coverage is held.</remarks>
public sealed class MempoolAggregateCoverage(DependencyProofCache proofCache, IBlocksConfig blocksConfig) : IAggregatedProofCoverage
{
    /// <inheritdoc/>
    public bool Covers(Transaction tx) =>
        blocksConfig.DependencyProofAggregation == DependencyProofAggregation.Mempool
        && proofCache.HasProvenAll(ProofWrapperCodec.AggregatedDependencies(tx));
}
