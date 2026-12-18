// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;

namespace Nethermind.Eez.CrossChain;

/// <summary>
/// Builds the batch of a window whose terminal Sync block carries cross-chain groups, and checks it before any attester
/// is asked: the terminal block is executed again over its witness with a checkpoint after each group, and the batch
/// built from those checkpoints must pass the attesters' native checks with no observation to replay.
/// </summary>
internal sealed class RollupXRichSettlement(ISpecProvider specs, EezChainRules rules, NativeHistorySchedule history, ulong rollupId, ILogManager logManager)
{
    private readonly EezSettlementContext _context = new(rollupId, specs.ChainId, Address.Zero, default, rules.Schedule!.BlockIntervalSeconds);

    /// <param name="anchor">The settled block the window starts after.</param>
    /// <param name="l1History">The checked L1 history up to the batch's L1 parent.</param>
    /// <param name="l1Parent">The L1 block the Sync block's 0x45 transactions were built for, which the batch must follow.</param>
    /// <param name="stream">The batch's native stream: the window's operations and the terminal block's messages.</param>
    /// <exception cref="EezSequencerException">The terminal block does not settle with its stream.</exception>
    public PostBatch Build(BlockHeader anchor, Block terminal, FrontWitness witness, NativeL1HeaderChain l1History, Hash256 l1Parent,
        byte[] stream, int blobCount, Address[] proofSystems, CancellationToken token)
    {
        try
        {
            using Witness state = new()
            {
                State = Owned(witness.State),
                Codes = Owned(witness.Codes),
                Keys = Owned(witness.Keys),
                Headers = Owned(witness.Headers),
            };
            int[] positions = RollupXCheckpointPlan.Create(terminal).Positions.ToArray();
            EezStatelessBlockResult executed = new EezStatelessExecutor(specs, rules, history, l1History, logManager).ExecuteBlock(terminal, state, positions);
            if (executed.Hash != terminal.Hash)
                throw new EezSequencerException($"Sync block {terminal.Number} executes to {executed.Hash}, not {terminal.Hash}.");

            NativeStream decoded = NativeStream.Decode(stream, rollupId);
            PostBatch batch = RollupXRichBatch.Build(rollupId, anchor.Hash!.ValueHash256, decoded.Messages, executed, blobCount, proofSystems);
            RollupXObservationClaim[] observations = RollupXSettlementVerifier.VerifyNativeTerminal(batch, decoded, executed, anchor.Hash.ValueHash256,
                _context, rules, new NativeLiveSource(specs.ChainId, l1Parent.ValueHash256), token);
            if (observations.Length != 0)
                throw new EezSequencerException($"Sync block {terminal.Number} needs {observations.Length} L2 observations, which the sequencer cannot settle yet.");
            return batch;
        }
        catch (Exception e) when (e is EezSettlementException or EezStatelessException or ArgumentException)
        {
            throw new EezSequencerException($"Sync block {terminal.Number} does not settle with its cross-chain groups: {e.Message}");
        }
    }

    private static ArrayPoolList<byte[]> Owned(byte[][] items)
    {
        ArrayPoolList<byte[]> list = [with(items.Length)];
        foreach (byte[] item in items) list.Add(item);
        return list;
    }
}
