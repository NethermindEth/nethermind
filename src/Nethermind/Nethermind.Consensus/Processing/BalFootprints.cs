// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.State;
using Nethermind.Int256;

namespace Nethermind.Consensus.Processing;

/// <summary>The mempool runs a block with a block access list (EIP-7928) may take over, by transaction index.</summary>
/// <remarks>
/// With a block access list the state each transaction starts from is known before any of them runs: the parent state
/// with the list's changes at lower indices. So each run is checked on its own, in parallel with the others: every value
/// it read must be the one that state holds, and every change it makes must be the one the list records at its index.
/// A run that passes is what execution would do, since execution decides only on the values it reads.
/// </remarks>
internal sealed class BalFootprints(Block block, TransactionFootprint?[] footprints)
{
    private readonly Hash256? _blockHash = block.Hash;
    private readonly ReadOnlyBlockAccessList _blockAccessList = block.BlockAccessList!;
    private readonly int _indices = block.Transactions.Length + 2;
    private int[]? _changesAt;

    [ThreadStatic] private static Dictionary<AddressAsKey, AccountChange>? _accounts;
    [ThreadStatic] private static HashSet<StorageCell>? _changedSlots;

    public int Count
    {
        get
        {
            int count = 0;
            foreach (TransactionFootprint? footprint in footprints)
            {
                if (footprint is not null) count++;
            }

            return count;
        }
    }

    /// <summary>The run of <paramref name="tx"/>, at <paramref name="index"/> in the block <paramref name="header"/> heads.</summary>
    public TransactionFootprint? Find(int index, Transaction tx, BlockHeader header)
    {
        if ((uint)index >= (uint)footprints.Length || _blockHash is null || header.Hash != _blockHash) return null;
        TransactionFootprint? footprint = footprints[index];
        return footprint is not null && ReferenceEquals(footprint.Transaction, tx) ? footprint : null;
    }

    /// <summary>
    /// Why <paramref name="footprint"/> is not the execution of the transaction at <paramref name="balIndex"/>; null when it
    /// is: it read the values <paramref name="preState"/> holds and makes exactly the changes the block access list records
    /// there.
    /// </summary>
    /// <param name="preState">The state before the transaction, below any recording of accesses.</param>
    /// <param name="describe">Whether to build <paramref name="detail"/>; it costs an allocation per rejected run.</param>
    /// <param name="detail">What did not hold, for a log line; null when the run holds or <paramref name="describe"/> is false.</param>
    /// <returns>A reason from a closed set, fit for a metric label.</returns>
    /// <remarks>
    /// Only runs that change balances, nonces and storage slots are taken: their changes follow from the starting values
    /// alone. Storage is read without marking a declared read as covered: coverage is block-wide, and a run that does not
    /// hold may have read slots execution does not. A value or slot the list does not declare throws, as execution would;
    /// the caller treats any throw as the run not holding.
    /// </remarks>
    public string? Reject(TransactionFootprint footprint, BlockAccessListBasedWorldState preState, uint balIndex, bool describe, out string? detail)
    {
        detail = null;
        IUncoveredStorageReader uncovered = preState;
        if (balIndex == 0 || balIndex >= _indices) return "index";
        if (NonReplayableEffect(footprint) is { } kind)
        {
            if (describe) detail = $"effect {kind}";
            return "effect";
        }

        foreach (ref readonly AccountPrecondition account in footprint.Accounts)
        {
            if (!account.IsMet(preState))
            {
                if (describe) detail = DescribeAccountMismatch(in account, preState);
                return "account";
            }
        }

        foreach (ref readonly SlotPrecondition slot in footprint.Slots)
        {
            uncovered.GetUncovered(in slot.Cell, out UInt256 value);
            if (value != slot.Value)
            {
                if (describe) detail = $"slot {slot.Cell}: read {slot.Value}, state {value}";
                return "slot";
            }
        }

        return ChangesMismatch(footprint, preState, uncovered, balIndex, describe, out detail);
    }

    // The sender's nonce is set, not incremented: the processor writes it together with the deferred gas debit.
    internal static EffectKind? NonReplayableEffect(TransactionFootprint footprint)
    {
        foreach (ref readonly StateEffect effect in footprint.Effects)
        {
            switch (effect.Kind)
            {
                case EffectKind.SetStorage or EffectKind.AddToBalance or EffectKind.AddToBalanceAndCreateIfNotExists or EffectKind.SubtractFromBalance:
                    break;
                // A nonce set to zero records no change, which a change counted here would miss.
                case EffectKind.IncrementNonce or EffectKind.SetNonce when effect.Nonce != 0:
                    break;
                default:
                    return effect.Kind;
            }
        }

        return null;
    }

    private static string DescribeAccountMismatch(in AccountPrecondition account, BlockAccessListBasedWorldState preState)
    {
        Address address = account.Address;
        AccountFields fields = account.Fields;
        if ((fields & AccountFields.Existence) != 0 && preState.AccountExists(address) != account.Exists)
            return $"account {address} existence: read {account.Exists}, state {!account.Exists}";
        if ((fields & AccountFields.Liveness) != 0 && preState.IsDeadAccount(address) != account.IsDead)
            return $"account {address} liveness: read dead={account.IsDead}, state dead={!account.IsDead}";
        if ((fields & AccountFields.Nonce) != 0 && preState.GetNonce(address) is var nonce && nonce != account.Nonce)
            return $"account {address} nonce: read {account.Nonce}, state {nonce}";
        UInt256 balance = preState.GetBalance(address);
        if ((fields & AccountFields.Balance) != 0 && balance != account.Balance)
            return $"account {address} balance: read {account.Balance}, state {balance}";
        if (balance < account.MinimumBalance)
            return $"account {address} minimum balance: needs {account.MinimumBalance}, state {balance}";
        return $"account {address} code: read {account.CodeHash}, state {preState.GetCodeHash(address)}";
    }

    // The changes the run makes, as the generated access list would hold them: a balance, nonce or slot ends at a value
    // other than the one it started at. Each is compared with the suggested list at the index, and their number with the
    // changes the list records there, so a change only the list records is caught too.
    private string? ChangesMismatch(TransactionFootprint footprint, BlockAccessListBasedWorldState preState, IUncoveredStorageReader uncovered,
        uint balIndex, bool describe, out string? detail)
    {
        detail = null;
        // Reused per worker thread: the check runs for each transaction of a block on the parallel path.
        Dictionary<AddressAsKey, AccountChange> accounts = _accounts ??= [];
        accounts.Clear();
        // A run records each write, so a slot written twice is one change.
        HashSet<StorageCell> changedSlots = _changedSlots ??= [];
        changedSlots.Clear();
        int changes = 0;
        foreach (ref readonly StateEffect effect in footprint.Effects)
        {
            if (effect.Kind == EffectKind.SetStorage)
            {
                uncovered.GetUncovered(in effect.Cell, out UInt256 before);
                if (effect.Value == before) continue;
                if (!StorageChangedTo(effect.Address, in effect.Cell.Index, balIndex, in effect.Value))
                {
                    if (describe) detail = $"storage {effect.Cell}: run {before} -> {effect.Value}, not in the list at {balIndex}";
                    return "change";
                }

                if (changedSlots.Add(effect.Cell)) changes++;
                continue;
            }

            ref AccountChange account = ref CollectionsMarshal.GetValueRefOrAddDefault(accounts, effect.Address, out bool exists);
            if (!exists)
            {
                account.BalanceBefore = account.Balance = preState.GetBalance(effect.Address);
                account.NonceBefore = account.Nonce = preState.GetNonce(effect.Address);
            }

            switch (effect.Kind)
            {
                case EffectKind.AddToBalance or EffectKind.AddToBalanceAndCreateIfNotExists:
                    if (UInt256.AddOverflow(account.Balance, effect.Value, out account.Balance)) return Overflow(effect, describe, out detail);
                    break;
                case EffectKind.SubtractFromBalance:
                    if (account.Balance < effect.Value) return Overflow(effect, describe, out detail);
                    account.Balance -= effect.Value;
                    break;
                case EffectKind.SetNonce:
                    account.Nonce = effect.Nonce;
                    break;
                default:
                    account.Nonce += effect.Nonce;
                    break;
            }
        }

        foreach ((AddressAsKey address, AccountChange account) in accounts)
        {
            if (_blockAccessList.GetAccountChanges(address) is not { } declared)
            {
                if (describe) detail = $"account {address.Value} not in the list";
                return "change";
            }

            if (account.Balance != account.BalanceBefore)
            {
                if (declared.BalanceChangeAtIndex(balIndex) is not { } balance || balance.Value != account.Balance)
                {
                    if (describe) detail = $"balance {address.Value}: run {account.BalanceBefore} -> {account.Balance}, list {declared.BalanceChangeAtIndex(balIndex)?.Value.ToString() ?? "none"}";
                    return "change";
                }

                changes++;
            }

            if (account.Nonce != account.NonceBefore)
            {
                if (declared.NonceChangeAtIndex(balIndex) is not { } nonce || nonce.Value != account.Nonce)
                {
                    if (describe) detail = $"nonce {address.Value}: run {account.NonceBefore} -> {account.Nonce}, list {declared.NonceChangeAtIndex(balIndex)?.Value.ToString() ?? "none"}";
                    return "change";
                }

                changes++;
            }
        }

        int listed = ChangesAt(balIndex);
        if (changes == listed) return null;
        if (describe) detail = $"changes: run {changes}, list {listed}";
        return "count";

        static string Overflow(in StateEffect effect, bool describe, out string? detail)
        {
            detail = !describe ? null : $"balance {effect.Address}: {effect.Kind} {effect.Value} over- or underflows";
            return "change";
        }
    }

    private bool StorageChangedTo(Address address, in UInt256 slot, uint balIndex, in UInt256 value)
    {
        if (_blockAccessList.GetAccountChanges(address) is not { } declared
            || !declared.TryGetDeclaredSlotChanges(in slot, out ReadOnlySlotChanges? slotChanges)
            || slotChanges is null)
        {
            return false;
        }

        foreach (StorageChange change in slotChanges.Changes)
        {
            if (change.Index == balIndex) return change.Value == value;
        }

        return false;
    }

    /// <summary>The balance, nonce, code and slot changes the suggested list records at <paramref name="balIndex"/>.</summary>
    /// <remarks>Counted once per block by the first worker that asks; a race only counts twice.</remarks>
    private int ChangesAt(uint balIndex)
    {
        int[] changesAt = Volatile.Read(ref _changesAt) ?? CountChanges();
        return changesAt[balIndex];
    }

    private int[] CountChanges()
    {
        int[] changesAt = new int[_indices];
        foreach (ReadOnlyAccountChanges account in _blockAccessList.AccountChanges)
        {
            foreach (BalanceChange change in account.BalanceChanges) Count(changesAt, change.Index);
            foreach (NonceChange change in account.NonceChanges) Count(changesAt, change.Index);
            foreach (CodeChange change in account.CodeChanges) Count(changesAt, change.Index);
            foreach (ReadOnlySlotChanges slot in account.StorageChanges)
            {
                foreach (StorageChange change in slot.Changes) Count(changesAt, change.Index);
            }
        }

        Volatile.Write(ref _changesAt, changesAt);
        return changesAt;

        // An index past the block's cannot be any transaction's, which is all the counts are compared for.
        static void Count(int[] changesAt, uint index)
        {
            if (index < (uint)changesAt.Length) changesAt[index]++;
        }
    }

    private struct AccountChange
    {
        public UInt256 BalanceBefore;
        public UInt256 Balance;
        public ulong NonceBefore;
        public ulong Nonce;
    }
}
