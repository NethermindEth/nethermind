// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Memory;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Test;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Merge.Plugin.Test;

public partial class EngineModuleTests
{
    [TestCase(1, ErrorCodes.InvalidParams)]
    [TestCase(2, MergeErrorCodes.UnsupportedFork)]
    public async Task NewPayload_should_decline_post_cancun(int version, int expectedErrorCode)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        ExecutionPayload executionPayload = await CreateBlockRequest(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD, withdrawals: []);

        ResultWrapper<PayloadStatusV1> result = version == 1
            ? await rpcModule.engine_newPayloadV1(executionPayload)
            : await rpcModule.engine_newPayloadV2(executionPayload);

        Assert.That(result.ErrorCode, Is.EqualTo(expectedErrorCode));
    }

    [TestCaseSource(nameof(CancunFieldsTestSource))]
    public async Task<int> NewPayloadV2_should_decline_pre_cancun_with_cancun_fields(ulong? blobGasUsed, ulong? excessBlobGas, Hash256? parentBlockBeaconRoot)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Shanghai.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        ExecutionPayload executionPayload = await CreateBlockRequest(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD, withdrawals: [],
                blobGasUsed: blobGasUsed, excessBlobGas: excessBlobGas, parentBeaconBlockRoot: parentBlockBeaconRoot);

        ResultWrapper<PayloadStatusV1> result = await rpcModule.engine_newPayloadV2(executionPayload);

        return result.ErrorCode;
    }

    [Test]
    public async Task NewPayloadV3_should_decline_pre_cancun_payloads()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Shanghai.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        ExecutionPayloadV3 executionPayload = await CreateBlockRequestV3(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD, withdrawals: [], blobGasUsed: 0, excessBlobGas: 0);

        ResultWrapper<PayloadStatusV1> result = await rpcModule.engine_newPayloadV3(executionPayload, [], executionPayload.ParentBeaconBlockRoot);

        Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
    }

    [Test]
    public async Task NewPayloadV3_pre_cancun_with_missing_blob_fields_returns_invalid_params([Values] bool omit)
    {
        (JsonRpcService jsonRpcService, JsonRpcContext context, EthereumJsonSerializer serializer, ExecutionPayloadV3 executionPayload, MergeTestBlockchain chain)
            = await PreparePayloadRequestEnv(Shanghai.Instance);
        using MergeTestBlockchain disposeChain = chain;

        JsonObject payload = serializer.Deserialize<JsonObject>(serializer.Serialize(executionPayload))!;
        foreach (string field in (string[])["blobGasUsed", "excessBlobGas"])
        {
            if (omit)
                payload.Remove(field);
            else
                payload[field] = null;
        }

        JsonRpcRequest request = RpcTest.BuildJsonRequest(nameof(IEngineRpcModule.engine_newPayloadV3), serializer.Serialize(payload), "[]", null);

        using JsonRpcResponse response = await jsonRpcService.SendRequestAsync(request, context);
        Error error = RpcTest.AssertError(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(error.Message, Is.EqualTo("blobGasUsed must be set"));
        }
    }

    [Test]
    public async Task GetPayloadV3_should_decline_pre_cancun_payloads()
    {
        (IEngineRpcModule rpcModule, string? payloadId, _, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Shanghai.Instance);
        using MergeTestBlockchain disposeChain = chain;
        ResultWrapper<GetPayloadV3Result?> getPayloadResult =
            await rpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!));
        Assert.That(getPayloadResult.ErrorCode,
            Is.EqualTo(MergeErrorCodes.UnsupportedFork));
    }

    [Test]
    public async Task GetPayloadV2_should_decline_post_cancun_payloads()
    {
        (IEngineRpcModule rpcModule, string? payloadId, _, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance);
        using MergeTestBlockchain disposeChain = chain;
        ResultWrapper<GetPayloadV2Result?> getPayloadResult =
            await rpcModule.engine_getPayloadV2(Bytes.FromHexString(payloadId!));
        Assert.That(getPayloadResult.ErrorCode,
            Is.EqualTo(MergeErrorCodes.UnsupportedFork));
    }

    [Test]
    public async Task GetPayloadV3_should_fail_on_unknown_payload() =>
        await GetPayload_should_fail_on_unknown_payload(3);

    [Test]
    public async Task GetPayloadV3_should_return_all_the_blobs([Values(0, 1, 2, 3, 4)] int blobTxCount, [Values(true, false)] bool oneBlobPerTx)
    {
        (IEngineRpcModule rpcModule, string? payloadId, _, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, blobTxCount, oneBlobPerTx: oneBlobPerTx);
        using MergeTestBlockchain disposeChain = chain;
        ResultWrapper<GetPayloadV3Result?> result = await rpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!));
        BlobsBundleV1 getPayloadResultBlobsBundle = result.Data!.BlobsBundle!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.ExecutionPayload.BlobGasUsed, Is.EqualTo(BlobGasCalculator.CalculateBlobGas(blobTxCount)));
            Assert.That(getPayloadResultBlobsBundle.Blobs!.Length, Is.EqualTo(blobTxCount));
            Assert.That(getPayloadResultBlobsBundle.Commitments!.Length, Is.EqualTo(blobTxCount));
            Assert.That(getPayloadResultBlobsBundle.Proofs!.Length, Is.EqualTo(blobTxCount));
        }
        ShardBlobNetworkWrapper wrapper = new(getPayloadResultBlobsBundle.Blobs,
            getPayloadResultBlobsBundle.Commitments, [.. getPayloadResultBlobsBundle.Proofs.SelectMany(static proof => proof)], ProofVersion.V0);
        Assert.That(IBlobProofsManager.For(ProofVersion.V0).ValidateProofs(wrapper), Is.True);
    }

    [TestCase(false, PayloadStatus.Valid)]
    [TestCase(true, PayloadStatus.Invalid)]
    public virtual async Task NewPayloadV3_should_decline_mempool_encoding(bool inMempoolForm, string expectedPayloadStatus)
    {
        (IEngineRpcModule rpcModule, string? payloadId, MempoolTransaction[] transactions, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, 1);
        using MergeTestBlockchain disposeChain = chain;

        ExecutionPayloadV3 payload = (await rpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        payload.Transactions = transactions.Select(tx => inMempoolForm
            ? MempoolTxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping)
            : TxDecoder.Instance.Encode(tx.Transaction, RlpBehaviors.SkipTypedWrapping)).ToArray();
        Hash256[] blobVersionedHashes = transactions.SelectMany(tx => tx.BlobVersionedHashes ?? []).Select(h => new Hash256(h!)).ToArray();

        ResultWrapper<PayloadStatusV1> result = await rpcModule.engine_newPayloadV3(payload, blobVersionedHashes, payload.ParentBeaconBlockRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.None));
            Assert.That(result.Data.Status, Is.EqualTo(expectedPayloadStatus));
        }
    }

    [TestCase(false, PayloadStatus.Syncing)]
    [TestCase(true, PayloadStatus.Invalid)]
    public virtual async Task NewPayloadV3_should_decline_incorrect_blobgasused(bool isBlobGasUsedBroken, string expectedPayloadStatus)
    {
        (IEngineRpcModule prevRpcModule, string? payloadId, MempoolTransaction[] transactions, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, 1);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await prevRpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        if (isBlobGasUsedBroken)
        {
            payload.BlobGasUsed += 1;
        }

        payload.ParentHash = TestItem.KeccakA;
        payload.BlockNumber = 2;
        Block? b = payload.TryGetBlock().Data;
        payload.BlockHash = b!.CalculateHash();

        Hash256[] blobVersionedHashes = transactions.SelectMany(static tx => tx.BlobVersionedHashes ?? []).Select(static h => new Hash256(h!)).ToArray();
        ResultWrapper<PayloadStatusV1> result = await prevRpcModule.engine_newPayloadV3(payload, blobVersionedHashes, payload.ParentBeaconBlockRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.None));
            Assert.That(result.Data.Status, Is.EqualTo(expectedPayloadStatus));
        }
    }

    [Test]
    public async Task NewPayloadV3_WrongBlockNumber_BlockIsRejectedWithCorrectErrorMessage()
    {
        (IEngineRpcModule prevRpcModule, string? payloadId, MempoolTransaction[] transactions, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, 1);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await prevRpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        payload.BlockNumber = 2;
        Block? b = payload.TryGetBlock().Data;
        payload.BlockHash = b!.CalculateHash();

        Hash256[] blobVersionedHashes = transactions.SelectMany(static tx => tx.BlobVersionedHashes ?? []).Select(static h => new Hash256(h!)).ToArray();
        ResultWrapper<PayloadStatusV1> result = await prevRpcModule.engine_newPayloadV3(payload, blobVersionedHashes, payload.ParentBeaconBlockRoot);

        AssertInvalidNewPayload(result, expectedValidationErrorPrefix: "InvalidBlockNumber");
    }

    private static void AssertInvalidNewPayload(ResultWrapper<PayloadStatusV1> result, string expectedValidationErrorPrefix)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.None));
            Assert.That(result.Data.Status, Is.EqualTo("INVALID"));
            Assert.That(result.Data.ValidationError, Does.StartWith(expectedValidationErrorPrefix));
        }
    }

    [Test]
    public async Task NewPayloadV3_WrongStateRoot_CorrectErrorIsReturnedAfterProcessing()
    {
        (IEngineRpcModule prevRpcModule, string? payloadId, MempoolTransaction[] transactions, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, 1);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await prevRpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        payload.StateRoot = Keccak.Zero;
        Block? b = payload.TryGetBlock().Data;
        payload.BlockHash = b!.CalculateHash();

        Hash256[] blobVersionedHashes = transactions.SelectMany(static tx => tx.BlobVersionedHashes ?? []).Select(static h => new Hash256(h!)).ToArray();
        ResultWrapper<PayloadStatusV1> result = await prevRpcModule.engine_newPayloadV3(payload, blobVersionedHashes, payload.ParentBeaconBlockRoot);

        AssertInvalidNewPayload(result, expectedValidationErrorPrefix: "InvalidStateRoot");
    }

    [Test]
    public async Task NewPayloadV3_UnsupportedTxType_BlockIsRejectedWithCorrectErrorMessage()
    {
        (IEngineRpcModule prevRpcModule, string? payloadId, MempoolTransaction[] transactions, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, 1);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await prevRpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        Block? b = payload.TryGetBlock().Data;
        byte[] txRlp = TxDecoder.Instance.EncodeTx(payload.TryGetTransactions().Data![0], RlpBehaviors.SkipTypedWrapping);
        txRlp[0] = 100; // set TxType to 100
        payload.Transactions = [txRlp];
        payload.BlockHash = b!.CalculateHash();

        Hash256[] blobVersionedHashes = transactions.SelectMany(static tx => tx.BlobVersionedHashes ?? []).Select(static h => new Hash256(h!)).ToArray();
        ResultWrapper<PayloadStatusV1> result = await prevRpcModule.engine_newPayloadV3(payload, blobVersionedHashes, payload.ParentBeaconBlockRoot);

        AssertInvalidNewPayload(result, expectedValidationErrorPrefix: "Transaction 0 is not valid");
    }

    [Test]
    public async Task NewPayloadV3_EmptyRlpListTransaction_IsRejectedAsInvalid()
    {
        (IEngineRpcModule prevRpcModule, string? payloadId, MempoolTransaction[] transactions, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, 1);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await prevRpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        payload.Transactions = [[0xC0]];

        Hash256[] blobVersionedHashes = transactions.SelectMany(static tx => tx.BlobVersionedHashes ?? []).Select(static h => new Hash256(h!)).ToArray();
        ResultWrapper<PayloadStatusV1> result = await prevRpcModule.engine_newPayloadV3(payload, blobVersionedHashes, payload.ParentBeaconBlockRoot);

        AssertInvalidNewPayload(result, expectedValidationErrorPrefix: "Transaction 0 is not valid");
    }

    [Test]
    public async Task NewPayloadV3_rejects_more_transactions_than_parent_gas_limit_allows_before_decoding(
        [Values(null, "withdrawals", "blobGasUsed", "excessBlobGas", "blobVersionedHashes", "parentBeaconBlockRoot")] string? missingField)
    {
        (IEngineRpcModule rpcModule, string? payloadId, _, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, 0);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await rpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;
        ulong parentGasLimit = chain.BlockTree.FindHeader(payload.ParentHash)!.GasLimit;

        // Undecodable entries: had they been decoded, the error would name transaction 0.
        payload.Transactions = Enumerable.Repeat(new byte[] { 0xC0 }, (int)(parentGasLimit / 5_000)).ToArray();
        payload.GasLimit = ulong.MaxValue;

        switch (missingField)
        {
            case "withdrawals": payload.Withdrawals = null; break;
            case "blobGasUsed": payload.BlobGasUsed = null; break;
            case "excessBlobGas": payload.ExcessBlobGas = null; break;
        }

        ResultWrapper<PayloadStatusV1> result = await rpcModule.engine_newPayloadV3(payload,
            missingField == "blobVersionedHashes" ? null! : [],
            missingField == "parentBeaconBlockRoot" ? null : payload.ParentBeaconBlockRoot);

        if (missingField is null)
        {
            using (Assert.EnterMultipleScope())
            {
                AssertInvalidNewPayload(result, expectedValidationErrorPrefix: "Transaction count");
                // The parent is the terminal PoW block.
                Assert.That(result.Data.LatestValidHash, Is.EqualTo(Keccak.Zero));
            }
        }
        else
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
        }
    }

    [Test]
    public async Task NewPayloadV3_should_decline_null_blobversionedhashes()
    {
        (JsonRpcService jsonRpcService, JsonRpcContext context, EthereumJsonSerializer serializer, ExecutionPayloadV3 executionPayload, MergeTestBlockchain chain)
            = await PreparePayloadRequestEnv();
        using MergeTestBlockchain disposeChain = chain;

        string executionPayloadString = serializer.Serialize(executionPayload);

        JsonRpcRequest request = RpcTest.BuildJsonRequest(nameof(IEngineRpcModule.engine_newPayloadV3), executionPayloadString, null!);
        JsonRpcErrorResponse? response = (await jsonRpcService.SendRequestAsync(request, context)) as JsonRpcErrorResponse;
#pragma warning disable NUnit2045 // The nullable value must be checked before accessing its contents.
        Assert.That(response?.Error, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(response!.Error!.Code, Is.EqualTo(ErrorCodes.InvalidParams));
    }

    [TestCase(0, TestName = "Without blob transactions")]
    [TestCase(1, TestName = "With a blob transaction")]
    public async Task NewPayloadV3_null_blobversionedhashes_returns_invalid_params(int blobTxCount)
    {
        (IEngineRpcModule rpcModule, string? payloadId, _, MergeTestBlockchain chain) = await BuildAndGetPayloadV3Result(Cancun.Instance, blobTxCount);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await rpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        ResultWrapper<PayloadStatusV1> result = await rpcModule.engine_newPayloadV3(payload, null!, payload.ParentBeaconBlockRoot);

        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
    }

    [Test]
    public async Task NewPayloadV3_invalidblockhash()
    {
        (JsonRpcService jsonRpcService, JsonRpcContext context, EthereumJsonSerializer _, ExecutionPayloadV3 _, MergeTestBlockchain chain)
            = await PreparePayloadRequestEnv();
        using MergeTestBlockchain disposeChain = chain;

        string requestStr = """
                            {"parentHash":"0xd6194b42ad579c195e9aaaf04692619f4de9c5fbdd6b58baaabe93384e834d25","feeRecipient":"0x0000000000000000000000000000000000000000","stateRoot":"0xfe1fa6bb862e4a5efd9ee8967b356d4f7b6205a437eeac8b0e625db3cb662018","receiptsRoot":"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421","logsBloom":"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000","prevRandao":"0xfaebfae9aef88ac8eba03decf329c8155991e07cb1a9dc6ac69e420550a45037","blockNumber":"0x1","gasLimit":"0x2fefd8","gasUsed":"0x0","timestamp":"0x1235","extraData":"0x4e65746865726d696e64","baseFeePerGas":"0x342770c0","blockHash":"0x0718890af079939b4aae6ac0ecaa94c633ad73e69e787f526f0d558043e8e2f1","transactions":[],"withdrawals":[{"index":"0x1","validatorIndex":"0x0","address":"0x0000000000000000000000000000000000000000","amount":"0x64"},{"index":"0x2","validatorIndex":"0x1","address":"0x0100000000000000000000000000000000000000","amount":"0x64"},{"index":"0x3","validatorIndex":"0x2","address":"0x0200000000000000000000000000000000000000","amount":"0x64"},{"index":"0x4","validatorIndex":"0x3","address":"0x0300000000000000000000000000000000000000","amount":"0x64"},{"index":"0x5","validatorIndex":"0x4","address":"0x0400000000000000000000000000000000000000","amount":"0x64"},{"index":"0x6","validatorIndex":"0x5","address":"0x0500000000000000000000000000000000000000","amount":"0x64"},{"index":"0x7","validatorIndex":"0x6","address":"0x0600000000000000000000000000000000000000","amount":"0x64"},{"index":"0x8","validatorIndex":"0x7","address":"0x0700000000000000000000000000000000000000","amount":"0x64"},{"index":"0x9","validatorIndex":"0x8","address":"0x0800000000000000000000000000000000000000","amount":"0x64"},{"index":"0xa","validatorIndex":"0x9","address":"0x0900000000000000000000000000000000000000","amount":"0x64"}],"excessBlobGas":"0x0"}
                            """;
        JsonRpcRequest request = RpcTest.BuildJsonRequest(nameof(IEngineRpcModule.engine_newPayloadV3), requestStr, "[]", "0x169630f535b4a41330164c6e5c92b1224c0c407f582d407d0ac3d206cd32fd52");

        JsonRpcResponse rpcResponse = await jsonRpcService.SendRequestAsync(request, context);
        Assert.That(RpcTest.AssertError(rpcResponse).Code, Is.EqualTo(ErrorCodes.InvalidParams));
    }

    private async Task<(JsonRpcService jsonRpcService, JsonRpcContext context, EthereumJsonSerializer serializer, ExecutionPayloadV3 correctExecutionPayload, MergeTestBlockchain chain)>
            PreparePayloadRequestEnv(IReleaseSpec? releaseSpec = null)
    {
        MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: releaseSpec ?? Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        JsonRpcConfig jsonRpcConfig = new() { EnabledModules = new[] { ModuleType.Engine } };
        RpcModuleProvider moduleProvider = new(new RealFileSystem(), jsonRpcConfig, new EthereumJsonSerializer(), LimboLogs.Instance);
        moduleProvider.Register(new SingletonModulePool<IEngineRpcModule>(new SingletonFactory<IEngineRpcModule>(rpcModule), true));

        ExecutionPayloadV3 executionPayload = await CreateBlockRequestV3(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD, withdrawals: [], blobGasUsed: 0, excessBlobGas: 0, parentBeaconBlockRoot: TestItem.KeccakA);

        return (new(moduleProvider, LimboLogs.Instance, jsonRpcConfig, chain.Container.Resolve<GCKeeper>()), new(RpcEndpoint.Http), new(), executionPayload, chain);
    }

    [TestCaseSource(nameof(RequiredPayloadFieldsTestSource))]
    public async Task NewPayload_should_reject_null_or_missing_required_fields(int version, string field, bool omit, string expectedMessage)
    {
        IReleaseSpec releaseSpec = version switch { 3 => Cancun.Instance, 4 => Prague.Instance, _ => Amsterdam.Instance };
        (JsonRpcService jsonRpcService, JsonRpcContext context, EthereumJsonSerializer serializer, ExecutionPayloadV3 executionPayload, MergeTestBlockchain chain)
            = await PreparePayloadRequestEnv(releaseSpec);
        using MergeTestBlockchain disposeChain = chain;

        JsonObject payload = serializer.Deserialize<JsonObject>(serializer.Serialize(executionPayload))!;
        if (version >= EngineApiVersions.NewPayload.V5)
        {
            payload["blockAccessList"] = "0xc0";
            payload["slotNumber"] = "0x1";
        }

        // The control payload carries exactly this version's fields, so no other field is demanded.
        Assert.That(payload.Select(static p => p.Key), Is.EquivalentTo(RequiredPayloadFields(version).Select(static f => f.Field)));
        using (JsonRpcResponse controlResponse = await jsonRpcService.SendRequestAsync(BuildRequest(payload), context))
        {
            Assert.That(controlResponse is ResultWrapper<PayloadStatusV1> { Result.ResultType: ResultType.Success }, "the complete payload must pass parameter validation");
        }

        if (omit)
            payload.Remove(field);
        else
            payload[field] = null;

        using JsonRpcResponse response = await jsonRpcService.SendRequestAsync(BuildRequest(payload), context);
        Error error = RpcTest.AssertError(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(error.Message, Is.EqualTo(expectedMessage));
        }

        JsonRpcRequest BuildRequest(JsonObject executionPayloadJson)
        {
            List<object> parameters = [serializer.Serialize(executionPayloadJson), serializer.Serialize(Array.Empty<byte[]>()), TestItem.KeccakA.ToString()];
            if (version >= EngineApiVersions.NewPayload.V4) parameters.Add(serializer.Serialize(Array.Empty<byte[]>()));
            return RpcTest.BuildJsonRequest($"engine_newPayloadV{version}", [.. parameters]);
        }
    }

    private static IEnumerable<TestCaseData> RequiredPayloadFieldsTestSource()
    {
        foreach (int version in (int[])[EngineApiVersions.NewPayload.V3, EngineApiVersions.NewPayload.V4, EngineApiVersions.NewPayload.V5])
        {
            foreach ((string field, string nullError, string omittedError) in RequiredPayloadFields(version))
            {
                yield return new TestCaseData(version, field, false, nullError);
                yield return new TestCaseData(version, field, true, omittedError);
            }
        }
    }

    // Values the JSON binder itself refuses name the payload argument, as Geth does.
    private const string BindingError = "invalid argument 0";

    private static readonly (string Field, string NullError, string OmittedError)[] ExecutionPayloadV3Fields =
    [
        BaseField("parentHash"), BaseField("feeRecipient"), BaseField("stateRoot"), BaseField("receiptsRoot"),
        BaseField("logsBloom"), BaseField("prevRandao"), BaseField("blockNumber", BindingError), BaseField("gasLimit", BindingError),
        BaseField("gasUsed", BindingError), BaseField("timestamp", BindingError), BaseField("extraData"),
        BaseField("baseFeePerGas", BindingError), BaseField("blockHash"), BaseField("transactions", BindingError),
        ForkField("withdrawals", "Withdrawals must be set"),
        ForkField("blobGasUsed", "Blob gas used must be set"),
        ForkField("excessBlobGas", "Excess blob gas must be set")
    ];

    private static readonly (string Field, string NullError, string OmittedError)[] ExecutionPayloadV4Fields =
    [
        .. ExecutionPayloadV3Fields,
        ForkField("blockAccessList", "Block access list must be set"),
        ForkField("slotNumber", "Slot number must be set")
    ];

    private static (string Field, string NullError, string OmittedError)[] RequiredPayloadFields(int newPayloadVersion) =>
        newPayloadVersion >= EngineApiVersions.NewPayload.V5 ? ExecutionPayloadV4Fields : ExecutionPayloadV3Fields;

    private static (string, string, string) BaseField(string field, string? nullError = null)
    {
        string error = $"{field} must be set";
        return (field, nullError ?? error, error);
    }

    private static (string, string, string) ForkField(string field, string error) => (field, error, error);

    [Test]
    public async Task NewPayloadV3_should_decline_empty_fields()
    {
        (JsonRpcService jsonRpcService, JsonRpcContext context, EthereumJsonSerializer serializer, ExecutionPayloadV3 executionPayload, MergeTestBlockchain chain)
            = await PreparePayloadRequestEnv();
        using MergeTestBlockchain disposeChain = chain;

        string executionPayloadString = serializer.Serialize(executionPayload);
        string blobsString = serializer.Serialize(Array.Empty<byte[]>());
        string parentBeaconBlockRootString = TestItem.KeccakA.ToString();

        {
            JsonObject executionPayloadAsJObject = serializer.Deserialize<JsonObject>(executionPayloadString)!;
            JsonRpcRequest request = RpcTest.BuildJsonRequest(nameof(IEngineRpcModule.engine_newPayloadV3), serializer.Serialize(executionPayloadAsJObject), blobsString, parentBeaconBlockRootString);
            JsonRpcResponse response = await jsonRpcService.SendRequestAsync(request, context);
            Assert.That(response, Is.InstanceOf<ResultWrapper<PayloadStatusV1>>());
        }

        string[] props = serializer.Deserialize<JsonObject>(serializer.Serialize(new ExecutionPayload()))!
            .Select(static prop => prop.Key).ToArray();

        foreach (string prop in props)
        {
            JsonObject executionPayloadAsJObject = serializer.Deserialize<JsonObject>(executionPayloadString)!;
            executionPayloadAsJObject[prop] = null;

            JsonRpcRequest request = RpcTest.BuildJsonRequest(nameof(IEngineRpcModule.engine_newPayloadV3), serializer.Serialize(executionPayloadAsJObject), blobsString);
            JsonRpcResponse response = await jsonRpcService.SendRequestAsync(request, context);
            AssertInvalidParams(response);
        }

        foreach (string prop in props)
        {
            JsonObject executionPayloadAsJObject = serializer.Deserialize<JsonObject>(executionPayloadString)!;
            executionPayloadAsJObject.Remove(prop);

            JsonRpcRequest request = RpcTest.BuildJsonRequest(nameof(IEngineRpcModule.engine_newPayloadV3), serializer.Serialize(executionPayloadAsJObject), blobsString);
            JsonRpcResponse response = await jsonRpcService.SendRequestAsync(request, context);
            AssertInvalidParams(response);
        }

        static void AssertInvalidParams(JsonRpcResponse response)
        {
            switch (response)
            {
                case JsonRpcErrorResponse errorResponse:
                    Assert.That(errorResponse.Error?.Code, Is.EqualTo(ErrorCodes.InvalidParams));
                    break;
                case ResultWrapper<PayloadStatusV1> wrapper:
                    Assert.That(wrapper.Result.ResultType, Is.EqualTo(ResultType.Failure));
                    Assert.That(wrapper.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
                    break;
                default:
                    Assert.Fail($"Unexpected response type {response.GetType().FullName}");
                    break;
            }
        }
    }

    [TestCaseSource(nameof(ForkchoiceUpdatedV3DeclinedTestCaseSource))]
    [TestCaseSource(nameof(ForkchoiceUpdatedV3AcceptedTestCaseSource))]

    public async Task<int> ForkChoiceUpdated_should_return_proper_error_code(IReleaseSpec releaseSpec, string method, bool isBeaconRootSet)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: releaseSpec);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        ForkchoiceStateV1 fcuState = new(chain.BlockTree.HeadHash!, chain.BlockTree.HeadHash!, chain.BlockTree.HeadHash!);
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = chain.BlockTree.Head!.Timestamp + 1,
            PrevRandao = Keccak.Zero,
            SuggestedFeeRecipient = Address.Zero,
            Withdrawals = [],
            ParentBeaconBlockRoot = isBeaconRootSet ? Keccak.Zero : null,
        };

        string response = await RpcTest.TestSerializedRequest(rpcModule, method,
            chain.JsonSerializer.Serialize(fcuState),
            chain.JsonSerializer.Serialize(payloadAttributes));
        JsonRpcErrorResponse errorResponse = chain.JsonSerializer.Deserialize<JsonRpcErrorResponse>(response)!;

        return errorResponse.Error?.Code ?? ErrorCodes.None;
    }

    [Test]
    public async Task ForkChoiceUpdatedV2_with_slot_number_attributes_at_Cancun_returns_unsupported_fork()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        Hash256 headHash = chain.BlockTree.HeadHash!;
        ForkchoiceStateV1 fcuState = new(headHash, headHash, headHash);
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = chain.BlockTree.Head!.Timestamp + 1,
            PrevRandao = Keccak.Zero,
            SuggestedFeeRecipient = Address.Zero,
            Withdrawals = [],
            ParentBeaconBlockRoot = Keccak.Zero,
            SlotNumber = 1,
        };

        string response = await RpcTest.TestSerializedRequest(rpcModule, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV2),
            chain.JsonSerializer.Serialize(fcuState),
            chain.JsonSerializer.Serialize(payloadAttributes));
        JsonRpcErrorResponse errorResponse = chain.JsonSerializer.Deserialize<JsonRpcErrorResponse>(response)!;

        Assert.That(errorResponse.Error?.Code, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
    }

    [Test]
    public async Task ForkChoiceUpdated_rejects_null_withdrawal_entry_without_preparing_payload(
        [Values(EngineApiVersions.Fcu.V2, EngineApiVersions.Fcu.V3)] int version,
        [Values] bool afterValidWithdrawal)
    {
        IPayloadPreparationService payloadPreparationService = Substitute.For<IPayloadPreparationService>();
        using MergeTestBlockchain chain = await CreateBlockchain(
            releaseSpec: version == EngineApiVersions.Fcu.V2 ? Shanghai.Instance : Cancun.Instance,
            mockedPayloadService: payloadPreparationService);
        Hash256 headHash = chain.BlockTree.HeadHash!;
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = chain.BlockTree.Head!.Timestamp + 1,
            PrevRandao = Keccak.Zero,
            SuggestedFeeRecipient = Address.Zero,
            Withdrawals = afterValidWithdrawal ? [TestItem.WithdrawalA_1Eth, null!] : [null!],
            ParentBeaconBlockRoot = version == EngineApiVersions.Fcu.V3 ? Keccak.Zero : null,
        };

        string response = await RpcTest.TestSerializedRequest(chain.EngineRpcModule, $"engine_forkchoiceUpdatedV{version}",
            chain.JsonSerializer.Serialize(new ForkchoiceStateV1(headHash, headHash, headHash)),
            chain.JsonSerializer.Serialize(payloadAttributes));
        JsonRpcErrorResponse errorResponse = chain.JsonSerializer.Deserialize<JsonRpcErrorResponse>(response)!;

        Assert.That(errorResponse.Error?.Code, Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes), response);
        payloadPreparationService.DidNotReceiveWithAnyArgs().StartPreparingPayload(default!, default!);
    }

    private const string FurtherValidationStatus = "FurtherValidation";

    [TestCaseSource(nameof(BlobVersionedHashesMatchTestSource))]
    [TestCaseSource(nameof(BlobVersionedHashesDoNotMatchTestSource))]
    public async Task<string> NewPayloadV3_should_verify_blob_versioned_hashes_against_transactions_ones
        (byte[] hashesFirstBytes, byte[][] transactionsAndFirstBytesOfTheirHashes)
    {
        async Task<(MergeTestBlockchain blockchain, IEngineRpcModule engineRpcModule)> MockRpc()
        {
            MergeTestBlockchain chain = await CreateBlockchain(
                releaseSpec: Cancun.Instance,
                configurer: builder => builder.AddSingleton<IGCStrategy>(NoGCStrategy.Instance));
            IAsyncHandler<ExecutionPayload, PayloadStatusV1> newPayloadHandlerMock =
                Substitute.For<IAsyncHandler<ExecutionPayload, PayloadStatusV1>>();
            newPayloadHandlerMock.HandleAsync(Arg.Any<ExecutionPayload>())
                .Returns(Task.FromResult(ResultWrapper<PayloadStatusV1>
                                         .Success(new PayloadStatusV1() { Status = FurtherValidationStatus })));

            return (chain, new EngineRpcModule(
                Substitute.For<IAsyncHandler<byte[], ExecutionPayload?>>(),
                Substitute.For<IAsyncHandler<byte[], GetPayloadV2Result?>>(),
                Substitute.For<IAsyncHandler<byte[], GetPayloadV3Result?>>(),
                Substitute.For<IAsyncHandler<byte[], GetPayloadV4Result?>>(),
                Substitute.For<IAsyncHandler<byte[], GetPayloadV5Result?>>(),
                Substitute.For<IAsyncHandler<byte[], GetPayloadV6Result?>>(),
                Substitute.For<IAsyncHandler<byte[], GetPayloadV8Result?>>(),
                newPayloadHandlerMock,
                Substitute.For<IForkchoiceUpdatedHandler>(),
                Substitute.For<IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV1Result?>>>(),
                Substitute.For<IGetPayloadBodiesByRangeV1Handler>(),
                Substitute.For<IHandler<TransitionConfigurationV1, TransitionConfigurationV1>>(),
                Substitute.For<IHandler<HashSet<string>, IReadOnlyList<string>>>(),
                Substitute.For<IAsyncHandler<byte[][], IReadOnlyList<BlobAndProofV1?>>>(),
                Substitute.For<IAsyncHandler<GetBlobsHandlerV2Request, IReadOnlyList<BlobAndProofV2?>?>>(),
                Substitute.For<IAsyncHandler<GetBlobsHandlerV4Request, IReadOnlyList<BlobCellsAndProofs?>?>>(),
                Substitute.For<IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV2Result?>>>(),
                Substitute.For<IGetPayloadBodiesByRangeV2Handler>(),
                Substitute.For<IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV3Result?>>>(),
                Substitute.For<IGetPayloadBodiesByRangeV3Handler>(),
                Substitute.For<IHandler<Hash256?, InclusionListBytes>>(),
                Substitute.For<Nethermind.Consensus.Transactions.IInclusionListTxSource>(),
                Substitute.For<IInclusionListComplianceEvaluator>(),
                Substitute.For<IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV3>, NewPayloadWithWitnessV1Result>>(),
                Substitute.For<IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV4>, NewPayloadWithWitnessV1Result>>(),
                Substitute.For<IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result>>(),
                Substitute.For<IEngineRequestsTracker>(),
                Substitute.For<IBlobCustodyTracker>(),
                chain.SpecProvider,
                chain.Container.Resolve<GCKeeper>(),
                chain.BlockProcessingQueue,
                Substitute.For<ILogManager>(),
                chain.BlockTree));
        }


        (byte[][] blobVersionedHashes, Transaction[] transactions) BuildTransactionsAndBlobVersionedHashesList(byte[] hashesFirstBytes, byte[][] transactionsAndFirstBytesOfTheirHashes, ulong chainId)
        {
            byte[][] blobVersionedHashes = new byte[hashesFirstBytes.Length][];

            ulong index = 0;
            foreach (byte hashByte in hashesFirstBytes)
            {
                blobVersionedHashes[index] = new byte[32];
                blobVersionedHashes[index][0] = KzgPolynomialCommitments.KzgBlobHashVersionV1;
                blobVersionedHashes[index][1] = hashByte;
                index++;
            }

            ulong txIndex = 0;
            Transaction[] transactions = new Transaction[transactionsAndFirstBytesOfTheirHashes.Length];

            foreach (byte[] txHashBytes in transactionsAndFirstBytesOfTheirHashes)
            {
                ulong txHashIndex = 0;
                byte[][] txBlobVersionedHashes = new byte[txHashBytes.Length][];
                foreach (byte hashByte in txHashBytes)
                {
                    txBlobVersionedHashes[txHashIndex] = new byte[32];
                    txBlobVersionedHashes[txHashIndex][0] = KzgPolynomialCommitments.KzgBlobHashVersionV1;
                    txBlobVersionedHashes[txHashIndex][1] = hashByte;
                    txHashIndex++;
                }
                transactions[txIndex] = Build.A.Transaction.WithNonce(txIndex)
                    .WithType(TxType.Blob)
                    .WithTimestamp(Timestamper.UnixTime.Seconds)
                    .WithTo(TestItem.AddressB)
                    .WithValue(1.GWei)
                    .WithGasPrice(1.GWei)
                    .WithMaxFeePerBlobGas(1.GWei)
                    .WithChainId(chainId)
                    .WithSenderAddress(TestItem.AddressA)
                    .WithBlobVersionedHashes(txBlobVersionedHashes)
                    .WithMaxFeePerGasIfSupports1559(1.GWei)
                    .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
                txIndex++;
            }

            return (blobVersionedHashes, transactions);
        }

        (MergeTestBlockchain blockchain, IEngineRpcModule engineRpcModule) = await MockRpc();
        using MergeTestBlockchain disposeChain = blockchain;
        (byte[][] blobVersionedHashes, Transaction[] transactions) = BuildTransactionsAndBlobVersionedHashesList(hashesFirstBytes, transactionsAndFirstBytesOfTheirHashes, blockchain.SpecProvider.ChainId);

        ExecutionPayloadV3 executionPayload = await CreateBlockRequestV3(
            blockchain, CreateParentBlockRequestOnHead(blockchain.BlockTree), TestItem.AddressD, withdrawals: [], 0, 0, transactions: transactions, parentBeaconBlockRoot: Keccak.Zero);
        ResultWrapper<PayloadStatusV1> result = await engineRpcModule.engine_newPayloadV3(executionPayload, Array.ConvertAll(blobVersionedHashes, static h => new Hash256(h)), Keccak.Zero);

        return result.Data.Status;
    }

    [Test]
    public async Task ForkChoiceUpdated_should_return_invalid_params_but_change_latest_block()
    {
        (IEngineRpcModule rpcModule, string? payloadId, MempoolTransaction[] transactions, MergeTestBlockchain chain) =
            await BuildAndGetPayloadV3Result(Cancun.Instance, 0);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await rpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        ForkchoiceStateV1 fcuState = new(payload.BlockHash, payload.BlockHash, payload.BlockHash);
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = payload.Timestamp + 1,
            PrevRandao = Keccak.Zero,
            SuggestedFeeRecipient = Address.Zero,
            Withdrawals = [],
            ParentBeaconBlockRoot = null,
        };

        await rpcModule.engine_newPayloadV3(payload, [], payload.ParentBeaconBlockRoot);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcuResponse = await rpcModule.engine_forkchoiceUpdatedV3(fcuState, payloadAttributes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcuResponse.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(fcuResponse.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes));
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(payload.BlockHash));
        }
    }

    [Test]
    public async Task ForkChoiceUpdated_should_return_unsupported_fork_but_change_latest_block()
    {
        (IEngineRpcModule rpcModule, string? payloadId, MempoolTransaction[] transactions, MergeTestBlockchain chain) =
                await BuildAndGetPayloadV3Result(Cancun.Instance, 0);
        using MergeTestBlockchain disposeChain = chain;
        ExecutionPayloadV3 payload = (await rpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId!))).Data!.ExecutionPayload;

        ForkchoiceStateV1 fcuState = new(payload.BlockHash, payload.BlockHash, payload.BlockHash);
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = payload.Timestamp + 1,
            PrevRandao = Keccak.Zero,
            SuggestedFeeRecipient = Address.Zero,
            Withdrawals = [],
        };

        await rpcModule.engine_newPayloadV3(payload, [], payload.ParentBeaconBlockRoot);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcuResponse = await rpcModule.engine_forkchoiceUpdatedV2(fcuState, payloadAttributes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcuResponse.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(fcuResponse.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(payload.BlockHash));
        }
    }

    [Test]
    public async Task ForkChoiceUpdated_should_return_valid_for_previous_blocks_without_state_synced()
    {
        static void MarkAsUnprocessed(MergeTestBlockchain chain, uint blockNumber)
        {
            ChainLevelInfo lvl = chain.ChainLevelInfoRepository.LoadLevel(blockNumber)!;
            foreach (BlockInfo info in lvl.BlockInfos)
            {
                info.WasProcessed = false;
            }
            chain.ChainLevelInfoRepository.PersistLevel(blockNumber, lvl);
        }

        const int BlockCount = 10;
        const int SyncingBlockNumber = 5;

        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        for (int i = 1; i < BlockCount; i++)
        {
            await AddNewBlockV3(rpcModule, chain, 1);
        }

        Hash256 syncingBlockHash = chain.BlockTree.FindBlock(SyncingBlockNumber)!.Hash!;
        MarkAsUnprocessed(chain, SyncingBlockNumber);

        ResultWrapper<ForkchoiceUpdatedV1Result> res2 = await rpcModule.engine_forkchoiceUpdatedV3(
            new ForkchoiceStateV1(syncingBlockHash, syncingBlockHash, syncingBlockHash), null);

        Assert.That(res2.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    [Test]
    public async Task ForkChoiceUpdatedV3_should_allow_lower_finalized_than_previous_when_building_payload()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        ExecutionPayloadV3 block1 = await AddNewBlockV3(rpcModule, chain);
        ExecutionPayloadV3 block2 = await AddNewBlockV3(rpcModule, chain);
        ExecutionPayloadV3 block3 = await AddNewBlockV3(rpcModule, chain);

        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = block3.Timestamp + 1,
            PrevRandao = TestItem.KeccakH,
            SuggestedFeeRecipient = TestItem.AddressF,
            Withdrawals = [],
            ParentBeaconBlockRoot = TestItem.KeccakE
        };

        ForkchoiceStateV1 higherFinalized = new(headBlockHash: block3.BlockHash, finalizedBlockHash: block2.BlockHash, safeBlockHash: block2.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> higherFinalizedResult = await rpcModule.engine_forkchoiceUpdatedV3(higherFinalized, null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(higherFinalizedResult.ErrorCode, Is.EqualTo(0));
            Assert.That(higherFinalizedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        }

        ForkchoiceStateV1 repeatedHead = new(headBlockHash: block3.BlockHash, finalizedBlockHash: block1.BlockHash, safeBlockHash: block2.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpcModule.engine_forkchoiceUpdatedV3(repeatedHead, payloadAttributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(0));
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(result.Data.PayloadId, Is.Not.Null);
        }
    }

    public enum ForkchoiceAttributesScenario
    {
        NoAttributes,
        ValidAttributes,
        MissingBeaconRoot,
        UnsupportedFork,
        StaleTimestamp,
    }

    // Forkchoice state is applied once, before attribute validation, and is not rolled back when attributes are rejected.
    [TestCase(ForkchoiceAttributesScenario.NoAttributes, 0)]
    [TestCase(ForkchoiceAttributesScenario.ValidAttributes, 0)]
    [TestCase(ForkchoiceAttributesScenario.MissingBeaconRoot, MergeErrorCodes.InvalidPayloadAttributes)]
    [TestCase(ForkchoiceAttributesScenario.UnsupportedFork, MergeErrorCodes.UnsupportedFork)]
    [TestCase(ForkchoiceAttributesScenario.StaleTimestamp, MergeErrorCodes.InvalidPayloadAttributes)]
    public async Task ForkChoiceUpdated_applies_forkchoice_state_once(ForkchoiceAttributesScenario scenario, int expectedErrorCode)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        ExecutionPayloadV3 block1 = await AddNewBlockV3(rpcModule, chain);
        ExecutionPayloadV3 block2 = await AddNewBlockV3(rpcModule, chain);
        ExecutionPayloadV3 block3 = await AddNewBlockV3(rpcModule, chain);

        PayloadAttributes? payloadAttributes = scenario == ForkchoiceAttributesScenario.NoAttributes
            ? null
            : new PayloadAttributes
            {
                Timestamp = scenario == ForkchoiceAttributesScenario.StaleTimestamp ? block3.Timestamp : block3.Timestamp + 1,
                PrevRandao = TestItem.KeccakH,
                SuggestedFeeRecipient = TestItem.AddressF,
                Withdrawals = [],
                ParentBeaconBlockRoot = scenario is ForkchoiceAttributesScenario.MissingBeaconRoot or ForkchoiceAttributesScenario.UnsupportedFork
                    ? null
                    : TestItem.KeccakE
            };

        int forkChoiceUpdatedCount = 0;
        chain.BlockTree.OnForkChoiceUpdated += (_, _) => forkChoiceUpdatedCount++;

        ForkchoiceStateV1 forkchoiceState = new(headBlockHash: block3.BlockHash, finalizedBlockHash: block1.BlockHash, safeBlockHash: block2.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = scenario == ForkchoiceAttributesScenario.UnsupportedFork
            ? await rpcModule.engine_forkchoiceUpdatedV2(forkchoiceState, payloadAttributes)
            : await rpcModule.engine_forkchoiceUpdatedV3(forkchoiceState, payloadAttributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(expectedErrorCode));
            if (expectedErrorCode == 0)
            {
                Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
                Assert.That(result.Data.PayloadId, scenario == ForkchoiceAttributesScenario.ValidAttributes ? Is.Not.Null : Is.Null);
            }
            Assert.That(chain.BlockTree.FinalizedHash, Is.EqualTo(block1.BlockHash));
            Assert.That(chain.BlockTree.SafeHash, Is.EqualTo(block2.BlockHash));
            Assert.That(forkChoiceUpdatedCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ForkChoiceUpdated_rejects_null_or_missing_forkchoice_state_hash_without_applying_it(
        [Values(EngineApiVersions.Fcu.V3, EngineApiVersions.Fcu.V4, EngineApiVersions.Fcu.V5)] int version,
        [Values("headBlockHash", "safeBlockHash", "finalizedBlockHash")] string field,
        [Values] bool omit)
    {
        IReleaseSpec releaseSpec = version switch { EngineApiVersions.Fcu.V3 => Cancun.Instance, EngineApiVersions.Fcu.V4 => Amsterdam.Instance, _ => Bogota.Instance };
        (JsonRpcService jsonRpcService, JsonRpcContext context, EthereumJsonSerializer serializer, _, MergeTestBlockchain chain)
            = await PreparePayloadRequestEnv(releaseSpec);
        using MergeTestBlockchain disposeChain = chain;
        IBlockCacheService blockCacheService = chain.Container.Resolve<IBlockCacheService>();
        Hash256? cachedHead = blockCacheService.HeadBlockHash;
        Hash256? safe = chain.BlockTree.SafeHash;
        Hash256? finalized = chain.BlockTree.FinalizedHash;
        int forkChoiceUpdatedCount = 0;
        chain.BlockTree.OnForkChoiceUpdated += (_, _) => forkChoiceUpdatedCount++;

        // Unknown hashes take the syncing path, which would record whatever forkchoice state got through.
        JsonObject forkchoiceState = new()
        {
            ["headBlockHash"] = TestItem.KeccakA.ToString(),
            ["safeBlockHash"] = TestItem.KeccakB.ToString(),
            ["finalizedBlockHash"] = TestItem.KeccakC.ToString()
        };
        if (omit)
            forkchoiceState.Remove(field);
        else
            forkchoiceState[field] = null;

        using JsonRpcResponse response = await jsonRpcService.SendRequestAsync(
            RpcTest.BuildJsonRequest($"engine_forkchoiceUpdatedV{version}", serializer.Serialize(forkchoiceState), null), context);

        Error error = RpcTest.AssertError(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(blockCacheService.HeadBlockHash, Is.EqualTo(cachedHead));
            Assert.That(chain.BlockTree.SafeHash, Is.EqualTo(safe));
            Assert.That(chain.BlockTree.FinalizedHash, Is.EqualTo(finalized));
            Assert.That(forkChoiceUpdatedCount, Is.Zero);
        }
    }

    [Test]
    public async Task GetBlobsV1_should_throw_if_more_than_128_requested_blobs([Values(128, 129)] int requestSize)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        List<byte[]> request = [with(requestSize)];
        for (int i = 0; i < requestSize; i++)
        {
            request.Add(Bytes.FromHexString(i.ToString("X64")));
        }

        ResultWrapper<IReadOnlyList<BlobAndProofV1?>> result = await rpcModule.engine_getBlobsV1(request.ToArray());

        if (requestSize > 128)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result, Is.EqualTo(Result.Fail($"The number of requested blobs must not exceed 128")));
                Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.TooLargeRequest));
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result, Is.EqualTo(Result.Success));
                Assert.That(result.Data, Has.Count.EqualTo(requestSize));
            }
        }
    }

    [Test]
    public async Task GetBlobsV1_should_handle_empty_request()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        ResultWrapper<IReadOnlyList<BlobAndProofV1?>> result = await rpcModule.engine_getBlobsV1([]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.EqualTo(ArraySegment<BlobAndProofV1?>.Empty));
        }
    }

    [Test]
    public async Task GetBlobsV1_should_return_requested_blobs([Values(1, 2, 3, 4, 5, 6)] int numberOfBlobs)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(numberOfBlobs)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithMaxFeePerBlobGas(1000.Wei)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

        Assert.That(chain.TxPool.SubmitTx(blobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

        ResultWrapper<IReadOnlyList<BlobAndProofV1?>> result = await rpcModule.engine_getBlobsV1(blobTx.BlobVersionedHashes!);

        ShardBlobNetworkWrapper wrapper = (ShardBlobNetworkWrapper)blobTx.NetworkWrapper!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Select(static b => b!.Blob), Is.EqualTo(wrapper.Blobs));
            Assert.That(result.Data.Select(static b => b!.Proof), Is.EqualTo(wrapper.SplitProofs()));
        }
    }

    [Test]
    public async Task GetBlobsV1_should_return_nulls_when_blobs_not_found([Values(1, 2, 3, 4, 5, 6)] int numberOfRequestedBlobs)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        // we are not adding this tx
        Transaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(numberOfRequestedBlobs)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithMaxFeePerBlobGas(1000.Wei)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).TestObject;

        // requesting hashes that are not present in TxPool
        ResultWrapper<IReadOnlyList<BlobAndProofV1?>> result = await rpcModule.engine_getBlobsV1(blobTx.BlobVersionedHashes!);

        Assert.That(result.Data, Has.Count.EqualTo(numberOfRequestedBlobs));
        Assert.That(result.Data, Is.All.Null);
    }

    [Test]
    public async Task GetBlobsV1_should_return_mix_of_blobs_and_nulls([Values(1, 2, 3, 4, 5, 6)] int numberOfBlobs)
    {
        int requestSize = 10 * numberOfBlobs;

        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(numberOfBlobs)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithMaxFeePerBlobGas(1000.Wei)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

        Assert.That(chain.TxPool.SubmitTx(blobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

        List<byte[]> blobVersionedHashesRequest = [with(requestSize)];
        List<BlobAndProofV1?> blobsAndProofs = [with(requestSize)];

        int actualIndex = 0;
        for (int i = 0; i < requestSize; i++)
        {
            bool addActualHash = i % 10 == 0;

            blobsAndProofs.Add(addActualHash && blobTx.NetworkWrapper is ShardBlobNetworkWrapper wrapper
                ? new BlobAndProofV1(wrapper.Blobs[actualIndex], wrapper.GetProofs(actualIndex).ToArray())
                : null);
            blobVersionedHashesRequest.Add(addActualHash ? blobTx.BlobVersionedHashes![actualIndex++]! : Bytes.FromHexString(i.ToString("X64")));
        }

        ResultWrapper<IReadOnlyList<BlobAndProofV1?>> result = await rpcModule.engine_getBlobsV1(blobVersionedHashesRequest.ToArray());

        BlobAndProofV1?[] resultBlobsAndProofs = result.Data.ToArray();
        Assert.That(resultBlobsAndProofs.Length, Is.EqualTo(requestSize));
        for (int i = 0; i < requestSize; i++)
        {
            if (i % 10 == 0)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(resultBlobsAndProofs[i]!.Blob, Is.EqualTo(((ShardBlobNetworkWrapper)blobTx.NetworkWrapper!).Blobs[i / 10]));
                    Assert.That(resultBlobsAndProofs[i]!.Proof, Is.EqualTo(((ShardBlobNetworkWrapper)blobTx.NetworkWrapper!).GetProofs(i / 10).ToArray()));
                }
            }
            else
            {
                Assert.That(resultBlobsAndProofs[i], Is.Null);
            }
        }
    }

    [Test]
    public async Task BlobsV1DirectResponse_WriteToAsync_produces_valid_json()
    {
        ArrayPoolList<BlobAndProofV1?> items = new(2)
        {
            new BlobAndProofV1(RandomBytes(16), RandomBytes(48)),
            null
        };

        using BlobsV1DirectResponse response = new(items);
        await AssertStreamedJsonMatchesSerializer(response);
    }

    [Test]
    public async Task BlobsV2DirectResponse_WriteToAsync_batches_missing_entries_until_completion()
    {
        const int Count = 16;
        byte[]?[] blobs = new byte[Count][];
        ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[Count];
        BlobsV2DirectResponse response = new(blobs, proofs, Count);

        FlushCountingBufferWriter writer = new();
        await response.WriteToAsync(writer, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(writer.FlushCount, Is.EqualTo(0));

            Assert.That(writer.WrittenText, Is.EqualTo($"[{string.Join(',', Enumerable.Repeat("null", Count))}]"));
        }
    }

    [Test]
    public async Task BlobsV2DirectResponse_WriteToAsync_flushes_large_entries_for_backpressure()
    {
        byte[] blob = RandomBytes((int)Eip4844Constants.GasPerBlob);
        byte[]?[] blobs = [blob];
        ReadOnlyMemory<byte>[] proofs = [Array.Empty<byte>()];
        BlobsV2DirectResponse response = new(blobs, proofs, 1);

        FlushCountingBufferWriter writer = new();
        await response.WriteToAsync(writer, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(writer.FlushCount, Is.EqualTo(1));
            Assert.That(writer.MaxSpanSizeHint, Is.EqualTo(blob.Length * 2));
        }

        using JsonDocument doc = JsonDocument.Parse(writer.WrittenText);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc.RootElement.GetArrayLength(), Is.EqualTo(1));
            Assert.That(doc.RootElement[0].GetProperty("proofs").GetArrayLength(), Is.EqualTo(0));
            Assert.That(writer.WrittenText, Is.EqualTo(JsonSerializer.Serialize(response, EthereumJsonSerializer.JsonOptions)));
        }
    }

    [Test]
    public async Task Sync_proper_chain_when_header_fork_came_from_fcu_and_beacon_sync()
    {
        // fork A
        using MergeTestBlockchain chainA = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModuleA = chainA.EngineRpcModule;
        await rpcModuleA.engine_forkchoiceUpdatedV3(new(chainA.BlockTree.Head!.Hash!, chainA.BlockTree.Head!.Hash!, chainA.BlockTree.Head!.Hash!), null);

        // main fork B
        using MergeTestBlockchain chainB = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModuleB = chainB.EngineRpcModule;
        await rpcModuleB.engine_forkchoiceUpdatedV3(new(chainA.BlockTree.Head!.Hash!, chainA.BlockTree.Head!.Hash!, chainA.BlockTree.Head!.Hash!), null);

        // syncing chain
        using MergeTestBlockchain chainC = await CreateBlockchain(releaseSpec: Cancun.Instance);
        IEngineRpcModule rpcModuleC = chainC.EngineRpcModule;
        await rpcModuleC.engine_forkchoiceUpdatedV3(new(chainA.BlockTree.Head!.Hash!, chainA.BlockTree.Head!.Hash!, chainA.BlockTree.Head!.Hash!), null);

        ExecutionPayloadV3 payloadResultA1 = await AddNewBlockV3(rpcModuleA, chainA, 1);
        ExecutionPayloadV3 payloadResultA2 = await AddNewBlockV3(rpcModuleA, chainA, 1);

        ExecutionPayloadV3 payloadResultB1 = await AddNewBlockV3(rpcModuleB, chainB, 1);
        // fork
        ExecutionPayloadV3 payloadResultB2 = await AddNewBlockV3(rpcModuleB, chainB, 2);
        ExecutionPayloadV3 payloadResultB3 = await AddNewBlockV3(rpcModuleB, chainB, 1);

        SyncPeerMock chainAPeer = new(chainA.BlockTree);
        PeerInfo chainAPeerInfo = new(chainAPeer);
        chainC.SyncPeerPool!.Allocate(
            Arg.Any<IPeerAllocationStrategy>(),
            Arg.Any<AllocationContexts>(),
            Arg.Any<int>(),
            Arg.Any<CancellationToken>())!.Returns(ci =>
            {
                SyncPeerAllocation allocation = new(ci.ArgAt<AllocationContexts>(1));
                allocation.AllocatePeer(chainAPeerInfo);
                return Task.FromResult(allocation);
            });


        await rpcModuleC.engine_forkchoiceUpdatedV3(new(payloadResultA1.BlockHash, chainC.BlockTree.GenesisHash!, chainC.BlockTree.GenesisHash!), null);
        await rpcModuleC.engine_forkchoiceUpdatedV3(new(payloadResultA2.BlockHash, chainC.BlockTree.GenesisHash!, chainC.BlockTree.GenesisHash!), null);
        await Task.Delay(1000);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await rpcModuleC.engine_newPayloadV3(payloadResultB2, [], TestItem.KeccakE)).Data.Status, Is.EqualTo("SYNCING"));
#pragma warning restore NUnit2045
        Assert.That((await rpcModuleC.engine_newPayloadV3(payloadResultB3, [], TestItem.KeccakE)).Data.Status, Is.EqualTo("SYNCING"));

        await Task.Delay(1000);
        AddBlockResult res = chainC.BlockTree.Insert(chainB.BlockTree.FindBlock(2)!.Header, BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
        await rpcModuleC.engine_forkchoiceUpdatedV3(new(payloadResultB3.BlockHash, chainC.BlockTree.GenesisHash!, chainC.BlockTree.GenesisHash!), null);

        BlockHeader[]? heads = new ChainLevelHelper(chainC.BlockTree, chainC.BeaconPivot!, new SyncConfig(), chainC.LogManager)
            .GetNextHeaders(10, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(heads?[2].Hash, Is.EqualTo(payloadResultB2.BlockHash));
            Assert.That(heads?[3].Hash, Is.EqualTo(payloadResultB3.BlockHash));
        }
    }

    public static IEnumerable<TestCaseData> ForkchoiceUpdatedV3DeclinedTestCaseSource
    {
        get
        {
            yield return new TestCaseData(Shanghai.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV2), true)
            {
                TestName = "ForkchoiceUpdatedV2 To Request Shanghai Payload, Zero Beacon Root",
                ExpectedResult = MergeErrorCodes.InvalidPayloadAttributes,
            };
            yield return new TestCaseData(Cancun.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV2), true)
            {
                TestName = "ForkchoiceUpdatedV2 To Request Cancun Payload, Zero Beacon Root",
                ExpectedResult = MergeErrorCodes.InvalidPayloadAttributes,
            };
            yield return new TestCaseData(Cancun.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV2), false)
            {
                TestName = "ForkchoiceUpdatedV2 To Request Cancun Payload, Null Beacon Root",
                ExpectedResult = MergeErrorCodes.UnsupportedFork,
            };

            yield return new TestCaseData(Shanghai.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV3), false)
            {
                TestName = "ForkchoiceUpdatedV3 To Request Shanghai Payload, Null Beacon Root",
                ExpectedResult = MergeErrorCodes.InvalidPayloadAttributes,
            };
            yield return new TestCaseData(Shanghai.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV3), true)
            {
                TestName = "ForkchoiceUpdatedV3 To Request Shanghai Payload, Zero Beacon Root",
                ExpectedResult = MergeErrorCodes.UnsupportedFork,
            };
            yield return new TestCaseData(Cancun.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV3), false)
            {
                TestName = "ForkchoiceUpdatedV3 To Request Cancun Payload, Null Beacon Root",
                ExpectedResult = MergeErrorCodes.InvalidPayloadAttributes,
            };
        }
    }

    public static IEnumerable<TestCaseData> ForkchoiceUpdatedV3AcceptedTestCaseSource
    {
        get
        {
            yield return new TestCaseData(Shanghai.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV2), false)
            {
                TestName = "ForkchoiceUpdatedV2 To Request Shanghai Payload, Null Beacon Root",
                ExpectedResult = ErrorCodes.None,
            };

            yield return new TestCaseData(Cancun.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV3), true)
            {
                TestName = "ForkchoiceUpdatedV3 To Request Cancun Payload, Zero Beacon Root",
                ExpectedResult = ErrorCodes.None,
            };
        }
    }

    public static IEnumerable<TestCaseData> BlobVersionedHashesMatchTestSource
    {
        get
        {
            yield return new TestCaseData(Array.Empty<byte>(), Array.Empty<byte[]>())
            {
                ExpectedResult = FurtherValidationStatus,
                TestName = "Zero hashes passed, as expected",
            };
            yield return new TestCaseData(new byte[] { 0, 1 }, new byte[][] { new byte[] { 0, 1 } })
            {
                ExpectedResult = FurtherValidationStatus,
                TestName = "N hashes passed, as expected",
            };
            yield return new TestCaseData(new byte[] { 0, 1 }, new byte[][] { new byte[] { 0 }, new byte[] { 1 } })
            {
                ExpectedResult = FurtherValidationStatus,
                TestName = "N hashes passed, as expected, multiple transactions",
            };
        }
    }

    public static IEnumerable<TestCaseData> BlobVersionedHashesDoNotMatchTestSource
    {
        get
        {
            yield return new TestCaseData(Array.Empty<byte>(), new byte[][] { new byte[] { 0 } })
            {
                ExpectedResult = PayloadStatus.Invalid,
                TestName = "Zero hashes passed, but a tx has one",
            };
            yield return new TestCaseData(new byte[] { 0, 1, 2 }, new byte[][] { new byte[] { 0, 2, 1 } })
            {
                ExpectedResult = PayloadStatus.Invalid,
                TestName = "Order is not correct",
            };
            yield return new TestCaseData(new byte[] { 0, 1, 2 }, new byte[][] { new byte[] { 2 }, new byte[] { 0, 1 } })
            {
                ExpectedResult = PayloadStatus.Invalid,
                TestName = "Order is not correct, multiple transactions",
            };
            yield return new TestCaseData(new byte[] { 0, 2 }, new byte[][] { new byte[] { 0, 1, 2 } })
            {
                ExpectedResult = PayloadStatus.Invalid,
                TestName = "A hash is missing",
            };
            yield return new TestCaseData(new byte[] { 0, 1, 2 }, new byte[][] { new byte[] { 0, 1 } })
            {
                ExpectedResult = PayloadStatus.Invalid,
                TestName = "One hash more than expected",
            };
        }
    }

    public static IEnumerable<TestCaseData> CancunFieldsTestSource
    {
        get
        {
            yield return new TestCaseData(null, null, null)
            {
                ExpectedResult = ErrorCodes.None,
                TestName = "No Cancun fields",
            };
            yield return new TestCaseData(0ul, null, null)
            {
                ExpectedResult = ErrorCodes.InvalidParams,
                TestName = $"{nameof(ExecutionPayloadV3.BlobGasUsed)} is set",
            };
            yield return new TestCaseData(null, 0ul, null)
            {
                ExpectedResult = ErrorCodes.InvalidParams,
                TestName = $"{nameof(ExecutionPayloadV3.ExcessBlobGas)} is set",
            };
            yield return new TestCaseData(null, null, Keccak.Zero)
            {
                ExpectedResult = ErrorCodes.InvalidParams,
                TestName = $"{nameof(ExecutionPayloadV3.ParentBeaconBlockRoot)} is set",
            };
            yield return new TestCaseData(1ul, 1ul, null)
            {
                ExpectedResult = ErrorCodes.InvalidParams,
                TestName = $"Multiple fields #1",
            };
            yield return new TestCaseData(1ul, 1ul, Keccak.Zero)
            {
                ExpectedResult = ErrorCodes.InvalidParams,
                TestName = $"Multiple fields #2",
            };
            yield return new TestCaseData(1ul, null, Keccak.Zero)
            {
                ExpectedResult = ErrorCodes.InvalidParams,
                TestName = $"Multiple fields #3",
            };
        }
    }

    private async Task<ExecutionPayloadV3> AddNewBlockV3(IEngineRpcModule rpcModule, MergeTestBlockchain chain, int transactionCount = 0)
    {
        Transaction[] txs = BuildTransactions(chain, chain.BlockTree.Head!.Hash!, TestItem.PrivateKeyA, TestItem.AddressB, (uint)transactionCount, 0, out _, out _, 0);
        chain.AddTransactions(txs);

        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = chain.BlockTree.Head!.Timestamp + 1,
            PrevRandao = TestItem.KeccakH,
            SuggestedFeeRecipient = TestItem.AddressF,
            Withdrawals = [],
            ParentBeaconBlockRoot = TestItem.KeccakE
        };
        Hash256 currentHeadHash = chain.BlockTree.HeadHash!;
        ForkchoiceStateV1 forkchoiceState = new(currentHeadHash, currentHeadHash, currentHeadHash);

        Task blockImprovementWait = chain.WaitForImprovedBlock();

        string payloadId = (await rpcModule.engine_forkchoiceUpdatedV3(forkchoiceState, payloadAttributes)).Data.PayloadId!;

        await blockImprovementWait;

        ResultWrapper<GetPayloadV3Result?> payloadResult = await rpcModule.engine_getPayloadV3(Bytes.FromHexString(payloadId));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloadResult.Result, Is.EqualTo(Result.Success));
            Assert.That(payloadResult.Data, Is.Not.Null);
        }

        GetPayloadV3Result payload = payloadResult.Data;
        await rpcModule.engine_newPayloadV3(payload.ExecutionPayload, Array.ConvertAll(payload.BlobsBundle.GetBlobVersionedHashes(), static h => new Hash256(h!)), TestItem.KeccakE);

        ForkchoiceStateV1 newForkchoiceState = new(payload.ExecutionPayload.BlockHash!, payload.ExecutionPayload.BlockHash!, payload.ExecutionPayload.BlockHash!);
        await rpcModule.engine_forkchoiceUpdatedV3(newForkchoiceState, null);

        return payload.ExecutionPayload;
    }

    private async Task<(IEngineRpcModule, string?, MempoolTransaction[], MergeTestBlockchain chain)> BuildAndGetPayloadV3Result(
        IReleaseSpec spec, int transactionCount = 0, bool oneBlobPerTx = true, ISpecProvider? specProvider = null)
    {
        MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: spec, configurer: specProvider is null
            ? null
            : builder => builder.AddSingleton<ISpecProvider>(specProvider));
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        MempoolTransaction[] txs = [];

        Task blockImprovementWait = transactionCount != 0
            ? chain.WaitForImprovedBlock()
            : Task.CompletedTask;

        Hash256 currentHeadHash = chain.BlockTree.HeadHash!;

        if (transactionCount is not 0)
        {
            txs = BuildMempoolTransactions(chain.BlockTree, chain.SpecProvider, chain.StateReader, Timestamper, currentHeadHash, TestItem.PrivateKeyA, TestItem.AddressB, oneBlobPerTx ? (uint)transactionCount : 1, 0, out _, out _, oneBlobPerTx ? 1 : transactionCount, spec);
            foreach (MempoolTransaction tx in txs) chain.TxPool.SubmitTx(tx, TxHandlingOptions.None);
        }

        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = chain.BlockTree.Head!.Timestamp + 1,
            PrevRandao = TestItem.KeccakH,
            SuggestedFeeRecipient = TestItem.AddressF,
            Withdrawals = [TestItem.WithdrawalA_1Eth],
            ParentBeaconBlockRoot = spec.IsBeaconBlockRootAvailable ? TestItem.KeccakE : null
        };

        ForkchoiceStateV1 forkchoiceState = new(currentHeadHash, currentHeadHash, currentHeadHash);

        string? payloadId = spec.IsBeaconBlockRootAvailable
            ? rpcModule.engine_forkchoiceUpdatedV3(forkchoiceState, payloadAttributes).Result?.Data?.PayloadId
            : rpcModule.engine_forkchoiceUpdatedV2(forkchoiceState, payloadAttributes).Result?.Data?.PayloadId;

        await blockImprovementWait;

        return (rpcModule, payloadId, txs, chain);
    }

    private sealed class FlushCountingBufferWriter : PipeWriter
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();
        private long _unflushedBytes;

        public int FlushCount { get; private set; }
        public int MaxSpanSizeHint { get; private set; }

        public string WrittenText => Encoding.UTF8.GetString(_buffer.WrittenSpan);

        public override bool CanGetUnflushedBytes => true;

        public override long UnflushedBytes => _unflushedBytes;

        public override void Advance(int bytes)
        {
            _buffer.Advance(bytes);
            _unflushedBytes += bytes;
        }

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            MaxSpanSizeHint = Math.Max(MaxSpanSizeHint, sizeHint);
            return _buffer.GetMemory(sizeHint);
        }

        public override Span<byte> GetSpan(int sizeHint = 0)
        {
            MaxSpanSizeHint = Math.Max(MaxSpanSizeHint, sizeHint);
            return _buffer.GetSpan(sizeHint);
        }

        public override void CancelPendingFlush() { }

        public override void Complete(Exception? exception = null) { }

        public override ValueTask CompleteAsync(Exception? exception = null) => ValueTask.CompletedTask;

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            FlushCount++;
            _unflushedBytes = 0;
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: false));
        }
    }
}
