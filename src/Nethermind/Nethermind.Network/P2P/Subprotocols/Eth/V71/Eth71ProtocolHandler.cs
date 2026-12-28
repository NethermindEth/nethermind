// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V70;
using Nethermind.Network.P2P.Subprotocols.Eth.V71.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V71;

/// <summary>
/// https://eips.ethereum.org/EIPS/eip-8159 — eth/71: Block Access List Exchange
/// Adds GetBlockAccessLists (0x12) and BlockAccessLists (0x13) messages for BAL synchronization.
/// </summary>
public class Eth71ProtocolHandler : Eth70ProtocolHandler, ISyncPeer, IStaticProtocolInfo
{
    private readonly MessageDictionary<GetBlockAccessListsMessage, BlockAccessListsMessage> _balRequests;
    private static readonly Func<BlockAccessListsMessage, int, BlockAccessListsMessage> SelectBlockAccessLists =
        static (message, _) => message;

    /// <summary>
    /// Recommended soft limit for BlockAccessLists responses (2 MiB per EIP-8159).
    /// </summary>
    private const int BalResponseSoftLimit = 2 * MemorySizes.MiB;

    private const int BalResponseEntryEstimate = 128 * 1024;

    /// <summary>Signature kept for handlers built against the earlier contract; uses the system clock.</summary>
    public Eth71ProtocolHandler(
        ISession session,
        IMessageSerializationService serializer,
        INodeStatsManager nodeStatsManager,
        ISyncServer syncServer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ITxPool txPool,
        IGossipPolicy gossipPolicy,
        IForkInfo forkInfo,
        ILogManager logManager,
        ITxPoolConfig txPoolConfig,
        IChainHeadSpecProvider specProvider,
        ITxGossipPolicy? transactionsGossipPolicy)
        : this(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, forkInfo, logManager,
            txPoolConfig, specProvider, transactionsGossipPolicy, TimeProvider.System)
    {
    }

    public Eth71ProtocolHandler(
        ISession session,
        IMessageSerializationService serializer,
        INodeStatsManager nodeStatsManager,
        ISyncServer syncServer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ITxPool txPool,
        IGossipPolicy gossipPolicy,
        IForkInfo forkInfo,
        ILogManager logManager,
        ITxPoolConfig txPoolConfig,
        IChainHeadSpecProvider specProvider,
        ITxGossipPolicy? transactionsGossipPolicy = null,
        TimeProvider? timeProvider = null)
        : base(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool,
            gossipPolicy, forkInfo, logManager, txPoolConfig, specProvider, transactionsGossipPolicy, timeProvider) =>
        _balRequests = new MessageDictionary<GetBlockAccessListsMessage, BlockAccessListsMessage>(this);

    public override string Name => "eth71";

    public new static string Code => Protocol.Eth;
    public new static byte Version => EthVersions.Eth71;
    public override byte ProtocolVersion => Version;

    // Message IDs 0x00–0x13 → 20 codes
    public override int MessageIdSpaceSize => 20;

    protected override bool HandleMessageCore(ZeroPacket message)
    {
        int size = message.Content.Length;
        switch (message.PacketType)
        {
            case Eth71MessageCode.GetBlockAccessLists:
                HandleInBackground<GetBlockAccessListsMessage, BlockAccessListsMessage>(message, Handle);
                return true;
            case Eth71MessageCode.BlockAccessLists:
                HandleCorrelatedResponse(_balRequests, message, size, SelectBlockAccessLists);
                return true;
            default:
                return base.HandleMessageCore(message);
        }
    }

    private Task<BlockAccessListsMessage> Handle(GetBlockAccessListsMessage request, CancellationToken cancellationToken)
    {
        using GetBlockAccessListsMessage req = request;
        IOwnedReadOnlyList<Hash256> hashes = req.Hashes;
        ReadOnlySpan<Hash256> hashesSpan = hashes.AsSpan();
        // A response stops after the entry that passes the soft limit, so twice the limit holds it unless that entry is larger than the limit.
        int capacity = (int)Math.Min((long)hashesSpan.Length * BalResponseEntryEstimate, 2L * BalResponseSoftLimit);
        // An unavailable list takes one byte, so the buffer is sized for the lists only when the first one is found.
        ArrayPoolList<byte> buffer = [with(hashesSpan.Length)];
        Range[] entries = new Range[hashesSpan.Length];
        int count = 0;

        try
        {
            for (int i = 0; i < hashesSpan.Length; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                int start = buffer.Count;
                using MemoryManager<byte>? balRlp = SyncServer.GetBlockAccessListRlp(hashesSpan[i]);
                if (balRlp is null)
                {
                    buffer.Add(Rlp.EmptyByteArrayByte);
                }
                else
                {
                    if (buffer.Capacity < capacity) buffer = Resize(buffer, capacity);
                    buffer.AddRange(balRlp.Memory.Span);
                }
                entries[count++] = new Range(start, buffer.Count);

                if (buffer.Count > BalResponseSoftLimit)
                {
                    break;
                }
            }

            return Task.FromResult(new BlockAccessListsMessage(req.RequestId, new PooledBlockAccessLists(buffer, entries, count)));
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static ArrayPoolList<byte> Resize(ArrayPoolList<byte> buffer, int capacity)
    {
        using ArrayPoolList<byte> previous = buffer;
        ArrayPoolList<byte> resized = [with(capacity)];
        resized.AddRange(previous.AsSpan());
        return resized;
    }

    public async Task<IOwnedReadOnlyList<byte[]?>> GetBlockAccessLists(IReadOnlyList<Hash256> blockHashes, CancellationToken token)
    {
        if (blockHashes.Count == 0)
        {
            return IOwnedReadOnlyList<byte[]?>.Empty;
        }

        ArrayPoolList<Hash256> hashList = [with(blockHashes.Count)];
        for (int i = 0; i < blockHashes.Count; i++)
        {
            hashList.Add(blockHashes[i]);
        }

        GetBlockAccessListsMessage request = new(hashList);
        Request<GetBlockAccessListsMessage, BlockAccessListsMessage> req = new(request);

        try
        {
            _balRequests.Send(req);
            using BlockAccessListsMessage response = await HandleResponse(req, TransferSpeedType.BlockAccessLists, static _ => nameof(GetBlockAccessListsMessage), token);
            return response.DisownBlockAccessLists();
        }
        finally
        {
            request.Dispose();
        }
    }

    Task<IOwnedReadOnlyList<byte[]?>> ISyncPeer.GetBlockAccessLists(IReadOnlyList<Hash256> blockHashes, CancellationToken token)
        => GetBlockAccessLists(blockHashes, token);
}
