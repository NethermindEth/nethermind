// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Numerics;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

/// <summary>A RollupX postBatch settling committed blocks without cross-chain effects.</summary>
internal static class RollupXAnchorBatch
{
    /// <summary>The batch without proofs, moving the rollup from <paramref name="settled"/> to the Sync block <paramref name="last"/>.</summary>
    public static PostBatch Build(ulong rollupId, in ValueHash256 settled, in ValueHash256 last, int blobCount, Address[] proofSystems,
        ulong blockNumber = RollupXPostBatchProfile.CurrentBlock)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blobCount);
        RollupUpdate update = new(rollupId, settled, last, Int256.Int256.Zero);
        ExecutionEntry anchor = new([update], default, [], [], RollingHash.SeedL1(update, default), rollupId, true, []);
        return new PostBatch([new ExpectedRoot(rollupId, settled)], [anchor], [], 1, 0, proofSystems,
            [new RollupProofSystems(rollupId, Sequence<ulong>(proofSystems.Length))], Sequence<UInt256>(blobCount), [], [], blockNumber, false);
    }

    /// <summary>The native stream carrying <paramref name="span"/>, the blocks after the settled one through the Sync block.</summary>
    public static byte[] Stream(ulong rollupId, IReadOnlyList<Block> span, OperationsVersion version = OperationsVersion.V1) =>
        Stream(rollupId, Runs(span), version);

    internal static byte[] Stream(ulong rollupId, IReadOnlyList<OperationsRun> runs, OperationsVersion version = OperationsVersion.V1) =>
        NativeStream.Encode(rollupId, OperationsPayload.Encode(runs, version), []);

    internal static int StreamLength(ArraySegment<OperationsRun> runs, OperationsVersion version = OperationsVersion.V1) =>
        NativeStream.OperationsOnlyLength(OperationsPayload.EncodedLength(runs, version));

    /// <summary>A lower bound on the wire size. The operations codec copies these transaction bytes verbatim.</summary>
    internal static ulong PayloadBytes(Block block)
    {
        ulong bytes = 0;
        foreach (Transaction transaction in block.Transactions)
        {
            if (EndsPayload(transaction)) break;
            bytes += (ulong)TxDecoder.Instance.GetLength(transaction, RlpBehaviors.SkipTypedWrapping);
        }

        return bytes;
    }

    private static bool EndsPayload(Transaction transaction) =>
        transaction.Type is EezConstants.NativeSystemTxType or EezConstants.SystemTxType;

    /// <remarks>Each block carries its transactions up to the first cross-chain system one, so the history import travels.</remarks>
    public static OperationsRun[] Runs(IReadOnlyList<Block> span)
    {
        OperationsRun[] runs = new OperationsRun[span.Count];
        for (int i = 0; i < runs.Length; i++)
        {
            Block block = span[i];
            List<ReadOnlyMemory<byte>> ordinary = [];
            foreach (Transaction transaction in block.Transactions)
            {
                if (EndsPayload(transaction))
                {
                    break;
                }

                ordinary.Add(TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping));
            }

            runs[i] = new OperationsRun(1, block.Beneficiary!, block.Header.ExtraData, ordinary.ToArray());
        }

        return runs;
    }

    private static T[] Sequence<T>(int count) where T : struct, INumberBase<T>
    {
        T[] values = new T[count];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = T.CreateTruncating(i);
        }

        return values;
    }
}
