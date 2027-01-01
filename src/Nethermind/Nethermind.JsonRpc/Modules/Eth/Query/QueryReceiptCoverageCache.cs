// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Facade;

namespace Nethermind.JsonRpc.Modules.Eth.Query;

/// <summary>
/// Tracks independently verified receipt availability ranges across <see cref="QueryRpcModule"/> requests so
/// multi-page queries do not re-probe every remaining block, while invalidating on reorg, rewind, receipt removal,
/// or state-floor advancement.
/// </summary>
public sealed class QueryReceiptCoverageCache
{
    private const int MaxCertifiedRanges = 4096;

    private readonly Lock _lock = new();
    private long _cachedCanonicalVersion = -1;
    private long _cachedRemovalVersion = -1;
    private ulong _highestHeadNumber;
    private readonly List<CertifiedRange> _ranges = [];

    private readonly record struct CertifiedRange(ulong From, ulong To, Hash256 FromHash, Hash256 ToHash, bool RequiresState);

    internal int CertifiedRangeCount
    {
        get
        {
            lock (_lock) return _ranges.Count;
        }
    }

    public List<(ulong Start, ulong End)> ComputeUncoveredGaps(
        IBlockFinder blockFinder,
        IBlockchainBridge blockchainBridge,
        ulong lo,
        ulong hi,
        long canonicalVersion,
        ulong currentHead,
        long removalVersion,
        ulong storedRetentionFloor,
        ulong bodyRetentionFloor,
        bool canRegenerate)
    {
        Revalidate(blockFinder, canonicalVersion, currentHead, removalVersion);

        List<CertifiedRange> candidates = [];
        lock (_lock)
        {
            if (canonicalVersion < 0 || _cachedCanonicalVersion != canonicalVersion)
                return [(lo, hi)];

            int start = LowerBoundByTo(lo);
            for (int i = start; i < _ranges.Count; i++)
            {
                CertifiedRange range = _ranges[i];
                if (range.From > hi) break;
                if (range.RequiresState)
                {
                    if (!canRegenerate || range.To < bodyRetentionFloor) continue;
                }
                else
                {
                    if (removalVersion < 0 || range.To < storedRetentionFloor) continue;
                }
                candidates.Add(range);
            }
        }

        if (candidates.Count == 0) return [(lo, hi)];

        List<(ulong Start, ulong End)> gaps = [];
        ulong cursor = lo;
        bool done = false;
        foreach (CertifiedRange range in candidates)
        {
            ulong effFrom = Math.Max(range.From, lo);
            effFrom = Math.Max(effFrom, range.RequiresState ? bodyRetentionFloor : storedRetentionFloor);
            if (effFrom > range.To) continue;

            // ToHash commits cryptographically to the entire chain back to genesis; checking ToHash (and FromHash
            // when effFrom == range.From) verifies canonical stability in O(1) header lookups.
            if (blockFinder.FindHeader(range.To)?.Hash != range.ToHash
                || (effFrom == range.From && blockFinder.FindHeader(range.From)?.Hash != range.FromHash))
            {
                InvalidateRange(range.From, range.To);
                continue;
            }

            if (range.RequiresState)
            {
                // Regenerating receipts requires both full parent state and the block body; verify both at effFrom
                // so rolling history pruning of bodies below bodyRetentionFloor cannot silently lose logs.
                BlockHeader? effHdr = blockFinder.FindHeader(effFrom);
                if (effFrom == 0
                    || effHdr is null
                    || (effHdr.ReceiptsRoot != Keccak.EmptyTreeHash && !blockFinder.HasBlock(effFrom, effHdr.Hash!))
                    || blockFinder.FindHeader(effFrom - 1) is not { } parent
                    || !blockchainBridge.HasFullStateForBlock(parent))
                {
                    if (effFrom == range.From) InvalidateRange(range.From, range.To);
                    continue;
                }
            }

            if (effFrom > cursor)
                gaps.Add((cursor, Math.Min(effFrom - 1, hi)));

            if (range.To >= hi)
            {
                done = true;
                break;
            }

            cursor = Math.Max(cursor, range.To + 1);
        }

        if (!done && cursor <= hi)
            gaps.Add((cursor, hi));

        return gaps;
    }

    public void RecordCertifiedRange(
        IBlockFinder blockFinder,
        long canonicalVersion,
        long startRemovalVersion,
        long currentRemovalVersion,
        ulong from,
        ulong to,
        Hash256 fromHash,
        Hash256 toHash,
        bool requiresState)
    {
        if (canonicalVersion < 0 || blockFinder.CanonicalChainVersion != canonicalVersion) return;
        if (!requiresState && (startRemovalVersion < 0 || currentRemovalVersion != startRemovalVersion)) return;

        Revalidate(blockFinder, canonicalVersion, blockFinder.Head?.Number ?? 0, currentRemovalVersion);

        lock (_lock)
        {
            if (_cachedCanonicalVersion > canonicalVersion) return;
            if (!requiresState && (_cachedRemovalVersion < 0 || _cachedRemovalVersion != startRemovalVersion)) return;

            if (_cachedCanonicalVersion != canonicalVersion)
            {
                _ranges.Clear();
                _cachedCanonicalVersion = canonicalVersion;
            }

            ulong searchFrom = from > 0 ? from - 1 : 0;
            ulong searchTo = to < ulong.MaxValue ? to + 1 : ulong.MaxValue;
            int first = LowerBoundByTo(searchFrom);
            int end = first;
            while (end < _ranges.Count && _ranges[end].From <= searchTo) end++;

            // Keep adjacent intervals with different RequiresState separate so receipt removal never taints
            // regenerated suffixes and state expiry never taints stored-receipt prefixes.
            if (first < end)
            {
                CertifiedRange left = _ranges[first];
                if (left.To < from && left.RequiresState != requiresState)
                    first++;
            }

            if (first < end)
            {
                CertifiedRange right = _ranges[end - 1];
                if (right.From > to && right.RequiresState != requiresState)
                    end--;
            }

            ulong mergedFrom = from;
            Hash256 mergedFromHash = fromHash;
            ulong mergedTo = to;
            Hash256 mergedToHash = toHash;

            for (int i = first; i < end; i++)
            {
                CertifiedRange existing = _ranges[i];
                if (existing.RequiresState != requiresState) continue;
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

            CertifiedRange merged = new(mergedFrom, mergedTo, mergedFromHash, mergedToHash, requiresState);
            if (end > first)
            {
                _ranges[first] = merged;
                if (end - first > 1) _ranges.RemoveRange(first + 1, end - first - 1);
            }
            else
            {
                if (_ranges.Count >= MaxCertifiedRanges)
                {
                    if (first > _ranges.Count / 2)
                    {
                        _ranges.RemoveAt(0);
                        first--;
                    }
                    else
                    {
                        _ranges.RemoveAt(_ranges.Count - 1);
                    }
                }

                _ranges.Insert(first, merged);
            }
        }
    }

    private void Revalidate(IBlockFinder blockFinder, long canonicalVersion, ulong currentHead, long removalVersion)
    {
        List<CertifiedRange> snapshot;
        lock (_lock)
        {
            if (canonicalVersion < 0) return;
            bool headRewound = currentHead < _highestHeadNumber;
            if (currentHead > _highestHeadNumber) _highestHeadNumber = currentHead;
            if (headRewound)
            {
                _ranges.Clear();
                _cachedCanonicalVersion = canonicalVersion;
                _cachedRemovalVersion = removalVersion;
                _highestHeadNumber = currentHead;
                return;
            }

            if (removalVersion < 0 || (_cachedRemovalVersion >= 0 && removalVersion != _cachedRemovalVersion))
            {
                _ranges.RemoveAll(static r => !r.RequiresState);
                _cachedRemovalVersion = removalVersion;
            }
            else if (_cachedRemovalVersion < 0)
            {
                _cachedRemovalVersion = removalVersion;
            }

            if (_cachedCanonicalVersion >= canonicalVersion) return;
            if (_ranges.Count == 0)
            {
                _cachedCanonicalVersion = canonicalVersion;
                return;
            }

            snapshot = [.. _ranges];
        }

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

        lock (_lock)
        {
            if (_cachedCanonicalVersion >= canonicalVersion) return;
            if (!hasValid)
            {
                _ranges.Clear();
            }
            else
            {
                int cut = LowerBoundByTo(validThrough + 1);
                if (cut < _ranges.Count) _ranges.RemoveRange(cut, _ranges.Count - cut);
            }
            _cachedCanonicalVersion = canonicalVersion;
        }
    }

    private void InvalidateRange(ulong from, ulong to)
    {
        lock (_lock)
        {
            int start = LowerBoundByTo(from);
            int end = start;
            while (end < _ranges.Count && _ranges[end].From <= to) end++;
            if (end > start) _ranges.RemoveRange(start, end - start);
        }
    }

    private int LowerBoundByTo(ulong target)
    {
        int lo = 0;
        int hi = _ranges.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_ranges[mid].To < target) lo = mid + 1;
            else hi = mid;
        }

        return lo;
    }
}
