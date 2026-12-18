// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Int256;
using SignedInt256 = Nethermind.Int256.Int256;

namespace Nethermind.Eez.CrossChain;

/// <summary>
/// The batch settling a window whose terminal Sync block carries cross-chain groups: the anchor update to the end of the
/// ordinary prefix, then one root update and L1 entry per outbound group and per inbound root call, as the native
/// settlement verifier walks them.
/// </summary>
internal static class RollupXRichBatch
{
    /// <param name="settled">The block the batch settles from.</param>
    /// <param name="messages">The terminal block's groups, in the order the stream carries them.</param>
    /// <param name="terminal">The terminal block's execution, with a checkpoint after each group's effect.</param>
    public static PostBatch Build(ulong rollupId, in ValueHash256 settled, StreamMessage[] messages, EezStatelessBlockResult terminal,
        int blobCount, Address[] proofSystems, OperationsVersion version = OperationsVersion.V1,
        ulong blockNumber = RollupXPostBatchProfile.CurrentBlock)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blobCount);
        List<(StreamMessage.Initiate Start, NativeCallTree Tree)> groups = Groups(messages, rollupId);
        int checkpoint = 0;
        int transaction = RollupXCheckpointPlan.Create(terminal.Block).OrdinaryTransactions;
        ValueHash256 live = Checkpoint(terminal, ref checkpoint, null);
        List<RollupUpdate> updates = [new RollupUpdate(rollupId, settled, live, SignedInt256.Zero)];
        int outbound = 0;
        foreach ((StreamMessage.Initiate start, NativeCallTree tree) in groups)
        {
            if (start.ChainId == rollupId)
            {
                ValueHash256 next = Checkpoint(terminal, ref checkpoint, transaction + 1);
                updates.Add(new RollupUpdate(rollupId, live, next, NativeValue.Delta(tree)));
                live = next;
                transaction += 2;
                outbound++;
                continue;
            }

            int revertedUntil = 0;
            foreach (int root in tree.Roots)
            {
                NativeCallTree.Node call = tree.Calls[root];
                revertedUntil = Math.Max(revertedUntil, call.RevertEnd);
                if (call.Encoded.IsStatic) continue;
                if (root >= revertedUntil && call.Result.Success)
                {
                    ValueHash256 next = Checkpoint(terminal, ref checkpoint, transaction++);
                    updates.Add(new RollupUpdate(rollupId, live, next, NativeValue.Delta(tree, call)));
                    live = next;
                }
                else updates.Add(new RollupUpdate(rollupId, live, live, SignedInt256.Zero));
            }
        }
        if (checkpoint != terminal.Checkpoints.Length || transaction != terminal.Block.Transactions.Length)
            throw new EezSettlementException("The terminal block's cross-chain suffix differs from its stream.");

        RollupUpdate anchor = updates[0];
        NativeL1Tables l1 = new(updates.ToArray().AsMemory(1), rollupId, anchor.NewRoot);
        foreach ((StreamMessage.Initiate start, NativeCallTree tree) in groups)
        {
            NativeExecutionTables tables = new(tree, rollupId, l1, version);
            if (start.ChainId == rollupId) tables.Outbound();
            else tables.Inbound();
        }
        l1.Complete();

        ExecutionEntry[] entries = new ExecutionEntry[l1.Entries.Count + 1];
        entries[0] = new ExecutionEntry([anchor], default, [], [], RollingHash.SeedL1(anchor, default), rollupId, true, []);
        l1.Entries.CopyTo(entries, 1);
        UInt256[] blobs = new UInt256[blobCount];
        for (int i = 0; i < blobs.Length; i++) blobs[i] = (UInt256)i;
        ulong[] systems = new ulong[proofSystems.Length];
        for (int i = 0; i < systems.Length; i++) systems[i] = (ulong)i;
        return new PostBatch([new ExpectedRoot(rollupId, settled)], entries, l1.StaticEntries.ToArray(), (UInt256)(outbound + 1), UInt256.Zero,
            proofSystems, [new RollupProofSystems(rollupId, systems)], blobs, [], [], blockNumber, false);
    }

    private static List<(StreamMessage.Initiate, NativeCallTree)> Groups(StreamMessage[] messages, ulong rollupId)
    {
        List<(StreamMessage.Initiate, NativeCallTree)> groups = [];
        int index = 0;
        while (index < messages.Length)
        {
            if (messages[index++] is not StreamMessage.Initiate start || start.ChainId != 0 && start.ChainId != rollupId)
                throw new EezSettlementException("A cross-chain group has an invalid origin.");
            groups.Add((start, NativeCallTree.Read(messages, ref index, start.ChainId, rollupId)));
        }
        return groups;
    }

    /// <summary>The block hash at the next checkpoint, which must follow transaction <paramref name="transaction"/> when it is set.</summary>
    private static ValueHash256 Checkpoint(EezStatelessBlockResult terminal, ref int checkpoint, int? transaction)
    {
        if (checkpoint == terminal.Checkpoints.Length || transaction is { } index && terminal.Checkpoints[checkpoint].TransactionIndex != index)
            throw new EezSettlementException("A cross-chain effect does not end at the next checkpoint of the terminal block.");
        return terminal.Checkpoints[checkpoint++].BlockHash.ValueHash256;
    }
}
