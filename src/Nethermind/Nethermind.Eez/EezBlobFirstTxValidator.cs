// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.TxPool;

namespace Nethermind.Eez;

/// <summary>
/// Runs the EEZ blob rule before the wrapped transaction validator. The era specs allow no blob gas per transaction, so without it the
/// blob gas limit check would refuse a blob transaction first, with a message that does not say why.
/// </summary>
internal sealed class EezBlobFirstTxValidator(ITxValidator inner, ForkAnchor? fork) : ITxValidator
{
    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        EezSpecChangeTxValidator.GetBlobRejection(fork, transaction, releaseSpec) ?? inner.IsWellFormed(transaction, releaseSpec);

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit) =>
        EezSpecChangeTxValidator.GetBlobRejection(fork, transaction, releaseSpec) ?? inner.IsWellFormed(transaction, releaseSpec, blockGasLimit);

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit, TxValidationOptions options) =>
        EezSpecChangeTxValidator.GetBlobRejection(fork, transaction, releaseSpec) ?? inner.IsWellFormed(transaction, releaseSpec, blockGasLimit, options);
}
