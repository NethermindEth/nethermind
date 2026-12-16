// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// Storage removals of accounts that hold storage with a zero nonce and no code, which a block access list cannot express.
/// </summary>
/// <remarks>
/// The parallel executor builds the post-state from the block access list, which infers a removal only from an account
/// left empty by a change. A contract creation on such an account, or a zero-value touch that EIP-161 turns into a
/// removal, leaves the stale storage in place. The slices record those removals while they execute, and
/// <see cref="ReconcilePreBlockStorageWipes"/> applies them once every slice has run, so the block stays parallel.
/// EIP-8253 removes the account shape.
/// </remarks>
public partial class BlockAccessListManager
{
    private readonly List<(Address Address, uint Index, PreBlockStorageWipe Wipe)> _preBlockStorageWipes = [];
    private readonly List<(Address Address, uint Index, UInt256 Key, UInt256 Value)> _preBlockStorageWriteBacks = [];

    /// <summary>Hands the block's write-backs to the transaction slices rented from now on.</summary>
    internal void SetPreBlockStorageWriteBacks(PreBlockStorageWriteBacks? writeBacks)
    {
        if (_txProcessorWithWorldStateManager is ParallelTxProcessorWithWorldStateManager parallel)
            parallel.PreBlockStorageWriteBacks = writeBacks;
    }

    private void OnSliceMerged(BlockAccessListAtIndex slice)
    {
        CollectPreBlockStorageWipes(slice);
        RegisterGeneratedSlice(slice);
    }

    private void CollectPreBlockStorageWipes(BlockAccessListAtIndex slice)
    {
        if (!ParallelExecutionEnabled || !slice.MayHavePreBlockStorageWipes) return;

        foreach (AccountChangesAtIndex account in slice.AccountChanges)
        {
            if (account.PreBlockStorageWipe == PreBlockStorageWipe.None) continue;

            _preBlockStorageWipes.Add((account.Address, slice.Index, account.PreBlockStorageWipe));
            if (account.PreBlockStorageWipe == PreBlockStorageWipe.Created) CollectWriteBacks(account, slice.Index);
        }
    }

    /// <summary>
    /// Records the slots the creating transaction wrote back to their pre-block value, which the list shows only as reads.
    /// </summary>
    /// <remarks>
    /// After the wipe, every write seeds the slot's prestate with its pre-block value, so a written slot without a change
    /// ends the transaction with that value. A slot that was only read, or whose writes were reverted, has no prestate
    /// and stays wiped.
    /// </remarks>
    private void CollectWriteBacks(AccountChangesAtIndex account, uint index)
    {
        foreach (UInt256 key in account.StorageReads)
        {
            if (account.TryGetPreTxStorage(in key, out UInt256 value) && !value.IsZero)
                _preBlockStorageWriteBacks.Add((account.Address, index, key, value));
        }
    }

    /// <summary>Applies the recorded storage removals to the state the block access list was applied to.</summary>
    /// <remarks>
    /// Runs after the last post-execution system call, when every slice has run, and before the state root is computed.
    /// A touched account counts as removed only if the transaction left it empty: one that holds storage with a zero
    /// nonce can only gain balance, so any change at that index means it survived.
    /// </remarks>
    private void ReconcilePreBlockStorageWipes(Block block)
    {
        if (!ParallelExecutionEnabled) return;

        CollectPreBlockStorageWipes(_txProcessorWithWorldStateManager!.GetPostExecution().WorldState.GetGeneratingBlockAccessList()!);
        if (_preBlockStorageWipes.Count == 0) return;

        _preBlockStorageWipes.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        Dictionary<AddressAsKey, uint> keepFrom = [];
        foreach ((Address address, uint index, PreBlockStorageWipe wipe) in _preBlockStorageWipes)
        {
            ReadOnlyAccountChanges? changes = block.BlockAccessList!.GetAccountChanges(address);
            if (wipe == PreBlockStorageWipe.Created) keepFrom[address] = index;
            else if (changes is null || !ChangesAccountAt(changes, index)) keepFrom[address] = index + 1;
        }

        _preBlockStorageWipes.Clear();

        foreach ((AddressAsKey key, uint firstKept) in keepFrom)
        {
            Address address = key;
            ReadOnlyAccountChanges? changes = block.BlockAccessList!.GetAccountChanges(address);
            if (changes is null || EndsEmpty(changes))
            {
                if (stateProvider.AccountExists(address)) stateProvider.DeleteAccount(address);
                continue;
            }

            stateProvider.ClearStorage(address);
            foreach ((Address writer, uint index, UInt256 slotKey, UInt256 value) in _preBlockStorageWriteBacks)
            {
                if (index >= firstKept && writer == address) stateProvider.Set(new StorageCell(address, slotKey), value);
            }

            foreach (ReadOnlySlotChanges slot in changes.StorageChanges)
            {
                StorageChange last = slot.Changes[^1];
                if (last.Index >= firstKept) stateProvider.Set(new StorageCell(address, slot.Key), last.Value);
            }
        }

        _preBlockStorageWriteBacks.Clear();
    }

    private static bool ChangesAccountAt(ReadOnlyAccountChanges changes, uint index)
        => (changes.TryGetLastBalanceChangeBefore(index + 1, out BalanceChange balance) && balance.Index == index)
            || (changes.TryGetLastNonceChangeBefore(index + 1, out NonceChange nonce) && nonce.Index == index)
            || (changes.TryGetLastCodeChangeBefore(index + 1, out CodeChange code) && code.Index == index);

    /// <remarks>The account was empty before the block, so a field the list never changes stays empty.</remarks>
    private static bool EndsEmpty(ReadOnlyAccountChanges changes)
        => (!changes.TryGetLastBalanceChangeBefore(uint.MaxValue, out BalanceChange balance) || balance.Value.IsZero)
            && (!changes.TryGetLastNonceChangeBefore(uint.MaxValue, out NonceChange nonce) || nonce.Value == 0)
            && (!changes.TryGetLastCodeChangeBefore(uint.MaxValue, out CodeChange code) || code.CodeHash == Keccak.OfAnEmptyString.ValueHash256);
}
