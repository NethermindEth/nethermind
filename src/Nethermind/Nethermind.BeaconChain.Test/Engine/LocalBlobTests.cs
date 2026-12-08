// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.DataAvailability;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.Sync;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using NSubstitute;

namespace Nethermind.BeaconChain.Test.Engine;

public class LocalBlobTests
{
    [Test]
    public async Task Import_uses_local_blobs_before_waiting_for_the_network([Values] bool validSignature)
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create(blobCount: 1);
        IEngineRpcModule engine = Substitute.For<IEngineRpcModule>();
        EngineTests.ConfigureEngine(engine, () => Task.FromResult(new PayloadStatusV1 { Status = PayloadStatus.Valid }));
        DataColumnKzgFixture.BlobFixture blob = DataColumnKzgFixture.BuildBlob(0x10);
        engine.engine_getBlobsV2(Arg.Any<byte[][]>()).Returns(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(
            [new(DataColumnKzgFixture.MakeBlob(0x10), [.. Enumerable.Range(0, 128).Select(index => DataColumnKzgFixture.ProofAt(blob, index).AsSpan().ToArray())])]));
        BeaconChainConfig config = new() { Discv5Port = 0 };
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = new(db, chain.Spec);
        await using BeaconDiscovery discovery = BeaconTestServices.CreateBeaconDiscovery(config, chain.Spec, store, new RangeSyncTests.FixedIPResolver(System.Net.IPAddress.Loopback), Timestamper.Default, LimboLogs.Instance);
        discovery.CreateDiscv5Services(System.Net.IPAddress.Loopback);
        DataColumnSidecarPool pool = BeaconTestServices.CreateDataColumnSidecarPool();
        NodeColumnCustody custody = new(discovery.LocalCustody.NodeId, config.CustodyGroupCount);
        BlockImporterFactory factory = BeaconTestServices.CreateBlockImporterFactory(chain.Spec, store, chain.Pubkeys, TestEngineDriver.Create(EngineTests.CreateDetector(engine, out _), custody: custody),
            config, LimboLogs.Instance, pool, chain.ClockAtSlot(1), committees: BeaconTestServices.CreateCommitteeCacheLru(), new DiscoveryNodeCustodySource(discovery));
        IBlockImporter importer = factory.Create(new ForkedBeaconState.OfFulu(chain.AnchorState), new ForkedSignedBeaconBlock.OfFulu(chain.AnchorBlock), chain.AnchorRoot);
        if (!validSignature) chain.Block.Signature = default;

        BlockImportResult result = importer.ImportRequested(new ForkedSignedBeaconBlock.OfFulu(chain.Block), chain.BlockRoot);

        Assert.That(result, Is.EqualTo(validSignature ? BlockImportResult.Imported : BlockImportResult.Invalid));
        await engine.Received(validSignature ? 1 : 0).engine_getBlobsV2(Arg.Any<byte[][]>());
        for (ulong column = 0; column < 128; column++)
            Assert.That(pool.TryGet(chain.BlockRoot, column, out _), Is.EqualTo(validSignature && custody.SampledColumns.Contains(column)));
    }

    [Test]
    public async Task Local_blobs_become_verified_columns_and_release_the_engine_response([Values(0, 1, 2, 3)] int fault, [Values(4UL, 128UL)] ulong groups)
    {
        ImportableBlobBlock block = ImportableBlobBlock.Create(blobCount: 1);
        byte seed = fault == 1 ? (byte)0x20 : (byte)0x10;
        DataColumnKzgFixture.BlobFixture blob = DataColumnKzgFixture.BuildBlob(seed);
        using OwnedResponse response = new()
        {
            fault == 2 ? null : new BlobAndProofV2(DataColumnKzgFixture.MakeBlob(seed),
                [.. Enumerable.Range(0, fault == 3 ? 127 : 128).Select(index => DataColumnKzgFixture.ProofAt(blob, index).AsSpan().ToArray())]),
        };
        IEngineRpcModule engine = Substitute.For<IEngineRpcModule>();
        engine.engine_getBlobsV2(Arg.Any<byte[][]>()).Returns(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(response));
        ExternalClDetector detector = EngineTests.CreateDetector(engine, out _);
        NodeColumnCustody custody = new(Hash256.Zero, groups);
        EngineDriver driver = TestEngineDriver.Create(detector, custody: custody);

        DataColumnSidecar[] columns = await driver.GetLocalColumns(block.Block);

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(response.Disposed, Is.True);
        Assert.That(detector.IsExternalClDetected, Is.False);
        Assert.That(columns.Select(column => column.Index), Is.EqualTo(fault == 0 ? custody.SampledColumns : []));
        foreach (DataColumnSidecar column in columns)
        {
            Assert.That(DataColumnSidecarVerifier.VerifyInclusionProof(column), Is.True);
            Assert.That(DataColumnSidecar.Encode(column), Is.EqualTo(DataColumnSidecar.Encode(block.Columns[column.Index])));
        }
    }

    [Test]
    public async Task Slow_local_blob_retrieval_is_bounded_and_its_late_response_is_disposed([Values] bool blocksSynchronously)
    {
        ImportableBlobBlock block = ImportableBlobBlock.Create(blobCount: 1);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using OwnedResponse response = [];
        IEngineRpcModule engine = Substitute.For<IEngineRpcModule>();
        engine.engine_getBlobsV2(Arg.Any<byte[][]>()).Returns(_ =>
        {
            started.TrySetResult();
            return blocksSynchronously ? Task.FromResult(completion.Task.GetAwaiter().GetResult()) : completion.Task;
        });
        ExternalClDetector detector = EngineTests.CreateDetector(engine, out _);
        EngineDriver driver = TestEngineDriver.Create(detector, custody: new NodeColumnCustody(Hash256.Zero, 4), localColumnsTimeout: TimeSpan.Zero);
        Task<DataColumnSidecar[]> lookup = Task.Run(() => driver.GetLocalColumns(block.Block));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await lookup.WaitAsync(TimeSpan.FromSeconds(5)), Is.Empty);
                Assert.That(await driver.GetLocalColumns(block.Block).WaitAsync(TimeSpan.FromSeconds(5)), Is.Empty);
            }
            _ = engine.Received(1).engine_getBlobsV2(Arg.Any<byte[][]>());
            Assert.That(detector.WaitForEmbeddedCallsAsync().IsCompleted, Is.False, "shutdown must still drain the timed-out call");
        }
        finally
        {
            completion.TrySetResult(ResultWrapper<IReadOnlyList<BlobAndProofV2?>?>.Success(response));
            await lookup.WaitAsync(TimeSpan.FromSeconds(5));
            await detector.WaitForEmbeddedCallsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.That(response.Disposed, Is.True);
    }

    [TestCase(new ulong[] { 0, 1, 31, 63 }, -1, false, TestName = "LocalBlobColumns_multi_blob_systematic_columns_match_expected")]
    [TestCase(new ulong[] { 0, 1, 31, 63 }, -1, true, TestName = "LocalBlobColumns_multi_blob_systematic_rejects_non_canonical_blob")]
    [TestCase(new ulong[] { 0, 63, 64, 127 }, -1, false, TestName = "LocalBlobColumns_multi_blob_mixed_columns_match_expected")]
    [TestCase(new ulong[] { 0, 63, 64, 127 }, 2, false, TestName = "LocalBlobColumns_multi_blob_mixed_rejects_tampered_proof")]
    public void LocalBlobColumns_multi_blob_handles_systematic_and_extended_columns(ulong[] sampledColumns, int tamperedBlobIndex, bool nonCanonicalBlob)
    {
        const int blobCount = 4;
        ImportableBlobBlock block = ImportableBlobBlock.Create(blobCount: blobCount);
        BlobAndProofV2[] blobs = new BlobAndProofV2[blobCount];
        for (int b = 0; b < blobCount; b++)
        {
            byte seed = (byte)(0x10 * (b + 1));
            DataColumnKzgFixture.BlobFixture fixture = DataColumnKzgFixture.BuildBlob(seed);
            byte[] rawBlob = DataColumnKzgFixture.MakeBlob(seed);
            byte[][] proofs = [.. Enumerable.Range(0, 128).Select(index => DataColumnKzgFixture.ProofAt(fixture, index).AsSpan().ToArray())];
            if (b == tamperedBlobIndex)
            {
                proofs[sampledColumns[^1]][0] ^= 0xFF;
            }

            if (nonCanonicalBlob && b == blobCount - 1)
            {
                // Non-canonical field element in an unsampled systematic cell (cell 10).
                rawBlob[10 * CkzgLib.Ckzg.BytesPerCell] = 0xFF;
            }

            blobs[b] = new BlobAndProofV2(rawBlob, proofs);
        }

        DataColumnSidecar[] columns = LocalBlobColumns.Create(block.Block, blobs, sampledColumns);

        bool expectValid = tamperedBlobIndex < 0 && !nonCanonicalBlob;
        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(columns, Has.Length.EqualTo(expectValid ? sampledColumns.Length : 0));
        if (expectValid)
        {
            for (int i = 0; i < sampledColumns.Length; i++)
            {
                Assert.That(DataColumnSidecar.Encode(columns[i]), Is.EqualTo(DataColumnSidecar.Encode(block.Columns[sampledColumns[i]])));
            }
        }
    }

    private sealed class OwnedResponse : List<BlobAndProofV2?>, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
