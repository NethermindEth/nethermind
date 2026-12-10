// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.TxPool;

/// <summary>
/// Maps the chain-head accounts a pending EIP-8141 frame transaction's validation prefix depends on
/// back to that transaction, so a new head only revalidates the prefixes it could have invalidated.
/// </summary>
/// <remarks>Account granularity is a conservative superset of the spec's slot granularity. A missed entry
/// is a missed revalidation, so mutation and collection are serialized rather than reasoned about lock-free.</remarks>
internal sealed class FrameTxDependencyIndex
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ValueHash256, (AddressAsKey[] Accounts, AddressAsKey[] Signers)> _byTx = [];
    private readonly Dictionary<AddressAsKey, HashSet<ValueHash256>> _byAccount = [];
    private readonly Dictionary<AddressAsKey, HashSet<ValueHash256>> _bySigner = [];

    public int Count
    {
        get { lock (_lock) return _byTx.Count; }
    }

    /// <summary>Indexes <paramref name="hash"/> under each of <paramref name="accounts"/>, replacing any earlier entry.</summary>
    /// <param name="signers">EIP-8151 signer dependencies, which affect the transaction only when their code class changes.</param>
    public void Set(ValueHash256 hash, AddressAsKey[] accounts, AddressAsKey[]? signers = null)
    {
        lock (_lock) SetLocked(hash, accounts, signers ?? []);
    }

    /// <summary>Re-indexes <paramref name="hash"/> under <paramref name="accounts"/>, doing nothing if it is no longer tracked.</summary>
    /// <remarks>The membership test and the write share this index's lock, so a removal racing a caller that read
    /// the transaction earlier — block production evicting while its prefix re-simulates — either lands first and
    /// leaves nothing to re-index, or lands after and clears what was written. A recreated entry would leak: later
    /// heads skip the absent transaction without cleaning up after it, and no removal is left to run.
    /// Membership stands in for entry identity because admission takes the pool's head read lock and revalidation
    /// its write lock, so the same hash cannot be re-admitted between a caller's read and its update.</remarks>
    public void Update(ValueHash256 hash, AddressAsKey[] accounts, AddressAsKey[]? signers = null)
    {
        lock (_lock)
        {
            if (!_byTx.ContainsKey(hash)) return;

            SetLocked(hash, accounts, signers ?? []);
        }
    }

    public void Remove(ValueHash256 hash)
    {
        lock (_lock) RemoveLocked(hash);
    }

    /// <summary>Adds to <paramref name="into"/> every indexed transaction depending on a changed account.</summary>
    /// <param name="signerClassChanged">Whether a changed account left the code class its signer dependencies recorded;
    /// every signer dependency is affected when omitted.</param>
    public void CollectAffected(IReadOnlyList<AddressAsKey> changedAccounts, HashSet<ValueHash256> into, Func<Address, bool>? signerClassChanged = null)
    {
        lock (_lock)
        {
            for (int i = 0; i < changedAccounts.Count; i++)
            {
                if (_byAccount.TryGetValue(changedAccounts[i], out HashSet<ValueHash256>? hashes)) into.UnionWith(hashes);
                if (_bySigner.TryGetValue(changedAccounts[i], out HashSet<ValueHash256>? signerHashes)
                    && (signerClassChanged is null || signerClassChanged(changedAccounts[i]))) into.UnionWith(signerHashes);
            }
        }
    }

    /// <summary>Adds every indexed transaction, for heads whose change list does not describe everything that moved.</summary>
    public void CollectAll(HashSet<ValueHash256> into)
    {
        lock (_lock) into.UnionWith(_byTx.Keys);
    }

    private void SetLocked(ValueHash256 hash, AddressAsKey[] accounts, AddressAsKey[] signers)
    {
        RemoveLocked(hash);
        if (accounts.Length == 0 && signers.Length == 0) return;

        _byTx[hash] = (accounts, signers);
        Add(_byAccount, accounts, hash);
        Add(_bySigner, signers, hash);
    }

    private void RemoveLocked(ValueHash256 hash)
    {
        if (!_byTx.Remove(hash, out (AddressAsKey[] Accounts, AddressAsKey[] Signers) entry)) return;

        Remove(_byAccount, entry.Accounts, hash);
        Remove(_bySigner, entry.Signers, hash);
    }

    private static void Add(Dictionary<AddressAsKey, HashSet<ValueHash256>> index, AddressAsKey[] accounts, ValueHash256 hash)
    {
        foreach (AddressAsKey account in accounts)
        {
            if (!index.TryGetValue(account, out HashSet<ValueHash256>? hashes))
            {
                index[account] = hashes = [];
            }

            hashes.Add(hash);
        }
    }

    private static void Remove(Dictionary<AddressAsKey, HashSet<ValueHash256>> index, AddressAsKey[] accounts, ValueHash256 hash)
    {
        foreach (AddressAsKey account in accounts)
        {
            if (index.TryGetValue(account, out HashSet<ValueHash256>? hashes) && hashes.Remove(hash) && hashes.Count == 0)
            {
                index.Remove(account);
            }
        }
    }
}
