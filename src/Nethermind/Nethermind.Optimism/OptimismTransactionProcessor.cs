// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.Optimism;

public class OptimismTransactionProcessor(
    ITransactionProcessor.IBlobBaseFeeCalculator blobBaseFeeCalculator,
    ISpecProvider specProvider,
    IWorldState worldState,
    IVirtualMachine virtualMachine,
    ILogManager logManager,
    ICostHelper costHelper,
    IOptimismSpecHelper opSpecHelper,
    ICodeInfoRepository? codeInfoRepository
    ) : EthereumTransactionProcessorBase(blobBaseFeeCalculator, specProvider, worldState, virtualMachine, codeInfoRepository, logManager)
{
    private UInt256? _currentTxL1Cost;
    private bool _chargesRollupFees;

    protected override TransactionResult Execute(Transaction tx, ITxTracer tracer, ExecutionOptions opts)
    {
        if (tx.SupportsBlobs)
        {
            // No blob txs in optimism
            return TransactionResult.MalformedTransaction;
        }

        BlockHeader header = VirtualMachine.BlockExecutionContext.Header;
        if (tx.IsDeposit() && tx.IsOPSystemTransaction && opSpecHelper.IsRegolith(header))
        {
            return TransactionResult.WithDetail(TransactionResult.ErrorType.MalformedTransaction, "system deposit not supported after Regolith");
        }

        IReleaseSpec spec = SpecProvider.GetSpec(header);
        _currentTxL1Cost = null;
        // op-geth reserves neither the L1 data fee nor the operator fee when it buys gas for a message built from call
        // arguments; an exempt run here also refunds and pays out neither. The restoring call mode (eth_estimateGas,
        // eth_createAccessList) is exempt as before. The other call routes ask for it with SkipRollupFees, because some
        // of their modes (Trace, Commit) are shared with mined transactions.
        _chargesRollupFees = !opts.HasFlag(ExecutionOptions.CommitAndRestore) && !opts.HasFlag(ExecutionOptions.SkipRollupFees);
        if (tx.IsDeposit())
        {
            WorldState.AddToBalanceAndCreateIfNotExists(tx.SenderAddress!, tx.Mint, spec);
        }

        Snapshot snapshot = WorldState.TakeSnapshot();

        TransactionResult result = base.Execute(tx, tracer, opts);

        if (!result && tx.IsDeposit() && result.Error != TransactionResult.ErrorType.BlockGasLimitExceeded)
        {
            // deposit tx should be included
            WorldState.Restore(snapshot);
            if (!WorldState.AccountExists(tx.SenderAddress!))
            {
                WorldState.CreateAccount(tx.SenderAddress!, 0, 1);
            }
            else
            {
                WorldState.IncrementNonce(tx.SenderAddress!);
            }
            ulong gasUsed = tx.IsOPSystemTransaction ? 0UL : tx.GasLimit;
            header.GasUsed += gasUsed;
            tracer.MarkAsFailed(tx.To!, gasUsed, [], $"failed deposit: {result.ErrorDescription}");
            result = TransactionResult.Ok;
        }

        return result;
    }

    protected override bool UsesSystemTransactionProcessor(Transaction tx) => !tx.IsDeposit() && base.UsesSystemTransactionProcessor(tx);

    protected override TransactionResult ValidateGas(Transaction tx, BlockHeader header, IReleaseSpec spec, in EthereumGasPolicy intrinsicGas, ulong minGasRequired, bool validate) =>
        base.ValidateGas(tx, header, spec, in intrinsicGas, minGasRequired, validate && !(tx.IsDeposit() && tx.IsOPSystemTransaction));

    protected override TransactionResult BuyGas(Transaction tx, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts,
        in UInt256 effectiveGasPrice, out UInt256 premiumPerGas, out UInt256 senderReservedGasPayment, out UInt256 blobBaseFee)
    {
        premiumPerGas = UInt256.Zero;
        senderReservedGasPayment = UInt256.Zero;
        blobBaseFee = UInt256.Zero;

        bool validate = ShouldValidateGas(tx, opts);

        UInt256 senderBalance = WorldState.GetBalance(tx.SenderAddress!);

        if (tx.IsDeposit() && senderBalance < tx.ValueRef)
        {
            return TransactionResult.InsufficientSenderBalance;
        }

        if (!tx.IsDeposit())
        {
            BlockHeader header = VirtualMachine.BlockExecutionContext.Header;
            if (validate && !tx.TryCalculatePremiumPerGas(header.BaseFeePerGas, out premiumPerGas))
            {
                TraceLogInvalidTx(tx, "MINER_PREMIUM_IS_NEGATIVE");
                return TransactionResult.MinerPremiumNegative;
            }

            UInt256 txValue = tx.ValueRef;
            if (UInt256.SubtractUnderflow(in senderBalance, in txValue, out UInt256 balanceLeft))
            {
                TraceLogInvalidTx(tx, $"INSUFFICIENT_SENDER_BALANCE: ({tx.SenderAddress})_BALANCE = {senderBalance}");
                return TransactionResult.InsufficientSenderBalance;
            }

            UInt256 l1Cost = _chargesRollupFees ? (_currentTxL1Cost ??= costHelper.ComputeL1Cost(tx, header, WorldState)) : UInt256.Zero;
            UInt256 maxOperatorCost = _chargesRollupFees ? costHelper.ComputeOperatorCost(tx.GasLimit, header, WorldState) : UInt256.Zero;

            if (UInt256.SubtractUnderflow(balanceLeft, l1Cost + maxOperatorCost, out balanceLeft))
            {
                TraceLogInvalidTx(tx, $"INSUFFICIENT_SENDER_BALANCE: ({tx.SenderAddress})_BALANCE = {senderBalance}");
                return TransactionResult.InsufficientSenderBalance;
            }

            bool overflows = UInt256.MultiplyOverflow((UInt256)tx.GasLimit, tx.MaxFeePerGas, out UInt256 maxGasFee);
            if (spec.IsEip1559Enabled && !tx.IsFree() && (overflows || balanceLeft < maxGasFee))
            {
                TraceLogInvalidTx(tx, $"INSUFFICIENT_MAX_FEE_PER_GAS_FOR_SENDER_BALANCE: ({tx.SenderAddress})_BALANCE = {senderBalance}, MAX_FEE_PER_GAS: {tx.MaxFeePerGas}");
                return TransactionResult.InsufficientMaxFeePerGasForSenderBalance;
            }

            overflows = UInt256.MultiplyOverflow((UInt256)tx.GasLimit, effectiveGasPrice, out senderReservedGasPayment);
            if (overflows || senderReservedGasPayment > balanceLeft)
            {
                TraceLogInvalidTx(tx, $"INSUFFICIENT_SENDER_BALANCE: ({tx.SenderAddress})_BALANCE = {senderBalance}");
                return TransactionResult.InsufficientSenderBalance;
            }

            senderReservedGasPayment += l1Cost + maxOperatorCost; // no overflow here, otherwise previous check would fail
        }

        if (!senderReservedGasPayment.IsZero)
            WorldState.SubtractFromBalance(tx.SenderAddress!, senderReservedGasPayment, spec);

        return TransactionResult.Ok;
    }

    // Deposits skip the EIP-3860 init code size check: https://specs.optimism.io/protocol/deposits.html#execution
    protected override bool IsAboveInitCode(Transaction tx, IReleaseSpec spec) =>
        !tx.IsDeposit() && base.IsAboveInitCode(tx, spec);

    protected override TransactionResult IncrementNonce(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts)
    {
        if (!tx.IsDeposit())
            return base.IncrementNonce(tx, header, spec, tracer, opts);

        WorldState.IncrementNonce(tx.SenderAddress!);
        return TransactionResult.Ok;
    }

    protected override TransactionResult ValidateSender(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts) =>
        tx.IsDeposit() ? TransactionResult.Ok : base.ValidateSender(tx, header, spec, tracer, opts);

    protected override void PayFees(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer,
        in TransactionSubstate substate, ulong spentGas, in UInt256 premiumPerGas, in UInt256 effectiveGasPrice, in UInt256 blobGasFee, int statusCode)
    {
        if (!tx.IsDeposit())
        {
            // Skip coinbase payments for deposit tx in Regolith
            base.PayFees(tx, header, spec, tracer, substate, spentGas, premiumPerGas, in effectiveGasPrice, blobGasFee, statusCode);

            if (!_chargesRollupFees)
                return;

            if (opSpecHelper.IsBedrock(header))
            {
                UInt256 l1Cost = _currentTxL1Cost ??= costHelper.ComputeL1Cost(tx, header, WorldState);
                WorldState.AddToBalanceAndCreateIfNotExists(opSpecHelper.L1FeeReceiver!, l1Cost, spec);
            }

            if (opSpecHelper.IsIsthmus(header))
            {
                UInt256 operatorCostMax = costHelper.ComputeOperatorCost(tx.GasLimit, header, WorldState);
                UInt256 operatorCostUsed = costHelper.ComputeOperatorCost(spentGas, header, WorldState);

                if (operatorCostMax > operatorCostUsed)
                {
                    // Refund the rest
                    WorldState.AddToBalance(tx.SenderAddress!, operatorCostMax - operatorCostUsed, spec);
                }

                // Transfer to fee recipient
                WorldState.AddToBalance(PreDeploys.OperatorFeeRecipient, operatorCostUsed, spec);
            }
        }
    }

    protected override RefundResult Refund(Transaction tx, BlockHeader header, IReleaseSpec spec, ExecutionOptions opts,
        in TransactionSubstate substate, in EthereumGasPolicy unspentGas, in UInt256 gasPrice, ulong codeInsertRefunds, in EthereumGasPolicy floorGas, in EthereumGasPolicy intrinsicGasStandard, long postIntrinsicStateReservoir, bool createdTargetAlive = false)
    {
        // if deposit: skip refunds, skip tipping coinbase
        // Regolith changes this behaviour to report the actual gasUsed instead of always reporting all gas used.
        if (tx.IsDeposit() && !opSpecHelper.IsRegolith(header))
        {
            // Record deposits as using all their gas
            // System Transactions are special & are not recorded as using any gas (anywhere)
            ulong gas = tx.IsOPSystemTransaction ? 0UL : tx.GasLimit;
            return gas;
        }

        return base.Refund(tx, header, spec, opts, substate, unspentGas, gasPrice, codeInsertRefunds, floorGas, intrinsicGasStandard, postIntrinsicStateReservoir, createdTargetAlive);
    }
}
