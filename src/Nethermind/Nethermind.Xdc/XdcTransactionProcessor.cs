// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.Tracing.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Xdc.Contracts;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc;

internal class XdcTransactionProcessor(
    ITransactionProcessor.IBlobBaseFeeCalculator blobBaseFeeCalculator,
    ISpecProvider? specProvider,
    IWorldState? worldState,
    IVirtualMachine? virtualMachine,
    ICodeInfoRepository? codeInfoRepository,
    ILogManager? logManager,
    IMasternodeVotingContract masternodeVotingContract) : EthereumTransactionProcessorBase(
        blobBaseFeeCalculator,
        specProvider,
        worldState,
        virtualMachine,
        codeInfoRepository,
        logManager)
{
    private readonly IMasternodeVotingContract _masternodeVotingContract = masternodeVotingContract;
    private Address? _coinbaseOwner;
    internal IWorldState RewardWorldState => WorldState;

    protected override void PayFees(
        Transaction tx,
        BlockHeader header,
        IReleaseSpec spec,
        ITxTracer tracer,
        in TransactionSubstate substate,
        ulong spentGas,
        in UInt256 premiumPerGas,
        in UInt256 effectiveGasPrice,
        in UInt256 blobBaseFee,
        int statusCode)
    {
        IXdcReleaseSpec xdcSpec = (IXdcReleaseSpec)spec;

        // Randomize gas is charged in BuyGas but burned, not paid out: the reference client guards its
        // whole fee payment with !types.IsSpecialTx(msg.To), see XinFinOrg/XDPoSChain
        // https://github.com/XinFinOrg/XDPoSChain/blob/5d080472c84a92a46f5fd0d343c09cca9f1b1356/core/state_transition.go#L505
        // Sign transactions never reach here — Execute routes them to ExecuteSpecialTransaction.
        if (tx.IsSpecialTransaction(xdcSpec)) return;

        if (!xdcSpec.IsTipTrc21FeeEnabled)
        {
            base.PayFees(tx, header, spec, tracer, substate, spentGas, premiumPerGas, in effectiveGasPrice, blobBaseFee, statusCode);
            return;
        }

        Address? owner = _coinbaseOwner;

        bool burnBaseFee = xdcSpec.IsTipBaseFeeBurnEnabled;
        // An unpriced simulated call skips the base fee check, so the subtraction below must not underflow.
        UInt256 burnedPerGas = burnBaseFee ? UInt256.Min(header.BaseFeePerGas, effectiveGasPrice) : UInt256.Zero;

        if (owner is null || owner == Address.Zero)
        {
            if (burnBaseFee && tracer.IsTracingFees)
                tracer.ReportFees(UInt256.Zero, burnedPerGas * spentGas);
            return;
        }

        UInt256 fee = (effectiveGasPrice - burnedPerGas) * spentGas;

        // With the burn active the reference client skips a zero credit, which would otherwise touch an empty owner.
        if ((!burnBaseFee || !fee.IsZero)
            && (statusCode == StatusCode.Failure || !substate.DestroyListContains(owner) || spec.IsEip8037Enabled || spec.IsEip8246Enabled))
            WorldState.AddToBalanceAndCreateIfNotExists(owner, fee, spec);

        if (tracer.IsTracingFees)
            tracer.ReportFees(fee, burnedPerGas * spentGas);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A randomize transaction carries a zero gas price yet must execute, so the reference client waives the
    /// EIP-1559 floor for it - the floor only: gas is still bought and refunded. The premium is left to the base
    /// calculation, which clamps it to zero. See <c>preCheck</c> in
    /// https://github.com/XinFinOrg/XDPoSChain/blob/5d080472c84a92a46f5fd0d343c09cca9f1b1356/core/state_transition.go#L356
    /// </remarks>
    protected override bool TryCalculatePremiumPerGas(Transaction tx, in UInt256 baseFee, out UInt256 premiumPerGas) =>
        base.TryCalculatePremiumPerGas(tx, in baseFee, out premiumPerGas)
        || tx.IsSpecialTransaction((IXdcReleaseSpec)VirtualMachine.BlockExecutionContext.Spec);

    protected override TransactionResult ValidateSender(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts)
    {
        XdcReleaseSpec xdcSpec = (spec as XdcReleaseSpec)!;
        Address? target = tx.To;
        Address? sender = tx.SenderAddress;

        if (xdcSpec.IsBlackListingEnabled)
        {
            if (IsBlackListed(xdcSpec, sender) || IsBlackListed(xdcSpec, target))
            {
                // Skip processing special transactions if either sender or recipient is blacklisted
                return XdcTransactionResult.ContainsBlacklistedAddress;
            }
        }

        return base.ValidateSender(tx, header, spec, tracer, opts);
    }

    private bool IsBlackListed(IXdcReleaseSpec spec, Address? sender) => sender is not null && spec.BlackListedAddresses.Contains(sender);

    protected override TransactionResult Execute(Transaction tx, ITxTracer tracer, ExecutionOptions opts)
    {
        BlockHeader header = VirtualMachine.BlockExecutionContext.Header;
        IXdcReleaseSpec spec = (GetSpec(header) as IXdcReleaseSpec)!;

        if (tx.RequiresSpecialHandling(spec))
            return ExecuteSpecialTransaction(tx, tracer, opts);

        // PayFees reads the owner, so skip the lookup when the base skips PayFees: a restore run no tracer observes.
        if (!opts.HasFlag(ExecutionOptions.Restore) || tracer.IsObservingFeePayment)
            ReadCoinbaseOwner(tx, header, spec);
        else
            _coinbaseOwner = null;
        return base.Execute(tx, tracer, opts);
    }

    /// <summary>Reads the owner of the block's coinbase, who receives the transaction's fees once TIPTRC21Fee is enabled.</summary>
    /// <remarks>
    /// The reference client reads the owner before the transaction runs (<c>ApplyTransactionWithEVM</c>), so a
    /// transaction that changes it, such as a <c>propose</c> of a resigned candidate by another account, still pays
    /// the previous owner. A randomize transaction's fees are not paid out, so its owner is not read.
    /// </remarks>
    private void ReadCoinbaseOwner(Transaction tx, BlockHeader header, IXdcReleaseSpec spec) =>
        _coinbaseOwner = spec.IsTipTrc21FeeEnabled && !tx.IsSpecialTransaction(spec)
            ? _masternodeVotingContract.GetCandidateOwner(WorldState, header.GasBeneficiary!)
            : null;

    protected override TransactionResult IncrementNonce(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts)
    {
        IXdcReleaseSpec xdcSpec = (IXdcReleaseSpec)spec;
        if (tx.RequiresSpecialHandling(xdcSpec))
        {
            if (tx.IsSignTransaction(xdcSpec))
            {
                if (!opts.HasFlag(ExecutionOptions.SkipValidation))
                {
                    ulong nonce = WorldState.GetNonce(tx.SenderAddress!);
                    if (nonce < tx.Nonce)
                    {
                        return TransactionResult.TransactionNonceTooHigh;
                    }
                    else if (nonce > tx.Nonce)
                    {
                        return TransactionResult.TransactionNonceTooLow;
                    }
                }

                // Unlike other transactions, a sign transaction simulated from call arguments leaves the nonce as it is:
                // XDPoSChain's ApplySignTransaction skips the increment along with the check under SkipNonceChecks.
                // A replay of a mined one, which may skip validation, still increments it.
                if (!opts.HasFlag(ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees))
                {
                    WorldState.IncrementNonce(tx.SenderAddress!);
                }
            }

            return TransactionResult.Ok;
        }

        return base.IncrementNonce(tx, header, spec, tracer, opts);
    }

    protected override TransactionResult ValidateGas(Transaction tx, BlockHeader header, IReleaseSpec _, in EthereumGasPolicy intrinsicGas, ulong minGasRequired, bool validate)
    {
        IXdcReleaseSpec spec = SpecProvider.GetXdcSpec((XdcBlockHeader)header);
        if (tx.RequiresSpecialHandling(spec))
        {
            return TransactionResult.Ok;
        }
        return base.ValidateGas(tx, header, spec, in intrinsicGas, minGasRequired, validate);
    }

    protected override IntrinsicGas<EthereumGasPolicy> CalculateIntrinsicGas(Transaction tx, IReleaseSpec spec, ulong blockGasLimit) =>
        tx.RequiresSpecialHandling((IXdcReleaseSpec)spec)
            ? new IntrinsicGas<EthereumGasPolicy>()
            : base.CalculateIntrinsicGas(tx, spec, blockGasLimit);

    private TransactionResult ExecuteSpecialTransaction(Transaction tx, ITxTracer tracer, ExecutionOptions opts)
    {
        BlockHeader header = VirtualMachine.BlockExecutionContext.Header;
        IXdcReleaseSpec spec = (GetSpec(header) as IXdcReleaseSpec)!;

        bool restore = opts.HasFlag(ExecutionOptions.Restore);

        // maybe a better approach would be adding an XdcGasPolicy
        TransactionResult result;
        _ = RecoverSenderIfNeeded(tx, spec, opts, UInt256.Zero);
        IntrinsicGas<EthereumGasPolicy> intrinsicGas = CalculateIntrinsicGas(tx, spec, header.GasLimit);

        if (!(result = ValidateSender(tx, header, spec, tracer, opts))
            || !(result = IncrementNonce(tx, header, spec, tracer, opts))
            || !(result = ValidateStatic(tx, header, spec, opts, in intrinsicGas)))
        {
            if (restore)
            {
                WorldState.Reset(resetBlockChanges: false);
            }
            return result;
        }

        // SignTx special stuff has already been handled above
        return ProcessEmptyTransaction(tx, tracer, spec);
    }

    private TransactionResult ProcessEmptyTransaction(Transaction tx, ITxTracer tracer, IReleaseSpec spec)
    {
        WorldState.Commit(spec, tracer.IsTracingState ? tracer : NullStateTracer.Instance, commitRoots: !spec.IsEip658Enabled);

        LogEntry? log = null;

        // A call frame that spends no gas: the transaction never enters the EVM, but call tracers expect one.
        if (tracer.IsTracingActions)
            tracer.ReportAction(tx.GasLimit, tx.Value, tx.SenderAddress!, tx.To!, tx.Data, ExecutionType.TRANSACTION);
        if (tracer.IsTracingLogs)
            tracer.ReportLog(log = new LogEntry(tx.To!, [], []));
        if (tracer.IsTracingActions)
            tracer.ReportActionEnd(tx.GasLimit, ReadOnlyMemory<byte>.Empty);

        if (tracer.IsTracingReceipt)
        {
            Hash256? stateRoot = null;
            if (!spec.IsEip658Enabled)
            {
                WorldState.RecalculateStateRoot();
                stateRoot = WorldState.StateRoot;
            }

            tracer.MarkAsSuccess(tx.To!, 0, [], [log ?? new LogEntry(tx.To!, [], [])], stateRoot);
        }

        return TransactionResult.Ok;
    }
}
