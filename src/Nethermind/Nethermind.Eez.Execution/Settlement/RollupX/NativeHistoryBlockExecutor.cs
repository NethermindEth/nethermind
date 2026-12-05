// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

/// <summary>Executes the recorded history transition before applications under its selected L1 randomness.</summary>
/// <remarks>
/// Evidence belongs to the serialized execution session and must be ready before execution.
/// Final anchor authorization and block-level rollback remain the caller's responsibility.
/// </remarks>
internal sealed class NativeHistoryBlockExecutor(
    IBlockProcessor.IBlockTransactionsExecutor inner,
    IWorldState state,
    ISpecProvider specProvider,
    EezChainRules rules,
    NativeHistorySchedule schedule,
    NativeL1HeaderChain evidence) : IBlockProcessor.IBlockTransactionsExecutor
{
    internal bool DeriveOrigin { get; init; }

    public TxReceipt[] ProcessTransactions(Block block, ProcessingOptions processingOptions, BlockReceiptsTracer receiptsTracer,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!rules.UsesNativeContract || block.Number == 0 || block.Header.GasUsed != 0)
            throw new InvalidBlockException(block, "Native history requires a fresh native-profile block.");
        NativeHistoryState prior = ReadState();
        Transaction? import = FindImport(block);
        NativeHistoryExecution execution = Verify(block, in prior, import);
        if (import is not null && (!import.HasSystemTransactionFields(rules) || import.ChainId != specProvider.ChainId ||
            import.GasLimit != Math.Min(block.GasLimit, EezConstants.L1HistoryTxGasCap)))
            throw new InvalidBlockException(block, "Native history transaction differs from the recorded transition.");
        if (DeriveOrigin && processingOptions.HasFlag(ProcessingOptions.ProducingBlock))
            block.Header.MixHash = new Hash256(execution.PrevRandao);
        if (block.Header.MixHash?.ValueHash256 != execution.PrevRandao)
            throw new InvalidBlockException(block, "L2 PREVRANDAO differs from the selected L1 origin.");
        BlockExecutionContext context = BlockExecutionContext.WithPrevRandao(block.Header, specProvider.GetSpec(block.Header), execution.PrevRandao);
        inner.SetBlockExecutionContext(in context);
        TxReceipt[] receipts = inner.ProcessTransactions(block, processingOptions, receiptsTracer, token);
        if (import is not null && (receipts.Length == 0 || receipts[0].StatusCode != StatusCode.Success || receipts[0].Logs is { Length: > 0 }))
            throw new InvalidBlockException(block, "Mandatory native history import failed or emitted logs.");
        return receipts;
    }

    private static Transaction? FindImport(Block block)
    {
        Transaction? import = null;
        for (int index = 0; index < block.Transactions.Length; index++)
        {
            Transaction tx = block.Transactions[index];
            if ((byte)tx.Type != NativeHistoryEnvelope.Type) continue;
            if (index != 0) throw new InvalidBlockException(block, "Native history import must be transaction zero.");
            import = tx;
        }
        return import;
    }

    private NativeHistoryExecution Verify(Block block, in NativeHistoryState prior, Transaction? import)
    {
        NativeExecutionGroup group = default;
        foreach (Transaction tx in block.Transactions) group = group.After(tx, rules.Eezl2Address, out _);
        group.EnsureComplete();
        NativeHistoryTransaction? history = import as NativeHistoryTransaction;
        if (import is not null && history is null)
            throw new InvalidBlockException(block, "Invalid dedicated history transaction.");
        return schedule.VerifyBlocks(block.Timestamp, in prior, evidence, history?.Envelope);
    }

    private NativeHistoryState ReadState()
    {
        if (state.GetNonce(EezConstants.L1HistoryAddress) < 2 || state.GetCodeHash(EezConstants.L1HistoryAddress) != NativeProxyHistory.RuntimeHash ||
            ValueKeccak.Compute(state.GetCode(EezConstants.L1HistoryAddress).Span) != NativeProxyHistory.RuntimeHash)
            throw NativeL1Header.Invalid("incorrect history runtime or nonce");
        state.Get(new StorageCell(EezConstants.L1HistoryAddress, (UInt256)1), out UInt256 storedNumber);
        if (storedNumber > ulong.MaxValue) throw NativeL1Header.Invalid("history scalar exceeds uint64");
        state.Get(new StorageCell(EezConstants.L1HistoryAddress, HashSlot((ulong)storedNumber)), out UInt256 storedHash);
        return NativeProxyHistory.ResolveState((ulong)storedNumber, storedHash.ToValueHash(), rules.Schedule!);
    }

    internal static UInt256 HashSlot(ulong number)
    {
        Span<byte> bytes = stackalloc byte[2 * AbiWord.Size];
        AbiWriter writer = new(bytes);
        writer.Write(number);
        writer.Write(0UL);
        return new UInt256(ValueKeccak.Compute(bytes).Bytes, isBigEndian: true);
    }

    public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(in context);
    public void PublishTransactionProcessedEvents() => inner.PublishTransactionProcessedEvents();
    public void ClearTransactionProcessedEvents() => inner.ClearTransactionProcessedEvents();
}
