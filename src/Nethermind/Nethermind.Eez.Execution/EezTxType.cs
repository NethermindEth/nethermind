// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using Nethermind.TxPool;

namespace Nethermind.Eez.Execution;

/// <summary>Constructs the decoder and validators for unsigned EEZ system transactions.</summary>
public static class EezTxType
{
    internal static ITxDecoder CreateDecoder(EezChainRules rules) => new EezNativeSystemTxDecoder(rules.Eezl2Address);

    internal static void RegisterDecoders(EezChainRules rules, TxDecoder<Transaction> decoder)
    {
        decoder.RegisterDecoder(CreateDecoder(rules));
        if (rules.UsesNativeContract) decoder.RegisterDecoder(new EezNativeHistoryTxDecoder());
    }

    /// <remarks>
    /// There is no signature to check: the decoder fixes the sender, target, budget and price, and
    /// <see cref="EezTransactionProcessor"/> re-checks them.
    /// </remarks>
    internal static ITxValidator CreateValidator(ulong chainId, EezChainRules rules) => new CompositeTxValidator([
        new NativeFieldsValidator(rules),
        new ExpectedChainIdTxValidator(chainId),
        GasLimitCapTxValidator.Instance,
        IntrinsicGasTxValidator.Instance
    ]);

    private sealed class NativeFieldsValidator(EezChainRules rules) : ITxValidator
    {
        public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
            transaction.HasSystemTransactionFields(rules)
                ? ValidationResult.Success
                : "Invalid EEZ native system transaction fields.";
    }
}
