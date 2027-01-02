// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Peers;

namespace Ethereum.Test.Base;

internal sealed class FixtureSyncPeer : ISyncPeer
{
    private readonly ConcurrentDictionary<Hash256, (Block[] Chain, int Index)> _byHash = new();
    private volatile Block[] _chain = [];
    private volatile bool _disconnected;
    private readonly Lock _connectionLock = new();
    private ISyncPeerPool? _pool;
    private volatile string? _disconnectReason;
    private readonly Lock _headLock = new();
    private Hash256? _headHash;
    private ulong _headNumber;

    public bool IsDisconnected => _disconnected;
    public string? DisconnectReason => _disconnectReason;
    public Node Node { get; } = new(TestItem.PublicKeyA, "127.0.0.1", 30303) { ClientId = nameof(FixtureSyncPeer) };
    public string Name => nameof(FixtureSyncPeer);
    public PublicKey Id => Node.Id;
    public UInt256? TotalDifficulty { get; set; } = UInt256.Zero;
    public bool IsInitialized { get; set; } = true;
    public bool IsPriority { get; set; }
    public byte ProtocolVersion => 68;
    public string ProtocolCode => "eth";
    public bool CanGetNodeData => false;

    public Hash256? HeadHash
    {
        get { lock (_headLock) return _headHash; }
        set { lock (_headLock) _headHash = value; }
    }

    public ulong HeadNumber
    {
        get { lock (_headLock) return _headNumber; }
        set { lock (_headLock) _headNumber = value; }
    }

    public void SetHead(Hash256 hash, ulong number)
    {
        lock (_headLock) (_headHash, _headNumber) = (hash, number);
    }

    public bool TrySetHead(Hash256? expectedHash, ulong expectedNumber, Hash256? hash, ulong number)
    {
        lock (_headLock)
        {
            if (_headHash != expectedHash || _headNumber != expectedNumber) return false;
            (_headHash, _headNumber) = (hash, number);
            return true;
        }
    }

    public void Serve(Block[] chain)
    {
        for (int i = 0; i < chain.Length; i++)
        {
            Hash256 hash = chain[i].Hash ?? throw new InvalidOperationException("Missing fixture block hash");
            _byHash[hash] = (chain, i);
        }

        _chain = chain;
        SetHead(chain[^1].Hash ?? throw new InvalidOperationException("Missing head hash"), chain[^1].Number);
    }

    public void Connect(ISyncPeerPool pool)
    {
        lock (_connectionLock)
        {
            _pool = pool;
            _disconnected = false;
            pool.AddPeer(this);
        }
    }

    public void Disconnect(DisconnectReason reason, string details)
    {
        lock (_connectionLock)
        {
            _disconnectReason = $"{reason}: {details}";
            _disconnected = true;
            _pool?.RemovePeer(this);
        }
    }

    public Task<OwnedBlockBodies> GetBlockBodies(IReadOnlyList<Hash256> blockHashes, CancellationToken token) =>
        Task.FromResult(new OwnedBlockBodies([.. blockHashes.Select(hash => Find(hash)?.Body)]));

    public Task<IOwnedReadOnlyList<BlockHeader>?> GetBlockHeaders(ulong number, int maxBlocks, int skip, CancellationToken token) =>
        Headers(_chain, number, maxBlocks, skip);

    public Task<IOwnedReadOnlyList<BlockHeader>?> GetBlockHeaders(Hash256 startHash, int maxBlocks, int skip, CancellationToken token) =>
        _byHash.TryGetValue(startHash, out (Block[] Chain, int Index) entry)
            ? Headers(entry.Chain, (ulong)entry.Index, maxBlocks, skip)
            : Headers([], 0, maxBlocks, skip);

    public Task<BlockHeader?> GetHeadBlockHeader(Hash256? hash, CancellationToken token) =>
        Task.FromResult((hash is null ? _chain[^1] : Find(hash))?.Header.Clone());

    public Task<IOwnedReadOnlyList<TxReceipt[]?>> GetReceipts(IReadOnlyList<Hash256> blockHash, CancellationToken token) =>
        Task.FromResult<IOwnedReadOnlyList<TxReceipt[]?>>(new TxReceipt[]?[blockHash.Count].ToPooledList());

    public Task<IOwnedReadOnlyList<byte[]?>> GetBlockAccessLists(IReadOnlyList<Hash256> blockHashes, CancellationToken token) =>
        Task.FromResult<IOwnedReadOnlyList<byte[]?>>(blockHashes.Select(hash => Find(hash)?.EncodedBlockAccessList).ToPooledList(blockHashes.Count));

    public Task<IByteArrayList> GetNodeData(IReadOnlyList<Hash256> hashes, CancellationToken token) => throw new NotSupportedException();

    public void NotifyOfNewBlock(Block block, UInt256 totalDifficulty, SendBlockMode mode) { }

    public void SendNewTransactions(ReadOnlySpan<Transaction> txs, bool sendFullTx) { }

    public void RegisterSatelliteProtocol<T>(string protocol, T protocolHandler) where T : class => throw new NotSupportedException();

    public bool TryGetSatelliteProtocol<T>(string protocol, [NotNullWhen(true)] out T? protocolHandler) where T : class
    {
        protocolHandler = null;
        return false;
    }

    private Block? Find(Hash256 hash) => _byHash.TryGetValue(hash, out (Block[] Chain, int Index) entry) ? entry.Chain[entry.Index] : null;

    private static Task<IOwnedReadOnlyList<BlockHeader>?> Headers(Block[] chain, ulong number, int maxBlocks, int skip)
    {
        ArrayPoolList<BlockHeader> headers = [with(maxBlocks)];
        for (; headers.Count < maxBlocks && number < (ulong)chain.Length; number += (ulong)skip + 1)
            headers.Add(chain[number].Header.Clone());
        return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(headers);
    }
}
