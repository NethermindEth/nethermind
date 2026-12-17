// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Exceptions;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.State;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// The storage wipes of creations in a block and the slots they wrote back to their pre-block value, for the later
/// transactions of the block that read them on the parallel path.
/// </summary>
/// <remarks>
/// A creation over an account that holds storage with a zero nonce wipes that storage. The block access list shows
/// only a nonce change, which a transaction signed by the account or a CREATE of a contract with a zero nonce also
/// makes. A slot the creating transaction writes back to its pre-block value has no change in the list, so a later
/// reader cannot tell it from a wiped slot. Such a reader waits until the candidate transaction completes, then reads
/// what it published. A creation that the same transaction destroys nets its nonce change away, so the list does not
/// show it: before the candidate reads the slot, it waits for each earlier transaction that can create. The candidate
/// and those transactions run first, in index order, so the transaction a reader waits for is always running or done.
/// </remarks>
internal sealed class PreBlockStorageWriteBacks : IPreBlockStorageWriteBacks, IDisposable
{
    private readonly Dictionary<AddressAsKey, Creation> _creations;
    private readonly Dictionary<uint, Creation> _byIndex;
    /// <summary>By block access index: the candidates and the earlier transactions that can create.</summary>
    private readonly bool[] _runsFirst;
    private readonly int _runsFirstCount;
    private readonly Block _block;
    private readonly GasValidationResultSlot[] _gasResults;
    private readonly object _failureSource;
    private readonly Func<object, InvalidBlockException?> _getFailure;
    private readonly CancellationToken _cancellation;
    private readonly CancellationTokenSource _abort;
    private readonly CancellationToken _abortToken;

    private PreBlockStorageWriteBacks(
        Dictionary<AddressAsKey, Creation> creations,
        Dictionary<uint, Creation> byIndex,
        bool[] runsFirst,
        int runsFirstCount,
        Block block,
        GasValidationResultSlot[] gasResults,
        object failureSource,
        Func<object, InvalidBlockException?> getFailure,
        CancellationToken cancellation,
        CancellationToken rejection)
    {
        _creations = creations;
        _byIndex = byIndex;
        _runsFirst = runsFirst;
        _runsFirstCount = runsFirstCount;
        _block = block;
        _gasResults = gasResults;
        _failureSource = failureSource;
        _getFailure = getFailure;
        _cancellation = cancellation;
        _abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation, rejection);
        _abortToken = _abort.Token;
    }

    /// <summary>
    /// Finds the transactions of <paramref name="block"/> that can wipe pre-block storage by a creation, and moves them,
    /// in index order, ahead of the rest of <paramref name="txExecutionOrder"/>.
    /// </summary>
    /// <returns><see langword="null"/>, without allocating, when there is none.</returns>
    /// <remarks>
    /// Most nonce changes belong to senders, which hold no storage, and factories, whose parent nonce is not zero. The
    /// block access list filters out the senders, so only an account with a nonce change and storage access reads the
    /// parent. A creation on an account with code fails, so such an account is never a candidate. Workers claim the
    /// order front to back, so a reader never waits for a transaction no worker has claimed.
    /// </remarks>
    public static PreBlockStorageWriteBacks? TryCreate(
        Block block,
        IWorldState parentState,
        int[] txExecutionOrder,
        GasValidationResultSlot[] gasResults,
        object failureSource,
        Func<object, InvalidBlockException?> getFailure,
        CancellationToken cancellation,
        CancellationToken rejection)
    {
        Dictionary<AddressAsKey, Creation>? creations = null;
        Dictionary<uint, Creation>? byIndex = null;
        uint lastCreation = 0;
        uint lastTxIndex = (uint)block.Transactions.Length;
        foreach (ReadOnlyAccountChanges account in block.BlockAccessList!.AccountChanges)
        {
            if (account.NonceChanges.Length == 0 || (account.StorageReads.Length == 0 && account.StorageChanges.Length == 0)) continue;

            uint index = account.NonceChanges[0].Index;
            if (index == 0 || index > lastTxIndex) continue;
            if (!parentState.TryGetAccount(account.Address, out AccountStruct parent) || parent.Nonce != 0 || !parent.HasStorage || parent.HasCode) continue;

            Creation creation = new(account.Address, index);
            (creations ??= []).Add(account.Address, creation);
            ref Creation? first = ref CollectionsMarshal.GetValueRefOrAddDefault(byIndex ??= [], index, out _);
            creation.Next = first;
            first = creation;
            lastCreation = Math.Max(lastCreation, index);
        }

        if (creations is null) return null;

        bool[] runsFirst = FindTransactionsThatCanCreate(block, lastCreation);
        int runsFirstCount = 0;
        foreach (uint index in byIndex!.Keys) runsFirst[index] = true;
        foreach (bool first in runsFirst) runsFirstCount += first ? 1 : 0;

        PreBlockStorageWriteBacks writeBacks = new(creations, byIndex, runsFirst, runsFirstCount, block, gasResults, failureSource, getFailure, cancellation, rejection);
        writeBacks.MoveToFront(txExecutionOrder, block.Transactions.Length);
        return writeBacks;
    }

    /// <summary>Marks, by block access index, the transactions before <paramref name="lastCreation"/> that can run a creation.</summary>
    /// <remarks>
    /// A creation increments its creator's nonce, and the creator at the top of the call tree existed before the
    /// transaction, so the list shows that change even when the transaction destroys what it created. Apart from a
    /// contract-creation transaction, only a creation or an authorization changes a nonce other than the sender's own
    /// increment. The test over-approximates: a transaction it marks only runs earlier.
    /// </remarks>
    private static bool[] FindTransactionsThatCanCreate(Block block, uint lastCreation)
    {
        bool[] canCreate = new bool[lastCreation + 1];
        for (uint index = 1; index < lastCreation; index++)
            canCreate[index] = block.Transactions[index - 1].To is null;

        foreach (ReadOnlyAccountChanges account in block.BlockAccessList!.AccountChanges)
        {
            foreach (NonceChange change in account.NonceChanges)
            {
                if (change.Index >= lastCreation) break;
                if (change.Index == 0) continue;

                Transaction tx = block.Transactions[change.Index - 1];
                if (account.Address != tx.SenderAddress || change.Value != tx.Nonce + 1) canCreate[change.Index] = true;
            }
        }

        return canCreate;
    }

    private void MoveToFront(int[] txExecutionOrder, int length)
    {
        int front = 0;
        for (int txIndex = 0; txIndex < length && front < _runsFirstCount; txIndex++)
        {
            if (!RunsFirst(txIndex)) continue;

            int position = Array.IndexOf(txExecutionOrder, txIndex, front, length - front);
            Array.Copy(txExecutionOrder, front, txExecutionOrder, front + 1, position - front);
            txExecutionOrder[front++] = txIndex;
        }
    }

    private bool RunsFirst(int txIndex) => RunsFirst((uint)txIndex + 1);

    private bool RunsFirst(uint index) => index < _runsFirst.Length && _runsFirst[index];

    /// <summary>Records the wipes and the write-backs of the transaction at <paramref name="index"/> from its slice.</summary>
    /// <remarks>Runs on the transaction's worker before it completes its gas result, which publishes the values to the readers.</remarks>
    public void Publish(uint index, BlockAccessListAtIndex slice)
    {
        if (!RunsFirst(index)) return;

        if (slice.MayHavePreBlockStorageWipes)
        {
            foreach (Creation later in _creations.Values)
            {
                if (later.Index > index && slice.GetAccountChanges(later.Address)?.PreBlockStorageWipe == PreBlockStorageWipe.Created)
                    later.WipedEarlier = true;
            }
        }

        if (!_byIndex.TryGetValue(index, out Creation? creation)) return;

        for (; creation is not null; creation = creation.Next)
        {
            if (slice.GetAccountChanges(creation.Address) is not { PreBlockStorageWipe: PreBlockStorageWipe.Created } changes) continue;

            creation.Wiped = true;
            foreach (UInt256 key in changes.StorageReads)
            {
                if (changes.TryGetPreTxStorage(in key, out UInt256 value) && !value.IsZero)
                    (creation.WriteBacks ??= [])[key] = value;
            }
        }
    }

    /// <inheritdoc/>
    public bool TryResolve(in StorageCell cell, uint readerIndex, out UInt256 value)
    {
        value = default;
        if (!_creations.TryGetValue(cell.Address, out Creation? creation) || creation.Index > readerIndex) return false;

        if (creation.Index == readerIndex)
        {
            for (uint index = 1; index < readerIndex; index++)
            {
                if (RunsFirst(index)) WaitFor((int)index - 1);
            }

            return creation.WipedEarlier;
        }

        WaitFor((int)creation.Index - 1);
        if (!creation.Wiped) return false;

        creation.WriteBacks?.TryGetValue(cell.Index, out value);
        return true;
    }

    /// <summary>Stops the readers still waiting, for a worker that fails outside the block's own rejection.</summary>
    public void Abort() => _abort.Cancel();

    public void Dispose() => _abort.Dispose();

    /// <remarks>
    /// A failed creating transaction fails the reader with the same error. A rejected block can leave the creating
    /// transaction unrun, so the rejection also ends the wait. A creating worker that crashes cancels its result; the
    /// reader then fails the block, so the crash, not a cancellation of the reader, is what the loop reports.
    /// </remarks>
    private void WaitFor(int txIndex)
    {
        GasValidationResultSlot slot = _gasResults[txIndex];
        InvalidBlockException? error;
        try
        {
            slot.WaitForCompletion(_abortToken);
            error = slot.GetResult().Exception;
        }
        catch (OperationCanceledException)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (_getFailure(_failureSource) is { } failure) ExceptionDispatchInfo.Throw(failure);
            throw new InvalidBlockException(_block, $"Transaction {txIndex}, which can wipe pre-block storage, did not complete.");
        }

        if (error is not null)
            throw new InvalidBlockException(_block, $"Transaction {txIndex}, which can wipe pre-block storage, failed: {error.Message}", error);
    }

    private sealed class Creation(Address address, uint index)
    {
        public readonly Address Address = address;
        public readonly uint Index = index;
        /// <summary>The next creation by the same transaction.</summary>
        public Creation? Next;
        public bool Wiped;
        /// <summary>Whether an earlier transaction created over the account and destroyed it.</summary>
        public bool WipedEarlier;
        public Dictionary<UInt256, UInt256>? WriteBacks;
    }
}
