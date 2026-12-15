// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.Tracing.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.State;

namespace Nethermind.Consensus.Processing;

/// <summary>Builds the processors of parallel block access list execution so they take over the runs that hold.</summary>
/// <remarks>Any other processor it builds is the inner factory's own.</remarks>
public sealed class BalFootprintTransactionProcessorFactory(
    ITransactionProcessorFactory inner,
    BlockCachePreWarmer preWarmer) : ITransactionProcessorFactory
{
    public ITransactionProcessor Create(
        ITransactionProcessor.IBlobBaseFeeCalculator blobBaseFeeCalculator,
        ISpecProvider specProvider,
        IWorldState worldState,
        IVirtualMachine virtualMachine,
        ICodeInfoRepository codeInfoRepository,
        ILogManager logManager,
        bool parallel)
    {
        ITransactionProcessor processor = inner.Create(blobBaseFeeCalculator, specProvider, worldState, virtualMachine, codeInfoRepository, logManager, parallel);
        return parallel && worldState is TracedAccessWorldState traced
            ? new BalFootprintTransactionProcessor(processor, traced, () => preWarmer.BalFootprints, logManager)
            : processor;
    }
}

/// <summary>
/// Takes over a transaction's mempool run where it holds at the transaction's block access list index, and executes the
/// transaction otherwise.
/// </summary>
/// <remarks>
/// The run is checked on the block access list based state under <paramref name="worldState"/>, so the check records
/// nothing and marks no read as covered. A run that holds is then replayed through the slice: its reads and its state calls, as the execution made them, so the slice,
/// the read coverage and the receipt are those execution produces.
/// </remarks>
internal sealed class BalFootprintTransactionProcessor(
    ITransactionProcessor inner,
    TracedAccessWorldState worldState,
    Func<BalFootprints?> footprints,
    ILogManager logManager) : ITransactionProcessor
{
    private readonly ILogger _logger = logManager.GetClassLogger<BalFootprintTransactionProcessor>();
    private BlockHeader? _header;
    private IReleaseSpec? _spec;

    public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options) =>
        options == ExecutionOptions.Commit && TryTakeOver(transaction, txTracer, out TransactionResult result)
            ? result
            : inner.Process(transaction, txTracer, options);

    public void SetBlockExecutionContext(BlockHeader blockHeader)
    {
        _header = null;
        _spec = null;
        inner.SetBlockExecutionContext(blockHeader);
    }

    public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
    {
        _header = blockExecutionContext.Header;
        _spec = blockExecutionContext.Spec;
        inner.SetBlockExecutionContext(in blockExecutionContext);
    }

    private bool TryTakeOver(Transaction tx, ITxTracer txTracer, out TransactionResult result)
    {
        result = default;
        if (_header is not { } header || _spec is not { } spec || footprints() is not { } blockFootprints) return false;
        // Any tracer beyond the receipt would miss the execution that does not happen.
        if (txTracer is not BlockReceiptsTracer { IsTracingOnlyReceipts: true }) return false;
        if (worldState.GetGeneratingBlockAccessList() is not { Index: > 0 } slice) return false;

        uint balIndex = slice.Index;
        if (blockFootprints.Find((int)balIndex - 1, tx, header) is not { } footprint) return false;

        if (!Holds(blockFootprints, footprint, tx, header, balIndex))
        {
            Interlocked.Increment(ref Blockchain.Metrics.BalFootprintRejectionsCount);
            return false;
        }

        try
        {
            // The values were just checked, so the reads match; they are made again to be recorded as execution records them.
            if (!footprint.Matches(worldState)) throw new InvalidOperationException("The run's reads changed after they were checked.");
            footprint.Replay(worldState, spec);
        }
        catch (Exception ex)
        {
            // Not expected: the run held. Its reads may already be marked as covered, which execution only repeats.
            worldState.Clear();
            Interlocked.Increment(ref Blockchain.Metrics.BalFootprintRejectionsCount);
            if (_logger.IsWarn) _logger.Warn($"Executing transaction {tx.Hash} at index {balIndex - 1}, its mempool run failed to replay: {ex}");
            return false;
        }

        worldState.Commit(spec, NullStateTracer.Instance, commitRoots: !spec.IsEip658Enabled);

        ref readonly FootprintReceipt receipt = ref footprint.Receipt;
        GasConsumed gas = receipt.Gas;
        tx.SpentGas = gas.SpentGas;
        tx.BlockGasUsed = gas.EffectiveBlockGas;
        footprint.Counts.Flush();

        if (receipt.Success)
        {
            txTracer.MarkAsSuccess(receipt.Recipient, in gas, [], receipt.Logs);
        }
        else
        {
            txTracer.MarkAsFailed(receipt.Recipient, in gas, [], receipt.Error);
        }

        Interlocked.Increment(ref Blockchain.Metrics.BalFootprintReusesCount);
        result = footprint.Result;
        return true;
    }

    /// <remarks>
    /// Adds the pre-execution checks a warm run skips: a transaction above the block gas limit (EIP-8037 checks no
    /// more than that per transaction; the rest is block validation's) and a sender with code (EIP-3607). A delegated
    /// sender (EIP-7702) is executed rather than reasoned about.
    /// </remarks>
    private bool Holds(BalFootprints blockFootprints, TransactionFootprint footprint, Transaction tx, BlockHeader header, uint balIndex)
    {
        // A mempool run is adopted by hash, so it may have run as another sender than the one the block's transaction recovers.
        if (footprint.Sender is not { } sender || sender != tx.SenderAddress || tx.GasLimit > header.GasLimit) return false;
        if (worldState.InnerState is not BlockAccessListBasedWorldState preState) return false;

        try
        {
            return preState.GetCodeHash(sender) == Keccak.OfAnEmptyString.ValueHash256
                && blockFootprints.Holds(footprint, preState, balIndex);
        }
        catch (Exception ex)
        {
            // Mostly a value the access list does not declare; execution meets it again and rejects the block with it.
            if (_logger.IsDebug) _logger.Debug($"Mempool run of transaction {tx.Hash} does not hold at index {balIndex - 1}: {ex.Message}");
            return false;
        }
    }
}
