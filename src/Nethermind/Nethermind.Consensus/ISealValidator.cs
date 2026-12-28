// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;

namespace Nethermind.Consensus
{
    /// <summary>Reports a clock-dependent rejection from the same validation attempt.</summary>
    public interface ITimeDependentSealValidator : ISealValidator
    {
        /// <summary>Sets retryable only when advancing the local clock can change the result.</summary>
        bool ValidateParams(BlockHeader parent, BlockHeader header, bool isUncle, out bool retryable);
    }

    /// <summary>Preserves the validation result for seals that depend on the clock.</summary>
    public static class SealValidatorExtensions
    {
        /// <inheritdoc cref="ITimeDependentSealValidator.ValidateParams(BlockHeader, BlockHeader, bool, out bool)"/>
        public static bool ValidateParams(this ISealValidator validator, BlockHeader parent, BlockHeader header, bool isUncle, out bool retryable)
        {
            if (validator is ITimeDependentSealValidator timed)
                return timed.ValidateParams(parent, header, isUncle, out retryable);

            retryable = false;
            return validator.ValidateParams(parent, header, isUncle);
        }
    }

    public interface ISealValidator
    {
        bool ValidateParams(BlockHeader parent, BlockHeader header, bool isUncle = false);

        /// <summary>
        /// Validates block header seal.
        /// </summary>
        /// <param name="header">Block header to validate.</param>
        /// <param name="force">Unless set to <value>true</value> the validator is allowed to optimize validation away in a safe manner.</param>
        /// <returns><value>True</value> if seal is valid or was not checked, otherwise <value>false</value></returns>
        bool ValidateSeal(BlockHeader header, bool force);

        /// <summary>Whether forward-sync credit requires consensus parameters from the known parent.</summary>
        bool RequiresParentForSyncCredit => false;

        /// <summary>Checks whether the child's proposer can be authorized using the known parent.</summary>
        bool CanCreditChild(BlockHeader parent, BlockHeader child) => ValidateParams(parent, child);

        public void HintValidationRange(Guid guid, ulong start, ulong end) { }

        /// <summary>Releases the caller's hold on a hinted validation range.</summary>
        public void ReleaseValidationRange(Guid guid) { }
    }
}
