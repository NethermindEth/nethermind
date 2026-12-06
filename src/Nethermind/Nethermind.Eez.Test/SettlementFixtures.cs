// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Text.Json;
using Google.Protobuf;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Prove;

namespace Nethermind.Eez.Test;

internal static class SettlementFixtures
{
    internal static EezSettlementContext Context(string fixture, ulong? blockTimeSeconds = null)
    {
        JsonElement oracle = StatelessFixtures.ReadJson(fixture, "oracle.json");
        return new EezSettlementContext(oracle.GetProperty("rollup_id").GetUInt64(), oracle.GetProperty("l2_chain_id").GetUInt64(),
            new Address(oracle.GetProperty("proof_system").GetString()!), new ValueHash256(oracle.GetProperty("proof_system_vkey").GetString()!),
            blockTimeSeconds ?? oracle.GetProperty("l2_block_time_seconds").GetUInt64());
    }

    internal static DaBlock[] Blocks(DaSpan span)
    {
        DaBlock[] blocks = new DaBlock[span.BlockCount];
        for (int i = 0, next = 0; i < blocks.Length; next += span.TransactionCounts[i], i++)
            blocks[i] = new DaBlock(span.Beneficiaries[i], span.ExtraData[i].ToArray(),
                span.Transactions[next..(next + span.TransactionCounts[i])].Select(static t => t.ToArray()).ToArray());
        return blocks;
    }

    internal static BlockWitness StreamBlock(ulong number, ByteString hash, ByteString parentHash, byte[] rlp, Witness witness)
    {
        BlockWitness block = new() { Number = number, Hash = hash, ParentHash = parentHash, Rlp = ByteString.CopyFrom(rlp), Witness = new ExecutionWitness() };
        block.Witness.State.Add(witness.State.Select(static item => ByteString.CopyFrom(item)));
        block.Witness.Codes.Add(witness.Codes.Select(static item => ByteString.CopyFrom(item)));
        block.Witness.Keys.Add(witness.Keys.Select(static item => ByteString.CopyFrom(item)));
        block.Witness.Headers.Add(witness.Headers.Select(static item => ByteString.CopyFrom(item)));
        return block;
    }
}
