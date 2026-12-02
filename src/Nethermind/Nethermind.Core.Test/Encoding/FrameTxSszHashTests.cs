// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Ssz.Merkleization;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>The prototype EIP-8526 Keccak <c>hash_tree_root</c> identity of EIP-8141 frame transactions.</summary>
[TestFixture]
[NonParallelizable] // One test flips the process-wide FrameTxSszHash.IsEnabled.
public class FrameTxSszHashTests
{
    private const int ProofIndex = 0;
    private const int CommittedProofIndex = 1;
    private const int CallIndex = 2;

    private readonly struct Sha256MerkleHasher : ISszMerkleHasher
    {
        public static void HashPair(ReadOnlySpan<byte> pair, Span<byte> parent) => SHA256.HashData(pair, parent);
    }

    /// <summary>EIP-8526 § Test Cases: <c>List[ByteVector(hash=keccak256)[64], 1]</c> holding 64 zero bytes.</summary>
    [Test]
    public void Eip8526_TestVector()
    {
        ValueHash256 elementRoot = SszMerkle<Keccak256MerkleHasher>.Merkleize([default, default]);
        ValueHash256 listRoot = SszMerkle<Sha256MerkleHasher>.MixInLength(elementRoot, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(elementRoot, Is.EqualTo(new ValueHash256("0xad3228b676f7d3cd4284a5443f17f1962b36e491b30a40b2405849e597ba5fb5")));
            Assert.That(listRoot, Is.EqualTo(new ValueHash256("0x69335a635977117abab65bb8c344f71463eb500380c8861f7fa81ecba782196e")));
        }
    }

    /// <summary>EIP-8526 keeps the tree shape, so the generic Merkleization over SHA-256 must reproduce the client's
    /// SHA-256 <see cref="Merkle"/>.</summary>
    [Test]
    public void SszMerkle_OverSha256_MatchesMerkle([Values(0, 1, 31, 32, 33, 64, 65, 200, 1000, 5000)] int length)
    {
        byte[] bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        int chunkCount = (length + 31) / 32;
        ValueHash256[] chunks = new ValueHash256[chunkCount];
        bytes.CopyTo(MemoryMarshal.AsBytes(chunks.AsSpan()));
        ulong limit = 2 * (ulong)chunkCount + 3;

        Merkle.MerkleizeProgressive(out UInt256 progressive, bytes);
        Merkle.Merkleize(out UInt256 limited, bytes, limit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SszMerkle<Sha256MerkleHasher>.MerkleizeProgressive(bytes), Is.EqualTo(ToHash(progressive)));
            Assert.That(SszMerkle<Sha256MerkleHasher>.Merkleize(chunks, limit), Is.EqualTo(ToHash(limited)));
        }
    }

    /// <remarks>Computed from the schema by an independent implementation, so it pins the field order, selectors and
    /// packing, which the shape check and the differential cases cannot. The second case reaches every union arm.</remarks>
    [TestCase(false, "0x5dd95cd4b83d8d978f406a4068d53331df337e273f3e82b27ee8d54f208f4da8", "0xf7d353014ab2e94cd9a119e8bd7a509854a77ca8c76e859b1c21d54341b6e96d")]
    [TestCase(true, "0xbd0a67a1edc52704680656780e9978005f113427ff11be2e4e04f2896331caca", "0x37856706e4efca3a1cfefa424f5e5c106c95c0c193a83acb3ca780a547cb875b")]
    public void FixedTransaction_KnownAnswer(bool everyBranch, string txHash, string sigHash)
    {
        Transaction tx = KnownAnswerTransaction(everyBranch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSszHash.ComputeTxHash(tx), Is.EqualTo(new ValueHash256(txHash)));
            Assert.That(FrameTxSszHash.ComputeSigHash(tx), Is.EqualTo(new ValueHash256(sigHash)));
        }
    }

    [Test]
    public void StrippedProofs_KeepTxHash([Values(ProofIndex, CommittedProofIndex)] int strippedIndex)
    {
        Transaction tx = Build();
        Transaction strippedOne = Strip(tx, out ElidedProof?[] oneProof, strippedIndex);
        Transaction strippedAll = Strip(tx, out ElidedProof?[] allProofs, ProofIndex, CommittedProofIndex);
        ValueHash256 txHash = FrameTxSszHash.ComputeTxHash(tx);
        ValueHash256 sigHash = FrameTxSszHash.ComputeSigHash(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSszHash.ComputeTxHash(strippedOne, oneProof), Is.EqualTo(txHash));
            Assert.That(FrameTxSszHash.ComputeTxHash(strippedAll, allProofs), Is.EqualTo(txHash));
            Assert.That(FrameTxSszHash.ComputeSigHash(strippedAll, allProofs), Is.EqualTo(sigHash));
            Assert.That(sigHash, Is.Not.EqualTo(txHash));
        }
    }

    [TestCaseSource(nameof(NonProofFieldChanges))]
    public void NonProofFieldChange_ChangesTxHashAndSigHash(Action<Transaction> change)
    {
        Transaction tx = Build();
        Transaction changed = Build();
        change(changed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSszHash.ComputeTxHash(changed), Is.Not.EqualTo(FrameTxSszHash.ComputeTxHash(tx)));
            Assert.That(FrameTxSszHash.ComputeSigHash(changed), Is.Not.EqualTo(FrameTxSszHash.ComputeSigHash(tx)));
        }
    }

    /// <remarks>The signature does not cover an uncommitted proof, but the identity does: whoever can produce another
    /// valid proof for the same claim changes the transaction hash without the signer, as with RLP today.</remarks>
    [Test]
    public void UncommittedProofSwap_KeepsSigHash_ChangesTxHash()
    {
        Transaction tx = Build();
        Transaction swapped = Build(uncommittedProofFill: 0x77);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSszHash.ComputeSigHash(swapped), Is.EqualTo(FrameTxSszHash.ComputeSigHash(tx)));
            Assert.That(FrameTxSszHash.ComputeTxHash(swapped), Is.Not.EqualTo(FrameTxSszHash.ComputeTxHash(tx)));
        }
    }

    [Test]
    public void CommittedProofSwap_ChangesSigHashAndTxHash()
    {
        Transaction tx = Build();
        Transaction swapped = Build(committedProofFill: 0x77);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSszHash.ComputeSigHash(swapped), Is.Not.EqualTo(FrameTxSszHash.ComputeSigHash(tx)));
            Assert.That(FrameTxSszHash.ComputeTxHash(swapped), Is.Not.EqualTo(FrameTxSszHash.ComputeTxHash(tx)));
        }
    }

    /// <summary>A stripped proof whose length or data root is misreported no longer recomputes the subtree root.</summary>
    [Test]
    public void StrippedProofTampering_ChangesHashes(
        [Values(ProofIndex, CommittedProofIndex)] int strippedIndex,
        [Values] bool tamperLength)
    {
        Transaction tx = Build();
        Transaction stripped = Strip(tx, out ElidedProof?[] proofs, strippedIndex);
        ElidedProof proof = proofs[strippedIndex]!.Value;
        proofs[strippedIndex] = tamperLength
            ? proof with { Length = proof.Length + 1 }
            : proof with { DataRoot = ValueKeccak.Compute(proof.DataRoot.Bytes) };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSszHash.ComputeTxHash(stripped, proofs), Is.Not.EqualTo(FrameTxSszHash.ComputeTxHash(tx)));
            // An uncommitted proof's data root is outside the signature; its length is not.
            bool sigCoversChange = tamperLength || strippedIndex == CommittedProofIndex;
            Assert.That(FrameTxSszHash.ComputeSigHash(stripped, proofs) != FrameTxSszHash.ComputeSigHash(tx), Is.EqualTo(sigCoversChange));
        }
    }

    [Test]
    public void Stripping_NonProofFrame_Throws()
    {
        Transaction tx = Build();
        ElidedProof?[] proofs = new ElidedProof?[tx.Frames!.Length];
        proofs[CallIndex] = ElidedProof.Of([1, 2, 3]);

        Assert.That(() => FrameTxSszHash.ComputeTxHash(tx, proofs), Throws.ArgumentException);
    }

    /// <remarks>A transaction above the decoder's delayed-hash size is hashed eagerly, the others lazily.</remarks>
    [Test]
    public void Enabled_DecodeCalculateHashAndSigHash_UseSszScheme([Values(65, 40_000)] int proofLength)
    {
        Transaction tx = Build(proofLength: proofLength);
        byte[] encoded = Encode(tx);
        WithSszHash(() =>
        {
            Transaction decoded = TxDecoder.Instance.Decode(encoded, RlpBehaviors.SkipTypedWrapping)!;
            ValueHash256 expected = FrameTxSszHash.ComputeTxHash(tx);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded.Hash!.ValueHash256, Is.EqualTo(expected));
                Assert.That(tx.CalculateHash().ValueHash256, Is.EqualTo(expected));
                Assert.That(FrameTxSigHash.ComputeValue(tx), Is.EqualTo(FrameTxSszHash.ComputeSigHash(tx)));
            }
        });
    }

    [Test]
    public void Enabled_ReceiptRecovery_UsesSszScheme([Values] bool fromEncoded)
    {
        Transaction tx = Build();
        ValueHash256 expected = FrameTxSszHash.ComputeTxHash(tx);
        WithSszHash(() =>
        {
            Block block = Builders.Build.A.Block.WithNumber(1).WithBaseFeePerGas(1).WithTransactions(tx).TestObject;
            BlockDecoder decoder = new();
            ReceiptRecoveryBlock recovery = fromEncoded
                ? decoder.DecodeToReceiptRecoveryBlock(null, decoder.Encode(block), RlpBehaviors.None) ?? throw new AssertionException("encoded block should decode for receipt recovery")
                : new ReceiptRecoveryBlock(block);
            try
            {
                Assert.That(recovery.GetNextTransactionValueHash(), Is.EqualTo(expected));
            }
            finally
            {
                recovery.Dispose();
            }
        });
    }

    [Test]
    public void NullSender_Throws() =>
        Assert.That(() => FrameTxSszHash.ComputeTxHash(new Transaction { Type = TxType.FrameTx, Frames = [] }), Throws.ArgumentException);

    private static void WithSszHash(Action action)
    {
        bool wasEnabled = FrameTxSszHash.IsEnabled;
        FrameTxSszHash.IsEnabled = true;
        try
        {
            action();
        }
        finally
        {
            FrameTxSszHash.IsEnabled = wasEnabled;
        }
    }

    [Test]
    public void Disabled_KeepsRlpHash()
    {
        Transaction tx = Build();
        Transaction decoded = TxDecoder.Instance.Decode(Encode(tx), RlpBehaviors.SkipTypedWrapping)!;

        Assert.That(decoded.Hash!.ValueHash256, Is.EqualTo(ValueKeccak.Compute(Encode(tx))));
    }

    /// <summary>Rough per-transaction cost of the Keccak tree hash against flat keccak over RLP.</summary>
    [Explicit("Timing, not a check")]
    [TestCase(65)]
    [TestCase(4 * 1024)]
    [TestCase(128 * 1024)]
    public void Benchmark_TreeHashAgainstFlatKeccak(int proofLength)
    {
        Transaction tx = Build(proofLength: proofLength);
        byte[] encoded = Encode(tx);
        int iterations = Math.Max(200, 20_000_000 / (proofLength + 1_000));

        double tree = Time(() => FrameTxSszHash.ComputeTxHash(tx), iterations);
        double flat = Time(() => ValueKeccak.Compute(encoded), iterations);

        TestContext.Out.WriteLine($"rlp {encoded.Length} B: flat keccak {flat:F2} us, keccak tree {tree:F2} us, ratio {tree / flat:F1}x");
    }

    private static double Time(Action action, int iterations)
    {
        for (int i = 0; i < iterations; i++) action();
        Stopwatch stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++) action();
        return stopwatch.Elapsed.TotalMicroseconds / iterations;
    }

    private static IEnumerable<TestCaseData> NonProofFieldChanges()
    {
        yield return Case("ChainId", tx => tx.ChainId = 2);
        yield return Case("Nonce", tx => tx.Nonce++);
        yield return Case("NonceKeysAbsentToEmpty", tx => tx.NonceKeys = []);
        yield return Case("NonceKeys", tx => tx.NonceKeys = [1]);
        yield return Case("Sender", tx => tx.SenderAddress = TestItem.AddressB);
        yield return Case("MaxFee", tx => tx.MaxFee++);
        yield return Case("PriorityFee", tx => tx.GasPrice++);
        yield return Case("BlobVersionedHashes", tx => tx.BlobVersionedHashes = [new byte[32]]);
        yield return Case("FrameAppended", tx => tx.Frames = [.. tx.Frames!, tx.Frames![CallIndex]]);
        yield return Case("Mode", tx => Replace(tx, CallIndex, mode: FrameMode.Sender));
        yield return Case("Flags", tx => Replace(tx, CallIndex, flags: FrameFlags.AtomicBatch));
        yield return Case("TargetToSender", tx => Replace(tx, CallIndex, target: null, clearTarget: true));
        yield return Case("Target", tx => Replace(tx, CallIndex, target: TestItem.AddressD));
        yield return Case("ExecutionLimit", tx => Replace(tx, CallIndex, execution: 1));
        yield return Case("StateLimit", tx => Replace(tx, CallIndex, state: 1));
        yield return Case("Value", tx => Replace(tx, CallIndex, value: 1));
        yield return Case("CallData", tx => Replace(tx, CallIndex, data: [0xca, 0xfe]));
        yield return Case("ProofKey", tx => Replace(tx, ProofIndex, data: FrameTxTestFrames.ProofData([9], [], tx.Frames![ProofIndex].Proof.Span)));
        yield return Case("ProofMsg", tx => Replace(tx, ProofIndex, data: FrameTxTestFrames.ProofData(tx.Frames![ProofIndex].GetProofKey(), [9], tx.Frames![ProofIndex].Proof.Span)));
        yield return Case("ProofRead", tx => Replace(tx, ProofIndex, flags: FrameFlags.ProofRead));

        static TestCaseData Case(string name, Action<Transaction> change) => new TestCaseData(change).SetArgDisplayNames(name);
    }

    private static Transaction Build(byte uncommittedProofFill = 0x11, byte committedProofFill = 0x22, int proofLength = 65) => new()
    {
        Type = TxType.FrameTx,
        ChainId = 1,
        Nonce = 7,
        SenderAddress = TestItem.AddressA,
        MaxFee = 1_000_000,
        GasPrice = 2,
        Frames =
        [
            FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, TestItem.AddressA.Bytes, default, Filled(proofLength, uncommittedProofFill), 10_000),
            FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, TestItem.AddressB.Bytes, Filled(32, 0xab), Filled(proofLength, committedProofFill), 10_000, FrameFlags.ProofCommit),
            new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressC, 50_000, 0, 0, Filled(100, 0x33)),
        ],
    };

    /// <summary>The transaction of <see cref="FixedTransaction_KnownAnswer"/>, kept apart from <see cref="Build"/> so
    /// the pinned roots do not move with the shared fixture.</summary>
    /// <param name="everyBranch">Adds nonce keys and a blob hash, and gives the call frame no target, a value and state gas.</param>
    private static Transaction KnownAnswerTransaction(bool everyBranch)
    {
        byte[] blobHash = Filled(32, 0xaa);
        blobHash[0] = 0x01;
        return new Transaction
        {
            Type = TxType.FrameTx,
            ChainId = 1,
            Nonce = 7,
            SenderAddress = TestItem.AddressA,
            MaxFee = 1_000_000,
            GasPrice = 2,
            NonceKeys = everyBranch ? [1, UInt256.One << 200] : null,
            BlobVersionedHashes = everyBranch ? [blobHash] : null,
            Frames =
            [
                new TxFrame(FrameMode.Proof, FrameFlags.None, Eip8141Constants.Secp256k1VerifierAddress, 10_000, 0, 0,
                    FrameTxTestFrames.ProofData(TestItem.AddressA.Bytes, default, Filled(65, 0x11))),
                new TxFrame(FrameMode.Proof, FrameFlags.ProofCommit, Eip8141Constants.Secp256k1VerifierAddress, 10_000, 0, 0,
                    FrameTxTestFrames.ProofData(TestItem.AddressB.Bytes, Filled(32, 0xab), Filled(65, 0x22))),
                everyBranch
                    ? new TxFrame(FrameMode.Default, FrameFlags.None, null, 50_000, 7, 5, Filled(100, 0x33))
                    : new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressC, 50_000, 0, 0, Filled(100, 0x33)),
            ],
        };
    }

    private static byte[] Filled(int length, byte fill)
    {
        byte[] bytes = new byte[length];
        bytes.AsSpan().Fill(fill);
        return bytes;
    }

    private static void Replace(Transaction tx, int index, FrameMode? mode = null, FrameFlags? flags = null, Address? target = null,
        bool clearTarget = false, ulong? execution = null, ulong? state = null, UInt256? value = null, byte[]? data = null)
    {
        TxFrame frame = tx.Frames![index];
        tx.Frames[index] = new TxFrame(
            mode ?? frame.Mode,
            flags ?? frame.Flags,
            clearTarget ? null : target ?? frame.Target,
            execution ?? frame.ExecutionGasLimit,
            state ?? frame.StateGasLimit,
            value ?? frame.Value,
            data ?? frame.Data);
    }

    /// <summary>A copy of <paramref name="tx"/> whose proof frames at <paramref name="indices"/> keep only their claim.</summary>
    private static Transaction Strip(Transaction tx, out ElidedProof?[] proofs, params int[] indices)
    {
        Transaction stripped = Build();
        stripped.Frames = (TxFrame[])tx.Frames!.Clone();
        proofs = new ElidedProof?[stripped.Frames.Length];
        foreach (int index in indices)
        {
            TxFrame frame = stripped.Frames[index];
            proofs[index] = ElidedProof.Of(frame.Proof.Span);
            Replace(stripped, index, data: frame.Data[..TxFrame.ClaimLength].ToArray());
        }

        return stripped;
    }

    private static byte[] Encode(Transaction tx)
    {
        byte[] bytes = new byte[TxDecoder.Instance.GetLength(tx, RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        TxDecoder.Instance.Encode(ref writer, tx, RlpBehaviors.SkipTypedWrapping);
        return bytes;
    }

    private static ValueHash256 ToHash(UInt256 root) => new(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref root, 1)));
}
