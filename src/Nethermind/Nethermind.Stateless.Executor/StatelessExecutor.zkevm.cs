// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Stateless.Execution.IO;

namespace Nethermind.Stateless.Execution;

public static partial class StatelessExecutor
{
    private static StatelessValidationResult _defaultFailureResult => new()
    {
        NewPayloadRequestRoot = Hash256.Zero,
        IsSuccess = false,
        ChainId = 0,
        SchemaId = 0
    };

    static partial void TryRecoverSendersInBatch(
        Transaction[] transactions, byte[][] encodedTransactions, ISpecProvider specProvider, IReleaseSpec spec, ref bool? recovered)
    {
        if (AirbenderFlag.IsActive)
            recovered = EthereumEcdsa.TryRecoverSendersInBatch(
                transactions, encodedTransactions, new EthereumEcdsa(specProvider.ChainId), !spec.ValidateChainId);
    }

    static partial void TryVerifySendersInBatch(Transaction[] transactions, byte[][] encodedTransactions, Hash256 blockHash,
        ReadOnlySpan<byte> senderHints, ReadOnlySpan<byte> recoveryHints, ISpecProvider specProvider, IReleaseSpec spec,
        ref bool verified)
    {
        if (!AirbenderFlag.IsActive) return;

        EthereumEcdsa.RecoveryHints others = new(
            TrustedInput.RecoveryHintColumn(recoveryHints, RecoveryHintField.Message),
            TrustedInput.RecoveryHintColumn(recoveryHints, RecoveryHintField.Signature),
            TrustedInput.RecoveryHintColumn(recoveryHints, RecoveryHintField.RecoveryId),
            TrustedInput.RecoveryHintColumn(recoveryHints, RecoveryHintField.Key),
            TrustedInput.RecoveryHintColumn(recoveryHints, RecoveryHintField.Y));
        verified = EthereumEcdsa.TryVerifyInBatch(transactions, encodedTransactions,
            new EthereumEcdsa(specProvider.ChainId), !spec.ValidateChainId, TrustedInput.SenderKeys(senderHints),
            TrustedInput.SignatureYs(senderHints), others, TrustedInput.HintWeights(blockHash, senderHints, recoveryHints));
    }
}
