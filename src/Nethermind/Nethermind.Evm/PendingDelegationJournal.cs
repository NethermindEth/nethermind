// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Evm;

/// <summary>An EIP-7851 pending delegation indicator and its code hash, written as code when the top-level frame succeeds.</summary>
internal readonly record struct PendingDelegation(Address Address, ValueHash256 CodeHash, byte[] Code);

/// <summary>
/// EIP-7851 pending delegation indicators in recording order, indexed by account so a lookup and a snapshot restore
/// cost no more than the recordings they touch.
/// </summary>
internal sealed class PendingDelegationJournal
{
    private readonly List<(PendingDelegation Pending, int Previous)> _recorded = [];
    private readonly Dictionary<AddressAsKey, int> _latest = [];

    public int Count => _recorded.Count;

    /// <summary>The index of the latest recording of each account.</summary>
    public Dictionary<AddressAsKey, int>.ValueCollection LatestIndices => _latest.Values;

    public PendingDelegation this[int index] => _recorded[index].Pending;

    public int TakeSnapshot() => _recorded.Count;

    /// <summary>Drops the recordings made after <paramref name="snapshot"/>; a snapshot taken before a <see cref="Clear"/> drops nothing.</summary>
    public void Restore(int snapshot)
    {
        if (snapshot >= _recorded.Count) return;

        for (int i = _recorded.Count - 1; i >= snapshot; i--)
        {
            (PendingDelegation pending, int previous) = _recorded[i];
            if (previous < 0) _latest.Remove(pending.Address);
            else _latest[pending.Address] = previous;
        }

        _recorded.RemoveRange(snapshot, _recorded.Count - snapshot);
    }

    public void Record(in PendingDelegation pending)
    {
        ref int latest = ref CollectionsMarshal.GetValueRefOrAddDefault(_latest, pending.Address, out bool exists);
        _recorded.Add((pending, exists ? latest : -1));
        latest = _recorded.Count - 1;
    }

    public void Clear()
    {
        _recorded.Clear();
        _latest.Clear();
    }
}
