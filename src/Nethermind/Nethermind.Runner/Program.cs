// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Db.Rocks;
using Nethermind.Init.Snapshot;
using Nethermind.JsonRpc;
using Nethermind.KeyStore.Config;
using Nethermind.Logging;
using Nethermind.Logging.Microsoft;
using Nethermind.Logging.NLog;
using Nethermind.Runner;
using Nethermind.Runner.Ethereum;
using Nethermind.Runner.Ethereum.Api;
using Nethermind.Runner.Ethereum.Steps;
using Nethermind.Runner.Logging;
using Nethermind.Runner.Monitoring;
using Nethermind.Seq.Config;
using Nethermind.Serialization.Json;
using NLog;
using NLog.Config;
using ILogger = Nethermind.Logging.ILogger;
using NullLogger = Nethermind.Logging.NullLogger;
using DotNettyLoggerFactory = DotNetty.Common.Internal.Logging.InternalLoggerFactory;
using Testably.Abstractions;
#if !DEBUG
using DotNettyLeakDetector = DotNetty.Common.ResourceLeakDetector;
#endif

if (args is [JavaScriptTracerWorker.Command, string parent] && int.TryParse(parent, out int parentProcessId) && parentProcessId > 0)
    return JavaScriptTracerWorker.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), parentProcessId);

if (!BitConverter.IsLittleEndian)
    throw new PlatformNotSupportedException("Nethermind requires a little-endian platform.");

DataFeed.StartTime = Environment.TickCount64;
Console.Title = ProductInfo.Name;
// Increase regex cache size as more added in log coloring matches
Regex.CacheSize = 128;
BlocksConfig.SetDefaultExtraDataWithVersion();
// EventSource stays enabled for EVM stub resolution; without this prometheus-net attaches a permanent Informational
// EventCounter listener to System.Runtime, Kestrel and System.Net on the first scrape.
Prometheus.Metrics.SuppressDefaultMetrics(new Prometheus.SuppressDefaultMetricOptions { SuppressEventCounters = true });

int cancellationExitCode = ExitCodes.SigInt;
ILogger logger = new(SimpleConsoleLogger.Instance);
ProcessExitSource? processExitSource = default;
string unhandledError = "A critical error has occurred";
int maskingConfigLoaded = 0;
SensitiveLogMasking.Enabled = true;
Option<string>[] deprecatedOptions =
[
    BasicOptions.ConfigurationDirectory,
    BasicOptions.DatabasePath,
    BasicOptions.LoggerConfigurationSource,
    BasicOptions.PluginsDirectory
];

CrashReporter crashReporter = new();
AppDomain.CurrentDomain.UnhandledException += (sender, e) => crashReporter.Report(reason =>
{
    ILogger criticalLogger = GetCriticalLogger();

    if (e.ExceptionObject is Exception ex)
        LogCriticalException(criticalLogger, reason is null ? $"{unhandledError}." : $"{unhandledError}. {reason}", ex);
    else
        criticalLogger.Error($"{unhandledError}: {e.ExceptionObject:hide}");
});

try
{
    return await ConfigureAsync(args);
}
catch (Exception ex)
{
    ILogger criticalLogger = GetCriticalLogger();

    ex = ex is AggregateException { InnerException: { } innerException } ? innerException : ex;

    LogCriticalException(criticalLogger, $"{unhandledError}.", ex);

    return ex is IExceptionWithExitCode exc ? exc.ExitCode : ExitCodes.GeneralError;
}
finally
{
    NLogManager.Shutdown();
}

void LogCriticalException(ILogger criticalLogger, string message, Exception ex)
{
    if (Volatile.Read(ref maskingConfigLoaded) == 0 || SensitiveLogMasking.Enabled)
    {
        string detail = ex switch
        {
            ConfigurationFileNotFoundException => ex.Message,
            System.Configuration.ConfigurationErrorsException { InnerException: JsonException jsonError } =>
                $"Invalid JSON at line {jsonError.LineNumber + 1}, byte position {jsonError.BytePositionInLine + 1}.",
            _ => $"Exception: {ex.GetType().Name}"
        };
        criticalLogger.Error($"{message} {detail}");
    }
    else
        criticalLogger.Error(message, ex);
}

async Task<int> ConfigureAsync(string[] args)
{
    RootCommand rootCommand = CreateRootCommand();
    ParseResult parseResult = rootCommand.Parse(args);

    // Suppress logs if run with `--help` or `--version`
    bool silent = parseResult.CommandResult.Children
        .Any(c => c is OptionResult { Option: HelpOption or VersionOption });

    ConsoleHelpers.EnableConsoleColorOutput();

    ConfigureLogger(parseResult);

    if (!silent)
    {
        logger.Info("Nethermind is starting up");
        logger.Info($"Version: {ProductInfo.Version}");
    }

    // Does not wait for the runner to stop: the thread that called Environment.Exit can be one the stop waits for.
    AppDomain.CurrentDomain.ProcessExit += (_, _) => processExitSource?.Exit(ExitCodes.SigTerm);
    GlobalDiagnosticsContext.Set("version", ProductInfo.Version);

    PluginLoader pluginLoader = new(
        PluginsDirectory.Resolve(parseResult.GetValue(BasicOptions.PluginsDirectory), PathUtils.ExecutingDirectory, Environment.CurrentDirectory),
        new RealFileSystem(),
        silent ? NullLogger.Instance : logger,
        NethermindPlugins.EmbeddedPlugins
    );
    pluginLoader.Load();

    try
    {
        CheckForDeprecatedOptions(parseResult);

        // leaving here as an example of adding Debug plugin
        // IPluginLoader mevLoader = SinglePluginLoader<MevPlugin>.Instance;
        // CompositePluginLoader pluginLoader = new (pluginLoader, mevLoader);

        TypeDiscovery.Initialize(typeof(INethermindPlugin));

        AddConfigurationOptions(rootCommand);

        Task<int>? runner = null;
        rootCommand.SetAction((result, token) => runner = RunUntilExitAsync(result, pluginLoader, token));

        parseResult = rootCommand.Parse(args);
        parseResult.InvocationConfiguration.EnableDefaultExceptionHandler = false;
        parseResult.InvocationConfiguration.ProcessTerminationTimeout = Timeout.InfiniteTimeSpan;

        // The default error action follows the errors with the help for every config option, which buries them.
        if (parseResult.Action is ParseErrorAction)
        {
            // Flushed first so that the errors are the last lines logged.
            pluginLoader.LogDiagnostics();
            return BasicOptions.ReportParseErrors(parseResult, logger);
        }

        int exitCode = await parseResult.InvokeAsync();

        // A signal during the runner's synchronous start ends the invocation with the signal's code while the runner
        // still runs, so the runner's own result is awaited and reported instead.
        return runner is null ? exitCode : await runner;
    }
    finally
    {
        pluginLoader.LogDiagnostics();
    }
}

async Task<int> RunUntilExitAsync(ParseResult parseResult, PluginLoader pluginLoader, CancellationToken cancellationToken)
{
    // The handlers of a signal run from the last registered to the first, so these run before the handlers that
    // System.CommandLine registered before invoking this action, which cancel the token. After a signal during the
    // synchronous start, System.CommandLine returns early and removes its handlers while the runner still stops;
    // cancelling the default handling here keeps a later signal from ending the process before the stop completes.
    using PosixSignalRegistration sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        Volatile.Write(ref cancellationExitCode, ExitCodes.SigTerm);
        context.Cancel = true;
    });
    using PosixSignalRegistration sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, static context => context.Cancel = true);

    return await RunAsync(parseResult, pluginLoader, cancellationToken);
}

async Task<int> RunAsync(ParseResult parseResult, PluginLoader pluginLoader, CancellationToken cancellationToken)
{
    (IConfigProvider configProvider, string? configFile) = CreateConfigProvider(parseResult);
    IInitConfig initConfig = configProvider.GetConfig<IInitConfig>();
    if (initConfig.KeccakCacheBits is int keccakCacheBits)
    {
        if (keccakCacheBits is < KeccakCache.Configuration.MinBucketBits or > KeccakCache.Configuration.MaxBucketBits)
        {
            logger.Warn($"{nameof(IInitConfig.KeccakCacheBits)} must be between {KeccakCache.Configuration.MinBucketBits} and {KeccakCache.Configuration.MaxBucketBits}. Using the default Keccak cache size.");
        }
        else if (!KeccakCache.Configuration.TrySetBucketBits(keccakCacheBits))
        {
            logger.Warn($"{nameof(IInitConfig.KeccakCacheBits)} was ignored because the Keccak cache was already initialized or configured.");
        }
    }
    SensitiveLogMasking.Enabled = initConfig.MaskSensitiveData;
    Volatile.Write(ref maskingConfigLoaded, 1);
    pluginLoader.LogDiagnostics();
    if (configFile is not null) logger.Info($"Loading configuration from {configFile:hide}");
    IKeyStoreConfig keyStoreConfig = configProvider.GetConfig<IKeyStoreConfig>();
    ISnapshotConfig snapshotConfig = configProvider.GetConfig<ISnapshotConfig>();
    IJsonRpcConfig jsonRpcConfig = configProvider.GetConfig<IJsonRpcConfig>();
    IPluginConfig pluginConfig = configProvider.GetConfig<IPluginConfig>();

    pluginLoader.OrderPlugins(pluginConfig);

    // An empty value from the configuration would otherwise resolve to the data directory itself, which --purge-db deletes
    if (string.IsNullOrWhiteSpace(initConfig.BaseDbPath)) initConfig.BaseDbPath = "db";
    if (string.IsNullOrWhiteSpace(initConfig.LogDirectory)) initConfig.LogDirectory = "logs";
    if (string.IsNullOrWhiteSpace(keyStoreConfig.KeyStoreDirectory)) keyStoreConfig.KeyStoreDirectory = "keystore";

    string configuredDbPath = initConfig.BaseDbPath;
    string? dataDirectory = parseResult.GetValue(BasicOptions.DataDirectory);
    string? dbDir = parseResult.GetValue(BasicOptions.DatabasePath);
    if (!string.IsNullOrWhiteSpace(dbDir))
        dbDir = UserPath.Resolve(dbDir, "--db-dir", d => DataDirectory.HoldsData(configuredDbPath, d), PathUtils.ExecutingDirectory, Environment.CurrentDirectory, logger);
    ResolveDataDirectory(dataDirectory, dbDir, initConfig, keyStoreConfig, snapshotConfig, jsonRpcConfig);

    IpMasker.Enabled = initConfig.MaskIpsInLogs;
    NLogManager logManager = new(initConfig.LogFileName, initConfig.LogDirectory, initConfig.LogRules);
    DotNettyLoggerFactory.DefaultFactory = new NethermindLoggerFactory(logManager, lowerLogLevel: true);
#if !DEBUG
    DotNettyLeakDetector.Level = DotNettyLeakDetector.DetectionLevel.Disabled;
#endif

    logger = logManager.GetClassLogger<Program>();

    ConfigureSeqLogger(configProvider);
    ResolveDatabaseDirectory(dbDir, configuredDbPath, !string.IsNullOrWhiteSpace(dataDirectory), initConfig);

    if (parseResult.GetValue(BasicOptions.PurgeDb))
    {
        PurgeDatabaseDirectory(initConfig.BaseDbPath);
    }
    else if (parseResult.GetValue(BasicOptions.ForceResync))
    {
        PurgeDatabaseDirectory(initConfig.BaseDbPath, preserveNetwork: true);
    }

    DatabasePurger.DeleteOrphan(initConfig.BaseDbPath, "bloom", logger);

    logger.Info("Configuration complete");

    EthereumJsonSerializer serializer = new();

    if (logger.IsInfo)
    {
        StringBuilder nonDefaults = new();
        int count = 0;
        Action<Type, Exception> onConfigError = (configType, error) =>
        {
            if (logger.IsWarn) logger.Warn($"Skipped {configType.Name} in non-default config diff: {error.Message}");
        };

        foreach (NonDefaultConfigValue entry in configProvider.GetNonDefaultValues(onConfigError))
        {
            nonDefaults.Append("\n  ");
            if (entry.Category is not null) nonDefaults.Append(entry.Category).Append('.');
            nonDefaults.Append(entry.Name).Append(" = ").Append(serializer.Serialize(entry.ValueForLog(SensitiveLogMasking.Enabled)));
            count++;
        }

        if (count == 0)
        {
            logger.Info("Configuration: all values at defaults.");
        }
        else
        {
            nonDefaults.Insert(0, $"Configuration: {count} non-default value(s):");
            logger.Info(nonDefaults.ToString());
        }
    }

    if (logger.IsDebug)
    {
        logger.Debug($"Server GC:           {GCSettings.IsServerGC}");
        logger.Debug($"GC latency mode:     {GCSettings.LatencyMode}");
        logger.Debug($"LOH compaction mode: {GCSettings.LargeObjectHeapCompactionMode}");
    }

    if (logger.IsInfo) logger.Info($"RocksDB: v{DbOnTheRocks.GetRocksDbVersion()}");

    ProcessExitSource exitSource = new(CancellationToken.None);
    processExitSource = exitSource;
    // Runs at once if the token is already cancelled; reads the code when the token is cancelled, after the runner's
    // SIGTERM handler has recorded it.
    using CancellationTokenRegistration onCancel =
        cancellationToken.Register(() => exitSource.Exit(Volatile.Read(ref cancellationExitCode)));
    ApiBuilder apiBuilder = new(processExitSource!, configProvider, logManager);
    IList<INethermindPlugin> plugins = await pluginLoader.LoadPlugins(configProvider, apiBuilder.ChainSpec);
    EthereumRunner ethereumRunner = apiBuilder.CreateEthereumRunner(plugins, parseResult.GetValue(BasicOptions.Command));

    try
    {
        await ethereumRunner.Start(processExitSource.Token);
        await processExitSource.ExitTask;
    }
    catch (OperationCanceledException)
    {
        if (logger.IsTrace) logger.Trace("Nethermind operation was canceled.");
    }
    catch (Exception ex)
    {
        if (logger.IsError) LogCriticalException(logger, unhandledError, ex);

        processExitSource.Exit(ex is IExceptionWithExitCode withExit ? withExit.ExitCode : ExitCodes.GeneralError);
    }

    logger.Info("Nethermind is shutting down... Please wait until all activities are stopped.");

    await ethereumRunner.StopAsync();

    logger.Info("Nethermind is shut down");

    return processExitSource.ExitCode;
}

void AddConfigurationOptions(Command command)
{
    static Option CreateOption<T>(Type configType, string name, string? alias)
    {
        string? category = ConfigExtensions.GetCategoryName(configType);
        alias = string.IsNullOrWhiteSpace(alias) ? name : alias;

        return new Option<T>($"--{category}.{name}", $"--{category}-{alias}".ToLowerInvariant());
    }

    IEnumerable<Type> configTypes = TypeDiscovery
        .FindNethermindBasedTypes(typeof(IConfig))
        .Where(ct => ct.IsInterface);

    foreach (Type configType in
        configTypes.Where(ct => !ct.IsAssignableTo(typeof(INoCategoryConfig))).OrderBy(c => c.Name))
    {
        ConfigCategoryAttribute? typeLevel = configType.GetCustomAttribute<ConfigCategoryAttribute>();

        if (typeLevel is not null && typeLevel.DisabledForCli)
            continue;

        bool categoryHidden = typeLevel?.HiddenFromDocs == true;

        foreach (PropertyInfo prop in
            configType.GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.Name))
        {
            ConfigItemAttribute? configItemAttr = prop.GetCustomAttribute<ConfigItemAttribute>();

            if (configItemAttr?.DisabledForCli != true)
            {
                Option option = prop.PropertyType == typeof(bool)
                    ? CreateOption<bool>(configType, prop.Name, configItemAttr?.CliOptionAlias)
                    : CreateOption<string>(configType, prop.Name, configItemAttr?.CliOptionAlias);

                string? description = configItemAttr?.Description;

                if (!string.IsNullOrEmpty(configItemAttr?.DefaultValue))
                {
                    string defaultValue = $"Defaults to `{configItemAttr.DefaultValue}`.";

                    description = string.IsNullOrEmpty(description)
                        ? defaultValue
                        : $"{description} {defaultValue}";
                }

                option.Description = description;
                option.HelpName = "value";
                option.Hidden = categoryHidden || configItemAttr?.HiddenFromDocs == true;

                command.Add(option);
            }

            if (configItemAttr?.IsPortOption == true)
                ConfigExtensions.AddPortOptionName(configType, prop.Name);
        }
    }
}

void CheckForDeprecatedOptions(ParseResult parseResult)
{
    foreach (Token token in parseResult.Tokens)
    {
        foreach (Option option in deprecatedOptions)
        {
            if (option.Aliases.Contains(token.Value, StringComparison.Ordinal))
                logger.Warn($"{token} option is deprecated. Use {option.Name} instead.");
        }
    }
}

void ConfigureLogger(ParseResult parseResult)
{
    string nLogConfig = Path.GetFullPath(
        parseResult.GetValue(BasicOptions.LoggerConfigurationSource)
            ?? "NLog.config".GetApplicationResourcePath());

    try
    {
        LogManager.Configuration = new XmlLoggingConfiguration(nLogConfig);
    }
    catch (Exception ex)
    {
        logger.Error($"Failed to load logging configuration file: {ex.GetType().Name}.");
        return;
    }

    using NLogManager logManager = new();

    logger = logManager.GetClassLogger<Program>();

    NLogConfigurator.ConfigureWordHighlighting(nLogConfig, logger);
    NLogConfigurator.ConfigureCommandLineOverrides(
        parseResult.GetValue(BasicOptions.LogLevel),
        parseResult.GetValue(BasicOptions.LoggingFormat)!,
        logger);
}

void ConfigureSeqLogger(IConfigProvider configProvider)
{
    ISeqConfig seqConfig = configProvider.GetConfig<ISeqConfig>();

    if (!seqConfig.MinLevel.Equals("Off", StringComparison.Ordinal) && logger.IsInfo)
        logger.Info($"Seq logging is enabled on {SensitiveLogMasking.SafeUrl(seqConfig.ServerUrl)} with level of {seqConfig.MinLevel}");

    NLogConfigurator.ConfigureSeq(seqConfig, logger);
}

(IConfigProvider ConfigProvider, string? ConfigFile) CreateConfigProvider(ParseResult parseResult)
{
    ConfigProvider configProvider = new();
    Dictionary<string, string> configArgs = [];

    foreach (SymbolResult child in parseResult.CommandResult.Children)
    {
        if (child is OptionResult result && !result.Implicit)
        {
            bool isBoolean = result.Option.GetType().GenericTypeArguments.SingleOrDefault() == typeof(bool);
            string value = isBoolean
                ? result.GetValueOrDefault<bool>().ToString().ToLowerInvariant()
                : result.GetValueOrDefault<string>();

            if (value is not null)
                configArgs.Add(result.Option.Name.TrimStart('-'), value);
        }
    }

    IConfigSource argsSource = new ArgsConfigSource(configArgs);
    configProvider.AddSource(argsSource);
    configProvider.AddSource(new EnvConfigSource());

    string config = parseResult.GetValue(BasicOptions.Configuration)
        ?? Environment.GetEnvironmentVariable("NETHERMIND_CONFIG")
        ?? "mainnet";

    (JsonConfigSource source, string? configFile) = CreateConfigSource(config, parseResult.GetValue(BasicOptions.ConfigurationDirectory));
    configProvider.AddSource(source);
    configProvider.Initialize();

    (string ErrorMsg, IList<(IConfigSource Source, string? Category, string Name)> Errors) = configProvider.FindIncorrectSettings();

    if (Errors.Any())
        logger.Warn($"Invalid configuration settings:\n{ErrorMsg}");

    foreach (string warning in configProvider.GetObsoleteSettingWarnings())
        logger.Warn(warning);

    return (configProvider, configFile);
}

(JsonConfigSource Source, string? ConfigFile) CreateConfigSource(string config, string? configsDir)
{
    string? configFile = ConfigFileLocator.Find(config, configsDir);

    if (configFile is not null)
    {
        return (new JsonConfigSource(configFile), configFile);
    }

    using Stream stream = BuiltInConfigs.Open(config)
        ?? throw new ConfigurationFileNotFoundException(config);

    if (configsDir is not null)
        logger.Warn($"Configuration '{config}' not found in --configs-dir. Loading the built-in configuration.");
    else
        logger.Info($"Loading built-in configuration {config}");

    // The node used to read configs/ next to the binary, so an edited or mounted file there is now ignored.
    string oldConfigFile = Path.Join(AppContext.BaseDirectory, "configs", Path.ChangeExtension(config, ".json"));

    if (File.Exists(oldConfigFile))
        logger.Warn("A configuration file next to the binary is ignored. To use it, set --config to its path.");

    return (new JsonConfigSource(stream), null);
}

RootCommand CreateRootCommand()
{
    RootCommand rootCommand =
    [
        BasicOptions.Command,
        BasicOptions.Configuration,
        BasicOptions.ConfigurationDirectory,
        BasicOptions.DatabasePath,
        BasicOptions.DataDirectory,
        BasicOptions.ForceResync,
        BasicOptions.LoggerConfigurationSource,
        BasicOptions.LogLevel,
        BasicOptions.LoggingFormat,
        BasicOptions.PluginsDirectory,
        BasicOptions.PurgeDb
    ];

    rootCommand.Description = "Nethermind Ethereum execution client";

    VersionOption? versionOption = (VersionOption?)rootCommand.Children.SingleOrDefault(c => c is VersionOption);

    if (versionOption is not null)
    {
        versionOption.Action = new AsynchronousCommandLineAction(parseResult =>
        {
            parseResult.InvocationConfiguration.Output.WriteLine($"""
                Version:     {ProductInfo.Version}
                Commit:      {ProductInfo.Commit}
                Source date: {ProductInfo.SourceDate:u}
                Runtime:     {ProductInfo.Runtime}
                Platform:    {ProductInfo.OS} {ProductInfo.OSArchitecture}
                """);

            return ExitCodes.Ok;
        });
    }

    return rootCommand;
}

ILogger GetCriticalLogger() => NLogConfigurator.GetCriticalLogger(logger);

void ResolveDatabaseDirectory(string? path, string configuredDbPath, bool dataDirPassed, IInitConfig initConfig)
{
    initConfig.BaseDbPath = DatabaseDirectory.Resolve(path, configuredDbPath, initConfig.BaseDbPath, dataDirPassed, logger);

    if (!string.IsNullOrWhiteSpace(path) && logger.IsInfo) logger.Info($"{nameof(initConfig.BaseDbPath)}: {Path.GetFullPath(initConfig.BaseDbPath):hide}");
}

void PurgeDatabaseDirectory(string basePath, bool preserveNetwork = false) =>
    DatabasePurger.Purge(basePath, preserveNetwork, logger);

void ResolveDataDirectory(string? path, string? dbDir, IInitConfig initConfig, IKeyStoreConfig keyStoreConfig, ISnapshotConfig snapshotConfig, IJsonRpcConfig jsonRpcConfig)
{
    // Earlier versions ignored Init.DataDir for the data, but not for the files that DiscoveryModule resolves against it
    bool keepInitDataDir = string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(initConfig.DataDir);
    // Earlier versions kept a database there even with --db-dir, if --data-dir was passed and the --db-dir location held none,
    // and the static and trusted node files even with the rest of the data next to the executable
    string? dataDirDbPath = string.IsNullOrWhiteSpace(dbDir) || (!string.IsNullOrWhiteSpace(path) && !DataDirectory.HoldsData(initConfig.BaseDbPath, dbDir))
        ? initConfig.BaseDbPath
        : null;
    Func<string, bool> isInUse = d => DataDirectory.IsInUse(dataDirDbPath, keyStoreConfig.KeyStoreDirectory, initConfig.StaticNodesPath, initConfig.TrustedNodesPath, d);

    if (!string.IsNullOrWhiteSpace(path))
        path = UserPath.Resolve(path, "--data-dir", isInUse, PathUtils.ExecutingDirectory, Environment.CurrentDirectory, logger);
    else if (!string.IsNullOrWhiteSpace(initConfig.DataDir))
        initConfig.DataDir = UserPath.Resolve(initConfig.DataDir, "Init.DataDir", isInUse, PathUtils.ExecutingDirectory, Environment.CurrentDirectory, logger);

    if (string.IsNullOrWhiteSpace(path))
    {
        StartRpc.KeepWorkingDirectorySecret(keyStoreConfig, jsonRpcConfig);
        // With --db-dir, the database does not depend on the data directory
        path = DataDirectory.Resolve(initConfig.DataDir, string.IsNullOrWhiteSpace(dbDir) ? initConfig.BaseDbPath : null, keyStoreConfig.KeyStoreDirectory, initConfig.LogDirectory, PathUtils.ExecutingDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), logger);
    }

    string newDbPath = initConfig.BaseDbPath.GetApplicationResourcePath(path);
    string newLogDirectory = initConfig.LogDirectory.GetApplicationResourcePath(path);
    string newKeyStorePath = keyStoreConfig.KeyStoreDirectory.GetApplicationResourcePath(path);
    string newSnapshotPath = snapshotConfig.SnapshotDirectory.GetApplicationResourcePath(path);

    if (logger.IsInfo)
    {
        logger.Info($"{nameof(initConfig.BaseDbPath)}: {Path.GetFullPath(newDbPath):hide}");
        logger.Info($"{nameof(initConfig.LogDirectory)}: {Path.GetFullPath(newLogDirectory):hide}");
        logger.Info($"{nameof(keyStoreConfig.KeyStoreDirectory)}: {Path.GetFullPath(newKeyStorePath):hide}");

        if (snapshotConfig.Enabled)
            logger.Info($"{nameof(snapshotConfig.SnapshotDirectory)}: {Path.GetFullPath(newSnapshotPath):hide}");
    }

    initConfig.BaseDbPath = newDbPath;
    if (!keepInitDataDir) initConfig.DataDir = path;
    initConfig.LogDirectory = newLogDirectory;
    keyStoreConfig.KeyStoreDirectory = newKeyStorePath;
    snapshotConfig.SnapshotDirectory = newSnapshotPath;
    jsonRpcConfig.RpcRecorderBaseFilePath = jsonRpcConfig.RpcRecorderBaseFilePath.GetApplicationResourcePath(path);
}

static class BasicOptions
{
    public static Argument<string?> Command { get; } = new("command")
    {
        Description = "A standalone command to run instead of the node. Runs only that command and exits; an unknown name lists what is available.",
        Arity = ArgumentArity.ZeroOrOne,
        // An unrecognized option is otherwise taken as the command name.
        Validators =
        {
            static result =>
            {
                if (result.Tokens is [Token token] && token.Value.StartsWith('-'))
                    result.AddError($"Unrecognized option '{token.Value}'.");
            }
        }
    };

    /// <summary>Logs the errors of a command line that failed to parse.</summary>
    /// <remarks>
    /// An unrecognized option is logged before the other errors because the value that follows it
    /// is reported as an unrecognized argument.
    /// </remarks>
    /// <returns>
    /// <see cref="ExitCodes.UnrecognizedOption"/> if an option or argument was not recognized;
    /// otherwise, <see cref="ExitCodes.GeneralError"/>.
    /// </returns>
    public static int ReportParseErrors(ParseResult parseResult, ILogger logger)
    {
        List<string> messages = [];
        int unrecognizedOptions = 0;

        foreach (ParseError error in parseResult.Errors)
        {
            if (error.SymbolResult is ArgumentResult result && result.Argument == Command)
                messages.Insert(unrecognizedOptions++, error.Message);
            else
                messages.Add(error.Message);
        }

        foreach (string message in messages)
            logger.Error(message);

        bool unrecognized = unrecognizedOptions > 0 || parseResult.UnmatchedTokens.Count > 0;
        // A stray argument cannot be an option that was removed.
        bool unrecognizedOption = unrecognizedOptions > 0 || parseResult.UnmatchedTokens.Any(static token => token.StartsWith('-'));

        logger.Error(unrecognizedOption
            ? "Run with --help to list the available options. An option that worked in an earlier version may have been removed; check the release notes."
            : "Run with --help to list the available options.");

        return unrecognized ? ExitCodes.UnrecognizedOption : ExitCodes.GeneralError;
    }

    public static Option<string> Configuration { get; } =
        new("--config", "-c")
        {
            Description = "The path to a configuration file, or the name of a built-in configuration (for example, mainnet or sepolia).",
            HelpName = "network or file name"
        };

    public static Option<string> ConfigurationDirectory { get; } =
        new("--configs-dir", "--configsDirectory", "-cd")
        {
            Description = "The path to a directory with your own configuration files. A name given with --config is looked up in this directory before the built-in configurations.",
            HelpName = "path"
        };

    public static Option<string> DatabasePath { get; } = new("--db-dir", "--baseDbPath", "-d")
    {
        Description = "The parent directory for the database. The configured database path (for example, nethermind_db/mainnet) is created under it, unless that path is absolute. Takes precedence over --data-dir for the database. A relative path resolves against the working directory.",
        HelpName = "path"
    };

    public static Option<string> DataDirectory { get; } = new("--data-dir", "--datadir", "-dd")
    {
        Description = "The path to the Nethermind data directory. Defaults to the nethermind directory in the per-user data directory of the OS (%LOCALAPPDATA% on Windows, ~/Library/Application Support on macOS, $XDG_DATA_HOME or ~/.local/share on Linux), or to the executable directory if it already holds a database or keystore. A relative path resolves against the working directory.",
        HelpName = "path"
    };

    public static Option<bool> ForceResync { get; } = CreateForceResyncOption();

    private static Option<bool> CreateForceResyncOption()
    {
        Option<bool> option = new("--force-resync")
        {
            Description = "Deletes all database files except peer and discovery data, forcing a full resync on startup.",
            DefaultValueFactory = _ => false
        };

        option.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<bool>() && result.Parent?.GetValue(PurgeDb) == true)
                result.AddError("Cannot use --force-resync and --purge-db together. Choose one.");
        });

        return option;
    }

    public static Option<string> LoggerConfigurationSource { get; } =
        new("--logger-config", "--loggerConfigSource", "-lcs")
        {
            Description = "The path to the logging configuration file.",
            HelpName = "path"
        };

    public static Option<string> LoggingFormat { get; } = new("--logging-format")
    {
        Description = "Console log output format. Allowed values: plain, ecs, gcp, logstash, gelf.",
        HelpName = "format",
        DefaultValueFactory = _ => "plain"
    };

    public static Option<string> LogLevel { get; } = new("--log", "-l")
    {
        Description = "Log level (severity). Allowed values: off, trace, debug, info, warn, error.",
        HelpName = "level"
    };

    public static Option<string> PluginsDirectory { get; } =
        new("--plugins-dir", "--pluginsDirectory", "-pd")
        {
            Description = "The path to the Nethermind plugins directory. A relative path resolves against the working directory.",
            HelpName = "path"
        };

    public static Option<bool> PurgeDb { get; } = new("--purge-db")
    {
        Description = "Deletes the entire database directory, including peer and discovery data.",
        DefaultValueFactory = _ => false
    };
}

class AsynchronousCommandLineAction(Func<ParseResult, int> action) : SynchronousCommandLineAction
{
    private readonly Func<ParseResult, int> _action = action ?? throw new ArgumentNullException(nameof(action));

    /// <inheritdoc />
    public override int Invoke(ParseResult parseResult) => _action(parseResult);
}

file sealed class ConfigurationFileNotFoundException(string config) : FileNotFoundException(ConfigFileLocator.NotFoundMessage(config));
