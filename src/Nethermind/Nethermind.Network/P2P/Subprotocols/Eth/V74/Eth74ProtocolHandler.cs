// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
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
using Nethermind.Network.P2P.Subprotocols.Eth.V72;
using Nethermind.Network.P2P.Subprotocols.Eth.V74.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V74;

/// <summary>EIP-8512 <c>eth/74</c>: <c>eth/72</c> plus the exchange of the EIP-8141 dependency proofs that neither headers nor bodies carry.</summary>
/// <remarks>EIP-8512 extends EIP-8408's <c>eth/73</c>, whose indexed cell requests this client does not implement, so this
/// handler is built on <c>eth/72</c> and exchanges cells only in the shared-mask forms.</remarks>
public class Eth74ProtocolHandler(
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
    IBlobCustodyTracker blobCustodyTracker,
    ISparseBlobPoolPeerRegistry sparseBlobPoolPeerRegistry,
    IBlockFinder blockFinder,
    IDependencyProofStore proofStore,
    DependencyProofServingBudget servingBudget,
    ITxGossipPolicy? transactionsGossipPolicy = null)
    : Eth72ProtocolHandler(session, serializer, nodeStatsManager, syncServer, backgroundTaskScheduler, txPool, gossipPolicy, forkInfo,
        logManager, txPoolConfig, specProvider, blobCustodyTracker, sparseBlobPoolPeerRegistry, transactionsGossipPolicy),
    ISyncPeer, IStaticProtocolInfo, IMessageDataLimits
{
    private static readonly Func<DependencyProofsMessage, int, DependencyProofsMessage> SelectProofs = static (message, _) => message;

    private MessageDictionary<GetDependencyProofsMessage, DependencyProofsMessage>? _proofRequests;
    private readonly RateLimiter _serveLimiter = new(Eth74Protocol.MaxServedUnitsPerSecond);
    private DependencyProofServingBudget.Allowance? _servingAllowance;

    private MessageDictionary<GetDependencyProofsMessage, DependencyProofsMessage> ProofRequests =>
        LazyInitializer.EnsureInitialized(ref _proofRequests, () => new(this));

    public override string Name => "eth74";

    public new static byte Version => EthVersions.Eth74;
    public override byte ProtocolVersion => Version;
    public override int MessageIdSpaceSize => Eth74Protocol.MessageIdSpaceSize;

    /// <inheritdoc/>
    /// <remarks>Caps <c>DependencyProofs</c> at <see cref="Eth74Protocol.LocalMaxResponseBytes"/>.</remarks>
    public virtual int GetMaxMessageDataLength(int messageId) =>
        messageId == Eth74MessageCode.DependencyProofs ? Eth74Protocol.LocalMaxResponseBytes : int.MaxValue;

    public override void Init()
    {
        base.Init();
        _servingAllowance = servingBudget.Join(Session.Node.Id);
    }

    protected override void OnDisposed()
    {
        _servingAllowance?.Dispose();
        base.OnDisposed();
    }

    protected override bool HandleMessageCore(ZeroPacket message)
    {
        switch (message.PacketType)
        {
            case Eth74MessageCode.GetDependencyProofs:
                HandleInBackground<GetDependencyProofsMessage, DependencyProofsMessage>(message, Handle);
                return true;
            case Eth74MessageCode.DependencyProofs:
                HandleCorrelatedResponse(ProofRequests, message, message.Content.Length, SelectProofs);
                return true;
            default:
                return base.HandleMessageCore(message);
        }
    }

    /// <remarks>EIP-8512 asks for rate limiting against amplification, so the budget is charged by the bytes served, not
    /// the requests. A request arriving with too long a backlog, or once this peer's part of the node-wide
    /// <see cref="DependencyProofServingBudget"/> is spent, is answered with no proofs, which its sender treats as unavailable
    /// and asks another peer for.</remarks>
    private async Task<DependencyProofsMessage> Handle(GetDependencyProofsMessage request, CancellationToken cancellationToken)
    {
        using GetDependencyProofsMessage req = request;
        if (_serveLimiter.Backlog > Eth74Protocol.MaxServeBacklog) return new DependencyProofsMessage(req.RequestId, new ArrayPoolList<byte[]>(0));
        await _serveLimiter.WaitAsync(cancellationToken);

        IReadOnlyList<Hash256> hashes = req.Hashes;
        int served = Math.Min(hashes.Count, Eth74Protocol.MaxProofsPerRequest);
        ArrayPoolList<byte[]> proofs = [with(served)];
        long limit = _servingAllowance?.Reserve() ?? 0;
        long totalSize = 0;
        long charged = 1;
        for (int i = 0; i < served && totalSize < limit && !cancellationToken.IsCancellationRequested && servingBudget.HasRoom(); i++)
        {
            byte[] proof = GetProof(hashes[i]);
            if (!servingBudget.TryTake(Rlp.LengthOf(proof))) break;
            proofs.Add(proof);
            totalSize += Rlp.LengthOf(proof);

            // Charged as served: taking the slots, without waiting for them, pushes the peer's later requests back.
            for (; charged * Eth74Protocol.ServeBudgetUnit < totalSize; charged++) _ = _serveLimiter.WaitAsync(CancellationToken.None);
        }

        _servingAllowance?.Return(limit - totalSize);
        return new DependencyProofsMessage(req.RequestId, proofs);
    }

    /// <returns>The stored proof, or the empty entry for an unknown, pre-fork or pruned block.</returns>
    private byte[] GetProof(Hash256 blockHash) =>
        blockFinder.FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing) is
        { DependencyProofHash: not null } header
            ? proofStore.Get(header.Number, blockHash) ?? []
            : [];

    /// <inheritdoc cref="ISyncPeer.GetDependencyProofs"/>
    public async Task<IOwnedReadOnlyList<byte[]>> GetDependencyProofs(IReadOnlyList<Hash256> blockHashes, CancellationToken token)
    {
        if (blockHashes.Count == 0) return IOwnedReadOnlyList<byte[]>.Empty;

        ArrayPoolList<Hash256> hashes = [with(blockHashes.Count)];
        for (int i = 0; i < blockHashes.Count; i++) hashes.Add(blockHashes[i]);

        using GetDependencyProofsMessage request = new(hashes);
        Request<GetDependencyProofsMessage, DependencyProofsMessage> req = new(request);
        ProofRequests.Send(req);
        using DependencyProofsMessage response =
            await HandleResponse(req, TransferSpeedType.DependencyProofs, static _ => nameof(GetDependencyProofsMessage), token);
        return response.DisownProofs();
    }

    Task<IOwnedReadOnlyList<byte[]>> ISyncPeer.GetDependencyProofs(IReadOnlyList<Hash256> blockHashes, CancellationToken token)
        => GetDependencyProofs(blockHashes, token);
}
