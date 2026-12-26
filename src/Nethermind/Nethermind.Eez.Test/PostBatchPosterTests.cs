// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using CkzgLib;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Sequencer;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class PostBatchPosterTests
{
    private const ulong ChainId = 7331;
    private const ulong RollupId = 2;
    private static readonly Address Registry = new("0x5fbdb2315678afecb367f032d93f642f64180aa3");
    private static readonly PrivateKey PosterKey = TestItem.PrivateKeyA;
    private static readonly UInt256 Tip = 10_000_000_000;
    private static readonly Hash256 PostBatch = Keccak.Compute("postBatch");
    private static readonly ValueHash256 SyncBlock = Keccak.Compute("sync block").ValueHash256;

    private IL1PostingApi _posting = null!;
    private IEezL1Api _l1 = null!;

    [SetUp]
    public void SetUp()
    {
        _posting = Substitute.For<IL1PostingApi>();
        _l1 = Substitute.For<IEezL1Api>();
        _l1.GetLatestBlock(Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 100, BaseFeePerGas = 7 });
        _posting.GetNonce(PosterKey.Address, Arg.Any<CancellationToken>()).Returns(42UL);
    }

    [Test]
    public async Task Sign_Calldata_IsAPosterSignedCallToTheRegistry()
    {
        SignedPostBatch signed = await Poster().Sign([0xca, 0xfe], null, CancellationToken.None);
        Transaction decoded = TxDecoder.Instance.Decode(signed.Raw, RlpBehaviors.SkipTypedWrapping)!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((decoded.Nonce, decoded.To, decoded.GasLimit, decoded.ChainId), Is.EqualTo((42UL, (Address?)Registry, 16_777_216UL, (ulong?)ChainId)),
        "the poster's confirmed nonce, the registry, the whole postBatch gas budget, the L1 chain");
        Assert.That((decoded.MaxPriorityFeePerGas, decoded.MaxFeePerGas), Is.EqualTo((Tip, 2 * (UInt256)7 + Tip)), "a fee cap of twice the base fee plus the tip");
        Assert.That(new EthereumEcdsa(ChainId).RecoverAddress(decoded), Is.EqualTo(PosterKey.Address), "signed by the poster");
        Assert.That(signed.Hash, Is.EqualTo(Keccak.Compute(signed.Raw)), "the hash L1 will report the transaction under");
    }

    [TestCase(ProofVersion.V0, Ckzg.BytesPerProof, TestName = "Sign_Blobs_IsABlobTransactionWithABlobProof")]
    [TestCase(ProofVersion.V1, Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof, TestName = "Sign_Blobs_IsABlobTransactionWithCellProofs")]
    public async Task Sign_Blobs_IsABlobTransaction(ProofVersion version, int proofBytes)
    {
        await KzgPolynomialCommitments.InitializeAsync();
        _posting.GetBlobBaseFee(Arg.Any<CancellationToken>()).Returns((UInt256?)3);
        byte[] blob = new byte[Ckzg.BytesPerBlob];
        blob[1] = 0xee;
        (ShardBlobNetworkWrapper built, Hash256[] versionedHashes) = PostBatchPoster.Sidecar([blob], version);
        SignedPostBatch signed = await Poster().Sign([0xca, 0xfe], built, CancellationToken.None);
        MempoolTransaction mempool = MempoolTxDecoder.Instance.Decode(signed.Raw, RlpBehaviors.SkipTypedWrapping)!;
        Transaction decoded = mempool.Transaction;
        ShardBlobNetworkWrapper sidecar = mempool.NetworkWrapper!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((decoded.Type, decoded.MaxFeePerBlobGas), Is.EqualTo((TxType.Blob, (UInt256?)6)), "a blob transaction paying twice the blob base fee");
        Assert.That(decoded.BlobVersionedHashes!.Select(static hash => new Hash256(hash!)), Is.EqualTo(versionedHashes), "the hashes the public inputs bind");
        Assert.That(IBlobProofsManager.For(version).ValidateProofs(sidecar), Is.True, "proofs a node of that fork accepts");
        Assert.That((sidecar.Version, sidecar.Proofs.Length), Is.EqualTo((version, proofBytes)), "the proof format of the target fork");
        Assert.That(signed.Hash, Is.EqualTo(Keccak.Compute(TxDecoder.Instance.Encode(decoded, RlpBehaviors.SkipTypedWrapping))),
            "the hash of the transaction without its sidecar");
        Assert.That(new EthereumEcdsa(ChainId).RecoverAddress(decoded), Is.EqualTo(PosterKey.Address), "signed by the poster");
    }

    [TestCase(false, 0, false, true, TestName = "Sign_AgainAfterAMempoolBroadcast_PaysEnoughToReplaceIt")]
    [TestCase(true, -32601, false, true, TestName = "Sign_AgainAfterTheFirstFallbackToTheMempool_PaysEnoughToReplaceIt")]
    [TestCase(true, 0, false, false, TestName = "Sign_AgainAfterAMissedBundle_PaysTheUsualFees")]
    [TestCase(true, -32000, false, false, TestName = "Sign_AgainAfterTheBuilderRefusedTheBundle_PaysTheUsualFees")]
    [TestCase(false, 0, true, false, TestName = "Sign_AgainAfterABundleNothingTook_PaysTheUsualFees")]
    public async Task Sign_AgainAtTheSameNonce_ReplacesOnlyWhatMayBePending(bool hasBuilder, int bundleError, bool bundlesOnly, bool replaces)
    {
        bool refused = bundlesOnly || bundleError == -32000;
        Bundles(bundleError == 0 ? new RpcAnswer<object>("0x1", null, null) : new RpcAnswer<object>(null, bundleError, "bundle rejected"));
        MempoolAccepts();
        PostBatchPoster poster = Poster(bundlesOnly, hasBuilder);
        SignedPostBatch submitted = await poster.Sign([0x01], null, CancellationToken.None);
        Assert.That(() => poster.Submit(submitted, new BundleTarget(11, 1_000), CancellationToken.None), refused ? Throws.TypeOf<PostException>() : Throws.Nothing);
        Transaction first = Decode(submitted);
        Transaction second = Decode(await poster.Sign([0x02], null, CancellationToken.None));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(second.Nonce, Is.EqualTo(first.Nonce), "precondition: the first batch never landed");
        Assert.That((second.MaxPriorityFeePerGas > first.MaxPriorityFeePerGas * 110 / 100, second.MaxFeePerGas > first.MaxFeePerGas * 110 / 100), Is.EqualTo((replaces, replaces)),
            "only a batch in the mempool may still be pending at that nonce; a bundle is gone once its block passes");
    }

    [Test]
    public async Task Submit_OverlappingSign_KeepsTheFeesOfTheBatchSentToTheMempool()
    {
        CancellationToken token = CancellationToken.None;
        _l1.GetLatestBlock(token).Returns(new EezL1Block { Number = 100, BaseFeePerGas = 100_000_000_000 },
            new EezL1Block { Number = 101, BaseFeePerGas = 7 });
        TaskCompletionSource<RpcAnswer<object>> builder = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _posting.SendBundle(Arg.Any<IReadOnlyList<byte[]>>(), 11, Arg.Any<BundleTarget>(), token).Returns(builder.Task);
        _posting.SendRawTransaction(Arg.Any<byte[]>(), token).Returns(new RpcAnswer<Hash256>(PostBatch, null, null));
        PostBatchPoster poster = Poster();
        SignedPostBatch first = await poster.Sign([0x01], null, token);
        Task<ulong> submitting = poster.Submit(first, new BundleTarget(11, 1_000), token);
        SignedPostBatch second = await poster.Sign([0x02], null, token);
        builder.SetResult(new RpcAnswer<object>(null, -32601, "method not found"));
        await submitting;
        SignedPostBatch replacement = await poster.Sign([0x03], null, token);
        await _posting.Received(1).SendRawTransaction(first.Raw, token);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(second.MaxFee, Is.LessThan(first.MaxFee));
        Assert.That(replacement.MaxFee, Is.GreaterThan(first.MaxFee * 110 / 100));
    }

    [Test]
    public async Task Sign_NextNonce_PaysTheUsualFees()
    {
        _posting.GetNonce(PosterKey.Address, Arg.Any<CancellationToken>()).Returns(42UL, 43UL);
        PostBatchPoster poster = Poster(hasBuilder: false);
        await poster.Sign([0x01], null, CancellationToken.None);
        Transaction next = Decode(await poster.Sign([0x02], null, CancellationToken.None));
        Assert.That((next.MaxPriorityFeePerGas, next.MaxFeePerGas), Is.EqualTo((Tip, 2 * (UInt256)7 + Tip)), "nothing to replace once the previous batch landed");
    }

    [Test]
    public async Task Submit_BuilderTakesBundles_SendsNothingToTheMempool()
    {
        _posting.SendBundle(Arg.Any<IReadOnlyList<byte[]>>(), 11, Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>()).Returns(new RpcAnswer<object>("0x1", null, null));
        ulong block = await Poster().Submit(Batch(0x01), new BundleTarget(11, 1_000), CancellationToken.None);
        Assert.That(block, Is.EqualTo(11), "a pinned bundle targets its slot's block");
        await _posting.DidNotReceiveWithAnyArgs().SendRawTransaction(default!, default);
    }

    [Test]
    public async Task Submit_BuilderWithoutBundles_FallsBackToTheMempoolFromThenOn()
    {
        Bundles(new RpcAnswer<object>(null, -32601, "method not found"));
        MempoolAccepts();
        PostBatchPoster poster = Poster();
        await poster.Submit(Batch(0x01), new BundleTarget(11, 1_000), CancellationToken.None, [[0x02]]);
        await poster.Submit(Batch(0x03), new BundleTarget(12, 1_012), CancellationToken.None);
        await _posting.Received(3).SendRawTransaction(Arg.Any<byte[]>(), Arg.Any<CancellationToken>());
        await _posting.Received(1).SendBundle(Arg.Any<IReadOnlyList<byte[]>>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>());
    }

    [TestCase(true, TestName = "Submit_BundlesOnlyAndTheBuilderLacksBundles_ThrowsWithoutTheMempool")]
    [TestCase(false, TestName = "Submit_BundlesOnlyWithoutABuilder_ThrowsWithoutTheMempool")]
    public async Task Submit_BundlesOnlyWithNoBundleSupport_ThrowsWithoutTheMempool(bool hasBuilder)
    {
        Bundles(new RpcAnswer<object>(null, -32601, "method not found"));
        PostBatchPoster poster = Poster(bundlesOnly: true, hasBuilder);
        Assert.That(() => poster.Submit(Batch(0x01), new BundleTarget(11, 1_000), CancellationToken.None), Throws.TypeOf<PostException>());
        Assert.That(() => poster.Submit(Batch(0x02), new BundleTarget(12, 1_012), CancellationToken.None), Throws.TypeOf<PostException>());
        // A builder that lacked bundles is asked again, as it may have recovered.
        await _posting.Received(hasBuilder ? 2 : 0).SendBundle(Arg.Any<IReadOnlyList<byte[]>>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>());
        await _posting.DidNotReceiveWithAnyArgs().SendRawTransaction(default!, default);
    }

    [Test]
    public async Task Submit_BuilderRefusesTheBundle_Throws()
    {
        Bundles(new RpcAnswer<object>(null, -32000, "bundle rejected"));
        await Assert.ThrowsAsync<PostException>(() => Poster().Submit(Batch(0x01), new BundleTarget(11, 1_000), CancellationToken.None),
            "a refusal other than an unknown method is the batch's failure, not a reason to leave the builder");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Submit_BuilderResponseLost_ObservesTheInclusionWithoutBroadcastingAgain(bool malformed)
    {
        BundleTarget target = new(11, 1_000);
        _posting.SendBundle(Arg.Any<IReadOnlyList<byte[]>>(), 11, target, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RpcAnswer<object>>(malformed ? new JsonException("invalid response") : new HttpRequestException("response lost")));
        Landed(SyncBlock.ToByteArray());
        PostBatchPoster poster = Poster();
        ulong block = await poster.Submit(Batch(0x01), target, CancellationToken.None);
        PostResult result = await poster.Observe(PostBatch, block, target, SyncBlock, CancellationToken.None);
        Assert.That(result, Is.EqualTo(new PostResult(PostOutcome.Settled, 11)));
        await _posting.DidNotReceiveWithAnyArgs().SendRawTransaction(default!, default);
    }

    [Test]
    public async Task Submit_CallerCancellation_IsNotAnAmbiguousResponse()
    {
        BundleTarget target = new(11, 1_000);
        using CancellationTokenSource caller = new();
        caller.Cancel();
        _posting.SendBundle(Arg.Any<IReadOnlyList<byte[]>>(), 11, target, caller.Token)
            .Returns(Task.FromCanceled<RpcAnswer<object>>(caller.Token));
        await Assert.CatchAsync<System.OperationCanceledException>(() => Poster().Submit(Batch(0x01), target, caller.Token));
    }

    [TestCase(true, PostOutcome.Settled, TestName = "StoresTheSyncBlock")]
    [TestCase(false, PostOutcome.Failed, TestName = "StoresAnotherBlock")]
    public async Task Observe_BatchLanded_SettledOnlyWhenL1StoresItsSyncBlock(bool storesOurs, PostOutcome expected)
    {
        Landed(storesOurs ? SyncBlock.ToByteArray() : Keccak.Compute("another block").BytesToArray());
        PostResult result = await Poster().Observe(PostBatch, 11, new BundleTarget(11, 1_000), SyncBlock, CancellationToken.None);
        Assert.That(result, Is.EqualTo(new PostResult(expected, 11)), "a landed batch settles only when L1's commitment is the Sync block it carries, in the block it landed in");
    }

    [TestCase(1_000UL, PostOutcome.Failed, TestName = "BuiltAtThePinWithoutIt")]
    [TestCase(1_004UL, PostOutcome.SlotSkipped, TestName = "BuiltAtAnotherTimestamp")]
    public async Task Observe_PinnedBlockBuiltWithoutTheBatch_TellsAMissFromASkippedSlot(ulong builtAt, PostOutcome expected)
    {
        _l1.GetBlockByNumber(11, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 11, Timestamp = builtAt, Transactions = [Keccak.Compute("other")] });
        PostResult result = await Poster().Observe(PostBatch, 11, new BundleTarget(11, 1_000), SyncBlock, CancellationToken.None);
        Assert.That(result.Outcome, Is.EqualTo(expected), "a slot that was never there does not count against the batch's transactions");
    }

    private void Landed(byte[] stored)
    {
        Hash256 landedIn = Keccak.Compute("L1 block 11");
        _posting.GetReceipt(PostBatch, Arg.Any<CancellationToken>()).Returns(new EezL1Receipt { BlockHash = landedIn, BlockNumber = 11, Status = 1 });
        _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(RollupId), 11, 11, Arg.Any<CancellationToken>())
            .Returns([new EezL1Log { BlockHash = landedIn, BlockNumber = 11, Data = [.. stored, .. new byte[32]] }]);
    }

    private void Bundles(RpcAnswer<object> answer) =>
        _posting.SendBundle(Arg.Any<IReadOnlyList<byte[]>>(), Arg.Any<ulong>(), Arg.Any<BundleTarget>(), Arg.Any<CancellationToken>()).Returns(answer);

    private void MempoolAccepts() =>
        _posting.SendRawTransaction(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(new RpcAnswer<Hash256>(PostBatch, null, null));

    private static SignedPostBatch Batch(byte data) => new([data], PostBatch, 0, default, default);

    private static Transaction Decode(SignedPostBatch signed) => TxDecoder.Instance.Decode(signed.Raw, RlpBehaviors.SkipTypedWrapping)!;

    [TestCase(111_199L, 101UL)]
    [TestCase(111_200L, 101UL)]
    [TestCase(111_201L, 102UL)]
    public async Task Submit_Unpinned_UsesTheChildWhileTheSlotCanStillBeReached(long nowMs, ulong block)
    {
        _l1.GetLatestBlock(Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 100, Timestamp = 100 });
        Bundles(new RpcAnswer<object>(new object(), null, null));
        ITimestamper clock = new Timestamper(DateTimeOffset.FromUnixTimeMilliseconds(nowMs).UtcDateTime);
        Assert.That(await Poster(clock: clock).Submit(Batch(1), BundleTarget.NextBlock, CancellationToken.None), Is.EqualTo(block));
        await _posting.Received(1).SendBundle(Arg.Any<IReadOnlyList<byte[]>>(), block, BundleTarget.NextBlock, CancellationToken.None);
    }

    [Test]
    public async Task Submit_Unpinned_UsesTheConfiguredCanonicalTip()
    {
        IEezL1Api target = Substitute.For<IEezL1Api>();
        target.GetLatestBlock(CancellationToken.None).Returns(new EezL1Block { Number = 120, Timestamp = 120 });
        Bundles(new RpcAnswer<object>(new object(), null, null));
        ITimestamper clock = new Timestamper(DateTimeOffset.FromUnixTimeSeconds(121).UtcDateTime);
        ulong block = await Poster(clock: clock, targetL1: target).Submit(Batch(1), BundleTarget.NextBlock, CancellationToken.None);
        Assert.That(block, Is.EqualTo(121));
        await _l1.DidNotReceiveWithAnyArgs().GetLatestBlock(default);
    }

    private PostBatchPoster Poster(bool bundlesOnly = false, bool hasBuilder = true, ITimestamper? clock = null, IEezL1Api? targetL1 = null) =>
        new(_posting, _l1, new Signer(ChainId, PosterKey, LimboLogs.Instance),
            new PostingSettings(ChainId, Registry, RollupId, PosterKey.Address, Tip, 16_777_216, hasBuilder, bundlesOnly), LimboLogs.Instance,
            clock ?? Timestamper.Default, new RollupTiming(12_000, 2_000, 3_000, 800), targetL1);
}
