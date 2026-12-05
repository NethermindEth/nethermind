// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezSystemTxDecoderTests
{
    /// <summary>Canonical encoding of chain id 1, nonce 0, target RollupX EEZL2, value 0, input <c>0x01020304</c>.</summary>
    private static readonly byte[] CanonicalVector = Bytes.FromHexString("0x76dd0180944b2760f84b83d6b3829e30a7573b0172b6d6402c808401020304");

    private const int CanonicalTargetByte = 10;

    [Test]
    public void Encode_CanonicalTransaction_ProducesTheCanonicalBytesAndHash()
    {
        Transaction tx = SystemTransactions.Create(chainId: 1, data: [1, 2, 3, 4]);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping), Is.EqualTo(CanonicalVector),
            "the wire bytes must match the canonical encoding byte for byte");
        Assert.That(tx.CalculateHash(), Is.EqualTo(Keccak.Compute(CanonicalVector)), "the hash covers the type byte and the body");
    }

    [Test]
    public void Decode_CanonicalBytes_GivesProtocolFieldsAndReencodesIdentically()
    {
        Transaction tx = Decode(CanonicalVector);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(tx.IsEezSystemTransaction(), Is.True, "the reserved type byte selects the system transaction codec");
        Assert.That(tx.HasSystemTransactionFields(EezChainRules.RollupX(new RollupXSchedule(1, 5, new RollupXL1Reference(10200, 1, TestItem.KeccakA, 0, TestItem.KeccakB), 0))),
            Is.True, "decoding supplies the fixed sender, target, budget and price");
        Assert.That(tx.Signature, Is.Null, "a system transaction is unsigned");
        Assert.That((tx.ChainId, tx.Nonce, tx.Value, tx.Data.ToArray()), Is.EqualTo((1UL, 0UL, UInt256.Zero, new byte[] { 1, 2, 3, 4 })),
            "the body fields are chain id, nonce, target, value and input in that order");
        Assert.That(TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping), Is.EqualTo(CanonicalVector),
            "re-encoding a decoded transaction reproduces the wire bytes");
    }

    [Test]
    public void TxTrie_WithSystemTransaction_CommitsToTheWireBytes() =>
        Assert.That(TxTrie.CalculateRoot([Decode(CanonicalVector)]), Is.EqualTo(TxTrie.CalculateRoot([CanonicalVector])),
            "the transactions root must be computed over the wire bytes");

    private static IEnumerable<TestCaseData> InvalidSystemEncodings()
    {
        byte[][] truncated = new byte[CanonicalVector.Length - 1][];
        for (int length = 1; length < CanonicalVector.Length; length++) truncated[length - 1] = CanonicalVector[..length];
        byte[] wrongTarget = (byte[])CanonicalVector.Clone();
        wrongTarget[CanonicalTargetByte] ^= 1;
        yield return Invalid("TruncatedCanonicalBytes", "", "a prefix is not a transaction", truncated);
        yield return Invalid("CanonicalBytesWithTrailingByte", "", "bytes after the body make the encoding non-canonical", [[.. CanonicalVector, 0x00]]);
        yield return Invalid("CanonicalBytesWithFlippedTarget", "must target", "the reserved sender may only call the EEZL2 predeploy", [wrongTarget]);
        yield return Invalid("ContractCreation", "", "the wire format has no contract creation", [SystemBody(Rlp.Encode(Array.Empty<byte>()))]);
        yield return Invalid("WithSignatureFields", "trailing fields", "the wire format has no signature", [SystemBody(Rlp.Encode(EezConstants.RollupXEezl2Address.Bytes),
            Rlp.Encode(1UL), Rlp.Encode(TestItem.KeccakA.BytesToArray()), Rlp.Encode(TestItem.KeccakB.BytesToArray()))]);

        static TestCaseData Invalid(string name, string message, string because, byte[][] encodings) =>
            new TestCaseData(encodings, message, because).SetName($"Decode_{name}_IsRejected");

        static byte[] SystemBody(byte[] target, params byte[][] trailing) => Bytes.Concat((byte)EezConstants.SystemTxType,
            RlpTestHelper.EncodeSequence([Rlp.Encode(1UL), Rlp.Encode(0UL), target, Rlp.Encode(UInt256.Zero), Rlp.Encode(Array.Empty<byte>()), .. trailing]));
    }

    [TestCaseSource(nameof(InvalidSystemEncodings))]
    public void Decode_InvalidEncoding_IsRejected(byte[][] encodings, string message, string because)
    {
        foreach (byte[] encoded in encodings)
            Assert.That(() => Decode(encoded), Throws.InstanceOf<RlpReaderException>().With.Message.Contains(message), $"{because} ({encoded.Length} bytes)");
    }

    private static IEnumerable<TestCaseData> NativeVectors() => UpstreamVectors.Cases(ProfileVectors, NativeVectorCases, Array.Empty<byte>(), Keccak.Zero);

    private static IEnumerable<TestCaseData> NativeVectorCases()
    {
        foreach (JsonElement vector in NativeProfileVectors())
        {
            string id = vector.GetProperty("id").GetString()!;
            if (id is "native-source-base" or "native-source-next-group")
                yield return new TestCaseData(Bytes.FromHexString(vector.GetProperty("expectedBytes").GetString()!),
                    new Hash256(vector.GetProperty("expectedKeccak256").GetString()!)).SetName($"NativeDecode_Upstream_{id}");
        }
    }

    [TestCaseSource(nameof(NativeVectors))]
    public void NativeDecode_IndependentVector_PreservesBytesAndHash(byte[] encoded, Hash256 expectedHash)
    {
        Transaction tx = DecodeNative(encoded);
        Assert.That((new NativeDecoder().Encode(tx, RlpBehaviors.SkipTypedWrapping), tx.Hash, tx.Type, tx.SenderAddress, tx.Nonce, tx.Signature, tx.GasPrice),
            Is.EqualTo((encoded, expectedHash, EezConstants.NativeSystemTxType, Address.SystemUser, 0UL, (Signature?)null, UInt256.Zero)));
    }

    [Test]
    public void NativeDecode_SixFields_RoundTripsTheCanonicalCrossChainEnvelope()
    {
        byte[] encoded = Bytes.FromHexString("45f84201a042424242424242424242424242424242424242424242424242424242424242428401000000944b2760f84b83d6b3829e30a7573b0172b6d6402c808401020304");
        Transaction tx = DecodeNative(encoded);
        Assert.That((new NativeDecoder().Encode(tx, RlpBehaviors.SkipTypedWrapping), tx.ChainId, tx.GasLimit, tx.To, tx.Value, tx.Data.ToArray()),
            Is.EqualTo((encoded, 1UL, EezChainRules.RollupXSystemTxGasCap, EezConstants.RollupXEezl2Address, UInt256.Zero, new byte[] { 1, 2, 3, 4 })));
    }

    private static IEnumerable<TestCaseData> MalformedNativeFields()
    {
        byte[] oversized = new byte[33];
        oversized.AsSpan().Fill(1);
        foreach ((int field, byte[] value, string name) in new (int, byte[], string)[]
        {
            (0, [0, 1], "PaddedChainId"), (0, oversized[..9], "OversizedChainId"),
            (1, [], "MissingSource"), (1, new byte[31], "ShortSource"), (1, new byte[33], "LongSource"),
            (2, [0, 1], "PaddedGas"), (2, oversized[..9], "OversizedGas"), (2, [1, 0, 0, 1], "GasAboveCap"),
            (3, [], "Creation"), (3, new byte[19], "ShortTarget"), (3, new byte[21], "LongTarget"),
            (3, Address.Zero.Bytes.ToArray(), "ForeignTarget"), (4, [0], "NonCanonicalZeroValue"), (4, oversized, "OversizedValue"),
        })
            yield return new TestCaseData(field, value).SetName($"NativeDecode_{name}_Rejects");
    }

    [TestCaseSource(nameof(MalformedNativeFields))]
    public void NativeDecode_InvalidField_Rejects(int field, byte[] value)
    {
        byte[][] fields = NativeFields();
        fields[field] = value;
        Assert.That(() => DecodeNative(EncodeNativeFields(fields)), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void NativeDecode_MissingOrExtraField_Rejects([Values] bool extra)
    {
        byte[][] fields = NativeFields();
        byte[][] invalid = extra ? [.. fields, []] : fields[..5];
        Assert.That(() => DecodeNative(EncodeNativeFields(invalid)), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void NativeDecode_TruncatedOrTrailingBytes_Rejects([Values] bool allowExtraBytes)
    {
        RlpBehaviors behaviors = allowExtraBytes ? RlpBehaviors.AllowExtraBytes : RlpBehaviors.None;
        byte[] encoded = EncodeNativeFields(NativeFields());
        for (int length = 1; length < encoded.Length; length++)
        {
            byte[] prefix = encoded[..length];
            Assert.That(() => DecodeNative(prefix, behaviors), Throws.InstanceOf<RlpReaderException>(), $"truncated native transaction length {length}");
        }
        Assert.That(() => DecodeNative([.. encoded, 0], behaviors), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void NativeDecode_InvalidHistoryImport_Rejects([Values("excessive-gas", "value", "import")] string field)
    {
        byte[][] fields = NativeFields();
        fields[2] = field == "excessive-gas" ? [0x1e, 0x84, 0x81] : [0x1e, 0x84, 0x80];
        fields[3] = EezConstants.L1HistoryAddress.Bytes.ToArray();
        fields[4] = field == "value" ? [1] : [];
        Assert.That(() => DecodeNative(EncodeNativeFields(fields)), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void NativeEncode_WrongExecutionManagerOrSigningPayload_Rejects([Values] bool signing, [Values] bool length)
    {
        Transaction tx = DecodeNative(EncodeNativeFields(NativeFields()));
        if (!signing)
        {
            tx.To = EezConstants.L1HistoryAddress;
            tx.GasLimit = EezConstants.L1HistoryTxGasCap;
        }
        EezNativeSystemTxDecoder decoder = new(EezConstants.RollupXEezl2Address);
        Assert.That(() =>
        {
            if (length)
                decoder.GetLength(tx, RlpBehaviors.SkipTypedWrapping, forSigning: signing);
            else
            {
                RlpWriter writer = RlpWriter.ContentWriter(new byte[512]);
                decoder.Encode(tx, ref writer, RlpBehaviors.SkipTypedWrapping, forSigning: signing);
            }
        }, Throws.InstanceOf<RlpReaderException>(), "the unsigned native envelope has no signing payload and targets only its execution manager");
    }

    [TestCase(0, 0UL)]
    [TestCase(0, 1UL)]
    [TestCase(0, ulong.MaxValue)]
    [TestCase(4, 0UL)]
    [TestCase(4, 42UL)]
    public void NativeDecode_ChainIdOrManagerValueBoundaries_RoundTrip(int field, ulong value)
    {
        byte[][] fields = NativeFields();
        fields[field] = value == 0 ? [] : value.ToBigEndianByteArrayWithoutLeadingZeros();
        byte[] encoded = EncodeNativeFields(fields);
        Transaction tx = DecodeNative(encoded);
        Assert.That((field == 0 ? (UInt256)tx.ChainId!.Value : tx.Value, new NativeDecoder().Encode(tx, RlpBehaviors.SkipTypedWrapping)),
            Is.EqualTo(((UInt256)value, encoded)));
    }

    [Test]
    public void NativeDecode_ReusedTransaction_ResetsImplicitFields()
    {
        Transaction? tx = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        tx.Nonce = 99;
        tx.GasPrice = 9;
        tx.DecodedMaxFeePerGas = 10;
        Assert.That(tx.Signature, Is.Not.Null, "precondition: the reused transaction has a signature");
        RlpReader reader = new(EncodeNativeFields(NativeFields()));
        new NativeDecoder().Decode(ref reader, ref tx, RlpBehaviors.SkipTypedWrapping);
        Assert.That((tx!.SenderAddress, tx.Nonce, tx.GasPrice, tx.DecodedMaxFeePerGas, tx.Signature),
            Is.EqualTo((Address.SystemUser, 0UL, UInt256.Zero, UInt256.Zero, (Signature?)null)));
    }

    private static byte[][] NativeFields() =>
        [[1], RepeatedHash(0x42).ToByteArray(), [1, 0, 0, 0], EezConstants.RollupXEezl2Address.Bytes.ToArray(), [], [1, 2, 3, 4]];

    private static byte[] EncodeNativeFields(byte[][] fields)
    {
        byte[][] encoded = new byte[fields.Length][];
        for (int i = 0; i < fields.Length; i++) encoded[i] = Rlp.Encode(fields[i]);
        return Bytes.Concat((byte)EezConstants.NativeSystemTxType, RlpTestHelper.EncodeSequence(encoded));
    }

    private static Transaction DecodeNative(byte[] encoded, RlpBehaviors behaviors = RlpBehaviors.None)
    {
        RlpReader reader = new(encoded);
        Transaction? tx = null;
        new NativeDecoder().Decode(ref reader, ref tx, RlpBehaviors.SkipTypedWrapping | behaviors);
        return tx!;
    }

    private static Transaction Decode(byte[] encoded) => Rlp.Decode<Transaction>(encoded, RlpBehaviors.SkipTypedWrapping)!;

    private sealed class NativeDecoder : TxDecoder<Transaction>
    {
        internal NativeDecoder() => RegisterDecoder(new EezNativeSystemTxDecoder(EezConstants.RollupXEezl2Address));
    }

    private static IEnumerable<TestCaseData> CurrentSourceVectors() => UpstreamVectors.Cases(ProfileVectors, CurrentSourceCases, default(JsonElement));

    private static IEnumerable<TestCaseData> CurrentSourceCases()
    {
        foreach (JsonElement vector in NativeProfileVectors())
            if (vector.GetProperty("id").GetString()!.StartsWith("source-", StringComparison.Ordinal))
                yield return new TestCaseData(vector).SetName($"NativeSource_Upstream_{vector.GetProperty("id").GetString()}");
    }

    [TestCaseSource(nameof(CurrentSourceVectors))]
    public void NativeSource_CurrentVector_MatchesExactAbiAndHash(JsonElement vector)
    {
        JsonElement args = vector.GetProperty("arguments");
        NativeLiveSource source = new(NativeNumber(args[1]), new ValueHash256(args[2].GetString()!));
        ulong index = NativeNumber(args[3]);
        Assert.That((source.EncodeEntry(index), source.Entry(index)),
            Is.EqualTo((Bytes.FromHexString(vector.GetProperty("expectedBytes").GetString()!), new ValueHash256(vector.GetProperty("expectedKeccak256").GetString()!))));
    }

    [Test]
    public void NativeSource_CoreCallHash_MatchesIndependentHash()
    {
        ValueHash256 actual = CrossChainCallHash.Compute(false, new Address("0x1111111111111111111111111111111111111111"), 0,
            new Address("0x2222222222222222222222222222222222222222"), 7, 5, 0, [0xaa, 0xbb]);
        Assert.That(actual, Is.EqualTo(new ValueHash256(SourceVector("core-call-hash").GetProperty("expectedKeccak256").GetString()!)));
    }

    [Test]
    public void NativeSource_GroupIdentity_BindsOriginalOrdinalAndContext([Values("chain", "parent", "index")] string field)
    {
        NativeLiveSource baseline = new(901, RepeatedHash(0x88));
        NativeLiveSource changed = new(field == "chain" ? ulong.MaxValue : 901UL,
            RepeatedHash(field == "parent" ? (byte)0x89 : (byte)0x88));
        Assert.That(changed.Entry(field == "index" ? ulong.MaxValue : 3UL), Is.Not.EqualTo(baseline.Entry(3)));
    }

    [Test]
    public void NativeSource_ConsumedSuffix_RetainsCompleteOriginalGroupOrdinal()
    {
        ValueHash256 original = new(SourceVector("source-base").GetProperty("expectedKeccak256").GetString()!);
        ValueHash256 consumed = new(SourceVector("source-after-prefix-consumed").GetProperty("expectedKeccak256").GetString()!);
        NativeLiveSource source = new(901, RepeatedHash(0x88));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(original, Is.Not.EqualTo(default(ValueHash256)));
        Assert.That(source.Entry(3), Is.EqualTo(original));
        Assert.That(source.Entry(3), Is.EqualTo(consumed));
        Assert.That(source.Entry(0), Is.Not.EqualTo(consumed));
    }

    [Test]
    public void NativeSource_MissingLiveContext_Rejects([Values("chain", "parent")] string field) =>
        Assert.That(() => new NativeLiveSource(field == "chain" ? 0UL : 901UL,
            field == "parent" ? default : RepeatedHash(0x88)), Throws.TypeOf<ArgumentException>());

    private static ValueHash256 RepeatedHash(byte value)
    {
        Span<byte> bytes = stackalloc byte[32];
        bytes.Fill(value);
        return new ValueHash256(bytes);
    }

    private static ulong NativeNumber(JsonElement value) => ulong.Parse(value.GetString()!, CultureInfo.InvariantCulture);
    private const string ProfileVectors = UpstreamVectors.RollupX + "crates/eez-control-rpc/conformance";

    private static JsonElement.ArrayEnumerator NativeProfileVectors() =>
        StatelessFixtures.ReadJson(ProfileVectors, "native-profile-v1.json").GetProperty("vectors").EnumerateArray();

    private static JsonElement SourceVector(string id) => NativeProfileVectors().First(vector => vector.GetProperty("id").GetString() == id);
}
