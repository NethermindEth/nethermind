// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Consensus.Receipts;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Db.LogIndex;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Find;
using Nethermind.Int256;
using Nethermind.JsonRpc.Data;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Modules.Eth.Query;

/// <inheritdoc cref="IQueryRpcModule"/>
/// <remarks>
/// A page is built block by block in traversal order and ends at the first block that brings the page to its target, at
/// the range end, or before the block that would exceed the budget: <see cref="IJsonRpcConfig.MaxLogsPerResponse"/>
/// primary objects or half of <see cref="IJsonRpcConfig.Timeout"/>. Objects use the JSON of <c>eth_getBlockByNumber</c>,
/// <c>eth_getBlockReceipts</c> and <c>eth_getLogs</c>; traces need an <see cref="IStoredTraceSource"/>.
/// </remarks>
public sealed class QueryRpcModule(
    IBlockFinder blockFinder,
    IBlockchainBridge blockchainBridge,
    [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
    ILogFinder logFinder,
    FilterStore filterStore,
    IBlockForRpcFactory blockForRpcFactory,
    ISpecProvider specProvider,
    IJsonRpcConfig rpcConfig,
    ILogIndexStorage logIndexStorage,
    IStoredTraceSource? traceSource = null,
    IEthCapabilitiesProvider? capabilitiesProvider = null,
    IReceiptConfig? receiptConfig = null,
    IReceiptStorage? receiptStorage = null,
    IBlockTimestampMsProvider? blockTimestampMsProvider = null,
    Mip16IndexService? mip16Index = null,
    QueryReceiptCoverageCache? receiptCoverageCache = null) : IQueryRpcModule
{
    private readonly Eip8116Schedule _eip8116 = new(specProvider);
    private Mip16IndexService? _mip16Index = mip16Index;
    private readonly QueryReceiptCoverageCache _receiptCoverage = receiptCoverageCache ?? new();

    internal void SetMip16Index(Mip16IndexService? index) => _mip16Index = index;

    private static readonly QueryKind Blocks = new("blocks", [], ["miner"]);
    private static readonly QueryKind Transactions = new("transactions", ["blocks"], ["from", "to", "selector"]);
    private static readonly QueryKind Logs = new("logs", ["transactions", "blocks"], ["address", "topics"]);
    private static readonly QueryKind Traces = new("traces", ["transactions", "blocks"], ["from", "to", "selector", "includeReverted"]);
    private static readonly QueryKind Transfers = new("transfers", ["transactions", "blocks"], ["from", "to", "includeReverted"]);

    private static readonly HashSet<string> TraceFields =
        ["type", "from", "to", "value", "gas", "gasUsed", "input", "output", "error", "reverted", "blockHash", "blockNumber", "transactionHash", "transactionIndex", "traceAddress"];

    private static readonly Dictionary<string, HashSet<string>> SupportedFields = new()
    {
        ["blocks"] = JsonNames([typeof(BlockForRpc)], "transactions", "uncles", "withdrawals"),
        ["logs"] = JsonNames([typeof(FilterLog)]),
        ["transactions"] = JsonNames([typeof(ReceiptForRpc), .. Subtypes(typeof(TransactionForRpc))], "logs", "frameReceipts", "transactionHash", "blockGasUsed", "executionGasUsed", "storageGasUsed", "blobs", "commitments", "proofs"),
        ["traces"] = TraceFields,
        ["transfers"] = TraceFields,
    };

    private const ulong MaxLinearLogWindow = 4_096;
    private const ulong MaxIndexedLogWindow = 65_536;
    internal const long DefaultMaxResponseBytes = 32L * 1024 * 1024;
    internal long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;
    internal Func<CancellationTokenSource>? ScanBudgetFactory { get; set; }

    private static readonly HashSet<string> ReceiptOnlyFields =
        JsonNames([typeof(ReceiptForRpc)], "logs", "frameReceipts", "transactionHash", "blockHash", "blockNumber", "transactionIndex", "from", "to", "type", "blockGasUsed", "executionGasUsed", "storageGasUsed");

    private static bool NeedsReceipt(HashSet<string>? selected) =>
        selected is null || selected.Overlaps(ReceiptOnlyFields);

    private static bool NeedsStatus(HashSet<string>? selected) =>
        selected is null || selected.Contains("status");

    private readonly record struct Item(ulong Block, Hash256 BlockHash, int TxIndex, object[] Parts);

    /// <param name="owned">Collects what the yielded items reference and the response must release once written.</param>
    private delegate IEnumerable<(ulong Block, List<Item> Items)> Scan(QueryRequest request, ulong from, ulong to, List<IDisposable> owned, CancellationToken cancellationToken);

    public ResultWrapper<QueryResponse> eth_queryBlocks(JsonElement request, CancellationToken cancellationToken = default) => Run(request, Blocks, ScanBlocks, cancellationToken);

    public ResultWrapper<QueryResponse> eth_queryTransactions(JsonElement request, CancellationToken cancellationToken = default) => Run(request, Transactions, ScanTransactions, cancellationToken);

    public ResultWrapper<QueryResponse> eth_queryLogs(JsonElement request, CancellationToken cancellationToken = default) => Run(request, Logs, ScanLogs, cancellationToken);

    public ResultWrapper<QueryResponse> eth_queryTraces(JsonElement request, CancellationToken cancellationToken = default) =>
        Run(request, Traces, (r, from, to, _, ct) => ScanFrames(r, "traces", transfersOnly: false, from, to, ct), cancellationToken);

    /// <remarks>DELEGATECALL and CALLCODE frames never move value.</remarks>
    public ResultWrapper<QueryResponse> eth_queryTransfers(JsonElement request, CancellationToken cancellationToken = default) =>
        Run(request, Transfers, (r, from, to, _, ct) => ScanFrames(r, "transfers", transfersOnly: true, from, to, ct), cancellationToken);

    private ResultWrapper<QueryResponse> Run(JsonElement request, QueryKind kind, Scan scan, CancellationToken cancellationToken)
    {
        if (traceSource is null && kind.Primary is "traces" or "transfers")
            return ResultWrapper<QueryResponse>.Fail($"{kind.Primary} are not stored by this node", ErrorCodes.MethodNotSupported);

        List<IDisposable> owned = [];
        using CancellationTokenSource requestBudget = rpcConfig.Timeout > 0
            ? new(rpcConfig.Timeout)
            : new();
        using CancellationTokenSource budget = ScanBudgetFactory is { } createBudget
            ? createBudget()
            : rpcConfig.Timeout > 0
                ? new(Math.Max(1, rpcConfig.Timeout / 2))
                : new();
        using CancellationTokenRegistration abortRequest = cancellationToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), requestBudget);
        using CancellationTokenRegistration abortScan = cancellationToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), budget);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            QueryRequest r = QueryRequest.Parse(request, kind, SupportedFields);
            long startVersion = WaitForStableCanonicalVersion(budget.Token);
            if (startVersion < 0)
                throw new ResourceNotFoundException("query range changed during the scan");

            bool isRegeneratingFinder = receiptFinder is RegeneratingReceiptFinder;
            IReceiptStorage? effectiveReceiptStorage = receiptFinder as IReceiptStorage
                ?? (receiptFinder is FullInfoReceiptFinder or RegeneratingReceiptFinder ? receiptStorage : null);
            long startReceiptRemovalVersion = effectiveReceiptStorage?.RemovalVersion ?? -1;

            QueryBlockBound fromBound = r.FromBlock ?? QueryBlockBound.FromParameter(r.Descending ? BlockParameter.Latest : new BlockParameter(0UL));
            QueryBlockBound toBound = r.ToBlock ?? QueryBlockBound.FromParameter(r.Descending ? new BlockParameter(0UL) : BlockParameter.Latest);
            if (fromBound.IsAboveUInt64 || toBound.IsAboveUInt64)
            {
                bool inverted = (fromBound.IsAboveUInt64, toBound.IsAboveUInt64) switch
                {
                    (true, true) => r.Descending
                        ? QueryBlockBound.CompareAboveUInt64(fromBound, toBound) < 0
                        : QueryBlockBound.CompareAboveUInt64(fromBound, toBound) > 0,
                    (true, false) => !r.Descending,
                    (false, true) => r.Descending,
                    _ => false
                };
                if (inverted)
                    throw QueryException.Invalid("invalid block range params");
                throw new ResourceNotFoundException("block is not available");
            }

            // Resolve only tag endpoints first so inverted numeric ranges return -32602 even if an endpoint block does not exist.
            BlockParameter fromParam = fromBound.Parameter!;
            BlockParameter toParam = toBound.Parameter!;
            BlockHeader? fromResolved = fromParam.BlockNumber.HasValue ? null : Header(fromParam);
            ulong fromNumber = fromResolved?.Number ?? (ulong)fromParam.BlockNumber!.Value;
            BlockHeader? toResolved = fromParam == toParam
                ? fromResolved
                : (toParam.BlockNumber.HasValue ? null : Header(toParam));
            ulong toNumber = toResolved?.Number ?? (ulong)toParam.BlockNumber!.Value;
            if (r.Descending ? fromNumber < toNumber : fromNumber > toNumber)
                throw QueryException.Invalid($"invalid block range params: fromBlock {fromNumber}, toBlock {toNumber}");

            BlockHeader from = fromResolved ?? Header(fromParam);
            BlockHeader to = fromParam == toParam ? from : (toResolved ?? Header(toParam));

            // A filter miss or a short first page cannot establish availability for the range.
            bool transactions = r.Fields.TryGetValue("transactions", out HashSet<string>? txFields);
            bool receipts = kind.Primary == "logs" || (transactions && NeedsReceipt(txFields));
            bool needsStatus = transactions && NeedsStatus(txFields);
            bool size = r.Fields.TryGetValue("blocks", out HashSet<string>? blockSelection) && (blockSelection is null || blockSelection.Contains("size"));
            ulong lo = Math.Max(1UL, Math.Min(from.Number, to.Number));
            ulong hi = Math.Max(from.Number, to.Number);
            EthCapabilities? caps = capabilitiesProvider?.GetCapabilities();
            ulong startBodyFloor = caps is not null && !caps.Blocks.Disabled && caps.Blocks.OldestBlock is { } sbf ? sbf : 0UL;
            ulong? eip658Floor = Eip658Floor();

            if (receipts || transactions || size)
            {
                bool canRegenerate = isRegeneratingFinder && eip658Floor.HasValue && (caps is null || !caps.State.Disabled);
                bool useStoredReceiptFastPath = !isRegeneratingFinder && receiptConfig?.DeriveFromState != true && (receiptConfig?.StoreReceipts ?? true);
                bool bodiesCovered = caps is not null && caps.Head.Number >= hi && !caps.Blocks.Disabled && caps.Blocks.OldestBlock is not null;
                ulong bodyFloor = bodiesCovered ? caps!.Blocks.OldestBlock!.Value : ulong.MaxValue;
                ulong checkHi = hi;
                if (bodiesCovered && (!receipts || canRegenerate))
                {
                    ulong? floor = bodyFloor;
                    if (receipts)
                    {
                        // Only independently established state regeneration certifies receipt availability;
                        // in full sync EthCapabilitiesProvider maps an uninitialized receipt pointer to 0 even if StoreReceipts was off.
                        floor = caps!.State.OldestBlock is { } stateFloor && stateFloor < ulong.MaxValue
                            ? Math.Max(Math.Max(stateFloor + 1, eip658Floor!.Value), bodyFloor)
                            : null;
                    }
                    if (needsStatus && floor.HasValue)
                    {
                        // Pre-Byzantium receipts carry a state root instead of a status code, so capabilities cannot certify status below EIP-658.
                        floor = eip658Floor is { } f ? Math.Max(floor.Value, f) : null;
                    }
                    if (floor is { } start) checkHi = Math.Min(checkHi, Math.Max(1UL, start) - 1);
                }

                // Older receipts can still be stored on disk or regenerated from historical state.
                if (lo <= checkHi)
                {
                    if (needsStatus && traceSource is not null && (eip658Floor is null || lo < eip658Floor.Value))
                    {
                        ulong preByzHi = eip658Floor is { } f ? Math.Min(checkHi, f - 1) : checkHi;
                        traceSource.EnsureRootOutcomesAvailable(lo, preByzHi, budget.Token);
                    }

                    IReceiptStorage? fastReceiptStorage = useStoredReceiptFastPath ? effectiveReceiptStorage : null;
                    bool needBodies = transactions || size;
                    ulong storedRetentionFloor = (useStoredReceiptFastPath && caps is not null && !caps.Receipts.Disabled && caps.Receipts.OldestBlock is { } rFloor)
                        ? rFloor
                        : 0UL;
                    ulong bodyRetentionFloor = caps is not null && !caps.Blocks.Disabled && caps.Blocks.OldestBlock is { } bFloor
                        ? bFloor
                        : 0UL;
                    ulong currentHead = blockFinder.Head?.Number ?? hi;

                    // Split pre-Byzantium status checks from the cacheable post-Byzantium / status-free suffix.
                    ulong fastStart = lo;
                    if (needsStatus && (eip658Floor is null || lo < eip658Floor.Value))
                    {
                        ulong preByzHi = eip658Floor is { } f ? Math.Min(checkHi, f - 1) : checkHi;
                        foreach (ulong number in Range(lo, preByzHi))
                        {
                            budget.Token.ThrowIfCancellationRequested();
                            Block block = FindBlock(number);
                            budget.Token.ThrowIfCancellationRequested();
                            if (receipts && block.Transactions.Length != 0)
                            {
                                TxReceipt[] blockReceipts = GetReceiptsOrThrow(block);
                                budget.Token.ThrowIfCancellationRequested();
                                if (HasMissingStatus(blockReceipts) && traceSource is null)
                                    throw new ResourceNotFoundException($"transaction status of block {number} is not available");
                            }
                        }
                        fastStart = preByzHi < ulong.MaxValue ? preByzHi + 1 : ulong.MaxValue;
                    }

                    if (fastStart <= checkHi)
                    {
                        bool canUseReceiptCache = receipts && (fastReceiptStorage is not null || canRegenerate) && (!needBodies || bodyFloor <= fastStart);
                        List<(ulong Start, ulong End)> gaps = canUseReceiptCache
                            ? _receiptCoverage.ComputeUncoveredGaps(
                                blockFinder,
                                blockchainBridge,
                                fastStart,
                                checkHi,
                                startVersion,
                                currentHead,
                                startReceiptRemovalVersion,
                                storedRetentionFloor,
                                bodyRetentionFloor,
                                canRegenerate)
                            : [(fastStart, checkHi)];

                        foreach ((ulong gapStart, ulong gapEnd) in gaps)
                        {
                            bool hasRun = false;
                            ulong runFrom = 0;
                            ulong runTo = 0;
                            Hash256? runFromHash = null;
                            Hash256? runToHash = null;
                            bool runRequiresState = false;

                            void FlushRun()
                            {
                                if (!hasRun) return;
                                long currentRemovalVersion = effectiveReceiptStorage?.RemovalVersion ?? -1;
                                _receiptCoverage.RecordCertifiedRange(
                                    blockFinder,
                                    startVersion,
                                    startReceiptRemovalVersion,
                                    currentRemovalVersion,
                                    runFrom,
                                    runTo,
                                    runFromHash!,
                                    runToHash!,
                                    runRequiresState);
                                hasRun = false;
                            }

                            try
                            {
                                foreach (ulong number in Range(gapStart, gapEnd))
                                {
                                    budget.Token.ThrowIfCancellationRequested();
                                    bool bodyCertified = number >= bodyFloor;
                                    bool postByzantium = eip658Floor is { } f && number >= f;

                                    if (receipts && fastReceiptStorage is not null && (!needsStatus || postByzantium) && (bodyCertified || !needBodies))
                                    {
                                        BlockHeader header = HeaderAt(number);
                                        if (header.ReceiptsRoot != Keccak.EmptyTreeHash && !fastReceiptStorage.HasBlock(number, header.Hash!))
                                            throw new ResourceNotFoundException($"receipts of block {number} are not available");

                                        if (startVersion >= 0 && startReceiptRemovalVersion >= 0 && number >= storedRetentionFloor)
                                        {
                                            if (hasRun && runTo + 1 == number && !runRequiresState)
                                            {
                                                runTo = number;
                                                runToHash = header.Hash!;
                                            }
                                            else
                                            {
                                                FlushRun();
                                                runFrom = number;
                                                runTo = number;
                                                runFromHash = header.Hash!;
                                                runToHash = header.Hash!;
                                                runRequiresState = false;
                                                hasRun = true;
                                            }
                                        }
                                        else
                                        {
                                            FlushRun();
                                        }
                                        continue;
                                    }

                                    if (receipts && canRegenerate && postByzantium)
                                    {
                                        BlockHeader header = HeaderAt(number);
                                        bool nonEmpty = header.ReceiptsRoot != Keccak.EmptyTreeHash;
                                        if (!bodyCertified && (needBodies || nonEmpty) && !blockFinder.HasBlock(number, header.Hash!))
                                            throw new ResourceNotFoundException($"block {number} is not available");

                                        bool requiresState;
                                        bool certified = true;
                                        if (!nonEmpty)
                                        {
                                            requiresState = false;
                                        }
                                        else if (effectiveReceiptStorage is not null && effectiveReceiptStorage.HasDurableBlock(number, header.Hash!))
                                        {
                                            // Persisted receipts (e.g. synced below the snap pivot) can only disappear via RemoveReceipts.
                                            requiresState = false;
                                        }
                                        else if (blockFinder.FindHeader(header.ParentHash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number - 1) is { } parent
                                            && blockchainBridge.HasFullStateForBlock(parent))
                                        {
                                            requiresState = true;
                                        }
                                        else if (effectiveReceiptStorage is not null && effectiveReceiptStorage.HasBlock(number, header.Hash!))
                                        {
                                            // Under DeriveFromState, HasBlock can hit an ephemeral _receiptsCache entry whose disk body was
                                            // skipped by InsertDeferred; never certify it as durable so LRU eviction is always noticed.
                                            requiresState = false;
                                            certified = false;
                                        }
                                        else if (effectiveReceiptStorage is not null)
                                        {
                                            throw new ResourceNotFoundException($"receipts of block {number} are not available");
                                        }
                                        else
                                        {
                                            // No IReceiptStorage injected alongside RegeneratingReceiptFinder: fall back to finder for stored receipts.
                                            Block fallbackBlock = FindBlock(header.Hash!, number);
                                            budget.Token.ThrowIfCancellationRequested();
                                            if (fallbackBlock.Transactions.Length != 0)
                                                GetReceiptsOrThrow(fallbackBlock);
                                            requiresState = false;
                                            certified = false;
                                        }

                                        if (certified && startVersion >= 0 && (requiresState || startReceiptRemovalVersion >= 0))
                                        {
                                            if (hasRun && runTo + 1 == number && runRequiresState == requiresState)
                                            {
                                                runTo = number;
                                                runToHash = header.Hash!;
                                            }
                                            else
                                            {
                                                FlushRun();
                                                runFrom = number;
                                                runTo = number;
                                                runFromHash = header.Hash!;
                                                runToHash = header.Hash!;
                                                runRequiresState = requiresState;
                                                hasRun = true;
                                            }
                                        }
                                        else
                                        {
                                            FlushRun();
                                        }
                                        continue;
                                    }

                                    FlushRun();
                                    Block block = FindBlock(number);
                                    budget.Token.ThrowIfCancellationRequested();
                                    if (receipts && block.Transactions.Length != 0)
                                    {
                                        TxReceipt[] blockReceipts = GetReceiptsOrThrow(block);
                                        budget.Token.ThrowIfCancellationRequested();
                                        if (needsStatus && HasMissingStatus(blockReceipts))
                                        {
                                            if (traceSource is null)
                                                throw new ResourceNotFoundException($"transaction status of block {number} is not available");
                                            if (postByzantium)
                                                traceSource.EnsureRangeAvailable(number, number, budget.Token);
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                FlushRun();
                            }
                        }
                    }
                }
            }
            else if (lo <= hi)
            {
                ulong headerCheckHi = hi;
                if (caps is not null && caps.Head.Number >= hi && !caps.Blocks.Disabled && caps.Blocks.OldestBlock is { } start)
                {
                    headerCheckHi = Math.Min(headerCheckHi, Math.Max(1UL, start) - 1);
                }

                if (lo <= headerCheckHi)
                {
                    EnsureHeadersAvailable(lo, headerCheckHi, budget.Token);
                }
            }

            List<Item> items = [];
            List<QueryValue>? joinedTransactions = kind.Primary != "transactions" && r.Fields.ContainsKey("transactions") ? [] : null;
            List<QueryValue>? joinedBlocks = kind.Primary != "blocks" && r.Fields.ContainsKey("blocks") ? [] : null;
            ulong cursor = Page(r, kind, from.Number, to.Number, scan, owned, items, joinedTransactions, joinedBlocks, budget);
            cancellationToken.ThrowIfCancellationRequested();
            HashSet<string>? names = r.Fields[kind.Primary];
            if (kind.Primary is "transactions" or "blocks") names ??= SupportedFields[kind.Primary];
            List<QueryValue> primary = [with(items.Count)];
            foreach (Item item in items) primary.Add(new QueryValue(item.Parts, names));
            Dictionary<string, List<QueryValue>> data = new() { [kind.Primary] = primary };

            if (joinedTransactions is not null) data["transactions"] = joinedTransactions;
            if (joinedBlocks is not null) data["blocks"] = joinedBlocks;

            BlockHeader last = cursor == from.Number ? from
                : cursor == to.Number ? to
                : items.Count > 0 && items[^1].Block == cursor ? HeaderAt(items[^1].BlockHash, cursor)
                : HeaderAt(cursor);
            long endVersion = WaitForStableCanonicalVersion(requestBudget.Token);
            ulong rangeMax = Math.Max(from.Number, to.Number);
            if (endVersion < 0 || !blockFinder.IsCanonicalUnchangedThrough(startVersion, endVersion, rangeMax)
                || !blockFinder.IsMainChain(from) || !blockFinder.IsMainChain(to) || !blockFinder.IsMainChain(last)
                || !AllItemsCanonical(items, cancellationToken))
                throw new ResourceNotFoundException("query range changed during the scan");

            // PersistentReceiptStorage.TryGetReceiptsIterator yields an empty iterator when a receipt is pruned
            // mid-scan, and RegeneratingReceiptFinder cannot regenerate if a block body is concurrently pruned;
            // re-verify committed blocks if any receipt removal or body-floor advance occurred during eth_queryLogs.
            if (kind.Primary == "logs")
            {
                long endReceiptRemovalVersion = effectiveReceiptStorage?.RemovalVersion ?? -1;
                bool removalOccurred = effectiveReceiptStorage is not null
                    && (startReceiptRemovalVersion < 0 || endReceiptRemovalVersion < 0 || endReceiptRemovalVersion != startReceiptRemovalVersion);
                EthCapabilities? endCaps = capabilitiesProvider?.GetCapabilities();
                ulong endBodyFloor = endCaps is not null && !endCaps.Blocks.Disabled && endCaps.Blocks.OldestBlock is { } ebf ? ebf : 0UL;
                bool bodyFloorAdvanced = endBodyFloor > startBodyFloor;

                if (removalOccurred || bodyFloorAdvanced || (isRegeneratingFinder && effectiveReceiptStorage is null))
                {
                    ulong committedLo = Math.Max(1UL, Math.Min(from.Number, cursor));
                    ulong committedHi = Math.Max(from.Number, cursor);
                    if (committedLo <= committedHi)
                    {
                        foreach (ulong number in Range(committedLo, committedHi))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            BlockHeader header = HeaderAt(number);
                            if (header.ReceiptsRoot == Keccak.EmptyTreeHash) continue;

                            bool hasStored = effectiveReceiptStorage is not null && effectiveReceiptStorage.HasBlock(number, header.Hash!);
                            if (hasStored) continue;

                            bool canRegenBlock = isRegeneratingFinder
                                && eip658Floor is { } ef && number >= ef
                                && blockFinder.HasBlock(number, header.Hash!)
                                && blockFinder.FindHeader(header.ParentHash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number - 1) is { } parent
                                && blockchainBridge.HasFullStateForBlock(parent);
                            if (!canRegenBlock)
                                throw new ResourceNotFoundException($"receipts of block {number} are not available");
                        }
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ResultWrapper<QueryResponse>.Success(new QueryResponse(data, Ref(from), Ref(to), Ref(last)) { Owned = owned });
        }
        catch (QueryException e)
        {
            Release(owned);
            cancellationToken.ThrowIfCancellationRequested();
            return ResultWrapper<QueryResponse>.Fail(e.Message, e.Code);
        }
        catch (ResourceNotFoundException e)
        {
            Release(owned);
            cancellationToken.ThrowIfCancellationRequested();
            return ResultWrapper<QueryResponse>.Fail(e.Message, ErrorCodes.StandardResourceNotFound);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested || requestBudget.IsCancellationRequested)
        {
            Release(owned);
            cancellationToken.ThrowIfCancellationRequested();
            return ResultWrapper<QueryResponse>.Fail(LimitExceeded().Message, ErrorCodes.LimitExceeded);
        }
        catch
        {
            Release(owned);
            throw;
        }
    }

    private static void Release(List<IDisposable> owned)
    {
        foreach (IDisposable resource in owned) resource.Dispose();
    }

    private long WaitForStableCanonicalVersion(CancellationToken cancellationToken)
    {
        long version = blockFinder.CanonicalChainVersion;
        if (version != IBlockFinder.InFlightCanonicalMutationVersion) return version;

        SpinWait spin = default;
        while ((version = blockFinder.CanonicalChainVersion) == IBlockFinder.InFlightCanonicalMutationVersion)
        {
            cancellationToken.ThrowIfCancellationRequested();
            spin.SpinOnce();
        }
        return version;
    }

    private ulong Page(
        QueryRequest r,
        QueryKind kind,
        ulong from,
        ulong to,
        Scan scan,
        List<IDisposable> owned,
        List<Item> items,
        List<QueryValue>? joinedTransactions,
        List<QueryValue>? joinedBlocks,
        CancellationTokenSource budget)
    {
        HashSet<string>? primaryFields = r.Fields[kind.Primary];
        HashSet<string>? transactionFields = joinedTransactions is not null ? r.Fields["transactions"] : null;
        HashSet<string>? blockFields = joinedBlocks is not null ? r.Fields["blocks"] : null;
        bool needTxReceipt = joinedTransactions is not null && NeedsReceipt(transactionFields);
        bool needTxStatus = joinedTransactions is not null && NeedsStatus(transactionFields);
        bool needBlockSize = joinedBlocks is not null && (blockFields is null || blockFields.Contains("size"));
        HashSet<string>? txNames = joinedTransactions is not null ? transactionFields ?? SupportedFields["transactions"] : null;
        HashSet<string>? blockNames = joinedBlocks is not null ? blockFields ?? SupportedFields["blocks"] : null;

        long maxResponseBytes = MaxResponseBytes;
        long totalBytes = 0;
        ulong? completed = null;
        int ownedCount = owned.Count;
        void ReleaseUncommittedOwned()
        {
            if (owned.Count <= ownedCount) return;
            for (int i = ownedCount; i < owned.Count; i++) owned[i].Dispose();
            owned.RemoveRange(ownedCount, owned.Count - ownedCount);
        }

        try
        {
            foreach ((ulong block, List<Item> found) in scan(r, from, to, owned, budget.Token))
            {
                if (budget.IsCancellationRequested)
                {
                    ReleaseUncommittedOwned();
                    return completed ?? throw LimitExceeded();
                }

                if (rpcConfig.MaxLogsPerResponse > 0 && items.Count + found.Count > rpcConfig.MaxLogsPerResponse)
                {
                    ReleaseUncommittedOwned();
                    return block == from ? throw LimitExceeded() : r.Descending ? block + 1 : block - 1;
                }

                List<QueryValue>? blockTxs = joinedTransactions is not null && found.Count > 0
                    ? BuildBlockTransactionsRelation(found, txNames!, transactionFields, needTxReceipt, needTxStatus, budget.Token)
                    : null;
                List<QueryValue>? blockObjs = joinedBlocks is not null && found.Count > 0
                    ? BuildBlockRelation(found, blockNames!, blockFields, needBlockSize, budget.Token)
                    : null;

                if (budget.IsCancellationRequested)
                {
                    ReleaseUncommittedOwned();
                    return completed ?? throw LimitExceeded();
                }

                if (maxResponseBytes > 0 && found.Count > 0)
                {
                    long blockBytes = EstimateItemsBytes(found, primaryFields);
                    if (blockTxs is not null) blockBytes += EstimateQueryValuesBytes(blockTxs, transactionFields);
                    if (blockObjs is not null) blockBytes += EstimateQueryValuesBytes(blockObjs, blockFields);
                    if (totalBytes + blockBytes > maxResponseBytes)
                    {
                        ReleaseUncommittedOwned();
                        return block == from ? throw LimitExceeded() : r.Descending ? block + 1 : block - 1;
                    }
                    totalBytes += blockBytes;
                }

                items.AddRange(found);
                if (blockTxs is not null) joinedTransactions!.AddRange(blockTxs);
                if (blockObjs is not null) joinedBlocks!.AddRange(blockObjs);
                ownedCount = owned.Count;
                completed = block;
                if ((r.Target is { } target && (ulong)items.Count >= target) || budget.IsCancellationRequested)
                    return block;
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            ReleaseUncommittedOwned();
            return completed ?? throw LimitExceeded();
        }
        catch (QueryBudgetExceededException e)
        {
            ReleaseUncommittedOwned();
            return e.BlockNumber == from ? throw LimitExceeded() : r.Descending ? e.BlockNumber + 1 : e.BlockNumber - 1;
        }
        catch (TraceDataLimitExceededException)
        {
            ReleaseUncommittedOwned();
            return completed ?? throw LimitExceeded();
        }

        return to;
    }

    private static long EstimateItemsBytes(List<Item> found, HashSet<string>? selected)
    {
        long bytes = 0;
        for (int i = 0; i < found.Count; i++)
        {
            bytes += EstimatePartsBytes(found[i].Parts, selected);
        }
        return bytes;
    }

    private static long EstimateQueryValuesBytes(List<QueryValue> values, HashSet<string>? selected)
    {
        long bytes = 0;
        for (int i = 0; i < values.Count; i++)
        {
            bytes += EstimatePartsBytes(values[i].Parts, selected);
        }
        return bytes;
    }

    private static long EstimatePartsBytes(object[] parts, HashSet<string>? selected)
    {
        long size = 2;
        for (int p = 0; p < parts.Length; p++)
        {
            switch (parts[p])
            {
                case SerializedLog log:
                    size += log.Json.Length;
                    break;
                case BlockForRpc blk:
                    // Conservative upper bound covering Prague/Osaka/Amsterdam block headers (up to 10+ 32-byte hashes + metadata).
                    size += selected is null ? 1_500L : selected.Count * 92L;
                    if (selected is null || selected.Contains("logsBloom")) size += 530;
                    if (selected is null || selected.Contains("extraData")) size += 2L * (blk.ExtraData?.Length ?? 0);
                    break;
                case TransactionForRpc tx:
                    size += selected is null ? 900L : selected.Count * 92L;
                    if (selected is null || selected.Contains("input"))
                    {
                        if (tx is LegacyTransactionForRpc legacy && legacy.Input is { } inp) size += 2L * inp.Length;
                    }
                    if ((selected is null || selected.Contains("accessList")) && tx is AccessListTransactionForRpc alTx && alTx.AccessList is { } al)
                    {
                        (int addressesCount, int storageKeysCount) = al.ToAccessList().Count;
                        // Each serialized entry emits {"address":"0x<40 hex>","storageKeys":[...]}, (74 bytes) plus 69 bytes per storage key.
                        size += 16L + 74L * addressesCount + 69L * storageKeysCount;
                    }
                    if ((selected is null || selected.Contains("authorizationList")) && tx is SetCodeTransactionForRpc scTx && scTx.AuthorizationList is { } auths)
                    {
                        // Each RpcAuthTuple emits chainId, nonce, address, yParity, s (64 hex), r (64 hex) — up to ~330 bytes.
                        size += 24L + 330L * auths.Count;
                    }
                    if ((selected is null || selected.Contains("frames")) && tx is FrameTransactionForRpc fTx && fTx.Frames is { } frames)
                    {
                        // Conservative per-frame wire bound covering mode, flags, optional 42-char target,
                        // 64-bit executionGas/stateGas, 256-bit wei value, data prefix, keys and punctuation.
                        size += 16L;
                        foreach (FrameForRpc frame in frames)
                            size += (frame.Target is not null ? 248L : 194L) + 2L * frame.Data.Length;
                    }
                    if ((selected is null || selected.Contains("nonceKeys")) && tx is FrameTransactionForRpc fkTx && fkTx.NonceKeys is { } nonceKeys)
                    {
                        // Each UInt256 key serializes up to "0x<64 hex>", (69 bytes) plus ,"nonceKeys":[].
                        size += 16L + 69L * nonceKeys.Length;
                    }
                    if (selected is null || selected.Contains("blobVersionedHashes"))
                    {
                        if (tx is BlobTransactionForRpc bTx && bTx.BlobVersionedHashes is { } bHashes) size += 69L * bHashes.Length;
                        else if (tx is FrameTransactionForRpc ftTx && ftTx.BlobVersionedHashes is { } fHashes) size += 69L * fHashes.Length;
                    }
                    break;
                case ReceiptForRpc:
                    if (selected is null) size += 450;
                    if (selected is null || selected.Contains("logsBloom")) size += 530;
                    break;
                case QueryFrame frame:
                    size += selected is null ? 600L : selected.Count * 92L;
                    if (selected is null || selected.Contains("input")) size += frame.Input.Length;
                    if (selected is null || selected.Contains("output")) size += frame.Output.Length;
                    if (selected is null || selected.Contains("error")) size += frame.Error?.Length ?? 0;
                    if (selected is null || selected.Contains("traceAddress")) size += 6L * frame.TraceAddress.Length;
                    break;
            }
        }
        return size;
    }

    private static QueryException LimitExceeded() =>
        new(ErrorCodes.LimitExceeded, "query exceeds the server budget within its first block");

    private IEnumerable<(ulong, List<Item>)> ScanBlocks(QueryRequest r, ulong from, ulong to, List<IDisposable> owned, CancellationToken cancellationToken)
    {
        HashSet<Address>? miners = r.Addresses.GetValueOrDefault("miner");
        HashSet<string>? selectedFields = r.Fields["blocks"];
        bool needSize = selectedFields is null || selectedFields.Contains("size");
        foreach (ulong number in Range(from, to))
        {
            cancellationToken.ThrowIfCancellationRequested();
            BlockHeader header = HeaderAt(number);
            List<Item> found = miners is null || miners.Contains(header.Beneficiary!) ? [new Item(number, header.Hash!, 0, [BlockObject(header, needSize, selectedFields)])] : [];
            cancellationToken.ThrowIfCancellationRequested();
            yield return (number, found);
        }
    }

    internal int CandidateBatchBlocks { get; set; } = 64;

    private IEnumerable<(ulong, List<Item>)> ScanTransactions(QueryRequest r, ulong from, ulong to, List<IDisposable> owned, CancellationToken cancellationToken)
    {
        CallFilter filter = new(r);
        bool filterFrom = r.Addresses.ContainsKey("from");
        HashSet<string>? selectedFields = r.Fields["transactions"];
        bool needReceipt = NeedsReceipt(selectedFields);
        bool needStatus = NeedsStatus(selectedFields);
        if (_mip16Index is { } idx)
        {
            Mip16Index.ClausePlan plan = Mip16IndexService.BuildTxPlan(r);
            ulong curLo = Math.Min(from, to);
            ulong curHi = Math.Max(from, to);
            if (idx.TryQueryCandidatesBatchPlan(plan, curLo, curHi, r.Descending, needTraces: false, CandidateBatchBlocks, out List<Mip16Index.BlockTx> cands, out ulong lastBlk, out bool hasMore))
            {
                ulong nextExpected = from;
                bool hasNextExpected = true;
                while (true)
                {
                    ulong lastYielded = ulong.MaxValue;
                    for (int c = 0; c < cands.Count;)
                    {
                        ulong number = cands[c].BlockNum;
                        int end = c + 1;
                        while (end < cands.Count && cands[end].BlockNum == number) end++;
                        if (hasNextExpected && ((r.Descending && number < nextExpected) || (!r.Descending && number > nextExpected)))
                        {
                            ulong emptyEnd = r.Descending ? number + 1 : number - 1;
                            yield return (emptyEnd, []);
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        Block block = FindBlock(number);
                        cancellationToken.ThrowIfCancellationRequested();
                        TxReceipt[]? receipts = null;
                        IReleaseSpec? spec = null;
                        UInt256? blobFee = null;
                        Dictionary<int, long>? preByzantiumStatuses = null;
                        List<Item> found = [];
                        for (int k = c; k < end; k++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int i = (int)cands[k].TxIndex;
                            if (i >= block.Transactions.Length) continue;
                            Transaction transaction = block.Transactions[i];
                            if (!filter.MatchesTo(transaction.To) || !filter.MatchesSelector(transaction.Data.Span)) continue;
                            if (filterFrom)
                            {
                                if (transaction.SenderAddress is null)
                                {
                                    spec ??= specProvider.GetSpec(block.Header);
                                    transaction.SenderAddress = blockchainBridge.RecoverTxSender(transaction, !spec.ValidateChainId);
                                }
                                if (!filter.MatchesFrom(transaction.SenderAddress)) continue;
                            }
                            if (needReceipt)
                            {
                                receipts ??= GetReceiptsOrThrow(block);
                                cancellationToken.ThrowIfCancellationRequested();
                            }
                            spec ??= specProvider.GetSpec(block.Header);
                            found.Add(new Item(number, block.Hash!, i, BuildTransactionObject(block, receipts, spec, ref blobFee, i, needStatus, selectedFields, ref preByzantiumStatuses, cancellationToken)));
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return (number, found);
                        lastYielded = number;
                        hasNextExpected = number != to;
                        if (hasNextExpected) nextExpected = r.Descending ? number - 1 : number + 1;
                        c = end;
                    }
                    if (!hasMore) yield break;
                    if (lastYielded != lastBlk) yield return (lastBlk, []);
                    if (r.Descending) curHi = lastBlk - 1;
                    else curLo = lastBlk + 1;
                    nextExpected = r.Descending ? curHi : curLo;
                    hasNextExpected = true;
                    if (!idx.TryQueryCandidatesBatchPlan(plan, curLo, curHi, r.Descending, needTraces: false, CandidateBatchBlocks, out cands, out lastBlk, out hasMore))
                    {
                        from = nextExpected;
                        break;
                    }
                }
            }
        }
        foreach (ulong number in Range(from, to))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Block block = FindBlock(number);
            cancellationToken.ThrowIfCancellationRequested();
            TxReceipt[]? receipts = null;
            IReleaseSpec? spec = null;
            UInt256? blobFee = null;
            Dictionary<int, long>? preByzantiumStatuses = null;
            List<Item> found = [];
            for (int i = 0; i < block.Transactions.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Transaction transaction = block.Transactions[i];
                if (!filter.MatchesTo(transaction.To) || !filter.MatchesSelector(transaction.Data.Span)) continue;
                if (filterFrom)
                {
                    if (transaction.SenderAddress is null)
                    {
                        spec ??= specProvider.GetSpec(block.Header);
                        transaction.SenderAddress = blockchainBridge.RecoverTxSender(transaction, !spec.ValidateChainId);
                    }
                    if (!filter.MatchesFrom(transaction.SenderAddress)) continue;
                }

                if (needReceipt)
                {
                    receipts ??= GetReceiptsOrThrow(block);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                spec ??= specProvider.GetSpec(block.Header);
                found.Add(new Item(number, block.Hash!, i, BuildTransactionObject(block, receipts, spec, ref blobFee, i, needStatus, selectedFields, ref preByzantiumStatuses, cancellationToken)));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (r.Descending) found.Reverse();
            yield return (number, found);
        }
    }

    /// <remarks>
    /// Logs are read in windows of blocks, each with one <see cref="ILogFinder.FindLogs(LogFilter, BlockHeader, BlockHeader, CancellationToken)"/>
    /// as <c>eth_getLogs</c> reads a range, and every window end is reported, so a page that runs out of time ends at the
    /// last complete window. Windows start at one block and double, except that an ascending scan starts with all of the
    /// range that the log index covers, where the log finder reads only the blocks the index names. The log finder reads
    /// forward only, so a descending window is read whole before its logs are returned; one holding more logs than a page
    /// can take is halved towards its upper end, down to a single block, which is always read whole.
    /// </remarks>
    private IEnumerable<(ulong, List<Item>)> ScanLogs(QueryRequest r, ulong from, ulong to, List<IDisposable> owned, CancellationToken cancellationToken)
    {
        LogFilter filter = filterStore.CreateLogFilter(
            new BlockParameter(Math.Min(from, to)),
            new BlockParameter(Math.Max(from, to)),
            r.Addresses.TryGetValue("address", out HashSet<Address>? addresses) ? AddressKeys(addresses) : null,
            r.Topics,
            setId: false);
        if (_mip16Index is { } idx)
        {
            Mip16Index.ClausePlan plan = Mip16IndexService.BuildLogPlan(r);
            ulong curLo = Math.Min(from, to);
            ulong curHi = Math.Max(from, to);
            if (idx.TryQueryCandidatesBatchPlan(plan, curLo, curHi, r.Descending, needTraces: false, CandidateBatchBlocks, out List<Mip16Index.BlockTx> cands, out ulong lastBlk, out bool hasMore))
            {
                ulong nextExpected = from;
                bool hasNextExpected = true;
                while (true)
                {
                    ulong prevBn = ulong.MaxValue;
                    ulong lastYielded = ulong.MaxValue;
                    foreach (Mip16Index.BlockTx bt in cands)
                    {
                        if (bt.BlockNum == prevBn) continue;
                        prevBn = bt.BlockNum;
                        if (hasNextExpected && ((r.Descending && bt.BlockNum < nextExpected) || (!r.Descending && bt.BlockNum > nextExpected)))
                        {
                            ulong emptyEnd = r.Descending ? bt.BlockNum + 1 : bt.BlockNum - 1;
                            yield return (emptyEnd, []);
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        BlockHeader hdr = HeaderAt(bt.BlockNum);
                        cancellationToken.ThrowIfCancellationRequested();
                        List<Item> found = [];
                        foreach (Item lg in SerializedLogItems(logFinder.FindLogs(filter, hdr, hdr, cancellationToken), owned))
                            found.Add(lg);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (r.Descending) found.Reverse();
                        yield return (bt.BlockNum, found);
                        lastYielded = bt.BlockNum;
                        hasNextExpected = bt.BlockNum != to;
                        if (hasNextExpected) nextExpected = r.Descending ? bt.BlockNum - 1 : bt.BlockNum + 1;
                    }
                    if (!hasMore) yield break;
                    if (lastYielded != lastBlk) yield return (lastBlk, []);
                    if (r.Descending) curHi = lastBlk - 1;
                    else curLo = lastBlk + 1;
                    nextExpected = r.Descending ? curHi : curLo;
                    hasNextExpected = true;
                    if (!idx.TryQueryCandidatesBatchPlan(plan, curLo, curHi, r.Descending, needTraces: false, CandidateBatchBlocks, out cands, out lastBlk, out hasMore))
                    {
                        from = nextExpected;
                        break;
                    }
                }
            }
        }
        ulong cap = Math.Min(rpcConfig.MaxLogsPerResponse > 0 ? (ulong)rpcConfig.MaxLogsPerResponse : ulong.MaxValue, r.Target ?? ulong.MaxValue);
        bool canUseLogIndex = !r.Descending && filter.UseIndex && !filter.AcceptsAnyBlock
            && logIndexStorage.MinBlockNumber is not null && logIndexStorage.MaxBlockNumber is not null;

        for (ulong size = 1, next = from; ;)
        {
            ulong remaining = r.Descending ? next - to + 1 : to - next + 1;
            ulong windowSize = size;
            if (canUseLogIndex && next != from
                && logIndexStorage.MinBlockNumber is { } indexFrom && logIndexStorage.MaxBlockNumber is { } indexTo
                && next >= (ulong)indexFrom && next <= (ulong)indexTo)
            {
                windowSize = Math.Min((ulong)indexTo - next + 1, MaxIndexedLogWindow);
            }

            ulong width = Math.Min(windowSize, remaining) - 1;
            (ulong low, ulong high) = r.Descending ? (next - width, next) : (next, next + width);
            IEnumerable<FilterLog> logs = logFinder.FindLogs(filter, HeaderAt(low), HeaderAt(high), cancellationToken);
            ulong lastYielded = ulong.MaxValue;
            if (r.Descending)
            {
                List<Item> window = [];
                List<IDisposable> chunks = [];
                long maxWindowBytes = MaxResponseBytes;
                long windowBytes = 0;
                bool oversized = false;
                try
                {
                    foreach (Item log in SerializedLogItems(logs, chunks))
                    {
                        window.Add(log);
                        if (maxWindowBytes > 0) windowBytes += ((SerializedLog)log.Parts[0]).Json.Length;
                        if (width > 0 && ((ulong)window.Count > cap || (maxWindowBytes > 0 && windowBytes > maxWindowBytes)))
                        {
                            oversized = true;
                            break;
                        }
                    }
                }
                catch
                {
                    Release(chunks);
                    throw;
                }

                if (oversized && width > 0)
                {
                    Release(chunks);
                    size = (width + 1) / 2;
                    continue;
                }

                // Transfer only the chunks belonging to each yielded block into `owned`; dispose any unused chunks
                // immediately if Page stops early at target or budget before consuming the rest of the window.
                HashSet<IDisposable> remainingChunks = [.. chunks];
                window.Reverse();
                try
                {
                    foreach ((ulong, List<Item>) block in GroupByBlock(window))
                    {
                        ulong expected = lastYielded == ulong.MaxValue ? high : lastYielded - 1;
                        if (block.Item1 < expected)
                        {
                            yield return (block.Item1 + 1, []);
                        }

                        for (int i = 0; i < block.Item2.Count; i++)
                        {
                            IDisposable chunk = ((SerializedLog)block.Item2[i].Parts[0]).Logs;
                            if (remainingChunks.Remove(chunk)) owned.Add(chunk);
                        }

                        yield return block;
                        lastYielded = block.Item1;
                    }
                }
                finally
                {
                    foreach (IDisposable unused in remainingChunks) unused.Dispose();
                }
            }
            else if (logs is FoundLogs)
            {
                // Production LogFinder / IndexedLogFinder yields one complete block per SerializedLogs chunk.
                // Emit empty-gap progress as soon as the chunk's block number is known — before any EIP-8116
                // receipt read and before transferring the chunk to `owned` — so a deadline hit or limit rejection
                // on the hit block still commits the empty gap and releases the excluded chunk.
                Hash256? cachedOffsetsBlock = null;
                int[]? cachedOffsets = null;
                foreach (SerializedLogs chunk in FoundLogs.Serialize(logs))
                {
                    if (chunk.Count == 0)
                    {
                        chunk.Dispose();
                        continue;
                    }

                    bool transferred = false;
                    try
                    {
                        ulong blockNum = ReadQuantity(chunk[0], "blockNumber"u8);
                        ulong expected = lastYielded == ulong.MaxValue ? low : lastYielded + 1;
                        if (blockNum > expected)
                        {
                            yield return (blockNum - 1, []);
                        }

                        Hash256 blockHash = ReadHash256(chunk[0], "blockHash"u8);
                        int[]? txLogOffsets = GetEip8116TxLogOffsets(blockNum, blockHash, ref cachedOffsetsBlock, ref cachedOffsets);
                        cancellationToken.ThrowIfCancellationRequested();
                        List<Item> group = [with(chunk.Count)];
                        for (int i = 0; i < chunk.Count; i++)
                            group.Add(CreateLogItem(blockNum, blockHash, chunk, i, txLogOffsets));

                        owned.Add(chunk);
                        transferred = true;
                        yield return (blockNum, group);
                        lastYielded = blockNum;
                    }
                    finally
                    {
                        if (!transferred) chunk.Dispose();
                    }
                }
            }
            else
            {
                List<IDisposable> chunks = [];
                HashSet<IDisposable> remainingChunks = [];
                try
                {
                    foreach ((ulong, List<Item>) block in GroupByBlock(SerializedLogItems(logs, chunks)))
                    {
                        while (chunks.Count > 0)
                        {
                            remainingChunks.Add(chunks[^1]);
                            chunks.RemoveAt(chunks.Count - 1);
                        }

                        ulong expected = lastYielded == ulong.MaxValue ? low : lastYielded + 1;
                        if (block.Item1 > expected)
                        {
                            yield return (block.Item1 - 1, []);
                        }

                        for (int i = 0; i < block.Item2.Count; i++)
                        {
                            IDisposable chunk = ((SerializedLog)block.Item2[i].Parts[0]).Logs;
                            if (remainingChunks.Remove(chunk)) owned.Add(chunk);
                        }

                        yield return block;
                        lastYielded = block.Item1;
                    }
                }
                finally
                {
                    foreach (IDisposable unused in chunks) unused.Dispose();
                    foreach (IDisposable unused in remainingChunks) unused.Dispose();
                }
            }

            ulong end = r.Descending ? low : high;
            if (lastYielded != end) yield return (end, []);
            if (end == to) yield break;

            next = r.Descending ? low - 1 : high + 1;
            size = Math.Min(size * 2, MaxLinearLogWindow);
        }
    }

    /// <summary>Returns the logs as the JSON that <c>eth_getLogs</c> writes for them, serialized by the log finder.</summary>
    /// <remarks>
    /// The items reference the log finder's per-block buffers, which go to <paramref name="owned"/>. The transaction index
    /// is read only when a relation needs it.
    /// </remarks>
    private IEnumerable<Item> SerializedLogItems(IEnumerable<FilterLog> logs, List<IDisposable> owned)
    {
        Hash256? cachedOffsetsBlock = null;
        int[]? cachedOffsets = null;
        foreach (SerializedLogs chunk in FoundLogs.Serialize(logs))
        {
            owned.Add(chunk);
            if (chunk.Count == 0) continue;
            ulong block = ReadQuantity(chunk[0], "blockNumber"u8);
            Hash256 blockHash = ReadHash256(chunk[0], "blockHash"u8);
            int[]? txLogOffsets = GetEip8116TxLogOffsets(block, blockHash, ref cachedOffsetsBlock, ref cachedOffsets);
            for (int i = 0; i < chunk.Count; i++)
                yield return CreateLogItem(block, blockHash, chunk, i, txLogOffsets);
        }
    }

    private static Item CreateLogItem(ulong block, Hash256 blockHash, SerializedLogs chunk, int index, int[]? txLogOffsets)
    {
        if (txLogOffsets is null)
            return new Item(block, blockHash, -1, [new SerializedLog(chunk, index)]);

        ReadOnlySpan<byte> json = chunk[index];
        int txIndex = (int)ReadQuantity(json, "transactionIndex"u8);
        ulong localLogIndex = ReadQuantity(json, "logIndex"u8);
        ulong blockLogIndex = (uint)txIndex < (uint)txLogOffsets.Length
            ? (ulong)txLogOffsets[txIndex] + localLogIndex
            : localLogIndex;
        return new Item(block, blockHash, txIndex, [new SerializedLog(chunk, index, blockLogIndex)]);
    }

    private int[]? GetEip8116TxLogOffsets(ulong blockNumber, Hash256 blockHash, ref Hash256? cachedBlock, ref int[]? cachedOffsets)
    {
        if (!specProvider.GetFinalSpec().IsEip8116Enabled) return null;
        if (cachedBlock == blockHash) return cachedOffsets;

        BlockHeader header = HeaderAt(blockHash, blockNumber);
        cachedBlock = blockHash;
        if (!_eip8116.IsEnabled(blockNumber, header.Timestamp))
        {
            cachedOffsets = null;
            return null;
        }

        cachedOffsets = ComputeTxLogOffsets(blockNumber, blockHash);
        return cachedOffsets;
    }

    private int[] ComputeTxLogOffsets(ulong blockNumber, Hash256 blockHash)
    {
        if (receiptFinder.TryGetReceiptsIterator(blockNumber, blockHash, out ReceiptsIterator iterator))
        {
            try
            {
                List<int> offsets = [];
                int running = 0;
                while (iterator.TryGetNext(out TxReceiptStructRef receipt))
                {
                    offsets.Add(running);
                    LogEntriesIterator logsIterator = iterator.IterateLogs(receipt);
                    while (logsIterator.TrySkipNext()) running++;
                }

                return [.. offsets];
            }
            finally
            {
                iterator.Dispose();
            }
        }

        TxReceipt[] receipts = GetReceiptsOrThrow(FindBlock(blockHash, blockNumber));
        int[] result = new int[receipts.Length];
        int offset = 0;
        for (int i = 0; i < receipts.Length; i++)
        {
            result[i] = offset;
            offset += receipts[i].Logs?.Length ?? 0;
        }

        return result;
    }

    private static ulong ReadQuantity(ReadOnlySpan<byte> json, ReadOnlySpan<byte> name)
    {
        Utf8JsonReader reader = new(json);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool found = reader.ValueTextEquals(name);
            reader.Read();
            if (found) return NumericConverterHelper.Parse<ulong>(reader.ValueSpan);
            reader.Skip();
        }

        throw new InvalidOperationException("serialized log lacks a quantity it always has");
    }

    private static Hash256 ReadHash256(ReadOnlySpan<byte> json, ReadOnlySpan<byte> name)
    {
        Utf8JsonReader reader = new(json);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool found = reader.ValueTextEquals(name);
            reader.Read();
            if (found) return new Hash256(reader.GetString()!);
            reader.Skip();
        }

        throw new InvalidOperationException("serialized log lacks a hash it always has");
    }

    private static IEnumerable<(ulong, List<Item>)> GroupByBlock(IEnumerable<Item> items)
    {
        List<Item> group = [];
        foreach (Item item in items)
        {
            if (group.Count > 0 && group[0].Block != item.Block)
            {
                yield return (group[0].Block, group);
                group = [];
            }

            group.Add(item);
        }

        if (group.Count > 0) yield return (group[0].Block, group);
    }

    private IEnumerable<(ulong, List<Item>)> ScanFrames(QueryRequest r, string primary, bool transfersOnly, ulong from, ulong to, CancellationToken cancellationToken)
    {
        QueryTraceFilter filter = new(
            r.Addresses.GetValueOrDefault("from"),
            r.Addresses.GetValueOrDefault("to"),
            r.Selectors,
            r.IncludeReverted,
            transfersOnly,
            r.Fields[primary],
            MaxResponseBytes);
        if (_mip16Index is { } idx)
        {
            Mip16Index.ClausePlan plan = Mip16IndexService.BuildFramePlan(r, transfersOnly);
            ulong curLo = Math.Min(from, to);
            ulong curHi = Math.Max(from, to);
            if (idx.TryQueryCandidatesBatchPlan(plan, curLo, curHi, r.Descending, needTraces: true, CandidateBatchBlocks, out List<Mip16Index.BlockTx> cands, out ulong lastBlk, out bool hasMore))
            {
                traceSource!.EnsureRangeAvailable(curLo, curHi, cancellationToken);
                ulong nextExpected = from;
                bool hasNextExpected = true;
                while (true)
                {
                    ulong prevBn = ulong.MaxValue;
                    ulong lastYielded = ulong.MaxValue;
                    foreach (Mip16Index.BlockTx bt in cands)
                    {
                        if (bt.BlockNum == prevBn) continue;
                        prevBn = bt.BlockNum;
                        if (hasNextExpected && ((r.Descending && bt.BlockNum < nextExpected) || (!r.Descending && bt.BlockNum > nextExpected)))
                        {
                            ulong emptyEnd = r.Descending ? bt.BlockNum + 1 : bt.BlockNum - 1;
                            yield return (emptyEnd, []);
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        foreach ((BlockHeader header, List<QueryFrame> frames) in traceSource!.ReadFrames(bt.BlockNum, bt.BlockNum, r.Descending, filter, cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            List<Item> found = [];
                            for (int i = 0; i < frames.Count; i++) found.Add(new Item(header.Number, header.Hash!, frames[i].TxPosition, [frames[i]]));
                            yield return (header.Number, found);
                            lastYielded = header.Number;
                        }
                        hasNextExpected = bt.BlockNum != to;
                        if (hasNextExpected) nextExpected = r.Descending ? bt.BlockNum - 1 : bt.BlockNum + 1;
                    }
                    if (!hasMore) yield break;
                    if (lastYielded != lastBlk) yield return (lastBlk, []);
                    if (r.Descending) curHi = lastBlk - 1;
                    else curLo = lastBlk + 1;
                    nextExpected = r.Descending ? curHi : curLo;
                    hasNextExpected = true;
                    if (!idx.TryQueryCandidatesBatchPlan(plan, curLo, curHi, r.Descending, needTraces: true, CandidateBatchBlocks, out cands, out lastBlk, out hasMore))
                    {
                        from = nextExpected;
                        break;
                    }
                }
            }
        }
        foreach ((BlockHeader header, List<QueryFrame> frames) in traceSource!.ReadFrames(Math.Min(from, to), Math.Max(from, to), r.Descending, filter, cancellationToken))
        {
            List<Item> found = [];
            for (int i = 0; i < frames.Count; i++) found.Add(new Item(header.Number, header.Hash!, frames[i].TxPosition, [frames[i]]));
            yield return (header.Number, found);
        }
    }

    /// <summary>The from, to and selector filters of transactions.</summary>
    /// <remarks>A transaction without a recipient, such as a creation, only matches without a to filter.</remarks>
    private readonly struct CallFilter(QueryRequest r)
    {
        private readonly HashSet<Address>? _from = r.Addresses.GetValueOrDefault("from");
        private readonly HashSet<Address>? _to = r.Addresses.GetValueOrDefault("to");
        private readonly byte[][]? _selectors = r.Selectors;

        public bool MatchesFrom(Address? address) => _from is null || (address is not null && _from.Contains(address));

        public bool MatchesTo(Address? address) => _to is null || (address is not null && _to.Contains(address));

        public bool MatchesSelector(ReadOnlySpan<byte> input)
        {
            if (_selectors is null) return true;
            if (input.Length < 4) return false;

            foreach (byte[] selector in _selectors)
            {
                if (input[..4].SequenceEqual(selector)) return true;
            }

            return false;
        }
    }

    private ulong? Eip658Floor()
    {
        if (specProvider.GenesisSpec.IsEip658Enabled) return 0UL;
        ulong? floor = null;
        foreach (ForkActivation activation in specProvider.TransitionActivations)
        {
            if (activation.Timestamp is null && specProvider.GetSpec(activation).IsEip658Enabled)
                floor = floor is { } f ? Math.Min(f, activation.BlockNumber) : activation.BlockNumber;
        }
        return floor;
    }

    private Block FindBlock(ulong number) =>
        blockFinder.FindBlock(number) ?? throw new ResourceNotFoundException($"block {number} is not available");

    private Block FindBlock(Hash256 hash, ulong number) =>
        blockFinder.FindBlock(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number) ?? throw new ResourceNotFoundException($"block {number} is not available");

    private BlockHeader HeaderAt(ulong number) =>
        blockFinder.FindHeader(number) ?? throw new ResourceNotFoundException($"header {number} is not available");

    private BlockHeader HeaderAt(Hash256 hash, ulong number) =>
        blockFinder.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number) ?? throw new ResourceNotFoundException($"header {number} is not available");

    private void EnsureHeadersAvailable(ulong lo, ulong hi, CancellationToken cancellationToken)
    {
        const int batchSize = 256;
        using ArrayPoolSpan<BlockHeader?> headers = new(batchSize);
        using ArrayPoolSpan<bool> found = new(batchSize);
        for (ulong start = lo; start <= hi;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min((ulong)batchSize, hi - start + 1);
            blockFinder.FindCanonicalHeadersIfBloomMatches(start, static _ => false, headers.AsMemory()[..count], found.AsMemory()[..count]);
            for (int i = 0; i < count; i++)
            {
                if (!found[i]) throw new ResourceNotFoundException($"header {start + (ulong)i} is not available");
            }

            if (hi - start < (ulong)count) break;
            start += (ulong)count;
        }
    }

    private bool AllItemsCanonical(List<Item> items, CancellationToken cancellationToken)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0 && items[i - 1].Block == items[i].Block && items[i - 1].BlockHash == items[i].BlockHash) continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (!blockFinder.IsMainChain(items[i].BlockHash, throwOnMissingHash: false)) return false;
        }

        return true;
    }

    private BlockHeader Header(BlockParameter block)
    {
        SearchResult<BlockHeader> result = blockFinder.SearchForHeader(block);
        return result.IsError ? throw new QueryException(ErrorCodes.StandardResourceNotFound, result.Error!) : result.Object!;
    }

    private static QueryBlockRef Ref(BlockHeader header) => new(header.Number, header.Hash!, header.ParentHash!);

    private BlockForRpc BlockObject(BlockHeader header, bool needSize, HashSet<string>? selectedFields)
    {
        Block block = needSize ? FindBlock(header.Hash!, header.Number) : new Block(header);
        BlockForRpc rpc = blockForRpcFactory.Create(block, false, specProvider, skipTxs: true);
        rpc.Uncles = [];
        rpc.Withdrawals = null;
        if (selectedFields is not null)
        {
            if (!selectedFields.Contains("logsBloom")) rpc.LogsBloom = null;
            if (!selectedFields.Contains("extraData")) rpc.ExtraData = null;
        }
        return rpc;
    }

    private TxReceipt[] GetReceiptsOrThrow(Block block)
    {
        TxReceipt[] receipts = receiptFinder.Get(block);
        if (receipts.Length != block.Transactions.Length)
            throw new ResourceNotFoundException($"receipts of block {block.Number} are not available");
        return receipts;
    }

    private static bool HasMissingStatus(TxReceipt[] receipts)
    {
        for (int i = 0; i < receipts.Length; i++)
        {
            if (receipts[i].PostTransactionState is not null) return true;
        }

        return false;
    }

    private Dictionary<int, long> LoadPreByzantiumStatuses(Block block, CancellationToken cancellationToken)
    {
        if (traceSource is null)
            throw new ResourceNotFoundException($"transaction status of block {block.Number} is not available");

        return traceSource.ReadRootStatuses(block, cancellationToken);
    }

    private List<QueryValue> BuildBlockTransactionsRelation(
        List<Item> items,
        HashSet<string> names,
        HashSet<string>? selectedFields,
        bool needReceipt,
        bool needStatus,
        CancellationToken cancellationToken)
    {
        List<(ulong Block, Hash256 BlockHash, int Start)> groups = [];
        List<int> indices = [];
        foreach (Item item in items)
        {
            int index = item.TxIndex < 0 ? (int)ReadQuantity(((SerializedLog)item.Parts[0]).Json, "transactionIndex"u8) : item.TxIndex;
            if (groups.Count == 0 || groups[^1].Block != item.Block || groups[^1].BlockHash != item.BlockHash) groups.Add((item.Block, item.BlockHash, indices.Count));
            else if (indices[^1] == index) continue;
            indices.Add(index);
        }

        List<QueryValue> values = [with(indices.Count)];
        for (int g = 0; g < groups.Count; g++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (ulong blockNum, Hash256 blockHash, int start) = groups[g];
            int end = g + 1 < groups.Count ? groups[g + 1].Start : indices.Count;
            Block block = FindBlock(blockHash, blockNum);
            TxReceipt[]? receipts = needReceipt ? GetReceiptsOrThrow(block) : null;
            cancellationToken.ThrowIfCancellationRequested();
            IReleaseSpec spec = specProvider.GetSpec(block.Header);
            UInt256? blobFee = null;
            Dictionary<int, long>? preByzantiumStatuses = null;
            for (int k = start; k < end; k++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                values.Add(new QueryValue(BuildTransactionObject(block, receipts, spec, ref blobFee, indices[k], needStatus, selectedFields, ref preByzantiumStatuses, cancellationToken), names));
            }
        }

        return values;
    }

    private List<QueryValue> BuildBlockRelation(
        List<Item> items,
        HashSet<string> names,
        HashSet<string>? selectedFields,
        bool needSize,
        CancellationToken cancellationToken)
    {
        List<QueryValue> blocks = [];
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0 && items[i - 1].Block == items[i].Block && items[i - 1].BlockHash == items[i].BlockHash) continue;
            cancellationToken.ThrowIfCancellationRequested();
            blocks.Add(new QueryValue([BlockObject(HeaderAt(items[i].BlockHash, items[i].Block), needSize, selectedFields)], names));
            cancellationToken.ThrowIfCancellationRequested();
        }

        return blocks;
    }

    private object[] BuildTransactionObject(Block block, TxReceipt[]? receipts, IReleaseSpec spec, ref UInt256? feePerBlobGas, int index,
        bool needStatus, HashSet<string>? selectedFields, ref Dictionary<int, long>? preByzantiumStatuses, CancellationToken cancellationToken)
    {
        Transaction tx = block.Transactions[index];
        TxReceipt? receipt = receipts?[index];
        if (selectedFields is null || selectedFields.Contains("from"))
            tx.SenderAddress ??= receipt?.Sender ?? blockchainBridge.RecoverTxSender(tx, !spec.ValidateChainId);
        ulong? blockTimestampMs = blockTimestampMsProvider?.GetTimestampMs(block.Header);
        TransactionForRpcContext context = new(specProvider.ChainId, block.Hash!, block.Number, index, block.Timestamp, block.BaseFeePerGas, spec, excessBlobGas: block.ExcessBlobGas, blockTimestampMs: blockTimestampMs);
        TransactionForRpc rpcTx = TransactionForRpc.FromTransaction(tx, context);
        if (selectedFields is not null)
        {
            if (!selectedFields.Contains("input") && rpcTx is LegacyTransactionForRpc legacy) legacy.Input = null;
            if (!selectedFields.Contains("accessList") && rpcTx is AccessListTransactionForRpc alTx) alTx.AccessList = null;
            if (!selectedFields.Contains("authorizationList") && rpcTx is SetCodeTransactionForRpc scTx) scTx.AuthorizationList = null;
            if (!selectedFields.Contains("frames") && rpcTx is FrameTransactionForRpc fTx) fTx.Frames = null;
            if (!selectedFields.Contains("nonceKeys") && rpcTx is FrameTransactionForRpc fnTx) fnTx.NonceKeys = null;
            if (!selectedFields.Contains("blobVersionedHashes"))
            {
                if (rpcTx is BlobTransactionForRpc bTx) bTx.BlobVersionedHashes = null;
                else if (rpcTx is FrameTransactionForRpc ftTx) ftTx.BlobVersionedHashes = null;
            }
        }
        if (receipt is null) return [rpcTx];
        ReceiptForRpc rpcReceipt = new(tx.Hash!, receipt, block.Timestamp, tx.GetGasInfo(spec, block.Header, ref feePerBlobGas));
        rpcReceipt.Logs = null;
        rpcReceipt.FrameReceipts = null;
        if (selectedFields is not null && !selectedFields.Contains("logsBloom")) rpcReceipt.LogsBloom = null;
        if (needStatus && rpcReceipt.Status is null)
        {
            preByzantiumStatuses ??= LoadPreByzantiumStatuses(block, cancellationToken);
            if (!preByzantiumStatuses.TryGetValue(index, out long status))
                throw new ResourceNotFoundException($"transaction status of block {block.Number} transaction {index} is not available");
            rpcReceipt.Status = status;
        }
        return [rpcTx, rpcReceipt];
    }

    private static HashSet<AddressAsKey> AddressKeys(HashSet<Address> addresses)
    {
        HashSet<AddressAsKey> keys = [];
        foreach (Address address in addresses) keys.Add(address);
        return keys;
    }

    private static IEnumerable<ulong> Range(ulong from, ulong to)
    {
        for (ulong number = from; ; number = from <= to ? number + 1 : number - 1)
        {
            yield return number;
            if (number == to) yield break;
        }
    }

    private static List<Type> Subtypes(Type type)
    {
        List<Type> subtypes = [];
        foreach (Type candidate in type.Assembly.GetTypes())
        {
            if (candidate.IsSubclassOf(type) && !candidate.IsAbstract) subtypes.Add(candidate);
        }

        return subtypes;
    }

    /// <summary>Returns the JSON property names that the serializer writes for <paramref name="types"/>, without <paramref name="excluded"/>.</summary>
    private static HashSet<string> JsonNames(List<Type> types, params string[] excluded)
    {
        HashSet<string> names = [];
        foreach (Type type in types)
        {
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetGetMethod(nonPublic: false) is null) continue;
                if (property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always }) continue;

                string name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                if (Array.IndexOf(excluded, name) < 0) names.Add(name);
            }
        }

        return names;
    }
}
