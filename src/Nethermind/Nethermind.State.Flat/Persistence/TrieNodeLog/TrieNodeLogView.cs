// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using Nethermind.Core;
using Nethermind.Core.Collections;

namespace Nethermind.State.Flat.Persistence.TrieNodeLog;

/// <summary>
/// Reader-side view of one shard at the version of one RocksDB snapshot: the pinned generations, the version
/// <c>V</c> the snapshot confirms and the flushed marker <c>N</c> below which the snapshot already holds the shard's content.
/// </summary>
internal sealed class TrieNodeLogView(TrieNodeLogShard shard, ArrayPoolList<TrieNodeLogGeneration> pinned) : IDisposable
{
    // Header, the longest key (28 bytes) and a full branch node (~532 bytes) fit in one read; a longer value takes a second.
    private const int ReadBufferSize = 700;

    private ulong _version;
    private ulong _flushedGeneration;
    private bool _bound;
    private long _hits;
    private long _chainHits;
    private long _misses;

    /// <summary>Binds the view to its snapshot's version; on the thread that pinned, which holds the shard's retention until this returns.</summary>
    public void Bind(IReadOnlyKeyValueStore metadata)
    {
        try
        {
            _version = ReadUInt64(metadata.Get(shard.VersionKey));
            _flushedGeneration = ReadUInt64(metadata.Get(shard.FlushedGenerationKey));
            shard.PinNewer(pinned);

            TrimFlushedGenerations(pinned, _flushedGeneration);
        }
        finally
        {
            _bound = true;
            shard.EndOpening();
        }
    }

    internal static void TrimFlushedGenerations(ArrayPoolList<TrieNodeLogGeneration> generations, ulong flushedGeneration)
    {
        int removed = 0;
        try
        {
            while (removed < generations.Count && generations[removed].Number <= flushedGeneration)
            {
                TrieNodeLogGeneration generation = generations[removed++];
                generation.Dispose();
            }
        }
        finally
        {
            if (removed != 0)
            {
                Span<TrieNodeLogGeneration> items = generations.AsSpan();
                items[removed..].CopyTo(items);
                generations.Truncate(items.Length - removed);
            }
        }
    }

    public void Dispose()
    {
        if (!_bound)
        {
            _bound = true;
            shard.EndOpening();
        }
        pinned.DisposeRecursive();
        bool secondLevel = shard.IsSecondLevel;
        if (_hits != 0) Metrics.TrieNodeLogReads.AddBy(secondLevel ? TrieNodeLogLabel.SecondLevelHit : TrieNodeLogLabel.Hit, _hits);
        if (_chainHits != 0) Metrics.TrieNodeLogReads.AddBy(secondLevel ? TrieNodeLogLabel.SecondLevelChain : TrieNodeLogLabel.Chain, _chainHits);
        if (_misses != 0) Metrics.TrieNodeLogReads.AddBy(secondLevel ? TrieNodeLogLabel.SecondLevelMiss : TrieNodeLogLabel.Miss, _misses);
    }

    /// <summary>Whether the shard holds a record for <paramref name="key"/> at this view's version.</summary>
    /// <param name="action">Receives the value unless the record is a tombstone; it must not keep the span past the call.</param>
    /// <param name="exists">Whether the record is a value, passed to <paramref name="action"/>, rather than a tombstone.</param>
    public bool TryGet<TArg>(byte column, scoped ReadOnlySpan<byte> key, ReadOnlySpanAction<byte, TArg> action, TArg arg, out bool exists) where TArg : allows ref struct
    {
        ulong hash = TrieNodeLogRecord.Hash(key);
        Span<byte> buffer = stackalloc byte[ReadBufferSize];
        for (int i = pinned.Count - 1; i >= 0; i--)
        {
            TrieNodeLogGeneration generation = pinned[i];
            if (!generation.TryLocate(hash, key, buffer, out TrieNodeLogRecord header, out _, out long offset, out int bytesRead)) continue;

            // Walk the key's versions within this generation; once they run out, the next older generation's index
            // takes over, and RocksDB holds whatever the pinned generations do not.
            bool walked = false;
            bool found = true;
            while (header.Version > _version)
            {
                if (header.Prev == 0)
                {
                    found = false;
                    break;
                }

                offset = TrieNodeLogRecord.PrevOffset(header.Prev);
                bytesRead = generation.ReadAt(offset, buffer);
                header = TrieNodeLogRecord.Read(buffer);
                if (bytesRead < TrieNodeLogRecord.HeaderLength + key.Length || header.KeyLength != key.Length
                    || !buffer.Slice(TrieNodeLogRecord.HeaderLength, key.Length).SequenceEqual(key))
                {
                    throw new InvalidOperationException($"Trie node log record at {generation.Path}:{offset} is linked as a previous version of a different key");
                }
                walked = true;
            }
            if (!found) continue;

            Interlocked.Increment(ref walked ? ref _chainHits : ref _hits);
            exists = header.Type != TrieNodeLogRecord.Delete;
            if (exists) action(generation.ReadValue(offset, header, buffer, bytesRead), arg);
            return true;
        }

        Interlocked.Increment(ref _misses);
        exists = false;
        return false;
    }

    private static ulong ReadUInt64(byte[]? bytes) => bytes is { Length: 8 } ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : 0;
}
