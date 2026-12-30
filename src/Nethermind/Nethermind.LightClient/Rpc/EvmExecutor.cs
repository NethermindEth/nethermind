// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Autofac;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Evm.Tracing;
using Nethermind.Facade;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.State.OverridableEnv;
using Nethermind.TxPool;

namespace Nethermind.LightClient.Rpc;

/// <summary>Executes calls against authenticated state, fetching missing state between clean EVM attempts.</summary>
internal sealed partial class EvmExecutor(IExecutionStateSource execution, ISpecProvider specs, ILogManager logs, TimeProvider? clock = null,
    ulong? secondsPerSlot = null, IWithdrawalProcessorFactory? withdrawalProcessorFactory = null,
    Module? executionRules = null) : IDisposable
{
    private const ulong GasCap = 10_000_000;
    private const int CodeCacheCapacity = 256;
    private const int MaxCallStateItems = 4096;
    private const int MaxParallelFills = 16;
    /// <summary>Last-seen entries hold only a value, without the verified entry's bookkeeping, so they weigh less.</summary>
    private const long LastSeenWeight = 128;
    private readonly BoundedMemoryCache _cache = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ICodeCache _codeCache = new StaticCodeCache(CodeCacheCapacity);
    private readonly IContainer _processing = CreateExecutionBuilder(specs, logs, executionRules)
        .AddScoped<CodeOverrideStore>()
        .AddDecorator<ICodeInfoRepository, OverridableCodeInfoRepository>()
        .AddScoped<IOverridableCodeInfoRepository, ICodeInfoRepository>(static codes => (OverridableCodeInfoRepository)codes)
        .AddScoped<SingleCallRequestState>()
        .BindScoped<IBlobBaseFeeOverrideProvider, SingleCallRequestState>()
        .AddDecorator<ITransactionProcessor.IBlobBaseFeeCalculator, BlobBaseFeeOverrideCalculatorDecorator>()
        .Build();
    private readonly SemaphoreSlim _slots = new(4);
    private readonly Nethermind.Logging.ILogger _logger = logs.GetClassLogger<EvmExecutor>();

    internal bool SupportsBlockExecution { get; } = executionRules is null;

    internal Task<string> ExecuteAsync(VerifiedHead head, TransactionForRpc request, bool estimateGas, CancellationToken cancellationToken,
        Dictionary<Address, AccountOverride>? stateOverrides = null, BlockOverride? blockOverrides = null) =>
        ExecuteSingleAsync<string>(head, request, estimateGas ? SingleCallKind.EstimateGas : SingleCallKind.Call,
            stateOverrides, blockOverrides, estimateGas ? EstimateGas : RunCall, TimeSpan.FromSeconds(60), cancellationToken);

    private enum SingleCallKind { Call, EstimateGas, AccessList, TraceCall }

    private delegate T SingleCallOperation<T>(ITransactionProcessor processor, IWorldState state, Transaction tx,
        TransactionForRpc request, in BlockExecutionContext context, CancellationToken token);

    private async Task<T> ExecuteSingleAsync<T>(VerifiedHead head, TransactionForRpc request, SingleCallKind kind,
        Dictionary<Address, AccountOverride>? stateOverrides, BlockOverride? blockOverrides, SingleCallOperation<T> run,
        TimeSpan timeLimit, CancellationToken cancellationToken)
    {
        if (BlockchainBridge.GetUnsupportedBlockOverrideError(blockOverrides) is { } error) throw new RpcException(-32602, error);
        if (blockOverrides?.GasLimit > long.MaxValue) throw new RpcException(-32602, "Block gas limit exceeds the supported range.");
        if (stateOverrides?.Count > 128) throw new RpcException(-32602, "At most 128 account overrides are supported.");
        bool trace = _logger.IsDebug;
        using Activity? diagnostic = trace
            ? new Activity("LightClientCall").SetIdFormat(ActivityIdFormat.W3C).Start() : null;
        if (trace)
        {
            string operation = kind switch
            {
                SingleCallKind.Call => "call",
                SingleCallKind.EstimateGas => "estimateGas",
                SingleCallKind.AccessList => "createAccessList",
                _ => "traceCall",
            };
            _logger.Debug($"LC call id={diagnostic?.Id} parent={diagnostic?.ParentId} operation={operation} block={head.BlockHash} number={head.Number} stateRoot={head.StateRoot}");
        }
        using CancellationTokenSource timeout = new(timeLimit, _clock);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        CancellationToken token = deadline.Token;
        long admissionStart = trace ? Stopwatch.GetTimestamp() : 0;
        bool returned = false;
        try
        {
            T result = await ExecuteCoreAsync(head, request, kind, stateOverrides, blockOverrides, run, trace, token);
            returned = true;
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RpcException(-32002, "Execution request timed out.");
        }
        finally
        {
            if (trace)
                _logger.Debug($"LC call id={diagnostic?.Id} phase=completion outcome={(returned ? "completed" : "failed")} elapsedMs={Stopwatch.GetElapsedTime(admissionStart).TotalMilliseconds:F3}");
        }
    }

    internal async Task ValidateFrameAdmissionAsync(VerifiedHead head, MempoolTransaction mempoolTransaction, BlockHeader contextHeader,
        IReleaseSpec spec, CancellationToken cancellationToken, bool requireReady = false)
    {
        Transaction transaction = mempoolTransaction.Transaction;
        if (FrameTxValidation.ValidationWorkGas(transaction) > TxPoolConfig.DefaultFrameTxMaxVerifyGas
            || FrameTxValidation.ValidationWorkStateGas(transaction) > 500_000)
            throw new RpcException(-32003, "Frame validation prefix exceeds the bounded public-mempool work limit.");
        if (!FrameTxValidation.HasRecognizedValidationPrefix(transaction))
            throw new RpcException(-32003, "Frame validation prefix is not recognized by the public mempool.");
        if (FrameTxValidation.HasVerifyFrameAfterPrefix(transaction))
            throw new RpcException(-32003, "Frame transaction has a VERIFY frame after its validation prefix.");
        bool trace = _logger.IsDebug;
        using Activity? diagnostic = trace
            ? new Activity("LightClientCall").SetIdFormat(ActivityIdFormat.W3C).Start() : null;
        if (trace)
            _logger.Debug($"LC call id={diagnostic?.Id} parent={diagnostic?.ParentId} operation=frame-admission block={head.BlockHash} number={head.Number} stateRoot={head.StateRoot}");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60), _clock);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        CancellationToken token = deadline.Token;
        long admissionStart = trace ? Stopwatch.GetTimestamp() : 0;
        bool returned = false;
        try
        {
            BlockHeader header = await GetHeaderAsync(head, trace, token);
            // A validation prefix can deposit code that is rolled back, so its code cache must not escape admission.
            StaticCodeCache codeCache = new(CodeCacheCapacity);
            for (int attempt = 0; attempt < 128; attempt++)
            {
                token.ThrowIfCancellationRequested();
                MissingCallState missingState;
                await EnterExecutionAsync(trace, token);
                try
                {
                    using ILifetimeScope environment = CreateExecutionScope(head, codeCache);
                    IWorldState state = environment.Resolve<IWorldState>();
                    if (!state.TryBeginScope(header, out IDisposable? scope)) throw new RpcException(-32000, "Verified state is unavailable.");
                    using (scope)
                    {
                        long executionStart = trace ? Stopwatch.GetTimestamp() : 0;
                        bool filling = false;
                        bool completed = false;
                        try
                        {
                            if (transaction.NonceKeys is { } keys)
                            {
                                foreach (UInt256 key in keys)
                                    ExecutionData.ValidateRelayNonce(transaction.Nonce, KeyedNonceManager.CurrentNonceSeq(state, transaction.SenderAddress!, key), requireReady);
                            }
                            else
                            {
                                Address sender = transaction.SenderAddress!;
                                ulong expected = state.GetNonce(sender);
                                if (requireReady)
                                    expected = execution.GetPendingAccount(sender, new Account(expected, state.GetBalance(sender)), transaction.Nonce).Nonce;
                                ExecutionData.ValidateRelayNonce(transaction.Nonce, expected, requireReady);
                            }
                            ITransactionProcessor processor = environment.Resolve<ITransactionProcessor>();
                            BlockExecutionContext context = new(contextHeader, spec);
                            processor.SetBlockExecutionContext(in context);
                            using FrameTxValidationTracer tracer = new(transaction.SenderAddress!, Eip8141Constants.ExpiryVerifierAddress,
                                state, spec, token: token, maxVerifyGas: TxPoolConfig.DefaultFrameTxMaxVerifyGas);
                            TransactionResult result;
                            try
                            {
                                result = processor.Process(transaction, tracer,
                                    ExecutionOptions.Restore | ExecutionOptions.FrameValidationPrefixOnly);
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested && tracer.Violated)
                            {
                                throw new RpcException(-32003, tracer.ViolationReason!);
                            }
                            if (!result || tracer.Violated || tracer.Payer is null)
                                throw new RpcException(-32003, tracer.ViolationReason ?? result.GetErrorMessage(null) ?? "Frame validation prefix failed.");
                            mempoolTransaction.PayerAddress = tracer.Payer;
                            completed = true;
                            returned = true;
                            return;
                        }
                        catch (MissingCallState missing)
                        {
                            filling = true;
                            if (trace)
                                _logger.Debug($"LC call id={Activity.Current?.Id} phase=execution attempt={attempt + 1} outcome=missing kind={missing.Kind} elapsedMs={Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds:F3}");
                            missingState = missing;
                        }
                        finally
                        {
                            if (trace && !filling)
                                _logger.Debug($"LC call id={Activity.Current?.Id} phase=execution attempt={attempt + 1} outcome={(completed ? "completed" : "failed")} elapsedMs={Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds:F3}");
                        }
                    }
                }
                finally { _slots.Release(); }
                await FillAsync(head, missingState, trace, token);
            }
            throw new RpcException(-32000, "Frame validation accessed too many distinct authenticated state items.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RpcException(-32002, "Execution request timed out.");
        }
        finally
        {
            if (trace)
                _logger.Debug($"LC call id={diagnostic?.Id} phase=completion outcome={(returned ? "completed" : "failed")} elapsedMs={Stopwatch.GetElapsedTime(admissionStart).TotalMilliseconds:F3}");
        }
    }

    private async Task EnterExecutionAsync(bool trace, CancellationToken token)
    {
        long started = trace ? Stopwatch.GetTimestamp() : 0;
        bool admitted = false;
        try
        {
            await _slots.WaitAsync(token);
            admitted = true;
        }
        finally
        {
            if (trace)
                _logger.Debug($"LC call id={Activity.Current?.Id} phase=admission admitted={admitted} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3}");
        }
    }

    private ILifetimeScope CreateExecutionScope(VerifiedHead head, ICodeCache? codeCache = null, bool traceCall = false,
        CallMisses? misses = null) =>
        _processing.BeginLifetimeScope(new ExecutionState(head, _cache,
            misses is null ? codeCache ?? _codeCache : new SpeculativeCodeCache(codeCache ?? _codeCache), TraceCall: traceCall, Misses: misses));

    private static ContainerBuilder CreateExecutionBuilder(ISpecProvider specs, ILogManager logs, Module? executionRules = null)
    {
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TransactionProcessingModule(initialAccountCapacity: 32))
            .AddSingleton<ISpecProvider>(specs)
            .AddSingleton<ILogManager>(logs)
            .AddScoped<IWorldStateScopeProvider, ILifetimeScope>(static scope =>
            {
                ExecutionState context = (ExecutionState)scope.Tag;
                return new CallState(context.Head, context.Cache, context.Misses);
            })
            .AddScoped<IBlockhashProvider, ILifetimeScope>(static scope =>
            {
                ExecutionState context = (ExecutionState)scope.Tag;
                return new VerifiedBlockhashes(context.Head, context.Cache, context.SimulatedHashes, context.TraceCall);
            })
            .AddScoped<ICodeCache, ILifetimeScope>(static scope => ((ExecutionState)scope.Tag).CodeCache);
        if (executionRules is not null) builder.RegisterModule(executionRules);
        return builder;
    }

    /// <param name="SimulatedHashes">The hashes of the blocks simulated so far on top of <paramref name="Head"/>, by number.</param>
    /// <param name="Misses">When set, missing state reads as a placeholder and is recorded here; see <see cref="CallMisses"/>.</param>
    private sealed record ExecutionState(VerifiedHead Head, BoundedMemoryCache Cache, ICodeCache CodeCache,
        IReadOnlyDictionary<ulong, Hash256>? SimulatedHashes = null, bool TraceCall = false, CallMisses? Misses = null);

    private async Task<T> ExecuteCoreAsync<T>(VerifiedHead head, TransactionForRpc model, SingleCallKind kind,
        Dictionary<Address, AccountOverride>? stateOverrides, BlockOverride? blockOverrides, SingleCallOperation<T> run,
        bool trace, CancellationToken token)
    {
        BlockHeader header = await GetHeaderAsync(head, trace, token);
        BlockHeader callHeader = header.Clone();
        bool noBaseFee = !model.ShouldSetBaseFee();
        blockOverrides?.ApplyOverrides(callHeader);
        // Number overrides clear ParentHash so the full-node path skips EIP-2935. Light-client calls never run
        // that system call; restore the base parent so BLOCKHASH(base - 1) still resolves.
        callHeader.ParentHash ??= header.ParentHash;
        // An unpriced call runs at a zero base fee even when the block overrides set one, as on a full node.
        if (noBaseFee && kind != SingleCallKind.TraceCall) callHeader.BaseFeePerGas = 0;
        callHeader.IsPostMerge = true;
        // As on a full node, an estimate without a gas limit searches up to the overridden block's, capped by the RPC cap
        // at conversion. Frame estimates derive the limit from their frames.
        if (kind == SingleCallKind.EstimateGas && model.Gas is null or 0)
            model.Gas = model is FrameTransactionForRpc ? null : callHeader.GasLimit;
        IReleaseSpec spec = specs.GetSpec(callHeader);
        if (kind == SingleCallKind.AccessList && !spec.IsEip2930Enabled)
            throw new RpcException(-32000, "Access lists are unavailable before Berlin.");
        if (StateOverrideValidation.GetError(stateOverrides, spec) is { } error) throw new RpcException(-32602, error.Message);
        if (kind == SingleCallKind.TraceCall && model is LegacyTransactionForRpc { ChainId: { } requestedChainId } && requestedChainId != specs.ChainId)
            throw new RpcException(-32000, $"chainId does not match node's (have={requestedChainId}, want={specs.ChainId})");
        Nethermind.Core.Result<Transaction> converted = kind == SingleCallKind.TraceCall
            ? model.ToTraceCallTransaction(spec, GasCap, callHeader.BaseFeePerGas)
            : BlobTransactionForRpc.WithZeroBlobFeeCapOmitted(model).ToCallTransaction(spec, GasCap);
        if (converted.IsError) throw new RpcException(-32602, converted.Error);
        if (noBaseFee && kind == SingleCallKind.TraceCall) callHeader.BaseFeePerGas = 0;
        Transaction tx = converted.Data;
        tx.SenderAddress ??= Address.Zero;
        tx.Hash = tx.Type <= TxType.FrameTx ? null : tx.CalculateHash();
        FrameTransactionForRpc? frameRequest = kind != SingleCallKind.TraceCall && model is FrameTransactionForRpc frame && frame.NeedsFrameGas()
            ? frame : null;
        (bool[] fillExecution, bool[] fillState) = frameRequest?.PrepareFrameGasEstimation(tx, spec) ?? ([], []);
        bool zeroBlobFee = tx.CarriesBlobs && (tx.MaxFeePerBlobGas ?? UInt256.Zero).IsZero;
        if (zeroBlobFee) tx.MaxFeePerBlobGas = UInt256.Zero;
        UInt256? blobFeeOverride = zeroBlobFee ? UInt256.Zero : blockOverrides?.BlobBaseFee;
        callHeader.BlobGasUsed = BlobGasCalculator.CalculateBlobGas(tx);
        ICodeCache? codeCache = stateOverrides is { Count: > 0 } ? new StaticCodeCache(CodeCacheCapacity) : null;
        StatePrefetch? prefetch = null;
        CallMisses misses = new() { Sender = tx.SenderAddress };
        int requested = 0;
        // Searches execute the call many times; a single run records the state they read, so a search starts only once it reads none.
        // Frame estimation does not run the frames as one call, so a call cannot predict what it reads.
        bool discovered = kind is not (SingleCallKind.EstimateGas or SingleCallKind.AccessList) || tx.Type == TxType.FrameTx;
        try
        {
            for (int attempt = 0; attempt < 128; attempt++)
            {
                token.ThrowIfCancellationRequested();
                MissingCallState? missingState = null;
                Exception? discarded = null;
                misses.Clear();
                await EnterExecutionAsync(trace, token);
                try
                {
                    using ILifetimeScope environment = CreateExecutionScope(head, codeCache, traceCall: kind == SingleCallKind.TraceCall, misses);
                    if (blobFeeOverride is { } fee) environment.Resolve<SingleCallRequestState>().BlobBaseFeeOverride = fee;
                    IWorldState state = environment.Resolve<IWorldState>();
                    if (!state.TryBeginScope(header, out IDisposable? scope)) throw new RpcException(-32000, "Verified state is unavailable.");
                    using (scope)
                    {
                        long executionStart = trace ? Stopwatch.GetTimestamp() : 0;
                        bool filling = false;
                        bool completed = false;
                        try
                        {
                            if (stateOverrides is { Count: > 0 })
                            {
                                IOverridableCodeInfoRepository codes = environment.Resolve<IOverridableCodeInfoRepository>();
                                state.ApplyStateOverrides(codes, stateOverrides, spec, callHeader.Number, merkleize: false);
                            }
                            FrameTransactionForRpc.ResolveCallNonce(tx, state, spec, model as FrameTransactionForRpc);
                            ITransactionProcessor processor = environment.Resolve<ITransactionProcessor>();
                            BlockExecutionContext context = blobFeeOverride is { } overriddenFee ? new(callHeader, spec, overriddenFee) : new(callHeader, spec);
                            if (!discovered)
                            {
                                processor.CallAndRestore(tx, in context, new CallOutputTracer().WithCancellation(token));
                                discovered = misses.Count == 0;
                            }
                            if (discovered)
                            {
                                Transaction attemptTx = frameRequest is not null
                                    ? FillFrameGas(processor, state, tx, frameRequest, in context, fillExecution, fillState, token)
                                    : tx;
                                T result = run(processor, state, attemptTx, model, in context, token);
                                // A pass that read unauthenticated placeholders only discovers state; its result is discarded.
                                if (misses.Count == 0)
                                {
                                    completed = true;
                                    return result;
                                }
                                if (result is IDisposable discardedResult) discardedResult.Dispose();
                            }
                            filling = true;
                        }
                        catch (MissingCallState missing)
                        {
                            filling = true;
                            missingState = missing;
                        }
                        catch (Exception exception) when (misses.Count > 0 && !token.IsCancellationRequested)
                        {
                            filling = true;
                            discarded = exception;
                        }
                        finally
                        {
                            if (trace && filling)
                                _logger.Debug($"LC call id={Activity.Current?.Id} phase=execution attempt={attempt + 1} outcome=missing kind={misses.FirstKind ?? missingState?.Kind} accounts={misses.Accounts.Count} slots={misses.Slots.Count} codes={misses.Codes.Count} elapsedMs={Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds:F3}{(discarded is null ? "" : $" discarded={discarded.GetType().Name}: {discarded.Message}")}");
                            else if (trace)
                                _logger.Debug($"LC call id={Activity.Current?.Id} phase=execution attempt={attempt + 1} outcome={(completed ? "completed" : "failed")} elapsedMs={Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds:F3}");
                        }
                    }
                }
                finally { _slots.Release(); }
                StateItem first = misses.First ?? StateItem.Of(missingState!);
                // Every read before a pass's first miss was authenticated, so the verified execution reads that item too:
                // only a proof it needs can fail the call. A proof only a placeholder-driven branch read cannot.
                if (misses.Failures.TryGetValue(first, out ExceptionDispatchInfo? failure)) failure.Throw();
                bool fillAborted = missingState is not null && !misses.Failures.ContainsKey(StateItem.Of(missingState));
                requested += misses.FillableCount + (fillAborted ? 1 : 0);
                if (requested > MaxCallStateItems) break;
                if (attempt == 0 && codeCache is null)
                    prefetch = StartPrefetch(head, tx, spec, first.Kind, trace, token);
                await FillMissesAsync(head, misses, fillAborted ? missingState : null, trace, token, prefetch, retryPrefetchFailure: attempt != 0);
            }
            throw new RpcException(-32000, "Execution accessed too many distinct state items.");
        }
        finally
        {
            if (prefetch is not null) await prefetch.DisposeAsync();
        }
    }

    private static Transaction FillFrameGas(ITransactionProcessor processor, IWorldState state, Transaction tx,
        FrameTransactionForRpc model, in BlockExecutionContext context, bool[] fillExecution, bool[] fillState, CancellationToken token)
    {
        GasEstimator estimator = new(processor, state);
        Func<ulong, UInt256>? maxFeeAt = model.MaxFee is null
            ? maxGas => model.PerGasBudget(tx, maxGas).GetValueOrDefault() : null;
        Result<TxFrame[]> filled = estimator.EstimateFrameGas(tx, context, fillExecution, fillState, GasCap,
            GasEstimator.DefaultErrorMargin, maxFeeAt, token, out bool reverted);
        if (filled.IsError) throw new RpcException(reverted ? 3 : -32000, reverted ? "execution reverted" : filled.Error);

        // A retry after fetching authenticated state must start without the previous attempt's limits or gas memo.
        Transaction attempt = new();
        tx.CopyTo(attempt);
        attempt.Frames = filled.Data;
        attempt.GasLimit = FrameTxValidation.TotalGasLimit(attempt.Frames);
        model.ApplyFeeBudget(attempt, context.Spec);
        return attempt;
    }

    private static string EstimateGas(ITransactionProcessor processor, IWorldState state, Transaction tx,
        TransactionForRpc model, in BlockExecutionContext context, CancellationToken token)
    {
        GasEstimator estimator = new(processor, state);
        GasEstimation estimation = estimator.Estimate(tx, in context, gasCap: GasCap, token: token);
        if (estimation.Reverted)
            throw new RpcException(3, TransactionSubstate.BuildRevertMessage(estimation.RevertData ?? [], estimation.Error),
                (estimation.RevertData ?? []).ToHexString(withZeroX: true));
        if (estimation.Error is not null)
            throw new RpcException(-32000, estimation.Error);
        return $"0x{estimation.Gas:x}";
    }

    private static string RunCall(ITransactionProcessor processor, IWorldState state, Transaction tx,
        TransactionForRpc request, in BlockExecutionContext context, CancellationToken token)
    {
        CallOutputTracer tracer = new();
        TransactionResult result = processor.CallAndRestore(tx, in context, tracer.WithCancellation(token));
        string? error = result.GetErrorMessage(tracer.Error);
        if (result.EvmExceptionType == EvmExceptionType.Revert)
            throw new RpcException(3, TransactionSubstate.BuildRevertMessage(tracer.ReturnValue ?? [], error),
                (tracer.ReturnValue ?? []).ToHexString(withZeroX: true));
        if (error is not null)
            throw new RpcException(-32000, error);
        return (tracer.ReturnValue ?? []).ToHexString(withZeroX: true);
    }

    private async Task<BlockHeader> GetHeaderAsync(VerifiedHead head, bool trace, CancellationToken token)
    {
        object key = (head.BlockHash, "header");
        if (_cache.TryGetValue(key, out BlockHeader? cached))
        {
            if (trace) _logger.Debug($"LC call id={Activity.Current?.Id} phase=header source=cache");
            return cached!;
        }
        long headerStart = trace ? Stopwatch.GetTimestamp() : 0;
        bool verified = false;
        try
        {
            BlockHeader header = await execution.GetHeaderAsync(head, token);
            if (header.Hash != head.BlockHash || header.Number != head.Number || header.StateRoot != head.StateRoot)
                throw new RpcException(-32000, "Execution header does not match verified finality.");
            _cache.Set(key, header, 2048);
            verified = true;
            return header;
        }
        finally
        {
            if (trace)
                _logger.Debug($"LC call id={Activity.Current?.Id} phase=header source=execution outcome={(verified ? "verified" : "failed")} elapsedMs={Stopwatch.GetElapsedTime(headerStart).TotalMilliseconds:F3}");
        }
    }

    /// <summary>Authenticates every account, slot and code one speculative pass missed, with bounded parallelism.</summary>
    /// <remarks>
    /// A slot whose account was missed too was read under that account's last-seen storage root. It waits for a later pass,
    /// which reads it under the authenticated account, if the call still reads it there. A failed proof is recorded in
    /// <see cref="CallMisses.Failures"/> rather than thrown, since the call may not need it, and is not requested again.
    /// </remarks>
    private async Task FillMissesAsync(VerifiedHead head, CallMisses misses, MissingCallState? aborted, bool trace,
        CancellationToken token, StatePrefetch? prefetch, bool retryPrefetchFailure)
    {
        (StateItem Item, Address? Owner)[] demands = new (StateItem, Address?)[misses.FillableCount];
        int count = 0;
        foreach (Address address in misses.Accounts) Add(new StateItem(MissingKind.Account, address), null);
        foreach ((Address address, UInt256 slot) in misses.Slots)
        {
            if (!misses.Accounts.Contains(address)) Add(new StateItem(MissingKind.Storage, address, slot), null);
        }
        foreach ((ValueHash256 codeHash, Address owner) in misses.Codes) Add(new StateItem(MissingKind.Code, CodeHash: codeHash), owner);

        int next = -1;
        Task[] workers = new Task[Math.Min(MaxParallelFills, count)];
        for (int i = 0; i < workers.Length; i++) workers[i] = WorkAsync();
        await Task.WhenAll(workers);
        if (aborted is not null) await FillOneAsync(StateItem.Of(aborted), aborted);

        void Add(StateItem item, Address? owner)
        {
            if (!misses.Failures.ContainsKey(item)) demands[count++] = (item, owner);
        }

        async Task WorkAsync()
        {
            int index;
            while ((index = Interlocked.Increment(ref next)) < count)
            {
                (StateItem item, Address? owner) = demands[index];
                await FillOneAsync(item, item.Kind switch
                {
                    MissingKind.Account => new MissingCallState(MissingKind.Account) { Address = item.Address },
                    MissingKind.Storage => new MissingCallState(MissingKind.Storage) { Address = item.Address, Slot = item.Slot },
                    _ => new MissingCallState(MissingKind.Code) { CodeHash = item.CodeHash, KnownAccounts = [owner!] },
                });
            }
        }

        async Task FillOneAsync(StateItem item, MissingCallState missing)
        {
            try { await FillAsync(head, missing, trace, token, prefetch, retryPrefetchFailure); }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                lock (misses.Failures) misses.Failures[item] = ExceptionDispatchInfo.Capture(exception);
            }
        }
    }

    private async Task FillAsync(VerifiedHead head, MissingCallState missing, bool trace, CancellationToken token,
        StatePrefetch? prefetch = null, bool retryPrefetchFailure = false)
    {
        long fillStart = trace ? Stopwatch.GetTimestamp() : 0;
        bool filled = false;
        try
        {
            if (prefetch?.GetPending(missing) is { } pending)
            {
                // The first miss starts a real demand. Later misses can have encountered an earlier speculative failure.
                if (retryPrefetchFailure) await pending.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                else await pending.WaitAsync(token);
            }
            token.ThrowIfCancellationRequested();
            switch (missing.Kind)
            {
                case MissingKind.Account:
                    await GetAccountAsync(head, missing.Address!, token);
                    break;
                case MissingKind.Storage:
                    if (!_cache.TryGetValue((head.StateRoot, missing.Address!), out Account? owner) || owner is null)
                        throw new RpcException(-32000, "Account proof is unavailable for storage.");
                    await GetStorageAsync(head, missing.Address!, owner, missing.Slot, token);
                    break;
                case MissingKind.Code:
                    if (_cache.TryGetValue(missing.CodeHash, out byte[]? _)) break;
                    Account? codeOwner = null;
                    foreach (Address address in missing.KnownAccounts!)
                    {
                        if (_cache.TryGetValue((head.StateRoot, address), out Account? candidate)
                            && candidate is not null && candidate.CodeHash.ValueHash256 == missing.CodeHash)
                        {
                            codeOwner = candidate;
                            break;
                        }
                    }
                    if (codeOwner is null) throw new RpcException(-32000, "Code hash has no authenticated account.");
                    await GetCodeAsync(codeOwner, token);
                    break;
                case MissingKind.Blockhash:
                    ulong first = head.Number > 256 ? head.Number - 256 : 0;
                    Hash256[] hashes = await execution.GetAncestorHashesAsync(head, first, token);
                    _cache.Set((head.BlockHash, "ancestors"), (first, hashes), 256L + hashes.Length * 64L);
                    break;
            }
            filled = true;
        }
        finally
        {
            if (trace)
                _logger.Debug($"LC call id={Activity.Current?.Id} phase=fill kind={missing.Kind} count=1 outcome={(filled ? "filled" : "failed")} elapsedMs={Stopwatch.GetElapsedTime(fillStart).TotalMilliseconds:F3}");
        }
    }

    private async Task<Account> GetAccountAsync(VerifiedHead head, Address address, CancellationToken token)
    {
        object key = (head.StateRoot, address);
        if (_cache.TryGetValue(key, out Account? cached)) return cached!;
        Account account = await execution.GetAccountAsync(head, address, token);
        _cache.Set(key, account, 512);
        _cache.Set(new LastSeenAccount(address), account, LastSeenWeight);
        return account;
    }

    private async Task GetStorageAsync(VerifiedHead head, Address address, Account owner, UInt256 slot, CancellationToken token)
    {
        object key = (owner.StorageRoot, address, slot);
        if (_cache.TryGetValue(key, out UInt256 _)) return;
        UInt256 value = await execution.GetStorageAsync(head, address, owner, slot, token);
        _cache.Set(key, value, 512);
        _cache.Set(new LastSeenSlot(address, slot), value, LastSeenWeight);
    }

    private async Task GetCodeAsync(Account owner, CancellationToken token)
    {
        ValueHash256 key = owner.CodeHash.ValueHash256;
        if (_cache.TryGetValue(key, out byte[]? _)) return;
        byte[] code = await execution.GetCodeAsync(owner, token);
        _cache.Set(key, code, 256L + code.Length);
    }

    public void Dispose()
    {
        _processing.Dispose();
        _simulation.Dispose();
        if (_replay.IsValueCreated) _replay.Value.Dispose();
        _prefetchSlots.Dispose();
        _slots.Dispose();
        _cache.Dispose();
    }

    private enum MissingKind { Account, Storage, Code, Blockhash }

    private sealed class MissingCallState(MissingKind kind) : Exception
    {
        public MissingKind Kind { get; } = kind;
        public Address? Address { get; init; }
        public UInt256 Slot { get; init; }
        public ValueHash256 CodeHash { get; init; }
        public IReadOnlyList<Address>? KnownAccounts { get; init; }
    }

    /// <summary>An item of state a call reads: an account, a slot, code by hash, or the ancestor hashes.</summary>
    private readonly record struct StateItem(MissingKind Kind, Address? Address = null, UInt256 Slot = default, ValueHash256 CodeHash = default)
    {
        public static StateItem Of(MissingCallState missing) => missing.Kind switch
        {
            MissingKind.Account => new(MissingKind.Account, missing.Address),
            MissingKind.Storage => new(MissingKind.Storage, missing.Address, missing.Slot),
            MissingKind.Code => new(MissingKind.Code, CodeHash: missing.CodeHash),
            _ => new(missing.Kind),
        };
    }

    /// <summary>Accounts, slots and code one speculative execution pass read without an authenticated value.</summary>
    /// <remarks>
    /// The pass reads a missing account or slot as its value at the last head it was authenticated at, which most often still
    /// holds, so the pass follows the path the call takes. Without one, it reads a slot as zero, and an account other than the
    /// sender as a contract running <see cref="PlaceholderCode"/>, as it does missing code. Unlike absent code, that passes the
    /// code-size check Solidity makes before an external call, so a pass that iterates over contracts goes on to discover them
    /// all rather than stopping at the first.
    /// </remarks>
    private sealed class CallMisses
    {
        /// <summary>Returns 128 zero bytes.</summary>
        public static readonly byte[] PlaceholderCode = [0x60, 0x80, 0x60, 0x00, 0xf3];
        public static readonly ValueHash256 PlaceholderCodeHash = ValueKeccak.Compute(PlaceholderCode);
        public static readonly Account PlaceholderContract = new(0, 0, Keccak.EmptyTreeHash, new Hash256(PlaceholderCodeHash));
        /// <summary>The transaction sender, which reads as absent instead: a sender with code is not a valid transaction origin.</summary>
        public Address? Sender { get; init; }
        public HashSet<Address> Accounts { get; } = [];
        public HashSet<(Address Address, UInt256 Slot)> Slots { get; } = [];
        /// <summary>Missing code by hash, with an authenticated account that owns it.</summary>
        public Dictionary<ValueHash256, Address> Codes { get; } = [];
        /// <summary>The first item the pass missed; see <see cref="ExecuteCoreAsync{T}"/> for why it is read on the verified path.</summary>
        public StateItem? First { get; private set; }
        public MissingKind? FirstKind => First?.Kind;
        /// <summary>Items whose proof failed during this call, kept across its passes and not requested again.</summary>
        public Dictionary<StateItem, ExceptionDispatchInfo> Failures { get; } = [];
        public int Count => Accounts.Count + Slots.Count + Codes.Count;
        /// <summary>The items <see cref="FillMissesAsync"/> fills: all but failed items and the slots of accounts that were missed too.</summary>
        public int FillableCount
        {
            get
            {
                int count = 0;
                foreach (Address address in Accounts)
                {
                    if (!Failures.ContainsKey(new StateItem(MissingKind.Account, address))) count++;
                }
                foreach ((Address address, UInt256 slot) in Slots)
                {
                    if (!Accounts.Contains(address) && !Failures.ContainsKey(new StateItem(MissingKind.Storage, address, slot))) count++;
                }
                foreach (ValueHash256 codeHash in Codes.Keys)
                {
                    if (!Failures.ContainsKey(new StateItem(MissingKind.Code, CodeHash: codeHash))) count++;
                }
                return count;
            }
        }

        public void AddAccount(Address address) => Record(Accounts.Add(address), new StateItem(MissingKind.Account, address));
        public void AddSlot(Address address, in UInt256 slot) => Record(Slots.Add((address, slot)), new StateItem(MissingKind.Storage, address, slot));
        public void AddCode(in ValueHash256 codeHash, Address owner) =>
            Record(Codes.TryAdd(codeHash, owner), new StateItem(MissingKind.Code, CodeHash: codeHash));

        public void Clear()
        {
            Accounts.Clear();
            Slots.Clear();
            Codes.Clear();
            First = null;
        }

        private void Record(bool added, StateItem item)
        {
            if (added) First ??= item;
        }
    }

    /// <summary>The most recently authenticated value of an account, at any root; read only as a speculative placeholder.</summary>
    private readonly record struct LastSeenAccount(Address Address);

    /// <summary>The most recently authenticated value of a slot, under any storage root; read only as a speculative placeholder.</summary>
    private readonly record struct LastSeenSlot(Address Address, UInt256 Slot);

    /// <summary>Keeps the placeholder code a speculative pass read out of the shared code cache.</summary>
    /// <remarks>
    /// It declines placeholder bytes under any hash, including the code hash of a placeholder account that has no authenticated
    /// owner. An entry it declines is not stamped either, as <see cref="ICodeCache.Set"/> requires of a cache that does not store.
    /// </remarks>
    private sealed class SpeculativeCodeCache(ICodeCache inner) : ICodeCache
    {
        public CodeInfo? Get(in ValueHash256 codeHash) => inner.Get(in codeHash);

        public void Set(in ValueHash256 codeHash, CodeInfo codeInfo)
        {
            if (!codeInfo.CodeSpan.SequenceEqual(CallMisses.PlaceholderCode)) inner.Set(in codeHash, codeInfo);
        }

        public void Clear() => inner.Clear();
    }

    private sealed class CallState(VerifiedHead head, BoundedMemoryCache cache, CallMisses? misses = null) : IWorldStateScopeProvider
    {
        public bool HasRoot(BlockHeader? baseBlock) => baseBlock?.StateRoot == head.StateRoot;
        public bool HasStateForTargetBlock(BlockHeader targetBlock) => false;
        public bool TryBeginScopeAtTarget(BlockHeader targetBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
        {
            scope = null;
            return false;
        }
        public bool TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
        {
            scope = HasRoot(baseBlock) ? new Scope(head, cache, misses) : null;
            return scope is not null;
        }

        /// <remarks>
        /// Committed writes stay in the scope, over the authenticated state, so blocks simulated in one scope see the
        /// earlier blocks' changes. The scope never rehashes, so its root stays the authenticated base root and storage
        /// roots are not authoritative.
        /// </remarks>
        private sealed class Scope(VerifiedHead head, BoundedMemoryCache cache, CallMisses? misses) : IWorldStateScopeProvider.IScope, IWorldStateScopeProvider.ICodeDb
        {
            private readonly Dictionary<ValueHash256, byte[]> _newCode = [];
            private readonly HashSet<Address> _accounts = [];
            private readonly Dictionary<ValueHash256, Address> _codeOwners = [];
            private readonly Dictionary<Address, Account?> _writtenAccounts = [];
            private readonly Dictionary<Address, WrittenStorage> _writtenStorage = [];
            public Hash256 RootHash => head.StateRoot;
            public bool StorageRootsAreAuthoritative => false;
            public IWorldStateScopeProvider.ICodeDb CodeDb => this;
            public Account? Get(Address address)
            {
                _accounts.Add(address);
                return _writtenAccounts.TryGetValue(address, out Account? written) ? written : GetAuthenticated(address);
            }
            private Account? GetAuthenticated(Address address)
            {
                if (!cache.TryGetValue((head.StateRoot, address), out Account? account))
                {
                    if (misses is null) throw new MissingCallState(MissingKind.Account) { Address = address };
                    misses.AddAccount(address);
                    if (cache.TryGetValue(new LastSeenAccount(address), out Account? last)) return last == Account.TotallyEmpty ? null : last;
                    return address == misses.Sender ? null : CallMisses.PlaceholderContract;
                }
                if (misses is not null && account!.HasCode) _codeOwners.TryAdd(account.CodeHash.ValueHash256, address);
                return account == Account.TotallyEmpty ? null : account;
            }
            public void HintGet(Address address, Account? account) { }
            public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address)
            {
                _accounts.Add(address);
                _writtenStorage.TryGetValue(address, out WrittenStorage? written);
                // Slots the scope has not written still read the authenticated storage, unless the scope cleared it.
                Hash256? root = written?.Cleared == true ? null : GetAuthenticated(address)?.StorageRoot;
                return new Storage(address, root, cache, written, misses);
            }
            public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash)
            {
                if (_newCode.TryGetValue(codeHash, out byte[]? staged)) return staged;
                if (cache.TryGetValue(codeHash, out byte[]? code)) return code!;
                if (misses is not null && codeHash == CallMisses.PlaceholderCodeHash) return CallMisses.PlaceholderCode;
                if (misses is not null && FindCodeOwner(codeHash) is { } owner)
                {
                    misses.AddCode(codeHash, owner);
                    return CallMisses.PlaceholderCode;
                }
                // Code no authenticated account owns came from a placeholder account the pass already recorded as missing.
                if (misses is { Count: > 0 }) return CallMisses.PlaceholderCode;
                throw new MissingCallState(MissingKind.Code) { CodeHash = codeHash, KnownAccounts = [.. _accounts] };
            }
            private Address? FindCodeOwner(in ValueHash256 codeHash) => _codeOwners.GetValueOrDefault(codeHash);
            public IWorldStateScopeProvider.ICodeSetter BeginCodeWrite() => new CodeSetter(_newCode);
            public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum) => new WriteBatch(this);
            public void UpdateRootHash() { }
            public void Commit(ulong blockNumber) { }
            public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink? sink = null) => Task.CompletedTask;
            public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken) => throw new NotSupportedException();
            public void Dispose() { }

            private WrittenStorage GetOrCreateStorage(Address address)
            {
                if (!_writtenStorage.TryGetValue(address, out WrittenStorage? written))
                    _writtenStorage[address] = written = new();
                return written;
            }

            private sealed class WriteBatch(Scope scope) : IWorldStateScopeProvider.IWorldStateWriteBatch
            {
                public event EventHandler<IWorldStateScopeProvider.AccountUpdated>? OnAccountUpdated;
                public void Set(Address key, Account? account)
                {
                    scope._writtenAccounts[key] = account;
                    if (account is null) scope.GetOrCreateStorage(key).Clear();
                    OnAccountUpdated?.Invoke(this, new(key, account));
                }
                // Root commits create batches serially, then hand each worker a distinct account's storage.
                public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries) =>
                    new StorageWriteBatch(scope.GetOrCreateStorage(key));
                public void Dispose() { }
            }

            private sealed class StorageWriteBatch(WrittenStorage written) : IWorldStateScopeProvider.IStorageWriteBatch
            {
                public void Set(in UInt256 index, in UInt256 value) => written.Slots[index] = value;
                public void Clear() => written.Clear();
                public void Dispose() { }
            }
        }

        private sealed class WrittenStorage
        {
            public bool Cleared { get; private set; }
            public Dictionary<UInt256, UInt256> Slots { get; } = [];

            public void Clear()
            {
                Cleared = true;
                Slots.Clear();
            }
        }

        private sealed class Storage(Address address, Hash256? authenticatedRoot, BoundedMemoryCache cache, WrittenStorage? written,
            CallMisses? misses) : IWorldStateScopeProvider.IStorageTree
        {
            public Hash256 RootHash => written?.Cleared == true ? Keccak.EmptyTreeHash : authenticatedRoot ?? Keccak.EmptyTreeHash;
            public void Get(in UInt256 index, out UInt256 value)
            {
                if (written is not null && written.Slots.TryGetValue(index, out value)) return;
                Hash256 root = RootHash;
                if (root == Keccak.EmptyTreeHash) { value = UInt256.Zero; return; }
                if (!cache.TryGetValue((root, address, index), out value))
                {
                    if (misses is null) throw new MissingCallState(MissingKind.Storage) { Address = address, Slot = index };
                    misses.AddSlot(address, index);
                    if (!cache.TryGetValue(new LastSeenSlot(address, index), out value)) value = UInt256.Zero;
                }
            }
            public void HintSet(in UInt256 index) { }
        }

        private sealed class CodeSetter(Dictionary<ValueHash256, byte[]> code) : IWorldStateScopeProvider.ICodeSetter
        {
            public void Set(in ValueHash256 codeHash, ReadOnlySpan<byte> bytes) => code[codeHash] = bytes.ToArray();
            public void Dispose() { }
        }
    }

    private sealed class VerifiedBlockhashes(VerifiedHead head, BoundedMemoryCache cache,
        IReadOnlyDictionary<ulong, Hash256>? simulated, bool traceCall) : IBlockhashProvider, IStackIndependentBlockhashLookup
    {
        bool IStackIndependentBlockhashLookup.IsStackIndependent => true;

        public Hash256? GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec)
        {
            if (number >= currentBlock.Number) return null;
            ulong depth = currentBlock.Number - number;
            if (depth > 256) return null;
            if (simulated is null && currentBlock.Hash == head.BlockHash && currentBlock.Number != head.Number)
            {
                if (number >= head.Number)
                    return traceCall && number == head.Number && depth == 1 ? head.BlockHash : null;
                if (head.Number - number == 1) return currentBlock.ParentHash;
                if (head.Number - number > 256)
                    throw new RpcException(-32001, "An authenticated block hash outside the retained execution window was requested.");
            }
            else if (depth == 1) return currentBlock.ParentHash;
            if (simulated is not null)
            {
                if (number > head.Number) return simulated[number];
                if (number == head.Number) return head.BlockHash;
            }
            if (cache.TryGetValue((head.BlockHash, "ancestors"), out (ulong First, Hash256[] Hashes) ancestors)
                && number >= ancestors.First && number - ancestors.First < (ulong)ancestors.Hashes.Length)
                return ancestors.Hashes[number - ancestors.First];
            throw new MissingCallState(MissingKind.Blockhash);
        }
        public Task Prefetch(BlockHeader currentBlock, CancellationToken token) => Task.CompletedTask;
    }
}
