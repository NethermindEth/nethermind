// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;

namespace Nethermind.TxPool
{
    [System.Flags]
    public enum TxValidationOptions
    {
        None = 0,
        SkipBlobProofs = 1,
        /// <summary>Allows validators to return a shared error message instead of formatting diagnostic values.</summary>
        SkipErrorDetails = 2,
        /// <summary>Calculates intrinsic gas without caching it on the transaction.</summary>
        SkipIntrinsicGasMemo = 4,
    }

    public interface ITxValidator
    {
        public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec);
        public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit) =>
            IsWellFormed(transaction, releaseSpec);
        public ValidationResult IsWellFormed(
            Transaction transaction,
            IReleaseSpec releaseSpec,
            ulong blockGasLimit,
            TxValidationOptions options) => IsWellFormed(transaction, releaseSpec, blockGasLimit);

        public const string SpecChangeTxValidatorKey = "SpecChangeTxValidator";
    }

    /// <summary>
    /// Identifies a specification-change validator whose persisted validation result can be reused safely.
    /// </summary>
    public interface ISpecChangeTxValidator : ITxValidator
    {
        /// <summary>
        /// A process-independent fingerprint that changes whenever the validator's behavior or configuration changes.
        /// </summary>
        string PersistenceFingerprint { get; }

        /// <summary>
        /// Validates rules not already covered by a successful full transaction-validation pass.
        /// </summary>
        ValidationResult IsWellFormedAfterFullValidation(Transaction transaction, IReleaseSpec releaseSpec) =>
            IsWellFormed(transaction, releaseSpec);
    }
}
