// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Runner.Ethereum.Modules;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Runner.Ethereum.Api;

public class ApiBuilder
{
    private readonly IConfigProvider _configProvider;
    private readonly EthereumJsonSerializer _jsonSerializer;
    private readonly ILogManager _logManager;
    private readonly ILogger _logger;
    private readonly IInitConfig _initConfig;
    private readonly IProcessExitSource _processExitSource;
    public ChainSpec ChainSpec { get; }

    private int _apiCreated;

    public ApiBuilder(IProcessExitSource processExitSource, IConfigProvider configProvider, ILogManager logManager)
    {
        _logManager = logManager ?? throw new ArgumentNullException(nameof(logManager));
        _logger = _logManager.GetClassLogger<ApiBuilder>();
        _processExitSource = processExitSource;
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _initConfig = configProvider.GetConfig<IInitConfig>();
        IJsonRpcConfig? jsonRpcConfig = configProvider.GetConfig<IJsonRpcConfig>();
        EthereumJsonSerializer.StrictHexFormat = jsonRpcConfig.StrictHexFormat;
        _jsonSerializer = new EthereumJsonSerializer(jsonRpcConfig.JsonSerializationMaxDepth);
        ChainSpec = LoadChainSpec(_jsonSerializer);
    }

    /// <summary>Builds the container and resolves the runner.</summary>
    /// <param name="plugins">The enabled plugins, whose modules join the container.</param>
    /// <param name="command">
    /// The standalone command to run instead of the node, or <c>null</c> to start a node.
    /// </param>
    public EthereumRunner CreateEthereumRunner(IEnumerable<INethermindPlugin> plugins, string? command)
    {
        bool wasCreated = Interlocked.CompareExchange(ref _apiCreated, 1, 0) == 1;
        if (wasCreated)
        {
            throw new NotSupportedException("Creation of multiple APIs not supported.");
        }

        ContainerBuilder containerBuilder = new ContainerBuilder()
            .AddModule(new NethermindRunnerModule(
                _jsonSerializer,
                ChainSpec,
                _configProvider,
                _processExitSource,
                plugins,
                command,
                _logManager));

        IContainer container = containerBuilder.Build();
        SetLoggerVariables(ChainSpec);
        return container.Resolve<EthereumRunner>();
    }

    private ChainSpec LoadChainSpec(EthereumJsonSerializer ethereumJsonSerializer)
    {
        if (_logger.IsDebug) _logger.Debug($"Loading chain spec from {_initConfig.ChainSpecPath:hide}");

        ThisNodeInfo.AddInfo("Chainspec    :", _initConfig.ChainSpecPath, sensitive: true);

        ChainSpecFileLoader loader = new(ethereumJsonSerializer, _logManager, _initConfig.OverrideBogotaTimestamp);
        ChainSpec chainSpec = loader.LoadEmbeddedOrFromFile(_initConfig.ChainSpecPath);

        if (_initConfig.OverrideBogotaTimestamp is not null && _logger.IsInfo)
            _logger.Info($"Bogota activation timestamp overridden to {_initConfig.OverrideBogotaTimestamp}");

        //overwriting NetworkId which is useful for some devnets (like bloatnet)
        if (_initConfig.NetworkId is not null)
        {
            chainSpec.NetworkId = (ulong)_initConfig.NetworkId;
        }

        return chainSpec;
    }

    private void SetLoggerVariables(ChainSpec chainSpec)
    {
        _logManager.SetGlobalVariable("chain", chainSpec.Name);
        _logManager.SetGlobalVariable("chainId", chainSpec.ChainId);
        _logManager.SetGlobalVariable("engine", chainSpec.SealEngineType);
    }
}
