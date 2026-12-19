// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;

namespace Nethermind.Evm;

/// <summary>
/// EIP-8565 vouch storage of one transaction: the account and key pairs that hold a non-zero value, journaled so a
/// snapshot restore undoes the writes made after it.
/// </summary>
/// <remarks>
/// Only ecRecover reads it, and only to test for a non-zero value, so a pair is held as present or absent rather than
/// with its value. Each journal entry flipped its pair, so undoing it flips the pair back.
/// </remarks>
internal sealed class VouchStorage
{
    private readonly HashSet<StorageCell> _vouched = [with(StorageCell.EqualityComparer)];
    private readonly List<StorageCell> _changes = [];

    public bool Contains(in StorageCell cell) => _vouched.Contains(cell);

    /// <summary>Sets <paramref name="cell"/> to a non-zero value when <paramref name="vouches"/> holds, else to zero.</summary>
    public void Set(in StorageCell cell, bool vouches)
    {
        if (vouches ? _vouched.Add(cell) : _vouched.Remove(cell)) _changes.Add(cell);
    }

    public int TakeSnapshot() => _changes.Count;

    /// <summary>Undoes the writes made after <paramref name="snapshot"/>; a snapshot taken before a <see cref="Clear"/> undoes nothing.</summary>
    public void Restore(int snapshot)
    {
        if (snapshot >= _changes.Count) return;

        for (int i = _changes.Count - 1; i >= snapshot; i--)
        {
            StorageCell cell = _changes[i];
            if (!_vouched.Remove(cell)) _vouched.Add(cell);
        }

        _changes.RemoveRange(snapshot, _changes.Count - snapshot);
    }

    public void Clear()
    {
        _vouched.Clear();
        _changes.Clear();
    }
}
