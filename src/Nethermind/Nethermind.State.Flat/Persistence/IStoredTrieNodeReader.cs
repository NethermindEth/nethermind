// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>Reads trie nodes as the trie columns hold them, without rebuilding a node the layout does not store.</summary>
internal interface IStoredTrieNodeReader
{
    /// <summary>Returned when no node is stored at the path.</summary>
    const int NotStored = -1;

    /// <summary>Returned when the stored node is longer than the buffer.</summary>
    const int TooLong = -2;

    /// <summary>Copies the state trie node stored at <paramref name="path"/> into <paramref name="buffer"/>.</summary>
    /// <returns>The node length, <see cref="NotStored"/> or <see cref="TooLong"/>.</returns>
    int CopyStoredStateNode(in TreePath path, Span<byte> buffer);

    /// <summary>Copies the storage trie node of <paramref name="address"/> stored at <paramref name="path"/> into <paramref name="buffer"/>.</summary>
    /// <returns>The node length, <see cref="NotStored"/> or <see cref="TooLong"/>.</returns>
    int CopyStoredStorageNode(in ValueHash256 address, in TreePath path, Span<byte> buffer);
}
