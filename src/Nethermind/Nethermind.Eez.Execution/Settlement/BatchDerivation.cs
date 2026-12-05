// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement.RollupX;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>One L2 block as derivation rebuilds it from a batch's DA: its header inputs and its transactions.</summary>
public sealed record DerivedBlock(Address Beneficiary, byte[] ExtraData, byte[][] Transactions)
{
    /// <summary>The seed L1 settlements put in effect for the block; zero on a rollup without one.</summary>
    public Hash256 PrevRandao { get; init; } = Keccak.Zero;
    internal int NativeEffectsStart { get; init; } = -1;
    internal bool NativeOriginFromParent { get; init; }
    internal L1Anchor? NativeHistoryAnchor { get; init; }
}

/// <summary>
/// Rebuilds the blocks a batch settles from its DA, the inverse of <see cref="DaVerification"/>. Blocks before the
/// settling block carry their published transactions. The settling block, the Sync block, gets a system
/// transaction per applied effect: each outbound load followed by the published user transaction that consumes it,
/// then one delivery per inbound effect, then the published transactions that pair with no effect. User
/// transactions paired with effects L1 did not apply are dropped.
/// </summary>
public static class BatchDerivation
{
    /// <param name="systemNonce">The system account's nonce at the parent of the batch's first block.</param>
    public static DerivedBlock[] Derive(DaPayload payload, ProducingSlice slice, ulong systemNonce, ulong chainId, ulong rollupId) =>
        Derive(payload, slice, systemNonce, chainId, rollupId, false, null);

    internal static DerivedBlock[] Derive(DaPayload payload, ProducingSlice slice, ulong systemNonce, ulong chainId, ulong rollupId,
        bool native, Hash256? l1Parent)
    {
        if (payload.RollupId != rollupId)
        {
            throw new EezSettlementException(EezSettlementFailure.InvalidDaPayload, $"The DA payload carries rollup {payload.RollupId}, not rollup {rollupId}.");
        }

        DaSpan span = payload.Span;
        if (span.BlockCount == 0)
        {
            throw new EezSettlementException(EezSettlementFailure.InvalidDaPayload, "The DA payload covers no blocks.");
        }

        DerivedBlock[] blocks = new DerivedBlock[span.BlockCount];
        int next = 0;
        for (int i = 0; i < blocks.Length - 1; i++)
        {
            blocks[i] = new DerivedBlock(span.Beneficiaries[i], span.ExtraData[i].ToArray(), Published(span, next, span.TransactionCounts[i], native));
            next += span.TransactionCounts[i];
        }

        byte[][] syncUsers = Published(span, next, span.TransactionCounts[^1], native);
        blocks[^1] = new DerivedBlock(span.Beneficiaries[^1], span.ExtraData[^1].ToArray(),
            SyncTransactions(payload.Actions, syncUsers, slice, systemNonce, chainId, rollupId, native, l1Parent))
        { NativeEffectsStart = native ? 0 : -1 };
        return blocks;
    }

    private static byte[][] SyncTransactions(DaAction[] actions, byte[][] users, ProducingSlice slice, ulong systemNonce, ulong chainId, ulong rollupId,
        bool native, Hash256? l1Parent)
    {
        List<ExecutionEntry> outbound = [with(actions.Length)];
        List<ExecutionEntry> inbound = [with(actions.Length)];
        foreach (DaAction action in actions)
        {
            ExecutionEntry entry = action.ToEntry(rollupId);
            if (entry.Calls.Length == 0) continue;

            (entry.ProxyEntryHash == default ? outbound : inbound).Add(entry);
        }

        if (users.Length < outbound.Count)
        {
            throw new EezSettlementException(EezSettlementFailure.InvalidDaPayload,
                $"The Sync block publishes {users.Length} user transactions for {outbound.Count} outbound effects.");
        }

        int outboundSkip = Math.Min(slice.Skip, outbound.Count);
        int outboundTake = Math.Min(slice.Take, outbound.Count - outboundSkip);
        int inboundSkip = Math.Min(slice.Skip - outboundSkip, inbound.Count);
        int inboundTake = Math.Min(Math.Max(slice.Take - outboundTake, 0), inbound.Count - inboundSkip);

        // The skipped effects already ran in this block on L1, so their system transactions used the nonces first.
        ulong skipped = (ulong)(outboundSkip + inboundSkip);
        if (!native && systemNonce > ulong.MaxValue - skipped)
        {
            throw new EezSettlementException("The system account nonce overflows.");
        }

        (ExecutionEntry, byte[])[] paired = new (ExecutionEntry, byte[])[outboundTake];
        for (int k = 0; k < outboundTake; k++) paired[k] = (outbound[outboundSkip + k], users[outboundSkip + k]);

        List<ExecutionEntry> deliveries = inbound.GetRange(inboundSkip, inboundTake);
        byte[][] effects;
        if (native && (outboundTake != 0 || inboundTake != 0))
        {
            if (l1Parent is null || l1Parent == Hash256.Zero)
                throw new EezSettlementException("Native Rollup0 effects require the settling L1 block's parent.");
            effects = SyncBlock.BuildNativeTransactions(paired, deliveries, rollupId, skipped, new NativeLiveSource(chainId, l1Parent.ValueHash256));
        }
        else
        {
            effects = SyncBlock.BuildTransactions(paired, deliveries, chainId, rollupId, native ? 0 : systemNonce + skipped);
        }
        int trailing = users.Length - outbound.Count;
        byte[][] transactions = new byte[effects.Length + trailing][];
        effects.CopyTo(transactions, 0);
        Array.Copy(users, outbound.Count, transactions, effects.Length, trailing);
        return transactions;
    }

    private static byte[][] Published(DaSpan span, int first, int count, bool native)
    {
        byte[][] transactions = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> transaction = span.Transactions[first + i].Span;
            if (native && transaction is [(byte)EezConstants.NativeSystemTxType or (byte)EezConstants.SystemTxType or NativeHistoryEnvelope.Type, ..])
                throw new EezSettlementException("Rollup0 DA cannot publish a system transaction as a user transaction.");
            transactions[i] = transaction.ToArray();
        }

        return transactions;
    }
}

/// <summary>Decodes a settled batch's DA stream into what derivation rebuilds blocks from.</summary>
public interface IBatchDerivation
{
    DecodedBatch Decode(ReadOnlyMemory<byte> daStream);
}

/// <summary>A batch's DA, decoded: the blocks it covers and how they are rebuilt.</summary>
public abstract class DecodedBatch
{
    /// <summary>How many consecutive L2 blocks the batch covers, its Sync block last.</summary>
    public abstract ulong BlockCount { get; }

    /// <summary>The blocks the batch settles, with the Sync block carrying a system transaction per effect L1 applied.</summary>
    /// <param name="applied">The effects L1 applied, over the outbound effects followed by the inbound ones.</param>
    public abstract DerivedBlock[] Derive(ProducingSlice applied, in DerivationInputs inputs);

    public virtual ValueTask<DerivedBlock[]> DeriveAsync(ProducingSlice applied, DerivationInputs inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return new(Derive(applied, in inputs));
    }
}

/// <summary>What a batch's blocks derive from besides its DA.</summary>
/// <param name="SystemNonce">The system account's nonce at the parent of the first rebuilt block.</param>
/// <param name="PrevRandao">The seed in effect after the previous settled endpoint, carried by every rebuilt block.</param>
/// <param name="CandidateParent">
/// The block the batch's whole range builds on, below the first rebuilt block when a competing batch made its first steps.
/// </param>
/// <param name="Settling">The L1 block that settled the batch.</param>
/// <param name="Resumed">
/// A competing batch already committed the Sync block, so only the transactions this batch appends to it are rebuilt.
/// </param>
public readonly record struct DerivationInputs(ulong SystemNonce, Hash256 PrevRandao, BlockHeader CandidateParent, L1Anchor Settling, bool Resumed)
{
    public BlockHeader? ExecutionParent { get; init; }
    public ulong AnchorSelector { get; init; } = ulong.MaxValue;
}
