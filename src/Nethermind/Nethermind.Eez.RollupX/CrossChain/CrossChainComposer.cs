// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.CrossChain;

/// <summary>The cross-chain content of one Sync block.</summary>
/// <param name="Suffix">The 0x45 transactions, each outbound one followed by its user transaction, after the block's prefix.</param>
/// <param name="Messages">The groups as the batch's stream carries them: outbound first, then inbound.</param>
/// <param name="Sources">The held transactions the groups came from, in group order, still claimed in the pool.</param>
/// <param name="Inbound">The signed L1 transactions that follow the batch in its bundle, in group order.</param>
internal sealed record ComposedSync(byte[][] Suffix, StreamMessage[] Messages, HeldTransaction[] Sources, byte[][] Inbound);

/// <summary>
/// Takes held transactions from the front of the pool, simulates every outbound one before every inbound one, and builds
/// the Sync block's 0x45 suffix from the groups that compose.
/// </summary>
/// <remarks>
/// A transaction that cannot compose leaves the pool with its chain's later nonces. One that is blocked goes back behind
/// the other chains, with its chain's later nonces, and counts an excluded slot. One whose simulation was cut short goes
/// back with its chain's later nonces, uncharged. A transient failure stops the slot's
/// composition: the groups composed so far still go. When composition throws, every transaction it still holds goes back.
/// rX:crates/eez-composer/src/composer.rs:3026.
/// </remarks>
internal sealed class CrossChainComposer(HeldPool pool, int maxTransactions, ILogManager logManager)
{
    private readonly ILogger _logger = logManager.GetClassLogger<CrossChainComposer>();

    /// <param name="source">The source identity of the slot's L1 parent, which the 0x45 transactions carry.</param>
    /// <returns>The composed content, or <see langword="null"/> when no group composed.</returns>
    public ComposedSync? Compose(CrossChainSimulator simulator, NativeLiveSource source, EezSettlementContext context, EezChainRules rules,
        CancellationToken token)
    {
        HeldTransaction[] claimed = pool.Take(maxTransactions);
        if (claimed.Length == 0) return null;
        try
        {
            return Compose(claimed, simulator, source, context, rules, token);
        }
        catch
        {
            pool.Requeue(claimed);
            throw;
        }
    }

    private ComposedSync? Compose(HeldTransaction[] claimed, CrossChainSimulator simulator, NativeLiveSource source, EezSettlementContext context,
        EezChainRules rules, CancellationToken token)
    {
        List<(HeldTransaction Source, StreamMessage[] Messages)> composed = [];
        List<HeldTransaction> requeued = [];
        List<HeldTransaction> blocked = [];
        List<HeldTransaction>? advancedNonces = null;
        HashSet<(Address, CrossChainDirection)> stopped = [];
        bool transient = false;
        foreach (CrossChainDirection phase in (CrossChainDirection[])[CrossChainDirection.Outbound, CrossChainDirection.Inbound])
        {
            foreach (HeldTransaction held in claimed)
            {
                if (held.Direction != phase) continue;
                if (transient || stopped.Contains((held.Sender, held.Direction)))
                {
                    requeued.Add(held);
                    continue;
                }

                Transaction transaction = TxDecoder.Instance.Decode(held.Raw, RlpBehaviors.SkipTypedWrapping)!;
                transaction.SenderAddress = held.Sender;
                SimulationOutcome outcome = simulator.Simulate(transaction, held.Direction, token);
                switch (outcome)
                {
                    case SimulationOutcome.Composed done:
                        composed.Add((held, done.Messages));
                        break;
                    case SimulationOutcome.Rejected { Fault: SimulationFault.Poison } poison:
                        stopped.Add((held.Sender, held.Direction));
                        pool.Evict(held.Sender, held.Direction, held.Nonce);
                        if (_logger.IsInfo) _logger.Info($"Cross-chain transaction {held.Hash} leaves the pool: {poison.Reason}.");
                        break;
                    case SimulationOutcome.Rejected { Fault: SimulationFault.Blocked } stuck:
                        stopped.Add((held.Sender, held.Direction));
                        blocked.Add(held);
                        if (_logger.IsDebug) _logger.Debug($"Cross-chain transaction {held.Hash} is blocked and waits behind the others: {stuck.Reason}.");
                        break;
                    case SimulationOutcome.Rejected { Fault: SimulationFault.AdvancedNonce }:
                        stopped.Add((held.Sender, held.Direction));
                        (advancedNonces ??= []).Add(held);
                        break;
                    case SimulationOutcome.Rejected rejected:
                        stopped.Add((held.Sender, held.Direction));
                        requeued.Add(held);
                        transient |= rejected.Fault == SimulationFault.Transient;
                        if (_logger.IsDebug) _logger.Debug($"Cross-chain transaction {held.Hash} waits: {rejected.Reason}.");
                        break;
                }
            }
        }

        HeldTransaction[] expired = pool.Requeue(blocked, HeldCharge.Blocked);
        pool.Requeue(requeued);
        if (advancedNonces is not null) pool.Defer(advancedNonces);
        if (expired.Length != 0 && _logger.IsInfo)
            _logger.Info($"{expired.Length} cross-chain transactions left the pool after {HeldPool.MaxExcludedSlots} slots blocked, starting with {expired[0].Hash}.");
        if (composed.Count == 0) return null;

        List<StreamMessage> messages = [];
        HeldTransaction[] sources = new HeldTransaction[composed.Count];
        List<byte[]> inbound = [];
        for (int i = 0; i < composed.Count; i++)
        {
            messages.AddRange(composed[i].Messages);
            sources[i] = composed[i].Source;
            if (sources[i].Direction == CrossChainDirection.Inbound) inbound.Add(sources[i].Raw);
        }

        StreamMessage[] stream = messages.ToArray();
        NativeTransactions groups = NativeTransactions.Parse(stream, context, OperationsVersion.V1);
        byte[][] suffix = groups.BuildNative(new ProducingSlice(0, groups.GroupCount), source, rules);
        return new ComposedSync(suffix, stream, sources, inbound.ToArray());
    }
}
