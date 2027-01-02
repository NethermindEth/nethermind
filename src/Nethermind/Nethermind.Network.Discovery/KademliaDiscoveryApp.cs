// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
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
    private readonly HashSet<Task> _lookups = [];
    private IKademliaNodeSource? _kademliaNodeSource;
    private IKademlia<PublicKey, Node>? _kademlia;
    private Task? _runningTask;
    private Task? _stopTask;
    private Task? _disposeTask;
    private readonly Lock _lifetimeLock = new();
    private int _channelActive;
    private int _initialized;
    private bool _activationStarted;

    protected ILogger Logger { get; } = logger;

    protected CancellationToken StoppingToken => _stopCts.Token;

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

        // Cancelling only asks the lookups to stop, and they send through the discovery socket until they do.
        Task[] lookups;
        lock (_lifetimeLock)
        {
            lookups = [.. _lookups];
        }

        // The consumer of a stream observes its failure.
        await Task.WhenAll(lookups).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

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
    /// <remarks>
    /// The stream also ends when this app stops. Stopping waits for the lookups of the stream, so that they do not
    /// outlive the discovery socket, but not for its consumer, which can hold a node for any time.
    /// </remarks>
    public IAsyncEnumerable<Node> DiscoverNodes(CancellationToken token)
        => DiscoverNodesUntilStopped(_kademliaNodeSource ?? throw new InvalidOperationException("Kademlia services were not initialized."), token);

    private async IAsyncEnumerable<Node> DiscoverNodesUntilStopped(IKademliaNodeSource nodeSource, [EnumeratorCancellation] CancellationToken token)
    {
        Channel<Node> channel = Channel.CreateBounded<Node>(1);
        if (!TryStartLookups(nodeSource, channel.Writer, token, out CancellationTokenSource? lookupCts, out Task? lookups)) yield break;

        using (lookupCts)
        {
            try
            {
                await foreach (Node node in channel.Reader.ReadAllAsync(token))
                {
                    yield return node;
                }
            }
            finally
            {
                await lookupCts.CancelAsync();
                try
                {
                    await lookups;
                }
                finally
                {
                    lock (_lifetimeLock)
                    {
                        _lookups.Remove(lookups);
                    }
                }
            }
        }
    }

    private bool TryStartLookups(
        IKademliaNodeSource nodeSource,
        ChannelWriter<Node> writer,
        CancellationToken token,
        [NotNullWhen(true)] out CancellationTokenSource? lookupCts,
        [NotNullWhen(true)] out Task? lookups)
    {
        lock (_lifetimeLock)
        {
            if (_stopTask is not null)
            {
                lookupCts = null;
                lookups = null;
                return false;
            }

            lookupCts = CancellationTokenSource.CreateLinkedTokenSource(token, _stopCts.Token);
            CancellationToken lookupToken = lookupCts.Token;
            lookups = Task.Run(() => RunLookupsAsync(nodeSource, writer, lookupToken), CancellationToken.None);
            _lookups.Add(lookups);
            return true;
        }
    }

    private static async Task RunLookupsAsync(IKademliaNodeSource nodeSource, ChannelWriter<Node> writer, CancellationToken token)
    {
        try
        {
            await foreach (Node node in nodeSource.DiscoverNodes(token))
            {
                await writer.WriteAsync(node, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            writer.Complete();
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
