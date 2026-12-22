// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// A node that joined by state sync next to one that executed every block from genesis, both with Nethermind's own services:
/// what the installed node's account trie holds at the block (<see cref="ArkivStateSyncRunner"/> builds it from the genesis
/// trie and the state's accounts), how both then execute the next blocks, and the state the installed one serves in turn.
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
    public async Task An_installed_node_has_the_replayed_accounts_and_genesis_code_goes_on_with_the_chain_and_serves_the_same_state()
    {
        await using ArkivHost replayed = await ArkivHost.Start(configureArkiv: static arkiv => arkiv.ServeState = true);
        List<Block> blocks = [];
        for (int i = 0; i < 3; i++) blocks.Add(await replayed.ProduceAndImport(Transfer((ulong)i)));
        // The committed state: with Arkiv.HoldHeadBlock, the head's parent.
        ArkivServedState served = Served(replayed.Chain);
        Block at = blocks.Single(b => b.Hash == served.Hash);
        for (int i = 3; i < 6; i++) blocks.Add(await replayed.ProduceAndImport(Transfer((ulong)i)));
        BlockHeader genesis = replayed.BlockTree.Genesis!;

        await using ArkivHost installed = await ArkivHost.Start(configureArkiv: static arkiv =>
        {
            arkiv.EntityHistory = false;
            arkiv.StateSync = arkiv.ServeState = true;
        });
        // The joiner has the chain's headers, as beacon header sync inserts them (on the beacon main chain, the chain it
        // follows before it has processed a block there), and no state past genesis.
        foreach (Block block in blocks) installed.BlockTree.Insert(block.Header.Clone(), BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
        PeerInfo peer = new(SyncPeer(TestItem.PublicKeyA, new ServingPeer(replayed.Chain)));
        ISyncPeerPool peers = Substitute.For<ISyncPeerPool>();
        peers.InitializedPeers.Returns([peer]);
        IFullStateFinder finder = installed.Container.Resolve<IFullStateFinder>();
        ArkivStateSyncRunner runner = new(
            installed.Chain,
            installed.Container.Resolve<IArkivConfig>(),
            // Nethermind's own walk of the account trie, against the root built for the block.
            new SyncConfig { VerifyTrieOnStateSyncFinished = true },
            new StaticSelector(SyncMode.StateNodes),
            finder,
            peers,
            installed.BlockTree,
            installed.Container.Resolve<INodeStorage>(),
            installed.Container.Resolve<ITreeSyncStore>(),
            LimboLogs.Instance);
        Assert.That(finder.FindBestFullState(), Is.Zero);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await runner.Run(timeout.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(installed.Chain.Head, Is.EqualTo((at.Number, at.Hash)), "installed at the served block");
            Assert.That(finder.FindBestFullState(), Is.EqualTo(at.Number), "which is the node's full state");
        }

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

        // The next blocks, as the replayed node imported them, through the node's block processing.
        BlockHeader parent = at.Header;
        foreach (Block block in blocks.Where(b => b.Number > at.Number))
        {
            Block[] processed = installed.Container.Resolve<IMainProcessingContext>().BranchProcessor
                .Process(parent, [Copy(block)], ProcessingOptions.None, NullBlockTracer.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(processed.Single().Hash, Is.EqualTo(block.Hash), "the same block, its state root included");
                Assert.That(processed[0].ExecutionRequests, Is.EqualTo(block.ExecutionRequests));
                // The block writes its own EIP-2935 slot on both nodes; the one before the install stays missing.
                UInt256 slot = (block.Number - 1) % Eip2935Constants.RingBufferSize;
                Assert.That(Storage(installedState, block.Header, Eip2935Constants.BlockHashHistoryAddress, slot),
                    Is.EqualTo(Storage(replayedState, block.Header, Eip2935Constants.BlockHashHistoryAddress, slot)).And.EqualTo(new UInt256(block.ParentHash!.Bytes, isBigEndian: true)));
            }
            parent = block.Header;
        }

        // The installed node serves its state in turn: the same file, byte for byte, as the replayed one makes of that block.
        ArkivServedState again = Served(installed.Chain);
        Assert.That(again.Number, Is.GreaterThan(at.Number));
        await using ArkivHost other = await ArkivHost.Start(configureArkiv: static arkiv => (arkiv.ServeState, arkiv.HoldHeadBlock) = (true, false));
        foreach (Block block in blocks.Where(b => b.Number <= again.Number)) await other.Import(Copy(block));
        ArkivServedState executed = Served(other.Chain);
        Assert.That((executed.Hash, await File.ReadAllBytesAsync(executed.File)), Is.EqualTo((again.Hash, await File.ReadAllBytesAsync(again.File))));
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

    private static ArkivServedState Served(ArkivChain chain)
    {
        _ = chain.ServedState(1);
        chain.Serving.Wait();
        return chain.ServedState(1)!;
    }

    private static ValueHash256 CodeHash(IStateReader state, BlockHeader header, Address address) =>
        state.TryGetAccount(header, address, out AccountStruct account) ? account.CodeHash : throw new AssertionException($"no account {address}");

    private static UInt256 Storage(IStateReader state, BlockHeader header, Address address, UInt256 index)
    {
        state.GetStorage(header, address, index, out UInt256 value);
        return value;
    }

    /// <summary>A peer that answers <c>arkiv/1</c> straight from <paramref name="server"/>.</summary>
    private sealed class ServingPeer(ArkivChain server) : IArkivSyncPeer
    {
        public Task<StateOfferMessage> GetStateOffer(ulong minNumber, CancellationToken token) => Task.FromResult(
            server.ServedState(minNumber) is { } state ? new StateOfferMessage { Number = state.Number, Hash = state.Hash, Bytes = state.Bytes } : new StateOfferMessage());

        public Task<byte[]> GetStateChunk(Hash256 hash, long offset, int length, CancellationToken token) => Task.FromResult(server.ReadServedState(hash, offset, length));
    }

    private static ISyncPeer SyncPeer(PublicKey key, IArkivSyncPeer arkiv)
    {
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.Id.Returns(key);
        peer.TryGetSatelliteProtocol(ArkivSyncProtocol.Code, out Arg.Any<IArkivSyncPeer>()!)
            .Returns(c =>
            {
                c[1] = arkiv;
                return true;
            });
        return peer;
    }
}
