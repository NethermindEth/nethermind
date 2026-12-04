// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

[NonParallelizable]
public class RollupXAnchorBatchTests
{
    private const ulong RollupId = 1;

    [OneTimeSetUp]
    public void RegisterRecordedHistoryDecoder() => TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder(NativeSystemTxFormat.ContractV7));

    [OneTimeTearDown]
    public void RestoreHistoryDecoder() => TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());

    /// <summary>Rebuilt from the recorded blocks, a batch the reference composer mined on a local devnet matches byte for byte.</summary>
    [TestCase("sync-1380", TestName = "Build_RecordedSpanWithEip1559Transactions_EncodesTheMinedBatch")]
    [TestCase("sync-1410", TestName = "Build_RecordedSpanWithLegacyTransaction_EncodesTheMinedBatch")]
    public void Build_RecordedSpan_EncodesTheMinedBatch(string name)
    {
        string fixture = Path.Combine("rollupx", "devnet-anchor", name);
        byte[] mined = StatelessFixtures.ReadBlock(fixture, "postbatch.hex");
        byte[] blobs = StatelessFixtures.ReadBlock(fixture, "blobs.blob");
        Block[] span = File.ReadAllLines(StatelessFixtures.PathOf(fixture, "blocks.txt"))
            .Select(static line => Rlp.Decode<Block>(Bytes.FromHexString(line))!).ToArray();
        PostBatch recorded = EezCalldata.DecodePostAndVerifyBatch(mined);
        Assert.That(span.SelectMany(static block => block.Transactions).Count(static tx => !tx.IsEezSystemTransaction()), Is.Positive,
            "precondition: the span carries ordinary transactions");

        PostBatch built = RollupXAnchorBatch.Build(RollupId, span[0].ParentHash!.ValueHash256, span[^1].Hash!.ValueHash256,
            blobs.Length / BlobStream.BytesPerBlob, recorded.ProofSystems) with
        { Proofs = recorded.Proofs };
        OperationsRun[] runs = RollupXAnchorBatch.Runs(span);
        byte[] stream = RollupXAnchorBatch.Stream(RollupId, runs);
        byte[] packed = BlobStream.Pack(stream).SelectMany(static blob => blob).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Convert.ToHexStringLower(EezCalldata.EncodePostAndVerifyBatch(built)), Is.EqualTo(Convert.ToHexStringLower(mined)),
                "the calldata the reference composer mined, byte for byte");
            Assert.That(packed, Is.EqualTo(blobs), "the blobs the reference composer mined, byte for byte");
            Assert.That(RollupXAnchorBatch.StreamLength(runs), Is.EqualTo(stream.Length), "the size probe matches the canonical stream framing");
        }
    }

    [Test]
    public void Build_TwoProofSystems_IndexesBothAndPinsTheSettledBlock()
    {
        Address[] proofSystems = [new("0x0000000000000000000000000000000000000001"), new("0x0000000000000000000000000000000000000002")];

        PostBatch batch = RollupXAnchorBatch.Build(RollupId, TestItem.KeccakA.ValueHash256, TestItem.KeccakB.ValueHash256, 2, proofSystems);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(batch.RollupIdsWithProofSystems.Single().ProofSystemIndexes, Is.EqualTo(new ulong[] { 0, 1 }), "every proof system verifies our rollup");
            Assert.That(batch.ExpectedRoots.Single().Root, Is.EqualTo(TestItem.KeccakA.ValueHash256), "a competing batch that moved the root first reverts this one");
            Assert.That(batch.BlobIndices, Is.EqualTo(new Int256.UInt256[] { 0, 1 }), "the batch selects every blob in order");
            Assert.That(batch.Proofs, Is.Empty, "the attesters sign the batch before any proof is in it");
        }
    }
}
