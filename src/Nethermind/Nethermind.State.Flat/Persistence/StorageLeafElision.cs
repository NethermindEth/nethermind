// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Runtime.CompilerServices;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>Rebuilds the storage trie leaves a <see cref="FlatTrieLayout"/> leaves out of the trie columns.</summary>
/// <remarks>
/// A storage node at a path whose flat key range holds exactly one non-zero slot is that slot's leaf, so the flat column
/// already holds everything the leaf encodes. A zero-valued flat slot is not in the trie, so it is skipped.
/// </remarks>
internal static class StorageLeafElision
{
    // A leaf of a full 64-nibble remainder and a 32-byte value: list header, hex prefix and value, each with its string header.
    private const int MaxLeafLength = 2 + (1 + 33) + (1 + 33);

    /// <summary>Rebuilds the leaf at <paramref name="path"/> from the flat slot under it and passes it to <paramref name="action"/>.</summary>
    /// <param name="hash">The expected hash, or null when the caller does not know it.</param>
    /// <returns>Whether exactly one non-zero slot is under the path and, when <paramref name="hash"/> is given, the rebuilt leaf hashes to it.</returns>
    [SkipLocalsInit]
    public static bool TryRebuild<TArg>(IPersistence.IPersistenceReader reader, in ValueHash256 address, in TreePath path, ValueHash256? hash,
        ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct
    {
        int count = 0;
        ValueHash256 key = default;
        Span<byte> value = stackalloc byte[ValueHash256.MemorySize];
        int valueLength = 0;
        using (IPersistence.IFlatIterator iterator = reader.CreateStorageIterator(address, path.ToLowerBoundPath(), path.ToUpperBoundPath()))
        {
            while (iterator.MoveNext())
            {
                ReadOnlySpan<byte> current = iterator.CurrentValue.WithoutLeadingZeros();
                if (current.IsEmpty) continue;
                if (++count > 1 || current.Length > ValueHash256.MemorySize) return false;

                key = iterator.CurrentKey;
                current.CopyTo(value);
                valueLength = current.Length;
                // A leaf that hashes to the expected hash proves that its slot is the only one under the path,
                // so the rest of the range need not be read.
                if (hash is not null) break;
            }
        }

        if (count != 1) return false;

        Span<byte> valueItem = stackalloc byte[ValueHash256.MemorySize + 1];
        int valueItemLength = Rlp.Encode(value[..valueLength], valueItem);
        Span<byte> rlp = stackalloc byte[MaxLeafLength];
        int length = LeafRlp.Write(key, path.Length, valueItem[..valueItemLength], rlp);
        if (hash is { } expected && ValueKeccak.Compute(rlp[..length]) != expected) return false;

        action(rlp[..length], arg);
        return true;
    }
}
