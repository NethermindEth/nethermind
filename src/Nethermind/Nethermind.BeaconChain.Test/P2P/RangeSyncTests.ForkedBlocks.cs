// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.Sync;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using static Nethermind.BeaconChain.Test.Types.SignedBeaconBlockBuilders;

namespace Nethermind.BeaconChain.Test.P2P;

public partial class RangeSyncTests
{
    [Test]
    public async Task Batch_crossing_the_fork_fetches_fulu_columns_only_for_its_fulu_blocks(CancellationToken token)
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>());
        await using BeaconDiscovery discovery = BeaconTestServices.CreateBeaconDiscovery(new BeaconChainConfig { Discv5Port = 0 }, chain.Spec, store, new FixedIPResolver(IPAddress.Loopback), Timestamper.Default, LimboLogs.Instance);
        discovery.CreateDiscv5Services(IPAddress.Loopback);

        ulong fuluSlot = chain.Block.Message!.Slot;
        ForkedSignedBeaconBlock gloasChild = new ForkedSignedBeaconBlock.OfGloas(CreateMinimalGloasBlock(fuluSlot + 1, chain.BlockRoot));
        List<(ulong StartSlot, ulong Count)> columnWindows = [];
        StubPeer peer = new(
            "peer",
            headSlot: gloasChild.Slot,
            (startSlot, count) => [new ForkedSignedBeaconBlock.OfFulu(chain.Block), gloasChild],
            (startSlot, count, columns) =>
            {
                columnWindows.Add((startSlot, count));
                return [.. columns.Select(c => chain.Columns[(int)c])];
            });
        DataColumnSidecarPool sidecarPool = BeaconTestServices.CreateDataColumnSidecarPool();
        RangeSync sync = new(new StubPool(peer), LimboLogs.Instance, sidecarPool, chain.Spec, chain.ClockAtEpoch(0), new DiscoveryNodeCustodySource(discovery));

        List<ForkedSignedBeaconBlock> yielded = await CollectAsync(sync.Run(chain.AnchorRoot, chain.AnchorBlock.Message!.Slot, () => gloasChild.Slot, token));

        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(yielded.Select(static b => b.GetType()), Is.EqualTo(new[] { typeof(ForkedSignedBeaconBlock.OfFulu), typeof(ForkedSignedBeaconBlock.OfGloas) }), "both blocks are yielded, linked across the fork");
        Assert.That(columnWindows, Is.EqualTo(new[] { (fuluSlot, 1UL) }), "the Fulu column window covers only the Fulu block");
        Assert.That(peer.Failures, Is.Zero, "the Gloas block costs the peer nothing");
    }
}
