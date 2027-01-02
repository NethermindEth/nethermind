// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.State;
using Nethermind.State.OverridableEnv;
using Nethermind.Trie;

namespace Nethermind.JsonRpc.Modules.DebugModule;

internal sealed class TraceChainBlockExecutor(
    IOverridableEnv<GethStyleTracer.BlockProcessingComponents> environment,
    ISpecProvider specProvider)
{
    internal TraceChainTransaction?[] Trace(Block block, TraceChainOptions options, GethTraceOptions effective, CancellationToken token)
    {
        if (block.Transactions.Length == 0) return [];
        using Scope<GethStyleTracer.BlockProcessingComponents> scope = environment.BuildAndOverrideAtTarget(block.Header);
        GethTraceDeadlineScope cancellation = new() { External = token, DeferStartUntilSetupCompletes = true };
        GethTraceOptions tracerOptions = effective with
        {
            DeadlineScope = cancellation,
            CollectCompletedTransactions = true
        };
        IBlockTracer<GethLikeTxTrace> inner;
        try
        {
            if (string.IsNullOrEmpty(tracerOptions.Tracer))
            {
                inner = new GethLikeBlockMemoryTracer(tracerOptions, specProvider)
                {
                    MaxRetainedBytes = tracerOptions.Limit > 0 ? tracerOptions.Limit : null
                };
            }
            else
            {
                BlockLogIndex? logIndex = GethStyleTracer.WantsLogIndex(tracerOptions) ? new() : null;
                inner = GethStyleTracer.CreateOptionsTracer(block.Header, tracerOptions, scope.Component.WorldState, specProvider,
                    logIndex is null ? null : (_, _) => logIndex, token);
            }
        }
        catch (Exception exception) when (!token.IsCancellationRequested && !MustStopReplay(exception))
        {
            TraceChainTransaction?[] failed = new TraceChainTransaction?[block.Transactions.Length];
            failed[0] = new(block.Transactions[0].Hash!, null, exception.Message);
            return failed;
        }
        using TraceChainBlockTracer tracer = new(block, inner, options, token, cancellation);
        Exception? failure = null;
        try
        {
            scope.Component.BlockchainProcessor.Process(block, TraceProcessingOptions.ReadOnlyReplay,
                TransactionTraceBoundary.WrapAt(tracer, block.Transactions[^1].Hash, block.Transactions.Length - 1), token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested && tracer.TransactionIndex >= 0 && !MustStopReplay(exception))
        {
            // Geth traceChain stops at the first failed transaction, preserving prior results and null tail entries.
            failure = tracer.TransactionTimedOut ? new TimeoutException("execution timeout") : exception;
        }
        return tracer.TakeResult(failure);
    }

    internal static bool MustStopReplay(Exception? exception)
    {
        while (exception is not null)
        {
            if (exception is StateUnavailableException or MissingTrieNodeException or ConcurrencyLimitReachedException or LimitExceededException) return true;
            if (exception is AggregateException aggregate)
            {
                foreach (Exception cause in aggregate.InnerExceptions)
                    if (MustStopReplay(cause)) return true;
                return false;
            }
            exception = exception.InnerException;
        }
        return false;
    }
}

internal sealed class TraceChainBlockTracer(Block block, IBlockTracer<GethLikeTxTrace> inner,
    TraceChainOptions? options = null, CancellationToken token = default, GethTraceDeadlineScope? cancellation = null) : IBlockTracer, IDisposable
{
    private GethTraceDeadline? _transactionCancellation;
    private int _nextTransaction;
    private bool _transferred;
    internal int TransactionIndex { get; private set; } = -1;
    internal bool TransactionTimedOut => _transactionCancellation?.Expired == true;

    public bool IsTracingRewards => inner.IsTracingRewards;

    public void StartNewBlockTrace(Block tracedBlock) => inner.StartNewBlockTrace(tracedBlock);

    public ITxTracer StartNewTxTrace(Transaction? transaction)
    {
        token.ThrowIfCancellationRequested();
        TransactionIndex = transaction is null ? -1 : _nextTransaction++;
        _transactionCancellation = new(token, options?.DeadlineClock);
        if (cancellation is not null) cancellation.Current = _transactionCancellation;
        ITxTracer tracer = inner.StartNewTxTrace(transaction);
        try
        {
            _transactionCancellation.Start(options?.ParseTimeout() ?? TimeSpan.FromSeconds(5));
            return tracer.WithCancellation(_transactionCancellation.Token);
        }
        catch
        {
            tracer.Dispose();
            throw;
        }
    }

    public void EndTxTrace()
    {
        _transactionCancellation?.Token.ThrowIfCancellationRequested();
        inner.EndTxTrace();
        _transactionCancellation?.Token.ThrowIfCancellationRequested();
        _transactionCancellation?.Dispose();
        if (TransactionTimedOut) throw new GethTraceDeadlineException();
        _transactionCancellation = null;
        if (cancellation is not null) cancellation.Current = null;
        TransactionIndex = -1;
    }

    public void EndBlockTrace() => inner.EndBlockTrace();

    public void ReportReward(Address author, string rewardType, UInt256 rewardValue) => inner.ReportReward(author, rewardType, rewardValue);

    internal TraceChainTransaction?[] TakeResult(Exception? failure)
    {
        TraceChainTransaction?[] result = new TraceChainTransaction?[block.Transactions.Length];
        int index = 0;
        foreach (GethLikeTxTrace trace in inner.BuildResult())
        {
            if (failure is not null && index >= TransactionIndex)
                trace.Dispose();
            else
                result[index] = new(block.Transactions[index].Hash!, trace, null);
            index++;
        }
        if (failure is not null)
            result[TransactionIndex] = new(block.Transactions[TransactionIndex].Hash!, null, failure.Message);
        _transferred = true;
        return result;
    }

    public void Dispose()
    {
        _transactionCancellation?.Dispose();
        if (cancellation is not null) cancellation.Current = null;
        try
        {
            if (!_transferred && inner is not GethLikeBlockMuxTracer)
                foreach (GethLikeTxTrace trace in inner.BuildResult()) trace.Dispose();
        }
        finally
        {
            inner.TryDispose();
        }
    }
}
