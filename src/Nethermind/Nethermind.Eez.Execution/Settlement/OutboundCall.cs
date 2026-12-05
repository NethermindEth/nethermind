// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>Checks the L1 entry that executes a call an L2 contract made, against the call event EEZL2 emitted.</summary>
public static class OutboundCall
{
    /// <summary>
    /// Binds every outbound effect to the one event its transaction emitted and to the system load right before
    /// it, and every event to an outbound effect. Outbound effects precede inbound ones.
    /// </summary>
    /// <param name="effects">The bound effects, ascending by transaction.</param>
    /// <param name="events">The settling block's outbound events, in transaction and log order.</param>
    public static AuthorizedOutbound[] AuthorizeAll(BoundEffect[] effects, OutboundEvent[] events, ReadOnlySpan<bool> systemTransactions, ulong rollupId)
    {
        List<AuthorizedOutbound> authorized = [with(events.Length)];
        int next = 0;
        bool sawInbound = false;
        foreach (BoundEffect effect in effects)
        {
            if (effect.Shape == EntryShape.Inbound)
            {
                sawInbound = true;
                continue;
            }

            if (sawInbound)
            {
                throw new EezSettlementException($"Outbound entry {effect.EntryIndex} follows an inbound entry.");
            }

            int load = effect.TransactionIndex - 1;
            if (load < 0 || !systemTransactions[load])
            {
                throw new EezSettlementException($"Outbound entry {effect.EntryIndex} at transaction {effect.TransactionIndex} has no system load before it.");
            }

            if (next == events.Length || events[next].TransactionIndex != effect.TransactionIndex)
            {
                throw new EezSettlementException($"Outbound entry {effect.EntryIndex} has no event at transaction {effect.TransactionIndex}.")
                {
                    PoisonedTransactionIndex = effect.TransactionIndex,
                };
            }

            OutboundEvent observed = events[next++];
            if (!observed.IsCanonical || observed.CallGas != 0)
            {
                throw new EezSettlementException(
                    $"The outbound event at transaction {observed.TransactionIndex} log {observed.LogIndex} is {(observed.IsCanonical ? "a call with gas, which is not supported" : "malformed")}.")
                {
                    PoisonedTransactionIndex = observed.TransactionIndex,
                };
            }

            (ExecutionEntry baseDaEntry, ValueHash256 pending) = Authorize(effect.Entry, effect.Update, observed.CallHash, observed.CallGas, rollupId);
            authorized.Add(new AuthorizedOutbound(load, effect.TransactionIndex, baseDaEntry, pending, effect.Entry.RollingHash));
        }

        return next < events.Length ? throw Unclaimed(events[next]) : authorized.ToArray();
    }

    /// <param name="eventCallHash">The call hash of the EEZL2 <c>CrossChainCallExecuted</c> event.</param>
    /// <param name="eventCallGas">The call gas the event carries; only zero is supported.</param>
    /// <returns>
    /// The entry the call's DA sidecar carries before its result, and the rolling hash up to the call's begin. An
    /// immediate entry publishes no result on L1, so the result and the rolling hash's end are checked against DA.
    /// </returns>
    public static (ExecutionEntry BaseDaEntry, ValueHash256 PendingRollingHash) Authorize(ExecutionEntry entry, RollupUpdate update, in ValueHash256 eventCallHash,
        ulong eventCallGas, ulong rollupId)
    {
        Require(entry.Calls.Length == 1, "the entry must carry exactly one call");
        CrossChainCall call = entry.Calls[0];
        Require(entry.DestinationRollupId == rollupId, $"the entry must target rollup {rollupId}");
        Require(call.SourceRollupId == rollupId, $"the call must come from rollup {rollupId}");
        Require(entry.Success && entry.ReturnData.Length == 0, "an immediate entry must succeed and carry no return data");
        Require(eventCallGas == 0, "only calls without gas are supported");
        ValueHash256 callHash = CrossChainCallHash.Compute(false, call.SourceAddress, rollupId, call.TargetAddress, EezConstants.L1RollupId,
            call.Value, eventCallGas, call.Data);
        Require(callHash == eventCallHash, "the entry executes a different call than the one emitted");
        Require(call.SourceAddress != EezConstants.SystemAddress, "the system address cannot make outbound calls");
        Require(update.EtherDelta == EtherDelta.Debit(call.Value), "the rollup must be debited the call's value");
        ValueHash256 pending = RollingHash.CallBegin(RollingHash.SeedL1(update, entry.ProxyEntryHash), callHash);
        return (entry with { RollupUpdates = [], RollingHash = default }, pending);
    }

    private static EezSettlementException Unclaimed(OutboundEvent observed) =>
        new($"The outbound event at transaction {observed.TransactionIndex} log {observed.LogIndex} is claimed by no outbound entry.");

    private static void Require(bool condition, string rule)
    {
        if (!condition) throw new EezSettlementException($"Invalid outbound call: {rule}.");
    }
}

/// <summary>
/// An EEZL2 <c>CrossChainCallExecuted(bytes32 indexed crossChainCallHash, address indexed proxy, address
/// sourceAddress, bytes callData, uint256 value, uint64 callGas)</c> log. A log with the event's signature that is
/// not its canonical encoding keeps its position without decoded fields, so it can only fail a check later.
/// </summary>
public readonly record struct OutboundEvent(int TransactionIndex, int LogIndex, bool IsCanonical, ValueHash256 CallHash, ulong CallGas)
{
    public static readonly Hash256 Signature = Keccak.Compute("CrossChainCallExecuted(bytes32,address,address,bytes,uint256,uint64)");

    private const int Word = AbiWord.Size;
    private const int Head = 4 * Word;

    /// <summary>Every EEZL2 log with the event's signature, in transaction and log order.</summary>
    public static OutboundEvent[] Observe(IReadOnlyList<TxReceipt> receipts) => Observe(receipts, EezConstants.Eezl2Address);

    internal static OutboundEvent[] Observe(IReadOnlyList<TxReceipt> receipts, Address manager)
    {
        List<OutboundEvent> events = [];
        for (int transactionIndex = 0; transactionIndex < receipts.Count; transactionIndex++)
        {
            LogEntry[]? logs = receipts[transactionIndex].Logs;
            for (int logIndex = 0; logs is not null && logIndex < logs.Length; logIndex++)
            {
                LogEntry log = logs[logIndex];
                if (Matches(log, manager)) events.Add(Decode(transactionIndex, logIndex, log));
            }
        }

        return events.ToArray();
    }

    internal static bool Contains(TxReceipt[] receipts, Address manager)
    {
        foreach (TxReceipt receipt in receipts)
        {
            LogEntry[]? logs = receipt.Logs;
            for (int index = 0; logs is not null && index < logs.Length; index++)
                if (Matches(logs[index], manager)) return true;
        }
        return false;
    }

    private static bool Matches(LogEntry log, Address manager) =>
        log.Address == manager && log.Topics is [{ } topic, ..] && topic == Signature;

    private static OutboundEvent Decode(int transactionIndex, int logIndex, LogEntry log)
    {
        OutboundEvent malformed = new(transactionIndex, logIndex, false, default, 0);
        if (log.Topics is not [_, { } callHash, { } proxy] || !proxy.Bytes[..(Word - Address.Size)].IsZero())
        {
            return malformed;
        }

        try
        {
            AbiReader reader = new(log.Data, validate: true);
            // The source address and value are read only to reject non-canonical words.
            reader.ReadAddress(0);
            reader.ExpectOffset(Word, 0, Head);
            reader.ReadUInt256(2 * Word);
            ulong callGas = reader.ReadUInt64(3 * Word);
            reader.ReadPaddedBytes(Head, out int dataSize);
            return Head + dataSize == log.Data.Length ? new OutboundEvent(transactionIndex, logIndex, true, callHash.ValueHash256, callGas) : malformed;
        }
        catch (EezAbiException)
        {
            return malformed;
        }
    }
}
