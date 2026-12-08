// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ServiceStopper;
using Nethermind.Db;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using static Nethermind.JsonRpc.TraceStore.Ots.PackedHistoryDb;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Combines an append-only finalized PK64 index with a durable, block-hash-keyed recent tail.</summary>
/// <remarks>Only main-processing validation stages records. Canonical adoption selects records; finality alone permits packed publication.</remarks>
internal sealed class PackedHistory : IStoppableService, IAsyncDisposable
{
    internal const string WriterSwitch = "Nethermind.Experimental.OtsPackedHistoryWriter";
    internal const string FinalizedDbName = "OtsPackedHistoryFinalized";
    private const int MaxAncestryHeaders = 131072;
    private readonly IDbFactory _factory;
    private readonly IBlockTree _blocks;
    private readonly bool _writer;
    private readonly PackedHistoryReader? _base;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private PackedHistoryFinalizedIndex? _finalized;
    private PackedHistoryPendingBlocks? _pending;
    private PackedHistoryFinalizedIndex Finalized => _finalized ?? throw new InvalidOperationException("Packed history is not open");
    private PackedHistoryPendingBlocks Pending => _pending ?? throw new InvalidOperationException("Packed history is not open");
    private readonly Dictionary<ulong, BlockHeader> _chain = [];
    private readonly SortedDictionary<int, BlockHeader> _tail = [];
    private Hash256? _chainHead;
    private TraceAddressIndex.Checkpoint? _coverage;
    private Task _worker = Task.CompletedTask;
    private Task? _disposal;
    private bool _started, _stopped, _invalid, _capacityPaused;

    internal static bool WriterEnabled => AppContext.TryGetSwitch(WriterSwitch, out bool enabled) && enabled;
    internal static bool Configured => WriterEnabled || AppContext.GetData(PackedHistoryReader.PathSetting) is not null;

    internal PackedHistory(IDbFactory factory, IBlockTree blocks, ITraceStoreConfig config, ILogManager logs,
        bool writer, string? packedPath = null)
    {
        if (config.AddressIndexReset || TraceAddressIndex.ExperimentalPositionsEnabled || config.AddressIndexFromBlock != 1)
            throw new ArgumentException("Packed history requires start=1, reset=false and the P1 switch off.", nameof(config));
        if (packedPath is null && AppContext.GetData(PackedHistoryReader.PathSetting) is { } setting)
            packedPath = setting as string ?? throw new ArgumentException("Packed history path must be a string.");
        _factory = factory;
        _blocks = blocks;
        _writer = writer;
        _logger = logs.GetClassLogger<PackedHistory>();
        if (packedPath is not null) _base = new(packedPath);
        if (!writer && _base is null) throw new ArgumentException("Packed history needs a writer or an immutable base.");
    }

    internal TraceAddressIndex.Checkpoint? FinalizedCoverage { get { lock (_gate) return _finalized?.Current ?? _base?.Coverage; } }
    internal TraceAddressIndex.Checkpoint? Coverage { get { lock (_gate) return _coverage; } }
    internal (int Records, long Bytes, int CanonicalBlocks) TailStatus
    {
        get { lock (_gate) return (_pending?.Count ?? 0, _pending?.Bytes ?? 0, _tail.Count); }
    }

    private bool Open()
    {
        if (!_writer || _blocks.Head is null) return false;
        if (_finalized is not null) return true;
        TraceAddressIndex.Checkpoint anchor = _base?.Coverage ?? new(0, 0, _blocks.GenesisHash, _blocks.GenesisHash);
        Require(_blocks.GenesisHash == anchor.Genesis, "Packed history genesis changed");
        PackedHistoryFinalizedIndex finalized = new(_factory.CreateColumnsDb<PackedHistoryFinalizedColumns>(
            new(FinalizedDbName, "otsPackedHistoryFinalized") { PersistRepairMarkerUntilAcknowledged = true }), anchor);
        try
        {
            _pending = new(_factory.CreateDb(new(PackedHistoryPendingBlocks.DbName, "otsPackedHistoryTail")
                { PersistRepairMarkerUntilAcknowledged = true }), anchor);
            _finalized = finalized;
        }
        catch { finalized.Dispose(); throw; }
        return true;
    }

    /// <summary>Durably stages only a successfully validated main execution, before branch state commit.</summary>
    internal void StageProcessedBlock(Block block, Dictionary<Address, HashSet<int>> groups, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            CheckUsable();
            Require(_writer, "Packed history is read-only");
            if (block.IsGenesis || _base is not null && block.Number <= (ulong)_base.Coverage.To) return;
            try
            {
                Require(Open(), "Canonical genesis is unavailable");
                // Already finalized executions need not be retained, but cannot contradict published identities.
                if (block.Number <= (ulong)Finalized.Current.To)
                {
                    Require(_blocks.FindBlockHash(block.Number) == block.Hash, "Processed block contradicts finalized history");
                    return;
                }
                Pending.Stage(block, groups, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && _pending?.IsPoisoned != true) { throw; }
            catch (PackedHistoryPendingBlocks.CapacityException) { throw; }
            catch { _invalid = true; throw; }
        }
    }

    /// <summary>Refreshes canonical tail coverage and durably publishes at most one proven finalized block.</summary>
    /// <remarks>Deterministic test/benchmark drain entry point; returns true only when the packed checkpoint advances.</remarks>
    internal bool BuildNext(CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            CheckUsable();
            try
            {
                if (!Open()) return false;
                if (!Refresh(ct)) return false;
                BlockHeader? target = Finality(ct);
                TraceAddressIndex.Checkpoint current = Finalized.Current;
                // This is safe even after a crash between packed sync and pruning.
                Pending.Prune(current.To, ct);
                if (target is null || target.Number <= (ulong)current.To) return false;
                int next = checked(current.To + 1);
                if (!_tail.TryGetValue(next, out BlockHeader? staged)) return false;
                Block block = _blocks.FindBlock(RequiredHash(staged), BlockTreeLookupOptions.None) ?? throw new InvalidDataException("Certified tail block disappeared");
                Dictionary<Address, HashSet<int>> groups = Pending.Read(block, ct)
                    ?? throw new InvalidDataException("Certified tail record disappeared");
                if (_blocks.Head?.Hash != _chainHead || _blocks.FinalizedHash != target.Hash) return false;
                Finalized.Append(block, groups, ct);
                _capacityPaused = false;
                _tail.Remove(next);
                _chain.Remove((ulong)next);
                Pending.Prune(next, ct);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && _pending?.IsPoisoned != true && _finalized?.IsPoisoned != true) { throw; }
            catch (PackedHistoryFinalizedIndex.CapacityException)
            {
                if (!_capacityPaused && _logger.IsWarn) _logger.Warn("Finalized packed append is at its atomic batch limit; durable recent tail remains available.");
                _capacityPaused = true;
                return false;
            }
            catch { _invalid = true; throw; }
        }
    }

    private bool Refresh(CancellationToken ct)
    {
        if (_blocks.Head is not { Hash: { } hash } head) return false;
        TraceAddressIndex.Checkpoint current = Finalized.Current;
        TraceAddressIndex.Checkpoint observed = Finalized.ObservedFinality;
        Require(_blocks.GenesisHash == current.Genesis, "Packed history genesis changed");
        Require(head.Number >= (ulong)observed.To, "Canonical head regressed below durably observed finality");
        if (head.Number - (ulong)current.To > MaxAncestryHeaders) return false;
        if (_chainHead != hash)
        {
            List<BlockHeader> suffix = [];
            BlockHeader cursor = head.Header;
            while (cursor.Number > (ulong)current.To)
            {
                ct.ThrowIfCancellationRequested();
                if (_chain.TryGetValue(cursor.Number, out BlockHeader? known) && known.Hash == cursor.Hash) break;
                suffix.Add(cursor);
                if (cursor.ParentHash is not { } parentHash || _blocks.FindHeader(parentHash, BlockTreeLookupOptions.None) is not { } parent
                    || parent.Hash != parentHash || parent.Number + 1 != cursor.Number) return false;
                cursor = parent;
            }
            if (cursor.Number == (ulong)current.To) Require(cursor.Hash == current.Hash, "Canonical ancestry crosses finalized checkpoint");
            List<ulong> remove = [];
            foreach (ulong number in _chain.Keys)
                if (number > cursor.Number || number <= (ulong)current.To) remove.Add(number);
            foreach (ulong number in remove) _chain.Remove(number);
            foreach (BlockHeader header in suffix) _chain.Add(header.Number, header);
            _chainHead = hash;
            List<int> displaced = [];
            foreach ((int number, BlockHeader block) in _tail)
                if (number <= current.To || !_chain.TryGetValue((ulong)number, out BlockHeader? header) || header.Hash != block.Hash) displaced.Add(number);
            foreach (int number in displaced) _tail.Remove(number);
        }
        if (observed.To > current.To)
        {
            if (!_chain.TryGetValue((ulong)observed.To, out BlockHeader? finalized)) return false;
            Require(finalized.Hash == observed.Hash, "Canonical ancestry crosses durably observed finality");
        }
        int through = current.To;
        Hash256 terminal = current.Hash;
        while ((ulong)through < head.Number && through < int.MaxValue - 1)
        {
            ct.ThrowIfCancellationRequested();
            int next = through + 1;
            if (!_chain.TryGetValue((ulong)next, out BlockHeader? header)) return false;
            Require(header.ParentHash == terminal, "Nonconsecutive canonical tail");
            if (!_tail.ContainsKey(next))
            {
                Block? block = _blocks.FindBlock(RequiredHash(header), BlockTreeLookupOptions.None);
                if (block is null || block.Hash != header.Hash || block.Number != (ulong)next || !Pending.ContainsValidated(block, ct)) break;
                _tail.Add(next, header);
            }
            through = next;
            terminal = RequiredHash(header);
        }
        _coverage = through == 0 ? null : new(_base?.Coverage.From ?? 1, through, current.Genesis, terminal);
        return _blocks.Head?.Hash == hash;
    }

    private BlockHeader? Finality(CancellationToken ct)
    {
        Hash256? signal = _blocks.FinalizedHash;
        if (signal is null || signal == Keccak.Zero) return null;
        BlockHeader? target = _blocks.FindHeader(signal, BlockTreeLookupOptions.None);
        if (target is null) return null;
        Require(target.Hash == signal, "Finality header identity mismatch");
        TraceAddressIndex.Checkpoint current = Finalized.Current;
        if (target.Number < (ulong)current.To)
        {
            // An immutable base can predate the node's first populated finality signal.
            Require(current.To == (_base?.Coverage.To ?? 0) && Finalized.ObservedFinality == current,
                "Finality regressed below published checkpoint or durable watermark");
            if ((ulong)current.To - target.Number > MaxAncestryHeaders) return null;
            BlockHeader? ancestor = _blocks.FindHeader(current.Hash, BlockTreeLookupOptions.None);
            while (ancestor is not null && ancestor.Number > target.Number)
            {
                ct.ThrowIfCancellationRequested();
                BlockHeader? parent = ancestor.ParentHash is { } parentHash ? _blocks.FindHeader(parentHash, BlockTreeLookupOptions.None) : null;
                if (parent is null || parent.Hash != ancestor.ParentHash || parent.Number + 1 != ancestor.Number) return null;
                ancestor = parent;
            }
            if (ancestor is not null) Require(ancestor.Number == target.Number && ancestor.Hash == signal, "Finality contradicts immutable anchor ancestry");
            return null;
        }
        Hash256? canonical = target.Number == (ulong)current.To ? current.Hash
            : _chain.TryGetValue(target.Number, out BlockHeader? header) ? header.Hash : null;
        if (canonical is null) return null;
        Require(canonical == signal, "Finality signal contradicts canonical ancestry");
        Finalized.ObserveFinality(target, ct);
        return target;
    }

    internal SearchResult<TraceAddressIndex.Candidates>? FindCandidates(Address address, ulong from, ulong to, bool backwards, int pageSize, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (_stopped || _invalid) return new("Packed history is stopped or unavailable.", ErrorCodes.ResourceUnavailable);
                if (!_writer)
                    return _base is null || from > (ulong)_base.Coverage.To || to < (ulong)_base.Coverage.From
                        ? null : new(_base.Find(address, from, to, backwards, pageSize, _blocks, ct));
                if (!Open() || !Refresh(ct)) return new("Canonical packed history ancestry is unavailable.", ErrorCodes.ResourceUnavailable);
                _ = Finality(ct);
                TraceAddressIndex.Checkpoint current = Finalized.Current;
                TraceAddressIndex.Candidates? frozen = _base is null || from > (ulong)_base.Coverage.To || to < (ulong)_base.Coverage.From
                    ? null : _base.Find(address, from, to, backwards, pageSize, _blocks, ct);
                TraceAddressIndex.Candidates? published = Finalized.Find(address, from, to, backwards, pageSize, _blocks, ct);
                TraceAddressIndex.Candidates? recent = Tail(address, from, to, backwards, pageSize, current, ct);
                TraceAddressIndex.Candidates? result = Merge(Merge(frozen, published, backwards, pageSize), recent, backwards, pageSize);
                if (_blocks.Head?.Hash != _chainHead) return new("Canonical chain changed during packed history search.", ErrorCodes.ResourceUnavailable);
                return result is null ? null : new(result);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or OverflowException)
            {
                _invalid = true;
                if (_logger.IsError) _logger.Error("Packed history failed closed; recover the owned index databases before restarting.", error);
                return new("Packed history validation failed.", ErrorCodes.ResourceUnavailable);
            }
        }
    }

    private TraceAddressIndex.Candidates? Tail(Address address, ulong from, ulong to, bool backwards, int pageSize,
        TraceAddressIndex.Checkpoint current, CancellationToken ct)
    {
        if (_coverage is not { } coverage || coverage.To <= current.To || from > (ulong)coverage.To || to <= (ulong)current.To) return null;
        List<int> numbers = [];
        List<Hash256> hashes = [];
        List<int[]> positions = [];
        int matched = 0;
        bool lookahead = false;
        int lower = (int)Math.Max(from, (ulong)current.To + 1), upper = (int)Math.Min(to, (ulong)coverage.To);
        for (int number = backwards ? upper : lower; number >= lower && number <= upper; number += backwards ? -1 : 1)
        {
            ct.ThrowIfCancellationRequested();
            Block block = _blocks.FindBlock(RequiredHash(_tail[number]), BlockTreeLookupOptions.None) ?? throw new InvalidDataException("Certified tail block disappeared");
            int[] selected = Pending.FindPositions(block, address, ct);
            if (selected.Length == 0) continue;
            if (backwards) Array.Reverse(selected);
            numbers.Add(number); hashes.Add(RequiredHash(block.Header)); positions.Add(selected);
            if (lookahead) break;
            matched += selected.Length;
            lookahead = matched >= pageSize;
        }
        return new(new(current.To + 1, coverage.To, coverage.Genesis, coverage.Hash), numbers.ToArray(), hashes.ToArray(), current.Hash, positions.ToArray());
    }

    private static TraceAddressIndex.Candidates? Merge(TraceAddressIndex.Candidates? first, TraceAddressIndex.Candidates? second, bool backwards, int pageSize)
    {
        if (first is null) return second;
        if (second is null) return first;
        Require(first.Coverage.To + 1 == second.Coverage.From && first.Coverage.Hash == second.FirstParent
            && first.Coverage.Genesis == second.Coverage.Genesis, "Packed history coverage gap");
        List<int> numbers = [];
        List<Hash256> hashes = [];
        List<int[]> positions = [];
        int matched = 0;
        bool lookahead = false;
        foreach (TraceAddressIndex.Candidates source in backwards ? new[] { second, first } : new[] { first, second })
        {
            int[][] selected = source.Positions ?? throw new InvalidDataException("Missing packed positions");
            for (int i = 0; i < source.Blocks.Length; i++)
            {
                numbers.Add(source.Blocks[i]); hashes.Add(source.Hashes[i]); positions.Add(selected[i]);
                if (lookahead) return Result();
                matched += selected[i].Length;
                lookahead = matched >= pageSize;
            }
        }
        return Result();
        TraceAddressIndex.Candidates Result() => new(new(first.Coverage.From, second.Coverage.To, first.Coverage.Genesis, second.Coverage.Hash),
            numbers.ToArray(), hashes.ToArray(), first.FirstParent, positions.ToArray());
    }

    internal bool IsCanonical(TraceAddressIndex.Checkpoint coverage)
    {
        lock (_gate) return !_stopped && !_invalid && _blocks.GenesisHash == coverage.Genesis
            && _blocks.FindBlockHash((ulong)coverage.To) == coverage.Hash;
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_started || _stopped || !_writer) return;
            _started = true;
            _worker = Task.Run(RunAsync);
        }
    }
    private async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                int built = 0;
                while (built < 64 && BuildNext(_stop.Token)) built++;
                if (built == 64) await Task.Yield();
                else await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            lock (_gate) _invalid = true;
            if (_logger.IsError) _logger.Error("Finalized packed history builder failed closed.", error);
        }
    }
    private static Hash256 RequiredHash(BlockHeader header) => header.Hash ?? throw new InvalidDataException("Missing packed block hash");

    private void CheckUsable()
    {
        ObjectDisposedException.ThrowIf(_stopped, this);
        Require(!_invalid, "Packed history is unavailable after a validation or durability failure");
    }
    public Task StopAsync()
    {
        lock (_gate)
        {
            if (!_stopped) { _stopped = true; _stop.Cancel(); }
            return _worker;
        }
    }
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposal ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        await StopAsync();
        lock (_gate)
        {
            try { _pending?.Dispose(); }
            finally
            {
                try { _finalized?.Dispose(); }
                finally
                {
                    try { _base?.Dispose(); }
                    finally { _stop.Dispose(); _tail.Clear(); _chain.Clear(); }
                }
            }
        }
    }
}
