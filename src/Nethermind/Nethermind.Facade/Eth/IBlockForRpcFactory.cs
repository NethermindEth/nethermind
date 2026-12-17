// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;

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
public class BlockForRpcFactory(IBlockTimestampMsProvider blockTimestampMsProvider) : IBlockForRpcFactory
{
    public virtual BlockForRpc Create(Block block, bool includeFullTransactionData, ISpecProvider specProvider, bool skipTxs = false) =>
        new(block, includeFullTransactionData, specProvider, skipTxs, GetTimestampMs(block.Header));

    public virtual BlockHeaderForRpc CreateHeader(BlockHeader header, ISpecProvider? specProvider = null) =>
        new(header, specProvider) { TimestampMs = GetTimestampMs(header) };

    protected ulong? GetTimestampMs(BlockHeader header) => blockTimestampMsProvider.GetTimestampMs(header);

    /// <summary>Whether the factory builds exactly the default models, so they can be written without being built.</summary>
    internal bool BuildsDefaultModels => GetType() == typeof(BlockForRpcFactory);

    /// <summary>The <see cref="BlockForRpc.TimestampMs"/> the factory sets for <paramref name="header"/>.</summary>
    internal ulong? GetModelTimestampMs(BlockHeader header) => GetTimestampMs(header);
}
