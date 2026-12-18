// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Specs;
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
    private partial ReceiptTrie.IBackgroundRoot? StartBackgroundRoot(TxReceipt[] receipts, IReleaseSpec spec) =>
        this is StandardBlockProcessor && receipts.Length > IndexedTrieRoot.MinReceiptsForParallelRootHash &&
        spec.ValidateReceipts && ReceiptsRootCalculator.Decoder is ReceiptMessageDecoder decoder
            ? new ReceiptTrie.BackgroundRoot(receipts, spec, decoder)
            : null;

    private const int BackgroundReceiptCountThreshold = 16;
    private const int BackgroundLogCountThreshold = 64;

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
