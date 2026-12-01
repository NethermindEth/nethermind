// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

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
        Metrics.GetBlobsRequestsTotal = 0;
        Metrics.GetBlobsRequestsSuccessTotal = 0;
        Metrics.GetBlobsRequestsFailureTotal = 0;

        // Behind the head: parameter validation still comes first.
        GetBlobsHandlerV4 handler = CreateHandler(Substitute.For<ITxPool>(), SyncMode.Full, isSyncing: true);
        BlobCellMask requestedMask = BlobCellMask.FromIndices([0]);
        GetBlobsHandlerV4Request request = new([null!, [1]], ToBitArray(requestedMask));

        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await handler.HandleAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(result.Data, Is.Null);
            Assert.That(Metrics.GetBlobsRequestsTotal, Is.Zero);
            Assert.That(Metrics.GetBlobsRequestsSuccessTotal, Is.Zero);
            Assert.That(Metrics.GetBlobsRequestsFailureTotal, Is.Zero);
        }
    }

    [Test]
    public async Task HandleAsync_should_return_top_level_null_when_node_is_syncing()
    {
        Metrics.GetBlobsRequestsTotal = 0;
        Metrics.GetBlobsRequestsSuccessTotal = 0;
        Metrics.GetBlobsRequestsFailureTotal = 0;

        IEthSyncingInfo syncingInfo = Substitute.For<IEthSyncingInfo>();
        syncingInfo.IsSyncing().Returns(true);
        ITxPool txPool = Substitute.For<ITxPool>();
        GetBlobsHandlerV4 handler = new(txPool, syncingInfo);
        GetBlobsHandlerV4Request request = new([new byte[Hash256.Size]], ToBitArray(BlobCellMask.FromIndices([0])));

        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await handler.HandleAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Null);
            Assert.That(Metrics.GetBlobsRequestsTotal, Is.EqualTo(1));
            Assert.That(Metrics.GetBlobsRequestsSuccessTotal, Is.Zero);
            Assert.That(Metrics.GetBlobsRequestsFailureTotal, Is.EqualTo(1));
            txPool.DidNotReceiveWithAnyArgs().TryGetBlobCellsAndProofsV1(default!, default, default!, default!, default!);
        }
    }

    [TestCase(SyncMode.StateNodes | SyncMode.FastHeaders, true, false)]
    [TestCase(SyncMode.Full, true, false)]
    [TestCase(SyncMode.WaitingForBlock | SyncMode.FastBodies, true, true)]
    [TestCase(SyncMode.WaitingForBlock | SyncMode.FastReceipts, true, true)]
    [TestCase(SyncMode.WaitingForBlock, false, true)]
    [TestCase(SyncMode.WaitingForBlock, true, true)]
    [TestCase(SyncMode.Disconnected, false, true)]
    [TestCase(SyncMode.Disconnected, true, false)]
    public async Task HandleAsync_should_return_null_only_while_behind_head(SyncMode syncMode, bool isSyncing, bool serves)
    {
        ITxPool txPool = Substitute.For<ITxPool>();
        BlobCellMask requestedMask = BlobCellMask.FromIndices([3]);
        byte[] cell = new byte[Ckzg.BytesPerCell];
        byte[] proof = new byte[Ckzg.BytesPerProof];
        ReturnFromPool(txPool, requestedMask, requestedMask, [cell], [proof]);
        GetBlobsHandlerV4 handler = CreateHandler(txPool, syncMode, isSyncing);
        byte[][] hashes = [new byte[Hash256.Size], new byte[Hash256.Size]];

        using ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await handler.HandleAsync(new(hashes, ToBitArray(requestedMask)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data?.Select(entry => (ReferenceEquals(entry?.BlobCells?[0], cell), ReferenceEquals(entry?.Proofs?[0], proof))),
                serves ? Is.EqualTo(new[] { (true, true), (true, true) }) : Is.Null, "the arranged cell and proof in each entry");
            Assert.That((Metrics.GetBlobsRequestsTotal - _getBlobsRequestsTotal, Metrics.GetBlobsRequestsInBlobpoolTotal - _getBlobsRequestsInBlobpoolTotal,
                    Metrics.GetBlobsRequestsSuccessTotal - _getBlobsRequestsSuccessTotal, Metrics.GetBlobsRequestsFailureTotal - _getBlobsRequestsFailureTotal),
                Is.EqualTo(serves ? (2, 2, 1, 0) : (2, 0, 0, 1)), "counter deltas: total, in pool, success, failure");
            txPool.ReceivedWithAnyArgs(serves ? 1 : 0).TryGetBlobCellsAndProofsV1(default!, default, default!, default!, default!);
            txPool.Received(serves ? 1 : 0).TryGetBlobCellsAndProofsV1(hashes, requestedMask, Arg.Any<BlobCellMask[]>(), Arg.Any<byte[][]?[]>(), Arg.Any<byte[][]?[]>());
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
        GetBlobsHandlerV4 handler = CreateHandler(txPool);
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

    private static GetBlobsHandlerV4 CreateHandler(ITxPool txPool, SyncMode syncMode = SyncMode.None, bool isSyncing = false)
    {
        IEthSyncingInfo syncingInfo = Substitute.For<IEthSyncingInfo>();
        syncingInfo.SyncMode.Returns(syncMode);
        syncingInfo.IsSyncing().Returns(isSyncing);
        return new GetBlobsHandlerV4(txPool, syncingInfo);
    }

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
