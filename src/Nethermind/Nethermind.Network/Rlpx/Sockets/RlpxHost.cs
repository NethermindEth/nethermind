// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Extensions;
using Nethermind.Core.ServiceStopper;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.Rlpx.Handshake;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Rlpx.Sockets;

/// <summary>
/// An RLPx host on sockets and System.IO.Pipelines.
/// </summary>
/// <remarks>
/// It takes its dial, filter and session policy from <see cref="RlpxDialPolicy"/> and <see cref="RlpxSessionTracker"/>,
/// and owns only the transport: the listener, the dials and the connections.
/// </remarks>
public sealed class RlpxHost : IRlpxHost, IStoppableService
{
    private const int ListenBacklog = 100;
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(100);

    // A dial still has a deadline when ConnectTimeoutMs is not positive.
    private static readonly TimeSpan ZeroConnectTimeoutDeadline = TimeSpan.FromSeconds(2);

    private readonly IMessageSerializationService _serializationService;
    private readonly IHandshakeService _handshakeService;
    private readonly IDisconnectsAnalyzer _disconnectsAnalyzer;
    private readonly ILogManager _logManager;
    private readonly ILogger _logger;
    private readonly NetworkListenerState _listenerState;
    private readonly IChannelFactory? _channelFactory;
    private readonly RlpxDialPolicy _dialPolicy;
    private readonly RlpxSessionTracker _sessions;
    private readonly Func<Node, CancellationToken, Task<bool>> _tryConnect;
    private readonly TimeSpan _sendLatency;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _shutdownCloseTimeout;
    private readonly int _processingThreadCount;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lazy<Task> _shutdownTask;
    private readonly TaskCompletionSource _listenerClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Guards the shutdown flag, the connections, the pending dials and the inbound admissions, so that shutdown sees every one of them.
    private readonly Lock _lock = new();
    private readonly HashSet<SocketRlpxConnection> _connections = [];
    private readonly HashSet<Task> _pendingDials = [];
    private readonly HashSet<Task> _admissionReleases = [];
    private bool _shuttingDown;

    private RlpxProcessingThreads? _processingThreads;
    private IStreamListener? _listener;
    private Task _acceptLoop = Task.CompletedTask;
    private bool _isInitialized;

    /// <summary>Creates the transport host using the peer address policy shared for <paramref name="ipResolver"/>.</summary>
    public RlpxHost(
        IMessageSerializationService serializationService,
        IHandshakeService handshakeService,
        ISessionMonitor sessionMonitor,
        IDisconnectsAnalyzer disconnectsAnalyzer,
        INetworkConfig networkConfig,
        IIPResolver ipResolver,
        IPrivilegedIpProvider privilegedIpProvider,
        ILogManager logManager,
        NetworkListenerState listenerState,
        IChannelFactory? channelFactory = null)
        : this(PeerAddressPolicy.GetShared(ipResolver, logManager), serializationService, handshakeService, sessionMonitor,
            disconnectsAnalyzer, networkConfig, ipResolver, privilegedIpProvider, logManager, listenerState, channelFactory)
    {
    }

    public RlpxHost(
        PeerAddressPolicy addressPolicy,
        IMessageSerializationService serializationService,
        IHandshakeService handshakeService,
        ISessionMonitor sessionMonitor,
        IDisconnectsAnalyzer disconnectsAnalyzer,
        INetworkConfig networkConfig,
        IIPResolver ipResolver,
        IPrivilegedIpProvider privilegedIpProvider,
        ILogManager logManager,
        NetworkListenerState listenerState,
        IChannelFactory? channelFactory = null)
    {
        ArgumentNullException.ThrowIfNull(addressPolicy);
        ArgumentNullException.ThrowIfNull(serializationService);
        ArgumentNullException.ThrowIfNull(handshakeService);
        ArgumentNullException.ThrowIfNull(sessionMonitor);
        ArgumentNullException.ThrowIfNull(disconnectsAnalyzer);
        ArgumentNullException.ThrowIfNull(networkConfig);
        ArgumentNullException.ThrowIfNull(logManager);

        _serializationService = serializationService;
        _handshakeService = handshakeService;
        _disconnectsAnalyzer = disconnectsAnalyzer;
        _logManager = logManager;
        _logger = logManager.GetClassLogger<RlpxHost>();
        _listenerState = listenerState;
        _channelFactory = channelFactory;
        SessionMonitor = sessionMonitor;
        LocalPort = networkConfig.P2PPort;
        // The peer filter needs the resolved external address before it can accept connections.
        IIPResolver.NethermindIp ips = ipResolver.Resolve().SafeGetResult();
        _sendLatency = TimeSpan.FromMilliseconds(networkConfig.SimulateSendLatencyMs);
        _connectTimeout = networkConfig.ConnectTimeoutMs > 0 ? TimeSpan.FromMilliseconds(networkConfig.ConnectTimeoutMs) : ZeroConnectTimeoutDeadline;
        _shutdownCloseTimeout = TimeSpan.FromMilliseconds(networkConfig.RlpxHostShutdownCloseTimeoutMs);
        _processingThreadCount = networkConfig.ProcessingThreadCount;
        _tryConnect = TryConnect;
        _shutdownTask = new Lazy<Task>(ShutdownAsync);
        _dialPolicy = new RlpxDialPolicy(networkConfig, ips, privilegedIpProvider, addressPolicy, listenerState, _logger);
        _sessions = new RlpxSessionTracker(this, sessionMonitor, _dialPolicy, _logger, () => _shutdown.Token);
    }

    public int LocalPort { get; }

    public ISessionMonitor SessionMonitor { get; }

    public event EventHandler<SessionEventArgs> SessionCreated
    {
        add => _sessions.SessionCreated += value;
        remove => _sessions.SessionCreated -= value;
    }

    public event SessionDisconnectedEventHandler SessionDisconnected
    {
        add => _sessions.SessionDisconnected += value;
        remove => _sessions.SessionDisconnected -= value;
    }

    /// <summary>Gets the endpoint the listener is bound to, once initialized.</summary>
    internal IPEndPoint? ListenerEndPoint => _listener?.LocalEndpoint;

    /// <summary>Gets the time a dial waits for the socket to connect.</summary>
    internal TimeSpan ConnectTimeout => _connectTimeout;

    internal int ConnectionCount
    {
        get
        {
            lock (_lock)
            {
                return _connections.Count;
            }
        }
    }

    /// <summary>Gets the number of inbound connections holding a pending slot until their peer authenticates.</summary>
    internal int PendingInboundConnections => _dialPolicy.PendingInboundConnections;

    public bool ShouldContact(IPAddress ip, bool exactOnly = false) => _dialPolicy.ShouldContact(ip, exactOnly, _sessions);

    /// <inheritdoc/>
    public bool IsEndpointRejected(Node node) => _dialPolicy.IsEndpointRejected(node);

    public async Task Init()
    {
        if (_isInitialized)
        {
            ThrowAlreadyInitialized();
        }

        _isInitialized = true;
        RlpxProcessingThreads processingThreads = new(_processingThreadCount, _logger);
        IStreamListener? listener = null;
        IPEndPoint? endpoint;
        try
        {
            listener = await RlpxListener.BindAsync(_listenerState, LocalPort, _logger, nameof(RlpxHost), Bind);
            // Read before the listener is published, after which a shutdown may dispose it.
            endpoint = listener.LocalEndpoint;
        }
        catch (Exception ex)
        {
            _logger.Error($"{nameof(Init)} failed.", ex);
            if (listener is not null) DisposeUnused(listener);
            await processingThreads.StopAsync();
            throw;
        }

        // A shutdown that started meanwhile has already looked for the listener, so it is closed here instead.
        bool shuttingDown;
        lock (_lock)
        {
            shuttingDown = _shuttingDown;
            if (!shuttingDown)
            {
                // Dials need the threads, so a host that failed to initialize never dials.
                _processingThreads = processingThreads;
                _listener = listener;
                _acceptLoop = Task.Run(() => AcceptLoopAsync(listener));
            }
        }

        if (shuttingDown)
        {
            DisposeUnused(listener);
            await processingThreads.StopAsync();
            return;
        }

        if (endpoint is not null)
        {
            _ = _listenerState.TrackRlpxAddress(endpoint.Address, _listenerClosed.Task);
        }
    }

    private Task<IStreamListener> Bind(IPAddress address)
    {
        IStreamListener listener = _channelFactory?.CreateStreamListener() ?? new TcpStreamListener(RlpxListener.CreateSocket(address));
        try
        {
            NetworkHelper.HandlePortTakenError(() =>
            {
                listener.Listen(new IPEndPoint(address, LocalPort), ListenBacklog);
                return listener;
            }, LocalPort);
            return Task.FromResult(listener);
        }
        catch
        {
            DisposeUnused(listener);
            throw;
        }
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowAlreadyInitialized()
        => throw new InvalidOperationException($"{nameof(RlpxHost)} already initialized.");

    private async Task AcceptLoopAsync(IStreamListener listener)
    {
        try
        {
            while (true)
            {
                IStreamSocket socket;
                try
                {
                    socket = await listener.AcceptAsync(_shutdown.Token);
                }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException || _shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException e)
                {
                    if (_logger.IsDebug) _logger.Debug($"Failed to accept an RLPx connection: {e.Message}");
                    // A peer resetting before it is accepted is routine; other errors may persist, so they don't spin the loop.
                    if (e.SocketErrorCode != SocketError.ConnectionReset && !await PauseAcceptingAsync())
                    {
                        return;
                    }

                    continue;
                }

                Accept(socket);
            }
        }
        catch (Exception e)
        {
            // A listener or connection from a channel factory may fail in other ways; the host still shuts down cleanly.
            if (_logger.IsError) _logger.Error("Stopped accepting RLPx connections after the listener failed", e);
        }
        finally
        {
            // Connections would otherwise keep queueing on a port that nobody accepts from.
            ReleaseListener();
            _listenerClosed.TrySetResult();
        }
    }

    /// <summary>Disposes the listener unless the accept loop or the shutdown already took it.</summary>
    private void ReleaseListener()
    {
        IStreamListener? listener;
        lock (_lock)
        {
            listener = _listener;
            _listener = null;
        }

        try
        {
            listener?.Dispose();
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("Failed to close the RLPx listener", e);
        }
    }

    /// <returns><see langword="false"/> if the host shut down meanwhile.</returns>
    private async Task<bool> PauseAcceptingAsync()
    {
        try
        {
            await Task.Delay(AcceptRetryDelay, _shutdown.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void Accept(IStreamSocket socket)
    {
        SocketRlpxConnection? connection = null;
        PendingInboundAdmission? admission = null;
        try
        {
            IPEndPoint remote = socket.RemoteEndpoint!;
            connection = CreateConnection(socket, HandshakeRole.Recipient);
            IPAddress remoteIp = remote.Address.NormalizeMappedIPv4();
            Session session = new(LocalPort, connection, _disconnectsAnalyzer, _logManager)
            {
                RemoteHost = remoteIp.ToString(),
                RemotePort = remote.Port
            };

            if (!TryTrack(connection))
            {
                return;
            }

            Metrics.IncomingConnections++;
            if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| Initializing {session:hide} channel");

            admission = _dialPolicy.TryAdmitInbound(session, connection.Closed, remoteIp, _sessions);
            if (admission is null)
            {
                Untrack(connection);
                _ = connection.DisconnectAsync();
                return;
            }

            TrackAdmission(admission.ConnectionClosed);
            connection.InboundAdmission = () => _dialPolicy.AcceptsAuthenticatedInbound(session, remoteIp, _sessions);
            StartSession(socket, connection, session);
        }
        catch (Exception e)
        {
            // A failure closes only this connection, so the accept loop keeps running.
            // A peer that left before its endpoint was read is routine.
            bool peerLeft = connection is null && e is (SocketException or ObjectDisposedException);
            if (!peerLeft && _logger.IsError) _logger.Error("Failed to set up an inbound RLPx connection", e);
            if (connection is null)
            {
                DisposeUnused(socket);
                return;
            }

            admission?.Release();
            Untrack(connection);
            _ = connection.DisconnectAsync();
        }
    }

    /// <summary>Disposes a listener or socket that was never put to use, without letting a disposal error escape.</summary>
    private void DisposeUnused(IDisposable resource)
    {
        try
        {
            resource.Dispose();
        }
        catch (Exception e)
        {
            if (_logger.IsDebug) _logger.Debug($"Failed to dispose an unused RLPx listener or socket: {e}");
        }
    }

    public Task<bool> ConnectAsync(Node node, CancellationToken cancellationToken = default)
    {
        // Registered before the dial starts and completed only after the returned task has, so a shutdown that waits
        // for the pending dials returns after the caller can see their results.
        TaskCompletionSource pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _pendingDials.Add(pending.Task);
        }

        Task<bool> dial = _dialPolicy.ConnectAsync(node, _tryConnect, cancellationToken);
        _ = dial.ContinueWith(_ =>
        {
            lock (_lock)
            {
                _pendingDials.Remove(pending.Task);
            }

            pending.TrySetResult();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return dial;
    }

    private async Task<bool> TryConnect(Node node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_shuttingDown || _processingThreads is null)
            {
                return false;
            }
        }

        IStreamSocket socket = _channelFactory?.CreateStreamSocket()
            ?? new TcpStreamSocket(new Socket(node.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp));
        SocketRlpxConnection connection = CreateConnection(socket, HandshakeRole.Initiator);
        // Constructed before connecting, which starts its pong window.
        Session session = new(LocalPort, node, connection, _disconnectsAnalyzer, _logManager);

        using CancellationTokenSource connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        connectCancellation.CancelAfter(_connectTimeout);
        try
        {
            await socket.ConnectAsync(node.Address, connectCancellation.Token);
        }
        catch (Exception e)
        {
            _ = connection.DisconnectAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (e is OperationCanceledException)
            {
                if (_logger.IsTrace) TraceConnectionTimedOut(node);
            }
            else
            {
                if (_logger.IsTrace) TraceConnectionFailure(node, e);
            }

            return false;
        }

        // A connection that completes after its deadline was canceled above, so activation has no race to lose.
        if (!TryTrack(connection))
        {
            return false;
        }

        Metrics.OutgoingConnections++;
        if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| Initializing {session:hide} channel");
        StartSession(socket, connection, session);
        if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} OUT connected");
        return true;
    }

    private SocketRlpxConnection CreateConnection(IStreamSocket socket, HandshakeRole role)
        => new(
            socket,
            role,
            _handshakeService,
            _serializationService,
            _processingThreads!.Next(),
            _logManager,
            _sendLatency,
            Frame.DefaultMaxInboundFrameSize);

    /// <summary>Tracks a connection until its loops finish, or closes it if the host is shutting down.</summary>
    private bool TryTrack(SocketRlpxConnection connection)
    {
        lock (_lock)
        {
            if (!_shuttingDown)
            {
                _connections.Add(connection);
                return true;
            }
        }

        _ = connection.DisconnectAsync();
        return false;
    }

    private void Untrack(SocketRlpxConnection connection)
    {
        lock (_lock)
        {
            _connections.Remove(connection);
        }
    }

    /// <remarks>
    /// The connection's close completes its continuations on the thread pool, so shutdown waits for the admission to
    /// return its slot there rather than returning while the slot is still held.
    /// </remarks>
    private void TrackAdmission(Task connectionClosed)
    {
        lock (_lock)
        {
            _admissionReleases.Add(connectionClosed);
        }

        _ = connectionClosed.ContinueWith(
            static (task, state) =>
            {
                RlpxHost host = (RlpxHost)state!;
                lock (host._lock)
                {
                    host._admissionReleases.Remove(task);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void StartSession(IStreamSocket socket, SocketRlpxConnection connection, Session session)
    {
        if (socket is TcpStreamSocket tcp)
        {
            SetSocketOption(tcp.Socket, SocketOptionLevel.Tcp, SocketOptionName.NoDelay);
            SetSocketOption(tcp.Socket, SocketOptionLevel.Socket, SocketOptionName.KeepAlive);
        }

        try
        {
            _sessions.Activate(session, connection.Closed);
        }
        catch (Exception e)
        {
            // A failing subscriber closes only this connection.
            if (_logger.IsError) _logger.Error($"Failed to activate {session:hide}", e);
            Untrack(connection);
            _ = connection.DisconnectAsync();
            return;
        }

        connection.Start(session);
        _ = connection.Completion.ContinueWith(
            static (_, state) =>
            {
                (RlpxHost host, SocketRlpxConnection connection) = ((RlpxHost, SocketRlpxConnection))state!;
                host.Untrack(connection);
            },
            (this, connection),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void SetSocketOption(Socket socket, SocketOptionLevel level, SocketOptionName name)
    {
        try
        {
            socket.SetSocketOption(level, name, true);
        }
        catch (Exception ex)
        {
            if (_logger.IsWarn) _logger.Warn($"Failed to set socket option {name}: {ex.Message:hide}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceConnectionTimedOut(Node node) =>
        _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} OUT connection timed out");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceConnectionFailure(Node node, Exception exception) =>
        _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} error when OUT connecting {exception:hide}");

    Task IStoppableService.StopAsync() => Shutdown();

    string IStoppableService.Description => "rlpx host";

    /// <remarks>Every call returns the first call's task, so a later caller also waits for the shutdown to finish.</remarks>
    public Task Shutdown() => _shutdownTask.Value;

    private async Task ShutdownAsync()
    {
        Task[] dials;
        Task acceptLoop;
        lock (_lock)
        {
            _shuttingDown = true;
            dials = [.. _pendingDials];
            acceptLoop = _acceptLoop;
        }

        // Ends the accept loop and the pending dials, and the close delays of the sessions.
        _shutdown.Cancel();
        ReleaseListener();
        await acceptLoop;
        await Task.WhenAll(dials);
        if (_logger.IsDebug) _logger.Debug("Closed the RLPx listener");

        SocketRlpxConnection[] connections;
        lock (_lock)
        {
            connections = [.. _connections];
        }

        try
        {
            await Task.WhenAll(connections.Select(static c => c.DisconnectAsync())).WaitAsync(_shutdownCloseTimeout);
        }
        catch (Exception e)
        {
            if (_logger.IsDebug) _logger.Debug($"Closing peer channels on shutdown failed: {e.Message}");
        }

        // The connections' loops queue their last items before the processing threads finish theirs.
        Task stopping = StopConnectionsAndThreadsAsync(connections);
        TimeSpan warningDelay = _shutdownCloseTimeout * 3 + TimeSpan.FromSeconds(1);
        try
        {
            await stopping.WaitAsync(warningDelay);
        }
        catch (TimeoutException)
        {
            if (_logger.IsWarn) _logger.Warn($"RLPx connections have not stopped after {warningDelay.TotalSeconds} seconds. Waiting for them to stop.");
            await stopping;
        }

        // Every connection has closed by now, so each admission's slot is returned shortly.
        Task[] admissions;
        lock (_lock)
        {
            admissions = [.. _admissionReleases];
        }

        await Task.WhenAll(admissions);

        _sessions.DisconnectRemaining();

        if (_logger.IsInfo) _logger.Info("Local peer shutdown complete.. please wait for all components to close");
    }

    private async Task StopConnectionsAndThreadsAsync(SocketRlpxConnection[] connections)
    {
        try
        {
            await Task.WhenAll(connections.Select(static c => c.Completion));
        }
        catch (Exception e)
        {
            if (_logger.IsDebug) _logger.Debug($"An RLPx connection failed while stopping: {e.Message}");
        }

        if (_processingThreads is not null)
        {
            await _processingThreads.StopAsync();
        }
    }
}
