// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Common.Concurrency;
using DotNetty.Common.Internal.Logging;
using DotNetty.Handlers.Logging;
using DotNetty.Transport.Bootstrapping;
using DotNetty.Transport.Channels;
using DotNetty.Transport.Channels.Sockets;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Core.ServiceStopper;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.Rlpx.Handshake;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats.Model;
using LogLevel = DotNetty.Handlers.Logging.LogLevel;

namespace Nethermind.Network.Rlpx
{
    public class RlpxHost : IRlpxHost, IStoppableService
    {
        private IChannel? _bootstrapChannel;
        private IEventLoopGroup? _bossGroup;
        private IEventLoopGroup? _workerGroup;

        private bool _isInitialized;
        public int LocalPort { get; }
        private readonly IHandshakeService _handshakeService;
        private readonly IMessageSerializationService _serializationService;
        private readonly ILogManager _logManager;
        private readonly ILogger _logger;
        private readonly ISessionMonitor _sessionMonitor;
        private readonly IDisconnectsAnalyzer _disconnectsAnalyzer;
        private readonly IEventExecutorGroup _group;
        private readonly TimeSpan _sendLatency;
        private readonly TimeSpan _connectTimeout;
        private readonly IChannelFactory? _channelFactory;
        private readonly Func<IChannel> _createClientChannel;
        private readonly Action<Task<IChannel>, object?> _disconnectConnectedChannel;
        private readonly Func<Node, CancellationToken, Task<bool>> _tryConnect;
        private readonly RlpxDialPolicy _dialPolicy;
        private readonly RlpxSessionTracker _sessions;
        private readonly NetworkListenerState _listenerState;
        private readonly ConcurrentDictionary<IChannel, byte> _activeChannels = new();
        private readonly Lock _activeChannelsLock = new();
        private bool _closingActiveChannels;
        private readonly TaskCompletionSource<bool> _activeChannelsClosing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<Task, object?> _untrackChannel;
        private readonly TimeSpan _shutdownQuietPeriod;
        private readonly TimeSpan _shutdownCloseTimeout;
        private CancellationTokenSource? _shutdownCts = new();
        private readonly Lock _dialLock = new();

        internal int PendingInboundConnections => _dialPolicy.PendingInboundConnections;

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

        /// <summary>Creates the transport host using the shared peer address policy.</summary>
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

            int networkProcessingThread = networkConfig.ProcessingThreadCount;
            if (networkProcessingThread <= 1)
            {
                _group = new SingleThreadEventLoop();
            }
            else
            {
                _group = new MultithreadEventLoopGroup(networkProcessingThread);
            }
            _serializationService = serializationService;
            _logManager = logManager;
            _logger = logManager.GetClassLogger<RlpxHost>();
            _sessionMonitor = sessionMonitor;
            _disconnectsAnalyzer = disconnectsAnalyzer;
            _handshakeService = handshakeService;
            _listenerState = listenerState;
            LocalPort = networkConfig.P2PPort;
            // The peer filter needs the resolved external address before it can accept connections.
            IIPResolver.NethermindIp ips = ipResolver.Resolve().SafeGetResult();
            _sendLatency = TimeSpan.FromMilliseconds(networkConfig.SimulateSendLatencyMs);
            _connectTimeout = TimeSpan.FromMilliseconds(networkConfig.ConnectTimeoutMs);
            _channelFactory = channelFactory;
            _createClientChannel = CreateClientChannel;
            _disconnectConnectedChannel = DisconnectConnectedChannel;
            _tryConnect = TryConnect;
            _untrackChannel = UntrackChannel;
            _shutdownQuietPeriod = TimeSpan.FromMilliseconds(Math.Min(networkConfig.RlpxHostShutdownCloseTimeoutMs, 100));
            _shutdownCloseTimeout = TimeSpan.FromMilliseconds(networkConfig.RlpxHostShutdownCloseTimeoutMs);
            _dialPolicy = new RlpxDialPolicy(networkConfig, ips, privilegedIpProvider, addressPolicy, listenerState, _logger);
            _sessions = new RlpxSessionTracker(this, sessionMonitor, _dialPolicy, _logger, () => _shutdownCts?.Token ?? CancellationToken.None);
        }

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

            try
            {
                // Default is LogicalCoreCount * 2
                // - so with two groups and 32 logical cores, we would have 128 threads
                // Max at 8 threads per group for 16 threads total
                // Min of 2 threads per group for 4 threads total
                int threads = Math.Clamp(Environment.ProcessorCount / 2, min: 2, max: 8);
                _bossGroup = new MultithreadEventLoopGroup(threads);
                _workerGroup = new MultithreadEventLoopGroup(threads);

                _bootstrapChannel = await BindListenerAsync();
            }
            catch (Exception ex)
            {
                _logger.Error($"{nameof(Init)} failed.", ex);
                // Replacing to prevent double dispose which hangs
                IEventLoopGroup? bossGroup = Interlocked.Exchange(ref _bossGroup, null);
                IEventLoopGroup? workerGroup = Interlocked.Exchange(ref _workerGroup, null);
                await Task.WhenAll(
                    bossGroup?.ShutdownGracefullyAsync(_shutdownQuietPeriod, _shutdownCloseTimeout) ?? Task.CompletedTask,
                    workerGroup?.ShutdownGracefullyAsync(_shutdownQuietPeriod, _shutdownCloseTimeout) ?? Task.CompletedTask,
                    _group.ShutdownGracefullyAsync(_shutdownQuietPeriod, _shutdownCloseTimeout));
                throw;
            }
        }

        private Task<IChannel> BindListenerAsync() => RlpxListener.BindAsync(_listenerState, LocalPort, _logger, nameof(RlpxHost), BindAsync);

        private async Task<IChannel> BindAsync(IPAddress address)
        {
            IServerChannel? createdChannel = null;
            ServerBootstrap bootstrap = CreateServerBootstrap(() => createdChannel = CreateServerChannel(address));
            try
            {
                IChannel channel = await NetworkHelper.HandlePortTakenError(() => bootstrap.BindAsync(address, LocalPort), LocalPort);
                IPEndPoint? endpoint = channel.TryGetLocalIPEndpoint();
                if (endpoint is not null)
                {
                    _ = _listenerState.TrackRlpxAddress(endpoint.Address, channel.CloseCompletion);
                }

                return channel;
            }
            catch
            {
                await createdChannel.CloseFailedBindAsync(_logger, nameof(RlpxHost));
                throw;
            }
        }

        private ServerBootstrap CreateServerBootstrap(Func<IServerChannel> channelFactory)
            => new ServerBootstrap()
                .Group(_bossGroup, _workerGroup)
                .ChannelFactory(channelFactory)
                .Option(ChannelOption.Allocator, NethermindBuffers.RlpxAllocator)
                .Option(ChannelOption.SoBacklog, 100)
                .ChildOption(ChannelOption.Allocator, NethermindBuffers.RlpxAllocator)
                .ChildOption(ChannelOption.WriteBufferHighWaterMark, (int)3.MB)
                .ChildOption(ChannelOption.WriteBufferLowWaterMark, (int)1.MB)
                .Handler(new LoggingHandler("BOSS", LogLevel.TRACE))
                .ChildHandler(new InboundChannelInitializer(this));

        [DoesNotReturn, StackTraceHidden]
        private static void ThrowAlreadyInitialized()
            => throw new InvalidOperationException($"{nameof(RlpxHost)} already initialized.");

        private IServerChannel CreateServerChannel(IPAddress address)
        {
            if (_channelFactory is not null)
            {
                return _channelFactory.CreateServer();
            }

            return new TcpServerSocketChannel(RlpxListener.CreateSocket(address));
        }

        private IChannel CreateClientChannel()
            => _channelFactory?.CreateClient() ?? new TcpSocketChannel();

        public Task<bool> ConnectAsync(Node node, CancellationToken cancellationToken = default)
            => _dialPolicy.ConnectAsync(node, _tryConnect, cancellationToken);

        private async Task<bool> TryConnect(Node node, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectionAttempt attempt = new();
            Bootstrap clientBootstrap = new();
            clientBootstrap
                .Group(_workerGroup)
                .ChannelFactory(_createClientChannel)
                .Option(ChannelOption.Allocator, NethermindBuffers.RlpxAllocator)
                .Option(ChannelOption.WriteBufferHighWaterMark, (int)3.MB)
                .Option(ChannelOption.WriteBufferLowWaterMark, (int)1.MB)
                .Option(ChannelOption.MessageSizeEstimator, DefaultMessageSizeEstimator.Default)
                .Option(ChannelOption.ConnectTimeout, _connectTimeout);
            clientBootstrap.Handler(new OutboundChannelInitializer(this, node, attempt));

            Task<IChannel> connectTask;
            // Stoppables stop in parallel, so the peer manager can still dial during Shutdown. ConnectAsync queues the
            // channel registration synchronously, so under the lock a dial either reaches the worker group before
            // Shutdown starts closing it or is skipped.
            lock (_dialLock)
            {
                if (_shutdownCts is null) return false;
                connectTask = clientBootstrap.ConnectAsync(node.Address);
            }

            using CancellationTokenSource delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task firstTask = await Task.WhenAny(connectTask, Task.Delay(_connectTimeout.Add(TimeSpan.FromSeconds(2)), delayCancellation.Token));
            if (firstTask != connectTask)
            {
                bool abandoned = attempt.TryAbandon();
                if (_logger.IsTrace) TraceConnectionTimedOut(node);
                if (!abandoned)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        DisconnectWhenConnected(connectTask);
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    await connectTask;
                    return true;
                }

                DisconnectWhenConnected(connectTask);
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            delayCancellation.Cancel();
            if (connectTask.IsCanceled)
            {
                if (!attempt.TryAbandon())
                {
                    return true;
                }

                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            if (connectTask.IsFaulted)
            {
                if (!attempt.TryAbandon())
                {
                    return true;
                }

                if (_logger.IsTrace) TraceConnectionFailure(node, connectTask.Exception!);
                return false;
            }

            if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} OUT connected");
            return true;
        }

        private void DisconnectWhenConnected(Task<IChannel> connectTask) =>
            _ = connectTask.ContinueWith(
                _disconnectConnectedChannel,
                null,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceConnectionTimedOut(Node node) =>
            _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} OUT connection timed out");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceConnectionFailure(Node node, Exception exception) =>
            _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} error when OUT connecting {exception:hide}");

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

        internal void TrackSessionActivity(Session session) => _sessions.Track(session);

        /// <summary>Closes an inbound connection whose authenticated source the dial policy does not accept.</summary>
        private bool ShouldRejectInbound(ISession session, IChannel channel, IPAddress inboundRemoteIp)
        {
            if (_dialPolicy.AcceptsAuthenticatedInbound(session, inboundRemoteIp, _sessions))
            {
                return false;
            }

            _ = channel.CloseAsync();
            return true;
        }

        private bool TrackChannel(IChannel channel)
        {
            bool closing;
            lock (_activeChannelsLock)
            {
                _activeChannels.TryAdd(channel, 0);
                closing = _closingActiveChannels;
            }

            _ = channel.CloseCompletion.ContinueWith(_untrackChannel, channel, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (!closing)
            {
                return false;
            }

            _ = channel.CloseAsync();
            return true;
        }

        private void UntrackChannel(Task _, object? state) => _activeChannels.TryRemove((IChannel)state!, out byte _);

        private async Task CloseActiveChannelsAsync()
        {
            using ArrayPoolList<IChannel> channels = new(_activeChannels.Count);
            lock (_activeChannelsLock)
            {
                _closingActiveChannels = true;
                foreach (KeyValuePair<IChannel, byte> entry in _activeChannels)
                {
                    channels.Add(entry.Key);
                }
            }

            _activeChannelsClosing.TrySetResult(true);

            Task[] closing = new Task[channels.Count];
            for (int i = 0; i < closing.Length; i++)
            {
                closing[i] = channels[i].CloseAsync();
            }

            try
            {
                await Task.WhenAll(closing).WaitAsync(_shutdownCloseTimeout);
            }
            catch (Exception e)
            {
                if (_logger.IsDebug) _logger.Debug($"Closing peer channels on shutdown failed: {e.Message}");
            }
        }

        private async Task CloseChannelsAndEventLoopsAsync()
        {
            await CloseActiveChannelsAsync();
            await Task.WhenAll(
                _bossGroup is not null ? _bossGroup.ShutdownGracefullyAsync(_shutdownQuietPeriod, _shutdownCloseTimeout) : Task.CompletedTask,
                _workerGroup is not null ? _workerGroup.ShutdownGracefullyAsync(_shutdownCloseTimeout, _shutdownCloseTimeout) : Task.CompletedTask,
                _group.ShutdownGracefullyAsync(_shutdownQuietPeriod, _shutdownCloseTimeout));
        }

        private void InitializeChannel(IChannel channel, Session session, IPAddress inboundRemoteIp)
        {
            if (TrackChannel(channel))
            {
                return;
            }

            Metrics.IncomingConnections++;
            if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| Initializing {session:hide} channel");

            PendingInboundAdmission? admission = TryAdmitInbound(channel, session, inboundRemoteIp);
            if (admission is null)
            {
                _ = channel.CloseAsync();
                return;
            }

            try
            {
                SetTcpSocketOptions(channel);
                ActivateSession(channel, session);
                AddHandshakeHandlers(channel, session, HandshakeRole.Recipient, inboundRemoteIp);
            }
            catch
            {
                admission.Release();
                throw;
            }
        }

        internal PendingInboundAdmission? TryAdmitInbound(IChannel channel, Session session, IPAddress inboundRemoteIp)
            => _dialPolicy.TryAdmitInbound(session, channel.CloseCompletion, inboundRemoteIp, _sessions);

        private void InitializeOutboundChannel(IChannel channel, Session session, ConnectionAttempt attempt)
        {
            if (TrackChannel(channel))
            {
                return;
            }

            if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| Initializing {session:hide} channel");
            SetTcpSocketOptions(channel);
            channel.Pipeline.AddLast("out-session-activation", new OutboundSessionActivationHandler(this, session, attempt));
            AddHandshakeHandlers(channel, session, HandshakeRole.Initiator);
        }

        private void AddHandshakeHandlers(IChannel channel, ISession session, HandshakeRole role, IPAddress? inboundRemoteIp = null)
        {
            NettyHandshakeHandler handshakeHandler = new(_serializationService, _handshakeService, session, role, _logManager, _group, _sendLatency)
            {
                InboundAdmission = inboundRemoteIp is not null ? () => !ShouldRejectInbound(session, channel, inboundRemoteIp) : null
            };
            IChannelPipeline pipeline = channel.Pipeline;
            AddTraceLoggingHandler(pipeline, session.Direction.ToString().ToUpper());
            pipeline.AddLast("enc-handshake-dec", new OneTimeLengthFieldBasedFrameDecoder());
            pipeline.AddLast("enc-handshake-handler", handshakeHandler);
        }

        /// <remarks>
        /// The handler stays in the pipeline for the whole connection, and every read, write and flush passes
        /// through it, so it is only added when its TRACE output is enabled.
        /// </remarks>
        internal static void AddTraceLoggingHandler(IChannelPipeline pipeline, string name)
        {
            if (InternalLoggerFactory.GetInstance(name).IsEnabled(InternalLogLevel.TRACE))
            {
                pipeline.AddLast(new LoggingHandler(name, LogLevel.TRACE));
            }
        }

        private void ActivateSession(IChannel channel, Session session) => _sessions.Activate(session, channel.CloseCompletion);

        private void SetTcpSocketOptions(IChannel channel)
        {
            SetChannelOption(channel, ChannelOption.TcpNodelay, true);
            SetChannelOption(channel, ChannelOption.SoKeepalive, true);
        }

        private void SetChannelOption<T>(IChannel channel, ChannelOption<T> option, T value)
        {
            try
            {
                if (!channel.Configuration.SetOption(option, value) && _logger.IsWarn)
                {
                    _logger.Warn($"Failed to set channel option {option}");
                }
            }
            catch (Exception ex)
            {
                if (_logger.IsWarn) _logger.Warn($"Failed to set channel option {option}: {ex.Message:hide}");
            }
        }

        private void DisconnectConnectedChannel(Task<IChannel> connectTask, object? _)
        {
            if (!connectTask.IsCompletedSuccessfully)
            {
                return;
            }

            _ = connectTask.Result.DisconnectAsync();
        }

        Task IStoppableService.StopAsync() => Shutdown();

        string IStoppableService.Description => "rlpx host";

        internal int ActiveChannelCount => _activeChannels.Count;

        internal IEventLoopGroup? WorkerGroup => _workerGroup;

        internal IChannel? BootstrapChannel => _bootstrapChannel;

        internal Task ActiveChannelsClosing => _activeChannelsClosing.Task;

        internal bool EventLoopsTerminated =>
            (_bossGroup?.IsTerminated ?? true) && (_workerGroup?.IsTerminated ?? true) && _group.IsTerminated;

        public async Task Shutdown()
        {
            lock (_dialLock)
            {
                CancellationTokenExtensions.CancelDisposeAndClear(ref _shutdownCts);
            }

            // Close channels first so Disconnected handlers fire while subscriptions are still active
            await (_bootstrapChannel?.CloseAsync().ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    _logger.Error($"{nameof(Shutdown)} failed", t.Exception);
                }
            }) ?? Task.CompletedTask);

            if (_logger.IsDebug) _logger.Debug("Closed _bootstrapChannel");

            Task closingTask = CloseChannelsAndEventLoopsAsync();

            TimeSpan warningDelay = _shutdownCloseTimeout * 3 + TimeSpan.FromSeconds(1);
            try
            {
                await closingTask.WaitAsync(warningDelay);
            }
            catch (TimeoutException)
            {
                if (_logger.IsWarn) _logger.Warn($"RLPx event loops have not stopped after {warningDelay.TotalSeconds} seconds. Waiting for them to stop.");
                await closingTask;
            }

            _sessions.DisconnectRemaining();

            if (_logger.IsInfo) _logger.Info("Local peer shutdown complete.. please wait for all components to close");
        }

        private sealed class InboundChannelInitializer(RlpxHost rlpxHost) : ChannelInitializer<IChannel>
        {
            private readonly RlpxHost _rlpxHost = rlpxHost;

            protected override void InitChannel(IChannel channel)
            {
                Session session = new(_rlpxHost.LocalPort, new NettyRlpxConnection(channel, _rlpxHost._logManager), _rlpxHost._disconnectsAnalyzer, _rlpxHost._logManager);
                IPEndPoint? ipEndPoint = channel.RemoteAddress.ToIPEndpoint();
                IPAddress remoteIp = ipEndPoint.Address.NormalizeMappedIPv4();
                session.RemoteHost = remoteIp.ToString();
                session.RemotePort = ipEndPoint.Port;
                _rlpxHost.InitializeChannel(channel, session, remoteIp);
            }
        }

        private sealed class OutboundChannelInitializer(RlpxHost rlpxHost, Node node, ConnectionAttempt attempt) : ChannelInitializer<IChannel>
        {
            private readonly RlpxHost _rlpxHost = rlpxHost;
            private readonly Node _node = node;
            private readonly ConnectionAttempt _attempt = attempt;

            protected override void InitChannel(IChannel channel)
            {
                Session session = new(_rlpxHost.LocalPort, _node, new NettyRlpxConnection(channel, _rlpxHost._logManager), _rlpxHost._disconnectsAnalyzer, _rlpxHost._logManager);
                _rlpxHost.InitializeOutboundChannel(channel, session, _attempt);
            }
        }

        private sealed class ConnectionAttempt
        {
            private int _state;

            public bool TryActivate() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;

            public bool TryAbandon() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;
        }

        private sealed class OutboundSessionActivationHandler(RlpxHost rlpxHost, Session session, ConnectionAttempt attempt) : ChannelHandlerAdapter
        {
            private readonly RlpxHost _rlpxHost = rlpxHost;
            private readonly Session _session = session;
            private readonly ConnectionAttempt _attempt = attempt;

            public override void ChannelActive(IChannelHandlerContext context)
            {
                if (_attempt.TryActivate())
                {
                    Metrics.OutgoingConnections++;
                    _rlpxHost.ActivateSession(context.Channel, _session);
                }
                else
                {
                    _ = context.CloseAsync();
                    return;
                }

                base.ChannelActive(context);
            }

            public override Task ConnectAsync(IChannelHandlerContext context, EndPoint remoteAddress, EndPoint localAddress)
            {
                Task connect = context.ConnectAsync(remoteAddress, localAddress);
                _ = connect.ContinueWith(CloseChannel, context.Channel, CancellationToken.None,
                    TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return connect;
            }

            private static void CloseChannel(Task _, object? state) => _ = ((IChannel)state!).CloseAsync();
        }

        public ISessionMonitor SessionMonitor => _sessionMonitor;
    }
}
