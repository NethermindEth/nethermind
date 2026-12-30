// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Net;
using Microsoft.AspNetCore.Http;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Runner.Monitoring.TransactionPool;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Peers;
using Nethermind.TxPool;

using DataCompletion = System.Threading.Tasks.TaskCompletionSource<byte[]>;

namespace Nethermind.Runner.Monitoring;

using Nethermind.Core.Extensions;

public class DataFeed : IDisposable
{
    public static long StartTime { get; set; }

    private readonly ITxPool _txPool;
    private readonly ISpecProvider _specProvider;
    private readonly IReceiptFinder _receiptFinder;
    private readonly IBlockTree _blockTree;
    private readonly IMainProcessingContext _mainProcessingContext;
    private readonly ISyncPeerPool _syncPeerPool;
    private readonly BlockDecoder _blockDecoder = new();
    private readonly ILogger _logger;
    private readonly CancellationToken _lifetime;
    private readonly bool _localLogFeedEnabled;
    private int _disposed;

    // Per event type, so a subscriber that only wants processing statistics does not make the node
    // build the forkChoice payload - the whole head block with every transaction, receipt and log.
    private readonly long[] _subscribersByType = new long[Enum.GetValues<EntryType>().Length];
    private static readonly EntryType[] StreamedEntryTypes =
        [EntryType.processed, EntryType.log, EntryType.forkChoice, EntryType.txLinks, EntryType.system, EntryType.peers];
    private static readonly EntryType[] DashboardEntryTypes = Array.FindAll(StreamedEntryTypes, static type => type != EntryType.log);

    public DataFeed(
        ITxPool txPool,
        ISpecProvider specProvider,
        IReceiptFinder receiptFinder,
        IBlockTree blockTree,
        ISyncPeerPool syncPeerPool,
        IMainProcessingContext mainProcessingContext,
        ILogManager logManager,
        CancellationToken lifetime,
        bool localLogFeedEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(txPool);
        ArgumentNullException.ThrowIfNull(specProvider);
        ArgumentNullException.ThrowIfNull(receiptFinder);
        ArgumentNullException.ThrowIfNull(blockTree);
        ArgumentNullException.ThrowIfNull(syncPeerPool);
        ArgumentNullException.ThrowIfNull(mainProcessingContext?.BlockProcessingQueue);

        _lifetime = lifetime;
        _localLogFeedEnabled = localLogFeedEnabled;
        _txPool = txPool;
        _specProvider = specProvider;
        _receiptFinder = receiptFinder;
        _blockTree = blockTree;
        _mainProcessingContext = mainProcessingContext;
        _syncPeerPool = syncPeerPool;

        _logger = logManager.GetClassLogger<DataFeed>();

        mainProcessingContext.BlockProcessingQueue.NewProcessingStatistics += OnNewProcessingStatistics;
        blockTree.OnForkChoiceUpdated += OnForkChoiceUpdated;
        if (localLogFeedEnabled) ConsoleHelpers.LineWritten += OnConsoleLineWritten;
        _ = StartTxFlowRefresh();
        _ = SystemStatsRefresh();
        _ = StartPeersRefresh();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _mainProcessingContext.BlockProcessingQueue.NewProcessingStatistics -= OnNewProcessingStatistics;
        _blockTree.OnForkChoiceUpdated -= OnForkChoiceUpdated;
        ConsoleHelpers.LineWritten -= OnConsoleLineWritten;
    }

    public async Task ProcessingFeedAsync(HttpContext ctx, CancellationToken ct)
    {
        using CancellationTokenSource feedCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime);
        // ProcessingFeeds writes the SSE headers before its first cancellable await.
        if (feedCancellation.IsCancellationRequested) return;

        bool includeLogs = _localLogFeedEnabled && ctx.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);
        EntryType[] requested = ParseRequestedEvents(ctx.Request.Query["events"], includeLogs);
        if (requested.Length == 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        CancellationToken feedToken = feedCancellation.Token;
        foreach (EntryType type in requested) Interlocked.Increment(ref _subscribersByType[(int)type]);
        try
        {
            await ProcessingFeeds(ctx, requested, feedToken);
        }
        catch (OperationCanceledException)
        {
            // Normal feed cancellation
        }
        catch (Exception e)
        {
            _logger.DebugError($"Http request {nameof(DataFeed)} errored", e);
        }
        finally
        {
            foreach (EntryType type in requested) Interlocked.Decrement(ref _subscribersByType[(int)type]);
        }
    }

    /// <summary>Resolves the <c>events</c> query parameter (comma-separated <see cref="EntryType"/> names) to the streamed event types; absent, empty, or containing no recognized streamed event names means all of them.</summary>
    internal static EntryType[] ParseRequestedEvents(string? events, bool includeLogs = true)
    {
        EntryType[] availableTypes = includeLogs ? StreamedEntryTypes : DashboardEntryTypes;
        if (string.IsNullOrWhiteSpace(events)) return availableTypes;

        ReadOnlySpan<char> names = events;
        using ArrayPoolList<EntryType> requested = new(StreamedEntryTypes.Length);
        bool hasRecognizedEvent = false;
        foreach (Range range in names.Split(','))
        {
            if (Enum.TryParse(names[range].Trim(), ignoreCase: true, out EntryType type)
                && Array.IndexOf(StreamedEntryTypes, type) >= 0)
            {
                hasRecognizedEvent = true;
                if ((includeLogs || type != EntryType.log) && !requested.Contains(type))
                    requested.Add(type);
            }
        }

        return hasRecognizedEvent ? requested.AsSpan().ToArray() : availableTypes;
    }

    private async Task ProcessingFeeds(HttpContext ctx, EntryType[] requested, CancellationToken ct)
    {
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";

        await ctx.Response.WriteAsync("event: nodeData\ndata: ", ct);
        await ctx.Response.Body.WriteAsync(GetNodeData(), ct);
        await ctx.Response.WriteAsync("\n\n", ct);

        await ctx.Response.WriteAsync("event: txNodes\ndata: ", ct);
        await ctx.Response.Body.WriteAsync(TxPoolFlow.NodeJson, ct);
        await ctx.Response.WriteAsync("\n\n", ct);

        if (Array.IndexOf(requested, EntryType.log) >= 0)
        {
            await ctx.Response.WriteAsync("event: log\ndata: ", ct);
            await ctx.Response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(ConsoleHelpers.GetRecentMessages(), JsonSerializerOptions.Web), ct);
            await ctx.Response.WriteAsync("\n\n", ct);
        }

        Channel<ChannelEntry> channel = Channel.CreateUnbounded<ChannelEntry>();

        InitializeChannelSubscriptions(channel, requested, ct);

        await foreach (ChannelEntry entry in channel.Reader.ReadAllAsync(ct))
        {
            await ctx.Response.WriteAsync($"event: {entry.Type}\ndata: ", ct);
            await ctx.Response.Body.WriteAsync(entry.Data, ct);
            await ctx.Response.WriteAsync("\n\n", ct);

            if (channel.Reader.Count == 0)
            {
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
    }

    internal enum EntryType
    {
        nodeData,
        txNodes,
        log,
        processed,
        txLinks,
        forkChoice,
        system,
        peers
    }

    internal class ChannelEntry
    {
        public EntryType Type { get; set; }
        public required byte[] Data { get; set; }
    }
    internal static async Task ChannelSubscribe(EntryType type, Func<Task<byte[]>> nextTask, Channel<ChannelEntry> channel, CancellationToken ct)
    {
        Task<byte[]> task = nextTask();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[] data = await task.WaitAsync(ct);
                task = nextTask();
                await channel.Writer.WriteAsync(new ChannelEntry { Type = type, Data = data }, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal feed cancellation
        }
    }

    private void InitializeChannelSubscriptions(Channel<ChannelEntry> channel, EntryType[] requested, CancellationToken ct)
    {
        foreach (EntryType type in requested)
        {
            Func<Task<byte[]>> nextTask = type switch
            {
                EntryType.processed => () => _processing.Task,
                EntryType.log => () => _log.Task,
                EntryType.forkChoice => () => _forkChoice.Task,
                EntryType.txLinks => () => _txFlow.Task,
                EntryType.system => () => _systemStats.Task,
                EntryType.peers => () => _peers.Task,
                _ => throw new ArgumentOutOfRangeException(nameof(requested), type, "Not a streamed event type")
            };
            _ = ChannelSubscribe(type, nextTask, channel, ct);
        }
    }

    private static byte[] GetNodeData()
        => JsonSerializer.SerializeToUtf8Bytes(
            new NethermindNodeData(Environment.TickCount64 - StartTime),
            JsonSerializerOptions.Web);

    private DataCompletion _txFlow = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private async Task StartTxFlowRefresh()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            await TaskExtensions.DelaySafe(millisecondsDelay: 1000, _lifetime);
            // No subscribers, no need to prepare event data
            if (!HaveSubscribers(EntryType.txLinks)) continue;

            byte[] data = GetTxFlowTask();

            DataCompletion txFlow = _txFlow;
            _txFlow = new(TaskCreationOptions.RunContinuationsAsynchronously);
            txFlow.TrySetResult(data);
        }
    }

    private Environment.ProcessCpuUsage _lastCpuUsage;
    private long _lastTimeStamp;
    private DataCompletion _systemStats = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private async Task SystemStatsRefresh()
    {
        _lastCpuUsage = Environment.CpuUsage;
        _lastTimeStamp = Stopwatch.GetTimestamp();
        while (!_lifetime.IsCancellationRequested)
        {
            byte[]? data = await GetStatsTask(delayMs: 1000);
            if (data is null) continue;

            DataCompletion systemStats = _systemStats;
            _systemStats = new(TaskCreationOptions.RunContinuationsAsynchronously);
            systemStats.TrySetResult(data);
        }
    }

    internal async Task<byte[]?> GetStatsTask(int delayMs)
    {
        await TaskExtensions.DelaySafe(delayMs, _lifetime);

        Environment.ProcessCpuUsage cpuUsage = Environment.CpuUsage;
        long timeStamp = Stopwatch.GetTimestamp();

        if (!HaveSubscribers(EntryType.system))
        {
            _lastCpuUsage = cpuUsage;
            _lastTimeStamp = timeStamp;
            return null;
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(_lastTimeStamp, timeStamp);

        SystemStats stats = new()
        {
            UserPercent = (cpuUsage.UserTime - _lastCpuUsage.UserTime).TotalMicroseconds / elapsed.TotalMicroseconds / Environment.ProcessorCount,
            PrivilegedPercent = ((cpuUsage.PrivilegedTime - _lastCpuUsage.PrivilegedTime).TotalMicroseconds / elapsed.TotalMicroseconds) / Environment.ProcessorCount,
            WorkingSet = Environment.WorkingSet,
            Uptime = Environment.TickCount64 - StartTime
        };
        _lastTimeStamp = timeStamp;
        _lastCpuUsage = cpuUsage;

        return JsonSerializer.SerializeToUtf8Bytes(stats, JsonSerializerOptions.Web);
    }

    private DataCompletion _peers = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private async Task StartPeersRefresh()
    {
        _lastCpuUsage = Environment.CpuUsage;
        _lastTimeStamp = Stopwatch.GetTimestamp();
        while (!_lifetime.IsCancellationRequested)
        {
            await TaskExtensions.DelaySafe(millisecondsDelay: 1000, _lifetime);
            // No subscribers, no need to prepare event data
            if (!HaveSubscribers(EntryType.peers)) continue;

            byte[] data = GetPeersTask();
            DataCompletion peers = _peers;
            _peers = new(TaskCreationOptions.RunContinuationsAsynchronously);
            peers.TrySetResult(data);
        }
    }

    private byte[] GetPeersTask()
    {
        List<PeerForWeb> peers = [.. _syncPeerPool.AllPeers.Select(
            static peer => new PeerForWeb
            {
                Contexts = peer.AllocatedContexts,
                ClientType = peer.PeerClientType,
                Version = peer.SyncPeer.ProtocolVersion,
                Head = peer.HeadNumber
            })];

        return JsonSerializer.SerializeToUtf8Bytes(peers, JsonSerializerOptions.Web);
    }

    private byte[] GetTxFlowTask() => JsonSerializer.SerializeToUtf8Bytes(new TxPoolFlow(
                    TxPool.Metrics.PendingTransactionsReceived,
                    TxPool.Metrics.PendingTransactionsNotSupportedTxType,
                    TxPool.Metrics.PendingTransactionsSizeTooLarge,
                    TxPool.Metrics.PendingTransactionsGasLimitTooHigh,
                    TxPool.Metrics.PendingTransactionsTooLowPriorityFee,
                    TxPool.Metrics.PendingTransactionsTooLowFee,
                    TxPool.Metrics.PendingTransactionsMalformed,
                    TxPool.Metrics.PendingTransactionsNullHash,
                    TxPool.Metrics.PendingTransactionsKnown,
                    TxPool.Metrics.PendingTransactionsUnresolvableSender,
                    TxPool.Metrics.PendingTransactionsConflictingTxType,
                    TxPool.Metrics.PendingTransactionsNonceTooFarInFuture,
                    TxPool.Metrics.PendingTransactionsZeroBalance,
                    TxPool.Metrics.PendingTransactionsBalanceBelowValue,
                    TxPool.Metrics.PendingTransactionsTooLowBalance,
                    TxPool.Metrics.PendingTransactionsLowNonce,
                    TxPool.Metrics.PendingTransactionsNonceGap,
                    TxPool.Metrics.PendingTransactionsPassedFiltersButCannotReplace,
                    TxPool.Metrics.PendingTransactionsPassedFiltersButCannotCompeteOnFees,
                    TxPool.Metrics.PendingTransactionsEvicted,
                    TxPool.Metrics.TransactionsSourcedPrivateOrderFlow,
                    TxPool.Metrics.TransactionsSourcedMemPool,
                    TxPool.Metrics.TransactionsReorged
            )
    {
        PooledBlobTx = _txPool.GetPendingBlobTransactionsCount(),
        PooledTx = _txPool.GetPendingTransactionsCount(),
        HashesReceived = TxPool.Metrics.PendingTransactionsHashesReceived
    },
            JsonSerializerOptions.Web);

    private DataCompletion _processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void OnNewProcessingStatistics(object? sender, BlockStatistics stats)
    {
        // No subscribers, no need to prepare event data
        if (!HaveSubscribers(EntryType.processed)) return;

        DataCompletion processing = _processing;
        _processing = new DataCompletion(TaskCreationOptions.RunContinuationsAsynchronously);

        processing.TrySetResult(JsonSerializer.SerializeToUtf8Bytes(stats, JsonSerializerOptions.Web));
    }

    private void OnForkChoiceUpdated(object? sender, IBlockTree.ForkChoiceUpdateEventArgs choice)
    {
        // No subscribers, no need to prepare event data
        if (!HaveSubscribers(EntryType.forkChoice)) return;

        // Swapped at raise time so subscribers see updates in raise order even when a slower preparation finishes later.
        DataCompletion next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DataCompletion forkChoice = Interlocked.Exchange(ref _forkChoice, next);
        Task.Run(() =>
        {
            try
            {
                OnForkChoiceUpdated(forkChoice, choice);
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("UI Forkchoice data preparation failed", e);
                // Subscribers awaiting this update get the next one that succeeds instead of waiting forever.
                _ = next.Task.ContinueWith(
                    static (completed, state) => ((DataCompletion)state!).TrySetResult(completed.Result),
                    forkChoice,
                    TaskContinuationOptions.OnlyOnRanToCompletion);
            }
        });
    }

    private DataCompletion _forkChoice = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void OnForkChoiceUpdated(DataCompletion forkChoice, IBlockTree.ForkChoiceUpdateEventArgs choice)
    {
        Block head = choice.Head!;
        Transaction[] txs = head.Transactions;
        IReleaseSpec spec = _specProvider.GetSpec(head.Header);
        UInt256? feePerBlobGas = null;
        TxReceipt[] txReceipts = _receiptFinder.Get(head);
        ReceiptForWeb[] receipts = txReceipts.Length == 0 ? [] : new ReceiptForWeb[txReceipts.Length];
        for (int i = 0; i < txReceipts.Length; i++)
        {
            receipts[i] = ReceiptForWeb.FromReceipt(txReceipts[i], txs[i].GetGasInfo(spec, head.Header, ref feePerBlobGas));
        }
        forkChoice.TrySetResult(
            JsonSerializer.SerializeToUtf8Bytes(
                new ForkData
                {
                    Head = new BlockForWeb
                    {
                        ExtraData = head.ExtraData ?? [],
                        GasLimit = head.GasLimit,
                        GasUsed = head.GasUsed,
                        Hash = head.Hash ?? Hash256.Zero,
                        Beneficiary = head.Beneficiary ?? Address.Zero,
                        Number = head.Number,
                        Size = _blockDecoder.GetLength(head, RlpBehaviors.None),
                        Timestamp = head.Timestamp,
                        BaseFeePerGas = head.BaseFeePerGas,
                        BlobGasUsed = head.BlobGasUsed ?? 0,
                        ExcessBlobGas = head.ExcessBlobGas ?? 0,
                        Tx = [.. head.Transactions.Select(t => new TransactionForWeb
                        {
                            Hash = t.Hash!,
                            From = t.SenderAddress!,
                            To = t.To,
                            TxType = (int)t.Type,
                            MaxPriorityFeePerGas = t.MaxPriorityFeePerGas,
                            MaxFeePerGas = t.MaxFeePerGas,
                            GasPrice = t.GasPrice,
                            GasLimit = t.GasLimit,
                            Nonce = t.Nonce,
                            Value = t.Value,
                            DataLength = t.DataLength,
                            Blobs = t.BlobVersionedHashes?.Length ?? 0,
                            Method = t.DataLength >= 4 ? [.. t.Data.Span[..4]] : []
                        })],
                        Receipts = receipts
                    },
                    Safe = choice.Safe,
                    Finalized = choice.Finalized
                },
                EthereumJsonSerializer.JsonOptions
             )
        );
    }

    internal class ForkData
    {
        public required BlockForWeb Head { get; set; }
        public ulong Safe { get; set; }
        public ulong Finalized { get; set; }
    }

    internal class BlockForWeb
    {
        public required byte[] ExtraData { get; set; }
        public ulong GasLimit { get; set; }
        public ulong GasUsed { get; set; }
        public required Hash256 Hash { get; set; }
        public required Address Beneficiary { get; set; }
        public ulong Number { get; set; }
        public int Size { get; set; }
        public ulong Timestamp { get; set; }
        public UInt256 BaseFeePerGas { get; set; }
        public ulong BlobGasUsed { get; set; }
        public ulong ExcessBlobGas { get; set; }
        public required TransactionForWeb[] Tx { get; set; }
        public required ReceiptForWeb[] Receipts { get; set; }
        public ReceiptForWeb[]? Withdrawals { get; set; }
    }
    internal class ReceiptForWeb
    {
        public static ReceiptForWeb FromReceipt(TxReceipt receipt, in TxGasInfo gasInfo) => new()
        {
            GasUsed = receipt.GasUsed,
            EffectiveGasPrice = gasInfo.EffectiveGasPrice ?? receipt.EffectiveGasPrice,
            ContractAddress = receipt.ContractAddress,
            Logs = receipt.Logs is { Length: > 0 } logs
                ? Array.ConvertAll(logs, static log => new LogEntryForWeb { Address = log.Address, Data = log.Data, Topics = log.Topics })
                : [],
            Status = receipt.PostTransactionState is null ? receipt.StatusCode : null,
            BlobGasPrice = gasInfo.BlobGasPrice ?? UInt256.Zero,
            BlobGasUsed = gasInfo.BlobGasUsed ?? 0,
        };

        public ulong GasUsed { get; set; }
        public UInt256 EffectiveGasPrice { get; set; }
        public Address? ContractAddress { get; set; }
        public required LogEntryForWeb[] Logs { get; set; }
        public long? Status { get; set; }
        public UInt256 BlobGasPrice { get; set; }
        public ulong BlobGasUsed { get; set; }
    }
    internal class LogEntryForWeb
    {
        public required Address Address { get; set; }
        public required byte[] Data { get; set; }
        public required Hash256[] Topics { get; set; }
    }
    internal class TransactionForWeb
    {
        public required Hash256 Hash { get; set; }
        public required Address From { get; set; }
        public Address? To { get; set; }
        public int TxType { get; set; }
        public UInt256 MaxPriorityFeePerGas { get; set; }
        public UInt256 MaxFeePerGas { get; set; }
        public UInt256 GasPrice { get; set; }
        public ulong GasLimit { get; set; }
        public UInt256 Nonce { get; set; }
        public UInt256 Value { get; set; }
        public int DataLength { get; set; }
        public int Blobs { get; set; }
        public required byte[] Method { get; set; }
    }
    internal class WithdrawalForWeb
    {

    }
    private class PeerForWeb
    {
        public AllocationContexts Contexts { get; set; }
        public NodeClientType ClientType { get; set; }
        public int Version { get; set; }
        public ulong Head { get; set; }
    }

    private DataCompletion _log = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void OnConsoleLineWritten(object? sender, string logLine)
    {
        // No subscribers, no need to prepare event data
        if (!HaveSubscribers(EntryType.log)) return;

        DataCompletion log = _log;
        _log = new DataCompletion(TaskCreationOptions.RunContinuationsAsynchronously);

        log.TrySetResult(JsonSerializer.SerializeToUtf8Bytes(new[] { logLine }, JsonSerializerOptions.Web));
    }

    private bool HaveSubscribers(EntryType type) => Volatile.Read(ref _subscribersByType[(int)type]) > 0;
}

internal class SystemStats
{
    public double UserPercent { get; set; }
    public double PrivilegedPercent { get; set; }
    public long Uptime { get; set; }
    public long WorkingSet { get; internal set; }
}
