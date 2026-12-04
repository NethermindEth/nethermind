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
/// The canonical transactions of a Sync block, rebuilt from its effect entries: for each outbound call a
/// <c>loadExecutionTable</c> system transaction followed by the user transaction that consumes it, then one
/// <c>executeIncomingCrossChainCall</c> system transaction per inbound call. Each load replaces the execution
/// table and resets its cursor, so every user transaction runs before the next load.
/// </summary>
public static class SyncBlock
{
    /// <param name="outbound">Each outbound entry, as its DA sidecar carries it, and the user transaction that consumes it.</param>
    /// <param name="inbound">The inbound entries, as their DA sidecars carry them.</param>
    /// <exception cref="EezSettlementException">An entry cannot be lowered, or the nonces overflow.</exception>
    public static byte[][] BuildTransactions(IReadOnlyList<(ExecutionEntry Entry, byte[] UserTransaction)> outbound, IReadOnlyList<ExecutionEntry> inbound,
        ulong chainId, ulong rollupId, ulong startingNonce) =>
        BuildTransactions(outbound, inbound, chainId, rollupId, startingNonce, EezConstants.Eezl2Address);

    /// <param name="eezl2">The EEZL2 manager the system transactions call.</param>
    public static byte[][] BuildTransactions(IReadOnlyList<(ExecutionEntry Entry, byte[] UserTransaction)> outbound, IReadOnlyList<ExecutionEntry> inbound,
        ulong chainId, ulong rollupId, ulong startingNonce, Address eezl2) =>
        BuildTransactions(outbound, inbound, chainId, rollupId, startingNonce, eezl2, null, null, 0);

    internal static byte[][] BuildNativeTransactions(IReadOnlyList<(ExecutionEntry Entry, byte[] UserTransaction)> outbound, IReadOnlyList<ExecutionEntry> inbound,
        ulong rollupId, ulong firstOrdinal, NativeLiveSource source, TxReceipt[]? receipts = null, ulong gasLimit = 0) =>
        BuildTransactions(outbound, inbound, source.ChainId, rollupId, firstOrdinal, EezConstants.Eezl2Address, source, receipts, gasLimit);

    private static byte[][] BuildTransactions(IReadOnlyList<(ExecutionEntry Entry, byte[] UserTransaction)> outbound, IReadOnlyList<ExecutionEntry> inbound,
        ulong chainId, ulong rollupId, ulong first, Address eezl2, NativeLiveSource? source, TxReceipt[]? receipts, ulong gasLimit)
    {
        foreach (ExecutionEntry entry in inbound)
        {
            EnsureLowerable(entry, "inbound");
            if (entry.DestinationRollupId != rollupId || entry.Calls.Length != 1)
            {
                throw new EezSettlementException($"An inbound entry must deliver exactly one call to rollup {rollupId}.");
            }
        }

        List<byte[]> transactions = [with(2 * outbound.Count + inbound.Count)];
        ulong next = first;
        foreach ((ExecutionEntry entry, byte[] userTransaction) in outbound)
        {
            EnsureLowerable(entry, "outbound");
            if (entry.Calls is not [{ } call])
            {
                throw new EezSettlementException("An outbound entry must carry exactly one call.");
            }

            ValueHash256 proxy = CrossChainCallHash.Compute(false, call.SourceAddress, rollupId, call.TargetAddress, EezConstants.L1RollupId,
                call.Value, 0, call.Data);
            L2ExecutionEntry table = new(proxy, [], [], RollingHash.SeedL2(proxy), true, entry.ReturnData);
            transactions.Add(Encode(UInt256.Zero, EezCalldata.EncodeLoadExecutionTable(new ExecutionTable([table], []))));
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

        byte[] Encode(in UInt256 value, byte[] data) => source is null
            ? SyncBlock.Encode(chainId, NextNonce(ref next), value, data, eezl2)
            : EncodeNative(chainId, source.Entry(next++), value, data, NativeBudget(receipts, gasLimit, transactions.Count));
    }

    private static readonly EezNativeSystemTxDecoder NativeDecoder = new(NativeSystemTxFormat.Rollup0);

    private static ulong NativeBudget(TxReceipt[]? receipts, ulong gasLimit, int index)
    {
        if (receipts is null) return EezChainRules.SystemTransactionGasCap;
        if ((uint)index >= (uint)receipts.Length)
            throw new EezSettlementException("Native Rollup0 transaction position has no execution receipt.");
        ulong cumulative = index == 0 ? 0 : receipts[index - 1].GasUsedTotal;
        if (cumulative > gasLimit) throw new EezSettlementException("Native Rollup0 execution exceeds the block gas limit.");
        return Math.Min(gasLimit - cumulative, EezChainRules.SystemTransactionGasCap);
    }

    private static byte[] EncodeNative(ulong chainId, in ValueHash256 sourceHash, in UInt256 value, byte[] data, ulong gas)
    {
        Transaction transaction = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = chainId,
            ExtensionData = new Hash256(sourceHash.Bytes),
            To = EezConstants.Eezl2Address,
            GasLimit = gas,
            Value = value,
            Data = data,
        };
        return EncodeNative(transaction);
    }

    internal static byte[] EncodeNative(Transaction transaction)
    {
        const RlpBehaviors behavior = RlpBehaviors.SkipTypedWrapping;
        byte[] bytes = new byte[NativeDecoder.GetLength(transaction, behavior)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        NativeDecoder.Encode(transaction, ref writer, behavior);
        return bytes;
    }

    /// <summary>The unsigned native system transaction every role reconstructs identically.</summary>
    public static byte[] Encode(ulong chainId, ulong nonce, in UInt256 value, byte[] calldata) =>
        Encode(chainId, nonce, value, calldata, EezConstants.Eezl2Address);

    /// <param name="eezl2">The EEZL2 manager the transaction calls.</param>
    public static byte[] Encode(ulong chainId, ulong nonce, in UInt256 value, byte[] calldata, Address eezl2)
    {
        Transaction transaction = new()
        {
            Type = EezConstants.SystemTxType,
            ChainId = chainId,
            Nonce = nonce,
            To = eezl2,
            Value = value,
            Data = calldata,
        };
        return EezChainRules.Rollup0.TransactionDecoder.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
    }

    private static ulong NextNonce(ref ulong nonce) =>
        nonce == ulong.MaxValue ? throw new EezSettlementException("The system account nonce overflows.") : nonce++;

    private static void EnsureLowerable(ExecutionEntry entry, string direction)
    {
        if (entry.Calls.Length > 1)
        {
            throw new EezSettlementException($"An {direction} entry with {entry.Calls.Length} calls is not supported.");
        }

        if (entry.ExpectedCalls.Length != 0 || !entry.Success)
        {
            throw new EezSettlementException($"An {direction} entry must succeed and expect no calls.");
        }

        if (entry.Calls is [{ IsStatic: true } or { RevertNextNCalls: > 0 } or { Gas: > 0 }])
        {
            throw new EezSettlementException($"An {direction} entry must carry a flat, mutable call without gas.");
        }
    }
}
