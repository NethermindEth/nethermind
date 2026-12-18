// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>Stores state trie leaves as stubs and rebuilds each leaf from the only flat account under its path.</summary>
/// <remarks>
/// The flat account key keeps 20 of the 32 hash bytes, and a leaf needs all of them. In place of the leaf the trie column
/// keeps a <see cref="StubLength"/>-byte stub with the other 12. No node RLP starts with a zero byte, so a stub is never
/// taken for a node.
/// </remarks>
internal static class StateLeafElision
{
    private const int FlatKeyLength = 20;
    public const int KeySuffixLength = 32 - FlatKeyLength;
    public const int StubLength = 1 + KeySuffixLength;
    private const int MaxLeafLength = 256;

    public static bool IsStub(ReadOnlySpan<byte> rlp) => rlp.Length == StubLength && rlp[0] == 0;

    /// <summary>Writes the stub for the leaf <paramref name="leafRlp"/> at <paramref name="path"/>.</summary>
    public static void WriteStub(in TreePath path, ReadOnlySpan<byte> leafRlp, Span<byte> stub)
    {
        ValueHash256 key = LeafRlp.FullKey(path, leafRlp);
        stub[0] = 0;
        key.Bytes[FlatKeyLength..].CopyTo(stub[1..]);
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
        AccountStruct account = default;
        using (IPersistence.IFlatIterator iterator = reader.CreateAccountIterator(path.ToLowerBoundPath(), AccountRangeEnd(path)))
        {
            while (iterator.MoveNext())
            {
                if (++count > 1 || !AccountDecoder.Slim.TryDecodeStruct(iterator.CurrentValue, out account)) return false;
                key = iterator.CurrentKey;
            }
        }

        if (count != 1) return false;

        keySuffix.CopyTo(key.BytesAsSpan[FlatKeyLength..]);
        Span<byte> accountRlp = stackalloc byte[MaxLeafLength];
        int contentLength = AccountDecoder.Instance.GetContentLength(account);
        int accountLength = Rlp.LengthOfSequence(contentLength);
        Serialization.FluentRlp.RlpWriter writer = Serialization.FluentRlp.RlpWriter.ContentWriter(accountRlp[..accountLength]);
        AccountDecoder.Instance.Encode(account, ref writer, contentLength);

        Span<byte> rlp = stackalloc byte[MaxLeafLength];
        int length = LeafRlp.Write(key, path.Length, accountRlp[..accountLength], rlp);
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected) return false;

        action(rlp[..length], arg);
        return true;
    }

    /// <summary>The first flat account key above every key under <paramref name="path"/>, as the account iterator's end is exclusive.</summary>
    private static ValueHash256 AccountRangeEnd(in TreePath path)
    {
        ValueHash256 end = path.ToUpperBoundPath();
        Span<byte> key = end.BytesAsSpan[..FlatKeyLength];
        for (int i = FlatKeyLength - 1; i >= 0; i--)
        {
            if (++key[i] != 0) return end;
        }

        return ValueKeccak.MaxValue;
    }
}
