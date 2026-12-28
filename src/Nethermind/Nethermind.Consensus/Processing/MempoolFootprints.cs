// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Logging;

namespace Nethermind.Consensus.Processing;

/// <summary>The footprints the mempool pass records for the block after <paramref name="head"/>, by transaction hash.</summary>
/// <remarks>
/// A run is recorded on a predicted header, so a footprint holds in the block only where the block context it ran on
/// is the block's. The parent, number, base fee, blob gas and slot are the block's when the parent is; the timestamp and
/// the gas limit are only checked when the run read them; the coinbase and the random value are never known, so a run
/// that read either is not used, nor is one that ran out of gas anywhere, which may have been charging for the
/// coinbase. The predicted coinbase is <see cref="Coinbase"/>, an address no transaction can name
/// without reading it: the fee it is paid becomes the block coinbase's, and a run that touched the block's coinbase,
/// which execution warms (EIP-3651), is not used.
/// </remarks>
internal sealed class MempoolFootprints(BlockHeader head)
{
    private readonly Hash256? _parentHash = head.Hash;
    private readonly ulong _number = head.Number + 1;
    /// <summary>Runs one session keeps; a gap long enough to fill it warms transactions no single block takes.</summary>
    internal const int MaxEntries = 8192;

    private readonly ConcurrentDictionary<Hash256, Entry> _entries = new();
    private int _count;

    /// <summary>The coinbase of the headers the runs are recorded on.</summary>
    public Address Coinbase { get; } = new(RandomNumberGenerator.GetBytes(Address.Size));

    public int Count => Volatile.Read(ref _count);

    /// <param name="header">The predicted header the run executed on.</param>
    public void Record(TransactionFootprint footprint, BlockHeader header, IReleaseSpec spec)
    {
        if (footprint.Transaction.Hash is not { } hash) return;
        Entry entry = new(footprint, header, spec);
        if (_entries.ContainsKey(hash)) _entries[hash] = entry;
        else if (Volatile.Read(ref _count) < MaxEntries && _entries.TryAdd(hash, entry)) Interlocked.Increment(ref _count);
    }

    /// <summary>
    /// Stores the footprints that hold in <paramref name="block"/> at their transactions' positions where no footprint is
    /// stored yet, alongside the block's warm runs: a footprint a warm run stored first is kept.
    /// </summary>
    /// <param name="progress">Skip transactions already reached unless the current sender is still being recovered.</param>
    /// <param name="cancellationToken">Stops the takeover and any remaining write hints when the warm pass ends.</param>
    /// <param name="mainScope">Receives the write hints of the footprints stored, once all of them are stored.</param>
    /// <returns>How many were stored.</returns>
    /// <remarks>
    /// Stopping early only stores fewer runs. Each store writes and indexes its footprint at once, and moves
    /// <see cref="BlockFootprints.WritesVersion"/> once, so a refresh is checked against the runs stored as if the ones
    /// left out had never been recorded. The current transaction may still be recovering its sender before the lookup.
    /// </remarks>
    public int SeedWhereEmpty(Block block, IReleaseSpec spec, BlockFootprints footprints, IBlockProcessingProgress progress,
        CancellationToken cancellationToken, IWorldStateScopeProvider.IScope? mainScope = null)
    {
        BlockHeader header = block.Header;
        if (!HoldsFor(header, out Address? coinbase)) return 0;

        Transaction[] transactions = block.Transactions;
        using ArrayPoolList<TransactionFootprint> stored = new(transactions.Length);
        for (int i = 0; i < transactions.Length; i++)
        {
            if (cancellationToken.IsCancellationRequested) break;
            int current = progress.MainThreadTxIndex;
            if (i <= current)
            {
                i = current;
                if (i >= transactions.Length) break;
                if (transactions[i].SenderAddress is not null) continue;
            }

            // A position a warm run already filled is passed over before the run is adapted to the block; the store checks again.
            if (footprints.Get(i) is not null) continue;
            Transaction tx = transactions[i];
            // A recorded run's transaction was recordable, and the block's has its hash. The matching hash identifies the
            // transaction content; the recorded sender is checked when the footprint is replayed.
            if (tx.Hash is not { } hash || !_entries.TryGetValue(hash, out Entry entry)) continue;
            if (ForBlock(in entry, tx, header, spec, coinbase, forBal: false, out _) is not { } footprint) continue;
            if (footprints.TryStoreIfEmpty(i, footprint)) stored.Add(footprint);
        }

        // Hints can read state, and block processing takes only the runs stored when it reaches them, so no store waits for them.
        if (mainScope is not null)
        {
            foreach (TransactionFootprint footprint in stored)
            {
                if (cancellationToken.IsCancellationRequested) break;
                HintWrites(mainScope, footprint, cancellationToken);
            }
        }

        return stored.Count;
    }

    /// <summary>Hints the trie paths of the accounts and slots <paramref name="footprint"/> writes to <paramref name="scope"/>.</summary>
    private static void HintWrites(IWorldStateScopeProvider.IScope scope, TransactionFootprint footprint, CancellationToken cancellationToken)
    {
        Address? lastAccount = null;
        foreach (ref readonly StateEffect effect in footprint.Effects)
        {
            if (cancellationToken.IsCancellationRequested) return;
            if (effect.Kind is EffectKind.ClearStorage or EffectKind.MarkStorageDestroyed) continue;
            if (effect.Kind == EffectKind.SetStorage)
            {
                scope.HintWarmSlot(effect.Address, in effect.Cell.Index);
                if (cancellationToken.IsCancellationRequested) return;
            }

            if (effect.Address == lastAccount) continue;
            scope.HintWarmAccount(effect.Address);
            lastAccount = effect.Address;
        }
    }

    /// <summary>The footprints that hold in <paramref name="block"/>, at their transactions' positions.</summary>
    /// <param name="count">How many hold.</param>
    /// <returns><see langword="null"/> when none does.</returns>
    public TransactionFootprint?[]? AdaptTo(Block block, IReleaseSpec spec, ILogger logger, out int count)
    {
        count = 0;
        BlockHeader header = block.Header;
        if (!HoldsFor(header, out Address? coinbase)) return null;

        Transaction[] transactions = block.Transactions;
        TransactionFootprint?[]? adapted = null;
        for (int i = 0; i < transactions.Length; i++)
        {
            Transaction tx = transactions[i];
            if (tx.Hash is not { } hash || !_entries.TryGetValue(hash, out Entry entry)) continue;
            TransactionFootprint? footprint = ForBlock(in entry, tx, header, spec, coinbase, forBal: true, out EffectKind? unsupported);
            if (unsupported is { } kind && logger.IsDebug)
                logger.Debug($"Skipping mempool run for transaction {hash} at index {i} due to unsupported effect {kind}");
            if (footprint is null) continue;
            (adapted ??= new TransactionFootprint?[transactions.Length])[i] = footprint;
            count++;
        }

        return adapted;
    }

    /// <summary>Whether runs are recorded and the block <paramref name="header"/> heads follows the head they were recorded on; its coinbase when it does.</summary>
    private bool HoldsFor(BlockHeader header, [NotNullWhen(true)] out Address? coinbase)
    {
        coinbase = null;
        return !_entries.IsEmpty && _parentHash is not null && header.ParentHash == _parentHash && header.Number == _number
            && (coinbase = header.GasBeneficiary) is not null;
    }

    /// <summary>The mempool runs eligible to replace warm jobs when the caches carried over.</summary>
    public SeededRuns? ForSeeding(BlockFootprints footprints, BlockHeader header, IReleaseSpec spec) =>
        HoldsFor(header, out Address? coinbase) ? new(this, footprints, header, spec, coinbase) : null;

    internal sealed class SeededRuns(MempoolFootprints recorded, BlockFootprints footprints, BlockHeader header, IReleaseSpec spec, Address coinbase)
    {
        /// <summary>Whether the worker can leave this position to an existing or eligible mempool run.</summary>
        /// <remarks>A concurrent replacement or the block gas budget can still prevent seeding. A miss only costs a warm-up.</remarks>
        public bool Covers(int index, Transaction tx) =>
            footprints.Get(index) is not null || (tx.Hash is { } hash && recorded._entries.TryGetValue(hash, out Entry entry)
                && recorded.FeeIndexForBlock(in entry, header, spec, coinbase, forBal: false, out _) >= 0);
    }

    private TransactionFootprint? ForBlock(in Entry entry, Transaction tx, BlockHeader header, IReleaseSpec spec, Address coinbase,
        bool forBal, out EffectKind? unsupported)
    {
        int feeIndex = FeeIndexForBlock(in entry, header, spec, coinbase, forBal, out unsupported);
        return feeIndex < 0 ? null : entry.Footprint.For(tx, feeIndex, coinbase);
    }

    /// <returns>The fee to redirect, or -1 if this run cannot be used in the block.</returns>
    private int FeeIndexForBlock(in Entry entry, BlockHeader header, IReleaseSpec spec, Address coinbase, bool forBal, out EffectKind? unsupported)
    {
        unsupported = null;
        TransactionFootprint footprint = entry.Footprint;
        if (!RanOnBlockContext(in entry, header, spec) || DependsOnCoinbase(footprint, coinbase)) return -1;

        // Only a single fee credit may touch the predicted coinbase. Check before copying the effects.
        int feeIndex = -1;
        for (int i = 0; i < footprint.Effects.Length; i++)
        {
            ref readonly StateEffect effect = ref footprint.Effects[i];
            if (forBal && !BalFootprints.IsReplayable(in effect))
            {
                unsupported = effect.Kind;
                return -1;
            }

            Address address = effect.Address;
            if (address == coinbase) return -1;
            if (address != Coinbase) continue;
            if (feeIndex >= 0 || effect.Kind != EffectKind.AddToBalanceAndCreateIfNotExists) return -1;
            feeIndex = i;
        }

        return feeIndex;
    }

    /// <summary>Whether the run ran on <paramref name="spec"/> and every block context field it depends on is the same in <paramref name="header"/>.</summary>
    /// <remarks>A run that ran out of gas is refused too: it may have been charged for which account the coinbase is.</remarks>
    private static bool RanOnBlockContext(in Entry entry, BlockHeader header, IReleaseSpec spec)
    {
        BlockHeader predicted = entry.Header;
        BlockContextReads reads = entry.Footprint.ContextReads;
        if ((reads & (BlockContextReads.Coinbase | BlockContextReads.PrevRandao | BlockContextReads.OutOfGas)) != 0) return false;
        // An EIP-8037 top-level charge, such as the access to a delegation target, can run out of gas outside the VM.
        if (entry.Footprint.Result.EvmExceptionType == EvmExceptionType.OutOfGas) return false;
        if ((reads & BlockContextReads.Timestamp) != 0 && predicted.Timestamp != header.Timestamp) return false;
        if ((reads & BlockContextReads.GasLimit) != 0 && predicted.GasLimit != header.GasLimit) return false;
        return ReferenceEquals(entry.Spec, spec)
            && predicted.BaseFeePerGas == header.BaseFeePerGas
            && predicted.ExcessBlobGas == header.ExcessBlobGas
            && predicted.SlotNumber == header.SlotNumber;
    }

    /// <summary>Whether the run read or required state of <see cref="Coinbase"/> or <paramref name="coinbase"/>.</summary>
    /// <remarks>A dependence on either coinbase is a dependence on which one it is.</remarks>
    private bool DependsOnCoinbase(TransactionFootprint footprint, Address coinbase)
    {
        foreach (ref readonly AccountPrecondition account in footprint.Accounts)
        {
            if (account.Address == Coinbase || account.Address == coinbase) return true;
        }

        foreach (ref readonly SlotPrecondition slot in footprint.Slots)
        {
            if (slot.Cell.Address == Coinbase || slot.Cell.Address == coinbase) return true;
        }

        return false;
    }

    private readonly record struct Entry(TransactionFootprint Footprint, BlockHeader Header, IReleaseSpec Spec);
}
