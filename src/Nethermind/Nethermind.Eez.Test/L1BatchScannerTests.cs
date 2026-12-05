// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class L1BatchScannerTests
{
    private const ulong RollupId = 1;
    private const ulong BlockNumber = 76;
    private const ulong TransactionIndex = 2;
    private static readonly Address Registry = new("0x5fbdb2315678afecb367f032d93f642f64180aa3");
    private static readonly Hash256 BlockHash = Keccak.Compute("L1 block 76");
    private static readonly Hash256 TransactionHash = Keccak.Compute("postAndVerifyBatch");

    private IEezL1Api _l1 = null!;
    private byte[] _recordedBatch = null!;

    [SetUp]
    public void SetUp()
    {
        _l1 = Substitute.For<IEezL1Api>();
        _recordedBatch = StatelessFixtures.ReadPostBatch("captured-devnet-window-468");
        Transaction(TransactionIndex, TransactionHash, _recordedBatch);
    }

    /// <summary>
    /// The batch L1 accepted on the devnet, read back the way the follower reads it:
    /// 1. its <c>BatchPosted</c> log leads to the transaction by block hash and index;
    /// 2. its four <c>L2ExecutionPerformed</c> logs settle the anchor and the three effects.
    /// </summary>
    [Test]
    public async Task Scan_RecordedDevnetBatch_SettlesItWhole()
    {
        ValueHash256[] claimed = ClaimedChain(_recordedBatch);
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, claimed.Select(static (root, i) => Settled(TransactionIndex, TransactionHash, (ulong)i, root)).ToArray());

        ScannedBatch[] scanned = await ScanOnly(BlockNumber);

        Assert.That(scanned, Has.Length.EqualTo(1), "one batch in the block");
        Assert.That(scanned[0].Settlement, Is.EqualTo(new L1Settlement(0, claimed.Length, claimed[^1], scanned[0].Batch.ClaimedCurrentState!.Value)),
            "every claimed step ran, ending at the recorded window's last block");
        Assert.That(scanned[0].Settlement.Effects, Is.EqualTo(new ProducingSlice(0, claimed.Length - 1)), "the three effects all applied");
    }

    [TestCase(false, TestName = "Scan_RecordedBatchWithTrailingBytes_IsDecoded")]
    [TestCase(true, TestName = "Scan_RecordedBatchWithDirtyUint64_Halts")]
    public async Task Scan_NonCanonicalRecordedBatch_FollowsTheUpstreamValidatedScan(bool dirty)
    {
        ValueHash256[] claimed = ClaimedChain(_recordedBatch);
        byte[] posted = [.. _recordedBatch, .. new byte[32]];
        if (dirty) posted[4 + 32 + 10 * 32] = 0x01;
        Transaction(TransactionIndex, TransactionHash, posted);
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, claimed.Select(static (root, i) => Settled(TransactionIndex, TransactionHash, (ulong)i, root)).ToArray());

        if (dirty)
        {
            Assert.That(async () => await ScanOnly(BlockNumber), Throws.TypeOf<EezFollowerException>(),
                "the upstream Rollup0 scan (abi_decode_validate) rejects a value word with unclean unused bits, and a bad call of our post is terminal");
            return;
        }

        ScannedBatch[] scanned = await ScanOnly(BlockNumber);

        Assert.That(scanned, Has.Length.EqualTo(1), "the upstream Rollup0 scan ignores bytes after the encoding");
    }

    [TestCase(64, true, TestName = "RootThenEtherBalance")]
    [TestCase(32, false, TestName = "RootOnly")]
    [TestCase(96, false, TestName = "ExtraWord")]
    public void SettledRootOf_LogData_ReadsTheRootOnlyFromTheCurrentShape(int length, bool read)
    {
        byte[] data = new byte[length];
        data[31] = 0x42;

        ValueHash256? root = L1BatchScanner.SettledRootOf(new EezL1Log { Data = data });

        Assert.That(root.HasValue, Is.EqualTo(read), "L2ExecutionPerformed carries the new root and then the rollup's ether balance");
        if (read)
        {
            Assert.That(root!.Value.Bytes[31], Is.EqualTo(0x42), "the root is the first word");
        }
    }

    [Test]
    public async Task FindSettlingBlocks_NodeRefusesTheRange_HalvesUntilItServesIt()
    {
        _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, Arg.Any<Hash256?>(), Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<ulong>(3) == call.ArgAt<ulong>(4)
                ? [Settled(TransactionIndex, TransactionHash, 0, Keccak.Compute("root"), call.ArgAt<ulong>(3))]
                : null);
        Logs(L1BatchScanner.BatchPostedTopic);

        L1SettlingBlock[] blocks = await Scanner().FindSettlingBlocks(10, 13, CancellationToken.None);

        Assert.That(blocks.Select(static b => b.Number), Is.EqualTo(new ulong[] { 10, 11, 12, 13 }), "every block of the refused range is read, in order");
    }

    [Test]
    public async Task FindSettlingBlocks_NodeRefusesOneBlock_Throws()
    {
        _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, Arg.Any<Hash256?>(), BlockNumber, BlockNumber, Arg.Any<CancellationToken>())
            .Returns((EezL1Log[]?)null);

        await Assert.ThrowsAsync<L1SourceIncompleteException>(() => Scanner().FindSettlingBlocks(BlockNumber, BlockNumber, CancellationToken.None),
            "a block that cannot be served is retried later");
    }

    [Test]
    public async Task FindSettlingBlocks_BlockThatDidNotSettleUs_IsNeverFetched()
    {
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic);

        L1SettlingBlock[] blocks = await Scanner().FindSettlingBlocks(BlockNumber, BlockNumber, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks, Is.Empty, "a block without our roots settled nothing for us");
            Assert.That(_l1.ReceivedCalls().Count(static call => call.GetMethodInfo().Name == nameof(IEezL1Api.GetLogs)), Is.EqualTo(1),
                "the batches of other rollups are not even listed");
        }
    }

    [Test]
    public async Task FindSettlingBlocks_LogsFromTwoForksOfABlock_Throws()
    {
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash) with { BlockHash = Keccak.Compute("the other fork") });
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, Settled(TransactionIndex, TransactionHash, 0, Keccak.Compute("root")));

        await Assert.ThrowsAsync<L1SourceIncompleteException>(() => Scanner().FindSettlingBlocks(BlockNumber, BlockNumber, CancellationToken.None),
            "the two reads straddled an L1 reorganization");
    }

    [Test]
    public async Task Scan_TransactionDiffersFromItsLog_Throws()
    {
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, Keccak.Compute("replaced by a reorg")));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, Settled(TransactionIndex, TransactionHash, 0, Keccak.Compute("root")));

        await Assert.ThrowsAsync<L1SourceIncompleteException>(() => ScanOnly(BlockNumber), "L1 reorganized between the log and the transaction read");
    }

    [TestCase(2UL, true, false, TestName = "Scan_ForeignPostThatDoesNotDecode_IsSkipped")]
    [TestCase(RollupId, false, false, TestName = "Scan_OurPostThroughAnotherContractThatDoesNotDecode_IsSkipped")]
    [TestCase(RollupId, true, true, TestName = "Scan_OurDirectPostThatDoesNotDecode_Halts")]
    public async Task Scan_PostThatDoesNotDecode_FailsOnlyForOurDirectCall(ulong listed, bool toRegistry, bool halts)
    {
        Hash256 post = Keccak.Compute("router call");
        Transaction(TransactionIndex + 1, post, [0xe4, 0xa4, 0x80, 0xe4, 0xde, 0xad], toRegistry ? Registry : new Address("0x00000000000000000000000000000000000000aa"));
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex + 1, post, listed));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, Settled(TransactionIndex + 1, post, 0, Keccak.Compute("root")));

        if (halts)
        {
            Assert.That(async () => await ScanOnly(BlockNumber), Throws.TypeOf<EezFollowerException>(),
                "upstream defers the decode error until the post lists us, then fails the scan");
            return;
        }

        ScannedBatch[] scanned = await ScanOnly(BlockNumber);

        Assert.That(scanned, Is.Empty, "a post of another rollup, or one not sent straight to the registry, is no batch to derive");
    }

    [TestCase(2UL, true, false, TestName = "Scan_ForeignPost_IsNeitherFetchedNorDecoded")]
    [TestCase(RollupId, false, true, TestName = "Scan_OurPostThroughAnotherContract_IsNotDecoded")]
    public async Task Scan_PostThatIsNotOurDirectCall_IsNotTurnedIntoABatch(ulong listed, bool toRegistry, bool fetched)
    {
        ValueHash256[] claimed = ClaimedChain(_recordedBatch);
        Hash256 other = Keccak.Compute("another post");
        Transaction(TransactionIndex + 1, other, _recordedBatch, toRegistry ? Registry : new Address("0x00000000000000000000000000000000000000aa"));
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash), BatchPosted(TransactionIndex + 1, other, listed));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, claimed.Select(static (root, i) => Settled(TransactionIndex, TransactionHash, (ulong)i, root)).ToArray());

        ScannedBatch[] scanned = await ScanOnly(BlockNumber);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scanned.Select(static s => s.Batch.TransactionHash), Is.EqualTo(new[] { TransactionHash }),
                "a decodable batch in a post of another rollup, or behind another contract, is not read as our batch");
            await _l1.Received(fetched ? 1 : 0).GetTransactionByBlockHashAndIndex(BlockHash, TransactionIndex + 1, Arg.Any<CancellationToken>());
        }
    }

    [TestCase(false, TestName = "Scan_OurRegistryCallShorterThanASelector_IsSkipped")]
    [TestCase(true, TestName = "Scan_OurRegistryCallWithAnotherSelector_IsSkipped")]
    public async Task Scan_OurRegistryCallThatIsNotAPost_IsSkipped(bool otherSelector)
    {
        ValueHash256[] claimed = ClaimedChain(_recordedBatch);
        Hash256 other = Keccak.Compute("another registry call");
        Transaction(TransactionIndex + 1, other, otherSelector ? [0x00, .. _recordedBatch[1..]] : [0xe4, 0xa4, 0x80]);
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash), BatchPosted(TransactionIndex + 1, other));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, claimed.Select(static (root, i) => Settled(TransactionIndex, TransactionHash, (ulong)i, root)).ToArray());

        ScannedBatch[] scanned = await ScanOnly(BlockNumber);

        Assert.That(scanned.Select(static s => s.Batch.TransactionHash), Is.EqualTo(new[] { TransactionHash }),
            "upstream reads a direct post only from a call with the postAndVerifyBatch selector");
    }

    [Test]
    public void Scan_OurPostListingOtherRollupsThanItsLog_Halts()
    {
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash, RollupId, 2));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, Settled(TransactionIndex, TransactionHash, 0, Keccak.Compute("root")));

        Assert.That(async () => await ScanOnly(BlockNumber), Throws.TypeOf<EezFollowerException>(),
            "the registry emits the batch's own rollup list");
    }

    [Test]
    public void Scan_BatchPostedLogThatDoesNotDecode_Halts()
    {
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash) with { Data = [] });
        Logs(L1BatchScanner.L2ExecutionPerformedTopic, Settled(TransactionIndex, TransactionHash, 0, Keccak.Compute("root")));

        Assert.That(async () => await ScanOnly(BlockNumber), Throws.TypeOf<EezFollowerException>(), "an undecodable registry log is terminal upstream");
    }

    /// <summary>
    /// Anyone can post a batch of their own through a contract that also calls <c>executeL2Txs</c> for our rollup:
    /// 1. our batch runs its first steps in its own transaction;
    /// 2. the wrapper, which does not decode, emits the rest of our steps;
    /// 3. the wrapper is skipped and its roots are credited to our batch, which queued them.
    /// </summary>
    [Test]
    public async Task Scan_WrapperRunningOurQueuedSteps_CreditsThemToOurBatch()
    {
        ValueHash256[] claimed = ClaimedChain(_recordedBatch);
        Hash256 wrapper = Keccak.Compute("wrapper calling executeL2Txs");
        Transaction(TransactionIndex + 1, wrapper, [0xde, 0xad]);
        Logs(L1BatchScanner.BatchPostedTopic, BatchPosted(TransactionIndex, TransactionHash), BatchPosted(TransactionIndex + 1, wrapper, 2));
        Logs(L1BatchScanner.L2ExecutionPerformedTopic,
            [.. claimed[..^1].Select(static (root, i) => Settled(TransactionIndex, TransactionHash, (ulong)i, root)), Settled(TransactionIndex + 1, wrapper, 0, claimed[^1])]);

        ScannedBatch[] scanned = await ScanOnly(BlockNumber);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scanned.Select(static s => s.Batch.TransactionHash), Is.EqualTo(new[] { TransactionHash }), "only our batch is derived");
            Assert.That(scanned[0].Settlement.FinalState, Is.EqualTo(claimed[^1]), "the step the wrapper ran still settles our batch");
        }
    }

    [Test]
    public void Deserialize_EthGetLogsResponse_ReadsHexFields()
    {
        const string json = """
            [{"address":"0x5fbdb2315678afecb367f032d93f642f64180aa3","topics":["0x0000000000000000000000000000000000000000000000000000000000000001"],
              "data":"0x0a0b","blockNumber":"0x4c","blockHash":"0x5687285fd77b207c03e1239a6c7dd182423df7a4a9fc608158cba29ea9a7068d",
              "transactionHash":"0x5a9fa55a5305398ab86ac57741a4a070f50925d7f967b6cd905c7ce9987aa600","transactionIndex":"0x2","logIndex":"0x3","removed":false}]
            """;

        EezL1Log log = new EthereumJsonSerializer().Deserialize<EezL1Log[]>(json)!.Single();

        Assert.That((log.Address, log.BlockNumber, log.TransactionIndex, log.LogIndex, Convert.ToHexString(log.Data)),
            Is.EqualTo((Registry, 76UL, 2UL, 3UL, "0A0B")), "the node's hex quantities and data decode into the log");
    }

    private L1BatchScanner Scanner() => new(_l1, Registry, RollupId, LimboLogs.Instance);

    private async Task<ScannedBatch[]> ScanOnly(ulong block)
    {
        L1BatchScanner scanner = Scanner();
        L1SettlingBlock[] blocks = await scanner.FindSettlingBlocks(block, block, CancellationToken.None);
        Assert.That(blocks, Has.Length.EqualTo(1), "precondition: the block settled our rollup");
        return await scanner.Scan(blocks[0], new EezL1Block { Number = block, Hash = blocks[0].Hash }, CancellationToken.None);
    }

    private void Logs(Hash256 topic, params EezL1Log[] logs) =>
        _l1.GetLogs(Registry, topic, Arg.Any<Hash256?>(), Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(logs);

    private void Transaction(ulong index, Hash256 hash, byte[] input, Address? to = null) =>
        _l1.GetTransactionByBlockHashAndIndex(BlockHash, index, Arg.Any<CancellationToken>()).Returns(new EezL1Transaction { Hash = hash, To = to ?? Registry, Input = input });

    private static ValueHash256[] ClaimedChain(byte[] calldata) =>
        L1Batch.Of(EezCalldata.DecodePostAndVerifyBatch(calldata), ReadOnlyMemory<byte>.Empty, RollupId, BlockNumber, BlockHash, TransactionHash, TransactionIndex).ClaimedChain;

    internal static byte[] BatchPostedData(params ulong[] rollups)
    {
        byte[] data = new byte[(3 + rollups.Length) * 32];
        data[63] = 0x40;
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(88), (ulong)rollups.Length);
        for (int i = 0; i < rollups.Length; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(120 + i * 32), rollups[i]);
        }

        return data;
    }

    private static EezL1Log BatchPosted(ulong index, Hash256 transaction, params ulong[] rollups) => new()
    {
        Address = Registry,
        Topics = [L1BatchScanner.BatchPostedTopic, Keccak.Zero],
        Data = BatchPostedData(rollups is [] ? [RollupId] : rollups),
        BlockNumber = BlockNumber,
        BlockHash = BlockHash,
        TransactionHash = transaction,
        TransactionIndex = index,
    };

    private static EezL1Log Settled(ulong index, Hash256 transaction, ulong logIndex, in ValueHash256 root, ulong block = BlockNumber) => new()
    {
        Address = Registry,
        Topics = [L1BatchScanner.L2ExecutionPerformedTopic],
        Data = [.. root.ToByteArray(), .. new byte[32]],
        BlockNumber = block,
        BlockHash = BlockHash,
        TransactionHash = transaction,
        TransactionIndex = index,
        LogIndex = logIndex,
    };
}
