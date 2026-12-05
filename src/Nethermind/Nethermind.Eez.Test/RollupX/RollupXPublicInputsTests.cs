// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Eez.Execution.Settlement;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXPublicInputsTests
{
    /// <summary>
    /// The batches the native devnet settled: each carries the attester's signature over its public inputs hash,
    /// so the hash computed from the batch, its blobs and the L1 block it landed in must recover to that attester.
    /// </summary>
    [Test]
    public void PublicInputsHash_RecordedNativeBatches_RecoversTheAttester()
    {
        using NativeReplay replay = new();
        EthereumEcdsa ecdsa = new(0);
        int checkedBatches = 0;
        foreach (NativeReplay.Batch recorded in replay.Batches)
        {
            PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(recorded.Transaction.Input);
            Hash256[] blobs = recorded.Transaction.BlobVersionedHashes!;
            L1PostingTarget target = new(recorded.Block.Timestamp, recorded.Block.ParentHash);

            ValueHash256 hash = RollupXPostBatchProfile.PublicInputsHash(batch, NativeReplay.RollupId, NativeReplay.VerificationKey, blobs, target);
            Assert.That(RollupXPostBatchProfile.PublicInputsHash(batch, NativeReplay.RollupId, NativeReplay.VerificationKey, blobs,
                target with { Timestamp = target.Timestamp + 1 }), Is.Not.EqualTo(hash), "the posting timestamp is bound");
            byte[] proof = batch.Proofs.Single();
            Assert.That(ecdsa.RecoverAddress(new Signature(proof.AsSpan(0, 64), proof[64] - 27), in hash), Is.EqualTo(NativeReplay.Attester),
                $"the batch in L1 block {recorded.Block.Number} is signed over this hash");
            checkedBatches++;
        }

        Assert.That(checkedBatches, Is.EqualTo(4));
    }
}
