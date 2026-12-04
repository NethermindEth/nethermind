// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Nethermind.Eez.Attester;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;
using Block = Nethermind.Core.Block;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXComposerTests
{
    private const ulong RollupId = 1;
    private static readonly RollupTiming Timing = new(12_000, 2_000, 100, 1_000);
    private static readonly ValueHash256 VerificationKey = Keccak.Compute("key").ValueHash256;
    private static readonly Address ProofSystem = new("0x0000000000000000000000000000000000000001");
    private static readonly Address Registry = new("0x0000000000000000000000000000000000000002");

    private IBlockTree _chain = null!;
    private FollowerHeads _heads = null!;
    private IRollupXWindows _windows = null!;
    private IPostBatchPoster _poster = null!;
    private IEezL1Api _l1 = null!;
    private IAttester _attester = null!;
    private ManualTimestamper _clock = null!;

    [SetUp]
    public async Task SetUp()
    {
        _chain = Build.A.BlockTree().OfChainLength(13).TestObject;
        _heads = new FollowerHeads(new ChainEngine(_chain), _chain, _chain.Genesis!);
        await _heads.SetHead(_chain.FindHeader(12, BlockTreeLookupOptions.None)!);
        _clock = new ManualTimestamper(DateTime.UnixEpoch.AddSeconds(10_000));
        _l1 = Substitute.For<IEezL1Api>();
        _l1.GetLatestBlock(Arg.Any<CancellationToken>()).Returns((EezL1Block?)L1Block(10), L1Block(11));
        _windows = Substitute.For<IRollupXWindows>();
        _windows.Prepare(Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<SessionLimits>(), Arg.Any<CancellationToken>()).Returns(call =>
            Window(call.ArgAt<BlockHeader>(0), call.ArgAt<ulong>(1)));
        _windows.Bind(Arg.Any<PreparedWindow>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<SessionQuorum>(), Arg.Any<Address[]>(), Arg.Any<CancellationToken>())
            .Returns(call => (Request(call.ArgAt<PreparedWindow>(0), call.ArgAt<EezL1Block>(1), call.ArgAt<BundleTarget>(2), call.ArgAt<Address[]>(4)),
                call.ArgAt<SessionQuorum>(3).For(SessionLimits.None)));
        RegistryHolds(_chain.Genesis!.Hash!);
        _poster = Substitute.For<IPostBatchPoster>();
        _poster.Sign(Arg.Any<byte[]>(), Arg.Any<ShardBlobNetworkWrapper?>(), Arg.Any<CancellationToken>()).Returns(new SignedPostBatch([0x03], Keccak.Compute("batch"), 0, default, default));
        _poster.Submit(Arg.Any<SignedPostBatch>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<BundleTarget>(1).Block);
        _poster.Observe(Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>())
            .Returns(call => new PostResult(PostOutcome.Settled, call.ArgAt<ulong>(1)));
    }

    [TestCase(0UL, 149UL, null, TestName = "Terminal_BelowTheSettleThreshold_IsNotDue")]
    [TestCase(0UL, 155UL, 150UL, TestName = "Terminal_Due_EndsOnTheLatestSyncBlock")]
    [TestCase(0UL, 400UL, 300UL, TestName = "Terminal_LongBacklog_IsCappedAtMaxBlocks")]
    [TestCase(150UL, 301UL, 300UL, TestName = "Terminal_AboveASettledBlock_CountsFromIt")]
    public void Terminal_SafeAndHead_SettlesWhenDue(ulong safe, ulong head, ulong? expected) =>
        Assert.That(Composer(settleBlocks: 150).Terminal(Build.A.BlockHeader.WithNumber(safe).TestObject, Build.A.BlockHeader.WithNumber(head).TestObject),
            Is.EqualTo(expected));

    [Test]
    public async Task Advance_Due_PostsTheAttestedBlobBatchInTheSlotAfterTheNextL1Block()
    {
        RollupXComposer composer = Composer(settleBlocks: 6);

        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        await composer.Settling;

        BundleTarget target = new(12, L1Block(11).Timestamp + 12);
        using (Assert.EnterMultipleScope())
        {
            await _windows.Received(1).Prepare(_chain.Genesis!, 12, SessionLimits.None, Arg.Any<CancellationToken>());
            await _windows.Received(1).Bind(Arg.Any<PreparedWindow>(), Arg.Is<EezL1Block>(static b => b.Number == 11), target, Arg.Any<SessionQuorum>(), Arg.Any<Address[]>(),
                Arg.Any<CancellationToken>());
            await _poster.Received(1).Sign(Arg.Any<byte[]>(), Arg.Is<ShardBlobNetworkWrapper?>(static s => s != null && s.Blobs.Length == 1), Arg.Any<CancellationToken>());
            await _poster.Received(1).Submit(Arg.Any<SignedPostBatch>(), target, Arg.Any<CancellationToken>());
            await _poster.Received(1).Observe(Arg.Any<Hash256>(), 12, target, _chain.FindHeader(12, BlockTreeLookupOptions.None)!.Hash!.ValueHash256, Arg.Any<CancellationToken>());
        }
    }

    [Test]
    public async Task Advance_L1SettlesPastTheAnchorWhileProving_DropsTheBatch()
    {
        _poster.Sign(Arg.Any<byte[]>(), Arg.Any<ShardBlobNetworkWrapper?>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await _heads.AdvanceSafe(_chain.FindHeader(6, BlockTreeLookupOptions.None)!);
            return new SignedPostBatch([0x03], Keccak.Compute("batch"), 0, default, default);
        });
        RollupXComposer composer = Composer(settleBlocks: 6);

        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        await composer.Settling;

        await _poster.Received(1).Sign(Arg.Any<byte[]>(), Arg.Any<ShardBlobNetworkWrapper?>(), Arg.Any<CancellationToken>());
        await _poster.DidNotReceive().Submit(Arg.Any<SignedPostBatch>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Advance_ReorgReplacesTheTerminalWhileProving_DropsTheBatch()
    {
        Block replaced = Build.A.Block.WithNumber(12).WithParent(_chain.FindBlock(11, BlockTreeLookupOptions.None)!).WithExtraData([0x01]).TestObject;
        _windows.Prepare(Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<SessionLimits>(), Arg.Any<CancellationToken>()).Returns(call =>
            Window(call.ArgAt<BlockHeader>(0), 11) with { Blocks = [.. Window(call.ArgAt<BlockHeader>(0), 11).Blocks, replaced] });
        RollupXComposer composer = Composer(settleBlocks: 6);

        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        await composer.Settling;

        await _poster.Received(1).Sign(Arg.Any<byte[]>(), Arg.Any<ShardBlobNetworkWrapper?>(), Arg.Any<CancellationToken>());
        await _poster.DidNotReceive().Submit(Arg.Any<SignedPostBatch>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Advance_ParentSettledPastTheAnchorBeforeTheFollowerSawIt_ProvesNothing()
    {
        RegistryHolds(_chain.FindHeader(6, BlockTreeLookupOptions.None)!.Hash!);
        RollupXComposer composer = Composer(settleBlocks: 6);

        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        await composer.Settling;

        using (Assert.EnterMultipleScope())
        {
            await _l1.Received(1).Call(Registry, Arg.Any<byte[]>(), L1Block(11).Hash, Arg.Any<CancellationToken>());
            await _attester.DidNotReceive().Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>());
            await _poster.DidNotReceive().Sign(Arg.Any<byte[]>(), Arg.Any<ShardBlobNetworkWrapper?>(), Arg.Any<CancellationToken>());
        }
    }

    [Test]
    public async Task Advance_WhileABatchIsSettling_StartsNoOther()
    {
        TaskCompletionSource<PreparedWindow> preparing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _windows.Prepare(Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<SessionLimits>(), Arg.Any<CancellationToken>()).Returns(preparing.Task);
        RollupXComposer composer = Composer(settleBlocks: 6);

        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        await composer.Advance(_heads, L1Block(10), CancellationToken.None);

        await _windows.Received(1).Prepare(Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<SessionLimits>(), Arg.Any<CancellationToken>());
        preparing.SetCanceled();
        await composer.Settling;
    }

    [Test]
    public async Task Advance_FollowerSettlesPastTheAnchorWhileProving_EndsTheAttempt()
    {
        TaskCompletionSource<CancellationToken> preparing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _windows.Prepare(Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<SessionLimits>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            CancellationToken token = call.ArgAt<CancellationToken>(3);
            preparing.SetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return null!;
        });
        RollupXComposer composer = Composer(settleBlocks: 6);
        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        CancellationToken prepared = await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await _heads.AdvanceSafe(_chain.FindHeader(6, BlockTreeLookupOptions.None)!);
        await composer.Advance(_heads, L1Block(12), CancellationToken.None);
        await composer.Settling.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(prepared.IsCancellationRequested, Is.True, "a window L1 settled past is not worth proving");
    }

    [Test]
    public async Task Advance_FollowerSettlesPastTheAnchorWhileTheBatchIsObserved_WaitsForItsReceipt()
    {
        TaskCompletionSource<PostResult> outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<CancellationToken> observing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _poster.Observe(Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            observing.SetResult(call.ArgAt<CancellationToken>(4));
            return outcome.Task;
        });
        RollupXComposer composer = Composer(settleBlocks: 6);
        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        CancellationToken observed = await observing.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await _heads.AdvanceSafe(_chain.FindHeader(12, BlockTreeLookupOptions.None)!);
        await composer.Advance(_heads, L1Block(12), CancellationToken.None);
        bool cancelled = observed.IsCancellationRequested;
        outcome.SetResult(new PostResult(PostOutcome.Settled, 12));
        await composer.Settling.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(cancelled, Is.False, "only the batch's own receipt tells whether it or another composer's settled the window");
    }

    [Test]
    public async Task Advance_NoOutcomeWithinTheObservedSlots_GivesTheAttemptUp()
    {
        TaskCompletionSource<CancellationToken> observing = ObserveUntilCancelled();
        _poster.Submit(Arg.Any<SignedPostBatch>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _clock.Add(TimeSpan.FromMinutes(1));
            return call.ArgAt<BundleTarget>(1).Block;
        });
        RollupXComposer composer = Composer(settleBlocks: 6);

        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        await composer.Settling.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That((await observing.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsCancellationRequested, Is.True, "the batch is watched only for a few slots past its own");
    }

    [Test]
    public async Task Advance_BuilderDoesNotAnswerBeforeTheSlot_ObservesTheBatchOnL1()
    {
        _poster.Submit(Arg.Any<SignedPostBatch>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.ArgAt<CancellationToken>(2));
            return 0UL;
        });
        RollupXComposer composer = Composer(settleBlocks: 6);

        await composer.Advance(_heads, L1Block(10), CancellationToken.None);
        await composer.Settling.WaitAsync(TimeSpan.FromSeconds(10));

        await _poster.Received(1).Observe(Arg.Any<Hash256>(), 12, Arg.Any<BundleTarget>(), Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>());
    }

    /// <returns>The token the batch is then observed with, until it is cancelled.</returns>
    private TaskCompletionSource<CancellationToken> ObserveUntilCancelled()
    {
        TaskCompletionSource<CancellationToken> observing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _poster.Observe(Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            CancellationToken token = call.ArgAt<CancellationToken>(4);
            observing.SetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return default;
        });
        return observing;
    }

    private RollupXComposer Composer(ulong settleBlocks)
    {
        IAttester attester = _attester = Substitute.For<IAttester>();
        attester.ProofSystem.Returns(ProofSystem);
        attester.Signer.Returns(TestItem.PrivateKeyA.Address);
        attester.Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            new EezAttestationSigner(TestItem.PrivateKeyA).Sign(call.ArgAt<ProveRequest>(0).PublicInputsHash(VerificationKey)));
        IQuorumRegistrationReader registrations = Substitute.For<IQuorumRegistrationReader>();
        registrations.Read(Arg.Any<IReadOnlyList<IAttester>>(), Arg.Any<CancellationToken>()).Returns(new QuorumRegistration(1, [VerificationKey]));
        AttestationQuorum quorum = new([attester], new ProveRetry(Timing, _clock), TimeSpan.Zero, LimboLogs.Instance);
        return new RollupXComposer(_chain, _windows, quorum, registrations, _poster, _l1, Registry, Timing, new ComposerPolicy(settleBlocks, 300, 6, TimeSpan.FromMilliseconds(10)),
            _clock, LimboLogs.Instance);
    }

    /// <summary>L1 block 11 is 10 s before the clock, so the batch posted after it is due a second after its slack starts.</summary>
    private EezL1Block L1Block(ulong number) => new()
    {
        Number = number,
        Hash = Keccak.Compute($"l1 {number}"),
        Timestamp = (ulong)new DateTimeOffset(_clock.UtcNow).ToUnixTimeSeconds() - 21 + number,
    };

    private PreparedWindow Window(BlockHeader anchor, ulong terminal) =>
        new(anchor, [.. Enumerable.Range((int)anchor.Number + 1, (int)(terminal - anchor.Number)).Select(n => _chain.FindBlock((ulong)n, BlockTreeLookupOptions.None)!)], [], default);

    /// <summary>Has the registry hold <paramref name="root"/> as the rollup's root on L1 block 11, the parent of the next batch.</summary>
    private void RegistryHolds(Hash256 root) =>
        _l1.Call(Registry, Arg.Is<byte[]>(static data => Bytes.AreEqual(data, QuorumRegistrationReader.RollupsCall(RollupId))), L1Block(11).Hash,
            Arg.Any<CancellationToken>()).Returns([.. new byte[32], .. root.Bytes, .. new byte[32]]);

    private static ProveRequest Request(PreparedWindow window, EezL1Block parent, BundleTarget target, Address[] proofSystems)
    {
        PostBatch batch = RollupXAnchorBatch.Build(RollupId, window.Anchor.Hash!.ValueHash256, window.Blocks[^1].Hash!.ValueHash256, 1, proofSystems);
        L1PostingContext posting = new() { TargetTimestamp = target.Timestamp, ParentNumber = parent.Number, ParentHash = ByteString.CopyFrom(parent.Hash.Bytes) };
        return new ProveRequest(RollupId, window.Anchor.Number + 1, window.Blocks[^1].Number, batch, [],
            new RollupXEvidence(new Begin(), [], new ShardBlobNetworkWrapper([new byte[1]], [], [], ProofVersion.V1), [Keccak.Compute("blob")], posting));
    }
}
