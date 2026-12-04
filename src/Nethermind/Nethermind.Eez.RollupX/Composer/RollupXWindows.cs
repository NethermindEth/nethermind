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
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Block = Nethermind.Core.Block;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;

namespace Nethermind.Eez.Composer;

/// <summary>A window's blocks with their witnesses, gathered before the L1 block the batch is posted in is known.</summary>
/// <param name="AnchorHistory">The L1 history the anchor holds, whose endpoint the window's L1 headers start from.</param>
internal sealed record PreparedWindow(BlockHeader Anchor, Block[] Blocks, byte[][] Rlp, FrontWitness[] Witnesses, NativeHistoryState AnchorHistory);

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
/// sequencer's witness RPC, and L1 headers from the follower's checked L1 history, which already holds the ones the
/// window imports, or its L1 source. The blob proofs are the ones the fork of the L1 block the batch is posted in
/// expects. Frame sizes are estimated from above, so a window the attesters would just take may settle a Sync interval
/// shorter.
/// </remarks>
internal sealed class RollupXWindows(IBlockTree blockTree, NativeParentHistory history, NativeCanonicalHistory l1, NativeL1Rules l1Rules,
    HttpClient witnesses, IJsonSerializer serializer, ulong rollupId, ulong l1ChainId, ulong syncInterval, ILogManager logManager) : IRollupXWindows
{
    private readonly ILogger _logger = logManager.GetClassLogger<RollupXWindows>();

    /// <summary>How many L1 headers are read at once, as the follower reads them.</summary>
    private const int L1ReadConcurrency = 8;

    /// <summary>The most blobs a transaction carries in the attesters' blob codec, whatever the fork allows.</summary>
    internal const ulong MaxBlobsPerTransaction = 6;

    /// <summary>A protobuf field's tag and length prefix.</summary>
    private const ulong FieldBytes = 6;

    /// <summary>A block frame's envelope and fixed fields.</summary>
    private const ulong FrameBytes = 256;

    /// <summary>The Begin frame and Finalize's settlement fields besides the blobs.</summary>
    private const ulong SessionBytes = 16 * 1024;

    private const ulong BlobBytes = BlobStream.FieldElementsPerBlob * BlobStream.BytesPerFieldElement + FieldBytes;

    /// <summary>The most witness bytes a window holds when the attesters take more, as the reference signer takes by default.</summary>
    private const ulong MaxWindowBytes = 512 * 1024 * 1024;

    /// <summary>The hex JSON of a witness besides its payload.</summary>
    private const ulong JsonBytes = 1024 * 1024;

    public async Task<PreparedWindow> Prepare(BlockHeader anchor, ulong terminal, SessionLimits limits, CancellationToken token)
    {
        ulong top = (anchor.Number + Math.Min(terminal - anchor.Number, limits.Blocks)) / syncInterval * syncInterval;
        if (top <= anchor.Number)
        {
            throw new EezSequencerException($"No Sync block above {anchor.Number} is within the {limits.Blocks} blocks the attesters take.");
        }

        Block[] blocks = new Block[checked((int)(top - anchor.Number))];
        Block? block = blockTree.FindBlock(top, BlockTreeLookupOptions.RequireCanonical);
        for (int i = blocks.Length - 1; i >= 0; i--)
        {
            blocks[i] = block ?? throw new EezSequencerException($"The node does not hold canonical block {anchor.Number + (ulong)i + 1}.");
            block = i == 0 ? null : blockTree.FindBlock(block.ParentHash!, BlockTreeLookupOptions.None);
        }

        if (blocks.Length == 0 || blocks[0].ParentHash != anchor.Hash)
        {
            throw new EezSequencerException($"Block {anchor.Number + 1} does not build on the settled block {anchor.Hash}.");
        }

        List<byte[]> rlp = [];
        List<FrontWitness> witnessed = [];
        (ulong Bytes, ulong Items) session = (0, 0);
        foreach (Block next in blocks)
        {
            byte[] encoded = Rlp.Encode(next);
            FrontWitness witness;
            try
            {
                witness = await FrontWitness.Read(witnesses, serializer, next.Hash!, ReplyBytes(limits, session.Bytes), token)
                    ?? throw new EezSequencerException($"The witness RPC does not serve block {next.Number} {next.Hash}.");
            }
            catch (HttpRequestException e) when (rlp.Count > 0)
            {
                if (_logger.IsDebug) _logger.Debug($"The window ends at block {next.Number - 1}: the witness RPC failed on block {next.Number}: {e.Message}");
                break;
            }

            (ulong bytes, ulong items) = Size(encoded, witness);
            session = (session.Bytes + bytes, session.Items + items);
            if (bytes > limits.MessageBytes || session.Bytes > WindowBytes(limits) || session.Items > limits.WitnessItems) break;
            rlp.Add(encoded);
            witnessed.Add(witness);
        }

        return rlp.Count == 0
            ? throw new EezSequencerException($"The witness of block {blocks[0].Number} exceeds what the attesters take in one frame.")
            : new PreparedWindow(anchor, blocks[..rlp.Count], [.. rlp], [.. witnessed], history.ReadParent(anchor));
    }

    public async Task<ProveRequest> Bind(PreparedWindow window, EezL1Block parent, BundleTarget target, SessionLimits limits, Address[] proofSystems,
        CancellationToken token)
    {
        NativeHistoryState from = window.AnchorHistory;
        NativeL1HeaderChain l1History = await ReadL1(from.Endpoint, parent.Number, l1.TryRead(), l1.ReadCanonical, token);
        if (l1History.At(from.Endpoint).Hash != from.EndpointHash || l1History.Endpoint.Hash != parent.Hash.ValueHash256)
        {
            throw new EezSequencerException($"L1 no longer leads from block {from.Endpoint} the settled block's history imported to block {parent.Number} {parent.Hash}.");
        }

        ulong l1Bytes = 0;
        for (ulong n = l1History.FirstNumber; n <= parent.Number; n++) l1Bytes += (ulong)l1History.At(n).Encoded.Length;
        ulong blobLimit = Math.Min(l1Rules.PostingBlobLimit(target.Timestamp, parent.Number), MaxBlobsPerTransaction);
        (int count, byte[][] blobs) = Fit(window, ((ulong)l1History.Count, l1Bytes), blobLimit, limits, rollupId, syncInterval);
        Block[] blocks = window.Blocks[..count];
        (ulong From, ulong To)[] ranges = StreamingEvidence.L1Ranges(l1History.FirstNumber, blocks, parent.Number);
        BlockWitness[] evidence = new BlockWitness[count];
        for (int i = 0; i < evidence.Length; i++)
        {
            List<ReadOnlyMemory<byte>> headers = [];
            for (ulong n = ranges[i].From; n <= ranges[i].To; n++) headers.Add(l1History.At(n).Encoded);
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

    /// <summary>L1 blocks <paramref name="first"/> through <paramref name="last"/>, each checked to follow the one before.</summary>
    /// <param name="known">L1 history the follower has already checked, reused where it reaches.</param>
    /// <remarks>Headers outside <paramref name="known"/> are read <see cref="L1ReadConcurrency"/> at a time.</remarks>
    internal static async Task<NativeL1HeaderChain> ReadL1(ulong first, ulong last, NativeL1HeaderChain? known,
        Func<ulong, CancellationToken, Task<NativeL1Header>> read, CancellationToken token)
    {
        NativeL1HeaderChain chain = new();
        for (ulong next = first; next <= last;)
        {
            if (known is not null && next >= known.FirstNumber && next <= known.Endpoint.Number)
            {
                ulong reused = Math.Min(last, known.Endpoint.Number);
                chain.AppendRange(known, next, reused);
                next = reused + 1;
                continue;
            }

            ulong end = known is not null && next < known.FirstNumber ? Math.Min(last, known.FirstNumber - 1) : last;
            Task<NativeL1Header>[] reads = new Task<NativeL1Header>[checked((int)Math.Min(L1ReadConcurrency, end - next + 1))];
            for (int i = 0; i < reads.Length; i++) reads[i] = read(next + (ulong)i, token);
            chain.AppendChecked(await Task.WhenAll(reads));
            next += (ulong)reads.Length;
        }

        return chain;
    }

    /// <returns>The most JSON bytes a witness reply is buffered to: what one frame and the rest of the window hold.</returns>
    /// <param name="used">The witness bytes the window already holds.</param>
    internal static long ReplyBytes(SessionLimits limits, ulong used) =>
        (long)(Math.Min(limits.MessageBytes, WindowBytes(limits) - used) * 2 + JsonBytes);

    private static ulong WindowBytes(SessionLimits limits) => Math.Min(limits.RequestBytes, MaxWindowBytes);

    /// <returns>The blocks of the longest prefix ending on a Sync block whose batch fits, and its blobs.</returns>
    /// <param name="l1Headers">The L1 headers the window carries, up to the posting parent.</param>
    /// <remarks>Every L1 header is counted in the largest frame too, since the terminal bridges on to the parent.</remarks>
    /// <exception cref="EezSequencerException">Not even the first Sync interval fits.</exception>
    internal static (int Count, byte[][] Blobs) Fit(PreparedWindow window, (ulong Count, ulong Bytes) l1Headers, ulong blobLimit, SessionLimits limits,
        ulong rollupId, ulong syncInterval)
    {
        ulong l1Bytes = l1Headers.Bytes + l1Headers.Count * FieldBytes;
        (ulong Bytes, ulong Items, ulong Frame) session = (SessionBytes + l1Bytes, l1Headers.Count, 0);
        (ulong Bytes, ulong Items, ulong Frame)[] prefixes = new (ulong, ulong, ulong)[window.Blocks.Length];
        for (int i = 0; i < prefixes.Length; i++)
        {
            (ulong bytes, ulong items) = Size(window.Rlp[i], window.Witnesses[i]);
            prefixes[i] = session = (session.Bytes + bytes, session.Items + items, Math.Max(session.Frame, bytes + l1Bytes));
        }

        for (int n = window.Blocks.Length; n > 0; n--)
        {
            if (window.Blocks[n - 1].Number % syncInterval != 0) continue;
            (ulong bytes, ulong items, ulong frame) = prefixes[n - 1];
            if (bytes > limits.RequestBytes || items > limits.WitnessItems || frame > limits.MessageBytes) continue;
            // Sized as BlobStream.Pack fills them, so only the prefix that fits is packed.
            byte[] stream = RollupXAnchorBatch.Stream(rollupId, window.Blocks[..n]);
            ulong count = Math.Max(1, ((ulong)stream.Length + BlobStream.DataBytesPerBlob - 1) / BlobStream.DataBytesPerBlob);
            ulong blobBytes = count * BlobBytes;
            if (count <= blobLimit && blobBytes + SessionBytes <= limits.MessageBytes && bytes + blobBytes <= limits.RequestBytes) return (n, BlobStream.Pack(stream));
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
