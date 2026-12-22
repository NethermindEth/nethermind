// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Xdc.Spec;
using System;

namespace Nethermind.Xdc;

internal static partial class XdcExtensions
{
    public static bool IsSpecialTransaction(this Transaction currentTx, IXdcReleaseSpec spec)
        => currentTx.To is not null && ((currentTx.To == spec.BlockSignerContract) || (currentTx.To == spec.RandomizeSMCBinary));
    public static bool RequiresSpecialHandling(this Transaction currentTx, IXdcReleaseSpec spec)
            => IsSignTransaction(currentTx, spec)
            || IsLendingTransaction(currentTx, spec)
            || IsTradingTransaction(currentTx, spec)
            || IsLendingFinalizedTradeTransaction(currentTx, spec)
            || IsTradingStateTransaction(currentTx, spec);
    public static bool IsSignTransaction(this Transaction currentTx, IXdcReleaseSpec spec) => currentTx.To is not null && currentTx.To == spec.BlockSignerContract;
    public static bool IsTradingTransaction(this Transaction currentTx, IXdcReleaseSpec spec) => currentTx.To is not null && currentTx.To == spec.XDCXAddressBinary && spec.IsTIPXDCXReceiver;
    public static bool IsLendingTransaction(this Transaction currentTx, IXdcReleaseSpec spec) => currentTx.To is not null && currentTx.To == spec.XDCXLendingAddressBinary && spec.IsTIPXDCXReceiver;
    public static bool IsLendingFinalizedTradeTransaction(this Transaction currentTx, IXdcReleaseSpec spec) => currentTx.To is not null && currentTx.To == spec.XDCXLendingFinalizedTradeAddressBinary && spec.IsTIPXDCXReceiver;
    public static bool IsTradingStateTransaction(this Transaction currentTx, IXdcReleaseSpec spec) => currentTx.To is not null && currentTx.To == spec.TradingStateAddressBinary && spec.IsTIPXDCXReceiver;

    public static bool IsSigningTransaction(this Transaction currentTx, IXdcReleaseSpec spec)
    {
        bool targetIsSignContract = currentTx.To is not null && (currentTx.To == spec.BlockSignerContract);
        if (!targetIsSignContract) return false;

        if (currentTx.Data.Length != XdcConstants.SignTransactionDataLength) return false;

        return currentTx.Data.Span.Slice(0, 4).SequenceEqual(XdcConstants.SignMethod);
    }

    /// <summary>The hash of the block a signing transaction signs, the last word of its calldata.</summary>
    /// <remarks>Expects a transaction that passed <see cref="IsSigningTransaction"/>, whose calldata length is checked.</remarks>
    public static ValueHash256 GetSignedBlockHash(this Transaction signingTx) =>
        new(signingTx.Data.Span[^ValueHash256.MemorySize..]);

    public static bool IsSkipNonceTransaction(this Transaction currentTx, IXdcReleaseSpec spec) =>
        currentTx.To is not null
            && (IsTradingStateTransaction(currentTx, spec)
            || IsTradingTransaction(currentTx, spec)
            || IsLendingTransaction(currentTx, spec)
            || IsLendingFinalizedTradeTransaction(currentTx, spec));

}
