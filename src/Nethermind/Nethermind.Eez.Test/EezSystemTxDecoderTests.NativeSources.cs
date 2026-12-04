// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezSystemTxDecoderTests
{
    private static IEnumerable<TestCaseData> CurrentSourceVectors()
    {
        foreach (JsonElement vector in StatelessFixtures.ReadJson("rollupx/native-profile-v7", "vectors.json").GetProperty("vectors").EnumerateArray())
            if (vector.GetProperty("id").GetString()!.StartsWith("source-", StringComparison.Ordinal))
                yield return new TestCaseData(vector).SetName($"NativeSource_Upstream_{vector.GetProperty("id").GetString()}");
    }

    [TestCaseSource(nameof(CurrentSourceVectors))]
    public void NativeSource_CurrentVector_MatchesExactAbiAndHash(JsonElement vector)
    {
        JsonElement args = vector.GetProperty("arguments");
        NativeLiveSource source = new(NativeNumber(args[1]), new ValueHash256(args[2].GetString()!));
        ulong index = NativeNumber(args[3]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.EncodeEntry(index), Is.EqualTo(Bytes.FromHexString(vector.GetProperty("expectedBytes").GetString()!)));
            Assert.That(source.Entry(index), Is.EqualTo(new ValueHash256(vector.GetProperty("expectedKeccak256").GetString()!)));
        }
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
        JsonElement vectors = StatelessFixtures.ReadJson("rollupx/native-profile-v7", "vectors.json").GetProperty("vectors");
        ValueHash256 original = default, consumed = default;
        foreach (JsonElement vector in vectors.EnumerateArray())
        {
            if (vector.GetProperty("id").GetString() == "source-base") original = new ValueHash256(vector.GetProperty("expectedKeccak256").GetString()!);
            if (vector.GetProperty("id").GetString() == "source-after-prefix-consumed") consumed = new ValueHash256(vector.GetProperty("expectedKeccak256").GetString()!);
        }
        NativeLiveSource source = new(901, RepeatedHash(0x88));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(original, Is.Not.EqualTo(default(ValueHash256)));
            Assert.That(source.Entry(3), Is.EqualTo(original));
            Assert.That(source.Entry(3), Is.EqualTo(consumed));
            Assert.That(source.Entry(0), Is.Not.EqualTo(consumed));
        }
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
    private static JsonElement NativeSourceFixture() => StatelessFixtures.ReadJson("rollupx/native-profile-v7", "vectors.json");
    private static JsonElement SourceVector(string id)
    {
        foreach (JsonElement vector in NativeSourceFixture().GetProperty("vectors").EnumerateArray())
            if (vector.GetProperty("id").GetString() == id) return vector;
        throw new InvalidOperationException($"Missing native source vector {id}.");
    }
}
