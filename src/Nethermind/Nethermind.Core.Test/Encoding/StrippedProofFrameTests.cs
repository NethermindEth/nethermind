// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>EIP-8288 stripped proof frames: their elided encoding and the transaction identity that survives stripping.</summary>
public class StrippedProofFrameTests
{
    [Test]
    public void Stripping_keeps_the_signature_hash_and_the_id_and_round_trips_in_the_elided_form()
    {
        Transaction complete = Decode(Encode(MixedTx()));
        FrameTxId.Assign(complete, stable: true);
        Transaction stripped = Eip8288Dependencies.Strip(complete);
        Transaction decoded = Decode(Encode(stripped));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Frames!.Select(static f => f.IsProofStripped), Is.EqualTo(new[] { true, false, true, false }), "the secp256k1 proof stays inline");
            Assert.That(decoded.Frames![0].Data.ToArray(), Is.EqualTo(Eip8288Dependencies.Strip(complete.Frames![0]).Data.ToArray()));
            Assert.That(decoded.Frames[0].DataLength, Is.EqualTo(complete.Frames[0].Data.Length), "the length, and so the charge, is kept");
            Assert.That(decoded.Frames[0].Data.Length, Is.EqualTo(Eip8288Dependencies.StrippedHeadLength), "the claim and public key are held, not the signature");
            Assert.That(Encode(stripped), Has.Length.LessThan(Encode(complete).Length));
            Assert.That(FrameTxSigHash.ComputeValue(decoded), Is.EqualTo(FrameTxSigHash.ComputeValue(complete)));
            Assert.That(decoded.Hash, Is.EqualTo(complete.Hash));
            Assert.That(complete.Hash, Is.EqualTo(FrameTxId.Compute(complete, stable: true)));
            Assert.That(complete.Hash, Is.Not.EqualTo(Keccak.Compute(Encode(complete))), "the id leaves the strippable proofs out");
            Assert.That(stripped.CalculateHash(), Is.EqualTo(complete.Hash), "a stripped proof exists only under EIP-8288");
            Assert.That(FrameTxId.Compute(Encode(complete), stable: true), Is.EqualTo(complete.Hash!.ValueHash256));
        }
    }

    [Test]
    public void Id_of_a_transaction_without_strippable_proofs_is_its_hash()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA), FrameTxTestFrames.SelfVerify());
        tx.ChainId = 1;

        Assert.That(Decode(Encode(tx)).Hash, Is.EqualTo(FrameTxHash.Compute(tx)));
    }

    [Test]
    public void Id_without_eip8288_is_the_eip8141_hash()
    {
        Transaction tx = MixedTx();
        byte[] encoded = Encode(tx);
        Hash256 hash = FrameTxHash.Compute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Decode(encoded).Hash, Is.EqualTo(hash));
            Assert.That(tx.CalculateHash(), Is.EqualTo(hash));
            Assert.That(FrameTxId.Compute(encoded, stable: false), Is.EqualTo(hash.ValueHash256));
            Assert.That(FrameTxId.OmitsAProof(tx, Eip8141Prototype.Instance), Is.False);
        }
    }

    /// <summary>The identity follows the fork of the block or pool a transaction is in, not a process-wide setting: a block
    /// before EIP-8288 takes the EIP-8141 hash and one after takes the stable id, side by side.</summary>
    [Test]
    public void Id_follows_the_fork_of_each_block_and_spec()
    {
        Transaction tx = MixedTx();
        Hash256 eip8141Hash = FrameTxHash.Compute(tx);
        Hash256 stableId = FrameTxId.Compute(tx, stable: true);
        Block before = Build.A.Block.WithTransactions(tx).TestObject;
        Block after = Build.A.Block.WithTransactions(tx).TestObject;
        after.Header.BlockDepsHash = Keccak.OfAnEmptyString;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stableId, Is.Not.EqualTo(eip8141Hash), "precondition: the transaction has strippable proofs");
            Assert.That(RoundTrip(before).Transactions[0].Hash, Is.EqualTo(eip8141Hash));
            Assert.That(RoundTrip(after).Transactions[0].Hash, Is.EqualTo(stableId));
            Assert.That(FrameTxId.OmitsAProof(tx, Eip8141Prototype.Instance), Is.False);
            Assert.That(FrameTxId.OmitsAProof(tx, Eip8288Prototype.Instance), Is.True);
        }
    }

    [Test]
    public void Encoded_receipt_paths_use_the_same_inline_proof_id_as_block_decoding([Values] bool stable)
    {
        Block block = Build.A.Block.WithTransactions(MixedTx()).TestObject;
        if (stable) block.Header.BlockDepsHash = Keccak.OfAnEmptyString;
        byte[] encoded = Rlp.Encode(block);
        Hash256 expected = Rlp.Decode<Block>(encoded)?.Transactions.Single().Hash ?? throw new AssertionException("Missing frame hash");

        using ArrayPoolSpan<ValueHash256> hashes = BlockBodyDecoder.HashTransactionsOfBlock(encoded, FrameTxId.AppliesTo(block.Header));
        Transaction[] lazy = BlockBodyDecoder.DecodeEncodedTransactionsOfBlock(encoded, FrameTxId.AppliesTo(block.Header));
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hashes[0], Is.EqualTo(expected.ValueHash256));
                Assert.That(lazy.Single().Hash, Is.EqualTo(expected));
            }
        }
        finally
        {
            foreach (Transaction tx in lazy) TxDecoder.TxObjectPool.Return(tx);
        }
    }

    private static Block RoundTrip(Block block) => Rlp.Decode<Block>(Rlp.Encode(block))!;

    public enum Defect { ReservedFlag, AtomicBatchFlag, OtherVerifier, ShortProof, GasBelowVerifierCost, KeyNotThePublicKeyHash }

    [Test]
    public void Decode_refuses_a_stripped_frame_that_cannot_be_aggregated([Values] Defect defect)
    {
        TxFrame lean = FrameTxTestFrames.LeanSphincsProof(default, publicKeyFill: 0x0a);
        byte[] head = lean.Data[..Eip8288Dependencies.StrippedHeadLength].ToArray();
        if (defect == Defect.KeyNotThePublicKeyHash) TestItem.KeccakA.Bytes.CopyTo(head);
        TxFrame frame = TxFrame.CreateStripped(FrameMode.Proof,
            defect switch { Defect.ReservedFlag => (FrameFlags)0x10, Defect.AtomicBatchFlag => FrameFlags.AtomicBatch, _ => FrameFlags.None },
            defect == Defect.OtherVerifier ? Eip8141Constants.P256VerifierAddress : lean.Target,
            defect == Defect.GasBelowVerifierCost ? Eip8288Dependencies.StrippedFrameMinGas - 1 : lean.ExecutionGasLimit,
            0, UInt256.Zero, head, defect == Defect.ShortProof ? lean.Proof.Length - 1 : lean.Proof.Length);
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
            Assert.That(() =>
            {
                RlpReader reader = new(encoded);
                MempoolTxDecoder.Instance.Decode(ref reader, RlpBehaviors.SkipTypedWrapping);
            }, Throws.InstanceOf<RlpReaderException>());
        }
    }

    private static Transaction MixedTx()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(
            FrameTxTestFrames.LeanSphincsProof(default, publicKeyFill: 0x0a),
            FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA),
            FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakD.Bytes, publicKeyFill: 0x0c),
            FrameTxTestFrames.SelfVerify());
        tx.ChainId = 1;
        return tx;
    }

    private static byte[] Encode(Transaction tx) => TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);

    private static Transaction Decode(byte[] encoded)
    {
        RlpReader reader = new(encoded);
        return TxDecoder.Instance.Decode(ref reader, RlpBehaviors.SkipTypedWrapping)!;
    }
}
