// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Config;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.State;
using Nethermind.TxPool;

namespace Nethermind.Consensus.Processing
{
    public partial class BlockProcessor
    {
        public class BlockProductionTransactionPicker(
            ISpecProvider specProvider,
            long maxTxLengthKilobytes = BlocksConfig.DefaultMaxTxKilobytes,
            bool ignoreEip3607 = false)
            : IBlockProductionTransactionPicker
        {
            private readonly long _maxTxLengthBytes = maxTxLengthKilobytes.KiB;

            protected readonly ISpecProvider _specProvider = specProvider;

            public event EventHandler<AddingTxEventArgs>? AddingTransaction;

            internal bool CanReuseAdmission => GetType() == typeof(BlockProductionTransactionPicker) && AddingTransaction is null;

            protected void OnAddingTransaction(AddingTxEventArgs e) => AddingTransaction?.Invoke(this, e);

            internal IReleaseSpec GetAdmissionSpec(BlockHeader header) => _specProvider.GetSpec(header);

            public virtual AddingTxEventArgs CanAddTransaction(
                Block block,
                Transaction currentTx,
                IReadOnlySet<Transaction> transactionsInBlock,
                IReadOnlyStateProvider stateProvider,
                ulong cumulativeBlockExecutionGas,
                ulong cumulativeBlockStateGas) => CheckTransaction(block, currentTx, transactionsInBlock, stateProvider,
                    cumulativeBlockExecutionGas, cumulativeBlockStateGas, null, true, true)!;

            internal AddingTxEventArgs? CheckTransaction(Block block, Transaction currentTx, IReadOnlySet<Transaction> transactionsInBlock,
                IReadOnlyStateProvider stateProvider, ulong cumulativeBlockExecutionGas, ulong cumulativeBlockStateGas,
                IReleaseSpec? blockSpec, bool requireArgs, bool explainRejection)
            {
                ulong gasRemaining = block.Header.GasLimit.SaturatingSub(cumulativeBlockExecutionGas);
                IReleaseSpec spec = blockSpec ?? GetAdmissionSpec(block.Header);

                // No more gas available in block for any transactions, the only case we have to really stop. EIP-2780
                // lowers the base cost and an EIP-8141 frame transaction reserves from its own lower intrinsic cost.
                if (GasCostOf.Transaction > gasRemaining
                    && (!spec.IsEip2780Enabled || GasCostOf.TransactionEip2780 > gasRemaining)
                    && (!spec.IsEip8141Enabled || (ulong)Eip8141Constants.IntrinsicGasCost > gasRemaining))
                {
                    return NewArgs(block, currentTx, transactionsInBlock).Set(TxAction.Stop, "Block full");
                }

                if (block is BlockToProduce blockToProduce
                    && blockToProduce.TxByteLength + currentTx.GetLength() > _maxTxLengthBytes
                    && blockToProduce.TransactionsExemptFromByteLimit?.Contains(currentTx) != true)
                {
                    return NewArgs(block, currentTx, transactionsInBlock).Set(
                        // If smallest tx is too large, stop picking
                        currentTx.GasLimit == GasCostOf.Transaction ? TxAction.Stop : TxAction.Skip,
                        "Too large for CL");
                }

                if (currentTx.SenderAddress is null)
                {
                    return NewArgs(block, currentTx, transactionsInBlock).Set(TxAction.Skip, "Null sender");
                }

                if (transactionsInBlock.Contains(currentTx))
                {
                    return NewArgs(block, currentTx, transactionsInBlock).Set(TxAction.Skip, "Transaction already in block");
                }

                ulong stateGasRemaining = block.Header.GasLimit.SaturatingSub(cumulativeBlockStateGas);
                if (!Eip8037BlockGasInclusionCheck.TryGetBlockGasReservations(currentTx, spec, out ulong executionReservation, out ulong stateReservation))
                {
                    return NewArgs(block, currentTx, transactionsInBlock).Set(TxAction.Skip, "Cannot calculate frame transaction gas reservations");
                }

                if (executionReservation > gasRemaining)
                {
                    return new DeferredSkipArgs(block, currentTx, transactionsInBlock, DeferredSkipReason.ExecutionGas, executionReservation, gasRemaining);
                }

                if (stateReservation > stateGasRemaining)
                {
                    return new DeferredSkipArgs(block, currentTx, transactionsInBlock, DeferredSkipReason.StateGas, stateReservation, stateGasRemaining);
                }

                if (currentTx.IsAboveInitCode(spec))
                {
                    return NewArgs(block, currentTx, transactionsInBlock).Set(TxAction.Skip, TransactionResult.TransactionSizeOverMaxInitCodeSize.ErrorDescription);
                }

                // EIP-8141 exempts frame transactions from EIP-3607 ("Do not apply the restriction put
                // in place by EIP-3607 to frame transactions"), so the pool admits one from a contract
                // sender; without the same exemption here it could never be built into a block.
                Account? sender = !currentTx.SupportsFrames && stateProvider is WorldState worldState
                    ? worldState.GetAccount(currentTx.SenderAddress)
                    : null;
                if (!ignoreEip3607 && !currentTx.SupportsFrames && ((sender is null
                        ? stateProvider.IsInvalidContractSender(spec, currentTx.SenderAddress)
                        : spec.IsEip3607Enabled && sender.HasCode && (!spec.IsEip7702Enabled || !stateProvider.IsDelegatedCode(currentTx.SenderAddress)))
                    || (spec.IsEip7851Enabled && Eip7702Constants.IsEcdsaDisabledDelegation(stateProvider.GetCode(currentTx.SenderAddress).Span))))
                {
                    return NewArgs(block, currentTx, transactionsInBlock).Set(TxAction.Skip, $"Sender is contract");
                }

                // EIP-8250 moves a keyed transaction's replay protection to NONCE_MANAGER; both arms read the state
                // built up so far, so either also skips a candidate whose domain an earlier one in this block consumed.
                if (KeyedNonceManager.UsesKeyedNonce(currentTx))
                {
                    if (!KeyedNonceManager.IsNonceSetValid(stateProvider, currentTx.SenderAddress, currentTx.NonceKeys!, currentTx.Nonce))
                    {
                        return NewArgs(block, currentTx, transactionsInBlock).Set(TxAction.Skip, KeyedNonceSkipReason(stateProvider, currentTx));
                    }
                }
                else
                {
                    ulong expectedNonce = sender?.Nonce ?? stateProvider.GetNonce(currentTx.SenderAddress);
                    if (expectedNonce != currentTx.Nonce)
                    {
                        return new DeferredSkipArgs(block, currentTx, transactionsInBlock, DeferredSkipReason.Nonce, expectedNonce);
                    }
                }

                // A frame transaction's fees are paid by the frame that approves payment, which need not
                // be the sender, so a sender-balance gate here would skip transactions that do pay.
                if (!currentTx.SupportsFrames)
                {
                    UInt256 balance = sender?.Balance ?? stateProvider.GetBalance(currentTx.SenderAddress);
                    if (!HasEnoughFunds(currentTx, balance, block, spec, explainRejection, out string? reason))
                    {
                        return NewArgs(block, currentTx, transactionsInBlock).Set(TxAction.Skip, reason!);
                    }
                }

                EventHandler<AddingTxEventArgs>? addingTransaction = AddingTransaction;
                if (!requireArgs && addingTransaction is null) return null;

                AddingTxEventArgs args = NewArgs(block, currentTx, transactionsInBlock);
                addingTransaction?.Invoke(this, args);
                return args;
            }

            private static AddingTxEventArgs NewArgs(Block block, Transaction currentTx, IReadOnlySet<Transaction> transactionsInBlock) =>
                new(transactionsInBlock.Count, currentTx, block, transactionsInBlock);

            /// <summary>Explains a keyed-nonce skip by naming the first key whose sequence disagrees with the candidate's.</summary>
            /// <remarks>Cold path only, reached once the candidate is already being skipped. Any single key of the set can be
            /// the one an earlier transaction in this block consumed, so a set-wide value would name a key that is current.</remarks>
            private static string KeyedNonceSkipReason(IReadOnlyStateProvider stateProvider, Transaction currentTx)
            {
                UInt256[] nonceKeys = currentTx.NonceKeys!;
                if (!KeyedNonceManager.AreNonceKeysWellFormed(nonceKeys))
                {
                    return "Invalid nonce sequence - malformed key set";
                }

                ulong expected = currentTx.Nonce == Eip8250Constants.MaxNonceSeq ? 0 : currentTx.Nonce;
                foreach (ref readonly UInt256 nonceKey in nonceKeys.AsSpan())
                {
                    ulong current = KeyedNonceManager.CurrentNonceSeq(stateProvider, currentTx.SenderAddress!, in nonceKey);
                    if (current != expected)
                    {
                        return $"Invalid nonce sequence - key {nonceKey} expected {current}";
                    }
                }

                return "Invalid nonce sequence";
            }

            private static bool HasEnoughFunds(Transaction transaction, in UInt256 senderBalance, Block block, IReleaseSpec releaseSpec, bool explainRejection, out string? reason)
            {
                reason = null;
                bool eip1559Enabled = releaseSpec.IsEip1559Enabled;
                UInt256 transactionPotentialCost = transaction.CalculateTransactionPotentialCost(eip1559Enabled, block.BaseFeePerGas);

                if (senderBalance < transactionPotentialCost)
                {
                    reason = explainRejection ? $"Transaction cost ({transactionPotentialCost}) is higher than sender balance ({senderBalance})" : string.Empty;
                    return false;
                }

                if (!transaction.IsServiceTransaction && eip1559Enabled)
                {
                    UInt256 maxFee = (UInt256)transaction.GasLimit * transaction.MaxFeePerGas + transaction.Value;

                    if (senderBalance < maxFee)
                    {
                        reason = explainRejection ? $"{maxFee} is higher than sender balance ({senderBalance}), MaxFeePerGas: ({transaction.MaxFeePerGas}), GasLimit {transaction.GasLimit}" : string.Empty;
                        return false;
                    }

                    if (transaction.CarriesBlobs && (
                        !BlobGasCalculator.TryCalculateBlobBaseFee(block.Header, transaction, releaseSpec.BlobBaseFeeUpdateFraction, out UInt256 blobBaseFee) ||
                        senderBalance < (maxFee += blobBaseFee)))
                    {
                        reason = explainRejection ? $"{maxFee} is higher than sender balance ({senderBalance}), MaxFeePerGas: ({transaction.MaxFeePerGas}), GasLimit {transaction.GasLimit}, BlobBaseFee: {blobBaseFee}" : string.Empty;
                        return false;
                    }
                }
                return true;
            }

            /// <summary>The skip reasons built from numbers. The executor reads a reason only at debug level, so these
            /// are formatted when <see cref="AddingTxEventArgs.Reason"/> is first read, not when the candidate is skipped.</summary>
            private enum DeferredSkipReason
            {
                ExecutionGas,
                StateGas,
                Nonce
            }

            /// <summary>Args of one skipped candidate, holding the numbers its reason is formatted from.</summary>
            private sealed class DeferredSkipArgs : AddingTxEventArgs
            {
                private readonly DeferredSkipReason _kind;
                private readonly ulong _first;
                private readonly ulong _second;

                public DeferredSkipArgs(Block block, Transaction currentTx, IReadOnlySet<Transaction> transactionsInBlock, DeferredSkipReason kind, ulong first, ulong second = 0)
                    : base(transactionsInBlock.Count, currentTx, block, transactionsInBlock)
                {
                    _kind = kind;
                    _first = first;
                    _second = second;
                    SetDeferred(TxAction.Skip);
                }

                private protected override string FormatDeferredReason() => _kind switch
                {
                    DeferredSkipReason.ExecutionGas => $"Not enough execution gas in block, gas limit {_first} > {_second}",
                    DeferredSkipReason.StateGas => $"Not enough state gas in block, gas limit {_first} > {_second}",
                    DeferredSkipReason.Nonce => $"Invalid nonce - expected {_first}",
                    _ => throw new ArgumentOutOfRangeException(nameof(_kind), _kind, null)
                };
            }
        }

        public enum TxAction
        {
            Add,
            Skip,
            Stop
        }
    }
}
