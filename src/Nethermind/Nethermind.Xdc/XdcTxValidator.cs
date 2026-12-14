// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.TxPool;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc;

/// <summary>Validates transactions with the standard rules, adjusted to the transactions XDPoSChain accepts.</summary>
/// <remarks>
/// <para>
/// Blob transactions are rejected: XDPoSChain cannot decode them, although the chain specs enable EIP-4844 for
/// Cancun's opcodes.
/// </para>
/// <para>
/// Special transactions skip the intrinsic gas and EIP-7623 floor checks: XDPoSChain applies them without
/// charging gas, as <see cref="XdcTransactionProcessor"/> does.
/// </para>
/// </remarks>
internal sealed class XdcTxValidator(TxValidator txValidator) : ITxValidator
{
    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        IsWellFormed(transaction, releaseSpec, blockGasLimit: 0);

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit) =>
        IsWellFormed(transaction, releaseSpec, blockGasLimit, TxValidationOptions.None);

    public ValidationResult IsWellFormed(
        Transaction transaction,
        IReleaseSpec releaseSpec,
        ulong blockGasLimit,
        TxValidationOptions options)
    {
        if (transaction.Type == TxType.Blob)
            return TxErrorMessages.InvalidTxType(releaseSpec.Name);

        ValidationResult result = txValidator.IsWellFormed(transaction, releaseSpec, blockGasLimit, options);

        // TxValidator checks intrinsic gas last, so failing it means every other rule passed.
        return TxErrorMessages.IsIntrinsicGasError(result.Error)
            && releaseSpec is IXdcReleaseSpec xdcSpec
            && transaction.RequiresSpecialHandling(xdcSpec)
                ? ValidationResult.Success
                : result;
    }
}
