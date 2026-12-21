// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>Stores state trie leaves as stubs and rebuilds each leaf from the flat account its stub names.</summary>
/// <remarks>
/// The flat account key keeps 20 of the 32 hash bytes, and a leaf needs all of them. In place of the leaf the trie column
/// keeps a <see cref="StubLength"/>-byte stub with the whole key. The other 12 bytes alone do not tell which flat account
/// the leaf is: snap sync can store a leaf at a path that, at a later pivot, has more accounts under it. No node RLP
/// starts with a zero byte, so a stub is never taken for a node.
/// </remarks>
internal static class StateLeafElision
{
    public const int StubLength = 1 + ValueHash256.MemorySize;
    private const int MaxLeafLength = 256;

    public static bool IsStub(ReadOnlySpan<byte> rlp) => rlp.Length == StubLength && rlp[0] == 0;

    /// <summary>The account hash of the leaf the stub <paramref name="stub"/> stands for.</summary>
    public static ValueHash256 Key(ReadOnlySpan<byte> stub) => new(stub[1..]);

    /// <summary>Writes the stub for the leaf <paramref name="leafRlp"/> at <paramref name="path"/>.</summary>
    public static void WriteStub(in TreePath path, ReadOnlySpan<byte> leafRlp, Span<byte> stub)
    {
        stub[0] = 0;
        LeafRlp.FullKey(path, leafRlp).Bytes.CopyTo(stub[1..]);
    }

    /// <summary>Rebuilds the leaf at <paramref name="path"/> of the account <paramref name="key"/> from its flat account.</summary>
    /// <param name="hash">The expected hash, or null when the caller does not know it.</param>
    /// <returns>Whether the flat account is there and, when <paramref name="hash"/> is given, the rebuilt leaf hashes to it.</returns>
    [SkipLocalsInit]
    public static bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, in TreePath path, in ValueHash256 key, ValueHash256? hash,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        if (reader.GetAccountRaw(key) is not { } slim || !AccountDecoder.Slim.TryDecodeStruct(slim, out AccountStruct account)) return false;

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
}
