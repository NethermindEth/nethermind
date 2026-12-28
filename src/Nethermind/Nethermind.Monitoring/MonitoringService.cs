// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Api.Monitoring;
using Nethermind.Logging;
using Nethermind.Monitoring.Metrics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Prometheus;

namespace Nethermind.Monitoring;

public class MonitoringService : IMonitoringService, IAsyncDisposable
{
    private readonly IMetricsController _metricsController;
    private readonly ILogger _logger;
    private readonly Options _options;

    private readonly bool _prometheusEnabled;
    private readonly string _exposeHost;
    private readonly int? _exposePort;
    private readonly string _nodeName;
    private readonly string? _pushGatewayUrl;
    private readonly string? _pushGatewayUsername;
    private readonly string? _pushGatewayPassword;
    private readonly int _intervalSeconds;
    private readonly CancellationTokenSource _timerCancellationSource;

    private Task _monitoringTimerTask = Task.CompletedTask;
    private MetricPusher? _metricPusher;
    private NethermindKestrelMetricServer? _metricServer;
    private HttpClient? _pusherHttpClient;
    private int _isDisposed = 0;

    public MonitoringService(
        IMetricsController metricsController,
        IMetricsConfig metricsConfig,
        ILogManager logManager
    )
    {
        _timerCancellationSource = new CancellationTokenSource();
        _metricsController = metricsController ?? throw new ArgumentNullException(nameof(metricsController));

        string exposeHost = metricsConfig.ExposeHost;
        int? exposePort = metricsConfig.ExposePort;
        string nodeName = metricsConfig.NodeName;
        string? pushGatewayUrl = metricsConfig.PushGatewayUrl;
        int intervalSeconds = metricsConfig.IntervalSeconds;

        _prometheusEnabled = metricsConfig.Enabled;
        _exposeHost = exposeHost;
        _exposePort = exposePort;
        _nodeName = string.IsNullOrWhiteSpace(nodeName)
            ? throw new ArgumentNullException(nameof(nodeName))
            : nodeName;
        _pushGatewayUrl = pushGatewayUrl;
        _pushGatewayUsername = metricsConfig.PushGatewayUsername;
        _pushGatewayPassword = metricsConfig.PushGatewayPassword;
        _intervalSeconds = intervalSeconds <= 0
            ? throw new ArgumentException($"Invalid monitoring push interval: {intervalSeconds}s")
            : intervalSeconds;

        _logger = logManager is null
            ? throw new ArgumentNullException(nameof(logManager))
            : logManager.GetClassLogger<MonitoringService>();
        _options = GetOptions(metricsConfig);
    }

    public async Task StartAsync()
    {
        if (_prometheusEnabled && _pushGatewayUrl is not null)
        {
            MetricPusherOptions pusherOptions = new()
            {
                Endpoint = _pushGatewayUrl,
                Job = _options.Job,
                Instance = _options.Instance,
                IntervalMilliseconds = _intervalSeconds * 1000,
                AdditionalLabels = [new Tuple<string, string>("nethermind_group", _options.Group)],
                OnError = ex =>
                {
                    if (ex.InnerException is SocketException)
                    {
                        if (_logger.IsError) _logger.Error($"Cannot reach Pushgateway at {SensitiveLogMasking.SafeUrl(_pushGatewayUrl)}", SensitiveLogMasking.Enabled ? null : ex);
                        return;
                    }
                    _logger.TraceError(ex.Message, ex); // keeping it at Error severity to log exception details
                }
            };

            if (!string.IsNullOrEmpty(_pushGatewayUsername) && !string.IsNullOrEmpty(_pushGatewayPassword))
            {
                if (!_pushGatewayUrl.StartsWith(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    if (_logger.IsWarn) _logger.Warn("Pushgateway basic authentication credentials are sent over an unencrypted connection: consider using an HTTPS endpoint.");
                }

                HttpClient pusherHttpClient = new();
                _pusherHttpClient = pusherHttpClient;
                pusherHttpClient.DefaultRequestHeaders.Authorization = CreateBasicAuthHeader(_pushGatewayUsername, _pushGatewayPassword);
                pusherOptions.HttpClientProvider = () => pusherHttpClient;
            }
            else if (!string.IsNullOrEmpty(_pushGatewayUsername) || !string.IsNullOrEmpty(_pushGatewayPassword))
            {
                if (_logger.IsWarn) _logger.Warn("Pushgateway basic authentication is disabled: both the username and password must be set.");
            }

            _metricPusher = new MetricPusher(pusherOptions);

            _metricPusher.Start();
        }

        if (_prometheusEnabled && _exposePort is not null)
        {
            _metricServer = new NethermindKestrelMetricServer(_exposeHost, _exposePort.Value);
            _metricServer.Start();
            await _metricServer.Listening;
        }

        _monitoringTimerTask = Task.Run(async () =>
        {
            try
            {
                await _metricsController.RunTimer(_timerCancellationSource.Token);
            }
            catch (Exception ex)
            {
                if (_logger.IsError) _logger.Error($"Monitoring timer failed: {ex}");
            }
        });

        if (_logger.IsInfo) _logger.Info($"Started monitoring for the group: {_options.Group}, instance: {_options.Instance}");
    }

    internal static AuthenticationHeaderValue CreateBasicAuthHeader(string username, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

    internal static string GetGroup(string? pushGatewayUrl, string defaultGroup)
    {
        if (!Uri.TryCreate(pushGatewayUrl, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return defaultGroup;
        }

        // Uri normalizes %2D to a hyphen. Only a literal hyphen separates the group from the key.
        ReadOnlySpan<char> url = uri.OriginalString.AsSpan().Trim();
        int end = url.IndexOfAny('?', '#');
        if (end >= 0) url = url[..end];
        int slash = url.LastIndexOf('/');
        if (slash < uri.Scheme.Length + 3 || url.Contains('\\')) return defaultGroup;

        ReadOnlySpan<char> segment = url[(slash + 1)..];
        int separator = segment.IndexOf('-');
        // MetricPusher appends this label directly to the request path. Keep reserved characters escaped.
        return separator > 0 ? segment[..separator].ToString() : defaultGroup;
    }

    public void AddMetricsUpdateAction(Action callback) => _metricsController.AddMetricsUpdateAction(callback);

    public string Description => "Monitoring service";

    private Options GetOptions(IMetricsConfig config)
    {
        string group = GetGroup(_pushGatewayUrl, config.MonitoringGroup);
        string instance = _nodeName.Replace("enode://", string.Empty).Split("@")[0];

        return new(config.MonitoringJob, group, instance);
    }

    private class Options(string job, string group, string instance)
    {
        public string Job { get; } = job;
        public string Instance { get; } = instance;
        public string Group { get; } = group;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _isDisposed, 1, 0) != 0) return;
        await _timerCancellationSource.CancelAsync();
        await _monitoringTimerTask;
        _timerCancellationSource.Dispose();
        if (_metricServer is not null)
        {
            try
            {
                await _metricServer.StopAsync();
            }
            // StopAsync rethrows a startup failure such as the port being taken
            catch (Exception ex)
            {
                if (_logger.IsWarn) _logger.Warn($"Metrics server on port {_exposePort} failed: {ex.Message}");
            }
        }
        if (_metricPusher is not null) await _metricPusher.StopAsync();
        _pusherHttpClient?.Dispose();
    }
}
