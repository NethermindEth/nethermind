// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

internal sealed partial class NativeExecutionTables(NativeCallTree tree, ulong rollupId, NativeL1Tables? l1 = null,
    OperationsVersion version = OperationsVersion.V0)
{
    private readonly List<Entry> _entries = [];
    private readonly List<L2StaticExecutionEntry> _statics = [];
    private readonly List<Region> _regions = [];
    private readonly Stack<Row?> _l1Reads = new();
    private readonly Stack<Row?> _l2Reads = new();
    private readonly List<ValueHash256> _events = [];
    private Dictionary<ValueHash256, List<int>>? _sourcePositions;
    private Entry? _active;
    private Entry? _l1Active;
    private int _sourceCursor;
    private int _sourceSlot;

    private List<ValueHash256> Events => l1?.PendingEvents ?? _events;
    private ulong Origin => tree.Calls[tree.Roots[0]].Encoded.SourceRollupId;
    private Entry? Active(ulong chain) => chain == rollupId ? _active : _l1Active;
    private Stack<Row?> Reads(ulong chain) => chain == rollupId ? _l2Reads : _l1Reads;

    public ExecutionTable Outbound()
    {
        OpenL1(default, true, ReadOnlyMemory<byte>.Empty);
        foreach (int root in tree.Roots)
        {
            BeginRegion(root);
            NativeCallTree.Node call = tree.Calls[root];
            if (call.Encoded.IsStatic) ExecuteStatic(root);
            else ExecuteSource(root);
            CloseRegion(root);
        }
        CloseL1();
        return new ExecutionTable(Finish(), _statics.ToArray());
    }

    public L2ExecutionEntry[] Inbound()
    {
        int revertedUntil = 0;
        foreach (int root in tree.Roots)
        {
            NativeCallTree.Node call = tree.Calls[root];
            revertedUntil = Math.Max(revertedUntil, call.RevertEnd);
            if (call.Encoded.IsStatic)
            {
                ExecuteStatic(root);
                continue;
            }
            OpenL1(call.Hash, call.Result.Success, call.Result.ReturnData);
            if (root >= revertedUntil && call.Result.Success)
            {
                BeginRegion(root);
                Execute(root);
                CloseRegion(root);
            }
            else
            {
                if (call.Result.Success && call.Children.Count != 0)
                    throw NativeCallTree.Invalid("a successful lookup has callbacks outside canonical execution");
                int entries = _entries.Count;
                int events = Events.Count;
                Execute(root);
                _entries.RemoveRange(entries, _entries.Count - entries);
                Events.RemoveRange(events, Events.Count - events);
            }
            CloseL1();
        }
        return Finish();
    }

    internal L2ExecutionEntry Lookup(int root)
    {
        NativeCallTree.Node call = tree.Calls[root];
        if (call.Parent >= 0 || call.Encoded.SourceRollupId != 0 || call.Target != rollupId || call.Encoded.IsStatic)
            throw NativeCallTree.Invalid("lookup execution requires a mutable L1 root");
        Execute(root);
        L2ExecutionEntry[] entries = Finish();
        if (entries.Length != 1 || _statics.Count != 0) throw NativeCallTree.Invalid("lookup is not one destination table");
        return entries[0];
    }

    private void ExecuteSource(int root)
    {
        NativeCallTree.Node call = tree.Calls[root];
        _sourcePositions ??= [];
        if (!_sourcePositions.TryGetValue(call.Hash, out List<int>? positions))
        {
            positions = [];
            _sourcePositions.Add(call.Hash, positions);
        }
        int found = FirstAtOrAfter(positions, _sourceCursor);
        int selected = found < positions.Count ? positions[found] : -1;
        Entry? previous = selected < 0 ? null : _entries[selected];
        previous?.CheckOutcome(call);
        int slot = selected;
        if (!call.Result.Success && call.Children.Count == 0)
        {
            slot = -1;
            if (previous is not null)
                for (int i = FirstAtOrAfter(positions, _sourceSlot); i < positions.Count; i++)
                    if (Entry.Same(_entries[positions[i]], previous)) { slot = positions[i]; break; }
        }
        if (slot < 0) slot = _entries.Count;
        Entry current = new(call.Hash, call.Result.Success, call.Result.ReturnData);
        _active = current;
        Execute(root);
        if (_active != current) throw NativeCallTree.Invalid("outbound callback opened a separate delivery");
        _active = null;
        if (previous is not null && !Entry.Same(previous, current))
            throw NativeCallTree.Invalid("reused outbound entry has a different callback program");
        if (slot == _entries.Count)
        {
            positions.Add(slot);
            _entries.Add(current);
        }
        else _entries[slot] = current;
        if (call.Result.Success) _sourceCursor = (selected < 0 ? slot : selected) + 1;
        _sourceSlot = call.Result.Success || call.Children.Count == 0 ? slot + 1 : slot;
    }

    private void OpenL1(in ValueHash256 proxy, bool success, ReadOnlyMemory<byte> output)
    {
        if (l1 is null) return;
        if (_l1Active is not null) throw NativeCallTree.Invalid("L1 host already open");
        _l1Active = new Entry(proxy, success, output) { Hash = RollingHash.SeedL1(l1.NextUpdate, proxy) };
    }

    private void CloseL1()
    {
        if (_l1Active is not null) l1!.Append(_l1Active.Finish());
        _l1Active = null;
        Events.Clear();
    }

    private void Execute(int index)
    {
        NativeCallTree.Node call = tree.Calls[index];
        bool opened = call.Target == rollupId && _active is null;
        if (opened)
        {
            _active = new Entry(call.Hash, true, call.Result.Success ? call.Result.ReturnData : ReadOnlyMemory<byte>.Empty);
            _entries.Add(_active);
        }
        if (call.Target == 0 && call.Result.Success) Events.Add(call.Hash);
        Entry? target = Active(call.Target);
        if (target is not null)
        {
            Append(call, target);
            target.Begin(call.Hash);
        }
        if (!call.Result.Success && call.Children.Count != 0)
            OpenRegion(call.SubtreeEnd, call.Index, call.Target, call.Encoded.SourceRollupId);
        foreach (int child in call.Children)
        {
            BeginRegion(child);
            Reentrant(child);
            CloseRegion(child);
        }
        target?.End(call.Result);
        if (opened) _active = null;
    }

    private void Reentrant(int index)
    {
        NativeCallTree.Node call = tree.Calls[index];
        if (call.Encoded.IsStatic) { ExecuteStatic(index); return; }
        Entry? source = Active(call.Encoded.SourceRollupId);
        if (source is null) { Execute(index); return; }
        int cursor = source.Cursor;
        ValueHash256 saved = source.Hash;
        (Row row, bool reused) = source.MutableRow(call);
        List<CrossChainCall> calls = reused ? [] : row.Calls;
        source.NestedBegin(call.Hash, row.Index);
        source.Frames.Push(calls);
        Execute(index);
        source.Frames.Pop();
        ValueHash256 failedHash = call.Result.Success ? default : source.Hash;
        if (reused && (!SameCalls(row.Calls, calls) || row.RevertedHash != failedHash))
            throw NativeCallTree.Invalid("reused row has a different callback program or failure commitment");
        row.RevertedHash = failedHash;
        if (call.Result.Success) source.NestedEnd();
        else
        {
            source.Trace.Add(new(TableEventKind.NestedRevert, row.Index, failedHash));
            source.Hash = saved;
            source.Cursor = cursor;
        }
    }

    private L2ExecutionEntry[] Finish()
    {
        if (_active is not null || _l1Active is not null || _regions.Count != 0 || _l1Reads.Count != 0 || _l2Reads.Count != 0)
            throw NativeCallTree.Invalid("unfinished table context");
        L2ExecutionEntry[] entries = new L2ExecutionEntry[_entries.Count];
        for (int i = 0; i < entries.Length; i++) entries[i] = _entries[i].Finish();
        return entries;
    }

    private static bool SameCalls(IReadOnlyList<CrossChainCall> left, IReadOnlyList<CrossChainCall> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!SameCall(left[i], right[i])) return false;
        return true;
    }
    private static bool SameCall(CrossChainCall a, CrossChainCall b) =>
        a.RevertNextNCalls == b.RevertNextNCalls && a.IsStatic == b.IsStatic && a.Gas == b.Gas &&
        a.SourceAddress == b.SourceAddress && a.SourceRollupId == b.SourceRollupId && a.TargetAddress == b.TargetAddress &&
        a.Value == b.Value && a.Data.AsSpan().SequenceEqual(b.Data);

    private void Append(NativeCallTree.Node call, Entry entry)
    {
        List<CrossChainCall> calls = entry.Frames.TryPeek(out List<CrossChainCall>? frame) ? frame : entry.Calls;
        int index = calls.Count;
        calls.Add(call.Encoded);
        foreach (Region region in _regions)
        {
            if (call.Target == region.Host || call.Target == region.OtherNatural) continue;
            if (region.Calls.TryGetValue(calls, out (int First, int End) previous))
                region.Calls[calls] = (previous.First, index + 1);
            else region.Calls.Add(calls, (index, index + 1));
        }
    }

    private void BeginRegion(int index)
    {
        NativeCallTree.Node call = tree.Calls[index];
        foreach (int end in call.RevertEnds)
        {
            bool natural = false;
            foreach (Region region in _regions)
            {
                if (call.Parent >= 0 && tree.Calls[call.Parent].Children[0] == index && region.OtherNatural is not null &&
                    region.Parent == call.Parent && region.Host == call.Encoded.SourceRollupId && region.End == end)
                { natural = true; break; }
            }
            if (!natural) OpenRegion(end, call.Parent, call.Encoded.SourceRollupId, null);
        }
    }

    private void OpenRegion(int end, int parent, ulong host, ulong? other)
    {
        Entry? entry = parent < 0 ? null : Active(host);
        _regions.Add(new Region(end, parent, host, other, entry, entry?.Cursor ?? 0, entry?.Hash ?? default,
            Events.Count, _sourceCursor, _sourceSlot));
        entry?.Trace.Add(new(TableEventKind.RegionBegin, 0, default));
    }

    private void CloseRegion(int index)
    {
        NativeCallTree.Node call = tree.Calls[index];
        while (_regions.Count != 0)
        {
            Region region = _regions[^1];
            if (call.Parent != region.Parent || call.SubtreeEnd < region.End) return;
            if (call.SubtreeEnd != region.End) throw NativeCallTree.Invalid("revert region crosses a subtree boundary");
            _regions.RemoveAt(_regions.Count - 1);
            foreach ((List<CrossChainCall> calls, (int firstAt, int end)) in region.Calls)
            {
                int first = firstAt;
                while (first < end && calls[first].RevertNextNCalls != 0) first += calls[first].RevertNextNCalls;
                if (first > end) throw NativeCallTree.Invalid("inner rollback crosses its outer scope");
                if (first < end)
                {
                    if (end - first > ushort.MaxValue) throw NativeCallTree.Invalid("revert call count exceeds uint16");
                    calls[first] = calls[first] with { RevertNextNCalls = (ushort)(end - first) };
                }
            }
            Events.RemoveRange(region.Events, Events.Count - region.Events);
            if (region.Parent < 0)
            {
                _sourceCursor = region.SourceCursor;
                _sourceSlot = region.SourceSlot;
            }
            if (region.Entry is { } entry)
            {
                entry.Cursor = region.Cursor;
                entry.Hash = region.Hash;
                entry.Trace.Add(new(TableEventKind.RegionRestore, 0, default));
            }
        }
    }

    private sealed record Region(int End, int Parent, ulong Host, ulong? OtherNatural, Entry? Entry,
        int Cursor, ValueHash256 Hash, int Events, int SourceCursor, int SourceSlot)
    {
        public Dictionary<List<CrossChainCall>, (int First, int End)> Calls { get; } = [];
    }

    private Dictionary<(int Entry, ValueHash256 Hash, ValueHash256 Fold), (bool Success, ReadOnlyMemory<byte> Data)>? _staticSourceResults;

    private void ExecuteStatic(int index)
    {
        NativeCallTree.Node call = tree.Calls[index];
        ValueHash256 fold = default;
        for (int i = 0; i < call.Children.Count; i++)
        {
            NativeCallTree.Node child = tree.Calls[call.Children[i]];
            fold = RollingHash.StaticResult(fold, child.Result.Success, child.Result.ReturnData.Span);
        }
        Entry? source = Active(call.Encoded.SourceRollupId);
        Row? row = source?.StaticRow(call, tree, fold, version);
        bool lookup = row is not null || call.Encoded.SourceRollupId == Origin;
        if (row is not null) source!.Trace.Add(new(TableEventKind.StaticLookup, row.Index, call.Hash));
        else if (lookup)
        {
            CrossChainCall[] callbacks = new CrossChainCall[call.Children.Count];
            for (int i = 0; i < callbacks.Length; i++) callbacks[i] = tree.Calls[call.Children[i]].Encoded;
            L2StaticExecutionEntry entry = new((UInt256)_sourceCursor, call.Hash, callbacks, fold,
                call.Result.Success, call.Result.ReturnData.ToArray());
            if (call.Encoded.SourceRollupId == rollupId)
            {
                _staticSourceResults ??= [];
                CheckStaticOutcome(_staticSourceResults, (_sourceCursor, call.Hash, fold), call);
                _statics.Add(entry);
            }
            else l1?.AppendStatic(entry);
        }
        if (lookup)
        {
            if (row is not null) row.Complete = false;
            Reads(call.Encoded.SourceRollupId).Push(row);
        }
        Entry? direct = Reads(call.Target).Count == 0 ? Active(call.Target) : null;
        if (direct is not null)
        {
            Append(call, direct);
            direct.Begin(call.Hash);
        }
        foreach (int child in call.Children) ExecuteStatic(child);
        direct?.End(call.Result);
        if (lookup)
        {
            Reads(call.Encoded.SourceRollupId).Pop();
            if (row is not null) row.Complete = true;
        }
    }
    private static void CheckStaticOutcome<TKey>(Dictionary<TKey, (bool Success, ReadOnlyMemory<byte> Data)> results,
        TKey key, NativeCallTree.Node call) where TKey : notnull
    {
        if (results.TryGetValue(key, out (bool Success, ReadOnlyMemory<byte> Data) first))
        {
            if (first.Success != call.Result.Success || !first.Data.Span.SequenceEqual(call.Result.ReturnData.Span))
                throw NativeCallTree.Invalid("static lookup repeats a commitment with a different result");
        }
        else results.Add(key, (call.Result.Success, call.Result.ReturnData));
    }

    private static bool SameChildren(List<CrossChainCall> calls, NativeCallTree.Node call, NativeCallTree tree)
    {
        if (calls.Count != call.Children.Count) return false;
        for (int i = 0; i < calls.Count; i++)
            if (!SameCall(calls[i], tree.Calls[call.Children[i]].Encoded)) return false;
        return true;
    }
}

internal sealed class NativeL1Tables(ReadOnlyMemory<RollupUpdate> updates, ulong rollupId, ValueHash256 pin)
{
    public List<ExecutionEntry> Entries { get; } = [];
    public List<StaticExecutionEntry> StaticEntries { get; } = [];
    public List<ValueHash256[]> EntryEvents { get; } = [];
    public List<ValueHash256> PendingEvents { get; } = [];
    public ValueHash256 Pin { get; private set; } = pin;

    public RollupUpdate NextUpdate => Entries.Count < updates.Length
        ? updates.Span[Entries.Count] : throw NativeCallTree.Invalid("missing L1 root update");

    public void Append(L2ExecutionEntry entry)
    {
        RollupUpdate update = NextUpdate;
        Entries.Add(new ExecutionEntry([update], entry.ProxyEntryHash, entry.IncomingCalls, entry.ExpectedOutgoingCalls,
            entry.RollingHash, rollupId, entry.Success, entry.ReturnData));
        EntryEvents.Add(PendingEvents.ToArray());
        PendingEvents.Clear();
        Pin = update.NewRoot;
    }

    public void AppendStatic(L2StaticExecutionEntry entry) => StaticEntries.Add(new StaticExecutionEntry(
        [new ExpectedRoot(rollupId, Pin)], entry.ProxyEntryHash, entry.IncomingCalls,
        entry.RollingHash, rollupId, entry.Success, entry.ReturnData));

    public void Complete()
    {
        if (Entries.Count != updates.Length || PendingEvents.Count != 0)
            throw NativeCallTree.Invalid("L1 root updates do not cover the native stream");
    }
}
