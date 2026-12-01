// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>EIP-8288 stripped proof frames: their elided encoding and the transaction identity that survives stripping.</summary>
[NonParallelizable] // Flips the process-wide FrameTxId.IsEnabled.
public class StrippedProofFrameTests
{
    private bool _wasEnabled;

    [SetUp]
    public void SetUp()
    {
        _wasEnabled = FrameTxId.IsEnabled;
        FrameTxId.IsEnabled = true;
    }

    [TearDown]
    public void TearDown() => FrameTxId.IsEnabled = _wasEnabled;

    [Test]
    public void Stripping_keeps_the_signature_hash_and_the_id_and_round_trips_in_the_elided_form()
    {
        Transaction complete = Decode(Encode(MixedTx()));
        Transaction stripped = Eip8288Dependencies.Strip(complete);
        Transaction decoded = Decode(Encode(stripped));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Frames!.Select(static f => f.IsProofStripped), Is.EqualTo(new[] { true, false, true, false }), "the secp256k1 proof stays inline");
            Assert.That(decoded.Frames![0].Data.ToArray(), Is.EqualTo(Eip8288Dependencies.Strip(complete.Frames![0]).Data.ToArray()));
            Assert.That(decoded.Frames[0].DataLength, Is.EqualTo(complete.Frames[0].Data.Length), "the length, and so the charge, is kept");
            Assert.That(decoded.Frames[0].Data.Length, Is.EqualTo(TxFrame.ClaimLength), "only the claim is held, not zeros for the proof");
            Assert.That(Encode(stripped), Has.Length.LessThan(Encode(complete).Length));
            Assert.That(FrameTxSigHash.ComputeValue(decoded), Is.EqualTo(FrameTxSigHash.ComputeValue(complete)));
            Assert.That(decoded.Hash, Is.EqualTo(complete.Hash));
            Assert.That(complete.Hash, Is.EqualTo(FrameTxId.Compute(complete)));
            Assert.That(complete.Hash, Is.Not.EqualTo(Keccak.Compute(Encode(complete))), "the id leaves the strippable proofs out");
            Assert.That(complete.CalculateHash(), Is.EqualTo(complete.Hash));
            Assert.That(FrameTxId.Compute(Encode(complete)), Is.EqualTo(complete.Hash!.ValueHash256));
        }
    }

    [Test]
    public void Id_of_a_transaction_without_strippable_proofs_is_its_hash()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA), FrameTxTestFrames.SelfVerify());
        tx.ChainId = 1;

        Assert.That(Decode(Encode(tx)).Hash, Is.EqualTo(Keccak.Compute(Encode(tx))));
    }

    [Test]
    public void Id_without_eip8288_is_the_hash_of_the_encoding()
    {
        FrameTxId.IsEnabled = false;
        Transaction tx = MixedTx();
        byte[] encoded = Encode(tx);
        Hash256 hash = Keccak.Compute(encoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Decode(encoded).Hash, Is.EqualTo(hash));
            Assert.That(tx.CalculateHash(), Is.EqualTo(hash));
            Assert.That(FrameTxId.Compute(encoded), Is.EqualTo(hash.ValueHash256));
            Assert.That(FrameTxId.OmitsAProof(tx), Is.False);
        }
    }

    public enum Defect { ReadFlag, CommitFlag, OtherVerifier, ShortProof, GasBelowVerifierCost }

    [Test]
    public void Decode_refuses_a_stripped_frame_that_cannot_be_aggregated([Values] Defect defect)
    {
        TxFrame lean = FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakA.Bytes, default);
        TxFrame frame = TxFrame.CreateStripped(FrameMode.Proof,
            defect switch { Defect.ReadFlag => FrameFlags.ProofRead, Defect.CommitFlag => FrameFlags.ProofCommit, _ => FrameFlags.None },
            defect == Defect.OtherVerifier ? Eip8141Constants.P256VerifierAddress : lean.Target,
            defect == Defect.GasBelowVerifierCost ? Eip8288Dependencies.StrippedFrameMinGas - 1 : lean.ExecutionGasLimit,
            0, UInt256.Zero, lean.Data[..TxFrame.ClaimLength], defect == Defect.ShortProof ? lean.Proof.Length - 1 : lean.Proof.Length);
        Transaction tx = FrameTxTestFrames.FrameTx(frame, FrameTxTestFrames.SelfVerify());
        tx.ChainId = 1;

        Assert.That(() => Decode(Encode(tx)), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void Mempool_form_refuses_a_stripped_proof()
    {
        byte[] encoded = Encode(Eip8288Dependencies.Strip(MixedTx()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => Decode(encoded), Throws.Nothing);
            Assert.That(() => Decode(encoded, RlpBehaviors.InMempoolForm), Throws.InstanceOf<RlpReaderException>());
        }
    }

    private static Transaction MixedTx()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(
            FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakA.Bytes, default),
            FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA),
            FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakC.Bytes, TestItem.KeccakD.Bytes),
            FrameTxTestFrames.SelfVerify());
        tx.ChainId = 1;
        return tx;
    }

    private static byte[] Encode(Transaction tx) => TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);

    private static Transaction Decode(byte[] encoded, RlpBehaviors behaviors = RlpBehaviors.None)
    {
        RlpReader reader = new(encoded);
        return TxDecoder.Instance.Decode(ref reader, behaviors | RlpBehaviors.SkipTypedWrapping)!;
    }
}
