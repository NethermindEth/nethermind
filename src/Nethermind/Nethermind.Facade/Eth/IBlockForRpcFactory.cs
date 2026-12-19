// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Facade.Eth;

/// <summary>
/// Builds the RPC block/header models. The default produces the Ethash/PoS shape; consensus plugins
/// override to emit engine-specific seal fields (e.g. AuRa <c>step</c> + <c>signature</c>) without
/// the shared models needing to know the engine-specific header type.
/// </summary>
public interface IBlockForRpcFactory
{
    BlockForRpc Create(Block block, bool includeFullTransactionData, ISpecProvider specProvider, bool skipTxs = false);
    BlockHeaderForRpc CreateHeader(BlockHeader header, ISpecProvider? specProvider = null);
}

/// <summary>Default factory producing the seal-agnostic <see cref="BlockForRpc"/> / <see cref="BlockHeaderForRpc"/>.</summary>
public class BlockForRpcFactory(IBlockFinder blockFinder, IBlockTimestampMsProvider blockTimestampMsProvider) : IBlockForRpcFactory
{
    public virtual BlockForRpc Create(Block block, bool includeFullTransactionData, ISpecProvider specProvider, bool skipTxs = false) =>
        new(block, GetTotalDifficulty(block, specProvider), includeFullTransactionData, specProvider, skipTxs, GetTimestampMs(block.Header));

    /// <summary>Returns the total difficulty that the RPC model of <paramref name="block"/> reports, or <c>null</c> to omit it.</summary>
    /// <remarks>
    /// Intentional divergence from Geth: non-merge chains still emit totalDifficulty when it's known. A chain that
    /// merges omits it for every block, pre-merge ones included, as the execution-apis test vectors expect. Such a
    /// chain may not know its merge block (mainnet's chainspec has only a TTD), so the TTD also counts.
    /// </remarks>
    protected internal UInt256? GetTotalDifficulty(Block block, ISpecProvider specProvider) =>
        specProvider.MergeBlockNumber is null && specProvider.TerminalTotalDifficulty is null
            ? blockFinder.GetTotalDifficulty(block.Header)
            : null;

    public virtual BlockHeaderForRpc CreateHeader(BlockHeader header, ISpecProvider? specProvider = null) =>
        new(header, specProvider) { TimestampMs = GetTimestampMs(header) };

    protected ulong? GetTimestampMs(BlockHeader header) => blockTimestampMsProvider.GetTimestampMs(header);

    /// <summary>Whether the factory builds exactly the default models, so they can be written without being built.</summary>
    internal bool BuildsDefaultModels => GetType() == typeof(BlockForRpcFactory);

    /// <summary>The <see cref="BlockForRpc.TimestampMs"/> the factory sets for <paramref name="header"/>.</summary>
    internal ulong? GetModelTimestampMs(BlockHeader header) => GetTimestampMs(header);
}
