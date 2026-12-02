// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Network.Contract.P2P;
using Nethermind.Stats.Model;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

[Parallelizable(ParallelScope.All)]
public class DependencyProofP2PCapabilityResolverTests
{
    [TestCase(BlobsSupportMode.Disabled, false, true, true, true, TestName = "No blob support, EIP-8141 scheduled, no PeerDAS: eth72 and eth74")]
    [TestCase(BlobsSupportMode.Disabled, false, false, false, false, TestName = "No blob support, no EIP-8141: neither")]
    [TestCase(BlobsSupportMode.StorageWithReorgs, false, true, false, false, TestName = "Blob support without PeerDAS: neither")]
    [TestCase(BlobsSupportMode.StorageWithReorgs, true, true, true, true, TestName = "Blob support with PeerDAS, EIP-8141 scheduled: eth72 and eth74")]
    [TestCase(BlobsSupportMode.StorageWithReorgs, true, false, true, false, TestName = "Blob support with PeerDAS, no EIP-8141: eth72 only")]
    public void Resolve_advertises_eth74_after_the_merge_capabilities_once_eip8141_is_scheduled(
        BlobsSupportMode blobs, bool eip7594Enabled, bool eip8141Scheduled, bool eth72, bool eth74)
    {
        HashSet<Capability> capabilities = Resolve(transitionFinished: true, blobs, eip7594Enabled, eip8141Scheduled);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, EthVersions.Eth72)), Is.EqualTo(eth72));
            Assert.That(capabilities.Contains(new Capability(Protocol.Eth, EthVersions.Eth74)), Is.EqualTo(eth74));
        }
    }

    [Test]
    public void Resolve_advertises_nothing_before_the_merge() =>
        Assert.That(Resolve(transitionFinished: false, BlobsSupportMode.Disabled, eip7594Enabled: false, eip8141Scheduled: true), Is.Empty);

    private static HashSet<Capability> Resolve(bool transitionFinished, BlobsSupportMode blobs, bool eip7594Enabled, bool eip8141Scheduled)
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.TransitionFinished.Returns(transitionFinished);
        TxPoolConfig txPoolConfig = new() { BlobsSupport = blobs };
        IReleaseSpec head = Substitute.For<IReleaseSpec>();
        head.IsEip7594Enabled.Returns(eip7594Enabled);
        IReleaseSpec final = Substitute.For<IReleaseSpec>();
        final.IsDependencyProofEnabled.Returns(eip8141Scheduled);
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(head);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(final);
        using MergeP2PCapabilityResolver merge = new(poSSwitcher, txPoolConfig, specProvider);

        HashSet<Capability> capabilities = [];
        merge.Resolve(capabilities);
        new DependencyProofP2PCapabilityResolver(txPoolConfig, specProvider).Resolve(capabilities);
        return capabilities;
    }
}
