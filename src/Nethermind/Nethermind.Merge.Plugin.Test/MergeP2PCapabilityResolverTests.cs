// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Network.Contract.P2P;
using Nethermind.Stats.Model;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

[Parallelizable(ParallelScope.All)]
public class MergeP2PCapabilityResolverTests
{
    [TestCase(false, false, false, false, TestName = "Pre-merge: not advertised")]
    [TestCase(true, false, false, true, TestName = "Transition finished (post-merge restart): advertised")]
    [TestCase(false, true, false, true, TestName = "Live merge: terminal block reached before transition finished: advertised")]
    [TestCase(true, true, false, true, TestName = "Both: advertised")]
    [TestCase(true, false, true, true, TestName = "Blob support without fork spec: eth72 not advertised")]
    public void Resolve_advertises_post_merge_eth_capabilities_once_post_merge(
        bool transitionFinished,
        bool hasReachedTerminalBlock,
        bool blobsEnabled,
        bool expected)
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.TransitionFinished.Returns(transitionFinished);
        poSSwitcher.HasEverReachedTerminalBlock().Returns(hasReachedTerminalBlock);
        TxPoolConfig txPoolConfig = new() { BlobsSupport = blobsEnabled ? BlobsSupportMode.StorageWithReorgs : BlobsSupportMode.Disabled };
        using MergeP2PCapabilityResolver resolver = new(poSSwitcher, txPoolConfig);

        HashSet<Capability> capabilities = [];
        resolver.Resolve(capabilities);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, 69)), Is.EqualTo(expected));
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, 70)), Is.EqualTo(expected));
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, 71)), Is.EqualTo(expected));
            Assert.That(capabilities, Does.Not.Contain(new Capability(Protocol.Eth, 72)));
        }
    }

    [Test]
    public void Raises_Changed_when_terminal_block_reached()
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        using MergeP2PCapabilityResolver resolver = new(poSSwitcher, new TxPoolConfig());

        bool changed = false;
        resolver.Changed += () => changed = true;

        poSSwitcher.TerminalBlockReached += Raise.Event();

        Assert.That(changed, Is.True);
    }

    [Test]
    public void Resolve_advertises_eth72_only_after_eip7594([Values] bool eip7594Enabled)
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.TransitionFinished.Returns(true);
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        IReleaseSpec releaseSpec = Substitute.For<IReleaseSpec>();
        releaseSpec.IsEip7594Enabled.Returns(eip7594Enabled);
        specProvider.GetCurrentHeadSpec().Returns(releaseSpec);
        using MergeP2PCapabilityResolver resolver = new(
            poSSwitcher,
            new TxPoolConfig { BlobsSupport = BlobsSupportMode.StorageWithReorgs },
            specProvider);

        HashSet<Capability> capabilities = [];
        resolver.Resolve(capabilities);

        Assert.That(capabilities.Contains(new Capability(Protocol.Eth, 72)), Is.EqualTo(eip7594Enabled));
    }

    [TestCase(BlobsSupportMode.Disabled, false, true, true, TestName = "No blob support, EIP-8141 scheduled, no PeerDAS: eth72 and eth74")]
    [TestCase(BlobsSupportMode.Disabled, false, false, false, TestName = "No blob support, no EIP-8141: neither")]
    [TestCase(BlobsSupportMode.StorageWithReorgs, false, true, false, TestName = "Blob support without PeerDAS: neither")]
    [TestCase(BlobsSupportMode.StorageWithReorgs, true, true, true, TestName = "Blob support with PeerDAS, EIP-8141 scheduled: eth72 and eth74")]
    public void Resolve_advertises_eth74_once_eip8141_is_scheduled(BlobsSupportMode blobs, bool eip7594Enabled, bool eip8141Scheduled, bool advertised)
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.TransitionFinished.Returns(true);
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        IReleaseSpec head = Substitute.For<IReleaseSpec>();
        head.IsEip7594Enabled.Returns(eip7594Enabled);
        head.IsDependencyProofEnabled.Returns(false);
        IReleaseSpec final = Substitute.For<IReleaseSpec>();
        final.IsDependencyProofEnabled.Returns(eip8141Scheduled);
        specProvider.GetCurrentHeadSpec().Returns(head);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(final);
        using MergeP2PCapabilityResolver resolver = new(poSSwitcher, new TxPoolConfig { BlobsSupport = blobs }, specProvider);

        HashSet<Capability> capabilities = [];
        resolver.Resolve(capabilities);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, 72)), Is.EqualTo(advertised));
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, 74)), Is.EqualTo(advertised));
        }
    }

    [TestCase(DependencyProofAggregation.Mempool, true, true, TestName = "Mempool aggregation, EIP-8288 scheduled: eth75")]
    [TestCase(DependencyProofAggregation.Mempool, false, false, TestName = "Mempool aggregation, no EIP-8288: no eth75")]
    [TestCase(DependencyProofAggregation.BuilderOnly, true, false, TestName = "Builder-only aggregation: no eth75")]
    [TestCase(DependencyProofAggregation.None, true, false, TestName = "No aggregation: no eth75")]
    public void Resolve_advertises_eth75_when_aggregating_the_mempool_once_eip8288_is_scheduled(DependencyProofAggregation mode, bool eip8288Scheduled, bool advertised)
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.TransitionFinished.Returns(true);
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(Substitute.For<IReleaseSpec>());
        IReleaseSpec final = Substitute.For<IReleaseSpec>();
        final.IsEip8141Enabled.Returns(true);
        final.IsEip8288Enabled.Returns(eip8288Scheduled);
        final.IsDependencyProofEnabled.Returns(eip8288Scheduled);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(final);
        using MergeP2PCapabilityResolver resolver = new(poSSwitcher, new TxPoolConfig { BlobsSupport = BlobsSupportMode.Disabled }, specProvider,
            chainHeadInfoProvider: null, new BlocksConfig { DependencyProofAggregation = mode });

        HashSet<Capability> capabilities = [];
        resolver.Resolve(capabilities);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, 74)), Is.EqualTo(eip8288Scheduled));
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, 75)), Is.EqualTo(advertised));
        }
    }

    [Test]
    public void Raises_Changed_when_eip7594_activation_changes()
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.TransitionFinished.Returns(true);
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        IChainHeadInfoProvider chainHeadInfoProvider = Substitute.For<IChainHeadInfoProvider>();
        IReleaseSpec releaseSpec = Substitute.For<IReleaseSpec>();
        bool eip7594Enabled = false;
        releaseSpec.IsEip7594Enabled.Returns(_ => eip7594Enabled);
        specProvider.GetCurrentHeadSpec().Returns(releaseSpec);
        chainHeadInfoProvider.SpecProvider.Returns(specProvider);
        using MergeP2PCapabilityResolver resolver = new(
            poSSwitcher,
            new TxPoolConfig { BlobsSupport = BlobsSupportMode.StorageWithReorgs },
            specProvider,
            chainHeadInfoProvider);
        int changes = 0;
        resolver.Changed += () => changes++;

        chainHeadInfoProvider.HeadChanged += Raise.EventWith(new BlockReplacementEventArgs(Build.A.Block.TestObject));
        eip7594Enabled = true;
        chainHeadInfoProvider.HeadChanged += Raise.EventWith(new BlockReplacementEventArgs(Build.A.Block.TestObject));
        chainHeadInfoProvider.HeadChanged += Raise.EventWith(new BlockReplacementEventArgs(Build.A.Block.TestObject));

        HashSet<Capability> capabilities = [];
        resolver.Resolve(capabilities);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(capabilities, Does.Contain(new Capability(Protocol.Eth, 72)));
        }
    }
}
