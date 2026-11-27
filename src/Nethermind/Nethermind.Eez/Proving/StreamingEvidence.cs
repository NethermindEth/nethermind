// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.JsonRpc.Client;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;
using ExecutionWitness = Nethermind.Eez.Prove.ExecutionWitness;

namespace Nethermind.Eez.Proving;

/// <summary>The augmented execution witness a RollupX composer front serves.</summary>
internal sealed record FrontWitness(byte[][] State, byte[][] Codes, byte[][] Keys, byte[][] Headers)
{
    public const string Method = "eez_executionWitnessByBlockHash";

    public static Task<FrontWitness?> Read(IJsonRpcClient front, Hash256 hash, CancellationToken token) =>
        front.Post<FrontWitness?>(Method, hash.ToString()).WaitAsync(token);
}

/// <summary>Builds the per-block <c>prove.v2</c> evidence of a RollupX span.</summary>
internal static class StreamingEvidence
{
    /// <summary>The L1 headers each block carries, as inclusive number ranges; an empty range has <c>From &gt; To</c>.</summary>
    /// <param name="endpoint">The last L1 block the anchor's history imported.</param>
    /// <param name="through">The L1 block the terminal block's chain must reach: the posting parent or the historical anchor.</param>
    /// <remarks>
    /// Every block starts at its parent's history endpoint and runs to the last block its 0x46 import names; a block
    /// joining its predecessor drops the shared endpoint, and the terminal block bridges on to <paramref name="through"/>.
    /// </remarks>
    public static (ulong From, ulong To)[] L1Ranges(ulong endpoint, IReadOnlyList<Block> span, ulong through)
    {
        (ulong From, ulong To)[] ranges = new (ulong, ulong)[span.Count];
        ulong next = endpoint;
        for (int i = 0; i < ranges.Length; i++)
        {
            ulong imported = span[i].Transactions is [NativeHistoryTransaction history, ..] ? history.Envelope.Blocks[^1].Number : endpoint;
            if (imported < endpoint)
            {
                throw new InvalidOperationException($"Block {span[i].Number} imports L1 history back to {imported} below {endpoint}.");
            }

            endpoint = imported;
            ulong to = i == ranges.Length - 1 ? through : endpoint;
            if (to < endpoint)
            {
                throw new InvalidOperationException($"The L1 chain must reach {through}, below the imported {endpoint}.");
            }

            ranges[i] = (next, to);
            next = to + 1;
        }

        return ranges;
    }

    public static BlockWitness Block(Block block, byte[] rlp, FrontWitness witness, IEnumerable<ReadOnlyMemory<byte>> l1Headers)
    {
        ExecutionWitness wire = new();
        Add(wire.State, witness.State);
        Add(wire.Codes, witness.Codes);
        Add(wire.Keys, witness.Keys);
        Add(wire.Headers, witness.Headers);
        foreach (ReadOnlyMemory<byte> header in l1Headers)
        {
            wire.L1HeadersRlp.Add(ByteString.CopyFrom(header.Span));
        }

        return new BlockWitness
        {
            Number = (ulong)block.Number,
            Hash = ByteString.CopyFrom(block.Hash!.Bytes),
            ParentHash = ByteString.CopyFrom(block.ParentHash!.Bytes),
            Rlp = UnsafeByteOperations.UnsafeWrap(rlp),
            Witness = wire,
        };
    }

    private static void Add(Google.Protobuf.Collections.RepeatedField<ByteString> target, byte[][] items)
    {
        foreach (byte[] item in items)
        {
            target.Add(UnsafeByteOperations.UnsafeWrap(item));
        }
    }
}
