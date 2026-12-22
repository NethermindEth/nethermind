// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;

namespace Nethermind.Core.Test
{
    public class SyncPeerMock : ISyncPeer
    {
        public string Name => "Mock";
        private readonly IBlockTree _remoteTree;
        private readonly ISyncServer? _remoteSyncServer;
        private readonly ISnapSyncPeer? _snapSyncPeer;
        private readonly TaskCompletionSource _closeTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SyncPeerMock(IBlockTree remoteTree, ISyncServer? remoteSyncServer = null, PublicKey? remotePublicKey = null, string remoteClientId = "", ISnapSyncPeer? snapSyncPeer = null)
        {
            string remoteHost = "127.0.0.1";
            if (int.TryParse(remoteClientId.Replace("PEER", string.Empty), out int remoteIndex))
            {
                remoteHost = $"127.0.0.{remoteIndex}";
            }

            _remoteTree = remoteTree;
            Block remoteTreeHead = _remoteTree.Head!;
            HeadNumber = remoteTreeHead.Number;
            HeadHash = remoteTreeHead.Hash!;
            TotalDifficulty = _remoteTree.GetTotalDifficulty(remoteTreeHead.Header) ?? 0;

            _remoteSyncServer = remoteSyncServer;
            Node = new Node(remotePublicKey ?? TestItem.PublicKeyA, remoteHost, 1234);
            Node.ClientId = remoteClientId;

            Task.Factory.StartNew(RunQueue, TaskCreationOptions.LongRunning);

            _snapSyncPeer = snapSyncPeer;
        }

        private void RunQueue()
        {
            foreach (Action action in _sendQueue.GetConsumingEnumerable())
            {
                action();
            }

            _closeTaskCompletionSource.SetResult();
        }

        public Node Node { get; }
        public byte ProtocolVersion { get; } = default;
        public bool CanGetNodeData => true;
        public string ProtocolCode { get; } = null!;
        public string ClientId => Node.ClientId ?? string.Empty;
        private HeadClaim _head = new(null, 0);
        private sealed record HeadClaim(Hash256? Hash, ulong Number);

        public Hash256? HeadHash
        {
            get => Volatile.Read(ref _head).Hash;
            set
            {
                HeadClaim previous;
                do
                {
                    previous = Volatile.Read(ref _head);
                } while (!ReferenceEquals(Interlocked.CompareExchange(ref _head, new(value, previous.Number), previous), previous));
            }
        }

        public ulong HeadNumber
        {
            get => Volatile.Read(ref _head).Number;
            set
            {
                HeadClaim previous;
                do
                {
                    previous = Volatile.Read(ref _head);
                } while (!ReferenceEquals(Interlocked.CompareExchange(ref _head, new(previous.Hash, value), previous), previous));
            }
        }

        /// <inheritdoc />
        public void SetHead(Hash256 hash, ulong number) => Volatile.Write(ref _head, new(hash, number));

        /// <inheritdoc />
        public bool TrySetHead(Hash256? expectedHash, ulong expectedNumber, Hash256? hash, ulong number)
        {
            HeadClaim previous = Volatile.Read(ref _head);
            return previous.Hash == expectedHash && previous.Number == expectedNumber
                && ReferenceEquals(Interlocked.CompareExchange(ref _head, new(hash, number), previous), previous);
        }

        public UInt256? TotalDifficulty { get; set; }
        public bool IsInitialized { get; set; }
        public bool IsPriority { get; set; }

        public void Disconnect(DisconnectReason reason, string details)
        {
        }

        public Task<OwnedBlockBodies> GetBlockBodies(IReadOnlyList<Hash256> blockHashes, CancellationToken token)
        {
            BlockBody[] result = new BlockBody[blockHashes.Count];
            for (int i = 0; i < blockHashes.Count; i++)
            {
                Block? block = _remoteTree.FindBlock(blockHashes[i], BlockTreeLookupOptions.RequireCanonical);
                result[i] = new BlockBody(block?.Transactions, block?.Uncles);
            }

            return Task.FromResult(new OwnedBlockBodies(result));
        }

        public Task<IOwnedReadOnlyList<BlockHeader>?> GetBlockHeaders(Hash256 blockHash, int maxBlocks, int skip, CancellationToken token)
        {
            ArrayPoolList<BlockHeader> result = new(maxBlocks, maxBlocks);
            ulong? firstNumber = _remoteTree.FindHeader(blockHash, BlockTreeLookupOptions.RequireCanonical)?.Number;
            if (!firstNumber.HasValue)
            {
                return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(result);
            }

            for (int i = 0; i < maxBlocks; i++)
            {
                result[i] = _remoteTree.FindHeader(firstNumber.Value + (ulong)i + (ulong)skip, BlockTreeLookupOptions.RequireCanonical)!;
            }

            return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(result);
        }

        public Task<IOwnedReadOnlyList<BlockHeader>?> GetBlockHeaders(ulong number, int maxBlocks, int skip, CancellationToken token)
        {
            ArrayPoolList<BlockHeader> result = new(maxBlocks, maxBlocks);
            ulong? firstNumber = _remoteTree.FindHeader(number, BlockTreeLookupOptions.RequireCanonical)?.Number;
            if (!firstNumber.HasValue)
            {
                return Task.FromResult<IOwnedReadOnlyList<BlockHeader>>(result)!;
            }

            for (int i = 0; i < maxBlocks; i++)
            {
                ulong blockNumber = firstNumber.Value + (ulong)i + (ulong)skip;
                if (blockNumber > (_remoteTree.Head?.Number ?? 0))
                {
                    result[i] = null!;
                }
                else
                {
                    result[i] = _remoteTree.FindBlock(blockNumber, BlockTreeLookupOptions.None)!.Header;
                }
            }

            return Task.FromResult<IOwnedReadOnlyList<BlockHeader>>(result)!;
        }

        public Task<BlockHeader?> GetHeadBlockHeader(Hash256? hash, CancellationToken token) =>
            Task.FromResult(hash is null ? _remoteTree.Head?.Header : _remoteTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded));

        private readonly BlockingCollection<Action> _sendQueue = [];

        public void NotifyOfNewBlock(Block block, UInt256 totalDifficulty, SendBlockMode mode)
        {
            if (mode == SendBlockMode.FullBlock)
            {
                SendNewBlock(block, totalDifficulty);
            }
            else
            {
                HintNewBlock(block.Hash!, block.Number);
            }
        }

        private void SendNewBlock(Block block, UInt256 totalDifficulty) => _sendQueue.Add(() => _remoteSyncServer?.AddNewBlock(block, totalDifficulty, this));

        private void HintNewBlock(Hash256 blockHash, ulong number) => _sendQueue.Add(() => _remoteSyncServer?.HintBlock(blockHash, number, this));

        public PublicKey Id => Node.Id;

        public void SendNewTransactions(ReadOnlySpan<Transaction> txs, bool sendFullTx) { }

        public Task<IOwnedReadOnlyList<TxReceipt[]?>> GetReceipts(IReadOnlyList<Hash256> blockHash, CancellationToken token)
        {
            TxReceipt[]?[] result = new TxReceipt[blockHash.Count][];
            for (int i = 0; i < blockHash.Count; i++)
            {
                result[i] = _remoteSyncServer?.GetReceipts(blockHash[i])!;
            }

            return Task.FromResult<IOwnedReadOnlyList<TxReceipt[]?>>(result.ToPooledList());
        }

        public Task<IByteArrayList> GetNodeData(IReadOnlyList<Hash256> hashes, CancellationToken token) =>
            Task.FromResult(_remoteSyncServer?.GetNodeData(hashes, token)!);

        public void RegisterSatelliteProtocol<T>(string protocol, T protocolHandler) where T : class => throw new NotImplementedException();

        public bool TryGetSatelliteProtocol<T>(string protocol, out T protocolHandler) where T : class
        {
            if (protocol == Network.Contract.P2P.Protocol.Snap && _snapSyncPeer is not null)
            {
                protocolHandler = (T)_snapSyncPeer;
                return true;
            }

            protocolHandler = null!;
            return false;
        }

        public Task Close()
        {
            _sendQueue.CompleteAdding();
            return _closeTaskCompletionSource.Task;
        }
    }
}
