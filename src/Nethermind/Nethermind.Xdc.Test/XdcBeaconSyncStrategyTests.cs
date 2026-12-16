// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Xdc.Spec;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

public class XdcBeaconSyncStrategyTests
{
    private const ulong EpochLength = 45;

    // The first reward after the pivot reads bodies back to one block above the second counted epoch switch at or
    // below the pivot. Switches are at multiples of 45; the one at SwitchBlock + 1 is not counted.
    [TestCase(100UL, 0UL, 46UL, TestName = "Pivot inside an epoch")]
    [TestCase(90UL, 0UL, 46UL, TestName = "Pivot is an epoch switch")]
    [TestCase(100UL, 44UL, 1UL, TestName = "Switch at SwitchBlock + 1 is not counted")]
    public void ShouldBeInBeaconModeControl_PivotStateSynced_HoldsFullSyncUntilRewardBodiesAreStored(ulong pivot, ulong switchBlock, ulong lowestRequiredBody)
    {
        Chain chain = new(pivot) { SwitchBlock = switchBlock };
        XdcBeaconSyncStrategy strategy = chain.CreateStrategy();

        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.True, "no bodies below the pivot");

        chain.StoreBodies(lowestRequiredBody + 1, pivot);
        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.True, $"body {lowestRequiredBody} missing");

        chain.StoreBodies(lowestRequiredBody, lowestRequiredBody);
        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.False, "every needed body stored");

        chain.BodiesStored.Clear();
        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.False, "the release is not revoked");
    }

    [Test]
    public void ShouldBeInBeaconModeControl_ParentHeaderMissing_HoldsFullSyncUntilItIsFound()
    {
        Chain chain = new();
        chain.StoreBodies(46, 100);
        chain.MissingHeaders.Add(70);
        XdcBeaconSyncStrategy strategy = chain.CreateStrategy();

        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.True);

        chain.MissingHeaders.Clear();
        Assert.That(strategy.ShouldBeInBeaconModeControl(), Is.False);
    }

    [Test]
    public void ShouldBeInBeaconModeControl_HeadJustPastPivot_StillHoldsFullSync()
    {
        Chain chain = new();
        chain.SetHead(Chain.DefaultPivot + 1);

        Assert.That(chain.CreateStrategy().ShouldBeInBeaconModeControl(), Is.True);
    }

    [Test]
    public void ShouldBeInBeaconModeControl_HeadersNotDownloaded_DoesNotHoldFullSync([Values] bool parentHeaderMissing)
    {
        Chain chain = new() { DownloadHeaders = false };
        if (parentHeaderMissing)
        {
            chain.StoreBodies(46, Chain.DefaultPivot);
            chain.MissingHeaders.Add(70);
        }

        Assert.That(chain.CreateStrategy().ShouldBeInBeaconModeControl(), Is.False);
    }

    [TestCase(false, null, true, 0UL, null, TestName = "Pivot state not synced yet")]
    [TestCase(true, Chain.DefaultPivot + 2 * EpochLength, true, 0UL, null, TestName = "Head two epochs past the pivot")]
    [TestCase(true, null, false, 0UL, null, TestName = "Bodies not downloaded in fast sync")]
    [TestCase(true, null, true, 60UL, null, TestName = "Needed bodies below the ancient bodies barrier")]
    [TestCase(true, null, true, 0UL, 60UL, TestName = "Needed bodies below the history pruning cutoff")]
    public void ShouldBeInBeaconModeControl_NoGateNeeded_DoesNotHoldFullSync(bool pivotStateSynced, ulong? headNumber, bool downloadBodies, ulong ancientBodiesBarrier, ulong? historyCutoff)
    {
        Chain chain = new() { PivotStateSynced = pivotStateSynced, DownloadBodies = downloadBodies, AncientBodiesBarrier = ancientBodiesBarrier, HistoryCutoff = historyCutoff };
        ulong lowestDownloadedBody = ulong.Max(ancientBodiesBarrier, historyCutoff ?? 0);
        if (lowestDownloadedBody > 0)
            chain.StoreBodies(lowestDownloadedBody, Chain.DefaultPivot);
        if (headNumber is not null)
            chain.SetHead(headNumber.Value);

        Assert.That(chain.CreateStrategy().ShouldBeInBeaconModeControl(), Is.False);
    }

    private class Chain(ulong pivot = Chain.DefaultPivot)
    {
        public const ulong DefaultPivot = 100;

        public XdcBlockHeader[] Headers { get; } = CreateHeaders(DefaultPivot + 2 * EpochLength + 1);
        public HashSet<ulong> BodiesStored { get; } = [];
        public HashSet<ulong> MissingHeaders { get; } = [];
        public IBlockTree BlockTree { get; } = Substitute.For<IBlockTree>();
        public bool PivotStateSynced { get; init; } = true;
        public bool DownloadHeaders { get; init; } = true;
        public bool DownloadBodies { get; init; } = true;
        public ulong AncientBodiesBarrier { get; init; }
        public ulong? HistoryCutoff { get; init; }
        public ulong SwitchBlock { get; init; }

        private static XdcBlockHeader[] CreateHeaders(ulong count)
        {
            XdcBlockHeader[] headers = new XdcBlockHeader[count];
            for (ulong i = 0; i < count; i++)
                headers[i] = Build.A.XdcBlockHeader().WithNumber(i).TestObject;
            return headers;
        }

        public void StoreBodies(ulong from, ulong to)
        {
            for (ulong i = from; i <= to; i++) BodiesStored.Add(i);
        }

        public void SetHead(ulong number) => BlockTree.Head.Returns(new Block(Headers[(int)number]));

        public XdcBeaconSyncStrategy CreateStrategy()
        {
            BlockTree.FindHeader(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => Headers[(int)ci.ArgAt<ulong>(0)]);
            BlockTree.FindHeader(Arg.Any<ulong>()).Returns(ci => Headers[(int)ci.ArgAt<ulong>(0)]);
            BlockTree.FindHeader(Arg.Any<Hash256>(), Arg.Any<ulong?>()).Returns(ci =>
                ci.ArgAt<ulong?>(1)!.Value is var number && !MissingHeaders.Contains(number) ? Headers[(int)number] : null);
            BlockTree.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci => BodiesStored.Contains(ci.ArgAt<ulong>(0)));

            ISyncConfig syncConfig = new SyncConfig
            {
                FastSync = true,
                PivotNumber = pivot,
                DownloadHeadersInFastSync = DownloadHeaders,
                DownloadBodiesInFastSync = DownloadBodies,
                AncientBodiesBarrier = AncientBodiesBarrier
            };

            IStateReader stateReader = Substitute.For<IStateReader>();
            stateReader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(PivotStateSynced);

            IEpochSwitchManager epochSwitchManager = Substitute.For<IEpochSwitchManager>();
            epochSwitchManager.IsEpochSwitchAtBlock(Arg.Any<XdcBlockHeader>())
                .Returns(ci => ci.ArgAt<XdcBlockHeader>(0).Number % EpochLength == 0);

            IXdcReleaseSpec spec = Substitute.For<IXdcReleaseSpec>();
            spec.EpochLength.Returns(EpochLength);
            spec.SwitchBlock.Returns(SwitchBlock);
            ISpecProvider specProvider = Substitute.For<ISpecProvider>();
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

            IHistoryPruner historyPruner = Substitute.For<IHistoryPruner>();
            historyPruner.CutoffBlockNumber.Returns(HistoryCutoff);

            return new XdcBeaconSyncStrategy(syncConfig, BlockTree, stateReader, epochSwitchManager, specProvider, historyPruner, LimboLogs.Instance);
        }
    }
}
