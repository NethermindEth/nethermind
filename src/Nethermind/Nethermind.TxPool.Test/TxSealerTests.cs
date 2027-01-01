// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

public class TxSealerTests
{
    [Test]
    public void TrySeal_FrameTransaction_SkipsSigning()
    {
        ITxSigner txSigner = Substitute.For<ITxSigner>();
        TxSealer sealer = new(txSigner);

        Transaction frameTx = new()
        {
            Type = TxType.FrameTx,
            SenderAddress = TestItem.AddressA,
            Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>())],
        };

        bool result = sealer.TrySeal(frameTx, TxHandlingOptions.None);

        Assert.That(result, Is.True, "frame transactions must seal without signing");
    }

    [Test]
    public void TrySeal_rejects_a_malformed_proof_claim()
    {
        TxSealer sealer = new(Substitute.For<ITxSigner>());
        Transaction tx = FrameTxTestFrames.FrameTx(FrameTxTestFrames.Secp256k1Proof(Address.Zero));

        Assert.That(sealer.TrySeal(tx, TxHandlingOptions.None), Is.False);
    }

    [Test]
    public void TrySeal_rejects_fees_of_2_to_the_128()
    {
        TxSealer sealer = new(Substitute.For<ITxSigner>());
        Transaction tx = FrameTxTestFrames.FrameTx(new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>()));
        tx.MaxFee = UInt256.One << 128;

        Assert.That(sealer.TrySeal(tx, TxHandlingOptions.None), Is.False);
    }

    [Test]
    public void TrySeal_FrameTransaction_KeepsSignatureHash()
    {
        TxSealer sealer = new(Substitute.For<ITxSigner>());
        Transaction frameTx = new()
        {
            Type = TxType.FrameTx,
            SenderAddress = TestItem.AddressA,
            Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>())],
        };

        sealer.TrySeal(frameTx, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frameTx.FrameSigHash, Is.EqualTo(FrameTxSigHash.Compute(frameTx)));
            Assert.That(frameTx.Hash, Is.EqualTo(FrameTxHash.Compute(frameTx)));
        }
    }
}
