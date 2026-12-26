// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

/// <summary>
/// A post made through a contract is read from one trace of its block, as the upstream scan reads it
/// (eez-rollup0 crates/eez-l1/src/scan/mod.rs read_logs, scan/model.rs calls_in_tx, fetch.rs trace_block).
/// </summary>
public class L1BatchScannerTraceTests
{
    private const ulong RollupId = 1;
    private const ulong BlockNumber = 76;
    private const ulong TransactionIndex = 2;
    private static readonly Address Registry = new("0x5fbdb2315678afecb367f032d93f642f64180aa3");
    private static readonly Address Wrapper = new("0x00000000000000000000000000000000000000aa");
    private static readonly Hash256 BlockHash = Keccak.Compute("L1 block 76");
    private static readonly Hash256 Post = Keccak.Compute("contract post");
    private static readonly Hash256 SecondPost = Keccak.Compute("second contract post");

    private IEezL1Api _l1 = null!;
    private IEezL1TraceApi _trace = null!;
    private byte[] _batch = null!;
    private byte[] _forged = null!;

    [SetUp]
    public void SetUp()
    {
        _l1 = Substitute.For<IEezL1Api>();
        _trace = Substitute.For<IEezL1TraceApi>();
        _l1.GetLogs(Registry, Arg.Any<Hash256>(), Arg.Any<Hash256?>(), Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<EezL1Log>());
        _trace.GetBlockByHash(BlockHash, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = BlockNumber, Hash = BlockHash });
        _l1.GetBlockByNumber(BlockNumber, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = BlockNumber, Hash = BlockHash });
        _batch = StatelessFixtures.ReadPostBatch("captured-devnet-window-468");
        _forged = EezCalldata.EncodePostAndVerifyBatch(EezCalldata.DecodePostAndVerifyBatch(_batch) with { Entries = [] });
    }

    [TestCase(false, TestName = "Scan_ContractPost_DerivesTheTracedInnerCall")]
    [TestCase(true, TestName = "Scan_RegistryCallWithAnotherSelector_DerivesTheTracedInnerCall")]
    public async Task Scan_ContractPost_DerivesTheTracedInnerCall(bool toRegistry)
    {
        ValueHash256[] claimed = ClaimedChain(_batch);
        Transaction(TransactionIndex, Post, [0xde, 0xad], toRegistry ? Registry : Wrapper);
        Logs(BatchPosted(TransactionIndex, Post, (ulong)claimed.Length));
        Roots(claimed.Select(static (root, i) => Settled(TransactionIndex, Post, (ulong)i, root)).ToArray());
        Traces(Traced(Post, Call(Wrapper, [0xde, 0xad], [PostFrame(_batch, claimed.Length)])));

        ScannedBatch[] scanned = await ScanOnly();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scanned.Select(static s => s.Batch.TransactionHash), Is.EqualTo(new[] { Post }), "the inner call is our batch");
            Assert.That(scanned[0].Batch.ClaimedChain, Is.EqualTo(claimed), "the batch is the one the inner call posted");
            Assert.That(scanned[0].Settlement.FinalState, Is.EqualTo(claimed[^1]), "its roots settle it");
        }
    }

    [Test]
    public async Task Scan_ForgedOuterCalldata_IsIgnoredForTheInnerCall()
    {
        Transaction(TransactionIndex, Post, _forged, Wrapper);
        Logs(BatchPosted(TransactionIndex, Post, 1));
        Roots(Settled(TransactionIndex, Post, 0, ClaimedChain(_batch)[0]));
        Traces(Traced(Post, Call(Wrapper, _forged, [PostFrame(_batch, 1)])));

        ScannedBatch[] scanned = await ScanOnly();

        Assert.That(scanned.Single().Batch.ClaimedChain, Is.EqualTo(ClaimedChain(_batch)),
            "a wrapper's outer calldata is not what it posted: only the traced inner call is read");
    }

    [Test]
    public async Task Scan_RevertedInnerPost_IsExcluded()
    {
        Transaction(TransactionIndex, Post, [0xde, 0xad], Wrapper);
        Logs(BatchPosted(TransactionIndex, Post, 1));
        Roots(Settled(TransactionIndex, Post, 0, ClaimedChain(_batch)[0]));
        EezL1CallFrame reverted = Call(Wrapper, [], [PostFrame(_forged, 1)]) with { Error = "execution reverted" };
        Traces(Traced(Post, Call(Wrapper, [0xde, 0xad], [reverted, PostFrame(_forged, 1) with { RevertReason = "stale anchor" }, PostFrame(_batch, 1)])));

        ScannedBatch[] scanned = await ScanOnly();

        Assert.That(scanned.Single().Batch.ClaimedChain, Is.EqualTo(ClaimedChain(_batch)), "nothing under a failed frame commits, logs included");
    }

    [Test]
    public async Task Scan_SeveralContractPosts_TraceTheBlockOnce()
    {
        Hash256 foreign = Keccak.Compute("foreign contract post");
        Transaction(TransactionIndex, Post, [0xde, 0xad], Wrapper);
        Transaction(TransactionIndex + 1, foreign, [0xde, 0xad], Wrapper);
        Transaction(TransactionIndex + 2, SecondPost, [0xbe, 0xef], Wrapper);
        Logs(BatchPosted(TransactionIndex, Post, 1), BatchPosted(TransactionIndex + 1, foreign, 2, 2), BatchPosted(TransactionIndex + 2, SecondPost, 3));
        Roots(Settled(TransactionIndex, Post, 0, ClaimedChain(_batch)[0]));
        Traces(Traced(SecondPost, Call(Wrapper, [0xbe, 0xef], [PostFrame(_batch)])), Traced(Post, Call(Wrapper, [0xde, 0xad], [PostFrame(_forged, 1)])));

        ScannedBatch[] scanned = await ScanOnly();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scanned.Select(static s => s.Batch.TransactionHash), Is.EqualTo(new[] { Post, SecondPost }), "both posts, in L1 order");
            Assert.That(scanned.Select(static s => s.Batch.ClaimedChain.Length), Is.EqualTo(new[] { 0, ClaimedChain(_batch).Length }), "each from its own trace");
            await _trace.Received(1).TraceBlockByHash(BlockHash, Arg.Any<CancellationToken>());
            await _l1.DidNotReceive().GetTransactionByBlockHashAndIndex(BlockHash, TransactionIndex + 1, Arg.Any<CancellationToken>());
        }
    }

    [Test]
    public async Task Scan_DirectPost_IsNotTraced()
    {
        Transaction(TransactionIndex, Post, _batch, Registry);
        Logs(BatchPosted(TransactionIndex, Post));
        Roots(Settled(TransactionIndex, Post, 0, ClaimedChain(_batch)[0]));

        ScannedBatch[] scanned = await ScanOnly();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scanned.Single().Batch.ClaimedChain, Is.EqualTo(ClaimedChain(_batch)), "a direct post is its own call");
            await _trace.DidNotReceive().TraceBlockByHash(Arg.Any<Hash256>(), Arg.Any<CancellationToken>());
        }
    }

    [Test]
    public async Task Scan_TraceEndpointWithoutDebug_Halts()
    {
        ContractPost();
        _trace.TraceBlockByHash(BlockHash, Arg.Any<CancellationToken>())
            .Returns(new RpcAnswer<EezL1TransactionTrace[]>(null, -32601, "the method debug_traceBlockByHash does not exist/is not available"));

        EezFollowerException? halt = await Assert.ThrowsAsync<EezFollowerException>(ScanOnly);

        Assert.That(halt!.Message, Does.Contain($"trace unavailable at block {BlockNumber}:").And.Contain("Eez.L1TraceRpcUrl"),
            "a node that cannot trace a contract post stops and names the setting that fixes it");
    }

    private static IEnumerable<TestCaseData> RetriedTraceFailures()
    {
        yield return new TestCaseData(null, new RpcAnswer<EezL1TransactionTrace[]>(null, -32000, "no state for block 75")).SetName("Scan_TraceEndpointLagging_Retries");
        yield return new TestCaseData(new EezL1Block(), new RpcAnswer<EezL1TransactionTrace[]>(null, -32000, "no state for block 75")).SetName("Scan_TraceWithoutState_Retries");
        yield return new TestCaseData(new EezL1Block(), new RpcAnswer<EezL1TransactionTrace[]>([new EezL1TransactionTrace { TxHash = Post, Error = "execution timeout" }], null, null))
            .SetName("Scan_PostThatFailsToTrace_Retries");
        yield return new TestCaseData(new EezL1Block(), new RpcAnswer<EezL1TransactionTrace[]>([new EezL1TransactionTrace { TxHash = Post, Result = new EezL1CallFrame() }], null, null))
            .SetName("Scan_TraceThatIsNotACallTracerFrame_Retries");
        yield return new TestCaseData(new EezL1Block(), new RpcAnswer<EezL1TransactionTrace[]>([new EezL1TransactionTrace { TxHash = SecondPost, Error = "execution timeout" }], null, null))
            .SetName("Scan_TraceWithoutOurPost_Retries");
        yield return new TestCaseData(new EezL1Block(), new RpcAnswer<EezL1TransactionTrace[]>(null, null, null)).SetName("Scan_TraceWithoutResult_Retries");
    }

    [TestCaseSource(nameof(RetriedTraceFailures))]
    public async Task Scan_TraceFailure_Retries(EezL1Block? served, RpcAnswer<EezL1TransactionTrace[]> answer)
    {
        ContractPost();
        _trace.GetBlockByHash(BlockHash, Arg.Any<CancellationToken>()).Returns(served);
        _trace.TraceBlockByHash(BlockHash, Arg.Any<CancellationToken>()).Returns(answer);

        await Assert.ThrowsAsync<L1SourceIncompleteException>(ScanOnly, "upstream retries any trace failure but a missing debug namespace");
    }

    private static IEnumerable<TestCaseData> CountMismatches()
    {
        yield return new TestCaseData((object)new[] { PostFrame([0xe4, 0xa4, 0x80, 0xe4]), PostFrame([0xe4, 0xa4, 0x80, 0xe4]) })
            .SetName("Scan_MoreCommittedPostsThanBatchPostedLogs_Halts");
        yield return new TestCaseData((object)new[] { PostFrame([0xe4, 0xa4, 0x80, 0xe4]) with { Error = "execution reverted" } })
            .SetName("Scan_BatchPostedLogWithoutACommittedPost_Halts");
        yield return new TestCaseData((object)new[] { new EezL1CallFrame { Type = "DELEGATECALL", To = Registry, Input = [0xe4, 0xa4, 0x80, 0xe4], Logs = PostFrame([], 1).Logs } })
            .SetName("Scan_BatchPostedByDelegateCall_Halts");
        yield return new TestCaseData((object)new[] { PostFrame(StatelessFixtures.ReadPostBatch("captured-devnet-window-468")) })
            .SetName("Scan_TracedLogCountOffFromGetLogs_Halts");
        yield return new TestCaseData((object)new[] { PostFrame([0xe4, 0xa4, 0x80, 0xe4]) with { Calls = [PostFrame([0xe4, 0xa4, 0x80, 0xe4]) with { Logs = [] }] } })
            .SetName("Scan_NestedCommittedPost_Halts");
    }

    [TestCaseSource(nameof(CountMismatches))]
    public async Task Scan_TraceThatDisagreesWithTheLogs_Halts(EezL1CallFrame[] calls)
    {
        ContractPost();
        Traces(Traced(Post, Call(Wrapper, [0xde, 0xad], calls)));

        await Assert.ThrowsAsync<EezFollowerException>(ScanOnly, "the k-th committed CALL makes the k-th BatchPosted of its transaction");
    }

    [Test]
    public async Task Scan_EntryLogTheTraceDoesNotCommit_Halts()
    {
        ContractPost();
        EezL1Log executed = Settled(TransactionIndex, Post, 2, Keccak.Compute("rolling hash")) with { Topics = [L1BatchScanner.EntryExecutedTopic, Keccak.Zero] };
        _l1.GetLogs(Registry, L1BatchScanner.EntryExecutedTopic, null, BlockNumber, BlockNumber, Arg.Any<CancellationToken>()).Returns(new[] { executed });
        Traces(Traced(Post, Call(Wrapper, [0xde, 0xad], [PostFrame(_batch, 1)])));

        await Assert.ThrowsAsync<EezFollowerException>(ScanOnly, "the trace and eth_getLogs must agree on every scanned log of the transaction");
    }

    /// <summary>
    /// L1 reorganizes the traced block between the reads: the other scanned logs come from the new block, which has none,
    /// so the trace commits more logs than were read. The scan retries instead of halting.
    /// </summary>
    [Test]
    public async Task Scan_BlockReorganizedWhileItsLogsAreRead_Retries()
    {
        ContractPost();
        _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, null, BlockNumber, BlockNumber, Arg.Any<CancellationToken>()).Returns(Array.Empty<EezL1Log>());
        _l1.GetBlockByNumber(BlockNumber, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = BlockNumber, Hash = Keccak.Compute("L1 block 76, another fork") });
        Traces(Traced(Post, Call(Wrapper, [0xde, 0xad], [PostFrame(_batch, 1)])));

        await Assert.ThrowsAsync<L1SourceIncompleteException>(ScanOnly, "upstream reads every scanned log in one get_logs, so a reorg between reads is retried");
    }

    [Test]
    public async Task Scan_CallClaimingLogsAfterItsPost_Halts()
    {
        Transaction(TransactionIndex, Post, [0xde, 0xad], Wrapper);
        Logs(BatchPosted(TransactionIndex, Post, 0));
        Roots(Settled(TransactionIndex, Post, 1, Keccak.Compute("root")));
        Traces(Traced(Post, Call(Wrapper, [0xde, 0xad], [PostFrame(_batch, 1)])));

        await Assert.ThrowsAsync<EezFollowerException>(ScanOnly, "a call's logs end at its own BatchPosted");
    }

    /// <summary>
    /// One contract transaction posts two batches for us, each applying its own steps before its <c>BatchPosted</c>:
    /// each batch is credited only with the roots its own call emitted.
    /// </summary>
    [Test]
    public async Task Scan_TwoContractPostsInOneTransaction_SettleTheirOwnRoots()
    {
        PostBatch recorded = EezCalldata.DecodePostAndVerifyBatch(_batch);
        byte[] first = EezCalldata.EncodePostAndVerifyBatch(recorded with { Entries = recorded.Entries[..2] });
        byte[] second = EezCalldata.EncodePostAndVerifyBatch(recorded with { Entries = recorded.Entries[2..] });
        ValueHash256[] firstChain = ClaimedChain(first);
        ValueHash256[] secondChain = ClaimedChain(second);
        Transaction(TransactionIndex, Post, [0xde, 0xad], Wrapper);
        ulong second0 = (ulong)firstChain.Length + 1;
        Logs(BatchPosted(TransactionIndex, Post, (ulong)firstChain.Length), BatchPosted(TransactionIndex, Post, second0 + (ulong)secondChain.Length));
        Roots([.. firstChain.Select(static (root, i) => Settled(TransactionIndex, Post, (ulong)i, root)),
            .. secondChain.Select((root, i) => Settled(TransactionIndex, Post, second0 + (ulong)i, root))]);
        Traces(Traced(Post, Call(Wrapper, [0xde, 0xad], [PostFrame(first, firstChain.Length), PostFrame(second, secondChain.Length)])));

        ScannedBatch[] scanned = await ScanOnly();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstChain, Is.Not.Empty.And.Not.EquivalentTo(secondChain), "precondition: each batch claims steps of its own");
            Assert.That(scanned.Select(static s => s.Settlement.FinalState), Is.EqualTo(new[] { firstChain[^1], secondChain[^1] }),
                "each batch settles the steps its own call ran");
            Assert.That(scanned.Select(static s => s.Settlement.Length), Is.EqualTo(new[] { firstChain.Length, secondChain.Length }), "no batch takes the other's roots");
        }
    }

    [Test]
    public void CallsInTransaction_CopiesTheOuterBlobHashesToEachCall()
    {
        Hash256[] blobs = [Keccak.Compute("blob 0"), Keccak.Compute("blob 1")];
        EezL1FrameLog[] unscanned =
        [
            new() { Address = Wrapper, Topics = [L1BatchScanner.BatchPostedTopic] },
            new() { Address = Registry, Topics = [] },
            new() { Address = Registry },
            new() { Address = Registry, Topics = [Keccak.Compute("CrossChainCallExecuted(bytes32,address,address,bytes)")] },
        ];
        EezL1CallFrame root = Call(Wrapper, [0xde, 0xad],
            [PostFrame(_forged), new EezL1CallFrame { Type = "CALL", To = Registry, Logs = unscanned }, Call(Wrapper, [], [PostFrame(_batch)])]);

        L1PostCall[]? calls = L1BatchScanner.CallsInTransaction(root, Registry, blobs, out int committed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls!.Select(static c => c.Input), Is.EqualTo(new[] { _forged, _batch }), "every committed post, in execution order");
            Assert.That(calls!.Select(static c => c.BlobHashes), Is.All.EqualTo(blobs), "BLOBHASH reads the outer transaction's blobs in every frame");
            Assert.That(committed, Is.EqualTo(2), "only the posts' BatchPosted logs are scanned: not another contract's, a topicless or an unscanned registry log");
        }
    }

    private void ContractPost()
    {
        Transaction(TransactionIndex, Post, [0xde, 0xad], Wrapper);
        Logs(BatchPosted(TransactionIndex, Post, 1));
        Roots(Settled(TransactionIndex, Post, 0, Keccak.Compute("root")));
    }

    private async Task<ScannedBatch[]> ScanOnly()
    {
        L1BatchScanner scanner = new(_l1, _trace, Registry, RollupId, LimboLogs.Instance);
        L1SettlingBlock[] blocks = await scanner.FindSettlingBlocks(BlockNumber, BlockNumber, CancellationToken.None);
        Assert.That(blocks, Has.Length.EqualTo(1), "precondition: the block settled our rollup");
        return await scanner.Scan(blocks[0], new EezL1Block { Number = BlockNumber, Hash = BlockHash }, CancellationToken.None);
    }

    private void Traces(params EezL1TransactionTrace[] traces) =>
        _trace.TraceBlockByHash(BlockHash, Arg.Any<CancellationToken>()).Returns(new RpcAnswer<EezL1TransactionTrace[]>(traces, null, null));

    private void Logs(params EezL1Log[] logs) =>
        _l1.GetLogs(Registry, L1BatchScanner.BatchPostedTopic, Arg.Any<Hash256?>(), Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(logs);

    private void Roots(params EezL1Log[] logs) =>
        _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, Arg.Any<Hash256?>(), Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(logs);

    private void Transaction(ulong index, Hash256 hash, byte[] input, Address to) =>
        _l1.GetTransactionByBlockHashAndIndex(BlockHash, index, Arg.Any<CancellationToken>()).Returns(new EezL1Transaction { Hash = hash, To = to, Input = input });

    private static EezL1TransactionTrace Traced(Hash256 transaction, EezL1CallFrame root) => new() { TxHash = transaction, Result = root };

    private static EezL1CallFrame Call(Address to, byte[] input, EezL1CallFrame[] calls) => new() { Type = "CALL", To = to, Input = input, Calls = calls };

    /// <summary>A committed post that applies <paramref name="roots"/> steps, then emits its <c>BatchPosted</c>.</summary>
    private static EezL1CallFrame PostFrame(byte[] input, int roots = 0) => new()
    {
        Type = "CALL",
        To = Registry,
        Input = input,
        Logs =
        [
            .. Enumerable.Repeat(new EezL1FrameLog { Address = Registry, Topics = [L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(RollupId)] }, roots),
            new EezL1FrameLog { Address = Registry, Topics = [L1BatchScanner.BatchPostedTopic, Keccak.Zero] },
        ],
    };

    private static ValueHash256[] ClaimedChain(byte[] calldata) =>
        L1Batch.Of(EezCalldata.DecodePostAndVerifyBatch(calldata), ReadOnlyMemory<byte>.Empty, RollupId, BlockNumber, BlockHash, Post, TransactionIndex).ClaimedChain;

    private static EezL1Log BatchPosted(ulong index, Hash256 transaction, ulong logIndex = 0, params ulong[] rollups)
    {
        rollups = rollups is [] ? [RollupId] : rollups;
        byte[] data = new byte[(3 + rollups.Length) * 32];
        data[63] = 0x40;
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(88), (ulong)rollups.Length);
        for (int i = 0; i < rollups.Length; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(120 + i * 32), rollups[i]);
        }

        return new EezL1Log
        {
            Address = Registry,
            Topics = [L1BatchScanner.BatchPostedTopic, Keccak.Zero],
            Data = data,
            BlockNumber = BlockNumber,
            BlockHash = BlockHash,
            TransactionHash = transaction,
            TransactionIndex = index,
            LogIndex = logIndex,
        };
    }

    private static EezL1Log Settled(ulong index, Hash256 transaction, ulong logIndex, in ValueHash256 root) => new()
    {
        Address = Registry,
        Topics = [L1BatchScanner.L2ExecutionPerformedTopic],
        Data = [.. root.ToByteArray(), .. new byte[32]],
        BlockNumber = BlockNumber,
        BlockHash = BlockHash,
        TransactionHash = transaction,
        TransactionIndex = index,
        LogIndex = logIndex,
    };
}
