// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ServiceStopper;
using Nethermind.Db;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using static Nethermind.JsonRpc.TraceStore.Ots.PackedHistoryDb;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Combines an append-only finalized PK64 index with a state-recovery-coordinated recent tail.</summary>
/// <remarks>Only main-processing validation stages records. Canonical adoption selects records; finality alone permits packed publication.</remarks>
internal sealed class PackedHistory : IStoppableService, IAsyncDisposable
{
    internal const string WriterSwitch = "Nethermind.Experimental.OtsPackedHistoryWriter";
    internal const string FinalizedDbName = "OtsPackedHistoryFinalized";
    private const int MaxAncestryHeaders = PackedHistoryPendingBlocks.MaxBlocks;
    private readonly IDbFactory _factory;
    private readonly IBlockTree _blocks;
    private readonly bool _writer;
    private readonly PackedHistoryReader? _base;
    private readonly ILogger _logger;
    private readonly Lock _gate;
    private readonly PackedHistoryRecovery? _recovery;
    private readonly int _from;
    private readonly Dictionary<Address, SortedList<int, int[]>> _recent = [];
    private readonly Dictionary<Hash256, AncestryProof> _proofs = [];
    private bool _proofProgress;
    private sealed class AncestryProof(BlockHeader descendant)
    {
        internal readonly SortedList<ulong, BlockHeader> Sparse = new() { [descendant.Number] = descendant };
        internal readonly SortedList<ulong, Hash256> Recent = [];
        internal readonly HashSet<Hash256> Verified = [];
        internal readonly Queue<Hash256> VerifiedOrder = [];
        internal ulong Stride = 4096;
        internal BlockHeader Cursor = descendant;
    }
    private readonly Dictionary<int, Address[]> _tailAddresses = [];
    private bool _publishing;
    private long _stageVersion, _refreshedVersion = -1;
    private long _peakFinalizedEncodedBytes, _thresholdTriggers, _capacityTriggers, _forcedTriggers;
    private int _certifiedTo;
    internal readonly record struct BufferSnapshot(int UnfinalizedCanonicalBlocks, long UnfinalizedCanonicalEncodedBytes,
        int FinalizedNotPackedCanonicalBlocks, long FinalizedNotPackedCanonicalEncodedBytes,
        int RetainedRecords, long RetainedEncodedBytes, int DurableRecords, long DurableEncodedBytes,
        int UncheckpointedRamRecords, long UncheckpointedRamEncodedBytes, long PeakFinalizedCanonicalEncodedBytes,
        long ThresholdTriggers, long CapacityTriggers, long ForcedTriggers);
    internal long AncestryHeadersRead { get; private set; }
    internal long PublishedBatches { get; private set; }
    internal long PublishedBlocks { get; private set; }
    internal bool RamCoordinated => _recovery?.Coordinated == true;
    internal void CheckpointReusableState() => _recovery?.CheckpointReusableState();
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
    private Task? _stopping, _disposal;
    private bool _started, _stopped, _invalid, _capacityPaused;

    internal static bool WriterEnabled => PackedHistoryRecovery.Enabled || AppContext.TryGetSwitch(WriterSwitch, out bool enabled) && enabled;
    internal static bool Configured => WriterEnabled || AppContext.GetData(PackedHistoryReader.PathSetting) is not null;

    internal PackedHistory(IDbFactory factory, IBlockTree blocks, ITraceStoreConfig config, ILogManager logs,
        bool writer, string? packedPath = null, PackedHistoryRecovery? recovery = null)
    {
        if (config.AddressIndexReset || TraceAddressIndex.ExperimentalPositionsEnabled || config.AddressIndexFromBlock < 1 || config.AddressIndexFromBlock == int.MaxValue)
            throw new ArgumentException("Packed history requires a positive start below Int32.MaxValue, reset=false and the P1 switch off.", nameof(config));
        _from = config.AddressIndexFromBlock;
        _recovery = recovery;
        _gate = recovery?.Gate ?? new();
        if (packedPath is null && AppContext.GetData(PackedHistoryReader.PathSetting) is { } setting)
            packedPath = setting as string ?? throw new ArgumentException("Packed history path must be a string.");
        _factory = factory;
        _blocks = blocks;
        _writer = writer;
        _logger = logs.GetClassLogger<PackedHistory>();
        if (packedPath is not null)
        {
            _base = new(packedPath);
            if (_from != 1) { _base.Dispose(); throw new ArgumentException("Explicit partial starts cannot adopt an immutable base.", nameof(config)); }
        }
        if (!writer && _base is null) throw new ArgumentException("Packed history needs a writer or an immutable base.");
    }

    internal TraceAddressIndex.Checkpoint? FinalizedCoverage
    {
        get { lock (_gate) return _from > 1 ? _finalized?.Coverage : _finalized?.Current ?? _base?.Coverage; }
    }
    internal TraceAddressIndex.Checkpoint? Coverage { get { lock (_gate) return _coverage; } }
    internal (int Records, long Bytes, int CanonicalBlocks) TailStatus
    {
        get { lock (_gate) return (_pending?.Count ?? 0, _pending?.Bytes ?? 0, _tail.Count); }
    }

    internal BufferSnapshot BufferStatus { get { lock (_gate) return SnapshotBuffers(); } }

    private BufferSnapshot SnapshotBuffers()
    {
        int recent = 0, finalized = 0;
        long recentBytes = 0, finalizedBytes = 0;
        foreach ((int number, BlockHeader header) in _tail)
        {
            int bytes = Pending.RecordBytes(RequiredHash(header));
            if (number <= _certifiedTo) { finalized++; finalizedBytes += bytes; }
            else { recent++; recentBytes += bytes; }
        }
        return new(recent, recentBytes, finalized, finalizedBytes, _pending?.Count ?? 0, _pending?.Bytes ?? 0,
            _pending?.DurableRecords ?? 0, _pending?.DurableBytes ?? 0, _pending?.UncheckpointedRecords ?? 0,
            _pending?.UncheckpointedBytes ?? 0, Math.Max(_peakFinalizedEncodedBytes, finalizedBytes),
            _thresholdTriggers, _capacityTriggers, _forcedTriggers);
    }

    private bool Open()
    {
        if (!_writer || _blocks.Head is null) return false;
        if (_finalized is not null) return true;
        Hash256 parent = _from == 1 ? _blocks.GenesisHash : _blocks.FindBlockHash((ulong)_from - 1)
            ?? throw new InvalidDataException("Explicit packed start requires its canonical parent header");
        Require(_blocks.FindHeader(parent, BlockTreeLookupOptions.None) is { } header && header.Number == (ulong)_from - 1
            && header.Hash == parent, "Packed start parent identity is unavailable");
        TraceAddressIndex.Checkpoint anchor = _base?.Coverage ?? new(_from - 1, _from - 1, _blocks.GenesisHash, parent);
        Require(_blocks.GenesisHash == anchor.Genesis, "Packed history genesis changed");
        PackedHistoryFinalizedIndex finalized = new(_factory.CreateColumnsDb<PackedHistoryFinalizedColumns>(
            new(FinalizedDbName, "otsPackedHistoryFinalized") { PersistRepairMarkerUntilAcknowledged = true }), anchor);
        try
        {
            _pending = _recovery?.Open(anchor) ?? new(_factory.CreateDb(new(PackedHistoryPendingBlocks.DbName, "otsPackedHistoryTail")
            { PersistRepairMarkerUntilAcknowledged = true }), anchor);
            _finalized = finalized;
            _certifiedTo = finalized.ExecutedFinality.To;
        }
        catch { finalized.Dispose(); throw; }
        return true;
    }

    /// <summary>Stages only a successfully validated main execution, before branch state commit.</summary>
    internal void StageProcessedBlock(Block block, Dictionary<Address, HashSet<int>> groups, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            CheckUsable();
            Require(_writer, "Packed history is read-only");
            if (block.Number < (ulong)_from || _base is not null && block.Number <= (ulong)_base.Coverage.To) return;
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
                _stageVersion++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && _pending?.IsPoisoned != true) { throw; }
            catch (PackedHistoryPendingBlocks.CapacityException) { throw; }
            catch { _invalid = true; throw; }
        }
    }

    /// <summary>Refreshes canonical coverage and publishes a proven finalized batch when its buffer target is met.</summary>
    /// <remarks>Deterministic test/benchmark drain entry point; returns true only when the packed checkpoint advances.</remarks>
    internal bool BuildNext(CancellationToken ct) => BuildNextCore(ct, force: false);

    internal bool FlushBuffered(CancellationToken ct) => BuildNextCore(ct, force: true);

    private bool BuildNextCore(CancellationToken ct, bool force, bool shutdown = false)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!shutdown) CheckUsable();
            try
            {
                BlockHeader? target;
                if (shutdown)
                {
                    if (!_writer || _invalid || _finalized is null || _pending is null || _coverage is not { } coverage
                        || _blocks.Head?.Hash != _chainHead) return false;
                    // Shutdown consumes only the already certified canonical suffix: no new finality proof or replay.
                    _tail.TryGetValue(Math.Min(_certifiedTo, coverage.To), out target);
                }
                else
                {
                    if (!Open()) return false;
                    if (!Refresh(ct)) return false;
                    target = Finality(ct);
                }
                TraceAddressIndex.Checkpoint current = Finalized.Current;
                // This is safe even after a crash between packed sync and pruning.
                Pending.Prune(current.To, ct);
                if (target is null || target.Number <= (ulong)current.To) return false;
                int next = checked(current.To + 1);
                if (!_tail.TryGetValue(next, out BlockHeader? staged)) return false;
                if (RamCoordinated)
                {
                    long buffered = 0;
                    foreach ((int number, BlockHeader retained) in _tail)
                    {
                        if ((ulong)number > target.Number) break;
                        buffered += Pending.RecordBytes(RequiredHash(retained));
                    }
                    _peakFinalizedEncodedBytes = Math.Max(_peakFinalizedEncodedBytes, buffered);
                    if (!_publishing)
                    {
                        bool threshold = buffered >= (_recovery?.FinalizedBufferBytes ?? long.MaxValue);
                        if (!force && !threshold && !Pending.UnderPressure) return false;
                        if (force) _forcedTriggers++;
                        else if (threshold) _thresholdTriggers++;
                        else _capacityTriggers++;
                        _publishing = true;
                    }
                }
                Block block = _blocks.FindBlock(RequiredHash(staged), BlockTreeLookupOptions.None) ?? throw new InvalidDataException("Certified tail block disappeared");
                Require(block.Hash == staged.Hash && block.ParentHash == staged.ParentHash && block.Number == staged.Number,
                    "Certified tail block identity changed");
                Dictionary<Address, HashSet<int>> groups = Pending.Read(block, ct)
                    ?? throw new InvalidDataException("Certified tail record disappeared");
                List<(BlockHeader Header, int TransactionCount, Dictionary<Address, HashSet<int>> Groups)> batch = [(block.Header, block.Transactions.Length, groups)];
                if (RamCoordinated)
                {
                    long inputBytes = Pending.RecordBytes(RequiredHash(staged));
                    for (int number = next + 1; batch.Count < 1024 && (ulong)number <= target.Number; number++)
                    {
                        if (!_tail.TryGetValue(number, out BlockHeader? retained)) break;
                        long bytes = Pending.RecordBytes(RequiredHash(retained));
                        if (inputBytes + bytes > 16 * 1024 * 1024) break;
                        Block retainedBlock = _blocks.FindBlock(RequiredHash(retained), BlockTreeLookupOptions.None)
                            ?? throw new InvalidDataException("Certified tail block disappeared");
                        Require(retainedBlock.Hash == retained.Hash && retainedBlock.ParentHash == retained.ParentHash && retainedBlock.Number == retained.Number,
                            "Certified tail block identity changed");
                        Dictionary<Address, HashSet<int>> retainedGroups = Pending.Read(retainedBlock, ct)
                            ?? throw new InvalidDataException("Certified tail record disappeared");
                        batch.Add((retainedBlock.Header, retainedBlock.Transactions.Length, retainedGroups));
                        inputBytes += bytes;
                    }
                }
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_blocks.Head?.Hash != _chainHead) return false;
                    if (shutdown)
                        foreach ((BlockHeader selected, _, _) in batch)
                            if (_blocks.FindBlockHash(selected.Number) != selected.Hash) return false;
                    try
                    {
                        Finalized.AppendBatch(batch, ct);
                        break;
                    }
                    catch (PackedHistoryFinalizedIndex.CapacityException) when (!Finalized.IsPoisoned && batch.Count > 1)
                    {
                        // Capacity is checked before commit; reuse a smaller prepared consecutive prefix, never retry a failed native write.
                        int count = batch.Count / 2;
                        batch.RemoveRange(count, batch.Count - count);
                    }
                }
                PublishedBatches++;
                PublishedBlocks += batch.Count;
                _capacityPaused = false;
                foreach ((BlockHeader published, _, _) in batch)
                {
                    RemoveTail((int)published.Number);
                    _chain.Remove(published.Number);
                }
                Pending.Prune(Finalized.Current.To, ct);
                _publishing = Finalized.Current.To < (int)target.Number;
                if (_logger.IsDebug && (PublishedBatches & (PublishedBatches - 1)) == 0)
                    _logger.Debug($"PK64 publication: batches={PublishedBatches}, blocks={PublishedBlocks}, checkpoint={Finalized.Current.To}, tailRecords={Pending.Count}, tailBytes={Pending.Bytes}.");
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && _pending?.IsPoisoned != true && _finalized?.IsPoisoned != true) { throw; }
            catch (PackedHistoryFinalizedIndex.CapacityException) when (_finalized?.IsPoisoned == false)
            {
                ct.ThrowIfCancellationRequested();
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
        TraceAddressIndex.Checkpoint executed = Finalized.ExecutedFinality;
        if (head.Number < (ulong)executed.To)
        {
            BlockHeader? saved = _blocks.FindHeader(executed.Hash, BlockTreeLookupOptions.None);
            if (saved is null || !ProveAncestor(saved, head.Header, ct)) return false;
            // Normal state startup can rewind below both observed finality and packed publication.
            // MAIN replay regenerates the missing RAM records; this worker must not request extra execution.
            _coverage = null;
            return false;
        }
        if (observed.To > current.To && head.Number < (ulong)observed.To)
        {
            BlockHeader? observedHeader = _blocks.FindHeader(observed.Hash, BlockTreeLookupOptions.None);
            if (observedHeader is null || !ProveAncestor(observedHeader, head.Header, ct)) return false;
        }
        if (head.Number - (ulong)current.To > MaxAncestryHeaders) return false;
        bool changed = _chainHead != hash;
        TraceAddressIndex.Checkpoint? extension = null;
        if (changed)
        {
            List<BlockHeader> suffix = [];
            BlockHeader cursor = head.Header;
            while (cursor.Number > (ulong)current.To)
            {
                ct.ThrowIfCancellationRequested();
                if (_chain.TryGetValue(cursor.Number, out BlockHeader? known) && known.Hash == cursor.Hash) break;
                suffix.Add(cursor);
                if (_coverage is { } covered && covered.To >= current.To && covered.Hash == _chainHead
                    && cursor.Number == (ulong)covered.To + 1 && cursor.ParentHash == covered.Hash
                    && _chain.TryGetValue((ulong)covered.To, out BlockHeader? anchor) && anchor.Hash == covered.Hash
                    && _tail.TryGetValue(covered.To, out BlockHeader? retained) && retained.Hash == covered.Hash)
                {
                    extension = covered;
                    cursor = anchor;
                    break;
                }
                if (cursor.ParentHash is not { } parentHash || _blocks.FindHeader(parentHash, BlockTreeLookupOptions.None) is not { } parent
                    || parent.Hash != parentHash || parent.Number + 1 != cursor.Number) return false;
                cursor = parent;
            }
            if (cursor.Number == (ulong)current.To) Require(cursor.Hash == current.Hash, "Canonical ancestry crosses finalized checkpoint");
            if (extension is null)
            {
                List<ulong> remove = [];
                foreach (ulong number in _chain.Keys)
                    if (number > cursor.Number || number <= (ulong)current.To) remove.Add(number);
                foreach (ulong number in remove) _chain.Remove(number);
            }
            foreach (BlockHeader header in suffix) _chain.Add(header.Number, header);
            _chainHead = hash;
            if (extension is null)
            {
                List<int> displaced = [];
                foreach ((int number, BlockHeader block) in _tail)
                    if (number <= current.To || !_chain.TryGetValue((ulong)number, out BlockHeader? header) || header.Hash != block.Hash) displaced.Add(number);
                foreach (int number in displaced) RemoveTail(number);
            }
        }
        if (executed.To > current.To)
        {
            if (!_chain.TryGetValue((ulong)executed.To, out BlockHeader? finalized)) return false;
            Require(finalized.Hash == executed.Hash, "Canonical ancestry crosses durably observed finality");
        }
        if (!changed && _refreshedVersion == _stageVersion) return _blocks.Head?.Hash == hash;
        int through = extension?.To ?? current.To;
        Hash256 terminal = extension?.Hash ?? current.Hash;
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
                Dictionary<Address, HashSet<int>> groups = Pending.Read(block, ct) ?? throw new InvalidDataException("Validated tail disappeared");
                Address[] addresses = new Address[groups.Count];
                int i = 0;
                foreach ((Address address, HashSet<int> positions) in groups)
                {
                    if (!_recent.TryGetValue(address, out SortedList<int, int[]>? postings)) _recent.Add(address, postings = []);
                    int[] sorted = new int[positions.Count];
                    positions.CopyTo(sorted);
                    Array.Sort(sorted);
                    postings.Add(next, sorted);
                    addresses[i++] = address;
                }
                _tailAddresses.Add(next, addresses);
                _tail.Add(next, header);
            }
            through = next;
            terminal = RequiredHash(header);
        }
        _coverage = through < _from ? null : new(_base?.Coverage.From ?? _from, through, current.Genesis, terminal);
        _refreshedVersion = _stageVersion;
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
            Require(current.To == (_base?.Coverage.To ?? _from - 1) && Finalized.ObservedFinality == current && !Finalized.HasObservedSignal,
                "Finality regressed below published checkpoint or durable watermark");
            BlockHeader? anchor = _blocks.FindHeader(current.Hash, BlockTreeLookupOptions.None);
            if (anchor is not null) _ = ProveAncestor(anchor, target, ct);
            return null;
        }
        TraceAddressIndex.Checkpoint observed = Finalized.ObservedFinality;
        Require(target.Number >= (ulong)observed.To, "Finality regressed below its durable watermark");
        if (target.Number == (ulong)observed.To) Require(target.Hash == observed.Hash, "Finality hash changed at its durable watermark");
        BlockHeader? head = _blocks.Head?.Header;
        if (head is null) return null;
        BlockHeader? certified;
        if (target.Number > head.Number)
        {
            if (!ProveAncestor(target, head, ct)) return null;
            certified = head;
        }
        else
        {
            Hash256? canonical = target.Number == (ulong)current.To ? current.Hash
                : _chain.TryGetValue(target.Number, out BlockHeader? header) ? header.Hash : null;
            if (canonical is null) return null;
            Require(canonical == signal, "Finality signal contradicts canonical ancestry");
            certified = target;
        }
        // A future signal must also descend from independently observed finality, not just the current head.
        if (observed.To > current.To)
        {
            BlockHeader? previous = _blocks.FindHeader(observed.Hash, BlockTreeLookupOptions.None);
            if (previous is null || !ProveAncestor(target, previous, ct)) return null;
        }
        if (_blocks.FinalizedHash != signal || _blocks.Head?.Hash != _chainHead) return null;
        Finalized.ObserveFinality(target, ct, certified);
        _certifiedTo = Finalized.ExecutedFinality.To;
        return certified;
    }

    private bool ProveAncestor(BlockHeader descendant, BlockHeader ancestor, CancellationToken ct)
    {
        Require(descendant.Number >= ancestor.Number, "Finality ancestry regressed");
        Hash256 key = RequiredHash(descendant), expected = RequiredHash(ancestor);
        if (!_proofs.TryGetValue(key, out AncestryProof? proof))
        {
            if (_proofs.Count >= 4) _proofs.Clear();
            _proofs.Add(key, proof = new(descendant));
        }
        if (proof.Verified.Contains(expected)) return true;
        if (proof.Recent.TryGetValue(ancestor.Number, out Hash256? proven))
        {
            Require(proven == expected, "Finality contradicts previously proven ancestry");
            return true;
        }
        while (proof.Recent.Count > 0 && proof.Recent.Keys[0] < ancestor.Number) proof.Recent.RemoveAt(0);
        int lo = 0, hi = proof.Sparse.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (proof.Sparse.Keys[mid] < ancestor.Number) lo = mid + 1;
            else hi = mid;
        }
        BlockHeader cursor = proof.Sparse.Values[lo];
        if (proof.Cursor.Number >= ancestor.Number && proof.Cursor.Number < cursor.Number) cursor = proof.Cursor;
        for (int traversed = 0; cursor.Number > ancestor.Number && traversed < 4096; traversed++)
        {
            ct.ThrowIfCancellationRequested();
            if (cursor.ParentHash is not { } parentHash || _blocks.FindHeader(parentHash, BlockTreeLookupOptions.None) is not { } parent) return false;
            Require(parent.Hash == parentHash && parent.Number + 1 == cursor.Number, "Invalid finality ancestry link");
            cursor = parent;
            proof.Cursor = cursor;
            AncestryHeadersRead++;
            _proofProgress = true;
            proof.Recent[cursor.Number] = RequiredHash(cursor);
            if (proof.Recent.Count > 8192) proof.Recent.RemoveAt(proof.Recent.Count - 1);
            if ((descendant.Number - cursor.Number) % proof.Stride == 0)
            {
                proof.Sparse[cursor.Number] = cursor;
                if (proof.Sparse.Count >= 8192)
                {
                    proof.Stride *= 2;
                    for (int i = proof.Sparse.Count - 1; i >= 0; i--)
                        if ((descendant.Number - proof.Sparse.Keys[i]) % proof.Stride != 0) proof.Sparse.RemoveAt(i);
                }
            }
        }
        if (cursor.Number != ancestor.Number) return false;
        Require(cursor.Hash == expected, "Finality contradicts previously proven ancestry");
        if (proof.Verified.Count >= 16) proof.Verified.Remove(proof.VerifiedOrder.Dequeue());
        if (proof.Verified.Add(expected)) proof.VerifiedOrder.Enqueue(expected);
        return true;
    }

    private void RemoveTail(int number)
    {
        if (_tailAddresses.Remove(number, out Address[]? addresses))
            foreach (Address address in addresses)
            {
                SortedList<int, int[]> postings = _recent[address];
                postings.Remove(number);
                if (postings.Count == 0) _recent.Remove(address);
            }
        _tail.Remove(number);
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
        if (_recent.TryGetValue(address, out SortedList<int, int[]>? postings))
            for (int i = backwards ? postings.Count - 1 : 0; i >= 0 && i < postings.Count; i += backwards ? -1 : 1)
            {
                ct.ThrowIfCancellationRequested();
                int number = postings.Keys[i];
                if (number < lower || number > upper) continue;
                Block block = _blocks.FindBlock(RequiredHash(_tail[number]), BlockTreeLookupOptions.None) ?? throw new InvalidDataException("Certified tail block disappeared");
                Require(Pending.ContainsValidated(block, ct), "Certified tail record disappeared");
                int[] selected = (int[])postings.Values[i].Clone();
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

    internal bool IsBeforePartialStart(ulong number) => _from > 1 && number < (ulong)_from;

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
                bool proofProgress;
                lock (_gate) { proofProgress = _proofProgress; _proofProgress = false; }
                if (built == 64 || proofProgress) await Task.Yield();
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
            if (_stopping is not null) return _stopping;
            _stopped = true;
            _stop.Cancel();
            return _stopping = StopCoreAsync();
        }
    }
    private async Task StopCoreAsync()
    {
        long stopStarted = Stopwatch.GetTimestamp();
        await Task.Yield();
        await _worker;
        // Checked between atomic batches; a native WAL synchronization already in progress cannot be interrupted safely.
        using CancellationTokenSource budget = new(TimeSpan.FromSeconds(30));
        string outcome = "complete-proven-suffix";
        long before;
        lock (_gate) before = PublishedBlocks;
        try
        {
            lock (_gate)
            {
                if (_writer && !_invalid) _pending?.Checkpoint(budget.Token);
            }
            while (BuildNextCore(budget.Token, force: true, shutdown: true)) await Task.Yield();
            lock (_gate)
            {
                if (_invalid) outcome = "unavailable";
                else if (_finalized is not null && _certifiedTo > Finalized.Current.To) outcome = "paused";
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && _pending?.IsPoisoned != true && _finalized?.IsPoisoned != true)
        {
            outcome = "timeout";
        }
        catch (Exception error)
        {
            lock (_gate) _invalid = true;
            outcome = "failed";
            if (_logger.IsError) _logger.Error("PK64 shutdown drain failed closed; retained recovery records were not discarded.", error);
            throw;
        }
        finally
        {
            using Process process = Process.GetCurrentProcess();
            long processPeakWorkingSetBytes = process.PeakWorkingSet64;
            long sampledManagedBytes = GC.GetTotalMemory(false);
            lock (_gate)
            {
                BufferSnapshot buffers = SnapshotBuffers();
                string remaining = _finalized?.IsPoisoned == true ? "unavailable(poisoned)"
                    : $"{Math.Max(0, _certifiedTo - (_finalized?.Current.To ?? _certifiedTo))}";
                if (outcome != "complete-proven-suffix" && _logger.IsWarn)
                    _logger.Warn($"PK64 shutdown drain {outcome}: remainingCertifiedBlocks={remaining}, remainingEncodedPayloadBuffers={buffers}. Unfinished packing remains owed work.");
                if (_logger.IsInfo)
                    _logger.Info($"PK64 coordinator stopped: outcome={outcome}, stopElapsedMs={Stopwatch.GetElapsedTime(stopStarted).TotalMilliseconds:F3}, budgetSeconds=30, remainingCertifiedBlocks={remaining}, drainedBlocks={PublishedBlocks - before}, publishedBatches={PublishedBatches}, publishedBlocks={PublishedBlocks}, finalityCommits={_finalized?.FinalityCommits ?? 0}, checkpoints={_pending?.Checkpoints ?? 0}, ancestryHeaders={AncestryHeadersRead}, processPeakRssBytes={processPeakWorkingSetBytes}, sampledManagedBytes={sampledManagedBytes}, encodedPayloadBuffers={buffers}.");
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposal ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        try { await StopAsync(); }
        finally
        {
            lock (_gate)
            {
                try { if (_recovery is null) _pending?.Dispose(); }
                finally
                {
                    try { _finalized?.Dispose(); }
                    finally
                    {
                        try { _base?.Dispose(); }
                        finally { _stop.Dispose(); _tail.Clear(); _chain.Clear(); _recent.Clear(); _tailAddresses.Clear(); }
                    }
                }
            }
        }
    }
}
