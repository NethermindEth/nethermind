// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Nethermind.Api.Extensions;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Authentication;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Hosting;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Runner.JsonRpc;
using Nethermind.Runner.Logging;
using Nethermind.Runner.Monitoring;
using Nethermind.Sockets;
using Nethermind.Synchronization.Peers;
using Nethermind.TxPool;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using WebHost = Nethermind.JsonRpc.Hosting.WebHost;

namespace Nethermind.Runner.Ethereum
{
    public class JsonRpcRunner(
        IJsonRpcProcessor jsonRpcProcessor,
        IJsonRpcUrlCollection jsonRpcUrlCollection,
        IWebSocketsManager webSocketsManager,
        IConfigProvider configurationProvider,
        IRpcAuthentication rpcAuthentication,
        ILogManager logManager,
        IJsonRpcServiceConfigurer[] jsonRpcServices,
        ITxPool txPool,
        ISpecProvider specProvider,
        IReceiptFinder receiptFinder,
        IBlockTree blockTree,
        ISyncPeerPool syncPeerPool,
        IMainProcessingContext mainProcessingContext) : IAsyncDisposable
    {
        private readonly Nethermind.Logging.ILogger _logger = logManager.GetClassLogger<JsonRpcRunner>();
        private readonly IConfigProvider _configurationProvider = configurationProvider;
        private readonly IRpcAuthentication _rpcAuthentication = rpcAuthentication;
        private readonly ILogManager _logManager = logManager;
        private readonly IJsonRpcProcessor _jsonRpcProcessor = jsonRpcProcessor;
        private readonly IJsonRpcUrlCollection _jsonRpcUrlCollection = jsonRpcUrlCollection;
        private readonly IWebSocketsManager _webSocketsManager = webSocketsManager;
        private WebHost? _webApp;
        private WebHost? _engineWebApp;
        private readonly IJsonRpcServiceConfigurer[] _jsonRpcServices = jsonRpcServices;
        private readonly ITxPool _txPool = txPool;
        private readonly ISpecProvider _specProvider = specProvider;
        private readonly IReceiptFinder _receiptFinder = receiptFinder;
        private readonly IBlockTree _blockTree = blockTree;
        private readonly ISyncPeerPool _syncPeerPool = syncPeerPool;
        private readonly IMainProcessingContext _mainProcessingContext = mainProcessingContext;
        private readonly DataFeedFactory _dataFeedFactory = new(txPool, specProvider, receiptFinder, blockTree, syncPeerPool, mainProcessingContext, logManager);
        private readonly Lock _lifecycleLock = new();
        private static readonly TimeSpan HostShutdownWarningTimeout = TimeSpan.FromSeconds(75);
        private int _disposed;
        private bool _startAttempted;
        private Task? _disposalTask;

        internal TimeProvider DisposalTimeProvider { get; init; } = TimeProvider.System;

        public async Task Start(CancellationToken cancellationToken)
        {
            lock (_lifecycleLock)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
                if (_startAttempted) throw new InvalidOperationException("JSON RPC has already been started.");

                _startAttempted = true;
            }

            if (_logger.IsDebug) _logger.Debug("Initializing JSON RPC");
            string[] urls = _jsonRpcUrlCollection.Urls;
            string[] listenUrls;
            string[] engineListenUrls;
            try
            {
                listenUrls = await JsonRpcListenUrls.ResolveAsync(
                    _jsonRpcUrlCollection.Values.Where(static url => !url.IsAuthenticated), Dns.GetHostAddressesAsync, cancellationToken);
                engineListenUrls = await JsonRpcListenUrls.ResolveAsync(
                    _jsonRpcUrlCollection.Values.Where(static url => url.IsAuthenticated), Dns.GetHostAddressesAsync, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (_logger.IsDebug) _logger.Debug("JSON RPC host resolution cancelled");
                return;
            }

            WebHost? webApp = null;
            WebHost? engineWebApp = null;
            bool published = false;
            try
            {
                IJsonRpcUrlCollection publicUrls = new ScopedJsonRpcUrlCollection(_jsonRpcUrlCollection.Values.Where(static url => !url.IsAuthenticated));
                IJsonRpcUrlCollection engineUrls = new ScopedJsonRpcUrlCollection(_jsonRpcUrlCollection.Values.Where(static url => url.IsAuthenticated));
                engineWebApp = engineListenUrls.Length > 0 ? BuildHost(engineListenUrls, engineUrls, isEngine: true, configureLegacyServices: listenUrls.Length == 0) : null;
                webApp = listenUrls.Length > 0 ? BuildHost(listenUrls, publicUrls, isEngine: false, configureLegacyServices: true) : null;

                lock (_lifecycleLock)
                {
                    published = Volatile.Read(ref _disposed) == 0;
                    if (published)
                    {
                        _webApp = webApp;
                        _engineWebApp = engineWebApp;
                    }
                }

                if (!published)
                {
                    await DisposeUnpublishedHostsAsync(webApp, engineWebApp);
                    return;
                }

                string urlsString = string.Join(" ; ", urls);
                // TODO: replace http with ws where relevant

                if (!cancellationToken.IsCancellationRequested)
                {
                    await NetworkHelper.HandlePortTakenError(
                        async () =>
                        {
                            if (engineWebApp is not null) await engineWebApp.StartAsync(cancellationToken);
                            if (webApp is not null) await webApp.StartAsync(cancellationToken);
                        }, urls
                    );
                    // #13203: the first point at which the ports actually accept a request. At Debug there was nothing to
                    // distinguish a node still gated behind startup work from one already serving.
                    if (_logger.IsInfo) _logger.Info($"JSON-RPC is listening on {urlsString:hide}");
                }
            }
            catch when (published && Volatile.Read(ref _disposed) == 1)
            {
                // Shutdown won after publication and owns both hosts, so the interrupted start is not a failure.
                if (_logger.IsDebug) _logger.Debug("JSON RPC start interrupted by shutdown");
            }
            catch
            {
                if (published)
                {
                    await DisposeAsync();
                }
                else
                {
                    await DisposeUnpublishedHostsAsync(webApp, engineWebApp);
                }

                throw;
            }
        }

        /// <summary>Builds the server for either the authenticated (engine) URLs or the others.</summary>
        /// <remarks>
        /// The engine URLs get a server of their own. Block processing, its pre-warming and public JSON-RPC load fill
        /// the shared thread pool queue exactly when the consensus client calls engine_newPayload and engine_getBlobs.
        /// Kestrel's inline scheduling preference is enabled only for an isolated configured EnginePort to reduce
        /// scheduling hops without affecting mixed or shared listeners.
        /// Public JSON-RPC keeps the thread pool, where a slow call cannot hold up other connections on the same I/O thread,
        /// unless <see cref="IJsonRpcConfig.PreferInlineScheduling"/> trades that for lower latency per request.
        /// </remarks>
        private WebHost BuildHost(string[] listenUrls, IJsonRpcUrlCollection urlCollection, bool isEngine, bool configureLegacyServices)
        {
            WebApplicationBuilder builder = JsonRpcHosting.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = "Nethermind"
            });

            Startup startup = new();
            IServiceCollection services = builder.Services;
            services.AddRouting();
            services.AddSingleton(_configurationProvider);
            services.AddSingleton(_jsonRpcProcessor);
            services.AddSingleton(urlCollection);
            services.AddSingleton(_webSocketsManager);
            services.AddSingleton(_rpcAuthentication);
            services.AddSingleton(_txPool);
            services.AddSingleton(_specProvider);
            services.AddSingleton(_receiptFinder);
            services.AddSingleton(_blockTree);
            services.AddSingleton(_syncPeerPool);
            services.AddSingleton(_mainProcessingContext);
            services.AddSingleton(_dataFeedFactory);
            foreach (IJsonRpcServiceConfigurer configurer in _jsonRpcServices)
            {
                if (configurer is IJsonRpcServiceConfigurerWithUrlCollection hostScopedConfigurer)
                    hostScopedConfigurer.Configure(services, urlCollection);
                else if (configureLegacyServices)
                    configurer.Configure(services);
            }
            services.AddSingleton<ApplicationLifetime>();
            // WebHost drives only this lifetime, so services that resolve the interface (e.g. the WebSocket pipeline) see shutdown.
            services.Replace(ServiceDescriptor.Singleton<IHostApplicationLifetime>(static provider => provider.GetRequiredService<ApplicationLifetime>()));
            if (isEngine ? IsDedicatedEngineHost(urlCollection) : _configurationProvider.GetConfig<IJsonRpcConfig>().PreferInlineScheduling)
            {
                services.Configure<SocketTransportOptions>(static options => options.UnsafePreferInlineScheduling = true);
            }
            startup.ConfigureServices(services);
            builder.WebHost
                .UseUrls(listenUrls)
                .ConfigureLogging(logging =>
                {
                    logging.SetMinimumLevel(LogLevel.Information);
                    logging.ClearProviders();
                    logging.AddProvider(new CustomMicrosoftLoggerProvider(_logManager));
                    logging.Configure(options =>
                        options.ActivityTrackingOptions = ActivityTrackingOptions.None);
                });

            WebApplication webApp = builder.Build();
            return new WebHost(webApp.Services, webApp.Configuration, startup, _logManager);
        }

        private bool IsDedicatedEngineHost(IJsonRpcUrlCollection urlCollection)
        {
            IJsonRpcConfig jsonRpcConfig = _configurationProvider.GetConfig<IJsonRpcConfig>();
            if (jsonRpcConfig.EnginePort is not int enginePort ||
                string.IsNullOrWhiteSpace(jsonRpcConfig.EngineHost) ||
                enginePort == jsonRpcConfig.Port ||
                urlCollection.Count != 1)
            {
                return false;
            }

            JsonRpcUrl url = urlCollection.Values.Single();
            return url.IsAuthenticated &&
                url.Port == enginePort &&
                string.Equals(url.Host, jsonRpcConfig.EngineHost, StringComparison.OrdinalIgnoreCase) &&
                url.RpcEndpoint.HasFlag(RpcEndpoint.Http);
        }

        public ValueTask DisposeAsync()
        {
            WebHost? webApp;
            WebHost? engineWebApp;
            TaskCompletionSource disposalCompletion;
            lock (_lifecycleLock)
            {
                if (_disposalTask is not null || Volatile.Read(ref _disposed) == 1)
                {
                    return _disposalTask is null ? default : new ValueTask(_disposalTask);
                }

                _disposed = 1;
                webApp = _webApp;
                engineWebApp = _engineWebApp;
                _webApp = null;
                _engineWebApp = null;

                disposalCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposalTask = disposalCompletion.Task;
            }

            // Publish the completion task before Stop can invoke callbacks that re-enter this runner.
            _ = CompleteDisposalAsync(webApp, engineWebApp, disposalCompletion);
            return new ValueTask(disposalCompletion.Task);
        }

        private async Task CompleteDisposalAsync(WebHost? webApp, WebHost? engineWebApp, TaskCompletionSource disposalCompletion)
        {
            try
            {
                _dataFeedFactory.Stop();
            }
            catch (Exception exception)
            {
                if (_logger.IsError) _logger.Error("Error when stopping JSON RPC data feed", exception);
            }

            try
            {
                await DisposeHostsAsync(webApp, engineWebApp);
            }
            catch (Exception exception)
            {
                if (_logger.IsError) _logger.Error("Error when stopping JSON RPC service", exception);
            }

            disposalCompletion.TrySetResult();
        }

        private Task DisposeUnpublishedHostsAsync(WebHost? webApp, WebHost? engineWebApp)
        {
            TaskCompletionSource? disposalCompletion = null;
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    _disposed = 1;
                    disposalCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _disposalTask = disposalCompletion.Task;
                }
            }

            if (disposalCompletion is null)
            {
                // A concurrent root disposal owns the published hosts. These hosts were never published and must
                // still be disposed here, without waiting on the other cleanup task.
                return DisposeHostsAsync(webApp, engineWebApp);
            }

            // Publish the completion before Stop can invoke callbacks that re-enter this runner.
            _ = CompleteDisposalAsync(webApp, engineWebApp, disposalCompletion);
            return disposalCompletion.Task;
        }

        private async Task DisposeHostsAsync(WebHost? webApp, WebHost? engineWebApp)
        {
            // DisposeHostAsync logs its own failures, so the combined task never faults.
            Task cleanupTask = Task.WhenAll(DisposeHostAsync(webApp), DisposeHostAsync(engineWebApp));
            try
            {
                // WebHost gives Kestrel and workers a 60-second drain; allow that to finish before the runner caller returns.
                await cleanupTask.WaitAsync(HostShutdownWarningTimeout, DisposalTimeProvider);
            }
            catch (TimeoutException)
            {
                if (_logger.IsWarn) _logger.Warn($"JSON RPC service shutdown exceeded {HostShutdownWarningTimeout.TotalSeconds:0} seconds; waiting for host cleanup to finish.");
                await cleanupTask;
            }

            if (_logger.IsInfo) _logger.Info("JSON RPC service stopped");
        }

        private async Task DisposeHostAsync(WebHost? webApp)
        {
            if (webApp is null) return;

            try
            {
                await webApp.DisposeAsync();
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("Error when stopping JSON RPC service", e);
            }
        }

        private sealed class ScopedJsonRpcUrlCollection : Dictionary<int, JsonRpcUrl>, IJsonRpcUrlCollection
        {
            public ScopedJsonRpcUrlCollection(IEnumerable<JsonRpcUrl> urls)
            {
                foreach (JsonRpcUrl url in urls) Add(url.Port, url);
            }

            public string[] Urls => Values.Select(static url => url.ToString()).ToArray();
        }
    }
}
