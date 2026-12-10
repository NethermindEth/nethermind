// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Int256;

namespace Nethermind.Eez.CrossChain;

/// <summary>Why a submission was or was not held.</summary>
internal enum HeldAdmission
{
    Held,
    Duplicate,
    Replaced,
    Nonce,
    UnderpricedReplacement,
    PoolFull,
    SenderFull,
}

/// <summary>Where a held transaction is: waiting for a Sync slot, or claimed by one.</summary>
internal enum HeldLocation
{
    Queued,
    Composing,
}

/// <summary>What a failed settlement episode charges to the transactions it returns to the queue.</summary>
/// <remarks>rX:crates/eez-composer/src/optimistic.rs:56.</remarks>
internal enum HeldCharge
{
    /// <summary>Nothing the transactions caused: a skipped slot, a reorganization or a block that was not built.</summary>
    None,

    /// <summary>The target L1 block was built without the bundle.</summary>
    ExcludedSlot,

    /// <summary>The batch was refused before it reached L1, by an attester or by the relay.</summary>
    Refused,

    /// <summary>The batch landed on L1 without settling its Sync block.</summary>
    Settlement,

    /// <summary>
    /// The transaction could not run in the slot (fee, balance or nonce): it goes behind the other chains and counts as an
    /// excluded slot, so blocked transactions neither hold the front of the queue nor stay for good.
    /// </summary>
    Blocked,
}

/// <summary>Why a transaction left the pool for good.</summary>
internal enum HeldTerminalReason
{
    Settled,
    Rejected,
    AttemptsExhausted,
    NonceGap,
}

/// <summary>A transaction that left the pool, kept in the bounded history for status queries.</summary>
/// <param name="SyncBlock">The Sync block that settled it, when it settled.</param>
internal sealed record HeldTerminal(HeldTerminalReason Reason, int Attempts, int ExcludedSlots, ulong? SyncBlock);

/// <summary>Where a transaction is and what its settlement episodes cost so far.</summary>
/// <param name="Location">Where a held transaction is; <see langword="null"/> after it left the pool.</param>
/// <param name="Terminal">Why it left the pool; <see langword="null"/> while it is held.</param>
internal readonly record struct HeldStatus(HeldLocation? Location, HeldTerminal? Terminal, int Attempts, int ExcludedSlots);

/// <summary>The outcome of <see cref="HeldPool.Admit"/>, with the values a rejection names.</summary>
internal readonly record struct HeldAdmissionResult(HeldAdmission Kind, ulong ExpectedNonce = 0, ulong OnChainNonce = 0, UInt256 RequiredMaxFee = default,
    UInt256 RequiredPriorityFee = default)
{
    public bool Accepted => Kind is HeldAdmission.Held or HeldAdmission.Duplicate or HeldAdmission.Replaced;
}

/// <summary>The bounds of a held pool: every held transaction, the transactions of one nonce chain, and their raw bytes.</summary>
internal readonly record struct HeldPoolLimits(int MaxTransactions, int MaxPerChain, long MaxBytes)
{
    public static HeldPoolLimits From(IEezConfig config) =>
        new(config.CrossChainMaxHeldTransactions, config.CrossChainMaxHeldPerSender, config.CrossChainMaxHeldBytes);
}

/// <summary>
/// The cross-chain transactions a RollupX sequencer holds for its Sync slots, in FIFO order. Each (sender, direction)
/// nonce chain stays contiguous: a submission must take the first nonce no queued or claimed transaction holds at or
/// above the source chain's nonce, a queued nonce is replaced only by a transaction bumping both fees by
/// <see cref="ReplacementPercent"/> percent, a claimed nonce is never replaced, and evicting a nonce evicts every higher
/// one of its chain. Queue membership, hashes and claims share one lock, so they never disagree. In memory only.
/// </summary>
/// <remarks>rX:crates/eez-composer/src/held_pool.rs.</remarks>
internal sealed class HeldPool(HeldPoolLimits limits)
{
    /// <summary>The bump a replacement offers over both fees of the transaction it replaces, at least 1.</summary>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:83.</remarks>
    public const int ReplacementPercent = 10;

    /// <summary>Refused episodes before a transaction is evicted as probable poison.</summary>
    /// <remarks>rX:crates/eez-composer/src/composer.rs:439.</remarks>
    public const int MaxRefusedAttempts = 3;

    /// <summary>Episodes before a transaction is evicted once its batches land without settling; refusals count too.</summary>
    /// <remarks>rX:crates/eez-composer/src/composer/admission.rs:24.</remarks>
    public const int MaxSettlementAttempts = 6;

    /// <summary>Target slots built without the bundle before a transaction is evicted, apart from the attempts.</summary>
    /// <remarks>rX:crates/eez-composer/src/optimistic.rs:53.</remarks>
    public const int MaxExcludedSlots = 12;

    /// <summary>The transactions that left the pool whose outcome status queries still report.</summary>
    public const int TerminalHistory = 1024;

    private readonly Lock _lock = new();
    private readonly List<HeldTransaction> _queue = [];
    private readonly HashSet<Hash256> _queued = [];
    private readonly Dictionary<Hash256, HeldTransaction> _claimed = [];
    private readonly HashSet<(Address Sender, ulong Nonce)> _outboundNonces = [];
    private readonly Dictionary<Hash256, HeldTerminal> _terminal = [];
    private readonly Queue<Hash256> _terminalOrder = new();
    private long _bytes;

    public int Count
    {
        get
        {
            lock (_lock) return _queue.Count;
        }
    }

    public int ClaimedCount
    {
        get
        {
            lock (_lock) return _claimed.Count;
        }
    }

    /// <summary>
    /// Holds <paramref name="transaction"/> at the end of its chain, or in place of the queued transaction at its nonce.
    /// A hash already held is accepted again; a claim below <paramref name="onChain"/> has landed and is not counted twice.
    /// </summary>
    /// <param name="onChain">The source chain's pending nonce of the sender.</param>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:551.</remarks>
    public HeldAdmissionResult Admit(HeldTransaction transaction, ulong onChain)
    {
        lock (_lock)
        {
            if (_queued.Contains(transaction.Hash) || _claimed.ContainsKey(transaction.Hash)) return new(HeldAdmission.Duplicate);
            if (transaction.Nonce < onChain) return NonceError(transaction, onChain);

            int index = _queue.FindIndex(q => q.SameChain(transaction.Sender, transaction.Direction) && q.Nonce == transaction.Nonce);
            if (index >= 0) return Replace(index, transaction);
            if (ClaimedAt(transaction.Sender, transaction.Direction, transaction.Nonce)) return NonceError(transaction, onChain);

            ulong? expected = NextExpected(transaction.Sender, transaction.Direction, onChain);
            if (expected != transaction.Nonce) return new(HeldAdmission.Nonce, expected ?? ulong.MaxValue, onChain);

            if (_queue.Count + _claimed.Count >= limits.MaxTransactions || _bytes + transaction.Raw.Length > limits.MaxBytes) return new(HeldAdmission.PoolFull);
            if (ChainCount(transaction.Sender, transaction.Direction) >= limits.MaxPerChain) return new(HeldAdmission.SenderFull);

            Insert(transaction, false);
            if (transaction.Direction == CrossChainDirection.Outbound) _outboundNonces.Add((transaction.Sender, transaction.Nonce));
            _bytes += transaction.Raw.Length;
            return new(HeldAdmission.Held);
        }
    }

    /// <returns>The queued transactions in FIFO order; they stay replaceable until claimed.</returns>
    public HeldTransaction[] Candidates()
    {
        lock (_lock) return [.. _queue];
    }

    /// <summary>
    /// Claims <paramref name="transaction"/> for composition: no queued predecessor of its chain may remain, and a queued
    /// replacement wins over the snapshot it came from. A transaction already claimed stays claimed.
    /// </summary>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:877.</remarks>
    public bool Claim(HeldTransaction transaction)
    {
        lock (_lock)
        {
            if (_queue.Exists(q => q.SameChain(transaction.Sender, transaction.Direction) && q.Nonce < transaction.Nonce)) return false;
            if (_claimed.ContainsKey(transaction.Hash)) return true;

            int index = _queue.FindIndex(q => q.Hash == transaction.Hash);
            if (index < 0) return false;
            ClaimAt(index);
            return true;
        }
    }

    /// <summary>Claims up to <paramref name="max"/> queued transactions from the front.</summary>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:930.</remarks>
    public HeldTransaction[] Take(int max)
    {
        lock (_lock)
        {
            int count = Math.Min(max, _queue.Count);
            HeldTransaction[] taken = new HeldTransaction[count];
            for (int i = 0; i < count; i++) taken[i] = ClaimAt(0);
            return taken;
        }
    }

    /// <summary>
    /// Returns claimed transactions to the queue, each as early as its chain's queued predecessors allow. A transaction
    /// no longer claimed (released or evicted) is not revived, and a newer queued replacement at a recovered nonce
    /// discards the recovered transaction and its recovered successors.
    /// </summary>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:282,641,650.</remarks>
    public void Requeue(IReadOnlyList<HeldTransaction> transactions)
    {
        lock (_lock) RequeueClaimed(transactions);
    }

    public void Defer(IReadOnlyList<HeldTransaction> transactions)
    {
        lock (_lock) RequeueClaimed(transactions, behind: true);
    }

    /// <summary>
    /// Charges a failed settlement episode to the claimed <paramref name="transactions"/> and returns them to the queue.
    /// A transaction whose attempts or excluded slots reach their bound is evicted with every higher nonce of its chain,
    /// which could never land without it.
    /// </summary>
    /// <returns>The transactions evicted, the exhausted ones first.</returns>
    /// <remarks>rX:crates/eez-composer/src/optimistic.rs:520-640.</remarks>
    public HeldTransaction[] Requeue(IReadOnlyList<HeldTransaction> transactions, HeldCharge charge)
    {
        lock (_lock)
        {
            List<HeldTransaction> evicted = [];
            if (charge != HeldCharge.None)
            {
                List<HeldTransaction>? exhausted = null;
                foreach (HeldTransaction transaction in transactions)
                {
                    if (!_claimed.TryGetValue(transaction.Hash, out HeldTransaction? claimed)) continue;
                    HeldTransaction next = charge is HeldCharge.ExcludedSlot or HeldCharge.Blocked
                        ? claimed with { ExcludedSlots = claimed.ExcludedSlots + 1 }
                        : claimed with { Attempts = claimed.Attempts + 1 };
                    _claimed[transaction.Hash] = next;
                    int limit = charge == HeldCharge.Refused ? MaxRefusedAttempts : MaxSettlementAttempts;
                    if (next.Attempts >= limit || next.ExcludedSlots >= MaxExcludedSlots) (exhausted ??= []).Add(next);
                }

                if (exhausted is not null)
                {
                    foreach (HeldTransaction transaction in exhausted)
                    {
                        if (!_claimed.Remove(transaction.Hash)) continue;
                        Unreserve(transaction);
                        _bytes -= transaction.Raw.Length;
                        Record(transaction, HeldTerminalReason.AttemptsExhausted);
                        evicted.Add(transaction);
                        EvictChain(transaction.Sender, transaction.Direction, transaction.Nonce + 1, evicted);
                    }
                }
            }

            RequeueClaimed(transactions, charge == HeldCharge.Blocked);
            return [.. evicted];
        }
    }

    /// <summary>Forgets claimed transactions whose nonces no longer need reserving.</summary>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:670.</remarks>
    /// <param name="syncBlock">The Sync block that settled them, which status queries report.</param>
    public void Release(IReadOnlyList<HeldTransaction> transactions, ulong? syncBlock = null)
    {
        lock (_lock)
        {
            foreach (HeldTransaction transaction in transactions)
            {
                if (!_claimed.Remove(transaction.Hash, out HeldTransaction? claimed)) continue;
                Unreserve(claimed);
                _bytes -= claimed.Raw.Length;
                Record(claimed, HeldTerminalReason.Settled, syncBlock);
            }
        }
    }

    /// <summary>
    /// Evicts every queued and claimed transaction of the chain at or above <paramref name="nonce"/>, at once: the one at
    /// <paramref name="nonce"/> for <paramref name="reason"/>, the higher ones for the gap it leaves.
    /// </summary>
    /// <returns>The queued transactions evicted; the caller already holds the claimed ones.</returns>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:682.</remarks>
    public HeldTransaction[] Evict(Address sender, CrossChainDirection direction, ulong nonce, HeldTerminalReason reason = HeldTerminalReason.Rejected)
    {
        lock (_lock)
        {
            List<HeldTransaction> evicted = [];
            int queued = EvictChain(sender, direction, nonce, evicted, reason);
            return [.. evicted[..queued]];
        }
    }

    public HeldLocation? Locate(Hash256 hash)
    {
        lock (_lock)
        {
            return _queued.Contains(hash) ? HeldLocation.Queued : _claimed.ContainsKey(hash) ? HeldLocation.Composing : null;
        }
    }

    /// <returns>Where <paramref name="hash"/> is and what it was charged, or <see langword="null"/> when the pool never held it or forgot it.</returns>
    public HeldStatus? Status(Hash256 hash)
    {
        lock (_lock)
        {
            if (_claimed.TryGetValue(hash, out HeldTransaction? claimed)) return new HeldStatus(HeldLocation.Composing, null, claimed.Attempts, claimed.ExcludedSlots);
            if (_queued.Contains(hash))
            {
                HeldTransaction queued = _queue.Find(q => q.Hash == hash)!;
                return new HeldStatus(HeldLocation.Queued, null, queued.Attempts, queued.ExcludedSlots);
            }

            return _terminal.TryGetValue(hash, out HeldTerminal? terminal) ? new HeldStatus(null, terminal, terminal.Attempts, terminal.ExcludedSlots) : null;
        }
    }

    /// <summary>Whether the pool holds <paramref name="hash"/>, queued or claimed.</summary>
    public bool Owns(Hash256 hash)
    {
        lock (_lock) return _queued.Contains(hash) || _claimed.ContainsKey(hash);
    }

    public bool OwnsOutboundNonce(Address sender, ulong nonce)
    {
        lock (_lock) return _outboundNonces.Contains((sender, nonce));
    }

    /// <summary>Whether the pool holds a lower nonce of the chain, whose effects a lone trace of <paramref name="nonce"/> would miss.</summary>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:986.</remarks>
    public bool OwnsPredecessor(Address sender, CrossChainDirection direction, ulong nonce)
    {
        lock (_lock)
        {
            if (_queue.Exists(q => q.SameChain(sender, direction) && q.Nonce < nonce)) return true;
            foreach (HeldTransaction claimed in _claimed.Values)
            {
                if (claimed.SameChain(sender, direction) && claimed.Nonce < nonce) return true;
            }

            return false;
        }
    }

    /// <summary>The smallest fee a replacement offers over <paramref name="replaced"/>.</summary>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:110.</remarks>
    internal static UInt256 MinReplacementFee(in UInt256 replaced)
    {
        UInt256 increase = replaced / (UInt256)(100 / ReplacementPercent);
        if (increase.IsZero) increase = UInt256.One;
        return replaced > UInt256.MaxValue - increase ? UInt256.MaxValue : replaced + increase;
    }

    /// <param name="behind">Queue them behind the other chains rather than as early as their chains allow.</param>
    private void RequeueClaimed(IReadOnlyList<HeldTransaction> transactions, bool behind = false)
    {
        Dictionary<(Address, CrossChainDirection), ulong>? conflicts = null;
        foreach (HeldTransaction transaction in transactions)
        {
            if (!_queue.Exists(q => q.SameChain(transaction.Sender, transaction.Direction) && q.Nonce == transaction.Nonce && q.Hash != transaction.Hash)) continue;
            (Address, CrossChainDirection) chain = (transaction.Sender, transaction.Direction);
            conflicts ??= [];
            if (!conflicts.TryGetValue(chain, out ulong lowest) || transaction.Nonce < lowest) conflicts[chain] = transaction.Nonce;
        }

        for (int i = transactions.Count - 1; i >= 0; i--)
        {
            HeldTransaction transaction = transactions[i];
            if (!_claimed.Remove(transaction.Hash, out HeldTransaction? claimed)) continue;
            if (conflicts is not null && conflicts.TryGetValue((transaction.Sender, transaction.Direction), out ulong conflict) && transaction.Nonce >= conflict)
            {
                if (!_queue.Exists(q => q.SameChain(claimed.Sender, claimed.Direction) && q.Nonce == claimed.Nonce)) Unreserve(claimed);
                _bytes -= claimed.Raw.Length;
                continue;
            }

            if (behind) InsertBehind(claimed);
            else Insert(claimed, true);
        }
    }

    /// <returns>How many of the transactions added to <paramref name="evicted"/> were queued; they come first.</returns>
    private int EvictChain(Address sender, CrossChainDirection direction, ulong nonce, List<HeldTransaction> evicted,
        HeldTerminalReason reason = HeldTerminalReason.NonceGap)
    {
        int start = evicted.Count;
        for (int i = 0; i < _queue.Count;)
        {
            HeldTransaction queued = _queue[i];
            if (queued.SameChain(sender, direction) && queued.Nonce >= nonce)
            {
                _queue.RemoveAt(i);
                _queued.Remove(queued.Hash);
                Unreserve(queued);
                _bytes -= queued.Raw.Length;
                Record(queued, queued.Nonce == nonce ? reason : HeldTerminalReason.NonceGap);
                evicted.Add(queued);
            }
            else
            {
                i++;
            }
        }

        int queuedCount = evicted.Count - start;
        List<HeldTransaction>? claimed = null;
        foreach (HeldTransaction transaction in _claimed.Values)
        {
            if (transaction.SameChain(sender, direction) && transaction.Nonce >= nonce) (claimed ??= []).Add(transaction);
        }

        if (claimed is not null)
        {
            foreach (HeldTransaction transaction in claimed)
            {
                _claimed.Remove(transaction.Hash);
                Unreserve(transaction);
                _bytes -= transaction.Raw.Length;
                Record(transaction, transaction.Nonce == nonce ? reason : HeldTerminalReason.NonceGap);
                evicted.Add(transaction);
            }
        }

        return start + queuedCount;
    }

    private void Record(HeldTransaction transaction, HeldTerminalReason reason, ulong? syncBlock = null)
    {
        if (_terminal.TryAdd(transaction.Hash, new HeldTerminal(reason, transaction.Attempts, transaction.ExcludedSlots, syncBlock)))
        {
            _terminalOrder.Enqueue(transaction.Hash);
            if (_terminalOrder.Count > TerminalHistory) _terminal.Remove(_terminalOrder.Dequeue());
        }
        else
        {
            _terminal[transaction.Hash] = new HeldTerminal(reason, transaction.Attempts, transaction.ExcludedSlots, syncBlock);
        }
    }

    private void Unreserve(HeldTransaction transaction)
    {
        if (transaction.Direction == CrossChainDirection.Outbound) _outboundNonces.Remove((transaction.Sender, transaction.Nonce));
    }

    private HeldAdmissionResult Replace(int index, HeldTransaction transaction)
    {
        HeldTransaction queued = _queue[index];
        UInt256 maxFee = MinReplacementFee(queued.MaxFeePerGas);
        UInt256 priorityFee = MinReplacementFee(queued.PriorityFeePerGas);
        if (transaction.MaxFeePerGas < maxFee || transaction.PriorityFeePerGas < priorityFee)
            return new(HeldAdmission.UnderpricedReplacement, RequiredMaxFee: maxFee, RequiredPriorityFee: priorityFee);
        if (_bytes - queued.Raw.Length + transaction.Raw.Length > limits.MaxBytes) return new(HeldAdmission.PoolFull);

        _queue[index] = transaction;
        _queued.Remove(queued.Hash);
        _queued.Add(transaction.Hash);
        _bytes += transaction.Raw.Length - queued.Raw.Length;
        return new(HeldAdmission.Replaced);
    }

    private HeldAdmissionResult NonceError(HeldTransaction transaction, ulong onChain) =>
        new(HeldAdmission.Nonce, NextExpected(transaction.Sender, transaction.Direction, onChain) ?? ulong.MaxValue, onChain);

    /// <summary>The first nonce at or above <paramref name="onChain"/> no queued or claimed transaction of the chain holds.</summary>
    /// <returns><see langword="null"/> when the chain is full up to <see cref="ulong.MaxValue"/>.</returns>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:331.</remarks>
    private ulong? NextExpected(Address sender, CrossChainDirection direction, ulong onChain)
    {
        HashSet<ulong> reserved = [];
        foreach (HeldTransaction queued in _queue)
        {
            if (queued.SameChain(sender, direction) && queued.Nonce >= onChain) reserved.Add(queued.Nonce);
        }

        foreach (HeldTransaction claimed in _claimed.Values)
        {
            if (claimed.SameChain(sender, direction) && claimed.Nonce >= onChain) reserved.Add(claimed.Nonce);
        }

        ulong expected = onChain;
        while (reserved.Contains(expected))
        {
            if (expected == ulong.MaxValue) return null;
            expected++;
        }

        return expected;
    }

    private bool ClaimedAt(Address sender, CrossChainDirection direction, ulong nonce)
    {
        foreach (HeldTransaction claimed in _claimed.Values)
        {
            if (claimed.SameChain(sender, direction) && claimed.Nonce == nonce) return true;
        }

        return false;
    }

    private int ChainCount(Address sender, CrossChainDirection direction)
    {
        int count = 0;
        foreach (HeldTransaction queued in _queue)
        {
            if (queued.SameChain(sender, direction)) count++;
        }

        foreach (HeldTransaction claimed in _claimed.Values)
        {
            if (claimed.SameChain(sender, direction)) count++;
        }

        return count;
    }

    /// <summary>
    /// Queues <paramref name="transaction"/> after its chain's lower nonces: recovered ones as early as that allows,
    /// admitted ones before any higher nonce of the chain, otherwise at the end.
    /// </summary>
    /// <remarks>rX:crates/eez-composer/src/held_pool.rs:366.</remarks>
    private void Insert(HeldTransaction transaction, bool recovered)
    {
        if (!_queued.Add(transaction.Hash)) return;
        int position;
        if (recovered)
        {
            int predecessor = _queue.FindLastIndex(q => q.SameChain(transaction.Sender, transaction.Direction) && q.Nonce < transaction.Nonce);
            position = predecessor + 1;
        }
        else
        {
            position = _queue.FindIndex(q => q.SameChain(transaction.Sender, transaction.Direction) && q.Nonce > transaction.Nonce);
            if (position < 0) position = _queue.Count;
        }

        _queue.Insert(position, transaction);
    }

    /// <summary>Queues <paramref name="transaction"/> at the end, and its chain's queued higher nonces after it in order.</summary>
    private void InsertBehind(HeldTransaction transaction)
    {
        if (!_queued.Add(transaction.Hash)) return;
        List<HeldTransaction> successors = _queue.FindAll(q => q.SameChain(transaction.Sender, transaction.Direction) && q.Nonce > transaction.Nonce);
        _queue.RemoveAll(q => q.SameChain(transaction.Sender, transaction.Direction) && q.Nonce > transaction.Nonce);
        _queue.Add(transaction);
        _queue.AddRange(successors);
    }

    private HeldTransaction ClaimAt(int index)
    {
        HeldTransaction transaction = _queue[index];
        _queue.RemoveAt(index);
        _queued.Remove(transaction.Hash);
        _claimed[transaction.Hash] = transaction;
        return transaction;
    }
}
