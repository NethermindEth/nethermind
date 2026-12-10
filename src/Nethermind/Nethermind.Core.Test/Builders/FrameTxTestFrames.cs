// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Core.Test.Builders;

/// <summary>Builders for the EIP-8141 frame layouts the frame transaction fixtures are exercised against.</summary>
/// <remarks>Shared so a change to the frame grammar lands in one place rather than in every fixture.</remarks>
public static class FrameTxTestFrames
{
    /// <summary>A validation-prefix gas limit in the range a real prefix uses.</summary>
    public const ulong PrefixFrameGas = 100_000;

    /// <summary>The execution gas a proof frame needs to verify a secp256k1 signature: the warm access of its
    /// protocol verifier plus the verifier's cost.</summary>
    public const ulong Secp256k1ProofGas = Eip8038Constants.WarmAccess + Eip8141Constants.Secp256k1VerifierGasCost;

    public static Transaction FrameTx(params TxFrame[] frames) => FrameTx(TestItem.AddressA, frames);

    public static Transaction FrameTx(Address sender, params TxFrame[] frames) => new()
    {
        Type = TxType.FrameTx,
        SenderAddress = sender,
        Frames = frames,
    };

    /// <summary>A proof frame's data: <paramref name="key"/> left-padded to a word, <paramref name="msg"/> (zero for the
    /// canonical signature hash) and <paramref name="proof"/>.</summary>
    public static byte[] ProofData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof)
    {
        byte[] data = new byte[TxFrame.ClaimLength + proof.Length];
        key.CopyTo(data.AsSpan(32 - key.Length, key.Length));
        msg.CopyTo(data.AsSpan(32, msg.Length));
        proof.CopyTo(data.AsSpan(TxFrame.ClaimLength));
        return data;
    }

    /// <summary>A proof frame with the given claim and proof.</summary>
    public static TxFrame Proof(Address verifier, ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof, ulong gasLimit, FrameFlags flags = FrameFlags.None) =>
        new(FrameMode.Proof, flags, verifier, gasLimit, UInt256.Zero, ProofData(key, msg, proof));

    /// <summary>A leanSPHINCS proof frame's data over <paramref name="msg"/>: the key of a public key filled with
    /// <paramref name="publicKeyFill"/>, then that key and a placeholder signature filled with <paramref name="signatureFill"/>,
    /// which only a fake verifier accepts.</summary>
    public static byte[] LeanSphincsProofData(ReadOnlySpan<byte> msg, byte publicKeyFill = 0, byte signatureFill = 0)
    {
        byte[] proof = new byte[Eip8141Constants.LeanSphincsPublicKeySize + Eip8141Constants.LeanSphincsSignatureSize];
        proof.AsSpan(0, Eip8141Constants.LeanSphincsPublicKeySize).Fill(publicKeyFill);
        proof.AsSpan(Eip8141Constants.LeanSphincsPublicKeySize).Fill(signatureFill);
        return ProofData(ValueKeccak.Compute(proof.AsSpan(0, Eip8141Constants.LeanSphincsPublicKeySize)).Bytes, msg, proof);
    }

    /// <summary>A leanSPHINCS proof frame carrying <see cref="LeanSphincsProofData"/>, with the gas its verification needs.</summary>
    public static TxFrame LeanSphincsProof(ReadOnlySpan<byte> msg, byte publicKeyFill = 0, byte signatureFill = 0) =>
        new(FrameMode.Proof, FrameFlags.None, Eip8141Constants.LeanSphincsVerifierAddress,
            Eip8038Constants.WarmAccess + Eip8141Constants.LeanSphincsVerifierGasCost, UInt256.Zero,
            LeanSphincsProofData(msg, publicKeyFill, signatureFill));

    /// <summary>A secp256k1 proof frame by <paramref name="signer"/> over the canonical signature hash, carrying a
    /// placeholder signature of the right length.</summary>
    public static TxFrame Secp256k1Proof(Address signer, ulong gasLimit = Secp256k1ProofGas) =>
        Proof(Eip8141Constants.Secp256k1VerifierAddress, signer.Bytes, default, new byte[Eip8141Constants.Secp256k1ProofLength], gasLimit);

    /// <summary>Signs the canonical signature hash of <paramref name="tx"/> into its proof frame at
    /// <paramref name="proofIndex"/>, a secp256k1 proof frame over that hash.</summary>
    /// <remarks>compute_sig_hash elides the proof, so it can be filled in after the hash is taken.</remarks>
    public static void SignSecp256k1(Transaction tx, PrivateKey key, int proofIndex = 0)
    {
        byte[] raw = Secp256k1SignatureBytes(new Ecdsa().Sign(key, FrameTxSigHash.ComputeValue(tx)));
        TxFrame proof = tx.Frames![proofIndex];
        tx.Frames[proofIndex] = new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value,
            ProofData(proof.GetProofKey(), proof.GetProofMsg(), raw));
    }

    /// <summary>A signature in the EIP-8141 <c>v || r || s</c> encoding, <c>v</c> being the 0/1 recovery id.</summary>
    public static byte[] Secp256k1SignatureBytes(Signature signature)
    {
        byte[] bytes = new byte[Eip8141Constants.Secp256k1ProofLength];
        bytes[0] = signature.RecoveryId;
        signature.Bytes.CopyTo(bytes.AsSpan(1));
        return bytes;
    }

    /// <summary>A secp256k1 proof frame by <paramref name="key"/> over an explicit digest, so frames can be built
    /// independently of each other and of the transaction's signature hash.</summary>
    public static TxFrame DigestProof(PrivateKey key, byte fill, ulong gasLimit = Secp256k1ProofGas)
    {
        byte[] digest = new byte[Hash256.Size];
        digest[31] = fill;
        byte[] raw = Secp256k1SignatureBytes(new Ecdsa().Sign(key, new ValueHash256(digest)));
        return Proof(Eip8141Constants.Secp256k1VerifierAddress, key.Address.Bytes, digest, raw, gasLimit);
    }

    /// <summary>A chain of secp256k1 proof frames over explicit digests that all require curve recovery, the last one
    /// failing.</summary>
    /// <remarks>The worst case for admission measurements: the whole chain is recovered before the rejection.</remarks>
    public static TxFrame[] RecoveredSecp256k1Proofs(int count)
    {
        TxFrame[] proofs = new TxFrame[count];
        Ecdsa ecdsa = new();
        for (int i = 0; i < count; i++)
        {
            byte[] msg = ValueKeccak.Compute(BitConverter.GetBytes(i)).ToByteArray();
            byte[] signed = i == count - 1 ? ValueKeccak.Compute("mismatch"u8).ToByteArray() : msg;
            proofs[i] = Proof(Eip8141Constants.Secp256k1VerifierAddress, TestItem.PrivateKeyA.Address.Bytes, msg,
                Secp256k1SignatureBytes(ecdsa.Sign(TestItem.PrivateKeyA, new Hash256(signed))), Secp256k1ProofGas);
        }

        return proofs;
    }

    /// <summary>A self_verify frame: with default code, it approves execution and payment on the sender's secp256k1 claim over
    /// the canonical signature hash.</summary>
    public static TxFrame SelfVerify(ulong gasLimit = 1_000) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit, UInt256.Zero, default);

    public static TxFrame OnlyVerify(ulong gasLimit = 1_000) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit, UInt256.Zero, default);

    public static TxFrame Pay(ulong gasLimit = 1_000) => Pay(TestItem.AddressC, gasLimit);

    /// <remarks>A null <paramref name="target"/> is the omitted-target encoding, not a missing argument.</remarks>
    public static TxFrame Pay(Address? target, ulong gasLimit = 1_000) =>
        new(FrameMode.Verify, FrameFlags.ApprovePayment, target, gasLimit, UInt256.Zero, default);

    public static TxFrame Deploy(ulong gasLimit = 1_000) =>
        new(FrameMode.Default, FrameFlags.None, TestItem.AddressD, gasLimit, UInt256.Zero, default);

    public static TxFrame Execution(ulong gasLimit = 1_000) =>
        new(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, gasLimit, UInt256.Zero, default);

    public static TxFrame AssertFrame(ulong gasLimit = 1_000) =>
        new(FrameMode.Assert, FrameFlags.None, TestItem.AddressB, gasLimit, UInt256.Zero, default);

    /// <summary>A VERIFY frame carrying no approval scope: a validation step ahead of the approving frame.</summary>
    /// <remarks>The prefix grammar names no shape starting with one, so a layout leading with it is unrecognized.</remarks>
    public static TxFrame ExtraVerify(ulong gasLimit = 1_000) =>
        new(FrameMode.Verify, FrameFlags.None, TestItem.AddressC, gasLimit, UInt256.Zero, default);

    /// <remarks>Approving flags on a DEFAULT frame make the layout unrecognized rather than ending the prefix.</remarks>
    public static TxFrame ApprovingDefault(ulong gasLimit = 1_000) =>
        new(FrameMode.Default, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit, UInt256.Zero, default);

    public static TxFrame Expiry(ulong gasLimit = 30_000) => ExpiryAt(deadline: 0, gasLimit);

    /// <summary>An EIP-8272 <c>recent_root_verify</c> frame carrying <paramref name="tuples"/> as packed 72-byte data.</summary>
    public static TxFrame RecentRootVerify(ulong gasLimit, params (ValueHash256 SourceId, ulong Slot, ValueHash256 Root)[] tuples) =>
        new(FrameMode.Verify, FrameFlags.None, Eip8272Constants.RecentRootAddress, gasLimit, UInt256.Zero, RecentRootTuples(tuples));

    public static byte[] RecentRootTuples(params (ValueHash256 SourceId, ulong Slot, ValueHash256 Root)[] tuples)
    {
        const int tupleBytes = Eip8272Constants.RecentRootTupleLength;
        byte[] data = new byte[tuples.Length * tupleBytes];
        for (int i = 0; i < tuples.Length; i++)
        {
            Span<byte> tuple = data.AsSpan(i * tupleBytes, tupleBytes);
            tuples[i].SourceId.Bytes.CopyTo(tuple);
            BinaryPrimitives.WriteUInt64BigEndian(tuple.Slice(32, sizeof(ulong)), tuples[i].Slot);
            tuples[i].Root.Bytes.CopyTo(tuple.Slice(40));
        }

        return data;
    }

    public static TxFrame ExpiryAt(ulong deadline, ulong gasLimit = 30_000)
    {
        byte[] data = new byte[Eip8141Constants.ExpiryDataLength];
        BinaryPrimitives.WriteUInt64BigEndian(data, deadline);
        return new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, gasLimit, UInt256.Zero, data);
    }

    /// <summary>A frame transaction with an aggregatable leanSPHINCS proof frame per public key fill and message, each
    /// carrying a placeholder signature, and optionally a secp256k1 proof frame after them, which stays inline; hashed with the
    /// EIP-8288 id.</summary>
    public static Transaction LeanSphincsTx(ulong nonce, bool withSecp256k1Claim, params (byte PublicKeyFill, Hash256 Message)[] claims)
    {
        TxFrame[] frames = new TxFrame[claims.Length + (withSecp256k1Claim ? 2 : 1)];
        for (int i = 0; i < claims.Length; i++) frames[i] = LeanSphincsProof(claims[i].Message.Bytes, claims[i].PublicKeyFill, (byte)(i + 1));
        if (withSecp256k1Claim) frames[^2] = Secp256k1Proof(TestItem.AddressA);
        frames[^1] = SelfVerify();

        Transaction tx = FrameTx(TestItem.AddressA, frames);
        tx.ChainId = TestBlockchainIds.ChainId;
        tx.Nonce = nonce;
        tx.Hash = FrameTxId.Compute(tx, stable: true);
        return tx;
    }

    /// <summary>A <see cref="LeanSphincsTx"/> carrying one blob, with a placeholder commitment and cell proofs filled with
    /// <paramref name="proofFill"/>, and its blob data in full.</summary>
    public static MempoolTransaction LeanSphincsBlobTx(ulong nonce, byte proofFill = 0)
    {
        Transaction tx = LeanSphincsTx(nonce, withSecp256k1Claim: false, ((byte)0x0a, TestItem.KeccakB));
        byte[] commitment = new byte[CkzgLib.Ckzg.BytesPerCommitment];
        commitment[0] = 0xc0;
        commitment[1] = (byte)nonce;
        byte[] versionedHash = new byte[32];
        KzgPolynomialCommitments.TryComputeCommitmentHashV1(commitment, versionedHash);
        byte[] proofs = new byte[CkzgLib.Ckzg.CellsPerExtBlob * ShardBlobNetworkWrapper.BytesPerProof];
        Array.Fill(proofs, proofFill);
        tx.BlobVersionedHashes = [versionedHash];
        tx.Hash = FrameTxId.Compute(tx, stable: true);
        return new MempoolTransaction(tx, new ShardBlobNetworkWrapper([new byte[CkzgLib.Ckzg.BytesPerBlob]], [commitment], proofs, ProofVersion.V1));
    }
}
