// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Nethermind.Core.Collections;
using Nethermind.Int256;

namespace Nethermind.Core.BlockAccessLists;

/// <summary>
/// Block-level access list assembled by merging <see cref="BlockAccessListAtIndex"/> contributions
/// (one per transaction). Ready for RLP encoding.
/// </summary>
/// <remarks>
/// Address ordering is deferred to the encoder boundary, not paid on every per-tx merge.
/// </remarks>
public class GeneratedBlockAccessList
{
    private readonly Dictionary<AddressAsKey, GeneratedAccountChanges> _accountChanges = [with(GenericEqualityComparer.GetOptimized<AddressAsKey>())];

    /// <summary>
    /// Insertion-ordered view over the BAL's accounts.
    /// struct enumerator; <c>.Count</c> exposes the underlying dictionary size.
    /// </summary>
    public GeneratedAccountChangesView AccountChanges => new(_accountChanges);

    /// <summary>
    /// Address-sorted snapshot; pooled, dispose after use.
    /// </summary>
    public ArrayPoolListRef<GeneratedAccountChanges> GetSortedAccountChanges()
    {
        ArrayPoolListRef<GeneratedAccountChanges> result = new(_accountChanges.Count);
        foreach (GeneratedAccountChanges ac in _accountChanges.Values) result.Add(ac);
        result.AsSpan().Sort(default(AddressOrder));
        return result;
    }

    /// <remarks>A struct, so the sort calls it directly rather than through <see cref="IComparable{T}"/>.</remarks>
    private readonly struct AddressOrder : IComparer<GeneratedAccountChanges>
    {
        public int Compare(GeneratedAccountChanges? x, GeneratedAccountChanges? y) => x!.Address.CompareTo(y!.Address);
    }

    public bool HasAccount(Address address) => _accountChanges.ContainsKey(address);

    public GeneratedAccountChanges? GetAccountChanges(Address address)
        => _accountChanges.TryGetValue(address, out GeneratedAccountChanges? value) ? value : null;

    public int ItemCount
    {
        get
        {
            int count = _accountChanges.Count;
            foreach (GeneratedAccountChanges acc in _accountChanges.Values)
            {
                count += acc.StorageItemCount;
            }
            return count;
        }
    }

    /// <summary>
    /// Number of items <see cref="Merge"/> would add to <see cref="ItemCount"/> for <paramref name="other"/>,
    /// without merging it.
    /// </summary>
    /// <remarks>Walks only <paramref name="other"/>, so the cost is independent of the size of this list.</remarks>
    public int CountNewItems(BlockAccessListAtIndex other)
    {
        int count = 0;
        foreach (AccountChangesAtIndex sourceAccount in other.AccountChanges)
        {
            _accountChanges.TryGetValue(sourceAccount.Address, out GeneratedAccountChanges? target);
            if (target is null) count++;

            foreach (KeyValuePair<UInt256, StorageChange> change in sourceAccount.StorageChanges)
            {
                if (target is null || !target.HasStorageKey(change.Key)) count++;
            }

            foreach (UInt256 key in sourceAccount.StorageReads)
            {
                if (!sourceAccount.HasStorageChange(key) && (target is null || !target.HasStorageKey(key))) count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Merge a per-tx contribution into this block-level accumulator.
    /// </summary>
    public void Merge(BlockAccessListAtIndex other)
    {
        foreach (AccountChangesAtIndex sourceAccount in other.AccountChanges)
        {
            GeneratedAccountChanges target = CollectionsMarshal.GetValueRefOrAddDefault(_accountChanges, sourceAccount.Address, out _)
                ??= new GeneratedAccountChanges(sourceAccount.Address);
            target.Merge(sourceAccount);
        }
    }

    /// <summary>Merges a transaction that fits the remaining budget and reports how many distinct items it added.</summary>
    internal bool TryMergeWithinBudget(BlockAccessListAtIndex slice, long remaining, out int added)
    {
        long upperBound = slice.AccountCount;
        foreach (AccountChangesAtIndex account in slice.AccountChanges)
            upperBound += account.StorageChangeCount + account.StorageReads.Count;

        // Only a slice that might overflow needs a separate exact count before touching the accumulator.
        if (upperBound > remaining)
        {
            added = CountNewItems(slice);
            if (added > remaining) return false;
            Merge(slice);
            return true;
        }

        added = 0;
        foreach (AccountChangesAtIndex account in slice.AccountChanges)
        {
            ref GeneratedAccountChanges? entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_accountChanges, account.Address, out bool exists);
            GeneratedAccountChanges target = entry ??= new(account.Address);
            int before = target.StorageItemCount;
            target.Merge(account);
            added += target.StorageItemCount - before + (exists ? 0 : 1);
        }

        return true;
    }

    public void Clear() => _accountChanges.ClearAndTrim();

    /// <summary>Makes room for <paramref name="accounts"/> accounts without growing the account map as they merge in.</summary>
    internal void EnsureCapacity(int accounts) => _accountChanges.EnsureCapacity(accounts);
    public void Reset() => Clear();

    /// <summary>
    /// For tests only — builds the accountChanges dictionary directly.
    /// </summary>
    internal static GeneratedBlockAccessList FromAccounts(IEnumerable<GeneratedAccountChanges> accounts)
    {
        GeneratedBlockAccessList bal = new();
        foreach (GeneratedAccountChanges a in accounts)
        {
            bal._accountChanges.Add(a.Address, a);
        }
        return bal;
    }

    public override string ToString()
    {
        StringBuilder sb = new();
        sb.AppendLine($"GeneratedBlockAccessList (Accounts={_accountChanges.Count})");
        using ArrayPoolListRef<GeneratedAccountChanges> sorted = GetSortedAccountChanges();
        foreach (GeneratedAccountChanges ac in sorted)
        {
            sb.Append("  ").AppendLine(ac.ToString());
        }
        return sb.ToString();
    }
}
