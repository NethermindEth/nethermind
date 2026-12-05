// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// Binds a batch's entries to the settling block: one leading anchor, then one inbound or outbound entry per effect
/// transaction, each claiming the block that ends with that transaction. With effects the anchor claims the settling
/// block's empty prefix, so every claim names a block at the settling height and a short settlement replaces a sibling
/// rather than retreating. Without effects the anchor is the batch's only entry and the settling block holds no
/// transactions.
/// </summary>
public static class EffectBinding
{
    /// <param name="updates">The state updates <see cref="RollupUpdateChain.Verify"/> returned for the batch.</param>
    /// <param name="checkpoints">
    /// The settling block's checkpoints: its empty prefix when it has transactions, then one per effect transaction.
    /// </param>
    /// <param name="effectTransactions">The settling block's effect transactions, ascending.</param>
    public static BoundEffect[] Bind(PostBatch batch, RollupUpdate[] updates, ulong rollupId,
        ReadOnlySpan<EezTransactionCheckpoint> checkpoints, ReadOnlySpan<int> effectTransactions, ReadOnlySpan<bool> systemTransactions,
        bool nativeRollup0 = false)
    {
        ExecutionEntry[] entries = batch.Entries;
        EntryShape leading = EntryShapes.Classify(entries[0], updates[0], rollupId);
        if (leading != EntryShape.Anchor)
        {
            throw new EezSettlementException($"The leading entry is {leading}, not an anchor.");
        }

        EntryShape[] shapes = new EntryShape[entries.Length];
        for (int i = 1; i < entries.Length; i++)
        {
            shapes[i] = EntryShapes.Classify(entries[i], updates[i], rollupId);
            if (shapes[i] == EntryShape.Anchor) throw new EezSettlementException($"Entry {i} is a second anchor.");

            if (shapes[i] == EntryShape.Invalid) throw new EezSettlementException($"Entry {i} is not a valid effect.");
        }

        int claimed = entries.Length - 1;
        if (claimed != effectTransactions.Length)
        {
            throw new EezSettlementException($"The batch claims {claimed} effects, but the settling block has {effectTransactions.Length}.");
        }

        if (!updates[0].EtherDelta.IsZero)
        {
            throw new EezSettlementException($"The anchor moves {updates[0].EtherDelta} ether.");
        }

        if (claimed == 0 && !nativeRollup0)
        {
            return checkpoints.Length == 0 ? [] : throw new EezSettlementException("A batch without effects must settle a block without transactions.");
        }

        if (checkpoints.Length != claimed + 1) throw CheckpointCount(claimed + 1, checkpoints.Length);

        if (checkpoints[0].TransactionIndex != EezTransactionCheckpoint.PreExecution)
        {
            throw new EezSettlementException(EezSettlementFailure.InternalInvariant,
                $"The anchor's checkpoint is at transaction {checkpoints[0].TransactionIndex}, not at the empty prefix.");
        }

        if (updates[0].NewRoot != checkpoints[0].BlockHash.ValueHash256)
        {
            throw new EezSettlementException($"The anchor ends at {updates[0].NewRoot}, not at the settling block's empty prefix {checkpoints[0].BlockHash}.");
        }

        ReadOnlySpan<EezTransactionCheckpoint> effectCheckpoints = checkpoints[1..];
        BoundEffect[] effects = new BoundEffect[claimed];
        for (int i = 0; i < claimed; i++)
        {
            int entryIndex = i + 1;
            int transactionIndex = effectTransactions[i];
            EntryShape claimedShape = shapes[entryIndex];
            EntryShape observedShape = systemTransactions[transactionIndex] ? EntryShape.Inbound : EntryShape.Outbound;
            if (claimedShape != observedShape)
            {
                throw new EezSettlementException($"Entry {entryIndex} is {claimedShape}, but transaction {transactionIndex} is {observedShape}.");
            }

            if (effectCheckpoints[i].TransactionIndex != transactionIndex)
            {
                throw new EezSettlementException(EezSettlementFailure.InternalInvariant,
                    $"Checkpoint {i} is at transaction {effectCheckpoints[i].TransactionIndex}, not at effect transaction {transactionIndex}.");
            }

            if (updates[entryIndex].NewRoot != effectCheckpoints[i].BlockHash.ValueHash256)
            {
                throw new EezSettlementException(
                    $"Entry {entryIndex} claims block {updates[entryIndex].NewRoot}, but transaction {transactionIndex} ends block {effectCheckpoints[i].BlockHash}.");
            }

            effects[i] = new BoundEffect(entryIndex, transactionIndex, claimedShape, entries[entryIndex], updates[entryIndex]);
        }

        return effects;
    }

    private static EezSettlementException CheckpointCount(int expected, int actual) =>
        new(EezSettlementFailure.InternalInvariant, $"The settlement needs {expected} transaction checkpoints, but {actual} were computed.");
}

public enum EntryShape
{
    Invalid,

    /// <summary>Moves the rollup to its settling block's parent without a cross-chain call.</summary>
    Anchor,

    /// <summary>Executes one flat call on L1 on behalf of an L2 contract.</summary>
    Outbound,

    /// <summary>Records the result of an L1 call delivered on L2.</summary>
    Inbound,
}

public static class EntryShapes
{
    public static EntryShape Classify(ExecutionEntry entry, RollupUpdate update, ulong rollupId)
    {
        if (!entry.Success || entry.ExpectedCalls.Length != 0) return EntryShape.Invalid;

        if (entry.ProxyEntryHash != default) return entry.Calls.Length == 0 ? EntryShape.Inbound : EntryShape.Invalid;

        if (entry.Calls.Length != 0)
        {
            return entry.Calls is [{ RevertNextNCalls: 0, IsStatic: false, Gas: 0 }] ? EntryShape.Outbound : EntryShape.Invalid;
        }

        return entry.DestinationRollupId == rollupId
            && entry.ReturnData.Length == 0
            && entry.RollingHash == RollingHash.SeedL1(update, default)
                ? EntryShape.Anchor
                : EntryShape.Invalid;
    }
}

/// <summary>A settlement entry bound to the transaction of the settling block that produced its effect.</summary>
public readonly record struct BoundEffect(int EntryIndex, int TransactionIndex, EntryShape Shape, ExecutionEntry Entry, RollupUpdate Update);

public readonly record struct AuthorizedInbound(int TransactionIndex, InboundObservation Observation);

/// <summary>
/// An outbound call an entry executes and the system load that stages it. The call's result is published only in DA,
/// so the entry's DA sidecar is <paramref name="BaseDaEntry"/> with that result, and the rolling hash the entry claims
/// must close <paramref name="PendingRollingHash"/> with it.
/// </summary>
/// <param name="PendingRollingHash">The entry's rolling hash up to the call's begin.</param>
/// <param name="ClaimedRollingHash">The rolling hash the L1 entry claims, which the call's end must reach.</param>
public readonly record struct AuthorizedOutbound(
    int LoadTransactionIndex,
    int TransactionIndex,
    ExecutionEntry BaseDaEntry,
    ValueHash256 PendingRollingHash,
    ValueHash256 ClaimedRollingHash);

/// <summary>
/// A system transaction of the settling block that calls <c>executeIncomingCrossChainCall</c>. An invalid delivery
/// keeps its position and its reason, so it fails when an entry claims it rather than disappearing.
/// </summary>
/// <param name="Reverted">Whether the delivery reverted, the one failure a composer can repair by evicting the entry.</param>
public sealed record InboundCandidate(int TransactionIndex, InboundObservation? Observation, string? Error, bool Reverted);

/// <summary>What an executed inbound delivery on L2 proves, and the entry its DA sidecar must encode.</summary>
public sealed record InboundObservation(ValueHash256 CallHash, UInt256 Value, byte[] ReturnData, ExecutionEntry DerivedDaEntry);

/// <summary>
/// The batch's claimed L2 block hashes must chain from the window's first parent to its last block: every entry
/// updates the one rollup once, starting where the previous entry ended.
/// </summary>
public static class RollupUpdateChain
{
    public static RollupUpdate[] Verify(PostBatch batch, ulong rollupId, in ValueHash256 windowPreBlockHash, in ValueHash256 windowPostBlockHash)
    {
        if (batch.Entries.Length == 0) throw new EezSettlementException("The batch has no execution entries.");

        RollupUpdate[] updates = new RollupUpdate[batch.Entries.Length];
        ValueHash256 previous = windowPreBlockHash;
        for (int i = 0; i < updates.Length; i++)
        {
            if (batch.Entries[i].RollupUpdates is not [{ } update])
            {
                throw new EezSettlementException($"Entry {i} must carry exactly one state update.");
            }

            if (update.RollupId != rollupId)
            {
                throw new EezSettlementException($"Entry {i} updates rollup {update.RollupId}, not rollup {rollupId}.");
            }

            if (update.CurrentRoot != previous)
            {
                throw new EezSettlementException($"Entry {i} starts from {update.CurrentRoot}, not from {previous}.");
            }

            updates[i] = update;
            previous = update.NewRoot;
        }

        if (previous != windowPostBlockHash)
        {
            throw new EezSettlementException($"The batch ends at {previous}, not at the window's last block {windowPostBlockHash}.");
        }

        return updates;
    }
}
