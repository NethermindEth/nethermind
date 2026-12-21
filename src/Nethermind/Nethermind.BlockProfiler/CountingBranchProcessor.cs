// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Threading;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;

namespace Nethermind.BlockProfiler;

/// <summary>
/// Pass-through <see cref="IBranchProcessor"/> decorator that logs, for every block, the user-space instructions and
/// cycles the processing thread retired and the bytes it allocated, split into transaction execution, roots and
/// commit. Enabled by <c>NETHERMIND_COUNT_INSTRUCTIONS=1</c>.
/// </summary>
/// <remarks>
/// A block's window runs from <see cref="IBranchProcessor.BlockProcessing"/> to <see cref="IBranchProcessor.BlockProcessed"/>:
/// transaction execution up to <see cref="IBlockProcessor.TransactionsExecuted"/>, the receipts and the state root up
/// to the verdict (<see cref="IBranchProcessor.BlockExecuted"/>), then the tree commit. Only the processing thread is
/// counted. Other work, including prewarming, remains on its normal threads and is intentionally outside these
/// per-thread counters. The decorator leaves the node's scheduling, GC and event ordering unchanged.
/// </remarks>
public sealed class CountingBranchProcessor : IBranchProcessor, IDisposable
{
    private static int s_armedLogged;
    private static int s_errorLogged;

    private readonly IBranchProcessor _inner;
    private readonly IBlockProcessor? _blockProcessor;
    private readonly ILogger _logger;
    private Window _block;
    private ThreadInstructionCounter.Sample _executed;
    private bool _executedRead;
    private ThreadInstructionCounter.Sample _judged;
    private bool _judgedRead;
    // Whether the current branch runs on the block processing thread and is counted.
    private bool _counting;

    public CountingBranchProcessor(IBranchProcessor inner, ILogManager logManager, IBlockProcessor? blockProcessor = null)
    {
        _inner = inner;
        _blockProcessor = blockProcessor;
        _logger = logManager.GetClassLogger<CountingBranchProcessor>();
        _inner.BlocksProcessing += OnBlocksProcessing;
        _inner.BlockProcessing += OnBlockProcessing;
        _inner.BlockExecuted += OnInnerBlockExecuted;
        _inner.BlockProcessed += OnBlockProcessed;
        _inner.BranchProcessingCompleted += OnBranchProcessingCompleted;
        // Optional: without a block processor the block still counts, only without the execution split.
        if (_blockProcessor is not null) _blockProcessor.TransactionsExecuted += OnTransactionsExecuted;
    }

    public Block[] Process(BlockHeader? baseBlock, IReadOnlyList<Block> suggestedBlocks, ProcessingOptions processingOptions, IBlockTracer blockTracer, CancellationToken token = default)
    {
        if (!ProcessingThread.IsBlockProcessingThread) return _inner.Process(baseBlock, suggestedBlocks, processingOptions, blockTracer, token);

        using ThreadInstructionCounter.Scope scope = ThreadInstructionCounter.BeginScope();
        return _inner.Process(baseBlock, suggestedBlocks, processingOptions, blockTracer, token);
    }

    private void OnBlocksProcessing(object? sender, BlocksProcessingEventArgs e)
    {
        _counting = ProcessingThread.IsBlockProcessingThread;
        if (!_counting) return;

        if (ThreadInstructionCounter.InScope && Interlocked.Exchange(ref s_armedLogged, 1) == 0)
        {
            if (ThreadInstructionCounter.TryRead(out _))
            {
                if (_logger.IsInfo) _logger.Info("EXPB-COUNT armed: user-space instructions and cycles per block");
            }
            else if (Interlocked.Exchange(ref s_errorLogged, 1) == 0 && _logger.IsWarn)
            {
                _logger.Warn($"EXPB-COUNT unavailable: {ThreadInstructionCounter.Error}");
            }
        }

    }

    private void OnBlockProcessing(object? sender, BlockEventArgs e)
    {
        if (!_counting) return;
        _executedRead = false;
        _judgedRead = false;
        _block = Window.Open();
    }

    private void OnTransactionsExecuted(Block _) =>
        _executedRead = _counting && _block.IsOnCurrentThread && ThreadInstructionCounter.TryRead(out _executed);

    private void OnInnerBlockExecuted(object? sender, BlockExecutedEventArgs e)
    {
        if (_counting) _judgedRead = _block.IsOnCurrentThread && ThreadInstructionCounter.TryRead(out _judged);
    }

    private void OnBlockProcessed(object? sender, BlockProcessedEventArgs e)
    {
        if (!_counting) return;
        if (!_block.TryStop(out ThreadInstructionCounter.Sample total, out string counts))
        {
            // A failed read turns counting off for the rest of the run; say so once instead of going quiet.
            if (ThreadInstructionCounter.Error is { } error && Interlocked.Exchange(ref s_errorLogged, 1) == 0 && _logger.IsWarn)
                _logger.Warn($"EXPB-COUNT stopped: {error}");
            return;
        }
        if (!_logger.IsInfo) return;

        ThreadInstructionCounter.Sample start = _block.Start;
        string split = _executedRead && _judgedRead
            ? $" exec={_executed.Instructions - start.Instructions}" +
              $" roots={_judged.Instructions - _executed.Instructions}" +
              $" commit={start.Instructions + total.Instructions - _judged.Instructions}" +
              $" cyc={_executed.Cycles - start.Cycles}/{_judged.Cycles - _executed.Cycles}/{start.Cycles + total.Cycles - _judged.Cycles}"
            : string.Empty;
        Block block = e.Block;
        _logger.Info($"EXPB-COUNT block={block.Number} txs={block.Transactions.Length} gas={block.GasUsed} {counts}{split}");
    }

    private void OnBranchProcessingCompleted(object? sender, BranchProcessingCompletedEventArgs e)
    {
        if (!_counting) return;
        _counting = false;
    }

    /// <summary>Counter readings and runtime counts at a block window's start, on the thread that opened it.</summary>
    private readonly struct Window
    {
        private readonly long _allocated;
        private readonly int _gen0;
        private readonly int _gen1;
        private readonly int _gen2;
        private readonly int _threadId;
        private readonly long _jitMethods;

        private Window(ThreadInstructionCounter.Sample start)
        {
            Start = start;
            _allocated = GC.GetAllocatedBytesForCurrentThread();
            _gen0 = GC.CollectionCount(0);
            _gen1 = GC.CollectionCount(1);
            _gen2 = GC.CollectionCount(2);
            _threadId = Environment.CurrentManagedThreadId;
            _jitMethods = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
        }

        public ThreadInstructionCounter.Sample Start { get; }

        public static Window Open() => ThreadInstructionCounter.TryRead(out ThreadInstructionCounter.Sample sample) ? new Window(sample) : default;

        public bool IsOnCurrentThread => _threadId != 0 && _threadId == Environment.CurrentManagedThreadId;

        /// <summary>The window's deltas and their log fields; false when it never started or ends on another thread.</summary>
        public bool TryStop(out ThreadInstructionCounter.Sample total, out string counts)
        {
            total = default;
            counts = string.Empty;
            if (!IsOnCurrentThread || !ThreadInstructionCounter.TryRead(out ThreadInstructionCounter.Sample end)) return false;

            total = end - Start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - _allocated;
            // gc: collections that ran inside the window; mux: whether the kernel multiplexed the counters; jit:
            // methods this thread compiled. Any of them non-zero makes the block's counts unrepresentative.
            counts = $"instr={total.Instructions} cycles={total.Cycles} alloc={allocated} " +
                $"gc={GC.CollectionCount(0) - _gen0}/{GC.CollectionCount(1) - _gen1}/{GC.CollectionCount(2) - _gen2} " +
                $"mux={(total.Multiplexed ? 1 : 0)} jit={System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true) - _jitMethods}";
            return true;
        }
    }

    public event EventHandler<BlockExecutedEventArgs>? BlockExecuted
    {
        add => _inner.BlockExecuted += value;
        remove => _inner.BlockExecuted -= value;
    }

    public event EventHandler<BlockProcessedEventArgs>? BlockProcessed
    {
        add => _inner.BlockProcessed += value;
        remove => _inner.BlockProcessed -= value;
    }

    public event EventHandler<BlocksProcessingEventArgs>? BlocksProcessing
    {
        add => _inner.BlocksProcessing += value;
        remove => _inner.BlocksProcessing -= value;
    }

    public event EventHandler<BlockEventArgs>? BlockProcessing
    {
        add => _inner.BlockProcessing += value;
        remove => _inner.BlockProcessing -= value;
    }

    public event EventHandler<BranchProcessingCompletedEventArgs>? BranchProcessingCompleted
    {
        add => _inner.BranchProcessingCompleted += value;
        remove => _inner.BranchProcessingCompleted -= value;
    }

    public void Dispose()
    {
        _inner.BlocksProcessing -= OnBlocksProcessing;
        _inner.BlockProcessing -= OnBlockProcessing;
        _inner.BlockExecuted -= OnInnerBlockExecuted;
        _inner.BlockProcessed -= OnBlockProcessed;
        _inner.BranchProcessingCompleted -= OnBranchProcessingCompleted;
        if (_blockProcessor is not null) _blockProcessor.TransactionsExecuted -= OnTransactionsExecuted;
        // The container owns the decorated instance; disposing it here would double-dispose.
    }
}
