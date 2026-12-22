// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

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
/// Sign transactions, and XDCX transactions while <see cref="IXdcReleaseSpec.IsTIPXDCXReceiver"/> is active, skip the
/// intrinsic gas and EIP-7623 floor checks: XDPoSChain applies them without charging gas, as
/// <see cref="XdcTransactionProcessor"/> does. Randomize transactions are charged, so they are still checked.
/// </para>
/// </remarks>
internal sealed class XdcTxValidator(ITxValidator txValidator) : ITxValidator
{
    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        IsWellFormed(transaction, releaseSpec, blockGasLimit: 0);

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit) =>
        IsWellFormed(transaction, releaseSpec, blockGasLimit, TxValidationOptions.None);

    public ValidationResult IsWellFormed(
        Transaction transaction,
        IReleaseSpec releaseSpec,
        ulong blockGasLimit,
        TxValidationOptions options) =>
        transaction.Type == TxType.Blob
            ? TxErrorMessages.InvalidTxType(releaseSpec.Name)
            : ExemptSpecialTransactionGas(transaction, releaseSpec, txValidator.IsWellFormed(transaction, releaseSpec, blockGasLimit, options));

    /// <summary>Wraps a transaction validator with the XDC rules.</summary>
    /// <remarks>
    /// A decorator of <see cref="ITxValidator"/> also wraps the keyed spec-change validator, whose incremental and light
    /// validation the transaction pool finds by type, so that one gets a wrapper that keeps them.
    /// </remarks>
    internal static ITxValidator Decorate(ITxValidator txValidator) =>
        txValidator is ISpecChangeTxValidator specChangeTxValidator and ILightTxValidator lightTxValidator
            ? new XdcSpecChangeTxValidator(specChangeTxValidator, lightTxValidator)
            : new XdcTxValidator(txValidator);

    /// <summary>
    /// Accepts a transaction that <see cref="XdcExtensions.RequiresSpecialHandling"/> covers when its only failure is its
    /// intrinsic gas or EIP-7623 floor.
    /// </summary>
    /// <remarks>
    /// The standard validators check intrinsic gas last, so an intrinsic gas failure means every other rule passed.
    /// </remarks>
    internal static ValidationResult ExemptSpecialTransactionGas(Transaction transaction, IReleaseSpec releaseSpec, ValidationResult result) =>
        TxErrorMessages.IsIntrinsicGasError(result.Error)
        && releaseSpec is IXdcReleaseSpec xdcSpec
        && transaction.RequiresSpecialHandling(xdcSpec)
            ? ValidationResult.Success
            : result;
}
