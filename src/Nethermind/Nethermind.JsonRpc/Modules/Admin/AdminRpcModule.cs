// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.SkipList;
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
using Nethermind.Serialization.FluentRlp;
using Nethermind.JsonRpc.Exceptions;


namespace Nethermind.JsonRpc.Modules.Admin;

public class AdminRpcModule : IAdminRpcModule
{
    private readonly ChainParameters _parameters;
    private readonly IBlockTree _blockTree;
    private readonly IBlockInfoSkipList _blockInfoSkipList;
    private readonly INetworkConfig _networkConfig;
    private readonly IPeerPool _peerPool;
    private readonly IStaticNodesManager _staticNodesManager;
    private readonly IEnode _enode;
    private readonly string _dataDir;
    private readonly IStateReader _stateReader;
    // The node's static metadata, read once at construction; each call copies it into a result of its own.
    private readonly NodeInfo _staticNodeInfo;
    private readonly ITrustedNodesManager _trustedNodesManager;
    private readonly ISubscriptionManager _subscriptionManager;
    private readonly IJsonRpcConfig _jsonRpcConfig;
    private readonly IBlockProcessingPauseControl _blockProcessingPauseControl;
    private readonly INodeRecordProvider? _nodeRecordProvider;

    public AdminRpcModule(
        IBlockTree blockTree,
        IBlockInfoSkipList blockInfoSkipList,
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
        INodeRecordProvider? nodeRecordProvider = null)
    {
        _enode = enode ?? throw new ArgumentNullException(nameof(enode));
        _dataDir = dataDir ?? throw new ArgumentNullException(nameof(dataDir));
        _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
        _blockInfoSkipList = blockInfoSkipList;
        _peerPool = peerPool ?? throw new ArgumentNullException(nameof(peerPool));
        _networkConfig = networkConfig ?? throw new ArgumentNullException(nameof(networkConfig));
        _staticNodesManager = staticNodesManager ?? throw new ArgumentNullException(nameof(staticNodesManager));
        _stateReader = stateReader ?? throw new ArgumentNullException(nameof(stateReader));
        _parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        _trustedNodesManager = trustedNodesManager ?? throw new ArgumentNullException(nameof(trustedNodesManager));
        _subscriptionManager = subscriptionManager ?? throw new ArgumentNullException(nameof(subscriptionManager));
        _jsonRpcConfig = jsonRpcConfig ?? throw new ArgumentNullException(nameof(jsonRpcConfig));
        _blockProcessingPauseControl = blockProcessingPauseControl ?? throw new ArgumentNullException(nameof(blockProcessingPauseControl));
        _nodeRecordProvider = nodeRecordProvider;

        _staticNodeInfo = BuildStaticNodeInfo();
    }

    public ResultWrapper<bool> admin_pauseBlockProcessing()
    {
        _blockProcessingPauseControl.Pause();
        return ResultWrapper<bool>.Success(_blockProcessingPauseControl.IsPaused);
    }

    public ResultWrapper<bool> admin_resumeBlockProcessing()
    {
        _blockProcessingPauseControl.Resume();
        return ResultWrapper<bool>.Success(!_blockProcessingPauseControl.IsPaused);
    }

    public ResultWrapper<bool> admin_isBlockProcessingPaused() =>
        ResultWrapper<bool>.Success(_blockProcessingPauseControl.IsPaused);

    public async Task<ResultWrapper<bool>> admin_addPeer(string enode, bool persistent = false)
    {
        if (TryParseAsNetworkNode(enode, out NetworkNode? networkNode) is { } error) return error;
        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();
        try
        {
            await _staticNodesManager.AddAsync(networkNode!, updateFile: persistent, timeout.Token);
        }
        finally
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
        }
        return ResultWrapper<bool>.Success(true);
    }

    public async Task<ResultWrapper<bool>> admin_removePeer(string enode, bool persistent = false)
    {
        if (TryParseAsNetworkNode(enode, out NetworkNode? networkNode) is { } error) return error;
        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();

        try
        {
            await _staticNodesManager.RemoveAsync(networkNode!, updateFile: persistent, timeout.Token);
        }
        finally
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
            _peerPool.TryRemove(networkNode!.NodeId, out _);
        }
        return ResultWrapper<bool>.Success(true);
    }

    public async Task<ResultWrapper<bool>> admin_addTrustedPeer(string enode, bool persistent = false)
    {
        if (TryParseAsEnode(enode, out Enode? enodeObj) is { } error) return error;

        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();

        try
        {
            await _trustedNodesManager.AddAsync(enodeObj!, updateFile: persistent, timeout.Token);
        }
        finally
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
            _peerPool.GetOrAdd(new NetworkNode(enodeObj!));
        }
        return ResultWrapper<bool>.Success(true);
    }

    public async Task<ResultWrapper<bool>> admin_removeTrustedPeer(string enode, bool persistent = false)
    {
        if (TryParseAsEnode(enode, out Enode? enodeObj) is { } error) return error;
        CancellationTokenSource timeout = BuildTimeoutCancellationTokenSource();
        try
        {
            await _trustedNodesManager.RemoveAsync(enodeObj!, updateFile: persistent, timeout.Token);
        }
        finally
        {
            JsonRpcConfigExtension.ReturnTimeoutCancellationToken(timeout);
        }
        return ResultWrapper<bool>.Success(true);
    }

    public ResultWrapper<PeerInfo[]> admin_peers(bool includeDetails = false)
    {
        PeerInfo[] validatedPeers = _peerPool.ActivePeers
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

    public ResultWrapper<string> admin_dataDir() => ResultWrapper<string>.Success(_dataDir);

    public ResultWrapper<bool> admin_setSolc() => ResultWrapper<bool>.Success(true);

    public ResultWrapper<bool> admin_isStateRootAvailable(BlockParameter block)
    {
        BlockHeader? header = _blockTree.FindHeader(block);
        if (header is null)
        {
            return ResultWrapper<bool>.Fail("Unable to find block. Unable to know state root to verify.");
        }

        return ResultWrapper<bool>.Success(_stateReader.HasStateForBlock(header!));
    }

    public ResultWrapper<string> admin_subscribe(string subscriptionName, string? args = null)
    {
        if (Subscription.ValidateArgs(args) is { } failure) return failure;

        try
        {
            ResultWrapper<string> successfulResult = ResultWrapper<string>.Success(_subscriptionManager.AddSubscription(Context.DuplexClient, subscriptionName, args));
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
        bool unsubscribed = _subscriptionManager.RemoveSubscription(Context.DuplexClient, subscriptionId);
        return unsubscribed
            ? ResultWrapper<bool>.Success(true)
            : ResultWrapper<bool>.Fail(ErrorMessages.SubscriptionNotFound, ErrorCodes.ResourceNotFound, isTemporary: true);
    }

    public JsonRpcContext Context { get; set; }

    private CancellationTokenSource BuildTimeoutCancellationTokenSource() => _jsonRpcConfig.BuildTimeoutCancellationToken();

    private static bool IsValidatedPeer(Peer peer) => peer.InSession?.IsNetworkIdMatched == true ||
                                                      peer.OutSession?.IsNetworkIdMatched == true;

    private static ResultWrapper<bool>? TryParseAsNetworkNode(string enode, out NetworkNode? node)
    {
        try
        {
            node = new NetworkNode(enode);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or SocketException or RlpReaderException)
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

    private NodeInfo BuildStaticNodeInfo() =>
        new()
        {
            Name = ProductInfo.ClientId,
            Enode = _enode.Info,
            Id = (_enode.PublicKey?.Hash ?? Keccak.Zero).ToString(false),
            Ip = _enode.HostIp?.ToString(),
            ListenAddress = $"{Enode.FormatEnodeHost(_enode.HostIp)}:{_enode.Port}",
            Ports =
            {
                Discovery = _networkConfig.DiscoveryPort,
                Listener = _networkConfig.P2PPort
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
        Block? head = _blockTree.Head;
        EthProtocolInfo eth = nodeInfo.Protocols[Protocol.Eth];
        eth.Difficulty = head is null ? 0 : _blockInfoSkipList.GetTotalDifficulty(head.Header) ?? 0;
        eth.NetworkId = _blockTree.NetworkId;
        eth.ChainId = _blockTree.ChainId;
        eth.HeadHash = head?.Hash;
        eth.GenesisHash = _blockTree.GenesisHash;
        eth.Config = _parameters;
        return nodeInfo;
    }

    private async Task<string?> GetEnr()
    {
        if (_nodeRecordProvider is null)
        {
            return null;
        }

        try
        {
            return (await _nodeRecordProvider.GetCurrentAsync()).ToString();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
