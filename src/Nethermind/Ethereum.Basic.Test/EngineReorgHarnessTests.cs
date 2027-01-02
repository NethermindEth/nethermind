// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Ethereum.Test.Base;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;

namespace Ethereum.Basic.Test;

/// <summary>
/// Runs a <c>blockchain_test_engine_reorg</c> fixture through <see cref="BlockchainTestBase.RunEngineReorgTest"/>
/// as it is, and with one expectation changed so that the harness must fail at the named step.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public class EngineReorgHarnessTests : BlockchainTestBase
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "parent_hash_equals_block_hash.json");

    [Test]
    public async Task Unchanged_fixture_passes() =>
        Assert.That((await RunEngineReorgTest(Load(await ReadFixture()))).Pass, Is.True);

    [TestCase("5", "latest", "a1", "step 5 (assertHead): latest block", TestName = "{m}(assertHead)")]
    [TestCase("1/branches/applied/0", "latest", "genesis", "step applied/0 (assertHead): latest block", TestName = "{m}(assertHead in a branch)")]
    [TestCase("4/expect/0", "status", "VALID", "step 4 (newPayload): the response", TestName = "{m}(newPayload outcome)")]
    public async Task Changed_expectation_fails_at_its_step(string stepPath, string property, string value, string message)
    {
        JsonNode fixture = await ReadFixture();
        JsonNode node = fixture.AsObject().Single().Value!["steps"]!;
        foreach (string segment in stepPath.Split('/'))
            node = int.TryParse(segment, out int index) ? node[index]! : node[segment]!;
        node[property] = value;

        AssertionException exception = (await Assert.CatchAsync<AssertionException>(() => RunEngineReorgTest(Load(fixture))))!;

        Assert.That(exception.Message, Does.Contain(message));
    }

    [Test]
    public async Task Syncs_missing_parent_from_fixture_peer()
    {
        EngineReorgTest test = Load(await ReadFixture());
        test.Steps =
        [
            JsonElement.Parse("""{"type":"newPayload","block":"a2","expect":[{"id":"syncing","status":"SYNCING","latestValidHash":"null"}]}"""),
            JsonElement.Parse("""{"type":"forkchoiceUpdated","head":"a2","safe":"genesis","finalized":"genesis","version":"2","expect":[{"id":"syncing","status":"SYNCING","latestValidHash":"null"}]}"""),
            JsonElement.Parse("""{"type":"servePeer","head":"a2"}"""),
            JsonElement.Parse("""{"type":"awaitHead","latest":"a2"}"""),
            JsonElement.Parse("""{"type":"assertCanonical","blocks":{"0x1":"a1","0x2":"a2"}}""")
        ];

        Assert.That((await RunEngineReorgTest(test)).Pass, Is.True);
    }

    [Test]
    public async Task Serves_chain_by_parent_labels_when_a_sibling_repeats_a_block_hash()
    {
        JsonNode fixture = await ReadFixture();
        JsonObject blocks = fixture.AsObject().Single().Value!["blocks"]!.AsObject();
        JsonNode sibling = JsonNode.Parse(blocks["a1"]!.ToJsonString())!;
        sibling["payload"]!["params"]![0]!["parentHash"] = "0x0000000000000000000000000000000000000000000000000000000000000001";
        blocks["a1sibling"] = sibling;
        EngineReorgTest test = Load(fixture);
        test.Steps =
        [
            JsonElement.Parse("""{"type":"newPayload","block":"a2","expect":[{"id":"syncing","status":"SYNCING","latestValidHash":"null"}]}"""),
            JsonElement.Parse("""{"type":"forkchoiceUpdated","head":"a2","safe":"genesis","finalized":"genesis","version":"2","expect":[{"id":"syncing","status":"SYNCING","latestValidHash":"null"}]}"""),
            JsonElement.Parse("""{"type":"servePeer","head":"a2"}"""),
            JsonElement.Parse("""{"type":"awaitHead","latest":"a2"}""")
        ];

        Assert.That((await RunEngineReorgTest(test)).Pass, Is.True);
    }

    [Test]
    public void Disconnect_removes_peer_from_pool_and_keeps_reason()
    {
        FixtureSyncPeer peer = new();
        ISyncPeerPool pool = Substitute.For<ISyncPeerPool>();
        peer.Connect(pool);

        peer.Disconnect(DisconnectReason.Other, "rejected");

        using (Assert.EnterMultipleScope())
        {
            pool.Received(1).RemovePeer(peer);
            Assert.That(peer.IsDisconnected, Is.True);
            Assert.That(peer.DisconnectReason, Does.Contain("rejected"));
        }
    }

    private static async Task<JsonNode> ReadFixture() => JsonNode.Parse(await File.ReadAllTextAsync(Fixture))!;

    private static EngineReorgTest Load(JsonNode fixture) =>
        (EngineReorgTest)JsonToEthereumTest.ConvertToEngineReorgTests(Encoding.UTF8.GetBytes(fixture.ToJsonString())).Single();
}
