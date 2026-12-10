// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.State.Proofs;
using Nethermind.TxPool;
using Nethermind.TxPool.Comparison;

namespace Nethermind.Consensus.Processing
{
    public partial class BlockProcessor
    {
        public class BlockProductionTransactionsExecutor(
            ITransactionProcessorAdapter transactionProcessor,
            IWorldState stateProvider,
            IBlockProductionTransactionPicker txPicker,
            ILogManager logManager,
            IBlockAccessListManager balManager,
            ITxPool txPool)
            : IBlockProductionTransactionsExecutor
        {
            private readonly ILogger _logger = logManager.GetClassLogger<BlockProductionTransactionsExecutor>();
            private IReleaseSpec? _spec;
            private readonly ConditionalWeakTable<object, BlockBuildingSession> _sessions = [];

            // Items added to the end-of-block reserve after a build on _learnedItemReserveParent overshot the block access
            // list item limit, for end-of-block work the reserve does not model (e.g. a withdrawal contract instead of
            // balance credits). Scoped to that parent so one unusual block does not shrink the budget of later ones.
            // Builds of one producer env are serialized, so the fields need no synchronization.
            private long _learnedItemReserve;
            private Hash256? _learnedItemReserveParent;

            protected EventHandler<TxProcessedEventArgs>? _transactionProcessed;

            event EventHandler<AddingTxEventArgs>? IBlockProductionTransactionsExecutor.AddingTransaction
            {
                add => txPicker.AddingTransaction += value;
                remove => txPicker.AddingTransaction -= value;
            }

            public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
            {
                transactionProcessor.SetBlockExecutionContext(in blockExecutionContext);
                balManager.SetBlockExecutionContext(blockExecutionContext);
                _spec = blockExecutionContext.Spec;
            }

            public void ReportItemLimitExceeded(long excessItems)
            {
                if (excessItems <= 0) return;
                _learnedItemReserve += excessItems;
                if (_logger.IsWarn) _logger.Warn($"Produced block exceeded the block access list item limit by {excessItems} items; reserving {_learnedItemReserve} more items in later builds on parent {_learnedItemReserveParent}.");
            }

            public TxReceipt[] ProcessTransactions(Block block, ProcessingOptions processingOptions,
                BlockReceiptsTracer receiptsTracer, CancellationToken token = default)
            {
                balManager.NextTransaction();

                // We start with high number as don't want to resize too much
                const int defaultTxCount = 512;

                BlockToProduce? blockToProduce = block as BlockToProduce;

                // Don't use blockToProduce.Transactions.Count() as that would fully enumerate which is expensive
                int txCount = blockToProduce is not null ? defaultTxCount : block.Transactions.Length;
                IEnumerable<MempoolTransaction> transactions = block.GetMempoolTransactions();

                using ArrayPoolListRef<Transaction> includedTx = new(txCount);
                using ArrayPoolListRef<MempoolTransaction> includedMempoolTx = new(blockToProduce is not null ? txCount : 0);

                HashSet<Transaction> consideredTx = [with(ByHashTxComparer.Instance)];
                HashSet<Transaction>? executedAndSkippedTx = null;
                BlockAccessListItemBudget itemBudget = CreateItemBudget(block);
                FrameTxDependencyProof.Budget? proofBudget = _spec?.IsEip8141Enabled == true ? new() : null;
                IReleaseSpec? admissionSpec = null;
                BlockBuildingSession? session = OpenSession(blockToProduce, receiptsTracer.OtherTracer);
                BlockBuildingSession? encodingSession = session;
                foreach (MempoolTransaction mempoolTx in transactions)
                {
                    // Check if we have gone over time or the payload has been requested
                    if (token.IsCancellationRequested) break;

                    Transaction currentTx = mempoolTx.Transaction;
                    bool standardAdmission = txPicker is BlockProductionTransactionPicker { CanReuseAdmission: true };
                    if (session is not null && (currentTx.IsSystem() || !standardAdmission))
                    {
                        session.Truncate(includedTx.Count);
                        session = null;
                    }
                    ulong previousBlockGas = currentTx.BlockGasUsed;
                    bool previouslyMeasured = currentTx.HasBlockGasUsed;
                    TxAction action = ProcessTransaction(block, currentTx, includedTx.Count, receiptsTracer, processingOptions, consideredTx, ref itemBudget, ref admissionSpec, proofBudget, out bool executed, session);
                    if (blockToProduce?.ArrivalWatermark is { } arrival)
                    {
                        if (standardAdmission && arrival.HasStableGasEstimate(currentTx, previousBlockGas, previouslyMeasured)) arrival.Observe(currentTx);
                        else blockToProduce.ArrivalWatermark = null;
                    }
                    if (action == TxAction.Stop) break;

                    consideredTx.Add(currentTx);
                    if (action == TxAction.Add)
                    {
                        includedTx.Add(currentTx);
                        if (blockToProduce is not null)
                        {
                            includedMempoolTx.Add(mempoolTx);
                            blockToProduce.TxByteLength += currentTx.GetLength();
                        }
                    }
                    else
                    {
                        // Keep only the contiguous candidate prefix. A rejected execution can also modify
                        // state before reporting failure, so later entries cannot be transplanted past it.
                        session?.Truncate(includedTx.Count);
                        session = null;
                        if (executed && blockToProduce?.InclusionList is { Length: > 0 })
                            (executedAndSkippedTx ??= [with(ByHashTxComparer.Instance)]).Add(currentTx);
                    }
                }

                CancellationToken reofferToken = blockToProduce is { AbandonToken.CanBeCanceled: true } ? blockToProduce.AbandonToken : token;
                if (blockToProduce?.InclusionList is { Length: > 0 } inclusionList && !reofferToken.IsCancellationRequested)
                {
                    consideredTx.Clear();
                    foreach (Transaction tx in includedTx.AsSpan()) consideredTx.Add(tx);
                    if (executedAndSkippedTx is not null) consideredTx.UnionWith(executedAndSkippedTx);

                    int[] pending = ArrayPool<int>.Shared.Rent(inclusionList.Length);
                    try
                    {
                        int pendingCount = 0;
                        for (int i = 0; i < inclusionList.Length; i++)
                        {
                            Transaction tx = inclusionList[i];
                            if (!tx.SupportsFrames && tx.SenderAddress is not null && !consideredTx.Contains(tx)) pending[pendingCount++] = i;
                        }

                        if (pendingCount > 0)
                        {
                            ulong[] nonceAtSkip = ArrayPool<ulong>.Shared.Rent(inclusionList.Length);
                            UInt256[] balanceAtSkip = ArrayPool<UInt256>.Shared.Rent(inclusionList.Length);
                            try
                            {
                                bool firstPass = true;
                                bool added = true;
                                while (added && pendingCount > 0 && !reofferToken.IsCancellationRequested)
                                {
                                    added = false;
                                    int kept = 0;
                                    for (int k = 0; k < pendingCount; k++)
                                    {
                                        if (reofferToken.IsCancellationRequested)
                                        {
                                            added = false;
                                            break;
                                        }

                                        int index = pending[k];
                                        Transaction currentTx = inclusionList[index];
                                        Address sender = currentTx.SenderAddress!;
                                        ulong nonce = stateProvider.GetNonce(sender);
                                        UInt256 balance = stateProvider.GetBalance(sender);
                                        if (!firstPass && nonce == nonceAtSkip[k] && balance == balanceAtSkip[k])
                                        {
                                            pending[kept] = index;
                                            nonceAtSkip[kept] = nonceAtSkip[k];
                                            balanceAtSkip[kept] = balanceAtSkip[k];
                                            kept++;
                                            continue;
                                        }

                                        TxAction action = ProcessTransaction(block, currentTx, includedTx.Count, receiptsTracer, processingOptions, consideredTx, ref itemBudget, ref admissionSpec, proofBudget, out bool executed);
                                        if (action == TxAction.Stop)
                                        {
                                            added = false;
                                            break;
                                        }

                                        if (action == TxAction.Add)
                                        {
                                            added = true;
                                            consideredTx.Add(currentTx);
                                            includedTx.Add(currentTx);
                                            includedMempoolTx.Add(currentTx);
                                            blockToProduce.TxByteLength += currentTx.GetLength();
                                        }
                                        else if (!executed)
                                        {
                                            pending[kept] = index;
                                            nonceAtSkip[kept] = nonce;
                                            balanceAtSkip[kept] = balance;
                                            kept++;
                                        }
                                    }

                                    pendingCount = kept;
                                    firstPass = false;
                                }
                            }
                            finally
                            {
                                ArrayPool<ulong>.Shared.Return(nonceAtSkip);
                                ArrayPool<UInt256>.Shared.Return(balanceAtSkip);
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<int>.Shared.Return(pending);
                    }
                }

                if (blockToProduce?.RequiredTransactions is { } required &&
                    (includedTx.Count < required.Length || !includedTx.AsSpan()[..required.Length].SequenceEqual(required)))
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidBlockException(block, "Could not include all required payload transactions in order.");
                }

                if (blockToProduce?.ArrivalWatermark is { } watermark)
                {
                    watermark.Complete(blockToProduce, includedTx.AsSpan(), token.IsCancellationRequested);
                    if (itemBudget.IsFull) watermark.RecordFullAccessList(balManager.GeneratedBlockAccessList);
                }
                if (blockToProduce?.PayloadRound is not null && receiptsTracer.OtherTracer is PayloadImprovementTracer improvement &&
                    !improvement.Improves(block.GasUsed))
                {
                    improvement.Discarded = true;
                    if (!token.IsCancellationRequested) improvement.DiscardedWatermark = blockToProduce.ArrivalWatermark;
                    return [];
                }

                if (blockToProduce?.PayloadRound is not null)
                {
                    blockToProduce.CommittedTransactions = new PayloadTransactions(includedTx.AsSpan(), encodingSession is null ? [] : encodingSession.Entries)
                    {
                        Withdrawals = blockToProduce.PreparedWithdrawalsRoot
                    };
                    block.Header.TxRoot = blockToProduce.CommittedTransactions.Root;
                }
                else
                {
                    block.Header.TxRoot = TxTrie.CalculateRoot(includedTx.AsSpan());
                }
                if (blockToProduce is not null)
                {
                    blockToProduce.SetTransactions(includedMempoolTx.ToArray(), includedTx.ToArray());
                }
                return receiptsTracer.TxReceipts.ToArray();
            }

            private BlockBuildingSession GetSession(object identity, CancellationToken round)
            {
                if (_sessions.TryGetValue(identity, out BlockBuildingSession? existing)) return existing;

                BlockBuildingSession session = new();
                _sessions.Add(identity, session);
                // A sealed block can outlive getPayload. Release its checkpoints on cancellation; a build
                // still unwinding has its own reference and is the only thread accessing the entries.
                round.UnsafeRegister(static state =>
                {
                    (ConditionalWeakTable<object, BlockBuildingSession> sessions, object key) = ((ConditionalWeakTable<object, BlockBuildingSession>, object))state!;
                    sessions.Remove(key);
                }, (_sessions, identity));
                return session;
            }

            internal BlockBuildingSession? OpenSession(BlockToProduce? block, IBlockTracer tracer)
            {
                if (block?.PayloadRound is not { } identity || tracer is not PayloadImprovementTracer ||
                    block.TransactionsExemptFromByteLimit is not null || txPicker is not BlockProductionTransactionPicker { CanReuseAdmission: true } ||
                    stateProvider is not WorldState || _spec is not { IsEip658Enabled: true } || _transactionProcessed is not null ||
                    (balManager.Enabled && balManager is not BlockAccessListManager { ParallelExecutionEnabled: false }))
                    return null;
                BlockBuildingSession session = GetSession(identity, identity.Token);
                session.Begin(block.Header, _spec);
                return session;
            }

            /// <summary>
            /// EIP-7928: the items transactions may add to the block access list, so that the end-of-block steps still fit
            /// under <c>block_gas_limit / ITEM_COST</c>. Disabled when no block access list is built.
            /// </summary>
            private BlockAccessListItemBudget CreateItemBudget(Block block)
            {
                if (!balManager.Enabled || _spec is null) return default;

                if (block.Header.ParentHash != _learnedItemReserveParent)
                {
                    _learnedItemReserveParent = block.Header.ParentHash;
                    _learnedItemReserve = 0;
                }

                GeneratedBlockAccessList blockAccessList = balManager.GeneratedBlockAccessList;
                long limit = (long)(block.Header.GasLimit / Eip7928Constants.ItemCost);
                long reserve = BlockAccessListItemReserve.Calculate(block, _spec, stateProvider, blockAccessList)
                    + _learnedItemReserve;
                // Only the pre-execution system calls are merged at this point, so the count is cheap.
                return new BlockAccessListItemBudget(limit - reserve - blockAccessList.ItemCount);
            }

            /// <summary>Whether <paramref name="tx"/>'s segregated proofs still fit the block's dependency proof.</summary>
            private static bool FitsDependencyProof(FrameTxDependencyProof.Budget? proofBudget, Transaction tx, out int addedLength) =>
                FitsDependencyProof(proofBudget, tx, out addedLength, out _);

            private static bool FitsDependencyProof(FrameTxDependencyProof.Budget? proofBudget, Transaction tx, out int addedLength, out string? error)
            {
                addedLength = 0;
                error = null;
                return proofBudget is null || !tx.SupportsFrames || proofBudget.TryFit(tx, out addedLength, out error);
            }

            private TxAction ProcessTransaction(
                Block block,
                Transaction currentTx,
                int index,
                BlockReceiptsTracer receiptsTracer,
                ProcessingOptions processingOptions,
                HashSet<Transaction> transactionsInBlock,
                ref BlockAccessListItemBudget itemBudget,
                ref IReleaseSpec? admissionSpec,
                FrameTxDependencyProof.Budget? proofBudget,
                out bool executed,
                BlockBuildingSession? session = null)
            {
                // The standard picker admitted this exact prefix with the same header and byte limit.
                // A failed finalization can increase the BAL reserve between attempts.
                if (session?.Match(index, currentTx) is { } entry &&
                    FitsDependencyProof(proofBudget, currentTx, out int reusedProofLength) &&
                    (!itemBudget.Enabled || itemBudget.TryConsume(entry.BalItems)))
                {
                    executed = true;
                    entry.Changes.Apply((WorldState)stateProvider);
                    currentTx.BlockGasUsed = entry.ExecutionGas - receiptsTracer.CumulativeExecutionGasUsed;
                    receiptsTracer.AppendExecutedReceipt(entry.Receipt, entry.ExecutionGas, entry.StateGas);
                    ((FeesTracer)receiptsTracer.OtherTracer).RestoreFees(entry.Fees, entry.BurntFees);
                    currentTx.SpentGas = entry.Receipt.GasUsed;
                    if (entry.Bal is { } slice) ((BlockAccessListManager)balManager).ApplyProductionSlice(slice);
                    ((BlockToProduce)block).ReusedReceiptCount++;
                    proofBudget?.Include(reusedProofLength);
                    return TxAction.Add;
                }

                int capacity = session?.RemainingCapacity(index) ?? 0;
                // Include reads performed by admission in the replayable state journal.
                Snapshot beforeAdmission = capacity > 0 ? stateProvider.TakeSnapshot() : Snapshot.Empty;
                executed = false;
                AddingTxEventArgs? args = txPicker is BlockProductionTransactionPicker picker && picker.GetType() == typeof(BlockProductionTransactionPicker)
                    ? picker.CheckTransaction(block, currentTx, transactionsInBlock, stateProvider,
                        receiptsTracer.CumulativeExecutionGasUsed, receiptsTracer.BlockStateGasUsed, admissionSpec ??= picker.GetAdmissionSpec(block.Header),
                        requireArgs: false, explainRejection: _logger.IsDebug)
                    : txPicker.CanAddTransaction(block, currentTx, transactionsInBlock, stateProvider,
                        receiptsTracer.CumulativeExecutionGasUsed, receiptsTracer.BlockStateGasUsed);

                int addedProofLength = 0;
                if (args is not { Action: not TxAction.Add } && !FitsDependencyProof(proofBudget, currentTx, out addedProofLength, out string? proofError))
                {
                    args = (args ?? new AddingTxEventArgs(index, currentTx, block, transactionsInBlock)).Set(TxAction.Skip, proofError!);
                }

                if (args is { Action: not TxAction.Add })
                {
                    if (_logger.IsDebug) DebugSkipReason(currentTx, args.Reason);
                }
                else
                {
                    executed = true;
                    ITransactionProcessorAdapter processor = balManager.Enabled ? balManager.GetTxProcessor() : transactionProcessor;
                    Snapshot snapshot = capacity > 0 ? beforeAdmission : itemBudget.Enabled ? stateProvider.TakeSnapshot() : Snapshot.Empty;
                    int receiptsSnapshot = receiptsTracer.TakeSnapshot();
                    TransactionResult result = processor.ProcessTransaction(currentTx, receiptsTracer, processingOptions, stateProvider);

                    int balItems = 0;
                    // Subscribers observe the block accumulator before this transaction is merged.
                    BlockAccessListManager? merged = itemBudget.Enabled && _transactionProcessed is null &&
                        processingOptions.ContainsFlag(ProcessingOptions.ProducingBlock) && balManager is BlockAccessListManager { ParallelExecutionEnabled: false } sequential
                        ? sequential : null;
                    if (result && itemBudget.Enabled && !itemBudget.TryConsumePending(balManager, merged, out balItems))
                    {
                        // Leave the executed transaction out: undo its state, its slice and its receipt.
                        stateProvider.Restore(snapshot);
                        balManager.Rollback();
                        receiptsTracer.DiscardLastTx();
                        const string reason = "Block access list item limit reached";
                        args?.Set(TxAction.Skip, reason);
                        if (_logger.IsDebug) DebugSkipReason(currentTx, reason);
                        return TxAction.Skip;
                    }
                    else if (result)
                    {
                        proofBudget?.Include(addedProofLength);
                        _transactionProcessed?.Invoke(this,
                            new TxProcessedEventArgs(index, currentTx, block.Header, receiptsTracer.TxReceipts[index]));
                        WorldState.TransactionChanges? changes = null;
                        BlockAccessListAtIndex? slice = null;
                        int retainedItems = 0;
                        if (capacity > balItems && currentTx.Hash is not null && currentTx.SenderAddress is not null)
                        {
                            BlockAccessListManager? manager = balManager.Enabled ? (BlockAccessListManager)balManager : null;
                            retainedItems = manager?.CountRetainedProductionItems(capacity) ?? 0;
                            if (retainedItems <= capacity)
                            {
                                changes = ((WorldState)stateProvider).CaptureTransactionChanges(snapshot, capacity - Math.Max(balItems, retainedItems));
                                if (changes is not null) slice = manager?.RetainProductionSlice(merged: merged is not null);
                            }
                        }
                        if (slice is null)
                        {
                            if (merged is null) balManager.NextTransaction();
                            else merged.AdvanceMergedProductionSlice();
                        }
                        if (changes is not null)
                        {
                            FeesTracer feesTracer = (FeesTracer)receiptsTracer.OtherTracer;
                            session!.Add(currentTx, changes, slice, balItems, retainedItems, receiptsTracer.LastReceipt, receiptsTracer.CumulativeExecutionGasUsed,
                                receiptsTracer.BlockStateGasUsed, feesTracer.Fees, feesTracer.BurntFees);
                        }
                    }
                    else
                    {
                        // Drop any receipt/header gas the failed tx left behind. The processor's own running block
                        // gas is not reset here, but the next receipt rewrites the header's gas used from receipts kept.
                        receiptsTracer.Restore(receiptsSnapshot);
                        balManager.Rollback();
                        args?.Set(TxAction.Skip, result.ErrorDescription!);
                        EvictUnpaidFrameTx(currentTx, result);
                        return TxAction.Skip;
                    }
                }

                return args?.Action ?? TxAction.Add;

                [MethodImpl(MethodImplOptions.NoInlining)]
                void DebugSkipReason(Transaction currentTx, string reason)
                    => _logger.Debug($"Skipping transaction {currentTx.ToShortString()} because: {reason}.");
            }

            /// <summary>Block access list items left for transactions; a disabled budget admits everything.</summary>
            private struct BlockAccessListItemBudget(long remaining)
            {
                public readonly bool Enabled = true;
                private long _remaining = remaining;
                public readonly bool IsFull => Enabled && _remaining <= 0;

                public bool TryConsumePending(IBlockAccessListManager manager, BlockAccessListManager? merge, out int items)
                {
                    if (merge is null)
                    {
                        items = manager.CountPendingTransactionItems();
                        return TryConsume(items);
                    }
                    if (!merge.TryMergeProductionSlice(_remaining, out items)) return false;
                    _remaining -= items;
                    return true;
                }

                public bool TryConsume(int items)
                {
                    if (items > _remaining) return false;
                    _remaining -= items;
                    return true;
                }
            }

            /// <summary>Evicts a frame transaction whose frames approved no payment; nothing else evicts it, so every
            /// later block would re-burn its validation prefix for nothing.</summary>
            /// <remarks>Only <see cref="TransactionResult.ErrorType.MalformedTransaction"/> qualifies. Some of those
            /// reasons turn on head state (an out-of-range recent-root reference, a SENDER frame reached before an
            /// approval) and could become valid on a later head, so eviction here is a drop, not a permanent verdict:
            /// the sender must resubmit if the transaction becomes valid again.</remarks>
            private void EvictUnpaidFrameTx(Transaction tx, in TransactionResult result)
            {
                if (!tx.SupportsFrames || result.Error != TransactionResult.ErrorType.MalformedTransaction) return;

                if (txPool.EvictTransaction(tx) && _logger.IsDebug)
                    _logger.Debug($"Evicted frame transaction {tx.ToShortString()} from the pool: {result.ErrorDescription}.");
            }
        }
    }
}
