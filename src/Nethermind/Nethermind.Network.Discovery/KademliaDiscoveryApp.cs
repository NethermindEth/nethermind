// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ServiceStopper;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery;

public abstract class KademliaDiscoveryApp(
    string description,
    INetworkConfig networkConfig,
    IIPResolver ipResolver,
    IProcessExitSource processExitSource,
    ILogger logger) : IDiscoveryApp, IAsyncDisposable
{
    private readonly string _description = description;
    private readonly INetworkConfig _networkConfig = networkConfig;
    private readonly IIPResolver _ipResolver = ipResolver;
    private readonly CancellationTokenSource _stopCts = CancellationTokenSource.CreateLinkedTokenSource(processExitSource.Token);
    private IKademliaNodeSource? _kademliaNodeSource;
    // Kept apart from _stopCts, whose Token cannot be read once a stop has disposed it.
    private CancellationToken _stopToken;
    private IKademlia<PublicKey, Node>? _kademlia;
    private Task? _runningTask;
    private Task? _stopTask;
    private Task? _disposeTask;
    private readonly Lock _lifetimeLock = new();
    private int _channelActive;
    private int _initialized;
    private bool _activationStarted;

    protected ILogger Logger { get; } = logger;

    protected IKademlia<PublicKey, Node> Kademlia => _kademlia ?? throw new InvalidOperationException("Kademlia services were not initialized.");

    public async Task StartAsync()
    {
        try
        {
            await Initialize(_stopCts.Token);
            Volatile.Write(ref _initialized, 1);
            TryStartActivation();
        }
        catch (Exception e)
        {
            Logger.Error($"Error during {_description} app start process", e);
            throw;
        }
    }

    public Task StopAsync()
    {
        lock (_lifetimeLock)
        {
            return _stopTask ??= StopAsyncInternal();
        }
    }

    private async Task StopAsyncInternal()
    {
        await _stopCts.CancelAsync();

        try
        {
            if (_runningTask is not null)
            {
                await _runningTask;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            if (Logger.IsError) Logger.Error($"Error in {_description} task", e);
        }

        try
        {
            await StopAsyncCore();
        }
        finally
        {
            _stopCts.Dispose();
        }

        if (Logger.IsInfo) Logger.Info($"{_description} shutdown complete. Please wait for all components to close");
    }

    string IStoppableService.Description => _description;

    /// <summary>
    /// Attaches the protocol to the bound discovery socket.
    /// </summary>
    /// <param name="socket">The socket shared by all discovery protocols.</param>
    /// <param name="forward">Passes a received datagram this protocol does not handle on to the next protocol.</param>
    internal abstract void InitializeChannel(IDatagramSocket socket, Action<PooledUdpReceiveResult> forward);

    /// <summary>
    /// Handles a datagram received on the discovery socket, taking ownership of it.
    /// </summary>
    internal abstract void Receive(PooledUdpReceiveResult datagram);

    public virtual void AddNodeToDiscovery(Node node) => Kademlia.AddOrRefresh(node);

    /// <inheritdoc/>
    /// <remarks>The stream also ends when this app stops, so that its lookups do not outlive the discovery socket.</remarks>
    public IAsyncEnumerable<Node> DiscoverNodes(CancellationToken token)
        => DiscoverNodesUntilStopped(_kademliaNodeSource ?? throw new InvalidOperationException("Kademlia services were not initialized."), token);

    private async IAsyncEnumerable<Node> DiscoverNodesUntilStopped(IKademliaNodeSource nodeSource, [EnumeratorCancellation] CancellationToken token)
    {
        using CancellationTokenSource lookupCts = CancellationTokenSource.CreateLinkedTokenSource(token, _stopToken);
        await using IAsyncEnumerator<Node> nodes = nodeSource.DiscoverNodes(lookupCts.Token).GetAsyncEnumerator(lookupCts.Token);
        while (true)
        {
            try
            {
                if (!await nodes.MoveNextAsync()) yield break;
            }
            catch (OperationCanceledException) when (_stopToken.IsCancellationRequested && !token.IsCancellationRequested)
            {
                yield break;
            }

            yield return nodes.Current;
        }
    }

    public event EventHandler<NodeEventArgs>? NodeRemoved;

    public ValueTask DisposeAsync()
    {
        lock (_lifetimeLock)
        {
            return new ValueTask(_disposeTask ??= DisposeAsyncInternal());
        }
    }

    private async Task DisposeAsyncInternal()
    {
        try
        {
            await StopAsync();
        }
        finally
        {
            if (_kademlia is not null)
            {
                _kademlia.OnNodeRemoved -= OnKademliaNodeRemoved;
            }

            await DisposeAsyncCore();
        }
    }

    protected void UseKademliaServices(IKademliaNodeSource kademliaNodeSource, IKademlia<PublicKey, Node> kademlia)
    {
        _stopToken = _stopCts.Token;
        _kademliaNodeSource = kademliaNodeSource;
        _kademlia = kademlia;
        _kademlia.OnNodeRemoved += OnKademliaNodeRemoved;
    }

    private protected static void PreserveDiscoveryState(Node replacement, Node current)
    {
        replacement.IsBootnode = current.IsBootnode;
        replacement.MergeEnrStateFrom(current);
    }

    protected virtual async Task Initialize(CancellationToken cancellationToken)
    {
        IIPResolver.NethermindIp ip = await _ipResolver.Resolve(cancellationToken);

        if (Logger.IsDebug) Logger.Debug($"Discovery    : udp://{ip.ExternalIp:hide}:{_networkConfig.DiscoveryPort}");

        ThisNodeInfo.AddInfo("Discovery    :", $"udp://{ip.ExternalIp}:{_networkConfig.DiscoveryPort}", sensitive: true);
    }

    protected void OnChannelActivated()
    {
        if (Logger.IsDebug) Logger.Debug("Activated discovery channel.");

        if (_stopCts.IsCancellationRequested)
        {
            return;
        }

        Volatile.Write(ref _channelActive, 1);
        TryStartActivation();
    }

    private void TryStartActivation()
    {
        lock (_lifetimeLock)
        {
            if (_stopTask is not null ||
                _stopCts.IsCancellationRequested ||
                Volatile.Read(ref _channelActive) == 0 ||
                Volatile.Read(ref _initialized) == 0 ||
                _activationStarted)
            {
                return;
            }

            _activationStarted = true;
            _runningTask = StartActivationAsync(_stopCts.Token);
        }
    }

    protected virtual Task StopAsyncCore() => Task.CompletedTask;

    protected virtual ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;

    protected abstract Task RunDiscoveryAsync(CancellationToken cancellationToken);

    private async Task StartActivationAsync(CancellationToken cancellationToken)
    {
        const string faultMessage = "Cannot activate channel.";

        try
        {
            await Task.Factory.StartNew(static state => ((KademliaDiscoveryApp)state!).ActivateAsync(), this, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            if (!cancellationToken.IsCancellationRequested && Logger.IsDebug) Logger.Debug($"{_description} App initialized.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (Logger.IsInfo) Logger.Info(faultMessage);
            throw;
        }
    }

    private Task ActivateAsync() => ActivateAsync(_stopCts.Token);

    private async Task ActivateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunDiscoveryAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (Logger.IsInfo) Logger.Info($"{_description} App stopped");
        }
        catch (Exception e)
        {
            Logger.DebugError($"Error during {_description} initialization", e);
        }
    }

    private void OnKademliaNodeRemoved(object? sender, Node node) => NodeRemoved?.Invoke(sender, new NodeEventArgs(node));
}
