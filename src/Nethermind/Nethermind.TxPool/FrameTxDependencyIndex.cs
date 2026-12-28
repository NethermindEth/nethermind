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
/// <remarks>Account granularity is a conservative superset of the spec's slot granularity, except for an account
/// the prefix relies on only through its code, which is compared by code hash. A missed entry
/// is a missed revalidation, so mutation and collection are serialized rather than reasoned about lock-free.</remarks>
internal sealed class FrameTxDependencyIndex
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ValueHash256, FrameTxDependency[]> _byTx = [];
    private readonly Dictionary<AddressAsKey, Dictionary<ValueHash256, ValueHash256?>> _byAccount = [];

    public int Count
    {
        get { lock (_lock) return _byTx.Count; }
    }

    /// <summary>Indexes <paramref name="hash"/> under each of <paramref name="dependencies"/>, replacing any earlier entry.</summary>
    public void Set(ValueHash256 hash, FrameTxDependency[] dependencies)
    {
        lock (_lock) SetLocked(hash, dependencies);
    }

    /// <summary>Re-indexes <paramref name="hash"/> under <paramref name="dependencies"/>, doing nothing if it is no longer tracked.</summary>
    /// <remarks>The membership test and the write share this index's lock, so a removal racing a caller that read
    /// the transaction earlier — block production evicting while its prefix re-simulates — either lands first and
    /// leaves nothing to re-index, or lands after and clears what was written. A recreated entry would leak: later
    /// heads skip the absent transaction without cleaning up after it, and no removal is left to run.
    /// Membership stands in for entry identity because admission takes the pool's head read lock and revalidation
    /// its write lock, so the same hash cannot be re-admitted between a caller's read and its update.</remarks>
    public void Update(ValueHash256 hash, FrameTxDependency[] dependencies)
    {
        lock (_lock)
        {
            if (!_byTx.ContainsKey(hash)) return;

            SetLocked(hash, dependencies);
        }
    }

    public void Remove(ValueHash256 hash)
    {
        lock (_lock) RemoveLocked(hash);
    }

    /// <summary>Adds to <paramref name="into"/> every indexed transaction depending on a changed account, unless it relies
    /// only on that account's code and the code is still the one it was judged against.</summary>
    /// <param name="currentCodeHash">Reads an account's code hash at the new head, or <c>null</c> to treat its code as changed.</param>
    public void CollectAffected(IReadOnlyList<AddressAsKey> changedAccounts, Func<Address, ValueHash256?> currentCodeHash, HashSet<ValueHash256> into)
    {
        lock (_lock)
        {
            for (int i = 0; i < changedAccounts.Count; i++)
            {
                if (!_byAccount.TryGetValue(changedAccounts[i], out Dictionary<ValueHash256, ValueHash256?>? dependents)) continue;

                ValueHash256? codeHash = null;
                bool codeHashRead = false;
                foreach ((ValueHash256 hash, ValueHash256? judgedCodeHash) in dependents)
                {
                    if (judgedCodeHash is not null && !codeHashRead)
                    {
                        codeHash = currentCodeHash(changedAccounts[i]);
                        codeHashRead = true;
                    }

                    if (judgedCodeHash is null || judgedCodeHash != codeHash) into.Add(hash);
                }
            }
        }
    }

    /// <summary>Adds every indexed transaction, for heads whose change list does not describe everything that moved.</summary>
    public void CollectAll(HashSet<ValueHash256> into)
    {
        lock (_lock) into.UnionWith(_byTx.Keys);
    }

    private void SetLocked(ValueHash256 hash, FrameTxDependency[] dependencies)
    {
        RemoveLocked(hash);
        if (dependencies.Length == 0) return;

        _byTx[hash] = dependencies;
        foreach ((AddressAsKey account, ValueHash256? judgedCodeHash) in dependencies)
        {
            if (!_byAccount.TryGetValue(account, out Dictionary<ValueHash256, ValueHash256?>? dependents))
            {
                _byAccount[account] = dependents = [];
            }

            if (!dependents.TryAdd(hash, judgedCodeHash) && dependents[hash] != judgedCodeHash) dependents[hash] = null;
        }
    }

    private void RemoveLocked(ValueHash256 hash)
    {
        if (!_byTx.Remove(hash, out FrameTxDependency[]? dependencies)) return;

        foreach ((AddressAsKey account, _) in dependencies)
        {
            if (_byAccount.TryGetValue(account, out Dictionary<ValueHash256, ValueHash256?>? dependents) && dependents.Remove(hash) && dependents.Count == 0)
            {
                _byAccount.Remove(account);
            }
        }
    }
}

/// <summary>An account a pending frame transaction's validation prefix depends on.</summary>
/// <param name="JudgedCodeHash">The code hash the last verdict used, when only the account's code can change that verdict;
/// <c>null</c> when any change of the account can.</param>
internal readonly record struct FrameTxDependency(AddressAsKey Account, ValueHash256? JudgedCodeHash = null);
