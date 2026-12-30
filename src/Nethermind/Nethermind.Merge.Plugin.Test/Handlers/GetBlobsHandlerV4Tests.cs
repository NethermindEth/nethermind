// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CkzgLib;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Synchronization;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Merge.Plugin.Test.Handlers;

[TestFixture, NonParallelizable]
public class GetBlobsHandlerV4Tests
{
    private int _getBlobsRequestsTotal;
    private int _getBlobsRequestsInBlobpoolTotal;
    private int _getBlobsRequestsSuccessTotal;
    private int _getBlobsRequestsFailureTotal;

    [SetUp]
    public void SetUp()
    {
        _getBlobsRequestsTotal = Metrics.GetBlobsRequestsTotal;
        _getBlobsRequestsInBlobpoolTotal = Metrics.GetBlobsRequestsInBlobpoolTotal;
        _getBlobsRequestsSuccessTotal = Metrics.GetBlobsRequestsSuccessTotal;
        _getBlobsRequestsFailureTotal = Metrics.GetBlobsRequestsFailureTotal;
    }

    [TearDown]
    public void TearDown()
    {
        Metrics.GetBlobsRequestsTotal = _getBlobsRequestsTotal;
        Metrics.GetBlobsRequestsInBlobpoolTotal = _getBlobsRequestsInBlobpoolTotal;
        Metrics.GetBlobsRequestsSuccessTotal = _getBlobsRequestsSuccessTotal;
        Metrics.GetBlobsRequestsFailureTotal = _getBlobsRequestsFailureTotal;
    }

    [Test]
    public async Task HandleAsync_should_reject_invalid_hash_entries()
    {
        // Behind the head: parameter validation still comes first.
        ITxPool txPool = Substitute.For<ITxPool>();
        IEthSyncingInfo syncingInfo = CreateSyncingInfo(SyncStatus.WaitingForBlock, Syncing(100, 109, SyncStatus.WaitingForBlock));
        GetBlobsHandlerV4 handler = new(txPool, syncingInfo);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([0]);
        GetBlobsHandlerV4Request request = new([null!, [1]], ToBitArray(requestedMask));

        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await handler.HandleAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(result.Data, Is.Null);
            Assert.That(CounterDeltas(), Is.EqualTo((0, 0, 0, 0)), "counter deltas: total, in pool, success, failure");
            Assert.That(syncingInfo.ReceivedCalls(), Is.Empty, "sync queries");
            Assert.That(txPool.ReceivedCalls(), Is.Empty, "pool calls");
        }
    }

    [Test]
    public async Task HandleAsync_should_return_null_when_only_the_beacon_target_is_ahead()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(100UL).TestObject).TestObject);
        blockTree.FindBestSuggestedHeader().Returns(Build.A.BlockHeader.WithNumber(100UL).TestObject);
        IBeaconSyncStrategy beaconSyncStrategy = Substitute.For<IBeaconSyncStrategy>();
        beaconSyncStrategy.GetTargetBlockHeight().Returns(109UL);
        ISyncProgressResolver syncProgressResolver = Substitute.For<ISyncProgressResolver>();
        syncProgressResolver.IsFastBlocksBodiesFinished().Returns(true);
        syncProgressResolver.IsFastBlocksReceiptsFinished().Returns(true);
        EthSyncingInfo syncingInfo = new(blockTree, Substitute.For<ISyncPointers>(), new SyncConfig(),
            new NullSyncReport { SyncStatus = SyncStatus.WaitingForBlock }, syncProgressResolver, beaconSyncStrategy, LimboLogs.Instance);

        ITxPool txPool = Substitute.For<ITxPool>();
        BlobCellMask requestedMask = BlobCellMask.FromIndices([0]);
        ReturnFromPool(txPool, requestedMask, requestedMask, [new byte[Ckzg.BytesPerCell]], [new byte[Ckzg.BytesPerProof]]);
        GetBlobsHandlerV4 handler = new(txPool, syncingInfo);

        SyncingResult report = syncingInfo.GetFullInfo();
        Assert.That((report.IsSyncing, report.CurrentBlock, report.HighestBlock, report.SyncStatus),
            Is.EqualTo((true, 100UL, 109UL, SyncStatus.WaitingForBlock)), "only the beacon target is ahead of the execution head");

        using ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await handler.HandleAsync(new([new byte[Hash256.Size]], ToBitArray(requestedMask)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Null);
            Assert.That(CounterDeltas(), Is.EqualTo((1, 0, 0, 1)), "counter deltas: total, in pool, success, failure");
            Assert.That(txPool.ReceivedCalls(), Is.Empty, "pool calls");
        }
    }

    private static IEnumerable<TestCaseData> BehindHeadCases()
    {
        const SyncStatus waiting = SyncStatus.WaitingForBlock;
        yield return Case(waiting, Syncing(100, 108, waiting), true, "waiting at +8");
        yield return Case(waiting, Syncing(100, 109, waiting), false, "waiting at +9");
        yield return Case(waiting | SyncStatus.FastBodies, Syncing(100, 100, waiting | SyncStatus.FastBodies), true, "waiting with bodies at head");
        yield return Case(waiting | SyncStatus.FastBodies, Syncing(100, 109, waiting | SyncStatus.FastBodies), false, "waiting with bodies at +9");
        // The snapshot leaves its mode out: the waiting bit comes from the service property only.
        yield return Case(waiting | SyncStatus.FastReceipts, Syncing(100, 100, SyncStatus.None), true, "waiting with receipts at head via the property only");
        yield return Case(waiting | SyncStatus.FastReceipts, Syncing(100, 100, SyncStatus.FastReceipts), false, "snapshot receipts at head before live mode enters waiting");
        yield return Case(waiting | SyncStatus.FastReceipts, Syncing(100, 108, waiting | SyncStatus.FastReceipts), true, "waiting with receipts at +8");
        yield return Case(SyncStatus.StateNodes | SyncStatus.FastHeaders, Syncing(0, 20_000_000, SyncStatus.StateNodes | SyncStatus.FastHeaders), false, "state sync far behind");
        yield return Case(SyncStatus.StateNodes, Syncing(0, 8, SyncStatus.StateNodes), false, "state sync on a short chain");
        yield return Case(SyncStatus.Full, Syncing(100, 109, SyncStatus.Full), false, "full sync at +9");
        yield return Case(SyncStatus.Full | SyncStatus.FastBodies, Syncing(100, 100, SyncStatus.Full | SyncStatus.FastBodies), false, "full sync with bodies at head");
        yield return Case(SyncStatus.FastReceipts, Syncing(100, 100, SyncStatus.FastReceipts), false, "receipts without waiting at head");
        yield return Case(SyncStatus.Disconnected, Syncing(100, 101, SyncStatus.Disconnected), false, "disconnected at +1");
        yield return Case(SyncStatus.Disconnected, Syncing(100, 109, SyncStatus.Disconnected), false, "disconnected at +9");
        yield return Case(SyncStatus.Disconnected, Syncing(0, 0, SyncStatus.Disconnected), false, "disconnected at genesis");
        yield return Case(waiting, SyncingResult.NotSyncing, true, "waiting and not syncing");
        yield return Case(SyncStatus.Disconnected, SyncingResult.NotSyncing, true, "disconnected and not syncing");
        // Synthetic reports a plugin could supply.
        yield return Case(waiting | SyncStatus.StateNodes, Syncing(0, 8, waiting | SyncStatus.StateNodes), true, "waiting and state flags within tolerance");
        yield return Case(waiting, new SyncingResult { CurrentBlock = 100, HighestBlock = 120, SyncStatus = waiting }, true, "inactive report retaining heights");
        yield return Case(waiting | SyncStatus.FastBodies, Syncing(ulong.MaxValue, ulong.MaxValue - 1, waiting | SyncStatus.FastBodies), true, "reversed heights at the unsigned limit");

        static TestCaseData Case(SyncStatus liveMode, SyncingResult snapshot, bool serves, string name) =>
            new TestCaseData(liveMode, snapshot, serves).SetArgDisplayNames(name);
    }

    [TestCaseSource(nameof(BehindHeadCases))]
    public async Task HandleAsync_should_return_null_only_while_behind_head(SyncStatus liveMode, SyncingResult snapshot, bool serves)
    {
        ITxPool txPool = Substitute.For<ITxPool>();
        BlobCellMask requestedMask = BlobCellMask.FromIndices([3]);
        byte[] cell = new byte[Ckzg.BytesPerCell];
        byte[] proof = new byte[Ckzg.BytesPerProof];
        ReturnFromPool(txPool, requestedMask, requestedMask, [cell], [proof]);
        IEthSyncingInfo syncingInfo = CreateSyncingInfo(liveMode, snapshot);
        GetBlobsHandlerV4 handler = new(txPool, syncingInfo);
        byte[][] hashes = [new byte[Hash256.Size], new byte[Hash256.Size]];

        using ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await handler.HandleAsync(new(hashes, ToBitArray(requestedMask)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data?.Select(entry => (ReferenceEquals(entry?.BlobCells?[0], cell), ReferenceEquals(entry?.Proofs?[0], proof))),
                serves ? Is.EqualTo(new[] { (true, true), (true, true) }) : Is.Null, "the arranged cell and proof in each entry");
            Assert.That(CounterDeltas(), Is.EqualTo(serves ? (2, 2, 1, 0) : (2, 0, 0, 1)), "counter deltas: total, in pool, success, failure");
            txPool.ReceivedWithAnyArgs(serves ? 1 : 0).TryGetBlobCellsAndProofsV1(default!, default, default!, default!, default!);
            txPool.Received(serves ? 1 : 0).TryGetBlobCellsAndProofsV1(hashes, requestedMask, Arg.Any<BlobCellMask[]>(), Arg.Any<byte[][]?[]>(), Arg.Any<byte[][]?[]>());
            syncingInfo.Received(1).GetFullInfo();
            syncingInfo.DidNotReceive().IsSyncing();
        }
    }

    [Test]
    public async Task HandleAsync_should_reuse_immutable_pool_cells_and_proofs()
    {
        ITxPool txPool = Substitute.For<ITxPool>();
        BlobCellMask requestedMask = BlobCellMask.FromIndices([3]);
        byte[] cell = new byte[Ckzg.BytesPerCell];
        byte[] proof = new byte[Ckzg.BytesPerProof];
        ReturnFromPool(txPool, requestedMask, requestedMask, [cell], [proof]);
        // The legacy constructor: no sync service.
        GetBlobsHandlerV4 handler = new(txPool);
        GetBlobsHandlerV4Request request = new([new byte[Hash256.Size]], ToBitArray(requestedMask));

        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await handler.HandleAsync(request);

        using BlobsV4DirectResponse response = (BlobsV4DirectResponse)result.Data!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response[0]!.BlobCells![0], Is.SameAs(cell));
            Assert.That(response[0]!.Proofs![0], Is.SameAs(proof));
        }
    }

    [Test]
    public async Task HandleAsync_should_not_count_known_blob_without_available_cells_as_pool_hit()
    {
        Metrics.GetBlobsRequestsTotal = 0;
        Metrics.GetBlobsRequestsInBlobpoolTotal = 0;
        Metrics.GetBlobsRequestsSuccessTotal = 0;
        Metrics.GetBlobsRequestsFailureTotal = 0;

        ITxPool txPool = Substitute.For<ITxPool>();
        BlobCellMask requestedMask = BlobCellMask.FromIndices([3]);
        ReturnFromPool(txPool, requestedMask, BlobCellMask.Empty, [], []);
        GetBlobsHandlerV4 handler = new(txPool, CreateSyncingInfo(SyncStatus.None, SyncingResult.NotSyncing));
        GetBlobsHandlerV4Request request = new([new byte[Hash256.Size]], ToBitArray(requestedMask));

        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await handler.HandleAsync(request);

        using BlobsV4DirectResponse response = (BlobsV4DirectResponse)result.Data!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response[0], Is.Not.Null);
            Assert.That(Metrics.GetBlobsRequestsInBlobpoolTotal, Is.Zero);
            Assert.That(Metrics.GetBlobsRequestsSuccessTotal, Is.Zero);
            Assert.That(Metrics.GetBlobsRequestsFailureTotal, Is.EqualTo(1));
        }
    }

    [Test]
    public void Public_api_should_preserve_legacy_constructors()
    {
        ConstructorInfo custodyConstructor = typeof(EngineRpcModule).GetConstructors()
            .Single(static constructor => constructor.GetParameters().Any(static parameter => parameter.ParameterType == typeof(IBlobCustodyTracker))
                && constructor.GetParameters().All(static parameter => parameter.ParameterType != typeof(PayloadTransactionCountGuard)));
        Type[] legacyEngineParameters = custodyConstructor.GetParameters()
            .Where(static parameter => parameter.ParameterType != typeof(IBlobCustodyTracker))
            .Select(static parameter => parameter.ParameterType)
            .ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(typeof(GetBlobsHandlerV4).GetConstructor([typeof(ITxPool)]), Is.Not.Null);
            Assert.That(typeof(EngineRpcModule).GetConstructor(legacyEngineParameters), Is.Not.Null);
        }
    }

    /// <summary>A sync service whose <see cref="IEthSyncingInfo.SyncStatus"/> is <paramref name="liveMode"/> and whose report is <paramref name="snapshot"/>.</summary>
    private static IEthSyncingInfo CreateSyncingInfo(SyncStatus liveMode, SyncingResult snapshot)
    {
        IEthSyncingInfo syncingInfo = Substitute.For<IEthSyncingInfo>();
        syncingInfo.SyncStatus.Returns(liveMode);
        syncingInfo.GetFullInfo().Returns(snapshot);
        return syncingInfo;
    }

    private static SyncingResult Syncing(ulong currentBlock, ulong highestBlock, SyncStatus syncStatus) =>
        new() { IsSyncing = true, CurrentBlock = currentBlock, HighestBlock = highestBlock, SyncStatus = syncStatus };

    private (int Total, int InPool, int Success, int Failure) CounterDeltas() =>
        (Metrics.GetBlobsRequestsTotal - _getBlobsRequestsTotal, Metrics.GetBlobsRequestsInBlobpoolTotal - _getBlobsRequestsInBlobpoolTotal,
            Metrics.GetBlobsRequestsSuccessTotal - _getBlobsRequestsSuccessTotal, Metrics.GetBlobsRequestsFailureTotal - _getBlobsRequestsFailureTotal);

    /// <summary>Makes <paramref name="txPool"/> return the given cells and proofs for every requested blob.</summary>
    private static void ReturnFromPool(ITxPool txPool, BlobCellMask requestedMask, BlobCellMask availableMask, byte[][] cells, byte[][] proofs) =>
        txPool.TryGetBlobCellsAndProofsV1(Arg.Any<byte[][]>(), requestedMask, Arg.Any<BlobCellMask[]>(), Arg.Any<byte[][]?[]>(), Arg.Any<byte[][]?[]>())
            .Returns(call =>
            {
                byte[][] hashes = call.ArgAt<byte[][]>(0);
                for (int i = 0; i < hashes.Length; i++)
                {
                    call.ArgAt<BlobCellMask[]>(2)[i] = availableMask;
                    call.ArgAt<byte[][]?[]>(3)[i] = cells;
                    call.ArgAt<byte[][]?[]>(4)[i] = proofs;
                }

                return hashes.Length;
            });

    private static BitArray ToBitArray(BlobCellMask mask)
    {
        BitArray result = new(BlobCellMask.CellCount);
        foreach (int index in mask.EnumerateSetBits())
        {
            result.Set(index, true);
        }

        return result;
    }
}
