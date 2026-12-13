// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.State.Proofs;

namespace Nethermind.Consensus.Processing;

public partial class BlockProcessor
{
    private const int BackgroundReceiptCountThreshold = 16;
    private const int BackgroundLogCountThreshold = 64;
    private ReceiptTrie.PreparedRoot? _receiptRoot;

    partial void TryProcessWithReceiptPrefix(Block block, IBlockTracer blockTracer, ProcessingOptions options,
        IReleaseSpec spec, CancellationToken token, ref TxReceipt[]? receipts)
    {
        if (block.Transactions.Length < ReceiptTrie.PreparedRoot.MinimumReceiptCount || Environment.ProcessorCount < 2
            || this is not StandardBlockProcessor || _balManager.Enabled || block is BlockToProduce
            || options.ContainsFlag(ProcessingOptions.NoValidation) || blockTracer != NullBlockTracer.Instance
            || ReceiptsTracer.GetType() != typeof(BlockReceiptsTracer)
            || !spec.ValidateReceipts || spec.IsEip8116Enabled || spec.IsEip7668Enabled
            || _blockTransactionsExecutor is not IReceiptPrefixExecutor { CanPrepareReceiptPrefix: true } validation
            || ReceiptsRootCalculator.Decoder is not ReceiptMessageDecoder decoder)
            return;

        using ParallelUnbalancedWork.WorkerScope workerScope = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
        TxReceipt[] results;
        ReceiptTrie.PreparedRoot root = _receiptRoot ??= new();
        using (root.Begin(block.Transactions.Length, spec, decoder))
        {
            results = validation.ProcessTransactions(block, options, ReceiptsTracer, token, root);
            if (ReferenceEquals(results, root.Receipts))
            {
                TransactionsExecuted?.Invoke(block);
                receipts = FinalizeBlock<OnFlag>(block, blockTracer, spec, results, root);
                return;
            }
        }

        TransactionsExecuted?.Invoke(block);
        receipts = FinalizeBlock<OnFlag>(block, blockTracer, spec, results, null);
    }

    partial void PrepareIncrementalPayloadState(Block block, IBlockTracer tracer, IReleaseSpec spec, ref bool prepared)
    {
        if (block is not BlockToProduce toProduce || _blockTransactionsExecutor is not BlockProductionTransactionsExecutor executor ||
            executor.OpenSession(toProduce, tracer) is not { } session || _stateProvider is not WorldState state)
            return;

        prepared = true;
        if (session.PreExecution is { } changes)
        {
            changes.Apply(state);
            CommitState(spec);
            if (session.PreExecutionBal is { } slice) _balManager.GeneratedBlockAccessList.Merge(slice);
            return;
        }

        ApplyPreExecutionChanges(block, spec, tracer);
        const int maxSystemEntries = 4096;
        changes = state.CapturePreExecutionChanges(maxSystemEntries);
        if (changes is null) return;
        if (_balManager.Enabled)
        {
            BlockAccessListManager manager = (BlockAccessListManager)_balManager;
            if (manager.CountRetainedProductionItems(maxSystemEntries) > maxSystemEntries) return;
            session.PreExecutionBal = manager.RetainProductionSlice(advance: false);
        }
        session.PreExecution = changes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial bool ShouldCalculateReceiptsInBackground(TxReceipt[] receipts) =>
        receipts.Length >= BackgroundReceiptCountThreshold || CountLogs(receipts) >= BackgroundLogCountThreshold;

    /// <inheritdoc/>
    private partial void ApplyDaoTransition(Block block)
    {
        ulong? daoBlockNumber = _specProvider.DaoBlockNumber;
        if (daoBlockNumber.HasValue && daoBlockNumber.Value == block.Header.Number)
        {
            ApplyTransition();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void ApplyTransition()
        {
            if (_logger.IsInfo) _logger.Info("Applying the DAO transition");
            Address withdrawAccount = DaoData.DaoWithdrawalAccount;
            if (!_stateProvider.AccountExists(withdrawAccount))
            {
                _stateProvider.CreateAccount(withdrawAccount, 0);
            }

            foreach (Address daoAccount in DaoData.DaoAccounts)
            {
                UInt256 balance = _stateProvider.GetBalance(daoAccount);
                _stateProvider.AddToBalance(withdrawAccount, balance, Dao.Instance);
                _stateProvider.SubtractFromBalance(daoAccount, balance, Dao.Instance);
            }
        }
    }
}
