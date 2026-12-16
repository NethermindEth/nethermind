// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Exceptions;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.State;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// The slots that creations in a block wrote back to their pre-block value, for the later transactions of the block
/// that read them on the parallel path.
/// </summary>
/// <remarks>
/// A creation over an account that holds storage with a zero nonce wipes that storage. A slot the creating transaction
/// writes back to its pre-block value has no change in the block access list, so a later reader cannot tell it from a
/// wiped slot. Such a reader waits until the creating transaction completes, then reads the value it published. The
/// creating transactions run first, so the transaction a reader waits for is always running or done.
/// </remarks>
internal sealed class PreBlockStorageWriteBacks : IPreBlockStorageWriteBacks, IDisposable
{
    private readonly Dictionary<AddressAsKey, Creation> _creations;
    private readonly Block _block;
    private readonly GasValidationResultSlot[] _gasResults;
    private readonly object _failureSource;
    private readonly Func<object, InvalidBlockException?> _getFailure;
    private readonly CancellationToken _cancellation;
    private readonly CancellationTokenSource _abort;
    private readonly CancellationToken _abortToken;

    private PreBlockStorageWriteBacks(
        Dictionary<AddressAsKey, Creation> creations,
        Block block,
        GasValidationResultSlot[] gasResults,
        object failureSource,
        Func<object, InvalidBlockException?> getFailure,
        CancellationToken cancellation,
        CancellationToken rejection)
    {
        _creations = creations;
        _block = block;
        _gasResults = gasResults;
        _failureSource = failureSource;
        _getFailure = getFailure;
        _cancellation = cancellation;
        _abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation, rejection);
        _abortToken = _abort.Token;
    }

    /// <summary>Finds the creations of <paramref name="block"/> that wipe pre-block storage.</summary>
    /// <returns><see langword="null"/>, without allocating, when there is none.</returns>
    /// <remarks>
    /// Most nonce changes belong to senders, which hold no storage, and factories, whose parent nonce is not zero. The
    /// block access list filters out the senders, so only an account with a nonce change and storage access reads the parent.
    /// </remarks>
    public static PreBlockStorageWriteBacks? TryCreate(
        Block block,
        IWorldState parentState,
        GasValidationResultSlot[] gasResults,
        object failureSource,
        Func<object, InvalidBlockException?> getFailure,
        CancellationToken cancellation,
        CancellationToken rejection)
    {
        Dictionary<AddressAsKey, Creation>? creations = null;
        uint lastTxIndex = (uint)block.Transactions.Length;
        foreach (ReadOnlyAccountChanges account in block.BlockAccessList!.AccountChanges)
        {
            if (account.NonceChanges.Length == 0 || (account.StorageReads.Length == 0 && account.StorageChanges.Length == 0)) continue;

            uint index = account.NonceChanges[0].Index;
            if (index == 0 || index > lastTxIndex) continue;
            if (!parentState.TryGetAccount(account.Address, out AccountStruct parent) || parent.Nonce != 0 || !parent.HasStorage) continue;

            (creations ??= []).Add(account.Address, new Creation(index));
        }

        return creations is null ? null : new(creations, block, gasResults, failureSource, getFailure, cancellation, rejection);
    }

    /// <summary>Moves the creating transactions, in index order, ahead of the rest of the execution order.</summary>
    /// <remarks>Workers claim the order front to back, so a reader never waits for a transaction no worker has claimed.</remarks>
    public void MoveCreationsToFront(int[] txExecutionOrder, int length)
    {
        int front = 0;
        for (int txIndex = 0; txIndex < length && front < _creations.Count; txIndex++)
        {
            if (!IsCreation(txIndex)) continue;

            int position = Array.IndexOf(txExecutionOrder, txIndex, front, length - front);
            Array.Copy(txExecutionOrder, front, txExecutionOrder, front + 1, position - front);
            txExecutionOrder[front++] = txIndex;
        }
    }

    private bool IsCreation(int txIndex)
    {
        foreach (Creation creation in _creations.Values)
        {
            if (creation.Index == txIndex + 1) return true;
        }

        return false;
    }

    /// <summary>Records the write-backs of the transaction at <paramref name="index"/> from its slice.</summary>
    /// <remarks>Runs on the transaction's worker before it completes its gas result, which publishes the values to the readers.</remarks>
    public void Publish(uint index, BlockAccessListAtIndex slice)
    {
        foreach ((AddressAsKey address, Creation creation) in _creations)
        {
            if (creation.Index != index
                || slice.GetAccountChanges(address) is not { PreBlockStorageWipe: PreBlockStorageWipe.Created } changes)
            {
                continue;
            }

            foreach (UInt256 key in changes.StorageReads)
            {
                if (changes.TryGetPreTxStorage(in key, out UInt256 value) && !value.IsZero)
                    (creation.WriteBacks ??= [])[key] = value;
            }
        }
    }

    /// <inheritdoc/>
    public void Resolve(in StorageCell cell, uint readerIndex, ref UInt256 value)
    {
        if (!_creations.TryGetValue(cell.Address, out Creation? creation) || creation.Index >= readerIndex) return;

        WaitFor((int)creation.Index - 1);
        if (creation.WriteBacks is { } writeBacks && writeBacks.TryGetValue(cell.Index, out UInt256 writeBack)) value = writeBack;
    }

    /// <summary>Stops the readers still waiting, for a worker that fails outside the block's own rejection.</summary>
    public void Abort() => _abort.Cancel();

    public void Dispose() => _abort.Dispose();

    /// <remarks>
    /// A failed creating transaction fails the reader with the same error. A rejected block can leave the creating
    /// transaction unrun, so the rejection also ends the wait.
    /// </remarks>
    private void WaitFor(int txIndex)
    {
        GasValidationResultSlot slot = _gasResults[txIndex];
        try
        {
            slot.WaitForCompletion(_abortToken);
        }
        catch (OperationCanceledException)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (_getFailure(_failureSource) is { } failure) ExceptionDispatchInfo.Throw(failure);
            throw new InvalidBlockException(_block, $"Block rejected while waiting for transaction {txIndex}, which wiped pre-block storage.");
        }

        if (slot.GetResult().Exception is { } error)
            throw new InvalidBlockException(_block, $"Transaction {txIndex}, which wiped pre-block storage, failed: {error.Message}", error);
    }

    private sealed class Creation(uint index)
    {
        public readonly uint Index = index;
        public Dictionary<UInt256, UInt256>? WriteBacks;
    }
}
