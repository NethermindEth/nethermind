// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public partial class RollupXGenesisTests
{
    [Test]
    public void NativeProfile_FullWidthChainIds_RetainsAll256Bits()
    {
        NativeOfflineProfile.Inputs input = OfflineInput(0x11) with { L1ChainId = UInt256.MaxValue, L2ChainId = UInt256.MaxValue };
        byte[] encoded = NativeNetworkProfile.Encode(in input);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(encoded.AsSpan(6 * 32, 32).IndexOfAnyExcept((byte)0xff), Is.EqualTo(-1));
            Assert.That(encoded.AsSpan(7 * 32, 32).IndexOfAnyExcept((byte)0xff), Is.EqualTo(-1));
        }
    }

    private static readonly string[] InvalidOfflineIdentityFields =
        ["l1", "l2", "genesis", "config", "history", "expected-l1", "zero-collector", "system-collector", "manager-collector"];

    [Test]
    public void NativeProfile_InvalidLocalIdentity_Rejects([ValueSource(nameof(InvalidOfflineIdentityFields))] string field)
    {
        NativeOfflineProfile.Inputs input = OfflineInput(0x11);
        input = field switch
        {
            "l1" => input with { L1ChainId = UInt256.Zero },
            "l2" => input with { L2ChainId = UInt256.Zero },
            "genesis" => input with { GenesisHash = default },
            "config" => input with { L1ConfigHash = default },
            "history" => input with { HistoryCodeHash = OfflineHash(0x44) },
            "zero-collector" => input with { FeeCollector = Address.Zero },
            "system-collector" => input with { FeeCollector = Address.SystemUser },
            "manager-collector" => input with { FeeCollector = EezConstants.RollupXEezl2Address },
            _ => input,
        };
        UInt256 expectedL1 = field == "expected-l1" ? 2U : 1U;
        Assert.That(() => NativeOfflineProfile.Validate(in input, in expectedL1), Throws.TypeOf<ArgumentException>());
    }

    private static IEnumerable<TestCaseData> HistoryCutoffCases() =>
    [
        new(120UL, 108UL), new(122UL, 108UL), new(124UL, 108UL), new(126UL, 120UL),
        new(130UL, 120UL), new(132UL, 120UL), new(136UL, 120UL), new(138UL, 132UL), new(150UL, 144UL),
    ];

    [TestCaseSource(nameof(HistoryCutoffCases))]
    public void NativeHistorySchedule_SourceCutoff_RetainsDelayAcrossSync(ulong timestamp, ulong expected)
    {
        NativeHistorySchedule schedule = new(120, 2, 6, 2);
        Assert.That(schedule.SourceCutoff(timestamp), Is.EqualTo(expected));
    }

    [Test]
    public void NativeHistorySchedule_OffsetExtremes_Accept([Values(0U, 5U)] uint offset)
    {
        NativeHistorySchedule schedule = new(120, 2, 6, offset);
        ulong delay = offset == 0 ? 2UL : 12UL;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(schedule.Interval, Is.EqualTo(12UL));
            Assert.That(schedule.Delay, Is.EqualTo(delay));
            Assert.That(schedule.SourceCutoff(120 + delay - 2), Is.EqualTo(108UL));
            Assert.That(schedule.SourceCutoff(120 + delay), Is.EqualTo(120UL));
        }
    }

    private static IEnumerable<TestCaseData> InvalidHistorySchedules() =>
    [
        new(0UL, 2UL, 6U, 2U), new(120UL, 0UL, 6U, 2U), new(120UL, 2UL, 1U, 0U),
        new(120UL, 2UL, 6U, 6U), new(ulong.MaxValue, 2UL, 6U, 2U),
        new(120UL, ulong.MaxValue, 6U, 2U), new(120UL, 1UL << 63, 2U, 0U),
    ];

    [TestCaseSource(nameof(InvalidHistorySchedules))]
    public void NativeHistorySchedule_InvalidBoundary_Rejects(ulong first, ulong interval, uint positions, uint offset) =>
        Assert.That(() => new NativeHistorySchedule(first, interval, positions, offset), Throws.TypeOf<ArgumentException>());

    [TestCaseSource(nameof(InvalidHistorySchedules))]
    public void NativeProfile_InvalidSchedule_Rejects(ulong first, ulong interval, uint positions, uint offset)
    {
        NativeOfflineProfile.Inputs input = OfflineInput(0x11) with
        {
            GenesisTimestamp = first,
            BlockInterval = interval,
            SyncInterval = positions,
            UpdateOffset = offset,
        };
        Assert.That(() => NativeOfflineProfile.Validate(in input, input.L1ChainId), Throws.TypeOf<ArgumentException>());
    }

    [TestCase(12UL, 6U, 0UL)]
    [TestCase(120UL, 2U, 116UL)]
    [TestCase(ulong.MaxValue - 6, 6U, ulong.MaxValue - 18)]
    public void NativeHistorySchedule_ExactValidBoundaries_Accept(ulong first, uint positions, ulong bootstrap)
    {
        NativeHistorySchedule schedule = new(first, 2, positions, positions == 2 ? 0U : 2U);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(schedule.SourceCutoff(first), Is.EqualTo(bootstrap));
            Assert.That(schedule.SourceCutoff(first + schedule.Delay), Is.EqualTo(first));
        }
    }

    [Test]
    public void NativeHistorySchedule_InvalidTimestamp_Rejects([Values(119UL, 123UL, ulong.MaxValue)] ulong timestamp) =>
        Assert.That(() => new NativeHistorySchedule(120, 2, 6, 2).SourceCutoff(timestamp), Throws.TypeOf<ArgumentException>());

    private static NativeOfflineProfile.Inputs OfflineInput(byte collector)
    {
        byte[] address = new byte[20];
        address.AsSpan().Fill(collector);
        return new NativeOfflineProfile.Inputs(1, 901, OfflineHash(0x33), 120, 2, 6, 2, OfflineHash(0x55), NativeProxyHistory.RuntimeHash, new Address(address));
    }

    private static ValueHash256 OfflineHash(byte value)
    {
        Span<byte> bytes = stackalloc byte[32];
        bytes.Fill(value);
        return new ValueHash256(bytes);
    }

    private static JsonElement OfflineVector(string id)
    {
        JsonElement fixture = StatelessFixtures.ReadJson("rollupx/native-profile-v7", "vectors.json");
        foreach (JsonElement vector in fixture.GetProperty("vectors").EnumerateArray())
            if (vector.GetProperty("id").GetString() == id) return vector;
        throw new InvalidOperationException($"Missing native profile vector {id}.");
    }
}
