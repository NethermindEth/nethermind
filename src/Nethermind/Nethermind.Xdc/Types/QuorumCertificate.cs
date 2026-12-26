// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.Xdc.RLP;

namespace Nethermind.Xdc.Types;

public class QuorumCertificate(BlockRoundInfo proposedBlockInfo, Signature[]? signatures, ulong gapNumber) : RlpHashEqualityBase
{
    private static readonly QuorumCertificateDecoder _decoder = new();

    /// <summary>The block that this certificate is for.</summary>
    /// <remarks>
    /// Null in a certificate decoded from an empty RLP list in place of the block info, despite the declared type.
    /// Check it before use on a certificate that comes from a peer or a header.
    /// </remarks>
    public BlockRoundInfo ProposedBlockInfo { get; set; } = proposedBlockInfo;
    public Signature[]? Signatures { get; set; } = signatures;
    public ulong GapNumber { get; set; } = gapNumber;

    protected override Hash256 CalculateHash() => _decoder.ComputeHash(this);
}
