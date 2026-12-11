// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.SkipList;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Facade.Eth;
using Nethermind.Int256;

namespace Nethermind.Consensus.AuRa;

/// <summary>
/// AuRa-flavoured RPC block model: emits the <c>step</c> + <c>signature</c> + <c>author</c> seal
/// in place of the Ethash <c>mixHash</c> + <c>nonce</c> the base model writes.
/// </summary>
public sealed class AuRaBlockForRpc : BlockForRpc
{
    public AuRaBlockForRpc(Block block, UInt256? totalDifficulty, bool includeFullTransactionData, ISpecProvider specProvider, bool skipTxs = false, ulong? timestampMs = null)
        : base(block, totalDifficulty, includeFullTransactionData, specProvider, skipTxs, timestampMs)
    {
        MixHash = null;
        Nonce = null;
        Author = block.Author;
        AuRaBlockHeader aura = block.Header.RequireAuRa();
        Step = aura.AuRaStep;
        Signature = aura.AuRaSignature;
    }
}

/// <summary><inheritdoc cref="AuRaBlockForRpc"/></summary>
public sealed class AuRaBlockHeaderForRpc : BlockHeaderForRpc
{
    public AuRaBlockHeaderForRpc(AuRaBlockHeader header, ISpecProvider? specProvider = null)
        : base(header, specProvider)
    {
        MixHash = null;
        Nonce = null;
        Author = header.Author;
        Step = header.AuRaStep;
        Signature = header.AuRaSignature;
    }
}

/// <summary>
/// Produces <see cref="AuRaBlockForRpc"/> / <see cref="AuRaBlockHeaderForRpc"/> for AuRa-sealed headers,
/// falling back to the base (Ethash/PoS) models for the post-merge headers of merged AuRa chains.
/// </summary>
public sealed class AuRaBlockForRpcFactory(IBlockInfoSkipList blockInfoSkipList, IBlockTimestampMsProvider blockTimestampMsProvider) : BlockForRpcFactory(blockInfoSkipList, blockTimestampMsProvider)
{
    public override BlockForRpc Create(Block block, bool includeFullTransactionData, ISpecProvider specProvider, bool skipTxs = false) =>
        block.Header is AuRaBlockHeader
            ? new AuRaBlockForRpc(block, GetTotalDifficulty(block, specProvider), includeFullTransactionData, specProvider, skipTxs, GetTimestampMs(block.Header))
            : base.Create(block, includeFullTransactionData, specProvider, skipTxs);

    public override BlockHeaderForRpc CreateHeader(BlockHeader header, ISpecProvider? specProvider = null) =>
        header is AuRaBlockHeader aura
            ? new AuRaBlockHeaderForRpc(aura, specProvider) { TimestampMs = GetTimestampMs(header) }
            : base.CreateHeader(header, specProvider);
}
