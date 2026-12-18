// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Sequencer;

/// <summary>One pending block as the settlement policy measures it.</summary>
/// <param name="Bytes">The block's upper bound in the V0 operations columns.</param>
/// <param name="PureTransactions">The ordinary transactions it includes, reverted ones too.</param>
internal readonly record struct BlockActivity(L2Endpoint Endpoint, ValueHash256 ParentHash, ulong Bytes, int PureTransactions);

/// <summary>
/// The pending blocks above the settled endpoint, measured once each: their DA bytes and the latest one with ordinary
/// transactions. A new head appends what it adds; a hash change rewinds to the common ancestor, and a new anchor drops
/// what it settled.
/// </summary>
/// <remarks>rX:crates/eez-composer/src/settlement_policy/index.rs:52.</remarks>
internal sealed class RollupXActivityIndex
{
    private readonly List<(BlockActivity Block, L2Endpoint? LatestPure)> _blocks = [];
    private L2Endpoint? _anchor;
    private ulong _bytes;

    /// <summary>Extends the index through <paramref name="parent"/> above <paramref name="anchor"/>, loading each new block by hash.</summary>
    /// <exception cref="EezSequencerException">The pending ancestry does not reach the anchor.</exception>
    public void Update(L2Endpoint anchor, L2Endpoint parent, Func<ValueHash256, BlockActivity> load)
    {
        if (parent.Number < anchor.Number) throw SchedulingSnapshot.Unavailable("L2 parent precedes the settlement anchor");
        if (_anchor != anchor)
        {
            if (_anchor is { } old && old.Number < anchor.Number && EndpointAt(anchor.Number) == anchor)
                Drop(0, (int)(anchor.Number - old.Number));
            else
                Drop(0, _blocks.Count);
            _anchor = anchor;
        }

        L2Endpoint cursor = parent;
        Stack<BlockActivity> pending = new();
        while (cursor.Number > anchor.Number && EndpointAt(cursor.Number) != cursor)
        {
            BlockActivity block = load(cursor.Hash);
            if (block.Endpoint != cursor) throw SchedulingSnapshot.Unavailable("block lookup returned a different identity");
            pending.Push(block);
            cursor = new L2Endpoint(cursor.Number - 1, block.ParentHash);
        }

        if (cursor.Number == anchor.Number && cursor != anchor) throw SchedulingSnapshot.Unavailable("pending L2 ancestry does not match the validated anchor");

        int kept = (int)(cursor.Number - anchor.Number);
        Drop(kept, _blocks.Count - kept);
        while (pending.TryPop(out BlockActivity block))
        {
            L2Endpoint? latest = block.PureTransactions > 0 ? block.Endpoint : _blocks.Count > 0 ? _blocks[^1].LatestPure : null;
            _blocks.Add((block, latest));
            _bytes += block.Bytes;
        }
    }

    /// <summary>The latest pending block with an ordinary transaction.</summary>
    public L2Endpoint? LatestPure => _blocks.Count > 0 && _blocks[^1].LatestPure is { } pure && pure.Number > _anchor!.Value.Number ? pure : null;

    public L2Endpoint? EndpointAt(ulong number) =>
        _anchor is not { } anchor ? null
        : number == anchor.Number ? anchor
        : number > anchor.Number && number - anchor.Number <= (ulong)_blocks.Count ? _blocks[(int)(number - anchor.Number - 1)].Block.Endpoint
        : null;

    /// <summary>The native stream bytes of every indexed block, plus a terminal block of <paramref name="terminalBytes"/> when given.</summary>
    /// <remarks>rX:crates/eez-composer/src/settlement_policy/index.rs:296.</remarks>
    public ulong EstimatedStreamBytes(ulong? terminalBytes)
    {
        ulong blocks = (ulong)_blocks.Count + (terminalBytes is null ? 0UL : 1UL);
        return RollupXSequencingDa.StreamLength(RollupXSequencingDa.IntervalPayloadBound(blocks, checked(_bytes + (terminalBytes ?? 0))));
    }

    private void Drop(int index, int count)
    {
        for (int i = index; i < index + count; i++) _bytes -= _blocks[i].Block.Bytes;
        _blocks.RemoveRange(index, count);
    }
}
