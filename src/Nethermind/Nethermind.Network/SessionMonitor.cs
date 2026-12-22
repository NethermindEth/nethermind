// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.P2P;
using Nethermind.Stats.Model;

namespace Nethermind.Network
{
    public class SessionMonitor : ISessionMonitor
    {
        private PeriodicTimer? _pingTimer;
        private readonly INetworkConfig _networkConfig;
        private readonly ILogger _logger;
        private readonly TimeProvider _timeProvider;

        // The window is measured from the last pong received, so a session is disconnected once no pong has
        // arrived for this many ping intervals. A ping only goes out every other tick - LastPingUtc is stamped
        // after the tick that sent it, so the guard below fails on the next one - which makes the effective ping
        // period two intervals. Three missed pongs therefore need a window of six intervals.
        private const int MissedPongIntervalsBeforeDisconnect = 6;
        private static readonly TimeSpan NonWritableTimeout = TimeSpan.FromSeconds(30);

        private readonly TimeSpan _pingInterval;
        private readonly List<Task<bool>> _pingTasks = [];

        private CancellationTokenSource? _cancellationTokenSource;

        public SessionMonitor(INetworkConfig config, ILogManager logManager)
            : this(config, logManager, TimeProvider.System)
        {
        }

        internal SessionMonitor(INetworkConfig config, ILogManager logManager, TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
            _logger = logManager?.GetClassLogger<SessionMonitor>() ?? throw new ArgumentNullException(nameof(logManager));
            _networkConfig = config ?? throw new ArgumentNullException(nameof(config));

            _pingInterval = TimeSpan.FromMilliseconds(_networkConfig.P2PPingInterval);
        }

        public void Start() => StartPingTimer();

        public void Stop() => StopPingTimer();

        private sealed class MonitoredSession(ISession session)
        {
            public ISession Session { get; } = session;
            public long? NonWritableSince { get; set; }
            public long WritableTransitions { get; set; }
        }

        private readonly ConcurrentDictionary<Guid, MonitoredSession> _sessions = new();
        public IEnumerable<ISession> Sessions => _sessions.Select(static kvp => kvp.Value.Session);

        public void AddSession(ISession session)
        {
            if (session.State < SessionState.DisconnectingProtocols)
            {
                // Stagger ping times so sessions added around the same time don't all ping on the same tick.
                // Set LastPingUtc to a random offset within the interval so the first ping is naturally spread.
                int jitterMs = Random.Shared.Next((int)_pingInterval.TotalMilliseconds);
                session.LastPingUtc = _timeProvider.GetUtcNow().UtcDateTime - TimeSpan.FromMilliseconds(jitterMs);
                _sessions.TryAdd(session.SessionId, new MonitoredSession(session));
            }
        }

        public void RemoveSession(ISession session) =>
            _sessions.TryRemove(session.SessionId, out _);

        private async Task SendPingMessagesAsync(PeriodicTimer pingTimer, CancellationToken token)
        {
            while (!token.IsCancellationRequested
                && await pingTimer.WaitForNextTickAsync(token))
            {
                try
                {
                    _pingTasks.Clear();
                    foreach (KeyValuePair<Guid, MonitoredSession> kvp in _sessions)
                    {
                        MonitoredSession monitored = kvp.Value;
                        ISession session = monitored.Session;
                        if (session.State != SessionState.Initialized)
                        {
                            monitored.NonWritableSince = null;
                            continue;
                        }

                        if (session is Session { IsChannelWritable: false } concrete)
                        {
                            long now = _timeProvider.GetTimestamp();
                            long transitions = concrete.ChannelWritableTransitions;
                            if (monitored.NonWritableSince is not { } since || monitored.WritableTransitions != transitions)
                            {
                                // A channel that drained to the low watermark since the last tick was not full for the
                                // whole window, so the window restarts; only a channel that stays full times out.
                                monitored.NonWritableSince = now;
                                monitored.WritableTransitions = transitions;
                            }
                            else if (_timeProvider.GetElapsedTime(since, now) >= NonWritableTimeout)
                            {
                                session.InitiateDisconnect(DisconnectReason.ReceiveMessageTimeout, "channel not writable");
                            }
                            continue;
                        }

                        monitored.NonWritableSince = null;
                        if (_timeProvider.GetUtcNow().UtcDateTime - session.LastPingUtc > _pingInterval)
                        {
                            Task<bool> pingTask = SendPingMessage(session);
                            _pingTasks.Add(pingTask);
                        }
                    }

                    if (_pingTasks.Count > 0)
                    {
                        bool[] tasks = await Task.WhenAll<bool>(CollectionsMarshal.AsSpan(_pingTasks));
                        int tasksLength = tasks.Length;
                        if (tasksLength != 0)
                        {
                            int successes = tasks.Count(static x => x);
                            int failures = tasksLength - successes;
                            if (_logger.IsTrace) _logger.Trace($"Sent ping messages to {tasksLength} peers. Received {successes} pongs.");
                            if (failures > 4 && failures > tasks.Length / 3)
                            {
                                decimal percentage = (decimal)failures / tasksLength;
                                if (_logger.IsInfo) _logger.Info($"{failures} of {tasksLength} checked nodes did not respond to a Ping message - {percentage:P0}");
                            }
                        }
                    }
                    else if (_logger.IsTrace) _logger.Trace("Sent no ping messages.");

                }
                catch (Exception ex)
                {
                    _logger.DebugError($"Error during send ping messages: {ex}");
                }
            }
        }

        private async Task<bool> SendPingMessage(ISession session)
        {
            if (session.PingSender is null)
            {
                /* this would happen when session is initialized already but the protocol is not yet initialized
                   we do not have a separate session state for it at the moment */
                return true;
            }

            if (session.IsClosing)
            {
                return true;
            }

            DateTime pingTime = _timeProvider.GetUtcNow().UtcDateTime;
            if (pingTime - session.LastPingUtc > _pingInterval)
            {
                session.LastPingUtc = pingTime;
                bool pongReceived = await session.PingSender.SendPing();
                if (!pongReceived)
                {
                    if (!session.IsClosing)
                    {
                        if (_logger.IsTrace) TraceNoPongReceived(pingTime, session);
                        if (pingTime - session.LastPongUtc > MissedPongIntervalsBeforeDisconnect * _pingInterval)
                        {
                            session.InitiateDisconnect(DisconnectReason.ReceiveMessageTimeout, "no pong received");
                        }

                        return false;
                    }

                    return true;
                }

                session.LastPongUtc = _timeProvider.GetUtcNow().UtcDateTime;
                return true;
            }

            return true;

            [MethodImpl(MethodImplOptions.NoInlining)]
            void TraceNoPongReceived(DateTime pingSentAt, ISession monitoredSession) =>
                _logger.Trace($"No pong received in response to the {pingSentAt:T} ping at {monitoredSession.Node?.ToString("c"):hide} | last pong time {monitoredSession.LastPongUtc:T}");
        }

        private void StartPingTimer()
        {
            if (_logger.IsTrace) _logger.Trace("Starting session monitor");

            foreach (KeyValuePair<Guid, MonitoredSession> session in _sessions) session.Value.NonWritableSince = null;

            _cancellationTokenSource = new CancellationTokenSource();
            _pingTimer = new PeriodicTimer(_pingInterval, _timeProvider);
            _ = SendPingMessagesAsync(_pingTimer, _cancellationTokenSource.Token);
        }

        private void StopPingTimer()
        {
            try
            {
                _pingTimer?.Dispose();
                if (_logger.IsTrace) _logger.Trace("Stopping session monitor");
                CancellationTokenExtensions.CancelDisposeAndClear(ref _cancellationTokenSource);
            }
            catch (Exception e)
            {
                _logger.DebugError("Error during ping timer stop", e);
            }
        }
    }
}
