// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

public static partial class TxsDecoder
{
    private static readonly ParallelOptions SmallBatchOptions = new()
    {
        MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount)
    };

    private static TransactionDecodingResult DecodeParallel(byte[][] txData, IRlpDecoder<Transaction> rlpDecoder, bool skipErrors, bool borrowMemory)
    {
        Transaction[] decoded = new Transaction[txData.Length];

        try
        {
            ParallelUnbalancedWork.For(
                0,
                txData.Length,
                txData.Length < 64 ? SmallBatchOptions : ParallelUnbalancedWork.DefaultOptions,
                (rlpDecoder, txData, decoded, skipErrors, borrowMemory),
                static (i, state) =>
                {
                    try
                    {
                        Transaction tx = DecodeTransaction(state.rlpDecoder, state.txData[i], state.borrowMemory);
                        if (state.borrowMemory && tx.Data.Length >= 1024 && state.rlpDecoder is TxDecoder)
                            tx.DataZerosPlusOne = tx.Data.Span.CountZeros() + 1;
                        state.decoded[i] = tx;
                    }
                    catch (Exception e) when (state.skipErrors && e is RlpReaderException or ArgumentException)
                    {
                        state.decoded[i] = null!;
                    }

                    return state;
                });
        }
        catch
        {
            // Escaping the action stops the workers claiming further entries, so an all-invalid list costs
            // one failure per worker instead of one per entry.
            return DecodeSequential(txData, rlpDecoder, skipErrors, borrowMemory);
        }

        return Complete(decoded, txData, skipErrors, borrowMemory);
    }
}
