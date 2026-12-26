// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.RocksDbBindings;

namespace Nethermind.Db.Rocks;

internal static class IteratorExtensions
{
    /// <summary>Whether the iterator is on a key; false means that no key remains.</summary>
    /// <remarks>A failed read also makes a RocksDB iterator invalid, so only its status tells it from the end of the data.</remarks>
    /// <exception cref="RocksDbException">The iterator stopped on a read error.</exception>
    public static bool IsValidOrThrow(this Iterator iterator)
    {
        if (iterator.Valid()) return true;
        iterator.ThrowIfError();
        return false;
    }
}
