// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Arkiv.Native;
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
    // arkiv-reth takes the block as a JSON number; the eth_* habit is a hex quantity. Both must work.
    // What Nethermind's binder hands a string parameter: a JSON number's raw text, or a JSON string's value.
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
public class ArkivCanonicalRpcTests
{
    private static readonly byte[] HistoryTrackingKey = [0x05, (byte)'T'];
    private string _directory = null!;
    private MemDb _db = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-rpc-tests-" + Guid.NewGuid().ToString("N"));
        _db = new MemDb();
        _tree = [];
        foreach (Block block in RabdiFixture.Blocks) _tree[block.Hash!] = block;
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void Entity_reads_require_the_canonical_store_head_and_recover_after_a_forkchoice_change()
    {
        Block canonical = RabdiFixture.Blocks[9];
        Block sibling = RabdiFixture.Sibling(canonical);
        _tree[sibling.Hash!] = sibling;
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(canonical);
        using ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree);
        for (int number = 1; number <= (int)canonical.Number; number++) chain.Execute(RabdiFixture.Blocks[number - 1], commit: true);
        ArkivRpcModule rpc = new(chain, blockTree);
        Hash256 key = new("0x0000000000000000000000000000000000000000000000000000000000000000");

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
    public void Held_canonical_child_keeps_the_committed_parent_state_available()
    {
        Block committedParent = RabdiFixture.Blocks[8];
        Block canonicalChild = RabdiFixture.Blocks[9];
        Block laterChild = RabdiFixture.Blocks[10];
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(canonicalChild);
        using ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree, holdHeadBlock: true);
        for (int number = 1; number <= (int)canonicalChild.Number; number++) chain.Execute(RabdiFixture.Blocks[number - 1], commit: true);
        ArkivRpcModule rpc = new(chain, blockTree);

        Assert.That(chain.Head, Is.EqualTo((committedParent.Number, committedParent.Hash!)));
        AssertSuccess(rpc.arkiv_getEntityCount());

        blockTree.Head.Returns(laterChild);
        AssertUnavailable(rpc.arkiv_getEntityCount(), committedParent.Number, committedParent.Number);

        blockTree.Head.Returns(canonicalChild);
        AssertSuccess(rpc.arkiv_getEntityCount());
    }

    [Test]
    public void Disabled_entity_history_refuses_past_entity_reads_but_keeps_latest_available()
    {
        Block canonical = RabdiFixture.Blocks[9];
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(canonical);
        using ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree, entityHistory: false);
        for (int number = 1; number <= (int)canonical.Number; number++) chain.Execute(RabdiFixture.Blocks[number - 1], commit: true);
        ArkivRpcModule rpc = new(chain, blockTree);
        Hash256 key = new("0x0000000000000000000000000000000000000000000000000000000000000000");

        AssertUnavailable(rpc.arkiv_getEntity(key, "1"), 1, canonical.Number);
        AssertUnavailable(rpc.arkiv_debugEntityExists(key, "1"), 1, canonical.Number);
        AssertSuccess(rpc.arkiv_getEntity(key));
        AssertSuccess(rpc.arkiv_debugEntityExists(key));
    }

    [Test]
    public void Entity_history_gap_survives_an_off_and_on_restart_with_the_same_store()
    {
        int knownHeight = RabdiFixture.EntityBlockIndexes.First() + 1;
        int disabledEnd = knownHeight + 9;
        Block canonical = RabdiFixture.Blocks[knownHeight + 10];
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(canonical);
        Hash256 key = null!;

        using (ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree))
        {
            for (int number = 1; number <= knownHeight; number++)
            {
                ArkivBlockResult result = chain.Execute(RabdiFixture.Blocks[number - 1], commit: true);
                if (number == knownHeight) key = result.Entities[0].Key;
            }
        }

        using (ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree, entityHistory: false))
        {
            for (int number = knownHeight + 1; number <= disabledEnd; number++)
                chain.Execute(RabdiFixture.Blocks[number - 1], commit: true);
        }

        using (ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree))
        {
            for (int number = disabledEnd + 1; number <= (int)canonical.Number; number++)
                chain.Execute(RabdiFixture.Blocks[number - 1], commit: true);
        }

        using ArkivChain reopened = RabdiFixture.OpenChain(_directory, _db, blockTree);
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

    [Test]
    public void A_complete_legacy_archive_without_history_tracking_answers_past_reads_once_checked()
    {
        int knownHeight = RabdiFixture.EntityBlockIndexes.First() + 1;
        Block canonical = RabdiFixture.Blocks[knownHeight + 9];
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(canonical);
        Hash256 key = null!;
        string? original;

        using (ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree))
        {
            for (int number = 1; number <= (int)canonical.Number; number++)
            {
                ArkivBlockResult result = chain.Execute(RabdiFixture.Blocks[number - 1], commit: true);
                if (number == knownHeight) key = result.Entities[0].Key;
            }
            original = new ArkivRpcModule(chain, blockTree).arkiv_getEntity(key, knownHeight.ToString()).Data?.GetRawText();
        }

        // As an earlier version left the database: no history-tracking stamp. Every block's cached result reaches its
        // header's root, so the first read's check finds the archive complete.
        _db[HistoryTrackingKey] = null;

        using ArkivChain reopened = RabdiFixture.OpenChain(_directory, _db, blockTree);
        ArkivRpcModule rpc = new(reopened, blockTree);
        ResultWrapper<JsonElement?> atCreation = rpc.arkiv_getEntity(key, knownHeight.ToString());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(original, Is.Not.Null, "the entity exists at its creation block");
            AssertSuccess(atCreation);
            Assert.That(atCreation.Data?.GetRawText(), Is.EqualTo(original));
            AssertSuccess(rpc.arkiv_getEntity(key, "1"));
            AssertSuccess(rpc.arkiv_getEntity(key));
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }), "the check stamped the database");
        }
    }

    [TestCase(true, TestName = "A_refusal_reports_the_requested_block_and_the_committed_height(held parent view)")]
    [TestCase(false, TestName = "A_refusal_reports_the_requested_block_and_the_committed_height(off the canonical chain)")]
    public void A_refusal_reports_the_requested_block_and_the_committed_height(bool heldParentView)
    {
        // The store commits block 9 and holds 10; the canonical tip is 10 (the held child) or 11 (not the store's).
        ulong committed = RabdiFixture.Blocks[8].Number;
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(RabdiFixture.Blocks[9]);
        using ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree, holdHeadBlock: true, entityHistory: false);
        for (int number = 1; number <= 10; number++) chain.Execute(RabdiFixture.Blocks[number - 1], commit: true);
        if (!heldParentView) blockTree.Head.Returns(RabdiFixture.Blocks[10]);
        ArkivRpcModule rpc = new(chain, blockTree);
        Hash256 key = new("0x0000000000000000000000000000000000000000000000000000000000000000");

        Assert.That(chain.Head.Number, Is.EqualTo(committed));
        AssertUnavailable(rpc.arkiv_query("*", JsonSerializer.SerializeToElement(new { atBlock = "0x1" })), 1, committed);
        AssertUnavailable(rpc.arkiv_getEntityCount(JsonSerializer.SerializeToElement(new { block = 1 })), 1, committed);
        AssertUnavailable(rpc.arkiv_getEntity(key, "1"), 1, committed);
        AssertUnavailable(rpc.arkiv_debugEntityExists(key, "0x1"), 1, committed);
        if (heldParentView)
        {
            AssertSuccess(rpc.arkiv_getEntityCount());
        }
        else
        {
            AssertUnavailable(rpc.arkiv_getEntityCount(), committed, committed);
            AssertUnavailable(rpc.arkiv_query("*"), committed, committed);
        }
    }

    /// <summary>
    /// A cursor the node will not resume from is answered with the reference's code and data, and not as a node short of
    /// resources, which the HTTP server would answer with status 503.
    /// </summary>
    [Test]
    public void A_refused_cursor_is_not_reported_as_the_nodes_own_limit()
    {
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(RabdiFixture.Blocks[0]);
        using ArkivChain chain = RabdiFixture.OpenChain(_directory, _db, blockTree);
        chain.Execute(RabdiFixture.Blocks[0], commit: true);

        ResultWrapper<JsonElement?> refused = new ArkivRpcModule(chain, blockTree).arkiv_query("*", JsonSerializer.SerializeToElement(new { cursor = "not a cursor" }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ErrorCode, Is.EqualTo(ErrorCodes.LimitExceeded), refused.Result.Error);
            Assert.That(refused.HasErrorData, Is.True);
            Assert.That(refused.Data?.GetProperty("message").GetString(), Is.EqualTo(refused.Result.Error));
            Assert.That(JsonRpcResponseWriter.IsResourceUnavailableError(refused), Is.False);
        }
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
