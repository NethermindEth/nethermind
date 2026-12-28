// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Network;
using Nethermind.Network.Config;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.JsonRpc.Modules.Admin.Models;
using Nethermind.JsonRpc.Modules.Subscribe;
using System.Text.Json;
using Nethermind.State;
using Nethermind.Network.Contract.P2P;
using Nethermind.Stats.Model;
using Nethermind.Serialization.FluentRlp;
using Nethermind.JsonRpc.Exceptions;


namespace Nethermind.JsonRpc.Modules.Admin;

public class AdminRpcModule(
    IBlockTree blockTree,
    INetworkConfig networkConfig,
    IPeerPool peerPool,
    IStaticNodesManager staticNodesManager,
    IStateReader stateReader,
    IEnode enode,
    string dataDir,
    ChainParameters parameters,
    ITrustedNodesManager trustedNodesManager,
    ISubscriptionManager subscriptionManager,
    IJsonRpcConfig jsonRpcConfig,
    IBlockProcessingPauseControl blockProcessingPauseControl,
    INodeRecordProvider nodeRecordProvider) : IAdminRpcModule
{
    private readonly IEnode _enode = enode;
    // The node's static metadata, read once at construction; each call copies it into a result of its own.
    private readonly NodeInfo _staticNodeInfo = BuildStaticNodeInfo(enode, networkConfig);

    public ResultWrapper<bool> admin_pauseBlockProcessing()
    {
        blockProcessingPauseControl.Pause();
        return ResultWrapper<bool>.Success(blockProcessingPauseControl.IsPaused);
    }

    public ResultWrapper<bool> admin_resumeBlockProcessing()
    {
        blockProcessingPauseControl.Resume();
        return ResultWrapper<bool>.Success(!blockProcessingPauseControl.IsPaused);
    }

    public ResultWrapper<bool> admin_isBlockProcessingPaused() =>
        ResultWrapper<bool>.Success(blockProcessingPauseControl.IsPaused);

    public async Task<ResultWrapper<bool>> admin_addPeer(string enode, bool persistent = false)
    {
        if (TryParseAsNetworkNode(enode, out NetworkNode? networkNode) is { } error) return error;
        if (!peerPool.TryReserveStats(new Node(networkNode!, isStatic: true), out IDisposable? reservation))
            return ResultWrapper<bool>.Fail("Peer statistics capacity is exhausted.", ErrorCodes.ResourceUnavailable, isTemporary: true);
        using IDisposable? admission = reservation;

        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();
        try
        {
            await staticNodesManager.AddAsync(networkNode!, updateFile: persistent, timeout.Token);
        }
        finally
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
        }

        peerPool.GetOrAdd(new Node(networkNode!, isStatic: true));
        return ResultWrapper<bool>.Success(true);
    }

    public async Task<ResultWrapper<bool>> admin_removePeer(string enode, bool persistent = false)
    {
        if (TryParseAsNetworkNode(enode, out NetworkNode? networkNode) is { } error) return error;
        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();

        try
        {
            await staticNodesManager.RemoveAsync(networkNode!, updateFile: persistent, timeout.Token);
        }
        finally
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
            peerPool.TryRemove(networkNode!.NodeId, out _);
        }
        return ResultWrapper<bool>.Success(true);
    }

    public async Task<ResultWrapper<bool>> admin_addTrustedPeer(string enode, bool persistent = false)
    {
        if (TryParseAsEnode(enode, out Enode? enodeObj) is { } error) return error;

        NetworkNode networkNode = new(enodeObj!);
        if (!peerPool.TryReserveStats(new Node(networkNode), out IDisposable? reservation))
            return ResultWrapper<bool>.Fail("Peer statistics capacity is exhausted.", ErrorCodes.ResourceUnavailable, isTemporary: true);
        using IDisposable? admission = reservation;

        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();
        try
        {
            await trustedNodesManager.AddAsync(enodeObj!, updateFile: persistent, timeout.Token);
        }
        finally
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
        }

        peerPool.GetOrAdd(networkNode);
        return ResultWrapper<bool>.Success(true);
    }

    public async Task<ResultWrapper<bool>> admin_removeTrustedPeer(string enode, bool persistent = false)
    {
        if (TryParseAsEnode(enode, out Enode? enodeObj) is { } error) return error;
        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();
        try
        {
            await trustedNodesManager.RemoveAsync(enodeObj!, updateFile: persistent, timeout.Token);
        }
        finally
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
        }
        return ResultWrapper<bool>.Success(true);
    }

    public ResultWrapper<PeerInfo[]> admin_peers(bool includeDetails = false)
    {
        PeerInfo[] validatedPeers = peerPool.ActivePeers
            .Where(p => IsValidatedPeer(p.Value))
            .Select(p => new PeerInfo(p.Value, includeDetails, _enode.HostIp))
            .ToArray();

        return ResultWrapper<PeerInfo[]>.Success(validatedPeers);
    }

    public async Task<ResultWrapper<NodeInfo>> admin_nodeInfo()
    {
        // A result of its own per call: calls run concurrently, and each response is serialized after its call returns.
        NodeInfo nodeInfo = BuildNodeInfo();
        nodeInfo.Enr = await GetEnr();
        return ResultWrapper<NodeInfo>.Success(nodeInfo);
    }

    public ResultWrapper<string> admin_dataDir() => ResultWrapper<string>.Success(dataDir);

    public ResultWrapper<bool> admin_setSolc() => ResultWrapper<bool>.Success(true);

    public ResultWrapper<bool> admin_isStateRootAvailable(BlockParameter block)
    {
        BlockHeader? header = blockTree.FindHeader(block);
        if (header is null)
        {
            return ResultWrapper<bool>.Fail("Unable to find block. Unable to know state root to verify.");
        }

        return ResultWrapper<bool>.Success(stateReader.HasStateForBlock(header!));
    }

    public ResultWrapper<string> admin_subscribe(string subscriptionName, string? args = null)
    {
        if (Subscription.ValidateArgs(args) is { } failure) return failure;

        try
        {
            ResultWrapper<string> successfulResult = ResultWrapper<string>.Success(subscriptionManager.AddSubscription(DuplexClient, subscriptionName, args));
            return successfulResult;
        }
        catch (KeyNotFoundException)
        {
            return ResultWrapper<string>.Fail($"no \"{subscriptionName}\" subscription in admin namespace", ErrorCodes.MethodNotFound);
        }
        catch (LimitExceededException e)
        {
            return ResultWrapper<string>.Fail(e.Message, ErrorCodes.LimitExceeded, isTemporary: true);
        }
        catch (ArgumentException e)
        {
            return ResultWrapper<string>.Fail(e.Message, ErrorCodes.InvalidParams);
        }
        catch (JsonException)
        {
            return ResultWrapper<string>.Fail($"Invalid params", ErrorCodes.InvalidParams);
        }
    }

    public ResultWrapper<bool> admin_unsubscribe(string subscriptionId)
    {
        bool unsubscribed = subscriptionManager.RemoveSubscription(DuplexClient, subscriptionId);
        return unsubscribed
            ? ResultWrapper<bool>.Success(true)
            : ResultWrapper<bool>.Fail(ErrorMessages.SubscriptionNotFound, ErrorCodes.ResourceNotFound, isTemporary: true);
    }

    public JsonRpcContext Context { get; set; } = null!;

    // admin_subscribe and admin_unsubscribe are unavailable over HTTP, so every context reaching them carries a duplex client.
    private IJsonRpcDuplexClient DuplexClient => Context.DuplexClient ?? throw new InvalidOperationException("Admin subscriptions require a duplex connection.");

    private CancellationTokenSource BuildTimeoutCancellationTokenSource() => jsonRpcConfig.BuildTimeoutCancellationToken();

    private static bool IsValidatedPeer(Peer peer) => peer.InSession?.IsNetworkIdMatched == true ||
                                                      peer.OutSession?.IsNetworkIdMatched == true;

    private static ResultWrapper<bool>? TryParseAsNetworkNode(string enode, out NetworkNode? node)
    {
        try
        {
            node = new NetworkNode(enode);
            _ = new Node(node);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or SocketException or RlpReaderException or InvalidOperationException)
        {
            node = null;
            return ResultWrapper<bool>.Fail($"invalid enode: {ex.Message}", ErrorCodes.InvalidParams);
        }
    }

    private static ResultWrapper<bool>? TryParseAsEnode(string enode, out Enode? parsed)
    {
        try
        {
            parsed = new Enode(enode);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or SocketException)
        {
            parsed = null;
            return ResultWrapper<bool>.Fail($"invalid enode: {ex.Message}", ErrorCodes.InvalidParams);
        }
    }

    private static NodeInfo BuildStaticNodeInfo(IEnode enode, INetworkConfig networkConfig) =>
        new()
        {
            Name = ProductInfo.ClientId,
            Enode = enode.Info,
            Id = (enode.PublicKey?.Hash ?? Keccak.Zero).ToString(false),
            Ip = enode.HostIp.ToString(),
            ListenAddress = $"{Enode.FormatEnodeHost(enode.HostIp)}:{enode.Port}",
            Ports =
            {
                Discovery = networkConfig.DiscoveryPort,
                Listener = networkConfig.P2PPort
            }
        };

    private NodeInfo BuildNodeInfo()
    {
        NodeInfo nodeInfo = new()
        {
            Name = _staticNodeInfo.Name,
            Enode = _staticNodeInfo.Enode,
            Id = _staticNodeInfo.Id,
            Ip = _staticNodeInfo.Ip,
            ListenAddress = _staticNodeInfo.ListenAddress,
            Ports =
            {
                Discovery = _staticNodeInfo.Ports.Discovery,
                Listener = _staticNodeInfo.Ports.Listener
            }
        };

        // One read of the head, so its hash and total difficulty belong to the same block.
        Block? head = blockTree.Head;
        EthProtocolInfo eth = nodeInfo.Protocols[Protocol.Eth];
        eth.Difficulty = head is null ? 0 : blockTree.GetTotalDifficulty(head.Header) ?? 0;
        eth.NetworkId = blockTree.NetworkId;
        eth.ChainId = blockTree.ChainId;
        eth.HeadHash = head?.Hash;
        eth.GenesisHash = blockTree.GenesisHash;
        eth.Config = parameters;
        return nodeInfo;
    }

    private async Task<string?> GetEnr()
    {
        try
        {
            return (await nodeRecordProvider.GetCurrentAsync()).ToString();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
