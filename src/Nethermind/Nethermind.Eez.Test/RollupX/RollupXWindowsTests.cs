// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using NSubstitute;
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
        (int count, byte[][] blobs, _) = RollupXWindows.Fit(Window, (0, 0), blobLimit,
            Quorum(new SessionLimits(None, requestBytes, witnessItems, messageBytes)), RollupId, SyncInterval);

        Assert.That((count, blobs.Length <= (int)blobLimit), Is.EqualTo((expected, true)));
    }

    [TestCase(2UL, None, TestName = "Fit_OneSyncIntervalBeyondTheBlobLimit_Throws")]
    [TestCase(6UL, 150_000UL, TestName = "Fit_ABlockFrameBeyondTheMessageLimit_Throws")]
    public void Fit_NoSyncPrefixFits_Throws(ulong blobLimit, ulong messageBytes) =>
        Assert.That(() => RollupXWindows.Fit(Window, (0, 0), blobLimit, Quorum(SessionLimits.None with { MessageBytes = messageBytes }), RollupId, SyncInterval),
            Throws.TypeOf<EezSequencerException>());

    [Test]
    public void Fit_ConflictingProverLimits_SettlesWithTheTwoProversThatFit([Values] bool lastHasUnknownLimits)
    {
        ValueHash256[] keys = [Keccak.Compute("large-session"), Keccak.Compute("first"), Keccak.Compute("second")];
        SessionLimits standard = new(12, 6_000_000, 200, 1_000_000);
        SessionQuorum quorum = new(new QuorumRegistration(2, keys),
            [standard with { RequestBytes = 10_000_000, MessageBytes = 128 * 1024 }, standard, lastHasUnknownLimits ? null : standard]);

        (int count, byte[][] blobs, QuorumRegistration asked) = RollupXWindows.Fit(Window, (0, 0), 6, quorum, RollupId, SyncInterval);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.EqualTo(12));
            Assert.That(asked.VerificationKeys, Is.EqualTo(new[] { default, keys[1], keys[2] }));
            Assert.That(blobs, Is.EqualTo(BlobStream.Pack(RollupXAnchorBatch.Stream(RollupId, Window.Blocks))));
        }
    }

    private static SessionQuorum Quorum(SessionLimits limit) =>
        new(new QuorumRegistration(1, [Keccak.Compute("signer").ValueHash256]), [limit]);

    [TestCase(None, None, 0UL, 1024 * 1024 * 1024 + 1024 * 1024L, TestName = "ReplyBytes_NothingAdvertised_KeepsToTheLocalWindow")]
    [TestCase(None, 1_000UL, 0UL, 2_000 + 1024 * 1024L, TestName = "ReplyBytes_FrameLimit_BoundsTheReply")]
    [TestCase(10_000UL, None, 9_000UL, 2_000 + 1024 * 1024L, TestName = "ReplyBytes_MostOfTheWindowUsed_BoundsTheReplyToTheRest")]
    public void ReplyBytes_Limits_BoundsTheBufferedReply(ulong requestBytes, ulong messageBytes, ulong used, long expected) =>
        Assert.That(RollupXWindows.ReplyBytes(new SessionLimits(None, requestBytes, None, messageBytes), used), Is.EqualTo(expected));

    [Test]
    public async Task Prepare_ReplyExceedsRemainingItemBudget_PreservesTheCompletePrefix()
    {
        IBlockTree tree = Build.A.BlockTree().OfChainLength(13).TestObject;
        const NativeSystemTxFormat format = NativeSystemTxFormat.ContractV7;
        RollupXSchedule schedule = new(2, 6, new RollupXL1Reference(1337, 0, Keccak.Zero, 0, Keccak.Zero), 12);
        EezChainRules rules = EezChainRules.NativeRollupX(schedule, Address.FromNumber(123), format);
        IStateReader state = Substitute.For<IStateReader>();
        state.TryGetAccount(tree.Genesis, EezConstants.L1HistoryAddress, out Arg.Any<AccountStruct>()).Returns(call =>
        {
            call[2] = new AccountStruct(2, 0, default, NativeHistoryBlockExecutor.GetRuntimeHash(format));
            return true;
        });
        WitnessReplies replies = new();
        using HttpClient client = new(replies) { BaseAddress = new Uri("http://front.invalid") };
        RollupXWindows windows = new(tree, new NativeParentHistory(state, rules), null!, null!, client, RollupId, 1337, SyncInterval, LimboLogs.Instance);

        PreparedWindow window = await windows.Prepare(tree.Genesis!, 12, SessionLimits.None with { WitnessItems = 6 }, CancellationToken.None);

        Assert.That((window.Blocks.Length, replies.Count), Is.EqualTo((6, 7)));
    }

    private sealed class WitnessReplies : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string item = ++Count <= 6 ? "0x01" : "not hex";
            string body = $$$"""{"jsonrpc":"2.0","id":1,"result":{"state":["{{{item}}}"],"codes":[],"keys":[],"headers":[]}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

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
        PreparedBlock[] evidence = new PreparedBlock[blocks.Length];
        ulong bytes = 0;
        for (int i = 0; i < blocks.Length; i++)
        {
            bytes += RollupXAnchorBatch.PayloadBytes(blocks[i]);
            evidence[i] = RollupXWindows.Measure(Rlp.Encode(blocks[i]), witness, bytes);
        }

        return new PreparedWindow(Build.A.BlockHeader.WithNumber(0).TestObject, blocks, evidence, default);
    }
}
