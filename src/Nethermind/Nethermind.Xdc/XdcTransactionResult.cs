// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Evm.TransactionProcessing;
using static Nethermind.Evm.TransactionProcessing.TransactionResult;

namespace Nethermind.Xdc;

internal struct XdcTransactionResult
{
    // Far past core's ErrorType members so it cannot alias a core error as members are added.
    public const ErrorType ContainsBlacklistedAddressError = (ErrorType)int.MaxValue;

    public static TransactionResult ContainsBlacklistedAddress => ContainsBlacklistedAddressError;
}
