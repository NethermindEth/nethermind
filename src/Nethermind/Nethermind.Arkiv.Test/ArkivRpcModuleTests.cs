// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.JsonRpc;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

public class ArkivRpcModuleTests
{
    // arkiv-reth takes a JSON number, whose raw text the binder hands over; the eth_* habit is a hex quantity.
    [TestCase("739018", 739018UL)]
    [TestCase("0xb46ca", 739018UL)]
    [TestCase(null, null)]
    [TestCase("latest", null)]
    public void Block_argument_takes_numbers_and_quantities(string? block, ulong? expected)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ArkivRpcModule.TryBlock(block, out ulong? number), Is.True);
            Assert.That(number, Is.EqualTo(expected));
        }
    }

    [TestCase("pending")]
    [TestCase("-1")]
    [TestCase("0xzz")]
    public void Block_argument_refuses_anything_else(string block) =>
        Assert.That(ArkivRpcModule.TryBlock(block, out _), Is.False);
}

[TestFixture]
[NonParallelizable]
public class ArkivCanonicalRpcTests : RabdiTestBase
{
    [Test]
    public void Entity_reads_require_the_canonical_store_head_and_recover_after_a_forkchoice_change()
    {
        Block canonical = B(10);
        Block sibling = AddToTree(RabdiFixture.Sibling(canonical));
        using ArkivChain chain = NodeAt(10, out IBlockTree blockTree, out ArkivRpcModule rpc);
        Hash256 key = Keccak.Zero;

        AssertSuccess(rpc.arkiv_getEntity(key));
        AssertSuccess(rpc.arkiv_getEntity(key, "1"));
        AssertSuccess(rpc.arkiv_debugEntityExists(key));
        AssertSuccess(rpc.arkiv_debugEntityExists(key, "1"));
        AssertSuccess(rpc.arkiv_query("*"));
        AssertSuccess(rpc.arkiv_getEntityCount());

        blockTree.Head.Returns(sibling);
        ResultWrapper<JsonElement?>[] rejected =
        [
            rpc.arkiv_getEntity(key),
            rpc.arkiv_getEntity(key, "1"),
            rpc.arkiv_debugEntityExists(key),
            rpc.arkiv_debugEntityExists(key, "1"),
            rpc.arkiv_query("*"),
            rpc.arkiv_getEntityCount(),
        ];
        AssertUnavailable(rejected[0], canonical.Number, canonical.Number);
        AssertUnavailable(rejected[1], 1, canonical.Number);
        AssertUnavailable(rejected[2], canonical.Number, canonical.Number);
        AssertUnavailable(rejected[3], 1, canonical.Number);
        AssertUnavailable(rejected[4], canonical.Number, canonical.Number);
        AssertUnavailable(rejected[5], canonical.Number, canonical.Number);

        blockTree.Head.Returns((Block?)null);
        AssertUnavailable(rpc.arkiv_getEntityCount(), canonical.Number, canonical.Number);

        blockTree.Head.Returns(canonical);
        AssertSuccess(rpc.arkiv_getEntityCount());
    }

    [Test]
    public void Entity_history_gap_survives_an_off_and_on_restart_with_the_same_store()
    {
        int knownHeight = RabdiFixture.EntityBlockIndexes.First() + 1;
        int disabledEnd = knownHeight + 9;
        Block canonical = B(knownHeight + 11);
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(canonical);
        MemDb db = new();
        Hash256 key = null!;

        using (ArkivChain chain = OpenNode(db, blockTree: blockTree))
        {
            chain.ExecuteBlocks(1, knownHeight - 1);
            key = chain.Execute(B(knownHeight), commit: true).Entities[0].Key;
        }
        using (ArkivChain chain = OpenNode(db, entityHistory: false, blockTree: blockTree)) chain.ExecuteBlocks(knownHeight + 1, disabledEnd);
        using (ArkivChain chain = OpenNode(db, blockTree: blockTree)) chain.ExecuteBlocks(disabledEnd + 1, (int)canonical.Number);

        using ArkivChain reopened = OpenNode(db, blockTree: blockTree);
        ArkivRpcModule rpc = new(reopened, blockTree);
        ulong gapHeight = (ulong)knownHeight + 1;
        ulong laterHeight = canonical.Number - 1;

        using (Assert.EnterMultipleScope())
        {
            AssertSuccess(rpc.arkiv_getEntity(key, knownHeight.ToString()));
            AssertUnavailable(rpc.arkiv_getEntity(key, gapHeight.ToString()), gapHeight, canonical.Number);
            AssertUnavailable(rpc.arkiv_debugEntityExists(key, gapHeight.ToString()), gapHeight, canonical.Number);
            AssertUnavailable(rpc.arkiv_getEntity(key, laterHeight.ToString()), laterHeight, canonical.Number);
            AssertUnavailable(rpc.arkiv_debugEntityExists(key, laterHeight.ToString()), laterHeight, canonical.Number);
            AssertSuccess(rpc.arkiv_getEntity(key));
            AssertSuccess(rpc.arkiv_debugEntityExists(key));
            AssertSuccess(rpc.arkiv_getEntityCount());
        }
    }

    /// <summary>The store commits block 9 and holds 10; the canonical tip is 10, the held child, or 11, which is not the store's.</summary>
    [Test]
    public void A_refusal_reports_the_requested_block_and_the_committed_height([Values] bool heldParentView)
    {
        const ulong Committed = 9;
        using ArkivChain chain = NodeAt(10, out IBlockTree blockTree, out ArkivRpcModule rpc, holdHeadBlock: true, entityHistory: false);
        if (!heldParentView) blockTree.Head.Returns(B(11));
        Hash256 key = Keccak.Zero;

        Assert.That(chain.Head.Number, Is.EqualTo(Committed));
        AssertUnavailable(rpc.arkiv_query("*", JsonSerializer.SerializeToElement(new { atBlock = "0x1" })), 1, Committed);
        AssertUnavailable(rpc.arkiv_getEntityCount(JsonSerializer.SerializeToElement(new { block = 1 })), 1, Committed);
        AssertUnavailable(rpc.arkiv_getEntity(key, "1"), 1, Committed);
        AssertUnavailable(rpc.arkiv_debugEntityExists(key, "0x1"), 1, Committed);
        if (heldParentView)
        {
            AssertSuccess(rpc.arkiv_getEntityCount());
            AssertSuccess(rpc.arkiv_getEntity(key));
            AssertSuccess(rpc.arkiv_debugEntityExists(key));
        }
        else
        {
            AssertUnavailable(rpc.arkiv_getEntityCount(), Committed, Committed);
            AssertUnavailable(rpc.arkiv_query("*"), Committed, Committed);
        }
    }

    /// <summary>The HTTP server would answer a node short of resources with status 503.</summary>
    [Test]
    public void A_refused_cursor_is_not_reported_as_the_nodes_own_limit()
    {
        using ArkivChain chain = NodeAt(1, out _, out ArkivRpcModule rpc);

        ResultWrapper<JsonElement?> refused = rpc.arkiv_query("*", JsonSerializer.SerializeToElement(new { cursor = "not a cursor" }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ErrorCode, Is.EqualTo(ErrorCodes.LimitExceeded), refused.Result.Error);
            Assert.That(refused.HasErrorData, Is.True);
            Assert.That(refused.Data?.GetProperty("message").GetString(), Is.EqualTo(refused.Result.Error));
            Assert.That(JsonRpcResponseWriter.IsResourceUnavailableError(refused), Is.False);
        }
    }

    /// <summary>A node that executed blocks 1 to <paramref name="tip"/>, the canonical tip.</summary>
    private ArkivChain NodeAt(int tip, out IBlockTree blockTree, out ArkivRpcModule rpc, bool holdHeadBlock = false, bool entityHistory = true)
    {
        blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(B(tip));
        ArkivChain chain = OpenNode(new MemDb(), holdHeadBlock: holdHeadBlock, entityHistory: entityHistory, blockTree: blockTree);
        chain.ExecuteBlocks(1, tip);
        rpc = new ArkivRpcModule(chain, blockTree);
        return chain;
    }

    private static void AssertSuccess(ResultWrapper<JsonElement?> response) =>
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success));

    private static void AssertUnavailable(ResultWrapper<JsonElement?> response, ulong requested, ulong latest)
    {
        string message = $"block {requested} is unavailable: state for this block is not retained";
        JsonElement data = response.Data!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.ErrorCode, Is.EqualTo(-32006));
            Assert.That(response.Result.Error, Is.EqualTo(message));
            Assert.That(data.GetProperty("requested").GetUInt64(), Is.EqualTo(requested));
            Assert.That(data.GetProperty("latest").GetUInt64(), Is.EqualTo(latest));
            Assert.That(data.GetProperty("message").GetString(), Is.EqualTo(message));
        }
    }
}
