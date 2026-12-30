// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezSystemTxDecoderTests
{
    [Test]
    public void CreateBlocks_CountBoundaries_EnforcesOneTo64([Values(0, 1, 64, 65)] int count)
    {
        NativeHistoryBlock[] blocks = new NativeHistoryBlock[count];
        for (int index = 0; index < count; index++) blocks[index] = new((ulong)index + 1, RepeatedHash(1));
        if (count is 0 or 65)
            Assert.That(() => NativeHistoryEnvelope.CreateBlocks(901, blocks), Throws.InstanceOf<RlpReaderException>());
        else
            Assert.That(NativeHistoryEnvelope.Decode(NativeHistoryEnvelope.CreateBlocks(901, blocks).Encode()).Blocks.Length, Is.EqualTo(count));
    }

    [Test]
    public void CreateBlocks_SparseNumbersAndRepeatedHashes_OwnsExactPairs([Values(0UL, 1UL, ulong.MaxValue)] ulong chainId)
    {
        NativeHistoryBlock[] expected = [new(7, RepeatedHash(1)), new(256, RepeatedHash(1)), new(ulong.MaxValue, RepeatedHash(2))];
        NativeHistoryBlock[] supplied = expected.AsSpan().ToArray();
        NativeHistoryEnvelope created = NativeHistoryEnvelope.CreateBlocks(chainId, supplied);
        Array.Clear(supplied);
        byte[] encoded = created.Encode();
        NativeHistoryEnvelope decoded = NativeHistoryEnvelope.Decode(encoded);
        Array.Clear(encoded);
        Assert.That((created.Blocks.ToArray(), decoded.Blocks.ToArray(), decoded.ChainId), Is.EqualTo((expected, expected, chainId)),
            "caller mutation cannot change owned records; decoding retains gaps and repeated hashes without inventing records");
    }

    [Test]
    public void Decode_TruncatedOrHashList_Rejects()
    {
        byte[] encoded = NativeHistoryEnvelope.CreateBlocks(ulong.MaxValue, [new(ulong.MaxValue, RepeatedHash(1))]).Encode();
        for (int length = 0; length < encoded.Length; length++)
        {
            byte[] truncated = encoded[..length];
            Assert.That(() => NativeHistoryEnvelope.Decode(truncated), Throws.InstanceOf<RlpReaderException>(), $"length {length}");
        }
        byte[] hashList = [NativeHistoryEnvelope.Type, .. RlpTestHelper.EncodeSequence(Rlp.Encode(1UL), Rlp.Encode(901UL), RlpTestHelper.EncodeSequence(Rlp.Encode(RepeatedHash(1).Bytes)))];
        Assert.That(() => NativeHistoryEnvelope.Decode(hashList), Throws.InstanceOf<RlpReaderException>(), "a bare hash list is not a block record");
    }

    [Test]
    public void CreateBlocks_InvalidNumberOrHash_Rejects([Values("zero", "duplicate", "descending", "hash")] string field)
    {
        NativeHistoryBlock[] blocks = [new(1, RepeatedHash(1)), new(2, RepeatedHash(2))];
        blocks[1] = field switch
        {
            "zero" => new(0, RepeatedHash(2)),
            "duplicate" => new(1, RepeatedHash(2)),
            "descending" => new(1, RepeatedHash(2)),
            _ => new(2, default),
        };
        if (field == "descending") blocks[0] = new(2, RepeatedHash(1));
        Assert.That(() => NativeHistoryEnvelope.CreateBlocks(901, blocks), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void DecodeBlocks_NoncanonicalOrInvalidRecord_Rejects(
        [Values("empty", "zero", "duplicate", "descending", "zero-hash", "short-hash", "long-hash", "number-wide", "number-zero-prefix", "number-long", "pair-string", "missing-hash", "extra-field", "count", "list-string", "trailing", "type", "version", "version-long", "chain-wide", "chain-zero-prefix", "pair-long", "list-long", "outer-long")] string field)
    {
        byte[] hash = Rlp.Encode(RepeatedHash(1).Bytes);
        if (field == "zero-hash") hash = Rlp.Encode(new byte[Hash256.Size]);
        if (field == "short-hash") hash = Rlp.Encode(new byte[31]);
        if (field == "long-hash") hash = Rlp.Encode(new byte[33]);
        byte[] number = field switch
        {
            "zero" => Rlp.Encode(0UL),
            "number-wide" => Rlp.Encode(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1, 1 }),
            "number-zero-prefix" => [0x82, 0, 1],
            "number-long" => [0x81, 1],
            _ => Rlp.Encode(1UL),
        };
        byte[] pair = field switch
        {
            "pair-string" => hash,
            "missing-hash" => RlpTestHelper.EncodeSequence(number),
            "extra-field" => RlpTestHelper.EncodeSequence(number, hash, Rlp.Encode(0UL)),
            "pair-long" => [0xf8, 34, .. RlpTestHelper.EncodeSequence(number, hash).AsSpan(1)],
            _ => RlpTestHelper.EncodeSequence(number, hash),
        };
        byte[][] blocks = field switch
        {
            "empty" => [],
            "duplicate" => [pair, pair],
            "descending" => [RlpTestHelper.EncodeSequence(Rlp.Encode(2UL), hash), pair],
            _ => [pair],
        };
        if (field == "count")
        {
            blocks = new byte[65][];
            for (int index = 0; index < blocks.Length; index++) blocks[index] = RlpTestHelper.EncodeSequence(Rlp.Encode((ulong)index + 1), hash);
        }
        byte[] records = field == "list-string" ? Rlp.Encode(new byte[35]) : RlpTestHelper.EncodeSequence(blocks);
        if (field == "list-long") records = [0xf8, (byte)pair.Length, .. pair];
        byte[] version = field == "version-long" ? [0x81, 1] : Rlp.Encode(field == "version" ? 2UL : 1UL);
        byte[] chain = field switch
        {
            "chain-wide" => Rlp.Encode(new byte[] { 1, 1, 1, 1, 1, 1, 1, 1, 1 }),
            "chain-zero-prefix" => [0x82, 0, 1],
            _ => Rlp.Encode(901UL),
        };
        byte[] payload = RlpTestHelper.EncodeSequence(version, chain, records);
        byte[] encoded = [field == "type" ? (byte)0x45 : (byte)0x46, .. payload];
        if (field == "trailing") encoded = [.. encoded, 0];
        if (field == "outer-long") encoded = [0x46, 0xf8, (byte)(payload.Length - 1), .. payload.AsSpan(1)];
        Assert.That(() => NativeHistoryEnvelope.Decode(encoded), Throws.InstanceOf<RlpReaderException>(), field);
    }

    private static IEnumerable<TestCaseData> HistoryVectors() => UpstreamVectors.Cases(ProfileVectors, HistoryCases, default(JsonElement));

    private static IEnumerable<TestCaseData> HistoryCases()
    {
        foreach (JsonElement vector in NativeProfileVectors())
            if (vector.TryGetProperty("prefix", out JsonElement prefix) && prefix.GetString() == "0x46")
                yield return new TestCaseData(vector).SetName($"HistoryEnvelope_Upstream_v7_{vector.GetProperty("id").GetString()}");
    }

    [TestCaseSource(nameof(HistoryVectors))]
    public void Decode_UpstreamVector_RetainsExactFieldsAndBytes(JsonElement vector)
    {
        byte[] bytes = Bytes.FromHexString(vector.GetProperty("expectedBytes").GetString()!);
        NativeHistoryEnvelope decoded = NativeHistoryEnvelope.Decode(bytes);
        JsonElement hashes = vector.GetProperty("fields")[2];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(decoded.ChainId, Is.EqualTo(901));
        Assert.That(decoded.Blocks.Length, Is.EqualTo(hashes.GetArrayLength()));
        for (int index = 0; index < hashes.GetArrayLength(); index++)
            Assert.That(decoded.Blocks[index], Is.EqualTo(new NativeHistoryBlock(
                Convert.ToUInt64(hashes[index][0].GetString()![2..], 16), new ValueHash256(hashes[index][1].GetString()!))));
        Assert.That(decoded.Encode(), Is.EqualTo(bytes));
        Assert.That(ValueKeccak.Compute(decoded.Encode()), Is.EqualTo(new ValueHash256(vector.GetProperty("expectedKeccak256").GetString()!)));
    }

    private static readonly string[] ChangedHistoryFields = ["type", "chain", "source", "sender", "target", "value", "nonce", "gas", "data", "fee"];

    [Test]
    public void HistoryTransaction_DecodesAndReencodesTheExactOwnedEnvelope([Values] bool wrapped)
    {
        NativeHistoryEnvelope envelope = HistoryEnvelope();
        EezNativeHistoryTxDecoder decoder = new();
        Transaction? decoded = null;
        byte[] wire = envelope.Encode();
        RlpReader reader = new(wire);
        reader.ReadRaw(1);
        decoder.Decode(ref decoded, wire, ref reader, default);
        NativeHistoryTransaction history = (NativeHistoryTransaction)decoded!;
        byte[] output = new byte[decoder.GetLength(history, wrapped ? RlpBehaviors.None : RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(output);
        decoder.Encode(history, ref writer, wrapped ? RlpBehaviors.None : RlpBehaviors.SkipTypedWrapping);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(history.Data.IsEmpty, Is.True, "wire input contains hashes, not derived execution calldata");
        Assert.That((history.Hash, history.GetEezSourceHash(), history.HasWireFields, reader.BytesRead, output),
            Is.EqualTo((Keccak.Compute(wire), (Hash256?)null, true, wire.Length, wrapped ? Rlp.Encode(wire) : wire)));
        Assert.That(() => decoder.GetLength(history, RlpBehaviors.None, forSigning: true), Throws.TypeOf<RlpReaderException>());
    }

    [Test]
    public void HistoryTransaction_ExecutionViewPreservesOriginalFieldsAndHash()
    {
        NativeHistoryEnvelope envelope = HistoryEnvelope();
        NativeHistoryTransaction wire = new(envelope) { Hash = TestItem.KeccakC };
        NativeHistoryTransaction execution = wire.ForExecution();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((wire.Data.IsEmpty, wire.HasWireFields, execution.Hash, execution.Data.ToArray(), execution.IsExecutionView),
            Is.EqualTo((true, true, wire.Hash, NativeHistoryCall.EncodeBlocks(envelope), true)));
        Assert.That(() => new EezNativeHistoryTxDecoder().GetLength(execution, RlpBehaviors.None), Throws.TypeOf<RlpReaderException>(),
            "derived execution calldata must never replace the captured wire envelope");
    }

    [Test]
    public void HistoryTransaction_ChangedImplicitFieldsCannotBeEncoded([ValueSource(nameof(ChangedHistoryFields))] string field)
    {
        NativeHistoryTransaction transaction = new(HistoryEnvelope());
        switch (field)
        {
            case "type": transaction.Type = EezConstants.NativeSystemTxType; break;
            case "chain": transaction.ChainId = 2; break;
            case "source": transaction.ExtensionData = TestItem.KeccakB; break;
            case "sender": transaction.SenderAddress = TestItem.AddressA; break;
            case "target": transaction.To = TestItem.AddressA; break;
            case "value": transaction.Value = 1; break;
            case "nonce": transaction.Nonce = 1; break;
            case "gas": transaction.GasLimit--; break;
            case "data": transaction.Data = new byte[] { 1 }; break;
            case "fee": transaction.GasPrice = 1; break;
        }
        Assert.That(() => new EezNativeHistoryTxDecoder().GetLength(transaction, RlpBehaviors.None), Throws.TypeOf<RlpReaderException>());
    }

    [Test]
    public void HistoryTransaction_ExplicitBlocks_CalldataMatchesUnchangedUpstreamOracle()
    {
        JsonElement call = SourceVector("history-advance-calldata");
        string[] pair = call.GetProperty("arguments")[0].GetString()![2..^2].Split(',');
        NativeHistoryEnvelope envelope = NativeHistoryEnvelope.CreateBlocks(901,
            [new(ulong.Parse(pair[0], CultureInfo.InvariantCulture), new ValueHash256(pair[1]))]);
        byte[] actual = NativeHistoryCall.EncodeBlocks(envelope);
        Assert.That((actual, ValueKeccak.Compute(actual)),
            Is.EqualTo((Bytes.FromHexString(call.GetProperty("expectedBytes").GetString()!), new ValueHash256(call.GetProperty("expectedKeccak256").GetString()!))));
    }

    private static NativeHistoryEnvelope HistoryEnvelope() =>
        NativeHistoryEnvelope.CreateBlocks(1, [new(99, TestItem.KeccakA.ValueHash256), new(107, TestItem.KeccakB.ValueHash256)]);
}
