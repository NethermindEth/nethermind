// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm.GasPolicy;
using Nethermind.Logging;

namespace Nethermind.TxPool.Filters
{
    /// <summary>
    /// Filters out malformed transactions and resolves the sender for subsequent state-dependent filters.
    /// </summary>
    internal sealed class MalformedTxFilter(
        ITxValidator txValidator,
        ITxValidator specChangeTxValidator,
        IEthereumEcdsa ecdsa,
        ILogger logger)
        : IIncomingTxFilter
    {
        // Plugins may supply only ITxValidator, in which case they require the full validation pass.
        private readonly ISpecChangeTxValidator? _incrementalSpecChangeTxValidator =
            specChangeTxValidator as ISpecChangeTxValidator;

        public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
        {
            IReleaseSpec spec = state.HeadSpec;
            TxValidationOptions validationOptions = TxValidationOptions.SkipBlobProofs | TxValidationOptions.SkipIntrinsicGasMemo;
            if ((txHandlingOptions & TxHandlingOptions.PersistentBroadcast) == 0)
            {
                validationOptions |= TxValidationOptions.SkipErrorDetails;
            }
            ValidationResult result = Validate(tx.Transaction, spec);
            bool retryAfterSenderRecovery = !result
                && spec.IsEip2780Enabled
                && tx.Transaction.IsMessageCall
                && tx.SenderAddress is null
                && TxErrorMessages.IsIntrinsicGasError(result.Error)
                && CanSenderRecoveryFixIntrinsicGas(tx.Transaction, spec);
            if (!result && !retryAfterSenderRecovery)
            {
                return RejectMalformed(tx.Transaction, result, ref state);
            }

            Metrics.PendingTransactionsWithExpensiveFiltering++;
            if (tx.SenderAddress is null)
            {
                // Where the spec does not validate chain ids, a legacy signature for another chain is accepted, and block
                // processing recovers it over the chain id it carries.
                if (!ecdsa.TryRecoverAddress(tx.Transaction, out Address? senderAddress, !spec.ValidateChainId))
                {
                    Metrics.PendingTransactionsUnresolvableSender++;
                    if (logger.IsTrace) TraceUnresolvableSender(tx.Transaction);
                    return AcceptTxResult.FailedToResolveSender;
                }
                tx.SenderAddress = senderAddress;
            }

            // An unresolved sender is conservatively priced as non-self, so only a rejected
            // intrinsic result can become valid after recovery.
            if (retryAfterSenderRecovery && !(result = Validate(tx.Transaction, spec)))
            {
                return RejectMalformed(tx.Transaction, result, ref state);
            }

            // Sidecar checks run last: the pool forgets a sidecar-only rejection, so hash-covered defects must be reported first.
            ValidationResult sidecarResult = MempoolBlobTxValidator.IsWellFormed(tx.Transaction, state.NetworkWrapper, spec);
            if (!sidecarResult)
            {
                return RejectMalformed(tx.Transaction, sidecarResult, ref state);
            }

            return AcceptTxResult.Accepted;

            ValidationResult Validate(Transaction transaction, IReleaseSpec releaseSpec)
            {
                ValidationResult validationResult = txValidator.IsWellFormed(
                    transaction,
                    releaseSpec,
                    blockGasLimit: 0,
                    validationOptions);
                return validationResult
                    ? _incrementalSpecChangeTxValidator is null
                        ? specChangeTxValidator.IsWellFormed(transaction, releaseSpec, blockGasLimit: 0,
                            validationOptions & ~TxValidationOptions.SkipBlobProofs)
                        // Takes no options: SkipErrorDetails and SkipIntrinsicGasMemo are dropped on this path
                        // rather than widening the interface. Cost only, and SkipIntrinsicGasMemo is moot for a
                        // frame transaction, whose intrinsic-gas validator NonFrameTxValidator short-circuits.
                        : _incrementalSpecChangeTxValidator.IsWellFormedAfterFullValidation(transaction, releaseSpec)
                    : validationResult;
            }
        }

        private static bool CanSenderRecoveryFixIntrinsicGas(Transaction tx, IReleaseSpec spec)
        {
            IntrinsicGas<EthereumGasPolicy> selfTransferGas = EthereumGasPolicy.CalculateIntrinsicGasAsEip2780SelfTransfer(tx, spec);
            if (spec.IsEip8037Enabled && selfTransferGas.ExceedsCap(Eip7825Constants.DefaultTxGasLimitCap, out _, out _))
            {
                return false;
            }

            return tx.GasLimit >= selfTransferGas.MinRequiredGasLimit;
        }

        private AcceptTxResult RejectMalformed(Transaction tx, ValidationResult result, ref TxFilteringState state)
        {
            Metrics.PendingTransactionsMalformed++;
            // It may happen that other nodes send us transactions that were signed for another chain or don't have enough gas.
            if (logger.IsTrace) TraceMalformed(tx, result);
            state.SidecarRejected = TxErrorMessages.IsBlobSidecarError(result.Error);
            AcceptTxResult rejection = TxErrorMessages.IsIntrinsicGasError(result.Error) ? AcceptTxResult.IntrinsicGasTooLow : AcceptTxResult.Invalid;
            return rejection.WithMessage(result.ToString());
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceUnresolvableSender(Transaction tx) =>
            logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, no sender.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceMalformed(Transaction tx, ValidationResult result) =>
            logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, invalid transaction: {result}");
    }
}
