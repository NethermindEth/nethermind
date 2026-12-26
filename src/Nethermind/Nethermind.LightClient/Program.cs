// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Config;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Hosting;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.LightClient.Rpc;
using Nethermind.LightClient;
using Nethermind.LightClient.Consensus;
using Nethermind.LightClient.Eez;
using Nethermind.Logging.Microsoft;
using Nethermind.Logging.NLog;
using Nethermind.Network;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NLog.Config;
using NLog.Targets;
using ApplicationLifetime = Microsoft.Extensions.Hosting.Internal.ApplicationLifetime;
using RpcEndpoint = Nethermind.LightClient.Rpc.RpcEndpoint;
using RpcTransport = Nethermind.JsonRpc.Modules.RpcEndpoint;
using WebHost = Nethermind.JsonRpc.Hosting.WebHost;

if (args is ["--health-check"])
{
    using HttpClient client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(4),
    };
    try
    {
        using HttpResponseMessage response = await client.GetAsync("http://127.0.0.1:8545/status", HttpCompletionOption.ResponseHeadersRead);
        Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
    {
        Console.Error.WriteLine(exception.Message);
        Environment.ExitCode = 1;
    }
    return;
}

LightClientHost.ConfigureNetworkBuffers();

if (Array.Exists(args, static arg => arg is "--help" or "-h"))
{
    Console.WriteLine("Nethermind light client\n" +
        "Optional: --checkpoint <trusted beacon block root> or --checkpoint-url <trusted HTTPS Beacon API>\n" +
        "          --checkpoint-check-url <independent trusted HTTPS Beacon API>\n" +
        "          --checkpoint-timeout <seconds> (checkpoint provider HTTP timeout, default 10, max 3600)\n" +
        "Optional: --network mainnet|hoodi|sepolia|gnosis (default mainnet) --urls http://127.0.0.1:8545\n" +
        "          --AllowedHosts <host1;host2> (RPC DNS names, default localhost and *.localhost)\n" +
        "          --data-dir src/Nethermind/artifacts/lightclient\n" +
        "          --beacon-port 9050 --beacon-quic-port 9051 (0 disables QUIC) --execution-port 30307\n" +
        "          --host-accounts <0xaddress,0xaddress,...> (complete account state retained in RAM)\n" +
        EezLightClientExtension.Help +
        "          --send-policy-rules <path> (refuse eth_sendRawTransaction that breaks the SendPolicy rule file)\n" +
        "          --log-level Trace|Debug|Info|Warn|Error|Fatal (default Info)\n" +
        "Mainnet needs --checkpoint or --checkpoint-url; Hoodi and Sepolia use EF-operated defaults.\n" +
        "Gnosis uses a Gnosis-operated checkpoint default; use --checkpoint-url to choose another provider.\n" +
        "See README.md for verified RPC selectors and checkpoint trust requirements.");
    return;
}

using CancellationTokenSource shutdown = new();
using PosixSignalRegistration interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
{
    context.Cancel = true;
    // A dispatched signal may outlive registration disposal.
    try { shutdown.Cancel(); }
    catch (ObjectDisposedException) { }
});
try { await RunClientAsync(shutdown.Token); }
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    NLog.LogManager.GetLogger("LightClient").Info("Light client stopped.");
}
finally { NLog.LogManager.Shutdown(); }

async Task RunClientAsync(CancellationToken stoppingToken)
{
    const ulong OptimisticHeadMaxAgeSeconds = 120;
    const ulong FinalizedHeadMaxAgeSeconds = 3600;
    stoppingToken.ThrowIfCancellationRequested();
    WebApplicationBuilder builder = LightClientHost.CreateBuilder(args);
    NLog.LogLevel logLevel = NLog.LogLevel.FromString(builder.Configuration["log-level"] ?? "Info");
    LoggingConfiguration loggingConfiguration = new();
    ColoredConsoleTarget consoleTarget = new("console")
    {
        Layout = "${date:format=dd MMM HH\\:mm\\:ss} | ${message} ${exception:format=message}",
    };
    consoleTarget.UseNLog5RowColors();
    loggingConfiguration.AddTarget(consoleTarget);
    loggingConfiguration.LoggingRules.Add(new LoggingRule("Microsoft.*", NLog.LogLevel.Warn, NLog.LogLevel.Fatal, consoleTarget) { Final = true });
    loggingConfiguration.LoggingRules.Add(new LoggingRule("System.*", NLog.LogLevel.Warn, NLog.LogLevel.Fatal, consoleTarget) { Final = true });
    loggingConfiguration.AddRule(logLevel, NLog.LogLevel.Fatal, consoleTarget, "LightClient");
    loggingConfiguration.AddRule(logLevel, NLog.LogLevel.Fatal, consoleTarget, "LightClient.*");
    if (logLevel == NLog.LogLevel.Debug || logLevel == NLog.LogLevel.Trace)
    {
        loggingConfiguration.LoggingRules.Add(new LoggingRule("Libp2p.Protocols.MultistreamProtocol", NLog.LogLevel.Trace,
            NLog.LogLevel.Fatal, consoleTarget)
        { Final = true });
        string[] categories =
        [
            "BeaconChain.P2P.BeaconP2P",
            "BeaconChain.P2P.BeaconPeerManager",
            "Network.PeerManager",
            "Network.ProtocolsManager",
            "Network.ProtocolValidator",
            "Network.Rlpx.NettyHandshakeHandler",
            "Network.Rlpx.RlpxHost",
            "Network.Rlpx.Sockets.SocketRlpxConnection",
            "Network.Rlpx.Sockets.SocketRlpxHost",
            "Synchronization.Peers.SyncPeerPool",
        ];
        foreach (string category in categories)
            loggingConfiguration.LoggingRules.Add(new LoggingRule(category, NLog.LogLevel.Debug, NLog.LogLevel.Fatal, consoleTarget) { Final = true });
    }
    loggingConfiguration.AddRule(NLog.LogLevel.Warn, NLog.LogLevel.Fatal, consoleTarget, "BeaconChain.P2P.*");
    loggingConfiguration.AddRule(NLog.LogLevel.Warn, NLog.LogLevel.Fatal, consoleTarget, "Network.*");
    loggingConfiguration.AddRule(NLog.LogLevel.Warn, NLog.LogLevel.Fatal, consoleTarget, "Runner.JsonRpc.*");
    loggingConfiguration.AddRule(NLog.LogLevel.Warn, NLog.LogLevel.Fatal, consoleTarget, "Synchronization.Peers.*");
    NLog.LogManager.Configuration = loggingConfiguration;
    using NLogManager logManager = new();
    builder.Logging.ClearProviders();
    NethermindLoggerFactory loggerFactory = new(logManager);
    builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(loggerFactory));
    builder.Services.AddCors();
    string network = builder.Configuration["network"] ?? "mainnet";
    ulong chainId = network switch
    {
        "mainnet" => BlockchainIds.Mainnet,
        "hoodi" => BlockchainIds.Hoodi,
        "sepolia" => BlockchainIds.Sepolia,
        "gnosis" => BlockchainIds.Gnosis,
        _ => throw new ArgumentException("Supported networks: mainnet, hoodi, sepolia, gnosis."),
    };
    BeaconPresetSelection.Initialize(chainId);
    BeaconChainSpec spec = chainId switch
    {
        BlockchainIds.Mainnet => BeaconChainSpec.Mainnet,
        BlockchainIds.Hoodi => BeaconChainSpec.Hoodi,
        BlockchainIds.Sepolia => BeaconChainSpec.Sepolia,
        BlockchainIds.Gnosis => BeaconChainSpec.Gnosis,
        _ => throw new ArgumentException("Supported networks: mainnet, hoodi, sepolia, gnosis."),
    };
    Address[] hostedAccounts = HostedAccountState.ParseAccounts(builder.Configuration["host-accounts"]);
    (int beaconPort, int quicPort, int executionPort) = LightClientHost.ReadPorts(builder.Configuration);
    EezLightClientOptions? eez = EezLightClientOptions.Read(builder.Configuration, beaconPort, quicPort, executionPort);
    eez?.ValidateSettlementNetwork(network);
    ulong rpcChainId = eez?.Settlement.ChainId ?? chainId;
    ulong latestHeadMaxAgeSeconds = eez is null ? OptimisticHeadMaxAgeSeconds : FinalizedHeadMaxAgeSeconds;
    string? sendPolicyRules = builder.Configuration["send-policy-rules"];
    SendPolicyRelay? sendPolicy = sendPolicyRules is null ? null : new(sendPolicyRules, rpcChainId, logManager);
    string? checkpointValue = builder.Configuration["checkpoint"];
    string? checkpointCheckUrl = builder.Configuration["checkpoint-check-url"];
    TimeSpan checkpointTimeout = LightClientHost.ReadCheckpointTimeout(builder.Configuration);
    string dataDirectory = builder.Configuration["data-dir"] ?? Path.Combine("src", "Nethermind", "artifacts", "lightclient");
    if (!LightClientHost.TryPrepareDataDirectory(dataDirectory, out string? dataDirectoryError))
    {
        Console.Error.WriteLine(dataDirectoryError);
        Environment.ExitCode = 1;
        return;
    }
    TimeProvider clock = TimeProvider.System;
    ulong CurrentSlot() => spec.GetSlotAtTime((ulong)clock.GetUtcNow().ToUnixTimeSeconds());
    bool IsHeadFresh(VerifiedHead? snapshot, ulong maximumAgeSeconds) =>
        snapshot?.IsFresh(CurrentSlot(), maximumAgeSeconds / spec.SecondsPerSlot) ?? false;
    LightClientStatus status = new(rpcChainId, hostedAccounts,
        latest => IsHeadFresh(latest, latestHeadMaxAgeSeconds), finalized => IsHeadFresh(finalized, FinalizedHeadMaxAgeSeconds));
    LightClientMetrics metrics = new(network, status.Read);
    string rpcUrl = LightClientHost.ReadRpcUrls(builder.Configuration);
    using RpcService rpcService = new(status, logManager);
    rpcService.Config.AllowedHosts = builder.Configuration["AllowedHosts"]?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        ?? ["localhost", "*.localhost"];
    rpcService.Config.CorsOrigins = [];
    IJsonRpcProcessor processor = rpcService.CreateProcessor(new RpcServiceDiagnostics(rpcService.Service,
        loggerFactory.CreateLogger("LightClient"), metrics));
    JsonRpcUrlCollection urls = new(logManager, new JsonRpcConfig(), includeWebSockets: true);
    List<JsonRpcUrl> listeners = [];
    foreach (string value in rpcUrl.Split(';', StringSplitOptions.RemoveEmptyEntries))
    {
        BindingAddress address = BindingAddress.Parse(value);
        eez?.ValidateRpcPort(address.Port);
        JsonRpcUrl listener = new(address.Scheme, address.Host, address.Port, RpcTransport.Http | RpcTransport.Ws,
            false, rpcService.Config.EnabledModules, RpcEndpoint.MaxRequestBodySize);
        listeners.Add(listener);
        urls[address.Port] = listener;
    }
    string[] listenUrls = await JsonRpcListenUrls.ResolveAsync(listeners, Dns.GetHostAddressesAsync, stoppingToken);
    builder.Services.AddSingleton<IConfigProvider>(new ConfigProvider(rpcService.Config));
    builder.Services.AddSingleton<IJsonRpcUrlCollection>(urls);
    builder.Services.AddSingleton<ApplicationLifetime>();
    builder.Services.Replace(ServiceDescriptor.Singleton<IHostApplicationLifetime>(services => services.GetRequiredService<ApplicationLifetime>()));
    builder.Services.AddRouting();
    builder.WebHost.UseUrls(listenUrls);
    builder.WebHost.ConfigureKestrel(static options => options.Limits.MaxRequestBodySize = RpcEndpoint.MaxRequestBodySize);
    WebApplication webApp = builder.Build();
    ILogger logger = webApp.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LightClient");
    await using WebHost app = new(webApp.Services, webApp.Configuration,
        new LightClientStartup(status, processor, metrics, rpcUrl, logger), logManager);
    IHostApplicationLifetime lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    using CancellationTokenRegistration stopApplication = stoppingToken.Register(lifetime.StopApplication);
    using CancellationTokenRegistration stopClient = lifetime.ApplicationStopping.Register(shutdown.Cancel);
    stoppingToken.ThrowIfCancellationRequested();
    IHostLifetime hostLifetime = app.Services.GetRequiredService<IHostLifetime>();
    await hostLifetime.WaitForStartAsync(lifetime.ApplicationStopping);
    await LightClientHost.RunAsync(app, async token =>
    {
        try { await InitializeAsync(token); }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            status.SetStage(StartupStage.Failed);
            throw;
        }
    }, logger);

    async Task InitializeAsync(CancellationToken startupToken)
    {
        Hash256 checkpoint;
        if (checkpointValue is not null)
        {
            checkpoint = new(checkpointValue);
            if (checkpointCheckUrl is not null)
            {
                using HttpClient client = LightClientHost.CreateCheckpointClient(checkpointTimeout);
                await CheckpointSource.CrossCheckAsync(client, checkpointCheckUrl, checkpoint, spec, startupToken);
            }
        }
        else
        {
            string checkpointUrl = builder.Configuration["checkpoint-url"] ?? CheckpointSource.DefaultUrl(network)
                ?? throw new ArgumentException("Mainnet requires --checkpoint or --checkpoint-url; no public EF mainnet checkpoint endpoint is available.");
            using HttpClient client = LightClientHost.CreateCheckpointClient(checkpointTimeout);
            CheckpointSelection selection = await CheckpointSource.ResolveAsync(client, checkpointUrl, network, dataDirectory,
                spec, CurrentSlot(), checkpointCheckUrl, startupToken);
            checkpoint = selection.Root;
            Console.WriteLine($"{(selection.Reused ? "Reusing" : "Selected")} trusted checkpoint from {selection.Provider} (epoch {selection.Epoch}): {checkpoint}");
        }
        bool redirected = Console.IsOutputRedirected;
        Console.Write(LightClientBanner.Render(network, rpcUrl, checkpoint.ToString(), redirected, beaconPort, executionPort));
        await using ExecutionPeerTransport execution = new(network, logManager,
            dataDirectory: dataDirectory, hostedAccounts: eez is null ? hostedAccounts : null, port: executionPort);
        await using EezLightClientExtension? rollup = eez is null ? null : new(eez, execution, dataDirectory, hostedAccounts, chainId, logManager, logger);
        ExecutionPeerTransport served = rollup?.Transport ?? execution;
        status.SetStage(StartupStage.Beacon);
        using SemaphoreSlim consensusGate = new(1, 1);
        using ColumnsDb<BeaconChainDbColumns> beaconDb = BeaconPeerTransport.OpenPeerDb(dataDirectory, spec, logManager);
        using IFullDb beaconPeersDb = BoundedEnrStorage.OpenDb(Path.Combine(dataDirectory, "cl", spec.ChainId.ToString(), "discovery"), logManager, beacon: true);
        await using BeaconPeerTransport beacon = new(spec, logManager, beaconDb, new BoundedEnrStorage(new NetworkStorage(beaconPeersDb, logManager)),
            p2pPort: beaconPort, discoveryPort: beaconPort, time: clock, quicPort: quicPort);
        ConsensusJournal journal = new(dataDirectory, spec, network, checkpoint, logger);
        using CancellationTokenSource startupStop = CancellationTokenSource.CreateLinkedTokenSource(startupToken);
        Task executionStartup = StartExecutionAsync();
        LightClientStore store;
        LightClientHeader initialHeader;
        bool executionReady = false;
        try
        {
            await beacon.StartAsync(startupStop.Token);
            logger.LogInformation("Beacon P2P started; searching for light-client peers");
            status.SetStage(StartupStage.Bootstrap);
            bool resumed;
            (store, resumed) = await ConsensusSync.BootstrapAsync(spec, checkpoint, journal,
                beacon.BootstrapAsync, clock, startupStop.Token);
            beacon.NeedsCommitteeSupplier = !store.NextSyncCommitteeKnown;
            beacon.PublishVerifiedHeads(store.FinalizedHeader, store.OptimisticHeader, checkpoint);
            if (resumed)
                logger.LogInformation("Replayed verified light-client state from {Directory}", dataDirectory);
            else
                logger.LogInformation("Trusted checkpoint accepted");
            (ulong period, bool knowsNext) = store.SyncProgress;
            logger.LogInformation("Sync committee period {Period} verified from {Source} ({CommitteeSize} members, next committee {NextCommittee})",
                period, resumed ? "journal replay" : "the trusted checkpoint", Presets.SyncCommitteeSize,
                knowsNext ? "verified" : "awaiting proof");
            initialHeader = store.FinalizedHeader;
            if (initialHeader.Execution is { } payload)
            {
                VerifiedHead initialExecutionHead = new(initialHeader.Beacon!.Slot, payload.BlockNumber, payload.BlockHash!, payload.StateRoot!);
                execution.UpdateHead(initialExecutionHead, ExecutionTime(initialExecutionHead));
            }
            status.SetStage(StartupStage.Execution);
            await executionStartup;
            executionReady = true;
        }
        catch (OperationCanceledException) when (!startupToken.IsCancellationRequested && startupStop.IsCancellationRequested)
        {
            await executionStartup;
            throw;
        }
        finally
        {
            try { if (!executionReady) await startupStop.CancelAsync(); }
            finally { await executionStartup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        }
        LightClientHeader persistedFinalized = store.FinalizedHeader;
        LightClientHeader persistedOptimistic = store.OptimisticHeader;
        ulong ExecutionTime(VerifiedHead verified) => spec.GenesisTime + verified.Slot * spec.SecondsPerSlot;

        async Task StartExecutionAsync()
        {
            try
            {
                await execution.StartAsync(startupStop.Token);
                logger.LogInformation("Execution P2P started; searching for SNAP peers via {Discovery}",
                    string.IsNullOrEmpty(execution.DiscoveryDomain) ? "discv4 + discv5 bootnodes" : execution.DiscoveryDomain);
                if (rollup is not null) await rollup.StartAsync(startupStop.Token);
            }
            catch
            {
                await startupStop.CancelAsync();
                throw;
            }
        }

        async Task<(VerifiedHead Head, ulong Timestamp)> ResolveAsync(LightClientHeader header, CancellationToken token)
        {
            if (header.Execution is { } payload)
            {
                VerifiedHead verified = new(header.Beacon!.Slot, payload.BlockNumber, payload.BlockHash!, payload.StateRoot!);
                return (verified, ExecutionTime(verified));
            }
            Hash256 hash = header.ExecutionBlockHash ?? throw new InvalidDataException("Verified Gloas header has no execution block hash.");
            BlockHeader executionHeader = await execution.GetConsensusHeaderAsync(hash, token);
            return (new(header.Beacon!.Slot, executionHeader.Number, hash, executionHeader.StateRoot!), executionHeader.Timestamp);
        }
        ConsensusPublisher publisher = new(() => Volatile.Read(ref persistedFinalized),
            () => Volatile.Read(ref persistedOptimistic), ResolveAsync, execution.UpdateHead, clock);
        Channel<bool> optimisticRequests = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        if (initialHeader.Execution is not null)
        {
            await publisher.PublishFinalizedAsync(startupToken);
            logger.LogInformation("Finalized execution block {BlockNumber} verified", publisher.Heads.Finalized!.Number);
        }
        VerifiedHead? GetFinalizedHead() => rollup is null ? publisher.Heads.Finalized : rollup.Head;
        VerifiedHead GetHead() => GetFinalizedHead() ?? throw new RpcException(-32000, "Waiting for an authenticated execution header.");
        VerifiedHead? GetLatestHead() => rollup is null ? publisher.Heads.Latest : rollup.Head;
        VerifiedHead? GetFreshLatestHead()
        {
            VerifiedHead? snapshot = GetLatestHead();
            return IsHeadFresh(snapshot, latestHeadMaxAgeSeconds) ? snapshot : null;
        }
        using EvmExecutor calls = new(served, served.SpecProvider, logManager, secondsPerSlot: spec.SecondsPerSlot,
            withdrawalProcessorFactory: served.WithdrawalProcessorFactory, executionRules: rollup?.CallRules);
        using RpcBackend rpc = new(served, GetHead, rpcChainId, calls, served.SpecProvider, GetLatestHead,
            latest => IsHeadFresh(latest, latestHeadMaxAgeSeconds), finalized => IsHeadFresh(finalized, FinalizedHeadMaxAgeSeconds),
            rollup is null
                ? token => publisher.WaitForFreshLatestAsync(latest => IsHeadFresh(latest, OptimisticHeadMaxAgeSeconds),
                    () => optimisticRequests.Writer.TryWrite(true), token)
                : null,
            blockForRpcFactory: served.BlockForRpcFactory, sendPolicy: sendPolicy,
            getExecutionPeerCount: () => served.PeerCount, forkInfo: served.ForkInfo,
            getNextHeadChange: () => rollup?.NextHeadChange ?? publisher.NextHeadChange);
        RpcSubscriptions subscriptions = new(served, rpc, processor, logger, logManager: logManager, secondsPerSlot: spec.SecondsPerSlot);
        served.TransactionAnnounced += subscriptions.PublishPendingTransaction;
        ConsensusSync.Processor consensus = new(store, journal, spec, clock, consensusGate,
            PublishPersistedHeaders, lifetime.StopApplication, logger, lifetime.ApplicationStopping);
        bool rpcInitialized = false;
        try
        {
            beacon.StartGossip(consensus.ProcessAsync, consensus.ProcessAsync, lifetime.ApplicationStopping);
            InitializeRpc();
            await SyncAsync(lifetime.ApplicationStopping);
        }

        finally
        {
            status.SetStage(StartupStage.Stopping);
            lifetime.StopApplication();
            served.TransactionAnnounced -= subscriptions.PublishPendingTransaction;
            try { await subscriptions.DisposeAsync(); }
            finally { await app.StopAsync(CancellationToken.None); }
        }

        void InitializeRpc()
        {
            if (rpcInitialized || GetFinalizedHead() is null) return;
            status.Initialize(rpc, subscriptions.HandleAsync, GetLatestHead, GetFinalizedHead,
                served.GetHostedAccountProgress, () => served.LogHistoryProgress);
            rpcInitialized = true;
        }

        void PublishPersistedHeaders()
        {
            LightClientHeader finalized = store.FinalizedHeader;
            LightClientHeader optimistic = store.OptimisticHeader;
            bool headsChanged = finalized.Beacon!.Slot > persistedFinalized.Beacon!.Slot
                || optimistic.Beacon!.Slot > persistedOptimistic.Beacon!.Slot;
            Volatile.Write(ref persistedFinalized, finalized);
            Volatile.Write(ref persistedOptimistic, optimistic);
            beacon.PublishVerifiedHeads(finalized, optimistic, checkpoint);
            beacon.NeedsCommitteeSupplier = !store.NextSyncCommitteeKnown;
            if (headsChanged) publisher.NotifyPersistedHeadsChanged();
        }

        async Task SyncAsync(CancellationToken cancellationToken)
        {
            using CancellationTokenSource workersStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task[] workers = [PollConsensusAsync(workersStop.Token), PublishConsensusAsync(workersStop.Token),
                consensus.RunRecoveryLoopAsync(workersStop.Token),
                ReportPeersAsync(workersStop.Token), beacon.GossipCompletion,
                served.HostAccountsAsync(GetFreshLatestHead, clock, workersStop.Token)];
            if (rollup is not null)
                workers = [.. workers, rollup.RunAsync(() => publisher.Heads.Finalized, PublishRpcHead,
                    TimeSpan.FromSeconds(spec.SecondsPerSlot), clock, workersStop.Token)];
            await Task.WhenAny(workers);
            lifetime.StopApplication();
            await workersStop.CancelAsync();
            await Task.WhenAll(workers);
        }

        Task PublishConsensusAsync(CancellationToken cancellationToken)
        {
            (bool HasWarned, VerifiedHead? Head) finalizedWarning = default;
            (bool HasWarned, VerifiedHead? Head) optimisticWarning = default;
            Hash256? subscriptionHash = null;
            VerifiedHead? loggedFinalized = publisher.Heads.Finalized;
            return publisher.RunAsync(Observe, ReportFailure, cancellationToken);

            void ReportFailure(bool finalized, Exception exception)
            {
                if (exception is ExecutionDataUnavailableException)
                    logger.LogDebug("Waiting for {Head} execution data: {Reason}", finalized ? "finalized" : "optimistic", exception.Message);
                else if (finalized)
                    logger.LogWarning(exception, "Waiting for an execution header authenticated by finalized consensus");
                else
                    logger.LogWarning(exception, "Publishing optimistic consensus progress failed; retaining the last authenticated head");
            }

            void Observe(ConsensusPublisher.PublishedHeads snapshot)
            {
                if (rollup is null) InitializeRpc();
                if (snapshot.Finalized is { } finalized && finalized != loggedFinalized)
                {
                    logger.LogInformation("Finalized execution block {BlockNumber} verified", finalized.Number);
                    loggedFinalized = finalized;
                }
                WarnIfStale(snapshot.Finalized, 30 * 60, "Finalized", ref finalizedWarning);
                WarnIfStale(snapshot.Latest, OptimisticHeadMaxAgeSeconds, "Optimistic", ref optimisticWarning);
                if (rollup is null && snapshot.Latest is { } observed && IsHeadFresh(observed, OptimisticHeadMaxAgeSeconds) &&
                    observed.BlockHash != subscriptionHash)
                {
                    PublishRpcHead(observed);
                    subscriptionHash = observed.BlockHash;
                }
            }

            void WarnIfStale(VerifiedHead? current, ulong maximumAgeSeconds, string kind,
                ref (bool HasWarned, VerifiedHead? Head) warning)
            {
                if (IsHeadFresh(current, maximumAgeSeconds))
                {
                    warning = default;
                    return;
                }
                if (warning.HasWarned && warning.Head == current) return;

                logger.LogWarning("{HeadKind} light-client head is stale or unavailable (beacon slot {Slot}, execution block {BlockNumber}); waiting for authenticated P2P updates",
                    kind, current?.Slot, current?.Number);
                warning = (true, current);
            }
        }

        void PublishRpcHead(VerifiedHead head)
        {
            InitializeRpc();
            subscriptions.PublishHead(head);
            served.NotifyHostedHeadChanged();
        }

        async Task PollConsensusAsync(CancellationToken cancellationToken)
        {
            try
            {
                await ConsensusSync.RunRepairLoopsAsync(RepairConsensusAsync, PollOptimisticAsync,
                    () => Volatile.Read(ref persistedOptimistic).Beacon!.Slot, CurrentSlot,
                    TimeSpan.FromSeconds(spec.SecondsPerSlot), clock, cancellationToken, optimisticRequests.Reader);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }

        async Task RepairConsensusAsync(CancellationToken cancellationToken)
        {
            try
            {
                await ConsensusSync.CatchUpAsync(store, spec, beacon.UpdateAsync, CurrentSlot,
                    consensus.ProcessAsync, cancellationToken, clock);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Consensus sync failed; retaining the last verified finalized head");
            }
            try { await consensus.ForceUpdateAsync(cancellationToken); }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Local consensus recovery failed");
            }
            try
            {
                using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromSeconds(15));
                await beacon.PollFinalityAsync(consensus.ProcessAsync, attempt.Token);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(exception, "Finality poll failed ({ExceptionType}: {Reason})", exception.GetType().Name, exception.Message);
            }
        }

        async Task PollOptimisticAsync(CancellationToken cancellationToken)
        {
            try
            {
                using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromSeconds(15));
                await beacon.PollOptimisticAsync(consensus.ProcessAsync, attempt.Token);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(exception, "Optimistic poll failed ({ExceptionType}: {Reason})", exception.GetType().Name, exception.Message);
            }
        }

        async Task ReportPeersAsync(CancellationToken cancellationToken)
        {
            try
            {
                using PeriodicTimer timer = new(TimeSpan.FromSeconds(12));
                do
                {
                    int beaconPeers = beacon.PeerCount, executionPeers = execution.PeerCount, snapPeers = execution.SnapPeerCount;
                    metrics.SetPeers(beaconPeers, served.PeerCount, served.SnapPeerCount);
                    logger.LogInformation("Peers: beacon {BeaconPeers}, execution {ExecutionPeers}, SNAP {SnapPeers} ({ExecutionCandidates} candidates)",
                        beaconPeers, executionPeers, snapPeers, execution.CandidateCount);
                    rollup?.ReportPeers();
                } while (await timer.WaitForNextTickAsync(cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }
}
