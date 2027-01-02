// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.Query;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.TraceStore;

/// <inheritdoc cref="IStoredTraceSource"/>
/// <remarks>
/// Selects the blocks of the addresses with <see cref="TraceAddressIndex"/> inside its coverage and reads every block
/// outside it, as <c>ots_search*</c> does. For gzipped JSON traces from <see cref="ParityLikeTraceSerializer"/>,
/// <see cref="ReadFrames"/> decodes adaptive windows in parallel, pre-filters raw UTF-8 with SIMD address checks, and
/// scans matching frames directly with <see cref="Utf8JsonReader"/> without materializing full trace trees.
/// </remarks>
public sealed class StoredTraceSource(
    [KeyFilter(TraceStorePlugin.DbName)] IDb traceStore,
    IBlockFinder blockFinder,
    ITraceSerializer<ParityLikeTxTrace> traceSerializer,
    ISpecProvider specProvider,
    TraceAddressIndex? addressIndex = null,
    ITraceStoreConfig? traceStoreConfig = null,
    IQueryTraceReplayerFactory? replayerFactory = null,
    IEthCapabilitiesProvider? capabilitiesProvider = null) : IStoredTraceSource
{
    private readonly Lazy<IQueryTraceReplayer?> _replay = new(() => replayerFactory?.Create());
    private readonly SemaphoreSlim _replayLock = new(1, 1);
    private readonly int _maxDepth = traceStoreConfig?.MaxDepth is > 0 and var d ? d : ParityLikeTraceSerializer.DefaultDepth;
    private readonly JsonSerializerOptions _traceJsonOptions = new(EthereumJsonSerializer.JsonOptions)
    {
        MaxDepth = traceStoreConfig?.MaxDepth is > 0 and var d ? d : ParityLikeTraceSerializer.DefaultDepth
    };
    private readonly Lock _coverageLock = new();
    private long _cachedCanonicalVersion = -1;
    private ulong _highestHeadNumber;
    private readonly List<CertifiedRange> _certifiedRanges = [];
    internal int LastParallelWorkerCount { get; private set; }
    internal int? MaxWorkersOverride { get; set; }
    internal Action<int>? OnBudgetGateWait { get; set; }
    internal Action? OnAfterFindCandidates { get; set; }

    private enum CertificationLevel : byte
    {
        RootOutcomesOnly = 0,
        LegacyReplay = 1,
        CompleteFrames = 2,
    }

    private readonly record struct CertifiedRange(ulong From, ulong To, Hash256 FromHash, Hash256 ToHash, CertificationLevel Level);

    private readonly record struct BlockFramesResult(
        BlockHeader? Header,
        List<QueryFrame>? Frames,
        string? Error,
        TraceDataLimitExceededException? BudgetExceeded);

    /// <summary>Candidate blocks read from the index per address and call.</summary>
    private const int CandidateBatch = 1024;
    private const int InitialParallelWindow = 4;
    private const int MaxParallelWindow = 32;
    internal const int MaxCertifiedRanges = 4096;
    private static readonly int DefaultMaxWorkers = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));
    // Match LogFinder's single-parallel-owner lock: one ReadFrames call may fan out on the ThreadPool
    // while concurrent requests stream sequentially without starving other RPCs or inflating memory.
    private static int _parallelLock;

    private int EffectiveMaxWorkers => MaxWorkersOverride is > 0 and var ov
        ? ov
        : traceStoreConfig?.DeserializationParallelization is > 0 and var p
            ? Math.Min(p, DefaultMaxWorkers)
            : DefaultMaxWorkers;

    public void EnsureRangeAvailable(ulong low, ulong high, CancellationToken cancellationToken) =>
        CheckCoverage(low, high, cancellationToken, requireCompleteFrames: true);

    public void EnsureRootOutcomesAvailable(ulong low, ulong high, CancellationToken cancellationToken) =>
        CheckCoverage(low, high, cancellationToken, requireCompleteFrames: false);

    public Dictionary<int, long> ReadRootStatuses(Block block, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (block.Transactions.Length == 0) return [];

        Span<byte> serialized = traceStore.GetSpan(block.Hash!);
        List<ParityLikeTxTrace>? traces;
        try
        {
            traces = serialized.IsEmpty ? null : traceSerializer.Deserialize(serialized);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or FormatException)
        {
            InvalidateCachedBlock(block.Number);
            throw new ResourceNotFoundException($"Invalid traces for block {block.Number}");
        }
        finally
        {
            traceStore.DangerousReleaseMemory(serialized);
        }

        if (traces is null || OtsTraceReader.Validate(block, traces, cancellationToken) is not null)
        {
            InvalidateCachedBlock(block.Number);
            throw new ResourceNotFoundException($"Incomplete traces for block {block.Number}");
        }

        Dictionary<int, long> statuses = [];
        foreach (ParityLikeTxTrace trace in traces)
        {
            if (trace.TransactionPosition is { } pos && trace.Action is { } root)
                statuses[pos] = root.Error is null ? 1L : 0L;
        }
        return statuses;
    }

    public IEnumerable<(BlockHeader Header, IReadOnlyList<ParityLikeTxTrace> Traces)> Read(ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken)
    {
        foreach (ulong number in Blocks(low, high, descending, addresses, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            BlockHeader header = blockFinder.FindHeader(number) ?? throw new ResourceNotFoundException($"header {number} is not available");
            if (header.TxRoot == Keccak.EmptyTreeHash)
            {
                yield return (header, []);
                continue;
            }

            Span<byte> serialized = traceStore.GetSpan(header.Hash!);
            List<ParityLikeTxTrace>? traces;
            try
            {
                traces = serialized.IsEmpty ? null : traceSerializer.Deserialize(serialized);
            }
            finally
            {
                traceStore.DangerousReleaseMemory(serialized);
            }

            List<ParityLikeTxTrace>? complete;
            try
            {
                complete = traces is null || blockFinder.FindBlock(header.Hash!) is not { } block
                    ? null
                    : Complete(block, traces, cancellationToken);
            }
            catch (TraceDataLimitExceededException e)
            {
                throw new QueryBudgetExceededException(number, e.Message, e);
            }

            if (complete is null)
            {
                InvalidateCachedBlock(number);
                throw new ResourceNotFoundException($"Incomplete traces for block {number}");
            }
            yield return (header, complete);
        }
    }

    private bool CanReplay(BlockHeader header, CancellationToken cancellationToken)
    {
        _replayLock.Wait(cancellationToken);
        try
        {
            return _replay.Value is { } replayer && replayer.CanReplayForQuery(header);
        }
        finally
        {
            _replayLock.Release();
        }
    }

    private List<ParityLikeTxTrace>? Complete(Block block, List<ParityLikeTxTrace> traces, CancellationToken token)
    {
        if (OtsTraceReader.Validate(block, traces, token) is not null) return null;
        if (traces.Exists(t => t.TransactionHash is not null && !t.HasCapturedPrecompiles()))
        {
            // Legacy traces cannot tell us whether any call was omitted. Replay the block
            // against its own parent, serializing access to the private execution environment.
            _replayLock.Wait(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (_replay.Value is not { } replayer || replayer.ReplayForQuery(block, token) is not { } replayed ||
                    OtsTraceReader.Validate(block, replayed, token) is not null) return null;
                traces = replayed;
            }
            finally
            {
                _replayLock.Release();
            }
        }

        foreach (ParityLikeTxTrace trace in traces)
        {
            if (trace.TransactionHash is null) continue;
            if (!trace.TryMergeCapturedPrecompiles()) return null;
        }
        return traces;
    }

    public IEnumerable<(BlockHeader Header, List<QueryFrame> Frames)> ReadFrames(ulong low, ulong high, bool descending, QueryTraceFilter filter, CancellationToken cancellationToken)
    {
        IReadOnlyList<Address> candidates = SelectCandidateAddresses(filter);
        CompiledFilter compiled = new(filter);
        int maxWorkers = EffectiveMaxWorkers;
        bool canParallel = maxWorkers > 1 && Interlocked.CompareExchange(ref _parallelLock, 1, 0) == 0;
        Task? pendingWorkers = null;
        try
        {
            ulong nextExpected = descending ? high : low;
            bool HasSkippedPrefix(ulong candidate, out ulong emptyEnd)
            {
                if (descending ? candidate < nextExpected : candidate > nextExpected)
                {
                    emptyEnd = descending ? candidate + 1 : candidate - 1;
                    return true;
                }
                emptyEnd = 0;
                return false;
            }

            if (!canParallel)
            {
                foreach (ulong number in Blocks(low, high, descending, candidates, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (HasSkippedPrefix(number, out ulong emptyEnd) && blockFinder.FindHeader(emptyEnd) is { } emptyHdr)
                    {
                        yield return (emptyHdr, []);
                    }

                    BlockFramesResult result = ReadBlockFrames(number, descending, filter, compiled, cancellationToken);
                    if (result.BudgetExceeded is { } budget) throw new QueryBudgetExceededException(number, budget.Message, budget);
                    if (result.Error is not null) throw new ResourceNotFoundException(result.Error);
                    yield return (result.Header!, result.Frames!);
                    nextExpected = descending ? (number > 0 ? number - 1 : 0) : number + 1;
                }
                cancellationToken.ThrowIfCancellationRequested();
                yield break;
            }

            // Read the first block synchronously before any speculative parallel batch so a slow later block
            // can never hold back a completed first block across the page deadline.
            int windowSize = 1;
            List<ulong> batch = [];

            using IEnumerator<ulong> numbers = Blocks(low, high, descending, candidates, cancellationToken).GetEnumerator();
            for (; ; )
            {
                batch.Clear();
                while (batch.Count < windowSize && numbers.MoveNext())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    batch.Add(numbers.Current);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (batch.Count == 0) yield break;

                // Emit index-proven empty prefix before reading the first candidate in the batch so cancellation
                // while reading batch[0] still leaves Page with a valid cursor.
                if (HasSkippedPrefix(batch[0], out ulong preBatchEmptyEnd) && blockFinder.FindHeader(preBatchEmptyEnd) is { } preBatchHdr)
                {
                    yield return (preBatchHdr, []);
                    nextExpected = batch[0];
                }

                if (batch.Count == 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    BlockFramesResult single = ReadBlockFrames(batch[0], descending, filter, compiled, cancellationToken);
                    if (single.BudgetExceeded is { } budget) throw new QueryBudgetExceededException(batch[0], budget.Message, budget);
                    if (single.Error is not null) throw new ResourceNotFoundException(single.Error);
                    yield return (single.Header!, single.Frames!);
                    nextExpected = descending ? (batch[0] > 0 ? batch[0] - 1 : 0) : batch[0] + 1;
                }
                else
                {
                    ulong[] batchBlocks = [.. batch];
                    BlockFramesResult[] results = new BlockFramesResult[batchBlocks.Length];
                    long[] slotBytes = new long[batchBlocks.Length];
                    bool[] completed = new bool[batchBlocks.Length];
                    CancellationTokenSource batchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    CancellationToken batchToken = batchCts.Token;
                    SemaphoreSlim slotReady = new(0);
                    object budgetGate = new();
                    long byteCap = filter.MaxResponseBytes;
                    long outstandingBytes = 0;
                    int blockedWorkers = 0;
                    CancellationTokenRegistration cancelPulse = batchToken.Register(static g =>
                    {
                        lock (g!) Monitor.PulseAll(g);
                    }, budgetGate);
                    int nextSlot = -1;
                    int workerCount = Math.Min(maxWorkers, batchBlocks.Length);
                    LastParallelWorkerCount = workerCount;
                    int activeWorkers = workerCount;
                    ExceptionDispatchInfo? workerError = null;
                    Task[] workers = new Task[workerCount];
                    for (int w = 0; w < workerCount; w++)
                    {
                        workers[w] = Task.Run(() =>
                        {
                            try
                            {
                                while (!batchToken.IsCancellationRequested)
                                {
                                    if (byteCap > 0)
                                    {
                                        lock (budgetGate)
                                        {
                                            while (!batchToken.IsCancellationRequested && outstandingBytes >= byteCap)
                                            {
                                                blockedWorkers++;
                                                OnBudgetGateWait?.Invoke(blockedWorkers);
                                                try
                                                {
                                                    Monitor.Wait(budgetGate);
                                                }
                                                finally
                                                {
                                                    blockedWorkers--;
                                                }
                                            }
                                        }
                                        if (batchToken.IsCancellationRequested) break;
                                    }

                                    int idx = Interlocked.Increment(ref nextSlot);
                                    if (idx >= batchBlocks.Length) break;
                                    BlockFramesResult res = ReadBlockFrames(batchBlocks[idx], descending, filter, compiled, batchToken);
                                    long bytes = EstimateFramesBytes(res.Frames);
                                    slotBytes[idx] = bytes;
                                    if (byteCap > 0 && bytes > 0)
                                    {
                                        lock (budgetGate)
                                        {
                                            outstandingBytes += bytes;
                                        }
                                    }
                                    results[idx] = res;
                                    Volatile.Write(ref completed[idx], true);
                                    slotReady.Release();
                                }
                            }
                            catch (OperationCanceledException) when (batchToken.IsCancellationRequested)
                            {
                            }
                            catch (Exception ex)
                            {
                                Interlocked.CompareExchange(ref workerError, ExceptionDispatchInfo.Capture(ex), null);
                                batchCts.Cancel();
                                lock (budgetGate) Monitor.PulseAll(budgetGate);
                            }
                            finally
                            {
                                if (Interlocked.Decrement(ref activeWorkers) == 0)
                                {
                                    slotReady.Release();
                                }
                            }
                        }, CancellationToken.None);
                    }

                    try
                    {
                        for (int i = 0; i < batchBlocks.Length; i++)
                        {
                            if (HasSkippedPrefix(batchBlocks[i], out ulong skippedEnd) && blockFinder.FindHeader(skippedEnd) is { } skippedHdr)
                            {
                                yield return (skippedHdr, []);
                            }

                            // Deliver completed slots immediately in traversal order without waiting for later speculative reads.
                            while (!Volatile.Read(ref completed[i]))
                            {
                                if (Volatile.Read(ref activeWorkers) == 0) break;
                                slotReady.Wait(cancellationToken);
                            }

                            if (!Volatile.Read(ref completed[i]))
                            {
                                workerError?.Throw();
                                cancellationToken.ThrowIfCancellationRequested();
                                break;
                            }

                            BlockFramesResult result = results[i];
                            results[i] = default;
                            long consumed = slotBytes[i];
                            slotBytes[i] = 0;
                            if (byteCap > 0 && consumed > 0)
                            {
                                lock (budgetGate)
                                {
                                    outstandingBytes -= consumed;
                                    if (outstandingBytes < byteCap) Monitor.PulseAll(budgetGate);
                                }
                            }
                            if (result.BudgetExceeded is { } budget) throw new QueryBudgetExceededException(batchBlocks[i], budget.Message, budget);
                            if (result.Error is not null) throw new ResourceNotFoundException(result.Error);
                            yield return (result.Header!, result.Frames!);
                            nextExpected = descending ? (batchBlocks[i] > 0 ? batchBlocks[i] - 1 : 0) : batchBlocks[i] + 1;
                        }
                    }
                    finally
                    {
                        batchCts.Cancel();
                        lock (budgetGate) Monitor.PulseAll(budgetGate);
                        Task allDone = Task.WhenAll(workers);
                        if (allDone.IsCompleted)
                        {
                            cancelPulse.Dispose();
                            slotReady.Dispose();
                            batchCts.Dispose();
                        }
                        else
                        {
                            pendingWorkers = allDone;
                            _ = allDone.ContinueWith(
                                static (_, state) =>
                                {
                                    (CancellationTokenRegistration reg, SemaphoreSlim sem, CancellationTokenSource cts) = ((CancellationTokenRegistration, SemaphoreSlim, CancellationTokenSource))state!;
                                    reg.Dispose();
                                    sem.Dispose();
                                    cts.Dispose();
                                },
                                (cancelPulse, slotReady, batchCts),
                                TaskScheduler.Default);
                        }
                    }
                }

                windowSize = windowSize == 1 ? InitialParallelWindow : Math.Min(windowSize * 2, MaxParallelWindow);
            }
        }
        finally
        {
            if (canParallel)
            {
                if (pendingWorkers is { IsCompleted: false } pending)
                {
                    _ = pending.ContinueWith(static _ => Volatile.Write(ref _parallelLock, 0), TaskScheduler.Default);
                }
                else
                {
                    Volatile.Write(ref _parallelLock, 0);
                }
            }
        }
    }

    private static IReadOnlyList<Address> SelectCandidateAddresses(QueryTraceFilter filter)
    {
        if (filter.From is { Count: > 0 } from && filter.To is { Count: > 0 } to)
            return from.Count <= to.Count ? [.. from] : [.. to];
        if (filter.From is { Count: > 0 } f) return [.. f];
        if (filter.To is { Count: > 0 } t) return [.. t];
        return [];
    }

    private BlockFramesResult ReadBlockFrames(ulong number, bool descending, QueryTraceFilter filter, CompiledFilter compiled, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BlockHeader? header = blockFinder.FindHeader(number);
        if (header is null)
        {
            InvalidateCachedBlock(number);
            return new(null, null, $"header {number} is not available", null);
        }
        if (header.TxRoot == Keccak.EmptyTreeHash) return new(header, [], null, null);

        Block? block = blockFinder.FindBlock(header.Hash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number);
        if (block is null)
        {
            InvalidateCachedBlock(number);
            return new(null, null, $"block {number} is not available", null);
        }
        List<ParityLikeTxTrace>? traces;
        Span<byte> data = traceStore.GetSpan(header.Hash!);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (data.Length <= 1)
            {
                InvalidateCachedBlock(number);
                return new(null, null, $"traces of block {number} are not stored", null);
            }

            if (traceSerializer is ParityLikeTraceSerializer && data[0] == 0x1f && data[1] == 0x8b)
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Max(data.Length * 4, 4096));
                try
                {
                    int total = InflateGzip(data, ref rented, cancellationToken);
                    ReadOnlySpan<byte> json = rented.AsSpan(0, total);
                    List<QueryFrame>? frames = ScanBlockJson(block, json, descending, filter, compiled, _maxDepth, out bool expand);
                    if (!expand)
                    {
                        if (frames is null)
                        {
                            InvalidateCachedBlock(number);
                            return new(null, null, $"Incomplete traces for block {number}", null);
                        }
                        return new(header, frames, null, null);
                    }
                    traces = TypeInfoJsonSerializer.Deserialize<List<ParityLikeTxTrace>>(json, _traceJsonOptions);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
            else
            {
                traces = traceSerializer.Deserialize(data);
            }
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or FormatException)
        {
            InvalidateCachedBlock(number);
            return new(null, null, $"Invalid traces for block {number}", null);
        }
        finally
        {
            traceStore.DangerousReleaseMemory(data);
        }

        List<ParityLikeTxTrace>? complete;
        try
        {
            complete = traces is null ? null : Complete(block, traces, cancellationToken);
        }
        catch (TraceDataLimitExceededException e)
        {
            return new(null, null, null, e);
        }

        if (complete is null)
        {
            InvalidateCachedBlock(number);
            return new(null, null, $"Incomplete traces for block {number}", null);
        }
        List<QueryFrame> fallback = [];
        QueryFrame.CollectFromTraces(header, complete, descending, filter, fallback);
        return new(header, fallback, null, null);
    }

    private static unsafe int InflateGzip(Span<byte> compressed, ref byte[] buffer, CancellationToken cancellationToken)
    {
        // Keep the store span pinned until both streams have been disposed.
        fixed (byte* ptr = compressed)
        {
            using UnmanagedMemoryStream input = new(ptr, compressed.Length);
            using GZipStream gzip = new(input, CompressionMode.Decompress);
            int total = 0;
            for (; ; )
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (total == buffer.Length)
                {
                    byte[] bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    Buffer.BlockCopy(buffer, 0, bigger, 0, total);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }

                int read = gzip.Read(buffer, total, buffer.Length - total);
                if (read == 0) return total;
                total += read;
            }
        }
    }

    private static long EstimateFramesBytes(List<QueryFrame>? frames)
    {
        if (frames is null || frames.Count == 0) return 0;
        long total = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            QueryFrame frame = frames[i];
            total += 256L + frame.Input.Length + frame.Output.Length + (frame.Error?.Length ?? 0) + 6L * frame.TraceAddress.Length;
        }
        return total;
    }

    private static List<QueryFrame>? ScanBlockJson(Block block, ReadOnlySpan<byte> json, bool descending, QueryTraceFilter filter, CompiledFilter compiled, int maxDepth, out bool expand)
    {
        expand = false;
        if (json.Length < 2) return null;

        // Compact JSON from ParityLikeTraceSerializer starts with "[{", enabling SIMD address pre-filtering.
        bool compact = json[0] == (byte)'[' && json[1] == (byte)'{' && json[..Math.Min(json.Length, 64)].IndexOf((byte)'\n') < 0;
        string blockHash = block.Hash!.ToString();
        string blockNumber = block.Number.ToHexString(true);
        int next = 0;
        List<QueryFrame?> raw = [];

        Utf8JsonReader reader = new(json, new JsonReaderOptions { MaxDepth = maxDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) return null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) return null;

            bool match = true;
            if (compact && (compiled.FromPatterns is not null || compiled.ToPatterns is not null))
            {
                int objStart = (int)reader.TokenStartIndex;
                Utf8JsonReader peek = reader;
                peek.Skip();
                ReadOnlySpan<byte> txSpan = json[objStart..(int)peek.BytesConsumed];
                match = (compiled.FromPatterns is null || ContainsAny(txSpan, compiled.FromPatterns))
                    && (compiled.ToPatterns is null || ContainsAny(txSpan, compiled.ToPatterns));
            }

            int txStart = raw.Count;
            int txPos = -1;
            bool complete = false, hasAction = false, hasHash = false, validBlock = false, validNumber = false;
            List<int>? rolledBackFrames = null;
            List<(int StartSlot, int EndSlot, int FrameIndex)>? deferredRootFrameSlots = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                ReadOnlySpan<byte> prop = reader.ValueSpan;
                reader.Read();

                if (prop.SequenceEqual("blockHash"u8))
                    validBlock = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(blockHash);
                else if (prop.SequenceEqual("blockNumber"u8))
                    validNumber = reader.TokenType == JsonTokenType.Number && reader.GetUInt64() == block.Number;
                else if (prop.SequenceEqual("precompiles"u8))
                {
                    if (reader.TokenType != JsonTokenType.StartArray || !reader.Read()) return null;
                    if (reader.TokenType != JsonTokenType.EndArray)
                    {
                        expand = true;
                        return null;
                    }
                    complete = true;
                }
                else if (prop.SequenceEqual("rolledBackFrames"u8))
                {
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        rolledBackFrames ??= [];
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType == JsonTokenType.Number) rolledBackFrames.Add(reader.GetInt32());
                            else reader.Skip();
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (prop.SequenceEqual("transactionPosition"u8))
                {
                    if (reader.TokenType == JsonTokenType.Number) txPos = reader.GetInt32();
                    else if (reader.TokenType == JsonTokenType.String) txPos = NumericConverterHelper.Parse<int>(reader.ValueSpan);
                    else reader.Skip();
                }
                else if (prop.SequenceEqual("transactionHash"u8))
                {
                    hasHash = reader.TokenType == JsonTokenType.String;
                    if (hasHash && (next >= block.Transactions.Length || !reader.ValueTextEquals(block.Transactions[next].Hash!.ToString())))
                        return null;
                }
                else if (prop.SequenceEqual("action"u8))
                {
                    hasAction = reader.TokenType == JsonTokenType.StartObject;
                    if (hasAction && match)
                    {
                        if (rolledBackFrames is null) deferredRootFrameSlots = [];
                        ReadAction(ref reader, json, blockHash, blockNumber, isRoot: true, rolledBackFrames, deferredRootFrameSlots, parentReverted: false, filter, compiled, raw);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    reader.Skip();
                }
            }

            if (!hasHash && txPos < 0)
            {
                if (raw.Count > txStart) raw.RemoveRange(txStart, raw.Count - txStart);
                continue;
            }
            if (!hasHash || !hasAction || !validBlock || !validNumber || txPos != next) return null;
            if (!complete)
            {
                expand = true;
                return null;
            }
            if (rolledBackFrames is { Count: > 0 } && deferredRootFrameSlots is { Count: > 0 })
            {
                foreach ((int startSlot, int endSlot, int frameIndex) in deferredRootFrameSlots)
                {
                    if (!QueryFrame.IsFrameRolledBack(rolledBackFrames, frameIndex)) continue;
                    for (int k = startSlot; k < endSlot; k++)
                    {
                        if (raw[k] is not { } frame) continue;
                        if (!filter.IncludeReverted) raw[k] = null;
                        else frame.Reverted = true;
                    }
                }
            }
            next++;
            if (raw.Count > txStart)
            {
                string? txHash = compiled.NeedTxHash ? block.Transactions[txPos].Hash!.ToString() : null;
                string txIndexHex = compiled.NeedTxIndex ? ((ulong)txPos).ToHexString(true) : "0x0";
                for (int i = txStart; i < raw.Count; i++)
                {
                    if (raw[i] is { } frame)
                    {
                        frame.TxPosition = txPos;
                        frame.TransactionIndex = txIndexHex;
                        frame.TransactionHash = txHash;
                    }
                }
            }
        }

        if (next != block.Transactions.Length || reader.Read()) return null;
        List<QueryFrame> found = [];
        for (int i = 0; i < raw.Count; i++)
        {
            if (raw[i] is { } frame) found.Add(frame);
        }

        if (descending) found.Reverse();
        return found;
    }

    private readonly record struct Slice(int Start, int Length)
    {
        public bool IsEmpty => Length <= 0;
        public ReadOnlySpan<byte> Span(ReadOnlySpan<byte> src) => Length <= 0 ? [] : src.Slice(Start, Length);
    }

    private static Slice ReadStringSlice(ref Utf8JsonReader reader, bool capture = true)
    {
        if (reader.TokenType == JsonTokenType.String)
            return capture ? new Slice((int)reader.TokenStartIndex + 1, reader.ValueSpan.Length) : default;
        reader.Skip();
        return default;
    }

    private static void ReadAction(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> json,
        string blockHash,
        string blockNumber,
        bool isRoot,
        List<int>? rolledBackFrames,
        List<(int StartSlot, int EndSlot, int FrameIndex)>? deferredRootFrameSlots,
        bool parentReverted,
        QueryTraceFilter filter,
        CompiledFilter compiled,
        List<QueryFrame?> found)
    {
        int slot = found.Count;
        found.Add(null);

        Slice typeSlice = default;
        Slice callTypeSlice = default;
        Slice creationMethodSlice = default;
        Slice fromSlice = default;
        Slice toSlice = default;
        Slice valueSlice = default;
        Slice gasSlice = default;
        Slice inputSlice = default;
        Slice traceAddrRaw = default;
        Slice resAddressSlice = default;
        Slice resOutputSlice = default;
        Slice resCodeSlice = default;
        Slice resGasUsedSlice = default;
        Slice actionExecGasUsedSlice = default;
        bool codeDepositSkipped = false;
        bool includeInTrace = true;
        string? error = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            ReadOnlySpan<byte> prop = reader.ValueSpan;
            reader.Read();

            if (prop.SequenceEqual("type"u8)) typeSlice = ReadStringSlice(ref reader);
            else if (prop.SequenceEqual("callType"u8)) callTypeSlice = ReadStringSlice(ref reader);
            else if (prop.SequenceEqual("creationMethod"u8)) creationMethodSlice = ReadStringSlice(ref reader);
            else if (prop.SequenceEqual("from"u8)) fromSlice = ReadStringSlice(ref reader);
            else if (prop.SequenceEqual("to"u8)) toSlice = ReadStringSlice(ref reader);
            else if (prop.SequenceEqual("value"u8)) valueSlice = ReadStringSlice(ref reader);
            else if (prop.SequenceEqual("gas"u8)) gasSlice = ReadStringSlice(ref reader);
            else if (prop.SequenceEqual("input"u8)) inputSlice = ReadStringSlice(ref reader, compiled.NeedInput || compiled.SelectorHexes is not null);
            else if (prop.SequenceEqual("executionGasUsed"u8)) actionExecGasUsedSlice = ReadStringSlice(ref reader);
            else if (prop.SequenceEqual("codeDepositSkipped"u8))
            {
                if (reader.TokenType is JsonTokenType.True or JsonTokenType.False) codeDepositSkipped = reader.GetBoolean();
                else reader.Skip();
            }
            else if (prop.SequenceEqual("includeInTrace"u8))
            {
                if (reader.TokenType is JsonTokenType.True or JsonTokenType.False) includeInTrace = reader.GetBoolean();
                else reader.Skip();
            }
            else if (prop.SequenceEqual("traceAddress"u8))
            {
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    int start = (int)reader.TokenStartIndex;
                    reader.Skip();
                    if (compiled.NeedTraceAddress) traceAddrRaw = new Slice(start, (int)reader.BytesConsumed - start);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (prop.SequenceEqual("result"u8))
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName) continue;
                        ReadOnlySpan<byte> rprop = reader.ValueSpan;
                        reader.Read();
                        if (rprop.SequenceEqual("address"u8)) resAddressSlice = ReadStringSlice(ref reader);
                        else if (rprop.SequenceEqual("gasUsed"u8)) resGasUsedSlice = ReadStringSlice(ref reader);
                        else if (rprop.SequenceEqual("output"u8)) resOutputSlice = ReadStringSlice(ref reader, compiled.NeedOutput);
                        else if (rprop.SequenceEqual("code"u8)) resCodeSlice = ReadStringSlice(ref reader, compiled.NeedOutput);
                        else reader.Skip();
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (prop.SequenceEqual("subtraces"u8))
            {
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    int childIndex = 0;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.StartObject)
                        {
                            int childStart = found.Count;
                            bool childParentReverted = parentReverted
                                || (error is not null && !(isRoot && ParityLikeTxTracer.IsFrameTxAggregateRootError(error)))
                                || (isRoot && QueryFrame.IsFrameRolledBack(rolledBackFrames, childIndex));
                            ReadAction(ref reader, json, blockHash, blockNumber, isRoot: false, rolledBackFrames: null, deferredRootFrameSlots: null, childParentReverted, filter, compiled, found);
                            if (isRoot && deferredRootFrameSlots is not null && found.Count > childStart)
                                deferredRootFrameSlots.Add((childStart, found.Count, childIndex));
                            childIndex++;
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (prop.SequenceEqual("error"u8))
            {
                if (reader.TokenType == JsonTokenType.String) error = reader.GetString();
                else reader.Skip();
            }
            else
            {
                reader.Skip();
            }
        }

        // ParityTraceAction serializes "error" after "subtraces": propagate revert to descendants now,
        // except for an EIP-8141/EIP-7906 synthetic root's aggregate status, which does not roll back independent frames.
        bool reverted = parentReverted || error is not null;
        bool isAggregateFrameFailed = isRoot && ParityLikeTxTracer.IsFrameTxAggregateRootError(error);
        if (error is not null && !parentReverted && !isAggregateFrameFailed && found.Count > slot + 1)
        {
            if (!filter.IncludeReverted)
            {
                found.RemoveRange(slot + 1, found.Count - (slot + 1));
            }
            else
            {
                for (int k = slot + 1; k < found.Count; k++)
                {
                    if (found[k] is { } child) child.Reverted = true;
                }
            }
        }

        ReadOnlySpan<byte> typeSpan = typeSlice.Span(json);
        ReadOnlySpan<byte> callTypeSpan = callTypeSlice.Span(json);
        bool isCreate = typeSpan.SequenceEqual("create"u8) || (typeSpan.IsEmpty && callTypeSpan.SequenceEqual("init"u8));
        string? frameType = ResolveFrameType(typeSpan, callTypeSpan, creationMethodSlice.Span(json));
        Slice effectiveTo = isCreate ? resAddressSlice : toSlice;

        if (frameType is not null && includeInTrace && (filter.IncludeReverted || !reverted)
            && (!filter.TransfersOnly || (!IsZeroQuantity(valueSlice.Span(json)) && frameType is not ("DELEGATECALL" or "CALLCODE")))
            && (compiled.FromValues is null || MatchesAddress(fromSlice.Span(json), compiled.FromValues))
            && (compiled.ToValues is null || MatchesAddress(effectiveTo.Span(json), compiled.ToValues))
            && (compiled.SelectorHexes is null || MatchesSelectorHex(inputSlice.Span(json), compiled.SelectorHexes)))
        {
            Slice effectiveOutput = codeDepositSkipped ? default : (resCodeSlice.IsEmpty ? resOutputSlice : resCodeSlice);
            Slice effectiveGasUsed = !resGasUsedSlice.IsEmpty
                ? resGasUsedSlice
                : !actionExecGasUsedSlice.IsEmpty
                    ? actionExecGasUsedSlice
                    : QueryFrame.ConsumesAllGas(error) ? gasSlice : default;
            found[slot] = new QueryFrame
            {
                Type = frameType,
                From = compiled.NeedFrom && !fromSlice.IsEmpty ? Encoding.UTF8.GetString(fromSlice.Span(json)) : null,
                To = compiled.NeedTo && !effectiveTo.IsEmpty ? Encoding.UTF8.GetString(effectiveTo.Span(json)) : null,
                Value = compiled.NeedValue ? QuantityOrZero(valueSlice.Span(json)) : "0x0",
                Gas = compiled.NeedGas ? QuantityOrZero(gasSlice.Span(json)) : "0x0",
                GasUsed = compiled.NeedGasUsed ? QuantityOrZero(effectiveGasUsed.Span(json)) : "0x0",
                Input = compiled.NeedInput ? HexOrEmpty(inputSlice.Span(json)) : "0x",
                Output = compiled.NeedOutput ? HexOrEmpty(effectiveOutput.Span(json)) : "0x",
                Error = compiled.NeedError ? error : null,
                Reverted = reverted,
                BlockHash = blockHash,
                BlockNumber = blockNumber,
                TraceAddress = compiled.NeedTraceAddress && !traceAddrRaw.IsEmpty ? ParseIntArray(traceAddrRaw.Span(json)) : [],
            };
        }
        else if (found.Count == slot + 1)
        {
            found.RemoveAt(slot);
        }
    }

    private static string? ResolveFrameType(ReadOnlySpan<byte> type, ReadOnlySpan<byte> callType, ReadOnlySpan<byte> creationMethod)
    {
        if (type.SequenceEqual("call"u8))
        {
            if (callType.IsEmpty) return null;
            if (callType.SequenceEqual("call"u8)) return "CALL";
            if (callType.SequenceEqual("delegatecall"u8)) return "DELEGATECALL";
            if (callType.SequenceEqual("staticcall"u8)) return "STATICCALL";
            if (callType.SequenceEqual("callcode"u8)) return "CALLCODE";
            return Encoding.UTF8.GetString(callType).ToUpperInvariant();
        }

        if (type.SequenceEqual("create"u8))
        {
            if (creationMethod.IsEmpty || creationMethod.SequenceEqual("create"u8)) return "CREATE";
            if (creationMethod.SequenceEqual("create2"u8)) return "CREATE2";
            return Encoding.UTF8.GetString(creationMethod).ToUpperInvariant();
        }

        if (type.SequenceEqual("suicide"u8)) return "SELFDESTRUCT";
        if (type.IsEmpty)
        {
            if (callType.SequenceEqual("init"u8)) return "CREATE";
            if (callType.SequenceEqual("call"u8)) return "CALL";
        }
        return null;
    }

    private static bool IsZeroQuantity(ReadOnlySpan<byte> s) => s.IsEmpty || s.SequenceEqual("0x0"u8);

    private static string QuantityOrZero(ReadOnlySpan<byte> s) => s.IsEmpty ? "0x0" : Encoding.UTF8.GetString(s);

    private static string HexOrEmpty(ReadOnlySpan<byte> s) => s.IsEmpty ? "0x" : Encoding.UTF8.GetString(s);

    private static int[] ParseIntArray(ReadOnlySpan<byte> raw)
    {
        Utf8JsonReader r = new(raw);
        if (!r.Read() || r.TokenType != JsonTokenType.StartArray) return [];
        List<int> list = [];
        while (r.Read() && r.TokenType != JsonTokenType.EndArray)
        {
            if (r.TokenType == JsonTokenType.Number) list.Add(r.GetInt32());
        }

        return list.Count == 0 ? [] : [.. list];
    }

    private static bool ContainsAny(ReadOnlySpan<byte> haystack, byte[][] needles)
    {
        for (int i = 0; i < needles.Length; i++)
        {
            if (haystack.IndexOf(needles[i]) >= 0) return true;
        }

        return false;
    }

    private static bool MatchesAddress(ReadOnlySpan<byte> value, byte[][] expected)
    {
        if (value.Length != 42) return false;
        for (int i = 0; i < expected.Length; i++)
        {
            if (value.SequenceEqual(expected[i])) return true;
        }

        return false;
    }

    private static bool MatchesSelectorHex(ReadOnlySpan<byte> input, byte[][] selectors)
    {
        if (input.Length < 10) return false;
        ReadOnlySpan<byte> head = input.Slice(2, 8);
        for (int i = 0; i < selectors.Length; i++)
        {
            if (head.SequenceEqual(selectors[i])) return true;
        }

        return false;
    }

    private sealed class CompiledFilter
    {
        public byte[][]? FromValues { get; }
        public byte[][]? ToValues { get; }
        public byte[][]? FromPatterns { get; }
        public byte[][]? ToPatterns { get; }
        public byte[][]? SelectorHexes { get; }

        public bool NeedFrom { get; }
        public bool NeedTo { get; }
        public bool NeedValue { get; }
        public bool NeedGas { get; }
        public bool NeedGasUsed { get; }
        public bool NeedInput { get; }
        public bool NeedOutput { get; }
        public bool NeedError { get; }
        public bool NeedTxHash { get; }
        public bool NeedTxIndex { get; }
        public bool NeedTraceAddress { get; }

        public CompiledFilter(QueryTraceFilter filter)
        {
            if (filter.From is { Count: > 0 } from)
            {
                FromValues = new byte[from.Count][];
                FromPatterns = new byte[from.Count][];
                int i = 0;
                foreach (Address addr in from)
                {
                    string hex = addr.ToString(withZeroX: true, withEip55Checksum: false);
                    FromValues[i] = Encoding.UTF8.GetBytes(hex);
                    FromPatterns[i] = Encoding.UTF8.GetBytes($"\"from\":\"{hex}\"");
                    i++;
                }
            }

            if (filter.To is { Count: > 0 } to)
            {
                ToValues = new byte[to.Count][];
                ToPatterns = new byte[to.Count * 2][];
                int i = 0;
                foreach (Address addr in to)
                {
                    string hex = addr.ToString(withZeroX: true, withEip55Checksum: false);
                    ToValues[i] = Encoding.UTF8.GetBytes(hex);
                    ToPatterns[i * 2] = Encoding.UTF8.GetBytes($"\"to\":\"{hex}\"");
                    ToPatterns[i * 2 + 1] = Encoding.UTF8.GetBytes($"\"address\":\"{hex}\"");
                    i++;
                }
            }

            if (filter.Selectors is { Length: > 0 } selectors)
            {
                SelectorHexes = new byte[selectors.Length][];
                for (int i = 0; i < selectors.Length; i++)
                    SelectorHexes[i] = Encoding.UTF8.GetBytes(selectors[i].ToHexString(withZeroX: false));
            }

            HashSet<string>? fields = filter.SelectedFields;
            NeedFrom = fields is null || fields.Contains("from");
            NeedTo = fields is null || fields.Contains("to");
            NeedValue = fields is null || fields.Contains("value");
            NeedGas = fields is null || fields.Contains("gas");
            NeedGasUsed = fields is null || fields.Contains("gasUsed");
            NeedInput = fields is null || fields.Contains("input");
            NeedOutput = fields is null || fields.Contains("output");
            NeedError = fields is null || fields.Contains("error");
            NeedTxHash = fields is null || fields.Contains("transactionHash");
            NeedTxIndex = fields is null || fields.Contains("transactionIndex");
            NeedTraceAddress = fields is null || fields.Contains("traceAddress");
        }
    }

    private TraceAddressIndex.Checkpoint? CheckCoverage(ulong low, ulong high, CancellationToken cancellationToken, bool requireCompleteFrames = true)
    {
        if (low > high) return null;
        // Address-index checkpoints speed up candidate lookup, but do not certify body retention or legacy replay prerequisites.
        TraceAddressIndex.Checkpoint? coverage = addressIndex?.TryGetCanonicalCoverage(false, low, high, cancellationToken)?.Coverage;

        long canonicalVersion = blockFinder.CanonicalChainVersion;
        EthCapabilities? caps = capabilitiesProvider?.GetCapabilities();
        ulong currentHead = blockFinder.Head?.Number ?? 0;
        bool hasFiniteRetention = traceStoreConfig?.BlocksToKeep is > 0;
        ulong traceRetentionFloor = traceStoreConfig?.BlocksToKeep is > 0 and var keep
            && currentHead >= keep
            ? currentHead - keep + 1
            : 0;
        if (hasFiniteRetention)
        {
            ulong prunerWatermark = ReadPrunerCheckpoint();
            if (prunerWatermark > traceRetentionFloor) traceRetentionFloor = prunerWatermark;
        }
        ulong bodyRetentionFloor = blockFinder.LowestServedBlock > 1 ? blockFinder.LowestServedBlock : 0;
        if (caps is not null)
        {
            if (caps.Blocks.Disabled) bodyRetentionFloor = ulong.MaxValue;
            else if (caps.Blocks.OldestBlock is { } oldestBlock) bodyRetentionFloor = Math.Max(bodyRetentionFloor, oldestBlock);
        }
        ulong retentionFloor = Math.Max(traceRetentionFloor, bodyRetentionFloor);
        bool canTrustCachedReplay = caps is not null && !caps.State.Disabled && caps.State.OldestBlock is not null && _replay.Value is not null;
        ulong stateFloor = canTrustCachedReplay ? caps!.State.OldestBlock!.Value : ulong.MaxValue;

        List<(ulong Start, ulong End)> gaps = ComputeUncoveredGaps(low, high, canonicalVersion, currentHead, hasFiniteRetention, retentionFloor, canTrustCachedReplay, stateFloor, requireCompleteFrames, cancellationToken);
        foreach ((ulong gapStart, ulong gapEnd) in gaps)
        {
            ulong runFrom = 0;
            ulong runTo = 0;
            Hash256? runFromHash = null;
            Hash256? runToHash = null;
            CertificationLevel runLevel = CertificationLevel.CompleteFrames;
            bool hasRun = false;

            void FlushRun()
            {
                if (!hasRun) return;
                RecordCertifiedRange(canonicalVersion, new CertifiedRange(runFrom, runTo, runFromHash!, runToHash!, runLevel));
                hasRun = false;
            }

            try
            {
                for (ulong number = gapStart; ; number++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool indexedValidated = coverage is not null && number >= (ulong)coverage.From && number <= (ulong)coverage.To;
                    CertifyBlockAvailable(number, indexedValidated, requireCompleteFrames, cancellationToken, out Hash256 blockHash, out CertificationLevel level);
                    if (canonicalVersion >= 0 && number >= retentionFloor)
                    {
                        if (hasRun && runTo + 1 == number && runLevel == level)
                        {
                            runTo = number;
                            runToHash = blockHash;
                        }
                        else
                        {
                            FlushRun();
                            runFrom = number;
                            runTo = number;
                            runFromHash = blockHash;
                            runToHash = blockHash;
                            runLevel = level;
                            hasRun = true;
                        }
                    }
                    else
                    {
                        FlushRun();
                    }

                    if (number == gapEnd) break;
                }
            }
            finally
            {
                FlushRun();
            }
        }

        return coverage;
    }

    private ulong ReadPrunerCheckpoint()
    {
        Span<byte> checkpoint = traceStore.GetSpan(TraceStorePruner.CheckpointKey);
        try
        {
            return checkpoint.Length == sizeof(ulong) ? BinaryPrimitives.ReadUInt64BigEndian(checkpoint) : 0;
        }
        finally
        {
            traceStore.DangerousReleaseMemory(checkpoint);
        }
    }

    private void RevalidateCacheOnCanonicalChange(long canonicalVersion, ulong currentHead, bool hasFiniteRetention)
    {
        List<CertifiedRange> snapshot;
        lock (_coverageLock)
        {
            if (canonicalVersion < 0) return;
            bool headRewound = hasFiniteRetention && (currentHead < _highestHeadNumber || (canonicalVersion != _cachedCanonicalVersion && currentHead <= _highestHeadNumber));
            if (currentHead > _highestHeadNumber) _highestHeadNumber = currentHead;
            if (headRewound)
            {
                _certifiedRanges.Clear();
                _cachedCanonicalVersion = canonicalVersion;
                _highestHeadNumber = currentHead;
                return;
            }
            if (_cachedCanonicalVersion >= canonicalVersion) return;
            if (_certifiedRanges.Count == 0)
            {
                _cachedCanonicalVersion = canonicalVersion;
                return;
            }
            snapshot = [.. _certifiedRanges];
        }

        // A reorg replaces a suffix of the canonical chain: find the highest cached range whose endpoint hashes still match.
        // Every lower range is cryptographically anchored beneath it and survives intact.
        ulong validThrough = 0;
        bool hasValid = false;
        for (int i = snapshot.Count - 1; i >= 0; i--)
        {
            CertifiedRange r = snapshot[i];
            if (blockFinder.FindHeader(r.To)?.Hash == r.ToHash && blockFinder.FindHeader(r.From)?.Hash == r.FromHash)
            {
                validThrough = r.To;
                hasValid = true;
                break;
            }
        }

        lock (_coverageLock)
        {
            if (_cachedCanonicalVersion >= canonicalVersion) return;
            if (!hasValid)
            {
                _certifiedRanges.Clear();
            }
            else
            {
                int cut = LowerBoundByTo(validThrough + 1);
                if (cut < _certifiedRanges.Count) _certifiedRanges.RemoveRange(cut, _certifiedRanges.Count - cut);
            }
            _cachedCanonicalVersion = canonicalVersion;
        }
    }

    private List<(ulong Start, ulong End)> ComputeUncoveredGaps(
        ulong low,
        ulong high,
        long canonicalVersion,
        ulong currentHead,
        bool hasFiniteRetention,
        ulong retentionFloor,
        bool canTrustCachedReplay,
        ulong stateFloor,
        bool requireCompleteFrames,
        CancellationToken cancellationToken)
    {
        RevalidateCacheOnCanonicalChange(canonicalVersion, currentHead, hasFiniteRetention);

        List<CertifiedRange> candidates = [];
        lock (_coverageLock)
        {
            if (canonicalVersion < 0 || _cachedCanonicalVersion > canonicalVersion)
            {
                return [(low, high)];
            }

            if (canonicalVersion != _cachedCanonicalVersion)
            {
                return [(low, high)];
            }

            int start = LowerBoundByTo(low);
            for (int i = start; i < _certifiedRanges.Count; i++)
            {
                CertifiedRange range = _certifiedRanges[i];
                if (range.From > high) break;
                if (range.To < retentionFloor) continue;
                if (requireCompleteFrames && range.Level == CertificationLevel.RootOutcomesOnly) continue;
                candidates.Add(range);
            }
        }

        if (candidates.Count == 0) return [(low, high)];

        List<(ulong Start, ulong End)> gaps = [];
        ulong cursor = low;
        bool done = false;
        foreach (CertifiedRange range in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ulong effFrom = Math.Max(range.From, retentionFloor);
            if (effFrom > range.To) continue;

            if (requireCompleteFrames && range.Level == CertificationLevel.LegacyReplay)
            {
                ulong firstNeeded = Math.Max(effFrom, cursor);
                if (firstNeeded > range.To) continue;
                if (!canTrustCachedReplay || stateFloor >= firstNeeded)
                {
                    BlockHeader? firstHeader = blockFinder.FindHeader(firstNeeded);
                    if (firstHeader is not null && CanReplay(firstHeader, cancellationToken))
                    {
                        effFrom = firstNeeded;
                    }
                    else if (canTrustCachedReplay && stateFloor < range.To)
                    {
                        effFrom = Math.Max(effFrom, stateFloor + 1);
                    }
                    else
                    {
                        continue;
                    }
                }
            }

            if (effFrom > range.To) continue;

            Hash256? expectedFromHash = effFrom == range.From ? range.FromHash : blockFinder.FindHeader(effFrom)?.Hash;
            if (expectedFromHash is null
                || blockFinder.FindHeader(effFrom)?.Hash != expectedFromHash
                || blockFinder.FindHeader(range.To)?.Hash != range.ToHash)
            {
                InvalidateCachedRange(range.From, range.To);
                continue;
            }

            if (effFrom > cursor)
                gaps.Add((cursor, Math.Min(effFrom - 1, high)));

            if (range.To >= high)
            {
                done = true;
                break;
            }

            cursor = Math.Max(cursor, range.To + 1);
        }

        if (!done && cursor <= high)
            gaps.Add((cursor, high));

        return gaps;
    }

    internal int CertifiedRangeCount
    {
        get
        {
            lock (_coverageLock) return _certifiedRanges.Count;
        }
    }

    private int LowerBoundByTo(ulong target)
    {
        int lo = 0;
        int hi = _certifiedRanges.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_certifiedRanges[mid].To < target) lo = mid + 1;
            else hi = mid;
        }

        return lo;
    }

    private void RecordCertifiedRange(long canonicalVersion, CertifiedRange range)
    {
        if (canonicalVersion < 0 || blockFinder.CanonicalChainVersion != canonicalVersion) return;
        RevalidateCacheOnCanonicalChange(canonicalVersion, blockFinder.Head?.Number ?? 0, traceStoreConfig?.BlocksToKeep is > 0);

        lock (_coverageLock)
        {
            if (_cachedCanonicalVersion > canonicalVersion) return;

            if (_cachedCanonicalVersion != canonicalVersion)
            {
                _certifiedRanges.Clear();
                _cachedCanonicalVersion = canonicalVersion;
            }

            ulong searchFrom = range.From > 0 ? range.From - 1 : 0;
            ulong searchTo = range.To < ulong.MaxValue ? range.To + 1 : ulong.MaxValue;
            int first = LowerBoundByTo(searchFrom);
            int end = first;
            while (end < _certifiedRanges.Count && _certifiedRanges[end].From <= searchTo) end++;

            // Keep adjacent intervals with different certification levels separate so a pruned legacy
            // or root-only prefix never taints a complete suffix, and evict conflicting overlapping intervals.
            if (first < end)
            {
                CertifiedRange left = _certifiedRanges[first];
                if (left.To < range.From && left.Level != range.Level)
                    first++;
            }

            if (first < end)
            {
                CertifiedRange right = _certifiedRanges[end - 1];
                if (right.From > range.To && right.Level != range.Level)
                    end--;
            }

            ulong mergedFrom = range.From;
            Hash256 mergedFromHash = range.FromHash;
            ulong mergedTo = range.To;
            Hash256 mergedToHash = range.ToHash;
            CertificationLevel mergedLevel = range.Level;

            for (int i = first; i < end; i++)
            {
                CertifiedRange existing = _certifiedRanges[i];
                if (existing.Level != range.Level) continue;
                if (existing.From < mergedFrom)
                {
                    mergedFrom = existing.From;
                    mergedFromHash = existing.FromHash;
                }
                if (existing.To > mergedTo)
                {
                    mergedTo = existing.To;
                    mergedToHash = existing.ToHash;
                }
            }

            CertifiedRange merged = new(mergedFrom, mergedTo, mergedFromHash, mergedToHash, mergedLevel);
            if (end > first)
            {
                _certifiedRanges[first] = merged;
                if (end - first > 1) _certifiedRanges.RemoveRange(first + 1, end - first - 1);
            }
            else
            {
                if (_certifiedRanges.Count >= MaxCertifiedRanges)
                {
                    if (first > _certifiedRanges.Count / 2)
                    {
                        _certifiedRanges.RemoveAt(0);
                        first--;
                    }
                    else
                    {
                        _certifiedRanges.RemoveAt(_certifiedRanges.Count - 1);
                    }
                }

                _certifiedRanges.Insert(first, merged);
            }
        }
    }

    private void InvalidateCachedBlock(ulong number) => InvalidateCachedRange(number, number);

    private void InvalidateCachedRange(ulong from, ulong to)
    {
        lock (_coverageLock)
        {
            int start = LowerBoundByTo(from);
            int end = start;
            while (end < _certifiedRanges.Count && _certifiedRanges[end].From <= to) end++;
            if (end > start) _certifiedRanges.RemoveRange(start, end - start);
        }
    }

    private void CertifyBlockAvailable(ulong number, bool indexedValidated, bool requireCompleteFrames, CancellationToken cancellationToken, out Hash256 blockHash, out CertificationLevel level)
    {
        BlockHeader header = blockFinder.FindHeader(number) ?? throw new ResourceNotFoundException($"header {number} is not available");
        blockHash = header.Hash!;
        if (header.TxRoot == Keccak.EmptyTreeHash)
        {
            level = CertificationLevel.CompleteFrames;
            return;
        }

        Block? block = null;
        if (indexedValidated)
        {
            // TraceAddressIndex already validated transaction trace coverage for this block; avoid decoding the full RLP body.
            if (!blockFinder.HasBlock(number, blockHash))
                throw new ResourceNotFoundException($"block {number} is not available");
        }
        else
        {
            block = blockFinder.FindBlock(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number)
                ?? throw new ResourceNotFoundException($"block {number} is not available");
        }

        bool valid;
        bool isLegacy;
        Span<byte> data = traceStore.GetSpan(blockHash);
        try
        {
            if (data.Length <= 1) throw new ResourceNotFoundException($"traces of block {number} are not stored");

            if (traceSerializer is ParityLikeTraceSerializer && data[0] == 0x1f && data[1] == 0x8b)
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Max(data.Length * 4, 4096));
                try
                {
                    int total = InflateGzip(data, ref rented, cancellationToken);
                    ReadOnlySpan<byte> json = rented.AsSpan(0, total);
                    valid = block is not null
                        ? ValidateBlockJsonAvailability(block, json, _maxDepth, cancellationToken, out isLegacy)
                        : ValidateIndexedJsonLegacyCheck(json, _maxDepth, cancellationToken, out isLegacy);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
            else
            {
                List<ParityLikeTxTrace>? traces = traceSerializer.Deserialize(data);
                if (block is null)
                {
                    valid = traces is not null && traces.Count > 0;
                    isLegacy = valid && traces!.Exists(t => t.TransactionHash is not null && !t.HasCapturedPrecompiles());
                }
                else
                {
                    valid = traces is not null && OtsTraceReader.Validate(block, traces, cancellationToken) is null;
                    isLegacy = valid && traces!.Exists(t => t.TransactionHash is not null && !t.HasCapturedPrecompiles());
                }
            }
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or FormatException)
        {
            throw new ResourceNotFoundException($"Invalid traces for block {number}");
        }
        finally
        {
            traceStore.DangerousReleaseMemory(data);
        }

        if (!valid) throw new ResourceNotFoundException($"Incomplete traces for block {number}");
        if (!isLegacy)
        {
            level = CertificationLevel.CompleteFrames;
        }
        else if (!requireCompleteFrames)
        {
            level = CertificationLevel.RootOutcomesOnly;
        }
        else
        {
            if (!CanReplay(header, cancellationToken)) throw new ResourceNotFoundException($"Incomplete traces for block {number}");
            level = CertificationLevel.LegacyReplay;
        }
    }

    private static bool ValidateIndexedJsonLegacyCheck(ReadOnlySpan<byte> json, int maxDepth, CancellationToken cancellationToken, out bool isLegacy)
    {
        isLegacy = false;
        if (json.Length < 2) return false;
        Utf8JsonReader reader = new(json, new JsonReaderOptions { MaxDepth = maxDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) return false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.TokenType != JsonTokenType.StartObject) return false;
            bool hasTxHash = false, hasPrecompiles = false;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                ReadOnlySpan<byte> prop = reader.ValueSpan;
                reader.Read();
                if (prop.SequenceEqual("transactionHash"u8) && reader.TokenType == JsonTokenType.String)
                    hasTxHash = true;
                else if (prop.SequenceEqual("precompiles"u8) && reader.TokenType == JsonTokenType.StartArray)
                {
                    hasPrecompiles = true;
                    reader.Skip();
                }
                else
                {
                    reader.Skip();
                }
            }
            if (hasTxHash && !hasPrecompiles) isLegacy = true;
        }
        return !reader.Read();
    }

    private static bool ValidateBlockJsonAvailability(Block block, ReadOnlySpan<byte> json, int maxDepth, CancellationToken cancellationToken, out bool isLegacy)
    {
        isLegacy = false;
        if (json.Length < 2) return false;

        string blockHash = block.Hash!.ToString();
        bool[] seen = new bool[block.Transactions.Length];
        Utf8JsonReader reader = new(json, new JsonReaderOptions { MaxDepth = maxDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) return false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.TokenType != JsonTokenType.StartObject) return false;

            int txPos = -1;
            string? txHash = null;
            bool hasAction = false, validBlock = false, validNumber = false, hasPrecompiles = false;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                ReadOnlySpan<byte> prop = reader.ValueSpan;
                reader.Read();

                if (prop.SequenceEqual("blockHash"u8))
                    validBlock = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(blockHash);
                else if (prop.SequenceEqual("blockNumber"u8))
                    validNumber = reader.TokenType == JsonTokenType.Number && reader.GetUInt64() == block.Number;
                else if (prop.SequenceEqual("precompiles"u8))
                {
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        hasPrecompiles = true;
                        reader.Skip();
                    }
                    else if (reader.TokenType == JsonTokenType.Null)
                    {
                        // Explicit null means legacy record without captured precompiles.
                    }
                    else
                    {
                        return false;
                    }
                }
                else if (prop.SequenceEqual("transactionPosition"u8))
                {
                    if (reader.TokenType == JsonTokenType.Number) txPos = reader.GetInt32();
                    else if (reader.TokenType == JsonTokenType.String) txPos = NumericConverterHelper.Parse<int>(reader.ValueSpan);
                    else reader.Skip();
                }
                else if (prop.SequenceEqual("transactionHash"u8))
                {
                    if (reader.TokenType == JsonTokenType.String) txHash = reader.GetString();
                    else reader.Skip();
                }
                else if (prop.SequenceEqual("action"u8))
                {
                    hasAction = reader.TokenType == JsonTokenType.StartObject;
                    reader.Skip();
                }
                else
                {
                    reader.Skip();
                }
            }

            if (txHash is null && txPos < 0) continue; // Block rewards are not transactions.
            if (txHash is null || !hasAction || !validBlock || !validNumber
                || (uint)txPos >= (uint)seen.Length || seen[txPos]
                || !string.Equals(txHash, block.Transactions[txPos].Hash!.ToString(), StringComparison.OrdinalIgnoreCase))
                return false;

            seen[txPos] = true;
            if (!hasPrecompiles) isLegacy = true;
        }

        return Array.IndexOf(seen, false) < 0 && !reader.Read();
    }

    /// <remarks>Calls to precompiles can be absent from the index, so their addresses are never looked up in it.</remarks>
    private IEnumerable<ulong> Blocks(ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken)
    {
        TraceAddressIndex.Checkpoint? coverage = CheckCoverage(low, high, cancellationToken);
        if (coverage is null || addresses.Count == 0 || AnyPrecompile(addresses))
        {
            foreach (ulong number in Range(low, high, descending)) yield return number;
            yield break;
        }

        ulong first = Math.Max(low, (ulong)coverage.From);
        ulong last = Math.Min(high, (ulong)coverage.To);
        if (descending ? high > last : low < first)
        {
            foreach (ulong number in descending ? Range(last + 1, high, true) : Range(low, first - 1, false)) yield return number;
        }

        foreach (ulong number in Candidates(first, last, descending, addresses, cancellationToken)) yield return number;
        if (descending ? low < first : high > last)
        {
            foreach (ulong number in descending ? Range(low, first - 1, true) : Range(last + 1, high, false)) yield return number;
        }
    }

    /// <remarks>
    /// Each address gives its candidates nearest to the start of the remaining range; the blocks up to the nearest
    /// last candidate of an address with more candidates are complete for every address and are emitted. A range the
    /// index stops covering is read block by block.
    /// </remarks>
    private IEnumerable<ulong> Candidates(ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken)
    {
        for (; ; )
        {
            SortedSet<ulong> batch = [];
            ulong frontier = descending ? low : high;
            foreach (Address address in addresses)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TraceAddressIndex.Candidates? candidates = addressIndex!.FindCandidates(address, low, high, descending, CandidateBatch, cancellationToken);
                OnAfterFindCandidates?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                if (candidates is null || (ulong)candidates.Coverage.From > low || (ulong)candidates.Coverage.To < high)
                {
                    foreach (ulong number in Range(low, high, descending)) yield return number;
                    yield break;
                }

                foreach (int block in candidates.Blocks) batch.Add((ulong)block);
                if (candidates.Blocks.Length == CandidateBatch)
                {
                    ulong last = (ulong)candidates.Blocks[^1];
                    frontier = descending ? Math.Max(frontier, last) : Math.Min(frontier, last);
                }
            }

            foreach (ulong number in descending ? batch.Reverse() : batch)
            {
                if (descending ? number >= frontier : number <= frontier) yield return number;
            }

            if (descending ? frontier == low : frontier == high) yield break;
            (low, high) = descending ? (low, frontier - 1) : (frontier + 1, high);
        }
    }

    private bool AnyPrecompile(IReadOnlyList<Address> addresses)
    {
        foreach (Address address in addresses)
        {
            if (specProvider.GenesisSpec.IsPrecompile(address) || (blockFinder.Head is { } head && specProvider.GetSpec(head.Header).IsPrecompile(address)))
                return true;
            foreach (ForkActivation activation in specProvider.TransitionActivations)
            {
                if (specProvider.GetSpec(activation).IsPrecompile(address)) return true;
            }
        }

        return false;
    }

    private static IEnumerable<ulong> Range(ulong low, ulong high, bool descending)
    {
        for (ulong i = 0; i <= high - low; i++) yield return descending ? high - i : low + i;
    }
}
