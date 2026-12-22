// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Data;

namespace Nethermind.JsonRpc.Modules.Eth;

/// <summary>A block written straight from <paramref name="block"/>, as the default <see cref="BlockForRpcFactory"/> models it.</summary>
/// <param name="transactionHashes">The hashes to write for a block read without its transactions, or <see langword="null"/>.</param>
internal sealed class DirectBlockResult(
    Block block,
    bool fullTransactions,
    ISpecProvider specProvider,
    BlockForRpcFactory factory,
    ValueHash256[]? transactionHashes = null) : DirectResultWrapper<BlockForRpc?>
{
    private readonly ulong? _timestampMs = factory.GetModelTimestampMs(block.Header);
    // Resolve once while constructing the result; block-finder lookups may touch the database.
    private readonly UInt256? _totalDifficulty = factory.GetTotalDifficulty(block, specProvider);
    private int _transactionHashesMaterialized;

    protected override BlockForRpc? CreateData()
    {
        if (transactionHashes is null)
        {
            BlockForRpc model = new(block, _totalDifficulty, fullTransactions, specProvider, timestampMs: _timestampMs);
            if (!fullTransactions) Volatile.Write(ref _transactionHashesMaterialized, 1);
            return model;
        }

        BlockForRpc hashesModel = new(block, _totalDifficulty, includeFullTransactionData: false, specProvider, skipTxs: true, timestampMs: _timestampMs);
        hashesModel.Transactions = BlockTransactions.FromHashes(transactionHashes);
        return hashesModel;
    }

    protected override void WriteResult(Utf8JsonWriter writer)
    {
        BlockJsonWriter.WriteBlock(writer, block, _totalDifficulty, specProvider, _timestampMs, fullTransactions, transactionHashes);
        if (!fullTransactions && transactionHashes is null) Volatile.Write(ref _transactionHashesMaterialized, 1);
    }

    protected override void DisposePayloads()
    {
        if (!fullTransactions && transactionHashes is null && Volatile.Read(ref _transactionHashesMaterialized) == 0)
        {
            foreach (Transaction transaction in block.Transactions)
            {
                _ = transaction.Hash;
            }
        }

        base.DisposePayloads();
    }

    /// <summary>Creates the result, failing as building the model would for a transaction type with no RPC type.</summary>
    public static DirectBlockResult Create(
        Block block,
        bool fullTransactions,
        ISpecProvider specProvider,
        BlockForRpcFactory factory,
        ValueHash256[]? transactionHashes = null)
    {
        if (fullTransactions) BlockTransactions.ThrowIfAnyUnregistered(block.Transactions);
        BlockForRpc.GetSize(block);
        return new DirectBlockResult(block, fullTransactions, specProvider, factory, transactionHashes);
    }
}

/// <summary>A transaction written straight from <paramref name="transaction"/>, as <see cref="TransactionForRpc.FromTransaction"/> models it.</summary>
internal sealed class DirectTransactionResult(Transaction transaction, TransactionForRpcContext context) : DirectResultWrapper<TransactionForRpc?>
{
    protected override TransactionForRpc? CreateData() => TransactionForRpc.FromTransaction(transaction, context);

    protected override void WriteResult(Utf8JsonWriter writer) => BlockJsonWriter.WriteTransaction(writer, transaction, in context);

    protected override void DisposePayloads()
    {
        // The transaction may be shared, so preserve its hash before releasing delayed hash storage.
        _ = transaction.Hash;
        base.DisposePayloads();
    }
}

/// <summary>A receipt written straight from <paramref name="receipt"/>, as <see cref="ReceiptForRpc"/> models it.</summary>
internal sealed class DirectReceiptResult(Hash256 txHash, TxReceipt receipt, ulong blockTimestamp, TxGasInfo gasInfo, int logIndexStart, ulong? blockTimestampMs)
    : DirectResultWrapper<ReceiptForRpc?>
{
    protected override ReceiptForRpc? CreateData() => new(txHash, receipt, blockTimestamp, gasInfo, logIndexStart, blockTimestampMs);

    protected override void WriteResult(Utf8JsonWriter writer) =>
        ReceiptJsonWriter.WriteReceipt(writer, txHash, receipt, blockTimestamp, gasInfo, logIndexStart, blockTimestampMs);
}

/// <summary>A block's receipts written straight from the stored receipts, as <see cref="ReceiptsForRpc{TReceipt}"/> writes them.</summary>
/// <param name="logIndexPerReceipt">Whether <c>logIndex</c> counts within the receipt (EIP-8116) rather than across the block.</param>
/// <exception cref="InvalidOperationException">A receipt is missing, so the response cannot be built.</exception>
internal sealed class DirectBlockReceiptsResult(Block block, TxReceipt[] receipts, IReleaseSpec spec, bool logIndexPerReceipt, ulong? blockTimestampMs)
    : DirectResultWrapper<IEnumerable<ReceiptForRpc>?>
{
    private readonly bool _positionalIndexes = ValidateReceipts(receipts, logIndexPerReceipt);

    protected override IEnumerable<ReceiptForRpc>? CreateData() =>
        ReceiptFinderExtensions.CreateReceiptsForRpc(block, receipts, spec, logIndexPerReceipt, blockTimestampMs);

    protected override void WriteResult(Utf8JsonWriter writer)
    {
        Transaction[] transactions = block.Transactions;
        BlockHeader header = block.Header;
        int count = Math.Min(receipts.Length, transactions.Length);
        UInt256? feePerBlobGas = null;
        int runningLogIndex = 0;

        writer.WriteStartArray();
        for (int i = 0; i < count; i++)
        {
            TxReceipt receipt = receipts[i];
            // A running sum equals the per-receipt scan only when every index is its position.
            int logIndexStart = logIndexPerReceipt ? 0 : _positionalIndexes ? runningLogIndex : receipts.GetBlockLogFirstIndex(receipt.Index);
            if (_positionalIndexes) runningLogIndex += receipt.Logs?.Length ?? 0;

            Transaction transaction = transactions[i];
            TxGasInfo gasInfo = transaction.GetGasInfo(spec, header, ref feePerBlobGas);
            ReceiptJsonWriter.WriteReceipt(writer, transaction.Hash!, receipt, header.Timestamp, gasInfo, logIndexStart, blockTimestampMs);
        }

        writer.WriteEndArray();
    }

    private static bool ValidateReceipts(TxReceipt[] receipts, bool logIndexPerReceipt)
    {
        bool positionalIndexes = !logIndexPerReceipt;
        for (int i = 0; i < receipts.Length; i++)
        {
            TxReceipt receipt = receipts[i] ?? throw new InvalidOperationException("A block receipt is missing.");
            if (positionalIndexes && receipt.Index != i) positionalIndexes = false;
        }

        return positionalIndexes;
    }
}
