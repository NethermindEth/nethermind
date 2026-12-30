// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.State;

namespace Nethermind.Consensus.Processing;

/// <summary>Execution checkpoints for the contiguous transaction prefix of one payload.</summary>
/// <remarks>Each build owns a fresh parent scope. Replaying the prefix into that scope lets ordinary
/// block finalization consume its journals and lets a cancelled build release the scope immediately.
/// Builds on one producer environment are serialized. A prefix ends at the first executed rejection or
/// state transition the journals cannot represent independently.</remarks>
internal sealed class BlockBuildingSession
{
    // Bound retained receipts, BAL slices and journal entries even on networks with very large gas limits.
    private const int MaxTransactions = 4096;
    private const int MaxChanges = 64 * 1024;
    private readonly List<Entry> _entries = [];
    private ExecutionInputs _inputs;
    internal WorldState.PreExecutionChanges? PreExecution { get; set; }
    internal BlockAccessListAtIndex? PreExecutionBal { get; set; }

    internal ReadOnlySpan<Entry> Entries => CollectionsMarshal.AsSpan(_entries);

    internal sealed record Entry(Hash256 FullHash, Address Sender, bool IsServiceTransaction, WorldState.TransactionChanges Changes,
        BlockAccessListAtIndex? Bal, int BalItems, TxReceipt Receipt, ulong ExecutionGas, ulong StateGas,
        UInt256 Fees, UInt256 BurntFees, int TotalChanges)
    {
        internal byte[]? Encoded { get; set; }

        // EIP-8141 proof variants can share a transaction hash but require separate validation and encodings.
        internal bool MatchesPayload(Transaction tx) => FullHash == PayloadHash(tx);
    }

    private static Hash256 PayloadHash(Transaction tx)
    {
        if (tx.Type != TxType.FrameTx) return tx.Hash!;
        Span<byte> root = stackalloc byte[FrameTxSsz.RootLength];
        if (!tx.TryGetFrameRoot(root)) FrameTxSsz.WriteTransactionRoot(tx, root);
        ReadOnlySpan<byte> prefix = root[..Hash256.Size];
        return tx.FullHash is { } hash && hash.Bytes.SequenceEqual(prefix) ? hash : new Hash256(prefix);
    }

    private readonly record struct ExecutionInputs(Hash256? Parent, ulong Number, ulong Timestamp, Address? Coinbase,
        Hash256? Random, Hash256? BeaconRoot, ulong? Slot, ulong GasLimit, UInt256 BaseFee, ulong? ExcessBlobGas, IReleaseSpec Spec);

    public void Begin(BlockHeader header, IReleaseSpec spec)
    {
        ExecutionInputs inputs = new(header.ParentHash, header.Number, header.Timestamp, header.GasBeneficiary,
            header.Random, header.ParentBeaconBlockRoot, header.SlotNumber, header.GasLimit, header.BaseFeePerGas, header.ExcessBlobGas, spec);
        if (inputs != _inputs)
        {
            _entries.Clear();
            PreExecution = null;
            PreExecutionBal = null;
            _inputs = inputs;
        }
    }

    public Entry? Match(int index, Transaction tx)
    {
        if (index >= _entries.Count) return null;
        Entry entry = _entries[index];
        if (entry.MatchesPayload(tx) && entry.Sender == tx.SenderAddress && entry.IsServiceTransaction == tx.IsServiceTransaction) return entry;
        Truncate(index);
        return null;
    }

    public void Truncate(int index)
    {
        if (index < _entries.Count) _entries.RemoveRange(index, _entries.Count - index);
    }

    public int RemainingCapacity(int index) => index == _entries.Count && index < MaxTransactions
        ? MaxChanges - (_entries.Count == 0 ? 0 : _entries[^1].TotalChanges)
        : 0;

    public void Add(Transaction tx, WorldState.TransactionChanges changes, BlockAccessListAtIndex? bal,
        int balItems, int retainedItems, TxReceipt receipt, ulong executionGas, ulong stateGas, UInt256 fees, UInt256 burntFees)
    {
        int previousChanges = _entries.Count == 0 ? 0 : _entries[^1].TotalChanges;
        _entries.Add(new(PayloadHash(tx), tx.SenderAddress!, tx.IsServiceTransaction, changes, bal, balItems, receipt, executionGas, stateGas,
            fees, burntFees, previousChanges + changes.Accounts.Length + changes.Slots.Length + retainedItems));
    }
}
