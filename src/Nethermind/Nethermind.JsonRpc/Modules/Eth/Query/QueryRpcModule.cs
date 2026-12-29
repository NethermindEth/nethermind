// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Receipts;
using Nethermind.Core;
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
    IEthCapabilitiesProvider? capabilitiesProvider = null) : IQueryRpcModule
{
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
        ["transactions"] = JsonNames([typeof(ReceiptForRpc), .. Subtypes(typeof(TransactionForRpc))], "logs", "transactionHash", "blockGasUsed", "executionGasUsed", "storageGasUsed"),
        ["traces"] = TraceFields,
        ["transfers"] = TraceFields,
    };

    private static readonly int MaxRelationWorkers = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));
    // Match LogFinder's single-parallel-owner lock so concurrent MIP-16 queries do not oversubscribe the ThreadPool.
    private static int _relationParallelLock;

    private static readonly HashSet<string> ReceiptOnlyFields =
        JsonNames([typeof(ReceiptForRpc)], "logs", "transactionHash", "blockHash", "blockNumber", "transactionIndex", "from", "to", "type", "blockGasUsed", "executionGasUsed", "storageGasUsed");

    private static bool NeedsReceipt(HashSet<string>? selected) =>
        selected is null || selected.Overlaps(ReceiptOnlyFields);

    private readonly record struct Item(ulong Block, int TxIndex, object[] Parts);

    /// <param name="owned">Collects what the yielded items reference and the response must release once written.</param>
    private delegate IEnumerable<(ulong Block, List<Item> Items)> Scan(QueryRequest request, ulong from, ulong to, List<IDisposable> owned, CancellationToken cancellationToken);

    public ResultWrapper<QueryResponse> eth_queryBlocks(JsonElement request) => Run(request, Blocks, ScanBlocks);

    public ResultWrapper<QueryResponse> eth_queryTransactions(JsonElement request) => Run(request, Transactions, ScanTransactions);

    public ResultWrapper<QueryResponse> eth_queryLogs(JsonElement request) => Run(request, Logs, ScanLogs);

    public ResultWrapper<QueryResponse> eth_queryTraces(JsonElement request) =>
        Run(request, Traces, (r, from, to, _, ct) => ScanFrames(r, "traces", transfersOnly: false, from, to, ct));

    /// <remarks>DELEGATECALL and CALLCODE frames never move value.</remarks>
    public ResultWrapper<QueryResponse> eth_queryTransfers(JsonElement request) =>
        Run(request, Transfers, (r, from, to, _, ct) => ScanFrames(r, "transfers", transfersOnly: true, from, to, ct));

    private ResultWrapper<QueryResponse> Run(JsonElement request, QueryKind kind, Scan scan)
    {
        if (traceSource is null && kind.Primary is "traces" or "transfers")
            return ResultWrapper<QueryResponse>.Fail($"{kind.Primary} are not stored by this node", ErrorCodes.MethodNotSupported);

        List<IDisposable> owned = [];
        using CancellationTokenSource reqTimeout = rpcConfig.Timeout > 0 ? new(rpcConfig.Timeout) : new();
        try
        {
            QueryRequest r = QueryRequest.Parse(request, kind, SupportedFields);
            BlockHeader from = Header(r.FromBlock ?? (r.Descending ? BlockParameter.Latest : BlockParameter.Earliest));
            BlockHeader to = Header(r.ToBlock ?? (r.Descending ? BlockParameter.Earliest : BlockParameter.Latest));
            if (r.Descending ? from.Number < to.Number : from.Number > to.Number)
                throw QueryException.Invalid($"invalid block range params: fromBlock {from.Number}, toBlock {to.Number}");

            // A filter miss or a short first page cannot establish availability for the range.
            bool transactions = r.Fields.TryGetValue("transactions", out HashSet<string>? txFields);
            bool receipts = kind.Primary == "logs" || (transactions && NeedsReceipt(txFields));
            bool size = r.Fields.TryGetValue("blocks", out HashSet<string>? blockSelection) && (blockSelection is null || blockSelection.Contains("size"));
            if (receipts || transactions || size)
            {
                ulong lo = Math.Max(1UL, Math.Min(from.Number, to.Number));
                ulong hi = Math.Max(from.Number, to.Number);
                EthCapabilities? caps = capabilitiesProvider?.GetCapabilities();
                ulong? eip658Floor = receiptFinder is RegeneratingReceiptFinder ? Eip658Floor() : null;
                bool canRegenerate = eip658Floor.HasValue && caps is not null && !caps.State.Disabled;
                if (caps is not null && caps.Head.Number >= hi && !caps.Blocks.Disabled
                    && (!receipts || !caps.Receipts.Disabled || canRegenerate))
                {
                    ulong? floor = caps.Blocks.OldestBlock;
                    if (receipts && floor.HasValue)
                    {
                        ulong? receiptFloor = !caps.Receipts.Disabled ? caps.Receipts.OldestBlock : null;
                        // Regenerating receipts for block B requires EIP-658 and parent block B - 1's state.
                        if (canRegenerate && caps.State.OldestBlock is { } stateFloor && stateFloor < ulong.MaxValue)
                        {
                            ulong regenFloor = Math.Max(stateFloor + 1, eip658Floor!.Value);
                            receiptFloor = receiptFloor is { } rf ? Math.Min(rf, regenFloor) : regenFloor;
                        }
                        floor = receiptFloor is { } first ? Math.Max(first, floor.Value) : null;
                    }
                    if (floor is { } start) hi = Math.Min(hi, Math.Max(1UL, start) - 1);
                }

                // Older receipts can still be regenerated from state.
                if (lo <= hi)
                {
                    foreach (ulong number in Range(lo, hi))
                    {
                        reqTimeout.Token.ThrowIfCancellationRequested();
                        Block block = FindBlock(number);
                        if (receipts && block.Transactions.Length != 0) GetReceiptsOrThrow(block);
                    }
                }
            }

            List<Item> items = [];
            ulong cursor = Page(r, from.Number, to.Number, scan, owned, items);
            HashSet<string>? names = r.Fields[kind.Primary];
            if (kind.Primary is "transactions" or "blocks") names ??= SupportedFields[kind.Primary];
            List<QueryValue> primary = [with(items.Count)];
            foreach (Item item in items) primary.Add(new QueryValue(item.Parts, names));
            Dictionary<string, List<QueryValue>> data = new() { [kind.Primary] = primary };

            if (kind.Primary != "transactions" && r.Fields.TryGetValue("transactions", out HashSet<string>? transactionFields))
            {
                data["transactions"] = LoadTransactionsRelation(items, transactionFields, reqTimeout.Token);
            }

            if (kind.Primary != "blocks" && r.Fields.TryGetValue("blocks", out HashSet<string>? blockFields))
            {
                bool needSize = blockFields is null || blockFields.Contains("size");
                List<QueryValue> blocks = [];
                for (int i = 0; i < items.Count; i++)
                {
                    if (i > 0 && items[i - 1].Block == items[i].Block) continue;
                    blocks.Add(new QueryValue([BlockObject(HeaderAt(items[i].Block), needSize)], blockFields ?? SupportedFields["blocks"]));
                }

                data["blocks"] = blocks;
            }

            BlockHeader last = cursor == from.Number ? from : cursor == to.Number ? to : HeaderAt(cursor);
            if (!blockFinder.IsMainChain(from) || !blockFinder.IsMainChain(to) || !blockFinder.IsMainChain(last))
                throw new ResourceNotFoundException("query range changed during the scan");

            return ResultWrapper<QueryResponse>.Success(new QueryResponse(data, Ref(from), Ref(to), Ref(last)) { Owned = owned });
        }
        catch (QueryException e)
        {
            Release(owned);
            return ResultWrapper<QueryResponse>.Fail(e.Message, e.Code);
        }
        catch (ResourceNotFoundException e)
        {
            Release(owned);
            return ResultWrapper<QueryResponse>.Fail(e.Message, ErrorCodes.StandardResourceNotFound);
        }
        catch (OperationCanceledException) when (reqTimeout.IsCancellationRequested)
        {
            Release(owned);
            return ResultWrapper<QueryResponse>.Fail("query timed out", ErrorCodes.Timeout);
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

    private ulong Page(QueryRequest r, ulong from, ulong to, Scan scan, List<IDisposable> owned, List<Item> items)
    {
        using CancellationTokenSource budget = rpcConfig.Timeout > 0 ? new(rpcConfig.Timeout / 2) : new();
        ulong? completed = null;
        try
        {
            foreach ((ulong block, List<Item> found) in scan(r, from, to, owned, budget.Token))
            {
                if (rpcConfig.MaxLogsPerResponse > 0 && items.Count + found.Count > rpcConfig.MaxLogsPerResponse)
                {
                    return block == from ? throw LimitExceeded() : r.Descending ? block + 1 : block - 1;
                }

                items.AddRange(found);
                completed = block;
                if ((r.Target is { } target && (ulong)items.Count >= target) || budget.IsCancellationRequested)
                    return block;
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return completed ?? throw LimitExceeded();
        }

        return to;
    }

    private static QueryException LimitExceeded() =>
        new(ErrorCodes.LimitExceeded, "query exceeds the server budget within its first block");

    private IEnumerable<(ulong, List<Item>)> ScanBlocks(QueryRequest r, ulong from, ulong to, List<IDisposable> owned, CancellationToken cancellationToken)
    {
        HashSet<Address>? miners = r.Addresses.GetValueOrDefault("miner");
        bool needSize = r.Fields["blocks"] is not { } sel || sel.Contains("size");
        foreach (ulong number in Range(from, to))
        {
            cancellationToken.ThrowIfCancellationRequested();
            BlockHeader header = HeaderAt(number);
            yield return (number, miners is null || miners.Contains(header.Beneficiary!) ? [new Item(number, 0, [BlockObject(header, needSize)])] : []);
        }
    }

    private IEnumerable<(ulong, List<Item>)> ScanTransactions(QueryRequest r, ulong from, ulong to, List<IDisposable> owned, CancellationToken cancellationToken)
    {
        CallFilter filter = new(r);
        bool filterFrom = r.Addresses.ContainsKey("from");
        bool needReceipt = NeedsReceipt(r.Fields["transactions"]);
        foreach (ulong number in Range(from, to))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Block block = FindBlock(number);
            if (filterFrom) blockchainBridge.RecoverTxSenders(block);
            TxReceipt[]? receipts = null;
            IReleaseSpec? spec = null;
            UInt256? blobFee = null;
            List<Item> found = [];
            for (int i = 0; i < block.Transactions.Length; i++)
            {
                Transaction transaction = block.Transactions[i];
                if (!filter.MatchesTo(transaction.To) || !filter.MatchesSelector(transaction.Data.Span) || !filter.MatchesFrom(transaction.SenderAddress)) continue;

                if (needReceipt) receipts ??= GetReceiptsOrThrow(block);
                spec ??= specProvider.GetSpec(block.Header);
                found.Add(new Item(number, i, BuildTransactionObject(block, receipts, spec, ref blobFee, i)));
            }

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
        ulong cap = Math.Min(rpcConfig.MaxLogsPerResponse > 0 ? (ulong)rpcConfig.MaxLogsPerResponse : ulong.MaxValue, r.Target ?? ulong.MaxValue);
        // the genesis block has no logs, so the index need not cover it
        ulong indexed = !r.Descending && logIndexStorage.MinBlockNumber is { } indexFrom && logIndexStorage.MaxBlockNumber is { } indexTo
            && (ulong)indexFrom <= Math.Max(from, 1) && (ulong)indexTo >= from ? Math.Min(to, (ulong)indexTo) - from + 1 : 0;

        for (ulong size = Math.Max(indexed, 1), next = from; ;)
        {
            ulong width = Math.Min(size - 1, r.Descending ? next - to : to - next);
            (ulong low, ulong high) = r.Descending ? (next - width, next) : (next, next + width);
            IEnumerable<FilterLog> logs = logFinder.FindLogs(filter, HeaderAt(low), HeaderAt(high), cancellationToken);
            if (r.Descending)
            {
                List<Item> window = [];
                List<IDisposable> chunks = [];
                try
                {
                    foreach (Item log in SerializedLogItems(logs, chunks))
                    {
                        window.Add(log);
                        if (width > 0 && (ulong)window.Count > cap) break;
                    }
                }
                catch
                {
                    Release(chunks);
                    throw;
                }

                if ((ulong)window.Count > cap && width > 0)
                {
                    Release(chunks);
                    size = (width + 1) / 2;
                    continue;
                }

                owned.AddRange(chunks);
                window.Reverse();
                foreach ((ulong, List<Item>) block in GroupByBlock(window))
                    yield return block;
            }
            else
            {
                foreach ((ulong, List<Item>) block in GroupByBlock(SerializedLogItems(logs, owned)))
                    yield return block;
            }

            ulong end = r.Descending ? low : high;
            yield return (end, []);
            if (end == to) yield break;

            next = r.Descending ? low - 1 : high + 1;
            size = Math.Min(size * 2, ulong.MaxValue / 2);
        }
    }

    /// <summary>Returns the logs as the JSON that <c>eth_getLogs</c> writes for them, serialized by the log finder.</summary>
    /// <remarks>
    /// The items reference the log finder's per-block buffers, which go to <paramref name="owned"/>. The transaction index
    /// is read only when a relation needs it.
    /// </remarks>
    private static IEnumerable<Item> SerializedLogItems(IEnumerable<FilterLog> logs, List<IDisposable> owned)
    {
        foreach (SerializedLogs chunk in FoundLogs.Serialize(logs))
        {
            owned.Add(chunk);
            ulong block = chunk.Count > 0 ? ReadQuantity(chunk[0], "blockNumber"u8) : 0;
            for (int i = 0; i < chunk.Count; i++) yield return new Item(block, -1, [new SerializedLog(chunk, i)]);
        }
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
            r.Fields[primary]);
        foreach ((BlockHeader header, List<QueryFrame> frames) in traceSource!.ReadFrames(Math.Min(from, to), Math.Max(from, to), r.Descending, filter, cancellationToken))
        {
            List<Item> found = [];
            for (int i = 0; i < frames.Count; i++) found.Add(new Item(header.Number, frames[i].TxPosition, [frames[i]]));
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

    private BlockHeader HeaderAt(ulong number) =>
        blockFinder.FindHeader(number) ?? throw new ResourceNotFoundException($"header {number} is not available");

    private BlockHeader Header(BlockParameter block)
    {
        SearchResult<BlockHeader> result = blockFinder.SearchForHeader(block);
        return result.IsError ? throw new QueryException(ErrorCodes.StandardResourceNotFound, result.Error!) : result.Object!;
    }

    private static QueryBlockRef Ref(BlockHeader header) => new(header.Number, header.Hash!, header.ParentHash!);

    private BlockForRpc BlockObject(BlockHeader header, bool needSize)
    {
        Block block = needSize ? FindBlock(header.Number) : new Block(header);
        BlockForRpc rpc = blockForRpcFactory.Create(block, false, specProvider, skipTxs: true);
        rpc.Uncles = [];
        rpc.Withdrawals = null;
        return rpc;
    }

    private TxReceipt[] GetReceiptsOrThrow(Block block)
    {
        TxReceipt[] receipts = receiptFinder.Get(block);
        if (receipts.Length != block.Transactions.Length)
            throw new ResourceNotFoundException($"receipts of block {block.Number} are not available");
        return receipts;
    }

    private List<QueryValue> LoadTransactionsRelation(List<Item> items, HashSet<string>? transactionFields, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return [];
        HashSet<string> names = transactionFields ?? SupportedFields["transactions"];
        List<(ulong Block, int Start)> groups = [];
        List<int> indices = [];
        foreach (Item item in items)
        {
            int index = item.TxIndex < 0 ? (int)ReadQuantity(((SerializedLog)item.Parts[0]).Json, "transactionIndex"u8) : item.TxIndex;
            if (groups.Count == 0 || groups[^1].Block != item.Block) groups.Add((item.Block, indices.Count));
            else if (indices[^1] == index) continue;
            indices.Add(index);
        }

        bool needReceipt = NeedsReceipt(transactionFields);
        // Freeze the list size before workers write their disjoint ranges in traversal order.
        List<QueryValue> values = [with(indices.Count)];
        CollectionsMarshal.SetCount(values, indices.Count);

        void BuildGroup(int g)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (ulong blockNum, int start) = groups[g];
            int end = g + 1 < groups.Count ? groups[g + 1].Start : indices.Count;
            Block block = FindBlock(blockNum);
            TxReceipt[]? receipts = needReceipt ? GetReceiptsOrThrow(block) : null;
            IReleaseSpec spec = specProvider.GetSpec(block.Header);
            UInt256? blobFee = null;
            Span<QueryValue> output = CollectionsMarshal.AsSpan(values);
            for (int k = start; k < end; k++)
                output[k] = new QueryValue(BuildTransactionObject(block, receipts, spec, ref blobFee, indices[k]), names);
        }

        bool canParallel = groups.Count > 1 && MaxRelationWorkers > 1 && Interlocked.CompareExchange(ref _relationParallelLock, 1, 0) == 0;
        if (!canParallel)
        {
            for (int g = 0; g < groups.Count; g++) BuildGroup(g);
        }
        else
        {
            try
            {
                Parallel.For(0, groups.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(MaxRelationWorkers, groups.Count), CancellationToken = cancellationToken }, BuildGroup);
            }
            catch (AggregateException e) when (e.InnerExceptions.Count > 0)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
            }
            finally
            {
                Volatile.Write(ref _relationParallelLock, 0);
            }
        }

        return values;
    }

    private object[] BuildTransactionObject(Block block, TxReceipt[]? receipts, IReleaseSpec spec, ref UInt256? feePerBlobGas, int index)
    {
        Transaction tx = block.Transactions[index];
        TxReceipt? receipt = receipts?[index];
        tx.SenderAddress ??= receipt?.Sender ?? blockchainBridge.RecoverTxSender(tx, !spec.ValidateChainId);
        TransactionForRpcContext context = new(specProvider.ChainId, block.Hash!, block.Number, index, block.Timestamp, block.BaseFeePerGas, spec, excessBlobGas: block.ExcessBlobGas);
        TransactionForRpc rpcTx = TransactionForRpc.FromTransaction(tx, context);
        if (receipt is null) return [rpcTx];
        ReceiptForRpc rpcReceipt = new(tx.Hash!, receipt, block.Timestamp, tx.GetGasInfo(spec, block.Header, ref feePerBlobGas));
        rpcReceipt.Logs = null;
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
                if (property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always }) continue;

                string name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                if (Array.IndexOf(excluded, name) < 0) names.Add(name);
            }
        }

        return names;
    }
}
