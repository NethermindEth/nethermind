// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>EIPs#12845 at 751a03daa0, assets/eip-8141/transaction-hash-vectors.json and assets/eip-8141/receipt-vectors.json, plus a keyed-nonce vector generated locally with assets/eip-8141/frame_tx_hashes.py, its transaction root merkleized from that script's payload_root and list helpers.</summary>
[TestFixture]
public class FrameTxSszTests
{
    public const string NoProofsTransaction = "0x06f87901c007941111111111111111111111111111111111111111f84fe30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00c0";
    public const string NoProofsRoot = "0x3f8d8ed209f6e361f922fd52b2c0a356c1f92cc01c3e2dcf5b8c84b8fb6da2cbcd984f608acfd94a";
    private const string NoProofsWideSigHash = "0x6fba8f22f98ede6e85059663ded7be5b2128fbfdef5cc43e8d161508d3da28c0f5e32833dea7af07";
    public const string ReceiptRoot = "0x61924f6b2302cbf424a09ce078a822c48fd2dac7aee01acc8f5d36f1b61b3fde3a2ad2b69a0d4bf1";
    internal const string MixedTransaction = "0x06f9016501c007941111111111111111111111111111111111111111f90119f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014";
    internal const string MixedWideSigHash = "0xbc4aaa5f6326325bc5f7c9aa56ecb7b04c58e811861598f98f9f1ec7dd4cb5ca5f768477cf8d2f99";
    private const string MixedRoot = "0xd8ab43d6d3c94cfeeceb7c0988abaa108aca70f6c5d3ce874eb7ca9f2eb8dd1f38d8e79bf78c75ba";

    [TestCaseSource(nameof(TransactionVectors))]
    public void Frame_transaction_matches_vector(string raw, string wideSigHash, string txRoot, string? resolvedClaim)
    {
        byte[] encoded = Bytes.FromHexString(raw);
        byte[] expectedWide = Bytes.FromHexString(wideSigHash);
        byte[] expectedRoot = Bytes.FromHexString(txRoot);
        Hash256 txHash = new(expectedWide.AsSpan(0, Hash256.Size));
        Hash256 payloadHash = new(expectedRoot.AsSpan(0, Hash256.Size));
        RlpReader reader = new(encoded);
        Transaction tx = TxDecoder.Instance.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        RlpReader wrappedReader = new(Rlp.Encode(encoded));
        Transaction wrapped = TxDecoder.Instance.DecodeGuardNotNull(ref wrappedReader);

        byte[] wide = new byte[FrameTxSigHash.WideLength];
        FrameTxSigHash.Compute(tx, wide);
        byte[] root = new byte[FrameTxSsz.RootLength];
        FrameTxSsz.WriteTransactionRoot(tx, root);
        byte[] cachedWide = new byte[FrameTxSigHash.WideLength];
        byte[] cachedNarrow = new byte[Hash256.Size];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping), Is.EqualTo(encoded));
            Assert.That(wide, Is.EqualTo(expectedWide));
            Assert.That(root, Is.EqualTo(expectedRoot));
            Assert.That(tx.Hash, Is.EqualTo(txHash));
            Assert.That(tx.FrameSigHash, Is.EqualTo(txHash));
            Assert.That(FrameTxSigHash.Compute(tx), Is.EqualTo(txHash));
            Assert.That(tx.TryGetFrameWideSigHash(cachedWide), Is.True);
            Assert.That(cachedWide, Is.EqualTo(expectedWide));
            Assert.That(tx.TryGetFrameWideSigHash(cachedNarrow), Is.True);
            Assert.That(cachedNarrow, Is.EqualTo(expectedWide.AsSpan(0, Hash256.Size).ToArray()));
            Assert.That(TxDecoder.Instance.ComputeValueHash(tx, RlpBehaviors.SkipTypedWrapping, forSigning: true,
                isEip155Enabled: true, chainId: 1), Is.EqualTo(txHash.ValueHash256));
            Assert.That(tx.CalculateHash(), Is.EqualTo(txHash));
            Assert.That(FrameTxHash.ComputeValue(encoded.AsSpan()), Is.EqualTo(txHash.ValueHash256));
            Assert.That(FrameTxHash.ComputeValue(encoded.AsMemory()), Is.EqualTo(txHash.ValueHash256));
            Assert.That(tx.FullHash, Is.EqualTo(payloadHash));
            Assert.That(wrapped.FullHash, Is.EqualTo(payloadHash));
            Assert.That(FrameTxHash.GetFullHash(tx), Is.EqualTo(payloadHash));
            Assert.That(FrameTxHash.ComputeFullHash(tx), Is.EqualTo(payloadHash));

            if (resolvedClaim is not null)
            {
                TxFrame frame = tx.Frames?[0] ?? throw new AssertionException("Missing proof frame");
                byte[] claim = new byte[frame.ClaimLength];
                TxFrame.ResolveClaim(frame.GetClaim(), wide, claim);
                Assert.That(claim, Is.EqualTo(Bytes.FromHexString(resolvedClaim)));
            }
        }
    }

    [Test]
    public void Wide_signature_hash_is_not_served_after_a_signed_field_changes()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify());
        FrameTxHash.SetHashes(tx);
        byte[] before = new byte[FrameTxSigHash.WideLength];
        FrameTxSigHash.Get(tx, before);
        tx.Nonce++;
        byte[] after = new byte[FrameTxSigHash.WideLength];
        byte[] expected = new byte[FrameTxSigHash.WideLength];
        FrameTxSigHash.Get(tx, after);
        FrameTxSigHash.Compute(tx, expected);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(after, Is.EqualTo(expected));
            Assert.That(after, Is.Not.EqualTo(before));
        }
    }

    [Test]
    public void Hashing_requires_a_sender()
    {
        Transaction tx = new() { Type = TxType.FrameTx };
        Assert.That(() => FrameTxHash.SetHashes(tx), Throws.TypeOf<RlpReaderException>().With.Message.EqualTo("A frame transaction requires a sender."));
    }

    [TestCase(true, FrameTxValidation.ProofFrameWithoutClaim)]
    [TestCase(false, FrameTxValidation.ProofFrameZeroKey)]
    public void Malformed_proof_claim_has_no_root_or_signature_hash(bool truncated, string error)
    {
        byte[] data = truncated ? [32, 32] : FrameTxTestFrames.ProofData([], [1], []);
        Transaction tx = FrameTxTestFrames.FrameTx(new TxFrame(FrameMode.Proof, FrameFlags.None, Address.Zero, 1, 0, data));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => FrameTxSsz.WriteTransactionRoot(tx, new byte[FrameTxSsz.RootLength]), Throws.TypeOf<RlpReaderException>().With.Message.EqualTo(error));
            Assert.That(() => FrameTxSigHash.Compute(tx), Throws.TypeOf<RlpReaderException>().With.Message.EqualTo(error));
        }
    }

    [TestCase(null)]
    [TestCase(31)]
    [TestCase(33)]
    [TestCase(41)]
    public void Writing_the_root_rejects_a_blob_versioned_hash_that_is_not_32_bytes(int? length)
    {
        Transaction tx = DecodeMixedTransaction();
        tx.BlobVersionedHashes = [length is { } size ? new byte[size] : null];

        Assert.That(() => FrameTxSsz.WriteTransactionRoot(tx, new byte[FrameTxSsz.RootLength]), Throws.TypeOf<RlpReaderException>().With.Message.EqualTo("A blob versioned hash must be 32 bytes."));
    }

    [TestCaseSource(nameof(SignedFieldChanges))]
    public void Signature_hash_commits_to_each_field(Action<Transaction> change)
    {
        Transaction tx = DecodeMixedTransaction();
        change(tx);

        Assert.That(FrameTxSigHash.Compute(tx), Is.Not.EqualTo(HashPrefix(MixedWideSigHash)));
    }

    private static IEnumerable<TestCaseData> SignedFieldChanges()
    {
        static TestCaseData Change(string name, Action<Transaction> change) => new TestCaseData(change).SetArgDisplayNames(name);

        static TestCaseData ChangeFrame(string name, FrameMode? mode = null, FrameFlags? flags = null, Address? target = null,
            ulong? execution = null, ulong? state = null, ulong? value = null, byte[]? data = null) =>
            Change(name, tx =>
            {
                TxFrame[] frames = tx.Frames ?? throw new AssertionException("Missing frames");
                TxFrame frame = frames[^1];
                frames[^1] = new TxFrame(mode ?? frame.Mode, flags ?? frame.Flags, target ?? frame.Target,
                    execution ?? frame.ExecutionGasLimit, state ?? frame.StateGasLimit, value ?? frame.Value, data ?? frame.Data);
            });

        yield return Change("chain id", tx => tx.ChainId++);
        yield return Change("nonce", tx => tx.Nonce++);
        yield return Change("sender", tx => tx.SenderAddress = Address.Zero);
        yield return ChangeFrame("mode", mode: FrameMode.Default);
        yield return ChangeFrame("flags", flags: FrameFlags.AtomicBatch);
        yield return ChangeFrame("target", target: Address.Zero);
        yield return ChangeFrame("execution limit", execution: 30_001);
        yield return ChangeFrame("state limit", state: 1);
        yield return ChangeFrame("value", value: 1);
        yield return ChangeFrame("data", data: [0x00, 0x80, 0xfe]);
        yield return Change("max fee", tx => tx.MaxFee++);
        yield return Change("priority fee", tx => tx.GasPrice++);
        yield return Change("blob hash", tx =>
        {
            byte[] hash = tx.BlobVersionedHashes?[0] ?? throw new AssertionException("Missing blob hash");
            hash[^1] ^= 1;
        });
    }

    [Test]
    public void Same_length_proof_change_preserves_signature_hash_and_changes_payload_hash()
    {
        Transaction tx = DecodeMixedTransaction();
        TxFrame[] frames = tx.Frames ?? throw new AssertionException("Missing frames");
        TxFrame proof = frames[0];
        byte[] data = proof.Data.ToArray();
        data[proof.ClaimLength] ^= 1;
        frames[0] = new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value, data);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSigHash.Compute(tx), Is.EqualTo(HashPrefix(MixedWideSigHash)));
            Assert.That(FrameTxHash.ComputeFullHash(tx), Is.Not.EqualTo(HashPrefix(MixedRoot)));
        }
    }

    private static Hash256 HashPrefix(string hex) => new(Bytes.FromHexString(hex).AsSpan(0, Hash256.Size));

    private static Transaction DecodeMixedTransaction() =>
        TxDecoder.Instance.DecodeCompleteNotNull(Bytes.FromHexString(MixedTransaction), RlpBehaviors.SkipTypedWrapping);

    [Test]
    public void Receipt_root_matches_vector()
    {
        byte[] root = new byte[FrameTxSsz.RootLength];
        FrameTxSsz.WriteReceiptRoot(CreateReceipt(), root);
        Assert.That(root, Is.EqualTo(Bytes.FromHexString(ReceiptRoot)));
    }

    public static TxReceipt CreateReceipt()
    {
        Address verifier = new("0x2222222222222222222222222222222222222222");
        Hash256 first = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Hash256 second = new("0x0000000000000000000000000000000000000000000000000000000000000002");
        return new TxReceipt
        {
            TxType = TxType.FrameTx,
            GasUsedTotal = 121_000,
            Payer = new Address("0x1111111111111111111111111111111111111111"),
            FrameReceipts =
            [
                new(1, 8_000, 0, []),
                new(1, 41_000, 32_000,
                [
                    new LogEntry(verifier, [0x00, 0x80, 0xff], [first, second]),
                    new LogEntry(verifier, [0x00, 0x80, 0xff], [second, first]),
                ]),
                new(0, 30_000, 0, []),
                new(2, 0, 0, []),
            ],
        };
    }

    private static IEnumerable<TestCaseData> TransactionVectors()
    {
        static TestCaseData Vector(string name, string raw, string wideSigHash, string txRoot, string? resolvedClaim = null) =>
            new TestCaseData(raw, wideSigHash, txRoot, resolvedClaim).SetArgDisplayNames(name);

        yield return Vector("8141/no-proofs",
            NoProofsTransaction,
            NoProofsWideSigHash,
            NoProofsRoot);
        yield return Vector("8141/empty-proof",
            "0x06f8dc01c007941111111111111111111111111111111111111111f8b2f8610380942222222222222222222222222222222222222222c4821f408080b842202000000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000000e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00c0",
            "0xf061c522cefbd07b69ecbe53e0ab4812105a33149b523ab3dd18308e02bb2058b282cb158abe7375",
            "0x1e8c63c171b2090cd116f67dac2b71dbf6dd5e57b03b792f3dadd81f60dea0ab67c77553e665f5ec");
        yield return Vector("8141/mixed",
            MixedTransaction,
            MixedWideSigHash,
            MixedRoot);
        yield return Vector("8141/replace-sighash-proof",
            "0x06f9016501c007941111111111111111111111111111111111111111f90119f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000002f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014",
            MixedWideSigHash,
            "0xd57c950ce058dcdd4f3c1ac6dfb0f6524dbaabc99bc7a3fa0844f3755c3a0caf99c0ff30144c122d");
        yield return Vector("8141/replace-explicit-proof",
            "0x06f9016501c007941111111111111111111111111111111111111111f90119f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030001e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014",
            MixedWideSigHash,
            "0x9b17135047c6b43f07c1d155ed82920591ff7c7cf66f5efb1483aa32d3a682dd78e506f716ede0e1");
        yield return Vector("8141/variable-sighash",
            "0x06f8e401c007941111111111111111111111111111111111111111f8baf8690380942222222222222222222222222222222222222222c4821f408080b84a2820000000000000000000000000000000000000000000000000000000000000000001010101010101010000000000000000000000000000000000000000000000000000000000000000e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00c0",
            "0xa331e041c4a5337a92bff44dd23a35856352516c01fd98490824b04b5d227542a45c57baacc0188d",
            "0x706c6f36eca39ba9712e9b1fa6fdc5bf4151ae221dbbae4d405bfa53d87438e3c55717609b2b5170");
        yield return Vector("8141/variable-32-40",
            "0x06f8e601c007941111111111111111111111111111111111111111f8bcf86b0380942222222222222222222222222222222222222222c4821f408080b84c20280102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40414243444546474800fee30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00c0",
            "0x474ad73145eb0ca4ca97d0fac85271756dffacfcdf5291fd7905d3c33b02bbbc8d0ce48b489dfe9b",
            "0x382da3dc20848d8098ea93582e659de375663daf5c8d89638920a47baf7cb9af4ed2eac2e8959760");
        yield return Vector("8141/variable-40-32",
            "0x06f8e601c007941111111111111111111111111111111111111111f8bcf86b0380942222222222222222222222222222222222222222c4821f408080b84c28200102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40414243444546474800fee30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00c0",
            "0x4928e88146f0e7c09c704328765a4f4647182f260a863e658f98cf2ff3fa08816ba077585be6965c",
            "0xef47b2630335e93e9a5953f36280ba54b1782eb2b34e44b0742f0f6730d9532a6a259a995afc60c6");
        yield return Vector("8141/wide-40",
            "0x06f8e401c007941111111111111111111111111111111111111111f8baf8690380942222222222222222222222222222222222222222c4821f408080b84a20280102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2000000000000000000000000000000000000000000000000000000000000000000000000000000000e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00c0",
            "0xfca19283872aeb89a6d1b8cea054a16bc2445bd0dc6ec3ddbfb3bfefbdca36bf36153d6eea8bde5f",
            "0x3395498db1a6deb48711c671e8cdb26df3a3e937a1b8ac9b770d79d74b188d1b9f7ddc03a211dc0d",
            "0x20280102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20fca19283872aeb89a6d1b8cea054a16bc2445bd0dc6ec3ddbfb3bfefbdca36bf36153d6eea8bde5f");
        yield return Vector("8141/literal-40",
            "0x06f8e401c007941111111111111111111111111111111111111111f8baf8690380942222222222222222222222222222222222222222c4821f408080b84a20280102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2000000000000000000000000000000000000000000000000000000000000000000000000000000001e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00c0",
            "0x25e5a30b7193fbbb12a4b3e29f3de4764eb1c01fbe0583257a4860c07203386bf0e14a0e49a277e1",
            "0x50febbfde9f5e83c4cfdb720611d8e279f85b066e4aa73ca4a343b5e41a52280b33514406310355e",
            "0x20280102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2000000000000000000000000000000000000000000000000000000000000000000000000000000001");
        yield return Vector("8141/literal-41",
            "0x06f8e501c007941111111111111111111111111111111111111111f8bbf86a0380942222222222222222222222222222222222222222c4821f408080b84b20290102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f200000000000000000000000000000000000000000000000000000000000000000000000000000000000e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00c0",
            "0x09ad196821888d010760dc107dfe83468edf8afd899176a7dda7ba8522bf46369301bab0c5f1447e",
            "0xd734994d77041707d5dc28c2552e40c5b4b23ddd50989aa0b29a5b06000a0d972e061aaf4f8f8382",
            "0x20290102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f200000000000000000000000000000000000000000000000000000000000000000000000000000000000");
        yield return Vector("8141/two-blob-hashes",
            "0x06f8bc01c007941111111111111111111111111111111111111111f84fe30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00f842a001cf478a431837728dcec3461f4f53b8749cdc4e03496dcaed459dea82b82eb8a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014",
            "0x2edadb322db9c4fc54191e009b9c2fa807512fb7d881eae5a6a15494601264cc9954172db4f850c6",
            "0xfa332191eda1197df930e6270bb1cc8a6d66335df507e7c4fc0b43dd95fc581fdd21c6a3da99e284");

        yield return Vector("keyed-nonce",
            "0x06f9018901e4820100a0ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff07941111111111111111111111111111111111111111f90119f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002e30103941111111111111111111111111111111111111111c58301388080808412345678ea0280943333333333333333333333333333333333333333c48275308089056bc75e2d63100000830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014",
            "0x983aa0e4eb4239e904bfc7817b4442bad84eed3ae874b87296b41d8eab348ac33b4f56fe5ad94319",
            "0x2009852fa1866fc61577e6b1cb92b544350c6b790f27d0c3709da62662686512b244a7f5b1f0ff57");
    }
}
