// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Evm;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>What the transactions of a window's blocks show about the effects the batch may claim.</summary>
public sealed class SettlingBlock
{
    private SettlingBlock(bool[] systemTransactions, InboundCandidate[] inboundCandidates, OutboundEvent[] outboundEvents, int[] effectTransactions)
    {
        SystemTransactions = systemTransactions;
        InboundCandidates = inboundCandidates;
        OutboundEvents = outboundEvents;
        EffectTransactions = effectTransactions;
    }

    public bool[] SystemTransactions { get; }

    public InboundCandidate[] InboundCandidates { get; }

    public OutboundEvent[] OutboundEvents { get; }

    /// <summary>The transactions that end an effect, one per effect entry the batch may claim.</summary>
    public int[] EffectTransactions { get; }

    /// <param name="receipts">The block's receipts, one per transaction.</param>
    /// <param name="eezl2">The EEZL2 manager of the chain.</param>
    /// <exception cref="EezSettlementException">A system transaction is malformed or reverted.</exception>
    public static SettlingBlock Inspect(Block block, IReadOnlyList<TxReceipt> receipts, ulong rollupId, Address eezl2)
    {
        Transaction[] transactions = block.Transactions;
        if (receipts.Count != transactions.Length)
        {
            throw new EezSettlementException(EezSettlementFailure.InternalInvariant,
                $"The settling block has {transactions.Length} transactions but {receipts.Count} receipts.");
        }

        bool[] system = SystemTransactionsOf(block);
        List<InboundCandidate> candidates = [];
        for (int i = 0; i < transactions.Length; i++)
        {
            if (!system[i]) continue;

            Transaction transaction = transactions[i];
            if (!transaction.IsEezSystemTransaction() || transaction.To != eezl2)
            {
                throw new EezSettlementException($"Settling transaction {i} uses the system sender without being a system transaction to EEZL2.");
            }

            bool succeeded = receipts[i].StatusCode == StatusCode.Success;
            if (IsDelivery(transaction))
            {
                candidates.Add(Observe(i, transaction, succeeded, rollupId));
            }
            else if (!succeeded)
            {
                throw new EezSettlementException($"Settling system transaction {i} reverted.") { PoisonedTransactionIndex = PairedUser(transactions, system, i) };
            }
        }

        return new SettlingBlock(system, candidates.ToArray(), OutboundEvent.Observe(receipts, eezl2), EffectTransactionsOf(block, eezl2));
    }

    /// <summary>Blocks before the settling block carry no effects: no system transactions and no outbound calls.</summary>
    public static void EnsureNoEffects(Block block, IReadOnlyList<TxReceipt> receipts, Address eezl2)
    {
        Transaction[] transactions = block.Transactions;
        for (int i = 0; i < transactions.Length; i++)
        {
            if (transactions[i].IsEezSystemTransaction() || transactions[i].SenderAddress == Address.SystemUser)
            {
                throw new EezSettlementException($"Block {block.Number} transaction {i} is a system transaction, but only the settling block may carry one.");
            }
        }

        if (OutboundEvent.Observe(receipts, eezl2) is [{ } outbound, ..])
        {
            throw new EezSettlementException(
                $"Block {block.Number} transaction {outbound.TransactionIndex} calls out of L2, but only the settling block may carry effects.");
        }
    }

    /// <summary>The transactions of <paramref name="block"/>, as a settling block, that each complete a native execution group.</summary>
    public static int[] EffectTransactionsOf(Block block, Address eezl2)
    {
        List<int> positions = [];
        NativeExecutionGroup group = default;
        for (int i = 0; i < block.Transactions.Length; i++)
        {
            group = group.After(block.Transactions[i], eezl2, out bool completes);
            if (completes) positions.Add(i);
        }
        group.EnsureComplete();
        return positions.ToArray();
    }

    /// <summary>
    /// The positions to checkpoint when re-executing <paramref name="block"/> as a settling block: its empty prefix, the
    /// anchor's claim, then each effect transaction.
    /// </summary>
    public static int[] CheckpointsOf(Block block, Address eezl2) => [EezTransactionCheckpoint.PreExecution, .. EffectTransactionsOf(block, eezl2)];

    private static bool[] SystemTransactionsOf(Block block)
    {
        Transaction[] transactions = block.Transactions;
        bool[] system = new bool[transactions.Length];
        for (int i = 0; i < system.Length; i++)
        {
            system[i] = transactions[i].SenderAddress == Address.SystemUser;
        }

        return system;
    }

    private static int? PairedUser(Transaction[] transactions, bool[] system, int load)
    {
        int user = load + 1;
        if (user == transactions.Length || system[user] || !transactions[load].Value.IsZero) return null;

        try
        {
            return EezCalldata.DecodeLoadExecutionTable(transactions[load].Data.Span) is { Entries.Length: > 0 } or { StaticEntries.Length: > 0 } ? user : null;
        }
        catch (EezAbiException)
        {
            return null;
        }
    }

    private static bool IsDelivery(Transaction transaction) =>
        transaction.Data.Length >= sizeof(uint)
        && BinaryPrimitives.ReadUInt32BigEndian(transaction.Data.Span) == EezCalldata.ExecuteIncomingCrossChainCallSelector;

    private static InboundCandidate Observe(int transactionIndex, Transaction transaction, bool succeeded, ulong rollupId)
    {
        try
        {
            return new InboundCandidate(transactionIndex, InboundDelivery.Inspect(transaction.Value, transaction.Data.Span, succeeded, rollupId), null, false);
        }
        catch (EezSettlementException e)
        {
            return new InboundCandidate(transactionIndex, null, e.Message, !succeeded);
        }
    }
}
