// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

internal sealed class NativeTransactions
{
    private readonly List<(ExecutionTable Table, byte[] User)> _outbound = [];
    private readonly List<L2ExecutionEntry> _inbound = [];

    private readonly ulong _chainId;

    private NativeTransactions(bool hasActions, ulong chainId)
    {
        HasActions = hasActions;
        _chainId = chainId;
    }

    public bool HasActions { get; }
    internal int GroupCount => checked(_outbound.Count + _inbound.Count);

    public static NativeTransactions Parse(StreamMessage[] messages, EezSettlementContext context, OperationsVersion version = OperationsVersion.V0)
    {
        NativeTransactions transactions = new(messages.Length != 0, context.ChainId);
        bool inbound = false;
        int index = 0;
        while (index < messages.Length)
        {
            if (messages[index++] is not StreamMessage.Initiate initiate) throw NativeCallTree.Invalid("missing transaction boundary");
            bool outbound = initiate.ChainId == context.RollupId;
            if (outbound && inbound || !outbound && initiate.ChainId != EezConstants.L1RollupId)
            {
                throw NativeCallTree.Invalid("foreign origin or outbound transaction after inbound phase");
            }
            inbound |= !outbound;
            NativeCallTree tree = NativeCallTree.Read(messages, ref index, initiate.ChainId, context.RollupId);
            NativeExecutionTables tables = new(tree, context.RollupId, version: version);
            if (outbound) transactions._outbound.Add((tables.Outbound(), UserTransaction(initiate.TxData, context.ChainId)));
            else transactions._inbound.AddRange(tables.Inbound());
        }

        return transactions;
    }

    /// <remarks>The native profile has one L1 host per signed bracket and no separate outbound callback deliveries.</remarks>
    public byte[][] Build(ProducingSlice applied, ulong systemNonce, EezSettlementContext context, Address eezl2)
    {
        if (applied.Skip < 0 || applied.Take < 0) throw NativeCallTree.Invalid("negative producing slice");
        int outboundSkip = Math.Min(applied.Skip, _outbound.Count);
        int outboundTake = Math.Min(applied.Take, _outbound.Count - outboundSkip);
        int inboundSkip = Math.Min(applied.Skip - outboundSkip, _inbound.Count);
        int inboundTake = Math.Min(Math.Max(applied.Take - outboundTake, 0), _inbound.Count - inboundSkip);
        ulong skipped = (ulong)(outboundSkip + inboundSkip);
        if (systemNonce > ulong.MaxValue - skipped) throw NativeCallTree.Invalid("system nonce overflow");
        ulong nonce = systemNonce + skipped;
        List<byte[]> transactions = [with(2 * outboundTake + inboundTake)];
        for (int i = outboundSkip; i < outboundSkip + outboundTake; i++)
        {
            (ExecutionTable table, byte[] user) = _outbound[i];
            transactions.Add(SyncBlock.Encode(context.ChainId, NextNonce(ref nonce), NativeValue.Funding(table.Entries),
                EezCalldata.EncodeLoadExecutionTable(table), eezl2));
            transactions.Add(user);
        }
        for (int i = inboundSkip; i < inboundSkip + inboundTake; i++)
        {
            L2ExecutionEntry[] entries = [_inbound[i]];
            transactions.Add(SyncBlock.Encode(context.ChainId, NextNonce(ref nonce), NativeValue.Funding(entries),
                EezCalldata.EncodeExecuteIncomingCrossChainCall(new IncomingCrossChainCall(entries, [])), eezl2));
        }

        return transactions.ToArray();
    }

    private static ulong NextNonce(ref ulong nonce) =>
        nonce == ulong.MaxValue ? throw NativeCallTree.Invalid("system nonce overflow") : nonce++;

    private static byte[] UserTransaction(ReadOnlyMemory<byte> encoded, ulong chainId)
    {
        Transaction transaction;
        try
        {
            RlpReader reader = new(encoded.Span);
            transaction = TxDecoder.Instance.Decode(ref reader, RlpBehaviors.ExcludeHashes | RlpBehaviors.SkipTypedWrapping)
                ?? throw NativeCallTree.Invalid("missing user transaction");
        }
        catch (RlpReaderException e)
        {
            throw NativeCallTree.Invalid($"user transaction does not decode: {e.Message}");
        }

        byte[] canonical = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        if (!canonical.AsSpan().SequenceEqual(encoded.Span) || transaction.Type is TxType.Blob || transaction.Type == EezConstants.SystemTxType
            || transaction.ChainId is { } id && id != chainId)
        {
            throw NativeCallTree.Invalid($"user transaction is not canonical for chain {chainId}");
        }
        return canonical;
    }

    internal byte[][] BuildNative(ProducingSlice applied, NativeLiveSource source, EezChainRules rules)
    {
        if (!rules.UsesNativeContract || source.ChainId != _chainId || applied.Skip < 0 || applied.Take < 0 ||
            applied.Skip > GroupCount || applied.Take > GroupCount - applied.Skip)
            throw NativeCallTree.Invalid("invalid native reconstruction slice");
        int outbound = Math.Min(applied.Take, Math.Max(0, _outbound.Count - applied.Skip));
        byte[][] result = new byte[checked(applied.Take + outbound)][];
        int position = 0;
        for (int group = applied.Skip; group < applied.Skip + applied.Take; group++)
        {
            if (group < _outbound.Count)
            {
                (ExecutionTable table, byte[] user) = _outbound[group];
                result[position++] = EncodeNative(source, group, NativeValue.Funding(table.Entries), EezCalldata.EncodeLoadExecutionTable(table), rules);
                result[position++] = user;
            }
            else
            {
                L2ExecutionEntry[] entries = [_inbound[group - _outbound.Count]];
                result[position++] = EncodeNative(source, group, NativeValue.Funding(entries),
                    EezCalldata.EncodeExecuteIncomingCrossChainCall(new IncomingCrossChainCall(entries, [])), rules);
            }
        }
        return result;
    }

    private byte[] EncodeNative(NativeLiveSource source, int group, in UInt256 value, byte[] data, EezChainRules rules)
    {
        Transaction transaction = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = _chainId,
            ExtensionData = new Hash256(source.Entry((ulong)group).Bytes),
            SenderAddress = rules.SystemAddress,
            To = rules.Eezl2Address,
            Value = value,
            Data = data,
            GasLimit = EezChainRules.RollupXSystemTxGasCap
        };
        return SyncBlock.EncodeNative(transaction, new EezNativeSystemTxDecoder(rules.Eezl2Address));
    }

    internal void VerifyNativeSuffix(EezStatelessBlockResult execution, int firstTransaction, ProducingSlice applied,
        NativeLiveSource source, EezChainRules rules)
    {
        Transaction[] transactions = execution.Block.Transactions;
        int count = checked(_outbound.Count + _inbound.Count);
        if (!rules.UsesNativeContract || source.ChainId != _chainId || firstTransaction < 0 || firstTransaction > transactions.Length ||
            applied.Skip < 0 || applied.Take < 0 || applied.Skip > count || applied.Take > count - applied.Skip ||
            execution.Receipts.Length != transactions.Length)
            throw NativeCallTree.Invalid("invalid native reconstruction profile or suffix bounds");

        int outbound = Math.Min(applied.Take, Math.Max(0, _outbound.Count - applied.Skip));
        if ((long)applied.Take + outbound != transactions.Length - firstTransaction)
            throw NativeCallTree.Invalid("native reconstruction does not cover the exact transaction suffix");

        ulong previous = 0;
        NativeExecutionGroup prefix = default;
        for (int index = 0; index < transactions.Length; index++)
        {
            ulong cumulative = execution.Receipts[index].GasUsedTotal;
            if (cumulative < previous || cumulative > execution.Block.GasLimit)
                throw NativeCallTree.Invalid("native reconstruction has inconsistent cumulative gas");
            previous = cumulative;
            if (index < firstTransaction) prefix = prefix.After(transactions[index], rules.Eezl2Address, out _);
        }
        if (previous != execution.Block.Header.GasUsed)
            throw NativeCallTree.Invalid("native reconstruction gas does not cover the executed block");
        prefix.EnsureComplete();

        int position = firstTransaction;
        int end = applied.Skip + applied.Take;
        for (int group = applied.Skip; group < end; group++)
        {
            if (group < _outbound.Count)
            {
                (ExecutionTable table, byte[] user) = _outbound[group];
                VerifyNativeTransaction(execution, position++, source, group, NativeValue.Funding(table.Entries),
                    EezCalldata.EncodeLoadExecutionTable(table), rules);
                if (position >= transactions.Length || transactions[position].IsEezSystemTransaction() ||
                    transactions[position].SenderAddress == rules.SystemAddress ||
                    !rules.TransactionDecoder.Encode(transactions[position], RlpBehaviors.SkipTypedWrapping).AsSpan().SequenceEqual(user))
                    throw NativeCallTree.Invalid("native outbound group differs from its original signed user transaction");
                position++;
            }
            else
            {
                L2ExecutionEntry[] entries = [_inbound[group - _outbound.Count]];
                VerifyNativeTransaction(execution, position++, source, group, NativeValue.Funding(entries),
                    EezCalldata.EncodeExecuteIncomingCrossChainCall(new IncomingCrossChainCall(entries, [])), rules);
            }
        }
        if (position != transactions.Length)
            throw NativeCallTree.Invalid("native reconstruction does not cover the exact transaction suffix");
    }

    private void VerifyNativeTransaction(EezStatelessBlockResult execution, int position, NativeLiveSource source, int group,
        in UInt256 value, ReadOnlySpan<byte> calldata, EezChainRules rules)
    {
        if (position >= execution.Block.Transactions.Length)
            throw NativeCallTree.Invalid("native reconstruction is missing a complete group");
        Transaction transaction = execution.Block.Transactions[position];
        ulong priorGas = position == 0 ? 0 : execution.Receipts[position - 1].GasUsedTotal;
        ulong gasLimit = Math.Min(execution.Block.GasLimit - priorGas, EezChainRules.RollupXSystemTxGasCap);
        if (transaction.Type != EezConstants.NativeSystemTxType || !transaction.HasSystemTransactionFields(rules) ||
            transaction.ChainId != _chainId || transaction.GetEezSourceHash()?.ValueHash256 != source.Entry((ulong)group) ||
            transaction.GasLimit != gasLimit || transaction.To != rules.Eezl2Address || transaction.Value != value ||
            !transaction.Data.Span.SequenceEqual(calldata))
            throw NativeCallTree.Invalid("native transaction differs from its original group and executed position");
    }
}
