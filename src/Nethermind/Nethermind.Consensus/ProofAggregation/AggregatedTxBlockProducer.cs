// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>Rebuilds a block once without EIP-8437 aggregated transactions when their proof was not ready for it.</summary>
/// <remarks>leanVM proves each union of claims in a proving step of its own, so a block whose aggregated transactions need a
/// statement not yet proven has no dependency proof; <see cref="AggregatingBlockProcessor"/> marks it, and the rebuild
/// leaves them out while the statement is proven.</remarks>
public sealed class AggregatedTxBlockProducer(IBlockProducer inner, AggregatedTxProduction production, ILogManager logManager) : IBlockProducer
{
    private readonly ILogger _logger = logManager.GetClassLogger<AggregatedTxBlockProducer>();

    public Task<Block?> BuildBlock(BlockHeader? parentHeader = null, IBlockTracer? blockTracer = null, PayloadAttributes? payloadAttributes = null,
        IBlockProducer.Flags flags = IBlockProducer.Flags.None, CancellationToken cancellationToken = default) =>
        BuildBlock(parentHeader, blockTracer, payloadAttributes, flags, cancellationToken, default);

    public async Task<Block?> BuildBlock(BlockHeader? parentHeader, IBlockTracer? blockTracer, PayloadAttributes? payloadAttributes,
        IBlockProducer.Flags flags, CancellationToken cancellationToken, CancellationToken abandonToken)
    {
        Block? block = await inner.BuildBlock(parentHeader, blockTracer, payloadAttributes, flags, cancellationToken, abandonToken);
        if (block is null || !production.NeedsRebuild(block.Header)) return block;

        if (_logger.IsDebug) _logger.Debug($"Rebuilding block {block.Number} without aggregated transactions while their proof is prepared");
        return await inner.BuildBlock(parentHeader, blockTracer, payloadAttributes, flags, cancellationToken, abandonToken);
    }
}
