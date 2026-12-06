// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Composer;
using Nethermind.Eez.CrossChain;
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

public class RollupXSlotSettlementTests
{
    private const ulong RollupId = 1;
    private const ulong SyncInterval = 5;
    private static readonly RollupTiming Timing = new(12_000, 2_000, 100, 1_000);
    private static readonly ValueHash256 VerificationKey = Keccak.Compute("key").ValueHash256;
    private static readonly Address ProofSystem = new("0x0000000000000000000000000000000000000001");
    private static readonly BundleTarget Target = new(11, (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3_600);
    private static readonly EezL1Block L1Parent = new() { Number = 10, Hash = Keccak.Compute("l1 10"), Timestamp = 1 };
    private static readonly Block[] Chain = Blocks(12);

    private IRollupXWindows _windows = null!;
    private IPostBatchPoster _poster = null!;
    private IRollupXCrossChain _crossChain = null!;

    [SetUp]
    public void SetUp()
    {
        _windows = Substitute.For<IRollupXWindows>();
        _windows.Prepare(Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<SessionLimits>(), Arg.Any<CancellationToken>())
            .Returns(static call => Window(call.ArgAt<BlockHeader>(0), call.ArgAt<ulong>(1)));
        _windows.Bind(Arg.Any<PreparedWindow>(), Arg.Any<EezL1Block>(), Arg.Any<BundleTarget>(), Arg.Any<SessionQuorum>(), Arg.Any<Address[]>(),
                Arg.Any<CancellationToken>(), Arg.Any<CrossChainContent?>())
            .Returns(static call => (Request(call.ArgAt<PreparedWindow>(0)), call.ArgAt<SessionQuorum>(3).For(SessionLimits.None)));
        _poster = Substitute.For<IPostBatchPoster>();
        _poster.Sign(Arg.Any<byte[]>(), Arg.Any<ShardBlobNetworkWrapper?>(), Arg.Any<CancellationToken>()).Returns(new SignedPostBatch([0x03], Keccak.Compute("batch"), 0, default, default));
        _poster.Submit(Arg.Any<SignedPostBatch>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<byte[]>?>()).Returns(11UL);
        _poster.Observe(Arg.Any<Hash256>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>())
            .Returns(new PostResult(PostOutcome.Settled, 11));
        _crossChain = Substitute.For<IRollupXCrossChain>();
    }

    [Test]
    public async Task Settle_WithoutAnAttempt_EndsOnTheSyncGrid()
    {
        await Settlement().Settle(Chain[0].Header, Chain[12].Header, L1Parent, Target, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            await _windows.Received(1).Prepare(Chain[0].Header, 10, Arg.Any<SessionLimits>(), Arg.Any<CancellationToken>());
            await _windows.Received(1).Bind(Arg.Any<PreparedWindow>(), L1Parent, Target, Arg.Any<SessionQuorum>(), Arg.Any<Address[]>(), Arg.Any<CancellationToken>(), null);
            await _poster.Received(1).Submit(Arg.Any<SignedPostBatch>(), Target, Arg.Any<CancellationToken>(), null);
        }
    }

    [Test]
    public async Task Settle_OpenAttempt_EndsOnItsSyncBlockAndForwardsItsContent()
    {
        CrossChainAttempt attempt = Attempt(Chain[5].Header);
        _crossChain.Open(0, 12).Returns(attempt);

        await Settlement().Settle(Chain[0].Header, Chain[12].Header, L1Parent, Target, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            await _windows.Received(1).Prepare(Chain[0].Header, 5, Arg.Any<SessionLimits>(), Arg.Any<CancellationToken>());
            await _windows.Received(1).Bind(Arg.Any<PreparedWindow>(), L1Parent, Target, Arg.Any<SessionQuorum>(), Arg.Any<Address[]>(), Arg.Any<CancellationToken>(),
                Arg.Is<CrossChainContent?>(c => c != null && c.L1Parent == attempt.L1Parent && c.Messages == attempt.Content.Messages));
            await _poster.Received(1).Submit(Arg.Any<SignedPostBatch>(), Target, Arg.Any<CancellationToken>(), attempt.Content.Inbound);
        }
    }

    [Test]
    public async Task Settle_AttemptBeyondTheWindowCap_Throws()
    {
        _crossChain.Open(0, 12).Returns(Attempt(Chain[12].Header));

        EezSequencerException? refused = await Assert.ThrowsAsync<EezSequencerException>(() =>
            Settlement(maxBlocks: 10).Settle(Chain[0].Header, Chain[12].Header, L1Parent, Target, CancellationToken.None));

        Assert.That(refused!.Message, Is.EqualTo("Sync block 12 with cross-chain groups is more than 10 blocks above the cursor 0."));
    }

    [Test]
    public async Task Settle_WindowThatMissesTheAttemptsSyncBlock_PostsNothing()
    {
        _crossChain.Open(0, 12).Returns(Attempt(Build.A.BlockHeader.WithNumber(5).WithExtraData([0x01]).TestObject));

        await Assert.ThrowsAsync<EezSequencerException>(() => Settlement().Settle(Chain[0].Header, Chain[12].Header, L1Parent, Target, CancellationToken.None));

        await _poster.DidNotReceiveWithAnyArgs().Sign(null!, null, default);
    }

    private RollupXSlotSettlement Settlement(ulong maxBlocks = 300)
    {
        IAttester attester = Substitute.For<IAttester>();
        attester.ProofSystem.Returns(ProofSystem);
        attester.Signer.Returns(TestItem.PrivateKeyA.Address);
        attester.Prove(Arg.Any<ProveRequest>(), Arg.Any<CancellationToken>()).Returns(static call =>
            new EezAttestationSigner(TestItem.PrivateKeyA).Sign(call.ArgAt<ProveRequest>(0).PublicInputsHash(VerificationKey)));
        IQuorumRegistrationReader registrations = Substitute.For<IQuorumRegistrationReader>();
        registrations.Read(Arg.Any<IReadOnlyList<IAttester>>(), Arg.Any<CancellationToken>()).Returns(new QuorumRegistration(1, [VerificationKey]));
        AttestationQuorum quorum = new([attester], new ProveRetry(Timing, Timestamper.Default), TimeSpan.Zero, LimboLogs.Instance);
        SequencerSettlement settlement = new(new OptimisticLedger(), quorum, _poster, Substitute.For<IWitnessRecorder>(), LimboLogs.Instance);
        return new RollupXSlotSettlement(_windows, quorum, registrations, settlement, SyncInterval, maxBlocks, LimboLogs.Instance, _crossChain);
    }

    private static CrossChainAttempt Attempt(BlockHeader sync) =>
        new(new ComposedSync([[0x45]], [new StreamMessage.Finish()], [], [[0x02, 0x03]]), sync, Chain[sync.Number - 1].Header, Keccak.Compute("l1 parent"));

    private static Block[] Blocks(int last)
    {
        Block[] blocks = new Block[last + 1];
        blocks[0] = Build.A.Block.WithNumber(0).TestObject;
        for (int i = 1; i <= last; i++) blocks[i] = Build.A.Block.WithNumber(i).WithParent(blocks[i - 1]).TestObject;
        return blocks;
    }

    private static PreparedWindow Window(BlockHeader anchor, ulong terminal) =>
        new(anchor, [.. Chain.Skip((int)anchor.Number + 1).Take((int)(terminal - anchor.Number))], [], default);

    private static ProveRequest Request(PreparedWindow window)
    {
        PostBatch batch = RollupXAnchorBatch.Build(RollupId, window.Anchor.Hash!.ValueHash256, window.Blocks[^1].Hash!.ValueHash256, 1, [ProofSystem]);
        L1PostingContext posting = new() { TargetTimestamp = Target.Timestamp, ParentNumber = L1Parent.Number, ParentHash = ByteString.CopyFrom(L1Parent.Hash.Bytes) };
        return new ProveRequest(RollupId, window.Anchor.Number + 1, window.Blocks[^1].Number, batch, new Begin(), [], RollupXPublicInputs.Instance,
            new BlobSettlement(new ShardBlobNetworkWrapper([new byte[1]], [], [], ProofVersion.V1), [Keccak.Compute("blob")], posting));
    }
}
