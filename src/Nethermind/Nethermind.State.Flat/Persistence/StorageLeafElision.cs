// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>Recognizes trie leaves, which a <see cref="FlatTrieLayout"/> may leave out of the trie columns.</summary>
/// <remarks>
/// A storage node at a path whose flat key range holds exactly one slot is that slot's leaf, so the flat column already
/// holds everything the leaf encodes; <see cref="StorageTrieBuckets"/> rebuilds it.
/// </remarks>
public static class StorageLeafElision
{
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
}

/// <summary>State-trie leaves are not persisted; a leaf is rebuilt from the only flat account under its path.</summary>
/// <remarks>
/// The flat account key keeps 20 of the 32 hash bytes, and a leaf needs all of them. In place of the leaf the trie column
/// keeps a <see cref="StubLength"/>-byte stub with the other 12, standing in for a flat account key widened to 32 bytes.
/// </remarks>
public static class StateLeafElision
{
    private const int FlatKeyLength = 20;
    internal const int KeySuffixLength = 32 - FlatKeyLength;
    public const int StubLength = 1 + KeySuffixLength;
    private const int MaxLeafLength = 256;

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

    /// <summary>Rebuilds the leaf at <paramref name="path"/> from the flat account under it and the 12 key bytes it lacks.</summary>
    /// <param name="hash">The expected hash, or null when the caller does not know it.</param>
    /// <returns>Whether exactly one account is under the path and, when <paramref name="hash"/> is given, the rebuilt leaf hashes to it.</returns>
    [SkipLocalsInit]
    public static bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, in TreePath path, ReadOnlySpan<byte> keySuffix, ValueHash256? hash,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        int count = 0;
        ValueHash256 key = default;
        byte[]? account = null;
        using (IPersistence.IFlatIterator iterator = reader.CreateAccountIterator(path.ToLowerBoundPath(), path.ToUpperBoundPath()))
        {
            while (iterator.MoveNext())
            {
                if (++count > 1) break;
                key = iterator.CurrentKey;
                if (AccountDecoder.Slim.TryDecodeStruct(iterator.CurrentValue, out AccountStruct decoded))
                    account = AccountDecoder.Instance.Encode(decoded);
            }
        }

        if (count != 1 || account is null) return false;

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
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected) return false;

        action(rlp[..length], arg);
        return true;
    }
}
