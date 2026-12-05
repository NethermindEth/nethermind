// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nethermind.Core.Test.Encoding;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Network;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;
using NUnit.Framework;
using Snappier;

namespace Nethermind.Eez.Test;

public partial class SequencerHeadTests
{
    private const string SignerKey = "ac0974bec39a17e36ba4a6b4d238ff944bacb478cbed5efcae784d7bf4f2ff80";
    private static readonly Address Registry = new("0x5FbDB2315678afecb367f032d93F642f64180aa3");
    private static readonly Address Signer = new("0xf39Fd6e51aad88F6F4ce6aB8827279cffFb92266");
    private static readonly Hash256 BlockHash = new("0xd122d407ef1f4b4722b48ba4dd225fa5cba50a2b95a1265585060f0464dcce25");
    private static readonly Hash256 ParentHash = new("0x" + new string('a', 64));
    private static readonly SequencerHeadClaim Claim = new(1, 7, BlockHash, ParentHash, 1700000000000, 1);
    private static readonly byte[] Envelope = LoadEnvelope();
    private static readonly byte[] Compressed = Snappy.CompressToArray(Envelope);
    private static readonly EezChainRules Rules = EezChainRules.Rollup0.WithRollup0NativeTransactions();
    private readonly SequencerHeadCodec _codec = Codec(1337, Registry, 1, Signer);

    [Test]
    public void Published_vector_matches_hashes_signature_block_message_id_and_signed_envelope()
    {
        VerifiedSequencerHead head = Decode(Compressed);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_codec.Topic, Is.EqualTo("/eez/1337/1/heads/0"));
            Assert.That(_codec.DomainSeparator, Is.EqualTo(new Hash256("0x7bcd13c41deec50e6183399b45bf4a4676869087cef8d68623fe7ff72b7f8f9c")));
            Assert.That(_codec.SigningHash(Claim), Is.EqualTo(new Hash256("0x14fb14f7072872b45edee4f4136fb40bce291cc9baacd928b65157800681e090")));
            Assert.That(head.Claim, Is.EqualTo(Claim));
            Assert.That(head.Signer, Is.EqualTo(Signer));
            Assert.That(head.Block.Hash, Is.EqualTo(BlockHash));
            Assert.That(head.Block.Withdrawals, Is.Empty);
            Assert.That(_codec.MessageId(Compressed).ToHexString(), Is.EqualTo("81d7c145eb07b6c067870afb26ccda4aabdff8e7"));
        }
        using PrivateKey key = new(SignerKey);
        byte[] published = _codec.Encode(Claim, key, head.Block)!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(Snappy.DecompressToArray(published), Is.EqualTo(Envelope), "signing the published vector reproduces its envelope");
        Assert.That(_codec.TryDecode(published, out VerifiedSequencerHead? decoded), Is.True);
        Assert.That(decoded!.Claim, Is.EqualTo(Claim));
    }

    [Test]
    public void Recompression_preserves_message_id()
    {
        byte[] literal = LiteralCompress(Envelope);
        Assert.That(literal, Is.Not.EqualTo(Compressed));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_codec.TryDecode(literal, out _), Is.True);
        Assert.That(_codec.MessageId(literal), Is.EqualTo(_codec.MessageId(Compressed)));
    }

    [TestCaseSource(nameof(MalformedEnvelopes))]
    public void Rejects_noncanonical_invalid_or_extended_envelope(byte[] encoded) =>
        Assert.That(_codec.TryDecode(Snappy.CompressToArray(encoded), out _), Is.False);

    private static IEnumerable<byte[]> MalformedEnvelopes()
    {
        (byte[] valid, byte[] block) = EnvelopeItems();
        byte[] claim = EncodeClaim(Claim);
        List<byte[]> signatures = [valid[..64], [.. valid, 0]];
        foreach (byte recovery in new byte[] { 0, 1, 26, 29, 35, 255 })
        {
            byte[] signature = (byte[])valid.Clone();
            signature[64] = recovery;
            signatures.Add(signature);
        }
        UInt256 order = UInt256.Parse("0xfffffffffffffffffffffffffffffffebaaedce6af48a03bbfd25e8cd0364141");
        foreach (int offset in new[] { 0, 32 })
        {
            byte[] zero = (byte[])valid.Clone();
            zero.AsSpan(offset, 32).Clear();
            signatures.Add(zero);
            byte[] atOrder = (byte[])valid.Clone();
            order.ToBigEndian(atOrder.AsSpan(offset, 32));
            signatures.Add(atOrder);
        }
        byte[] malleated = (byte[])valid.Clone();
        (order - new UInt256(valid.AsSpan(32, 32), isBigEndian: true)).ToBigEndian(malleated.AsSpan(32, 32));
        malleated[64] = valid[64] == 27 ? (byte)28 : (byte)27;
        signatures.Add(malleated);
        List<byte[]> envelopes = signatures.ConvertAll(signature => RlpTestHelper.EncodeSequence(claim, Rlp.Encode(signature), Rlp.Encode(block)));
        envelopes.Add(RlpTestHelper.EncodeSequence(claim, Rlp.Encode(valid), RlpTestHelper.OfEmptyByteArray));
        envelopes.Add(RlpTestHelper.EncodeSequence(claim, Rlp.Encode(valid), Rlp.Encode(block), Rlp.Encode(0UL)));
        envelopes.Add([.. Envelope, 0]);
        byte[] paddedClaim = RlpTestHelper.EncodeSequence([0x81, 1], Rlp.Encode(Claim.Number), Rlp.Encode(Claim.BlockHash),
            Rlp.Encode(Claim.ParentHash), Rlp.Encode(Claim.EpochMs), Rlp.Encode(Claim.Counter));
        envelopes.Add(RlpTestHelper.EncodeSequence(paddedClaim, Rlp.Encode(valid), Rlp.Encode(block)));
        return envelopes;
    }

    [Test]
    public void Rejects_foreign_rollup_registry_chain_and_signer()
    {
        SequencerHeadCodec[] codecs = [
            Codec(1337, Registry, 2, Signer), Codec(1337, TestItem.AddressA, 1, Signer),
            Codec(1338, Registry, 1, Signer), Codec(1337, Registry, 1, TestItem.AddressB),
        ];
        using IDisposable scope = Assert.EnterMultipleScope();
        foreach (SequencerHeadCodec codec in codecs) Assert.That(codec.TryDecode(Compressed, out _), Is.False);
    }

    [Test]
    public void Rejects_claim_or_body_root_that_disagrees_with_its_block([Values("number", "parent", "hash", "txRoot")] string field)
    {
        VerifiedSequencerHead head = Decode(Compressed);
        if (field == "txRoot") head.Block.Header.TxRoot = TestItem.KeccakA;
        SequencerHeadClaim claim = field switch
        {
            "number" => Claim with { Number = 8 },
            "parent" => Claim with { ParentHash = TestItem.KeccakA },
            "hash" => Claim with { BlockHash = TestItem.KeccakA },
            _ => Claim with { BlockHash = head.Block.Header.CalculateHash() },
        };
        Assert.That(_codec.TryDecode(Snappy.CompressToArray(SignEnvelope(claim, Rlp.Encode(head.Block))), out _), Is.False);
    }

    [Test]
    public void Accepts_every_optional_header_prefix([Range(15, 23)] int fields)
    {
        byte[][] header = HeaderFields();
        header[15] = Rlp.Encode(0UL);
        VerifiedSequencerHead head = Decode(EncodeBlock(header[..fields], withdrawals: fields >= 17 ? RlpTestHelper.OfEmptyList : null));
        Assert.That(head.Block.Hash, Is.EqualTo(Keccak.Compute(RlpTestHelper.EncodeSequence(header[..fields]))));
    }

    [Test]
    public void Accepts_large_header_with_an_explicit_limit_without_changing_shared_default()
    {
        byte[][] header = HeaderFields();
        header[12] = Rlp.Encode(new byte[5 * 1024 * 1024]);
        byte[] encodedHeader = RlpTestHelper.EncodeSequence(header);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(() => new HeaderDecoder().DecodeComplete(encodedHeader), Throws.TypeOf<RlpLimitException>());
        Assert.That(_codec.TryDecode(EncodeBlock(header), out _), Is.True);
    }

    [Test]
    public void Accepts_exact_decompressed_limit_and_literal_compression_above_that_limit()
    {
        byte[][] header = HeaderFields();
        header[12] = Rlp.Encode(new byte[SequencerHeadCodec.MaxMessageSize - 1024]);
        byte[] first = Snappy.DecompressToArray(EncodeBlock(header));
        int payloadLength = SequencerHeadCodec.MaxMessageSize - 1024 + SequencerHeadCodec.MaxMessageSize - first.Length;
        header[12] = Rlp.Encode(new byte[payloadLength]);
        byte[] compressed = EncodeBlock(header);
        byte[] raw = Snappy.DecompressToArray(compressed);
        Assert.That(raw.Length, Is.EqualTo(SequencerHeadCodec.MaxMessageSize));
        byte[] literal = LiteralCompress(raw);
        Assert.That(literal.Length, Is.GreaterThan(SequencerHeadCodec.MaxMessageSize));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_codec.TryDecode(compressed, out _), Is.True);
        Assert.That(_codec.TryDecode(literal, out _), Is.True);
        Assert.That(_codec.MessageId(literal), Is.EqualTo(_codec.MessageId(compressed)));
    }

    [TestCase(1, false)]
    [TestCase(16, false)]
    [TestCase(19, true)]
    [TestCase(20, true)]
    [TestCase(21, true)]
    public void Rejects_mismatched_or_empty_header_hash(int field, bool empty)
    {
        byte[][] header = HeaderFields();
        header[field] = empty ? RlpTestHelper.OfEmptyByteArray : Rlp.Encode(TestItem.KeccakA);
        Assert.That(_codec.TryDecode(EncodeBlock(header), out _), Is.False);
    }

    [Test]
    public void Accepts_zero_base_fee_ommer_headers_without_changing_their_shape()
    {
        byte[][] uncle = HeaderFields()[..16];
        uncle[15] = Rlp.Encode(0UL);
        byte[] uncles = RlpTestHelper.EncodeSequence([RlpTestHelper.EncodeSequence(uncle)]);
        byte[][] header = HeaderFields();
        header[1] = Rlp.Encode(Keccak.Compute(uncles));
        Assert.That(_codec.TryDecode(EncodeBlock(header, uncles: uncles), out _), Is.True);
    }

    [Test]
    public void Accepts_canonical_typed_transactions_and_rejects_unwrapped_copies()
    {
        Transaction transaction = Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(1337)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Hash256 root = TxTrie.CalculateRoot([transaction]);
        VerifiedSequencerHead head = Decode(EncodeTransactionBlock(root, TxDecoder.Instance.Encode(transaction)));
        byte[] unwrapped = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(head.Block.Transactions[0].Hash, Is.EqualTo(transaction.Hash));
        Assert.That(_codec.TryDecode(EncodeTransactionBlock(root, unwrapped), out _), Is.False);
    }

    [Test]
    public void Accepts_a_signed_set_code_transaction()
    {
        AuthorizationTuple authorization = new EthereumEcdsa(1337).Sign(TestItem.PrivateKeyB, 1337, TestItem.AddressC, 0);
        Transaction transaction = Build.A.Transaction.WithType(TxType.SetCode).WithChainId(1337).WithTo(TestItem.AddressB)
            .WithAuthorizationCode(authorization).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        VerifiedSequencerHead head = Decode(EncodeTransactionBlock(TxTrie.CalculateRoot([transaction]), TxDecoder.Instance.Encode(transaction)));
        Assert.That((head.Block.Transactions[0].Type, head.Block.Transactions[0].Hash), Is.EqualTo((TxType.SetCode, transaction.Hash)),
            "the 0x04 transactions of the profile ride on the overlay");
    }

    [TestCase(0x45, "0x4200000000000000000000000000000000000007", true, TestName = "Accepts a 0x45 system transaction to EEZL2")]
    [TestCase(0x45, "0x4B2760F84B83d6b3829E30A7573B0172B6d6402C", false, TestName = "Rejects a 0x45 system transaction to the other profile destination")]
    [TestCase(0x76, "0x4200000000000000000000000000000000000007", false, TestName = "Rejects a 0x76 system transaction")]
    public void Takes_only_the_native_system_transaction_to_EEZL2(byte type, string destination, bool accepted)
    {
        Address to = new(destination);
        Transaction transaction = type == (byte)EezConstants.NativeSystemTxType
            ? new Transaction { Type = EezConstants.NativeSystemTxType, ChainId = 1337, ExtensionData = TestItem.KeccakA, SenderAddress = Address.SystemUser, To = to, GasLimit = 100_000, Data = new byte[] { 1 } }
            : SystemTransactions.Create(chainId: 1337, data: [1]);
        TxDecoder encoder = TxDecoder.Create();
        encoder.RegisterDecoder(new EezNativeSystemTxDecoder(to));
        encoder.RegisterDecoder(EezTxType.CreateDecoder());
        Assert.That(_codec.TryDecode(EncodeTransactionBlock(TxTrie.CalculateRoot([transaction], encoder), encoder.Encode(transaction)), out _), Is.EqualTo(accepted));
    }

    [Test]
    public void Rejects_a_decodable_transaction_type_outside_the_profile()
    {
        Transaction transaction = new()
        {
            Type = TxType.FrameTx,
            ChainId = 1337,
            SenderAddress = TestItem.AddressA,
            FrameSignatures = [],
            Frames = [new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressB, 100000, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty)],
        };
        byte[] encoded = TxDecoder.Instance.Encode(transaction);
        RlpReader reader = new(encoded);
        Transaction decoded = TxDecoder.Instance.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipPooledTransactions | RlpBehaviors.ExcludeHashes);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(decoded.Type, Is.EqualTo(TxType.FrameTx));
        Assert.That(_codec.TryDecode(EncodeTransactionBlock(TxTrie.CalculateRoot([transaction]), encoded), out _), Is.False);
    }

    [Test]
    public void Accepts_a_nonempty_withdrawal_list_with_the_matching_root()
    {
        byte[] withdrawal = RlpTestHelper.EncodeSequence(Rlp.Encode(1UL), Rlp.Encode(2UL), Rlp.Encode(TestItem.AddressA.Bytes), Rlp.Encode(3UL));
        Withdrawal item = new WithdrawalDecoder().DecodeCompleteNotNull(withdrawal);
        byte[][] header = HeaderFields();
        header[16] = Rlp.Encode(WithdrawalTrie.CalculateRoot([item]));
        VerifiedSequencerHead head = Decode(EncodeBlock(header, withdrawals: RlpTestHelper.EncodeSequence([withdrawal])));
        Assert.That(head.Block.Withdrawals, Has.Length.EqualTo(1));
    }

    [Test]
    public void Rejects_unsigned_body_changes_before_transaction_allocations()
    {
        byte[][] transactions = new byte[100000][];
        Array.Fill(transactions, Bytes.FromHexString("c98080808080801b0101"));
        byte[] block = RlpTestHelper.EncodeSequence(RlpTestHelper.EncodeSequence(HeaderFields()[..21]), RlpTestHelper.EncodeSequence(transactions), RlpTestHelper.OfEmptyList, RlpTestHelper.OfEmptyList);
        byte[] signature = EnvelopeItems().Signature;
        byte[] message = Snappy.CompressToArray(RlpTestHelper.EncodeSequence(EncodeClaim(Claim), Rlp.Encode(signature), Rlp.Encode(block)));
        Decode(Compressed);
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool accepted = _codec.TryDecode(message, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(accepted, Is.False);
        Assert.That(allocated, Is.LessThan(4 * 1024 * 1024));
    }

    [Test]
    public void Rejects_padded_snappy_preamble_before_decompression()
    {
        byte[] padded = [Compressed[0], (byte)(Compressed[1] | 0x80), 0, .. Compressed.AsSpan(2)];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(SequencerHeadCodec.HasValidPreamble(padded), Is.False);
        Assert.That(SequencerHeadCodec.HasValidPreamble(new byte[SequencerHeadCodec.MaxFrameSize + 1]), Is.False);
        Assert.That(_codec.TryDecode(padded, out _), Is.False);
        Assert.That(_codec.MessageId(padded), Is.EqualTo(InvalidMessageId(padded)));
    }

    [TestCaseSource(nameof(InvalidSnappy))]
    public void Rejects_invalid_or_oversized_snappy(byte[] bytes)
    {
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_codec.TryDecode(bytes, out _), Is.False);
        Assert.That(_codec.MessageId(bytes), Is.EqualTo(InvalidMessageId(bytes)));
    }

    private static IEnumerable<byte[]> InvalidSnappy() => [
        [], [0x80], [1, 0], [0x81, 0x80, 0x80, 5], [0x80, 0x80, 0x80, 0x80, 0],
        Snappy.CompressToArray(new byte[SequencerHeadCodec.MaxMessageSize + 1]),
    ];

    [Test]
    public void Tracker_preserves_first_equivocation_and_orders_sources_by_epoch()
    {
        VerifiedSequencerHead head = Decode(Compressed);
        SequencerHeadTracker tracker = new();
        Observe(tracker, head, Claim.EpochMs, SequencerHeadVerdict.Accept);
        Observe(tracker, head, Claim.EpochMs, SequencerHeadVerdict.Ignore);
        Observe(tracker, head with { Claim = Claim with { BlockHash = TestItem.KeccakA } }, Claim.EpochMs, SequencerHeadVerdict.Reject);
        AssertCandidates(tracker, head);
        VerifiedSequencerHead newer = head with { Claim = Claim with { EpochMs = Claim.EpochMs + 1, Counter = 1 } };
        Observe(tracker, newer, Claim.EpochMs, SequencerHeadVerdict.Accept);
        AssertCandidates(tracker, newer, head);
    }

    [Test]
    public void Tracker_limits_sources_and_remembers_only_heads_up_to_the_future_boundary()
    {
        VerifiedSequencerHead head = Decode(Compressed);
        Observe(new SequencerHeadTracker(), head, Claim.EpochMs - SequencerHeadTracker.MaxFutureMs, SequencerHeadVerdict.Accept);
        SequencerHeadTracker tracker = new();
        Observe(tracker, head, Claim.EpochMs - SequencerHeadTracker.MaxFutureMs - 1, SequencerHeadVerdict.Ignore);
        AssertCandidates(tracker);
        for (ulong epoch = 1; epoch <= SequencerHeadTracker.MaxSources + 1; epoch++)
            Observe(tracker, head with { Claim = Claim with { EpochMs = epoch } }, epoch, SequencerHeadVerdict.Accept);
        Assert.That(Array.ConvertAll(tracker.Candidates(), item => item.Claim.EpochMs), Is.EqualTo(new ulong[] { 9, 8, 7, 6, 5, 4, 3, 2 }));
        Observe(tracker, head with { Claim = Claim with { EpochMs = 1 } }, 1, SequencerHeadVerdict.Ignore);
    }

    [Test]
    public void Tracker_replaces_higher_counters_and_ignores_lower_counters()
    {
        VerifiedSequencerHead head = Decode(Compressed);
        SequencerHeadTracker tracker = new();
        Observe(tracker, head, Claim.EpochMs, SequencerHeadVerdict.Accept);
        VerifiedSequencerHead newer = head with { Claim = Claim with { Counter = 3 } };
        Observe(tracker, newer, Claim.EpochMs, SequencerHeadVerdict.Accept);
        Observe(tracker, head with { Claim = Claim with { Counter = 2 } }, Claim.EpochMs, SequencerHeadVerdict.Ignore);
        AssertCandidates(tracker, newer);
    }

    private static void Observe(SequencerHeadTracker tracker, VerifiedSequencerHead head, ulong now, SequencerHeadVerdict expected) =>
        Assert.That(tracker.Observe(head, now), Is.EqualTo(expected));

    private static void AssertCandidates(SequencerHeadTracker tracker, params VerifiedSequencerHead[] expected) =>
        Assert.That(tracker.Candidates(), Is.EqualTo(expected));

    private VerifiedSequencerHead Decode(byte[] bytes)
    {
        Assert.That(_codec.TryDecode(bytes, out VerifiedSequencerHead? head), Is.True);
        return head!;
    }

    private byte[] EncodeBlock(byte[][] header, byte[]? transactions = null, byte[]? uncles = null, byte[]? withdrawals = null)
    {
        byte[] encodedHeader = RlpTestHelper.EncodeSequence(header);
        byte[] block = header.Length >= 17
            ? RlpTestHelper.EncodeSequence(encodedHeader, transactions ?? RlpTestHelper.OfEmptyList, uncles ?? RlpTestHelper.OfEmptyList, withdrawals ?? RlpTestHelper.OfEmptyList)
            : RlpTestHelper.EncodeSequence(encodedHeader, transactions ?? RlpTestHelper.OfEmptyList, uncles ?? RlpTestHelper.OfEmptyList);
        SequencerHeadClaim claim = Claim with { BlockHash = Keccak.Compute(encodedHeader) };
        return Snappy.CompressToArray(SignEnvelope(claim, block));
    }

    private byte[] EncodeTransactionBlock(Hash256 txRoot, byte[] transaction)
    {
        byte[][] header = HeaderFields();
        header[4] = Rlp.Encode(txRoot);
        return EncodeBlock(header, transactions: RlpTestHelper.EncodeSequence([transaction]));
    }

    private static (byte[] Signature, byte[] Block) EnvelopeItems()
    {
        RlpReader outer = new(Envelope);
        RlpReader reader = outer.EnterSequence(out _);
        reader.SkipItem();
        return (reader.DecodeByteArray(), reader.DecodeByteArray());
    }

    private static byte[][] HeaderFields()
    {
        RlpReader outer = new(Envelope);
        RlpReader envelope = outer.EnterSequence(out _);
        envelope.SkipItem();
        envelope.SkipItem();
        RlpReader blockOuter = new(envelope.DecodeByteArraySpan());
        RlpReader block = blockOuter.EnterSequence(out _);
        RlpReader header = block.EnterSequence(out _);
        List<byte[]> fields = [];
        while (header.HasNext) fields.Add(header.ReadEncodedItem().ToArray());
        return [.. fields, Rlp.Encode(Keccak.Zero), Rlp.Encode(0UL)];
    }

    private static byte[] EncodeClaim(in SequencerHeadClaim claim) => RlpTestHelper.EncodeSequence(
        Rlp.Encode(claim.RollupId), Rlp.Encode(claim.Number), Rlp.Encode(claim.BlockHash),
        Rlp.Encode(claim.ParentHash), Rlp.Encode(claim.EpochMs), Rlp.Encode(claim.Counter));

    private byte[] SignEnvelope(SequencerHeadClaim claim, byte[] block)
    {
        using PrivateKey key = new(SignerKey);
        Signature signature = new Ecdsa().Sign(key, _codec.SigningHash(claim).ValueHash256);
        byte[] bytes = [.. signature.Bytes, (byte)signature.V];
        return RlpTestHelper.EncodeSequence(EncodeClaim(claim), Rlp.Encode(bytes), Rlp.Encode(block));
    }

    private static SequencerHeadCodec Codec(ulong chainId, Address registry, ulong rollupId, Address signer) =>
        new(chainId, registry, rollupId, signer, Rules.TransactionDecoder, Rules.SystemTransactionType);

    private static byte[] InvalidMessageId(byte[] data)
    {
        byte[] topic = Encoding.ASCII.GetBytes("/eez/1337/1/heads/0");
        byte[] bytes = new byte[12 + topic.Length + data.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(4), (ulong)topic.Length);
        topic.CopyTo(bytes, 12);
        data.CopyTo(bytes, 12 + topic.Length);
        return SHA256.HashData(bytes)[..20];
    }

    private static byte[] LiteralCompress(byte[] bytes)
    {
        List<byte> prefix = [];
        uint length = (uint)bytes.Length;
        while (length >= 128)
        {
            prefix.Add((byte)((length & 0x7f) | 0x80));
            length >>= 7;
        }
        prefix.Add((byte)length);
        uint last = (uint)bytes.Length - 1;
        int width = last <= byte.MaxValue ? 1 : last <= ushort.MaxValue ? 2 : 3;
        prefix.Add((byte)((59 + width) << 2));
        for (int index = 0; index < width; index++) prefix.Add((byte)(last >> (index * 8)));
        byte[] data = new byte[prefix.Count + bytes.Length];
        prefix.CopyTo(data);
        bytes.CopyTo(data, prefix.Count);
        return data;
    }

    private static byte[] LoadEnvelope()
    {
        string path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "p2p", "signed-head-v0.json");
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path));
        return Bytes.FromHexString(json.RootElement.GetProperty("envelope").GetString()!);
    }
}
