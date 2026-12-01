// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net.Http;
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
using Nethermind.Serialization.Json;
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
    /// <summary>
    /// The canonical blocks above <paramref name="anchor"/> up to <paramref name="terminal"/>, with their witnesses, as far as
    /// one session within <paramref name="limits"/> takes them.
    /// </summary>
    Task<PreparedWindow> Prepare(BlockHeader anchor, ulong terminal, SessionLimits limits, CancellationToken token);

    /// <summary>
    /// The proofless anchor-only batch of the longest prefix of <paramref name="window"/> ending on a Sync block that fits the
    /// blobs of <paramref name="target"/> and <paramref name="limits"/>, posted in <paramref name="target"/> after <paramref name="parent"/>.
    /// </summary>
    Task<ProveRequest> Bind(PreparedWindow window, EezL1Block parent, BundleTarget target, SessionLimits limits, Address[] proofSystems, CancellationToken token);
}

/// <remarks>
/// Blocks and the anchor's L1 history come from the node, which executed them as a follower; witnesses come from the
/// sequencer's witness RPC, and L1 headers from the follower's L1 source. The blob proofs are the ones the fork of the
/// L1 block the batch is posted in expects. Frame sizes are estimated from above, so a window the attesters would just
/// take may settle a Sync interval shorter.
/// </remarks>
internal sealed class RollupXWindows(IBlockTree blockTree, NativeParentHistory history, NativeL1Rpc l1, NativeL1Rules l1Rules, HttpClient witnesses,
    IJsonSerializer serializer, ulong rollupId, ulong l1ChainId, ulong syncInterval) : IRollupXWindows
{
    /// <summary>The most blobs a transaction carries in the attesters' blob codec, whatever the fork allows.</summary>
    internal const ulong MaxBlobsPerTransaction = 6;

    /// <summary>An upper bound on an encoded L1 header.</summary>
    private const ulong L1HeaderBytes = 1024;

    /// <summary>A protobuf field's tag and length prefix.</summary>
    private const ulong FieldBytes = 6;

    /// <summary>A block frame's envelope and fixed fields.</summary>
    private const ulong FrameBytes = 256;

    /// <summary>The Begin frame and Finalize's settlement fields besides the blobs.</summary>
    private const ulong SessionBytes = 16 * 1024;

    private const ulong BlobBytes = BlobStream.FieldElementsPerBlob * BlobStream.BytesPerFieldElement + FieldBytes;

    /// <summary>The hex JSON of a witness besides its payload.</summary>
    private const ulong JsonBytes = 1024 * 1024;

    public async Task<PreparedWindow> Prepare(BlockHeader anchor, ulong terminal, SessionLimits limits, CancellationToken token)
    {
        Block[] blocks = new Block[checked((int)Math.Min(terminal - anchor.Number, limits.Blocks))];
        Block? block = blockTree.FindBlock(anchor.Number + (ulong)blocks.Length, BlockTreeLookupOptions.RequireCanonical);
        for (int i = blocks.Length - 1; i >= 0; i--)
        {
            blocks[i] = block ?? throw new EezSequencerException($"The node does not hold canonical block {anchor.Number + (ulong)i + 1}.");
            block = i == 0 ? null : blockTree.FindBlock(block.ParentHash!, BlockTreeLookupOptions.None);
        }

        if (blocks.Length == 0 || blocks[0].ParentHash != anchor.Hash)
        {
            throw new EezSequencerException($"Block {anchor.Number + 1} does not build on the settled block {anchor.Hash}.");
        }

        long maxJson = (long)(Math.Min(limits.MessageBytes, (int.MaxValue - JsonBytes) / 2) * 2 + JsonBytes);
        List<byte[]> rlp = [];
        List<FrontWitness> witnessed = [];
        (ulong Bytes, ulong Items) session = (0, 0);
        foreach (Block next in blocks)
        {
            byte[] encoded = Rlp.Encode(next);
            FrontWitness witness;
            try
            {
                witness = await FrontWitness.Read(witnesses, serializer, next.Hash!, maxJson, token)
                    ?? throw new EezSequencerException($"The witness RPC does not serve block {next.Number} {next.Hash}.");
            }
            catch (HttpRequestException) when (rlp.Count > 0)
            {
                break;
            }

            (ulong bytes, ulong items) = Size(encoded, witness);
            session = (session.Bytes + bytes, session.Items + items);
            if (bytes > limits.MessageBytes || session.Bytes > limits.RequestBytes || session.Items > limits.WitnessItems) break;
            rlp.Add(encoded);
            witnessed.Add(witness);
        }

        return rlp.Count == 0
            ? throw new EezSequencerException($"The witness of block {blocks[0].Number} exceeds what the attesters take in one frame.")
            : new PreparedWindow(anchor, blocks[..rlp.Count], [.. rlp], [.. witnessed], history.ReadParent(anchor).Endpoint);
    }

    public async Task<ProveRequest> Bind(PreparedWindow window, EezL1Block parent, BundleTarget target, SessionLimits limits, Address[] proofSystems,
        CancellationToken token)
    {
        ulong blobLimit = Math.Min(l1Rules.PostingBlobLimit(target.Timestamp, parent.Number), MaxBlobsPerTransaction);
        ulong l1Headers = parent.Number >= window.L1Endpoint ? parent.Number - window.L1Endpoint + 1 : 0;
        (int count, byte[][] blobs) = Fit(window, l1Headers, blobLimit, limits, rollupId, syncInterval);
        Block[] blocks = window.Blocks[..count];
        (ulong From, ulong To)[] ranges = StreamingEvidence.L1Ranges(window.L1Endpoint, blocks, parent.Number);
        BlockWitness[] evidence = new BlockWitness[count];
        for (int i = 0; i < evidence.Length; i++)
        {
            List<ReadOnlyMemory<byte>> headers = [];
            for (ulong n = ranges[i].From; n <= ranges[i].To; n++) headers.Add((await l1.Read(n, token)).Encoded);
            evidence[i] = StreamingEvidence.Block(blocks[i], window.Rlp[i], window.Witnesses[i], headers);
        }

        BlockHeader anchor = window.Anchor;
        PostBatch batch = RollupXAnchorBatch.Build(rollupId, anchor.Hash!.ValueHash256, blocks[^1].Hash!.ValueHash256, blobs.Length, proofSystems);
        L1PostingContext posting = new()
        {
            ChainId = l1ChainId,
            TargetTimestamp = target.Timestamp,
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
        ProofVersion version = l1Rules.Specs.GetSpec(new ForkActivation(target.Block, target.Timestamp)).BlobProofVersion;
        (ShardBlobNetworkWrapper sidecar, Hash256[] versionedHashes) = PostBatchPoster.Sidecar(blobs, version);
        RollupXEvidence native = new(begin, evidence, sidecar, versionedHashes, posting);
        return new ProveRequest(rollupId, anchor.Number + 1, blocks[^1].Number, batch, [], native);
    }

    /// <returns>The blocks of the longest prefix ending on a Sync block whose batch fits, and its blobs.</returns>
    /// <param name="l1Headers">The L1 headers the window carries, up to the posting parent.</param>
    /// <remarks>Every L1 header is counted in the largest frame too, since the terminal bridges on to the parent.</remarks>
    /// <exception cref="EezSequencerException">Not even the first Sync interval fits.</exception>
    internal static (int Count, byte[][] Blobs) Fit(PreparedWindow window, ulong l1Headers, ulong blobLimit, SessionLimits limits, ulong rollupId,
        ulong syncInterval)
    {
        (ulong Bytes, ulong Items, ulong Frame) session = (SessionBytes + l1Headers * L1HeaderBytes, l1Headers, 0);
        (ulong Bytes, ulong Items, ulong Frame)[] prefixes = new (ulong, ulong, ulong)[window.Blocks.Length];
        for (int i = 0; i < prefixes.Length; i++)
        {
            (ulong bytes, ulong items) = Size(window.Rlp[i], window.Witnesses[i]);
            prefixes[i] = session = (session.Bytes + bytes, session.Items + items, Math.Max(session.Frame, bytes + l1Headers * L1HeaderBytes));
        }

        for (int n = window.Blocks.Length; n > 0; n--)
        {
            if (window.Blocks[n - 1].Number % syncInterval != 0) continue;
            (ulong bytes, ulong items, ulong frame) = prefixes[n - 1];
            if (bytes > limits.RequestBytes || items > limits.WitnessItems || frame > limits.MessageBytes) continue;
            byte[][] blobs = BlobStream.Pack(RollupXAnchorBatch.Stream(rollupId, window.Blocks[..n]));
            ulong blobBytes = (ulong)blobs.Length * BlobBytes;
            if ((ulong)blobs.Length <= blobLimit && blobBytes <= limits.MessageBytes && bytes + blobBytes <= limits.RequestBytes) return (n, blobs);
        }

        throw new EezSequencerException(
            $"No Sync block in {window.Blocks[0].Number}-{window.Blocks[^1].Number} settles within {blobLimit} blobs and the attesters' limits.");
    }

    /// <returns>An upper bound on a block's frame, besides its L1 headers, and its witness items.</returns>
    private static (ulong Bytes, ulong Items) Size(byte[] rlp, FrontWitness witness)
    {
        ulong bytes = FrameBytes + (ulong)rlp.Length + FieldBytes, items = 0;
        foreach (byte[][] list in (byte[][][])[witness.State, witness.Codes, witness.Keys, witness.Headers])
        {
            foreach (byte[] item in list) bytes += (ulong)item.Length + FieldBytes;
            items += (ulong)list.Length;
        }

        return (bytes, items);
    }
}
