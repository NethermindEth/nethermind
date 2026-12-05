// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Posting;

namespace Nethermind.Eez.Sequencer;

/// <summary>A batch the sequencer posted, the Sync block it settles and the L1 slot it was posted to.</summary>
public sealed record PostedBatch(ulong SyncHeight, Hash256 Transaction, BlockHeader Parent, BundleTarget Target);

/// <summary>
/// The batches posted but not yet settled on L1 as the follower sees it. What L1 settles is decided by the follower's
/// cursor, not by the observer of a submission: a batch at or below the cursor is settled whatever the observer said,
/// and one above it keeps the next batch from being posted even when the observer saw it land, since both would start
/// from the same cursor and the second would revert.
/// </summary>
public sealed class OptimisticLedger
{
    private readonly Lock _lock = new();
    private readonly SortedDictionary<ulong, Entry> _batches = [];

    public void Begin(PostedBatch batch)
    {
        lock (_lock)
        {
            _batches[batch.SyncHeight] = new Entry(batch);
        }
    }

    /// <param name="l1Block">The L1 block the observer saw the batch settle in.</param>
    public void MarkSettled(ulong syncHeight, ulong l1Block)
    {
        lock (_lock)
        {
            if (_batches.TryGetValue(syncHeight, out Entry? entry))
            {
                entry.Verdict = Verdict.Settled;
                entry.SettledIn = l1Block;
            }
        }
    }

    /// <param name="slotSkipped">The pinned L1 block was built at another timestamp, so the batch never had its slot.</param>
    public void MarkFailed(ulong syncHeight, bool slotSkipped)
    {
        lock (_lock)
        {
            if (_batches.TryGetValue(syncHeight, out Entry? entry) && entry.Verdict == Verdict.Pending)
            {
                entry.Verdict = Verdict.Failed;
                entry.SlotSkipped = slotSkipped;
            }
        }
    }

    /// <summary>Forgets every batch the cursor settled.</summary>
    public void ConfirmThrough(ulong cursor)
    {
        lock (_lock)
        {
            List<ulong>? confirmed = null;
            foreach (ulong height in _batches.Keys)
            {
                if (height > cursor) break;
                (confirmed ??= []).Add(height);
            }

            if (confirmed is not null) foreach (ulong height in confirmed) _batches.Remove(height);
        }
    }

    /// <summary>
    /// Fails the batches above <paramref name="cursor"/> the observer saw settle in an L1 block at or below
    /// <paramref name="l1Followed"/>: the follower has read that far without its cursor reaching them, so the block they
    /// settled in left the chain before the follower saw it, and they are posted again.
    /// </summary>
    public void ExpireUnconfirmed(ulong cursor, ulong l1Followed)
    {
        lock (_lock)
        {
            foreach ((ulong height, Entry entry) in _batches)
            {
                if (height > cursor && entry.Verdict == Verdict.Settled && entry.SettledIn <= l1Followed)
                {
                    entry.Verdict = Verdict.Failed;
                    entry.SlotSkipped = false;
                }
            }
        }
    }

    /// <summary>Whether a batch above <paramref name="cursor"/> is still unsettled on L1, so no other may be posted.</summary>
    public bool Blocks(ulong cursor)
    {
        lock (_lock)
        {
            foreach ((ulong height, Entry entry) in _batches)
            {
                if (height > cursor && !entry.Released) return true;
            }

            return false;
        }
    }

    /// <returns>The lowest batch above <paramref name="cursor"/> whose outcome is still awaited and that still holds the next one back, or <see langword="null"/>.</returns>
    public PostedBatch? Outstanding(ulong cursor)
    {
        lock (_lock)
        {
            foreach ((ulong height, Entry entry) in _batches)
            {
                if (height > cursor && entry.Verdict == Verdict.Pending && !entry.Released) return entry.Batch;
            }

            return null;
        }
    }

    /// <summary>
    /// Lets a replacement be posted while the pending batch at <paramref name="syncHeight"/> is still followed: it no
    /// longer holds the next batch back nor is recovered when it fails. If it lands, the cursor passing it confirms it.
    /// </summary>
    /// <returns>Whether a pending batch was released.</returns>
    public bool Release(ulong syncHeight)
    {
        lock (_lock)
        {
            if (!_batches.TryGetValue(syncHeight, out Entry? entry) || entry.Verdict != Verdict.Pending || entry.Released) return false;
            entry.Released = true;
            return true;
        }
    }

    /// <returns>The lowest failed batch above <paramref name="cursor"/>, removed, or <see langword="null"/>.</returns>
    public (PostedBatch Batch, bool SlotSkipped)? TakeFailed(ulong cursor)
    {
        lock (_lock)
        {
            foreach ((ulong height, Entry entry) in _batches)
            {
                if (height > cursor && entry.Verdict == Verdict.Failed && !entry.Released)
                {
                    _batches.Remove(height);
                    return (entry.Batch, entry.SlotSkipped);
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Forgets the batches above <paramref name="cursor"/> the observer saw settle: an L1 reorganization took them out,
    /// so they are posted again. Pending and failed ones are left to their observers and to recovery.
    /// </summary>
    public void RollBack(ulong cursor)
    {
        lock (_lock)
        {
            List<ulong>? settled = null;
            foreach ((ulong height, Entry entry) in _batches)
            {
                if (height > cursor && entry.Verdict == Verdict.Settled) (settled ??= []).Add(height);
            }

            if (settled is not null) foreach (ulong height in settled) _batches.Remove(height);
        }
    }

    private enum Verdict
    {
        Pending,
        Settled,
        Failed,
    }

    private sealed class Entry(PostedBatch batch)
    {
        public PostedBatch Batch { get; } = batch;

        public Verdict Verdict { get; set; }

        public bool SlotSkipped { get; set; }

        public bool Released { get; set; }

        public ulong SettledIn { get; set; }
    }
}
