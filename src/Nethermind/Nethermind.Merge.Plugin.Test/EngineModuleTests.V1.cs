// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Headers;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Test.Threading;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Facade.Eth;
using Nethermind.HealthChecks;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Test;
using Nethermind.JsonRpc.Test.Modules;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.Merge.Plugin.SszRest.Handlers;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;
using Newtonsoft.Json.Linq;

namespace Nethermind.Merge.Plugin.Test;

public partial class EngineModuleTests
{
    [TestCase(
        "0xb1b3b07ef3832bd409a04fdea9bf2bfa83d7af0f537ff25f4a3d2eb632ebfb0f",
        "0x1c53bdbf457025f80c6971a9cf50986974eed02f0a9acaeeb49cafef10efd133",
        "0x5adf9b330b6c3fe0")]
    public virtual async Task processing_block_should_serialize_valid_responses(string blockHash, string latestValidHash, string payloadId)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig()
        {
            TerminalTotalDifficulty = "0"
        });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Hash256 prevRandao = Keccak.Zero;
        Address feeRecipient = TestItem.AddressC;
        UInt256 timestamp = Timestamper.UnixTime.Seconds;
        var forkChoiceUpdatedParams = new
        {
            headBlockHash = startingHead.ToString(),
            safeBlockHash = startingHead.ToString(),
            finalizedBlockHash = Keccak.Zero.ToString(),
        };
        var preparePayloadParams = new
        {
            timestamp = timestamp.ToHexString(true),
            prevRandao = prevRandao.ToString(),
            suggestedFeeRecipient = feeRecipient.ToString(),
        };
        string?[] parameters =
        {
            JsonSerializer.Serialize(forkChoiceUpdatedParams),
            JsonSerializer.Serialize(preparePayloadParams)
        };
        // prepare a payload
        string result = await RpcTest.TestSerializedRequest(rpc, "engine_forkchoiceUpdatedV1", parameters!);
        byte[] expectedPayloadId = Bytes.FromHexString(payloadId);
        Assert.That(result, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{{\"payloadStatus\":{{\"status\":\"VALID\",\"latestValidHash\":\"{latestValidHash}\",\"validationError\":null}},\"payloadId\":\"{expectedPayloadId.ToHexString(true)}\"}},\"id\":67}}"));

        Hash256 expectedBlockHash = new(blockHash);
        string? expectedPayload = chain.JsonSerializer.Serialize(new ExecutionPayload
        {
            BaseFeePerGas = 0,
            BlockHash = expectedBlockHash,
            BlockNumber = 1,
            ExtraData = Bytes.FromHexString("0x4e65746865726d696e64"), // Nethermind
            FeeRecipient = feeRecipient,
            GasLimit = chain.BlockTree.Head!.GasLimit,
            GasUsed = 0,
            LogsBloom = Bloom.Empty,
            ParentHash = startingHead,
            PrevRandao = prevRandao,
            ReceiptsRoot = chain.BlockTree.Head!.ReceiptsRoot!,
            StateRoot = chain.BlockTree.Head!.StateRoot!,
            Timestamp = timestamp.ToUInt64(null),
            Transactions = []
        });
        // get the payload
        result = await RpcTest.TestSerializedRequest(rpc, "engine_getPayloadV1", expectedPayloadId.ToHexString(true));
        Assert.That(result, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{expectedPayload},\"id\":67}}"));
        // execute the payload
        result = await RpcTest.TestSerializedRequest(rpc, "engine_newPayloadV1", expectedPayload);
        Assert.That(result, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{{\"status\":\"VALID\",\"latestValidHash\":\"{expectedBlockHash}\",\"validationError\":null}},\"id\":67}}"));

        forkChoiceUpdatedParams = new
        {
            headBlockHash = expectedBlockHash.ToString(true),
            safeBlockHash = expectedBlockHash.ToString(true),
            finalizedBlockHash = startingHead.ToString(true),
        };
        parameters = new[] { JsonSerializer.Serialize(forkChoiceUpdatedParams), null };
        // update the fork choice
        result = await RpcTest.TestSerializedRequest(rpc, "engine_forkchoiceUpdatedV1", parameters!);
        Assert.That(result, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"payloadStatus\":{\"status\":\"VALID\",\"latestValidHash\":\"" +
                           expectedBlockHash +
                           "\",\"validationError\":null},\"payloadId\":null},\"id\":67}"));
    }

    [Test]
    public async Task can_parse_forkchoiceUpdated_with_implicit_null_payloadAttributes()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        var forkChoiceUpdatedParams = new
        {
            headBlockHash = Keccak.Zero.ToString(),
            safeBlockHash = Keccak.Zero.ToString(),
            finalizedBlockHash = Keccak.Zero.ToString(),
        };
        string[] parameters = new[] { JsonSerializer.Serialize(forkChoiceUpdatedParams) };
        string? result = await RpcTest.TestSerializedRequest(rpc, "engine_forkchoiceUpdatedV1", parameters);
        Assert.That(result, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"payloadStatus\":{\"status\":\"SYNCING\",\"latestValidHash\":null,\"validationError\":null},\"payloadId\":null},\"id\":67}"));
    }

    [Test]
    public void ForkchoiceV1_ToString_returns_correct_results()
    {
        ForkchoiceStateV1 forkchoiceState = new(TestItem.KeccakA, TestItem.KeccakF, TestItem.KeccakC);
        Assert.That(forkchoiceState.ToString(), Is.EqualTo("ForkChoice: 0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760, Safe: 0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72, Finalized: 0xe61d9a3d3848fb2cdd9a2ab61e2f21a10ea431275aed628a0557f9dee697c37a"));
    }

    [Test]
    public void ForkchoiceV1_ToString_with_block_numbers_returns_correct_results()
    {
        ForkchoiceStateV1 forkchoiceState = new(TestItem.KeccakA, TestItem.KeccakF, TestItem.KeccakC);
        Assert.That(forkchoiceState.ToString(1, 2, 3), Is.EqualTo("ForkChoice: 1 (0x03783f...35b760), Safe: 2 (0x017e66...b18f72), Finalized: 3 (0xe61d9a...97c37a)"));
    }

    [Test]
    public async Task engine_forkchoiceUpdatedV1_with_payload_attributes_should_create_block_on_top_of_genesis_and_not_change_head()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ulong timestamp = 30;
        Hash256 random = Keccak.Zero;
        Address feeRecipient = TestItem.AddressD;

        ExecutionPayload? executionPayloadV1 = await BuildAndGetPayloadResult(rpc, chain, startingHead,
            Keccak.Zero, startingHead, timestamp, random, feeRecipient);

        ExecutionPayload expected = CreateParentBlockRequestOnHead(chain.BlockTree);
        expected.GasLimit = 4000000L;
        expected.BlockHash = ExpectedBlockHash;
        expected.LogsBloom = Bloom.Empty;
        expected.FeeRecipient = feeRecipient;
        expected.BlockNumber = 1;
        expected.PrevRandao = random;
        expected.ParentHash = startingHead;
        expected.SetTransactions([]);
        expected.Timestamp = timestamp;
        expected.PrevRandao = random;
        expected.ExtraData = Encoding.UTF8.GetBytes("Nethermind");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(chain.JsonSerializer.Serialize(executionPayloadV1)), Is.EqualTo(JToken.Parse(chain.JsonSerializer.Serialize(expected))).Using(JToken.EqualityComparer));
            Hash256 actualHead = chain.BlockTree.HeadHash!;
            Assert.That(actualHead, Is.Not.EqualTo(expected.BlockHash));
            Assert.That(actualHead, Is.EqualTo(startingHead));
        }
    }

    protected virtual Hash256 ExpectedBlockHash => new("0x3accc4186d73f4826acf1a8da3f7c696f16c3863e4f76b1315d65daa88fe28ff");

    [Test]
    public async Task forkchoiceUpdatedV1_should_not_create_block_or_change_head_with_unknown_parent()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Hash256 notExistingHash = TestItem.KeccakH;
        ulong timestamp = Timestamper.UnixTime.Seconds;
        Hash256 random = Keccak.Zero;
        Address feeRecipient = Address.Zero;

        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedV1Response = await rpc.engine_forkchoiceUpdatedV1(
            new ForkchoiceStateV1(notExistingHash, Keccak.Zero, notExistingHash),
            new PayloadAttributes { Timestamp = timestamp, SuggestedFeeRecipient = feeRecipient, PrevRandao = random });

        Assert.That(forkchoiceUpdatedV1Response.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing)); // ToDo wait for final PostMerge sync
        byte[] payloadId = Bytes.FromHexString("0x5d071947bfcc3e65");
        ResultWrapper<ExecutionPayload?> getResponse = await rpc.engine_getPayloadV1(payloadId);

        Assert.That(getResponse.ErrorCode, Is.EqualTo(MergeErrorCodes.UnknownPayload));
        Hash256 actualHead = chain.BlockTree.HeadHash!;
        Assert.That(actualHead, Is.Not.EqualTo(notExistingHash));
        Assert.That(actualHead, Is.EqualTo(startingHead));
    }

    [Test]
    public async Task executePayloadV1_accepts_previously_assembled_block_multiple_times([Values(1, 3)] int times)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader startingBestSuggestedHeader = chain.BlockTree.BestSuggestedHeader!;
        ExecutionPayload getPayloadResult = await BuildAndGetPayloadResult(chain, rpc);
        Assert.That(getPayloadResult.ParentHash, Is.EqualTo(startingHead));


        for (int i = 0; i < times; i++)
        {
            ResultWrapper<PayloadStatusV1> executePayloadResult = await rpc.engine_newPayloadV1(getPayloadResult);
            Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        }

        Hash256 bestSuggestedHeaderHash = chain.BlockTree.BestSuggestedHeader!.Hash!;
        Assert.That(bestSuggestedHeaderHash, Is.EqualTo(getPayloadResult.BlockHash));
        Assert.That(bestSuggestedHeaderHash, Is.Not.EqualTo(startingBestSuggestedHeader!.Hash!));
    }

    [Test]
    public async Task executePayloadV1_accepts_previously_prepared_block_multiple_times([Values(1, 3)] int times)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        BlockHeader startingBestSuggestedHeader = chain.BlockTree.BestSuggestedHeader!;
        ExecutionPayload getPayloadResult = await PrepareAndGetPayloadResultV1(chain, rpc);
        Assert.That(getPayloadResult.ParentHash, Is.EqualTo(startingHead));


        for (int i = 0; i < times; i++)
        {
            ResultWrapper<PayloadStatusV1>? executePayloadResult = await rpc.engine_newPayloadV1(getPayloadResult);
            Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        }

        Hash256 bestSuggestedHeaderHash = chain.BlockTree.BestSuggestedHeader!.Hash!;
        Assert.That(bestSuggestedHeaderHash, Is.EqualTo(getPayloadResult.BlockHash));
        Assert.That(bestSuggestedHeaderHash, Is.Not.EqualTo(startingBestSuggestedHeader!.Hash!));
    }

    [Test]
    public async Task block_should_not_be_canonical_before_forkchoiceUpdatedV1()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ExecutionPayload getPayloadResult = await BuildAndGetPayloadResult(chain, rpc);
        Hash256 newHead = getPayloadResult.BlockHash!;

        await rpc.engine_newPayloadV1(getPayloadResult);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindBlock(newHead, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(chain.BlockTree.FindBlock(newHead, BlockTreeLookupOptions.None), Is.Not.Null);
        }

        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(newHead, Keccak.Zero, Keccak.Zero));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindBlock(newHead, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(newHead, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    [Test]
    public async Task block_should_not_be_canonical_after_reorg()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Hash256 finalizedHash = Keccak.Zero;
        ulong timestamp = 30;
        Hash256 random = Keccak.Zero;
        Address feeRecipientA = TestItem.AddressD;
        Address feeRecipientB = TestItem.AddressE;

        ExecutionPayload getPayloadResultA = await BuildAndGetPayloadResult(rpc, chain, startingHead,
            finalizedHash, startingHead, timestamp, random, feeRecipientA);
        Hash256 blochHashA = getPayloadResultA.BlockHash!;

        ExecutionPayload getPayloadResultB = await BuildAndGetPayloadResult(rpc, chain, startingHead,
            finalizedHash, startingHead, timestamp, random, feeRecipientB);
        Hash256 blochHashB = getPayloadResultB.BlockHash!;

        await rpc.engine_newPayloadV1(getPayloadResultA);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.None), Is.Null);
        }

        await rpc.engine_newPayloadV1(getPayloadResultB);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.None), Is.Not.Null);
        }

        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(blochHashA, finalizedHash, startingHead));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.None), Is.Not.Null);
        }

        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(blochHashB, finalizedHash, startingHead));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.None), Is.Not.Null);
        }

        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(blochHashA, finalizedHash, startingHead));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.RequireCanonical), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.RequireCanonical), Is.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashA, BlockTreeLookupOptions.None), Is.Not.Null);
            Assert.That(chain.BlockTree.FindBlock(blochHashB, BlockTreeLookupOptions.None), Is.Not.Null);
        }
    }

    private async Task<ExecutionPayload> PrepareAndGetPayloadResultV1(MergeTestBlockchain chain,
        IEngineRpcModule rpc)
    {
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ulong timestamp = Timestamper.UnixTime.Seconds;
        Hash256 random = Keccak.Zero;
        Address feeRecipient = Address.Zero;
        return await PrepareAndGetPayloadResultV1(rpc, startingHead, timestamp, random, feeRecipient);
    }

    private async Task<ExecutionPayload> PrepareAndGetPayloadResultV1(
        IEngineRpcModule rpc, Hash256 currentHead, ulong timestamp, Hash256 random, Address feeRecipient)
    {
        PayloadAttributes? payloadAttributes = new()
        {
            PrevRandao = random,
            SuggestedFeeRecipient = feeRecipient,
            Timestamp = timestamp
        };
        ForkchoiceStateV1? forkchoiceStateV1 = new(currentHead, currentHead, currentHead);
        ResultWrapper<ForkchoiceUpdatedV1Result>? forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1, payloadAttributes);
        byte[] payloadId = Bytes.FromHexString(forkchoiceUpdatedResult.Data.PayloadId!);
        ResultWrapper<ExecutionPayload?> getPayloadResult = await rpc.engine_getPayloadV1(payloadId);
        return getPayloadResult.Data!;
    }

    public static IEnumerable WrongInputTestsV1
    {
        get
        {
            yield return GetNewBlockRequestBadDataTestCase(static r => r.ReceiptsRoot, TestItem.KeccakD);
            yield return GetNewBlockRequestBadDataTestCase(static r => r.StateRoot, TestItem.KeccakD);

            Bloom bloom = new();
            bloom.Add([
                Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakG).TestObject
            ]);
            yield return GetNewBlockRequestBadDataTestCase(static r => r.LogsBloom, bloom);
            yield return GetNewBlockRequestBadDataTestCase(static r => r.Transactions, [[1]]);
            yield return GetNewBlockRequestBadDataTestCase(static r => r.GasUsed, 1UL);
        }
    }

    [Test]
    public async Task executePayloadV1_unknown_parentHash_return_syncing()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload getPayloadResult = await BuildAndGetPayloadResult(chain, rpc);
        Hash256 blockHash = getPayloadResult.BlockHash!;
        getPayloadResult.ParentHash = TestItem.KeccakF;
        if (blockHash == getPayloadResult.BlockHash && TryCalculateHash(getPayloadResult, out Hash256? hash))
        {
            getPayloadResult.BlockHash = hash;
        }

        ResultWrapper<PayloadStatusV1> executePayloadResult = await rpc.engine_newPayloadV1(getPayloadResult);
        Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
    }

    [TestCaseSource(nameof(WrongInputTestsV1))]
    public async Task executePayloadV1_rejects_incorrect_input(Action<ExecutionPayload> breakerAction)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload getPayloadResult = await BuildAndGetPayloadResult(chain, rpc);
        breakerAction(getPayloadResult);
        if (TryCalculateHash(getPayloadResult, out Hash256? hash))
        {
            getPayloadResult.BlockHash = hash;
        }

        ResultWrapper<PayloadStatusV1> executePayloadResult = await rpc.engine_newPayloadV1(getPayloadResult);
        Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
    }

    [Test]
    public async Task executePayloadV1_rejects_invalid_blockHash()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload getPayloadResult = await BuildAndGetPayloadResult(chain, rpc);
        getPayloadResult.BlockHash = TestItem.KeccakC;

        ResultWrapper<PayloadStatusV1> executePayloadResult = await rpc.engine_newPayloadV1(getPayloadResult);
        Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
    }

    [Test]
    public async Task executePayloadV1_invalid_hash_returns_invalid_and_does_not_store_bad_block()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload payload = await BuildAndGetPayloadResult(chain, rpc);
        payload.BlockHash = TestItem.KeccakC;

        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(payload);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
        // Hash-mismatched payloads are not stored in debug_getBadBlocks: block.Hash is the
        // caller-supplied (unverified) value, and ReportBadBlock would write it to _invalidBlocks,
        // which would prevent the legitimate block from being inserted if the CL later sends
        IBadBlockStore badBlockStore = chain.Container.Resolve<IBadBlockStore>();
        Assert.That(badBlockStore.GetAll(), Is.Empty);
    }

    [Test]
    public async Task executePayloadV1_invalid_hash_does_not_poison_chain_tracker()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 genesisHash = chain.BlockTree.HeadHash!;
        await ProduceBranchV1(rpc, chain, 1, CreateParentBlockRequestOnHead(chain.BlockTree), setHead: true);

        // Build block 2 on block 1 (BuildAndGetPayloadResult sees block1 as head),
        // then corrupt BlockHash to genesisHash
        ExecutionPayload block2 = await BuildAndGetPayloadResult(chain, rpc);
        Hash256 realBlock2Hash = block2.BlockHash!;
        block2.BlockHash = genesisHash;

        ResultWrapper<PayloadStatusV1> invalidResult = await rpc.engine_newPayloadV1(block2);
        Assert.That(invalidResult.Data.Status, Is.EqualTo(PayloadStatus.Invalid));

        block2.BlockHash = realBlock2Hash;
        ResultWrapper<PayloadStatusV1> validResult = await rpc.engine_newPayloadV1(block2);
        Assert.That(validResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    [Test]
    public async Task executePayloadV1_invalid_orphan_records_bad_block()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload payload = await BuildAndGetPayloadResult(chain, rpc);
        ulong blockNumber = payload.BlockNumber;

        // Detach from any known parent so `NewPayloadHandler` enters the orphaned-block validation
        // branch, then break a header-level invariant (`GasUsed > GasLimit`) so
        // `IBlockValidator.ValidateOrphanedBlock` fails and `RecordBadBlock` is invoked.
        payload.ParentHash = TestItem.KeccakF;
        payload.GasUsed = payload.GasLimit + 1;
        if (TryCalculateHash(payload, out Hash256? hash))
        {
            payload.BlockHash = hash;
        }

        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(payload);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
        IBadBlockStore badBlockStore = chain.Container.Resolve<IBadBlockStore>();
        Assert.That(badBlockStore.GetAll().Single().Number, Is.EqualTo(blockNumber));

        await AssertInvalidWithoutExecutedParent(rpc, payload);
    }

    private static async Task AssertInvalidWithoutExecutedParent(IEngineRpcModule rpc, ExecutionPayload payload)
    {
        ResultWrapper<PayloadStatusV1> repeated = await rpc.engine_newPayloadV1(payload);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoice = await rpc.engine_forkchoiceUpdatedV1(
            new ForkchoiceStateV1(payload.BlockHash, Keccak.Zero, Keccak.Zero));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repeated.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(repeated.Data.LatestValidHash, Is.Null);
            Assert.That(forkchoice.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(forkchoice.Data.PayloadStatus.LatestValidHash, Is.Null);
        }
    }

    [Test]
    public async Task executePayloadV1_orphan_numbered_as_genesis_is_invalid()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        await ProduceBranchV1(rpc, chain, 1, CreateParentBlockRequestOnHead(chain.BlockTree), setHead: true);
        ExecutionPayload payload = await BuildAndGetPayloadResult(chain, rpc);
        payload.ParentHash = TestItem.KeccakF;
        payload.BlockNumber = 0;
        TryCalculateHash(payload, out Hash256? hash);
        payload.BlockHash = hash!;

        ResultWrapper<PayloadStatusV1> newPayloadResult = await rpc.engine_newPayloadV1(payload);
        ResultWrapper<PayloadStatusV1> repeated = await rpc.engine_newPayloadV1(payload);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceResult = await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(hash!, Keccak.Zero, Keccak.Zero));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(newPayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(newPayloadResult.Data.ValidationError, Does.Contain("block number 0 is reserved for genesis"));
            Assert.That(newPayloadResult.Data.LatestValidHash, Is.Null);
            Assert.That(repeated.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(repeated.Data.LatestValidHash, Is.Null);
            Assert.That(chain.Container.Resolve<IBadBlockStore>().GetAll().Single().Hash, Is.EqualTo(hash));
            Assert.That(forkchoiceResult.Data.PayloadStatus.LatestValidHash, Is.Null);
            Assert.That(forkchoiceResult.ErrorCode, Is.EqualTo(ErrorCodes.None));
            Assert.That(forkchoiceResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Invalid));
        }
    }

    protected virtual bool GenesisSealFitsExecutionPayload => true;

    [Test]
    public async Task executePayloadV1_stored_genesis_is_not_a_foreign_zero_height_payload()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(configurer: builder => builder.WithGenesisPostProcessor((block, _) =>
        {
            block.Header.Difficulty = UInt256.Zero;
            block.Header.Nonce = 0;
        }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block genesis = chain.BlockTree.Head!;
        await ProduceBranchV1(rpc, chain, 1, CreateParentBlockRequestOnHead(chain.BlockTree), setHead: true);

        ExecutionPayload payload = ExecutionPayload.Create(genesis);
        TryCalculateHash(payload, out Hash256? hash);

        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(payload);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(genesis.Number, Is.Zero);
            if (GenesisSealFitsExecutionPayload)
            {
                Assert.That(hash, Is.EqualTo(genesis.Hash));
                Assert.That(result.Data.ValidationError ?? string.Empty, Does.Not.Contain("block number 0 is reserved for genesis"));
            }
            else
            {
                Assert.That(hash, Is.Not.EqualTo(genesis.Hash));
                Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
                Assert.That(result.Data.ValidationError, Does.StartWith("Invalid block hash"));
            }
            Assert.That(chain.Container.Resolve<IBadBlockStore>().GetAll(), Is.Empty);
        }
    }

    [Test]
    public async Task forkchoiceUpdatedV1_foreign_genesis_does_not_start_header_sync()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IBlockCacheService cache = chain.Container.Resolve<IBlockCacheService>();
        Block foreign = Build.A.Block.WithNumber(0).WithParentHash(TestItem.KeccakF).TestObject;
        Hash256? before = cache.HeadBlockHash;
        Assert.That(cache.TryAddBlock(foreign), Is.True);

        ResultWrapper<ForkchoiceUpdatedV1Result> result = await chain.EngineRpcModule.engine_forkchoiceUpdatedV1(
            new ForkchoiceStateV1(foreign.Hash!, Keccak.Zero, Keccak.Zero));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(result.Data.PayloadStatus.LatestValidHash, Is.Null);
            Assert.That(result.Data.PayloadStatus.ValidationError, Does.Contain("block number 0 is reserved for genesis"));
            Assert.That(cache.HeadBlockHash, Is.EqualTo(before));
        }
    }

    [Test]
    public async Task invalid_chain_response_waits_for_queued_ancestor([Values] bool invalidParent)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        await ProduceBranchV1(rpc, chain, 1, CreateParentBlockRequestOnHead(chain.BlockTree), setHead: true);
        Hash256 lastValid = chain.BlockTree.HeadHash!;
        ExecutionPayload[] payloads = await CreateBlockRequestBranch(chain,
            ExecutionPayload.Create(chain.BlockTree.Head!), Address.Zero, 2);
        if (invalidParent) payloads[0].ReceiptsRoot = TestItem.KeccakA;
        Block parent = payloads[0].TryGetBlock().Data!;
        parent.Header.Hash = parent.Header.CalculateHash();
        ExecutionPayload child = payloads[1];
        child.ParentHash = parent.Hash!;
        child.Timestamp = parent.Timestamp;
        Block invalid = child.TryGetBlock().Data!;
        child.BlockHash = invalid.Header.Hash = invalid.Header.CalculateHash();

        IBlockProcessingPauseControl processing = chain.Container.Resolve<IBlockProcessingPauseControl>();
        processing.Pause();
        try
        {
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(await chain.BlockTree.SuggestBlockAsync(parent), Is.EqualTo(AddBlockResult.Added));
#pragma warning restore NUnit2045
            Assert.That(chain.BlockProcessingQueue.WaitUntilRemovedAsync(parent.Hash!).IsCompleted, Is.False);
            Assert.That(chain.Container.Resolve<IBlockValidator>().ValidateSuggestedBlock(invalid, parent.Header, out _), Is.False);

            await AssertResponse(PayloadStatus.Syncing, null);
        }
        finally
        {
            processing.Resume();
        }

        await chain.BlockProcessingQueue.WaitUntilRemovedAsync(parent.Hash!).AsTask().WaitAsync(GateTimeout);
        await AssertResponse(PayloadStatus.Invalid, invalidParent ? lastValid : parent.Hash);

        async Task AssertResponse(string status, Hash256? expectedLastValid)
        {
            ResultWrapper<ForkchoiceUpdatedV1Result> forkchoice = await rpc.engine_forkchoiceUpdatedV1(
                new ForkchoiceStateV1(child.BlockHash, Keccak.Zero, Keccak.Zero));
            ResultWrapper<PayloadStatusV1> payload = await rpc.engine_newPayloadV1(child);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(forkchoice.Data.PayloadStatus.Status, Is.EqualTo(status));
                Assert.That(forkchoice.Data.PayloadStatus.LatestValidHash, Is.EqualTo(expectedLastValid));
                Assert.That(payload.Data.Status, Is.EqualTo(status));
                Assert.That(payload.Data.LatestValidHash, Is.EqualTo(expectedLastValid));
            }
        }
    }

    [Test, NonParallelizable]
    public async Task known_invalid_payload_waits_for_its_valid_parent_to_commit([Values] bool commitWithinBudget)
    {
        const int budgetMs = 3_000;
        ManualTimeProvider clock = new();
        using MergeTestBlockchain chain = await CreateBlockchain(
            mergeConfig: new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadBlockProcessingTimeout = budgetMs },
            configurer: builder => builder.UpdateSingleton<NewPayloadHandler>(inner => inner.AddSingleton<TimeProvider>(clock)));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block parent = Sibling(chain.BlockTree.Head!);
        Block child = Build.A.Block.WithNumber(parent.Number + 1).WithParent(parent).WithNonce(0).WithDifficulty(0)
            .WithGasLimit(parent.GasLimit).WithGasUsed(parent.GasLimit + 1).TestObject;
        ExecutionPayload payload = ExecutionPayload.Create(child);

        ResultWrapper<PayloadStatusV1> orphanResult = await rpc.engine_newPayloadV1(payload);
        Assert.That(orphanResult.Data.Status, Is.EqualTo(PayloadStatus.Invalid));

        using CommitGate parentCommit = new(chain.BranchProcessor, parent.Hash!);
        ResultWrapper<PayloadStatusV1> parentResult = await rpc.engine_newPayloadV1(ExecutionPayload.Create(parent));
        Assert.That(parentResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await parentCommit.VerdictGiven.WaitAsync(GateTimeout);
        Assert.That(chain.BlockProcessingQueue.WaitUntilRemovedAsync(parent.Hash!).IsCompleted, Is.False);

        Task<ResultWrapper<PayloadStatusV1>> repeated = rpc.engine_newPayloadV1(payload);
        ResultWrapper<PayloadStatusV1> result;
        try
        {
            Assert.That(repeated.IsCompleted, Is.False);
            if (commitWithinBudget)
                parentCommit.Release();
            else
                clock.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(budgetMs));

            result = await repeated.WaitAsync(GateTimeout);
            if (!commitWithinBudget)
                Assert.That(chain.BlockProcessingQueue.WaitUntilRemovedAsync(parent.Hash!).IsCompleted, Is.False);
        }
        finally
        {
            parentCommit.Release();
        }

        await chain.BlockProcessingQueue.WaitUntilRemovedAsync(parent.Hash!).AsTask().WaitAsync(GateTimeout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(commitWithinBudget ? PayloadStatus.Invalid : PayloadStatus.Syncing));
            Assert.That(result.Data.LatestValidHash, Is.EqualTo(commitWithinBudget ? parent.Hash : null));
            Assert.That(chain.BlockTree.WasProcessed(parent.Number, parent.Hash!), Is.True);
        }

        ResultWrapper<PayloadStatusV1> afterCommit = await rpc.engine_newPayloadV1(payload);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoice = await rpc.engine_forkchoiceUpdatedV1(
            new ForkchoiceStateV1(payload.BlockHash, Keccak.Zero, Keccak.Zero));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterCommit.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(afterCommit.Data.LatestValidHash, Is.EqualTo(parent.Hash));
            Assert.That(forkchoice.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(forkchoice.Data.PayloadStatus.LatestValidHash, Is.EqualTo(parent.Hash));
        }
    }

    [Test]
    public async Task executePayloadV1_invalid_suggested_records_bad_block()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;

        // Build parent + child on top of head, then insert only the parent header (BeaconBlockInsert).
        // Because the parent header is known but never processed, `ShouldProcessBlock` returns `false`
        // for the child, routing it through the `ValidateSuggestedBlock` branch. Break a parent-relative
        // header invariant (`Timestamp <= parent.Timestamp`) so suggested-block validation fails and
        // `RecordBadBlock` is invoked.
        ExecutionPayload headPayload = ExecutionPayload.Create(chain.BlockTree.Head!);
        ExecutionPayload[] branch = await CreateBlockRequestBranch(chain, headPayload, Address.Zero, 2);
        ExecutionPayload parentPayload = branch[0];
        ExecutionPayload childPayload = branch[1];

        chain.BlockTree.Insert(
            parentPayload.TryGetBlock().Data!.Header,
            BlockTreeInsertHeaderOptions.BeaconBlockInsert | BlockTreeInsertHeaderOptions.MoveToBeaconMainChain);

        childPayload.Timestamp = parentPayload.Timestamp;
        if (TryCalculateHash(childPayload, out Hash256? childHash))
        {
            childPayload.BlockHash = childHash;
        }
        ulong childNumber = childPayload.BlockNumber;

        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(childPayload);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
        IBadBlockStore badBlockStore = chain.Container.Resolve<IBadBlockStore>();
        Assert.That(badBlockStore.GetAll().Single().Number, Is.EqualTo(childNumber));

        await AssertInvalidWithoutExecutedParent(rpc, childPayload);
    }

    [Test]
    public async Task executePayloadV1_rejects_block_with_invalid_timestamp()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload getPayloadResult = await BuildAndGetPayloadResult(chain, rpc);
        getPayloadResult.Timestamp = chain.BlockTree.Head!.Timestamp - 1;
        Block? block = getPayloadResult.TryGetBlock().Data;
        getPayloadResult.BlockHash = block!.Header.CalculateHash();

        ResultWrapper<PayloadStatusV1> executePayloadResult = await rpc.engine_newPayloadV1(getPayloadResult);
        Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
    }

    [Test]
    public async Task executePayloadV1_rejects_block_with_invalid_receiptsRoot()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload getPayloadResult = await BuildAndGetPayloadResult(chain, rpc);
        getPayloadResult.ReceiptsRoot = TestItem.KeccakA;
        Block? block = getPayloadResult.TryGetBlock().Data;
        getPayloadResult.BlockHash = block!.Header.CalculateHash();

        ResultWrapper<PayloadStatusV1> executePayloadResult = await rpc.engine_newPayloadV1(getPayloadResult);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(chain.BlockFinder.SearchForBlock(new BlockParameter(getPayloadResult.BlockHash)).IsError, Is.True);
        }
    }

    [Test]
    public async Task executePayloadV1_result_is_fail_when_blockchain_processor_reports_exception()
    {
        using MergeTestBlockchain chain = await CreateBaseBlockchain()
            .Build(new TestSingleReleaseSpecProvider(London.Instance));
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ((TestBranchProcessorInterceptor)chain.BranchProcessor).ExceptionToThrow =
            new Exception("unexpected exception");

        ExecutionPayload executionPayload = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD);
        ResultWrapper<PayloadStatusV1> resultWrapper = await rpc.engine_newPayloadV1(executionPayload);
        Assert.That(resultWrapper.Result.ResultType, Is.EqualTo(ResultType.Failure));
    }

    /// <summary>
    /// A block whose processing failed without a verdict stays in the tree unprocessed; a forkchoice update naming it
    /// as head queues it again, without running it on the forkchoice update's own thread, and once it is processed the
    /// next one moves the head to it.
    /// </summary>
    [Test]
    public async Task forkchoiceUpdatedV1_processes_again_a_head_left_unprocessed_on_a_processed_parent()
    {
        // Started off NUnit's synchronization context, which the processing loop would otherwise capture and post every
        // wake-up to, so the loop resumes inline on a writer's thread as it does in a node.
        using MergeTestBlockchain chain = await Task.Run(() => CreateBaseBlockchain()
            .Build(new TestSingleReleaseSpecProvider(London.Instance)));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        TestBranchProcessorInterceptor branchProcessor = (TestBranchProcessorInterceptor)chain.BranchProcessor;
        Hash256 parentHash = chain.BlockTree.HeadHash!;

        branchProcessor.ExceptionToThrow = new Exception("unexpected exception");
        ExecutionPayload executionPayload = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD);
        TaskCompletionSource processorIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chain.BlockProcessingQueue.ProcessingQueueEmpty += (_, _) => processorIdle.TrySetResult();
        Assert.That((await rpc.engine_newPayloadV1(executionPayload)).Result.ResultType, Is.EqualTo(ResultType.Failure));
        branchProcessor.ExceptionToThrow = null;
        // The failure is reported before the processor takes the block off its count, and a non-empty queue skips the
        // retry. Idle, the processor would also run a block queued on the forkchoice update's thread right there.
        await processorIdle.Task.WaitAsync(GateTimeout);

        ForkchoiceStateV1 forkchoiceState = new(executionPayload.BlockHash, parentHash, parentHash);
        TaskCompletionSource processingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        branchProcessor.ProcessingRelease = processingRelease.Task;
        try
        {
            ResultWrapper<ForkchoiceUpdatedV1Result> whileProcessing = await Task.Run(() => rpc.engine_forkchoiceUpdatedV1(forkchoiceState)).WaitAsync(GateTimeout);
            Assert.That(whileProcessing.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
        }
        finally
        {
            processingRelease.TrySetResult();
        }

        Assert.That(() => chain.BlockTree.WasProcessed(executionPayload.BlockNumber, executionPayload.BlockHash), Is.True.After(10_000, 50));

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(forkchoiceState)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
#pragma warning restore NUnit2045
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(executionPayload.BlockHash));
    }

    [Test]
    public async Task forkchoiceUpdatedV1_does_not_create_block_info_for_a_stored_head_without_one()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        Block parent = chain.BlockTree.Head!;
        Block head = Build.A.Block.WithParent(parent).WithStateRoot(parent.StateRoot!).TestObject;
        chain.Container.Resolve<IHeaderStore>().Insert(head.Header);
        chain.Container.Resolve<IBlockStore>().Insert(head);

        ForkchoiceStateV1 forkchoiceState = new(head.Hash!, parent.Hash!, parent.Hash!);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await chain.EngineRpcModule.engine_forkchoiceUpdatedV1(forkchoiceState)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
#pragma warning restore NUnit2045
        Assert.That(chain.BlockTree.GetInfo(head.Number, head.Hash!).Info, Is.Null);
    }

    [Test]
    public async Task forkchoiceUpdatedV1_does_not_create_block_info_for_a_stored_parent_without_one()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        Block grandparent = chain.BlockTree.Head!;
        Block parent = Build.A.Block.WithParent(grandparent).WithStateRoot(grandparent.StateRoot!).TestObject;
        Block head = Build.A.Block.WithParent(parent).WithStateRoot(grandparent.StateRoot!).TestObject;
        // An interrupted header insert leaves the parent header without its level.
        chain.Container.Resolve<IHeaderStore>().Insert(parent.Header);
        chain.BlockTree.Insert(head, BlockTreeInsertBlockOptions.SaveHeader, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);

        ForkchoiceStateV1 forkchoiceState = new(head.Hash!, grandparent.Hash!, grandparent.Hash!);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await chain.EngineRpcModule.engine_forkchoiceUpdatedV1(forkchoiceState)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
#pragma warning restore NUnit2045
        Assert.That(chain.BlockTree.GetInfo(parent.Number, parent.Hash!).Info, Is.Null);
    }


    [TestCase(true)]
    [TestCase(false)]
    [CancelAfter(60000)]
    public virtual async Task executePayloadV1_accepts_already_known_block(bool throttleBlockProcessor, CancellationToken cancellationToken)
    {
        using MergeTestBlockchain chain = await CreateBaseBlockchain()
            .ThrottleBlockProcessor(throttleBlockProcessor ? 100 : 0)
            .Build(new TestSingleReleaseSpecProvider(London.Instance));

        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block block = Build.A.Block.WithNumber(1).WithParent(chain.BlockTree.Head!).WithDifficulty(0).WithNonce(0)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .TestObject;
        block.Header.IsPostMerge = true;
        block.Header.Hash = block.CalculateHash();
        using SemaphoreSlim bestBlockProcessed = new(0);
        chain.BlockTree.NewHeadBlock += (s, e) =>
        {
            if (e.Block.Hash == block!.Hash)
                bestBlockProcessed.Release(1);
        };
        await chain.BlockTree.SuggestBlockAsync(block!);

        await bestBlockProcessed.WaitAsync(cancellationToken);
        ExecutionPayload blockRequest = ExecutionPayload.Create(block);
        ResultWrapper<PayloadStatusV1> executePayloadResult = await rpc.engine_newPayloadV1(blockRequest);
        Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    [Test]
    public async Task forkchoiceUpdatedV1_should_work_with_zero_keccak_for_finalization()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload executionPayload = await SendNewBlockV1(rpc, chain);

        Hash256 newHeadHash = executionPayload.BlockHash!;
        ForkchoiceStateV1 forkchoiceStateV1 = new(newHeadHash!, Keccak.Zero, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(forkchoiceUpdatedResult.Data.PayloadId, Is.EqualTo(null));

            Hash256 actualHead = chain.BlockTree.HeadHash!;
            Assert.That(actualHead, Is.Not.EqualTo(startingHead));
            Assert.That(actualHead, Is.EqualTo(newHeadHash));
        }
        AssertExecutionStatusChanged(chain.BlockFinder, newHeadHash!, Keccak.Zero, startingHead);
    }

    [Test]
    public async Task forkchoiceUpdatedV1_should_update_finalized_block_hash()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        TestRpcBlockchain testRpc = await CreateTestRpc(chain);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload executionPayload = await SendNewBlockV1(rpc, chain);

        Hash256 newHeadHash = executionPayload.BlockHash!;
        ForkchoiceStateV1 forkchoiceStateV1 = new(newHeadHash!, startingHead, startingHead!);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);

        Hash256? actualFinalizedHash = chain.BlockTree.FinalizedHash;
        BlockForRpc blockForRpc = testRpc.EthRpcModule.eth_getBlockByNumber(BlockParameter.Finalized).Data!;
        Assert.That(blockForRpc, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(forkchoiceUpdatedResult.Data.PayloadId, Is.EqualTo(null));

            Assert.That(actualFinalizedHash, Is.Not.Null);
            Assert.That(actualFinalizedHash, Is.EqualTo(startingHead));

            Assert.That(blockForRpc.Hash, Is.Not.Null);
            Assert.That(blockForRpc.Hash, Is.EqualTo(startingHead));

            Assert.That(chain.BlockTree.FinalizedHash, Is.EqualTo(blockForRpc.Hash));
        }
        AssertExecutionStatusChanged(chain.BlockFinder, newHeadHash!, startingHead, startingHead);
    }

    [Test]
    public async Task same_head_finalization_notifies_pos_switcher_and_blocks_terminal_replacement()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig { TerminalTotalDifficulty = "1000001" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        PoSSwitcher poSSwitcher = chain.PoSSwitcher as PoSSwitcher
            ?? throw new AssertionException("Expected the merge test chain to use PoSSwitcher.");
        await chain.AddBlockThroughPoW();
        Block terminalBlock = chain.BlockTree.Head!;
        Block replacementTerminalBlock = Build.A.Block
            .WithParent(chain.BlockTree.FindParentHeader(terminalBlock.Header, BlockTreeLookupOptions.None)!)
            .WithDifficulty(terminalBlock.Difficulty)
            .WithGasLimit(terminalBlock.GasLimit + 1)
            .TestObject;
        Hash256 terminalBlockHash = terminalBlock.Hash!;

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(poSSwitcher.TryUpdateTerminalBlock(terminalBlock.Header), Is.True);
#pragma warning restore NUnit2045
        Assert.That(replacementTerminalBlock.Header.IsTerminalBlock(chain.BlockTree.GetTotalDifficulty(replacementTerminalBlock.Header), chain.SpecProvider), Is.True);

        ExecutionPayload postMergeBlock = await SendNewBlockV1(rpc, chain);
        ResultWrapper<ForkchoiceUpdatedV1Result> firstHeadUpdate = await rpc.engine_forkchoiceUpdatedV1(
            new ForkchoiceStateV1(postMergeBlock.BlockHash, Keccak.Zero, terminalBlockHash));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstHeadUpdate.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(poSSwitcher.TransitionFinished, Is.False);
        }

        bool? transitionFinishedWhenBlockTreeFinalized = null;
        chain.BlockTree.BlocksFinalized += (_, _) => transitionFinishedWhenBlockTreeFinalized = poSSwitcher.TransitionFinished;
        ForkchoiceStateV1 sameHeadFinalization = new(postMergeBlock.BlockHash, terminalBlockHash, terminalBlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(sameHeadFinalization);
        bool replacementUpdated = poSSwitcher.TryUpdateTerminalBlock(replacementTerminalBlock.Header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(0));
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.FinalizedHash, Is.EqualTo(terminalBlockHash));
            Assert.That(transitionFinishedWhenBlockTreeFinalized, Is.True);
            Assert.That(poSSwitcher.TransitionFinished, Is.True);
            Assert.That(replacementUpdated, Is.False);
        }
    }

    [Test]
    public async Task restart_with_provisional_terminal_metadata_keeps_observing_new_head_candidates()
    {
        using MemDb metadataDb = new();
        const string terminalTotalDifficulty = "1000001";
        Block terminalBlock;

        using (MergeTestBlockchain initialChain = await CreateBlockchain(
                   null,
                   new MergeConfig { TerminalTotalDifficulty = terminalTotalDifficulty },
                   configurer: builder => builder.AddKeyedSingleton<IDb>(DbNames.Metadata, metadataDb)))
        {
            PoSSwitcher poSSwitcher = initialChain.PoSSwitcher as PoSSwitcher
                ?? throw new AssertionException("Expected the merge test chain to use PoSSwitcher.");
            await initialChain.AddBlockThroughPoW();
            terminalBlock = initialChain.BlockTree.Head!;
            Assert.That(poSSwitcher.TryUpdateTerminalBlock(terminalBlock.Header), Is.True);
        }

        using MergeTestBlockchain restartedChain = await CreateBlockchain(
            null,
            new MergeConfig { TerminalTotalDifficulty = terminalTotalDifficulty },
            configurer: builder => builder.AddKeyedSingleton<IDb>(DbNames.Metadata, metadataDb));
        Block parent = restartedChain.BlockTree.Head!;
        Block replacementTerminalBlock = Build.A.Block
            .WithNumber(terminalBlock.Number)
            .WithParent(parent)
            .WithDifficulty(terminalBlock.Difficulty)
            .WithGasLimit(terminalBlock.GasLimit + 1)
            .TestObject;

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(
            restartedChain.BlockTree.SuggestBlock(replacementTerminalBlock, BlockTreeSuggestOptions.ForceDontSetAsMain),
            Is.EqualTo(AddBlockResult.Added));
#pragma warning restore NUnit2045
        Assert.That(restartedChain.BlockTree.TryUpdateMainChain(
            replacementTerminalBlock.Header,
            wereProcessed: true,
            preloadedBlocks: new[] { replacementTerminalBlock }), Is.True);

        RlpReader persistedNumber = new(metadataDb.Get(MetadataDbKeys.TerminalPoWNumber));
        RlpReader persistedHash = new(metadataDb.Get(MetadataDbKeys.TerminalPoWHash));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedNumber.DecodeULong(), Is.EqualTo(replacementTerminalBlock.Number));
            Assert.That(persistedHash.DecodeKeccak(), Is.EqualTo(replacementTerminalBlock.Hash));
        }
    }

    [Test]
    public async Task forkchoiceUpdatedV1_should_update_safe_block_hash()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        TestRpcBlockchain testRpc = await CreateTestRpc(chain);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload executionPayload = await SendNewBlockV1(rpc, chain);

        Hash256 newHeadHash = executionPayload.BlockHash!;
        ForkchoiceStateV1 forkchoiceStateV1 = new(newHeadHash!, startingHead, startingHead!);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);

        Hash256? actualSafeHash = chain.BlockTree.SafeHash;
        BlockForRpc blockForRpc = testRpc.EthRpcModule.eth_getBlockByNumber(BlockParameter.Safe).Data!;
        Assert.That(blockForRpc, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(forkchoiceUpdatedResult.Data.PayloadId, Is.EqualTo(null));

            Assert.That(actualSafeHash, Is.Not.Null);
            Assert.That(actualSafeHash, Is.EqualTo(startingHead));

            Assert.That(blockForRpc.Hash, Is.Not.Null);
            Assert.That(blockForRpc.Hash, Is.EqualTo(startingHead));
        }

        AssertExecutionStatusChanged(chain.BlockFinder, newHeadHash!, startingHead, startingHead);
    }


    [Test]
    public async Task forkchoiceUpdatedV1_should_work_with_zero_keccak_as_safe_block()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload executionPayload = await SendNewBlockV1(rpc, chain);

        Hash256 newHeadHash = executionPayload.BlockHash!;
        ForkchoiceStateV1 forkchoiceStateV1 = new(newHeadHash, newHeadHash, Keccak.Zero);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(forkchoiceUpdatedResult.Data.PayloadId, Is.EqualTo(null));

            Hash256 actualHead = chain.BlockTree.HeadHash!;
            Assert.That(actualHead, Is.Not.EqualTo(startingHead));
            Assert.That(actualHead, Is.EqualTo(newHeadHash));
        }
        AssertExecutionStatusChanged(chain.BlockFinder, newHeadHash!, newHeadHash, Keccak.Zero);
    }

    [Test]
    public async Task forkchoiceUpdatedV1_with_zero_hash_keeps_known_safe_and_finalized_blocks([Values] bool zeroSafe)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        TestRpcBlockchain testRpc = await CreateTestRpc(chain);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Hash256 newHeadHash = (await SendNewBlockV1(rpc, chain)).BlockHash!;
        await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(newHeadHash, startingHead, startingHead));

        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(
            new ForkchoiceStateV1(newHeadHash, zeroSafe ? startingHead : Keccak.Zero, zeroSafe ? Keccak.Zero : startingHead));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(testRpc.EthRpcModule.eth_getBlockByNumber(BlockParameter.Safe).Data?.Hash, Is.EqualTo(startingHead));
            Assert.That(testRpc.EthRpcModule.eth_getBlockByNumber(BlockParameter.Finalized).Data?.Hash, Is.EqualTo(startingHead));
        }
    }

    [Test]
    public async Task forkchoiceUpdatedV1_with_no_payload_attributes_should_change_head()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload executionPayload = await SendNewBlockV1(rpc, chain);

        Hash256 newHeadHash = executionPayload.BlockHash!;
        ForkchoiceStateV1 forkchoiceStateV1 = new(newHeadHash, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(forkchoiceUpdatedResult.Data.PayloadId, Is.EqualTo(null));

            Hash256 actualHead = chain.BlockTree.HeadHash!;
            Assert.That(actualHead, Is.Not.EqualTo(startingHead));
            Assert.That(actualHead, Is.EqualTo(newHeadHash));
        }
        AssertExecutionStatusChanged(chain.BlockFinder, newHeadHash, startingHead, startingHead);
    }

    [Test]
    public async Task forkChoiceUpdatedV1_to_unknown_block_is_syncing_and_records_forkchoice([Values] bool zeroFinalized)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 safeHash = chain.BlockTree.HeadHash!;
        if (zeroFinalized) await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(TestItem.KeccakF, TestItem.KeccakF, TestItem.KeccakF));
        ForkchoiceStateV1 forkchoiceStateV1 = new(TestItem.KeccakF, zeroFinalized ? Keccak.Zero : TestItem.KeccakF, safeHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(nameof(PayloadStatus.Syncing).ToUpper())); // ToDo wait for final PostMerge sync
        using (Assert.EnterMultipleScope())
        {
            // The head must not move for an unresolvable forkchoice state, but the finalized/safe hashes
            // are recorded so a node restarted before its first pivot update can recover without a new FCU.
            Assert.That(chain.BlockFinder.HeadHash, Is.Not.EqualTo(TestItem.KeccakF));
            Assert.That(chain.BlockFinder.FinalizedHash, Is.EqualTo(TestItem.KeccakF));
            Assert.That(chain.BlockFinder.SafeHash, Is.EqualTo(safeHash));
        }
    }

    [Test]
    public async Task forkChoiceUpdatedV1_to_unknown_safeBlock_hash_should_fail()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ExecutionPayload executionPayload = await SendNewBlockV1(rpc, chain);

        Hash256 newHeadHash = executionPayload.BlockHash!;
        ForkchoiceStateV1 forkchoiceStateV1 = new(newHeadHash, startingHead, TestItem.KeccakF);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1, null);
        Assert.That(forkchoiceUpdatedResult.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidForkchoiceState));

        Hash256 actualHead = chain.BlockTree.HeadHash!;
        Assert.That(actualHead, Is.Not.EqualTo(newHeadHash));
    }

    [Test]
    public async Task forkChoiceUpdatedV1_no_common_branch_fails()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Block parent = Build.A.Block.WithNumber(2).WithParentHash(TestItem.KeccakA).WithNonce(0).WithDifficulty(0).TestObject;
        Block block = Build.A.Block.WithNumber(3).WithParent(parent).WithNonce(0).WithDifficulty(0).TestObject;

        await rpc.engine_newPayloadV1(ExecutionPayload.Create(parent));

        ForkchoiceStateV1 forkchoiceStateV1 = new(parent.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo("SYNCING"));

        await rpc.engine_newPayloadV1(ExecutionPayload.Create(block));

        ForkchoiceStateV1 forkchoiceStateV11 = new(parent.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult_1 = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV11);
        Assert.That(forkchoiceUpdatedResult_1.Data.PayloadStatus.Status, Is.EqualTo("SYNCING"));

        AssertExecutionStatusNotChanged(chain.BlockFinder, block.Hash!, startingHead, startingHead);
    }

    [Test, NonParallelizable]
    public async Task forkChoiceUpdatedV1_block_still_processing()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(mergeConfig: new MergeConfig()
        {
            NewPayloadBlockProcessingTimeout = 100
        });

        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Block blockTreeHead = chain.BlockTree.Head!;
        Block block = Build.A.Block.WithNumber(blockTreeHead.Number + 1).WithParent(blockTreeHead).WithNonce(0).WithDifficulty(0).TestObject;

        chain.ThrottleBlockProcessor(1000);
        ManualResetEventSlim processingStarted = new(false);
        ((TestBranchProcessorInterceptor)chain.BranchProcessor).ProcessingStarted = processingStarted;

        // Directly enqueue a block to occupy the processor (bypasses the RPC semaphore),
        // ensuring subsequent blocks route through the recovery queue (slow path)
        Block occupyBlock = Build.A.Block.WithNumber(blockTreeHead.Number + 1).WithParent(blockTreeHead)
            .WithNonce(0).WithDifficulty(0).WithStateRoot(blockTreeHead.StateRoot!).TestObject;
        _ = Task.Run(async () => await chain.BlockProcessingQueue.Enqueue(
            occupyBlock, ProcessingOptions.ForceProcessing | ProcessingOptions.DoNotUpdateHead));
        processingStarted.Wait(TimeSpan.FromSeconds(5));

        ResultWrapper<PayloadStatusV1> newPayloadV1 =
            await rpc.engine_newPayloadV1(ExecutionPayload.Create(block));
        Assert.That(newPayloadV1.Data.Status, Is.EqualTo("SYNCING"));

        ForkchoiceStateV1 forkchoiceStateV1 = new(block.Hash!, startingHead, startingHead);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1);
        Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo("SYNCING"));

        AssertExecutionStatusNotChanged(chain.BlockFinder, block.Hash!, startingHead, startingHead);
    }

    /// <summary>
    /// Parks the processing thread between one block's verdict and its commit: the engine handler has been told, the
    /// block is not yet marked processed. Released by <see cref="Release"/> or on dispose, which also unsubscribes.
    /// </summary>
    private sealed class CommitGate : IDisposable
    {
        private readonly IBranchProcessor _branchProcessor;
        private readonly Hash256 _hash;
        private readonly TaskCompletionSource _verdictGiven = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _parked;

        public CommitGate(IBranchProcessor branchProcessor, Hash256 hash)
        {
            _branchProcessor = branchProcessor;
            _hash = hash;
            _branchProcessor.BlockExecuted += OnBlockExecuted;
        }

        /// <summary>Waited for rather than sampled: the processor raises the event to its own subscriber, which
        /// answers the request, before it reaches this one, so the answer can arrive first.</summary>
        public Task VerdictGiven => _verdictGiven.Task;

        public void Release() => _released.TrySetResult();

        public void Dispose()
        {
            Release();
            _branchProcessor.BlockExecuted -= OnBlockExecuted;
        }

        // Only the first copy of the hash parks, so a later copy that executes again goes straight through.
        private void OnBlockExecuted(object? sender, BlockExecutedEventArgs e)
        {
            if (e.Block.Hash != _hash || Interlocked.Exchange(ref _parked, 1) != 0) return;
            _verdictGiven.TrySetResult();
            _released.Task.Wait(TimeSpan.FromSeconds(10));
        }
    }

    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    private static Task EnqueueOffThread(MergeTestBlockchain chain, Block block, ProcessingOptions options) =>
        Task.Run(async () => await chain.BlockProcessingQueue.Enqueue(block, options)).WaitAsync(GateTimeout);

    private static Block Sibling(Block head)
    {
        Block sibling = Build.A.Block.WithNumber(head.Number + 1).WithParent(head).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!)
            .WithExtraData([1]).TestObject;
        return sibling;
    }

    /// <summary>
    /// A payload sent right after its parent was answered VALID, while the parent is still committing, must be
    /// processed once the parent lands - not inserted for beacon sync and answered SYNCING for a parent we have.
    /// </summary>
    [Test, NonParallelizable]
    public async Task newPayloadV1_waits_for_a_parent_still_committing_and_then_processes()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block head = chain.BlockTree.Head!;
        Block parent = Build.A.Block.WithNumber(head.Number + 1).WithParent(head).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;
        Block child = Build.A.Block.WithNumber(parent.Number + 1).WithParent(parent).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;

        using CommitGate parentCommit = new(chain.BranchProcessor, parent.Hash!);

        ResultWrapper<PayloadStatusV1> parentResult = await rpc.engine_newPayloadV1(ExecutionPayload.Create(parent));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parentResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.WasProcessed(parent.Number, parent.Hash!), Is.False, "precondition: the parent is answered but not committed yet");
        }

        Task<ResultWrapper<PayloadStatusV1>> childRequest = rpc.engine_newPayloadV1(ExecutionPayload.Create(child));

        parentCommit.Release();
        ResultWrapper<PayloadStatusV1> childResult = await childRequest;

        Assert.That(childResult.Data.Status, Is.EqualTo(PayloadStatus.Valid), "the child is processed once its parent lands");
        await chain.WaitForCommitted(child.Hash!);
        Assert.That(chain.BlockTree.WasProcessed(child.Number, child.Hash!), Is.True);
    }

    /// <summary>
    /// The child's wait for its parent is for the parent's committing copy, not for every copy of its hash: a second
    /// copy of the parent queued behind another block must not keep the child out of the queue, holding the engine
    /// API's lock, until that block is done.
    /// </summary>
    [Test, NonParallelizable]
    public async Task newPayloadV1_waits_only_for_the_committing_copy_of_its_parent()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig
        {
            NewPayloadBlockProcessingTimeout = 30_000
        });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block head = chain.BlockTree.Head!;
        Block parent = Build.A.Block.WithNumber(head.Number + 1).WithParent(head).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;
        Block child = Build.A.Block.WithNumber(parent.Number + 1).WithParent(parent).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;
        Block sibling = Sibling(head);

        using CommitGate parentCommit = new(chain.BranchProcessor, parent.Hash!);
        using CommitGate siblingCommit = new(chain.BranchProcessor, sibling.Hash!);
        TaskCompletionSource childQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chain.BlockProcessingQueue.BlockAdded += (_, e) => { if (e.Block.Hash == child.Hash) childQueued.TrySetResult(); };

        ResultWrapper<PayloadStatusV1> parentResult = await rpc.engine_newPayloadV1(ExecutionPayload.Create(parent));
        Assert.That(parentResult.Data.Status, Is.EqualTo(PayloadStatus.Valid), "the verdict is answered before the commit");
        await parentCommit.VerdictGiven.WaitAsync(GateTimeout);

        // Each enqueue is awaited before the next, so the second copy of the parent is behind the sibling.
        await EnqueueOffThread(chain, sibling, ProcessingOptions.ForceProcessing | ProcessingOptions.DoNotUpdateHead);
        await EnqueueOffThread(chain, parent, ProcessingOptions.None);

        Task<ResultWrapper<PayloadStatusV1>> childRequest = rpc.engine_newPayloadV1(ExecutionPayload.Create(child));
        parentCommit.Release();
        await siblingCommit.VerdictGiven.WaitAsync(GateTimeout);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await Task.WhenAny(childQueued.Task, Task.Delay(GateTimeout)), Is.SameAs(childQueued.Task), "the child is queued once its parent's committing copy is done");
#pragma warning restore NUnit2045
        Assert.That(chain.BlockProcessingQueue.WaitUntilRemovedAsync(parent.Hash!).IsCompleted, Is.False, "precondition: the second copy of the parent is still queued behind the sibling");

        siblingCommit.Release();
        Assert.That((await childRequest).Data.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    /// <summary>
    /// A payload the recovery queue holds only by hash is read back from the block tree. A read that throws is a
    /// queue failure, not a verdict on the block, so the CL is answered SYNCING and sends the payload again.
    /// </summary>
    [Test]
    public async Task newPayloadV1_answers_syncing_when_a_block_over_the_recovery_limit_fails_to_load()
    {
        FailingReadBlockTree? failingReads = null;
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig { NewPayloadBlockProcessingTimeout = 30_000 },
            configurer: builder => builder.AddDecorator<IBlockTree>((_, inner) => failingReads = new FailingReadBlockTree(inner)));
        ExecutionPayload payload = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressA);
        BlockchainProcessor processor = (BlockchainProcessor)chain.BlockchainProcessor;
        Block head = chain.BlockTree.Head ?? throw new InvalidOperationException("The chain has no head");

        // Occupies the queue, so the payload goes through the recovery queue.
        processor.Pause();
        await EnqueueOffThread(chain, Sibling(head), ProcessingOptions.ForceProcessing | ProcessingOptions.DoNotUpdateHead);
        processor.SoftMaxRecoveryQueueSizeInTx = 0;
        processor.BlockAdded += (_, e) => failingReads?.FailNextRead(e.Block.Hash);
        ConcurrentQueue<(Hash256, ProcessingResult)> removed = new();
        processor.BlockRemoved += (_, e) => removed.Enqueue((e.BlockHash, e.ProcessingResult));

        ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV1(payload);
        await processor.WaitUntilRemovedAsync(payload.BlockHash).AsTask().WaitAsync(GateTimeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.None));
            Assert.That(response.Data?.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(removed, Is.EqualTo(new[] { (payload.BlockHash, ProcessingResult.QueueException) }));
        }
    }

    /// <summary>
    /// The wait is only for a head that has its verdict and is committing. A head queued behind another block has
    /// none yet, so the forkchoice answers SYNCING at once, as it did before the wait existed, rather than after the
    /// block ahead of it and its own processing.
    /// </summary>
    [Test, NonParallelizable]
    public async Task forkChoiceUpdatedV1_does_not_wait_for_a_head_behind_a_backlog()
    {
        // Far above the throttle, so only the head having no verdict can produce a prompt SYNCING.
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig
        {
            NewPayloadBlockProcessingTimeout = 30_000
        });

        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block head = chain.BlockTree.Head!;
        Block block = Build.A.Block.WithNumber(head.Number + 1).WithParent(head).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;
        chain.BlockTree.SuggestBlock(block, BlockTreeSuggestOptions.ForceDontSetAsMain);

        chain.ThrottleBlockProcessor(1000);
        using ManualResetEventSlim processingStarted = new(false);
        ((TestBranchProcessorInterceptor)chain.BranchProcessor).ProcessingStarted = processingStarted;

        // Occupies the processor so the head the forkchoice names is queued behind it without a verdict.
        _ = Task.Run(async () => await chain.BlockProcessingQueue.Enqueue(
            Sibling(head), ProcessingOptions.ForceProcessing | ProcessingOptions.DoNotUpdateHead));
        Assert.That(processingStarted.Wait(GateTimeout), Is.True, "precondition: the occupying block holds the processor");

        // BlockAdded is raised once the head is tracked in flight, which the queue count alone does not show.
        using ManualResetEventSlim headTracked = new(false);
        chain.BlockProcessingQueue.BlockAdded += (_, e) => { if (e.Block.Hash == block.Hash) headTracked.Set(); };
        _ = Task.Run(async () => await chain.BlockProcessingQueue.Enqueue(block, ProcessingOptions.None));
        Assert.That(headTracked.Wait(GateTimeout), Is.True, "precondition: the head is tracked in flight behind the occupying block");

        Task<ResultWrapper<ForkchoiceUpdatedV1Result>> forkchoice =
            rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(block.Hash!, head.Hash!, head.Hash!));

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await Task.WhenAny(forkchoice, Task.Delay(500)), Is.SameAs(forkchoice), "answered before the block ahead of the head is done");
#pragma warning restore NUnit2045
        Assert.That((await forkchoice).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
    }

    /// <summary>
    /// newPayload answers VALID once the block is executed, before it is committed and marked processed. The
    /// forkchoiceUpdated that follows at once must wait for that commit rather than answer SYNCING - also for a commit
    /// slower than a second, which before newPayload answered ahead of the commit was answered VALID - but no longer
    /// than the budget, which is what stops a stuck commit from holding the engine API's lock, and never past half the
    /// lock timeout, however large the budget is configured.
    /// </summary>
    [TestCase(1500, 60_000, true)]
    [TestCase(3000, 300, false)]
    [TestCase(6000, 60_000, false)]
    [NonParallelizable]
    public async Task forkChoiceUpdatedV1_waits_for_the_commit_of_a_block_answered_valid_before_it(int commitHeldMs, int budgetMs, bool committedInBudget)
    {
        // The commit is held on this clock rather than the wall clock, so a stalled runner cannot spend the wait's
        // budget on a commit that is released within it. newPayload's budget gets a clock of its own, never advanced:
        // ManualTimeProvider keeps only its last timer.
        ManualTimeProvider clock = new();
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig { NewPayloadBlockProcessingTimeout = budgetMs },
            configurer: builder => builder
                .UpdateSingleton<NewPayloadHandler>(inner => inner.AddSingleton<TimeProvider>(new ManualTimeProvider()))
                .UpdateSingleton<IForkchoiceUpdatedHandler>(inner => inner.AddSingleton<TimeProvider>(clock)));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block head = chain.BlockTree.Head!;
        Block block = Build.A.Block.WithNumber(head.Number + 1).WithParent(head).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;

        using CommitGate commit = new(chain.BranchProcessor, block.Hash!);

        ResultWrapper<PayloadStatusV1> newPayload = await rpc.engine_newPayloadV1(ExecutionPayload.Create(block));
        Assert.That(newPayload.Data.Status, Is.EqualTo(PayloadStatus.Valid), "the verdict is answered before the commit");
        await commit.VerdictGiven.WaitAsync(GateTimeout);
        Assert.That(chain.BlockTree.WasProcessed(block.Number, block.Hash!), Is.False, "precondition: the block is answered but not committed yet");

        // The call runs synchronously up to its wait for the commit - the engine API's lock is free - so by the
        // time it returns the task it is parked there.
        Task<ResultWrapper<ForkchoiceUpdatedV1Result>> forkchoice = rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(block.Hash!, head.Hash!, head.Hash!));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoice.IsCompleted, Is.False, "precondition: the forkchoice waits for the commit");
            Assert.That(clock.TimerCreated.IsCompleted, Is.True, "precondition: the forkchoice's wait is bounded on the test clock");
        }

        bool waitRunsOut = TimeSpan.FromMilliseconds(commitHeldMs) >= clock.TimerDueTime;
        if (waitRunsOut)
        {
            clock.AdvanceAndFireTimer(clock.TimerDueTime);
            await forkchoice.WaitAsync(GateTimeout);
        }

        commit.Release();
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await forkchoice.WaitAsync(GateTimeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waitRunsOut, Is.EqualTo(!committedInBudget), "a commit slower than the budget must not hold the engine API lock past it");
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(committedInBudget ? PayloadStatus.Valid : PayloadStatus.Syncing));
            if (committedInBudget) Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(block.Hash));
        }
    }

    /// <summary>
    /// A request whose budget ran out before the block reached the tree still queues it once it is suggested, so the
    /// SYNCING it answers is followed by the block being processed rather than by nothing until the CL re-sends.
    /// That holds also when the tree is not accepting blocks yet and the suggest completes only after the answer.
    /// </summary>
    /// <remarks>
    /// Only <paramref name="suggestPending"/> exercises a suggest that outlives the budget; otherwise the suggest
    /// completes at once and the case covers a block queued as usual under a zero budget.
    /// </remarks>
    [Test, NonParallelizable]
    public async Task newPayloadV1_out_of_budget_still_processes_the_suggested_block([Values] bool suggestPending)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig { NewPayloadBlockProcessingTimeout = 0 });
        BlockTree blockTree = (BlockTree)chain.BlockTree;
        Block head = blockTree.Head!;
        Block block = Build.A.Block.WithNumber(head.Number + 1).WithParent(head).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;

        TaskCompletionSource processingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<BlockRemovedEventArgs> blockRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnBlockRemoved(object? sender, BlockRemovedEventArgs e)
        {
            if (e.BlockHash == block.Hash) blockRemoved.TrySetResult(e);
        }

        ((TestBranchProcessorInterceptor)chain.BranchProcessor).ProcessingRelease = processingRelease.Task;
        chain.BlockProcessingQueue.BlockRemoved += OnBlockRemoved;
        try
        {
            try
            {
                if (suggestPending) blockTree.BlockAcceptingNewBlocks();
                ResultWrapper<PayloadStatusV1> response = await chain.EngineRpcModule.engine_newPayloadV1(ExecutionPayload.Create(block));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(response.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
                    Assert.That(IsMarkedProcessed(), Is.False, "processing is held until after the answer");
                }
            }
            finally
            {
                processingRelease.TrySetResult();
                if (suggestPending) blockTree.ReleaseAcceptingNewBlocks();
            }

            // A suggested header can be visible before its chain level; removal follows the commit.
            BlockRemovedEventArgs removed = await blockRemoved.Task.WaitAsync(GateTimeout);
#pragma warning disable NUnit2045 // Processing must succeed before checking the committed chain level.
            Assert.That(removed.ProcessingResult, Is.EqualTo(ProcessingResult.Success), $"{removed.Message} {removed.Exception}");
#pragma warning restore NUnit2045
            Assert.That(blockTree.WasProcessed(block.Number, block.Hash!), Is.True);
        }
        finally
        {
            chain.BlockProcessingQueue.BlockRemoved -= OnBlockRemoved;
        }

        // A suggest still in flight has already published the header, but not yet the chain level the flag is on.
        bool IsMarkedProcessed() => blockTree.GetInfo(block.Number, block.Hash!).Info is { WasProcessed: true };
    }

    /// <summary>
    /// The wait is for the copy of the head that is committing, not for every block queued behind it: neither an
    /// unrelated block nor another copy of the head, which sync can queue, delays that commit. Waiting for the last
    /// copy instead would hold the engine API's lock for as long as the blocks ahead of that copy take.
    /// </summary>
    [Test, NonParallelizable]
    public async Task forkChoiceUpdatedV1_waits_only_for_the_committing_copy_of_the_head()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig
        {
            NewPayloadBlockProcessingTimeout = 30_000
        });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block head = chain.BlockTree.Head!;
        Block block = Build.A.Block.WithNumber(head.Number + 1).WithParent(head).WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;
        Block sibling = Sibling(head);

        // The head parks between its verdict and its commit; the sibling queued behind it then parks in turn, which
        // keeps the second copy of the head queued behind the sibling.
        using CommitGate headCommit = new(chain.BranchProcessor, block.Hash!);
        using CommitGate siblingCommit = new(chain.BranchProcessor, sibling.Hash!);

        ResultWrapper<PayloadStatusV1> newPayload = await rpc.engine_newPayloadV1(ExecutionPayload.Create(block));
        Assert.That(newPayload.Data.Status, Is.EqualTo(PayloadStatus.Valid), "the verdict is answered before the commit");
        await headCommit.VerdictGiven.WaitAsync(GateTimeout);

        // Each enqueue is awaited before the next, so the second copy of the head is behind the sibling.
        await EnqueueOffThread(chain, sibling, ProcessingOptions.ForceProcessing | ProcessingOptions.DoNotUpdateHead);
        await EnqueueOffThread(chain, block, ProcessingOptions.None);

        Task<ResultWrapper<ForkchoiceUpdatedV1Result>> forkchoice = rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(block.Hash!, head.Hash!, head.Hash!));
        Assert.That(forkchoice.IsCompleted, Is.False, "precondition: the forkchoice waits for the commit");

        headCommit.Release();
        await siblingCommit.VerdictGiven.WaitAsync(GateTimeout);

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That(await Task.WhenAny(forkchoice, Task.Delay(GateTimeout)), Is.SameAs(forkchoice), "answered once the committing copy is done, with the second copy still queued");
#pragma warning restore NUnit2045
        Assert.That(chain.BlockProcessingQueue.WaitUntilRemovedAsync(block.Hash!).IsCompleted, Is.False, "precondition: the second copy of the head is still queued behind the sibling");
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await forkchoice;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(block.Hash));
        }
    }

    [Test, NonParallelizable]
    public async Task AlreadyKnown_not_cached_block_should_return_valid()
    {
        // Disable the latestBlocks cache so the second b5 submission below routes
        // through the AddBlockResult.AlreadyKnown branch (what the test name asserts)
        // rather than a cache hit.
        using MergeTestBlockchain? chain = await CreateBlockchain(mergeConfig: new MergeConfig()
        {
            NewPayloadCacheSize = 0
        });

        IEngineRpcModule? rpc = chain.EngineRpcModule;
        Block? head = chain.BlockTree.Head!;

        Block? b4 = Build.A.Block
            .WithNumber(head.Number + 1)
            .WithParent(head)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithStateRoot(head.StateRoot!)
            .WithBeneficiary(Build.An.Address.TestObject)
            .TestObject;

        Assert.That((await rpc.engine_newPayloadV1(ExecutionPayload.Create(b4))).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        Block? b5 = Build.A.Block
            .WithNumber(b4.Number + 1)
            .WithParent(b4)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithStateRoot(b4.StateRoot!)
            .TestObject;

        Assert.That((await rpc.engine_newPayloadV1(ExecutionPayload.Create(b5))).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        Assert.That((await rpc.engine_newPayloadV1(ExecutionPayload.Create(b5))).Data.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    [Test, NonParallelizable]
    public async Task Invalid_block_on_processing_wont_be_accepted_if_sent_twice_in_a_row_when_block_processing_queue_is_not_empty()
    {
        using MergeTestBlockchain? chain = await CreateBlockchain(mergeConfig: new MergeConfig()
        {
            NewPayloadBlockProcessingTimeout = 100
        });

        IEngineRpcModule? rpc = chain.EngineRpcModule;
        Block? head = chain.BlockTree.Head!;

        // make sure AddressA has enough balance to send tx
        Assert.That(chain.ReadOnlyState.GetBalance(TestItem.AddressA), Is.GreaterThan(UInt256.One));

        // block is an invalid block, but it is impossible to detect until we process it.
        // it is invalid because after you process its transactions, the root of the state trie
        // doesn't match the state root in the block
        Block? block = Build.A.Block
            .WithNumber(head.Number + 1)
            .WithParent(head)
            .WithNonce(0)
            .WithDifficulty(0)
            .WithTransactions(
                Build.A.Transaction
                    .WithTo(TestItem.AddressD)
                    .WithValue(100.GWei)
                    .SignedAndResolved(TestItem.PrivateKeyA)
                    .TestObject
            )
            .WithGasUsed(21000)
            .WithStateRoot(head.StateRoot!) // after processing transaction, this state root is wrong
            .TestObject;

        chain.ThrottleBlockProcessor(1000); // throttle the block processor enough so that the block processing queue is never empty
        ManualResetEventSlim processingStarted = new(false);
        ((TestBranchProcessorInterceptor)chain.BranchProcessor).ProcessingStarted = processingStarted;

        // Directly enqueue a block to occupy the processor (bypasses the RPC semaphore),
        // ensuring subsequent blocks route through the recovery queue (slow path)
        Block occupyBlock = Build.A.Block.WithNumber(head.Number + 1).WithParent(head)
            .WithNonce(0).WithDifficulty(0).WithStateRoot(head.StateRoot!).TestObject;
        _ = Task.Run(async () => await chain.BlockProcessingQueue.Enqueue(
            occupyBlock, ProcessingOptions.ForceProcessing | ProcessingOptions.DoNotUpdateHead));
        processingStarted.Wait(TimeSpan.FromSeconds(5));

        Assert.That((await rpc.engine_newPayloadV1(ExecutionPayload.Create(block))).Data.Status, Is.EqualTo(PayloadStatus.Syncing));
        Assert.That((await rpc.engine_newPayloadV1(ExecutionPayload.Create(block))).Data.Status, Is.AnyOf(PayloadStatus.Syncing));
    }

    [Test]
    public async Task forkchoiceUpdatedV1_should_change_head_when_all_parameters_are_the_newHeadHash()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload executionPayload = await SendNewBlockV1(rpc, chain);
        Hash256 newHeadHash = executionPayload.BlockHash!;
        ForkchoiceStateV1 forkchoiceStateV1 = new(newHeadHash, newHeadHash, newHeadHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult =
            await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1, null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkchoiceUpdatedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(forkchoiceUpdatedResult.Data.PayloadId, Is.EqualTo(null));
        }
        AssertExecutionStatusChanged(chain.BlockFinder, newHeadHash, newHeadHash, newHeadHash);
    }

    [Test]
    public async Task Can_transition_from_PoW_chain()
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "1000001" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        // adding PoW block
        await chain.AddBlockThroughPoW();

        // creating PoS block
        Block? head = chain.BlockTree.Head;
        ExecutionPayload executionPayload = await SendNewBlockV1(rpc, chain);
        await rpc.engine_forkchoiceUpdatedV1(
            new ForkchoiceStateV1(executionPayload.BlockHash, executionPayload.BlockHash, executionPayload.BlockHash));
        Assert.That(chain.BlockTree.Head!.Number, Is.EqualTo(2));
    }

    [Test]
    public async Task executePayloadV1_should_not_accept_blocks_with_incorrect_ttd([Values(null, 1000000000, 1000001)] long? terminalTotalDifficulty)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig()
        {
            TerminalTotalDifficulty = $"{terminalTotalDifficulty}"
        });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload executionPayload = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD);
        ResultWrapper<PayloadStatusV1> resultWrapper = await rpc.engine_newPayloadV1(executionPayload);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resultWrapper.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(resultWrapper.Data.LatestValidHash, Is.EqualTo(Keccak.Zero));
        }
    }

    [Test]
    public async Task forkchoiceUpdatedV1_should_not_accept_blocks_with_incorrect_ttd([Values(null, 1000000000, 1000001)] long? terminalTotalDifficulty)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig()
        {
            TerminalTotalDifficulty = $"{terminalTotalDifficulty}"
        });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 blockHash = chain.BlockTree.HeadHash!;
        ResultWrapper<ForkchoiceUpdatedV1Result> resultWrapper = await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(blockHash, blockHash, blockHash), null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resultWrapper.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(resultWrapper.Data.PayloadStatus.LatestValidHash, Is.EqualTo(Keccak.Zero));
        }
    }

    [CancelAfter(30000)]
    public async Task executePayloadV1_on_top_of_terminal_block(CancellationToken cancellationToken)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig()
        {
            TerminalTotalDifficulty = $"{1900000}"
        });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        Block newBlock = BuildNewBlock(chain.BlockTree.Head!).TestObject;
        newBlock.CalculateHash();

        Block oneMoreTerminalBlock = BuildOneMoreTerminalBlock(chain.BlockTree.Head!).TestObject;
        oneMoreTerminalBlock.CalculateHash();

        using SemaphoreSlim bestBlockProcessed = new(0);
        chain.BlockTree.NewHeadBlock += (s, e) =>
        {
            if (e.Block.Hash == newBlock!.Hash)
                bestBlockProcessed.Release(1);
        };
        await chain.BlockTree.SuggestBlockAsync(newBlock);
        await bestBlockProcessed.WaitAsync(cancellationToken);

        await chain.BlockTree.SuggestBlockAsync(oneMoreTerminalBlock);

        Block firstPoSBlock = Build.A.Block.WithParent(oneMoreTerminalBlock).
            WithNumber(oneMoreTerminalBlock.Number + 1)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .WithDifficulty(0).WithNonce(0).TestObject;
        firstPoSBlock.CalculateHash();
        ExecutionPayload executionPayload = ExecutionPayload.Create(firstPoSBlock);
        ResultWrapper<PayloadStatusV1> resultWrapper = await rpc.engine_newPayloadV1(executionPayload);
#pragma warning disable NUnit2045 // Valid payload acceptance is required before constructing the expected payload from the best suggested body.
        Assert.That(resultWrapper.Data.Status, Is.EqualTo(PayloadStatus.Valid));
#pragma warning restore NUnit2045
        Assert.That(JToken.Parse(chain.JsonSerializer.Serialize(ExecutionPayload.Create(chain.BlockTree.BestSuggestedBody!))), Is.EqualTo(JToken.Parse(chain.JsonSerializer.Serialize(executionPayload))).Using(JToken.EqualityComparer));
    }

    [CancelAfter(30000)]
    public async Task executePayloadV1_on_top_of_not_processed_invalid_terminal_block(CancellationToken cancellationToken)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig()
        {
            TerminalTotalDifficulty = $"{1900000}"
        });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        Block newBlock = BuildNewBlock(chain.BlockTree.Head!).TestObject;
        newBlock.CalculateHash();

        Block oneMoreTerminalBlock = BuildOneMoreTerminalBlock(chain.BlockTree.Head!, correctStateRoot: false).TestObject;
        oneMoreTerminalBlock.CalculateHash();

        using SemaphoreSlim bestBlockProcessed = new(0);
        chain.BlockTree.NewHeadBlock += (s, e) =>
        {
            if (e.Block.Hash == newBlock!.Hash)
                bestBlockProcessed.Release(1);
        };
        await chain.BlockTree.SuggestBlockAsync(newBlock);
        await bestBlockProcessed.WaitAsync(cancellationToken);

        await chain.BlockTree.SuggestBlockAsync(oneMoreTerminalBlock);

        Block firstPoSBlock = Build.A.Block.WithParent(oneMoreTerminalBlock).
            WithNumber(oneMoreTerminalBlock.Number + 1)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .WithDifficulty(0).WithNonce(0).TestObject;
        firstPoSBlock.CalculateHash();
        ExecutionPayload executionPayload = ExecutionPayload.Create(firstPoSBlock);
        ResultWrapper<PayloadStatusV1> resultWrapper = await rpc.engine_newPayloadV1(executionPayload);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resultWrapper.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(resultWrapper.Data.LatestValidHash, Is.EqualTo(Keccak.Zero));
        }
    }

    [Test]
    public async Task executePayloadV1_accepts_first_block()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload executionPayload = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD);
        ResultWrapper<PayloadStatusV1> resultWrapper = await rpc.engine_newPayloadV1(executionPayload);
#pragma warning disable NUnit2045 // Valid payload acceptance is required before constructing the expected payload from the best suggested body.
        Assert.That(resultWrapper.Data.Status, Is.EqualTo(PayloadStatus.Valid));
#pragma warning restore NUnit2045
        Assert.That(JToken.Parse(chain.JsonSerializer.Serialize(ExecutionPayload.Create(chain.BlockTree.BestSuggestedBody!))), Is.EqualTo(JToken.Parse(chain.JsonSerializer.Serialize(executionPayload))).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task executePayloadV1_start_sync_if_parent_has_no_state()
    {
        IStateReader mockedStateReader = Substitute.For<IStateReader>();

        using MergeTestBlockchain chain = await CreateBlockchain(configurer: builder => builder
            .UpdateSingleton<NewPayloadHandler>(innerBuilder => innerBuilder
                .AddSingleton<IStateReader>(mockedStateReader)));

        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload parent = CreateParentBlockRequestOnHead(chain.BlockTree);
        mockedStateReader.HasStateForBlock(Arg.Any<BlockHeader?>()).Returns(false);

        ExecutionPayload executionPayload = await CreateBlockRequest(chain, parent, TestItem.AddressD);
        ResultWrapper<PayloadStatusV1> resultWrapper = await rpc.engine_newPayloadV1(executionPayload);
        Assert.That(resultWrapper.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
    }

    [Test]
    public async Task executePayloadV1_calculate_hash_for_cached_blocks()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload executionPayload = await CreateBlockRequest(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree),
            TestItem.AddressD);
        ResultWrapper<PayloadStatusV1> resultWrapper = await rpc.engine_newPayloadV1(executionPayload);
        Assert.That(resultWrapper.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        ResultWrapper<PayloadStatusV1>
            resultWrapper2 = await rpc.engine_newPayloadV1(executionPayload);
        Assert.That(resultWrapper2.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        executionPayload.ParentHash = executionPayload.BlockHash!;
        ResultWrapper<PayloadStatusV1> invalidBlockRequest = await rpc.engine_newPayloadV1(executionPayload);
        Assert.That(invalidBlockRequest.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
    }

    [TestCase(30)]
    public async Task can_progress_chain_one_by_one_v1(int count)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 lastHash = (await ProduceBranchV1(rpc, chain, count, CreateParentBlockRequestOnHead(chain.BlockTree), true))
            .LastOrDefault()?.BlockHash ?? Keccak.Zero;
        Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(lastHash));
        Block? last = RunForAllBlocksInBranch(chain.BlockTree, chain.BlockTree.HeadHash, static b => b.IsGenesis, true);
        Assert.That(last, Is.Not.Null);
        Assert.That(last!.IsGenesis, Is.True);
    }

    [Test]
    public async Task forkchoiceUpdatedV1_can_reorganize_to_last_block()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;

        async Task CanReorganizeToBlock(ExecutionPayload block, MergeTestBlockchain testChain)
        {
            ForkchoiceStateV1 forkchoiceStateV1 = new(block.BlockHash, block.BlockHash, block.BlockHash);
            ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1, null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
                Assert.That(result.Data.PayloadId, Is.EqualTo(null));
                Assert.That(testChain.BlockTree.HeadHash, Is.EqualTo(block.BlockHash));
                Assert.That(testChain.BlockTree.Head!.Number, Is.EqualTo(block.BlockNumber));
            }
        }

        async Task CanReorganizeToLastBlock(MergeTestBlockchain testChain,
            params IReadOnlyList<ExecutionPayload>[] branches)
        {
            foreach (IReadOnlyList<ExecutionPayload>? branch in branches)
            {
                await CanReorganizeToBlock(branch.Last(), testChain);
            }
        }

        IReadOnlyList<ExecutionPayload> branch1 = await ProduceBranchV1(rpc, chain, 10, CreateParentBlockRequestOnHead(chain.BlockTree), true);
        // setHead: false - sibling production here only builds alternative payloads; the reorg
        // assertions below exercise forkchoice updates explicitly.
        IReadOnlyList<ExecutionPayload> branch2 = await ProduceBranchV1(rpc, chain, 6, branch1[3], setHead: false, TestItem.KeccakC);

        await CanReorganizeToLastBlock(chain, branch1, branch2);
    }

    [Test]
    public async Task forkchoiceUpdatedV1_head_block_after_reorg()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;

        async Task CanReorganizeToBlock(ExecutionPayload block, MergeTestBlockchain testChain)
        {
            ForkchoiceStateV1 forkchoiceStateV1 = new(block.BlockHash, block.BlockHash, block.BlockHash);
            ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(forkchoiceStateV1, null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
                Assert.That(result.Data.PayloadId, Is.EqualTo(null));
                Assert.That(testChain.BlockTree.HeadHash, Is.EqualTo(block.BlockHash));
                Assert.That(testChain.BlockTree.Head!.Number, Is.EqualTo(block.BlockNumber));
            }
        }

        IReadOnlyList<ExecutionPayload> branch1 = await ProduceBranchV1(rpc, chain, 10, CreateParentBlockRequestOnHead(chain.BlockTree), true);
        // setHead=false on the sibling branch — see comment in forkchoiceUpdatedV1_can_reorganize_to_last_block.
        IReadOnlyList<ExecutionPayload> branch2 = await ProduceBranchV1(rpc, chain, 6, branch1[3], setHead: false, TestItem.KeccakC);

        await CanReorganizeToBlock(branch2.Last(), chain);
    }

    [Test]
    public async Task newPayloadV1_should_return_accepted_for_side_branch()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload executionPayload = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressD);
        ResultWrapper<PayloadStatusV1> resultWrapper = await rpc.engine_newPayloadV1(executionPayload);
        Assert.That(resultWrapper.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        ForkchoiceStateV1 forkChoiceUpdatedRequest = new(executionPayload.BlockHash, executionPayload.BlockHash, executionPayload.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcu1 = (await rpc.engine_forkchoiceUpdatedV1(forkChoiceUpdatedRequest,
            new PayloadAttributes()
            {
                PrevRandao = TestItem.KeccakA,
                SuggestedFeeRecipient = Address.Zero,
                Timestamp = executionPayload.Timestamp + 1
            }));
        await rpc.engine_getPayloadV1(Bytes.FromHexString(fcu1.Data.PayloadId!));
    }

    [Test]
    public async Task executePayloadV1_processes_passed_transactions([Values] bool moveHead)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        IReadOnlyList<ExecutionPayload> branch = await ProduceBranchV1(rpc, chain, 8, CreateParentBlockRequestOnHead(chain.BlockTree), moveHead);

        foreach (ExecutionPayload block in branch)
        {
            uint count = 10;
            ExecutionPayload executePayloadRequest = await CreateBlockRequest(chain, block, TestItem.AddressA);
            PrivateKey from = TestItem.PrivateKeyB;
            Address to = TestItem.AddressD;
            (_, UInt256 toBalanceAfter) = AddTransactions(chain, executePayloadRequest, from, to, count, 1, out BlockHeader? parentHeader);

            executePayloadRequest.GasUsed = GasCostOf.Transaction * count;
            executePayloadRequest.StateRoot = new Hash256("0x3d2e3ced6da0d1e94e65894dc091190480f045647610ef614e1cab4241ca66e0");
            executePayloadRequest.ReceiptsRoot = new Hash256("0xb34a29e4a30ab5d32fdbc0292a97ac1cf1028c085f538dec2d91d91c6d0b0562");
            TryCalculateHash(executePayloadRequest, out Hash256? hash);
            executePayloadRequest.BlockHash = hash;
            ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(executePayloadRequest);
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            await chain.WaitForCommitted(executePayloadRequest.BlockHash);

            BlockHeader? payloadBlock = chain.BlockFinder.FindHeader(executePayloadRequest.BlockHash);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.StateReader.HasStateForBlock(payloadBlock), Is.True);
                Assert.That(chain.StateReader.GetBalance(payloadBlock, to), Is.EqualTo(toBalanceAfter));
            }
            if (moveHead)
            {
                ForkchoiceStateV1 forkChoiceUpdatedRequest = new(executePayloadRequest.BlockHash, executePayloadRequest.BlockHash, executePayloadRequest.BlockHash);
                await rpc.engine_forkchoiceUpdatedV1(forkChoiceUpdatedRequest);
                Assert.That(chain.ReadOnlyState.StateRoot, Is.EqualTo(executePayloadRequest.StateRoot));
                Assert.That(chain.ReadOnlyState.StateRoot, Is.Not.EqualTo(parentHeader.StateRoot!));
            }
        }
    }

    [Test]
    public async Task executePayloadV1_transactions_produce_receipts()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        IReadOnlyList<ExecutionPayload> branch = await ProduceBranchV1(rpc, chain, 1, CreateParentBlockRequestOnHead(chain.BlockTree), false);

        foreach (ExecutionPayload block in branch)
        {
            uint count = 10;
            ExecutionPayload executionPayload = await CreateBlockRequest(chain, block, TestItem.AddressA);
            PrivateKey from = TestItem.PrivateKeyB;
            Address to = TestItem.AddressD;
            (UInt256 fromBalanceAfterValue, UInt256 toBalanceAfter) = AddTransactions(chain, executionPayload, from, to, count, 1, out _);
            // Every transfer pays 1 GWei per gas: BuildTransactions sets both fee caps to 1 GWei.
            UInt256 gasFees = GasCostOf.Transaction * count * 1.GWei;

            executionPayload.GasUsed = GasCostOf.Transaction * count;
            executionPayload.StateRoot =
                new Hash256("0x3d2e3ced6da0d1e94e65894dc091190480f045647610ef614e1cab4241ca66e0");
            executionPayload.ReceiptsRoot =
                new Hash256("0xb34a29e4a30ab5d32fdbc0292a97ac1cf1028c085f538dec2d91d91c6d0b0562");
            TryCalculateHash(executionPayload, out Hash256 hash);
            executionPayload.BlockHash = hash;
            ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(executionPayload);
            await chain.WaitForCommitted(executionPayload.BlockHash);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));

                BlockHeader? payloadBlock = chain.BlockFinder.FindHeader(executionPayload.BlockHash);
                Assert.That(chain.StateReader.HasStateForBlock(payloadBlock), Is.True);

                UInt256 fromBalanceAfter = chain.StateReader.GetBalance(payloadBlock, from.Address);
                Assert.That(fromBalanceAfter, Is.EqualTo(fromBalanceAfterValue - gasFees));
                Assert.That(chain.StateReader.GetBalance(payloadBlock, to), Is.EqualTo(toBalanceAfter));
                Block findBlock = chain.BlockTree.FindBlock(executionPayload.BlockHash, BlockTreeLookupOptions.None)!;
                TxReceipt[]? receipts = chain.ReceiptStorage.Get(findBlock);
                Assert.That(findBlock.Transactions.Select(static t => t.Hash), Is.EqualTo(receipts.Select(static r => r.TxHash)));
            }
        }
    }

    [Test]
    public async Task ExecutionPayloadV1_set_and_get_transactions_roundtrip()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        uint count = 3;
        int value = 10;
        Address recipient = TestItem.AddressD;
        PrivateKey sender = TestItem.PrivateKeyB;

        Transaction[] transfers =
            BuildTransactions(chain, startingHead, sender, recipient, count, value, out _, out _);
        // Non-empty calldata, so a decoder that drops it cannot pass the comparison below.
        Transaction withCalldata = Build.A.Transaction
            .WithNonce(transfers[^1].Nonce + 1)
            .WithTo(recipient)
            .WithValue(value.GWei)
            .WithData([0x01, 0x02, 0x03])
            .WithType(TxType.EIP1559)
            .WithGasPrice(1.GWei)
            .WithMaxFeePerGasIfSupports1559(1.GWei)
            .WithChainId(chain.SpecProvider.ChainId)
            .SignedAndResolved(sender).TestObject;
        Transaction[] txsSource = [.. transfers, withCalldata];

        ExecutionPayload executionPayload = new();
        executionPayload.SetTransactions(txsSource);

        // SetTransactions keeps the array it was given, so decode from a payload that holds only the encodings.
        ExecutionPayload decodingPayload = new() { Transactions = executionPayload.Transactions };
        Transaction[] txsReceived = decodingPayload.TryGetTransactions().Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(executionPayload.TryGetTransactions().Data, Is.EqualTo(txsSource).UsingTransactionComparer(
                nameof(Transaction.SenderAddress)), "the payload that was set");
            Assert.That(txsReceived, Is.Not.SameAs(txsSource));
            Assert.That(txsReceived, Is.EqualTo(txsSource).UsingTransactionComparer(
                nameof(Transaction.SenderAddress)));
        }
    }

    [Test]
    public async Task payloadV1_no_suggestedFeeRecipient_in_config()
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        ulong timestamp = Timestamper.UnixTime.Seconds;
        Hash256 random = Keccak.Zero;
        Address feeRecipient = TestItem.AddressC;
        string payloadId = rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
                new PayloadAttributes { Timestamp = timestamp, SuggestedFeeRecipient = feeRecipient, PrevRandao = random }).Result.Data
            .PayloadId!;
        Assert.That((await rpc.engine_getPayloadV1(Bytes.FromHexString(payloadId))).Data!.FeeRecipient, Is.EqualTo(TestItem.AddressC));
    }

    [TestCase(0, "0x0000000000000000000000000000000000000000000000000000000000000000")]
    [TestCase(1000001, "0x191dc9697d77129ee5b6f6d57074d2c854a38129913e3fdd3d9f0ebc930503a6")]
    public async Task exchangeTransitionConfiguration_return_expected_results(long clTtd, string terminalBlockHash)
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "1000001", TerminalBlockHash = new Hash256("0x191dc9697d77129ee5b6f6d57074d2c854a38129913e3fdd3d9f0ebc930503a6").ToString(true), TerminalBlockNumber = 1 });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        TransitionConfigurationV1 result = rpc.engine_exchangeTransitionConfigurationV1(new TransitionConfigurationV1()
        {
            TerminalBlockNumber = 0,
            TerminalBlockHash = new Hash256(terminalBlockHash),
            TerminalTotalDifficulty = (UInt256)clTtd
        }).Data;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TerminalTotalDifficulty, Is.EqualTo((UInt256)1000001));
            Assert.That(result.TerminalBlockNumber, Is.EqualTo(1));
            Assert.That(result.TerminalBlockHash.ToString(), Is.EqualTo("0x191dc9697d77129ee5b6f6d57074d2c854a38129913e3fdd3d9f0ebc930503a6"));
        }
    }

    [TestCase(0, "0x0000000000000000000000000000000000000000000000000000000000000000")]
    [TestCase(1000001, "0x191dc9697d77129ee5b6f6d57074d2c854a38129913e3fdd3d9f0ebc930503a6")]
    public async Task exchangeTransitionConfiguration_return_with_empty_Nethermind_configuration(long clTtd, string terminalBlockHash)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(configurer: builder => builder
            .AddDecorator<IMergeConfig>((ctx, mergeConfig) =>
            {
                mergeConfig.TerminalTotalDifficulty = null; // Clear default test config that set a TTD
                return mergeConfig;
            }));
        IEngineRpcModule rpc = chain.EngineRpcModule;

        TransitionConfigurationV1 result = rpc.engine_exchangeTransitionConfigurationV1(new TransitionConfigurationV1()
        {
            TerminalBlockNumber = 0,
            TerminalBlockHash = new Hash256(terminalBlockHash),
            TerminalTotalDifficulty = (UInt256)clTtd
        }).Data;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TerminalTotalDifficulty, Is.EqualTo(UInt256.Parse("115792089237316195423570985008687907853269984665640564039457584007913129638912")));
            Assert.That(result.TerminalBlockNumber, Is.EqualTo(0));
            Assert.That(result.TerminalBlockHash.ToString(), Is.EqualTo("0x0000000000000000000000000000000000000000000000000000000000000000"));
        }
    }

    private async Task<ExecutionPayload> SendNewBlockV1(IEngineRpcModule rpc, MergeTestBlockchain chain)
    {
        ExecutionPayload executionPayload = await CreateBlockRequest(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree),
            TestItem.AddressD);
        ResultWrapper<PayloadStatusV1> executePayloadResult =
            await rpc.engine_newPayloadV1(executionPayload);
        Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        return executionPayload;
    }

    private async Task<ExecutionPayload> BuildAndSendNewBlockV1(IEngineRpcModule rpc, MergeTestBlockchain chain, bool waitForBlockImprovement)
    {
        Hash256 head = chain.BlockTree.HeadHash!;
        ulong timestamp = Timestamper.UnixTime.Seconds;
        Hash256 random = Keccak.Zero;
        Address feeRecipient = Address.Zero;
        ExecutionPayload executionPayload = await BuildAndGetPayloadResult(rpc, chain, head,
            Keccak.Zero, head, timestamp, random, feeRecipient, waitForBlockImprovement);
        ResultWrapper<PayloadStatusV1> executePayloadResult =
            await rpc.engine_newPayloadV1(executionPayload);
        Assert.That(executePayloadResult.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        return executionPayload;
    }


    [Test]
    public async Task repeat_the_same_payload_after_fcu_should_return_valid_and_be_ignored()
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        // Correct new payload
        ExecutionPayload executionPayloadV11 = await CreateBlockRequest(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree),
            TestItem.AddressA);
        ResultWrapper<PayloadStatusV1> newPayloadResult1 = await rpc.engine_newPayloadV1(executionPayloadV11);
        Assert.That(newPayloadResult1.Data.Status, Is.EqualTo(PayloadStatus.Valid));

        // Fork choice updated with first np hash
        ForkchoiceStateV1 forkChoiceState1 = new(executionPayloadV11.BlockHash,
            executionPayloadV11.BlockHash,
            executionPayloadV11.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult1 =
            await rpc.engine_forkchoiceUpdatedV1(forkChoiceState1);
        Assert.That(forkchoiceUpdatedResult1.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        ResultWrapper<PayloadStatusV1> newPayloadResult2 = await rpc.engine_newPayloadV1(executionPayloadV11);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(newPayloadResult2.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(newPayloadResult2.Data.LatestValidHash, Is.EqualTo(executionPayloadV11.BlockHash));
        }
    }

    [Test]
    public async Task payloadV1_invalid_parent_hash()
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        // Correct new payload
        ExecutionPayload executionPayloadV11 = await CreateBlockRequest(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree),
            TestItem.AddressA);
        ResultWrapper<PayloadStatusV1> newPayloadResult1 = await rpc.engine_newPayloadV1(executionPayloadV11);
        Assert.That(newPayloadResult1.Data.Status, Is.EqualTo(PayloadStatus.Valid));

        // Fork choice updated with first np hash
        ForkchoiceStateV1 forkChoiceState1 = new(executionPayloadV11.BlockHash, executionPayloadV11.BlockHash,
            executionPayloadV11.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult1 = await rpc.engine_forkchoiceUpdatedV1(forkChoiceState1);
        Assert.That(forkchoiceUpdatedResult1.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        // New payload unknown parent hash
        ExecutionPayload executionPayloadV12A = await CreateBlockRequest(chain, executionPayloadV11, TestItem.AddressA);
        executionPayloadV12A.ParentHash = TestItem.KeccakB;
        TryCalculateHash(executionPayloadV12A, out Hash256? hash);
        executionPayloadV12A.BlockHash = hash;
        ResultWrapper<PayloadStatusV1> newPayloadResult2A = await rpc.engine_newPayloadV1(executionPayloadV12A);
        Assert.That(newPayloadResult2A.Data.Status, Is.EqualTo(PayloadStatus.Syncing));

        // Fork choice updated with unknown parent hash
        ForkchoiceStateV1 forkChoiceState2A = new(executionPayloadV12A.BlockHash,
            executionPayloadV12A.BlockHash,
            executionPayloadV12A.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult2A = await rpc.engine_forkchoiceUpdatedV1(forkChoiceState2A);
        Assert.That(forkchoiceUpdatedResult2A.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));

        // New payload with correct parent hash
        ExecutionPayload executionPayloadV12B = await CreateBlockRequest(chain, executionPayloadV11, TestItem.AddressA);
        ResultWrapper<PayloadStatusV1> newPayloadResult2B = await rpc.engine_newPayloadV1(executionPayloadV12B);
        Assert.That(newPayloadResult2B.Data.Status, Is.EqualTo(PayloadStatus.Valid));

        // Fork choice updated with correct parent hash
        ForkchoiceStateV1 forkChoiceState2B = new(executionPayloadV12B.BlockHash, executionPayloadV12B.BlockHash,
            executionPayloadV12B.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult2B = await rpc.engine_forkchoiceUpdatedV1(forkChoiceState2B);
        Assert.That(forkchoiceUpdatedResult2B.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        // New payload unknown parent hash
        ExecutionPayload executionPayloadV13A = await CreateBlockRequest(chain, executionPayloadV12A, TestItem.AddressA);
        ResultWrapper<PayloadStatusV1> newPayloadResult3A = await rpc.engine_newPayloadV1(executionPayloadV13A);
        Assert.That(newPayloadResult3A.Data.Status, Is.EqualTo(PayloadStatus.Syncing));

        // Fork choice updated with unknown parent hash
        ForkchoiceStateV1 forkChoiceState3A = new(executionPayloadV13A.BlockHash,
            executionPayloadV13A.BlockHash,
            executionPayloadV13A.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult3A = await rpc.engine_forkchoiceUpdatedV1(forkChoiceState3A);
        Assert.That(forkchoiceUpdatedResult3A.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));

        ExecutionPayload executionPayloadV13B = await CreateBlockRequest(chain, executionPayloadV12B, TestItem.AddressA);
        ResultWrapper<PayloadStatusV1> newPayloadResult3B = await rpc.engine_newPayloadV1(executionPayloadV13B);
        Assert.That(newPayloadResult3B.Data.Status, Is.EqualTo(PayloadStatus.Valid));

        // Fork choice updated with correct parent hash
        ForkchoiceStateV1 forkChoiceState3B = new(executionPayloadV13B.BlockHash, executionPayloadV13B.BlockHash,
            executionPayloadV13B.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult3B = await rpc.engine_forkchoiceUpdatedV1(forkChoiceState3B);
        Assert.That(forkchoiceUpdatedResult3B.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
    }

    // Simulates sync flipping the canonical marker at the target's level without advancing Head
    // (wereProcessed:false skips head update). Produces the "stale canonical markers" scenario.
    private static void FlipCanonicalMarkerTo(MergeTestBlockchain chain, ExecutionPayload target)
    {
        Block targetBlock = chain.BlockTree.FindBlock(target.BlockHash, BlockTreeLookupOptions.None)!;
        chain.BlockTree.TryUpdateMainChain(targetBlock.Header, wereProcessed: false, preloadedBlocks: new[] { targetBlock });
    }

    /// <summary>Hides the state of selected blocks, standing in for a state backend whose reorg window has moved past them.</summary>
    private sealed class PrunedStateReader(IStateReader inner, ConcurrentDictionary<Hash256, byte> pruned) : IStateReader
    {
        public bool HasStateForBlock(BlockHeader? baseBlock) =>
            (baseBlock?.Hash is null || !pruned.ContainsKey(baseBlock.Hash)) && inner.HasStateForBlock(baseBlock);

        public bool TryGetAccount(BlockHeader? baseBlock, Address address, out AccountStruct account) =>
            inner.TryGetAccount(baseBlock, address, out account);

        public void GetStorage(BlockHeader? baseBlock, Address address, in UInt256 index, out UInt256 value) =>
            inner.GetStorage(baseBlock, address, in index, out value);

        public byte[]? GetCode(Hash256 codeHash) => inner.GetCode(codeHash);

        public byte[]? GetCode(in ValueHash256 codeHash) => inner.GetCode(in codeHash);

        public void RunTreeVisitor<TCtx>(ITreeVisitor<TCtx> treeVisitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions = null, VisitingStats? diagnostics = null)
            where TCtx : struct, INodeContext<TCtx> =>
            inner.RunTreeVisitor(treeVisitor, baseBlock, visitingOptions, diagnostics);

        public void RunTreeVisitor<TCtx>(INodeRecordVisitor<TCtx> visitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions, VisitingStats? diagnostics)
            where TCtx : struct, INodeContext<TCtx> =>
            inner.RunTreeVisitor(visitor, baseBlock, visitingOptions, diagnostics);
    }

    /// <summary>Builds a node whose state for selected blocks can be hidden on demand.</summary>
    /// <param name="pruned">Hashes whose state <see cref="IStateReader"/> should pretend not to have.</param>
    private async Task<MergeTestBlockchain> CreateBlockchainWithPrunableState(
        ConcurrentDictionary<Hash256, byte> pruned, Action<ContainerBuilder>? configure = null, IReleaseSpec? releaseSpec = null)
    {
        MergeTestBlockchain chain = await CreateBlockchain(releaseSpec, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder =>
            {
                builder.AddDecorator<IStateReader>((_, inner) => new PrunedStateReader(inner, pruned));
                configure?.Invoke(builder);
            });
        // Execution restores the state, so stop hiding it.
        chain.BranchProcessor.BlockProcessed += (_, e) => pruned.TryRemove(e.Block.Hash!, out byte _);
        return chain;
    }

    /// <summary>Produces a four-block canonical branch and moves the head to its tip.</summary>
    /// <param name="finalizedIndex">Index of the block to report finalized, or -1 for none.</param>
    private async Task<IReadOnlyList<ExecutionPayload>> ProduceCanonicalBranchV1(MergeTestBlockchain chain, int finalizedIndex = -1)
    {
        IReadOnlyList<ExecutionPayload> blocks = await ProduceBranchV1(chain.EngineRpcModule, chain, 4,
            CreateParentBlockRequestOnHead(chain.BlockTree), setHead: false);
        Hash256 finalized = finalizedIndex < 0 ? Keccak.Zero : blocks[finalizedIndex].BlockHash;
        ForkchoiceStateV1 toTip = new(blocks[^1].BlockHash, finalized, finalized);
        Assert.That((await chain.EngineRpcModule.engine_forkchoiceUpdatedV1(toTip)).Data.PayloadStatus.Status,
            Is.EqualTo(PayloadStatus.Valid));
        return blocks;
    }

    /// <summary>A resubmitted block above the head whose state was pruned is re-executed, so its child is not answered SYNCING.</summary>
    /// <remarks>The Hive <c>consume-enginex</c> shape: the head moves back to genesis and block 1 is sent again.</remarks>
    [Test]
    public async Task newPayloadV1_reexecutes_a_resubmitted_block_whose_state_was_pruned()
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        Hash256 genesisHash = chain.BlockTree.HeadHash!;
        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain);

        ExecutionPayload resubmitted = blocks[0];
        // Built while the state is still readable; only its submission happens after pruning.
        ExecutionPayload child = await CreateBlockRequest(chain, resubmitted, TestItem.AddressD);

        ForkchoiceStateV1 toGenesis = new(genesisHash, Keccak.Zero, Keccak.Zero);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(toGenesis)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        pruned[resubmitted.BlockHash] = 0;

        Assert.That((await rpc.engine_newPayloadV1(resubmitted)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ForkchoiceStateV1 backToOldBlock = new(resubmitted.BlockHash, Keccak.Zero, Keccak.Zero);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await rpc.engine_forkchoiceUpdatedV1(backToOldBlock)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(resubmitted.BlockHash));
        }

        await WaitForCommit(chain, resubmitted.BlockHash);

        Assert.That((await rpc.engine_newPayloadV1(child)).Data.Status, Is.EqualTo(PayloadStatus.Valid),
            "the child of a block the node just accepted must be executed, not answered SYNCING");
    }

    /// <summary>Records when an engine handler starts waiting for a watched block's answered copy to leave the queue.</summary>
    private sealed class CommitWaitProbe
    {
        private Hash256? _watched;

        public TaskCompletionSource WaitEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Starts recording waits for <paramref name="blockHash"/>; earlier ones are not the ones under test.</summary>
        public void Watch(Hash256 blockHash) => Volatile.Write(ref _watched, blockHash);

        public void OnWait(Hash256 blockHash)
        {
            if (blockHash == Volatile.Read(ref _watched)) WaitEntered.TrySetResult();
        }

        /// <summary>Completes once the handler waits for a watched block to leave the queue while a copy of it is still there.</summary>
        public TaskCompletionSource RemovalWaitPending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnRemovalWait(Hash256 blockHash, bool pending)
        {
            if (pending && blockHash == Volatile.Read(ref _watched)) RemovalWaitPending.TrySetResult();
        }
    }

    /// <summary>Passes every call through, reporting the handler's commit waits to a <see cref="CommitWaitProbe"/>.</summary>
    /// <remarks>The engine RPC module also waits on this commit after answering, so only a wait from inside the handler counts.</remarks>
    /// <param name="handler">The handler whose waits are reported.</param>
    private sealed class CommitWaitObservingQueue(IBlockProcessingQueue inner, CommitWaitProbe probe, Type handler) : IBlockProcessingQueue
    {
        public ValueTask WaitUntilExecutedCopyRemovedAsync(Hash256 blockHash)
        {
            if (IsCalledFromHandler()) probe.OnWait(blockHash);
            return inner.WaitUntilExecutedCopyRemovedAsync(blockHash);
        }

        /// <summary>Whether the frame that asked for this wait belongs to the observed handler.</summary>
        /// <remarks>
        /// Only the immediate caller counts, as a continuation can run inline under the handler's frames. Async
        /// state machines are nested in their method's type, hence the declaring-type check.
        /// </remarks>
        private bool IsCalledFromHandler()
        {
            static bool IsIn(Type type, Type owner) => type == owner || type.DeclaringType == owner;

            foreach (StackFrame frame in new StackTrace().GetFrames())
            {
                Type? type = frame.GetMethod()?.DeclaringType;
                if (type is null
                    || IsIn(type, typeof(CommitWaitObservingQueue))
                    || IsIn(type, typeof(BlockProcessingQueueExtensions))
                    || type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true)
                {
                    continue;
                }

                return IsIn(type, handler);
            }

            return false;
        }

        public ValueTask WaitUntilRemovedAsync(Hash256 blockHash, bool executedOnly = false)
        {
            ValueTask wait = inner.WaitUntilRemovedAsync(blockHash, executedOnly);
            if (IsCalledFromHandler()) probe.OnRemovalWait(blockHash, !wait.IsCompleted);
            return wait;
        }

        public void Start() => inner.Start();

        public Task StopAsync(bool processRemainingBlocks = false) => inner.StopAsync(processRemainingBlocks);

        public bool IsProcessingBlocks(ulong? maxProcessingInterval) => inner.IsProcessingBlocks(maxProcessingInterval);

        public DateTime? FirstFailureSinceLastProcessedBlock => inner.FirstFailureSinceLastProcessedBlock;

        public ValueTask Enqueue(Block block, ProcessingOptions processingOptions) => inner.Enqueue(block, processingOptions);

        public Task<BlockVerdict> EnqueueAndWaitForVerdictAsync(Block block, ProcessingOptions processingOptions) => inner.EnqueueAndWaitForVerdictAsync(block, processingOptions);

        public int Count => inner.Count;

        public event EventHandler ProcessingQueueEmpty { add => inner.ProcessingQueueEmpty += value; remove => inner.ProcessingQueueEmpty -= value; }

        public event EventHandler<BlockEventArgs> BlockAdded { add => inner.BlockAdded += value; remove => inner.BlockAdded -= value; }

        public event EventHandler<BlockRemovedEventArgs> BlockRemoved { add => inner.BlockRemoved += value; remove => inner.BlockRemoved -= value; }

        public event EventHandler<IBlockProcessingQueue.InvalidBlockEventArgs> InvalidBlock { add => inner.InvalidBlock += value; remove => inner.InvalidBlock -= value; }

        public event EventHandler<BlockStatistics> NewProcessingStatistics { add => inner.NewProcessingStatistics += value; remove => inner.NewProcessingStatistics -= value; }
    }

    /// <summary>A head resent while its re-execution is still committing waits for that commit and is answered VALID.</summary>
    [Test]
    public async Task newPayloadV1_answers_valid_for_a_head_resent_while_its_re_execution_commits()
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        CommitWaitProbe probe = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned, builder =>
            builder.AddDecorator<IBlockProcessingQueue>((_, inner) => new CommitWaitObservingQueue(inner, probe, typeof(NewPayloadHandler))));
        IEngineRpcModule rpc = chain.EngineRpcModule;

        Hash256 genesisHash = chain.BlockTree.HeadHash!;
        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain);
        ExecutionPayload resubmitted = blocks[0];
        ForkchoiceStateV1 toGenesis = new(genesisHash, Keccak.Zero, Keccak.Zero);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(toGenesis)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        pruned[resubmitted.BlockHash] = 0;

        TaskCompletionSource commit = HoldCommit(chain, resubmitted.BlockHash);

        Assert.That((await rpc.engine_newPayloadV1(resubmitted)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        MoveHeadBeforeCommit(chain, resubmitted.BlockHash);

        // Release the commit once the re-send waits on it or answers; the delay is a backstop.
        probe.Watch(resubmitted.BlockHash);
        Task<ResultWrapper<PayloadStatusV1>> resent = rpc.engine_newPayloadV1(resubmitted);
        await Task.WhenAny(probe.WaitEntered.Task, resent, Task.Delay(TimeSpan.FromSeconds(20)));
        bool waitedForCommit = probe.WaitEntered.Task.IsCompleted;
        commit.SetResult();
        ResultWrapper<PayloadStatusV1> result = await resent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waitedForCommit, Is.True, "the re-send must wait for the head's committing re-execution");
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid),
                "the head's own re-execution is committing, so its state is about to be readable");
        }
    }

    /// <summary>A forkchoice update does not move the head to a processed block whose state is gone, as no payload can be built on it.</summary>
    /// <param name="headMovedBack">Whether the head first moves back to genesis, leaving the block above it (the Hive shape).</param>
    [TestCase(false, TestName = "forkchoiceUpdatedV1_does_not_move_the_head_to_an_ancestor_without_state")]
    [TestCase(true, TestName = "forkchoiceUpdatedV1_does_not_move_the_head_to_a_block_above_it_without_state")]
    public async Task forkchoiceUpdatedV1_does_not_move_the_head_to_a_block_without_state(bool headMovedBack)
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 genesisHash = chain.BlockTree.HeadHash!;
        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain);
        if (headMovedBack)
        {
            Assert.That((await rpc.engine_forkchoiceUpdatedV1(new(genesisHash, Keccak.Zero, Keccak.Zero))).Data.PayloadStatus.Status,
                Is.EqualTo(PayloadStatus.Valid));
        }

        Hash256 head = chain.BlockTree.HeadHash!;
        ExecutionPayload target = headMovedBack ? blocks[0] : blocks[1];
        // Built while the state is still readable; only its submission happens after pruning.
        ExecutionPayload child = await CreateBlockRequest(chain, target, TestItem.AddressD);
        pruned[target.BlockHash] = 0;

        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(new(target.BlockHash, Keccak.Zero, Keccak.Zero));
        ResultWrapper<PayloadStatusV1> childResult = await rpc.engine_newPayloadV1(child);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(head), "the head must stay on a block the next payload can be built on");
            Assert.That(childResult.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the child's parent has no state to execute it on");
        }
    }

    /// <summary>A block below finalized keeps the execution-apis#786 MAY-skip answer even without state, and the head stays.</summary>
    [Test]
    public async Task forkchoiceUpdatedV1_answers_a_block_below_finalized_without_state()
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned);
        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain, finalizedIndex: 2);
        pruned[blocks[1].BlockHash] = 0;

        ResultWrapper<ForkchoiceUpdatedV1Result> result =
            await chain.EngineRpcModule.engine_forkchoiceUpdatedV1(new(blocks[1].BlockHash, Keccak.Zero, Keccak.Zero));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(blocks[^1].BlockHash));
        }
    }

    /// <summary>A forkchoice update to a head whose re-execution is still committing waits for that commit, then moves the head.</summary>
    /// <remarks>The re-executed block keeps its processed flag from its first run, so the flag cannot say whether its state has landed.</remarks>
    [Test]
    public async Task forkchoiceUpdatedV1_moves_the_head_once_its_re_execution_commits()
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        CommitWaitProbe probe = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned, builder =>
            builder.AddDecorator<IBlockProcessingQueue>((_, inner) => new CommitWaitObservingQueue(inner, probe, typeof(ForkchoiceUpdatedHandler))));
        IEngineRpcModule rpc = chain.EngineRpcModule;

        Hash256 genesisHash = chain.BlockTree.HeadHash!;
        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain);
        ExecutionPayload resubmitted = blocks[0];
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(new(genesisHash, Keccak.Zero, Keccak.Zero))).Data.PayloadStatus.Status,
            Is.EqualTo(PayloadStatus.Valid));
        pruned[resubmitted.BlockHash] = 0;

        TaskCompletionSource commit = HoldCommit(chain, resubmitted.BlockHash);
        Assert.That((await rpc.engine_newPayloadV1(resubmitted)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        // Release the commit once the update waits on it or answers; the delay is a backstop.
        probe.Watch(resubmitted.BlockHash);
        Task<ResultWrapper<ForkchoiceUpdatedV1Result>> update = rpc.engine_forkchoiceUpdatedV1(new(resubmitted.BlockHash, Keccak.Zero, Keccak.Zero));
        await Task.WhenAny(probe.WaitEntered.Task, update, Task.Delay(TimeSpan.FromSeconds(20)));
        bool waitedForCommit = probe.WaitEntered.Task.IsCompleted;
        commit.SetResult();
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await update;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waitedForCommit, Is.True, "the update must wait for the head's committing re-execution");
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(resubmitted.BlockHash));
        }
    }

    /// <summary>Makes a block head while its commit is held, bypassing forkchoice, which waits for that commit.</summary>
    private static void MoveHeadBeforeCommit(MergeTestBlockchain chain, Hash256 blockHash)
    {
        BlockHeader header = chain.BlockTree.FindHeader(blockHash, BlockTreeLookupOptions.None)!;
        Assert.That(chain.BlockTree.TryUpdateMainChain(header, wereProcessed: true, forceUpdateHeadBlock: true), Is.True);
    }

    /// <summary>Holds the processing thread between <paramref name="blockHash"/>'s verdict and its commit until the returned source completes.</summary>
    private static TaskCompletionSource HoldCommit(MergeTestBlockchain chain, Hash256 blockHash)
    {
        TaskCompletionSource commit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chain.BranchProcessor.BlockExecuted += (_, e) =>
        {
            if (e.Block.Hash == blockHash) commit.Task.Wait(TimeSpan.FromSeconds(30));
        };
        return commit;
    }

    /// <summary>Waits for a block's answered copy to leave the processing queue, and with it to commit its state.</summary>
    /// <remarks><c>engine_newPayload</c> answers before the commit. Completes at once if no copy is in flight.</remarks>
    private static Task WaitForCommit(MergeTestBlockchain chain, Hash256 blockHash) =>
        chain.BlockProcessingQueue.WaitForExecutedCopyAsync(blockHash, TimeSpan.FromSeconds(10)).AsTask();

    /// <summary>The canonical shortcut must not answer from the chain-level marker alone, which sync sets for unexecuted blocks.</summary>
    [Test]
    public async Task newPayloadV1_does_not_report_valid_for_an_unprocessed_canonical_block([Values] bool markedCanonical)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain);

        // A sibling of blocks[1] carrying a state root no execution of it could produce.
        Block sibling = chain.BlockTree.FindBlock(blocks[1].BlockHash, BlockTreeLookupOptions.None)!;
        Block tampered = sibling.WithReplacedHeader(sibling.Header.Clone());
        tampered.Header.StateRoot = Keccak.OfAnEmptyString;
        tampered.Header.Hash = tampered.Header.CalculateHash();

        chain.BlockTree.SuggestBlock(tampered, BlockTreeSuggestOptions.ForceDontSetAsMain);
        if (markedCanonical)
        {
            // As forward sync does for a downloaded, unexecuted block.
            chain.BlockTree.TryUpdateMainChain(tampered.Header, wereProcessed: false, preloadedBlocks: new[] { tampered });
        }

        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(ExecutionPayload.Create(tampered));
        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid),
            "an unexecuted block must not be reported valid just because its level marker points at it");
    }

    /// <summary>
    /// A canonical block whose own and parent's state are gone cannot be re-executed; below finalized it can never
    /// become head, so its earlier verdict stands.
    /// </summary>
    [Test]
    public async Task newPayloadV1_answers_a_canonical_block_below_the_state_window([Values] bool finalizedAbove)
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned);
        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain, finalizedAbove ? 2 : -1);

        ExecutionPayload resubmitted = blocks[1];
        pruned[blocks[0].BlockHash] = 0;
        pruned[resubmitted.BlockHash] = 0;

        ResultWrapper<PayloadStatusV1> result = await chain.EngineRpcModule.engine_newPayloadV1(resubmitted);
        Assert.That(result.Data.Status, Is.EqualTo(finalizedAbove ? PayloadStatus.Valid : PayloadStatus.Syncing),
            "a block below finalized can never become the head, so its verdict stays usable without state");
    }

    /// <summary>A processed block with a stale canonical marker can be re-executed when the head follows another branch.</summary>
    [Test]
    public async Task newPayloadV1_reexecutes_a_pruned_block_when_only_its_canonical_marker_is_stale()
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        (ExecutionPayload block1, ExecutionPayload block2A, _, ExecutionPayload block3B) =
            await BuildYShapedChainV1(chain, rpc);

        Assert.That((await rpc.engine_forkchoiceUpdatedV1(new(block3B.BlockHash, block1.BlockHash, block1.BlockHash)))
            .Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        Block block2AInTree = chain.BlockTree.FindBlock(block2A.BlockHash, BlockTreeLookupOptions.None)!;
        Block block3BInTree = chain.BlockTree.FindBlock(block3B.BlockHash, BlockTreeLookupOptions.None)!;
        chain.BlockTree.ForceMainChainForTest(new[] { block2AInTree }, wereProcessed: true);
        chain.BlockTree.ForceMainChainForTest(new[] { block3BInTree }, wereProcessed: true);
        pruned[block2A.BlockHash] = 0;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.GetInfo(block2A.BlockNumber, block2A.BlockHash).Info!.WasProcessed, Is.True);
            Assert.That(chain.BlockTree.IsMainChain(block2A.BlockHash), Is.True);
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(block3B.BlockHash));
        }

        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV1(block2A);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await WaitForCommit(chain, block2A.BlockHash);
        Assert.That(pruned.ContainsKey(block2A.BlockHash), Is.False);
    }

    /// <summary>A canonical header-only block must not be staged as a beacon block, which would arm the pivot behind the head.</summary>
    [Test]
    public async Task newPayloadV1_does_not_arm_the_beacon_pivot_for_a_canonical_header_only_block()
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned);
        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain);

        // The shape the pre-pivot header backfill leaves behind: on the main chain, never executed, body absent.
        Block known = chain.BlockTree.FindBlock(blocks[1].BlockHash, BlockTreeLookupOptions.None)!;
        BlockHeader headerOnly = known.Header.Clone();
        headerOnly.ExtraData = [1, 2, 3];
        headerOnly.Hash = headerOnly.CalculateHash();
        chain.BlockTree.Insert(headerOnly, BlockTreeInsertHeaderOptions.None);

        // With the parent's state hidden the handler declines to process and reaches the insert path.
        pruned[blocks[0].BlockHash] = 0;

        ResultWrapper<PayloadStatusV1> result =
            await chain.EngineRpcModule.engine_newPayloadV1(ExecutionPayload.Create(new Block(headerOnly, known.Body)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(chain.BeaconPivot.BeaconPivotExists(), Is.False,
                "a block already on the main chain must not become the beacon pivot");
            Assert.That(chain.BlockTree.LowestInsertedBeaconHeader, Is.Null);
        }
    }

    /// <summary>Rejects selected headers, standing in for a validation rule tightened after they were accepted.</summary>
    private sealed class TightenedHeaderValidator(IHeaderValidator inner, ConcurrentDictionary<Hash256, byte> rejected) : IHeaderValidator
    {
        public bool Validate(BlockHeader header, BlockHeader parent, bool isUncle, [NotNullWhen(false)] out string? error) =>
            !IsRejected(header, out error) && inner.Validate(header, parent, isUncle, out error);

        public bool Validate(BlockHeader header, BlockHeader parent, bool isUncle, [NotNullWhen(false)] out string? error, bool validateHash) =>
            !IsRejected(header, out error) && inner.Validate(header, parent, isUncle, out error, validateHash);

        public bool ValidateOrphaned(BlockHeader header, [NotNullWhen(false)] out string? error) => inner.ValidateOrphaned(header, out error);

        private bool IsRejected(BlockHeader header, [NotNullWhen(true)] out string? error)
        {
            bool isRejected = header.Hash is not null && rejected.ContainsKey(header.Hash);
            error = isRejected ? "rule tightened since acceptance" : null;
            return isRejected;
        }
    }

    /// <summary>Rejects the processed form of selected blocks, standing in for a processing check tightened after they were accepted.</summary>
    private sealed class TightenedProcessingValidator(IBlockValidator inner, ConcurrentDictionary<Hash256, byte> rejected) : IBlockValidator
    {
        public bool ValidateProcessedBlock(Block processedBlock, TxReceipt[] receipts, Block suggestedBlock, [NotNullWhen(false)] out string? error)
        {
            if (suggestedBlock.Hash is not null && rejected.ContainsKey(suggestedBlock.Hash))
            {
                error = "processing check tightened since acceptance";
                return false;
            }

            return inner.ValidateProcessedBlock(processedBlock, receipts, suggestedBlock, out error);
        }

        public bool ValidateProcessedBlock(Block processedBlock, TxReceipt[] receipts, Block suggestedBlock) =>
            ValidateProcessedBlock(processedBlock, receipts, suggestedBlock, out _);

        public bool ValidateOrphanedBlock(Block block, [NotNullWhen(false)] out string? error) => inner.ValidateOrphanedBlock(block, out error);

        public bool Validate(BlockHeader header, BlockHeader parent, bool isUncle, [NotNullWhen(false)] out string? error) =>
            inner.Validate(header, parent, isUncle, out error);

        public bool Validate(BlockHeader header, BlockHeader parent, bool isUncle, [NotNullWhen(false)] out string? error, bool validateHash) =>
            inner.Validate(header, parent, isUncle, out error, validateHash);

        public bool ValidateOrphaned(BlockHeader header, [NotNullWhen(false)] out string? error) => inner.ValidateOrphaned(header, out error);

        public bool ValidateSuggestedBlock(Block block, BlockHeader parent, [NotNullWhen(false)] out string? error, bool validateHashes = true) =>
            inner.ValidateSuggestedBlock(block, parent, out error, validateHashes);

        public bool ValidateBodyAgainstHeader(BlockHeader header, BlockBody toBeValidated, [NotNullWhen(false)] out string? error) =>
            inner.ValidateBodyAgainstHeader(header, toBeValidated, out error);
    }

    /// <summary>Which check, if any, rejects the resubmitted block although it passed when the block was accepted.</summary>
    public enum TightenedCheck { None, Header, Processing }

    /// <summary>
    /// A pruned canonical block at or below the head is answered SYNCING, not re-run: a re-run failing a tightened
    /// check would mark the head invalid and delete blocks up to it.
    /// </summary>
    /// <param name="parentHasState">Whether the block could be re-executed at all, or only answered.</param>
    /// <param name="executed">Whether this node ran the block, or sync placed it on the chain without running it.</param>
    [TestCase(false, true, TightenedCheck.Header)]
    [TestCase(false, false, TightenedCheck.Header)]
    [TestCase(true, true, TightenedCheck.None)]
    [TestCase(true, true, TightenedCheck.Header)]
    [TestCase(true, true, TightenedCheck.Processing)]
    [TestCase(true, false, TightenedCheck.Processing)]
    public async Task newPayloadV1_leaves_its_own_chain_intact_when_a_pruned_canonical_block_is_resubmitted(
        bool parentHasState, bool executed, TightenedCheck tightened)
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        ConcurrentDictionary<Hash256, byte> headerRejected = new();
        ConcurrentDictionary<Hash256, byte> processingRejected = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned, builder => builder
            .AddDecorator<IHeaderValidator>((_, inner) => new TightenedHeaderValidator(inner, headerRejected))
            .AddDecorator<IBlockValidator>((_, inner) => new TightenedProcessingValidator(inner, processingRejected)));
        IReadOnlyList<ExecutionPayload> blocks = await ProduceCanonicalBranchV1(chain);
        Hash256 head = chain.BlockTree.HeadHash!;
        ulong bestKnown = chain.BlockTree.BestKnownNumber;

        ExecutionPayload resubmitted = blocks[1];
        if (!parentHasState) pruned[blocks[0].BlockHash] = 0;
        pruned[resubmitted.BlockHash] = 0;
        // What the pre-pivot header backfill leaves behind: on the main chain, never run by this node.
        if (!executed) chain.BlockTree.GetInfo(resubmitted.BlockNumber, resubmitted.BlockHash).Info!.WasProcessed = false;
        if (tightened == TightenedCheck.Header) headerRejected[resubmitted.BlockHash] = 0;
        if (tightened == TightenedCheck.Processing) processingRejected[resubmitted.BlockHash] = 0;

        int processed = 0;
        chain.BranchProcessor.BlockProcessing += (_, _) => Interlocked.Increment(ref processed);
        ResultWrapper<PayloadStatusV1> result = await chain.EngineRpcModule.engine_newPayloadV1(resubmitted);
        ResultWrapper<ForkchoiceUpdatedV1Result> toHead =
            await chain.EngineRpcModule.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(head, Keccak.Zero, Keccak.Zero));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(processed, Is.Zero, "a block on the node's own chain must not be run again");
            Assert.That(chain.Container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(head, out _), Is.False,
                "the head descends from the resubmitted block and must not be marked invalid");
            Assert.That(toHead.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.BestKnownNumber, Is.EqualTo(bestKnown));
            foreach (ExecutionPayload block in blocks)
            {
                Assert.That(chain.BlockTree.FindHeader(block.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null, $"header {block.BlockNumber}");
                Assert.That(chain.BlockTree.FindBlock(block.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null, $"body {block.BlockNumber}");
                Assert.That(chain.BlockTree.FindLevel(block.BlockNumber), Is.Not.Null, $"level {block.BlockNumber}");
            }
        }
    }

    // Y-shape: block1 -> {block2A (sibling), block2B -> block3B}, with head advanced to block1 via FCU.
    private static async Task<(ExecutionPayload Block1, ExecutionPayload Block2A, ExecutionPayload Block2B, ExecutionPayload Block3B)>
        BuildYShapedChainV1(MergeTestBlockchain chain, IEngineRpcModule rpc)
    {
        ExecutionPayload block1 = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(block1)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ForkchoiceStateV1 fcu1 = new(block1.BlockHash, block1.BlockHash, block1.BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(fcu1)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload block2A = await CreateBlockRequest(chain, block1, TestItem.AddressB);
        Assert.That((await rpc.engine_newPayloadV1(block2A)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload block2B = await CreateBlockRequest(chain, block1, TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(block2B)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload block3B = await CreateBlockRequest(chain, block2B, TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(block3B)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        return (block1, block2A, block2B, block3B);
    }

    // Snapshots head/finalized/safe, sends an FCU that must be rejected as InvalidForkchoiceState,
    // and asserts the three pointers are unchanged.
    private static async Task AssertFcuRejectedAndStateUnchanged(MergeTestBlockchain chain, IEngineRpcModule rpc, ForkchoiceStateV1 fcu)
    {
        Hash256 initialHeadHash = chain.BlockFinder.HeadHash!;
        Hash256 initialFinalizedHash = chain.BlockFinder.FinalizedHash!;
        Hash256 initialSafeHash = chain.BlockFinder.SafeHash!;

        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(fcu);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidForkchoiceState));

            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(initialHeadHash));
            Assert.That(chain.BlockFinder.HeadHash, Is.EqualTo(initialHeadHash));
            Assert.That(chain.BlockFinder.FinalizedHash, Is.EqualTo(initialFinalizedHash));
            Assert.That(chain.BlockFinder.SafeHash, Is.EqualTo(initialSafeHash));
        }
    }

    [TestCase(false, TestName = "inconsistent_finalized_hash")]
    [TestCase(true, TestName = "inconsistent_safe_hash")]
    public async Task inconsistent_sibling_hash_is_rejected(bool viaSafe)
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        (ExecutionPayload block1, ExecutionPayload block2A, _, ExecutionPayload block3B) = await BuildYShapedChainV1(chain, rpc);

        // block2A is a sibling of branch B; passing it as either finalized or safe while head is on
        // branch B is not an ancestor relationship and must be rejected.
        ForkchoiceStateV1 fcu = viaSafe
            ? new(headBlockHash: block3B.BlockHash, finalizedBlockHash: block3B.BlockHash, safeBlockHash: block2A.BlockHash)
            : new(headBlockHash: block3B.BlockHash, finalizedBlockHash: block2A.BlockHash, safeBlockHash: block3B.BlockHash);
        await AssertFcuRejectedAndStateUnchanged(chain, rpc, fcu);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.IsMainChain(block1.BlockHash), Is.True);
            Assert.That(chain.BlockTree.IsMainChain(block3B.BlockHash), Is.False);
        }
    }

    [Test]
    public async Task inconsistent_safe_hash_is_rejected_when_head_is_ancestor_of_latest_known_finalized()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        IReadOnlyList<ExecutionPayload> blocks = await ProduceBranchV1(
            rpc,
            chain,
            3,
            CreateParentBlockRequestOnHead(chain.BlockTree),
            setHead: true);

        ExecutionPayload block1 = blocks[0];
        ExecutionPayload block3 = blocks[2];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockFinder.HeadHash, Is.EqualTo(block3.BlockHash));
            Assert.That(chain.BlockFinder.FinalizedHash, Is.EqualTo(block3.BlockHash));
        }

        // Old-head skip is optional, but InvalidForkchoiceState for an out-of-chain safe block is mandatory.
        ForkchoiceStateV1 fcu = new(headBlockHash: block1.BlockHash, finalizedBlockHash: block1.BlockHash, safeBlockHash: block3.BlockHash);
        await AssertFcuRejectedAndStateUnchanged(chain, rpc, fcu);
    }

    [Test]
    public async Task forkchoiceUpdated_safe_block_that_is_real_ancestor_of_new_head_is_accepted()
    {
        // Spec acceptance case for #11185: an FCU whose safe/finalized are real ancestors of the
        // new head (but not yet on the EL's currently-canonical chain) must be accepted as Valid.
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        (ExecutionPayload block1, _, ExecutionPayload block2B, ExecutionPayload block3B) = await BuildYShapedChainV1(chain, rpc);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(block1.BlockHash));
            Assert.That(chain.BlockTree.IsMainChain(block2B.BlockHash), Is.False);
            Assert.That(chain.BlockTree.IsMainChain(block3B.BlockHash), Is.False);
        }

        ForkchoiceStateV1 fcu = new(headBlockHash: block3B.BlockHash, finalizedBlockHash: block1.BlockHash, safeBlockHash: block2B.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(fcu);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(0));
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

            Assert.That(chain.BlockTree.Head.Hash, Is.EqualTo(block3B.BlockHash));
            Assert.That(chain.BlockTree.IsMainChain(block3B.BlockHash), Is.True);
            Assert.That(chain.BlockTree.IsMainChain(block2B.BlockHash), Is.True);
            Assert.That(chain.BlockTree.IsMainChain(block1.BlockHash), Is.True);
        }
    }

    [Test]
    public async Task forkchoiceUpdated_accepts_safe_ancestor_when_head_is_main_but_ancestor_level_marker_is_stale()
    {
        // 1) Build X -> A and X -> B -> C, then set head=C with safe=B (valid ancestry).
        // 2) Force an inconsistent block-by-number view at level N so A is marked canonical while head remains C at N+1.
        // 3) Repeat FCU(head=C, safe=B, finalized=X).
        // Expected: VALID, because B is still on C's real parent path.
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ExecutionPayload blockX = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressA);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await rpc.engine_newPayloadV1(blockX)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
#pragma warning restore NUnit2045
        Assert.That(
            (await rpc.engine_forkchoiceUpdatedV1(new(blockX.BlockHash, blockX.BlockHash, blockX.BlockHash))).Data.PayloadStatus.Status,
            Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload blockA = await CreateBlockRequest(chain, blockX, TestItem.AddressA);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await rpc.engine_newPayloadV1(blockA)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
#pragma warning restore NUnit2045
        Assert.That(
            (await rpc.engine_forkchoiceUpdatedV1(new(blockA.BlockHash, blockX.BlockHash, blockX.BlockHash))).Data.PayloadStatus.Status,
            Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload blockB = await CreateBlockRequest(chain, blockX, TestItem.AddressB);
        Assert.That((await rpc.engine_newPayloadV1(blockB)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        ExecutionPayload blockC = await CreateBlockRequest(chain, blockB, TestItem.AddressB);
        Assert.That((await rpc.engine_newPayloadV1(blockC)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ForkchoiceStateV1 reorgToC = new(headBlockHash: blockC.BlockHash, finalizedBlockHash: blockX.BlockHash, safeBlockHash: blockB.BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(reorgToC)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        Block blockAInTree = chain.BlockTree.FindBlock(blockA.BlockHash, BlockTreeLookupOptions.None)!;
        Block blockCInTree = chain.BlockTree.FindBlock(blockC.BlockHash, BlockTreeLookupOptions.None)!;

        // Deliberately create stale canonical markers: level N -> A, level N+1 -> C.
        // ForceMainChainForTest moves exactly the given block (no connectivity walk), which is required to
        // stage this inconsistency - TryUpdateMainChain would walk C back through B and repair the marker.
        chain.BlockTree.ForceMainChainForTest(new[] { blockAInTree }, wereProcessed: true);
        chain.BlockTree.ForceMainChainForTest(new[] { blockCInTree }, wereProcessed: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(blockC.BlockHash));
            Assert.That(chain.BlockTree.IsMainChain(blockC.BlockHash), Is.True, "precondition: head level marker points at C");
            Assert.That(chain.BlockTree.IsMainChain(blockA.BlockHash), Is.True, "precondition: stale marker points at A on C's parent level");
            Assert.That(chain.BlockTree.IsMainChain(blockB.BlockHash), Is.False, "precondition: true safe ancestor B is off-main only due stale marker");
        }

        ForkchoiceStateV1 repeated = new(headBlockHash: blockC.BlockHash, finalizedBlockHash: blockX.BlockHash, safeBlockHash: blockB.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(repeated);

        // Must accept by ancestry (B -> C), even if B is temporarily off-main in level markers.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(0));
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        }
    }

    [Test]
    public async Task forkchoiceUpdated_isInconsistent_takes_fast_path_when_candidate_is_on_main_chain()
    {
        // Coverage for the candidateIsMain/headNotMain branch of IsInconsistent: stale canonical
        // markers leave head=a3 off-main while a1/a2 remain on main. The repeated FCU keeps
        // shouldUpdateHead=false, so IsInconsistent actually walks. The optimized walk must stop
        // at the first main-chain ancestor (a2) instead of continuing all the way down to a1.
        BlockTreeCallSpy? spy = null;
        using MergeTestBlockchain chain = await CreateBlockchain(
            null,
            new MergeConfig() { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<IBlockTree>((_, inner) =>
            {
                (IBlockTree proxy, BlockTreeCallSpy created) = BlockTreeCallSpy.Wrap(inner);
                spy = created;
                return proxy;
            }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Assert.That(spy!, Is.Not.Null);

        ExecutionPayload a1 = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(a1)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        ExecutionPayload a2 = await CreateBlockRequest(chain, a1, TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(a2)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        ExecutionPayload a3 = await CreateBlockRequest(chain, a2, TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(a3)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ForkchoiceStateV1 advance = new(headBlockHash: a3.BlockHash, finalizedBlockHash: a1.BlockHash, safeBlockHash: a2.BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(advance)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload b3 = await CreateBlockRequest(chain, a2, TestItem.AddressB);
        Assert.That((await rpc.engine_newPayloadV1(b3)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        FlipCanonicalMarkerTo(chain, b3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(a3.BlockHash));
            Assert.That(chain.BlockTree.IsMainChain(a1.BlockHash), Is.True, "precondition: a1 stays on main at H=1");
            Assert.That(chain.BlockTree.IsMainChain(a2.BlockHash), Is.True, "precondition: a2 stays on main at H=2");
            Assert.That(chain.BlockTree.IsMainChain(a3.BlockHash), Is.False, "precondition: a3's marker was flipped to b3");
        }

        // Watch the parent probes of the repeated FCU only. The walk steps a3 -> a2 and has to stop
        // there; continuing would step a2 -> a1. Only the walk passes a height, so a probe of a1 at
        // H=1 is its unambiguous signature - the finalized hash a1 is resolved without one.
        spy!.Reset();
        ForkchoiceStateV1 repeated = new(headBlockHash: a3.BlockHash, finalizedBlockHash: a1.BlockHash, safeBlockHash: Keccak.Zero);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(repeated);
        Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.WasProbedAsParent(a2.BlockHash, a2.BlockNumber), Is.True, "the walk has to step a3 -> a2");
            Assert.That(spy.WasProbedAsParent(a1.BlockHash, a1.BlockNumber), Is.False,
                "walk must stop at the first main-chain ancestor (a2) rather than continue to a1");
        }
    }

    [Test]
    public async Task forkchoiceUpdated_safe_block_that_is_real_ancestor_of_current_head_is_accepted_when_canonical_markers_are_stale()
    {
        // Strong regression for #11185: keep Head at a2, then simulate sync moving the canonical
        // marker at H=1 to sibling b1 without advancing Head. a1 is still a real ancestor of a2
        // via parent pointers, but the old single-hash IsMainChain(a1) check would reject it.
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ExecutionPayload a1 = await CreateBlockRequest(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree),
            TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(a1)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload a2 = await CreateBlockRequest(chain, a1, TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(a2)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ForkchoiceStateV1 initialFcu = new(headBlockHash: a2.BlockHash, finalizedBlockHash: Keccak.Zero, safeBlockHash: a1.BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(initialFcu)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        Block genesis = chain.BlockTree.FindBlock(chain.BlockTree.GenesisHash!, BlockTreeLookupOptions.None)!;
        ExecutionPayload genesisPayload = new()
        {
            BlockNumber = genesis.Number,
            BlockHash = genesis.Hash!,
            StateRoot = genesis.StateRoot!,
            ReceiptsRoot = genesis.ReceiptsRoot!,
            GasLimit = genesis.GasLimit,
            Timestamp = genesis.Timestamp,
            BaseFeePerGas = genesis.BaseFeePerGas,
        };

        ExecutionPayload b1 = await CreateBlockRequest(chain, genesisPayload, TestItem.AddressB);
        Assert.That((await rpc.engine_newPayloadV1(b1)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        FlipCanonicalMarkerTo(chain, b1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(a2.BlockHash), "Head stays on a2 when sync marks b1 canonical");
            Assert.That(chain.BlockTree.IsMainChain(a1.BlockHash), Is.False, "precondition: a1 is no longer canonical at H=1");
            Assert.That(chain.BlockTree.IsMainChain(a2.BlockHash), Is.False, "precondition: a2 marker was cleared above the sync target");
            Assert.That(chain.BlockTree.IsMainChain(b1.BlockHash), Is.True, "precondition: b1 became canonical at H=1");
        }

        ForkchoiceStateV1 repeatedHeadFcu = new(headBlockHash: a2.BlockHash, finalizedBlockHash: Keccak.Zero, safeBlockHash: a1.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(repeatedHeadFcu);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(0));
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        }
    }

    private async Task<IReadOnlyList<ExecutionPayload>> BuildChainWithLoweredFinalized(
        MergeTestBlockchain chain, IEngineRpcModule rpc, int oldHead, int lastFinalized)
    {
        IReadOnlyList<ExecutionPayload> blocks = await ProduceBranchV1(rpc, chain, oldHead + 1, CreateParentBlockRequestOnHead(chain.BlockTree), setHead: true);

        // Lower the finalized marker to blocks[lastFinalized] while keeping the head at blocks[oldHead].
        Hash256 finalized = blocks[lastFinalized].BlockHash!;
        ForkchoiceStateV1 setFinalized = new(headBlockHash: blocks[oldHead].BlockHash, finalizedBlockHash: finalized, safeBlockHash: finalized);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(setFinalized)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
#pragma warning restore NUnit2045
        Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(blocks[oldHead].BlockHash));
        return blocks;
    }

    [TestCase(-1, TestName = "Processed behind finalized")]
    [TestCase(0, TestName = "Processed last finalized")]
    [TestCase(1, TestName = "Processed after finalized")]
    public async Task forkchoiceUpdatedV1_processed_skips_reorg_only_when_head_is_ancestor_of_finalized(int offset)
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        const int oldHead = 4;
        const int lastFinalized = 2;
        IReadOnlyList<ExecutionPayload> blocks = await BuildChainWithLoweredFinalized(chain, rpc, oldHead, lastFinalized);

        // Zero request-level finalized/safe so RejectIfInconsistent (which runs before the skip
        // check) does not reject the offset < 0 case where finalized > head. The skip check still
        // fires via the BlockTree's internal FinalizedHash set by the helper.
        int newHead = lastFinalized + offset;
        ForkchoiceStateV1 fcu = new(headBlockHash: blocks[newHead].BlockHash, finalizedBlockHash: Keccak.Zero, safeBlockHash: Keccak.Zero);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(fcu);
        Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        if (offset < 0)
        {
            // Skip path: the FCU returns Valid without reorging; the head stays at blocks[oldHead].
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(blocks[oldHead].BlockHash));
        }
        else
        {
            // No skip: the regular reorg path runs and the head is updated to blocks[newHead].
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(blocks[newHead].BlockHash));
        }
    }

    [TestCase(-1, TestName = "Unprocessed behind finalized")]
    [TestCase(0, TestName = "Unprocessed last finalized")]
    [TestCase(1, TestName = "Unprocessed after finalized")]
    public async Task forkchoiceUpdatedV1_unprocessed_skips_reorg_only_when_head_is_ancestor_of_finalized(int offset)
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        const int oldHead = 4;
        const int lastFinalized = 2;
        IReadOnlyList<ExecutionPayload> blocks = await BuildChainWithLoweredFinalized(chain, rpc, oldHead, lastFinalized);
        Hash256 finalized = blocks[lastFinalized].BlockHash!;

        int newHead = lastFinalized + offset;
        // Reset the candidate's WasProcessed flag (the block stays on the main chain) so the
        // FCU enters the unprocessed branch where the first skip check lives.
        FlipCanonicalMarkerTo(chain, blocks[newHead]);

        ForkchoiceStateV1 fcu = new(headBlockHash: blocks[newHead].BlockHash, finalizedBlockHash: finalized, safeBlockHash: finalized);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(fcu);

        if (offset < 0)
        {
            // Skip path: the unprocessed branch returns Valid early without falling through
            // to the sync logic.
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        }
        else
        {
            // No skip: the unprocessed branch falls through and returns Syncing.
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
        }
    }

    /// <summary>
    /// The ePBS shape: the head moves back to its parent, then a sibling without the old head's transactions becomes
    /// the head. The old head is never reported as the sibling's replaced block, so its transactions must come back
    /// through its removal from the main chain.
    /// </summary>
    [Test]
    public async Task forkchoiceUpdatedV1_to_the_head_parent_returns_the_head_txs_to_the_pool()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload parent = CreateParentBlockRequestOnHead(chain.BlockTree);
        Transaction[] transactions = BuildTransactions(chain, parent.BlockHash, TestItem.PrivateKeyB, TestItem.AddressF, 3, 10, out _, out _);
        chain.AddTransactions(transactions);
        Assert.That(chain.TxPool.GetPendingTransactionsCount(), Is.EqualTo(transactions.Length), "precondition: txs pooled");

        Task improved = chain.WaitForImprovedBlock(parent.BlockHash, transactions.Length);
        string payloadId = (await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(parent.BlockHash, Keccak.Zero, Keccak.Zero),
            new PayloadAttributes { Timestamp = parent.Timestamp + 12, PrevRandao = TestItem.KeccakA, SuggestedFeeRecipient = Address.Zero })).Data.PayloadId!;
        await improved;
        ExecutionPayload head = (await rpc.engine_getPayloadV1(Bytes.FromHexString(payloadId))).Data!;
        Assert.That((await rpc.engine_newPayloadV1(head)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        Task headInPool = chain.WaitForTxPoolHead(head.BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(head.BlockHash, Keccak.Zero, Keccak.Zero))).Data.PayloadStatus.Status,
            Is.EqualTo(PayloadStatus.Valid));
        await headInPool;
        Assert.That(chain.TxPool.GetPendingTransactionsCount(), Is.Zero, "precondition: the head included every pooled tx");

        ResultWrapper<ForkchoiceUpdatedV1Result> rewind = await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(parent.BlockHash, Keccak.Zero, Keccak.Zero));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewind.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(parent.BlockHash), "precondition: the head moved back to its parent");
        }

        ExecutionPayload sibling = await CreateBlockRequest(chain, parent, TestItem.AddressD);
        Assert.That((await rpc.engine_newPayloadV1(sibling)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        Task siblingInPool = chain.WaitForTxPoolHead(sibling.BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(new ForkchoiceStateV1(sibling.BlockHash, Keccak.Zero, Keccak.Zero))).Data.PayloadStatus.Status,
            Is.EqualTo(PayloadStatus.Valid));
        await siblingInPool;

        using (Assert.EnterMultipleScope())
        {
            foreach (Transaction tx in transactions)
            {
                Assert.That(chain.TxPool.TryGetPendingTransaction(tx.Hash!, out _), Is.True, $"tx with nonce {tx.Nonce} must be back in the pool");
            }
        }
    }

    [Test]
    public async Task rewinding_the_head_lets_the_node_execute_a_new_branch_from_there([Values] bool byHash)
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" },
                configurer: builder => builder.AddSingleton<ISyncModeSelector>(StaticSelector.Full));
        IEngineRpcModule rpc = chain.EngineRpcModule;

        IReadOnlyList<ExecutionPayload> blocks = await ProduceBranchV1(rpc, chain, 4, CreateParentBlockRequestOnHead(chain.BlockTree), setHead: true);
        Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(blocks[^1].BlockHash));

        IDebugRpcModule debug = chain.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        chain.Container.Resolve<Nethermind.Consensus.Processing.IBlockProcessingPauseControl>().Pause();
        // The loop releases the forkchoice's wait for the commit before it leaves the block, and the rewind refuses
        // until the loop is idle.
        Assert.That(() => chain.BlockProcessingQueue.IsEmpty && !chain.Container.Resolve<BlockProcessingTracker>().IsProcessingBlock, Is.True.After((int)GateTimeout.TotalMilliseconds, 10),
            "precondition: the paused processing loop has drained");
        ResultWrapper<bool> rewind = byHash
            ? debug.debug_resetHead(blocks[0].BlockHash!)
            : debug.debug_setHead(new BlockParameter(blocks[0].BlockNumber));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewind.Data, Is.True);
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(blocks[0].BlockHash));
        }

        TaskCompletionSource lockHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseLock = new();
        Task holder = Task.Run(() =>
        {
            using BlockTreeMutationLock.Scope scope = chain.Container.Resolve<BlockTreeMutationLock>().Enter();
            lockHeld.SetResult();
            if (!releaseLock.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("mutation lock was not released");
        });
        ResultWrapper<ForkchoiceUpdatedV1Result> pausedForkchoice;
        Task<ResultWrapper<ForkchoiceUpdatedV1Result>>? forkchoiceTask = null;
        try
        {
            await lockHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
            forkchoiceTask = Task.Run(() => rpc.engine_forkchoiceUpdatedV1(
                new ForkchoiceStateV1(blocks[^1].BlockHash!, Keccak.Zero, Keccak.Zero)));
            pausedForkchoice = await forkchoiceTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseLock.Set();
            await holder;
            if (forkchoiceTask is not null) await forkchoiceTask;
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pausedForkchoice.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(blocks[0].BlockHash));
        }

        chain.Container.Resolve<Nethermind.Consensus.Processing.IBlockProcessingPauseControl>().Resume();

        // A different prevRandao makes this a genuinely new block rather than a replay of blocks[1].
        IReadOnlyList<ExecutionPayload> replacement = await ProduceBranchV1(rpc, chain, 1, blocks[0], setHead: true, TestItem.KeccakE);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacement[0].BlockHash, Is.Not.EqualTo(blocks[1].BlockHash));
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(replacement[0].BlockHash));
        }
    }

    [Test]
    public async Task forkchoiceUpdated_accepts_lower_finalized_than_previous_but_rejects_safe_before_finalized()
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        IReadOnlyList<ExecutionPayload> blocks = await ProduceBranchV1(rpc, chain, 4, CreateParentBlockRequestOnHead(chain.BlockTree), setHead: true);

        ForkchoiceStateV1 higherFinalized = new(headBlockHash: blocks[3].BlockHash, finalizedBlockHash: blocks[2].BlockHash, safeBlockHash: blocks[2].BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> higherFinalizedResult = await rpc.engine_forkchoiceUpdatedV1(higherFinalized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(higherFinalizedResult.ErrorCode, Is.EqualTo(0));
            Assert.That(higherFinalizedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.FinalizedHash, Is.EqualTo(blocks[2].BlockHash));
            Assert.That(chain.BlockTree.LastFinalizedBlockLevel, Is.EqualTo(blocks[2].BlockNumber));
        }

        ForkchoiceStateV1 lowerFinalized = new(headBlockHash: blocks[3].BlockHash, finalizedBlockHash: blocks[1].BlockHash, safeBlockHash: blocks[2].BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> lowerFinalizedResult = await rpc.engine_forkchoiceUpdatedV1(lowerFinalized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowerFinalizedResult.ErrorCode, Is.EqualTo(0));
            Assert.That(lowerFinalizedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.FinalizedHash, Is.EqualTo(blocks[1].BlockHash));
            Assert.That(chain.BlockTree.LastFinalizedBlockLevel, Is.EqualTo(blocks[1].BlockNumber));
        }

        // Request-local spec ordering: safe must be at or after finalized.
        ForkchoiceStateV1 ordering = new(headBlockHash: blocks[3].BlockHash, finalizedBlockHash: blocks[2].BlockHash, safeBlockHash: blocks[1].BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(ordering)).ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidForkchoiceState));
    }

    [Test]
    public async Task forkchoiceUpdatedV1_should_allow_lower_finalized_than_previous_when_building_payload()
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        IReadOnlyList<ExecutionPayload> blocks = await ProduceBranchV1(rpc, chain, 4, CreateParentBlockRequestOnHead(chain.BlockTree), setHead: true);

        PayloadAttributes payloadAttributes = new()
        {
            Timestamp = blocks[3].Timestamp + 1,
            PrevRandao = TestItem.KeccakB,
            SuggestedFeeRecipient = TestItem.AddressC,
        };

        ForkchoiceStateV1 higherFinalized = new(headBlockHash: blocks[3].BlockHash, finalizedBlockHash: blocks[2].BlockHash, safeBlockHash: blocks[2].BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> higherFinalizedResult = await rpc.engine_forkchoiceUpdatedV1(higherFinalized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(higherFinalizedResult.ErrorCode, Is.EqualTo(0));
            Assert.That(higherFinalizedResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        }

        ForkchoiceStateV1 repeatedHead = new(headBlockHash: blocks[3].BlockHash, finalizedBlockHash: blocks[1].BlockHash, safeBlockHash: blocks[2].BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await rpc.engine_forkchoiceUpdatedV1(repeatedHead, payloadAttributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(0));
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(result.Data.PayloadId, Is.Not.Null);
        }
    }

    [TestCase(false, TestName = "forkchoiceUpdated_rejects_repeated_finalized_when_head_on_sibling_branch")]
    [TestCase(true, TestName = "forkchoiceUpdated_rejects_repeated_safe_when_head_on_sibling_branch")]
    public async Task forkchoiceUpdated_rejects_repeated_hash_when_head_on_sibling_branch(bool cachedSafe)
    {
        // A repeated finalized/safe hash must not bypass ancestry validation against the requested head.
        // The binding is (head, finalized, safe); if the head moves to a sibling branch that is not a
        // descendant of the previously-accepted hash, the FCU must be rejected.
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        // Common ancestor c1, then two branches diverge: c1 -> a1/b1 -> a2/b2
        ExecutionPayload c1 = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(c1)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload a1 = await CreateBlockRequest(chain, c1, TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(a1)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        ExecutionPayload a2 = await CreateBlockRequest(chain, a1, TestItem.AddressA);
        Assert.That((await rpc.engine_newPayloadV1(a2)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ExecutionPayload b1 = await CreateBlockRequest(chain, c1, TestItem.AddressB);
        Assert.That((await rpc.engine_newPayloadV1(b1)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        ExecutionPayload b2 = await CreateBlockRequest(chain, b1, TestItem.AddressB);
        Assert.That((await rpc.engine_newPayloadV1(b2)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

        // FCU1 on branch A: cache either finalized=a1 or safe=a1 (a1 is NOT an ancestor of b2).
        ForkchoiceStateV1 fcu1 = cachedSafe
            ? new(headBlockHash: a2.BlockHash, finalizedBlockHash: c1.BlockHash, safeBlockHash: a1.BlockHash)
            : new(headBlockHash: a2.BlockHash, finalizedBlockHash: a1.BlockHash, safeBlockHash: a1.BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(fcu1)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

        // FCU2: head on branch B, reusing the cached a1 as either safe or finalized.
        // a1 is NOT an ancestor of b2; must be rejected regardless of caching.
        ForkchoiceStateV1 fcu2 = cachedSafe
            ? new(headBlockHash: b2.BlockHash, finalizedBlockHash: c1.BlockHash, safeBlockHash: a1.BlockHash)
            : new(headBlockHash: b2.BlockHash, finalizedBlockHash: a1.BlockHash, safeBlockHash: b1.BlockHash);
        Assert.That((await rpc.engine_forkchoiceUpdatedV1(fcu2)).ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidForkchoiceState));
    }

    /// <summary>
    /// newPayload answers VALID before the block's state is committed, so a child built on the block right after
    /// the answer must wait for that commit rather than read state that is not there yet.
    /// </summary>
    [Test, NonParallelizable]
    public async Task CreateBlockRequest_waits_for_a_parent_still_committing()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayload parent = await CreateBlockRequest(chain, CreateParentBlockRequestOnHead(chain.BlockTree), TestItem.AddressA);

        using ManualResetEventSlim commitReleased = new(false);
        chain.BranchProcessor.BlockExecuted += (_, args) =>
        {
            if (args.Block.Hash == parent.BlockHash) commitReleased.Wait();
        };

        try
        {
            Assert.That((await rpc.engine_newPayloadV1(parent)).Data.Status, Is.EqualTo(PayloadStatus.Valid));

            Task<ExecutionPayload> child = CreateBlockRequest(chain, parent, TestItem.AddressA);
            Assert.That(child.IsCompleted, Is.False, "the parent's commit is still parked");

            commitReleased.Set();
            Assert.That((await rpc.engine_newPayloadV1(await child)).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        }
        finally
        {
            commitReleased.Set();
            // The processing thread must leave the gate before it is disposed.
            await chain.WaitForCommitted(parent.BlockHash);
        }
    }

    [Test]
    public async Task payloadV1_latest_block_after_reorg()
    {
        using MergeTestBlockchain chain =
            await CreateBlockchain(null, new MergeConfig() { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        Hash256 prevRandao1 = TestItem.KeccakA;
        Hash256 prevRandao2 = TestItem.KeccakB;
        Hash256 prevRandao3 = TestItem.KeccakC;

        {
            ForkchoiceStateV1 forkChoiceStateGen = new(chain.BlockTree.Head!.Hash!, chain.BlockTree.Head!.Hash!,
                chain.BlockTree.Head!.Hash!);
            ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResultGen =
                await rpc.engine_forkchoiceUpdatedV1(forkChoiceStateGen,
                    new PayloadAttributes()
                    {
                        Timestamp = Timestamper.UnixTime.Seconds,
                        PrevRandao = prevRandao1,
                        SuggestedFeeRecipient = Address.Zero
                    });
            Assert.That(forkchoiceUpdatedResultGen.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        }

        // Add one block
        ExecutionPayload executionPayloadV11 = await CreateBlockRequest(
            chain, CreateParentBlockRequestOnHead(chain.BlockTree),
            TestItem.AddressA);
        executionPayloadV11.PrevRandao = prevRandao1;

        TryCalculateHash(executionPayloadV11, out Hash256? hash1);
        executionPayloadV11.BlockHash = hash1;

        ResultWrapper<PayloadStatusV1> newPayloadResult1 = await rpc.engine_newPayloadV1(executionPayloadV11);
        Assert.That(newPayloadResult1.Data.Status, Is.EqualTo(PayloadStatus.Valid));

        ForkchoiceStateV1 forkChoiceState1 = new(executionPayloadV11.BlockHash,
            executionPayloadV11.BlockHash, executionPayloadV11.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult1 =
            await rpc.engine_forkchoiceUpdatedV1(forkChoiceState1,
                new PayloadAttributes()
                {
                    Timestamp = Timestamper.UnixTime.Seconds,
                    PrevRandao = prevRandao2,
                    SuggestedFeeRecipient = Address.Zero
                });
        Assert.That(forkchoiceUpdatedResult1.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));


        {
            ExecutionPayload executionPayloadV12 = await CreateBlockRequest(
                chain, executionPayloadV11,
                TestItem.AddressA);

            executionPayloadV12.PrevRandao = prevRandao3;

            TryCalculateHash(executionPayloadV12, out Hash256? hash);
            executionPayloadV12.BlockHash = hash;

            ResultWrapper<PayloadStatusV1> newPayloadResult2 = await rpc.engine_newPayloadV1(executionPayloadV12);
            Assert.That(newPayloadResult2.Data.Status, Is.EqualTo(PayloadStatus.Valid));

            ForkchoiceStateV1 forkChoiceState2 = new(executionPayloadV12.BlockHash,
                executionPayloadV11.BlockHash, executionPayloadV11.BlockHash);
            ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult2 =
                await rpc.engine_forkchoiceUpdatedV1(forkChoiceState2);
            Assert.That(forkchoiceUpdatedResult2.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

            Hash256 currentBlockHash = chain.BlockTree.Head!.Hash!;
            Assert.That(currentBlockHash == executionPayloadV12.BlockHash, Is.True);
        }

        // re-org
        {
            ExecutionPayload executionPayloadV13 = await CreateBlockRequest(chain, executionPayloadV11, TestItem.AddressA);

            executionPayloadV13.PrevRandao = prevRandao2;

            TryCalculateHash(executionPayloadV13, out Hash256? hash);
            executionPayloadV13.BlockHash = hash;

            ResultWrapper<PayloadStatusV1> newPayloadResult3 = await rpc.engine_newPayloadV1(executionPayloadV13);
            Assert.That(newPayloadResult3.Data.Status, Is.EqualTo(PayloadStatus.Valid));

            ForkchoiceStateV1 forkChoiceState3 = new(executionPayloadV13.BlockHash,
                executionPayloadV11.BlockHash, executionPayloadV11.BlockHash);
            ResultWrapper<ForkchoiceUpdatedV1Result> forkchoiceUpdatedResult3 =
                await rpc.engine_forkchoiceUpdatedV1(forkChoiceState3);
            Assert.That(forkchoiceUpdatedResult3.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));

            Hash256 currentBlockHash = chain.BlockTree.Head!.Hash!;
            Assert.That(currentBlockHash != forkChoiceState3.HeadBlockHash ||
                        currentBlockHash == forkChoiceState3.SafeBlockHash ||
                        currentBlockHash == forkChoiceState3.FinalizedBlockHash, Is.False);
        }
    }

    [Test]
    public async Task Should_return_ClientVersionV1([Values] bool callerVersionGiven)
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        ClientVersionV1 callerVersion = callerVersionGiven
            ? new() { Code = "LH", Name = "Lighthouse", Version = "v7.0.0", Commit = "deadbeef" }
            : default;

        ResultWrapper<ClientVersionV1[]> result = rpcModule.engine_getClientVersionV1(callerVersion);

        Assert.That(result.Data, Is.EqualTo([new ClientVersionV1()]));
    }

    [Test]
    public async Task Should_return_capabilities()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(FocilBogota);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        IOrderedEnumerable<string> expected = typeof(IEngineRpcModule).GetMethods()
            .Select(static m => m.Name)
            .Where(static m => !m.Equals(nameof(IEngineRpcModule.engine_exchangeCapabilities), StringComparison.Ordinal)
                            && !m.Equals(nameof(IEngineRpcModule.engine_exchangeTransitionConfigurationV1), StringComparison.Ordinal))
            .Order();

        ResultWrapper<IReadOnlyList<string>> result = rpcModule.engine_exchangeCapabilities(expected);

        // The advertised list mixes JSON-RPC method names and SSZ-REST paths per spec.
        // Filter to JSON-RPC names by intersecting with reflection over IEngineRpcModule.
        HashSet<string> jsonRpcMethodNames = [.. typeof(IEngineRpcModule).GetMethods().Select(static m => m.Name)];
        Assert.That(result.Data.Where(jsonRpcMethodNames.Contains), Is.EquivalentTo(expected));
    }

    [Test]
    public void Should_return_expected_capabilities_for_mainnet()
    {
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/foundation.json");
        ChainSpec chainSpec = loader.LoadEmbeddedOrFromFile(path);
        ChainSpecBasedSpecProvider specProvider = new(chainSpec);
        EngineRpcCapabilitiesProvider engineRpcCapabilitiesProvider = new(specProvider);
        string[] result = [.. engineRpcCapabilitiesProvider.GetJsonRpcCapabilities()
            .Where(kv => kv.Value.IsEnabled())
            .Select(kv => kv.Key)];
        string[] expectedMethods =
        [
            nameof(IEngineRpcModule.engine_getClientVersionV1),

            nameof(IEngineRpcModule.engine_getPayloadV1),
            nameof(IEngineRpcModule.engine_forkchoiceUpdatedV1),
            nameof(IEngineRpcModule.engine_newPayloadV1),

            nameof(IEngineRpcModule.engine_getPayloadV2),
            nameof(IEngineRpcModule.engine_forkchoiceUpdatedV2),
            nameof(IEngineRpcModule.engine_newPayloadV2),
            nameof(IEngineRpcModule.engine_getPayloadBodiesByHashV1),
            nameof(IEngineRpcModule.engine_getPayloadBodiesByRangeV1),

            nameof(IEngineRpcModule.engine_getPayloadV3),
            nameof(IEngineRpcModule.engine_forkchoiceUpdatedV3),
            nameof(IEngineRpcModule.engine_newPayloadV3),
            nameof(IEngineRpcModule.engine_getBlobsV1),

            nameof(IEngineRpcModule.engine_getPayloadV4),
            nameof(IEngineRpcModule.engine_newPayloadV4),
            nameof(IEngineRpcModule.engine_newPayloadWithWitnessV4),

            nameof(IEngineRpcModule.engine_getPayloadV5),
            nameof(IEngineRpcModule.engine_getBlobsV2),
            nameof(IEngineRpcModule.engine_getBlobsV3),

            nameof(IEngineRpcModule.engine_getPayloadV6),
            nameof(IEngineRpcModule.engine_newPayloadV5),
            nameof(IEngineRpcModule.engine_forkchoiceUpdatedV4),
            nameof(IEngineRpcModule.engine_getPayloadBodiesByHashV2),
            nameof(IEngineRpcModule.engine_getPayloadBodiesByRangeV2),
            nameof(IEngineRpcModule.engine_newPayloadWithWitnessV5),
            nameof(IEngineRpcModule.engine_getBlobsV4)
        ];
        Assert.That(result, Is.EquivalentTo(expectedMethods));
    }

    public static IEnumerable<TestCaseData> WitnessJsonRpcCapabilitiesCases()
    {
        yield return new TestCaseData(Cancun.Instance, Array.Empty<string>())
            .SetName(nameof(WitnessJsonRpcCapabilitiesAreForkGated) + "_for_Cancun");
        yield return new TestCaseData(Prague.Instance, (string[])
        [
            nameof(IEngineRpcModule.engine_newPayloadWithWitnessV4)
        ]).SetName(nameof(WitnessJsonRpcCapabilitiesAreForkGated) + "_for_Prague");
        yield return new TestCaseData(Amsterdam.Instance, (string[])
        [
            nameof(IEngineRpcModule.engine_newPayloadWithWitnessV4),
            nameof(IEngineRpcModule.engine_newPayloadWithWitnessV5)
        ]).SetName(nameof(WitnessJsonRpcCapabilitiesAreForkGated) + "_for_Amsterdam");
        yield return new TestCaseData(FocilBogota, (string[])
        [
            nameof(IEngineRpcModule.engine_newPayloadWithWitnessV4),
            nameof(IEngineRpcModule.engine_newPayloadWithWitnessV5),
            nameof(IEngineRpcModule.engine_newPayloadWithWitnessV6)
        ]).SetName(nameof(WitnessJsonRpcCapabilitiesAreForkGated) + "_for_Bogota");
    }

    [TestCaseSource(nameof(WitnessJsonRpcCapabilitiesCases))]
    public void WitnessJsonRpcCapabilitiesAreForkGated(IReleaseSpec releaseSpec, string[] expectedMethods)
    {
        EngineRpcCapabilitiesProvider provider = new(new TestSingleReleaseSpecProvider(releaseSpec));
        string[] methods = [.. provider.GetJsonRpcCapabilities()
            .Where(static capability => capability.Value.IsEnabled()
                && capability.Key.StartsWith("engine_newPayloadWithWitness", StringComparison.Ordinal))
            .Select(static capability => capability.Key)];

        Assert.That(methods, Is.EquivalentTo(expectedMethods));
    }

    public static IEnumerable<TestCaseData> WitnessJsonRpcCapabilitiesWithoutWarningsCases()
    {
        yield return new TestCaseData(Prague.Instance, nameof(IEngineRpcModule.engine_newPayloadWithWitnessV4))
            .SetName(nameof(WitnessJsonRpcCapabilityDoesNotWarnWhenMissing) + "_for_V4");
        yield return new TestCaseData(Amsterdam.Instance, nameof(IEngineRpcModule.engine_newPayloadWithWitnessV5))
            .SetName(nameof(WitnessJsonRpcCapabilityDoesNotWarnWhenMissing) + "_for_V5");
        yield return new TestCaseData(FocilBogota, nameof(IEngineRpcModule.engine_newPayloadWithWitnessV6))
            .SetName(nameof(WitnessJsonRpcCapabilityDoesNotWarnWhenMissing) + "_for_V6");
    }

    [TestCaseSource(nameof(WitnessJsonRpcCapabilitiesWithoutWarningsCases))]
    public void WitnessJsonRpcCapabilityDoesNotWarnWhenMissing(IReleaseSpec releaseSpec, string method)
    {
        EngineRpcCapabilitiesProvider provider = new(new TestSingleReleaseSpecProvider(releaseSpec));
        RpcCapabilityOptions capability = provider.GetEngineCapabilities()[method];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capability.IsEnabled(), Is.True);
            Assert.That(capability.ShouldWarnIfMissing(), Is.False);
        }
    }

    [Test]
    public async Task Should_warn_for_missing_capabilities()
    {
        ILogManager loggerManager = Substitute.For<ILogManager>();
        InterfaceLogger iLogger = Substitute.For<InterfaceLogger>();
        iLogger.IsWarn.Returns(true);
        ILogger logger = new(iLogger);
        loggerManager.GetClassLogger<ExchangeCapabilitiesHandler>().Returns(logger);

        using MergeTestBlockchain chain = await CreateBaseBlockchain()
            .BuildMergeTestBlockchain(configurer: builder => builder
                .AddSingleton<ISpecProvider>(new TestSingleReleaseSpecProvider(Prague.Instance))
                .AddSingleton<ILogManager>(loggerManager));

        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        string[] list = new[]
        {
            nameof(IEngineRpcModule.engine_forkchoiceUpdatedV3),
            nameof(IEngineRpcModule.engine_newPayloadV3),
            nameof(IEngineRpcModule.engine_newPayloadV4),
            nameof(IEngineRpcModule.engine_getPayloadV3)
        };

        ResultWrapper<IReadOnlyList<string>> result = rpcModule.engine_exchangeCapabilities(list);

        chain.LogManager.GetClassLogger<ExchangeCapabilitiesHandler>().UnderlyingLogger.Received().Warn(
            Arg.Is<string>(static a =>
                a.Contains(nameof(IEngineRpcModule.engine_getPayloadV4), StringComparison.Ordinal)));
    }

    [Test]
    public async Task Should_not_warn_for_missing_ssz_rest_paths()
    {
        ILogManager loggerManager = Substitute.For<ILogManager>();
        InterfaceLogger iLogger = Substitute.For<InterfaceLogger>();
        iLogger.IsWarn.Returns(true);
        ILogger logger = new(iLogger);
        loggerManager.GetClassLogger<ExchangeCapabilitiesHandler>().Returns(logger);

        using MergeTestBlockchain chain = await CreateBaseBlockchain()
            .BuildMergeTestBlockchain(configurer: builder => builder
                .AddSingleton<ISpecProvider>(new TestSingleReleaseSpecProvider(Prague.Instance))
                .AddSingleton<ILogManager>(loggerManager));

        EngineRpcCapabilitiesProvider provider = new(new TestSingleReleaseSpecProvider(Prague.Instance));
        string[] list = [.. provider.GetJsonRpcCapabilities().Where(kv => kv.Value.IsEnabled()).Select(kv => kv.Key)];

        chain.EngineRpcModule.engine_exchangeCapabilities(list);

        chain.LogManager.GetClassLogger<ExchangeCapabilitiesHandler>().UnderlyingLogger.DidNotReceive()
            .Warn(Arg.Any<string>());
    }

    private static readonly string[] SszRestPathsParis =
    [
        SszRestPaths.PostPayloads,
        SszRestPaths.GetPayloads,
        SszRestPaths.PostForkchoice,
        SszRestPaths.GetCapabilities,
        SszRestPaths.GetIdentity,
    ];

    private static readonly string[] SszRestPathsShanghai =
    [
        SszRestPaths.PostBodiesByHash,
        SszRestPaths.GetBodiesByRange,
    ];

    private static readonly string[] SszRestPathsCancun =
    [
        SszRestPaths.PostBlobsV1,
    ];

    // Prague adds new method versions (newPayloadV4/getPayloadV4) but no new REST path.
    private static readonly string[] SszRestPathsPrague = [];

    private static readonly string[] SszRestPathsOsaka =
    [
        SszRestPaths.PostBlobsV2,
        SszRestPaths.PostBlobsV3,
    ];

    // Amsterdam adds new method versions (newPayloadV5/getPayloadV6/fcuV4/bodies V2) and
    // introduces the blobs V4 and witness endpoints.
    private static readonly string[] SszRestPathsAmsterdam =
    [
        SszRestPaths.PostBlobsV4,
        SszRestPaths.PostPayloadsWitness,
        SszRestPaths.GetPayloadsWitness,
    ];

    public static IEnumerable<TestCaseData> SszRestPathsAdvertisedCases()
    {
        yield return new TestCaseData(
            Osaka.Instance,
            (string[])[.. SszRestPathsParis, .. SszRestPathsShanghai, .. SszRestPathsCancun, .. SszRestPathsPrague, .. SszRestPathsOsaka])
            .SetName(nameof(SszRestPathsAreAdvertised) + "_for_Osaka");

        yield return new TestCaseData(
            Amsterdam.Instance,
            (string[])[.. SszRestPathsParis, .. SszRestPathsShanghai, .. SszRestPathsCancun, .. SszRestPathsPrague, .. SszRestPathsOsaka, .. SszRestPathsAmsterdam])
            .SetName(nameof(SszRestPathsAreAdvertised) + "_for_Amsterdam");
    }

    [TestCaseSource(nameof(SszRestPathsAdvertisedCases))]
    public void SszRestPathsAreAdvertised(IReleaseSpec releaseSpec, string[] expectedPaths)
    {
        ISpecProvider specProvider = new TestSingleReleaseSpecProvider(releaseSpec);
        EngineRpcCapabilitiesProvider engineRpcCapabilitiesProvider = new(specProvider);

        string[] result = [.. engineRpcCapabilitiesProvider.GetSszRestPaths()
            .Where(kv => kv.Value.IsEnabled())
            .Select(kv => kv.Key)];

        Assert.That(result, Is.EquivalentTo(expectedPaths));
    }

    private async Task<ExecutionPayload> BuildAndGetPayloadResult(
        IEngineRpcModule rpc, MergeTestBlockchain chain, Hash256 headBlockHash, Hash256 finalizedBlockHash,
        Hash256 safeBlockHash,
        ulong timestamp, Hash256 random, Address feeRecipient, bool waitForBlockImprovement = true)
    {
        Task blockImprovementWait = waitForBlockImprovement
            ? chain.WaitForImprovedBlock()
            : Task.CompletedTask;

        ForkchoiceStateV1 forkchoiceState = new(headBlockHash, finalizedBlockHash, safeBlockHash);
        PayloadAttributes payloadAttributes =
            new() { Timestamp = timestamp, PrevRandao = random, SuggestedFeeRecipient = feeRecipient };
        string payloadId = rpc.engine_forkchoiceUpdatedV1(forkchoiceState, payloadAttributes).Result.Data.PayloadId!;
        await blockImprovementWait;
        ResultWrapper<ExecutionPayload?> getPayloadResult =
            await rpc.engine_getPayloadV1(Bytes.FromHexString(payloadId));
        return getPayloadResult.Data!;
    }

    private async Task<ExecutionPayload> BuildAndGetPayloadResult(MergeTestBlockchain chain,
        IEngineRpcModule rpc, PayloadAttributes payloadAttributes)
    {
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Hash256 parentHead = chain.BlockTree.Head!.ParentHash!;

        return await BuildAndGetPayloadResult(rpc, chain, startingHead, parentHead, startingHead,
            payloadAttributes.Timestamp, payloadAttributes.PrevRandao!, payloadAttributes.SuggestedFeeRecipient!);
    }

    private async Task<ExecutionPayload> BuildAndGetPayloadResult(MergeTestBlockchain chain,
        IEngineRpcModule rpc)
    {
        Hash256 startingHead = chain.BlockTree.HeadHash!;
        Hash256 parentHead = chain.BlockTree.Head!.ParentHash!;

        ulong timestamp = Timestamper.UnixTime.Seconds;
        Hash256 random = Keccak.Zero;
        Address feeRecipient = Address.Zero;

        return await BuildAndGetPayloadResult(rpc, chain, startingHead, parentHead, startingHead,
            timestamp, random, feeRecipient);
    }

    public static IEnumerable<TestCaseData> ForkchoiceUpdatedFieldValidationTestCases
    {
        get
        {
            static PayloadAttributes Attrs(
                Withdrawal[]? withdrawals = null,
                Hash256? parentBeaconBlockRoot = null,
                ulong? slotNumber = null,
                ulong? targetGasLimit = null,
                Action<PayloadAttributes>? mutate = null)
            {
                PayloadAttributes attrs = new()
                {
                    Timestamp = 1,
                    PrevRandao = Keccak.Zero,
                    SuggestedFeeRecipient = Address.Zero,
                    Withdrawals = withdrawals,
                    ParentBeaconBlockRoot = parentBeaconBlockRoot,
                    SlotNumber = slotNumber,
                    TargetGasLimit = targetGasLimit,
                };
                mutate?.Invoke(attrs);
                return attrs;
            }

            static TestCaseData InvalidFieldCase(IReleaseSpec spec, string method, PayloadAttributes attrs, string testName) =>
                new(spec, method, attrs)
                {
                    TestName = testName,
                    ExpectedResult = MergeErrorCodes.InvalidPayloadAttributes,
                };

            yield return InvalidFieldCase(Paris.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV1), Attrs(mutate: a => a.Timestamp = 0), "FCUv1 Timestamp zero");
            yield return InvalidFieldCase(Paris.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV1), Attrs(mutate: a => a.PrevRandao = null), "FCUv1 PrevRandao null");
            yield return InvalidFieldCase(Paris.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV1), Attrs(mutate: a => a.SuggestedFeeRecipient = null), "FCUv1 SuggestedFeeRecipient null");

            yield return InvalidFieldCase(Cancun.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV3), Attrs(parentBeaconBlockRoot: Keccak.Zero), "FCUv3 Withdrawals null");
            yield return InvalidFieldCase(Amsterdam.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV4), Attrs(parentBeaconBlockRoot: Keccak.Zero, slotNumber: 1, targetGasLimit: 30_000_000), "FCUv4 Withdrawals null");
            yield return InvalidFieldCase(Amsterdam.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV4), Attrs(withdrawals: [], slotNumber: 1, targetGasLimit: 30_000_000), "FCUv4 ParentBeaconBlockRoot null");
            yield return InvalidFieldCase(Amsterdam.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV4), Attrs(withdrawals: [], parentBeaconBlockRoot: Keccak.Zero, targetGasLimit: 30_000_000), "FCUv4 SlotNumber null");
            yield return InvalidFieldCase(Amsterdam.Instance, nameof(IEngineRpcModule.engine_forkchoiceUpdatedV4), Attrs(withdrawals: [], parentBeaconBlockRoot: Keccak.Zero, slotNumber: 1), "FCUv4 TargetGasLimit null");
        }
    }

    [TestCaseSource(nameof(ForkchoiceUpdatedFieldValidationTestCases))]
    public async Task<int> ForkchoiceUpdated_should_validate_payload_attributes_fields(
        IReleaseSpec releaseSpec, string method, PayloadAttributes payloadAttributes)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(releaseSpec: releaseSpec);
        IEngineRpcModule rpcModule = chain.EngineRpcModule;
        ForkchoiceStateV1 fcuState = new(chain.BlockTree.HeadHash!, chain.BlockTree.HeadHash!, chain.BlockTree.HeadHash!);

        // Set a valid timestamp relative to the chain head if test case left it non-zero
        if (payloadAttributes.Timestamp != 0)
            payloadAttributes.Timestamp = chain.BlockTree.Head!.Timestamp + 1;

        string response = await RpcTest.TestSerializedRequest(rpcModule, method,
            chain.JsonSerializer.Serialize(fcuState),
            chain.JsonSerializer.Serialize(payloadAttributes));
        JsonRpcErrorResponse errorResponse = chain.JsonSerializer.Deserialize<JsonRpcErrorResponse>(response)!;

        return errorResponse.Error?.Code ?? ErrorCodes.None;
    }

    protected virtual BlockBuilder BuildNewBlock(Block head)
        => Build.A.Block.WithNumber(head.Number)
            .WithParent(head)
            .WithNonce(0)
            .WithDifficulty(1000000)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"));

    protected virtual BlockBuilder BuildOneMoreTerminalBlock(Block head, bool correctStateRoot = true)
        => Build.A.Block.WithNumber(head.Number)
            .WithParent(head)
            .WithNonce(0)
            .WithDifficulty(900000)
            .WithStateRoot(new Hash256(correctStateRoot ? "0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f" : "0x1ef7300d8961797263939a3d29bfba4ccf1702fabf02d8ad7a20b454edb6fd2f"));
}
