// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Evm;

/// <summary>An EIP-7851 pending delegation indicator and its code hash, written as code when the top-level frame succeeds.</summary>
/// <remarks>A class, so the journal's list shares the code of every reference-type list in a NativeAOT image.</remarks>
internal sealed class PendingDelegation(Address address, ValueHash256 codeHash, byte[] code, int previous)
{
    public Address Address { get; } = address;
    public ValueHash256 CodeHash { get; } = codeHash;
    public byte[] Code { get; } = code;

    /// <summary>The index of the account's previous recording, or -1.</summary>
    public int Previous { get; } = previous;
}

/// <summary>
/// EIP-7851 pending delegation indicators in recording order, indexed by account so a lookup and a snapshot restore
/// cost no more than the recordings they touch.
/// </summary>
internal sealed class PendingDelegationJournal
{
    private readonly List<PendingDelegation> _recorded = [];
    private readonly Dictionary<AddressAsKey, int> _latest = [];

    public int Count => _recorded.Count;

    /// <summary>The index of the latest recording of each account.</summary>
    public Dictionary<AddressAsKey, int>.ValueCollection LatestIndices => _latest.Values;

    public PendingDelegation this[int index] => _recorded[index];

    /// <summary>Gets the latest recording for <paramref name="address"/>, if any.</summary>
    public bool TryGetLatest(Address address, [NotNullWhen(true)] out PendingDelegation? pending)
    {
        pending = _latest.TryGetValue(address, out int index) ? _recorded[index] : null;
        return pending is not null;
    }

    public int TakeSnapshot() => _recorded.Count;

    /// <summary>Drops the recordings made after <paramref name="snapshot"/>; a snapshot taken before a <see cref="Clear"/> drops nothing.</summary>
    public void Restore(int snapshot)
    {
        if (snapshot >= _recorded.Count) return;

        for (int i = _recorded.Count - 1; i >= snapshot; i--)
        {
            PendingDelegation pending = _recorded[i];
            if (pending.Previous < 0) _latest.Remove(pending.Address);
            else _latest[pending.Address] = pending.Previous;
        }

        _recorded.RemoveRange(snapshot, _recorded.Count - snapshot);
    }

    public void Record(Address address, byte[] code)
    {
        ref int latest = ref CollectionsMarshal.GetValueRefOrAddDefault(_latest, address, out bool exists);
        _recorded.Add(new PendingDelegation(address, ValueKeccak.Compute(code), code, exists ? latest : -1));
        latest = _recorded.Count - 1;
    }

    public void Clear()
    {
        _recorded.Clear();
        _latest.Clear();
    }
}
