// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nevm;

/// <summary>Charges blob transactions the blob base fee of the current <see cref="NevmBlock"/>.</summary>
/// <remarks>
/// The node derives the blob base fee from the header's excess blob gas; the engine takes it as given, so blob
/// transactions pay the fee <c>BLOBBASEFEE</c> reports.
/// </remarks>
internal sealed class BlockBlobBaseFeeCalculator : ITransactionProcessor.IBlobBaseFeeCalculator
{
    public UInt256 BlobBaseFee { get; set; }

    public bool TryCalculateBlobFees(BlockHeader header, Transaction transaction, ulong blobGasPriceUpdateFraction, out UInt256 feePerBlobGas, out UInt256 totalBlobBaseFee)
    {
        feePerBlobGas = BlobBaseFee;
        return !UInt256.MultiplyOverflow(BlobGasCalculator.CalculateBlobGas(transaction), feePerBlobGas, out totalBlobBaseFee);
    }
}
