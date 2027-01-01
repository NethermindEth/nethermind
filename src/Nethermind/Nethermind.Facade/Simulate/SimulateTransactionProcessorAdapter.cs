// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Int256;

namespace Nethermind.Facade.Simulate;

/// <remarks>
/// Stateful and single-threaded: it advances a per-block <c>_currentTxIndex</c> and mutates the shared
/// <see cref="SimulateRequestState"/> gas counters without synchronization. It must therefore only ever
/// drive one transaction stream at a time, in order — i.e. the sequential block-access-list path. Simulate
/// guarantees this by never attaching a <c>BlockAccessList</c> to its synthesised blocks, which keeps
/// <c>BlockAccessListManager.ParallelExecutionEnabled</c> false. Do not register it on a parallel pool.
/// </remarks>
public class SimulateTransactionProcessorAdapter(ITransactionProcessor transactionProcessor, SimulateRequestState simulateRequestState, IWorldState worldState) : ITransactionProcessorAdapter
{
    private int _currentTxIndex = 0;
    private BlockHeader? _header;
    private IReleaseSpec? _spec;
    private ulong _txGasLimitCap = ulong.MaxValue;
    public TransactionResult Execute(Transaction transaction, ITxTracer txTracer)
    {
        // The non-BAL / validation:false paths never run the block executor's pre-check, so resolve the gas
        // here; on the BAL path this repeats it with the same budget, leaving the accepted limit unchanged.
        PrepareForInclusionCheck(transaction, simulateRequestState.BlockStateGasLeft);
        TransactionWithSourceDetails call = simulateRequestState.Calls[_currentTxIndex];
        if (!call.HadNonceInRequest && !transaction.SupportsFrames)
            transaction.Nonce = worldState.GetNonce(transaction.SenderAddress ?? Address.Zero);

        // As in geth, a priority fee above the fee cap fails the call when it runs, after its block gas and nonce checks.
        // The nonce is checked here only because the call fails either way; other calls keep the processor's nonce rules.
        if (call.TipAboveFeeCap is { } fees)
        {
            TransactionResult rejection = TransactionResult.Ok;
            // A keyed nonce (EIP-8250) is not the account nonce.
            if (!KeyedNonceManager.UsesKeyedNonce(transaction))
            {
                ulong stateNonce = call.HadNonceInRequest ? worldState.GetNonce(transaction.SenderAddress!) : transaction.Nonce;
                if (simulateRequestState.Validate && transaction.Nonce != stateNonce) rejection = TransactionResult.NonceMismatch(transaction, stateNonce);
                else if (stateNonce == ulong.MaxValue) rejection = TransactionResult.NonceOverflow;
            }

            if (rejection)
            {
                rejection = TransactionResult.ErrorType.TipAboveFeeCap.WithDetail(
                    RpcTransactionErrors.MaxFeePerGasSmallerThanMaxPriorityFeePerGas(fees.FeeCap, fees.PriorityFee));
            }

            throw new InvalidTransactionException(_header!, rejection.ErrorDescription, rejection);
        }

        transaction.Hash = transaction.CalculateHash();

        // The state budget only depletes while a BlockReceiptsTracer publishes the cumulative state gas;
        // without one the fix for #12692 silently reverts, so pin the premise rather than only tolerate it.
        BlockReceiptsTracer? receiptsTracer = txTracer.GetTracer<BlockReceiptsTracer>();
        Debug.Assert(receiptsTracer is not null, $"Simulate must be traced through a {nameof(BlockReceiptsTracer)}.");
        ulong cumulativeStateGasBefore = receiptsTracer?.BlockStateGasUsed ?? 0;
        ExecutionOptions mode = simulateRequestState.Validate ? ExecutionOptions.Commit : ExecutionOptions.SkipValidationAndCommit;
        // execution-apis: without validation, BLOBBASEFEE still reads the block's fee, but a call with no blob fee cap pays none.
        UInt256? blockBlobBaseFeeOverride = simulateRequestState.BlobBaseFeeOverride;
        if (!simulateRequestState.Validate)
        {
            simulateRequestState.BlobBaseFeeOverride = BlockchainBridge.GetBlobBaseFeeOverride(transaction, blockBlobBaseFeeOverride);
        }

        TransactionResult result;
        try
        {
            result = transactionProcessor.Process(transaction, txTracer, mode | ExecutionOptions.SkipRollupFees);
        }
        finally
        {
            simulateRequestState.BlobBaseFeeOverride = blockBlobBaseFeeOverride;
        }

        if (result.Error == TransactionResult.ErrorType.GasLimitBelowIntrinsicGas)
        {
            // Like geth's applyMessageWithEVM, whose wrapped error eth_simulateV1 returns as is.
            result = TransactionResult.WithDetail(result.Error, $"err: {result.ErrorDescription} (supplied gas {transaction.GasLimit})");
        }

        ulong blockGasUsed = transaction.BlockGasUsed;
        ulong blockStateGasUsed = receiptsTracer?.BlockStateGasUsed.SaturatingSub(cumulativeStateGasBefore) ?? 0;
        // execution-apis: the request-wide cap depletes by the call's receipt gas; the block budgets track one EIP-8037 dimension each.
        simulateRequestState.TotalGasLeft = simulateRequestState.TotalGasLeft.SaturatingSub(transaction.SpentGas);
        simulateRequestState.BlockGasLeft = simulateRequestState.BlockGasLeft.SaturatingSub(blockGasUsed);
        // The BAL inclusion check refreshes this from receipt totals when it runs; otherwise — non-BAL specs,
        // ForceSequentialBlockAccessList, block production, Validation:false — this running value is authoritative.
        simulateRequestState.BlockStateGasLeft = simulateRequestState.BlockStateGasLeft.SaturatingSub(blockStateGasUsed);

        _currentTxIndex++;
        return result;
    }

    public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
    {
        _currentTxIndex = 0;
        _header = blockExecutionContext.Header;
        _spec = blockExecutionContext.Spec;
        // EIP-7825 caps the whole gas limit until EIP-8037; with validation a call above the cap fits no block.
        _txGasLimitCap = simulateRequestState.Validate && !_spec.IsEip8037Enabled ? _spec.GetTxGasLimitCap() : ulong.MaxValue;
        transactionProcessor.SetBlockExecutionContext(in blockExecutionContext);
    }

    /// <inheritdoc/>
    public void PrepareForInclusionCheck(Transaction transaction, ulong stateGasAvailable)
    {
        simulateRequestState.BlockStateGasLeft = stateGasAvailable;

        // Earlier calls may have advanced the nonce. EIP-8250 needs its encoded size for the inclusion check.
        TransactionWithSourceDetails call = simulateRequestState.Calls[_currentTxIndex];
        if (transaction.SupportsFrames && !call.HadNonceInRequest && _spec is { } spec
            && FrameTransactionForRpc.ResolveCallNonce(transaction, worldState, spec, call.FrameRequest) is { } feeError)
            throw new ArgumentException(feeError);

        // The per-dimension budgets shrink as the block is processed.
        ulong blockGasAvailable = GetBlockGasAvailable(stateGasAvailable);
        if (!call.HadGasLimitInRequest)
        {
            transaction.GasLimit = Math.Min(Math.Min(blockGasAvailable, _txGasLimitCap), simulateRequestState.TotalGasLeft);
        }
        else if (call.GasLimitToFitBlock > _txGasLimitCap)
        {
            TransactionResult result = TransactionResult.ErrorType.GasLimitExceedsCap.WithDetail(
                TxErrorMessages.TxGasLimitCapExceeded(call.GasLimitToFitBlock.Value, _txGasLimitCap));
            throw new InvalidTransactionException(_header!, result.ErrorDescription, result);
        }
        else if (call.GasLimitToFitBlock is { } requestedGas
            && !FitsBlock(transaction, requestedGas, blockGasAvailable, stateGasAvailable, out ulong remaining, out ulong required))
        {
            TransactionResult result = TransactionResult.ErrorType.BlockGasLimitExceeded.WithDetail(
                $"block gas limit reached: remaining: {remaining}, required: {required}");
            throw new InvalidTransactionException(_header!, result.ErrorDescription, result);
        }

        if (simulateRequestState.TotalGasLeft < transaction.GasLimit)
        {
            transaction.GasLimit = simulateRequestState.TotalGasLeft;
        }
    }

    /// <summary>The largest gas limit the block can still include.</summary>
    /// <remarks>
    /// EIP-8037 inclusion requires tx.gas &lt;= remaining state budget whatever state gas the tx uses, and reserves at most
    /// TX_MAX_GAS_LIMIT of execution gas, so with validation the execution budget stops binding once it holds a full cap.
    /// Without validation the execution gas is not capped, so the whole gas limit must fit the execution budget too.
    /// </remarks>
    private ulong GetBlockGasAvailable(ulong stateGasAvailable)
    {
        ulong executionGasAvailable = simulateRequestState.BlockGasLeft;
        return _spec?.IsEip8037Enabled == true && simulateRequestState.Validate && executionGasAvailable >= Eip7825Constants.DefaultTxGasLimitCap
            ? stateGasAvailable
            : Math.Min(executionGasAvailable, stateGasAvailable);
    }

    /// <remarks>
    /// EIP-8141: a frame transaction reserves block gas per dimension from its frames, not from its summed gas limit,
    /// so <paramref name="remaining"/> and <paramref name="required"/> report the dimension that does not fit.
    /// </remarks>
    private bool FitsBlock(Transaction transaction, ulong requestedGas, ulong blockGasAvailable, ulong stateGasAvailable, out ulong remaining, out ulong required)
    {
        (remaining, required) = (blockGasAvailable, requestedGas);
        if (!transaction.SupportsFrames) return required <= remaining;
        // A malformed frame transaction is left to the processor, which reports its actual error.
        if (!Eip8037BlockGasInclusionCheck.TryGetBlockGasReservations(transaction, _spec!, out ulong executionReservation, out ulong stateReservation)) return true;

        (remaining, required) = executionReservation > simulateRequestState.BlockGasLeft
            ? (simulateRequestState.BlockGasLeft, executionReservation)
            : (stateGasAvailable, stateReservation);
        return required <= remaining;
    }
}
