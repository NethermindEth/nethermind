// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Cpu;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Core.Specs;
using Nethermind.Merge.Plugin.Data;
using Nethermind.State.Proofs;
using ValidationResult = Nethermind.Merge.Plugin.Data.ValidationResult;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>
/// Owns decoding work and the worker budget for one payload-processing invocation.
/// </summary>
internal sealed class ExecutionPayloadPreparation : IDisposable, ExecutionPayload.ITransactionRootSource
{
    private const int MinTxsForBackgroundRoot = 32;

    private readonly ExecutionPayload _payload;
    private readonly byte[][] _encodedTransactions;
    private ParallelUnbalancedWork.BackgroundWork? _txRootWork;
    private Hash256? _txRoot;
    private CancellationTokenSource? _pendingSenderRecovery;

    public ParallelUnbalancedWork.WorkerGroup Workers { get; } = new(RuntimeInformation.ProcessorCount);

    internal PayloadStatePrefetch? StatePrefetch { get; }
    internal ParallelUnbalancedWork.WorkerScope Enter() => Workers.Enter();

    public ExecutionPayloadPreparation(ExecutionPayload payload, PayloadTransactions? committed = null, bool deferRoot = false)
    {
        _payload = payload;
        StatePrefetch = committed?.StatePrefetch;
        payload.PreparedWithdrawals = committed?.Withdrawals;
        _encodedTransactions = payload.Transactions;
        if (committed?.Matches(_encodedTransactions) == true) payload.TransactionsRoot = committed.Root;
        if (!deferRoot) StartRoot();
    }

    internal bool StartedSenderRecovery { get; private set; }

    internal CancellationToken SenderRecoveryToken => (_pendingSenderRecovery ??= new()).Token;

    internal ValidationResult ValidateParams(IExecutionPayloadParams parameters, IReleaseSpec spec, int version,
        PayloadTransactionCountGuard? guard, Action startRecovery, out string? error, out Hash256? latestValidHash)
    {
        using ParallelUnbalancedWork.WorkerScope workers = Workers.Enter();
        // V4 can hash the wire bytes during decode. Sender recovery needs the decoded transactions.
        if (version == EngineApiVersions.NewPayload.V4)
            return parameters.ValidateParams(spec, version, guard, out error, out latestValidHash, StartRoot);

        ValidationResult result = parameters.ValidateParams(spec, version, guard, out error, out latestValidHash, () =>
        {
            StartRoot();
            startRecovery();
            StartedSenderRecovery = true;
        });
        // Cached and deferred lists skip the decode callback.
        if (result == ValidationResult.Success && !StartedSenderRecovery) StartRoot();
        return result;
    }

    private void StartRoot()
    {
        if (_txRootWork is null && _payload.TransactionsRoot is null && _encodedTransactions.Length >= MinTxsForBackgroundRoot && !RuntimeInformation.IsSingleProcessor)
        {
            using ParallelUnbalancedWork.WorkerScope workers = Workers.Enter();
            _txRootWork = ParallelUnbalancedWork.BackgroundFor(0, 1, ParallelUnbalancedWork.DefaultOptions,
                _ => _txRoot = TxTrie.CalculateRoot(_encodedTransactions));
        }
    }

    public Result<Block> TryGetBlock()
    {
        using ParallelUnbalancedWork.WorkerScope workers = Workers.Enter();
        Result<Transaction[]> transactions = _payload.TryGetTransactions();
        if (transactions.IsError)
        {
            _txRootWork?.Dispose();
            return transactions.Error;
        }

        if (_txRootWork is null) return _payload.TryGetBlock();

        // Let block construction compute the withdrawals root before joining the transaction trie worker.
        _payload.PendingRoot = this;
        try { return _payload.TryGetBlock(); }
        finally { _payload.PendingRoot = null; }
    }

    Hash256? ExecutionPayload.ITransactionRootSource.GetTransactionsRoot(byte[][] transactions)
    {
        if (!ReferenceEquals(_encodedTransactions, transactions))
        {
            _txRootWork!.Dispose();
            return null;
        }
        _txRootWork!.WaitForCompletion();
        return _txRoot;
    }

    /// <summary>Transfers sender recovery to the handler so it can continue after preparation is disposed.</summary>
    internal CancellationTokenSource TakeSenderRecovery()
    {
        CancellationTokenSource? recovery = _pendingSenderRecovery;
        _pendingSenderRecovery = null;
        return recovery ?? new();
    }

    public void Dispose()
    {
        try { CancellationTokenExtensions.CancelDisposeAndClear(ref _pendingSenderRecovery); }
        finally { _txRootWork?.Dispose(); }
    }
}
