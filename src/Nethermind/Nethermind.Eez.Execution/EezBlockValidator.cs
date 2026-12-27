// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Eez.Execution;

/// <summary>
/// EEZ L2 blocks carry no blob transactions and no beacon withdrawals: L2 ether is minted only by system transactions. On a chain
/// that continues another chain at a fork block, these rules apply from the first era block on; blocks up to the fork block keep the
/// legacy chain's rules.
/// </summary>
public class EezBlockValidator(
    ITxValidator txValidator,
    IHeaderValidator headerValidator,
    IUnclesValidator unclesValidator,
    ISpecProvider specProvider,
    ILogManager logManager,
    EezChainRules? rules = null) : BlockValidator(txValidator, headerValidator, unclesValidator, specProvider, logManager)
{
    internal const string ConsensusLayerFieldsNotAllowed = "EEZ L2 header cannot commit to beacon roots, consensus requests or mining rewards.";
    internal const string BlobTransactionNotAllowed = "EEZ L2 blocks cannot contain blob transactions.";
    internal const string WithdrawalsNotAllowed = "EEZ L2 blocks cannot contain withdrawals.";

    protected override bool ValidateTransactions(Block block, IReleaseSpec spec, ref string? errorMessage)
    {
        if (!AppliesEezRules(block.Number)) return base.ValidateTransactions(block, spec, ref errorMessage);
        if (!ValidateL2Header(block.Header, out errorMessage)) return false;
        Transaction[] transactions = block.Transactions;
        for (int i = 0; i < transactions.Length; i++)
        {
            if (transactions[i].SupportsBlobs || transactions[i].CarriesBlobs)
            {
                errorMessage = BlobTransactionNotAllowed;
                return false;
            }
        }

        return base.ValidateTransactions(block, spec, ref errorMessage);
    }

    protected override bool ValidateWithdrawals(Block block, IReleaseSpec spec, bool validateHashes, ref string? error)
    {
        if (block.Withdrawals is { Length: > 0 } && AppliesEezRules(block.Number))
        {
            error = WithdrawalsNotAllowed;
            return false;
        }

        return base.ValidateWithdrawals(block, spec, validateHashes, ref error);
    }

    public override bool ValidateBodyAgainstHeader(BlockHeader header, BlockBody toBeValidated, [NotNullWhen(false)] out string? error)
    {
        if (!AppliesEezRules(header.Number))
        {
            return base.ValidateBodyAgainstHeader(header, toBeValidated, out error);
        }

        if (toBeValidated.Withdrawals is { Length: > 0 })
        {
            error = WithdrawalsNotAllowed;
            return false;
        }

        return ValidateL2Header(header, out error) && base.ValidateBodyAgainstHeader(header, toBeValidated, out error);
    }

    protected bool AppliesEezRules(ulong number) => rules?.Fork is not { } fork || fork.IsEraBlock(number);

    private bool ValidateL2Header(BlockHeader header, [NotNullWhen(false)] out string? error)
    {
        if (rules is { RejectsConsensusLayerFields: true } &&
            (header.ParentBeaconBlockRoot is { } beacon && beacon != Keccak.Zero ||
             header.RequestsHash is { } requests && requests != ExecutionRequestExtensions.EmptyRequestsHash ||
             !header.Difficulty.IsZero || header.Nonce != 0 || header.UnclesHash != Keccak.OfAnEmptySequenceRlp))
        {
            error = ConsensusLayerFieldsNotAllowed;
            return false;
        }
        error = null;
        return true;
    }

}
