// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Evm.T8n.Errors;
using Evm.T8n.JsonTypes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Evm.Test;

[TestFixture]
public class FrameTransactionSigningTests
{
    private const ulong ChainId = 1;

    private static IEnumerable<TestCaseData> SenderResolutionCases()
    {
        yield return new TestCaseData(TestItem.PrivateKeyA.Address).SetName("explicit sender preserved");
        yield return new TestCaseData(null).SetName("sender derived from secretKey");
    }

    [TestCaseSource(nameof(SenderResolutionCases))]
    public void Resolves_sender_and_fills_canonical_proof(Address? sender)
    {
        PrivateKey key = TestItem.PrivateKeyA;

        Transaction transaction = Fill(BuildInput(key, sender, [ProofFrame(key.Address)]));

        Assert.That(transaction.SenderAddress, Is.EqualTo(key.Address));
        AssertProofRecoversSigner(transaction, 0, key.Address);
    }

    [Test]
    public void Derives_sender_when_there_is_no_proof_frame()
    {
        PrivateKey key = TestItem.PrivateKeyA;

        Transaction transaction = Fill(BuildInput(key, sender: null, proofs: []));

        Assert.That(transaction.SenderAddress, Is.EqualTo(key.Address));
    }

    [Test]
    public void Fills_every_canonical_proof()
    {
        PrivateKey key = TestItem.PrivateKeyA;

        Transaction transaction = Fill(BuildInput(key, key.Address, [ProofFrame(key.Address), ProofFrame(key.Address)]));

        AssertProofRecoversSigner(transaction, 0, key.Address);
        AssertProofRecoversSigner(transaction, 1, key.Address);
    }

    [Test]
    public void Fills_the_proof_of_a_contract_sender()
    {
        PrivateKey key = TestItem.PrivateKeyA;

        Transaction transaction = Fill(BuildInput(key, TestItem.AddressB, [ProofFrame(key.Address)]));

        Assert.That(transaction.SenderAddress, Is.EqualTo(TestItem.AddressB));
        AssertProofRecoversSigner(transaction, 0, key.Address);
    }

    [Test]
    public void Fills_a_proof_the_decoder_and_validation_both_accept()
    {
        PrivateKey key = TestItem.PrivateKeyA;

        Transaction transaction = Fill(BuildInput(key, key.Address, [ProofFrame(key.Address)]));

        Assert.That(FrameTxValidation.IsWellFormed(transaction, assertEnabled: true, out string? error), Is.True, error);

        // The digest is recomputed from the decoded form, so a fill over a stale preimage fails here.
        Transaction decoded = EncodeDecode(transaction);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxValidation.IsWellFormed(decoded, assertEnabled: true, out error), Is.True, error);
            Assert.That(transaction.Hash, Is.EqualTo(decoded.Hash));
        }
        AssertProofRecoversSigner(decoded, 0, key.Address);
    }

    [Test]
    public void Applies_the_state_chain_id_before_signing()
    {
        PrivateKey key = TestItem.PrivateKeyA;

        Transaction transaction = Fill(BuildInput(key, key.Address, [ProofFrame(key.Address)], chainId: null));

        Assert.That(transaction.ChainId, Is.EqualTo(ChainId));
        AssertProofRecoversSigner(transaction, 0, key.Address);
    }

    [Test]
    public void Preserves_a_pre_signed_proof()
    {
        PrivateKey key = TestItem.PrivateKeyA;
        byte[] signature = new byte[Eip8141Constants.Secp256k1ProofLength];
        signature[0] = 1;

        Transaction transaction = Fill(BuildInput(key, key.Address, [ProofFrame(key.Address, proof: signature)]));

        Assert.That(transaction.Frames![0].Proof.ToArray(), Is.EqualTo(signature));
    }

    private static IEnumerable<TestCaseData> UnfillableProofCases()
    {
        yield return new TestCaseData(ProofFrame(TestItem.PrivateKeyA.Address, msg: TestItem.KeccakA.BytesToArray())).SetName("explicit digest secp256k1");
        yield return new TestCaseData(ProofFrame(TestItem.PrivateKeyA.Address, verifier: Eip8141Constants.LeanSphincsVerifierAddress)).SetName("leanSPHINCS");
    }

    /// <remarks>Only a secp256k1 proof over the canonical signature hash is filled from the secret key.</remarks>
    [TestCaseSource(nameof(UnfillableProofCases))]
    public void Leaves_an_unfillable_proof_frame_while_filling_canonical_ones(FrameForRpc unfillable)
    {
        PrivateKey key = TestItem.PrivateKeyA;
        byte[] claim = unfillable.Data.ToArray();

        Transaction transaction = Fill(BuildInput(key, key.Address, [unfillable, ProofFrame(key.Address)]));

        Assert.That(transaction.Frames![0].Data.ToArray(), Is.EqualTo(claim));
        AssertProofRecoversSigner(transaction, 1, key.Address);
    }

    private static IEnumerable<TestCaseData> InvalidSenderAndKeyCases()
    {
        yield return new TestCaseData(TestItem.PrivateKeyA, TestItem.PrivateKeyA.Address, ProofFrame(TestItem.AddressB),
            "proof frame 0 key does not match secretKey").SetName("proof key differs from secretKey");
        FrameForRpc nonCanonical = ProofFrame(TestItem.PrivateKeyA.Address);
        byte[] data = nonCanonical.Data.ToArray();
        data[TxFrame.ClaimHeaderLength] = 1;
        nonCanonical.Data = data;
        yield return new TestCaseData(TestItem.PrivateKeyA, TestItem.PrivateKeyA.Address, nonCanonical,
            "proof frame 0 key does not match secretKey").SetName("proof key has nonzero address padding");
        yield return new TestCaseData(null, null, ProofFrame(TestItem.AddressB),
            "frame transaction requires a sender or a secretKey").SetName("sender and key absent");
    }

    [TestCaseSource(nameof(InvalidSenderAndKeyCases))]
    public void Rejects_invalid_sender_or_proof_key(PrivateKey? key, Address? sender, FrameForRpc proof, string expectedMessage)
    {
        InputData input = BuildInput(key, sender, [proof]);

        T8nException? exception = Assert.Throws<T8nException>(() => Fill(input));

        Assert.That(exception!.Message, Is.EqualTo(expectedMessage));
    }

    private static Transaction Fill(InputData input) => input.GetTransactions(null!, ChainId)[0];

    private static Transaction EncodeDecode(Transaction transaction)
    {
        TxDecoder decoder = TxDecoder.Instance;
        byte[] bytes = new byte[decoder.GetLength(transaction, RlpBehaviors.None)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        decoder.Encode(ref writer, transaction, RlpBehaviors.None);
        RlpReader reader = new(bytes);
        return decoder.Decode(ref reader, RlpBehaviors.None)!;
    }

    /// <summary>A proof frame claiming <paramref name="key"/> over <paramref name="msg"/> (zero for the canonical
    /// signature hash), carrying <paramref name="proof"/>, none by default.</summary>
    private static FrameForRpc ProofFrame(Address key, byte[]? msg = null, byte[]? proof = null, Address? verifier = null) => new()
    {
        Mode = (byte)FrameMode.Proof,
        Target = verifier ?? Eip8141Constants.Secp256k1VerifierAddress,
        ExecutionGas = FrameTxTestFrames.Secp256k1ProofGas,
        StateGas = 0,
        Value = UInt256.Zero,
        Data = FrameTxTestFrames.ProofData(key.Bytes, msg ?? [], proof ?? []),
    };

    private static InputData BuildInput(PrivateKey? key, Address? sender, FrameForRpc[] proofs,
        ulong? chainId = ChainId)
    {
        FrameTransactionForRpc transaction = new()
        {
            ChainId = chainId,
            From = sender,
            Nonce = 0,
            Gas = 100_000,
            MaxFeePerGas = UInt256.One,
            MaxPriorityFeePerGas = UInt256.Zero,
            Frames =
            [
                .. proofs,
                new FrameForRpc
                {
                    Mode = (byte)FrameMode.Verify,
                    Flags = (byte)FrameFlags.ApproveExecutionAndPayment,
                    ExecutionGas = 50_000,
                    StateGas = 25_000,
                    Value = UInt256.Zero,
                },
            ],
        };

        return new InputData
        {
            Txs = [transaction],
            TransactionMetaDataList = [new TransactionMetaData(null, key?.KeyBytes)],
        };
    }

    private static void AssertProofRecoversSigner(Transaction transaction, int index, Address expected)
    {
        ReadOnlySpan<byte> raw = transaction.Frames![index].Proof.Span;
        Assert.That(raw.Length, Is.EqualTo(Eip8141Constants.Secp256k1ProofLength));

        Signature signature = new(raw[1..], raw[0]);
        ValueHash256 hash = FrameTxSigHash.ComputeValue(transaction);
        Address? recovered = new EthereumEcdsa(transaction.ChainId!.Value).RecoverAddress(signature, in hash);

        Assert.That(recovered, Is.EqualTo(expected));
    }
}
