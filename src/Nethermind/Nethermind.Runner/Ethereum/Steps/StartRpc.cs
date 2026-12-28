// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Authentication;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Hive;
using Nethermind.Init;
using Nethermind.Init.Modules;
using Nethermind.Init.Steps;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.WebSockets;
using Nethermind.KeyStore.Config;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Network;
using Nethermind.Runner.JsonRpc;
using Nethermind.Sockets;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Runner.Ethereum.Steps;

[RunnerStepDependencies(typeof(InitializeNetwork), typeof(RegisterRpcModules), typeof(HiveStep))]
public class StartRpc(INethermindApi api, Lazy<IJsonRpcServiceConfigurer[]> serviceConfigurers, IWebSocketsManager webSocketsManager, IJsonRpcLocalStats jsonRpcLocalStats, Lazy<IJsonRpcService> lazyJsonRpcService,
    Lazy<FlatStateActivationPolicy> flatStateActivationPolicy, IBatchConcurrencyStrategy[] batchConcurrencyStrategies, IRpcAuthentication? authentication = null) : IStep
{
    public async Task Execute(CancellationToken cancellationToken)
    {
        IJsonRpcConfig jsonRpcConfig = api.Config<IJsonRpcConfig>();
        IKeyStoreConfig keyStoreConfig = api.Config<IKeyStoreConfig>();
        ILogger logger = api.LogManager.GetClassLogger<StartRpc>();

        if (string.IsNullOrEmpty(jsonRpcConfig.JwtSecretFile))
            ConfigureJwtSecret(keyStoreConfig, jsonRpcConfig, logger);

        if (!jsonRpcConfig.Enabled)
        {
            if (logger.IsInfo) logger.Info("Json RPC is disabled");
            return;
        }

        IInitConfig initConfig = api.Config<IInitConfig>();
        IJsonRpcUrlCollection jsonRpcUrlCollection =
            new JsonRpcUrlCollection(api.LogManager, jsonRpcConfig, initConfig.WebSocketsEnabled);

        IJsonRpcService jsonRpcService = lazyJsonRpcService.Value;
        IRpcAuthentication auth = authentication ??
            (jsonRpcConfig.UnsecureDevNoRpcAuthentication || !jsonRpcUrlCollection.Values.Any(u => u.IsAuthenticated)
                ? NoAuthentication.Instance
                : JwtAuthentication.FromFile(jsonRpcConfig.JwtSecretFile!, api.Timestamper, logger));

        // Added before the warmup, whose own RPC host would otherwise claim this entry.
        ThisNodeInfo.AddInfo("JSON RPC     :", string.Join(" ; ", jsonRpcUrlCollection.Urls), sensitive: true);
        if (GetPipelineWarmupSkipReason(api) is { } skipReason)
        {
            if (logger.IsDebug) logger.Debug($"Skipping startup payload pipeline warmup: {skipReason}");
        }
        else
        {
            bool flatState = flatStateActivationPolicy.Value.ShouldTurnOnFlatDb();
            await StartupWarmupTask.RunAsync(token =>
                StartupPipelineWarmer.WarmupAsync(api.ChainSpec, api.ConfigProvider, flatState, token, auth, logger, liveBlockTree: api.BlockTree),
                logger, StartupWarmupTask.SafetyTimeout, cancellationToken);
        }

        JsonRpcProcessor jsonRpcProcessor = new(
            jsonRpcService,
            jsonRpcConfig,
            api.FileSystem,
            api.LogManager,
            api.ProcessExit,
            batchConcurrencyStrategies);

        if (initConfig.WebSocketsEnabled)
        {
            JsonRpcWebSocketsModule webSocketsModule = new(
                jsonRpcProcessor,
                jsonRpcLocalStats,
                api.LogManager,
                api.EthereumJsonSerializer,
                jsonRpcUrlCollection,
                auth,
                jsonRpcConfig.MaxBatchResponseBodySize,
                jsonRpcConfig.WebSocketsProcessingConcurrency,
                jsonRpcConfig.MaxRequestBodySize,
                jsonRpcConfig.MaxUnsentWebSocketResponseSize,
                jsonRpcConfig.Timeout,
                // No logger: Startup already warns about invalid TrustedProxyNetworks entries.
                Startup.CreateClientAddressResolver(jsonRpcConfig, default));

            webSocketsManager!.AddModule(webSocketsModule, true);
        }

        Bootstrap.Instance.JsonRpcService = jsonRpcService;
        Bootstrap.Instance.LogManager = api.LogManager;
        Bootstrap.Instance.JsonSerializer = api.EthereumJsonSerializer;
        Bootstrap.Instance.JsonRpcLocalStats = jsonRpcLocalStats;
        Bootstrap.Instance.JsonRpcAuthentication = auth;

        JsonRpcRunner jsonRpcRunner = new(
            jsonRpcProcessor,
            jsonRpcUrlCollection,
            webSocketsManager!,
            api.ConfigProvider,
            auth,
            api.LogManager,
            serviceConfigurers.Value,
            api.TxPool!,
            api.SpecProvider!,
            api.ReceiptFinder,
            api.BlockTree,
            api.SyncPeerPool!,
            api.MainProcessingContext);

        api.DisposeStack.Push(jsonRpcRunner);
        try
        {
            await jsonRpcRunner.Start(cancellationToken);
        }
        catch (Exception e) when (e is not ListenerBindException && authentication is null && logger.IsError)
        {
            if (logger.IsError) logger.Error("Error during jsonRpc runner start", e);
        }

        JsonRpcIpcRunner jsonIpcRunner = new(jsonRpcProcessor, api.ConfigProvider,
            api.LogManager, jsonRpcLocalStats, api.EthereumJsonSerializer, api.FileSystem);
        jsonIpcRunner.Start(cancellationToken);

        api.DisposeStack.Push(jsonIpcRunner);
    }

    internal static string? GetPipelineWarmupSkipReason(INethermindApi api)
    {
        IInitConfig initConfig = api.Config<IInitConfig>();
        if (!initConfig.PipelineWarmupEnabled) return "disabled by configuration.";
        if (initConfig.DiagnosticMode != DiagnosticMode.None) return "a database diagnostic mode is enabled.";
        if (api.SpecProvider?.GetType() != typeof(ChainSpecBasedSpecProvider)) return "the chain uses a custom spec provider.";
        bool mergeEnabled = false;
        foreach (INethermindPlugin plugin in api.Plugins)
        {
            if (plugin.GetType() == typeof(MergePlugin) && plugin.Enabled)
            {
                mergeEnabled = true;
                break;
            }
        }
        if (!mergeEnabled) return "the standard Merge plugin is not enabled.";
        IBlockProcessor? blockProcessor = api.MainProcessingContext?.BlockProcessor;
        if (blockProcessor is FinalizedBlockAccessListProcessor finalizedCatchUp) blockProcessor = finalizedCatchUp.Inner;
        if (blockProcessor is not (StandardBlockProcessor or WitnessCapturingBlockProcessor or InlineCaptureBlockProcessor)
            || api.MainProcessingContext!.TransactionProcessor is not EthereumTransactionProcessor)
            return "the chain uses a custom processing pipeline.";
        return null;
    }

    /// <summary>
    /// Sets <see cref="IJsonRpcConfig.JwtSecretFile"/> to an existing JWT secret in the keystore directory resolved against the working directory.
    /// </summary>
    /// <remarks>
    /// Without a data directory, earlier versions read the JWT secret from there, and consensus clients may be configured with that path.
    /// Call it before the keystore directory is resolved against the default data directory.
    /// </remarks>
    internal static void KeepWorkingDirectorySecret(IKeyStoreConfig keyStoreConfig, IJsonRpcConfig jsonRpcConfig)
    {
        if (!string.IsNullOrEmpty(jsonRpcConfig.JwtSecretFile) || IsWritableByOthers(Environment.CurrentDirectory)) return;

        string path = Path.GetFullPath(Path.Join(keyStoreConfig.KeyStoreDirectory, "jwt-secret"));

        if (File.Exists(path)) jsonRpcConfig.JwtSecretFile = path;
    }

    internal static void ConfigureJwtSecret(IKeyStoreConfig keyStoreConfig, IJsonRpcConfig jsonRpcConfig, ILogger logger)
    {
        string keyStoreDirectory = keyStoreConfig.KeyStoreDirectory;
        string oldPath = Path.GetFullPath("keystore/jwt-secret");
        bool sharedWorkingDirectory = IsWritableByOthers(Environment.CurrentDirectory);
        if (sharedWorkingDirectory)
            keyStoreDirectory = GetAppKeyStoreDirectory(keyStoreDirectory, oldPath, logger);

        string newPath = Path.GetFullPath(Path.Join(keyStoreDirectory, "jwt-secret"));
        jsonRpcConfig.JwtSecretFile = newPath;

        // check if jwt-secret file already exists in previous default directory
        if (!File.Exists(newPath) && !sharedWorkingDirectory && File.Exists(oldPath))
        {
            try
            {
                File.Move(oldPath, newPath);

                if (logger.IsWarn) logger.Warn($"Moved JWT secret from {oldPath:hide} to {newPath:hide}");
            }
            catch (Exception ex)
            {
                if (logger.IsError) logger.Error($"Failed moving JWT secret to {newPath:hide}.", SensitiveLogMasking.Enabled ? null : ex);

                jsonRpcConfig.JwtSecretFile = oldPath;
            }
        }
        // Existing secrets keep their working-directory paths, which consensus clients are configured with.
        else if (!File.Exists(newPath))
        {
            jsonRpcConfig.JwtSecretFile = Path.GetFullPath("jwt-secret".GetApplicationResourcePath(keyStoreDirectory));
        }
    }

    private static string GetAppKeyStoreDirectory(string keyStoreDirectory, string oldPath, ILogger logger)
    {
        string appKeyStoreDirectory = Path.GetFullPath(keyStoreDirectory, PathUtils.ExecutingDirectory);
        string appSecretPath = Path.GetFullPath(Path.Join(appKeyStoreDirectory, "jwt-secret"));
        string workingDirectorySecretPath = Path.GetFullPath(Path.Join(keyStoreDirectory, "jwt-secret"));
        if (logger.IsWarn && (SecretMovedAway(workingDirectorySecretPath, appSecretPath) || SecretMovedAway(oldPath, appSecretPath)))
            logger.Warn($"The working directory can be written by its group or by other users, so the JWT secret path changed to {appSecretPath:hide}. Set JsonRpc.JwtSecretFile to keep the previous path.");
        return appKeyStoreDirectory;
    }

    private static bool SecretMovedAway(string previousPath, string newPath) =>
        previousPath != newPath && File.Exists(previousPath);

    private static bool IsWritableByOthers(string directory) =>
        !OperatingSystem.IsWindows() && (File.GetUnixFileMode(directory) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;
}
