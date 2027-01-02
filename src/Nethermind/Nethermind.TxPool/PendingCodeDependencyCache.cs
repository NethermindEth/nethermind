// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.Tracing;

namespace Nethermind.TxPool;

/// <summary>
/// Tracks the code dependencies of pending EIP-8141 frame transactions for revalidation and per-account limits.
/// </summary>
/// <remarks>Keyed by transaction hash, so release is idempotent and cannot drift from what was reserved.
/// The limit applies to mutable code under EIP-8298, accounts EIP-8151 ecRecover returned and EIP-7702 delegates
/// of paymasters. Other Keystore callees are tracked without taking a slot. Each transaction takes at most one
/// slot per account across all frames, even if the prefix also uses the account as a Keystore callee.</remarks>
internal sealed class PendingCodeDependencyCache
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ValueHash256, FrameTxCodeDependency[]> _byTx = [];
    private readonly Dictionary<AddressAsKey, int> _pendingByAccount = [];

    /// <summary>Pending transactions currently holding a slot for <paramref name="account"/>.</summary>
    public int GetPendingCount(Address account)
    {
        lock (_lock) return _pendingByAccount.TryGetValue(account, out int count) ? count : 0;
    }

    /// <summary>Records <paramref name="dependencies"/> for <paramref name="txHash"/> unless that would put any account over <paramref name="cap"/>.</summary>
    /// <param name="replaced">The pending transaction <paramref name="txHash"/> replaces, whose slots count as free: it leaves the pool
    /// once the replacement is pooled.</param>
    /// <param name="recorded">Whether this call recorded the entry, and so owes its release if the transaction is not pooled.</param>
    /// <returns><see langword="false"/>, recording nothing, when a required slot is unavailable.</returns>
    /// <remarks>A hash already recorded keeps its entry: a concurrent duplicate admission must not count twice.</remarks>
    public bool TryReserve(in ValueHash256 txHash, IReadOnlyList<FrameTxCodeDependency> dependencies, ValueHash256? replaced, int cap, out bool recorded)
    {
        recorded = false;
        if (dependencies.Count == 0) return true;

        lock (_lock)
        {
            if (_byTx.ContainsKey(txHash)) return true;

            // Looked up under the lock, so a replaced transaction a racing removal already released frees nothing twice.
            FrameTxCodeDependency[]? released = replaced is { } replacedHash ? _byTx.GetValueOrDefault(replacedHash) : null;
            foreach (FrameTxCodeDependency dependency in dependencies)
            {
                if (!CanTakeSlot(dependency, released, cap)) return false;
            }

            AddLocked(txHash, dependencies);
            recorded = true;
            return true;
        }
    }

    /// <summary>Replaces the dependencies of a pooled transaction with those revalidation re-simulated.</summary>
    /// <param name="added">Whether a transaction untracked until now gained an entry, which the caller must release
    /// if an eviction racing revalidation has already left it unpooled.</param>
    /// <returns><see langword="false"/>, leaving the old entry for the eviction to release, when a new slot would exceed <paramref name="cap"/>.</returns>
    public bool TryUpdate(in ValueHash256 txHash, IReadOnlyList<FrameTxCodeDependency> dependencies, int cap, out bool added)
    {
        added = false;
        lock (_lock)
        {
            FrameTxCodeDependency[]? previous = _byTx.GetValueOrDefault(txHash);
            if (previous is null && dependencies.Count == 0) return true;

            foreach (FrameTxCodeDependency dependency in dependencies)
            {
                if (!CanTakeSlot(dependency, previous, cap)) return false;
            }

            RemoveLocked(txHash);
            if (dependencies.Count > 0) AddLocked(txHash, dependencies);
            added = previous is null;
            return true;
        }
    }

    /// <summary>Releases whatever <paramref name="txHash"/> reserved; a no-op when it reserved nothing.</summary>
    public void Release(in ValueHash256 txHash)
    {
        lock (_lock) RemoveLocked(txHash);
    }

    /// <summary>The accounts <paramref name="txHash"/> depends on, including accounts for which it holds no slot.</summary>
    public FrameTxCodeDependency[] Get(in ValueHash256 txHash)
    {
        lock (_lock) return _byTx.TryGetValue(txHash, out FrameTxCodeDependency[]? dependencies) ? dependencies : [];
    }

    /// <summary>Whether <paramref name="dependency"/> fits after crediting any slot held by <paramref name="released"/>.</summary>
    private bool CanTakeSlot(in FrameTxCodeDependency dependency, FrameTxCodeDependency[]? released, int cap)
    {
        if (!dependency.CountsTowardAccountLimit) return true;
        Address account = dependency.Account;
        int freed = released is not null && HoldsSlot(released, released.Length, account) ? 1 : 0;
        return _pendingByAccount.GetValueOrDefault(account) - freed < cap;
    }

    private void AddLocked(in ValueHash256 txHash, IReadOnlyList<FrameTxCodeDependency> dependencies)
    {
        FrameTxCodeDependency[] recorded = new FrameTxCodeDependency[dependencies.Count];
        for (int i = 0; i < recorded.Length; i++)
        {
            recorded[i] = dependencies[i];
            // Counted once per transaction, should an account be listed twice.
            if (!recorded[i].CountsTowardAccountLimit || HoldsSlot(recorded, i, recorded[i].Account)) continue;
            _pendingByAccount[recorded[i].Account] = _pendingByAccount.GetValueOrDefault(recorded[i].Account) + 1;
        }

        _byTx[txHash] = recorded;
    }

    private static bool HoldsSlot(FrameTxCodeDependency[] dependencies, int count, Address account)
    {
        for (int i = 0; i < count; i++)
        {
            if (dependencies[i].CountsTowardAccountLimit && dependencies[i].Account == account) return true;
        }

        return false;
    }

    private void RemoveLocked(in ValueHash256 txHash)
    {
        if (!_byTx.Remove(txHash, out FrameTxCodeDependency[]? dependencies)) return;

        for (int i = 0; i < dependencies.Length; i++)
        {
            FrameTxCodeDependency dependency = dependencies[i];
            if (!dependency.CountsTowardAccountLimit || HoldsSlot(dependencies, i, dependency.Account)) continue;
            int remaining = _pendingByAccount[dependency.Account] - 1;
            if (remaining == 0) _pendingByAccount.Remove(dependency.Account);
            else _pendingByAccount[dependency.Account] = remaining;
        }
    }
}
