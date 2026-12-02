// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Test;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Serialization.Json;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Merge.Plugin.Test;

public partial class EngineModuleTests
{
    [Test]
    public void NewPayloadV4_parameters_have_cached_deserialization_metadata()
    {
        JsonRpcConfig jsonRpcConfig = new() { EnabledModules = [ModuleType.Engine] };
        RpcModuleProvider moduleProvider = new(new RealFileSystem(), jsonRpcConfig, new EthereumJsonSerializer(), LimboLogs.Instance);
        moduleProvider.Register(new SingletonModulePool<IEngineRpcModule>(Substitute.For<IEngineRpcModule>(), true));

        RpcModuleProvider.ResolvedMethodInfo method = moduleProvider.Resolve(nameof(IEngineRpcModule.engine_newPayloadV4))!;
        RpcModuleProvider.ResolvedMethodInfo.ExpectedParameter[] parameters = method.ExpectedParameters;

        Assert.That(parameters.Length, Is.EqualTo(4));
        AssertParameter(parameters[0], "executionPayload", typeof(ExecutionPayloadV3));
        AssertParameter(parameters[1], "blobVersionedHashes", typeof(Hash256[]));
        AssertParameter(parameters[2], "parentBeaconBlockRoot", typeof(Hash256));
        AssertParameter(parameters[3], "executionRequests", typeof(byte[][]));

        static void AssertParameter(
            RpcModuleProvider.ResolvedMethodInfo.ExpectedParameter parameter,
            string name,
            Type type)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(parameter.Info.Name, Is.EqualTo(name));
                Assert.That(parameter.ParameterType, Is.EqualTo(type));
                Assert.That(parameter.Kind, Is.EqualTo(RpcModuleProvider.ResolvedMethodInfo.ParameterKind.Typed));
                Assert.That(parameter.TypeInfo, Is.Not.Null);
            }
            Assert.That(parameter.TypeInfo!.Type, Is.EqualTo(type));
        }
    }

    [TestCase(
        "0x32fc756d56a1897bf4d53ec72a854743786b5edbd8c0feec05b245e7cc124eea",
        "0xc1ecac4884c36982061392807b9307fb0d701a05d9d9fd7dc7e82d2ec96cf9af",
        "0x8ffb712de6b72f59def7b84f361e6c23519f7f8674d7e6552e23617a996d8ed3",
        "0x0f0b18188ed90425")]
    [NonParallelizable]
    public virtual async Task Should_process_block_as_expected_V4(string latestValidHash, string blockHash,
        string stateRoot, string payloadId)
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(Prague.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Hash256 prevRandao = Keccak.Zero;
        Address feeRecipient = TestItem.AddressC;
        ulong timestamp = Timestamper.UnixTime.Seconds;
        var fcuState = new
        {
            headBlockHash = startingHead.ToString(),
            safeBlockHash = startingHead.ToString(),
            finalizedBlockHash = Keccak.Zero.ToString()
        };
        Withdrawal[] withdrawals = new[]
        {
            new Withdrawal { Index = 1, AmountInGwei = 3, Address = TestItem.AddressB, ValidatorIndex = 2 }
        };
        var payloadAttrs = new
        {
            timestamp = timestamp.ToHexString(true),
            prevRandao = prevRandao.ToString(),
            suggestedFeeRecipient = feeRecipient.ToString(),
            withdrawals,
            parentBeaconBLockRoot = Keccak.Zero
        };
        string?[] @params = new string?[]
        {
            chain.JsonSerializer.Serialize(fcuState), chain.JsonSerializer.Serialize(payloadAttrs)
        };
        string expectedPayloadId = payloadId;

        string response = await RpcTest.TestSerializedRequest(rpc, "engine_forkchoiceUpdatedV3", @params!);
        JsonRpcSuccessResponse? successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response);

#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
        Assert.That(successResponse, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(response, Is.EqualTo(chain.JsonSerializer.Serialize(new JsonRpcSuccessResponse
        {
            Id = successResponse.Id,
            Result = new ForkchoiceUpdatedV1Result
            {
                PayloadId = expectedPayloadId,
                PayloadStatus = new PayloadStatusV1
                {
                    LatestValidHash = new(latestValidHash),
                    Status = PayloadStatus.Valid,
                    ValidationError = null
                }
            }
        })));

        Hash256 expectedBlockHash = new(blockHash);
        Block block = new(
            new(
                startingHead,
                Keccak.OfAnEmptySequenceRlp,
                feeRecipient,
                UInt256.Zero,
                1,
                chain.BlockTree.Head!.GasLimit,
                timestamp,
                Bytes.FromHexString("0x4e65746865726d696e64") // Nethermind
            )
            {
                BlobGasUsed = 0,
                ExcessBlobGas = 0,
                BaseFeePerGas = 0,
                Bloom = Bloom.Empty,
                GasUsed = 0,
                Hash = expectedBlockHash,
                MixHash = prevRandao,
                ParentBeaconBlockRoot = Keccak.Zero,
                ReceiptsRoot = chain.BlockTree.Head!.ReceiptsRoot!,
                StateRoot = new(stateRoot),
            },
            Array.Empty<Transaction>(),
            Array.Empty<BlockHeader>(),
            withdrawals);
        GetPayloadV4Result expectedPayload = new(block, UInt256.Zero, new BlobsBundleV1(block), executionRequests: [], shouldOverrideBuilder: false);

        response = await RpcTest.TestSerializedRequest(rpc, "engine_getPayloadV4", expectedPayloadId);
        successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response);

#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
        Assert.That(successResponse, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(response, Is.EqualTo(chain.JsonSerializer.Serialize(new JsonRpcSuccessResponse
        {
            Id = successResponse.Id,
            Result = expectedPayload
        })));

        response = await RpcTest.TestSerializedRequest(rpc, "engine_newPayloadV4",
            chain.JsonSerializer.Serialize(ExecutionPayloadV3.Create(block)), "[]", Keccak.Zero.ToString(true), "[]");
        successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response);

#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
        Assert.That(successResponse, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(response, Is.EqualTo(chain.JsonSerializer.Serialize(new JsonRpcSuccessResponse
        {
            Id = successResponse.Id,
            Result = new PayloadStatusV1
            {
                LatestValidHash = expectedBlockHash,
                Status = PayloadStatus.Valid,
                ValidationError = null
            }
        })));

        fcuState = new
        {
            headBlockHash = expectedBlockHash.ToString(true),
            safeBlockHash = expectedBlockHash.ToString(true),
            finalizedBlockHash = startingHead.ToString(true)
        };
        @params = new[] { chain.JsonSerializer.Serialize(fcuState), null };

        response = await RpcTest.TestSerializedRequest(rpc, "engine_forkchoiceUpdatedV3", @params!);
        successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response);

#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
        Assert.That(successResponse, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(response, Is.EqualTo(chain.JsonSerializer.Serialize(new JsonRpcSuccessResponse
        {
            Id = successResponse.Id,
            Result = new ForkchoiceUpdatedV1Result
            {
                PayloadId = null,
                PayloadStatus = new PayloadStatusV1
                {
                    LatestValidHash = expectedBlockHash,
                    Status = PayloadStatus.Valid,
                    ValidationError = null
                }
            }
        })));
    }


    [Test]
    public async Task NewPayloadV4_reject_payload_with_bad_authorization_list_rlp()
    {
        ExecutionRequestsProcessorMock executionRequestsProcessorMock = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Prague.Instance, null, null, executionRequestsProcessorMock);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV4(rpc, chain, 10, CreateParentBlockRequestOnHead(chain.BlockTree), true, withRequests: true))
            .LastOrDefault()?.BlockHash ?? Keccak.Zero;

        Transaction invalidSetCodeTx = Build.A.Transaction
          .WithType(TxType.SetCode)
          .WithNonce(0)
          .WithMaxFeePerGas(9.GWei)
          .WithMaxPriorityFeePerGas(9.GWei)
          .WithGasLimit(100_000)
          .WithAuthorizationCode(new JsonRpc.Test.Modules.Eth.EthRpcModuleTests.AllowNullAuthorizationTuple(0, null, 0, new Signature(new byte[65])))
          .WithTo(TestItem.AddressA)
          .SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        Block invalidBlock = Build.A.Block
            .WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithTimestamp(chain.BlockTree.Head!.Timestamp + 12)
            .WithTransactions([invalidSetCodeTx])
            .WithParentBeaconBlockRoot(chain.BlockTree.Head!.ParentBeaconBlockRoot)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithWithdrawals([])
            .TestObject;

        ExecutionPayloadV3 executionPayload = ExecutionPayloadV3.Create(invalidBlock);

        ResultWrapper<PayloadStatusV1> response = await rpc.engine_newPayloadV4(executionPayload, [], invalidBlock.ParentBeaconBlockRoot, executionRequests: ExecutionRequestsProcessorMock.Requests);

        Assert.That(response.Data.Status, Is.EqualTo("INVALID"));
    }

    [Test]
    public async Task NewPayloadV4_reject_payload_with_bad_execution_requests()
    {
        ExecutionRequestsProcessorMock executionRequestsProcessorMock = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Prague.Instance, null, null, executionRequestsProcessorMock);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV4(rpc, chain, 10, CreateParentBlockRequestOnHead(chain.BlockTree), true, withRequests: true))
            .LastOrDefault()?.BlockHash ?? Keccak.Zero;

        Block TestBlock = Build.A.Block.WithNumber(chain.BlockTree.Head!.Number + 1).TestObject;
        ExecutionPayloadV3 executionPayload = ExecutionPayloadV3.Create(TestBlock);

        // must reject if execution requests types are not in ascending order
        ResultWrapper<PayloadStatusV1> response = await rpc.engine_newPayloadV4(
                executionPayload,
                [],
                TestBlock.ParentBeaconBlockRoot,
                executionRequests: [Bytes.FromHexString("0x0001"), Bytes.FromHexString("0x0101"), Bytes.FromHexString("0x0101")]
        );

        Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));

        //must reject if one of the execution requests size is <= 1 byte
        response = await rpc.engine_newPayloadV4(
                executionPayload,
                [],
                TestBlock.ParentBeaconBlockRoot,
                executionRequests: [Bytes.FromHexString("0x0001"), Bytes.FromHexString("0x01"), Bytes.FromHexString("0x0101")]
        );

        Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
    }

    [Test]
    public async Task NewPayloadV4_returns_invalid_params_for_block_access_list()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Prague.Instance);
        Block block = Build.A.Block
            .WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithParentBeaconBlockRoot(Keccak.Zero)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithWithdrawals([])
            .TestObject;
        ExecutionPayloadV3 executionPayload = ExecutionPayloadV3.Create(block);
        executionPayload.BlockAccessList = Bytes.FromHexString("0xc0");

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV4(
            executionPayload,
            [],
            Keccak.Zero,
            []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(response.Result.Error, Does.StartWith("Block access list"));
        }
    }

    [Test]
    public async Task NewPayloadV4_returns_invalid_payload_for_empty_block_access_list_with_header_hash()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Prague.Instance);
        Block block = Build.A.Block
            .WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithParentBeaconBlockRoot(Keccak.Zero)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithWithdrawals([])
            .TestObject;
        block.Header.BlockAccessListHash = Keccak.OfAnEmptySequenceRlp;
        block.Header.RequestsHash = ExecutionRequestExtensions.CalculateHashFromFlatEncodedRequests([]);
        block.Header.Hash = block.Header.CalculateHash();
        ExecutionPayloadV3 executionPayload = ExecutionPayloadV3.Create(block);
        executionPayload.BlockAccessList = [];

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV4(
            executionPayload,
            [],
            Keccak.Zero,
            []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(response.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
        }
    }

    [Test]
    public async Task NewPayloadV4_returns_invalid_params_for_empty_block_access_list_on_valid_payload()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Prague.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV3 executionPayload = (ExecutionPayloadV3)(await ProduceBranchV4(
            rpc,
            chain,
            1,
            CreateParentBlockRequestOnHead(chain.BlockTree),
            setHead: false)).Single();
        executionPayload.BlockAccessList = [];

        ResultWrapper<PayloadStatusV1> response = await rpc.engine_newPayloadV4(
            executionPayload,
            [],
            Keccak.Zero,
            []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
        }
    }

    [Test]
    public async Task NewPayloadV3_returns_invalid_params_for_block_access_list()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Cancun.Instance);
        Block block = Build.A.Block
            .WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithParentBeaconBlockRoot(Keccak.Zero)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithWithdrawals([])
            .TestObject;
        ExecutionPayloadV3 executionPayload = ExecutionPayloadV3.Create(block);
        executionPayload.BlockAccessList = Bytes.FromHexString("0xc0");

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV3(
            executionPayload,
            [],
            Keccak.Zero);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(response.Result.Error, Does.StartWith("Block access list"));
        }
    }

    [TestCaseSource(nameof(NewPayloadForkWindowCases))]
    public async Task<int> NewPayload_returns_unsupported_fork_outside_its_fork_window(IReleaseSpec releaseSpec, int version)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec);
        // The payload carries every field the method's structure requires, so only its fork window can reject it.
        bool hasBlobFields = releaseSpec.IsCancunEnabled || version >= EngineApiVersions.NewPayload.V3;
        bool hasAmsterdamFields = releaseSpec.IsAmsterdamEnabled || version >= EngineApiVersions.NewPayload.V5;
        Block block = Build.A.Block
            .WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithWithdrawals(releaseSpec.IsShanghaiEnabled ? [] : null)
            .WithParentBeaconBlockRoot(releaseSpec.IsCancunEnabled ? Keccak.Zero : null)
            .WithBlobGasUsed(hasBlobFields ? 0UL : null)
            .WithExcessBlobGas(hasBlobFields ? 0UL : null)
            .WithEncodedBlockAccessList(hasAmsterdamFields ? RlpTestHelper.OfEmptyList : null)
            .WithSlotNumber(hasAmsterdamFields ? 0UL : null)
            .TestObject;
        IEngineRpcModule rpc = chain.EngineRpcModule;

        return version switch
        {
            EngineApiVersions.NewPayload.V1 => (await rpc.engine_newPayloadV1(ExecutionPayload.Create(block))).ErrorCode,
            EngineApiVersions.NewPayload.V2 => (await rpc.engine_newPayloadV2(ExecutionPayload.Create(block))).ErrorCode,
            EngineApiVersions.NewPayload.V3 => (await rpc.engine_newPayloadV3(ExecutionPayloadV3.Create(block), [], Keccak.Zero)).ErrorCode,
            EngineApiVersions.NewPayload.V4 => (await rpc.engine_newPayloadV4(ExecutionPayloadV3.Create(block), [], Keccak.Zero, [])).ErrorCode,
            EngineApiVersions.NewPayload.V5 => (await rpc.engine_newPayloadV5(ExecutionPayloadV4.Create(block), [], Keccak.Zero, [])).ErrorCode,
            EngineApiVersions.NewPayload.V6 => (await rpc.engine_newPayloadV6(ExecutionPayloadV4.Create(block), [], Keccak.Zero, [], [])).ErrorCode,
            EngineApiVersions.NewPayload.V7 => (await rpc.engine_newPayloadV7(ExecutionPayloadV5.Create(block), [], Keccak.Zero, [])).ErrorCode,
            _ => throw new ArgumentOutOfRangeException(nameof(version))
        };
    }

    private static IEnumerable<TestCaseData> NewPayloadForkWindowCases()
    {
        (IReleaseSpec Spec, int Version, int ExpectedErrorCode)[] cases =
        [
            (Paris.Instance, EngineApiVersions.NewPayload.V1, ErrorCodes.None),
            // V1 predates -38005, so its fork check answers with invalid params.
            (Cancun.Instance, EngineApiVersions.NewPayload.V1, ErrorCodes.InvalidParams),
            (Paris.Instance, EngineApiVersions.NewPayload.V2, ErrorCodes.None),
            (Shanghai.Instance, EngineApiVersions.NewPayload.V2, ErrorCodes.None),
            (Cancun.Instance, EngineApiVersions.NewPayload.V2, MergeErrorCodes.UnsupportedFork),
            (Shanghai.Instance, EngineApiVersions.NewPayload.V3, MergeErrorCodes.UnsupportedFork),
            (Cancun.Instance, EngineApiVersions.NewPayload.V3, ErrorCodes.None),
            (Prague.Instance, EngineApiVersions.NewPayload.V3, MergeErrorCodes.UnsupportedFork),
            (Cancun.Instance, EngineApiVersions.NewPayload.V4, MergeErrorCodes.UnsupportedFork),
            (Prague.Instance, EngineApiVersions.NewPayload.V4, ErrorCodes.None),
            (Osaka.Instance, EngineApiVersions.NewPayload.V4, ErrorCodes.None),
            (Amsterdam.Instance, EngineApiVersions.NewPayload.V4, MergeErrorCodes.UnsupportedFork),
            (Osaka.Instance, EngineApiVersions.NewPayload.V5, MergeErrorCodes.UnsupportedFork),
            (Amsterdam.Instance, EngineApiVersions.NewPayload.V5, ErrorCodes.None),
            (Bogota.Instance, EngineApiVersions.NewPayload.V5, MergeErrorCodes.UnsupportedFork),
            (Amsterdam.Instance, EngineApiVersions.NewPayload.V6, MergeErrorCodes.UnsupportedFork),
            (Bogota.Instance, EngineApiVersions.NewPayload.V6, ErrorCodes.None),
            (Bogota.Instance, EngineApiVersions.NewPayload.V7, MergeErrorCodes.UnsupportedFork),
            (Eip8141Prototype.Instance, EngineApiVersions.NewPayload.V7, MergeErrorCodes.UnsupportedFork),
            (Eip8288Prototype.Instance, EngineApiVersions.NewPayload.V5, MergeErrorCodes.UnsupportedFork),
            (Eip8288Prototype.Instance, EngineApiVersions.NewPayload.V7, ErrorCodes.None),
        ];

        foreach ((IReleaseSpec spec, int version, int expectedErrorCode) in cases)
        {
            yield return new TestCaseData(spec, version) { ExpectedResult = expectedErrorCode }
                .SetArgDisplayNames($"V{version}", spec.Name);
        }

        // execution-apis#1028: once dependency proofs are active the payload carries one, which only V7 takes.
        IReleaseSpec amsterdamWithProof = new OverridableReleaseSpec(Amsterdam.Instance) { IsDependencyProofEnabled = true };
        yield return new TestCaseData(amsterdamWithProof, EngineApiVersions.NewPayload.V5) { ExpectedResult = MergeErrorCodes.UnsupportedFork }
            .SetArgDisplayNames("V5", "Amsterdam+dependency proof");
        yield return new TestCaseData(amsterdamWithProof, EngineApiVersions.NewPayload.V7) { ExpectedResult = ErrorCodes.None }
            .SetArgDisplayNames("V7", "Amsterdam+dependency proof");
        // V7 carries no inclusion list, so it does not take an EIP-7805 fork's payload.
        yield return new TestCaseData(new OverridableReleaseSpec(Bogota.Instance) { IsDependencyProofEnabled = true }, EngineApiVersions.NewPayload.V7)
            { ExpectedResult = MergeErrorCodes.UnsupportedFork }.SetArgDisplayNames("V7", "Bogota+dependency proof");
    }

    [TestCase(30)]
    public async Task can_progress_chain_one_by_one_v4(int count)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Prague.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV4(rpc, chain, count, CreateParentBlockRequestOnHead(chain.BlockTree), true))
            .LastOrDefault()?.BlockHash ?? Keccak.Zero;
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(lastHash));
        Block? last = RunForAllBlocksInBranch(chain.BlockTree, chain.BlockTree.HeadHash, static b => b.IsGenesis, true);
        Assert.That(last, Is.Not.Null);
        Assert.That(last!.IsGenesis, Is.True);
    }

    [TestCase(30)]
    public async Task can_progress_chain_one_by_one_v4_with_requests(int count)
    {
        ExecutionRequestsProcessorMock executionRequestsProcessorMock = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Prague.Instance, null, null, executionRequestsProcessorMock);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV4(rpc, chain, count, CreateParentBlockRequestOnHead(chain.BlockTree), true, withRequests: true))
            .LastOrDefault()?.BlockHash ?? Keccak.Zero;
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(lastHash));
        Block? last = RunForAllBlocksInBranch(chain.BlockTree, chain.BlockTree.HeadHash, static b => b.IsGenesis, true);
        Assert.That(last, Is.Not.Null);
        Assert.That(last!.IsGenesis, Is.True);

        Block? head = chain.BlockTree.Head;
        // ExecutionRequests is a transient property (not in RLP), so it may not survive
        // cache round-trips. Verify via RequestsHash on the header instead, which IS persisted.
        Assert.That(head!.Header.RequestsHash, Is.EqualTo(ExecutionRequestExtensions.CalculateHashFromFlatEncodedRequests(ExecutionRequestsProcessorMock.Requests)));
    }

    // EIP-7843: in SimulateBlockProduction mode the attributes are synthesised from the head itself,
    // so their slot must be strictly greater than the head's or the handler rejects its own attributes.
    [Test]
    public async Task ForkchoiceUpdatedV4_without_attributes_simulates_block_production_after_Eip7843()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(
            Amsterdam.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0", SimulateBlockProduction = true });
        Hash256 head = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV1Result> result = await chain.EngineRpcModule
            .engine_forkchoiceUpdatedV4(new ForkchoiceStateV1(head, head, head), null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        }
    }

    private async Task<IReadOnlyList<ExecutionPayload>> ProduceBranchV4(IEngineRpcModule rpc,
        MergeTestBlockchain chain,
        int count, ExecutionPayload startingParentBlock, bool setHead, Hash256? random = null, bool withRequests = false)
    {
        List<ExecutionPayload> blocks = [];
        ExecutionPayload parentBlock = startingParentBlock;
        Block? block = parentBlock.TryGetBlock().Data;
        UInt256? startingTotalDifficulty = block!.IsGenesis
            ? block.Difficulty : chain.BlockFinder.FindHeader(block!.Header!.ParentHash!)!.TotalDifficulty;
        BlockHeader parentHeader = block!.Header;
        parentHeader.TotalDifficulty = startingTotalDifficulty +
                                       parentHeader.Difficulty;
        for (int i = 0; i < count; i++)
        {
            ExecutionPayloadV3? getPayloadResult = await BuildAndGetPayloadOnBranchV4(rpc, chain, parentHeader,
                parentBlock.Timestamp + 12,
                random ?? TestItem.KeccakA, Address.Zero);
            PayloadStatusV1 payloadStatusResponse = (await rpc.engine_newPayloadV4(getPayloadResult, [], Keccak.Zero, executionRequests: withRequests ? ExecutionRequestsProcessorMock.Requests : Array.Empty<byte[]>())).Data;
            Assert.That(payloadStatusResponse.Status, Is.EqualTo(PayloadStatus.Valid));
            if (setHead)
            {
                Hash256 newHead = getPayloadResult!.BlockHash!;
                ForkchoiceStateV1 forkchoiceStateV1 = new(newHead, newHead, newHead);
                ResultWrapper<ForkchoiceUpdatedV1Result> setHeadResponse = await rpc.engine_forkchoiceUpdatedV3(forkchoiceStateV1);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(setHeadResponse.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
                    Assert.That(setHeadResponse.Data.PayloadId, Is.EqualTo(null));
                }
            }

            blocks.Add(getPayloadResult);
            parentBlock = getPayloadResult;
            block = parentBlock.TryGetBlock().Data!;
            block.Header.TotalDifficulty = parentHeader.TotalDifficulty + block.Header.Difficulty;
            parentHeader = block.Header;
        }

        return blocks;
    }

    private async Task<ExecutionPayloadV3> BuildAndGetPayloadOnBranchV4(
        IEngineRpcModule rpc, MergeTestBlockchain chain, BlockHeader parentHeader,
        ulong timestamp, Hash256 random, Address feeRecipient)
    {
        PayloadAttributes payloadAttributes =
            new() { Timestamp = timestamp, PrevRandao = random, SuggestedFeeRecipient = feeRecipient, ParentBeaconBlockRoot = Keccak.Zero, Withdrawals = [] };

        // we're using payloadService directly, because we can't use fcU for branch
        string payloadId = chain.PayloadPreparationService!.StartPreparingPayload(parentHeader, payloadAttributes)!;

        ResultWrapper<GetPayloadV4Result?> getPayloadResult =
            await rpc.engine_getPayloadV4(Bytes.FromHexString(payloadId));
        return getPayloadResult.Data!.ExecutionPayload!;
    }


    private static IEnumerable<IList<byte[]>> GetPayloadRequestsTestCases()
    {
        yield return ExecutionRequestsProcessorMock.Requests;
    }

    private async Task<ExecutionPayloadV3> BuildAndSendNewBlockV4(
        IEngineRpcModule rpc,
        MergeTestBlockchain chain,
        bool waitForBlockImprovement,
        Withdrawal[]? withdrawals)
    {
        Hash256 head = chain.BlockTree.HeadHash!;
        ulong timestamp = Timestamper.UnixTime.Seconds;
        Hash256 random = Keccak.Zero;
        Address feeRecipient = Address.Zero;
        ExecutionPayloadV3 executionPayload = await BuildAndGetPayloadResultV4(rpc, chain, head,
            Keccak.Zero, head, timestamp, random, feeRecipient, withdrawals, waitForBlockImprovement);
        ResultWrapper<PayloadStatusV1> executePayloadResult =
            await rpc.engine_newPayloadV4(executionPayload, [], executionPayload.ParentBeaconBlockRoot, executionRequests: ExecutionRequestsProcessorMock.Requests);
        Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        return executionPayload;
    }

    private async Task<ExecutionPayloadV3> BuildAndGetPayloadResultV4(
        IEngineRpcModule rpc,
        MergeTestBlockchain chain,
        Hash256 headBlockHash,
        Hash256 finalizedBlockHash,
        Hash256 safeBlockHash,
        ulong timestamp,
        Hash256 random,
        Address feeRecipient,
        Withdrawal[]? withdrawals,
        bool waitForBlockImprovement = true)
    {
        Task blockImprovementWait = waitForBlockImprovement
            ? chain.WaitForImprovedBlock()
            : Task.CompletedTask;

        ForkchoiceStateV1 forkchoiceState = new(headBlockHash, finalizedBlockHash, safeBlockHash);
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = timestamp,
            PrevRandao = random,
            SuggestedFeeRecipient = feeRecipient,
            ParentBeaconBlockRoot = Keccak.Zero,
            Withdrawals = withdrawals,
        };

        ResultWrapper<ForkchoiceUpdatedV1Result> result = rpc.engine_forkchoiceUpdatedV3(forkchoiceState, payloadAttributes).Result;
        string? payloadId = result.Data.PayloadId;

        await blockImprovementWait;

        ResultWrapper<GetPayloadV4Result?> getPayloadResult =
            await rpc.engine_getPayloadV4(Bytes.FromHexString(payloadId!));

        return getPayloadResult.Data!.ExecutionPayload!;
    }
}
