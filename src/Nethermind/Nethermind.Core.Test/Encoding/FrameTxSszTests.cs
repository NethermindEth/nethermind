// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>The EIP-8141 SSZ hashes of EIPs#12845, checked against its vectors under Keccak-256 and against vectors from its
/// Python reference with SHA-256 swapped in.</summary>
public class FrameTxSszTests
{
    private static readonly Address SenderAddress = new("0x1111111111111111111111111111111111111111");
    private static readonly Address VerifierAddress = new("0x2222222222222222222222222222222222222222");
    private static readonly Address RecipientAddress = new("0x3333333333333333333333333333333333333333");
    private static readonly byte[] BlobVersionedHash = Bytes.FromHexString("0x010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014");
    private static readonly UInt256 MaxUInt256 = UInt256.MaxValue;

    private static readonly Proof EmptyProof = new(1, 0, []);
    private static readonly Proof SigHashProof = new(1, 0, [0x00, 0x01]);
    private static readonly Proof ExplicitProof = new(2, 3, [0x00, 0x02]);

    private sealed record Proof(int Key, int Msg, byte[] Bytes);

    private sealed record Scenario(Proof[] Proofs, bool WithBlob = false, UInt256[]? NonceKeys = null, ulong Nonce = 7);

    private static readonly Scenario Mixed = new([SigHashProof, ExplicitProof], WithBlob: true);
    private static readonly Scenario KeyedMixed = Mixed with { NonceKeys = [128, MaxUInt256], Nonce = 0 };

    /// <summary>The scenarios of <c>assets/eip-8141/vectors.py</c> and <c>assets/eip-8250/keyed_nonce.py</c>.</summary>
    private static readonly Dictionary<string, Scenario> Scenarios = new()
    {
        ["8141/no-proofs"] = new([]),
        ["8141/empty-proof"] = new([EmptyProof]),
        ["8141/mixed"] = Mixed,
        ["8141/replace-sighash-proof"] = Mixed with { Proofs = [new(1, 0, [0x00, 0x02]), ExplicitProof] },
        ["8141/replace-explicit-proof"] = Mixed with { Proofs = [SigHashProof, new(2, 3, [0x00, 0x01])] },
        ["8250/legacy-domain-no-proofs"] = new([]),
        ["8250/single-key-empty-proof"] = new([EmptyProof], NonceKeys: [0], Nonce: 0),
        ["8250/mixed"] = KeyedMixed,
        ["8250/different-keys"] = KeyedMixed with { NonceKeys = [127, MaxUInt256] },
        ["8250/single-use"] = KeyedMixed with { Nonce = ulong.MaxValue },
        ["8250/replace-sighash-proof"] = KeyedMixed with { Proofs = [new(1, 0, [0x00, 0x02]), ExplicitProof] },
        ["8250/replace-explicit-proof"] = KeyedMixed with { Proofs = [SigHashProof, new(2, 3, [0x00, 0x01])] },
    };

    // name, payloadRoot, sigHash, txHash: transaction-hash-vectors.json of EIPs#12845 @ cebe02d2b3.
    private static readonly string[][] KeccakVectors =
    [
        ["8141/no-proofs", "0xb676ce9a9c9d0ad095bb72f63942a309615937f3a09adde7df4de67caca44cb7", "0x90e79e49815dfa79d030c6aba3207a78aa33f11268ea48d80c2dd57ef1cf6b53", "0x692ed7899d1b5f05fcc0fd60e1f20a25263b57b408474d27cdc277df828a6bbb"],
        ["8141/empty-proof", "0xa121280e6aab555e69e250a5734e0d935d9548afbda983633a131eaf83678c0f", "0x51852d10d7a46c0e057c214d64756b7a2f5090c326bd82cbd61842e29207f137", "0xc96888285a434c6229205238048bd3afd5f712b770320934adb0bbcf8b458e58"],
        ["8141/mixed", "0x6d5a970064cd4a0dc9d2ed71236d264430d559816a53575fc680d20247f7c3ef", "0x0b5d150829014d11d88c068f11588713c596cc4ba8f8485053ca3a5a460288cb", "0x40b0779a82c634cd580d156fe13213430d5708fb1b0fa33c12b3cf5d5f9f1fdc"],
        ["8141/replace-sighash-proof", "0x6d5a970064cd4a0dc9d2ed71236d264430d559816a53575fc680d20247f7c3ef", "0x0b5d150829014d11d88c068f11588713c596cc4ba8f8485053ca3a5a460288cb", "0x2fc13de9e5381db0e8f741b3d2efed22d5792af5e8f9de0190f838709aa5a6de"],
        ["8141/replace-explicit-proof", "0x6d5a970064cd4a0dc9d2ed71236d264430d559816a53575fc680d20247f7c3ef", "0x0b5d150829014d11d88c068f11588713c596cc4ba8f8485053ca3a5a460288cb", "0xcfb5a71f8f481f19d2bfefb96ca05e7700e6a3d184edf677f83d4fe3bfb141d9"],
        ["8250/legacy-domain-no-proofs", "0xb676ce9a9c9d0ad095bb72f63942a309615937f3a09adde7df4de67caca44cb7", "0x90e79e49815dfa79d030c6aba3207a78aa33f11268ea48d80c2dd57ef1cf6b53", "0x692ed7899d1b5f05fcc0fd60e1f20a25263b57b408474d27cdc277df828a6bbb"],
        ["8250/single-key-empty-proof", "0x1071e51039c61350eda25826664a361ef90af77fcbdcaa11edde1aef61576f09", "0x56d33186af2959a2efa980368728fd874dee01688629e97ce20131dd075921ff", "0x47b1b1c89fc4f17a19e16efad086a0969a2d568c8e5c4b52ce035e2441d1643b"],
        ["8250/mixed", "0x00395d24fc12c0a046f0a02d4d6675458843024ec3d63a313cfab53f761d8d73", "0x342bd060624b4b8a9a1c3de0dfb8ae098770823723122eb3d7e53304fbcc542b", "0xc3f1e9fc25e0c2eeec850c926af2ba453036651d48837e3467318e15467295f0"],
        ["8250/different-keys", "0xe1fc1dbddffd18321c35599184c145c5d9f5d3382fea91b8e07eaff292906c6f", "0x62713fc0cdd38990d1525d69e8816b57d469bf803da5f50c41b1b26401b3ad18", "0x08f50bfebdd062b4155791e9f91cbe29e34f8b0733c368d136f2d05a75fb390b"],
        ["8250/single-use", "0x4af8ac6e082c81602c9cfeea9dfc07df4e0a1c7b1e530258d76c719d1e4ef2f3", "0x4d9714fff13e4907ee431feca68b85ee4edbb8e16419ba36dc5f73c951fc61a6", "0x9ae32021a34b1a30c3d78bf3eea50c0b071af9a5aac7e621fbbf913795515110"],
        ["8250/replace-sighash-proof", "0x00395d24fc12c0a046f0a02d4d6675458843024ec3d63a313cfab53f761d8d73", "0x342bd060624b4b8a9a1c3de0dfb8ae098770823723122eb3d7e53304fbcc542b", "0xd17bfb60869868ff8b4ee63fdde4a77c6843c2808a628c062593e2cc387004f1"],
        ["8250/replace-explicit-proof", "0x00395d24fc12c0a046f0a02d4d6675458843024ec3d63a313cfab53f761d8d73", "0x342bd060624b4b8a9a1c3de0dfb8ae098770823723122eb3d7e53304fbcc542b", "0x4e69ac2479c96956c416f0885018983114a6a734a389ff89704bbb0ff7b52cf0"],
    ];

    // The same, from the EIPs#12845 Python with every Hasher.keccak256 tree and the signing hash on Hasher.sha256.
    private static readonly string[][] Sha256Vectors =
    [
        ["8141/no-proofs", "0x63e49fbf5a16d364b3f207020e532aca11c5b79fe6f6625c1a39f615dd99a5a9", "0x01ed4d9e1212a0e491c70cd75dcff8447168ce8df8b58674feb2b49cc53deee2", "0xab477a50ea71870f4e24c4216dc4bbbe4b3f7c254429d83f604d90534f770213"],
        ["8141/empty-proof", "0xf01246d1e648f5bec8fcbb98f83a34a6885d96d362fb5147629122455049ef6a", "0x16df2cdee406141c2878f6047bf418d1d95cf260d4f0e5dc86f68909ac098dcc", "0xcfd654e20ca32541eb05058c79f142902ec94474161995dd65ec4bbe656fb8e1"],
        ["8141/mixed", "0x2e9cda534a3a468b8d3d6f1bfe084e99f08ac6a95490afcfeef38ac60c2a6b01", "0x6d1d58512efd869674765d9fb85a72360c355ffafd685349e4d21a8ffb16c07c", "0x830121497b6b7c47cb9f4207b546163446d7b615a2078fb7ea0ccd5c43c34bee"],
        ["8141/replace-sighash-proof", "0x2e9cda534a3a468b8d3d6f1bfe084e99f08ac6a95490afcfeef38ac60c2a6b01", "0x6d1d58512efd869674765d9fb85a72360c355ffafd685349e4d21a8ffb16c07c", "0x091a7efd094b8032fb168b1f59ee920d48b6c21ce7c44dfd1f19ebac58206e49"],
        ["8141/replace-explicit-proof", "0x2e9cda534a3a468b8d3d6f1bfe084e99f08ac6a95490afcfeef38ac60c2a6b01", "0x6d1d58512efd869674765d9fb85a72360c355ffafd685349e4d21a8ffb16c07c", "0xae50951274f97eefad48c7f4f07984100b2f1c40be63af13765853a00e158c20"],
        ["8250/legacy-domain-no-proofs", "0x63e49fbf5a16d364b3f207020e532aca11c5b79fe6f6625c1a39f615dd99a5a9", "0x01ed4d9e1212a0e491c70cd75dcff8447168ce8df8b58674feb2b49cc53deee2", "0xab477a50ea71870f4e24c4216dc4bbbe4b3f7c254429d83f604d90534f770213"],
        ["8250/single-key-empty-proof", "0x787f0e476cc2d298e59f0e6fa9e4e00e0d1cdb1f8306be9d39f488550075a97b", "0x27b2925636307c50a5eda5a38c6a7c5925d05cae25c2df1773f8ff08227ad958", "0x2b92699523d2e348fbc57ed3b158fc850cf3e3ee5257eddf9f1077c6f1ae0b79"],
        ["8250/mixed", "0x2861b5936f35d8fcf283a4e6cb42f646f5b80efccce38385b803534726a64527", "0x0ecb0cc2cf991c8fdd2786ae94308814bcaeffc14a123eedddb5fba9c220041c", "0xd9ae1d9481c86be8db1defa931b0ebd8536ce335f7258501b6a3ee49fad74fcf"],
        ["8250/different-keys", "0x1f56f8c43ec6c10c2869d63f8a69a321cb94ee33cfe6f2fc1b8c5ade070805fe", "0xc905afcf326a4e39b533041f6b4e3ede2dd166099114dce17ea504d2151e53df", "0x699deebcd34a62ecf24e50973a9a780a4a7c9c15c91b006e190e08dd33b82a53"],
        ["8250/single-use", "0x6ad2c864e9a7c8ad2f6fb5f17ef749da22b264319931c70b2749f65e3121f5ba", "0x54722413fab87647e8a995b2e2b8c3d17fd24027960daeb6a65fc007cb99dc8f", "0x1b2dc8f85106fa5819d7b2321e1932af3d04666e82dd67f040b50346655ba99b"],
        ["8250/replace-sighash-proof", "0x2861b5936f35d8fcf283a4e6cb42f646f5b80efccce38385b803534726a64527", "0x0ecb0cc2cf991c8fdd2786ae94308814bcaeffc14a123eedddb5fba9c220041c", "0x2b621aa674084618b8ad8727334f69ac092b5d039d49e5f17ead74c8f8262a45"],
        ["8250/replace-explicit-proof", "0x2861b5936f35d8fcf283a4e6cb42f646f5b80efccce38385b803534726a64527", "0x0ecb0cc2cf991c8fdd2786ae94308814bcaeffc14a123eedddb5fba9c220041c", "0xc52c6592662f87516cef475b4da16dd18e65477278897e4901179f4f2e16b613"],
    ];

    private static IEnumerable<TestCaseData> Vectors(string[][] vectors)
    {
        foreach (string[] vector in vectors)
            yield return new TestCaseData(vector[0], vector[1], vector[2], vector[3]).SetArgDisplayNames(vector[0]);
    }

    private static IEnumerable<TestCaseData> KeccakCases() => Vectors(KeccakVectors);

    private static IEnumerable<TestCaseData> Sha256Cases() => Vectors(Sha256Vectors);

    [TestCaseSource(nameof(KeccakCases))]
    public void Keccak_matches_EIPs_12845_vectors(string name, string payloadRoot, string sigHash, string txHash) =>
        AssertVector<KeccakTreeHasher>(name, payloadRoot, sigHash, txHash);

    [TestCaseSource(nameof(Sha256Cases))]
    public void Sha256_matches_patched_reference_vectors(string name, string payloadRoot, string sigHash, string txHash)
    {
        byte[] encoded = Encode(Build(Scenarios[name]));
        Transaction decoded = Decode(encoded);

        using (Assert.EnterMultipleScope())
        {
            AssertVector<Sha256SszTreeHasher>(name, payloadRoot, sigHash, txHash);
            AssertVector<TestTreeHasher<Sha256Pair>>(name, payloadRoot, sigHash, txHash);
            Assert.That(decoded.Hash, Is.EqualTo(new Hash256(txHash)), "decoded");
            Assert.That(FrameTxHash.ComputeValue(encoded), Is.EqualTo(new ValueHash256(txHash)), "from the encoding");
            Assert.That(FrameTxSigHash.ComputeValue(decoded), Is.EqualTo(new ValueHash256(sigHash)), "sig hash");
        }
    }

    [TestCase("0xf16c1d2622a3367c398d05b53fba6ed8e582baf2a698e445d4746e99a70e23bc", false, TestName = "Receipt_root_Keccak")]
    [TestCase("0x3f3e7983830488e65ac01775115047df92b1d644a089de428c2235f4124ea779", true, TestName = "Receipt_root_Sha256")]
    public void Receipt_root_matches_reference(string expected, bool sha256)
    {
        // The receipt of test_receipts in assets/eip-8141/tests.py.
        LogEntry log = new(VerifierAddress, [0x00, 0x80, 0xff], [new Hash256(Word(1)), new Hash256(Word(2))]);
        TxReceipt receipt = new()
        {
            TxType = TxType.FrameTx,
            GasUsedTotal = 121_000,
            Payer = SenderAddress,
            FrameReceipts =
            [
                new(1, 8_000, 0, []),
                new(1, 41_000, 32_000, [log, log]),
                new(0, 30_000, 0, []),
                new(2, 0, 0, []),
            ],
        };

        UInt256 root = sha256 ? FrameTxSsz<Sha256SszTreeHasher>.ReceiptRoot(receipt) : FrameTxSsz<KeccakTreeHasher>.ReceiptRoot(receipt);
        Assert.That(FrameTxSsz<Sha256SszTreeHasher>.ToHash(root), Is.EqualTo(new ValueHash256(expected)));
    }

    /// <summary>The "partial" of the mixed vector: the first proof known only by its root.</summary>
    [TestCase("0xf3abe425964ebe16fce826fe9710e0b061a4e80507073a0ea486634ccd2a3a9c", "0x40b0779a82c634cd580d156fe13213430d5708fb1b0fa33c12b3cf5d5f9f1fdc", false, TestName = "Partial_form_Keccak")]
    [TestCase("0x5f8857ab640922df918a9bbed93808aaf3b0e7731bbdcd196ee76739347c89e4", "0x830121497b6b7c47cb9f4207b546163446d7b615a2078fb7ea0ccd5c43c34bee", true, TestName = "Partial_form_Sha256")]
    public void Partial_form_reconstructs_the_tx_hash(string firstProofRoot, string txHash, bool sha256)
    {
        if (sha256) AssertPartialForm<Sha256SszTreeHasher>(firstProofRoot, txHash);
        else AssertPartialForm<KeccakTreeHasher>(firstProofRoot, txHash);
    }

    [Test]
    public void Replacing_a_proof_changes_the_tx_hash_but_not_the_sig_hash()
    {
        Transaction mixed = Build(Mixed);
        foreach (string name in new[] { "8141/replace-sighash-proof", "8141/replace-explicit-proof" })
        {
            Transaction replaced = Build(Scenarios[name]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(FrameTxSigHash.ComputeValue(replaced), Is.EqualTo(FrameTxSigHash.ComputeValue(mixed)), name);
                Assert.That(FrameTxHash.ComputeValue(replaced), Is.Not.EqualTo(FrameTxHash.ComputeValue(mixed)), name);
            }
        }
    }

    /// <summary>A proof frame without a target has no <c>ProofFrame</c> form, so it does not share the hash of one whose
    /// target is the sender.</summary>
    [Test]
    public void Proof_frame_without_target_does_not_alias_one_targeting_the_sender()
    {
        Transaction explicitSender = Build(Mixed);
        Transaction implicitTarget = Build(Mixed);
        TxFrame proof = explicitSender.Frames![0];
        explicitSender.Frames[0] = new TxFrame(FrameMode.Proof, proof.Flags, SenderAddress, proof.ExecutionGasLimit, 0, UInt256.Zero, proof.Data);
        implicitTarget.Frames![0] = new TxFrame(FrameMode.Proof, proof.Flags, null, proof.ExecutionGasLimit, 0, UInt256.Zero, proof.Data);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxHash.ComputeValue(implicitTarget), Is.Not.EqualTo(FrameTxHash.ComputeValue(explicitSender)), "tx hash");
            Assert.That(FrameTxSigHash.ComputeValue(implicitTarget), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(explicitSender)), "sig hash");
        }
    }

    /// <summary>EIPs#12845 has one empty key set, so the RLP wire has one form of it: absent.</summary>
    [Test]
    public void Empty_nonce_key_set_round_trips_through_its_one_wire_form()
    {
        Transaction absent = Build(Mixed);
        Transaction empty = Build(Mixed with { NonceKeys = [] });
        byte[] encoding = Encode(absent);
        Transaction decoded = Decode(Encode(empty));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Encode(empty), Is.EqualTo(encoding));
            Assert.That(decoded.NonceKeys, Is.Null);
            Assert.That(Encode(decoded), Is.EqualTo(encoding));
            Assert.That(decoded.Hash, Is.EqualTo(new Hash256(FrameTxHash.ComputeValue(absent))));
        }
    }

    [Test]
    public void Decode_rejects_an_empty_nonce_key_list()
    {
        // Splice c0, an empty nonce_keys, after the one-byte chain_id of the absent form.
        byte[] absent = Encode(Build(Mixed));
        Assert.That(absent[1], Is.EqualTo(0xf9), "a payload with a two-byte length");
        byte[] empty = [.. absent[..5], 0xc0, .. absent[5..]];
        int length = (empty[2] << 8 | empty[3]) + 1;
        (empty[2], empty[3]) = ((byte)(length >> 8), (byte)length);

        Assert.That(() => Decode(empty), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("empty nonce key set"));
    }

    [Test]
    public void Decode_rejects_a_frame_transaction_without_a_sender()
    {
        Transaction tx = Build(Mixed);
        tx.SenderAddress = null;

        Assert.That(() => Decode(Encode(tx)), Throws.InstanceOf<RlpReaderException>());
    }

    private static byte[] Encode(Transaction tx)
    {
        byte[] encoded = new byte[TxDecoder.Instance.GetLength(tx, RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(encoded);
        TxDecoder.Instance.Encode(ref writer, tx, RlpBehaviors.SkipTypedWrapping);
        return encoded;
    }

    private static Transaction Decode(byte[] encoded) => TxDecoder.Instance.Decode(encoded, RlpBehaviors.SkipTypedWrapping)!;

    private static void AssertVector<THasher>(string name, string payloadRoot, string sigHash, string txHash)
        where THasher : struct, ISszTreeHasher
    {
        Transaction tx = Build(Scenarios[name]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSsz<THasher>.ToHash(FrameTxSsz<THasher>.PayloadRoot(tx)), Is.EqualTo(new ValueHash256(payloadRoot)), "payloadRoot");
            Assert.That(FrameTxSsz<THasher>.ComputeSigHash(tx), Is.EqualTo(new ValueHash256(sigHash)), "sigHash");
            Assert.That(FrameTxSsz<THasher>.ComputeTxHash(tx), Is.EqualTo(new ValueHash256(txHash)), "txHash");
        }
    }

    private static void AssertPartialForm<THasher>(string firstProofRoot, string txHash) where THasher : struct, ISszTreeHasher
    {
        UInt256 payloadRoot = FrameTxSsz<THasher>.PayloadRoot(Build(Mixed));
        UInt256 kept = MemoryMarshal.Read<UInt256>(Bytes.FromHexString(firstProofRoot));
        UInt256 second = FrameTxSsz<THasher>.ProofRoot(ExplicitProof.Bytes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSsz<THasher>.ProofRoot(SigHashProof.Bytes), Is.EqualTo(kept), "the kept root is the proof's");
            Assert.That(FrameTxSsz<THasher>.ComputeTxHash(payloadRoot, [kept, second]), Is.EqualTo(new ValueHash256(txHash)), "kept root");
            Assert.That(FrameTxSsz<THasher>.ComputeTxHash(payloadRoot, [second, second]), Is.Not.EqualTo(new ValueHash256(txHash)), "another root");
        }
    }

    private static Transaction Build(Scenario scenario)
    {
        List<TxFrame> frames = [];
        foreach (Proof proof in scenario.Proofs)
            frames.Add(new TxFrame(FrameMode.Proof, FrameFlags.None, VerifierAddress, 8_000, 0, UInt256.Zero, Bytes.Concat(Word(proof.Key), Word(proof.Msg), proof.Bytes)));

        bool keyed = scenario.NonceKeys is { Length: > 0 };
        frames.Add(new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 80_000, keyed ? 200_000UL : 0, UInt256.Zero, Bytes.FromHexString("0x12345678")));
        frames.Add(new TxFrame(FrameMode.Sender, FrameFlags.None, RecipientAddress, 30_000, 0, UInt256.Zero, Bytes.FromHexString("0x0080ff")));

        return new Transaction
        {
            Type = TxType.FrameTx,
            ChainId = 1,
            NonceKeys = scenario.NonceKeys,
            Nonce = scenario.Nonce,
            SenderAddress = SenderAddress,
            Frames = [.. frames],
            MaxFee = 1_000_000_000_000_000_000,
            GasPrice = 1_000_000_000,
            BlobVersionedHashes = scenario.WithBlob ? [BlobVersionedHash] : [],
        };
    }

    private static byte[] Word(int value) => new UInt256((ulong)value).ToBigEndian();

    private interface IHashFunction
    {
        static abstract void Hash(ReadOnlySpan<byte> input, Span<byte> output);

        /// <summary>The EIP-6493 signing prefix of the hash function.</summary>
        static abstract ReadOnlySpan<byte> SigningPrefix { get; }
    }

    private readonly struct KeccakPair : IHashFunction
    {
        public static void Hash(ReadOnlySpan<byte> input, Span<byte> output) => KeccakHash.ComputeHashBytesToSpan(input, output);
        public static ReadOnlySpan<byte> SigningPrefix => [0x81];
    }

    private readonly struct Sha256Pair : IHashFunction
    {
        public static void Hash(ReadOnlySpan<byte> input, Span<byte> output) => SHA256.HashData(input, output);
        public static ReadOnlySpan<byte> SigningPrefix => [];
    }

    private readonly struct KeccakTreeHasher : ISszTreeHasher
    {
        public static UInt256 Hash(in UInt256 left, in UInt256 right) => TestTreeHasher<KeccakPair>.Hash(left, right);
        public static UInt256 Merkleize(ReadOnlySpan<UInt256> chunks, ulong limit) => TestTreeHasher<KeccakPair>.Merkleize(chunks, limit);
        public static UInt256 MerkleizeProgressive(ReadOnlySpan<UInt256> chunks) => TestTreeHasher<KeccakPair>.MerkleizeProgressive(chunks);
        public static UInt256 MerkleizeProgressive(ReadOnlySpan<byte> bytes) => TestTreeHasher<KeccakPair>.MerkleizeProgressive(bytes);
        public static ValueHash256 SigningHash(in UInt256 objectRoot, in UInt256 domain) => TestTreeHasher<KeccakPair>.SigningHash(objectRoot, domain);
    }

    /// <summary>A plain recursive SSZ Merkleization over any hash function, independent of <c>Merkle</c>.</summary>
    private readonly struct TestTreeHasher<TFunction> : ISszTreeHasher where TFunction : struct, IHashFunction
    {
        public static UInt256 Hash(in UInt256 left, in UInt256 right)
        {
            Span<byte> pair = stackalloc byte[64];
            MemoryMarshal.Write(pair, in left);
            MemoryMarshal.Write(pair[32..], in right);
            Span<byte> parent = stackalloc byte[32];
            TFunction.Hash(pair, parent);
            return MemoryMarshal.Read<UInt256>(parent);
        }

        public static UInt256 Merkleize(ReadOnlySpan<UInt256> chunks, ulong limit)
        {
            ulong size = 1;
            while (size < (limit == 0 ? (ulong)chunks.Length : limit)) size *= 2;
            UInt256[] layer = new UInt256[size];
            chunks.CopyTo(layer);
            while (layer.Length > 1)
            {
                UInt256[] parents = new UInt256[layer.Length / 2];
                for (int i = 0; i < parents.Length; i++) parents[i] = Hash(layer[2 * i], layer[2 * i + 1]);
                layer = parents;
            }

            return layer[0];
        }

        public static UInt256 MerkleizeProgressive(ReadOnlySpan<UInt256> chunks) => MerkleizeProgressive(chunks, 1);

        private static UInt256 MerkleizeProgressive(ReadOnlySpan<UInt256> chunks, int leaves) => chunks.IsEmpty
            ? UInt256.Zero
            : Hash(Merkleize(chunks[..Math.Min(leaves, chunks.Length)], (ulong)leaves), MerkleizeProgressive(chunks[Math.Min(leaves, chunks.Length)..], leaves * 4));

        public static UInt256 MerkleizeProgressive(ReadOnlySpan<byte> bytes)
        {
            byte[] packed = new byte[(bytes.Length + 31) / 32 * 32];
            bytes.CopyTo(packed);
            return MerkleizeProgressive(MemoryMarshal.Cast<byte, UInt256>(packed));
        }

        public static ValueHash256 SigningHash(in UInt256 objectRoot, in UInt256 domain)
        {
            ReadOnlySpan<byte> prefix = TFunction.SigningPrefix;
            Span<byte> preimage = stackalloc byte[prefix.Length + 64];
            prefix.CopyTo(preimage);
            MemoryMarshal.Write(preimage[prefix.Length..], in objectRoot);
            MemoryMarshal.Write(preimage[(prefix.Length + 32)..], in domain);
            ValueHash256 hash = default;
            TFunction.Hash(preimage, hash.BytesAsSpan);
            return hash;
        }
    }
}
