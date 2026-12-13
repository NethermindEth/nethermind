// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

/// <summary>
/// Remembers the Keccak hash and the analysed <see cref="CodeInfo"/> of code that arrives in state overrides.
/// </summary>
/// <remarks>
/// Each of four tables uses different bits of the content hash, so codes that collide in one can coexist
/// in the next. Every hit compares all bytes. Immutable entries move as a unit, so a concurrent lookup
/// can miss an entry in transit but never observes a hash paired with another contract's code.
/// Reusing the CodeInfo also preserves its jump analysis and any attached frame runner state.
/// </remarks>
internal static class OverrideCodeCache
{
    private const int TableBits = 6;
    private const int TableSize = 1 << TableBits;
    private const int TableCount = 4;
    private const int MaxCachedLength = 64 * 1024;

    private sealed class Entry(in ValueHash256 hash, CodeInfo info, int tag)
    {
        public readonly int Tag = tag;
        public readonly ValueHash256 Hash = hash;
        public readonly CodeInfo Info = info;
    }

    [InlineArray(TableSize * TableCount)]
    private struct EntryTable
    {
        private Entry? _element0;
    }

    private static EntryTable _entries;

    private static ref Entry? Slot(int tag, int table) =>
        ref _entries[table * TableSize + ((tag >> (table * TableBits)) & (TableSize - 1))];

    /// <summary>Returns the Keccak hash and a <see cref="CodeInfo"/> of <paramref name="code"/>.</summary>
    /// <param name="code">
    /// Kept by reference and served to later callers with equal bytes, so it must not be modified afterwards,
    /// as the world state already assumes of override code.
    /// </param>
    public static void Resolve(byte[] code, out ValueHash256 codeHash, out CodeInfo codeInfo)
    {
        if (code.Length == 0 || code.Length > MaxCachedLength)
        {
            codeHash = code.Length == 0 ? ValueKeccak.OfAnEmptyString : ValueKeccak.Compute(code);
            codeInfo = new CodeInfo(code);
            return;
        }

        int tag = ((ReadOnlySpan<byte>)code).FastHash();
        for (int table = 0; table < TableCount; table++)
        {
            Entry? entry = Volatile.Read(ref Slot(tag, table));
            // An entry only moves past a slot when replaced. Occupied slots never become empty.
            if (entry is null) break;
            if (entry.Tag == tag && entry.Info.CodeSpan.SequenceEqual(code))
            {
                codeHash = entry.Hash;
                codeInfo = entry.Info;
                return;
            }
        }

        codeHash = ValueKeccak.Compute(code);
        codeInfo = new CodeInfo(code);
        Entry? insert = new(codeHash, codeInfo, tag);
        for (int table = 0; table < TableCount && insert is not null; table++)
            insert = Interlocked.Exchange(ref Slot(insert.Tag, table), insert);
    }
}
