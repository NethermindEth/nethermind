// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Prototype: storage-trie leaves are not persisted; a leaf is rebuilt from the only flat slot under its path.
/// </summary>
/// <remarks>
/// A node at a path whose flat key range holds exactly one slot is that slot's leaf, so the flat column already holds
/// everything the leaf encodes. A leaf still stored by an older database is ignored, so reads behave as on an elided one.
/// </remarks>
public static class StorageLeafElision
{
    private const int MaxKeyNibbles = 64;
    private const int MaxLeafLength = 2 + (1 + 33) + (1 + 33);
    private static readonly long LogIntervalTicks = Stopwatch.Frequency * 60;
    private static long _lastLog = Stopwatch.GetTimestamp();

    private static long _storedLeaves, _missing, _rebuilt, _hashMismatch, _notSingle, _nonLeaves, _seekTicks, _events;

    /// <summary>Whether <paramref name="rlp"/> is a two-item list whose first item is a leaf's hex-prefix path.</summary>
    public static bool IsLeaf(ReadOnlySpan<byte> rlp)
    {
        if (rlp.IsEmpty || rlp[0] < 0xc0) return false;
        int pos = rlp[0] <= 0xf7 ? 1 : 1 + (rlp[0] - 0xf7);
        if (pos >= rlp.Length) return false;

        byte first = rlp[pos];
        int pathStart, pathLength;
        if (first < 0x80) { pathStart = pos; pathLength = 1; }
        else if (first <= 0xb7) { pathStart = pos + 1; pathLength = first - 0x80; }
        else return false;

        if (pathLength == 0 || pathStart >= rlp.Length || (rlp[pathStart] >> 4) < 2) return false;
        int next = pathStart + pathLength;
        if (first < 0x80) next = pos + 1;
        if (next >= rlp.Length) return false;

        byte second = rlp[next];
        int secondEnd = second switch
        {
            < 0x80 => next + 1,
            <= 0xb7 => next + 1 + (second - 0x80),
            <= 0xbf => LongStringEnd(rlp, next, second - 0xb7),
            _ => int.MaxValue,
        };
        return secondEnd == rlp.Length;
    }

    private static int LongStringEnd(ReadOnlySpan<byte> rlp, int start, int lengthOfLength)
    {
        if (start + 1 + lengthOfLength > rlp.Length) return int.MaxValue;
        int length = 0;
        for (int i = 0; i < lengthOfLength; i++) length = (length << 8) | rlp[start + 1 + i];
        return start + 1 + lengthOfLength + length;
    }

    internal static void RecordNonLeaf() { Interlocked.Increment(ref _nonLeaves); MaybeLog(); }

    /// <summary>Rebuilds the leaf at <paramref name="path"/> from flat storage and passes it to <paramref name="action"/>.</summary>
    /// <param name="hash">The node's expected hash, or <c>null</c> when the caller does not know it.</param>
    /// <param name="wasStored">Whether the database still held the leaf; counted only.</param>
    /// <returns>Whether exactly one slot is under the path and, when <paramref name="hash"/> is given, the rebuilt leaf hashes to it.</returns>
    [System.Runtime.CompilerServices.SkipLocalsInit]
    public static bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, in ValueHash256 address, in TreePath path, ValueHash256? hash, bool wasStored,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        Interlocked.Increment(ref wasStored ? ref _storedLeaves : ref _missing);
        long start = Stopwatch.GetTimestamp();
        int count = 0;
        ValueHash256 key = default;
        Span<byte> value = stackalloc byte[32];
        int valueLength = 0;
        using (IPersistence.IFlatIterator iterator = reader.CreateStorageIterator(address, path.ToLowerBoundPath(), path.ToUpperBoundPath()))
        {
            while (iterator.MoveNext())
            {
                if (++count > 1) break;
                key = iterator.CurrentKey;
                ReadOnlySpan<byte> current = iterator.CurrentValue;
                valueLength = Math.Min(current.Length, 32);
                current[..valueLength].CopyTo(value);
            }
        }

        Interlocked.Add(ref _seekTicks, Stopwatch.GetTimestamp() - start);
        if (count != 1 || valueLength == 0)
        {
            Interlocked.Increment(ref _notSingle);
            MaybeLog();
            return false;
        }

        int remainder = MaxKeyNibbles - path.Length;
        Span<byte> nibbles = stackalloc byte[MaxKeyNibbles];
        ReadOnlySpan<byte> keyBytes = key.Bytes;
        for (int i = 0; i < remainder; i++)
        {
            int nibble = path.Length + i;
            nibbles[i] = (byte)((nibble & 1) == 0 ? keyBytes[nibble >> 1] >> 4 : keyBytes[nibble >> 1] & 0x0F);
        }

        Span<byte> valueItem = stackalloc byte[33];
        int valueItemLength = Rlp.Encode(value[..valueLength], valueItem);
        Span<byte> rlp = stackalloc byte[MaxLeafLength];
        int length = NodeRlp.WriteLeaf(nibbles[..remainder], valueItem[..valueItemLength], rlp);
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected)
        {
            Interlocked.Increment(ref _hashMismatch);
            MaybeLog();
            return false;
        }

        Interlocked.Increment(ref _rebuilt);
        MaybeLog();
        action(rlp[..length], arg);
        return true;
    }

    internal static void RecordHashMismatchFallback() => Interlocked.Increment(ref _hashMismatch);

    private static void MaybeLog()
    {
        Interlocked.Increment(ref _events);
        long now = Stopwatch.GetTimestamp();
        long last = Volatile.Read(ref _lastLog);
        if (now - last < LogIntervalTicks || Interlocked.CompareExchange(ref _lastLog, now, last) != last) return;
        Console.WriteLine(
            $"LeafElision storedLeaves={Volatile.Read(ref _storedLeaves)} missing={Volatile.Read(ref _missing)} rebuilt={Volatile.Read(ref _rebuilt)} " +
            $"hashMismatch={Volatile.Read(ref _hashMismatch)} notSingle={Volatile.Read(ref _notSingle)} nonLeaves={Volatile.Read(ref _nonLeaves)} " +
            $"seekMs={Volatile.Read(ref _seekTicks) * 1000.0 / Stopwatch.Frequency:F0}");
    }
}

/// <summary>
/// Prototype: state-trie leaves are not persisted; a leaf is rebuilt from the only flat account under its path.
/// </summary>
/// <remarks>
/// The flat account key keeps 20 of the 32 hash bytes, and a leaf needs all of them. In place of the leaf the trie column
/// keeps a <see cref="StubLength"/>-byte stub with the other 12, standing in for a flat account key widened to 32 bytes.
/// </remarks>
public static class StateLeafElision
{
    private const int FlatKeyLength = 20;
    private const int SuffixLength = 32 - FlatKeyLength;
    public const int StubLength = 1 + SuffixLength;
    private const int MaxLeafLength = 256;
    private static readonly long LogIntervalTicks = Stopwatch.Frequency * 60;
    private static long _lastLog = Stopwatch.GetTimestamp();

    private static long _storedLeaves, _stubs, _rebuilt, _hashMismatch, _notSingle, _nonLeaves, _seekTicks, _events;

    public static bool IsStub(ReadOnlySpan<byte> rlp) => rlp.Length == StubLength && rlp[0] == 0;

    /// <summary>Writes the stub for the leaf <paramref name="leafRlp"/> at <paramref name="path"/>.</summary>
    public static void WriteStub(in TreePath path, ReadOnlySpan<byte> leafRlp, Span<byte> stub)
    {
        ValueHash256 key = FullKey(path, leafRlp);
        stub[0] = 0;
        key.Bytes[FlatKeyLength..].CopyTo(stub[1..]);
    }

    /// <summary>The 32-byte key of the leaf <paramref name="leafRlp"/> at <paramref name="path"/>: the path's nibbles then the leaf's.</summary>
    internal static ValueHash256 FullKey(in TreePath path, ReadOnlySpan<byte> leafRlp)
    {
        int pos = leafRlp[0] <= 0xf7 ? 1 : 1 + (leafRlp[0] - 0xf7);
        ReadOnlySpan<byte> hp;
        if (leafRlp[pos] < 0x80) hp = leafRlp.Slice(pos, 1);
        else hp = leafRlp.Slice(pos + 1, leafRlp[pos] - 0x80);

        ValueHash256 key = path.Path;
        Span<byte> bytes = key.BytesAsSpan;
        int nibble = path.Length;
        if ((hp[0] & 0x10) != 0) SetNibble(bytes, nibble++, hp[0] & 0x0F);
        for (int i = 1; i < hp.Length; i++)
        {
            SetNibble(bytes, nibble++, hp[i] >> 4);
            SetNibble(bytes, nibble++, hp[i] & 0x0F);
        }

        return key;
    }

    private static void SetNibble(Span<byte> bytes, int nibble, int value)
    {
        ref byte b = ref bytes[nibble >> 1];
        b = (nibble & 1) == 0 ? (byte)((b & 0x0F) | (value << 4)) : (byte)((b & 0xF0) | value);
    }

    internal static void RecordNonLeaf() { Interlocked.Increment(ref _nonLeaves); MaybeLog(); }
    internal static void RecordHashMismatchFallback() => Interlocked.Increment(ref _hashMismatch);

    /// <summary>Rebuilds the leaf at <paramref name="path"/> from the flat account under it and the 12 key bytes it lacks.</summary>
    [System.Runtime.CompilerServices.SkipLocalsInit]
    public static bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, in TreePath path, ReadOnlySpan<byte> keySuffix, ValueHash256? hash, bool wasStored,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        Interlocked.Increment(ref wasStored ? ref _storedLeaves : ref _stubs);
        long start = Stopwatch.GetTimestamp();
        int count = 0;
        ValueHash256 key = default;
        byte[]? account = null;
        using (IPersistence.IFlatIterator iterator = reader.CreateAccountIterator(path.ToLowerBoundPath(), path.ToUpperBoundPath()))
        {
            while (iterator.MoveNext())
            {
                if (++count > 1) break;
                key = iterator.CurrentKey;
                if (Nethermind.Serialization.Rlp.AccountDecoder.Slim.TryDecodeStruct(iterator.CurrentValue, out Nethermind.Core.AccountStruct decoded))
                    account = Nethermind.Serialization.Rlp.AccountDecoder.Instance.Encode(decoded);
            }
        }

        Interlocked.Add(ref _seekTicks, Stopwatch.GetTimestamp() - start);
        if (count != 1 || account is null)
        {
            Interlocked.Increment(ref _notSingle);
            MaybeLog();
            return false;
        }

        keySuffix.CopyTo(key.BytesAsSpan[FlatKeyLength..]);
        int remainder = 64 - path.Length;
        Span<byte> nibbles = stackalloc byte[64];
        ReadOnlySpan<byte> keyBytes = key.Bytes;
        for (int i = 0; i < remainder; i++)
        {
            int nibble = path.Length + i;
            nibbles[i] = (byte)((nibble & 1) == 0 ? keyBytes[nibble >> 1] >> 4 : keyBytes[nibble >> 1] & 0x0F);
        }

        Span<byte> rlp = stackalloc byte[MaxLeafLength];
        int length = NodeRlp.WriteLeaf(nibbles[..remainder], account, rlp);
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected)
        {
            Interlocked.Increment(ref _hashMismatch);
            MaybeLog();
            return false;
        }

        Interlocked.Increment(ref _rebuilt);
        MaybeLog();
        action(rlp[..length], arg);
        return true;
    }

    private static void MaybeLog()
    {
        Interlocked.Increment(ref _events);
        long now = Stopwatch.GetTimestamp();
        long last = Volatile.Read(ref _lastLog);
        if (now - last < LogIntervalTicks || Interlocked.CompareExchange(ref _lastLog, now, last) != last) return;
        Console.WriteLine(
            $"StateLeafElision storedLeaves={Volatile.Read(ref _storedLeaves)} stubs={Volatile.Read(ref _stubs)} rebuilt={Volatile.Read(ref _rebuilt)} " +
            $"hashMismatch={Volatile.Read(ref _hashMismatch)} notSingle={Volatile.Read(ref _notSingle)} nonLeaves={Volatile.Read(ref _nonLeaves)} " +
            $"seekMs={Volatile.Read(ref _seekTicks) * 1000.0 / Stopwatch.Frequency:F0}");
    }
}
