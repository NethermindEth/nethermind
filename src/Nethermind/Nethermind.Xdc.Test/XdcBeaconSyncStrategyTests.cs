// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Xdc.Spec;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

public class XdcBeaconSyncStrategyTests
{
    private const ulong EpochLength = 45;
    // The first reward after the pivot reads bodies back to one block above the second epoch switch below the pivot: 46.
    private const ulong Pivot = 100;
    private const ulong LowestRequiredBody = 46;

    [Test]
    public void ShouldBeInBeaconModeControl_PivotStateSynced_HoldsFullSyncUntilRewardBodiesAreStored()
    {
        Chain chain = new();
        XdcBeaconSyncStrategy strategy = chain.CreateStrategy();

        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.True, "no bodies below the pivot");

        chain.StoreBodies(LowestRequiredBody + 1, Pivot);
        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.True, $"body {LowestRequiredBody} missing");

        chain.StoreBodies(LowestRequiredBody, LowestRequiredBody);
        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.False, "every needed body stored");

        chain.BodiesStored.Clear();
        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.False, "the release is not revoked");
    }

    [TestCase(false, null, TestName = "Pivot state not synced yet")]
    [TestCase(true, Pivot + 1, TestName = "Head already past the pivot")]
    public void ShouldBeInBeaconModeControl_NoGateNeeded_DoesNotHoldFullSync(bool pivotStateSynced, ulong? headNumber)
    {
        Chain chain = new() { PivotStateSynced = pivotStateSynced };
        if (headNumber is not null)
            chain.BlockTree.Head.Returns(new Block(chain.Headers[(int)headNumber.Value]));

        Assert.That(chain.CreateStrategy().ShouldBeInBeaconModeControl(), Is.False);
    }

    private class Chain
    {
        public XdcBlockHeader[] Headers { get; } = new XdcBlockHeader[Pivot + 2];
        public HashSet<ulong> BodiesStored { get; } = [];
        public IBlockTree BlockTree { get; } = Substitute.For<IBlockTree>();
        public bool PivotStateSynced { get; init; } = true;

        public Chain()
        {
            for (ulong i = 0; i < (ulong)Headers.Length; i++)
                Headers[i] = Build.A.XdcBlockHeader().WithNumber(i).TestObject;

            BlockTree.FindHeader(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => Headers[(int)ci.ArgAt<ulong>(0)]);
            BlockTree.FindHeader(Arg.Any<ulong>()).Returns(ci => Headers[(int)ci.ArgAt<ulong>(0)]);
            BlockTree.FindHeader(Arg.Any<Hash256>(), Arg.Any<ulong?>()).Returns(ci => Headers[(int)ci.ArgAt<ulong?>(1)!.Value]);
            BlockTree.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci => BodiesStored.Contains(ci.ArgAt<ulong>(0)));
        }

        public void StoreBodies(ulong from, ulong to)
        {
            for (ulong i = from; i <= to; i++) BodiesStored.Add(i);
        }

        public XdcBeaconSyncStrategy CreateStrategy()
        {
            ISyncConfig syncConfig = new SyncConfig { FastSync = true, PivotNumber = Pivot };

            IStateReader stateReader = Substitute.For<IStateReader>();
            stateReader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(PivotStateSynced);

            IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
            epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>())
                .Returns(ci => ci.ArgAt<XdcBlockHeader>(0).Number % EpochLength == 0);

            IXdcReleaseSpec spec = Substitute.For<IXdcReleaseSpec>();
            spec.EpochLength.Returns(EpochLength);
            spec.SwitchBlock.Returns(0UL);
            ISpecProvider specProvider = Substitute.For<ISpecProvider>();
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

            return new XdcBeaconSyncStrategy(syncConfig, BlockTree, stateReader, epochSwitchManager, specProvider, LimboLogs.Instance);
        }
    }
}
