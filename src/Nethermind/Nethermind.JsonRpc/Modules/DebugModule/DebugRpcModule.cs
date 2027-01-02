// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.History;
using Nethermind.Synchronization;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Preimage;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Consensus.Tracing;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization.Reporting;
using System.Collections.Generic;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.State;
using Nethermind.Core.Specs;
using Nethermind.Core.Messages;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Config;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Facade;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Simulate;
using Nethermind.Consensus.Stateless;

namespace Nethermind.JsonRpc.Modules.DebugModule;

public partial class DebugRpcModule(
    ILogManager logManager,
    IDebugBridge debugBridge,
    IJsonRpcConfig jsonRpcConfig,
    ISpecProvider specProvider,
    IForkInfo forkInfo,
    IBlockchainBridge blockchainBridge,
    IBlocksConfig blocksConfig,
    IBlockFinder blockFinder,
    IBlockForRpcFactory blockForRpcFactory,
    ICodeInfoRepository codeInfoRepository,
    IReceiptConfig receiptConfig,
    ISyncPointers syncPointers,
    ISyncProgressResolver syncProgressResolver,
    ISyncConfig syncConfig,
    IHistoryPruner historyPruner,
    IBlockValidationModule[]? validationModules = null)
    : IDebugRpcModule, IDebugSubscriptionRpcModule
{
    /// <summary>Creates the module without block validation modules.</summary>
    public DebugRpcModule(
        ILogManager logManager,
        IDebugBridge debugBridge,
        IJsonRpcConfig jsonRpcConfig,
        ISpecProvider specProvider,
        IForkInfo forkInfo,
        IBlockchainBridge blockchainBridge,
        IBlocksConfig blocksConfig,
        IBlockFinder blockFinder,
        IBlockForRpcFactory blockForRpcFactory,
        ICodeInfoRepository codeInfoRepository,
        IReceiptConfig receiptConfig,
        ISyncPointers syncPointers,
        ISyncProgressResolver syncProgressResolver,
        ISyncConfig syncConfig,
        IHistoryPruner historyPruner)
        : this(logManager, debugBridge, jsonRpcConfig, specProvider, forkInfo, blockchainBridge, blocksConfig, blockFinder,
            blockForRpcFactory, codeInfoRepository, receiptConfig, syncPointers, syncProgressResolver, syncConfig, historyPruner,
            validationModules: null)
    {
    }

    internal DebugRpcModule(
        ILogManager logManager,
        IDebugBridge debugBridge,
        IJsonRpcConfig jsonRpcConfig,
        ISpecProvider specProvider,
        IForkInfo forkInfo,
        IBlockchainBridge blockchainBridge,
        IBlocksConfig blocksConfig,
        IBlockFinder blockFinder,
        IBlockForRpcFactory blockForRpcFactory,
        ICodeInfoRepository codeInfoRepository,
        IReceiptConfig receiptConfig,
        ISyncPointers syncPointers,
        ISyncProgressResolver syncProgressResolver,
        ISyncConfig syncConfig,
        IHistoryPruner historyPruner,
        IBlockValidationModule[] validationModules,
        ISubscriptionRegistration traceChainSubscriptions,
        Func<Block, TraceChainOptions, GethTraceOptions, CancellationToken, TraceChainTransaction?[]> traceChainReplay)
        : this(logManager, debugBridge, jsonRpcConfig, specProvider, forkInfo, blockchainBridge, blocksConfig, blockFinder,
            blockForRpcFactory, codeInfoRepository, receiptConfig, syncPointers, syncProgressResolver, syncConfig, historyPruner,
            validationModules)
    {
        ArgumentNullException.ThrowIfNull(traceChainSubscriptions);
        ArgumentNullException.ThrowIfNull(traceChainReplay);
        TraceChainSubscriptions = traceChainSubscriptions;
        TraceChainReplay = traceChainReplay;
    }

    private readonly ILogger _logger = logManager.GetClassLogger<DebugRpcModule>();
    private static readonly TxDecoder TxRlpDecoder = TxDecoder.Instance;
    private static readonly JsonSerializerOptions UnchangedDictionaryKeyOptions = new(EthereumJsonSerializer.JsonOptionsIndented) { DictionaryKeyPolicy = null };
    // Registry-resolved so AuRa chains encode/decode the block seal (step + signature) correctly.
    private readonly IRlpDecoder<Block> _blockDecoder = Rlp.GetDecoderOrThrow<Block>();
    private readonly ulong _secondsPerSlot = blocksConfig.SecondsPerSlot;
    private readonly bool _supportsPrefixReplay = validationModules is not null && TransactionTraceModule.SupportsPrefixReplay(validationModules);

    public ResultWrapper<ChainLevelForRpc> debug_getChainLevel(in long number)
    {
        if (number < 0)
        {
            return ResultWrapper<ChainLevelForRpc>.Fail($"Chain level must be non-negative (got {number})", ErrorCodes.InvalidParams);
        }
        ChainLevelInfo? levelInfo = debugBridge.GetLevelInfo((ulong)number);
        return levelInfo is null
            ? ResultWrapper<ChainLevelForRpc>.Fail($"Chain level {number} does not exist", ErrorCodes.ResourceNotFound)
            : ResultWrapper<ChainLevelForRpc>.Success(new ChainLevelForRpc(levelInfo));
    }

    public ResultWrapper<int> debug_deleteChainSlice(in long startNumber, bool force = false) =>
        startNumber <= 0
            ? ResultWrapper<int>.Fail($"startNumber must be positive (got {startNumber})", ErrorCodes.InvalidParams)
            : debugBridge.DeleteChainSlice((ulong)startNumber, force);

    public ResultWrapper<GethLikeTxTrace> debug_traceTransaction(Hash256 transactionHash, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<GethLikeTxTrace>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        if (RejectNegativeOpcodeStepLimit<GethLikeTxTrace>(options) is { } limitError)
            return limitError;

        Hash256? blockHash = debugBridge.GetTransactionBlockHash(transactionHash);
        if (blockHash is null)
        {
            const string indexingMessage = "transaction indexing is in progress";
            return IsTransactionIndexingInProgress()
                ? ResultWrapper<GethLikeTxTrace, string>.Fail(indexingMessage, ErrorCodes.ResourceNotFound, indexingMessage)
                : ResultWrapper<GethLikeTxTrace>.Fail("transaction not found", ErrorCodes.ResourceNotFound);
        }

        BlockHeader? header = TryGetHeader(blockHash, out ResultWrapper<GethLikeTxTrace>? headerError);
        if (headerError is not null)
        {
            return headerError;
        }

        if (CheckTraceBaseState<GethLikeTxTrace>(header!) is { } stateError)
        {
            return stateError;
        }

        options = WithOpcodeStepLimit(options) ?? GethTraceOptions.Default;
        // JavaScript tracers already own their deadline.
        if (string.IsNullOrEmpty(options.Tracer) || GethLikeNativeTracerFactory.IsNativeTracer(options.Tracer))
            options = options with { EnforceExecutionDeadline = true };
        if (CanStreamStructLogs(options))
        {
            return ResultWrapper<GethLikeTxTrace>.Success(BuildStreamingResult(
                (writer, pipeWriter, token) =>
                    debugBridge.GetTransactionTrace(blockHash, transactionHash, token, options, writer, pipeWriter)
                    ?? throw new RpcErrorException(ErrorCodes.ResourceNotFound, "transaction not found")));
        }

        GethLikeTxTrace? transactionTrace;
        try
        {
            transactionTrace = debugBridge.GetTransactionTrace(blockHash, transactionHash, cancellationToken, WithBufferedLimit(options));
        }
        catch (InvalidDataException ex) when (IsJavaScriptOrMuxTracer(options))
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (NativeTracerConfigException exception)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
        catch (TraceDurationFormatException ex)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (InvalidTransactionException ex)
        {
            return TracingFailed<GethLikeTxTrace>(ex);
        }
        if (transactionTrace is null)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail("transaction not found", ErrorCodes.ResourceNotFound);
        }

        if (_logger.IsTrace) _logger.Trace($"{nameof(debug_traceTransaction)} request {transactionHash}, result: trace");
        return ResultWrapper<GethLikeTxTrace>.Success(transactionTrace);
    }

    private bool IsTransactionIndexingInProgress()
    {
        if (receiptConfig.TxLookupLimit == ulong.MaxValue || syncProgressResolver.IsFastBlocksReceiptsFinished()) return false;

        ulong pivotNumber = syncProgressResolver.SyncPivot.BlockNumber;
        // The feed's cached barrier is unset until activation, unlike persisted receipt progress.
        ulong barrier = Math.Max(1UL, Math.Min(pivotNumber, Math.Max(syncConfig.AncientBodiesBarrier, syncConfig.AncientReceiptsBarrier)));
        barrier = Math.Max(barrier, historyPruner.CutoffBlockNumber ?? 0);
        ulong highestPendingBlock = pivotNumber;
        if (syncPointers.LowestInsertedReceiptBlockNumber is { } lowestInserted)
        {
            if (lowestInserted <= barrier) return false;
            // The cursor can still name the block in an outstanding receipt request.
            highestPendingBlock = Math.Min(highestPendingBlock, lowestInserted);
        }
        if (highestPendingBlock < barrier) return false;

        ulong lastBlock = blockFinder.FindBestSuggestedHeader()?.Number ?? 0;
        return receiptConfig.TxLookupLimit is not > 0 || lastBlock < receiptConfig.TxLookupLimit.Value
            || highestPendingBlock > lastBlock - receiptConfig.TxLookupLimit.Value;
    }

    public ResultWrapper<GethLikeTxTrace> debug_traceCall(TransactionForRpc call, BlockParameter? blockParameter = null, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectNegativeOpcodeStepLimit<GethLikeTxTrace>(options) is { } limitError)
            return limitError;

        // Geth's traceCall resolves hashes without enforcing requireCanonical.
        if (blockParameter is { BlockHash: { } hash, RequireCanonical: true })
            blockParameter = new BlockParameter(hash);
        blockParameter ??= BlockParameter.Latest;
        if (blockParameter.Type == BlockParameterType.Pending)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail("tracing on top of pending is not supported", ErrorCodes.InvalidInput);
        }

        BlockHeader? header = TryGetTraceCallHeader(blockParameter, options?.TxIndex, out ResultWrapper<GethLikeTxTrace>? headerError);
        if (headerError is not null)
        {
            bool missingExplicitBlock = blockParameter.Type is BlockParameterType.BlockNumber or BlockParameterType.BlockHash
                && headerError.ErrorCode == ErrorCodes.ResourceNotFound
                && headerError.Result.Error is BlockFinderExtensions.HeaderNotFound or BlockFinderExtensions.BlockBodyNotFound;
            bool missingTaggedBlock = blockParameter.Type is BlockParameterType.Safe or BlockParameterType.Finalized
                && ((headerError.ErrorCode == ErrorCodes.ResourceNotFound && headerError.Result.Error == BlockFinderExtensions.HeaderNotFound)
                    || headerError.ErrorCode == ErrorCodes.UnknownBlockError);

            if ((missingExplicitBlock || missingTaggedBlock) && GetMissingBlockMessage(blockParameter) is { } message)
            {
                return ResultWrapper<GethLikeTxTrace>.Fail(message, ErrorCodes.ResourceNotFound, headerError.IsTemporary);
            }
            return headerError;
        }

        (bool hasJavaScript, bool hasInline) = ClassifyTracer(options?.Tracer, options?.TracerConfig);
        if (hasInline && !jsonRpcConfig.EnableInlineJsTracers) return ResultWrapper<GethLikeTxTrace>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        blockParameter = new BlockParameter(header!.Hash!);

        if (BlockchainBridge.GetUnsupportedBlockOverrideError(options?.BlockOverrides) is { } overrideError)
            return ResultWrapper<GethLikeTxTrace>.Fail(overrideError, ErrorCodes.InvalidParams);

        // The call converts against the fork it runs in, which a block override can change.
        BlockHeader callHeader = options?.BlockOverrides?.ApplyTo(header) ?? header;
        IReleaseSpec spec = specProvider.GetSpec(callHeader);
        if (options?.StateOverrides is { } stateOverrides)
        {
            Address[] addresses = new Address[stateOverrides.Count];
            stateOverrides.Keys.CopyTo(addresses, 0);
            Array.Sort(addresses);
            foreach (Address address in addresses)
            {
                AccountOverride? accountOverride = stateOverrides[address];
                if (accountOverride?.MovePrecompileToAddress is { } destination)
                {
                    string? moveError = StateOverridesExtensions.GetPrecompileMoveError(address, destination,
                        !Eip8141Constants.IsProtocolVerifier(address) && codeInfoRepository.GetPrecompile(address, spec) is not null, stateOverrides);
                    if (moveError is not null)
                        return ResultWrapper<GethLikeTxTrace>.Fail(moveError, ErrorCodes.InvalidInput);
                }
                if (StateOverrideValidation.GetStorageConflictError(address, accountOverride) is { } storageError)
                    return ResultWrapper<GethLikeTxTrace>.Fail(storageError, ErrorCodes.InvalidParams);
            }
        }

        if (call is LegacyTransactionForRpc { ChainId: { } requestedChainId } && requestedChainId != specProvider.ChainId)
            return ResultWrapper<GethLikeTxTrace>.Fail($"chainId does not match node's (have={requestedChainId}, want={specProvider.ChainId})", ErrorCodes.InvalidInput);

        Result<Transaction> txResult = call.ToTraceCallTransaction(spec, jsonRpcConfig.GasCap, callHeader.BaseFeePerGas);
        if (!txResult.Success(out Transaction? tx, out string? error))
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(error, ErrorCodes.InvalidInput);
        }

        // Geth defaults an omitted fee cap to zero, so a tip alone fails its tip check before the base fee check.
        if (tx.GetTipAboveFeeCapError(spec) is { } tipAboveFeeCap)
            return ResultWrapper<GethLikeTxTrace>.Fail(ErrorWrapper.DebugTrace(tipAboveFeeCap), ErrorCodes.InvalidInput);

        GethTraceOptions effective = (options ?? GethTraceOptions.Default) with
        {
            OpcodeStepLimit = options?.Limit ?? 0,
            Limit = 0,
            NoBaseFee = !call.ShouldSetBaseFee(),
            EnforceExecutionDeadline = options?.EnforceExecutionDeadline == true || hasJavaScript
        };

        UInt256? rejectedBlobBaseFee = GetRejectedTraceCallBlobBaseFee(tx, header!, effective);

        if (CanStreamStructLogs(options) && rejectedBlobBaseFee is null)
        {
            return ResultWrapper<GethLikeTxTrace>.Success(BuildStreamingResult(
                (writer, pipeWriter, token) =>
                    debugBridge.GetTransactionTrace(tx, blockParameter, token, effective, writer, pipeWriter)));
        }

        GethLikeTxTrace? transactionTrace;
        try
        {
            transactionTrace = debugBridge.GetTransactionTrace(tx, blockParameter, cancellationToken, WithBufferedLimit(effective));
        }
        catch (InsufficientBalanceException ex)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ErrorWrapper.DebugTrace(ex.Message), ErrorCodes.InvalidInput);
        }
        catch (InvalidTransactionException ex) when (rejectedBlobBaseFee is { } fee
            && ex.Reason.Error == TransactionResult.ErrorType.InsufficientSenderBalance
            && ex.Reason.ErrorDescription == BlockErrorMessages.InsufficientMaxFeePerBlobGas(tx.SenderAddress, tx.MaxFeePerBlobGas, fee))
        {
            return TraceCallBlobFeeFailure(tx, fee);
        }
        catch (InvalidTransactionException ex) when (rejectedBlobBaseFee is not null
            && ex.Reason.Error == TransactionResult.ErrorType.MaxFeePerGasBelowBaseFee)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ErrorWrapper.DebugTrace(ex.Reason.ErrorDescription), ErrorCodes.InvalidInput);
        }
        catch (InvalidTransactionException ex)
        {
            return TracingFailed<GethLikeTxTrace>(ex);
        }
        catch (NativeTracerConfigException ex)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (InvalidDataException ex) when (IsJavaScriptOrMuxTracer(effective))
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }

        if (transactionTrace is null)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail($"Cannot find transactionTrace for hash: {tx.Hash}", ErrorCodes.ResourceNotFound);
        }

        if (_logger.IsTrace) _logger.Trace($"{nameof(debug_traceCall)} request {tx.Hash}, result: trace");
        return ResultWrapper<GethLikeTxTrace>.Success(transactionTrace);
    }

    private static string? GetMissingBlockMessage(BlockParameter parameter) => parameter.Type switch
    {
        BlockParameterType.BlockNumber => $"block #{parameter.BlockNumber} not found",
        BlockParameterType.BlockHash => $"block {parameter.BlockHash} not found",
        BlockParameterType.Safe => "safe block not found",
        BlockParameterType.Finalized => "finalized block not found",
        _ => null
    };

    private UInt256? GetRejectedTraceCallBlobBaseFee(Transaction tx, BlockHeader header, GethTraceOptions options)
    {
        if (!tx.SupportsBlobs || tx.BlobVersionedHashes is not { Length: > 0 }
            || tx.MaxFeePerBlobGas is not { IsZero: false } cap)
            return null;

        BlockHeader callHeader = header.Clone();
        options.BlockOverrides?.ApplyOverrides(callHeader);
        IReleaseSpec spec = specProvider.GetSpec(callHeader);
        if (!spec.IsEip4844Enabled) return null;

        UInt256 fee;
        if (options.BlockOverrides?.BlobBaseFee is { } overrideFee)
            fee = overrideFee;
        else if (!BlobGasCalculator.TryCalculateFeePerBlobGas(callHeader, spec.BlobBaseFeeUpdateFraction, out fee))
            return null;
        return cap < fee ? fee : null;
    }

    private static ResultWrapper<GethLikeTxTrace> TraceCallBlobFeeFailure(Transaction tx, UInt256 fee) =>
        ResultWrapper<GethLikeTxTrace>.Fail(ErrorWrapper.DebugTrace(
            $"max fee per blob gas less than block blob gas fee: address {tx.SenderAddress?.ToString(withEip55Checksum: true)} blobGasFeeCap: {tx.MaxFeePerBlobGas}, blobBaseFee: {fee}"), ErrorCodes.InvalidInput);

    private BlockHeader? TryGetTraceCallHeader(BlockParameter parameter, ulong? txIndex, out ResultWrapper<GethLikeTxTrace>? error)
    {
        if (txIndex is null) return TryGetHeaderAndCheckState(parameter, out error);
        return TryGetBlockAtTransaction(parameter, txIndex.Value, out error)?.Header;
    }

    /// <summary>
    /// Resolves the block holding transaction <paramref name="txIndex"/> and checks that its parent state is available.
    /// </summary>
    /// <remarks>An empty block accepts index 0, as geth does.</remarks>
    /// <returns>The resolved block, or <see langword="null"/> when <paramref name="error"/> is set.</returns>
    private Block? TryGetBlockAtTransaction<TResult>(BlockParameter parameter, ulong txIndex, out ResultWrapper<TResult>? error)
    {
        SearchResult<Block> search = blockFinder.SearchForBlock(parameter);
        if (search.IsError)
        {
            error = GetFailureResult<TResult, Block>(search, debugBridge.HaveNotSyncedHeadersYet());
            return null;
        }
        Block block = search.Object!;
        if (block.IsGenesis)
        {
            error = ResultWrapper<TResult>.Fail("no transaction in genesis", ErrorCodes.InvalidInput);
            return null;
        }
        _ = TryGetHeaderAndCheckState(block.ParentHash!, out error);
        if (error is not null) return null;
        if (txIndex >= (ulong)Math.Max(block.Transactions.Length, 1))
        {
            error = ResultWrapper<TResult>.Fail($"transaction index {txIndex} out of range for block {block.Hash}", ErrorCodes.InvalidInput);
            return null;
        }
        return block;
    }

    private static bool IsJavaScriptOrMuxTracer(GethTraceOptions? options) =>
        options?.Tracer is { Length: > 0 } tracer && (tracer == "muxTracer" || !GethLikeNativeTracerFactory.IsNativeTracer(tracer));

    private bool RejectInlineTracer(GethTraceOptions? options) =>
        !jsonRpcConfig.EnableInlineJsTracers && options is not null && ClassifyTracer(options.Tracer, options.TracerConfig).HasInline;

    private static (bool HasJavaScript, bool HasInline) ClassifyTracer(string? tracer, JsonElement? config)
    {
        if (tracer != GethLikeBlockMuxTracer.TracerName)
        {
            if (string.IsNullOrEmpty(tracer) || GethLikeNativeTracerFactory.IsNativeTracer(tracer)) return default;
            return (true, !TracerRuntime.IsShippedTracer(tracer));
        }

        bool hasJavaScript = false;
        while (config is { ValueKind: JsonValueKind.Object } mux)
        {
            // Only muxTracer has children. As in ParseConfig, the last occurrence of a key wins.
            config = null;
            foreach (JsonProperty property in mux.EnumerateObject())
            {
                if (property.NameEquals(GethLikeBlockMuxTracer.TracerName))
                {
                    config = property.Value;
                    continue;
                }

                string name = property.Name;
                if (name.Length == 0 || GethLikeNativeTracerFactory.IsNativeTracer(name)) continue;
                if (!TracerRuntime.IsShippedTracer(name)) return (true, true);
                hasJavaScript = true;
            }
        }

        return (hasJavaScript, false);
    }

    private bool CanStreamStructLogs(GethTraceOptions? options)
    {
        if (!string.IsNullOrEmpty(options?.Tracer)) return false;
        return options?.StreamMode ?? jsonRpcConfig.EnableTracingStreamMode;
    }

    /// <remarks>
    /// A malformed native config is not streamed: the buffered path fails it as a JSON-RPC error before any output,
    /// and never parses it for an empty block.
    /// </remarks>
    private bool CanStreamBlockTrace(GethTraceOptions? options)
    {
        if (!(options?.StreamMode ?? jsonRpcConfig.EnableTracingStreamMode)) return false;
        if (string.IsNullOrEmpty(options?.Tracer)) return true;
        if (options.TxHash is not null || !GethLikeNativeTracerFactory.IsNativeTracer(options.Tracer)) return false;

        try
        {
            GethLikeNativeTracerFactory.ValidateTracerConfig(options);
            return true;
        }
        catch (NativeTracerConfigException)
        {
            return false;
        }
    }

    [return: NotNullIfNotNull(nameof(options))]
    private static GethTraceOptions? WithOpcodeStepLimit(GethTraceOptions? options) =>
        options is { Limit: > 0 } ? options with { OpcodeStepLimit = options.Limit, Limit = 0 } : options;

    /// <summary>
    /// Fails a request whose opcode logger <c>limit</c> is negative, which the methods that count it in opcode steps reject.
    /// </summary>
    private static ResultWrapper<T>? RejectNegativeOpcodeStepLimit<T>(GethTraceOptions? options) =>
        options is { Limit: < 0, Tracer: null or "" } ? ResultWrapper<T>.Fail("limit must be non-negative", ErrorCodes.InvalidParams) : null;

    /// <summary>
    /// Applies the inline tracer policy and the trace data budgets, and with a positive <paramref name="max"/> the
    /// buffered opcode log byte budget and a JavaScript result budget of the same size.
    /// </summary>
    private GethTraceOptions ApplyTracerPolicy(GethTraceOptions? options, long max = 0, bool enforceDeadline = false)
    {
        GethTraceOptions current = WithNativeTraceDataBudget(options) ?? GethTraceOptions.Default;
        bool refuseInlineTracer = current.RefuseInlineTracer || (current.Tracer is { Length: > 0 } && !jsonRpcConfig.EnableInlineJsTracers);
        long limit = max > 0 && (current.Limit == 0 || current.Limit > max) ? max : current.Limit;
        bool deadline = current.EnforceExecutionDeadline || enforceDeadline;
        TraceDataBudget? javaScriptResultBudget = max > 0 && IsJavaScriptOrMuxTracer(current)
            ? new TraceDataBudget(max)
            : current.JavaScriptResultBudget;
        int maxCollectionLength = jsonRpcConfig.JsTracerMaxCollectionLength;
        int maxJsonParseLength = jsonRpcConfig.JsTracerMaxJsonParseLength;
        if (refuseInlineTracer == current.RefuseInlineTracer && limit == current.Limit && deadline == current.EnforceExecutionDeadline
            && javaScriptResultBudget == current.JavaScriptResultBudget
            && maxCollectionLength == current.JavaScriptMaxCollectionLength && maxJsonParseLength == current.JavaScriptMaxJsonParseLength)
            return current;

        return current with
        {
            RefuseInlineTracer = refuseInlineTracer,
            Limit = limit,
            EnforceExecutionDeadline = deadline,
            JavaScriptResultBudget = javaScriptResultBudget,
            JavaScriptMaxCollectionLength = maxCollectionLength,
            JavaScriptMaxJsonParseLength = maxJsonParseLength
        };
    }

    private GethTraceOptions? WithNativeTraceDataBudget(GethTraceOptions? options)
    {
        long max = jsonRpcConfig.MaxBufferedTraceLogSize;
        return max > 0 && options?.Tracer is NativeCallTracer.CallTracer or NativeFlatCallTracer.FlatCallTracer
            or NativeKeccakPreimageTracer.KeccakPreimageTracer or "muxTracer"
            ? options with { NativeTraceDataBudget = new TraceDataBudget(max) }
            : options;
    }

    private GethTraceOptions WithBufferedLimit(GethTraceOptions? options, bool enforceDeadline = false) =>
        ApplyTracerPolicy(options, jsonRpcConfig.MaxBufferedTraceLogSize, enforceDeadline);

    /// <summary>
    /// Fails a buffered trace whose transaction is invalid with the same message the streaming envelope carries.
    /// </summary>
    private static ResultWrapper<T> TracingFailed<T>(InvalidTransactionException exception) =>
        ResultWrapper<T>.Fail(StructLogEnvelopeWriter.FormatErrorMessage(exception), ErrorCodes.InvalidInput);

    private GethLikeTxTraceStreamingSingleResult BuildStreamingResult(
        Func<Utf8JsonWriter, PipeWriter?, CancellationToken, GethLikeTxTrace?> runTrace)
    {
        CancellationTokenSource timeoutCts = BuildTimeoutCancellationTokenSource();
        try
        {
            return new GethLikeTxTraceStreamingSingleResult(runTrace, timeoutCts, _logger);
        }
        catch
        {
            timeoutCts.Dispose();
            throw;
        }
    }

    /// <remarks>
    /// The body is looked up only so a missing one fails before the stream opens. The trace goes by hash, as the
    /// <see cref="Block"/> overload never takes the indexed parallel path.
    /// </remarks>
    private ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> StreamBlockTrace(BlockHeader header, GethTraceOptions? options, BlockParameter? selector = null, bool validateStructLogTimeout = false, Hash256? missingBodyHash = null)
    {
        Block? resolvedBlock = blockFinder.FindBlock(header.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing, header.Number);
        if (resolvedBlock is null)
        {
            return MissingTraceBlock(
                missingBodyHash is not null ? $"block {missingBodyHash} not found"
                    : selector?.Type == BlockParameterType.BlockNumber ? $"block #{selector.BlockNumber} not found" : $"Block body not found for {header.Hash}",
                header.Number, missingBodyHash is not null && debugBridge.HaveNotSyncedHeadersYet());
        }

        GethTraceOptions effective = ApplyTracerPolicy(options, enforceDeadline: true);
        if (validateStructLogTimeout && string.IsNullOrEmpty(effective.Tracer))
        {
            bool hasTransactionToTrace = effective.TxHash is { } txHash
                ? resolvedBlock.GetTransactionIndex(txHash.ValueHash256) >= 0
                : resolvedBlock.Transactions.Length != 0;
            if (hasTransactionToTrace && effective.ParsedTimeout.Error is { } durationError)
            {
                return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(durationError, ErrorCodes.InvalidInput);
            }
        }
        BlockParameter blockParameter = new(header.Hash!);
        return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(BuildStreamingBlockResult(
            (writer, pipeWriter, token) => debugBridge.GetBlockTrace(blockParameter, token, effective, writer, pipeWriter), propagateExecutionTimeout: true));
    }

    private ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> MissingTraceBlock(string message, ulong? number, bool isTemporary = false) =>
        number < blockFinder.LowestServedBlock
            ? ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable)
            : ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(message, ErrorCodes.ResourceNotFound, isTemporary);

    private GethLikeTxTraceStreamingBlockResult BuildStreamingBlockResult(
        Action<Utf8JsonWriter, PipeWriter?, CancellationToken> runBlockTrace, bool propagateExecutionTimeout = false)
    {
        CancellationTokenSource timeoutCts = BuildTimeoutCancellationTokenSource();
        try
        {
            return new GethLikeTxTraceStreamingBlockResult(runBlockTrace, timeoutCts, _logger)
            {
                PropagateExecutionTimeout = propagateExecutionTimeout
            };
        }
        catch
        {
            timeoutCts.Dispose();
            throw;
        }
    }

    public ResultWrapper<GethLikeTxTrace> debug_traceTransactionByBlockhashAndIndex(Hash256 blockhash, int index, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<GethLikeTxTrace>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        BlockHeader? header = TryGetHeader(blockhash, out ResultWrapper<GethLikeTxTrace>? error);
        if (error is not null)
        {
            return error;
        }

        error = CheckTraceBaseState<GethLikeTxTrace>(header!);
        return error ?? TraceTransactionAtIndex(blockhash, index, options, nameof(debug_traceTransactionByBlockhashAndIndex), cancellationToken);
    }

    public ResultWrapper<GethLikeTxTrace> debug_traceTransactionByBlockAndIndex(BlockParameter blockParameter, int index, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<GethLikeTxTrace>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        BlockHeader? header = TryGetHeader(blockParameter, out ResultWrapper<GethLikeTxTrace>? error);
        if (error is not null)
        {
            return error;
        }

        error = CheckTraceBaseState<GethLikeTxTrace>(header!);
        // Trace the block that was resolved, not the canonical one at its height: a block hash parameter need not be canonical
        return error ?? TraceTransactionAtIndex(header!.Hash!, index, options, nameof(debug_traceTransactionByBlockAndIndex), cancellationToken);
    }

    private ResultWrapper<GethLikeTxTrace> TraceTransactionAtIndex(Hash256 blockHash, int index, GethTraceOptions? options, string method, CancellationToken cancellationToken)
    {
        if (CanStreamStructLogs(options))
        {
            return ResultWrapper<GethLikeTxTrace>.Success(BuildStreamingResult(
                (writer, pipeWriter, token) =>
                    debugBridge.GetTransactionTrace(blockHash, index, token, options, writer, pipeWriter)));
        }

        GethLikeTxTrace? transactionTrace;
        try
        {
            transactionTrace = debugBridge.GetTransactionTrace(blockHash, index, cancellationToken, WithBufferedLimit(options));
        }
        catch (NativeTracerConfigException ex)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (InvalidDataException ex) when (IsJavaScriptOrMuxTracer(options))
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (InvalidTransactionException exception)
        {
            return TracingFailed<GethLikeTxTrace>(exception);
        }
        if (transactionTrace is null)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail($"Cannot find transactionTrace {blockHash}", ErrorCodes.ResourceNotFound);
        }

        if (_logger.IsTrace) _logger.Trace($"{method} request {blockHash}, result: trace");
        return ResultWrapper<GethLikeTxTrace>.Success(transactionTrace);
    }

    public ResultWrapper<GethLikeTxTrace> debug_traceTransactionInBlockByHash(byte[] blockRlp, Hash256 transactionHash, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<GethLikeTxTrace>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        Block block = TryGetBlockAndCheckState(blockRlp, out ResultWrapper<GethLikeTxTrace>? blockError)!;
        if (blockError is not null)
        {
            return blockError;
        }

        int txIndex = block.GetTransactionIndex(transactionHash.ValueHash256);
        if (txIndex < 0)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail($"Cannot find transaction {transactionHash} in the supplied block", ErrorCodes.ResourceNotFound);
        }

        if (CheckReplayGasCap<GethLikeTxTrace>(block.Transactions, txIndex) is { } gasError)
        {
            return gasError;
        }

        if (CanStreamStructLogs(options))
        {
            return ResultWrapper<GethLikeTxTrace>.Success(BuildStreamingResult(
                (writer, pipeWriter, token) =>
                    debugBridge.GetTransactionTrace(block!, transactionHash, token, options, writer, pipeWriter)));
        }

        GethLikeTxTrace? transactionTrace;
        try
        {
            transactionTrace = debugBridge.GetTransactionTrace(block!, transactionHash, cancellationToken, WithBufferedLimit(options));
        }
        catch (NativeTracerConfigException ex)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (InvalidDataException ex) when (IsJavaScriptOrMuxTracer(options))
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (InvalidTransactionException exception)
        {
            return TracingFailed<GethLikeTxTrace>(exception);
        }
        if (transactionTrace is null)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail($"Trace is null for RLP {blockRlp.ToHexString()} and transactionTrace hash {transactionHash}", ErrorCodes.ResourceNotFound);
        }

        return ResultWrapper<GethLikeTxTrace>.Success(transactionTrace);
    }

    public ResultWrapper<GethLikeTxTrace> debug_traceTransactionInBlockByIndex(byte[] blockRlp, int txIndex, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<GethLikeTxTrace>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        Block block = TryGetBlockAndCheckState(blockRlp, out ResultWrapper<GethLikeTxTrace>? blockError)!;
        if (blockError is not null)
        {
            return blockError;
        }

        if (txIndex < 0 || txIndex >= block.Transactions.Length)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail($"Trace is null for RLP {blockRlp.ToHexString()} and transaction index {txIndex}", ErrorCodes.ResourceNotFound);
        }

        if (CheckReplayGasCap<GethLikeTxTrace>(block.Transactions, txIndex) is { } gasError)
        {
            return gasError;
        }

        Hash256 targetTxHash = block.Transactions[txIndex].Hash!;
        if (CanStreamStructLogs(options))
        {
            return ResultWrapper<GethLikeTxTrace>.Success(BuildStreamingResult(
                (writer, pipeWriter, token) =>
                    debugBridge.GetTransactionTrace(block, targetTxHash, token, options, writer, pipeWriter)));
        }

        // Like the streaming path, stops after the target.
        GethLikeTxTrace? transactionTrace;
        try
        {
            transactionTrace = debugBridge.GetTransactionTrace(block, targetTxHash, cancellationToken, WithBufferedLimit(options));
        }
        catch (NativeTracerConfigException ex)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (InvalidDataException ex) when (IsJavaScriptOrMuxTracer(options))
        {
            return ResultWrapper<GethLikeTxTrace>.Fail(ex.Message, ErrorCodes.InvalidInput);
        }
        catch (InvalidTransactionException exception)
        {
            return TracingFailed<GethLikeTxTrace>(exception);
        }

        if (transactionTrace is null)
        {
            return ResultWrapper<GethLikeTxTrace>.Fail($"Trace is null for RLP {blockRlp.ToHexString()} and transaction index {txIndex}", ErrorCodes.ResourceNotFound);
        }

        return ResultWrapper<GethLikeTxTrace>.Success(transactionTrace);
    }

    public async Task<ResultWrapper<bool>> debug_migrateReceipts(ulong from, ulong to) =>
        ResultWrapper<bool>.Success(await debugBridge.MigrateReceipts(from, to));

    public Task<ResultWrapper<bool>> debug_insertReceipts(BlockParameter blockParameter, ReceiptForRpc[] receiptForRpc)
    {
        // EIP-8141: a frame transaction always executes at least one frame and always settles on a payer,
        // so a receipt missing either is malformed. The codec refuses both; rejecting them here answers
        // invalid params rather than an internal error.
        for (int i = 0; i < receiptForRpc.Length; i++)
        {
            ReceiptForRpc receipt = receiptForRpc[i];
            if (receipt is null)
            {
                return Task.FromResult(ResultWrapper<bool>.Fail($"Receipt at index {i} is null", ErrorCodes.InvalidParams));
            }

            if (receipt.Type == TxType.FrameTx && receipt.FrameReceipts is not { Length: > 0 })
            {
                return Task.FromResult(ResultWrapper<bool>.Fail(
                    $"Receipt at index {i} is a frame transaction receipt carrying no frame receipts",
                    ErrorCodes.InvalidParams));
            }

            if (receipt.Type == TxType.FrameTx && receipt.Payer is null)
            {
                return Task.FromResult(ResultWrapper<bool>.Fail(
                    $"Receipt at index {i} is a frame transaction receipt carrying no payer",
                    ErrorCodes.InvalidParams));
            }
        }

        debugBridge.InsertReceipts(blockParameter, receiptForRpc.Select(static r => r.ToReceipt()).ToArray());
        return Task.FromResult(ResultWrapper<bool>.Success(true));
    }

    public ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> debug_traceBlock(byte[] blockRlp, GethTraceOptions? options = null, CancellationToken cancellationToken = default) =>
        TraceBlockRlp(blockRlp, options, cancellationToken, redactDecodingDiagnostic: false);

    private ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> TraceBlockRlp(byte[] blockRlp, GethTraceOptions? options, CancellationToken cancellationToken, bool redactDecodingDiagnostic)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        if (RejectNegativeOpcodeStepLimit<IReadOnlyCollection<GethLikeTxTrace>>(options) is { } limitError)
            return limitError;

        Block block = TryGetBlockAndCheckState(blockRlp, out ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>? blockError, requireCompleteInput: true, redactDecodingDiagnostic)!;
        if (blockError is not null)
        {
            return blockError;
        }

        if (block.IsGenesis)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail("genesis is not traceable", ErrorCodes.InvalidInput);
        }

        options = WithOpcodeStepLimit(options);
        bool stream = options?.ParsedTimeout.Error is null && CanStreamBlockTrace(options);
        int targetIndex = !stream && options is { TxHash: { } hash, BlockOverrides: null, NoBaseFee: false }
            ? block.GetTransactionIndex(hash.ValueHash256)
            : -1;
        if (CheckReplayGasCap<IReadOnlyCollection<GethLikeTxTrace>>(block.Transactions, targetIndex) is { } gasError)
        {
            return gasError;
        }

        if (stream)
        {
            GethTraceOptions streamOptions = ApplyTracerPolicy(options);
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(BuildStreamingBlockResult(
                (writer, pipeWriter, token) =>
                    debugBridge.GetBlockTrace(block!, token, streamOptions, writer, pipeWriter)));
        }

        try
        {
            IReadOnlyCollection<GethLikeTxTrace> blockTrace = debugBridge.GetBlockTrace(block, cancellationToken,
                WithBufferedLimit(options, enforceDeadline: true));

            if (_logger.IsTrace) _logger.Trace($"{nameof(debug_traceBlock)} request {blockRlp.ToHexString()}, result: {blockTrace}");

            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(new GethLikeTxTraceStreamingResult(blockTrace));
        }
        catch (InvalidTransactionException exception)
        {
            return TracingFailed<IReadOnlyCollection<GethLikeTxTrace>>(exception);
        }
        catch (Exception exception) when (exception is NativeTracerConfigException or GethTraceException
            or InvalidDataException { InnerException: NativeTracerConfigException }
            || JavaScriptTraceFailure.IsRecoverable(exception))
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
        catch (TraceDurationFormatException exception)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
        catch (GethTraceDeadlineException exception)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
        catch (RlpReaderException exception)
        {
            return GetRlpDecodingFailureResult<IReadOnlyCollection<GethLikeTxTrace>>(exception.Message, redactDecodingDiagnostic);
        }
        catch (ArgumentNullException)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail($"Couldn't find any block", ErrorCodes.InvalidInput);
        }
    }

    public async Task<ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>> debug_traceBlockFromFile(string fileName, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (!IsAbsoluteLocalPath(fileName))
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(AbsoluteLocalPathError, ErrorCodes.InvalidParams);
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] blockRlp;
        try
        {
            await using FileStream stream = new(fileName, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.Asynchronous);
            // Reading only the reported length bounds devices such as /dev/zero, which report none.
            if (!stream.CanSeek)
            {
                return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail("could not read file: not a regular file", ErrorCodes.InvalidInput);
            }

            // The length is read once, as the file can grow between the check and the allocation.
            long length = stream.Length;
            long maxLength = Math.Min(jsonRpcConfig.MaxRequestBodySize ?? Array.MaxLength, Array.MaxLength);
            if (length > maxLength)
            {
                return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail($"could not read file: larger than {maxLength} bytes", ErrorCodes.InvalidInput);
            }

            blockRlp = await ReadExactlyAsync(stream, (int)length, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail($"could not read file: {exception.Message}", ErrorCodes.InvalidInput);
        }

        cancellationToken.ThrowIfCancellationRequested();
        // RLP diagnostics quote input bytes, which here come from a file the caller may not otherwise be able to read.
        return TraceBlockRlp(blockRlp, options, cancellationToken, redactDecodingDiagnostic: true);
    }

    /// <summary>Reads <paramref name="length"/> bytes from <paramref name="stream"/>, observing the request deadline.</summary>
    /// <remarks>Reads in chunks and checks <paramref name="cancellationToken"/> before each, so a deadline that expires during
    /// a large or slow read stops it even where the stream cannot cancel a read in progress.</remarks>
    /// <exception cref="EndOfStreamException">The stream ends before <paramref name="length"/> bytes are read.</exception>
    internal static async Task<byte[]> ReadExactlyAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[length];
        for (int read = 0; read < length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int chunk = await stream.ReadAsync(buffer.AsMemory(read, Math.Min(length - read, FileReadChunkSize)), cancellationToken);
            if (chunk == 0) throw new EndOfStreamException();
            read += chunk;
        }

        return buffer;
    }

    public ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> debug_traceBlockByNumber(BlockParameter blockNumber, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectNegativeOpcodeStepLimit<IReadOnlyCollection<GethLikeTxTrace>>(options) is { } limitError)
            return limitError;

        // The block tree's pending hash aliases the head, not a next-block candidate.
        if (blockNumber.Type == BlockParameterType.Pending)
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail("pending block is not available", ErrorCodes.InvalidInput);

        BlockHeader header = TryGetHeader(blockNumber, out ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>? headerError)!;
        if (headerError is not null)
        {
            if (headerError.ErrorCode == ErrorCodes.ResourceNotFound
                && headerError.Result.Error == BlockFinderExtensions.HeaderNotFound
                && blockNumber.Type is BlockParameterType.BlockNumber or BlockParameterType.Safe or BlockParameterType.Finalized
                && GetMissingBlockMessage(blockNumber) is { } message)
            {
                return blockNumber.Type == BlockParameterType.BlockNumber
                    ? MissingTraceBlock(message, blockNumber.BlockNumber, headerError.IsTemporary)
                    : ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(message, ErrorCodes.ResourceNotFound, headerError.IsTemporary);
            }
            return headerError;
        }

        // HasBlock excludes cache-only bodies that FindBlock can still serve.
        if ((blockNumber.Type == BlockParameterType.BlockNumber || header.Number == 0)
            && !blockFinder.HasBlock(header.Number, header.Hash!)
            && blockFinder.FindBlock(header.Hash!, header.Number) is null)
        {
            return MissingTraceBlock($"block #{blockNumber.BlockNumber ?? header.Number} not found", header.Number);
        }

        if (RejectInlineTracer(options)) return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        if (header.Number == 0)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail("genesis is not traceable", ErrorCodes.InvalidInput);
        }

        ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>? stateError = CheckTraceBaseState<IReadOnlyCollection<GethLikeTxTrace>>(header);
        if (stateError is not null)
        {
            return stateError;
        }

        options = WithOpcodeStepLimit(options);

        // A malformed native duration must reach the real constructor before it can fail.
        if ((options?.ParsedTimeout.Error is null || string.IsNullOrEmpty(options.Tracer)) && CanStreamBlockTrace(options))
            return StreamBlockTrace(header, options, blockNumber, validateStructLogTimeout: true);

        if (blockNumber.Type == BlockParameterType.BlockNumber && blockFinder.FindBlock(header.Hash!, header.Number) is null)
            return MissingTraceBlock($"block #{blockNumber.BlockNumber} not found", header.Number);

        try
        {
            IReadOnlyCollection<GethLikeTxTrace> blockTrace = debugBridge.GetBlockTrace(new BlockParameter(header.Hash!), cancellationToken,
                WithBufferedLimit(options, enforceDeadline: true));

            if (_logger.IsTrace) _logger.Trace($"{nameof(debug_traceBlockByNumber)} request {blockNumber}, result: {blockTrace}");

            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(new GethLikeTxTraceStreamingResult(blockTrace) { IncludeErrorResult = !string.IsNullOrEmpty(options?.Tracer) });
        }
        catch (InvalidTransactionException exception)
        {
            return TracingFailed<IReadOnlyCollection<GethLikeTxTrace>>(exception);
        }
        catch (Exception exception) when (exception is NativeTracerConfigException or GethTraceException
            or InvalidDataException { InnerException: NativeTracerConfigException }
            || JavaScriptTraceFailure.IsRecoverable(exception))
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
        catch (ArgumentNullException)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail($"Trace is null for block {blockNumber}", ErrorCodes.InvalidInput);
        }
        catch (TraceDurationFormatException exception)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
        catch (GethTraceDeadlineException exception)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
    }

    public ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> debug_traceBlockByHash(Hash256 blockHash, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        if (RejectNegativeOpcodeStepLimit<IReadOnlyCollection<GethLikeTxTrace>>(options) is { } limitError)
            return limitError;

        BlockHeader? header = blockFinder.FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
        if (header is null)
        {
            return GetFailureResult<IReadOnlyCollection<GethLikeTxTrace>, BlockHeader>(
                new SearchResult<BlockHeader>($"block {blockHash} not found", ErrorCodes.ResourceNotFound),
                debugBridge.HaveNotSyncedHeadersYet());
        }

        if (blockFinder.FindBlock(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing, header.Number) is null)
            return MissingTraceBlock($"block {blockHash} not found", header.Number, debugBridge.HaveNotSyncedHeadersYet());

        if (header.Number == 0)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail("genesis is not traceable", ErrorCodes.InvalidInput);
        }

        ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>? stateError = CheckTraceBaseState<IReadOnlyCollection<GethLikeTxTrace>>(header);
        if (stateError is not null)
        {
            return stateError;
        }

        options = WithOpcodeStepLimit(options);
        if ((options?.ParsedTimeout.Error is null || string.IsNullOrEmpty(options.Tracer)) && CanStreamBlockTrace(options))
            return StreamBlockTrace(header, options, validateStructLogTimeout: true, missingBodyHash: blockHash);

        try
        {
            IReadOnlyCollection<GethLikeTxTrace> blockTrace = debugBridge.GetBlockTrace(new BlockParameter(blockHash), cancellationToken,
                WithBufferedLimit(options, enforceDeadline: true));

            if (_logger.IsTrace) _logger.Trace($"{nameof(debug_traceBlockByHash)} request {blockHash}, result: {blockTrace}");

            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(new GethLikeTxTraceStreamingResult(blockTrace) { IncludeErrorResult = !string.IsNullOrEmpty(options?.Tracer) });
        }
        catch (InvalidTransactionException exception)
        {
            return TracingFailed<IReadOnlyCollection<GethLikeTxTrace>>(exception);
        }
        catch (Exception exception) when (exception is NativeTracerConfigException or GethTraceException
            or InvalidDataException { InnerException: NativeTracerConfigException }
            || JavaScriptTraceFailure.IsRecoverable(exception))
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
        catch (ArgumentNullException)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail($"Trace is null for block {blockHash}", ErrorCodes.InvalidInput);
        }
        catch (GethTraceDeadlineException exception)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
        catch (TraceDurationFormatException exception)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }
    }

    public ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> debug_traceBadBlock(Hash256 blockHash, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        Block? block = debugBridge.GetBadBlocks().FirstOrDefault(b => b.Hash == blockHash);
        if (block is null)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail($"bad block {blockHash} not found", ErrorCodes.ResourceNotFound);
        }

        if (block.IsGenesis)
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail("genesis is not traceable", ErrorCodes.InvalidInput);
        }

        ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>? stateError = CheckTraceBaseState<IReadOnlyCollection<GethLikeTxTrace>>(block.Header);
        if (stateError is not null)
        {
            return stateError;
        }

        if (options?.ParsedTimeout.Error is null && CanStreamBlockTrace(options))
        {
            GethTraceOptions? streamOptions = WithNativeTraceDataBudget(options);
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(BuildStreamingBlockResult(
                (writer, pipeWriter, token) => debugBridge.GetBlockTrace(block, token, streamOptions, writer, pipeWriter)));
        }

        IReadOnlyCollection<GethLikeTxTrace> blockTrace;
        try
        {
            blockTrace = debugBridge.GetBlockTrace(block, cancellationToken, WithBufferedLimit(options));
        }
        catch (InvalidTransactionException exception)
        {
            return TracingFailed<IReadOnlyCollection<GethLikeTxTrace>>(exception);
        }
        catch (Exception exception) when (exception is NativeTracerConfigException or GethTraceException
            or InvalidDataException { InnerException: NativeTracerConfigException }
            || JavaScriptTraceFailure.IsRecoverable(exception))
        {
            return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Fail(exception.Message, ErrorCodes.InvalidInput);
        }

        if (_logger.IsTrace) _logger.Trace($"{nameof(debug_traceBadBlock)} request {blockHash}, result: {blockTrace}");

        return ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>>.Success(new GethLikeTxTraceStreamingResult(blockTrace));
    }

    public ResultWrapper<IReadOnlyCollection<Hash256>> debug_intermediateRoots(Hash256 blockHash, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        BlockHeader? header = TryGetHeader<IReadOnlyCollection<Hash256>>(blockHash, out ResultWrapper<IReadOnlyCollection<Hash256>>? headerError, searchBadBlocks: true, requireBody: true);
        headerError ??= CheckTraceBaseState<IReadOnlyCollection<Hash256>>(header!);
        if (headerError is not null)
        {
            return headerError;
        }

        IReadOnlyCollection<Hash256> roots;
        try
        {
            roots = debugBridge.GetBlockIntermediateRoots(blockHash, cancellationToken, options);
        }
        catch (GenesisNotTraceableException e)
        {
            return ResultWrapper<IReadOnlyCollection<Hash256>>.Fail(e.Message, ErrorCodes.InvalidInput);
        }

        if (_logger.IsTrace) _logger.Trace($"{nameof(debug_intermediateRoots)} request {blockHash}, roots: {roots.Count}");

        return ResultWrapper<IReadOnlyCollection<Hash256>>.Success(roots);
    }

    public ResultWrapper<StorageRangeResult> debug_storageRangeAt(BlockParameter blockParameter, int txIndex, Address address, byte[] keyStart, int maxResult, CancellationToken cancellationToken = default)
    {
        if (txIndex < 0)
            return ResultWrapper<StorageRangeResult>.Fail($"transaction index {txIndex} must not be negative", ErrorCodes.InvalidParams);
        if (keyStart.Length > ValueHash256.MemorySize)
            return ResultWrapper<StorageRangeResult>.Fail($"keyStart must be at most {ValueHash256.MemorySize} bytes", ErrorCodes.InvalidParams);

        Block? block = TryGetBlockAtTransaction(blockParameter, (ulong)txIndex, out ResultWrapper<StorageRangeResult>? error);
        if (error is not null) return error;

        // A shorter start key is a prefix of the hashed keys to iterate from, as in geth's trie iterator seek.
        ValueHash256 startKey = new(keyStart.PadRight(ValueHash256.MemorySize));
        int limit = Math.Clamp(maxResult, 0, StorageRangeResult.MaxResults);

        StorageRangeVisitor range;
        try
        {
            range = debugBridge.GetStorageRange(block!, txIndex, address, startKey, limit, cancellationToken);
        }
        catch (NotSupportedException e)
        {
            return ResultWrapper<StorageRangeResult>.Fail(e.Message, ErrorCodes.InvalidInput);
        }

        return ResultWrapper<StorageRangeResult>.Success(new StorageRangeResult(range));
    }

    public ResultWrapper<bool> debug_setHead(BlockParameter blockParameter) =>
        ResultWrapper<bool>.Success(debugBridge.UpdateHeadBlock(blockParameter));

    public ResultWrapper<byte[]?> debug_getFromDb(string dbName, byte[] key)
    {
        byte[]? dbValue = debugBridge.GetDbValue(dbName, key);
        return ResultWrapper<byte[]?>.Success(dbValue);
    }

    public ResultWrapper<object?> debug_getConfigValue(string category, string name)
    {
        object? configValue = debugBridge.GetConfigValue(category, name);
        return ResultWrapper<object?>.Success(configValue);
    }

    public ResultWrapper<JsonNode> debug_config()
    {
        Fork current = forkInfo.GetForkActivationsSummary(blockFinder.Head?.Header).Current;
        ReadOnlySpan<Fork> forkSchedule = forkInfo.GetAllForks();
        ForkConfig[] forks = new ForkConfig[forkSchedule.Length];
        for (int index = 0; index < forkSchedule.Length; index++)
        {
            // The summary reports an active genesis fork by timestamp, so the active entry reuses it to match eth_config.
            forks[index] = forkSchedule[index].Id.Equals(current.Id)
                ? ForkConfigFactory.Create(current, specProvider, active: true)
                : ForkConfigFactory.Create(forkSchedule[index], specProvider);
        }

        DebugConfigSummary config = new()
        {
            Forks = forks,
        };

        return ResultWrapper<JsonNode>.Success(JsonSerializer.SerializeToNode(config, TypeInfoJsonSerializer.GetTypeInfo<DebugConfigSummary>(UnchangedDictionaryKeyOptions))!);
    }

    public ResultWrapper<bool> debug_resetHead(Hash256 blockHash) =>
        ResultWrapper<bool>.Success(debugBridge.UpdateHeadBlock(blockHash));

    public ResultWrapper<ArrayPoolList<byte>> debug_getRawTransaction(Hash256 transactionHash)
    {
        MempoolTransaction? transaction = debugBridge.GetTransactionFromHash(transactionHash);
        if (transaction is null)
        {
            // execution-apis types the result as bytes with no not-found null, so an unknown transaction is empty bytes.
            return ResultWrapper<ArrayPoolList<byte>>.Success(ArrayPoolList<byte>.Empty());
        }

        // A mined transaction is served in its canonical form, a pending one that carries a sidecar in its mempool form.
        return ResultWrapper<ArrayPoolList<byte>>.Success(transaction.NetworkWrapper is null
            ? TxRlpDecoder.EncodeToArrayPoolList(transaction.Transaction, RlpBehaviors.SkipTypedWrapping)
            : MempoolTxDecoder.Instance.EncodeToArrayPoolList(transaction, RlpBehaviors.SkipTypedWrapping));
    }

    public ResultWrapper<RawReceiptsResult?> debug_getRawReceipts(BlockParameter blockParameter)
    {
        Block? block;
        if (blockParameter.BlockHash is { } blockHash)
        {
            // As in geth, a hash is read as given, ignoring requireCanonical, and a block that is not stored has no receipts.
            block = blockFinder.FindBlock(blockHash, BlockTreeLookupOptions.None);

            // Deliberately unlike geth, which returns [] here: pruned history is reported rather than shown as an empty block.
            if (block is null && blockFinder.IsBlockPruned(blockParameter))
            {
                return ResultWrapper<RawReceiptsResult?>.Fail($"{ErrorMessages.PrunedHistoryUnavailable} for block {blockParameter}", ErrorCodes.PrunedHistoryUnavailable);
            }
        }
        else
        {
            SearchResult<Block> searchResult = blockFinder.SearchForBlock(blockParameter);
            if (searchResult.IsError)
            {
                // Unknown block numbers yield null; pruned history and unknown safe/finalized blocks keep their error.
                return searchResult.Error == BlockFinderExtensions.HeaderNotFound
                    ? ResultWrapper<RawReceiptsResult?>.Success(null)
                    : ResultWrapper<RawReceiptsResult?>.Fail(searchResult);
            }

            block = searchResult.Object;
        }

        TxReceipt[] receipts = block is null ? [] : debugBridge.GetReceiptsForBlock(block);
        if (receipts.Length == 0)
        {
            return ResultWrapper<RawReceiptsResult?>.Success(new RawReceiptsResult(ArrayPoolList<ArrayPoolList<byte>>.Empty()));
        }

        RlpBehaviors behavior =
            (specProvider.GetReceiptSpec(receipts[0].BlockNumber).IsEip658Enabled ?
                RlpBehaviors.Eip658Receipts : RlpBehaviors.None) | RlpBehaviors.SkipTypedWrapping;
        IRlpDecoder<TxReceipt> receiptDecoder = Rlp.GetDecoderOrThrow<TxReceipt>();

        ArrayPoolList<ArrayPoolList<byte>> encoded = [with(receipts.Length)];
        try
        {
            foreach (TxReceipt receipt in receipts)
            {
                ArrayPoolList<byte> receiptRlp = receiptDecoder.EncodeToArrayPoolList(receipt, behavior);
                try
                {
                    encoded.Add(receiptRlp);
                }
                catch
                {
                    receiptRlp.Dispose();
                    throw;
                }
            }
            return ResultWrapper<RawReceiptsResult?>.Success(new RawReceiptsResult(encoded));
        }
        catch
        {
            foreach (ArrayPoolList<byte> buffer in encoded)
            {
                buffer.Dispose();
            }
            encoded.Dispose();
            throw;
        }
    }

    public ResultWrapper<ArrayPoolList<byte>> debug_getRawBlock(BlockParameter blockParameter)
    {
        Block? block = debugBridge.GetBlock(blockParameter);
        return block is null
            ? ResultWrapper<ArrayPoolList<byte>>.Fail($"Block {blockParameter} was not found", ErrorCodes.ResourceNotFound)
            : ResultWrapper<ArrayPoolList<byte>>.Success(_blockDecoder.EncodeToArrayPoolList(block));
    }

    public ResultWrapper<OwnedByteMemory> debug_getRawBlockAccessList(BlockParameter blockParameter)
    {
        // The access list is stored apart from the body, so a block whose body expired can still serve it,
        // and a pre-Amsterdam one stays -32001 rather than 4444.
        SearchResult<BlockHeader> searchResult = blockFinder.SearchForHeader(blockParameter);
        if (searchResult.IsError && searchResult.Error != BlockFinderExtensions.HeaderNotFound)
        {
            return ResultWrapper<OwnedByteMemory>.Fail(searchResult);
        }

        BlockHeader? header = searchResult.Object;
        if (header?.BlockAccessListHash is null)
        {
            return ResultWrapper<OwnedByteMemory>.Fail("Resource not found", ErrorCodes.BlockAccessListResourceNotFound);
        }

        MemoryManager<byte>? balRlp = blockchainBridge.GetBlockAccessListRlp(header.Number, header.Hash!);

        return balRlp is null
            ? ResultWrapper<OwnedByteMemory>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable)
            : ResultWrapper<OwnedByteMemory>.Success(new OwnedByteMemory(balRlp));
    }

    public ResultWrapper<ArrayPoolList<byte>> debug_getRawHeader(BlockParameter blockParameter)
    {
        BlockHeader? header = blockFinder.FindHeader(blockParameter);
        return header is null
            ? ResultWrapper<ArrayPoolList<byte>>.Fail($"Block {blockParameter} was not found", ErrorCodes.ResourceNotFound)
            : ResultWrapper<ArrayPoolList<byte>>.Success(Rlp.GetDecoderOrThrow<BlockHeader>().EncodeToArrayPoolList(header));
    }

    public Task<ResultWrapper<SyncReportSummary>> debug_getSyncStage() => ResultWrapper<SyncReportSummary>.Success(debugBridge.GetCurrentSyncStage());

    public ResultWrapper<IEnumerable<string>> debug_standardTraceBlockToFile(Hash256 blockHash, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        BlockHeader? header = TryGetHeader<IEnumerable<string>>(blockHash, out ResultWrapper<IEnumerable<string>>? headerError, requireBody: true);
        if (headerError is null && header!.IsGenesis)
            return GetGenesisFileTraceFailure(header, options);
        headerError ??= CheckFileTraceTransaction(header!, options);
        headerError ??= CheckTraceBaseState<IEnumerable<string>>(header!);
        if (headerError is not null)
        {
            return headerError;
        }

        IEnumerable<string>? files = debugBridge.TraceBlockToFile(blockHash, cancellationToken, options);

        if (_logger.IsTrace) _logger.Trace($"{nameof(debug_standardTraceBlockToFile)} request {blockHash}, result: {files}");

        return ResultWrapper<IEnumerable<string>>.Success(files);
    }

    public ResultWrapper<IEnumerable<string>> debug_standardTraceBadBlockToFile(Hash256 blockHash, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        BlockHeader? header = TryGetHeader<IEnumerable<string>>(blockHash, out ResultWrapper<IEnumerable<string>>? headerError, badBlocksOnly: true);
        if (headerError is null && header!.IsGenesis)
            return GetGenesisFileTraceFailure(header, options, badBlocksOnly: true);
        headerError ??= CheckFileTraceTransaction(header!, options, badBlocksOnly: true);
        headerError ??= CheckTraceBaseState<IEnumerable<string>>(header!);
        if (headerError is not null)
        {
            return headerError;
        }

        IEnumerable<string>? files = debugBridge.TraceBadBlockToFile(blockHash, cancellationToken, options);

        if (_logger.IsTrace) _logger.Trace($"{nameof(debug_standardTraceBadBlockToFile)} request {blockHash}, result: {files}");

        return ResultWrapper<IEnumerable<string>>.Success(files);
    }

    private ResultWrapper<IEnumerable<string>> GetGenesisFileTraceFailure(BlockHeader header, GethTraceOptions? options, bool badBlocksOnly = false)
    {
        // Geth checks a nonzero transaction filter before rejecting genesis.
        if (options?.TxHash is { } txHash && txHash != Hash256.Zero)
        {
            if (badBlocksOnly)
            {
                foreach (Block block in debugBridge.GetBadBlocks())
                    if (ContainsTransaction(block, header.Hash!, txHash))
                        return ResultWrapper<IEnumerable<string>>.Fail("genesis is not traceable", ErrorCodes.InvalidInput);
            }
            else if (ContainsTransaction(blockFinder.FindBlock(header.Hash!, header.Number), header.Hash!, txHash))
            {
                return ResultWrapper<IEnumerable<string>>.Fail("genesis is not traceable", ErrorCodes.InvalidInput);
            }
            return ResultWrapper<IEnumerable<string>>.Fail($"transaction {txHash} not found in block", ErrorCodes.InvalidInput);
        }
        return ResultWrapper<IEnumerable<string>>.Fail("genesis is not traceable", ErrorCodes.InvalidInput);

        static bool ContainsTransaction(Block? block, Hash256 blockHash, Hash256 txHash)
        {
            if (block is null || block.Hash != blockHash) return false;
            foreach (Transaction transaction in block.Transactions)
                if (transaction.Hash == txHash) return true;
            return false;
        }
    }

    /// <summary>Fails when <see cref="GethTraceOptions.TxHash"/> names a transaction that is not in the traced block.</summary>
    /// <remarks>As in Geth, this is checked before the block's base state, and a zero hash is no filter.</remarks>
    private ResultWrapper<IEnumerable<string>>? CheckFileTraceTransaction(BlockHeader header, GethTraceOptions? options, bool badBlocksOnly = false)
    {
        if (options?.TxHash is not { } txHash || txHash == Hash256.Zero)
            return null;

        if (badBlocksOnly)
        {
            // The first bad block with this hash is the one traced.
            foreach (Block block in debugBridge.GetBadBlocks())
                if (block.Hash == header.Hash)
                    return Contains(block, txHash) ? null : NotFound(txHash);
            return null;
        }

        return blockFinder.FindBlock(header.Hash!, header.Number) is { } canonical && !Contains(canonical, txHash) ? NotFound(txHash) : null;

        static bool Contains(Block block, Hash256 txHash) => Array.Exists(block.Transactions, transaction => transaction.Hash == txHash);

        static ResultWrapper<IEnumerable<string>> NotFound(Hash256 txHash) =>
            ResultWrapper<IEnumerable<string>>.Fail($"transaction {txHash} not found in block", ErrorCodes.InvalidInput);
    }

    private const string ExistingFileError = "location would overwrite an existing file";
    private const string AbsoluteLocalPathError = "file path must be an absolute local path";
    private const int FileReadChunkSize = 1 << 20;

    // Non-string arguments arrive as their raw JSON text, so a relative path could be "123" or "{}".
    // Only a drive root is local on Windows: UNC and device forms such as \\host\share or \??\UNC\host\share open a
    // connection to another host. POSIX leaves a leading "//" implementation-defined, so it is refused too.
    private static bool IsAbsoluteLocalPath(string path) =>
        OperatingSystem.IsWindows()
            ? path is [var drive, ':', '/' or '\\', ..] && char.IsAsciiLetter(drive)
            : path is ['/', ..] and not ['/', '/', ..];

    public ResultWrapper<IEnumerable<BadBlock>?> debug_getBadBlocks(string? file = null)
    {
        IEnumerable<Block> blocks = debugBridge.GetBadBlocks();
        if (file is null)
        {
            return ResultWrapper<IEnumerable<BadBlock>?>.Success(blocks.Select(ToBadBlock));
        }

        if (!IsAbsoluteLocalPath(file))
        {
            return ResultWrapper<IEnumerable<BadBlock>?>.Fail(AbsoluteLocalPathError, ErrorCodes.InvalidParams);
        }

        // Checked up front to fail before serializing, and so an existing directory fails the same way on every
        // platform; the move below stays the final guard.
        if (Path.Exists(file))
        {
            return ResultWrapper<IEnumerable<BadBlock>?>.Fail(ExistingFileError, ErrorCodes.Default);
        }

        // Written next to the target and moved into place, so the target never holds a partial file and a failed
        // write only removes the file this call created.
        string temporaryFile = $"{file}.{Guid.NewGuid():N}.tmp";
        using RentedTimeout timeout = jsonRpcConfig.RentTimeout();
        CancellationToken token = timeout.Token;
        try
        {
            using FileStream stream = new(temporaryFile, FileMode.CreateNew, FileAccess.Write);
            // The synchronous serializer takes no token, so the timeout is checked before each block, the unit of work.
            EthereumJsonSerializer.SerializeToStream(stream, ToBadBlocksUntilCancelled(blocks, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            DeleteTemporaryFile(temporaryFile);
            throw;
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"{nameof(debug_getBadBlocks)} failed to write {file}: {e.Message}");
            DeleteTemporaryFile(temporaryFile);
            return ResultWrapper<IEnumerable<BadBlock>?>.Fail(e.Message, ErrorCodes.Default);
        }

        try
        {
            File.Move(temporaryFile, file, overwrite: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DeleteTemporaryFile(temporaryFile);
            return ResultWrapper<IEnumerable<BadBlock>?>.Fail(e is IOException && Path.Exists(file) ? ExistingFileError : e.Message, ErrorCodes.Default);
        }

        return ResultWrapper<IEnumerable<BadBlock>?>.Success(null);

        BadBlock ToBadBlock(Block block) => new(block, true, specProvider, _blockDecoder, blockForRpcFactory);

        IEnumerable<BadBlock> ToBadBlocksUntilCancelled(IEnumerable<Block> source, CancellationToken cancellationToken)
        {
            foreach (Block block in source)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ToBadBlock(block);
            }
        }

        void DeleteTemporaryFile(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (_logger.IsWarn) _logger.Warn($"{nameof(debug_getBadBlocks)} failed to remove temporary file {path}: {e.Message}");
            }
        }
    }

    private CancellationTokenSource BuildTimeoutCancellationTokenSource() =>
        jsonRpcConfig.BuildTimeoutCancellationToken();

    public ResultWrapper<IReadOnlyList<SimulateBlockResult<GethLikeTxTrace>>> debug_simulateV1(
        SimulatePayload<TransactionForRpc> payload, BlockParameter? blockParameter = null, GethTraceOptions? options = null, CancellationToken cancellationToken = default) =>
        RejectInlineTracer(options)
            ? ResultWrapper<IReadOnlyList<SimulateBlockResult<GethLikeTxTrace>>>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams)
            : new SimulateTxExecutor<GethLikeTxTrace>(blockchainBridge, blockFinder, jsonRpcConfig, specProvider,
                new GethStyleSimulateBlockTracerFactory(WithBufferedLimit(options) with { IsSimulation = true }), _secondsPerSlot)
            .Execute(payload, blockParameter, cancellationToken: cancellationToken);

    public ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> debug_traceCallMany(TransactionBundle[] bundles, BlockParameter? blockParameter = null, GethTraceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (RejectInlineTracer(options)) return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);

        if (bundles is null)
            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail("Bundles array cannot be null", ErrorCodes.InvalidParams);

        if (bundles.Length == 0)
            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Success(Array.Empty<GethLikeTxTrace[]>());

        for (int i = 0; i < bundles.Length; i++)
        {
            if (bundles[i]?.Transactions is not { } transactions)
                return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail($"Bundle at index {i} has null transactions", ErrorCodes.InvalidParams);

            if (Array.IndexOf(transactions, null) >= 0)
                return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail($"Bundle at index {i} has a null transaction", ErrorCodes.InvalidParams);
        }

        blockParameter ??= BlockParameter.Latest;

        BlockHeader header = TryGetHeaderAndCheckState(blockParameter, out ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>? headerError)!;
        if (headerError is not null)
        {
            return headerError;
        }

        if (BlockchainBridge.GetUnsupportedBlockOverrideError(options?.BlockOverrides) is { } overrideError)
            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail(overrideError, ErrorCodes.InvalidParams);

        if (bundles.Any(static b => b.BlockOverride?.Withdrawals is not null))
            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail(BlockOverride.WithdrawalsNotSupported, ErrorCodes.InvalidParams);

        if (StateOverrideValidation.GetStorageConflictError(options?.StateOverrides) is { } storageError)
            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail(storageError, ErrorCodes.InvalidInput);

        if (options?.TxIndex is not null) options = options with { TxIndex = null };

        return bundles.Any(b => b.BlockOverride is not null || b.StateOverrides is not null)
            ? TraceCallManyWithOverrides(bundles, options, header, cancellationToken)
            : TraceCallMany(bundles, new BlockParameter(header.Hash!), options, header);
    }

    private ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> TraceCallMany(TransactionBundle[] bundles, BlockParameter blockParameter, GethTraceOptions? options, BlockHeader header)
    {
        if (CanStreamStructLogs(options))
        {
            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Success(BuildStreamingBundleResult(bundles, blockParameter, options, header));
        }

        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();
        try
        {
            IEnumerable<IEnumerable<GethLikeTxTrace>> bundleTraces = debugBridge
                .GetBundleTraces(bundles, blockParameter, jsonRpcConfig.GasCap, timeout.Token, WithBufferedLimit(options));

            if (_logger.IsTrace)
            {
                int totalTransactions = bundles.Sum(b => b.Transactions?.Length ?? 0);
                _logger.Trace($"{nameof(debug_traceCallMany)} completed: {bundles.Length} bundles, {totalTransactions} transactions via simple path");
            }

            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Deferred(StreamBundleTraces(bundleTraces, timeout));
        }
        catch
        {
            timeout.Dispose();
            throw;
        }
    }

    private GethLikeTxTraceStreamingBundleResult BuildStreamingBundleResult(
        TransactionBundle[] bundles,
        BlockParameter blockParameter,
        GethTraceOptions? options,
        BlockHeader header)
    {
        CancellationTokenSource timeoutCts = BuildTimeoutCancellationTokenSource();
        try
        {
            GethTraceOptions effective = ApplyTracerPolicy(options);
            return new GethLikeTxTraceStreamingBundleResult(
                debugBridge,
                bundles,
                blockParameter,
                jsonRpcConfig.GasCap,
                effective,
                timeoutCts,
                _logger)
            {
                // Bundles without their own block overrides run on the header with the trace options' overrides applied.
                Header = header,
                Spec = specProvider.GetSpec(options?.BlockOverrides?.ApplyTo(header) ?? header)
            };
        }
        catch
        {
            timeoutCts.Dispose();
            throw;
        }
    }

    // Bind the timeout CTS lifetime to enumerator disposal so the lazy bundle pipeline
    // can keep using the cancellation token after this method returns (JSON-RPC serializes
    // the result lazily). Disposing the CTS earlier breaks downstream token consumers
    // (e.g. WaitHandle access throws ObjectDisposedException).
    private static IEnumerable<IEnumerable<GethLikeTxTrace>> StreamBundleTraces(
        IEnumerable<IEnumerable<GethLikeTxTrace>> bundleTraces,
        CancellationTokenSource cancellationTokenSource)
    {
        using (cancellationTokenSource)
        {
            foreach (IEnumerable<GethLikeTxTrace> traces in bundleTraces)
            {
                yield return traces;
            }
        }
    }

    private ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>> TraceCallManyWithOverrides(TransactionBundle[] bundles, GethTraceOptions? options, BlockHeader header, CancellationToken cancellationToken)
    {
        // Bundle overrides run the bundles as one cumulative simulation, which has no place for options applied
        // afresh to every call, so reject the mix rather than silently drop the options.
        if (options?.StateOverrides is { Count: > 0 } || options?.BlockOverrides is { } blockOverrides && BlockchainBridge.HasBlockOverrides(blockOverrides))
        {
            foreach (TransactionBundle bundle in bundles)
            {
                if (StateOverrideValidation.GetStorageConflictError(bundle.StateOverrides) is { } storageError)
                    return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail(storageError, ErrorCodes.InvalidInput);
            }

            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail("options.stateOverrides and options.blockOverrides cannot be combined with bundle blockOverride or stateOverrides", ErrorCodes.InvalidInput);
        }

        SimulatePayload<TransactionForRpc> simulatePayload = new()
        {
            BlockStateCalls = bundles.Select(bundle => new BlockStateCall<TransactionForRpc>
            {
                BlockOverrides = bundle.BlockOverride,
                StateOverrides = bundle.StateOverrides,
                Calls = bundle.Transactions
            }).ToList()
        };

        // SimulateTxExecutor inserts filler blocks between bundles when BlockOverride.Number has gaps.
        // Pre-compute the block each bundle targets so we can drop fillers from the result, keeping a 1:1
        // mapping to the input bundles, and cap its default gas by that block's spec.
        HashSet<ulong> bundleBlockNumbers = [with(bundles.Length)];
        ulong lastBlockNumber = header.Number;
        ulong lastBlockTime = header.Timestamp;
        foreach (TransactionBundle bundle in bundles)
        {
            ulong number = bundle.BlockOverride.GetBlockNumber(lastBlockNumber);
            // SimulateTxExecutor's clock: each filler and the bundle's own block advance one slot. Out-of-order
            // numbers make this meaningless, but SimulateTxExecutor rejects those before anything runs.
            ulong time = bundle.BlockOverride?.Time ?? lastBlockTime + (number - lastBlockNumber) * _secondsPerSlot;
            bundleBlockNumbers.Add(number);
            FillOmittedGas(bundle, specProvider.GetSpec(number, time));
            lastBlockNumber = number;
            lastBlockTime = time;
        }

        ResultWrapper<IReadOnlyList<SimulateBlockResult<GethLikeTxTrace>>> simulationResult =
            new SimulateTxExecutor<GethLikeTxTrace>(
                blockchainBridge,
                blockFinder,
                jsonRpcConfig,
                specProvider,
                new GethStyleSimulateBlockTracerFactory(options: WithBufferedLimit(options)),
                _secondsPerSlot,
                // These are calls, not a simulation, so a lone blob fee cap is rejected as it is without overrides.
                readLoneBlobFeeCapAsAbsent: false,
                // A bundle call runs as eth_call does: the block gas limit does not bound it, which FillOmittedGas relies on.
                callSemantics: true
            ).Execute(simulatePayload, null, searchResult: new(header), cancellationToken: cancellationToken);

        if (simulationResult.ErrorCode != 0)
        {
            string errorMessage = simulationResult.Result.Error ?? $"Simulation failed with error code {simulationResult.ErrorCode}.";
            if (_logger.IsWarn) _logger.Warn($"debug_traceCallMany simulation failed: Code={simulationResult.ErrorCode}, Details={errorMessage}");
            return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Fail(errorMessage, simulationResult.ErrorCode);
        }

        IEnumerable<IEnumerable<GethLikeTxTrace>> bundleTraces = simulationResult.Data
            .Where(blockResult => blockResult.Number is ulong n && bundleBlockNumbers.Contains(n))
            .Select(blockResult => (IEnumerable<GethLikeTxTrace>)blockResult.Traces);

        return ResultWrapper<IEnumerable<IEnumerable<GethLikeTxTrace>>>.Success(bundleTraces);
    }

    /// <summary>Defaults each omitted or zero gas in <paramref name="bundle"/> to the RPC gas cap.</summary>
    /// <remarks>
    /// The fill-in makes the gas look caller-supplied to <see cref="SimulateTxExecutor{TTrace}"/>, which then skips
    /// both gas-less clamps, so cap it here as the gas-less arm of <c>ToTransaction</c> does, by the spec of the
    /// block the bundle actually runs in rather than its parent's.
    /// </remarks>
    private void FillOmittedGas(TransactionBundle bundle, IReleaseSpec spec)
    {
        ulong? defaultGas = jsonRpcConfig.GasCap.IsGasCapped()
            ? Math.Min(jsonRpcConfig.GasCap!.Value, spec.GetProcessorEnforcedTxGasLimitCap())
            : null;
        foreach (TransactionForRpc call in bundle.Transactions)
        {
            if (!call.Gas.IsGasCapped())
            {
                call.Gas = defaultGas;
            }
        }
    }

    private static ResultWrapper<TResult> GetFailureResult<TResult, TSearch>(SearchResult<TSearch> searchResult, bool isTemporary)
        where TSearch : class =>
        ResultWrapper<TResult>.Fail(searchResult, isTemporary && searchResult.ErrorCode == ErrorCodes.ResourceNotFound);

    private static ResultWrapper<TResult> GetStateFailureResult<TResult>(BlockHeader header) =>
        ResultWrapper<TResult>.Fail($"No state available for block {header.ToString(BlockHeader.Format.FullHashAndNumber)}", ErrorCodes.ResourceUnavailable);

    private static ResultWrapper<TResult> GetRlpDecodingFailureResult<TResult>(string diagnostic, bool redactDiagnostic = false) =>
        ResultWrapper<TResult>.Fail(redactDiagnostic ? "could not decode block" : $"could not decode block: {diagnostic}", ErrorCodes.InvalidInput);

    /// <summary>
    /// Resolves the header for <paramref name="blockParameter"/>, without checking state availability.
    /// </summary>
    /// <returns>The resolved header, or <see langword="null"/> when <paramref name="error"/> is set.</returns>
    private BlockHeader? TryGetHeader<TResult>(BlockParameter blockParameter, out ResultWrapper<TResult>? error)
    {
        SearchResult<BlockHeader> searchResult = blockFinder.SearchForHeader(blockParameter);

        if (searchResult.IsError)
        {
            error = GetFailureResult<TResult, BlockHeader>(searchResult, debugBridge.HaveNotSyncedHeadersYet());
            return null;
        }

        error = null;
        return searchResult.Object;
    }

    /// <summary>
    /// Resolves the header for <paramref name="blockHash"/>, without checking state availability.
    /// </summary>
    /// <returns>The resolved header, or <see langword="null"/> when <paramref name="error"/> is set.</returns>
    /// <remarks>
    /// Lookup order must match the replay: intermediate roots use <paramref name="searchBadBlocks"/> to fall back
    /// to the bad-block store after the block tree. Bad-block file tracing uses <paramref name="badBlocksOnly"/>
    /// to bypass the block tree, taking precedence over <paramref name="searchBadBlocks"/>.
    /// Whole-block replays use <paramref name="requireBody"/> to reject tree headers whose bodies are missing.
    /// </remarks>
    private BlockHeader? TryGetHeader<TResult>(Hash256 blockHash, out ResultWrapper<TResult>? error, bool searchBadBlocks = false, bool badBlocksOnly = false, bool requireBody = false)
    {
        BlockHeader? header = badBlocksOnly ? null : blockFinder.FindHeader(blockHash);
        if (requireBody && header is not null
            && !blockFinder.HasBlock(header.Number, blockHash) && blockFinder.FindBlock(blockHash, header.Number) is null)
        {
            header = null;
        }
        if (header is null && (searchBadBlocks || badBlocksOnly))
        {
            foreach (Block block in debugBridge.GetBadBlocks())
            {
                if (block.Hash != blockHash) continue;
                header = block.Header;
                break;
            }
        }

        if (header is null)
        {
            error = GetFailureResult<TResult, BlockHeader>(
                new SearchResult<BlockHeader>(badBlocksOnly ? $"bad block {blockHash} not found" : $"block {blockHash} not found", ErrorCodes.ResourceNotFound),
                debugBridge.HaveNotSyncedHeadersYet());
            return null;
        }

        error = null;
        return header;
    }

    /// <summary>
    /// Resolves the header for <paramref name="blockParameter"/> and checks that its own state is available.
    /// </summary>
    /// <returns>The resolved header, or <see langword="null"/> when <paramref name="error"/> is set.</returns>
    private BlockHeader? TryGetHeaderAndCheckState<TResult>(BlockParameter blockParameter, out ResultWrapper<TResult>? error)
    {
        BlockHeader? header = TryGetHeader<TResult>(blockParameter, out error);
        if (header is null)
        {
            return null;
        }

        if (!blockchainBridge.HasStateForBlock(header))
        {
            error = GetStateFailureResult<TResult>(header);
            return null;
        }

        return header;
    }

    /// <summary>
    /// Resolves the header for <paramref name="blockHash"/> and checks that its own state is available.
    /// </summary>
    /// <returns>The resolved header, or <see langword="null"/> when <paramref name="error"/> is set.</returns>
    private BlockHeader? TryGetHeaderAndCheckState<TResult>(Hash256 blockHash, out ResultWrapper<TResult>? error)
    {
        BlockHeader? header = TryGetHeader<TResult>(blockHash, out error);
        if (header is null)
        {
            return null;
        }

        if (!blockchainBridge.HasStateForBlock(header))
        {
            error = GetStateFailureResult<TResult>(header);
            return null;
        }

        return header;
    }

    /// <summary>
    /// Checks that the state a whole-block replay of <paramref name="header"/> starts from is available.
    /// </summary>
    /// <returns>The failure to return to the caller, or <see langword="null"/> when the state is available.</returns>
    /// <remarks>
    /// Replaying a block re-executes it on top of its parent, so the state that has to be available is the
    /// parent's and not the block's own: <see cref="GethStyleTracer"/> seeds the processing scope with the
    /// parent header. Genesis has no parent, so it is replayed from the pre-genesis empty state
    /// (<see cref="Nethermind.Evm.State.IWorldState.PreGenesis"/>) and needs no committed state at all.
    /// </remarks>
    private ResultWrapper<TResult>? CheckTraceBaseState<TResult>(BlockHeader header)
    {
        if (header.IsGenesis)
        {
            return null;
        }

        BlockHeader? parent = blockFinder.FindParentHeader(header, BlockTreeLookupOptions.None);

        if (parent is null)
        {
            return ResultWrapper<TResult>.Fail(
                $"Cannot find parent header for block {header.ToString(BlockHeader.Format.FullHashAndNumber)}",
                ErrorCodes.ResourceUnavailable);
        }

        return blockchainBridge.HasStateForBlock(parent) ? null : GetStateFailureResult<TResult>(parent);
    }

    private Block? TryGetBlockAndCheckState<TResult>(byte[] blockRlp, out ResultWrapper<TResult>? error, bool requireCompleteInput = false, bool redactDecodingDiagnostic = false)
    {
        Block? block;
        bool decodingBlock = false;

        try
        {
            if (blockRlp.Length == 0)
            {
                error = GetRlpDecodingFailureResult<TResult>("EOF", redactDecodingDiagnostic);
                return null;
            }

            ReadOnlySpan<byte> encoded = blockRlp;
            if (encoded[0] > 0xf7)
            {
                int lengthOfLength = encoded[0] - 0xf7;
                if (lengthOfLength >= encoded.Length)
                    throw new RlpReaderException("rlp: value size exceeds available input length");

                // Bound the root's eight-byte RLP length before the int-sized reader sees it.
                if (encoded[1] != 0)
                {
                    ulong length = 0;
                    for (int i = 1; i <= lengthOfLength; i++)
                        length = (length << 8) | encoded[i];
                    if (length >= 56 && length > (ulong)(encoded.Length - lengthOfLength - 1))
                        throw new RlpReaderException("rlp: value size exceeds available input length");
                }
            }

            RlpReader context = new(blockRlp);
            RlpReader root = context;
            root.SkipItem();
            decodingBlock = true;
            block = requireCompleteInput ? _blockDecoder.DecodeComplete(ref context) : _blockDecoder.Decode(ref context);
            if (block is null)
            {
                error = GetRlpDecodingFailureResult<TResult>("rlp: too few elements for types.extblock", redactDecodingDiagnostic);
                return null;
            }
        }
        catch (RlpReaderException exception)
        {
            string diagnostic = !decodingBlock && exception.Message == "RLP data is truncated: not enough bytes for the declared length prefix"
                ? "rlp: value size exceeds available input length" : exception.Message;
            error = GetRlpDecodingFailureResult<TResult>(diagnostic, redactDecodingDiagnostic);
            return null;
        }

        error = CheckTraceBaseState<TResult>(block.Header);
        return error is null ? block : null;
    }

    private ResultWrapper<TResult>? CheckReplayGasCap<TResult>(ReadOnlySpan<Transaction> transactions, int targetIndex)
    {
        if (_supportsPrefixReplay && targetIndex >= 0)
            transactions = transactions[..(targetIndex + 1)];

        ulong gasCap = jsonRpcConfig.GasCap.EffectiveGasCap();
        if (gasCap == ulong.MaxValue) return null;

        foreach (Transaction transaction in transactions)
        {
            // A frame transaction's gas limit sums its frames' limits, proof frames included.
            if (transaction.GasLimit > gasCap)
            {
                return ResultWrapper<TResult>.Fail($"Signed transaction gas limit exceeds the RPC gas cap of {gasCap}.",
                    ErrorCodes.ClientLimitExceededError);
            }
        }

        return null;
    }

    public ResultWrapper<Witness> debug_executionWitness(BlockParameter blockParameter)
    {
        Block? block = blockFinder.FindBlock(blockParameter);
        if (block is null)
        {
            return ResultWrapper<Witness>.Fail($"Unable to find block {blockParameter}", ErrorCodes.ResourceNotFound);
        }
        else if (block.Number == 0)
        {
            // Cannot generate witness for genesis block as the block itself does not contain any transaction
            // responsible for the state setup. It is the weak subjectivity starting point to trust.
            return ResultWrapper<Witness>.Fail($"Cannot generate witness for genesis block", ErrorCodes.InvalidInput);
        }

        BlockHeader? parent = blockFinder.FindHeader(block.ParentHash!);
        if (parent is null)
        {
            return ResultWrapper<Witness>.Fail($"Unable to find parent for block {blockParameter}", ErrorCodes.ResourceNotFound);
        }
        return ResultWrapper<Witness>.Success(blockchainBridge.GenerateExecutionWitness(parent, block));
    }
}
