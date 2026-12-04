// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXWindowsTests
{
    private const ulong RollupId = 1;
    private const ulong SyncInterval = 6;
    private const ulong None = ulong.MaxValue;

    /// <summary>Twelve blocks of a 60 KB transaction each, with a 100 KB witness of ten items: 3 blobs per Sync interval.</summary>
    private static readonly PreparedWindow Window = BuildWindow();

    [TestCase(6UL, None, None, None, 12, TestName = "Fit_WithinEveryLimit_TakesTheWholeWindow")]
    [TestCase(5UL, None, None, None, 6, TestName = "Fit_BlobsBeyondTheL1Limit_EndsOnAnEarlierSyncBlock")]
    [TestCase(6UL, 2_000_000UL, None, None, 6, TestName = "Fit_BytesBeyondTheSessionLimit_EndsOnAnEarlierSyncBlock")]
    [TestCase(6UL, None, 100UL, None, 6, TestName = "Fit_WitnessItemsBeyondTheSessionLimit_EndsOnAnEarlierSyncBlock")]
    [TestCase(6UL, None, None, 6 * (BlobStream.BytesPerBlob + 6UL), 6, TestName = "Fit_FinalizeBeyondTheMessageLimit_EndsOnAnEarlierSyncBlock")]
    public void Fit_Limits_TakesTheLongestSyncPrefixThatFits(ulong blobLimit, ulong requestBytes, ulong witnessItems, ulong messageBytes, int expected)
    {
        (int count, byte[][] blobs) = RollupXWindows.Fit(Window, (0, 0), blobLimit, new SessionLimits(None, requestBytes, witnessItems, messageBytes), RollupId, SyncInterval);

        Assert.That((count, blobs.Length <= (int)blobLimit), Is.EqualTo((expected, true)));
    }

    [TestCase(2UL, None, TestName = "Fit_OneSyncIntervalBeyondTheBlobLimit_Throws")]
    [TestCase(6UL, 150_000UL, TestName = "Fit_ABlockFrameBeyondTheMessageLimit_Throws")]
    public void Fit_NoSyncPrefixFits_Throws(ulong blobLimit, ulong messageBytes) =>
        Assert.That(() => RollupXWindows.Fit(Window, (0, 0), blobLimit, SessionLimits.None with { MessageBytes = messageBytes }, RollupId, SyncInterval),
            Throws.TypeOf<EezSequencerException>());

    [TestCase(None, None, 0UL, 1024 * 1024 * 1024 + 1024 * 1024L, TestName = "ReplyBytes_NothingAdvertised_KeepsToTheLocalWindow")]
    [TestCase(None, 1_000UL, 0UL, 2_000 + 1024 * 1024L, TestName = "ReplyBytes_FrameLimit_BoundsTheReply")]
    [TestCase(10_000UL, None, 9_000UL, 2_000 + 1024 * 1024L, TestName = "ReplyBytes_MostOfTheWindowUsed_BoundsTheReplyToTheRest")]
    public void ReplyBytes_Limits_BoundsTheBufferedReply(ulong requestBytes, ulong messageBytes, ulong used, long expected) =>
        Assert.That(RollupXWindows.ReplyBytes(new SessionLimits(None, requestBytes, None, messageBytes), used), Is.EqualTo(expected));

    [Test]
    public async Task ReadL1_FollowerHoldsTheMiddle_ReusesItAndReadsOnlyTheRest()
    {
        NativeL1Header[] l1 = L1Chain(20);
        NativeL1HeaderChain known = new();
        known.AppendChecked(l1[5..15]);
        ConcurrentBag<ulong> read = [];

        NativeL1HeaderChain chain = await RollupXWindows.ReadL1(0, 19, known, (n, _) =>
        {
            read.Add(n);
            return Task.FromResult(l1[n]);
        }, CancellationToken.None);

        Assert.That((chain.FirstNumber, chain.Endpoint.Hash, read.Order()), Is.EqualTo((0UL, l1[19].Hash, (ulong[])[0, 1, 2, 3, 4, 15, 16, 17, 18, 19])));
    }

    [Test]
    public void ReadL1_HeaderOffTheChain_Throws()
    {
        NativeL1Header[] l1 = L1Chain(12), other = L1Chain(12, timestampOffset: 1);

        Assert.That(() => RollupXWindows.ReadL1(0, 11, null, (n, _) => Task.FromResult(n == 9 ? other[n] : l1[n]), CancellationToken.None),
            Throws.TypeOf<EezSettlementException>());
    }

    /// <summary>Consecutive pre-London L1 headers 0 through <paramref name="count"/> - 1, each naming the one before as its parent.</summary>
    private static NativeL1Header[] L1Chain(int count, ulong timestampOffset = 0)
    {
        NativeL1Header[] headers = new NativeL1Header[count];
        Hash256 parent = Keccak.Zero;
        for (int i = 0; i < count; i++)
        {
            byte[] raw = RlpTestHelper.EncodeSequence(Rlp.Encode(parent.Bytes), Rlp.Encode(Keccak.OfAnEmptySequenceRlp.Bytes), Rlp.Encode(new byte[20]),
                Rlp.Encode(Keccak.EmptyTreeHash.Bytes), Rlp.Encode(Keccak.EmptyTreeHash.Bytes), Rlp.Encode(Keccak.EmptyTreeHash.Bytes), Rlp.Encode(new byte[256]),
                Rlp.Encode(0UL), Rlp.Encode((ulong)i), Rlp.Encode(30_000_000UL), Rlp.Encode(0UL), Rlp.Encode(100 + timestampOffset + (ulong)i),
                Rlp.Encode(Array.Empty<byte>()), Rlp.Encode(Keccak.Zero.Bytes), Rlp.Encode(new byte[8]));
            headers[i] = NativeL1Header.Decode(raw, new NativeL1HeaderRules(null, null, null, null, null));
            parent = new Hash256(headers[i].Hash);
        }

        return headers;
    }

    private static PreparedWindow BuildWindow()
    {
        Random random = new(1);
        Block[] blocks = new Block[12];
        for (int i = 0; i < blocks.Length; i++)
        {
            byte[] data = new byte[60_000];
            random.NextBytes(data);
            blocks[i] = Build.A.Block.WithNumber(i + 1).WithTransactions(Build.A.Transaction.WithData(data).WithNonce((ulong)i).SignedAndResolved().TestObject)
                .TestObject;
        }

        FrontWitness witness = new([.. Enumerable.Repeat(new byte[10_000], 10)], [], [], []);
        return new PreparedWindow(Build.A.BlockHeader.WithNumber(0).TestObject, blocks, [.. blocks.Select(static b => Rlp.Encode(b))],
            [.. blocks.Select(_ => witness)], default);
    }
}
