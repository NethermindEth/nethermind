// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.ForkChoice;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.Synchronization;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Test;
using NSubstitute;

namespace Nethermind.Network.Benchmarks;

/// <summary>
/// Serving GetReceipts for blocks older than the block tree's head cache, as a peer syncing receipts asks for them.
/// </summary>
[MemoryDiagnoser]
public class SyncServerReceiptsBenchmarks
{
    private const int ServedBlocks = 32;

    // Enough newer blocks to push the served ones out of the block tree's head cache.
    private const int NewerEmptyBlocks = 200;

    private SyncServer _server = null!;
    private Hash256[] _servedHashes = null!;

    private readonly byte[] _message = new byte[16 * 1024 * 1024];
    private ReceiptsMessageSerializer _serializerWithBloom = null!;
    private ReceiptsMessageInnerSerializer69 _serializer69 = null!;
    private static readonly ReceiptMessageDecoder ReceiptDecoder = new();
    private static readonly ReceiptMessageDecoder69 ReceiptDecoder69 = new();

    [Params(50, 150, 300)]
    public int TransactionsPerBlock { get; set; }

    /// <summary>Logs of each receipt, each one shaped as an ERC-20 transfer.</summary>
    [Params(0, 2)]
    public int LogsPerReceipt { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        TestSpecProvider specProvider = new(Byzantium.Instance);
        EthereumEcdsa ecdsa = new(specProvider.ChainId);
        _serializerWithBloom = new ReceiptsMessageSerializer(specProvider);
        _serializer69 = new ReceiptsMessageInnerSerializer69(specProvider);
        LogEntry[] logs = [.. Enumerable.Range(0, LogsPerReceipt).Select(static i => new LogEntry(
            TestItem.Addresses[i], new UInt256((ulong)i + 1).ToBigEndian(), [TestItem.KeccakA, TestItem.Keccaks[i], TestItem.Keccaks[i + 1]]))];
        BlockStore blockStore = new(new TestMemDb());
        BlockTreeBuilder builder = Build.A.BlockTree().WithSpecProvider(specProvider).WithBlockStore(blockStore).OfChainLength(1);
        BlockTree blockTree = builder.TestObject;

        TestMemColumnsDb<ReceiptsColumns> receiptsDb = new();
        receiptsDb.GetColumnDb(ReceiptsColumns.Blocks).Set(Keccak.Zero, []);
        PersistentReceiptStorage receiptStorage = new(
            receiptsDb, specProvider, new ReceiptsRecovery(ecdsa, specProvider), blockTree, blockStore, new ReceiptConfig())
        { MigratedBlockNumber = 0 };

        _servedHashes = new Hash256[ServedBlocks];
        Block parent = blockTree.Head!;
        ulong nonce = 0;
        for (int number = 0; number < ServedBlocks + NewerEmptyBlocks; number++)
        {
            Transaction[] transactions = new Transaction[number < ServedBlocks ? TransactionsPerBlock : 0];
            for (int i = 0; i < transactions.Length; i++)
            {
                transactions[i] = Build.A.Transaction
                    .WithNonce(nonce++)
                    .WithGasLimit(GasCostOf.Transaction)
                    .Signed(ecdsa, TestItem.PrivateKeyA, true)
                    .TestObject;
            }

            Block block = Build.A.Block
                .WithParent(parent)
                .WithTransactions(transactions)
                .WithReceiptsRoot(transactions.Length == 0 ? Keccak.EmptyTreeHash : TestItem.KeccakA)
                .TestObject;
            blockTree.SuggestBlock(block);
            blockTree.TryUpdateMainChain(block.Header, true, false, block);

            if (transactions.Length != 0)
            {
                TxReceipt[] receipts = new TxReceipt[transactions.Length];
                ulong gasUsedTotal = 0;
                for (int i = 0; i < receipts.Length; i++)
                {
                    gasUsedTotal += GasCostOf.Transaction;
                    receipts[i] = new TxReceipt
                    {
                        TxHash = transactions[i].Hash,
                        BlockHash = block.Hash,
                        BlockNumber = block.Number,
                        Index = i,
                        GasUsedTotal = gasUsedTotal,
                        Sender = TestItem.AddressA,
                        StatusCode = StatusCode.Success,
                        Logs = logs,
                        Bloom = new Bloom(logs)
                    };
                }
                receiptStorage.Insert(block, receipts);
                _servedHashes[number] = block.Hash!;
            }

            parent = block;
        }

        // Check every served block through a throwaway server, so nothing the check caches reaches the measured one.
        using (SyncServer check = CreateServer(blockTree, blockStore, builder.HeaderStore, receiptsDb, specProvider, ecdsa))
        {
            foreach (Hash256 hash in _servedHashes)
            {
                if (check.GetReceipts(hash)?.Length != TransactionsPerBlock)
                    throw new InvalidOperationException($"Block {hash} does not serve its {TransactionsPerBlock} receipts.");
            }
        }

        // The served blocks are outside the head block cache window, but the set-associative block cache can still
        // hold some of them, so start from an empty one. A fresh receipt storage starts with an empty receipts cache.
        IClearableCache blockCache = blockStore;
        blockCache.ClearCache();
        _server = CreateServer(blockTree, blockStore, builder.HeaderStore, receiptsDb, specProvider, ecdsa);
    }

    private static SyncServer CreateServer(
        BlockTree blockTree, BlockStore blockStore, IHeaderStore headerStore, IColumnsDb<ReceiptsColumns> receiptsDb, TestSpecProvider specProvider, EthereumEcdsa ecdsa)
    {
        PersistentReceiptStorage storage = new(
            receiptsDb, specProvider, new ReceiptsRecovery(ecdsa, specProvider), blockTree, blockStore, new ReceiptConfig())
        { MigratedBlockNumber = 0 };
        IBlockInfoSkipList blockInfoSkipList = blockTree.CreateBlockInfoSkipList(specProvider);

        return new SyncServer(
            Substitute.For<IWorldStateManager>(),
            new MemDb(),
            blockTree,
            blockInfoSkipList,
                new TotalDifficultySuggestedBlockComparer(blockTree, blockInfoSkipList, specProvider),
            blockStore,
            headerStore,
            new HeaderDecoder(),
            new FullInfoReceiptFinder(storage, new ReceiptsRecovery(ecdsa, specProvider), blockTree),
            Substitute.For<IBlockAccessListStore>(),
            Always.Valid,
            Always.Valid,
            Substitute.For<ISyncPeerPool>(),
            StaticSelector.Full,
            new TestSyncConfig(),
            Policy.FullGossip,
            Substitute.For<IHistoryPruner>(),
            specProvider,
            NoBlockAdmissionDelay.Instance,
            LimboLogs.Instance);
    }

    [GlobalCleanup]
    public void Cleanup() => _server.Dispose();

    [Benchmark(OperationsPerInvoke = ServedBlocks)]
    public int GetReceipts()
    {
        int served = 0;
        foreach (Hash256 hash in _servedHashes)
        {
            served += _server.GetReceipts(hash)!.Length;
        }
        return served;
    }

    /// <summary>Serves each block as before: decoded and recovered receipts, encoded by the message serializer.</summary>
    [Benchmark(OperationsPerInvoke = ServedBlocks)]
    [Arguments(true)]
    [Arguments(false)]
    public int Decoded(bool withBloom)
    {
        int length = 0;
        foreach (Hash256 hash in _servedHashes)
        {
            using ReceiptsMessage message = new(new ArrayPoolList<TxReceipt[]>(1) { _server.GetReceipts(hash)! });
            length += Serialize(message, withBloom);
        }
        return length;
    }

    /// <summary>Serves each block from its stored receipts, encoded without decoding them.</summary>
    [Benchmark(OperationsPerInvoke = ServedBlocks)]
    [Arguments(true)]
    [Arguments(false)]
    public int Encoded(bool withBloom)
    {
        IRlpDecoder<TxReceipt> decoder = withBloom ? ReceiptDecoder : ReceiptDecoder69;
        int length = 0;
        foreach (Hash256 hash in _servedHashes)
        {
            ArrayPoolList<byte> buffer = new(0);
            if (!_server.TryAppendReceipts(hash, decoder, withBloom, buffer))
                throw new InvalidOperationException($"Block {hash} has no receipts.");

            using ReceiptsMessage message = new(NetworkBlockReceipts.FromBuffer(buffer, [new Range(0, buffer.Count)], withBloom, static (ref RlpReader _) => []));
            length += Serialize(message, withBloom);
        }
        return length;
    }

    private int Serialize(ReceiptsMessage message, bool withBloom)
    {
        // The serializer takes the message length from the destination length.
        ReceiptsMessageSerializer serializer = withBloom ? _serializerWithBloom : _serializer69;
        return serializer.Serialize(_message.AsSpan(0, serializer.GetLength(message)), message);
    }
}
