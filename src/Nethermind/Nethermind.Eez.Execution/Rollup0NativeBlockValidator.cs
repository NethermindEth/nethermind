// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Eez.Execution;

internal sealed class Rollup0NativeBlockValidator(ITxValidator txValidator, IHeaderValidator headerValidator,
    IUnclesValidator unclesValidator, ISpecProvider specProvider, ILogManager logManager, EezChainRules rules)
    : EezBlockValidator(txValidator, headerValidator, unclesValidator, specProvider, logManager, rules)
{
    private readonly Address _eezl2 = rules.Eezl2Address;

    protected override bool ValidateTransactions(Block block, IReleaseSpec spec, ref string? errorMessage) =>
        (!AppliesEezRules(block.Number) || ValidateGroups(block.Transactions, out errorMessage)) && base.ValidateTransactions(block, spec, ref errorMessage);

    public override bool ValidateBodyAgainstHeader(BlockHeader header, BlockBody body, [NotNullWhen(false)] out string? error) =>
        (!AppliesEezRules(header.Number) || ValidateGroups(body.Transactions, out error)) && base.ValidateBodyAgainstHeader(header, body, out error);

    private bool ValidateGroups(ReadOnlySpan<Transaction> transactions, [NotNullWhen(false)] out string? error)
    {
        try
        {
            NativeExecutionGroup group = default;
            foreach (Transaction tx in transactions)
            {
                if (tx.SenderAddress == Address.SystemUser && tx.Type != EezConstants.NativeSystemTxType)
                {
                    error = "An ordinary Rollup0 transaction cannot use the system sender.";
                    return false;
                }
                group = group.After(tx, _eezl2, out _);
            }
            group.EnsureComplete();
            error = null;
            return true;
        }
        catch (EezSettlementException e)
        {
            error = e.Message;
            return false;
        }
    }
}
