// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Proving;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class StreamingEvidenceTests
{
    /// <param name="imports">Each block's last imported L1 number, or 0 for a block without an import.</param>
    [TestCase(new ulong[] { 0, 0, 12 }, 14UL, "10-10,11-10,11-14", TestName = "L1Ranges_FirstBlockKeepsTheEndpointAndTerminalBridges")]
    [TestCase(new ulong[] { 11, 0, 13 }, 13UL, "10-11,12-11,12-13", TestName = "L1Ranges_LaterBlocksDropTheSharedEndpoint")]
    [TestCase(new ulong[] { 0 }, 10UL, "10-10", TestName = "L1Ranges_SingleBlockAtTheEndpoint")]
    public void L1Ranges_Span_PartitionsTheChainOnce(ulong[] imports, ulong through, string expected)
    {
        Block[] span = imports.Select(static last => last == 0 ? Importing() : Importing(last)).ToArray();

        string ranges = string.Join(',', StreamingEvidence.L1Ranges(10, span, through).Select(static r => $"{r.From}-{r.To}"));

        Assert.That(ranges, Is.EqualTo(expected));
    }

    [TestCase("""{"jsonrpc":"2.0","id":1,"error":{"code":-32000,"message":"unknown block"}}""", 1024, typeof(InvalidDataException),
        TestName = "FrontWitness_Read_ErrorReply_Throws")]
    [TestCase("""{"jsonrpc":"2.0","id":1,"result":{"state":["0x0102030405060708"],"codes":[],"keys":[],"headers":[]}}""", 16, typeof(HttpRequestException),
        TestName = "FrontWitness_Read_ReplyOverTheLimit_ThrowsBeforeDecoding")]
    public void FrontWitness_Read_Refused_Throws(string reply, long maxBytes, Type expected) =>
        Assert.That(() => ReadWitness(reply, maxBytes), Throws.TypeOf(expected));

    [Test]
    public async Task FrontWitness_Read_CountsItemsAcrossAllListsBeforeDecoding()
    {
        const string valid = """{"jsonrpc":"2.0","id":1,"result":{"state":["0x01"],"codes":[],"keys":["0x02"],"headers":[]}}""";
        const string overBudget = """{"jsonrpc":"2.0","id":1,"result":{"state":["0x01"],"codes":[],"keys":["not hex"],"headers":[]}}""";

        FrontWitness? result = await ReadWitness(valid, 1024, 2);

        Assert.That(result!.Keys.Single(), Is.EqualTo(new byte[] { 2 }));
        Assert.That(() => ReadWitness(overBudget, 1024, 1), Throws.TypeOf<HttpRequestException>());
    }

    [TestCase(9UL, 12UL, TestName = "L1Ranges_ImportBelowTheEndpoint_Throws")]
    [TestCase(12UL, 11UL, TestName = "L1Ranges_TargetBelowTheImport_Throws")]
    public void L1Ranges_Inconsistent_Throws(ulong import, ulong through) =>
        Assert.That(() => StreamingEvidence.L1Ranges(10, [Importing(import)], through), Throws.InvalidOperationException);

    private static Block Importing(params ulong[] last) => new(Build.A.BlockHeader.TestObject, last.Length == 0 ? [] :
        [new NativeHistoryTransaction(NativeHistoryEnvelope.CreateBlocks(1, [new NativeHistoryBlock(last[0], TestItem.KeccakA.ValueHash256)]))], []);

    private static async Task<FrontWitness?> ReadWitness(string reply, long maxBytes, int maxItems = 1_000)
    {
        using HttpClient front = new(new Reply(reply)) { BaseAddress = new Uri("http://front.invalid") };
        return await new FrontWitnessReader(front).Read(Keccak.Compute("block"), maxBytes, maxItems, CancellationToken.None);
    }

    private sealed class Reply(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}
