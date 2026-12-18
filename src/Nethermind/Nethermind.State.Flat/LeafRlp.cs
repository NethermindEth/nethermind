// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core.Crypto;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat;

/// <summary>Reads trie leaves from their RLP without decoding them into nodes.</summary>
internal static class LeafRlp
{
    /// <summary>Whether <paramref name="rlp"/> is a two-item list whose first item is a leaf's hex-prefix path.</summary>
    public static bool IsLeaf(ReadOnlySpan<byte> rlp) => TryGetValueOffset(rlp, out _);

    /// <summary>Whether the leaf contains a non-zero, minimally encoded storage word that flat can reproduce byte for byte.</summary>
    public static bool IsRebuildableStorageLeaf(ReadOnlySpan<byte> rlp)
    {
        if (!TryGetValueOffset(rlp, out int offset)) return false;

        // The leaf wraps the RLP of the slot as a string. Flat stores only its integer, losing any leading zeros.
        ReadOnlySpan<byte> item = rlp[offset..];
        if (item.Length == 1) return item[0] is > 0 and < 0x80;
        int length = item.Length - 2;
        return length is >= 1 and <= 32 && item[0] == 0x81 + length && item[1] == 0x80 + length
            && (length == 1 ? item[2] >= 0x80 : item[2] != 0);
    }

    private static bool TryGetValueOffset(ReadOnlySpan<byte> rlp, out int offset)
    {
        offset = 0;
        if (rlp.IsEmpty || rlp[0] < 0xc0) return false;
        int pos = rlp[0] <= 0xf7 ? 1 : 1 + (rlp[0] - 0xf7);
        if (pos >= rlp.Length) return false;

        byte first = rlp[pos];
        int pathStart, pathLength;
        if (first < 0x80) { pathStart = pos; pathLength = 1; }
        else if (first <= 0xb7) { pathStart = pos + 1; pathLength = first - 0x80; }
        else return false;

        if (pathLength == 0 || pathStart >= rlp.Length || (rlp[pathStart] >> 4) is not (2 or 3)) return false;
        int next = pathStart + pathLength;
        if (next >= rlp.Length) return false;

        byte second = rlp[next];
        int secondEnd = second switch
        {
            < 0x80 => next + 1,
            <= 0xb7 => next + 1 + (second - 0x80),
            <= 0xbf => LongStringEnd(rlp, next, second - 0xb7),
            _ => int.MaxValue,
        };
        offset = next;
        return secondEnd == rlp.Length;
    }

    /// <summary>The 32-byte key of the leaf <paramref name="leafRlp"/> at <paramref name="path"/>: the path's nibbles then the leaf's.</summary>
    /// <param name="leafRlp">A leaf, as <see cref="IsLeaf"/> accepts.</param>
    public static ValueHash256 FullKey(in TreePath path, ReadOnlySpan<byte> leafRlp)
    {
        int pos = leafRlp[0] <= 0xf7 ? 1 : 1 + (leafRlp[0] - 0xf7);
        ReadOnlySpan<byte> hp = leafRlp[pos] < 0x80 ? leafRlp.Slice(pos, 1) : leafRlp.Slice(pos + 1, leafRlp[pos] - 0x80);

        ValueHash256 key = path.Path;
        Span<byte> bytes = key.BytesAsSpan;
        int nibble = path.Length;
        if ((hp[0] & 0x10) != 0 && nibble < 64) SetNibble(bytes, nibble++, hp[0] & 0x0F);
        for (int i = 1; i < hp.Length && nibble < 63; i++)
        {
            SetNibble(bytes, nibble++, hp[i] >> 4);
            SetNibble(bytes, nibble++, hp[i] & 0x0F);
        }

        return key;
    }

    /// <summary>Writes the leaf at nibble <paramref name="depth"/> of <paramref name="key"/> whose value item is <paramref name="value"/>.</summary>
    /// <returns>The RLP length.</returns>
    [SkipLocalsInit]
    public static int Write(in ValueHash256 key, int depth, ReadOnlySpan<byte> value, Span<byte> destination)
    {
        Span<byte> nibbles = stackalloc byte[64];
        int count = 64 - depth;
        ReadOnlySpan<byte> bytes = key.Bytes;
        for (int i = 0; i < count; i++)
        {
            int nibble = depth + i;
            nibbles[i] = (byte)((nibble & 1) == 0 ? bytes[nibble >> 1] >> 4 : bytes[nibble >> 1] & 0x0F);
        }

        return NodeRlp.WriteLeaf(nibbles[..count], value, destination);
    }

    private static int LongStringEnd(ReadOnlySpan<byte> rlp, int start, int lengthOfLength)
    {
        if (start + 1 + lengthOfLength > rlp.Length) return int.MaxValue;
        int length = 0;
        for (int i = 0; i < lengthOfLength; i++) length = (length << 8) | rlp[start + 1 + i];
        return start + 1 + lengthOfLength + length;
    }

    private static void SetNibble(Span<byte> bytes, int nibble, int value)
    {
        ref byte b = ref bytes[nibble >> 1];
        b = (nibble & 1) == 0 ? (byte)((b & 0x0F) | (value << 4)) : (byte)((b & 0xF0) | value);
    }
}
