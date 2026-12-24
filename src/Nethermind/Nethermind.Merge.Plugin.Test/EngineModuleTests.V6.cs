// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Collections;
using System.Threading.Tasks;
using Nethermind.Blockchain.Blocks;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Serialization.FluentRlp;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.Config;
using Nethermind.Core.Messages;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Core.Specs;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Reflection;
using Nethermind.Facade.Eth;
using Nethermind.State;
using Nethermind.TxPool;
using Nethermind.Int256;
using Nethermind.JsonRpc.Test;
using System;
using Nethermind.Core.Test;
using Nethermind.Crypto;
using Autofac;
using NSubstitute;

namespace Nethermind.Merge.Plugin.Test;

public partial class EngineModuleTests
{
    public enum BalErrorKind
    {
        None,
        IncorrectChange,
        MissingChange,
        SurplusChange,
        SurplusReads,
        MissingStorageReadOnlyAccount,
    }

    [TestCase("0xa04968dfc2905bb5a79a1ad614b305f04e3fcbde14aeb724e603589103a95196", "0x87d0fad9d6a03b251234c25c1886a181e8e0855f77da7e50ce3dca8e9ecbc24b", "0x4c297f9404c233588f95de66ed9fcbea2d51bc1923aed71c1510050e0e96f339", "0xa12cc4c6899afd77")]
    [NonParallelizable]
    public virtual async Task Should_process_block_as_expected_V6(
        string latestValidHash,
        string blockHash,
        string stateRoot,
        string payloadId,
        string? customWithdrawalContractAddress = null)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Hash256 prevRandao = Keccak.Zero;
        Address feeRecipient = TestItem.AddressC;
        ulong timestamp = Timestamper.UnixTime.Seconds;
        const ulong slotNumber = 1;
        ulong targetGasLimit = chain.BlockTree.Head!.GasLimit;
        var fcuState = new
        {
            headBlockHash = startingHead.ToString(),
            safeBlockHash = startingHead.ToString(),
            finalizedBlockHash = Keccak.Zero.ToString()
        };
        Withdrawal[] withdrawals = [];
        var payloadAttrs = new
        {
            timestamp = timestamp.ToHexString(true),
            prevRandao = prevRandao.ToString(),
            suggestedFeeRecipient = feeRecipient.ToString(),
            withdrawals,
            parentBeaconBLockRoot = Keccak.Zero,
            slotNumber = slotNumber.ToHexString(true),
            targetGasLimit = targetGasLimit.ToHexString(true),
        };
        object?[] parameters = [chain.JsonSerializer.Serialize(fcuState), chain.JsonSerializer.Serialize(payloadAttrs)];

        string response = await RpcTest.TestSerializedRequest(rpc, "engine_forkchoiceUpdatedV4", parameters!);
        JsonRpcSuccessResponse successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(successResponse, Is.Not.Null);
            Assert.That(response, Is.EqualTo(chain.JsonSerializer.Serialize(new JsonRpcSuccessResponse
            {
                Id = successResponse.Id,
                Result = new ForkchoiceUpdatedV1Result
                {
                    PayloadId = payloadId,
                    PayloadStatus = new PayloadStatusV1
                    {
                        LatestValidHash = new(latestValidHash),
                        Status = PayloadStatus.Valid,
                        ValidationError = null
                    }
                }
            })));
        }

        BlockAccessListBuilder expectedBalBuilder = Build.A.BlockAccessList.WithPrecompileChanges(startingHead, timestamp);
        if (customWithdrawalContractAddress is not null)
        {
            expectedBalBuilder.WithAccountChanges([new(new Address(customWithdrawalContractAddress)), new(Address.SystemUser)]);
        }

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
                SlotNumber = slotNumber
            },
            [],
            [],
            withdrawals,
            expectedBalBuilder.TestObject);
        GetPayloadV6Result expectedPayload = new(block, UInt256.Zero, new BlobsBundleV2(block), executionRequests: [], shouldOverrideBuilder: false);

        response = await RpcTest.TestSerializedRequest(rpc, "engine_getPayloadV6", payloadId);
        successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(successResponse, Is.Not.Null);
            string expectedResponse = chain.JsonSerializer.Serialize(new JsonRpcSuccessResponse
            {
                Id = successResponse.Id,
                Result = expectedPayload
            });
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(response), JsonNode.Parse(expectedResponse)), Is.True);
        }

        response = await RpcTest.TestSerializedRequest(rpc, "engine_newPayloadV5",
            chain.JsonSerializer.Serialize(ExecutionPayloadV4.Create(block)), "[]", Keccak.Zero.ToString(true), "[]");
        successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(successResponse, Is.Not.Null);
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
        }

        fcuState = new
        {
            headBlockHash = expectedBlockHash.ToString(true),
            safeBlockHash = expectedBlockHash.ToString(true),
            finalizedBlockHash = startingHead.ToString(true)
        };
        parameters = [chain.JsonSerializer.Serialize(fcuState), null];

        response = await RpcTest.TestSerializedRequest(rpc, "engine_forkchoiceUpdatedV4", parameters!);
        successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(successResponse, Is.Not.Null);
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
    }

    [Test]
    public async Task ForkchoiceUpdatedV4_should_use_json_target_gas_limit()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ulong targetGasLimit = (ulong)chain.BlockTree.Head!.GasLimit - 1;
        ulong timestamp = Timestamper.UnixTime.Seconds;

        var forkchoiceState = new
        {
            headBlockHash = chain.BlockTree.HeadHash!.ToString(true),
            safeBlockHash = chain.BlockTree.HeadHash.ToString(true),
            finalizedBlockHash = chain.BlockTree.HeadHash.ToString(true)
        };
        var payloadAttributes = new
        {
            timestamp = timestamp.ToHexString(true),
            prevRandao = Keccak.Zero.ToString(true),
            suggestedFeeRecipient = TestItem.AddressC.ToString(true),
            withdrawals = Array.Empty<Withdrawal>(),
            parentBeaconBlockRoot = Keccak.Zero.ToString(true),
            slotNumber = 1UL.ToHexString(true),
            targetGasLimit = targetGasLimit.ToHexString(true)
        };

        string forkchoiceResponse = await RpcTest.TestSerializedRequest(
            rpc,
            "engine_forkchoiceUpdatedV4",
            chain.JsonSerializer.Serialize(forkchoiceState),
            chain.JsonSerializer.Serialize(payloadAttributes));
        string? payloadId = JsonNode.Parse(forkchoiceResponse)?["result"]?["payloadId"]?.GetValue<string>();

        Assert.That(payloadId, Is.Not.Null);

        string payloadResponse = await RpcTest.TestSerializedRequest(rpc, "engine_getPayloadV6", payloadId!);
        string? actualGasLimit = JsonNode.Parse(payloadResponse)?["result"]?["executionPayload"]?["gasLimit"]?.GetValue<string>();

        Assert.That(actualGasLimit, Is.EqualTo(targetGasLimit.ToHexString(true)));
    }

    [Test]
    public async Task ForkchoiceUpdatedV4_should_reject_json_payload_attributes_without_target_gas_limit()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        var forkchoiceState = new
        {
            headBlockHash = chain.BlockTree.HeadHash!.ToString(true),
            safeBlockHash = chain.BlockTree.HeadHash.ToString(true),
            finalizedBlockHash = chain.BlockTree.HeadHash.ToString(true)
        };
        var payloadAttributes = new
        {
            timestamp = Timestamper.UnixTime.Seconds.ToHexString(true),
            prevRandao = Keccak.Zero.ToString(true),
            suggestedFeeRecipient = TestItem.AddressC.ToString(true),
            withdrawals = Array.Empty<Withdrawal>(),
            parentBeaconBlockRoot = Keccak.Zero.ToString(true),
            slotNumber = 1UL.ToHexString(true)
        };

        string response = await RpcTest.TestSerializedRequest(
            rpc,
            "engine_forkchoiceUpdatedV4",
            chain.JsonSerializer.Serialize(forkchoiceState),
            chain.JsonSerializer.Serialize(payloadAttributes));

        Assert.That(JsonNode.Parse(response)?["error"]?["code"]?.GetValue<int>(), Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes));
    }

    [Test]
    public async Task ForkchoiceUpdatedV4_should_accept_zero_json_target_gas_limit()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        var forkchoiceState = new
        {
            headBlockHash = chain.BlockTree.HeadHash!.ToString(true),
            safeBlockHash = chain.BlockTree.HeadHash.ToString(true),
            finalizedBlockHash = chain.BlockTree.HeadHash.ToString(true)
        };
        var payloadAttributes = new
        {
            timestamp = Timestamper.UnixTime.Seconds.ToHexString(true),
            prevRandao = Keccak.Zero.ToString(true),
            suggestedFeeRecipient = TestItem.AddressC.ToString(true),
            withdrawals = Array.Empty<Withdrawal>(),
            parentBeaconBlockRoot = Keccak.Zero.ToString(true),
            slotNumber = 1UL.ToHexString(true),
            targetGasLimit = 0UL.ToHexString(true)
        };

        string response = await RpcTest.TestSerializedRequest(
            rpc,
            "engine_forkchoiceUpdatedV4",
            chain.JsonSerializer.Serialize(forkchoiceState),
            chain.JsonSerializer.Serialize(payloadAttributes));

        JsonNode? responseJson = JsonNode.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(responseJson?["error"], Is.Null);
            Assert.That(responseJson?["result"]?["payloadStatus"]?["status"]?.GetValue<string>(), Is.EqualTo(PayloadStatus.Valid));
            Assert.That(responseJson?["result"]?["payloadId"]?.GetValue<string>(), Is.Not.Null);
        }
    }


    [TestCase("0x63c4e9be558e6f4446bebacafd184339fe60851fd2eff7ba78e5d7fb7c295273", "0x984cf2a2391acd1f82a6de566c3833583c6c3010189c9c074de07a7ff57d9843", "0x545c6930d939f6ab63caf8667daa557fa6d2d3664a56234cce8d3976d07421c6", false, false)]
    [TestCase(null, null, null, false, true)]
    [TestCase("0x430047ea0888f341cd491947802468f1881fcc293e2a87bf1285fb2d55cd7cf2", "0x40a2086362a12d916313b9529e43649c17130fedbdbb7884626a6c459ed0797b", "0x16aae2fc4fbde1ad2afa4635aaef15944c8699446b85dc7dd394b79651970aa2", true, false)]
    [TestCase("0x430047ea0888f341cd491947802468f1881fcc293e2a87bf1285fb2d55cd7cf2", "0x40a2086362a12d916313b9529e43649c17130fedbdbb7884626a6c459ed0797b", "0x16aae2fc4fbde1ad2afa4635aaef15944c8699446b85dc7dd394b79651970aa2", true, true)]
    public virtual Task NewPayloadV5_accepts_valid_BAL(string? blockHash, string? receiptsRoot, string? stateRoot, bool eip8037Enabled, bool useEnginePipeline) =>
        !eip8037Enabled && !useEnginePipeline
            ? NewPayloadV5_via_manual_block(blockHash, receiptsRoot, stateRoot)
            : NewPayloadV5_via_engine_built(blockHash, receiptsRoot, stateRoot, eip8037Enabled, useSerializedRpc: !useEnginePipeline);

    [Test]
    public async Task NewPayloadV5_returns_invalid_params_without_block_access_list()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        Block block = Build.A.Block
            .WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithParentBeaconBlockRoot(Keccak.Zero)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithWithdrawals([])
            .WithSlotNumber(1)
            .TestObject;
        ExecutionPayloadV4 executionPayload = ExecutionPayloadV4.Create(block);

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV5(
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

    private static IEnumerable<TestCaseData> MalformedBlockAccessListSource
    {
        get
        {
            yield return new TestCaseData("0x", "Error decoding block access list: Must be a complete RLP list", true);
            yield return new TestCaseData("0x", "Error decoding block access list: Must be a complete RLP list", false);
            yield return new TestCaseData("0x80", "Error decoding block access list: Must be a complete RLP list", true);
            yield return new TestCaseData("0x80", "Error decoding block access list: Must be a complete RLP list", false);
            yield return new TestCaseData("0xc1", "Error decoding block access list: Must be a complete RLP list", true);
            yield return new TestCaseData("0xc1", "Error decoding block access list: Must be a complete RLP list", false);
            yield return new TestCaseData("0xf8", "Error decoding block access list: Must be a complete RLP list", true);
            yield return new TestCaseData("0xf8", "Error decoding block access list: Must be a complete RLP list", false);
            yield return new TestCaseData("0xf800", "Error decoding block access list: Must be a complete RLP list", true);
            yield return new TestCaseData("0xf800", "Error decoding block access list: Must be a complete RLP list", false);
            yield return new TestCaseData("0xf838", "Error decoding block access list: Must be a complete RLP list", true);
            yield return new TestCaseData("0xf838", "Error decoding block access list: Must be a complete RLP list", false);
            yield return new TestCaseData("0xff", "Error decoding block access list: Must be a complete RLP list", true);
            yield return new TestCaseData("0xff", "Error decoding block access list: Must be a complete RLP list", false);
            yield return new TestCaseData("0xc0c0", "Error decoding block access list: Must be a complete RLP list", true);
            yield return new TestCaseData("0xc0c0", "Error decoding block access list: Must be a complete RLP list", false);
            yield return new TestCaseData("0xf6da940000000000000000000000000000000000000000c0c0c0c0c0da940000000000000000000000000000000000000000c0c0c0c0c0", "Error decoding block access list:", true);
            yield return new TestCaseData("0xf6da940000000000000000000000000000000000000000c0c0c0c0c0da940000000000000000000000000000000000000000c0c0c0c0c0", "Error decoding block access list:", false);
            yield return new TestCaseData("0xf83cdd940000000000000000000000000000000000000001c0c0c3c20101c0c0dd940000000000000000000000000000000000000001c0c0c3c20102c0c0", "Error decoding block access list: Account changes were in incorrect order.", true);
            yield return new TestCaseData("0xf83cdd940000000000000000000000000000000000000001c0c0c3c20101c0c0dd940000000000000000000000000000000000000001c0c0c3c20102c0c0", "Error decoding block access list: Account changes were in incorrect order.", false);
            yield return new TestCaseData("0xf822e1940000000000000000000000000000000000000001c0c0c4c3808180c3c20105c0", "Error decoding block access list:", true);
            yield return new TestCaseData("0xf822e1940000000000000000000000000000000000000001c0c0c4c3808180c3c20105c0", "Error decoding block access list:", false);
            yield return new TestCaseData("0xe3e2940000000000000000000000000000000000000001c0c0c5c480820080c3c20105c0", "Error decoding block access list: Non-canonical integer", true);
            yield return new TestCaseData("0xe3e2940000000000000000000000000000000000000001c0c0c5c480820080c3c20105c0", "Error decoding block access list: Non-canonical integer", false);
        }
    }

    [TestCaseSource(nameof(MalformedBlockAccessListSource))]
    public async Task NewPayloadV5_rejects_malformed_block_access_list(string encodedBlockAccessList, string expectedValidationError, bool isParentKnown)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        Block block = Build.A.Block
            .WithNumber(chain.BlockTree.Head!.Number + 1)
            .WithParentHash(isParentKnown ? chain.BlockTree.HeadHash! : TestItem.KeccakF)
            .WithParentBeaconBlockRoot(Keccak.Zero)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithWithdrawals([])
            .WithSlotNumber(1)
            .TestObject;
        ExecutionPayloadV4 executionPayload = ExecutionPayloadV4.Create(block);
        executionPayload.BlockAccessList = Bytes.FromHexString(encodedBlockAccessList);

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV5(
            executionPayload,
            [],
            Keccak.Zero,
            []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(response.Data, Is.Not.Null);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(response.Data.LatestValidHash, Is.Null);
            Assert.That(response.Data.ValidationError, Does.StartWith(expectedValidationError));
        }
    }

    [Test]
    public async Task NewPayloadV5_caches_a_block_without_parent_with_only_its_encoded_access_list()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        ExecutionPayloadV4 payload = await GetPayloadV6OnHead(chain);
        payload.ParentHash = TestItem.KeccakF;
        payload.GasLimit = 1UL << 50;
        payload.BlockAccessList = EncodeStorageReadsAccessList((int)(chain.BlockTree.Head!.GasLimit * 2 / Eip7928Constants.ItemCost));
        payload.BlockHash = payload.TryGetBlock().Data!.CalculateHash();

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, []);

        chain.Container.Resolve<IBlockCacheService>().BlockCache.TryGetValue(payload.BlockHash, out Block? cached);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(cached, Is.Not.Null);
            Assert.That(cached?.BlockAccessList, Is.Null);
            Assert.That(cached?.EncodedBlockAccessList, Is.SameAs(payload.BlockAccessList));
        }
    }

    /// <summary>
    /// The limit is the parent-bounded gas limit (parent + parent / 1024) over <c>ITEM_COST</c>, plus
    /// <c>BAL_SYSTEM_ITEMS</c> from EIP-8483: a list one item over it is rejected before decoding, and a list at it is
    /// decoded and fails later on the payload's own gas limit.
    /// </summary>
    [Test]
    public async Task NewPayload_checks_a_deferred_access_list_against_the_parent_gas_limit_before_decoding([Values] bool posParent, [Values] bool eip8483, [Values] bool overLimit)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(eip8483 ? Eip8483Prototype.Instance : Amsterdam.Instance);
        if (posParent) await ImportPayloadOnHead(chain);
        ExecutionPayloadV4 payload = await GetPayloadV6OnHead(chain);
        ulong parentGasLimit = chain.BlockTree.Head!.GasLimit;
        ulong maxItems = (parentGasLimit + parentGasLimit / 1024) / Eip7928Constants.ItemCost + (eip8483 ? Eip8483Constants.BalSystemItems : 0);
        payload.GasLimit = 1UL << 50;
        payload.BlockAccessList = EncodeStorageReadsAccessList((int)maxItems + (overLimit ? 1 : 0));
        payload.BlockHash = payload.CalculateHashWithoutDecoding()!;

        PayloadStatusV1 status = await HandleDeferredPayload(chain, payload);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Status, Is.EqualTo(PayloadStatus.Invalid));
            if (overLimit)
            {
                Assert.That(status.LatestValidHash, Is.EqualTo(posParent ? payload.ParentHash : Keccak.Zero));
                Assert.That(status.ValidationError, Does.StartWith("BlockAccessListGasLimitExceeded"));
            }
            else
            {
                Assert.That(status.ValidationError, Does.Contain("InvalidGasLimit"));
            }
        }
    }

    /// <summary>
    /// Without a parent the list is checked against the payload's own gas limit over <c>ITEM_COST</c>, plus
    /// <c>BAL_SYSTEM_ITEMS</c> from EIP-8483, before the block is cached.
    /// </summary>
    [Test]
    public async Task NewPayloadV5_checks_an_access_list_without_parent_against_the_payload_gas_limit([Values] bool eip8483, [Values] bool overLimit)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(eip8483 ? Eip8483Prototype.Instance : Amsterdam.Instance);
        ExecutionPayloadV4 payload = await GetPayloadV6OnHead(chain);
        payload.ParentHash = TestItem.KeccakF;
        ulong maxItems = payload.GasLimit / Eip7928Constants.ItemCost + (eip8483 ? Eip8483Constants.BalSystemItems : 0);
        payload.BlockAccessList = EncodeStorageReadsAccessList((int)maxItems + (overLimit ? 1 : 0));
        payload.BlockHash = payload.CalculateHashWithoutDecoding()!;

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Status, Is.EqualTo(overLimit ? PayloadStatus.Invalid : PayloadStatus.Syncing));
            Assert.That(response.Data.LatestValidHash, Is.Null);
            Assert.That(response.Data.ValidationError, overLimit ? Does.StartWith("BlockAccessListGasLimitExceeded") : Is.Null);
        }
    }

    [Test]
    public async Task NewPayloadV5_checks_the_access_list_against_the_parent_gas_limit_before_decoding([Values] bool matchingHash, [Values] bool posParent)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        if (posParent) await ImportPayloadOnHead(chain);
        ExecutionPayloadV4 payload = await GetPayloadV6OnHead(chain);
        payload.GasLimit = 1UL << 50;
        byte[] encodedBlockAccessList = EncodeStorageReadsAccessList((int)(chain.BlockTree.Head!.GasLimit * 2 / Eip7928Constants.ItemCost));
        payload.BlockAccessList = encodedBlockAccessList;
        payload.BlockHash = matchingHash ? payload.TryGetBlock().Data!.CalculateHash() : TestItem.KeccakF;
        payload.BlockAccessList = [.. encodedBlockAccessList];

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(response.Data.LatestValidHash, Is.EqualTo(matchingHash ? posParent ? payload.ParentHash : Keccak.Zero : null));
            Assert.That(response.Data.ValidationError, Does.StartWith("BlockAccessListGasLimitExceeded"));
        }
    }

    [Test]
    public async Task NewPayloadV5_rejects_more_transactions_than_the_parent_gas_limit_allows_and_names_an_ancestor_only_for_a_correct_block_hash([Values] bool matchingHash, [Values] bool posParent, [Values] bool malformedAccessList)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        if (posParent) await ImportPayloadOnHead(chain);
        ExecutionPayloadV4 payload = await GetPayloadV6OnHead(chain);
        byte[] transaction = TxDecoder.Instance.Encode(Build.A.Transaction.SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).TestObject, RlpBehaviors.SkipTypedWrapping);
        payload.Transactions = Enumerable.Repeat(transaction, (int)(chain.BlockTree.Head!.GasLimit / 5_000)).ToArray();
        payload.GasLimit = ulong.MaxValue;
        if (malformedAccessList) payload.BlockAccessList = [0xC1, 0x80];
        payload.BlockHash = matchingHash ? payload.CalculateHashWithoutDecoding()! : TestItem.KeccakF;

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(response.Data.LatestValidHash, Is.EqualTo(matchingHash && !malformedAccessList ? posParent ? payload.ParentHash : Keccak.Zero : null));
            Assert.That(response.Data.ValidationError, Does.StartWith(malformedAccessList ? "Error decoding block access list" : "Transaction count"));
        }
    }

    [Test]
    public async Task NewPayloadV5_rejects_a_malformed_access_list_over_the_parent_gas_limit_without_latest_valid_hash()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        ExecutionPayloadV4 payload = await GetPayloadV6OnHead(chain);
        payload.GasLimit = 1UL << 50;
        byte[] encodedBlockAccessList = EncodeStorageReadsAccessList((int)(chain.BlockTree.Head!.GasLimit * 2 / Eip7928Constants.ItemCost));
        int firstAddress = encodedBlockAccessList.AsSpan().IndexOf(Bytes.Concat([0x94], Address.FromNumber(1).Bytes));
        encodedBlockAccessList[firstAddress + Address.Size] = byte.MaxValue;
        payload.BlockAccessList = encodedBlockAccessList;

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(response.Data.LatestValidHash, Is.Null);
            Assert.That(response.Data.ValidationError, Is.EqualTo("Error decoding block access list: Account changes were in incorrect order."));
        }
    }

    [Test]
    public async Task NewPayload_validates_a_deferred_access_list_without_access_list_execution()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance, configurer: static builder => builder
            .AddDecorator<IBlocksConfig>(static (_, blocksConfig) =>
            {
                blocksConfig.ParallelExecution = false;
                blocksConfig.ParallelExecutionBatchRead = false;
                return blocksConfig;
            }));
        ExecutionPayloadV4 payload = await GetPayloadV6OnHead(chain);
        payload.BlockAccessList = BlockAccessListDecoder.EncodeToBytes(Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithBalanceChanges(new BalanceChange(5, 1)).TestObject)
            .TestObject);
        payload.BlockHash = payload.TryGetBlock().Data!.CalculateHash();

        PayloadStatusV1 status = await HandleDeferredPayload(chain, payload);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(status.ValidationError, Does.Contain(BlockErrorMessages.BlockLevelAccessListIndexOutOfRange(5, 1)));
        }
    }

    internal static async Task<ExecutionPayloadV4> GetPayloadV6OnHead(MergeTestBlockchain chain)
    {
        BlockHeader head = chain.BlockTree.Head!.Header;
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = head.Timestamp + 1,
            PrevRandao = TestItem.KeccakH,
            SuggestedFeeRecipient = TestItem.AddressF,
            Withdrawals = [],
            ParentBeaconBlockRoot = TestItem.KeccakE,
            SlotNumber = head.SlotNumber + 1,
            TargetGasLimit = head.GasLimit
        };
        ForkchoiceStateV1 forkchoiceState = new(head.Hash!, head.Hash!, head.Hash!);
        string payloadId = (await chain.EngineRpcModule.engine_forkchoiceUpdatedV4(forkchoiceState, payloadAttributes)).Data.PayloadId!;
        ExecutionPayloadV4 payload = (await chain.EngineRpcModule.engine_getPayloadV6(Bytes.FromHexString(payloadId))).Data!.ExecutionPayload;
        payload.ParentBeaconBlockRoot = TestItem.KeccakE;
        payload.ExecutionRequests = [];
        return payload;
    }

    /// <summary>Imports a block built on the PoW genesis head and makes it the PoS head.</summary>
    private static async Task ImportPayloadOnHead(MergeTestBlockchain chain)
    {
        ExecutionPayloadV4 payload = await GetPayloadV6OnHead(chain);
        ResultWrapper<PayloadStatusV1> status = await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, []);
        Assert.That(status.Data.Status, Is.EqualTo(PayloadStatus.Valid), status.Data.ValidationError);
        await chain.WaitForCommitted(payload.BlockHash!);
        ForkchoiceStateV1 forkchoiceState = new(payload.BlockHash!, payload.BlockHash!, payload.BlockHash!);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoice = await chain.EngineRpcModule.engine_forkchoiceUpdatedV4(forkchoiceState, null);
        Assert.That(forkchoice.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    private static async Task<PayloadStatusV1> HandleDeferredPayload(MergeTestBlockchain chain, ExecutionPayloadV4 payload)
    {
        Assert.That(payload.TryDeferBlockAccessListDecode(Eip7928Constants.MaxItems(payload.GasLimit, systemItemAllowance: false), out string? error), Is.True, error);
        ResultWrapper<PayloadStatusV1> response = await chain.Container.Resolve<IAsyncHandler<ExecutionPayload, PayloadStatusV1>>().HandleAsync(payload);
        return response.Data;
    }

    /// <summary>A list of exactly <paramref name="itemCount"/> items: accounts that each read up to 127 slots.</summary>
    private static byte[] EncodeStorageReadsAccessList(int itemCount)
    {
        UInt256[] reads = new UInt256[127];
        for (int i = 0; i < reads.Length; i++) reads[i] = (UInt256)i;
        int itemsPerAccount = reads.Length + 1;
        ReadOnlyAccountChanges[] accounts = new ReadOnlyAccountChanges[(itemCount + itemsPerAccount - 1) / itemsPerAccount];
        for (int i = 0; i < accounts.Length; i++)
        {
            int accountReads = Math.Min(itemsPerAccount, itemCount - i * itemsPerAccount) - 1;
            accounts[i] = Build.An.AccountChanges.WithAddress(Address.FromNumber((UInt256)(i + 1))).WithStorageReads(reads[..accountReads]).TestObject;
        }

        return BlockAccessListDecoder.EncodeToBytes(Build.A.BlockAccessList.WithAccountChanges(accounts).TestObject);
    }

    [TestCase(
        "0x9d101a431b3af94e5ee308d6a29151bdcd58880470890f74b92bec3d55861767",
        "0xb7cd7ecf731166baf69674234dc243d3f8931976b0f1a379beafe0981d01bd2e",
        "0x7e1753f77e6e83be83cbe533f587d2660f683af828a4ce2fea4883a7af2444a6",
        "0xc1644379a8116690e4ce234c70e3db5cf6ea8bd54c0e6c581988c17c8b3154e9",
        null)]
    public virtual async Task NewPayloadV5_rejects_invalid_BAL_after_processing(string blockHash, string stateRoot, string invalidBalHash, string expectedBalHash, string? customWithdrawalContractAddress)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.NoEip8037Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block block = CreateBlockWithInvalidBal(chain, blockHash, stateRoot, customWithdrawalContractAddress);

        string response = await RpcTest.TestSerializedRequest(rpc, "engine_newPayloadV5",
            chain.JsonSerializer.Serialize(ExecutionPayloadV4.Create(block)), "[]", Keccak.Zero.ToString(true), "[]");
        JsonRpcSuccessResponse successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(successResponse, Is.Not.Null);
            Assert.That(response, Does.Contain("\"status\":\"INVALID\""));
            Assert.That(response, Does.Contain($"\"latestValidHash\":\"{Keccak.Zero.ToString(true)}\""));
            Assert.That(response,
                Does.Contain($"InvalidBlockLevelAccessListHash: Expected {expectedBalHash}, got {invalidBalHash}")
                .Or.Contain("InvalidBlockLevelAccessList: Account-set size mismatch"));
        }
    }

    [TestCase(
        "0x9d101a431b3af94e5ee308d6a29151bdcd58880470890f74b92bec3d55861767",
        "0xb7cd7ecf731166baf69674234dc243d3f8931976b0f1a379beafe0981d01bd2e",
        "0x7e1753f77e6e83be83cbe533f587d2660f683af828a4ce2fea4883a7af2444a6",
        null)]
    public virtual async Task NewPayloadV5_invalid_BAL_keeps_both_access_lists_in_bad_blocks(string blockHash, string stateRoot, string generatedBalHash, string? customWithdrawalContractAddress)
    {
        List<Block> inserted = [];
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.NoEip8037Instance, configurer: builder => builder
            .AddDecorator<IBadBlockStore>((_, inner) =>
            {
                IBadBlockStore store = Substitute.For<IBadBlockStore>();
                store.When(static s => s.Insert(Arg.Any<Block>(), Arg.Any<WriteFlags>())).Do(c =>
                {
                    inserted.Add(c.Arg<Block>());
                    inner.Insert(c.Arg<Block>(), c.Arg<WriteFlags>());
                });
                store.GetAll().Returns(_ => inner.GetAll());
                return store;
            }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block block = CreateBlockWithInvalidBal(chain, blockHash, stateRoot, customWithdrawalContractAddress);

        string response = await RpcTest.TestSerializedRequest(rpc, "engine_newPayloadV5",
            chain.JsonSerializer.Serialize(ExecutionPayloadV4.Create(block)), "[]", Keccak.Zero.ToString(true), "[]");
        Assert.That(response, Does.Contain("\"status\":\"INVALID\""));

        IDebugRpcModule debug = chain.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        JsonNode badBlock = JsonNode.Parse(chain.JsonSerializer.Serialize(debug.debug_getBadBlocks().Data))!.AsArray().Single()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(badBlock["hash"]!.GetValue<string>(), Is.EqualTo(blockHash));
            Assert.That(badBlock["blockAccessList"]!.GetValue<string>(), Is.EqualTo(BlockAccessListDecoder.EncodeToBytes(block.BlockAccessList!).ToHexString(true)));
            // Parallel execution only checks the suggested access list and does not build one.
            string? generated = badBlock["generatedBlockAccessList"]?.GetValue<string>();
            Assert.That(generated is null ? null : Keccak.Compute(Bytes.FromHexString(generated)),
                Parallel ? Is.Null : Is.EqualTo(new Hash256(generatedBalHash)));
            // The manager reuses its generated access list for the next block, so the bad block must keep its own copy.
            Assert.That(inserted.Single().EncodedGeneratedBlockAccessList?.ToHexString(true), Is.EqualTo(badBlock["generatedBlockAccessList"]?.GetValue<string>()));
        }
    }

    private static Block CreateBlockWithInvalidBal(MergeTestBlockchain chain, string blockHash, string stateRoot, string? customWithdrawalContractAddress)
    {
        const ulong timestamp = 1000000;
        const ulong slotNumber = 1;
        Hash256 parentHash = new(chain.BlockTree.HeadHash);

        BlockAccessListBuilder invalidBalBuilder = Build.A.BlockAccessList
            .WithPrecompileChanges(parentHash, timestamp)
            .WithAccountChanges([new(TestItem.AddressA)]); // additional address
        if (customWithdrawalContractAddress is not null)
        {
            invalidBalBuilder.WithAccountChanges([new(new Address(customWithdrawalContractAddress)), new(Address.SystemUser)]);
        }
        ReadOnlyBlockAccessList invalidBal = invalidBalBuilder.TestObject;

        Block block = new(
            new(
                parentHash,
                Keccak.OfAnEmptySequenceRlp,
                TestItem.AddressC,
                UInt256.Zero,
                1,
                chain.BlockTree.Head!.GasLimit,
                timestamp,
                []
            )
            {
                BlobGasUsed = 0,
                ExcessBlobGas = 0,
                BaseFeePerGas = 0,
                Bloom = Bloom.Empty,
                GasUsed = 0,
                Hash = new(blockHash),
                MixHash = Keccak.Zero,
                ParentBeaconBlockRoot = Keccak.Zero,
                ReceiptsRoot = Keccak.EmptyTreeHash,
                StateRoot = new(stateRoot),
                SlotNumber = slotNumber
            },
            [],
            [],
            [],
            invalidBal);

        return block;
    }

    protected static IEnumerable<TestCaseData> InvalidBalEarlyTestCases()
    {
        (string blockHash, BalErrorKind errorKind)[] perKindCases =
        [
            ("0x042127ebb0aca883ac57b4864a7c063d53b7afd3c3d8367e89ba2da12d644134", BalErrorKind.IncorrectChange),
            ("0x6c5ddddfda2f0b0cd74077604a7372391bd838a3b61065db422cccbb70252e75", BalErrorKind.MissingChange),
            ("0xec65b02910f7a1ec55337c066d838f9eb1dcb9f211b6f77fcb6e54e2137506a1", BalErrorKind.SurplusChange),
            ("0x9d1b7ff4f6f3b655113b4da108dfe7d9bad7331c8f6d0b8a90235db05afa6428", BalErrorKind.SurplusReads),
        ];

        foreach ((string blockHash, BalErrorKind errorKind) in perKindCases)
        {
            yield return new TestCaseData(blockHash, "0x984cf2a2391acd1f82a6de566c3833583c6c3010189c9c074de07a7ff57d9843", "0x545c6930d939f6ab63caf8667daa557fa6d2d3664a56234cce8d3976d07421c6", false, false, errorKind);
            yield return new TestCaseData(null, null, null, false, true, errorKind);
            yield return new TestCaseData("0x430047ea0888f341cd491947802468f1881fcc293e2a87bf1285fb2d55cd7cf2", "0x40a2086362a12d916313b9529e43649c17130fedbdbb7884626a6c459ed0797b", "0x16aae2fc4fbde1ad2afa4635aaef15944c8699446b85dc7dd394b79651970aa2", true, false, errorKind);
            yield return new TestCaseData("0x430047ea0888f341cd491947802468f1881fcc293e2a87bf1285fb2d55cd7cf2", "0x40a2086362a12d916313b9529e43649c17130fedbdbb7884626a6c459ed0797b", "0x16aae2fc4fbde1ad2afa4635aaef15944c8699446b85dc7dd394b79651970aa2", true, true, errorKind);
        }

        yield return new TestCaseData(null, null, null, false, true, BalErrorKind.MissingStorageReadOnlyAccount);
        yield return new TestCaseData("0x430047ea0888f341cd491947802468f1881fcc293e2a87bf1285fb2d55cd7cf2", "0x40a2086362a12d916313b9529e43649c17130fedbdbb7884626a6c459ed0797b", "0x16aae2fc4fbde1ad2afa4635aaef15944c8699446b85dc7dd394b79651970aa2", true, false, BalErrorKind.MissingStorageReadOnlyAccount);
        yield return new TestCaseData("0x430047ea0888f341cd491947802468f1881fcc293e2a87bf1285fb2d55cd7cf2", "0x40a2086362a12d916313b9529e43649c17130fedbdbb7884626a6c459ed0797b", "0x16aae2fc4fbde1ad2afa4635aaef15944c8699446b85dc7dd394b79651970aa2", true, true, BalErrorKind.MissingStorageReadOnlyAccount);
    }

    protected static string GetExpectedBalError(BalErrorKind errorKind, bool exactMatch = true) =>
        exactMatch
            ? errorKind switch
            {
                BalErrorKind.IncorrectChange => "InvalidBlockLevelAccessList: Suggested block-level access list contained surplus changes for 0xdc98b4d0af603b4fb5ccdd840406a0210e5deff8 at index 3.",
                BalErrorKind.MissingChange => "InvalidBlockLevelAccessList: Suggested block-level access list missing account changes for 0xdc98b4d0af603b4fb5ccdd840406a0210e5deff8 at index 2.",
                BalErrorKind.SurplusChange => "InvalidBlockLevelAccessList: Suggested block-level access list contained surplus changes for 0x65942aaf2c32a1aca4f14e82e94fce91960893a2 at index 2.",
                _ => "InvalidBlockLevelAccessList: Suggested block-level access list contained invalid storage reads.",
            }
            // The engine-built fixture changes an existing balance at row 1; the manual fixture above adds a row 3 change.
            : errorKind switch
            {
                BalErrorKind.IncorrectChange => "incorrect changes",
                BalErrorKind.MissingChange or BalErrorKind.MissingStorageReadOnlyAccount => "missing account changes",
                BalErrorKind.SurplusChange => "surplus changes",
                _ => "invalid storage reads",
            };

    private static void AssertInvalidBalError(string? validationError, string expectedError) =>
        Assert.That(validationError,
            Does.Contain(expectedError).Or.Contain("InvalidBlockLevelAccessListHash:"));

    [TestCaseSource(nameof(InvalidBalEarlyTestCases))]
    public virtual Task NewPayloadV5_rejects_invalid_BAL_early(
        string? blockHash, string? receiptsRoot, string? stateRoot,
        bool eip8037Enabled, bool useEnginePipeline, BalErrorKind errorKind)
    {
        bool useManualBlock = !eip8037Enabled && !useEnginePipeline;
        string expectedError = GetExpectedBalError(errorKind, exactMatch: useManualBlock);

        return useManualBlock
            ? NewPayloadV5_via_manual_block(blockHash, receiptsRoot, stateRoot, expectedError, errorKind)
            : NewPayloadV5_via_engine_built(blockHash, receiptsRoot, stateRoot, eip8037Enabled, expectedError, errorKind, useSerializedRpc: !useEnginePipeline);
    }

    [Test]
    [TestCase(null)]
    public virtual async Task GetPayloadV6_builds_block_with_BAL(string? customWithdrawalContractAddress)
    {
        ulong timestamp = 12;
        TestSpecProvider specProvider = new(Amsterdam.Instance);
        using MergeTestBlockchain chain = await CreateBlockchain(specProvider);

        Block genesis = chain.BlockFinder.FindGenesisBlock()!;
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = timestamp,
            PrevRandao = genesis.Header.Random!,
            SuggestedFeeRecipient = Address.Zero,
            ParentBeaconBlockRoot = Keccak.Zero,
            Withdrawals = [],
            SlotNumber = 1,
            TargetGasLimit = genesis.Header.GasLimit
        };

        Transaction tx = Build.A.Transaction
            .WithValue(1)
            .WithTo(TestItem.AddressB)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA)
            .TestObject;

        AcceptTxResult txPoolRes = chain.TxPool.SubmitTx(tx, TxHandlingOptions.None);
        Assert.That(txPoolRes, Is.EqualTo(AcceptTxResult.Accepted));

        ForkchoiceStateV1 fcuState = new(genesis.Hash!, genesis.Hash!, genesis.Hash!);

        Task improvedBlockWait = chain.WaitForImprovedBlock(genesis.Hash!, minTransactions: 1);

        ResultWrapper<ForkchoiceUpdatedV1Result> fcuResponse = await chain.EngineRpcModule.engine_forkchoiceUpdatedV4(fcuState, payloadAttributes);
        Assert.That(fcuResponse.Result.ResultType, Is.EqualTo(ResultType.Success));

        await improvedBlockWait;

        ResultWrapper<GetPayloadV6Result?> getPayloadResult =
            await chain.EngineRpcModule.engine_getPayloadV6(Bytes.FromHexString(fcuResponse.Data.PayloadId!));
        GetPayloadV6Result res = getPayloadResult.Data!;
        Assert.That(res.ExecutionPayload.BlockAccessList, Is.Not.Null);
        ReadOnlyBlockAccessList bal = Rlp.Decode<ReadOnlyBlockAccessList>(res.ExecutionPayload.BlockAccessList)!;

        BlockAccessListBuilder expectedBalBuilder = Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges
                .WithAddress(TestItem.AddressA)
                .WithBalanceChanges([
                    new(1, new UInt256(Bytes.FromHexString("0x3635c9adc5de9fadf7"), isBigEndian: true))
                ])
                .WithNonceChanges([new(1, 1)])
                .TestObject, Build.An.AccountChanges
                .WithAddress(TestItem.AddressB)
                .WithBalanceChanges([
                    new(1, new UInt256(Bytes.FromHexString("0x3635c9adc5dea00001"), isBigEndian: true))
                ])
                .TestObject, Build.An.AccountChanges
                .WithAddress(Address.Zero)
                .WithBalanceChanges([new(1, 0x5208)])
                .TestObject)
            .WithPrecompileChanges(genesis.Header.Hash!, timestamp);

        if (customWithdrawalContractAddress is not null)
        {
            // The AuRa withdrawal-contract system tx surfaces SYSTEM_ADDRESS in the BAL.
            expectedBalBuilder.WithAccountChanges([new(new Address(customWithdrawalContractAddress)), new(Address.SystemUser)]);
        }

        ReadOnlyBlockAccessList expected = expectedBalBuilder.TestObject;
        Assert.That(bal, Is.EqualTo(expected));
    }

    [Test]
    public virtual async Task GetPayloadBodiesHashV2_returns_correctly()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);

        List<Hash256> blockHashes = [];
        for (int i = 1; i < 5; i++)
        {
            ExecutionPayloadV4 payload = await AddNewBlockV6(chain.EngineRpcModule, chain, 1);
            blockHashes.Add(payload.BlockHash);
        }

        ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV2Result?>> response = await chain.EngineRpcModule.engine_getPayloadBodiesByHashV2([
            blockHashes.ElementAt(1),
            blockHashes.ElementAt(2),
            Hash256.Zero
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(response.Data.Count, Is.EqualTo(3));
            Assert.That(response.Data.ElementAt(2), Is.Null);
        }

        Assert.That(await StreamedAccessLists(response), Has.Exactly(2).Matches<string>(IsStoredAccessList));
    }

    [Test]
    public virtual async Task GetPayloadBodiesByRangeV2_returns_correctly()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);

        for (int i = 1; i < 5; i++)
        {
            await AddNewBlockV6(chain.EngineRpcModule, chain, 1);
        }

        ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV2Result?>> response = await chain.EngineRpcModule.engine_getPayloadBodiesByRangeV2(1, 6);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(response.Data.Count, Is.EqualTo(4)); // cutoff at head
        }

        Assert.That(await StreamedAccessLists(response), Has.Exactly(4).Matches<string>(IsStoredAccessList));
    }

    [Test]
    public async Task GetPayloadBodiesV2_returns_null_access_list_for_blocks_before_Amsterdam([Values] bool byHash)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Prague.Instance);
        IReadOnlyList<ExecutionPayload> payloads = await ProduceBranchV4(chain.EngineRpcModule, chain, 2, CreateParentBlockRequestOnHead(chain.BlockTree), true);

        ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV2Result?>> response = byHash
            ? await chain.EngineRpcModule.engine_getPayloadBodiesByHashV2(payloads.Select(static p => p.BlockHash).ToArray())
            : await chain.EngineRpcModule.engine_getPayloadBodiesByRangeV2(1, 2);

        Assert.That(await StreamedAccessLists(response), Is.EqualTo(new[] { "null", "null" }));
    }

    /// <summary>Returns the JSON text of each body's <c>blockAccessList</c>, <c>"missing"</c> for no key, <c>"no body"</c> for a null body.</summary>
    private static async Task<string[]> StreamedAccessLists(ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV2Result?>> response) =>
        JsonNode.Parse(await AssertStreamedJsonMatchesSerializer((PayloadBodiesV2DirectResponse)response.Data))!.AsArray()
            .Select(static b => b is null ? "no body"
                : b.AsObject().TryGetPropertyValue("blockAccessList", out JsonNode? bal) ? bal?.ToJsonString() ?? "null"
                : "missing")
            .ToArray();

    private static bool IsStoredAccessList(string? json) => json is not (null or "\"0x\"") && json.StartsWith("\"0x", StringComparison.Ordinal);

    [Test]
    public async Task GetBlobsV4_should_return_requested_cells_and_positional_nulls()
    {
        const int numberOfBlobs = 3;
        using MergeTestBlockchain chain = await CreateBlockchain(
            releaseSpec: Amsterdam.Instance,
            mergeConfig: new MergeConfig()
            {
                NewPayloadBlockProcessingTimeout = (int)TimeSpan.FromDays(1).TotalMilliseconds
            },
            configurer: ConfigureBlobPoolAvailable);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(numberOfBlobs, spec: Amsterdam.Instance)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithMaxFeePerBlobGas(1000.Wei)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

        AcceptTxResult txResult = chain.TxPool.SubmitTx(blobTx, TxHandlingOptions.None);
        Assert.That(txResult, Is.EqualTo(AcceptTxResult.Accepted));

        BlobCellMask requestedMask = BlobCellMask.FromIndices([0, 5, 127]);
        byte[][] request =
        [
            blobTx.BlobVersionedHashes![0]!,
            Bytes.FromHexString("0x0100000000000000000000000000000000000000000000000000000000000001"),
            blobTx.BlobVersionedHashes![1]!,
        ];
        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await rpcModule.engine_getBlobsV4(request, ToBitArray(requestedMask));

        ShardBlobNetworkWrapper wrapper = (ShardBlobNetworkWrapper)blobTx.NetworkWrapper!;
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, requestedMask, out byte[][] expectedCells), Is.True);

        BlobCellsAndProofs?[] blobsAndProofs = result.Data!.ToArray();
        int cellsPerBlob = requestedMask.Count;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(blobsAndProofs.Length, Is.EqualTo(request.Length));
            Assert.That(blobsAndProofs[1], Is.Null);
            AssertBlobCellsAndProofs(blobsAndProofs[0]!, requestedMask, expectedCells, 0, BlobCellsHelper.SelectProofs(wrapper, 0, requestedMask));
            AssertBlobCellsAndProofs(blobsAndProofs[2]!, requestedMask, expectedCells, cellsPerBlob, BlobCellsHelper.SelectProofs(wrapper, 1, requestedMask));
        }
    }

    [Test]
    public async Task GetBlobsV4_should_return_null_only_while_behind_head(
        [ValueSource(nameof(GetBlobsSyncStates))] (SyncingResult Snapshot, bool Serves) state)
    {
        IEthSyncingInfo syncingInfo = Substitute.For<IEthSyncingInfo>();
        syncingInfo.SyncMode.Returns(state.Snapshot.SyncMode);
        syncingInfo.GetFullInfo().Returns(state.Snapshot);
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Amsterdam.Instance, configurer: builder => builder.AddSingleton(syncingInfo));
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(1, spec: Amsterdam.Instance)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithMaxFeePerBlobGas(1000.Wei)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
        Assert.That(chain.TxPool.SubmitTx(blobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

        BlobCellMask requestedMask = BlobCellMask.FromIndices([0]);
        ShardBlobNetworkWrapper wrapper = (ShardBlobNetworkWrapper)blobTx.NetworkWrapper!;
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, requestedMask, out byte[][] expectedCells), Is.True);
        byte[][] expectedProofs = BlobCellsHelper.SelectProofs(wrapper, 0, requestedMask);

        using ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result =
            await rpcModule.engine_getBlobsV4([blobTx.BlobVersionedHashes![0]!], ToBitArray(requestedMask));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data?.Select(static entry => (entry?.BlobCells, entry?.Proofs)),
                state.Serves ? Is.EqualTo(new[] { (expectedCells, expectedProofs) }) : Is.Null, "the requested cell and proof");
        }
    }

    [Test]
    public async Task GetBlobsV4_should_return_null_entries_for_unavailable_cells()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(
            releaseSpec: Amsterdam.Instance,
            mergeConfig: new MergeConfig()
            {
                NewPayloadBlockProcessingTimeout = (int)TimeSpan.FromDays(1).TotalMilliseconds
            },
            configurer: ConfigureBlobPoolAvailable);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(1, spec: Amsterdam.Instance)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithMaxFeePerBlobGas(1000.Wei)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

        ShardBlobNetworkWrapper wrapper = (ShardBlobNetworkWrapper)blobTx.NetworkWrapper!;
        BlobCellMask availableMask = BlobCellMask.FromIndices([0]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, availableMask, out byte[][] availableCells), Is.True);

        byte[][] emptyBlobs = new byte[wrapper.Blobs.Length][];
        for (int i = 0; i < emptyBlobs.Length; i++)
        {
            emptyBlobs[i] = [];
        }

        ShardBlobNetworkWrapper sparseWrapper = wrapper with
        {
            Blobs = emptyBlobs,
            CellMask = availableMask,
            Cells = availableCells,
        };
        blobTx = blobTx with { NetworkWrapper = sparseWrapper };

        AcceptTxResult txResult = chain.TxPool.SubmitTx(blobTx, TxHandlingOptions.None);
        Assert.That(txResult, Is.EqualTo(AcceptTxResult.Accepted));

        BlobCellMask requestedMask = BlobCellMask.FromIndices([0, 5]);
        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await rpcModule.engine_getBlobsV4([blobTx.BlobVersionedHashes![0]!], ToBitArray(requestedMask));

        BlobCellsAndProofs? blobsAndProofs = result.Data!.Single();
        byte[][] expectedProofs = BlobCellsHelper.SelectProofs(sparseWrapper, 0, requestedMask);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(blobsAndProofs, Is.Not.Null);
            byte[]?[] blobCells = blobsAndProofs!.BlobCells!;
            byte[]?[] proofs = blobsAndProofs.Proofs!;
            Assert.That(blobCells, Has.Length.EqualTo(requestedMask.Count));
            Assert.That(proofs, Has.Length.EqualTo(requestedMask.Count));
            Assert.That(blobCells[0], Is.EqualTo(availableCells[0]));
            Assert.That(proofs[0]!.AsSpan(0, expectedProofs[0].Length), Is.SequenceEqualTo(expectedProofs[0]));
            Assert.That(blobCells[1], Is.Null);
            Assert.That(proofs[1], Is.Null);
        }
    }

    [Test]
    public async Task GetBlobsV4_should_return_cells_of_a_transaction_included_in_the_head()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(
            releaseSpec: Amsterdam.Instance,
            mergeConfig: new MergeConfig()
            {
                NewPayloadBlockProcessingTimeout = (int)TimeSpan.FromDays(1).TotalMilliseconds
            },
            configurer: ConfigureBlobPoolAvailable);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(2, spec: Amsterdam.Instance)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithMaxFeePerBlobGas(1000.Wei)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
        Assert.That(chain.TxPool.SubmitTx(blobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        byte[][] blobVersionedHashes = blobTx.BlobVersionedHashes!.Select(static h => h!).ToArray();

        BlockHeader parent = chain.BlockTree.Head!.Header;
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = parent.Timestamp + 1,
            PrevRandao = TestItem.KeccakH,
            SuggestedFeeRecipient = TestItem.AddressF,
            Withdrawals = [],
            ParentBeaconBlockRoot = TestItem.KeccakE,
            SlotNumber = parent.SlotNumber + 1,
            TargetGasLimit = parent.GasLimit
        };
        Task blockImprovementWait = chain.WaitForImprovedBlock(parent.Hash!, 1);
        string payloadId = (await rpcModule.engine_forkchoiceUpdatedV4(new ForkchoiceStateV1(parent.Hash!, parent.Hash!, parent.Hash!), payloadAttributes)).Data.PayloadId!;
        await blockImprovementWait;
        GetPayloadV6Result payload = (await rpcModule.engine_getPayloadV6(Bytes.FromHexString(payloadId))).Data!;
        Hash256 blockHash = payload.ExecutionPayload.BlockHash;

        ResultWrapper<PayloadStatusV1> newPayloadResult = await rpcModule.engine_newPayloadV5(
            payload.ExecutionPayload, blobVersionedHashes.Select(static h => new Hash256(h)).ToArray(), TestItem.KeccakE, payload.ExecutionRequests);
        Assert.That(newPayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        Task txPoolHeadWait = chain.WaitForTxPoolHead(blockHash);
        // Not finalized: the blobs of finalized blocks are no longer served.
        await rpcModule.engine_forkchoiceUpdatedV4(new ForkchoiceStateV1(blockHash, Keccak.Zero, Keccak.Zero), null);
        await txPoolHeadWait;
        Assert.That(chain.TxPool.GetPendingBlobTransactionsCount(), Is.Zero, "precondition: the transaction left the blob pool");

        BlobCellMask requestedMask = BlobCellMask.FromIndices([0, 5, 127]);
        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await rpcModule.engine_getBlobsV4(blobVersionedHashes, ToBitArray(requestedMask));

        ShardBlobNetworkWrapper wrapper = (ShardBlobNetworkWrapper)blobTx.NetworkWrapper!;
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, requestedMask, out byte[][] expectedCells), Is.True);
#pragma warning restore NUnit2045
        Assert.That(result.Result, Is.EqualTo(Result.Success));
        BlobCellsAndProofs?[] blobsAndProofs = result.Data!.ToArray();
        Assert.That(blobsAndProofs, Has.Length.EqualTo(2).And.None.Null);
        using (Assert.EnterMultipleScope())
        {
            AssertBlobCellsAndProofs(blobsAndProofs[0]!, requestedMask, expectedCells, 0, BlobCellsHelper.SelectProofs(wrapper, 0, requestedMask));
            AssertBlobCellsAndProofs(blobsAndProofs[1]!, requestedMask, expectedCells, requestedMask.Count, BlobCellsHelper.SelectProofs(wrapper, 1, requestedMask));
        }
    }

    [Test]
    public async Task GetBlobsV4_should_reject_invalid_cell_indices_bitarray()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Amsterdam.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await rpcModule.engine_getBlobsV4([], new BitArray(0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
        }
    }

    [Test]
    public async Task GetBlobsV4_should_reject_null_blob_versioned_hashes()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Amsterdam.Instance);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        ResultWrapper<IReadOnlyList<BlobCellsAndProofs?>?> result = await rpcModule.engine_getBlobsV4(null!, ToBitArray(BlobCellMask.FromIndices([0])));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
        }
    }

    [Test]
    public void GetBlobsV4_should_use_bounded_rpc_parameter_converters()
    {
        MethodInfo method = typeof(IEngineRpcModule).GetMethod(nameof(IEngineRpcModule.engine_getBlobsV4))!;
        RpcModuleProvider.ResolvedMethodInfo resolvedMethod = new(ModuleType.Engine, method, true, RpcEndpoint.Http);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolvedMethod.ExpectedParameters[0].TypeInfo?.Converter, Is.TypeOf<BlobVersionedHashesV4Converter>());
            Assert.That(resolvedMethod.ExpectedParameters[0].ReparseString, Is.True);
            Assert.That(resolvedMethod.ExpectedParameters[1].TypeInfo?.Converter, Is.TypeOf<BlobCellBitArrayConverter>());
            Assert.That(resolvedMethod.ExpectedParameters[1].ReparseString, Is.False);
        }
    }

    [Test]
    public async Task GetBlobsV4_should_accept_hex_cell_indices_bitarray_over_json_rpc()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Amsterdam.Instance, configurer: ConfigureBlobPoolAvailable);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        string response = await RpcTest.TestSerializedRequest(
            rpcModule,
            "engine_getBlobsV4",
            "[]",
            "0x00000000000000500000000010000400");

        JsonNode? responseJson = JsonNode.Parse(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(responseJson?["error"], Is.Null);
            Assert.That(responseJson?["result"], Is.Not.Null);
        }
    }

    [Test]
    public async Task GetBlobsV4_should_reject_oversized_parameters_over_json_rpc()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Amsterdam.Instance, configurer: ConfigureBlobPoolAvailable);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        string hash = $"0x{new string('0', Hash256.Size * 2)}";
        string tooManyHashes = JsonSerializer.Serialize(Enumerable.Repeat(hash, GetBlobsV4Limits.MaxBlobVersionedHashes + 1));

        string tooManyHashesResponse = await RpcTest.TestSerializedRequest(
            rpcModule,
            nameof(IEngineRpcModule.engine_getBlobsV4),
            tooManyHashes,
            "0x00000000000000500000000010000400");
        string oversizedMaskResponse = await RpcTest.TestSerializedRequest(
            rpcModule,
            nameof(IEngineRpcModule.engine_getBlobsV4),
            "[]",
            $"0x{new string('0', 2_048)}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonNode.Parse(tooManyHashesResponse)?["error"]?["code"]?.GetValue<int>(), Is.EqualTo(MergeErrorCodes.TooLargeRequest));
            Assert.That(JsonNode.Parse(oversizedMaskResponse)?["error"]?["code"]?.GetValue<int>(), Is.EqualTo(ErrorCodes.InvalidParams));
        }
    }

    [Test]
    public async Task GetBlobsV4_should_serialize_blob_cells_with_spec_name_over_json_rpc()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: Amsterdam.Instance, configurer: ConfigureBlobPoolAvailable);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;

        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(1, spec: Amsterdam.Instance)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithMaxFeePerBlobGas(1000.Wei)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

        AcceptTxResult txResult = chain.TxPool.SubmitTx(blobTx, TxHandlingOptions.None);
        Assert.That(txResult, Is.EqualTo(AcceptTxResult.Accepted));

        string response = await RpcTest.TestSerializedRequest(
            rpcModule,
            "engine_getBlobsV4",
            chain.JsonSerializer.Serialize(new[] { blobTx.BlobVersionedHashes![0]!.ToHexString(true) }),
            "0x01000000000000000000000000000000");
        string serializedEntry = chain.JsonSerializer.Serialize(new BlobCellsAndProofs
        {
            Available = true,
            BlobCells = [new byte[] { 1 }],
            Proofs = []
        });

        JsonNode? responseJson = JsonNode.Parse(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(responseJson?["error"], Is.Null);
            Assert.That(responseJson?["result"]?[0]?["blob_cells"], Is.Not.Null);
            Assert.That(responseJson?["result"]?[0]?["blob_cells"]?.AsArray(), Has.Count.EqualTo(1));
            Assert.That(responseJson?["result"]?[0]?["proofs"]?.AsArray(), Has.Count.EqualTo(1));
            Assert.That(responseJson?["result"]?[0]?["available"], Is.Null);
            Assert.That(response, Does.Not.Contain("\"blobCells\""));
            Assert.That(serializedEntry, Does.Contain("\"blob_cells\""));
            Assert.That(serializedEntry, Does.Not.Contain("\"blobCells\""));
            Assert.That(serializedEntry, Does.Not.Contain("\"available\""));
        }
    }

    [Test]
    public void BlobsV4DirectResponse_should_not_return_pooled_buffers_twice()
    {
        BlobCellsAndProofs?[] entries = ArrayPool<BlobCellsAndProofs?>.Shared.Rent(1);
        entries[0] = new BlobCellsAndProofs
        {
            Available = true,
            BlobCells = [new byte[CkzgLib.Ckzg.BytesPerCell]],
            Proofs = [new byte[CkzgLib.Ckzg.BytesPerProof]]
        };
        BlobsV4DirectResponse response = new(entries, 1);

        response.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Dispose, Throws.Nothing);
            Assert.That(() => response[0], Throws.TypeOf<ObjectDisposedException>());
        }
    }

    private static void ConfigureBlobPoolAvailable(ContainerBuilder builder)
    {
        IEthSyncingInfo syncingInfo = Substitute.For<IEthSyncingInfo>();
        syncingInfo.GetFullInfo().Returns(SyncingResult.NotSyncing);
        builder.AddSingleton(syncingInfo);
    }

    private static BitArray ToBitArray(BlobCellMask mask)
    {
        BitArray result = new(BlobCellMask.CellCount);
        foreach (int index in mask.EnumerateSetBits())
        {
            result.Set(index, true);
        }

        return result;
    }

    private static void AssertBlobCellsAndProofs(
        BlobCellsAndProofs actual,
        BlobCellMask requestedMask,
        byte[][] expectedCells,
        int expectedCellsOffset,
        byte[][] expectedProofs)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.BlobCells, Has.Length.EqualTo(requestedMask.Count));
            Assert.That(actual.Proofs, Has.Length.EqualTo(requestedMask.Count));
        }

        int expectedIndex = 0;
        foreach (int _ in requestedMask.EnumerateSetBits())
        {
            Assert.That(actual.BlobCells![expectedIndex], Is.EqualTo(expectedCells[expectedCellsOffset + expectedIndex]));
            Assert.That(actual.Proofs![expectedIndex]!.AsSpan(0, expectedProofs[expectedIndex].Length), Is.SequenceEqualTo(expectedProofs[expectedIndex]));
            expectedIndex++;
        }
    }

    // Every forkchoice version that accepts custody columns must handle them identically (execution-apis#793).
    private static IEnumerable<int> CustodyColumnFcuVersions()
    {
        yield return EngineApiVersions.Fcu.V4;
        yield return EngineApiVersions.Fcu.V5;
    }

    private static IReleaseSpec CustodyColumnFcuSpec(int version) => version switch
    {
        EngineApiVersions.Fcu.V4 => Amsterdam.Instance,
        EngineApiVersions.Fcu.V5 => Bogota.Instance,
        _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unhandled forkchoice version")
    };

    private static string CustodyColumnFcuMethodName(int version) => version switch
    {
        EngineApiVersions.Fcu.V4 => nameof(IEngineRpcModule.engine_forkchoiceUpdatedV4),
        EngineApiVersions.Fcu.V5 => nameof(IEngineRpcModule.engine_forkchoiceUpdatedV5),
        _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unhandled forkchoice version")
    };

    private static async Task<IResultWrapper> ForkchoiceUpdatedWithCustodyColumns(
        IEngineRpcModule rpcModule, int version, ForkchoiceStateV1 forkchoiceState, BitArray custodyColumns) => version switch
        {
            EngineApiVersions.Fcu.V4 => await rpcModule.engine_forkchoiceUpdatedV4(forkchoiceState, payloadAttributes: null, custodyColumns),
            EngineApiVersions.Fcu.V5 => await rpcModule.engine_forkchoiceUpdatedV5(forkchoiceState, payloadAttributes: null, custodyColumns),
            _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unhandled forkchoice version")
        };

    [TestCaseSource(nameof(CustodyColumnFcuVersions))]
    public async Task ForkchoiceUpdated_should_update_blob_custody_tracker(int version)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: CustodyColumnFcuSpec(version));
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        IBlobCustodyTracker blobCustodyTracker = chain.Container.Resolve<IBlobCustodyTracker>();

        BlobCellMask custodyMask = BlobCellMask.FromIndices([1, 4, 9]);
        ForkchoiceStateV1 forkchoiceState = new(chain.BlockTree.HeadHash!, chain.BlockTree.HeadHash!, chain.BlockTree.HeadHash!);
        IResultWrapper result = await ForkchoiceUpdatedWithCustodyColumns(rpcModule, version, forkchoiceState, ToBitArray(custodyMask));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(blobCustodyTracker.CurrentMask, Is.EqualTo(custodyMask));
        }
    }

    [TestCaseSource(nameof(CustodyColumnFcuVersions))]
    public async Task ForkchoiceUpdated_should_update_blob_custody_tracker_even_when_forkchoice_fails(int version)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: CustodyColumnFcuSpec(version));
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        IBlobCustodyTracker blobCustodyTracker = chain.Container.Resolve<IBlobCustodyTracker>();

        BlobCellMask custodyMask = BlobCellMask.FromIndices([2, 7]);
        ForkchoiceStateV1 forkchoiceState = new(chain.BlockTree.HeadHash!, TestItem.KeccakF, chain.BlockTree.HeadHash!);
        IResultWrapper result = await ForkchoiceUpdatedWithCustodyColumns(rpcModule, version, forkchoiceState, ToBitArray(custodyMask));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidForkchoiceState));
            Assert.That(blobCustodyTracker.CurrentMask, Is.EqualTo(custodyMask));
        }
    }

    [TestCaseSource(nameof(CustodyColumnFcuVersions))]
    public async Task ForkchoiceUpdated_should_reject_invalid_custody_columns_bitarray(int version)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: CustodyColumnFcuSpec(version));
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        IBlobCustodyTracker blobCustodyTracker = chain.Container.Resolve<IBlobCustodyTracker>();

        ForkchoiceStateV1 forkchoiceState = new(chain.BlockTree.HeadHash!, chain.BlockTree.HeadHash!, chain.BlockTree.HeadHash!);
        IResultWrapper result = await ForkchoiceUpdatedWithCustodyColumns(rpcModule, version, forkchoiceState, new BitArray(0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(blobCustodyTracker.CurrentMask, Is.EqualTo(BlobCellMask.Empty));
        }
    }

    [TestCaseSource(nameof(CustodyColumnFcuVersions))]
    public async Task ForkchoiceUpdated_should_accept_hex_custody_columns_bitarray_over_json_rpc(int version)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: CustodyColumnFcuSpec(version));
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        IBlobCustodyTracker blobCustodyTracker = chain.Container.Resolve<IBlobCustodyTracker>();

        var forkchoiceState = new
        {
            headBlockHash = chain.BlockTree.HeadHash!.ToString(true),
            safeBlockHash = chain.BlockTree.HeadHash.ToString(true),
            finalizedBlockHash = chain.BlockTree.HeadHash.ToString(true)
        };

        string response = await RpcTest.TestSerializedRequest(
            rpcModule,
            CustodyColumnFcuMethodName(version),
            chain.JsonSerializer.Serialize(forkchoiceState),
            null,
            "0x00000000000000500000000010000400");

        JsonNode? responseJson = JsonNode.Parse(response);
        BlobCellMask expectedCustodyMask = BlobCellMask.FromIndices([60, 62, 100, 114]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(responseJson?["error"], Is.Null);
            Assert.That(responseJson?["result"], Is.Not.Null);
            Assert.That(blobCustodyTracker.CurrentMask, Is.EqualTo(expectedCustodyMask));
        }
    }

    // The prefix-less case only rejects if the version declares the strict BlobCellBitArrayConverter:
    // the lenient fallback converter decodes it into a well-formed 128-bit mask, which then passes the
    // length check behind it. So this is what holds the two versions' parameter binding together.
    private static IEnumerable<TestCaseData> MalformedCustodyColumnsOverJsonRpc()
    {
        foreach (int version in CustodyColumnFcuVersions())
        {
            yield return new TestCaseData(version, "0x");
            yield return new TestCaseData(version, "00000000000000500000000010000400");
        }
    }

    [TestCaseSource(nameof(MalformedCustodyColumnsOverJsonRpc))]
    public async Task ForkchoiceUpdated_should_reject_invalid_hex_custody_columns_over_json_rpc(int version, string custodyColumns)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: CustodyColumnFcuSpec(version));
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        IBlobCustodyTracker blobCustodyTracker = chain.Container.Resolve<IBlobCustodyTracker>();
        var forkchoiceState = new
        {
            headBlockHash = chain.BlockTree.HeadHash!.ToString(true),
            safeBlockHash = chain.BlockTree.HeadHash.ToString(true),
            finalizedBlockHash = chain.BlockTree.HeadHash.ToString(true)
        };

        string response = await RpcTest.TestSerializedRequest(
            rpcModule,
            CustodyColumnFcuMethodName(version),
            chain.JsonSerializer.Serialize(forkchoiceState),
            null,
            custodyColumns);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonNode.Parse(response)?["error"]?["code"]?.GetValue<int>(), Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(blobCustodyTracker.CurrentMask, Is.EqualTo(BlobCellMask.Empty));
        }
    }

    [Test]
    public async Task PayloadBodiesV2DirectResponse_WriteToAsync_produces_valid_json()
    {
        Transaction transaction = Build.A.Transaction.SignedAndResolved().TestObject;
        Withdrawal[] withdrawals = CreateDirectResponseWithdrawals();

        PayloadBodiesV2DirectResponse.PayloadBody?[] items =
        [
            new PayloadBodiesV2DirectResponse.PayloadBody(
                [transaction],
                withdrawals,
                new byte[] { 0x01, 0x02, 0x03 }),
            null,
            new PayloadBodiesV2DirectResponse.PayloadBody([], null, null)
        ];

        using PayloadBodiesV2DirectResponse response = new(items);

        string streamedJson = await AssertStreamedJsonMatchesSerializer(response);

        // V2 bodies must always carry the key, with a literal null when the block has no access list.
        Assert.That(streamedJson, Does.Contain("\"blockAccessList\":\"0x010203\""));
        Assert.That(streamedJson, Does.Contain("\"blockAccessList\":null"));
    }

    [Test]
    public virtual async Task Can_build_and_process_multiple_blocks_V6()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);

        for (int i = 1; i < 5; i++)
        {
            await AddNewBlockV6(chain.EngineRpcModule, chain, 1);
        }

        Assert.That(chain.BlockTree.Head!.Number, Is.EqualTo(4));
    }

    protected async Task<ExecutionPayloadV4> AddNewBlockV6(IEngineRpcModule rpcModule, MergeTestBlockchain chain, int transactionCount = 0)
    {
        Transaction[] txs = BuildTransactions(chain, chain.BlockTree.Head!.Hash!, TestItem.PrivateKeyA, TestItem.AddressB, (uint)transactionCount, 0, out _, out _, 0);
        chain.AddTransactions(txs);

        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = chain.BlockTree.Head!.Timestamp + 1,
            PrevRandao = TestItem.KeccakH,
            SuggestedFeeRecipient = TestItem.AddressF,
            Withdrawals = [],
            ParentBeaconBlockRoot = TestItem.KeccakE,
            SlotNumber = chain.BlockTree.Head!.SlotNumber + 1,
            TargetGasLimit = chain.BlockTree.Head!.GasLimit
        };
        Hash256 currentHeadHash = chain.BlockTree.HeadHash!;
        ForkchoiceStateV1 forkchoiceState = new(currentHeadHash, currentHeadHash, currentHeadHash);

        Task blockImprovementWait = chain.WaitForImprovedBlock(currentHeadHash, txs.Length);

        string payloadId = (await rpcModule.engine_forkchoiceUpdatedV4(forkchoiceState, payloadAttributes)).Data.PayloadId!;

        await blockImprovementWait;

        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpcModule.engine_getPayloadV6(Bytes.FromHexString(payloadId));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloadResult.Result, Is.EqualTo(Result.Success));
            Assert.That(payloadResult.Data, Is.Not.Null);
        }

        GetPayloadV6Result payload = payloadResult.Data;
        await rpcModule.engine_newPayloadV5(payload.ExecutionPayload, Array.ConvertAll(payload.BlobsBundle.Blobs, static h => new Hash256(h)), TestItem.KeccakE, []);

        ForkchoiceStateV1 newForkchoiceState = new(payload.ExecutionPayload.BlockHash!, payload.ExecutionPayload.BlockHash!, payload.ExecutionPayload.BlockHash!);

        // Without this, the next call's transactions are still unselectable when the one improvement
        // scheduled for their pool bump runs.
        Task txPoolHeadWait = chain.WaitForTxPoolHead(payload.ExecutionPayload.BlockHash!);
        ResultWrapper<ForkchoiceUpdatedV1Result> newFcuResult = await rpcModule.engine_forkchoiceUpdatedV4(newForkchoiceState, null);
        Assert.That(newFcuResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid),
            "the canonicalizing forkchoiceUpdated must succeed, otherwise the tx pool head wait would time out");
        await txPoolHeadWait;

        return payload.ExecutionPayload;
    }

    [Test]
    public virtual async Task ForkchoiceUpdatedV4_with_non_increasing_slot_number_still_returns_payload_id()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        BlockHeader head = chain.BlockTree.Head!.Header;
        // EIP-7843 imposes no ordering on the slot number at the EL, so a payload
        // that reuses the head slot (rebuilds, devnets, fixtures) must still build.
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = head.Timestamp + 1,
            PrevRandao = TestItem.KeccakH,
            SuggestedFeeRecipient = TestItem.AddressF,
            Withdrawals = [],
            ParentBeaconBlockRoot = TestItem.KeccakE,
            SlotNumber = head.SlotNumber,
            TargetGasLimit = head.GasLimit
        };
        ForkchoiceStateV1 forkchoiceState = new(head.Hash!, head.Hash!, head.Hash!);

        ResultWrapper<ForkchoiceUpdatedV1Result> result =
            await chain.EngineRpcModule.engine_forkchoiceUpdatedV4(forkchoiceState, payloadAttributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(result.Data.PayloadId, Is.Not.Null);
        }
    }

    /// <summary>
    /// Tests BAL validation with a manually constructed block via RPC serialization (no EIP-8037).
    /// </summary>
    protected async Task NewPayloadV5_via_manual_block(
        string? blockHash = null,
        string? receiptsRoot = null,
        string? stateRoot = null,
        string? expectedError = null,
        BalErrorKind errorKind = BalErrorKind.None,
        string? customWithdrawalContractAddress = null)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.NoEip8037Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        const long gasUsedTx1 = 15000;
        const long gasUsed = 103340;
        const long gasUsedBeforeFinal = 57100;
        const ulong gasPrice = 2;
        const long gasLimit = 100000;
        const ulong timestamp = 1000000;
        Hash256 parentHash = new(chain.BlockTree.HeadHash);

        (Transaction tx, Transaction tx2, Transaction tx3, Withdrawal withdrawal) = BuildTestTransactionsAndWithdrawal(gasPrice, gasLimit);

        Address newContractAddress = ContractAddress.From(TestItem.AddressA, 1);
        Address newContractAddress2 = ContractAddress.From(TestItem.AddressA, 2);

        UInt256 accountBalance = chain.StateReader.GetBalance(chain.BlockTree.Head!.Header, TestItem.AddressA);
        UInt256 addressABalance = accountBalance - gasPrice * gasUsedTx1;
        UInt256 addressABalance2 = accountBalance - gasPrice * gasUsedBeforeFinal;
        UInt256 addressABalance3 = accountBalance - gasPrice * gasUsed;

        Block block = new(
            new(
                parentHash,
                Keccak.OfAnEmptySequenceRlp,
                TestItem.AddressE,
                UInt256.Zero,
                1,
                chain.BlockTree.Head!.GasLimit,
                timestamp,
                []
            )
            {
                BlobGasUsed = 0,
                ExcessBlobGas = 0,
                BaseFeePerGas = 0,
                Bloom = Bloom.Empty,
                GasUsed = gasUsed,
                Hash = new(blockHash!),
                MixHash = Keccak.Zero,
                ParentBeaconBlockRoot = Keccak.Zero,
                ReceiptsRoot = new(receiptsRoot!),
                StateRoot = new(stateRoot!),
                SlotNumber = 1
            },
            [tx, tx2, tx3],
            [],
            [withdrawal],
            CreateBlockAccessList());

        string response = await RpcTest.TestSerializedRequest(rpc, "engine_newPayloadV5",
            chain.JsonSerializer.Serialize(ExecutionPayloadV4.Create(block)), "[]", Keccak.Zero.ToString(true), "[]");
        JsonRpcSuccessResponse successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response)!;

        if (expectedError is null)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(successResponse, Is.Not.Null);
                Assert.That(response, Is.EqualTo(chain.JsonSerializer.Serialize(new JsonRpcSuccessResponse
                {
                    Id = successResponse.Id,
                    Result = new PayloadStatusV1
                    {
                        LatestValidHash = block.Hash,
                        Status = PayloadStatus.Valid,
                        ValidationError = null
                    }
                })));
            }
        }
        else
        {
            using JsonDocument responseJson = JsonDocument.Parse(response);
            JsonElement result = responseJson.RootElement.GetProperty("result");
            string? validationError = result.GetProperty("validationError").GetString();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(successResponse, Is.Not.Null);
                Assert.That(result.GetProperty("latestValidHash").GetString(), Is.EqualTo(Keccak.Zero.ToString(true)));
                Assert.That(result.GetProperty("status").GetString(), Is.EqualTo(PayloadStatus.Invalid));
                AssertInvalidBalError(validationError, expectedError);
            }
        }

        ReadOnlyBlockAccessList CreateBlockAccessList()
        {
            AccountChangesBuilder newContractAccount = Build.An.AccountChanges
                .WithAddress(newContractAddress)
                .WithNonceChanges([new(2, 1)])
                .WithCodeChanges([new(2, Eip2935TestConstants.Code)]);

            if (errorKind is BalErrorKind.IncorrectChange)
            {
                newContractAccount = newContractAccount.WithBalanceChanges([new(3, 1.GWei)]); // incorrect change
            }

            if (errorKind is BalErrorKind.SurplusReads)
            {
                for (ulong i = 0; i < 100; i++)
                {
                    newContractAccount = newContractAccount.WithStorageReads(new UInt256(i));
                }
            }

            BlockAccessListBuilder expectedBalBuilder = Build.A.BlockAccessList
                .WithAccountChanges(
                    Build.An.AccountChanges
                        .WithAddress(TestItem.AddressA)
                        .WithBalanceChanges([new(1, addressABalance), new(2, addressABalance2), new(3, addressABalance3)])
                        .WithNonceChanges([new(1, 1), new(2, 2), new(3, 3)])
                        .TestObject,
                    new(TestItem.AddressB),
                    Build.An.AccountChanges
                        .WithAddress(TestItem.AddressE)
                        .WithBalanceChanges([new(1, new UInt256(gasUsedTx1 * gasPrice)), new(2, new UInt256(gasUsedBeforeFinal * gasPrice)), new(3, new UInt256(gasUsed * gasPrice))])
                        .TestObject,
                    Build.An.AccountChanges
                        .WithAddress(newContractAddress2)
                        .WithStorageReads(1)
                        .TestObject)
                .WithPrecompileChanges(parentHash, timestamp);

            if (errorKind is not BalErrorKind.MissingChange)
            {
                expectedBalBuilder.WithAccountChanges(newContractAccount.TestObject);
            }

            if (errorKind is BalErrorKind.SurplusChange)
            {
                expectedBalBuilder.WithAccountChanges(
                    Build.An.AccountChanges
                        .WithAddress(TestItem.AddressF)
                        .WithNonceChanges([new(2, 5)])
                        .TestObject);
            }

            if (customWithdrawalContractAddress is not null)
            {
                expectedBalBuilder.WithAccountChanges([new(new Address(customWithdrawalContractAddress)), new(Address.SystemUser)]);
            }
            else
            {
                expectedBalBuilder.WithAccountChanges(Build.An.AccountChanges
                    .WithAddress(TestItem.AddressD)
                    .WithBalanceChanges([new(4, 1.GWei)])
                    .TestObject);
            }

            return expectedBalBuilder.TestObject;
        }
    }

    /// <summary>
    /// Tests BAL validation with an engine-built block (via forkchoiceUpdated + getPayload),
    /// asserting via either typed API or serialized RPC.
    /// </summary>
    private async Task NewPayloadV5_via_engine_built(
        string? expectedBlockHash = null,
        string? expectedReceiptsRoot = null,
        string? expectedStateRoot = null,
        bool eip8037Enabled = true,
        string? expectedError = null,
        BalErrorKind errorKind = BalErrorKind.None,
        bool useSerializedRpc = false)
    {
        IReleaseSpec spec = eip8037Enabled ? Amsterdam.Instance : Amsterdam.NoEip8037Instance;
        (MergeTestBlockchain chain, ExecutionPayloadV4 payload) = await BuildTestBlockViaEngine(spec, expectedBlockHash, expectedReceiptsRoot, expectedStateRoot, errorKind);
        using (chain)
        {
            IEngineRpcModule rpc = chain.EngineRpcModule;
            if (useSerializedRpc)
            {
                string response = await RpcTest.TestSerializedRequest(rpc, "engine_newPayloadV5",
                    chain.JsonSerializer.Serialize(payload), "[]", Keccak.Zero.ToString(true), "[]");
                JsonRpcSuccessResponse successResponse = chain.JsonSerializer.Deserialize<JsonRpcSuccessResponse>(response)!;
                Assert.That(successResponse, Is.Not.Null);

                if (expectedError is null)
                {
                    Assert.That(response, Is.EqualTo(chain.JsonSerializer.Serialize(new JsonRpcSuccessResponse
                    {
                        Id = successResponse.Id,
                        Result = new PayloadStatusV1
                        {
                            LatestValidHash = payload.BlockHash,
                            Status = PayloadStatus.Valid,
                            ValidationError = null
                        }
                    })));
                }
                else
                {
                    Assert.That(response, Does.Contain(PayloadStatus.Invalid));
                    AssertInvalidBalError(response, expectedError);
                }
            }
            else
            {
                ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV5(payload, [], Keccak.Zero, []);
                Assert.That(result.Data, Is.Not.Null, $"engine_newPayloadV5 returned error instead of payload status: {result.Result} (code {result.ErrorCode})");
                if (expectedError is null)
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
                        Assert.That(result.Data.LatestValidHash, Is.EqualTo(payload.BlockHash));
                    }
                }
                else
                {
                    Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
                    AssertInvalidBalError(result.Data.ValidationError, expectedError);
                }
            }
        }
    }

    private static (Transaction tx, Transaction tx2, Transaction tx3, Withdrawal withdrawal) BuildTestTransactionsAndWithdrawal(ulong gasPrice, ulong gasLimit)
    {
        Transaction tx = Build.A.Transaction
            .WithTo(TestItem.AddressB)
            .WithSenderAddress(TestItem.AddressA)
            .WithValue(0)
            .WithGasPrice(gasPrice)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        Transaction tx2 = Build.A.Transaction
            .WithTo(null)
            .WithSenderAddress(TestItem.AddressA)
            .WithValue(0)
            .WithNonce(1)
            .WithGasPrice(gasPrice)
            .WithGasLimit(gasLimit)
            .WithCode(Eip2935TestConstants.InitCode)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        // Store followed by revert should undo storage change
        byte[] code = Prepare.EvmCode
            .PushData(1)
            .PushData(1)
            .SSTORE()
            .Op(Instruction.PUSH0)
            .Op(Instruction.PUSH0)
            .REVERT()
            .Done;
        Transaction tx3 = Build.A.Transaction
            .WithTo(null)
            .WithSenderAddress(TestItem.AddressA)
            .WithValue(0)
            .WithNonce(2)
            .WithGasPrice(gasPrice)
            .WithGasLimit(gasLimit)
            .WithCode(code)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        Withdrawal withdrawal = new()
        {
            Index = 0,
            ValidatorIndex = 0,
            Address = TestItem.AddressD,
            AmountInGwei = 1
        };

        return (tx, tx2, tx3, withdrawal);
    }

    /// <summary>
    /// Builds a test block via engine pipeline (fcu + getPayload), optionally modifying the BAL for error testing.
    /// Caller must dispose the returned chain.
    /// </summary>
    private async Task<(MergeTestBlockchain chain, ExecutionPayloadV4 payload)> BuildTestBlockViaEngine(
        IReleaseSpec spec,
        string? expectedBlockHash = null,
        string? expectedReceiptsRoot = null,
        string? expectedStateRoot = null,
        BalErrorKind errorKind = BalErrorKind.None)
    {
        MergeTestBlockchain chain = await CreateBlockchain(spec);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        const ulong gasPrice = 2;
        const long gasLimit = 100000;
        const ulong timestamp = 1000000;
        const ulong slotNumber = 1;

        (Transaction tx, Transaction tx2, Transaction tx3, Withdrawal withdrawal) = BuildTestTransactionsAndWithdrawal(gasPrice, gasLimit);

#pragma warning disable NUnit2045 // These assertions independently observe results; no success prerequisite or shared-state mutation sequence.
        Assert.That(chain.TxPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
        Assert.That(chain.TxPool.SubmitTx(tx2, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        Assert.That(chain.TxPool.SubmitTx(tx3, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

        Hash256 parentHash = chain.BlockTree.HeadHash!;
        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = timestamp,
            PrevRandao = Keccak.Zero,
            SuggestedFeeRecipient = TestItem.AddressE,
            ParentBeaconBlockRoot = Keccak.Zero,
            Withdrawals = [withdrawal],
            SlotNumber = slotNumber,
            TargetGasLimit = chain.BlockTree.Head!.GasLimit
        };

        ForkchoiceStateV1 fcuState = new(parentHash, parentHash, parentHash);
        // All three transactions have sequential nonces and must land for the expected hashes below to be meaningful.
        Task blockImprovementWait = chain.WaitForImprovedBlock(parentHash, minTransactions: 3);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcuResponse = await rpc.engine_forkchoiceUpdatedV4(fcuState, payloadAttributes);
        Assert.That(fcuResponse.Result.ResultType, Is.EqualTo(ResultType.Success));
        await blockImprovementWait;

        byte[] payloadId = Bytes.FromHexString(fcuResponse.Data.PayloadId!);
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(payloadId);
        Assert.That(payloadResult.Data, Is.Not.Null);
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;

        if (expectedBlockHash is not null)
            Assert.That(payload.BlockHash.ToString(), Is.EqualTo(expectedBlockHash), "Engine-built block hash mismatch");
        if (expectedReceiptsRoot is not null)
            Assert.That(payload.ReceiptsRoot.ToString(), Is.EqualTo(expectedReceiptsRoot), "Engine-built receipts root mismatch");
        if (expectedStateRoot is not null)
            Assert.That(payload.StateRoot.ToString(), Is.EqualTo(expectedStateRoot), "Engine-built state root mismatch");

        if (errorKind is BalErrorKind.None)
            return (chain, payload);

        // Apply BAL modifications for error testing
        payload.ExecutionRequests = payloadResult.Data!.ExecutionRequests;
        Result<Block> blockResult = payload.TryGetBlock();
        Block block = blockResult.Data!;
        ReadOnlyBlockAccessList validBal = block.BlockAccessList!;

        SortedDictionary<Address, ReadOnlyAccountChanges> modifiedAccounts = [];
        Address senderAddress = TestItem.AddressA;
        Address? droppedAddress = errorKind switch
        {
            BalErrorKind.MissingChange => senderAddress,
            BalErrorKind.MissingStorageReadOnlyAccount => ContractAddress.From(senderAddress, 2),
            _ => null
        };

        ReadOnlyBlockAccessList modifiedBal = CreateBlockAccessList();
        byte[] modifiedBalRlp = Rlp.Encode(modifiedBal);
        block.BlockAccessList = modifiedBal;
        block.EncodedBlockAccessList = modifiedBalRlp;
        block.Header.BlockAccessListHash = new Hash256(ValueKeccak.Compute(modifiedBalRlp).Bytes);
        block.Header.Hash = block.Header.CalculateHash();

        return (chain, ExecutionPayloadV4.Create(block));

        ReadOnlyBlockAccessList CreateBlockAccessList()
        {
            foreach (ReadOnlyAccountChanges ac in validBal.AccountChanges)
            {
                if (ac.Address != droppedAddress)
                {
                    modifiedAccounts[ac.Address] = CloneAccountChanges(ac);
                }
            }

            if (errorKind is BalErrorKind.IncorrectChange)
            {
                modifiedAccounts[senderAddress] = CloneAccountChanges(
                    validBal.GetAccountChanges(senderAddress)!,
                    bc => bc.Index == 1 ? new BalanceChange(1, bc.Value + 1) : bc);
            }

            if (errorKind is BalErrorKind.SurplusChange)
            {
                NonceChange[] fakeNonce = [new NonceChange(1, 5)];
                modifiedAccounts[TestItem.AddressF] = new ReadOnlyAccountChanges(
                    TestItem.AddressF, [], [], [], fakeNonce, []);
            }

            if (errorKind is BalErrorKind.SurplusReads)
            {
                ReadOnlyAccountChanges entry = modifiedAccounts[senderAddress];
                UInt256[] extraReads = new UInt256[100];
                for (int i = 0; i < extraReads.Length; i++)
                {
                    extraReads[i] = 1_000_000UL + (ulong)i;
                }
                modifiedAccounts[senderAddress] = CloneAccountChanges(entry, storageReadsOverride: [.. entry.StorageReads, .. extraReads]);
            }

            ReadOnlyAccountChanges[] orderedAccounts = new ReadOnlyAccountChanges[modifiedAccounts.Count];
            int itemCount = 0;
            int idx = 0;
            foreach (KeyValuePair<Address, ReadOnlyAccountChanges> kv in modifiedAccounts)
            {
                orderedAccounts[idx++] = kv.Value;
                itemCount += 1 + kv.Value.StorageChanges.Length + kv.Value.StorageReads.Length;
            }
            return new ReadOnlyBlockAccessList(orderedAccounts, itemCount);
        }
    }

    private static ReadOnlyAccountChanges CloneAccountChanges(
        ReadOnlyAccountChanges ac,
        Func<BalanceChange, BalanceChange>? balanceModifier = null,
        UInt256[]? storageReadsOverride = null)
    {
        ReadOnlySlotChanges[] storageChanges = new ReadOnlySlotChanges[ac.StorageChanges.Length];
        for (int i = 0; i < storageChanges.Length; i++)
        {
            ReadOnlySlotChanges sc = ac.StorageChanges[i];
            storageChanges[i] = new ReadOnlySlotChanges(sc.Key, [.. sc.Changes]);
        }

        UInt256[] storageReads = storageReadsOverride ?? [.. ac.StorageReads];

        BalanceChange[] balanceChanges = new BalanceChange[ac.BalanceChanges.Length];
        for (int i = 0; i < ac.BalanceChanges.Length; i++)
        {
            BalanceChange bc = ac.BalanceChanges[i];
            balanceChanges[i] = balanceModifier?.Invoke(bc) ?? bc;
        }

        NonceChange[] nonceChanges = [.. ac.NonceChanges];
        CodeChange[] codeChanges = [.. ac.CodeChanges];

        return new ReadOnlyAccountChanges(ac.Address, storageChanges, storageReads, balanceChanges, nonceChanges, codeChanges);
    }
}

// This fixture owns the process-wide execution-time metric while its tests are running.
[NonParallelizable]
[TestFixture(true)]
[TestFixture(false)]
public class NewPayloadExecutionTimeTests(bool parallel) : BaseEngineModuleTests
{
    protected bool Parallel { get; } = parallel;

    protected override MergeTestBlockchain CreateBaseBlockchain(IMergeConfig? mergeConfig = null) =>
        new(mergeConfig) { ParallelExecutionOverride = Parallel };

    [Test]
    public async Task NewPayloadV5_preserves_execution_time_on_params_rejection([Values(1, 64 * 1024)] int balLength)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        ExecutionPayloadV4 payload = await EngineModuleTests.GetPayloadV6OnHead(chain);
        payload.BlockAccessList = new byte[balLength];

        long previous = Metrics.NewPayloadExecutionTime;
        try
        {
            Metrics.NewPayloadExecutionTime = -1;
            PayloadStatusV1 status = (await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, [])).Data;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(status.Status, Is.EqualTo(PayloadStatus.Invalid));
                Assert.That(status.ValidationError, Does.StartWith("Error decoding block access list"));
                Assert.That(Metrics.NewPayloadExecutionTime, Is.EqualTo(-1));
            }
        }
        finally
        {
            Metrics.NewPayloadExecutionTime = previous;
        }
    }
}

// This fixture replaces the process-wide block access list decoder while its tests are running.
[NonParallelizable]
[TestFixture(true)]
[TestFixture(false)]
public class NewPayloadAccessListDecodeTests(bool parallel) : BaseEngineModuleTests
{
    protected override MergeTestBlockchain CreateBaseBlockchain(IMergeConfig? mergeConfig = null) =>
        new(mergeConfig) { ParallelExecutionOverride = parallel };

    [Test]
    public async Task NewPayloadV5_decodes_access_lists_from_the_parallel_cutoff_in_a_worker_group([Values(16 * 1024 - 1, 16 * 1024)] int balLength)
    {
        if (Environment.ProcessorCount == 1) Assert.Ignore("Needs a second processor.");
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        ExecutionPayloadV4 payload = await EngineModuleTests.GetPayloadV6OnHead(chain);
        payload.BlockAccessList = EncodeCodeAccessList(balLength);
        payload.BlockHash = payload.TryGetBlock().Data!.CalculateHash();
        // A new array, so the engine does not reuse the list that TryGetBlock cached for the old one.
        payload.BlockAccessList = [.. payload.BlockAccessList];
        RlpDecoderKey key = new(typeof(ReadOnlyBlockAccessList));
        IRlpDecoder<ReadOnlyBlockAccessList> original = Rlp.GetDecoder<ReadOnlyBlockAccessList>()!;
        GroupRecordingBalDecoder recording = new();
        PayloadStatusV1 status;
        try
        {
            Rlp.RegisterDecoder(key, recording);
            status = (await chain.EngineRpcModule.engine_newPayloadV5(payload, [], TestItem.KeccakE, [])).Data;
        }
        finally
        {
            Rlp.RegisterDecoder(key, original);
        }

        Assert.That(recording.FirstCallGrouped, Is.EqualTo(balLength >= 16 * 1024), status.ValidationError);
    }

    private static byte[] EncodeCodeAccessList(int length)
    {
        static byte[] Encode(int codeLength) => BlockAccessListDecoder.EncodeToBytes(new ReadOnlyBlockAccessList(
            [new ReadOnlyAccountChanges(TestItem.AddressA, [], [], [], [], [new CodeChange(1, new byte[codeLength])])], 1));
        int probe = length / 2;
        byte[] encoded = Encode(probe + length - Encode(probe).Length);
        Assert.That(encoded, Has.Length.EqualTo(length));
        return encoded;
    }

    private sealed class GroupRecordingBalDecoder : BlockAccessListDecoder
    {
        public bool? FirstCallGrouped { get; private set; }

        protected override ReadOnlyBlockAccessList DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors)
        {
            FirstCallGrouped ??= ParallelUnbalancedWork.GetCurrentGroup() is not null;
            return base.DecodeInternal(ref reader, rlpBehaviors);
        }
    }
}
