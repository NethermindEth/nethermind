// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing;

public partial class BlockReceiptsTracer(bool parallel = false) : IBlockTracer, ITxTracer, IJournal<int>, IStackSlabForwardingTxTracer, IFrameTxReceiptTracer, IInstructionTracingFilter, ITxDiscardAwareTracer, ITxOutputTracingFilter
{
    bool IStackSlabForwardingTxTracer.IsPureForwarder => GetType() == typeof(BlockReceiptsTracer);

    private IBlockTracer _otherTracer = NullBlockTracer.Instance;

    // EIP-8141: reported by the transaction processor before MarkAsSuccess/MarkAsFailed and
    // attached to the current frame transaction's receipt; reset at the start of every tx trace.
    private Address? _frameTxPayer;
    private TxFrameReceipt[]? _frameTxReceipts;
    private IFrameTxReceiptTracer? _currentFrameTxTracer;

    /// <summary>Error reported to tracers for a frame transaction whose derived status is a failure.</summary>
    private const string FrameTxFailedError = "frame failed";

    /// <inheritdoc/>
    /// <remarks>A block tracer with this capability must forward receipts to its tx tracer; frame-end and rollback reports go directly to the tx tracer.</remarks>
    public void ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts)
    {
        _frameTxPayer = payer;
        _frameTxReceipts = frameReceipts;
        if (_otherTracer is IFrameTxReceiptTracer receiptsTracer)
            receiptsTracer.ReportFrameTxReceipt(payer, frameReceipts);
        else
            _currentFrameTxTracer?.ReportFrameTxReceipt(payer, frameReceipts);
    }

    public void ReportFrameEnd(int frameIndex, EvmExceptionType? error) =>
        _currentFrameTxTracer?.ReportFrameEnd(frameIndex, error);

    public void ReportFrameCodelessTarget() =>
        _currentFrameTxTracer?.ReportFrameCodelessTarget();

    public void ReportFramesRolledBack(int fromFrameIndex, int toFrameIndex) =>
        _currentFrameTxTracer?.ReportFramesRolledBack(fromFrameIndex, toFrameIndex);

    protected Block Block = null!;

    /// <summary>Whether the current transaction is traced only for its receipt.</summary>
    public bool IsTracingOnlyReceipts =>
        ReferenceEquals(_otherTracer, NullBlockTracer.Instance) && ReferenceEquals(_currentTxTracer, NullTxTracer.Instance);

    /// <summary>Whether receipts are built; when not, only the block gas accounting is kept.</summary>
    /// <remarks>For a replay whose receipts nothing reads; logs are then collected only for the wrapped tracers. While off,
    /// <see cref="LastReceipt"/>, <see cref="TakeSnapshot"/>, <see cref="Restore"/> and <see cref="DiscardLastTx"/> are unsupported.</remarks>
    internal bool BuildsReceipts { get; set; } = true;

    public bool IsCancelable => _currentTxTracer.IsCancelable;
    public bool IsCancelled => _currentTxTracer.IsCancelled;
    public bool IsTracingReceipt => true;
    public bool IsTracingOutput => !IsTracingOnlyReceipts &&
        (_otherTracer is not ITxOutputTracingFilter { IsTracingOutput: false } ||
         _currentTxTracer is not ITxOutputTracingFilter { IsTracingOutput: false });
    public bool IsCollectingLogs => BuildsReceipts || _currentTxTracer.IsCollectingLogs || _otherTracer is ITxTracer { IsCollectingLogs: true };
    public bool IsTracingActions => _currentTxTracer.IsTracingActions;
    public bool IsTracingOpLevelStorage => _currentTxTracer.IsTracingOpLevelStorage;
    public bool IsTracingMemory => _currentTxTracer.IsTracingMemory;
    public bool IsTracingInstructions => _currentTxTracer.IsTracingInstructions;
    public UInt256 InstructionMask => _currentTxTracer is IInstructionTracingFilter filter
        ? filter.InstructionMask
        : UInt256.MaxValue;
    public bool IsTracingRefunds => _currentTxTracer.IsTracingRefunds;
    public bool IsTracingReturnData => _currentTxTracer.IsTracingReturnData;
    public bool IsTracingCallOutputMemory => _currentTxTracer.IsTracingCallOutputMemory;
    public bool IsTracingCode => _currentTxTracer.IsTracingCode;
    public bool IsTracingStack => _currentTxTracer.IsTracingStack;
    public bool IsTracingStackPushes => _currentTxTracer.IsTracingStackPushes;
    public bool IsTracingState => _currentTxTracer.IsTracingState;
    public bool IsTracingStorage => _currentTxTracer.IsTracingStorage;

    public bool IsTracingBlockHash => _currentTxTracer.IsTracingBlockHash;
    public bool IsTracingAccess => _currentTxTracer.IsTracingAccess;
    public bool IsTracingFees => _currentTxTracer.IsTracingFees;
    public bool IsTracingLogs => _currentTxTracer.IsTracingLogs;

    public void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        byte statusCode;
        if (BuildsReceipts)
        {
            TxReceipt receipt = BuildReceipt(recipient, gasSpent, StatusCode.Success, logs, stateRoot);
            _txReceipts.Add(receipt);
            statusCode = receipt.StatusCode;
        }
        else
        {
            UpdateCumulativeGasTracking(gasSpent);
            statusCode = CurrentTx!.Type == TxType.FrameTx && _frameTxReceipts is not null
                ? TxFrameReceipt.AggregateStatus(_frameTxReceipts)
                : StatusCode.Success;
        }

        // hacky way to support nested receipt tracers
        if (_otherTracer is ITxTracer otherTxTracer)
        {
            otherTxTracer.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
        }

        if (_currentTxTracer.IsTracingReceipt)
        {
            // EIP-8141: an included frame transaction is marked successful whatever its frames did, so the
            // tracer is told the status derived from the frames.
            if (statusCode == StatusCode.Failure)
            {
                _currentTxTracer.MarkAsFailed(recipient, gasSpent, output, FrameTxFailedError, stateRoot);
            }
            else
            {
                _currentTxTracer.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
            }
        }
    }

    public void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        if (BuildsReceipts)
        {
            _txReceipts.Add(BuildFailedReceipt(recipient, gasSpent, error, stateRoot));
        }
        else
        {
            UpdateCumulativeGasTracking(gasSpent);
        }

        // hacky way to support nested receipt tracers
        if (_otherTracer is ITxTracer otherTxTracer)
        {
            otherTxTracer.MarkAsFailed(recipient, gasSpent, output, error, stateRoot);
        }

        if (_currentTxTracer.IsTracingReceipt)
        {
            _currentTxTracer.MarkAsFailed(recipient, gasSpent, output, error, stateRoot);
        }
    }

    /// <summary>The most characters of an error a receipt keeps.</summary>
    /// <remarks>A revert reason is as long as the sender pays memory for, and receipts stay in the receipts cache and in storage.</remarks>
    internal const int MaxReceiptErrorLength = 256;

    protected TxReceipt BuildFailedReceipt(Address recipient, in GasConsumed gasSpent, string? error, Hash256? stateRoot)
    {
        // EIP-7906: a failed assertion discards the body but keeps the validation prefix, whose logs
        // stay in the surviving frame receipts and so in the transaction's log set and bloom.
        LogEntry[] logs = _frameTxReceipts is { } frameReceipts ? TxFrameReceipt.ConcatLogs(frameReceipts) : [];
        TxReceipt receipt = BuildReceipt(recipient, gasSpent, StatusCode.Failure, logs, stateRoot);
        receipt.Error = TruncateError(error);
        return receipt;
    }

    private static string? TruncateError(string? error)
    {
        if (error is not { Length: > MaxReceiptErrorLength }) return error;

        int length = char.IsHighSurrogate(error[MaxReceiptErrorLength - 1]) ? MaxReceiptErrorLength - 1 : MaxReceiptErrorLength;
        return error[..length];
    }

    /// <summary>
    /// Updates cumulative gas tracking for both block and receipt accounting.
    /// EIP-7778: Block gas uses pre-refund values for gas limit accounting,
    /// while receipt gas uses post-refund values (what users actually pay).
    /// </summary>
    /// <returns>The cumulative post-refund gas for receipts</returns>
    protected ulong UpdateCumulativeGasTracking(in GasConsumed gasConsumed)
    {
        // Track cumulative block gas for restore (execution + EIP-8037 state)
        (ulong prevExecution, ulong prevState) = _cumulativeBlockGasPerTx.Count > 0 ? _cumulativeBlockGasPerTx[^1] : (0, 0);
        ulong cumulativeBlockGas = prevExecution + gasConsumed.EffectiveBlockGas;
        ulong cumulativeBlockStateGas = prevState + gasConsumed.BlockStateGas;
        _cumulativeBlockGasPerTx.Add((cumulativeBlockGas, cumulativeBlockStateGas));

        // EIP-8037: block gasUsed = max(sum_execution, sum_state). Override header accumulation.
        if (!parallel)
        {
            Block.Header.GasUsed = EthereumGasPolicy.CombineBlockGas(cumulativeBlockGas, cumulativeBlockStateGas);
            Block.Header.GasUsedPerDimension = (cumulativeBlockGas, cumulativeBlockStateGas);
        }

        // Track cumulative receipt gas (post-refund)
        _cumulativeReceiptGas += gasConsumed.SpentGas;

        Debug.Assert(!BuildsReceipts || _txReceipts.Count + 1 == _cumulativeBlockGasPerTx.Count,
            "Receipt and gas tracking lists must remain synchronized");

        return _cumulativeReceiptGas;
    }

    /// <summary>Creates the empty receipt that <see cref="BuildReceipt"/> then fills in.</summary>
    /// <remarks>
    /// The extension point for chain-specific receipts: supply the receipt type and only the fields
    /// <see cref="BuildReceipt"/> does not assign, since anything it assigns is overwritten here.
    /// </remarks>
    protected virtual TxReceipt CreateReceipt() => new();

    private TxReceipt BuildReceipt(Address recipient, in GasConsumed gasConsumed, byte statusCode, LogEntry[] logEntries, Hash256? stateRoot)
    {
        ulong cumulativeReceiptGas = UpdateCumulativeGasTracking(gasConsumed);

        Transaction transaction = CurrentTx!;
        TxReceipt txReceipt = CreateReceipt();
        txReceipt.Logs = logEntries;
        txReceipt.TxType = transaction.Type;
        // Bloom calculated in parallel with other receipts, or never under EIP-7668
        if (_bloomsRemoved) txReceipt.Bloom = Bloom.ZeroLength;
        txReceipt.GasUsedTotal = cumulativeReceiptGas;  // Post-refund cumulative
        txReceipt.StatusCode = statusCode;
        txReceipt.Recipient = transaction.IsContractCreation ? null : recipient;
        txReceipt.BlockHash = Block.Hash;
        txReceipt.BlockNumber = Block.Number;
        // The receipt's position, not the count of traced transactions: a producer that discards a
        // transaction after its trace started must not shift the index of the receipts that follow.
        txReceipt.Index = _txReceipts.Count;
        txReceipt.GasUsed = gasConsumed.SpentGas;  // Post-refund for this tx
        txReceipt.EffectiveGasPrice = ReceiptEffectiveGasPrice(transaction);
        txReceipt.Sender = transaction.SenderAddress;
        txReceipt.ContractAddress = transaction.CreatesTopLevelContract ? recipient : null;
        txReceipt.TxHash = ReceiptTxHash(transaction);
        txReceipt.PostTransactionState = stateRoot;

        // EIP-7778: execution-dimension block accounting introduces the
        // pre-refund/post-refund split. BlockGasUsed is pre-refund; ExecutionGasUsed
        // (= OperationGas) is post-refund without EIP-7976 floor.
        if (gasConsumed.BlockGas > 0)
        {
            txReceipt.BlockGasUsed = gasConsumed.EffectiveBlockGas;
            txReceipt.ExecutionGasUsed = gasConsumed.OperationGas;
        }

        // EIP-8037: state-dim block accounting. Only set when the tx actually consumed
        // state gas - state-untouching txs leave StorageGasUsed at zero.
        if (gasConsumed.BlockStateGas > 0)
        {
            txReceipt.StorageGasUsed = gasConsumed.BlockStateGas;
        }

        if (transaction.Type == TxType.FrameTx)
        {
            txReceipt.Payer = _frameTxPayer;
            txReceipt.FrameReceipts = _frameTxReceipts;
            if (_frameTxReceipts is not null)
            {
                // The tx is charged and included whatever its frames did, so the processor always marks it
                // successful; the status a caller sees has to be derived from the frames instead.
                txReceipt.StatusCode = TxFrameReceipt.AggregateStatus(_frameTxReceipts);
            }
        }

        return txReceipt;
    }

    /// <summary>The transaction hash a built receipt carries; <see langword="null"/> when the build does not populate it.</summary>
    private static partial Hash256? ReceiptTxHash(Transaction transaction);

    private partial UInt256 ReceiptEffectiveGasPrice(Transaction transaction);

    public void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env) =>
        _currentTxTracer.StartOperation(pc, opcode, gas, env);

    public void ReportOperationError(EvmExceptionType error) =>
        _currentTxTracer.ReportOperationError(error);


    public void ReportOperationRemainingGas(ulong gas) =>
        _currentTxTracer.ReportOperationRemainingGas(gas);

    public void ReportLog(LogEntry log) =>
        _currentTxTracer.ReportLog(log);

    public void SetOperationMemorySize(ulong newSize) =>
        _currentTxTracer.SetOperationMemorySize(newSize);

    public void SetOperationReturnData(ReadOnlySpan<byte> returnData) =>
        _currentTxTracer.SetOperationReturnData(returnData);

    public void ReportMemoryChange(long offset, in ReadOnlySpan<byte> data) =>
        _currentTxTracer.ReportMemoryChange(offset, data);

    public void ReportOperationStorageChange(in ReadOnlySpan<byte> key, in ReadOnlySpan<byte> value) =>
        _currentTxTracer.ReportOperationStorageChange(key, value);

    public void SetOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue) =>
        _currentTxTracer.SetOperationStorage(address, storageIndex, newValue, currentValue);

    public void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) =>
        _currentTxTracer.LoadOperationStorage(address, storageIndex, value);

    public void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress) =>
        _currentTxTracer.ReportSelfDestruct(address, balance, refundAddress);

    public void ReportBalanceChange(Address address, UInt256? before, UInt256? after) =>
        _currentTxTracer.ReportBalanceChange(address, before, after);

    public void ReportCodeChange(Address address, ReadOnlyMemory<byte> before, ReadOnlyMemory<byte> after) =>
        _currentTxTracer.ReportCodeChange(address, before, after);

    public void ReportNonceChange(Address address, UInt256? before, UInt256? after) =>
        _currentTxTracer.ReportNonceChange(address, before, after);

    public void ReportAccountRead(Address address) =>
        _currentTxTracer.ReportAccountRead(address);

    public void ReportStorageChange(in StorageCell storageCell, byte[] before, byte[] after) =>
        _currentTxTracer.ReportStorageChange(storageCell, before, after);

    public void ReportStorageClear(Address address) => _currentTxTracer.ReportStorageClear(address);

    public void ReportStorageRestore(in StorageCell storageCell, byte[] value) => _currentTxTracer.ReportStorageRestore(storageCell, value);

    public void ReportStorageRead(in StorageCell storageCell) =>
        _currentTxTracer.ReportStorageRead(storageCell);

    public void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false) =>
        _currentTxTracer.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);

    public void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) =>
        _currentTxTracer.ReportActionEnd(gas, output);

    /// <inheritdoc/>
    public void ReportActionErrorDetails(string error) => _currentTxTracer.ReportActionErrorDetails(error);

    /// <inheritdoc/>
    public void ReportActionErrorDetails(string error, bool actionOnly) => _currentTxTracer.ReportActionErrorDetails(error, actionOnly);

    /// <inheritdoc/>
    public void ReportCodeDepositError(string error) => _currentTxTracer.ReportCodeDepositError(error);

    public void ReportActionError(EvmExceptionType exceptionType) =>
        _currentTxTracer.ReportActionError(exceptionType);

    public void ReportActionRemainingGas(ulong gas) =>
        _currentTxTracer.ReportActionRemainingGas(gas);

    public void ReportPrecompileAccountRead(Address address) =>
        _currentTxTracer.ReportPrecompileAccountRead(address);

    public void ReportFeeRecipient(Address address) =>
        _currentTxTracer.ReportFeeRecipient(address);

    public void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input,
        ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false) =>
        _currentTxTracer.ReportRejectedAction(gas, gasLeft, value, from, to, input, callType, error, isPrecompileCall);

    public void ReportActionRevert(ulong gasLeft, ReadOnlyMemory<byte> output) =>
        _currentTxTracer.ReportActionRevert(gasLeft, output);

    public void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode) =>
        _currentTxTracer.ReportActionEnd(gas, deploymentAddress, deployedCode);

    public void ReportByteCode(ReadOnlyMemory<byte> byteCode) =>
        _currentTxTracer.ReportByteCode(byteCode);

    public void ReportGasUpdateForVmTrace(ulong refund, ulong gasAvailable) =>
        _currentTxTracer.ReportGasUpdateForVmTrace(refund, gasAvailable);

    public void ReportRefund(long refund) =>
        _currentTxTracer.ReportRefund(refund);

    public void ReportExtraGasPressure(ulong extraGasPressure) =>
        _currentTxTracer.ReportExtraGasPressure(extraGasPressure);

    public void ReportAccess(IEnumerable<Address> accessedAddresses, IEnumerable<StorageCell> accessedStorageCells) =>
        _currentTxTracer.ReportAccess(accessedAddresses, accessedStorageCells);

    public void SetOperationStack(TraceStack stack) =>
        _currentTxTracer.SetOperationStack(stack);

    public void ReportStackPush(in ReadOnlySpan<byte> stackItem) =>
        _currentTxTracer.ReportStackPush(stackItem);

    public void ReportBlockHash(Hash256 blockHash) =>
        _currentTxTracer.ReportBlockHash(blockHash);

    public void SetOperationMemory(TraceMemory memoryTrace) =>
        _currentTxTracer.SetOperationMemory(memoryTrace);

    public void ReportFees(UInt256 fees, UInt256 burntFees)
    {
        if (_currentTxTracer.IsTracingFees)
        {
            _currentTxTracer.ReportFees(fees, burntFees);
        }
    }

    private ITxTracer _currentTxTracer = NullTxTracer.Instance;
    private readonly List<TxReceipt> _txReceipts = [];
    private readonly List<(ulong Execution, ulong State)> _cumulativeBlockGasPerTx = [];  // Track pre-refund block gas for restore (execution + EIP-8037 state)
    private ulong _cumulativeReceiptGas;  // Track cumulative post-refund gas for receipts

    /// <summary>EIP-7668: the block's header bloom is zero-length, so receipts carry <see cref="Bloom.ZeroLength"/> and no bloom is accumulated.</summary>
    private bool _bloomsRemoved;
    protected Transaction? CurrentTx;
    public ReadOnlySpan<TxReceipt> TxReceipts => CollectionsMarshal.AsSpan(_txReceipts);
    internal IReadOnlyList<TxReceipt> DiagnosticReceipts => _txReceipts;
    public TxReceipt LastReceipt => _txReceipts[^1];
    public IBlockTracer OtherTracer => _otherTracer;

    /// <summary>
    /// Diagnostic-only: place a receipt at a specific tx index, leaving any prior gaps as null.
    /// Leaves <c>_cumulativeBlockGasPerTx</c> alone, and forwards to a wrapped receipts tracer so
    /// invalid-block dumps see receipts harvested from parallel workers.
    /// </summary>
    public void SetReceipt(int index, TxReceipt receipt)
    {
        if (_txReceipts.Count <= index) CollectionsMarshal.SetCount(_txReceipts, index + 1);
        _txReceipts[index] = receipt;

        if (!ReferenceEquals(_otherTracer, this) && _otherTracer is BlockReceiptsTracer receiptsTracer)
        {
            receiptsTracer.SetReceipt(index, receipt);
        }
    }

    /// <summary>
    /// EIP-8037: cumulative state gas for the last tracked tx.
    /// Used by parallel execution to pass state gas back for 2D block gas accounting.
    /// </summary>
    public ulong BlockStateGasUsed => _cumulativeBlockGasPerTx.Count > 0 ? _cumulativeBlockGasPerTx[^1].State : 0;
    public bool IsTracingRewards => _otherTracer.IsTracingRewards;
    public ulong CumulativeExecutionGasUsed => _cumulativeBlockGasPerTx.Count > 0 ? _cumulativeBlockGasPerTx[^1].Execution : 0;

    public ITxTracer InnerTracer => _currentTxTracer;

    public int TakeSnapshot() => _txReceipts.Count;

    internal void AppendExecutedReceipt(TxReceipt receipt, ulong execution, ulong state)
    {
        _cumulativeReceiptGas += receipt.GasUsed;
        _txReceipts.Add(new TxReceipt(receipt) { GasUsedTotal = _cumulativeReceiptGas });
        _cumulativeBlockGasPerTx.Add((execution, state));
        Block.Header.GasUsed = EthereumGasPolicy.CombineBlockGas(execution, state);
        Block.Header.GasUsedPerDimension = (execution, state);
    }

    public void Restore(int snapshot)
    {
        int numToRemove = _txReceipts.Count - snapshot;
        if (numToRemove > 0)
        {
            _txReceipts.RemoveRange(snapshot, numToRemove);
            _cumulativeBlockGasPerTx.RemoveRange(snapshot, numToRemove);
        }

        Debug.Assert(_txReceipts.Count == _cumulativeBlockGasPerTx.Count,
            "Receipt and gas tracking lists must remain synchronized after restore");

        // Restore block gas from tracking: max(cumulative_execution, cumulative_state) for EIP-8037
        (ulong cumulativeExecution, ulong cumulativeState) = _cumulativeBlockGasPerTx.Count > 0 ? _cumulativeBlockGasPerTx[^1] : (0, 0);
        Block.Header.GasUsed = EthereumGasPolicy.CombineBlockGas(cumulativeExecution, cumulativeState);
        Block.Header.GasUsedPerDimension = (cumulativeExecution, cumulativeState);

        // Restore receipt gas from remaining receipts (post-refund)
        _cumulativeReceiptGas = _txReceipts.Count > 0 ? _txReceipts[^1].GasUsedTotal : 0;
    }

    /// <summary>
    /// Drops the last traced transaction: its receipt, its block gas and its receipt index, and whatever the wrapped
    /// block tracer recorded for it when that tracer is an <see cref="ITxDiscardAwareTracer"/>.
    /// </summary>
    /// <remarks>For a block producer that leaves an executed transaction out of the block.</remarks>
    public void DiscardLastTx()
    {
        Restore(_txReceipts.Count - 1);
        if (_otherTracer is ITxDiscardAwareTracer discardAware) discardAware.DiscardLastTx();
    }

    public void ReportReward(Address author, string rewardType, UInt256 rewardValue) =>
        _otherTracer.ReportReward(author, rewardType, rewardValue);

    public void StartNewBlockTrace(Block block)
    {
        Block = block;
        _bloomsRemoved = block.Header.Bloom?.IsZeroLength == true;
        CurrentTx = null;
        _currentTxTracer = NullTxTracer.Instance;
        _currentFrameTxTracer = null;
        int txCount = parallel ? 1 : block.Transactions.Length;
        _txReceipts.Clear();
        if (BuildsReceipts)
        {
            _txReceipts.EnsureCapacity(txCount);
        }

        _cumulativeBlockGasPerTx.Clear();
        _cumulativeBlockGasPerTx.EnsureCapacity(txCount);
        _cumulativeReceiptGas = 0;

        _otherTracer.StartNewBlockTrace(block);
    }

    /// <summary>
    /// Resets a pooled per-transaction tracer without sending block-start events to a
    /// previously attached tracer. Parallel worker tracers attach the shared
    /// parallel-safe tracer after reset, matching the old one-shot tracer setup.
    /// </summary>
    public void ResetForParallelTx(Block block, IBlockTracer otherTracer)
    {
        _otherTracer = NullBlockTracer.Instance;
        StartNewBlockTrace(block);
        if (otherTracer != NullBlockTracer.Instance)
        {
            SetOtherTracer(otherTracer);
        }
    }

    /// <summary>
    /// Drops everything this tracer holds from its last use, leaving it ready for a later
    /// <see cref="ResetForParallelTx"/>.
    /// </summary>
    /// <remarks>
    /// For a pooled parallel tracer whose slot this block does not use. <see cref="ResetForParallelTx"/>
    /// would swap the current block and tracer in rather than let go, so a slot left idle across
    /// successive blocks would keep the last block that did use it — and its transactions and access
    /// list — alive for as long as the pool lives. List capacity is kept; only the references go.
    /// </remarks>
    public void ReleaseForPooling()
    {
        _otherTracer = NullBlockTracer.Instance;
        _currentTxTracer = NullTxTracer.Instance;
        _currentFrameTxTracer = null;
        Block = null!;
        CurrentTx = null;
        _frameTxPayer = null;
        _frameTxReceipts = null;
        _txReceipts.Clear();
        _cumulativeBlockGasPerTx.Clear();
        _cumulativeReceiptGas = 0;
    }

    public virtual ITxTracer StartNewTxTrace(Transaction? tx)
    {
        CurrentTx = tx;
        // Cleared per tx: BuildFailedReceipt rebuilds a failing tx's log set from _frameTxReceipts
        // regardless of tx type, so a frame receipt reported for one tx must not survive into the next.
        _frameTxPayer = null;
        _frameTxReceipts = null;
        _currentTxTracer = _otherTracer.StartNewTxTrace(tx);
        _currentFrameTxTracer = IFrameTxReceiptTracer.FindIn(_currentTxTracer);
        return _currentTxTracer;
    }

    public void EndTxTrace() => _otherTracer.EndTxTrace();

    public void EndBlockTrace() => EndBlockTrace(accumulateBlockBloom: true);

    /// <param name="accumulateBlockBloom">
    /// Pass <c>false</c> when a background task computes the header bloom; accumulating it here
    /// would race that task's per-receipt bloom writes.
    /// </param>
    public void EndBlockTrace(bool accumulateBlockBloom)
    {
        _otherTracer.EndBlockTrace();
        if (accumulateBlockBloom && _txReceipts.Count > 0 && !_bloomsRemoved)
        {
            Bloom blockBloom = new();
            Block.Header.Bloom = blockBloom;
            foreach (TxReceipt? receipt in CollectionsMarshal.AsSpan(_txReceipts))
            {
                if (receipt is not null)
                {
                    blockBloom.Accumulate(receipt.Bloom!);
                }
            }
        }
        _otherTracer = NullBlockTracer.Instance;
    }

    public void SetOtherTracer(IBlockTracer blockTracer)
    {
        ArgumentNullException.ThrowIfNull(blockTracer);
        _otherTracer = blockTracer;
    }

    public void Dispose() => _currentTxTracer.Dispose();
}
