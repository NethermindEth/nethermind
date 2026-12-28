// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Pipelines;
using System.Text.Json;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Logging;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Serialization.Json;
using Nethermind.State;
using Nethermind.Trie;

namespace Nethermind.JsonRpc.TraceStore;

/// <summary>
/// Module for tracing using database
/// </summary>
public class TraceStoreRpcModule(ITraceRpcModule traceModule,
    IDb traceStore,
    IBlockFinder blockFinder,
    IReceiptFinder receiptFinder,
    ISpecProvider specProvider,
    ITraceSerializer<ParityLikeTxTrace> traceSerializer,
    ParityTraceTypes storedTraceTypes,
    IJsonRpcConfig jsonRpcConfig,
    ILogManager logManager,
    int parallelization = 0,
    TraceAddressIndex? addressIndex = null,
    IStateReader? stateReader = null) : ITraceRpcModule
{
    private readonly IDb _traceStore = traceStore;
    private readonly ITraceRpcModule _traceModule = traceModule;
    private readonly IBlockFinder _blockFinder = blockFinder;
    private readonly IReceiptFinder _receiptFinder = receiptFinder;
    private readonly ITraceSerializer<ParityLikeTxTrace> _traceSerializer = traceSerializer;
    private readonly ParityTraceTypes _storedTraceTypes = storedTraceTypes;
    private readonly IJsonRpcConfig _jsonRpcConfig = jsonRpcConfig;
    private readonly int _parallelization = parallelization;
    private readonly TraceAddressIndex? _addressIndex = addressIndex;
    private readonly IStateReader? _stateReader = stateReader;
    private readonly ILogger _logger = logManager.GetClassLogger<TraceStoreRpcModule>();

    private static readonly IDictionary<ParityTraceTypes, Action<ParityLikeTxTrace>> _filters = new Dictionary<ParityTraceTypes, Action<ParityLikeTxTrace>>
    {
        { ParityTraceTypes.Trace, FilterTrace },
        { ParityTraceTypes.StateDiff , FilterStateDiff },
        { ParityTraceTypes.VmTrace, FilterVmTrace }
    };

    // What live trace_block and trace_filter trace.
    private const ParityTraceTypes BlockTraceTypes = ParityTraceTypes.Trace | ParityTraceTypes.Rewards;
    private const int StoredTraceReadWindow = 64;
    private const int IndexCandidateBatchSize = 256;
    private const string ChainChangedError = "Canonical chain changed during trace_filter; retry the request.";

    // The store can only answer for what it records; anything else falls back to live tracing.
    private bool IsStored(ParityTraceTypes traceTypes) => (traceTypes & ~_storedTraceTypes) == ParityTraceTypes.None;

    private static IEnumerable<ParityTxTraceFromStore> FlattenStoreItems(List<ParityLikeTxTrace> traces) =>
        traces.SelectMany(ParityTxTraceFromStore.FromTxTrace);

    private static void FlushPipe(Utf8JsonWriter writer, PipeWriter? pipeWriter, CancellationToken ct)
    {
        if (pipeWriter is null) return;
        writer.Flush();
        pipeWriter.FlushAsync(ct).SafeWait();
    }

    private ResultWrapper<IEnumerable<T>> BuildStoreStreamingResult<T>(
        Action<Utf8JsonWriter, PipeWriter?, CancellationToken> runStreaming,
        Func<IEnumerable<T>> runBuffered,
        CancellationTokenSource? timeoutCts = null)
    {
        if (!_jsonRpcConfig.EnableTracingStreamMode)
        {
            using (timeoutCts)
            {
                return ResultWrapper<IEnumerable<T>>.Success(runBuffered());
            }
        }

        timeoutCts ??= _jsonRpcConfig.BuildTimeoutCancellationToken();
        try
        {
            return ResultWrapper<IEnumerable<T>>.Success(new ParityTxTraceStreamingResult<T>(runStreaming, timeoutCts, _logger)
            {
                MaterializeForInProcess = runBuffered,
            });
        }
        catch
        {
            timeoutCts.Dispose();
            throw;
        }
    }

    public ResultWrapper<ParityTxTraceFromReplay> trace_call(TransactionForRpc call, string[] traceTypes, BlockParameter? blockParameter = null,
        Dictionary<Address, AccountOverride>? stateOverride = null) =>
        _traceModule.trace_call(call, traceTypes, blockParameter, stateOverride);

    public ResultWrapper<IReadOnlyList<SimulateBlockResult<ParityLikeTxTrace>>> trace_simulateV1(
        SimulatePayload<TransactionForRpc> payload, BlockParameter? blockParameter = null, string[]? traceTypes = null, CancellationToken cancellationToken = default) => _traceModule.trace_simulateV1(payload, blockParameter, traceTypes, cancellationToken);

    public ResultWrapper<IEnumerable<ParityTxTraceFromReplay>> trace_callMany(TraceCallManyRequest calls, BlockParameter? blockParameter = null) =>
        _traceModule.trace_callMany(calls, blockParameter);

    public ResultWrapper<ParityTxTraceFromReplay> trace_rawTransaction(byte[] data, string[] traceTypes) =>
        _traceModule.trace_rawTransaction(data, traceTypes);

    public ResultWrapper<ParityTxTraceFromReplay?> trace_replayTransaction(Hash256 txHash, string[] traceTypes, bool traceNonCanonical = false)
    {
        if (TraceRpcModule.TryGetParityTypes(traceTypes, out ParityTraceTypes parityTypes)
            && TryGetStoredTrace(txHash, parityTypes, traceNonCanonical, out ParityLikeTxTrace? storedTrace) && storedTrace is not null)
        {
            return BuildStoreStreamingSingleResult(
                runStreaming: (writer, pipeWriter, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    ParityReplayEnvelopeWriter.WriteFromTrace(writer, storedTrace, includeTxHash: true, EthereumJsonSerializer.JsonOptions);
                    FlushPipe(writer, pipeWriter, ct);
                },
                runBuffered: () => new ParityTxTraceFromReplay(storedTrace, includeTransactionHash: true))!;
        }

        return _traceModule.trace_replayTransaction(txHash, traceTypes, traceNonCanonical);
    }

    private bool TryGetStoredTrace(Hash256 txHash, ParityTraceTypes traceTypes, bool traceNonCanonical, out ParityLikeTxTrace? trace)
    {
        // Live replay can answer a transaction with its block's reward, which a stored transaction trace never holds.
        if ((traceTypes & ParityTraceTypes.Rewards) != ParityTraceTypes.None || !IsStored(traceTypes))
        {
            trace = null;
            return false;
        }

        SearchResult<Hash256> blockHashSearch = _receiptFinder.SearchForReceiptBlockHash(txHash);
        if (blockHashSearch.IsError)
        {
            trace = null;
            return false;
        }

        // The receipt index can still point at a block a reorg replaced; live replay refuses it unless asked not to.
        SearchResult<Block> blockSearch = _blockFinder.SearchForBlock(new BlockParameter(blockHashSearch.Object!, requireCanonical: !traceNonCanonical));
        if (blockSearch.IsError)
        {
            trace = null;
            return false;
        }

        Block block = blockSearch.Object!;
        if (TryGetBlockTraces(block.Header, block, traceTypes, out List<ParityLikeTxTrace>? traces) && traces is not null)
        {
            ParityLikeTxTrace? hit = GetTxTrace(txHash, traces);
            if (hit is not null)
            {
                FilterTrace(hit, traceTypes);
                trace = hit;
                return true;
            }
        }

        trace = null;
        return false;
    }

    private ResultWrapper<ParityTxTraceFromReplay> BuildStoreStreamingSingleResult(
        Action<Utf8JsonWriter, PipeWriter?, CancellationToken> runStreaming,
        Func<ParityTxTraceFromReplay> runBuffered)
    {
        if (!_jsonRpcConfig.EnableTracingStreamMode)
        {
            return ResultWrapper<ParityTxTraceFromReplay>.Success(runBuffered());
        }

        CancellationTokenSource timeoutCts = _jsonRpcConfig.BuildTimeoutCancellationToken();
        try
        {
            return ResultWrapper<ParityTxTraceFromReplay>.Success(new ParityTxTraceFromReplayStreamingResult(runStreaming, timeoutCts, _logger)
            {
                MaterializeForInProcess = runBuffered,
            });
        }
        catch
        {
            timeoutCts.Dispose();
            throw;
        }
    }

    public ResultWrapper<IEnumerable<ParityTxTraceFromReplay>> trace_replayBlockTransactions(BlockParameter blockParameter, string[] traceTypes)
    {
        // The pending tag resolves to the head, whose stored traces are not a pending block's.
        if (TraceRpcModule.IsPending(blockParameter))
        {
            return TraceRpcModule.PendingNotSupported<IEnumerable<ParityTxTraceFromReplay>>();
        }

        SearchResult<BlockHeader> blockSearch = _blockFinder.SearchForHeader(blockParameter, unknownBlockErrorCode: ErrorCodes.StandardResourceNotFound);
        if (blockSearch.IsError)
        {
            return ResultWrapper<IEnumerable<ParityTxTraceFromReplay>>.Fail(blockSearch);
        }

        BlockHeader block = blockSearch.Object!;

        if (TraceRpcModule.TryGetParityTypes(traceTypes, out ParityTraceTypes parityTypes) && IsStored(parityTypes)
            && TryGetBlockTraces(block, block: null, parityTypes, out List<ParityLikeTxTrace>? traces) && traces is not null)
        {
            FilterTraces(traces, parityTypes);

            return BuildStoreStreamingResult<ParityTxTraceFromReplay>(
                runStreaming: (writer, pipeWriter, ct) =>
                {
                    foreach (ParityLikeTxTrace t in traces)
                    {
                        ct.ThrowIfCancellationRequested();
                        ParityReplayEnvelopeWriter.WriteFromTrace(writer, t, includeTxHash: true, EthereumJsonSerializer.JsonOptions);
                        FlushPipe(writer, pipeWriter, ct);
                    }
                },
                runBuffered: () => traces.Select(static t => new ParityTxTraceFromReplay(t, true)));
        }

        return _traceModule.trace_replayBlockTransactions(blockParameter, traceTypes);
    }

    public ResultWrapper<IEnumerable<ParityTxTraceFromStore>> trace_filter(TraceFilterForRpc traceFilterForRpc)
    {
        (BlockParameter fromBlock, BlockParameter toBlock) = traceFilterForRpc.GetBlockRange();
        if (TraceRpcModule.IsPending(fromBlock) || TraceRpcModule.IsPending(toBlock))
        {
            return TraceRpcModule.PendingNotSupported<IEnumerable<ParityTxTraceFromStore>>();
        }

        if (_blockFinder.IsRangeInFuture(fromBlock, toBlock))
        {
            return ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Fail(BlockFinderExtensions.BlockRangeInFuture, ErrorCodes.InvalidParams);
        }

        if (!IsStored(BlockTraceTypes))
        {
            return _traceModule.trace_filter(traceFilterForRpc);
        }

        CancellationTokenSource timeout = _jsonRpcConfig.BuildTimeoutCancellationToken();
        CancellationToken cancellationToken = timeout.Token;
        bool ownsTimeout = true;
        try
        {
            TxTraceFilter filter = new(traceFilterForRpc.FromAddress, traceFilterForRpc.ToAddress, traceFilterForRpc.After ?? 0, traceFilterForRpc.Count, traceFilterForRpc.Mode);

            if (TryBuildIndexedPlan(fromBlock, toBlock, traceFilterForRpc, cancellationToken, out IndexedFilterPlan? plan, out ResultWrapper<IEnumerable<ParityTxTraceFromStore>>? planError))
            {
                if (planError is not null)
                {
                    return planError;
                }

                if (plan is null)
                {
                    return ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Success(filter.FilterTxTraces([]));
                }

                ownsTimeout = false;
                return BuildStoreStreamingResult<ParityTxTraceFromStore>(
                    runStreaming: (writer, pipeWriter, ct) => WriteTraceFilter(ReadIndexedBlockTraces(plan, filter, ct), filter, writer, pipeWriter, ct),
                    runBuffered: () => ReadTraceFilter(ReadIndexedBlockTraces(plan, filter, cancellationToken), filter, cancellationToken),
                    timeout);
            }

            List<Hash256> blockHashes = [];
            BlockHeader? previousStateChecked = null;
            ResultWrapper<IEnumerable<ParityTxTraceFromStore>>? stateFailure = null;
            foreach (SearchResult<BlockHeader> blockSearch in _blockFinder.SearchForHeadersOnMainChain(fromBlock, toBlock, ErrorCodes.StandardResourceNotFound))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (blockSearch.IsError)
                {
                    return ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Fail(blockSearch);
                }

                BlockHeader header = blockSearch.Object!;
                if (header.IsGenesis) continue;

                Hash256 blockHash = header.Hash!;
                if (_stateReader is not null && stateFailure is null && !_traceStore.KeyExists(blockHash))
                {
                    stateFailure = GetLiveTraceStateFailure(header, ref previousStateChecked, cancellationToken);
                }

                blockHashes.Add(blockHash);
            }

            if (stateFailure is not null)
            {
                return stateFailure;
            }

            if (blockHashes.Count == 0)
            {
                return ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Success(filter.FilterTxTraces([]));
            }

            ownsTimeout = false;
            return BuildStoreStreamingResult<ParityTxTraceFromStore>(
                runStreaming: (writer, pipeWriter, ct) => WriteTraceFilter(ReadStoredBlockTraces(blockHashes, filter, ct), filter, writer, pipeWriter, ct),
                runBuffered: () => ReadTraceFilter(ReadStoredBlockTraces(blockHashes, filter, cancellationToken), filter, cancellationToken),
                timeout);
        }
        finally
        {
            if (ownsTimeout) timeout.Dispose();
        }
    }

    private sealed record IndexedFilterPlan(
        List<Hash256> PrefixHashes,
        TraceAddressIndex.Checkpoint Coverage,
        int CoveredFrom,
        int CoveredTo,
        TraceAddressIndex.TraceFilterQuery Query,
        List<Hash256> SuffixHashes);

    private bool TryBuildIndexedPlan(
        BlockParameter fromBlock,
        BlockParameter toBlock,
        TraceFilterForRpc traceFilterForRpc,
        CancellationToken cancellationToken,
        out IndexedFilterPlan? plan,
        out ResultWrapper<IEnumerable<ParityTxTraceFromStore>>? error)
    {
        plan = null;
        error = null;

        if (_addressIndex is null
            || !TraceAddressIndex.TryCreateTraceFilterQuery(traceFilterForRpc.FromAddress, traceFilterForRpc.ToAddress, traceFilterForRpc.Mode, out TraceAddressIndex.TraceFilterQuery query))
        {
            return false;
        }

        // Fall back to SearchForHeadersOnMainChain on any invalid, unknown, non-canonical, unprocessed, or reversed bound so its exact error contract applies.
        BlockHeader? fromHeader = _blockFinder.FindHeader(fromBlock);
        BlockHeader? toHeader = ReferenceEquals(fromBlock, toBlock) ? fromHeader : _blockFinder.FindHeader(toBlock);
        if (fromHeader?.Hash is null || toHeader?.Hash is null)
        {
            return false;
        }

        if (!_blockFinder.IsMainChain(fromHeader) || !_blockFinder.IsMainChain(toHeader))
        {
            return false;
        }

        if (_blockFinder.Head is not { } head || toHeader.Number > head.Number || fromHeader.Number > toHeader.Number)
        {
            return false;
        }

        if (!_blockFinder.HasBlock(fromHeader.Number, fromHeader.Hash)
            || (!ReferenceEquals(fromHeader, toHeader) && !_blockFinder.HasBlock(toHeader.Number, toHeader.Hash)))
        {
            return false;
        }

        if (toHeader.IsGenesis)
        {
            return true;
        }

        ulong rangeFrom = Math.Max(1ul, fromHeader.Number);
        ulong rangeTo = toHeader.Number;

        if (_addressIndex.TryGetCanonicalCoverage(query.NeedsRewards, rangeFrom, rangeTo, cancellationToken) is not { } canonicalCoverage)
        {
            return false;
        }

        TraceAddressIndex.Checkpoint coverage = canonicalCoverage.Coverage;
        BlockHeader? previousStateChecked = null;
        ResultWrapper<IEnumerable<ParityTxTraceFromStore>>? stateFailure = null;

        List<Hash256> prefixHashes = [];
        if (rangeFrom < (ulong)coverage.From)
        {
            ulong prefixEnd = (ulong)coverage.From - 1;
            BlockHeader? lastPrefix = null;
            foreach (SearchResult<BlockHeader> blockSearch in _blockFinder.SearchForHeadersOnMainChain(new BlockParameter(rangeFrom), new BlockParameter(prefixEnd), ErrorCodes.StandardResourceNotFound))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (blockSearch.IsError)
                {
                    error = ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Fail(blockSearch);
                    return true;
                }

                lastPrefix = blockSearch.Object!;
                Hash256 blockHash = lastPrefix.Hash!;
                if (_stateReader is not null && stateFailure is null && !_traceStore.KeyExists(blockHash))
                {
                    stateFailure = GetLiveTraceStateFailure(lastPrefix, ref previousStateChecked, cancellationToken);
                }

                prefixHashes.Add(blockHash);
            }

            if (lastPrefix is null || lastPrefix.Hash != canonicalCoverage.FirstParent)
            {
                return false;
            }
        }

        List<Hash256> suffixHashes = [];
        if (rangeTo > (ulong)coverage.To)
        {
            ulong suffixStart = (ulong)coverage.To + 1;
            bool checkedBoundary = false;
            foreach (SearchResult<BlockHeader> blockSearch in _blockFinder.SearchForHeadersOnMainChain(new BlockParameter(suffixStart), new BlockParameter(rangeTo), ErrorCodes.StandardResourceNotFound))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (blockSearch.IsError)
                {
                    error = ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Fail(blockSearch);
                    return true;
                }

                BlockHeader header = blockSearch.Object!;
                if (!checkedBoundary)
                {
                    if (header.ParentHash != coverage.Hash) return false;
                    checkedBoundary = true;
                }

                Hash256 blockHash = header.Hash!;
                if (_stateReader is not null && stateFailure is null && !_traceStore.KeyExists(blockHash))
                {
                    stateFailure = GetLiveTraceStateFailure(header, ref previousStateChecked, cancellationToken);
                }

                suffixHashes.Add(blockHash);
            }

            if (!checkedBoundary)
            {
                return false;
            }
        }

        if (!IsChainCanonical(coverage)
            || _blockFinder.FindBlockHash(fromHeader.Number) != fromHeader.Hash
            || _blockFinder.FindBlockHash(toHeader.Number) != toHeader.Hash)
        {
            return false;
        }

        if (stateFailure is not null)
        {
            error = stateFailure;
            return true;
        }

        int coveredFrom = (int)Math.Max(rangeFrom, (ulong)coverage.From);
        int coveredTo = (int)Math.Min(rangeTo, (ulong)coverage.To);
        plan = new IndexedFilterPlan(prefixHashes, coverage, coveredFrom, coveredTo, query, suffixHashes);
        return true;
    }

    private ResultWrapper<IEnumerable<ParityTxTraceFromStore>>? GetLiveTraceStateFailure(
        BlockHeader header,
        ref BlockHeader? previousStateChecked,
        CancellationToken cancellationToken)
    {
        if (!_stateReader!.HasStateForBlock(header))
        {
            return GetStateFailureResult(header);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (previousStateChecked is not null && previousStateChecked.Hash == header.ParentHash)
        {
            previousStateChecked = header;
            return null;
        }

        if (header.ParentHash is null)
        {
            return GetStateFailureResult(header);
        }

        SearchResult<BlockHeader> parentSearch = _blockFinder.SearchForHeader(new BlockParameter(header.ParentHash));
        if (parentSearch.IsError)
        {
            return ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Fail(parentSearch);
        }

        if (!_stateReader.HasStateForBlock(parentSearch.Object!))
        {
            return GetStateFailureResult(parentSearch.Object!);
        }

        previousStateChecked = header;
        return null;
    }

    private static ResultWrapper<IEnumerable<ParityTxTraceFromStore>> GetStateFailureResult(BlockHeader header) =>
        ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Fail(
            $"No state available for block {header.ToString(BlockHeader.Format.FullHashAndNumber)}",
            ErrorCodes.ResourceUnavailable);

    private IEnumerable<(Hash256 BlockHash, List<ParityLikeTxTrace>? Traces)> ReadIndexedBlockTraces(
        IndexedFilterPlan plan,
        TxTraceFilter filter,
        CancellationToken cancellationToken)
    {
        if (plan.PrefixHashes.Count > 0)
        {
            foreach ((Hash256 BlockHash, List<ParityLikeTxTrace>? Traces) entry in ReadStoredBlockTraces(plan.PrefixHashes, filter, cancellationToken))
            {
                yield return entry;
            }
        }

        if (!filter.IsExhausted)
        {
            int cursor = plan.CoveredFrom;
            while (cursor <= plan.CoveredTo && !filter.IsExhausted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TraceAddressIndex.CandidateBatch? batch = _addressIndex!.TryFindTraceFilterCandidateBatch(
                    plan.Query, plan.Coverage, cursor, plan.CoveredTo, IndexCandidateBatchSize, cancellationToken);
                if (batch is not { } candidates)
                {
                    if (!IsChainCanonical(plan.Coverage))
                    {
                        throw new RpcErrorException(ErrorCodes.ResourceUnavailable, ChainChangedError);
                    }

                    // Index stopped or invalidated while the chain stayed canonical: scan the remaining covered blocks in bounded windows.
                    foreach ((Hash256 BlockHash, List<ParityLikeTxTrace>? Traces) entry in ReadCanonicalRangeWindowed(cursor, plan.CoveredTo, filter, cancellationToken))
                    {
                        yield return entry;
                    }

                    break;
                }

                if (candidates.Hashes.Length > 0)
                {
                    VerifyCandidateBlocks(candidates.Blocks, candidates.Hashes, cancellationToken);
                    foreach ((Hash256 BlockHash, List<ParityLikeTxTrace>? Traces) entry in ReadStoredBlockTraces(candidates.Hashes, filter, cancellationToken))
                    {
                        yield return entry;
                    }
                }

                if (!candidates.HasMore)
                {
                    break;
                }

                cursor = candidates.Blocks[^1] + 1;
            }

            if (!IsChainCanonical(plan.Coverage))
            {
                throw new RpcErrorException(ErrorCodes.ResourceUnavailable, ChainChangedError);
            }
        }

        if (!filter.IsExhausted && plan.SuffixHashes.Count > 0)
        {
            foreach ((Hash256 BlockHash, List<ParityLikeTxTrace>? Traces) entry in ReadStoredBlockTraces(plan.SuffixHashes, filter, cancellationToken))
            {
                yield return entry;
            }
        }
    }

    private void VerifyCandidateBlocks(int[] blockNumbers, Hash256[] blockHashes, CancellationToken cancellationToken)
    {
        for (int i = 0; i < blockNumbers.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ulong blockNumber = (ulong)blockNumbers[i];
            Hash256 expectedHash = blockHashes[i];
            if (_blockFinder.FindBlockHash(blockNumber) != expectedHash)
            {
                throw new RpcErrorException(ErrorCodes.ResourceUnavailable, ChainChangedError);
            }

            if (!_blockFinder.HasBlock(blockNumber, expectedHash))
            {
                SearchResult<Block> blockSearch = _blockFinder.SearchForBlock(new BlockParameter(expectedHash));
                if (blockSearch.IsError)
                {
                    throw new RpcErrorException(blockSearch.ErrorCode, blockSearch.Error ?? $"Block {blockNumber} unavailable");
                }
            }
        }
    }

    private IEnumerable<(Hash256 BlockHash, List<ParityLikeTxTrace>? Traces)> ReadCanonicalRangeWindowed(
        int from,
        int to,
        TxTraceFilter filter,
        CancellationToken cancellationToken)
    {
        List<Hash256> window = [with((int)Math.Min(StoredTraceReadWindow, (long)to - from + 1))];
        for (int start = from; start <= to && !filter.IsExhausted;)
        {
            int end = (int)Math.Min((long)to, (long)start + StoredTraceReadWindow - 1);
            window.Clear();
            foreach (SearchResult<BlockHeader> blockSearch in _blockFinder.SearchForHeadersOnMainChain(new BlockParameter((ulong)start), new BlockParameter((ulong)end), ErrorCodes.StandardResourceNotFound))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (blockSearch.IsError)
                {
                    throw new RpcErrorException(blockSearch.ErrorCode, blockSearch.Error ?? $"Block range {start}-{end} unavailable");
                }

                window.Add(blockSearch.Object!.Hash!);
            }

            foreach ((Hash256 BlockHash, List<ParityLikeTxTrace>? Traces) entry in ReadStoredBlockTraces(window, filter, cancellationToken))
            {
                yield return entry;
            }

            if (end == int.MaxValue) break;
            start = end + 1;
        }
    }

    private bool IsChainCanonical(TraceAddressIndex.Checkpoint coverage) =>
        _blockFinder.GenesisHash == coverage.Genesis
        && _blockFinder.FindBlockHash((ulong)coverage.To) == coverage.Hash;

    private void WriteTraceFilter(IEnumerable<(Hash256 BlockHash, List<ParityLikeTxTrace>? Traces)> blocks, TxTraceFilter filter, Utf8JsonWriter writer, PipeWriter? pipeWriter, CancellationToken cancellationToken)
    {
        foreach ((Hash256 blockHash, List<ParityLikeTxTrace>? blockTraces) in blocks)
        {
            if (filter.IsExhausted) break;
            cancellationToken.ThrowIfCancellationRequested();
            if (GetLiveTraces(blockHash, blockTraces, cancellationToken) is { } liveTraces)
            {
                foreach (ParityTxTraceFromStore liveTrace in filter.FilterTxTraces(liveTraces))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    TypeInfoJsonSerializer.Serialize(writer, liveTrace, EthereumJsonSerializer.JsonOptions);
                    FlushPipe(writer, pipeWriter, cancellationToken);
                }

                continue;
            }

            foreach (ParityLikeTxTrace trace in blockTraces!)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ParityTxTraceFromStore.Write(writer, trace, filter, EthereumJsonSerializer.JsonOptions, cancellationToken);
                FlushPipe(writer, pipeWriter, cancellationToken);
            }
        }
    }

    private ArrayPoolList<ParityTxTraceFromStore> ReadTraceFilter(IEnumerable<(Hash256 BlockHash, List<ParityLikeTxTrace>? Traces)> blocks, TxTraceFilter filter, CancellationToken cancellationToken)
    {
        ArrayPoolList<ParityTxTraceFromStore> result = [with(16)];
        try
        {
            foreach ((Hash256 blockHash, List<ParityLikeTxTrace>? blockTraces) in blocks)
            {
                if (filter.IsExhausted) break;
                cancellationToken.ThrowIfCancellationRequested();
                result.AddRange(filter.FilterTxTraces(GetLiveTraces(blockHash, blockTraces, cancellationToken) ?? FlattenStoreItems(blockTraces!)));
            }
        }
        catch
        {
            result.Dispose();
            throw;
        }

        return result;
    }

    /// <summary>Traces a block again when it has no stored traces or they are outdated.</summary>
    /// <returns>The new traces, or null when <paramref name="storedTraces"/> are to be served.</returns>
    /// <remarks>
    /// The state or body of the block can be pruned after it was found available, so outdated traces are given up only once the
    /// block is traced in full.
    /// </remarks>
    private IEnumerable<ParityTxTraceFromStore>? GetLiveTraces(Hash256 blockHash, List<ParityLikeTxTrace>? storedTraces, CancellationToken cancellationToken)
    {
        if (storedTraces is null) return TraceBlockLive(blockHash, cancellationToken);
        if (!ShouldTraceAgain(blockHash, header: null, block: null, BlockTraceTypes, storedTraces)) return null;

        try
        {
            return [.. TraceBlockLive(blockHash, cancellationToken)];
        }
        catch (Exception e) when (e is RpcErrorException { Code: ErrorCodes.ResourceUnavailable or ErrorCodes.PrunedHistoryUnavailable or ErrorCodes.ResourceNotFound } or StateNotRetainedException or MissingTrieNodeException)
        {
            if (_logger.IsDebug) _logger.Debug($"Serving the stored traces of block {blockHash}, which can no longer be traced: {e.Message}");
            return null;
        }
    }

    private IEnumerable<ParityTxTraceFromStore> TraceBlockLive(Hash256 blockHash, CancellationToken cancellationToken)
    {
        BlockParameter blockParameter = new(blockHash);
        using ResultWrapper<IEnumerable<ParityTxTraceFromStore>> result = _traceModule is ICancellableBlockTracer liveModule
            ? liveModule.TraceBlockWithCancellation(blockParameter, null, cancellationToken)
            : _traceModule.trace_block(blockParameter);
        if (result.Result.ResultType == Core.ResultType.Failure)
        {
            throw new RpcErrorException(result.ErrorCode, result.Result.Error ?? $"Traces unavailable for block {blockHash}");
        }

        if (result.Data is null) yield break;

        foreach (ParityTxTraceFromStore item in result.Data)
        {
            yield return item;
        }
    }

    private IEnumerable<(Hash256 BlockHash, List<ParityLikeTxTrace>? Traces)> ReadStoredBlockTraces(IReadOnlyList<Hash256> blockHashes, TxTraceFilter filter, CancellationToken cancellationToken)
    {
        if (blockHashes.Count == 0) yield break;

        List<ParityLikeTxTrace>?[] windowTraces = new List<ParityLikeTxTrace>?[Math.Min(StoredTraceReadWindow, blockHashes.Count)];
        for (int start = 0; start < blockHashes.Count; start += StoredTraceReadWindow)
        {
            if (filter.IsExhausted) yield break;

            int length = Math.Min(StoredTraceReadWindow, blockHashes.Count - start);
            ReadStoredTraceWindow(blockHashes, start, windowTraces, length, cancellationToken);

            for (int i = 0; i < length; i++)
            {
                yield return (blockHashes[start + i], windowTraces[i]);
            }
        }
    }

    private void ReadStoredTraceWindow(IReadOnlyList<Hash256> blockHashes, int start, List<ParityLikeTxTrace>?[] windowTraces, int length, CancellationToken cancellationToken)
    {
        if (_parallelization == 1 || length == 1)
        {
            for (int i = 0; i < length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                windowTraces[i] = ReadStoredTraces(blockHashes[start + i]);
            }

            return;
        }

        ParallelOptions options = new() { MaxDegreeOfParallelism = _parallelization == 0 ? -1 : _parallelization, CancellationToken = cancellationToken };
        Parallel.For(0, length, options, i => windowTraces[i] = ReadStoredTraces(blockHashes[start + i]));
    }

    public ResultWrapper<IEnumerable<ParityTxTraceFromStore>> trace_block(BlockParameter blockParameter, string? fork = null)
    {
        if (TraceRpcModule.IsPending(blockParameter))
        {
            return TraceRpcModule.PendingNotSupported<IEnumerable<ParityTxTraceFromStore>>();
        }

        // Fork overrides require live re-execution; bypass the store and delegate directly.
        if (fork is not null)
            return _traceModule.trace_block(blockParameter, fork);

        SearchResult<BlockHeader> blockSearch = _blockFinder.SearchForHeader(blockParameter, unknownBlockErrorCode: ErrorCodes.StandardResourceNotFound);
        if (blockSearch.IsError)
        {
            return ResultWrapper<IEnumerable<ParityTxTraceFromStore>>.Fail(blockSearch);
        }

        BlockHeader block = blockSearch.Object!;
        if (IsStored(BlockTraceTypes) && TryGetBlockTraces(block, block: null, BlockTraceTypes, out List<ParityLikeTxTrace>? traces) && traces is not null)
        {
            return BuildStoreStreamingResult<ParityTxTraceFromStore>(
                runStreaming: (writer, pipeWriter, ct) =>
                {
                    foreach (ParityLikeTxTrace trace in traces)
                    {
                        ct.ThrowIfCancellationRequested();
                        ParityTxTraceFromStore.Write(writer, trace, null, EthereumJsonSerializer.JsonOptions, ct);
                        FlushPipe(writer, pipeWriter, ct);
                    }
                },
                runBuffered: () => FlattenStoreItems(traces));
        }

        return _traceModule.trace_block(blockParameter);
    }

    public ResultWrapper<ParityTxTraceFromStore?> trace_get(Hash256 txHash, long[] traceAddress) =>
        TraceRpcModule.SelectTraceAddress(trace_transaction(txHash), traceAddress);

    public ResultWrapper<IEnumerable<ParityTxTraceFromStore>?> trace_transaction(Hash256 txHash, bool traceNonCanonical = false)
    {
        if (TryGetStoredTrace(txHash, ParityTraceTypes.Trace, traceNonCanonical, out ParityLikeTxTrace? storedTrace) && storedTrace is not null)
        {
            return BuildStoreStreamingResult<ParityTxTraceFromStore>(
                runStreaming: (writer, pipeWriter, ct) =>
                {
                    ParityTxTraceFromStore.Write(writer, storedTrace, null, EthereumJsonSerializer.JsonOptions, ct);
                    FlushPipe(writer, pipeWriter, ct);
                },
                runBuffered: () => ParityTxTraceFromStore.FromTxTrace(storedTrace))!;
        }

        return _traceModule.trace_transaction(txHash, traceNonCanonical);
    }

    private bool TryGetBlockTraces(BlockHeader header, Block? block, ParityTraceTypes traceTypes, out List<ParityLikeTxTrace>? traces)
    {
        Hash256 blockHash = header.Hash!;
        traces = ReadStoredTraces(blockHash);
        if (traces is not null && !ShouldTraceAgain(blockHash, header, block, traceTypes, traces)) return true;

        traces = null;
        return false;
    }

    private List<ParityLikeTxTrace>? ReadStoredTraces(Hash256 blockHash)
    {
        Span<byte> tracesSerialized = _traceStore.GetSpan(blockHash);
        try
        {
            if (!tracesSerialized.IsEmpty)
            {
                List<ParityLikeTxTrace>? tracesDeserialized = _traceSerializer.Deserialize(tracesSerialized);
                if (tracesDeserialized is not null)
                {
                    if (_logger.IsTrace) _logger.Trace($"Found persisted traces for block {blockHash}");
                    return tracesDeserialized;
                }
            }

            return null;
        }
        finally
        {
            _traceStore.DangerousReleaseMemory(tracesSerialized);
        }
    }

    /// <summary>
    /// Whether the requested traces of an EIP-8037 block were stored before traces told state gas from execution gas, and
    /// can be traced again.
    /// </summary>
    /// <remarks>
    /// Such traces count state gas in <c>gasUsed</c>. Once the state or body of the block is pruned they are all there is,
    /// so they are served as stored; the state gas fields they lack tell them apart. They hold no state-gas reservoir, but
    /// neither does an EIP-8141 frame transaction, whose root calls the entry point. A block of such transactions alone
    /// and a store without call traces have nothing to tell them by.
    /// </remarks>
    /// <param name="header">The header of the block, or <c>null</c> to look it up only if its traces may be outdated.</param>
    /// <param name="block">The block, or <c>null</c> to look it up only if needed.</param>
    private bool ShouldTraceAgain(Hash256 blockHash, BlockHeader? header, Block? block, ParityTraceTypes traceTypes, List<ParityLikeTxTrace> traces)
    {
        if ((traceTypes & (ParityTraceTypes.Trace | ParityTraceTypes.VmTrace)) == ParityTraceTypes.None
            || header is not null && !specProvider.GetSpec(header).IsEip8037Enabled)
        {
            return false;
        }

        bool lacksReservoir = false;
        bool callsOnlyEntryPoint = true;
        foreach (ParityLikeTxTrace trace in traces)
        {
            if (trace.Action is not { Type: "call" or "create" } root) continue;
            if (root.StateGasReservoir is not null) return false;
            lacksReservoir = true;
            callsOnlyEntryPoint &= root.To == Eip8141Constants.EntryPointAddress;
        }

        if (!lacksReservoir) return false;

        if (header is null)
        {
            header = _blockFinder.FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            if (header is null || !specProvider.GetSpec(header).IsEip8037Enabled) return false;
        }

        if (callsOnlyEntryPoint)
        {
            // An ordinary transaction can call the entry point too, which only the block's transactions tell.
            block ??= _blockFinder.FindBlock(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, header.Number);
            if (block is null || block.Transactions.All(static tx => tx.Type == TxType.FrameTx)) return false;
        }
        else if (block is null && !_blockFinder.HasBlock(header.Number, blockHash))
        {
            return false;
        }

        BlockHeader? previousStateChecked = null;
        return _stateReader is null || GetLiveTraceStateFailure(header, ref previousStateChecked, CancellationToken.None) is null;
    }

    private static ParityLikeTxTrace? GetTxTrace(Hash256 txHash, List<ParityLikeTxTrace> traces)
    {
        int index = traces.FindIndex(t => t.TransactionHash == txHash);
        return index != -1 ? traces[index] : null;
    }

    private static void FilterTraces(List<ParityLikeTxTrace> traces, ParityTraceTypes traceTypes)
    {
        if ((traceTypes & ParityTraceTypes.Rewards) == 0)
        {
            FilterRewards(traces);
        }

        for (int i = 0; i < traces.Count; i++)
        {
            ParityLikeTxTrace parityLikeTxTrace = traces[i];
            FilterTrace(parityLikeTxTrace, traceTypes);
        }
    }

    private static void FilterTrace(ParityLikeTxTrace parityLikeTxTrace, ParityTraceTypes traceTypes)
    {
        foreach (KeyValuePair<ParityTraceTypes, Action<ParityLikeTxTrace>> filter in _filters)
        {
            if ((traceTypes & filter.Key) == 0)
            {
                filter.Value(parityLikeTxTrace);
            }
        }
    }


    // VmTrace uses flags IsTracingCode, IsTracingInstructions; the latter also records each operation's ex.store.
    private static void FilterVmTrace(ParityLikeTxTrace trace) => trace.VmTrace = null;

    // StateDiff uses flags IsTracingState, IsTracingStorage
    private static void FilterStateDiff(ParityLikeTxTrace trace) => trace.StateChanges = null;

    // A reward entry survives FilterRewards only when rewards are requested; its action is the reward itself, as in live replay.
    private static void FilterTrace(ParityLikeTxTrace trace)
    {
        if (!IsReward(trace))
        {
            trace.Action = null;
        }
    }

    private static bool IsReward(ParityLikeTxTrace trace) => trace.TransactionHash is null && trace.Action?.Type == "reward";

    private static void FilterRewards(List<ParityLikeTxTrace> traces)
    {
        for (int i = traces.Count - 1; i >= 0; i--)
        {
            ParityLikeTxTrace trace = traces[i];
            if (IsReward(trace))
            {
                traces.RemoveAt(i);
            }
            else
            {
                break;
            }
        }
    }
}
