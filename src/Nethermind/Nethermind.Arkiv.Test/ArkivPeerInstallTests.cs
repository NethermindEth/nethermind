// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.State;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// A node that joined by state sync next to one that executed every block from genesis, at the same block: what the
/// installed node's account trie holds (<see cref="ArkivStateSyncRunner"/> builds it from the genesis trie and the
/// accounts the store copy holds), and how both then execute the next block.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ArkivPeerInstallTests
{
    private static readonly PrivateKey Sender = ArkivHost.Keys[0];
    private static readonly Address Recipient = ArkivHost.Keys[8].Address;
    private static readonly Address[] SystemContracts =
    [
        Eip2935Constants.BlockHashHistoryAddress,
        Eip4788Constants.BeaconRootsAddress,
        Eip7002Constants.WithdrawalRequestPredeployAddress,
        Eip7251Constants.ConsolidationRequestPredeployAddress,
    ];

    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_installed_node_has_the_replayed_accounts_and_genesis_code_but_not_the_system_storage_written_before_it()
    {
        await using ArkivHost replayed = await ArkivHost.Start();
        Block[] blocks = new Block[3];
        for (int i = 0; i < blocks.Length; i++) blocks[i] = await replayed.ProduceAndImport(Transfer((ulong)i));

        // The copy is the committed store: with Arkiv.HoldHeadBlock, the head's parent.
        replayed.Container.Resolve<IArkivConfig>().ServeState = true;
        ArkivStoreCopy copy = WaitForCopy(replayed.Chain);
        Block at = blocks.Single(b => b.Hash == copy.Hash);
        Block child = blocks.Single(b => b.ParentHash == copy.Hash);
        BlockHeader genesis = replayed.BlockTree.Genesis!;

        await using ArkivHost installed = await ArkivHost.Start();
        // The joiner has the headers up to the copy's block, as beacon header sync inserts them (on the beacon main chain,
        // the chain it follows before it has processed a block there), and no state past genesis.
        foreach (Block block in blocks.Where(b => b.Number <= at.Number)) installed.BlockTree.Insert(block.Header.Clone(), BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
        string trustedNodesPath = Path.Combine(Path.GetTempPath(), $"arkiv-install-trusted-{Guid.NewGuid():N}.json");
        TrustedNodesManager trustedNodes = new(trustedNodesPath, LimboLogs.Instance);
        await trustedNodes.AddAsync(new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303), updateFile: false);
        PeerInfo peer = new(SyncPeer(TestItem.PublicKeyA, Serving(replayed.Chain, copy)));
        ISyncPeerPool peers = Substitute.For<ISyncPeerPool>();
        peers.InitializedPeers.Returns([peer]);
        INodeStorage nodes = installed.Container.Resolve<INodeStorage>();
        ArkivStateSyncRunner runner = new(
            installed.Chain,
            new ArkivConfig { Enabled = true, AllowUnverifiedStateSync = true },
            new StaticSelector(SyncMode.StateNodes),
            Substitute.For<ISyncProgressResolver>(),
            peers,
            trustedNodes,
            installed.BlockTree,
            nodes,
            Substitute.For<ITreeSyncStore>(),
            new RealFileSystem(),
            LimboLogs.Instance,
            ArkivStateSyncTests.Recorded(),
            ArkivStateSyncTests.StateIn(nodes));
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await runner.Run(timeout.Token);
        Assert.That(installed.Chain.Head, Is.EqualTo((at.Number, at.Hash)), "installed at the copy's block");

        IStateReader replayedState = replayed.Container.Resolve<IStateReader>();
        IStateReader installedState = installed.Container.Resolve<IStateReader>();
        using (Assert.EnterMultipleScope())
        {
            // Every account the blocks touched, and the dev genesis' funded ones: balance and nonce as replayed.
            foreach (Address address in ArkivHost.Keys.Select(static k => k.Address).Append(ArkivHost.FeeRecipient).Append(ArkivPurge.Sender))
            {
                Assert.That(installed.TrieAccount(at.Header, address), Is.EqualTo(replayed.TrieAccount(at.Header, address)), $"account {address}");
            }
            Assert.That(installed.TrieAccount(at.Header, Sender.Address).Nonce, Is.EqualTo(at.Number), "the sender's transfers are counted");

            foreach (Address contract in SystemContracts)
            {
                Assert.That(CodeHash(installedState, at.Header, contract), Is.EqualTo(CodeHash(replayedState, genesis, contract)).And.Not.EqualTo(ValueKeccak.OfAnEmptyString),
                    $"{contract} keeps its genesis code");
            }

            // What the blocks before the install wrote to system contracts' storage is not there: the EIP-2935 slot of
            // the block before and the EIP-4788 slot of the block's timestamp hold their genesis value.
            UInt256 historySlot = (at.Number - 1) % Eip2935Constants.RingBufferSize;
            UInt256 timestampSlot = at.Timestamp % Eip4788Constants.RingBufferSize;
            Assert.That(Storage(replayedState, at.Header, Eip2935Constants.BlockHashHistoryAddress, historySlot), Is.EqualTo(new UInt256(at.ParentHash!.Bytes, isBigEndian: true)));
            Assert.That(Storage(installedState, at.Header, Eip2935Constants.BlockHashHistoryAddress, historySlot), Is.EqualTo(Storage(replayedState, genesis, Eip2935Constants.BlockHashHistoryAddress, historySlot)).And.EqualTo(UInt256.Zero));
            Assert.That(Storage(replayedState, at.Header, Eip4788Constants.BeaconRootsAddress, timestampSlot), Is.EqualTo((UInt256)at.Timestamp));
            Assert.That(Storage(installedState, at.Header, Eip4788Constants.BeaconRootsAddress, timestampSlot), Is.EqualTo(UInt256.Zero));

            // So the local account tries differ under the same GolemDB root.
            Assert.That(installed.Chain.TrieRootOf(at.Hash!), Is.Not.EqualTo(replayed.Chain.TrieRootOf(at.Hash!)));
        }

        // The next block, as the replayed node imported it: natively (no commit), then through the node's block processing.
        ArkivBlockResult native = installed.Chain.Execute(Copy(child), commit: false);
        Block[] processed = installed.Container.Resolve<IMainProcessingContext>().BranchProcessor
            .Process(at.Header, [Copy(child)], ProcessingOptions.None, NullBlockTracer.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(processed, Has.Length.EqualTo(1));
            Assert.That(processed[0].Hash, Is.EqualTo(child.Hash), "the same block");
            Assert.That(processed[0].Header.RequestsHash, Is.EqualTo(child.Header.RequestsHash));
            Assert.That(processed[0].ExecutionRequests, Is.EqualTo(child.ExecutionRequests));
            Assert.That(native.RequestsEmpty, Is.EqualTo(processed[0].ExecutionRequests is not { Length: > 0 }), "the native flag agrees with the managed requests");
            Assert.That(native.RequestsEmpty, Is.True);
            // The block writes its own EIP-2935 slot on both nodes; the one before the install stays missing.
            UInt256 childSlot = (child.Number - 1) % Eip2935Constants.RingBufferSize;
            Assert.That(Storage(installedState, child.Header, Eip2935Constants.BlockHashHistoryAddress, childSlot),
                Is.EqualTo(Storage(replayedState, child.Header, Eip2935Constants.BlockHashHistoryAddress, childSlot)).And.EqualTo(new UInt256(at.Hash!.Bytes, isBigEndian: true)));
            Assert.That(Storage(installedState, child.Header, Eip2935Constants.BlockHashHistoryAddress, (at.Number - 1) % Eip2935Constants.RingBufferSize), Is.EqualTo(UInt256.Zero));
        }
        File.Delete(trustedNodesPath);
    }

    private static Transaction Transfer(ulong nonce) => Build.A.Transaction
        .WithType(TxType.EIP1559)
        .WithChainId(ArkivHost.ChainId)
        .WithNonce(nonce)
        .WithTo(Recipient)
        .WithValue(Unit.Finney)
        .WithGasLimit(21_000)
        .WithMaxFeePerGas(10 * Unit.GWei)
        .WithMaxPriorityFeePerGas(Unit.GWei)
        .SignedAndResolved(ArkivHost.Ecdsa, Sender)
        .TestObject;

    /// <summary>A block as a peer delivers it: the header and body as imported, with the requests it carried.</summary>
    private static Block Copy(Block block) => new(block.Header.Clone(), block.Body) { ExecutionRequests = block.ExecutionRequests };

    private static ArkivStoreCopy WaitForCopy(ArkivChain chain)
    {
        for (int i = 0; i < 600; i++)
        {
            if (chain.ServedCopy(1) is { } copy) return copy;
            Thread.Sleep(50);
        }
        throw new TimeoutException("no store copy was made");
    }

    private static ValueHash256 CodeHash(IStateReader state, BlockHeader header, Address address) =>
        state.TryGetAccount(header, address, out AccountStruct account) ? account.CodeHash : throw new AssertionException($"no account {address}");

    private static UInt256 Storage(IStateReader state, BlockHeader header, Address address, UInt256 index)
    {
        state.GetStorage(header, address, index, out UInt256 value);
        return value;
    }

    /// <summary>An arkiv/1 peer serving <paramref name="copy"/> straight from <paramref name="server"/>.</summary>
    private static IArkivSyncPeer Serving(ArkivChain server, ArkivStoreCopy copy)
    {
        IArkivSyncPeer peer = Substitute.For<IArkivSyncPeer>();
        peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StoreManifestMessage { Number = copy.Number, Hash = copy.Hash, Files = copy.Files });
        peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(c => server.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? []);
        return peer;
    }

    private static ISyncPeer SyncPeer(PublicKey key, IArkivSyncPeer arkiv)
    {
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.Node.Returns(new Node(key, "127.0.0.1", 30303));
        peer.TryGetSatelliteProtocol(ArkivSyncProtocol.Code, out Arg.Any<IArkivSyncPeer>()!)
            .Returns(c =>
            {
                c[1] = arkiv;
                return true;
            });
        return peer;
    }
}
