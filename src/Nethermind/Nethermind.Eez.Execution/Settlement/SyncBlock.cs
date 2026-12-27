// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// The canonical transactions of a Sync block, rebuilt from its effect entries: for each outbound transaction a
/// <c>loadExecutionTable</c> system transaction with one row per call, followed by the user transaction that consumes
/// it, then one <c>executeIncomingCrossChainCall</c> system transaction per inbound call. Each load replaces the
/// execution table and resets its cursor, so every user transaction runs before the next load.
/// </summary>
public static class SyncBlock
{
    /// <param name="outbound">
    /// Each outbound transaction's calls, one entry each in call order as their DA sidecars carry them, and the user
    /// transaction that consumes them.
    /// </param>
    /// <param name="eezl2">The EEZL2 manager the system transactions call.</param>
    internal static byte[][] BuildNativeTransactions(IReadOnlyList<(ExecutionEntry[] Group, byte[] UserTransaction)> outbound, IReadOnlyList<ExecutionEntry> inbound,
        ulong rollupId, ulong firstOrdinal, Address eezl2, NativeLiveSource source, TxReceipt[]? receipts = null, ulong gasLimit = 0)
    {
        EezNativeSystemTxDecoder decoder = DecoderFor(eezl2);
        foreach (ExecutionEntry entry in inbound)
        {
            EnsureLowerable(entry, outbound: false);
            if (entry.DestinationRollupId != rollupId || entry.Calls.Length != 1)
            {
                throw new EezSettlementException($"An inbound entry must deliver exactly one call to rollup {rollupId}.");
            }
        }

        List<byte[]> transactions = [with(2 * outbound.Count + inbound.Count)];
        ulong next = firstOrdinal;
        foreach ((ExecutionEntry[] group, byte[] userTransaction) in outbound)
        {
            if (group.Length == 0) throw new EezSettlementException("An outbound transaction must make at least one call.");

            int staticCount = 0;
            foreach (ExecutionEntry entry in group)
                if (entry.Calls is [{ IsStatic: true }]) staticCount++;

            L2ExecutionEntry[] rows = new L2ExecutionEntry[group.Length - staticCount];
            L2StaticExecutionEntry[] staticRows = staticCount == 0 ? [] : new L2StaticExecutionEntry[staticCount];
            int nextMutable = 0, nextStatic = 0;
            foreach (ExecutionEntry entry in group)
            {
                EnsureLowerable(entry, outbound: true);
                if (entry.Calls is not [{ } call])
                {
                    throw new EezSettlementException("An outbound entry must carry exactly one call.");
                }

                ValueHash256 proxy = CrossChainCallHash.Compute(call.IsStatic, call.SourceAddress, rollupId, call.TargetAddress, EezConstants.L1RollupId,
                    call.Value, 0, call.Data);
                if (call.IsStatic)
                    staticRows[nextStatic++] = new L2StaticExecutionEntry((UInt256)nextMutable, proxy, [], default, true, entry.ReturnData);
                else
                    rows[nextMutable++] = new L2ExecutionEntry(proxy, [], [], RollingHash.SeedL2(proxy), true, entry.ReturnData);
            }

            transactions.Add(Encode(UInt256.Zero, EezCalldata.EncodeLoadExecutionTable(new ExecutionTable(rows, staticRows))));
            transactions.Add(userTransaction);
        }

        foreach (ExecutionEntry entry in inbound)
        {
            CrossChainCall outer = entry.Calls[0];
            ValueHash256 callHash = CrossChainCallHash.Compute(false, outer.SourceAddress, outer.SourceRollupId, outer.TargetAddress, rollupId,
                outer.Value, 0, outer.Data);
            ValueHash256 rollingHash = RollingHash.SingleL2Call(callHash, true, entry.ReturnData);
            CrossChainCall incoming = new(0, false, 0, outer.SourceAddress, outer.SourceRollupId, outer.TargetAddress, outer.Value, outer.Data);
            L2ExecutionEntry delivery = new(callHash, [incoming], [], rollingHash, true, entry.ReturnData);
            IncomingCrossChainCall call = new([delivery], []);
            transactions.Add(Encode(outer.Value, EezCalldata.EncodeExecuteIncomingCrossChainCall(call)));
        }

        return transactions.ToArray();

        byte[] Encode(in UInt256 value, byte[] data) =>
            EncodeNative(source.ChainId, source.Entry(next++), value, data, NativeBudget(receipts, gasLimit, transactions.Count), eezl2, decoder);
    }

    private static readonly EezNativeSystemTxDecoder NativeDecoder = new(EezConstants.Eezl2Address);

    /// <summary>The native system transaction codec of a Rollup0 chain whose EEZL2 manager is <paramref name="eezl2"/>.</summary>
    internal static EezNativeSystemTxDecoder DecoderFor(Address eezl2) => eezl2 == EezConstants.Eezl2Address ? NativeDecoder : new(eezl2);

    private static ulong NativeBudget(TxReceipt[]? receipts, ulong gasLimit, int index)
    {
        if (receipts is null) return EezChainRules.SystemTxGasCap;
        if ((uint)index >= (uint)receipts.Length)
            throw new EezSettlementException("Native Rollup0 transaction position has no execution receipt.");
        ulong cumulative = index == 0 ? 0 : receipts[index - 1].GasUsedTotal;
        if (cumulative > gasLimit) throw new EezSettlementException("Native Rollup0 execution exceeds the block gas limit.");
        return Math.Min(gasLimit - cumulative, EezChainRules.SystemTxGasCap);
    }

    private static byte[] EncodeNative(ulong chainId, in ValueHash256 sourceHash, in UInt256 value, byte[] data, ulong gas, Address eezl2,
        EezNativeSystemTxDecoder decoder)
    {
        Transaction transaction = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = chainId,
            ExtensionData = new Hash256(sourceHash.Bytes),
            To = eezl2,
            GasLimit = gas,
            Value = value,
            Data = data,
        };
        return EncodeNative(transaction, decoder);
    }

    internal static byte[] EncodeNative(Transaction transaction, EezNativeSystemTxDecoder? decoder = null)
    {
        decoder ??= NativeDecoder;
        const RlpBehaviors behavior = RlpBehaviors.SkipTypedWrapping;
        byte[] bytes = new byte[decoder.GetLength(transaction, behavior)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        decoder.Encode(transaction, ref writer, behavior);
        return bytes;
    }

    private static void EnsureLowerable(ExecutionEntry entry, bool outbound)
    {
        string direction = outbound ? "outbound" : "inbound";
        if (entry.Calls.Length > 1)
        {
            throw new EezSettlementException($"An {direction} entry with {entry.Calls.Length} calls is not supported.");
        }

        if (entry.ExpectedCalls.Length != 0 || !entry.Success)
        {
            throw new EezSettlementException($"An {direction} entry must succeed and expect no calls.");
        }

        if (entry.Calls is [{ RevertNextNCalls: > 0 } or { Gas: > 0 }])
        {
            throw new EezSettlementException($"An {direction} entry must carry a flat call without gas.");
        }

        if (entry.Calls is [{ IsStatic: true } call] && (!outbound || !call.Value.IsZero))
        {
            throw new EezSettlementException("A static entry must be an outbound call without value.");
        }
    }
}
