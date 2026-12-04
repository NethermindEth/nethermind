// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Eez.Execution.Settlement.RollupX;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezSystemTxDecoderTests
{
    private static IEnumerable<TestCaseData> HistoryVectors()
    {
        foreach (JsonElement vector in StatelessFixtures.ReadJson("rollupx/native-profile-v7", "vectors.json").GetProperty("vectors").EnumerateArray())
            if (vector.TryGetProperty("prefix", out JsonElement prefix) && prefix.GetString() == "0x46")
                yield return new TestCaseData(vector).SetName($"HistoryEnvelope_Upstream_v7_{vector.GetProperty("id").GetString()}");
    }

    [TestCaseSource(nameof(HistoryVectors))]
    public void Decode_UpstreamVector_RetainsExactFieldsAndBytes(JsonElement vector)
    {
        byte[] bytes = Bytes.FromHexString(vector.GetProperty("expectedBytes").GetString()!);
        NativeHistoryEnvelope decoded = NativeHistoryEnvelope.Decode(bytes);
        JsonElement hashes = vector.GetProperty("fields")[2];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.ChainId, Is.EqualTo(901));
            Assert.That(decoded.Blocks.Length, Is.EqualTo(hashes.GetArrayLength()));
            for (int index = 0; index < hashes.GetArrayLength(); index++)
                Assert.That(decoded.Blocks[index], Is.EqualTo(new NativeHistoryBlock(
                    Convert.ToUInt64(hashes[index][0].GetString()![2..], 16), new ValueHash256(hashes[index][1].GetString()!))));
            Assert.That(decoded.Encode(), Is.EqualTo(bytes));
            Assert.That(ValueKeccak.Compute(decoded.Encode()), Is.EqualTo(new ValueHash256(vector.GetProperty("expectedKeccak256").GetString()!)));
        }
    }
}
