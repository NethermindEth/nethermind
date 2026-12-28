// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.TxPool;

namespace Nethermind.Xdc;

/// <summary>
/// Applies the rules of <see cref="XdcTxValidator"/> to the spec-change validator, keeping its incremental and light
/// validation.
/// </summary>
/// <remarks>
/// The transaction pool runs this when the head spec changes, and the block producer runs it when the pool has not been
/// revalidated for the target block yet, so a special transaction admitted below its intrinsic gas stays in both.
/// </remarks>
internal sealed class XdcSpecChangeTxValidator(ISpecChangeTxValidator specChangeTxValidator, ILightTxValidator lightTxValidator)
    : ISpecChangeTxValidator, ILightTxValidator
{
    /// <inheritdoc/>
    public string PersistenceFingerprint { get; } = $"{specChangeTxValidator.PersistenceFingerprint}|xdc1";

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        transaction.Type == TxType.Blob
            ? TxErrorMessages.InvalidTxType(releaseSpec.Name)
            : XdcTxValidator.ExemptSpecialTransactionGas(transaction, releaseSpec, specChangeTxValidator.IsWellFormed(transaction, releaseSpec));

    /// <inheritdoc/>
    public ValidationResult IsWellFormedAfterFullValidation(Transaction transaction, IReleaseSpec releaseSpec) =>
        specChangeTxValidator.IsWellFormedAfterFullValidation(transaction, releaseSpec);

    public ValidationResult IsWellFormedLight(LightTransaction transaction, IReleaseSpec releaseSpec) =>
        transaction.Type == TxType.Blob
            ? TxErrorMessages.InvalidTxType(releaseSpec.Name)
            : lightTxValidator.IsWellFormedLight(transaction, releaseSpec);
}
