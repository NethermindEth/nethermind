// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.EthStats.Messages;
using Nethermind.Logging;
using Websocket.Client;

[assembly: InternalsVisibleTo("Nethermind.EthStats.Test")]

namespace Nethermind.EthStats.Clients
{
    public class EthStatsClient(
        string? urlFromConfig,
        int reconnectionInterval,
        IMessageSender? messageSender,
        ILogManager? logManager) : IEthStatsClient, IDisposable
    {
        private const string ServerPingMessage = "primus::ping::";
        private const int ReconnectTimeoutMultiplier = 6;
        private readonly string _urlFromConfig = urlFromConfig ?? throw new ArgumentNullException(nameof(urlFromConfig));
        private readonly int _reconnectionInterval = reconnectionInterval;
        private readonly IMessageSender _messageSender = messageSender ?? throw new ArgumentNullException(nameof(messageSender));
        private readonly ILogger _logger = logManager?.GetClassLogger<EthStatsClient>() ?? throw new ArgumentNullException(nameof(logManager));
        private IWebsocketClient? _client;
        private int _pongPending;

        internal string BuildUrl()
        {
            string websocketUrl = _urlFromConfig;
            if (!Uri.TryCreate(_urlFromConfig, UriKind.Absolute, out Uri? websocketUri))
            {
                ThrowIncorrectUrl();
            }
            if (websocketUri!.Scheme != Uri.UriSchemeWs && websocketUri!.Scheme != Uri.UriSchemeWss)
            {
                UriBuilder uriBuilder = null!;
                if (websocketUri.Scheme == Uri.UriSchemeHttp)
                {
                    uriBuilder = new UriBuilder(websocketUri)
                    {
                        Scheme = Uri.UriSchemeWs,
                        Port = websocketUri.IsDefaultPort ? -1 : websocketUri.Port
                    };
                }
                else if (websocketUri.Scheme == Uri.UriSchemeHttps)
                {
                    uriBuilder = new UriBuilder(websocketUri)
                    {
                        Scheme = Uri.UriSchemeWss,
                        Port = websocketUri.IsDefaultPort ? -1 : websocketUri.Port
                    };
                }
                else
                {
                    ThrowIncorrectUrl();
                }
                websocketUrl = uriBuilder.ToString();
                if (_logger.IsInfo) _logger.Info($"Moved ETH stats to: {SensitiveLogMasking.SafeUrl(websocketUrl)}");

            }
            return websocketUrl;
        }

        public async Task<IWebsocketClient> InitAsync()
        {
            if (_logger.IsInfo) _logger.Info($"Starting ETH stats [{SensitiveLogMasking.SafeUrl(_urlFromConfig)}]...");
            string websocketUrl = BuildUrl();
            Uri url = new(websocketUrl);
            _client = new WebsocketClient(url)
            {
                ErrorReconnectTimeout = TimeSpan.FromMilliseconds(_reconnectionInterval),
                ReconnectTimeout = TimeSpan.FromMilliseconds(_reconnectionInterval * ReconnectTimeoutMultiplier)
            };

            _client.MessageReceived.Subscribe(message => _ = HandleMessageAsync(message));

            try
            {
                await _client.StartOrFail();
            }
            catch (Exception)
            {
                // A failed StartOrFail leaves the client marked as started with no retry scheduled,
                // so any further Start call would be ignored until the client is stopped.
                await _client.Stop(WebSocketCloseStatus.Empty, string.Empty);

                if (!_client.Url.AbsoluteUri.TrimEnd('/').EndsWith("/api"))
                {
                    if (_logger.IsInfo) _logger.Info($"Failed to connect to ethstats at {SensitiveLogMasking.SafeUrl(websocketUrl)}. Adding '/api' at the end and trying again.");
                    _client.Url = new Uri(websocketUrl.TrimEnd('/') + "/api");
                }
                else
                {
                    if (_logger.IsWarn) _logger.Warn($"Failed to connect to ethstats at {SensitiveLogMasking.SafeUrl(websocketUrl)}. Retrying every {_reconnectionInterval} ms.");
                }

                await _client.Start();
            }

            if (_logger.IsDebug) _logger.Debug($"Started ETH stats.");

            return _client;
        }

        private void ThrowIncorrectUrl()
        {
            if (_logger.IsError) _logger.Error("Incorrect ETH stats URL");
            throw new ArgumentException("Incorrect ETH stats URL");
        }

        /// <summary>Answers server pings; never throws.</summary>
        /// <remarks>
        /// Runs detached from the <see cref="IWebsocketClient.MessageReceived"/> subscription, where an escaping
        /// exception would go unobserved, so failures are logged here instead.
        /// </remarks>
        private async Task HandleMessageAsync(ResponseMessage message)
        {
            if (_logger.IsDebug) _logger.Debug($"Received ETH stats message '{message}'");
            if (string.IsNullOrWhiteSpace(message.Text) || !message.Text.Contains(ServerPingMessage))
            {
                return;
            }

            try
            {
                await HandlePingAsync(message.Text);
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("Failed to answer ETH stats ping.", e);
            }
        }

        private async Task HandlePingAsync(string message)
        {
            long clientTime = Timestamper.Default.UnixTime.MillisecondsLong;
            bool parsed = TryParseServerTime(message, out long serverTime);
            // The server discards the pong's payload, so any timestamp works; latency is skipped to avoid a fabricated 0 ms reading.
            if (!parsed)
            {
                if (_logger.IsDebug) _logger.Debug($"Ignoring unparseable ETH stats ping timestamp in message '{message}'.");
                serverTime = clientTime;
            }
            long latency = clientTime >= serverTime ? clientTime - serverTime : serverTime - clientTime;
            string pong = $"\"primus::pong::{serverTime}\"";
            if (_logger.IsDebug) _logger.Debug($"Sending 'pong' message to ETH stats...");

            if (_client is not null)
            {
                await SendPongAsync(_client, pong);
                if (parsed) await _messageSender.SendAsync(_client, new LatencyMessage(latency));
            }
        }

        internal async Task SendPongAsync(IWebsocketClient client, string pong)
        {
            if (Interlocked.Exchange(ref _pongPending, 1) != 0)
            {
                if (_logger.IsDebug) _logger.Debug("Skipping ETH stats pong: the previous pong has not been sent yet.");
                return;
            }

            try
            {
                await client.SendInstant(pong);
            }
            catch (Exception e)
            {
                if (_logger.IsDebug) _logger.Debug($"Failed to send ETH stats pong: {e.Message}");
            }
            finally
            {
                Volatile.Write(ref _pongPending, 0);
            }
        }

        internal static bool TryParseServerTime(string message, out long serverTime)
        {
            ReadOnlySpan<char> span = message;
            int separatorIndex = span.LastIndexOf("::");
            // Wire frames quote only the outer message, so a well-formed timestamp segment
            // never contains a quote; an interior quote here is malformed input and is left
            // in place to fail parsing rather than stripped into a different number.
            ReadOnlySpan<char> serverTimeSpan = separatorIndex < 0 ? span : span[(separatorIndex + 2)..];
            return long.TryParse(serverTimeSpan.Trim('"'), out serverTime);
        }

        public void Dispose() => _client?.Dispose();
    }
}
