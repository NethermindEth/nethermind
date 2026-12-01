// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.JsonRpc.Client;
using Nethermind.Serialization.Rlp;
using Block = Nethermind.Core.Block;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;

namespace Nethermind.Eez.Composer;

/// <summary>A window's blocks with their witnesses, gathered before the L1 block the batch is posted in is known.</summary>
/// <param name="L1Endpoint">The last L1 block the anchor's history imported.</param>
internal sealed record PreparedWindow(BlockHeader Anchor, Block[] Blocks, byte[][] Rlp, FrontWitness[] Witnesses, ulong L1Endpoint);

/// <summary>Gathers the evidence of a RollupX window and binds it to the L1 block its batch is posted after.</summary>
internal interface IRollupXWindows
{
    /// <summary>The canonical blocks above <paramref name="anchor"/> up to <paramref name="terminal"/>, with their witnesses.</summary>
    Task<PreparedWindow> Prepare(BlockHeader anchor, ulong terminal, CancellationToken token);

    /// <summary>The proofless anchor-only batch of <paramref name="window"/>, posted in the L1 block after <paramref name="parent"/>.</summary>
    Task<ProveRequest> Bind(PreparedWindow window, EezL1Block parent, Address[] proofSystems, CancellationToken token);
}

/// <remarks>
/// Blocks and the anchor's L1 history come from the node, which executed them as a follower; witnesses come from the
/// sequencer's witness RPC, and L1 headers from the follower's L1 source. The blob proofs are the ones the fork of the
/// L1 block the batch is posted in expects.
/// </remarks>
internal sealed class RollupXWindows(IBlockTree blockTree, NativeParentHistory history, NativeL1Rpc l1, NativeL1Rules l1Rules, IJsonRpcClient witnesses,
    ulong rollupId, ulong l1ChainId, ulong l1SlotSeconds) : IRollupXWindows
{
    public async Task<PreparedWindow> Prepare(BlockHeader anchor, ulong terminal, CancellationToken token)
    {
        int count = checked((int)(terminal - anchor.Number));
        Block[] blocks = new Block[count];
        byte[][] rlp = new byte[count][];
        FrontWitness[] witnessed = new FrontWitness[count];
        Block? block = blockTree.FindBlock(terminal, BlockTreeLookupOptions.RequireCanonical);
        for (int i = count - 1; i >= 0; i--)
        {
            blocks[i] = block ?? throw new EezSequencerException($"The node does not hold canonical block {anchor.Number + (ulong)i + 1}.");
            rlp[i] = Rlp.Encode(block);
            witnessed[i] = await FrontWitness.Read(witnesses, block.Hash!, token)
                ?? throw new EezSequencerException($"The witness RPC does not serve block {block.Number} {block.Hash}.");
            block = i == 0 ? null : blockTree.FindBlock(block.ParentHash!, BlockTreeLookupOptions.None);
        }

        if (blocks[0].ParentHash != anchor.Hash)
        {
            throw new EezSequencerException($"Block {blocks[0].Number} does not build on the settled block {anchor.Hash}.");
        }

        return new PreparedWindow(anchor, blocks, rlp, witnessed, history.ReadParent(anchor).Endpoint);
    }

    public async Task<ProveRequest> Bind(PreparedWindow window, EezL1Block parent, Address[] proofSystems, CancellationToken token)
    {
        (ulong From, ulong To)[] ranges = StreamingEvidence.L1Ranges(window.L1Endpoint, window.Blocks, parent.Number);
        BlockWitness[] evidence = new BlockWitness[window.Blocks.Length];
        for (int i = 0; i < evidence.Length; i++)
        {
            List<ReadOnlyMemory<byte>> headers = [];
            for (ulong n = ranges[i].From; n <= ranges[i].To; n++) headers.Add((await l1.Read(n, token)).Encoded);
            evidence[i] = StreamingEvidence.Block(window.Blocks[i], window.Rlp[i], window.Witnesses[i], headers);
        }

        byte[][] blobs = BlobStream.Pack(RollupXAnchorBatch.Stream(rollupId, window.Blocks));
        BlockHeader anchor = window.Anchor;
        PostBatch batch = RollupXAnchorBatch.Build(rollupId, anchor.Hash!.ValueHash256, window.Blocks[^1].Hash!.ValueHash256, blobs.Length, proofSystems);
        L1PostingContext posting = new()
        {
            ChainId = l1ChainId,
            TargetTimestamp = parent.Timestamp + l1SlotSeconds,
            ParentNumber = parent.Number,
            ParentHash = ByteString.CopyFrom(parent.Hash.Bytes),
        };
        Begin begin = new()
        {
            RollupId = rollupId,
            AnchorNumber = anchor.Number,
            AnchorHash = ByteString.CopyFrom(anchor.Hash.Bytes),
            AnchorStateRoot = ByteString.CopyFrom(anchor.StateRoot!.Bytes),
        };
        ProofVersion version = l1Rules.Specs.GetSpec(new ForkActivation(parent.Number + 1, posting.TargetTimestamp)).BlobProofVersion;
        (ShardBlobNetworkWrapper sidecar, Hash256[] versionedHashes) = PostBatchPoster.Sidecar(blobs, version);
        RollupXEvidence native = new(begin, evidence, sidecar, versionedHashes, posting);
        return new ProveRequest(rollupId, anchor.Number + 1, window.Blocks[^1].Number, batch, [], native);
    }
}
