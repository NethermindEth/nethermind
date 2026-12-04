// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public partial class RollupXGenesisTests
{
    private static readonly Address ContextRegistry = new("0x1111111111111111111111111111111111111111");
    private static readonly Address ContextManager = new("0x2222222222222222222222222222222222222222");

    private static readonly string[] InvalidContextFields = ["registry", "manager", "rollup", "accepted", "hash", "number", "max", "time"];

    [Test]
    public void NativeContext_InvalidDeploymentOrAnchor_Rejects([ValueSource(nameof(InvalidContextFields))] string field)
    {
        NativeL1Header endpoint = ContextEndpoint();
        NativeEvidenceAnchor anchor = new(100, endpoint.Hash, 132);
        anchor = field switch
        {
            "hash" => anchor with { Hash = OfflineHash(0x99) },
            "number" => anchor with { Number = 99 },
            "max" => anchor with { Number = ulong.MaxValue },
            "time" => anchor with { TargetTimestamp = 120 },
            _ => anchor,
        };
        NativeOfflineProfile.Inputs profile = OfflineInput(0x11);
        ValueHash256 accepted = field == "accepted" ? default : OfflineHash(0x66);
        Assert.That(() => new NativeOfflineContext(in profile, field == "registry" ? Address.Zero : ContextRegistry,
            field == "manager" ? Address.Zero : ContextManager, field == "rollup" ? 0UL : 7UL, in accepted, in anchor, endpoint),
            Throws.TypeOf<EezSettlementException>());
    }

    private static readonly string[] InvalidContextProfileFields =
        ["l1", "l2", "genesis", "config", "history", "collector", "system", "manager", "interval", "sync", "offset"];

    [Test]
    public void NativeContext_InvalidProfileShape_RejectsBeforeEncoding([ValueSource(nameof(InvalidContextProfileFields))] string field)
    {
        NativeOfflineProfile.Inputs profile = OfflineInput(0x11);
        profile = field switch
        {
            "l1" => profile with { L1ChainId = UInt256.Zero },
            "l2" => profile with { L2ChainId = UInt256.Zero },
            "genesis" => profile with { GenesisHash = default },
            "config" => profile with { L1ConfigHash = default },
            "history" => profile with { HistoryCodeHash = default },
            "collector" => profile with { FeeCollector = Address.Zero },
            "system" => profile with { FeeCollector = Address.SystemUser },
            "manager" => profile with { FeeCollector = EezConstants.RollupXEezl2Address },
            "interval" => profile with { BlockInterval = 0 },
            "sync" => profile with { SyncInterval = 1 },
            "offset" => profile with { UpdateOffset = 6 },
            _ => profile,
        };
        NativeL1Header endpoint = ContextEndpoint();
        NativeEvidenceAnchor anchor = new(100, endpoint.Hash, 132);
        ValueHash256 accepted = OfflineHash(0x66);
        Assert.That(() => new NativeOfflineContext(in profile, ContextRegistry, ContextManager, 7, in accepted, in anchor, endpoint),
            Throws.TypeOf<ArgumentException>());
    }

    [Test]
    public void NativeContext_HistoricalReservedSelector_Rejects([Values(0UL, ulong.MaxValue)] ulong number)
    {
        NativeL1Header endpoint = NativeL1Header.Decode(L1HeaderBytes(number, 120, default), LegacyHeaderRules);
        NativeEvidenceAnchor anchor = new(number, endpoint.Hash, null);
        NativeOfflineProfile.Inputs profile = OfflineInput(0x11);
        ValueHash256 accepted = OfflineHash(0x66);
        Assert.That(() => new NativeOfflineContext(in profile, ContextRegistry, ContextManager, 7, in accepted, in anchor, endpoint),
            Throws.TypeOf<EezSettlementException>());
    }

    [Test]
    public void NativeContext_ActualParentGenesisAnchor_Accepts()
    {
        NativeL1Header endpoint = NativeL1Header.Decode(L1HeaderBytes(0, 120, default), LegacyHeaderRules);
        NativeEvidenceAnchor anchor = new(0, endpoint.Hash, 132);
        NativeOfflineProfile.Inputs profile = OfflineInput(0x11);
        ValueHash256 accepted = OfflineHash(0x66);
        NativeOfflineContext context = new(in profile, ContextRegistry, ContextManager, 7, in accepted, in anchor, endpoint);
        Assert.That(context.Selector, Is.EqualTo(ulong.MaxValue));
    }

    [TestCase(100UL, false, TestName = "HistoricalInclusion_SameHeight_Rejects")]
    [TestCase(99UL, false, TestName = "HistoricalInclusion_EarlierHeight_Rejects")]
    [TestCase(101UL, true, TestName = "HistoricalInclusion_AgeOne_Accepts")]
    [TestCase(356UL, true, TestName = "HistoricalInclusion_Age256_Accepts")]
    [TestCase(357UL, false, TestName = "HistoricalInclusion_Age257_Rejects")]
    public void NativeContext_HistoricalInclusion_EnforcesExactAge(ulong number, bool valid)
    {
        NativeOfflineContext context = Context(false);
        NativeL1Header inclusion = NativeL1Header.Decode(L1HeaderBytes(number, 132, default), LegacyHeaderRules);
        if (valid) Assert.DoesNotThrow(() => context.ValidateInclusion(inclusion));
        else Assert.That(() => context.ValidateInclusion(inclusion), Throws.TypeOf<EezSettlementException>());
    }

    [Test]
    public void NativeContext_ActualParentInclusion_RequiresExactChild([Values("valid", "number", "parent", "time")] string field)
    {
        NativeOfflineContext context = Context(true);
        NativeL1Header inclusion = NativeL1Header.Decode(L1HeaderBytes(field == "number" ? 102UL : 101UL,
            field == "time" ? 133UL : 132UL, field == "parent" ? OfflineHash(0x99) : context.Anchor.Hash), LegacyHeaderRules);
        if (field == "valid") Assert.DoesNotThrow(() => context.ValidateInclusion(inclusion));
        else Assert.That(() => context.ValidateInclusion(inclusion), Throws.TypeOf<EezSettlementException>());
    }

    [Test]
    public void NativeContext_ActualParent_CanCreateExactLiveSource()
    {
        NativeOfflineContext context = Context(true);
        NativeLiveSource expected = new(901, context.Anchor.Hash);
        NativeLiveSource actual = context.LiveSource();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.Entry(2), Is.EqualTo(expected.Entry(2)));
            Assert.That(() => Context(false).LiveSource(), Throws.TypeOf<EezSettlementException>());
        }
    }

    [Test]
    public void NativeContext_WideChains_OnlySourceL2MustFitUint64([Values] bool l1)
    {
        NativeOfflineProfile.Inputs profile = l1
            ? OfflineInput(0x11) with { L1ChainId = UInt256.MaxValue }
            : OfflineInput(0x11) with { L2ChainId = UInt256.MaxValue };
        NativeL1Header endpoint = ContextEndpoint();
        NativeEvidenceAnchor anchor = new(100, endpoint.Hash, 132);
        ValueHash256 accepted = OfflineHash(0x66);
        NativeOfflineContext context = new(in profile, ContextRegistry, ContextManager, 7, in accepted, in anchor, endpoint);
        using (Assert.EnterMultipleScope())
        {
            if (l1) Assert.That(context.LiveSource().Entry(2), Is.EqualTo(new NativeLiveSource(901, endpoint.Hash).Entry(2)));
            else Assert.That(() => context.LiveSource(), Throws.TypeOf<EezSettlementException>());
        }
    }

    [Test]
    public void NativeContext_ExactUint64ChainLimit_CanCreateLiveSource([Values] bool l1)
    {
        NativeOfflineProfile.Inputs profile = l1
            ? OfflineInput(0x11) with { L1ChainId = (UInt256)ulong.MaxValue }
            : OfflineInput(0x11) with { L2ChainId = (UInt256)ulong.MaxValue };
        NativeL1Header endpoint = ContextEndpoint();
        NativeEvidenceAnchor anchor = new(100, endpoint.Hash, 132);
        ValueHash256 accepted = OfflineHash(0x66);
        NativeOfflineContext context = new(in profile, ContextRegistry, ContextManager, 7, in accepted, in anchor, endpoint);
        NativeLiveSource actual = context.LiveSource();
        NativeLiveSource expected = new(l1 ? 901UL : ulong.MaxValue, endpoint.Hash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.Entry(2), Is.EqualTo(expected.Entry(2)));
        }
    }

    private static NativeOfflineContext Context(bool actualParent)
    {
        NativeOfflineProfile.Inputs profile = OfflineInput(0x11);
        NativeL1Header endpoint = ContextEndpoint();
        NativeEvidenceAnchor anchor = new(100, endpoint.Hash, actualParent ? 132UL : null);
        ValueHash256 accepted = OfflineHash(0x66);
        return new NativeOfflineContext(in profile, ContextRegistry, ContextManager, 7, in accepted, in anchor, endpoint);
    }

    private static NativeL1Header ContextEndpoint()
    {
        JsonElement fixture = StatelessFixtures.ReadJson("rollupx/native-profile-v3", "offline-context.json");
        byte[] bytes = Bytes.FromHexString(fixture.GetProperty("endpointRlp").GetString()!);
        return NativeL1Header.Decode(bytes, LegacyHeaderRules);
    }
}
