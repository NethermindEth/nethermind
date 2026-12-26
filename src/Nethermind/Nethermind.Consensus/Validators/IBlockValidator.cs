// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using System.Diagnostics.CodeAnalysis;

namespace Nethermind.Consensus.Validators;

public interface IBlockValidator : IHeaderValidator
{
    bool ValidateOrphanedBlock(Block block, [NotNullWhen(false)] out string? error);
    /// <param name="validateHashes">
    /// Pass <c>false</c> only when the caller has verified the header hash, each stored uncle
    /// hash and the body's uncles hash, transactions root and withdrawals root. This skips those
    /// comparisons in the block validator. The uncles validator still validates each uncle header.
    /// Withdrawal presence and chain-specific withdrawal rules still apply. A payload that supplies
    /// roots directly, such as a Taiko payload, still needs the comparisons against the body.
    /// </param>
    bool ValidateSuggestedBlock(Block block, BlockHeader parent, [NotNullWhen(false)] out string? error, bool validateHashes = true);
    bool ValidateProcessedBlock(Block processedBlock, TxReceipt[] receipts, Block suggestedBlock, [NotNullWhen(false)] out string? error);
    /// <remarks>
    /// The body can come from <c>BlockBodyDecoder.DecodeWithEncodedTransactions</c>, where each transaction holds only
    /// its type and encoding. Check only what those give, such as the transaction root, and not other transaction fields.
    /// </remarks>
    bool ValidateBodyAgainstHeader(BlockHeader header, BlockBody toBeValidated, [NotNullWhen(false)] out string? error);

    bool ValidateBodyAgainstHeader(BlockHeader header, BlockBody body, ref BlockBodyValidationCache cache, [NotNullWhen(false)] out string? error) =>
        ValidateBodyAgainstHeader(header, body, out error);
}
