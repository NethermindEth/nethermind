// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.ServiceStopper;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.Logging;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Trace;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Maintains a separately persisted, consecutive index of stored transaction call and reward involvement.</summary>
/// <remarks>Invalid checkpoints disable acceleration until an operator resets this index. Traces remain authoritative.</remarks>
public sealed class TraceAddressIndex : IStoppableService, IAsyncDisposable
{
    internal const string DbName = "TraceAddressIndex";
    internal const string PackedWriterSwitch = "Nethermind.Experimental.OtsPackedHistoryWriter";
    internal const string PackedLiveDbName = "OtsPackedHistoryLive";
    private const int MaxAncestryHeaders = 131072;
    internal static readonly byte[] CheckpointKey = "trace-address-checkpoint-v4"u8.ToArray();
    private const int CheckpointSize = 9 + 2 * Hash256.Size;
    private const byte CheckpointFlagRewardsIndexed = 1;
    private const int RewardAuthorTopicIndex = 0;
    private const int MaxConcurrentIterators = 32;
    private const int MinIntersectionWindow = 64;
    private const int MaxIntersectionWindow = 16_384;
    private readonly IDb? _traces;
    private readonly ITraceSerializer<ParityLikeTxTrace>? _serializer;
    private readonly IBlockFinder _blocks;
    private readonly ITraceStoreConfig _config;
    private readonly bool _rewardsIndexed;
    private readonly ILogger _logger;
    private readonly LogIndexStorage _storage = null!;
    private readonly IColumnsDb<LogIndexColumns> _db = null!;
    private readonly IDb _meta = null!;
    private readonly PackedHistoryReader? _packed;
    private readonly IDbFactory? _liveFactory;
    private volatile PackedHistoryLiveIndex? _live;
    private PackedHistoryPendingBlocks? _pending;
    private readonly Lock _ancestryLock = new();
    private Dictionary<ulong, Hash256> _ancestry = [];
    private Hash256? _ancestryHead;
    private readonly TracePositionSidecar? _positions;
    private readonly Lock _lifecycle = new();
    private readonly TimeProvider _timeProvider;
    private int _activeReads;
    private TaskCompletionSource? _readsDrained;
    private readonly CancellationTokenSource _stop = new();
    private Task _worker = Task.CompletedTask;
    private Task? _stopping;
    private Task? _disposing;
    private volatile Checkpoint? _checkpoint;
    private volatile bool _invalid;
    private volatile bool _stopped;
    private bool _started;
    private bool _loaded;
    private string? _lastPause;

    internal static bool ExperimentalPositionsEnabled =>
        AppContext.TryGetSwitch(TracePositionSidecar.Switch, out bool enabled) && enabled;

    /// <summary>Opens the owned postings database; the startup step starts its background builder.</summary>
    public TraceAddressIndex(IDbFactory dbFactory, [KeyFilter(TraceStorePlugin.DbName)] IDb traces,
        ITraceSerializer<ParityLikeTxTrace> serializer, IBlockFinder blocks, ITraceStoreConfig config, ILogManager logManager)
        : this(dbFactory, traces, serializer, blocks, config, logManager, ExperimentalPositionsEnabled,
            packedWriterEnabled: AppContext.TryGetSwitch(PackedWriterSwitch, out bool packedWriter) && packedWriter)
    {
    }

    internal TraceAddressIndex(IDbFactory dbFactory, IBlockFinder blocks, ITraceStoreConfig config,
        ILogManager logManager, bool packedWriterEnabled, string? packedPath = null)
        : this(dbFactory, null, null, blocks, config, logManager, false, packedPath: packedPath, packedWriterEnabled: packedWriterEnabled)
    {
    }

    internal TraceAddressIndex(IDbFactory dbFactory, IDb? traces, ITraceSerializer<ParityLikeTxTrace>? serializer,
        IBlockFinder blocks, ITraceStoreConfig config, ILogManager logManager, bool positionsEnabled, TimeProvider? timeProvider = null, string? packedPath = null, bool packedWriterEnabled = false)
    {
        if (packedPath is null && AppContext.GetData(PackedHistoryReader.PathSetting) is { } setting)
            packedPath = setting as string ?? throw new ArgumentException("Packed history path must be a string.");
        if (!packedWriterEnabled && packedPath is null) ValidateConfiguration(config, positionsEnabled);
        if (config.AddressIndexFromBlock < 1 || config.AddressIndexLag < 0)
            throw new ArgumentException("Trace address index start must be positive and lag must be nonnegative.", nameof(config));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _traces = traces;
        _serializer = serializer;
        _blocks = blocks;
        _config = config;
        _rewardsIndexed = (config.TraceTypes & ParityTraceTypes.Rewards) != 0;
        _logger = logManager.GetClassLogger<TraceAddressIndex>();
        if (packedPath is not null)
        {
            if (config.AddressIndexReset || positionsEnabled)
                throw new ArgumentException("Packed history cannot reset or build a position sidecar.", nameof(config));
            _packed = new(packedPath);
        }
        if (packedWriterEnabled)
        {
            if (config.AddressIndexReset || positionsEnabled || config.AddressIndexFromBlock != 1)
            {
                _packed?.Dispose();
                throw new ArgumentException("Packed history building requires start=1, reset=false and the P1 switch off.", nameof(config));
            }
            _liveFactory = dbFactory;
            return;
        }
        if (_packed is not null) return;
        ArgumentNullException.ThrowIfNull(traces);
        ArgumentNullException.ThrowIfNull(serializer);
        IndexDbFactory factory = new(dbFactory);
        _storage = new LogIndexStorage(factory, logManager, new LogIndexConfig
        {
            Enabled = true,
            Reset = config.AddressIndexReset,
            MaxReorgDepth = 0,
            MaxCompressionParallelism = 1
        });
        _db = factory.Database;
        _meta = _db.GetColumnDb(LogIndexColumns.Meta);
        if (positionsEnabled) _positions = new(_db, traces, serializer, blocks, config, _logger);
    }

    internal static void ValidateConfiguration(ITraceStoreConfig config, bool positionsEnabled)
    {
        if (positionsEnabled && config.AddressIndexReset)
            throw new ArgumentException("The experimental position sidecar requires AddressIndexReset=false.", nameof(config));
        if (config.BlocksToKeep != 0 || (config.TraceTypes & ParityTraceTypes.Trace) == 0)
            throw new ArgumentException("TraceStore.AddressIndexEnabled requires BlocksToKeep=0 and TraceTypes including Trace.", nameof(config));
        if (config.AddressIndexFromBlock < 1 || config.AddressIndexLag < 0)
            throw new ArgumentException("Trace address index start must be positive and lag must be nonnegative.", nameof(config));
    }

    private void LoadCheckpoint()
    {
        using Lock.Scope _ = _lifecycle.EnterScope();
        if (_loaded) return;
        byte[]? checkpoint = _meta.Get(CheckpointKey);
        bool repaired = _db.WasRepairedOnOpen;
        _loaded = true;
        if (repaired)
            Invalidate("database was repaired");
        else if (checkpoint is null && _storage.MinBlockNumber is null && _storage.MaxBlockNumber is null)
            return;
        else if (checkpoint is not { Length: CheckpointSize })
            Invalidate("missing or malformed checkpoint");
        else
        {
            int from = BinaryPrimitives.ReadInt32LittleEndian(checkpoint);
            int to = BinaryPrimitives.ReadInt32LittleEndian(checkpoint.AsSpan(4));
            byte flags = checkpoint[8];
            byte expectedFlags = _rewardsIndexed ? CheckpointFlagRewardsIndexed : (byte)0;
            if (from != _config.AddressIndexFromBlock || from > to || from != _storage.MinBlockNumber || to != _storage.MaxBlockNumber || flags != expectedFlags)
                Invalidate("checkpoint does not match postings coverage or configured start");
            else
                _checkpoint = new(from, to, new Hash256(checkpoint.AsSpan(9, Hash256.Size)), new Hash256(checkpoint.AsSpan(9 + Hash256.Size)), (flags & CheckpointFlagRewardsIndexed) != 0);
        }
    }

    internal sealed record Checkpoint(int From, int To, Hash256 Genesis, Hash256 Hash, bool IncludesRewards = false);
    internal sealed record Candidates(Checkpoint Coverage, int[] Blocks, Hash256[] Hashes, Hash256 FirstParent, int[][]? Positions = null);
    internal readonly record struct CanonicalCoverage(Checkpoint Coverage, Hash256 FirstParent);
    internal readonly record struct CandidateBatch(int[] Blocks, Hash256[] Hashes, bool HasMore);
    internal readonly record struct PostingSource(Address Address, bool IsReward);

    internal readonly record struct TraceFilterQuery(
        PostingSource[] Sources,
        PostingSource[]? IntersectionToSources,
        bool NeedsRewards)
    {
        public bool IsIntersection => IntersectionToSources is not null;
    }

    internal void Start()
    {
        using Lock.Scope _ = _lifecycle.EnterScope();
        if (_started || _stopped || (_packed is not null && _liveFactory is null)) return;
        _started = true;
        _worker = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                // Yield between bounded groups; no aggregation queue or whole-range trace materialization.
                bool worked = false;
                for (int i = 0; i < 64; i++)
                {
                    bool built = await BuildNextAsync(_stop.Token);
                    built |= BuildPositionsNext(_stop.Token);
                    if (!built) break;
                    worked = true;
                }
                if (worked)
                    await Task.Yield();
                else
                    await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            Invalidate("background builder failed");
            if (_logger.IsError) _logger.Error("Trace address index builder failed; OTS history outside certified coverage requires its configured trace backend.", error);
        }
    }

    /// <summary>Certifies and persists at most one additional canonical block.</summary>
    /// <remarks>Single writer: invoked by the worker, or directly by tests before starting it.</remarks>
    internal async Task<bool> BuildNextAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_liveFactory is not null) return BuildPackedNext(ct);
        if (_packed is not null || _stopped || _invalid || _blocks.Head is not { } head) return false;
        LoadCheckpoint();
        if (_invalid) return false;
        Checkpoint? previous = _checkpoint;
        if (previous is not null && !IsCanonical(previous))
        {
            Invalidate("canonical checkpoint changed");
            return false;
        }
        long next = previous is null ? _config.AddressIndexFromBlock : (long)previous.To + 1;
        if (next > int.MaxValue || head.Number < (ulong)_config.AddressIndexLag || (ulong)next > head.Number - (ulong)_config.AddressIndexLag)
            return false;
        Block? block = _blocks.FindBlock((ulong)next);
        if (block is null) return Pause($"Block {next} unavailable");
        if (previous is not null && block.ParentHash != previous.Hash)
        {
            Invalidate("nonconsecutive canonical blocks");
            return false;
        }
        LogIndexAggregate aggregate = new((int)next, (int)next, false);
        if (block.Transactions.Length != 0 || _rewardsIndexed)
        {
            SearchResult<List<ParityLikeTxTrace>> read = OtsTraceReader.Read(_traces!, _serializer!, _config, block.Header);
            if (read.IsError) return Pause(read.Error!);
            List<ParityLikeTxTrace> traces = read.Object!;
            if (OtsTraceReader.Validate(block, traces, ct) is { } error) return Pause(error);
            foreach (ParityLikeTxTrace trace in traces)
            {
                if (trace.TransactionHash is null)
                {
                    if (_rewardsIndexed && trace.Action is { Type: "reward", Author: { } author }) AddReward(author);
                    continue;
                }
                Stack<ParityTraceAction> stack = new();
                stack.Push(trace.Action!);
                while (stack.TryPop(out ParityTraceAction? action))
                {
                    ct.ThrowIfCancellationRequested();
                    Add(action.From);
                    Add(action.To);
                    Add(action.Result?.Address);
                    Add(OtsRpcModule.GetDestination(action, trace.Action!, block.Transactions[trace.TransactionPosition!.Value]));
                    foreach (ParityTraceAction child in action.Subtraces) stack.Push(child);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        Checkpoint checkpoint = new(_config.AddressIndexFromBlock, (int)next, _blocks.GenesisHash, block.Hash!, _rewardsIndexed);
        if (!IsCanonical(checkpoint)) return Pause("Canonical chain changed before index write");
        try
        {
            // Identities precede postings in the same WAL. An uncheckpointed identity is ignored on restart;
            // postings without their following checkpoint leave a range mismatch and disable acceleration.
            byte[] identity = new byte[2 * Hash256.Size];
            block.Hash!.Bytes.CopyTo(identity);
            block.ParentHash!.Bytes.CopyTo(identity.AsSpan(Hash256.Size));
            _meta.Set(BlockKey((int)next), identity);
            await _storage.AddReceiptsAsync(aggregate);
            _db.SyncWal();
            if (!IsCanonical(checkpoint))
            {
                Invalidate("canonical chain changed during index write");
                return false;
            }
            byte[] value = new byte[CheckpointSize];
            BinaryPrimitives.WriteInt32LittleEndian(value, checkpoint.From);
            BinaryPrimitives.WriteInt32LittleEndian(value.AsSpan(4), checkpoint.To);
            value[8] = checkpoint.IncludesRewards ? CheckpointFlagRewardsIndexed : (byte)0;
            checkpoint.Genesis.Bytes.CopyTo(value.AsSpan(9));
            checkpoint.Hash.Bytes.CopyTo(value.AsSpan(9 + Hash256.Size));
            _meta.Set(CheckpointKey, value);
            _db.SyncWal();
            _checkpoint = checkpoint;
            _lastPause = null;
            if (_logger.IsInfo && (previous is null || next % 1024 == 0 || (ulong)next == head.Number - (ulong)_config.AddressIndexLag))
                _logger.Info($"Trace address index coverage: {checkpoint.From}-{checkpoint.To} ({checkpoint.Hash}).");
            return true;
        }
        catch
        {
            Invalidate("index write failed; checkpoint may be incomplete");
            throw;
        }

        void Add(Address? address)
        {
            if (address is not null && !aggregate.Address.ContainsKey(address)) aggregate.Address.Add(address, [(int)next]);
        }

        void AddReward(Address author)
        {
            // Stored in Topics0 separately from call postings so OTS search keeps excluding reward-only blocks.
            ValueHash256 key = ToRewardTopic(author);
            Dictionary<ValueHash256, List<int>> rewards = aggregate.Topic[RewardAuthorTopicIndex];
            if (!rewards.ContainsKey(key)) rewards.Add(key, [(int)next]);
        }
    }

    internal bool BuildPositionsNext(CancellationToken ct)
    {
        if (_positions is null || _stopped || _invalid) return false;
        LoadCheckpoint();
        return !_invalid && _checkpoint is { } coverage && IsCanonical(coverage) && _positions.BuildNext(coverage, ct);
    }

    internal SearchResult<bool[]>? TryMatchPositions(Block block, Address address, CancellationToken ct)
    {
        if (_positions is null) return null;
        if (!TryEnterRead(ct)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            return _stopped || _invalid ? null : _positions.TryMatch(block, address, ct);
        }
        finally { ExitRead(); }
    }

    private PackedHistoryLiveIndex? Live()
    {
        using Lock.Scope _ = _lifecycle.EnterScope();
        if (_live is not null || _stopped || _blocks.Head is null) return _live;
        Checkpoint anchor = _packed?.Coverage ?? new(0, 0, _blocks.GenesisHash, _blocks.GenesisHash);
        IColumnsDb<PackedHistoryLiveColumns> db = _liveFactory!.CreateColumnsDb<PackedHistoryLiveColumns>(new(PackedLiveDbName, "otsPackedHistoryLive")
        {
            PersistRepairMarkerUntilAcknowledged = true
        });
        _live = new(db, anchor);
        return _live;
    }

    private PackedHistoryPendingBlocks Pending()
    {
        Checkpoint anchor = _packed?.Coverage ?? new(0, 0, _blocks.GenesisHash, _blocks.GenesisHash);
        return _pending ??= new(_liveFactory!.CreateDb(new(PackedHistoryPendingBlocks.DbName, "otsPackedHistoryPending")
        {
            PersistRepairMarkerUntilAcknowledged = true
        }), anchor);
    }

    /// <summary>Persists only memberships from an execution whose processed-block validation succeeded.</summary>
    /// <remarks>Called before the processing branch can commit state; staging never certifies canonical coverage.</remarks>
    internal void StageProcessedBlock(Block block, Dictionary<Address, HashSet<int>> groups, CancellationToken ct)
    {
        using Lock.Scope _ = _lifecycle.EnterScope();
        ct.ThrowIfCancellationRequested();
        if (_liveFactory is null || _stopped || _invalid)
            throw new InvalidOperationException("Direct packed history ingestion is unavailable.");
        if (block.Number == 0 || _packed is not null && block.Number <= (ulong)_packed.Coverage.To) return;
        try
        {
            if (Live() is null) throw new InvalidOperationException("Canonical chain genesis is unavailable.");
            Pending().Stage(block, groups, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && _pending?.IsPoisoned != true)
        {
            throw;
        }
        catch (PackedHistoryPendingBlocks.CapacityException)
        {
            Pause("Direct membership handoff is at capacity; canonical draining remains enabled");
            throw;
        }
        catch
        {
            Invalidate("direct membership handoff failed before branch commit");
            throw;
        }
    }

    private bool BuildPackedNext(CancellationToken ct)
    {
        using Lock.Scope _ = _lifecycle.EnterScope();
        if (_stopped || _invalid || _blocks.Head is not { } head || Live() is not { } live) return false;
        bool changed = live.Reconcile(_blocks, ct, number => CanonicalHash(number, ct));
        Checkpoint previous = live.Current;
        if (!CanonicalPacked((ulong)previous.To, previous.Hash, ct)) return Pause("Live checkpoint ancestry is not currently provable");
        ulong next = (ulong)previous.To + 1;
        PackedHistoryPendingBlocks pending = Pending();
        pending.Prune(Math.Max(_packed?.Coverage.To ?? 0, previous.To - 128), ct);
        if (next >= int.MaxValue || next > head.Number) return changed;
        Hash256? hash = CanonicalHash(next, ct);
        Block? block = hash is null ? null : _blocks.FindBlock(hash);
        if (block is null || block.Number != next) return Pause($"Canonical block {next} unavailable");
        if (_blocks.FindBlockHash(next) != hash) return Pause("Canonical number mapping has not adopted the actual head ancestry");
        if (block.ParentHash != previous.Hash) return Pause("Canonical ancestry changed before packed history construction");
        Dictionary<Address, HashSet<int>>? groups = pending.Read(block, ct);
        if (groups is null) return Pause($"No direct execution memberships for block {next}; process from the certified anchor");
        if (!CanonicalPacked(block.Number, block.Hash!, ct)) return Pause("Canonical ancestry changed before packed history write");
        live.Append(block, groups, ct);
        _lastPause = null;
        if (_logger.IsInfo && (next % 1024 == 0 || next == head.Number))
            _logger.Info($"Live packed history coverage: {previous.From}-{next} ({block.Hash}).");
        return true;
    }

    private bool CanonicalPacked(ulong number, Hash256 hash, CancellationToken ct) => CanonicalHash(number, ct) == hash;

    private Hash256? CanonicalHash(ulong number, CancellationToken ct)
    {
        Block? head = _blocks.Head;
        if (head is null || number > head.Number) return null;
        if (number == 0) return _blocks.GenesisHash;
        if (head.Number - number > MaxAncestryHeaders) return null;
        using Lock.Scope _ = _ancestryLock.EnterScope();
        if (_ancestryHead == head.Hash && _ancestry.TryGetValue(number, out Hash256? known)) return known;
        List<(ulong Number, Hash256 Hash)> suffix = [];
        BlockHeader current = head.Header;
        Hash256? result;
        bool joined;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (current.Number == number)
            {
                result = current.Hash;
                joined = _ancestry.TryGetValue(number, out known) && known == current.Hash;
                suffix.Add((current.Number, current.Hash!));
                break;
            }
            if (_ancestry.TryGetValue(current.Number, out known) && known == current.Hash && _ancestry.TryGetValue(number, out Hash256? ancestor))
            {
                result = ancestor;
                joined = true;
                break;
            }
            suffix.Add((current.Number, current.Hash!));
            if (_blocks.FindHeader(current.ParentHash!) is not { } parent || parent.Hash != current.ParentHash || parent.Number + 1 != current.Number) return null;
            current = parent;
        }
        if (!joined) _ancestry.Clear();
        if (_ancestry.Count + suffix.Count > MaxAncestryHeaders)
        {
            Dictionary<ulong, Hash256> retained = [];
            ulong floor = number > 128 ? number - 128 : 0;
            foreach ((ulong height, Hash256 value) in _ancestry)
                if (height >= floor && height <= head.Number) retained.Add(height, value);
            _ancestry = retained;
        }
        foreach ((ulong height, Hash256 value) in suffix) _ancestry[height] = value;
        _ancestryHead = head.Hash;
        return _blocks.Head?.Hash == head.Hash ? result : null;
    }

    internal SearchResult<Candidates>? FindPackedCandidates(Address address, ulong from, ulong to, bool backwards, int pageSize, CancellationToken ct)
    {
        if (_liveFactory is null && (_packed is null || from > (ulong)_packed.Coverage.To || to < (ulong)_packed.Coverage.From)) return null;
        if (!TryEnterRead(ct)) return new("Packed history is stopped.", ErrorCodes.ResourceUnavailable);
        try
        {
            if (_stopped || _invalid) return new("Packed history is unavailable.", ErrorCodes.ResourceUnavailable);
            Candidates? live = _liveFactory is null ? null : Live()?.Find(address, from, to, backwards, pageSize, _blocks, ct);
            if (live is not null && !CanonicalPacked((ulong)live.Coverage.To, live.Coverage.Hash, ct))
                return new("Live packed history canonical ancestry changed.", ErrorCodes.ResourceUnavailable);
            Candidates? frozen = _packed is null || from > (ulong)_packed.Coverage.To || to < (ulong)_packed.Coverage.From
                ? null : _packed.Find(address, from, to, backwards, pageSize, _blocks, ct);
            return live is null ? frozen is null ? null : new(frozen) : new(frozen is null ? live : MergePacked(frozen, live, backwards, pageSize));
        }
        catch (Exception error) when (error is InvalidDataException or IOException or OverflowException)
        {
            Invalidate(error.Message);
            return new("Packed history validation failed; restore a verified index.", ErrorCodes.ResourceUnavailable);
        }
        finally { ExitRead(); }
    }

    private static Candidates MergePacked(Candidates frozen, Candidates live, bool backwards, int pageSize)
    {
        if (frozen.Coverage.To + 1 != live.Coverage.From || live.FirstParent != frozen.Coverage.Hash || live.Coverage.Genesis != frozen.Coverage.Genesis)
            throw new InvalidDataException("Packed base and live coverage are not consecutive.");
        List<int> numbers = [];
        List<int[]> positions = [];
        List<Hash256> hashes = [];
        int matched = 0;
        bool lookahead = false;
        foreach (Candidates source in backwards ? new[] { live, frozen } : new[] { frozen, live })
        {
            for (int i = 0; i < source.Blocks.Length; i++)
            {
                numbers.Add(source.Blocks[i]);
                positions.Add(source.Positions![i]);
                hashes.Add(source.Hashes[i]);
                if (lookahead) return Result();
                matched += source.Positions[i].Length;
                lookahead = matched >= pageSize;
            }
        }
        return Result();

        Candidates Result() => new(new(frozen.Coverage.From, live.Coverage.To, frozen.Coverage.Genesis, live.Coverage.Hash),
            numbers.ToArray(), hashes.ToArray(), frozen.FirstParent, positions.ToArray());
    }

    internal Candidates? FindCandidates(Address address, ulong from, ulong to, bool backwards, int limit, CancellationToken ct)
    {
        if (_packed is not null || _liveFactory is not null || !TryEnterRead(ct)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_stopped || _invalid || _storage.HasBackgroundError) return null;
            LoadCheckpoint();
            if (_invalid || _checkpoint is not { } checkpoint) return null;
            if (!IsCanonical(checkpoint))
            {
                Invalidate("canonical checkpoint changed");
                return null;
            }
            int lower = (int)Math.Min(int.MaxValue, Math.Max(from, (ulong)checkpoint.From));
            int upper = (int)Math.Min(to, (ulong)checkpoint.To);
            if (from > (ulong)checkpoint.To || to < (ulong)checkpoint.From) return null;
            Queue<int> candidates = new(limit);
            IEnumerator<int>? reverse = backwards ? _storage.TryGetReverseEnumerator(address, lower, upper) : null;
            if (reverse is not null)
            {
                using (reverse)
                {
                    while (candidates.Count < limit && reverse.MoveNext())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_stopped) return null;
                        candidates.Enqueue(reverse.Current);
                    }
                }
            }
            else
            {
                using IEnumerator<int> numbers = _storage.GetEnumerator(address, lower, upper);
                while (numbers.MoveNext())
                {
                    ct.ThrowIfCancellationRequested();
                    if (_stopped) return null;
                    if (candidates.Count == limit)
                    {
                        if (!backwards) break;
                        candidates.Dequeue();
                    }
                    candidates.Enqueue(numbers.Current);
                }
            }
            int[] result = candidates.ToArray();
            if (backwards && reverse is null) Array.Reverse(result);
            byte[]? first = ReadIdentity(checkpoint.From);
            if (first is null) return null;
            Hash256[] hashes = new Hash256[result.Length];
            for (int i = 0; i < result.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                byte[]? identity = ReadIdentity(result[i]);
                if (identity is null) return null;
                hashes[i] = new Hash256(identity.AsSpan(0, Hash256.Size));
            }
            return new(checkpoint, result, hashes, new Hash256(first.AsSpan(Hash256.Size)));
        }
        finally { ExitRead(); }
    }

    internal static bool TryCreateTraceFilterQuery(
        Address[]? fromAddresses,
        Address[]? toAddresses,
        TraceFilterMode mode,
        out TraceFilterQuery query)
    {
        query = default;
        bool hasFrom = fromAddresses is { Length: > 0 };
        bool hasTo = toAddresses is { Length: > 0 };
        if (!hasFrom && !hasTo) return false;

        bool fromIndexable = hasFrom && !ContainsNull(fromAddresses!);
        bool toIndexable = hasTo && !ContainsNull(toAddresses!);

        if (mode == TraceFilterMode.Union && hasFrom && hasTo)
        {
            if (!fromIndexable || !toIndexable) return false;

            query = new(BuildUnionSources(fromAddresses, toAddresses!, includeToRewards: true), IntersectionToSources: null, NeedsRewards: true);
            return true;
        }

        if (hasFrom && hasTo)
        {
            if (fromIndexable && toIndexable)
            {
                PostingSource[] fromSources = BuildCallSources(fromAddresses!);
                PostingSource[] toSources = BuildCallSources(toAddresses!);
                if (fromSources.Length == 1 && toSources.Length == 1 && fromSources[0].Address == toSources[0].Address)
                {
                    query = new(fromSources, IntersectionToSources: null, NeedsRewards: false);
                    return true;
                }

                query = new(fromSources, IntersectionToSources: toSources, NeedsRewards: false);
                return true;
            }

            if (fromIndexable)
            {
                query = new(BuildCallSources(fromAddresses!), IntersectionToSources: null, NeedsRewards: false);
                return true;
            }

            if (toIndexable)
            {
                query = new(BuildUnionSources(null, toAddresses!, includeToRewards: true), IntersectionToSources: null, NeedsRewards: true);
                return true;
            }

            return false;
        }

        if (hasFrom)
        {
            if (!fromIndexable) return false;
            query = new(BuildCallSources(fromAddresses!), IntersectionToSources: null, NeedsRewards: false);
            return true;
        }

        if (!toIndexable) return false;
        query = new(BuildUnionSources(null, toAddresses!, includeToRewards: true), IntersectionToSources: null, NeedsRewards: true);
        return true;
    }

    internal CanonicalCoverage? TryGetCanonicalCoverage(bool needsRewards, ulong from, ulong to, CancellationToken ct)
    {
        if (_packed is not null || _liveFactory is not null || !TryEnterRead(ct)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_stopped || _invalid || _storage.HasBackgroundError) return null;
            LoadCheckpoint();
            if (_invalid || _checkpoint is not { } checkpoint) return null;
            if (needsRewards && !checkpoint.IncludesRewards) return null;
            if (!IsCanonical(checkpoint))
            {
                Invalidate("canonical checkpoint changed");
                return null;
            }
            if (from > (ulong)checkpoint.To || to < (ulong)checkpoint.From) return null;
            byte[]? first = ReadIdentity(checkpoint.From);
            if (first is null) return null;
            return new(checkpoint, new Hash256(first.AsSpan(Hash256.Size)));
        }
        finally { ExitRead(); }
    }

    internal CandidateBatch? TryFindTraceFilterCandidateBatch(
        in TraceFilterQuery query, Checkpoint expectedCoverage, int from, int to, int limit, CancellationToken ct)
    {
        if (_packed is not null || _liveFactory is not null || !TryEnterRead(ct)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_stopped || _invalid || _storage.HasBackgroundError) return null;
            if (query.NeedsRewards && !expectedCoverage.IncludesRewards) return null;
            if (_checkpoint is not { } current || current.From != expectedCoverage.From || current.Genesis != expectedCoverage.Genesis
                || current.To < expectedCoverage.To)
                return null;
            if (!IsCanonical(expectedCoverage))
            {
                if (current == expectedCoverage || !IsCanonical(current)) Invalidate("canonical checkpoint changed");
                return null;
            }
            if (limit <= 0 || from > to || from < expectedCoverage.From || to > expectedCoverage.To) return null;

            (int[] Blocks, bool HasMore)? enumerated = query.IsIntersection
                ? EnumerateIntersection(query.Sources, query.IntersectionToSources!, from, to, limit, ct)
                : EnumerateUnion(query.Sources, from, to, limit, ct);
            if (enumerated is not { } batch) return null;

            Hash256[] hashes = new Hash256[batch.Blocks.Length];
            for (int i = 0; i < batch.Blocks.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                byte[]? identity = ReadIdentity(batch.Blocks[i]);
                if (identity is null) return null;
                hashes[i] = new Hash256(identity.AsSpan(0, Hash256.Size));
            }
            return new(batch.Blocks, hashes, batch.HasMore);
        }
        finally { ExitRead(); }
    }

    private (int[] Blocks, bool HasMore)? EnumerateUnion(PostingSource[] sources, int lower, int upper, int limit, CancellationToken ct)
    {
        if (sources.Length > MaxConcurrentIterators)
        {
            return EnumerateUnionLarge(sources, lower, upper, limit, ct);
        }

        if (!SortedUnionStream.TryCreate(this, sources, lower, upper, ct, out SortedUnionStream stream))
        {
            return null;
        }

        using (stream)
        {
            using ArrayPoolListRef<int> blocks = new(limit);
            bool hasMore = false;
            while (stream.TryMoveNext(this, out int block, ct))
            {
                if (blocks.Count == limit)
                {
                    hasMore = true;
                    break;
                }
                blocks.Add(block);
            }

            if (_stopped) return null;
            return (blocks.ToArray(), hasMore);
        }
    }

    private (int[] Blocks, bool HasMore)? EnumerateUnionLarge(PostingSource[] sources, int lower, int upper, int limit, CancellationToken ct)
    {
        using ArrayPoolList<int> ownedCur = new(limit);
        using ArrayPoolList<int> ownedScratch = new(limit);
        ArrayPoolList<int> cur = ownedCur;
        ArrayPoolList<int> scratch = ownedScratch;
        return TryFillUnionLarge(sources, lower, upper, limit, ref cur, ref scratch, out bool hasMore, ct)
            ? (cur.AsSpan().ToArray(), hasMore)
            : null;
    }

    private bool TryFillUnionLarge(
        PostingSource[] sources,
        int lower,
        int upper,
        int limit,
        ref ArrayPoolList<int> cur,
        ref ArrayPoolList<int> scratch,
        out bool hasMore,
        CancellationToken ct)
    {
        cur.Clear();
        hasMore = false;
        if (lower > upper) return true;

        for (int i = 0; i < sources.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (_stopped) return false;
            if (hasMore && (long)cur[cur.Count - 1] == (long)lower + limit - 1) break;

            int searchUpper = hasMore ? cur[cur.Count - 1] - 1 : upper;
            using IEnumerator<int> e = OpenEnumerator(sources[i], lower, searchUpper);
            if (!e.MoveNext()) continue;

            int block = e.Current;
            if (block > searchUpper) continue;

            if (cur.Count == 0)
            {
                do
                {
                    ct.ThrowIfCancellationRequested();
                    if (_stopped) return false;
                    if (cur.Count == limit)
                    {
                        hasMore = true;
                        break;
                    }
                    cur.Add(block);
                }
                while (MoveNextBounded(e, searchUpper, out block));
                continue;
            }

            if (cur.Count == limit && block > cur[cur.Count - 1])
            {
                hasMore = true;
                continue;
            }

            scratch.Clear();
            ReadOnlySpan<int> existing = cur.AsSpan();
            int existingIdx = existing.BinarySearch(block);
            if (existingIdx < 0) existingIdx = ~existingIdx;
            if (existingIdx > 0)
            {
                scratch.AddRange(existing[..existingIdx]);
            }

            bool hasEnum = true;
            while (existingIdx < existing.Length && hasEnum)
            {
                ct.ThrowIfCancellationRequested();
                if (_stopped) return false;
                if (scratch.Count == limit)
                {
                    hasMore = true;
                    break;
                }

                int existingBlock = existing[existingIdx];
                if (existingBlock <= block)
                {
                    scratch.Add(existingBlock);
                    existingIdx++;
                    if (existingBlock < block) continue;
                }
                else
                {
                    scratch.Add(block);
                }

                hasEnum = MoveNextBounded(e, searchUpper, out block);
            }

            while (existingIdx < existing.Length)
            {
                if (scratch.Count == limit)
                {
                    hasMore = true;
                    break;
                }
                scratch.Add(existing[existingIdx++]);
            }

            while (hasEnum)
            {
                ct.ThrowIfCancellationRequested();
                if (_stopped) return false;
                if (scratch.Count == limit)
                {
                    hasMore = true;
                    break;
                }
                scratch.Add(block);
                hasEnum = MoveNextBounded(e, searchUpper, out block);
            }

            (cur, scratch) = (scratch, cur);
        }

        return true;
    }

    private static bool MoveNextBounded(IEnumerator<int> enumerator, int upper, out int block)
    {
        if (enumerator.MoveNext())
        {
            block = enumerator.Current;
            if (block <= upper) return true;
        }
        block = 0;
        return false;
    }

    private (int[] Blocks, bool HasMore)? EnumerateIntersection(
        PostingSource[] fromSources, PostingSource[] toSources, int lower, int upper, int limit, CancellationToken ct)
    {
        if (fromSources.Length + toSources.Length > MaxConcurrentIterators)
        {
            return EnumerateIntersectionLarge(fromSources, toSources, lower, upper, limit, ct);
        }

        if (!SortedUnionStream.TryCreate(this, fromSources, lower, upper, ct, out SortedUnionStream fromStream))
        {
            return null;
        }

        using (fromStream)
        {
            bool hasFrom = fromStream.TryMoveNext(this, out int f, ct);
            if (_stopped) return null;
            if (!hasFrom) return ([], false);

            if (!SortedUnionStream.TryCreate(this, toSources, lower, upper, ct, out SortedUnionStream toStream))
            {
                return null;
            }

            using (toStream)
            {
                using ArrayPoolListRef<int> blocks = new(limit);
                bool hasMore = false;
                bool hasTo = toStream.TryMoveNext(this, out int t, ct);
                while (hasFrom && hasTo)
                {
                    if (_stopped) return null;
                    if (f == t)
                    {
                        if (blocks.Count == limit)
                        {
                            hasMore = true;
                            break;
                        }
                        blocks.Add(f);
                        hasFrom = fromStream.TryMoveNext(this, out f, ct);
                        hasTo = hasFrom && toStream.TryMoveNext(this, out t, ct);
                    }
                    else if (f < t)
                    {
                        hasFrom = fromStream.TryMoveNext(this, out f, ct);
                    }
                    else
                    {
                        hasTo = toStream.TryMoveNext(this, out t, ct);
                    }
                }

                if (_stopped) return null;
                return (blocks.ToArray(), hasMore);
            }
        }
    }

    private (int[] Blocks, bool HasMore)? EnumerateIntersectionLarge(
        PostingSource[] fromSources, PostingSource[] toSources, int lower, int upper, int limit, CancellationToken ct)
    {
        PostingSource[] sideA = fromSources.Length <= toSources.Length ? fromSources : toSources;
        PostingSource[] sideB = ReferenceEquals(sideA, fromSources) ? toSources : fromSources;

        int windowLimit = (int)Math.Clamp((long)limit + 1, MinIntersectionWindow, MaxIntersectionWindow);
        using ArrayPoolList<int> ownedA = new(windowLimit);
        using ArrayPoolList<int> ownedB = new(windowLimit);
        using ArrayPoolList<int> ownedScratch = new(windowLimit);
        ArrayPoolList<int> bufA = ownedA;
        ArrayPoolList<int> bufB = ownedB;
        ArrayPoolList<int> scratch = ownedScratch;
        using ArrayPoolListRef<int> results = new(limit);

        if (!TryRefillSide(sideA, lower, ref bufA, out bool hasMoreA)) return null;
        if (bufA.Count == 0) return ([], false);

        if (!TryRefillSide(sideB, bufA[0], ref bufB, out bool hasMoreB)) return null;
        if (bufB.Count == 0) return ([], false);

        int idxA = 0;
        int idxB = 0;
        while (true)
        {
            ReadOnlySpan<int> spanA = bufA.AsSpan();
            ReadOnlySpan<int> spanB = bufB.AsSpan();
            while (idxA < spanA.Length && idxB < spanB.Length)
            {
                int a = spanA[idxA];
                int b = spanB[idxB];
                if (a == b)
                {
                    if (results.Count == limit)
                    {
                        return (results.ToArray(), true);
                    }
                    results.Add(a);
                    idxA++;
                    idxB++;
                }
                else if (a < b)
                {
                    idxA++;
                }
                else
                {
                    idxB++;
                }
            }

            if (windowLimit < MaxIntersectionWindow)
            {
                windowLimit = Math.Min(MaxIntersectionWindow, windowLimit * 2);
            }

            if (idxA == bufA.Count && idxB == bufB.Count)
            {
                int last = bufA[bufA.Count - 1];
                if (!hasMoreA || !hasMoreB || last >= upper) return (results.ToArray(), false);

                if (!TryRefillSide(sideA, last + 1, ref bufA, out hasMoreA)) return null;
                if (bufA.Count == 0) return (results.ToArray(), false);

                if (!TryRefillSide(sideB, bufA[0], ref bufB, out hasMoreB)) return null;
                if (bufB.Count == 0) return (results.ToArray(), false);

                idxA = 0;
                idxB = 0;
            }
            else if (idxA == bufA.Count)
            {
                int nextStart = bufB[idxB];
                if (!hasMoreA || nextStart > upper) return (results.ToArray(), false);

                if (!TryRefillSide(sideA, nextStart, ref bufA, out hasMoreA)) return null;
                if (bufA.Count == 0) return (results.ToArray(), false);
                idxA = 0;
            }
            else
            {
                int nextStart = bufA[idxA];
                if (!hasMoreB || nextStart > upper) return (results.ToArray(), false);

                if (!TryRefillSide(sideB, nextStart, ref bufB, out hasMoreB)) return null;
                if (bufB.Count == 0) return (results.ToArray(), false);
                idxB = 0;
            }
        }

        bool TryRefillSide(PostingSource[] sources, int start, ref ArrayPoolList<int> buf, out bool hasMore)
        {
            if (!TryFillUnionLarge(sources, start, upper, windowLimit, ref buf, ref scratch, out hasMore, ct))
            {
                return false;
            }
            if (buf.Count > 0 && !hasMore)
            {
                upper = Math.Min(upper, buf[buf.Count - 1]);
            }
            return true;
        }
    }

    private IEnumerator<int> OpenEnumerator(PostingSource source, int lower, int upper) =>
        source.IsReward
            ? _storage.GetEnumerator(RewardAuthorTopicIndex, ToRewardTopicKey(source.Address), lower, upper)
            : _storage.GetEnumerator(source.Address, lower, upper);

    private static bool ContainsNull(Address[] addresses)
    {
        for (int i = 0; i < addresses.Length; i++)
        {
            if (addresses[i] is null) return true;
        }
        return false;
    }

    private static PostingSource[] BuildCallSources(Address[] addresses)
    {
        if (addresses.Length == 1) return [new(addresses[0], false)];
        HashSet<AddressAsKey> seen = [with(addresses.Length, AddressAsKeyComparer.Instance)];
        List<PostingSource> sources = [with(addresses.Length)];
        for (int i = 0; i < addresses.Length; i++)
        {
            Address address = addresses[i];
            if (seen.Add(address)) sources.Add(new(address, false));
        }
        return sources.ToArray();
    }

    private static PostingSource[] BuildUnionSources(Address[]? fromAddresses, Address[] toAddresses, bool includeToRewards)
    {
        if (fromAddresses is null && toAddresses.Length == 1)
        {
            return includeToRewards
                ? [new(toAddresses[0], false), new(toAddresses[0], true)]
                : [new(toAddresses[0], false)];
        }

        int capacity = (fromAddresses?.Length ?? 0) + toAddresses.Length;
        HashSet<AddressAsKey> seenCalls = [with(capacity, AddressAsKeyComparer.Instance)];
        List<PostingSource> sources = [with(capacity + (includeToRewards ? toAddresses.Length : 0))];
        if (fromAddresses is not null)
        {
            for (int i = 0; i < fromAddresses.Length; i++)
            {
                Address address = fromAddresses[i];
                if (seenCalls.Add(address)) sources.Add(new(address, false));
            }
        }

        HashSet<AddressAsKey>? seenRewards = includeToRewards
            ? new(toAddresses.Length, AddressAsKeyComparer.Instance)
            : null;
        for (int i = 0; i < toAddresses.Length; i++)
        {
            Address address = toAddresses[i];
            if (seenCalls.Add(address)) sources.Add(new(address, false));
            if (seenRewards is not null && seenRewards.Add(address)) sources.Add(new(address, true));
        }

        return sources.ToArray();
    }

    private static ValueHash256 ToRewardTopic(Address author)
    {
        Span<byte> key = stackalloc byte[Hash256.Size];
        key.Clear();
        author.Bytes.CopyTo(key);
        return new ValueHash256(key);
    }

    private static byte[] ToRewardTopicKey(Address author)
    {
        byte[] key = new byte[Hash256.Size];
        author.Bytes.CopyTo(key);
        return key;
    }

    private struct SortedUnionStream : IDisposable
    {
        private IEnumerator<int>? _single;
        private IEnumerator<int>[]? _enumerators;
        private PriorityQueue<int, int>? _heap;
        private int _last;

        public static bool TryCreate(TraceAddressIndex index, PostingSource[] sources, int lower, int upper, CancellationToken ct, out SortedUnionStream stream)
        {
            stream = default;
            stream._last = -1;
            if (sources.Length == 1)
            {
                ct.ThrowIfCancellationRequested();
                if (index._stopped) return false;
                stream._single = index.OpenEnumerator(sources[0], lower, upper);
                return true;
            }

            IEnumerator<int>[] enumerators = new IEnumerator<int>[sources.Length];
            PriorityQueue<int, int> heap = new(sources.Length);
            try
            {
                for (int i = 0; i < sources.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (index._stopped)
                    {
                        DisposeEnumerators(enumerators);
                        return false;
                    }
                    IEnumerator<int> e = index.OpenEnumerator(sources[i], lower, upper);
                    enumerators[i] = e;
                    if (e.MoveNext()) heap.Enqueue(i, e.Current);
                }
            }
            catch
            {
                DisposeEnumerators(enumerators);
                throw;
            }

            stream._enumerators = enumerators;
            stream._heap = heap;
            return true;
        }

        public bool TryMoveNext(TraceAddressIndex index, out int block, CancellationToken ct)
        {
            if (_single is not null)
            {
                ct.ThrowIfCancellationRequested();
                if (!index._stopped && _single.MoveNext())
                {
                    block = _single.Current;
                    return true;
                }
                block = 0;
                return false;
            }

            PriorityQueue<int, int> heap = _heap!;
            IEnumerator<int>[] enumerators = _enumerators!;
            while (heap.TryDequeue(out int idx, out int current))
            {
                ct.ThrowIfCancellationRequested();
                if (index._stopped)
                {
                    block = 0;
                    return false;
                }
                if (enumerators[idx].MoveNext())
                {
                    heap.Enqueue(idx, enumerators[idx].Current);
                }
                if (current != _last)
                {
                    _last = current;
                    block = current;
                    return true;
                }
            }

            block = 0;
            return false;
        }

        public void Dispose()
        {
            _single?.Dispose();
            _single = null;
            if (_enumerators is not null)
            {
                DisposeEnumerators(_enumerators);
                _enumerators = null;
            }
            _heap = null;
        }

        private static void DisposeEnumerators(IEnumerator<int>[] enumerators)
        {
            for (int i = 0; i < enumerators.Length; i++)
            {
                enumerators[i]?.Dispose();
            }
        }
    }

    private bool TryEnterRead(CancellationToken ct)
    {
        while (!_lifecycle.TryEnter(TimeSpan.FromMilliseconds(50))) ct.ThrowIfCancellationRequested();
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_stopped) return false;
            _activeReads++;
            return true;
        }
        finally { _lifecycle.Exit(); }
    }

    private void ExitRead()
    {
        using Lock.Scope _ = _lifecycle.EnterScope();
        if (--_activeReads == 0) _readsDrained?.TrySetResult();
    }

    private static byte[] BlockKey(int number)
    {
        byte[] key = new byte[5];
        key[0] = (byte)'b';
        BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(1), number);
        return key;
    }

    private byte[]? ReadIdentity(int number)
    {
        byte[]? identity = _meta.Get(BlockKey(number));
        if (identity is { Length: 2 * Hash256.Size }) return identity;
        Invalidate($"missing or malformed block identity at {number}");
        return null;
    }

    internal bool IsCanonical(Checkpoint checkpoint) => !_invalid && (_packed is not null || _liveFactory is not null || !_storage.HasBackgroundError)
        && _blocks.GenesisHash == checkpoint.Genesis
        && (_liveFactory is null ? _blocks.FindBlockHash((ulong)checkpoint.To) == checkpoint.Hash
            : CanonicalPacked((ulong)checkpoint.To, checkpoint.Hash, CancellationToken.None));

    private bool Pause(string reason)
    {
        if (_lastPause != reason && _logger.IsWarn) _logger.Warn($"Trace address index paused: {reason}; OTS scans outside certified coverage.");
        _lastPause = reason;
        return false;
    }

    private void Invalidate(string reason)
    {
        _invalid = true;
        if (_logger.IsWarn)
        {
            if (_liveFactory is not null) _logger.Warn($"Direct packed OTS history disabled: {reason}. Recover the owned live and handoff databases before restarting; missing execution memberships cannot be skipped.");
            else if (_packed is not null) _logger.Warn($"Packed OTS history disabled: {reason}. Restart with an independently verified immutable snapshot.");
            else _logger.Warn($"Trace address index disabled: {reason}. OTS will scan. Restart with TraceStore.AddressIndexReset=true to rebuild this index.");
        }
    }

    /// <inheritdoc />
    public Task StopAsync()
    {
        _stopped = true;
        using Lock.Scope _ = _lifecycle.EnterScope();
        if (_stopping is not null) return _stopping;
        if (_activeReads != 0) _readsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _stop.Cancel();
        return _stopping = StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        await _worker;
        if (_readsDrained is not null) await _readsDrained.Task;
        if (_packed is null && _liveFactory is null) await _storage.StopAsync();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _stopped = true;
        using Lock.Scope _ = _lifecycle.EnterScope();
        return new(_disposing ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        try { await StopAsync(); }
        finally
        {
            try
            {
                try
                {
                    try { _positions?.Dispose(); }
                    finally
                    {
                        try { _pending?.Dispose(); }
                        finally { _live?.Dispose(); }
                    }
                }
                finally
                {
                    if (_packed is not null) _packed.Dispose();
                    else if (_liveFactory is null) await ((IAsyncDisposable)_storage).DisposeAsync();
                }
            }
            finally { _stop.Dispose(); }
        }
    }

    private sealed class IndexDbFactory(IDbFactory inner) : IDbFactory
    {
        internal IColumnsDb<LogIndexColumns> Database { get; private set; } = null!;
        public IDb CreateDb(DbSettings settings) => throw new NotSupportedException();
        public IColumnsDb<T> CreateColumnsDb<T>(DbSettings settings) where T : struct, Enum
        {
            DbSettings isolated = settings.Clone(DbName, "traceAddressIndex");
            isolated.PersistRepairMarkerUntilAcknowledged = true;
            IColumnsDb<T> db = inner.CreateColumnsDb<T>(isolated);
            Database = (IColumnsDb<LogIndexColumns>)(object)db;
            return db;
        }
    }
}
