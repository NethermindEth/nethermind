// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Autofac.Core;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Arkiv.State;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Tracing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Exceptions;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks.Config;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Init.Modules;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Network;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Arkiv;

/// <summary>
/// Runs Nethermind as an execution node of an Arkiv database chain (Rabdi and the other GolemDB networks):
/// a post-merge Ethereum chain whose execution is Arkiv's no-EVM entity engine over GolemDB, and whose header
/// <c>stateRoot</c> is GolemDB's commitment.
/// </summary>
/// <remarks>
/// Everything Ethereum about the chain — blocks, transactions, receipts, the Engine API, devp2p, the base-fee
/// floor (the chain spec's <c>Eip1559BaseFeeMinValue</c>) — is Nethermind's own. What this plugin replaces:
/// <list type="bullet">
/// <item>user transaction execution, by Arkiv's executor (<see cref="ArkivBlockProcessor"/>, <see cref="ArkivTransactionProcessor"/>);</item>
/// <item>the header state root, by GolemDB's (<see cref="ArkivGenesisBuilder"/>, <see cref="ArkivWorldStateManager"/>);</item>
/// <item>the <c>arkiv_*</c> RPC namespace (<see cref="ArkivRpcModule"/>);</item>
/// <item>state sync: the rows of a peer's GolemDB state over <c>arkiv/1</c> instead of snap (<see cref="ArkivStateSyncRunner"/>), and
/// the store's block as the node's full state (<see cref="ArkivFullStateFinder"/>);</item>
/// <item>execution witnesses, which an Arkiv node does not build: their Engine API methods and SSZ-REST endpoints are not
/// advertised (<see cref="ArkivEngineCapabilities"/>, <see cref="ArkivSszEndpoints"/>), and every way to a witness is refused
/// (<see cref="ArkivWitnessRefusal"/>).</item>
/// </list>
/// </remarks>
public sealed class ArkivPlugin(IArkivConfig config, ChainSpec chainSpec) : INethermindPlugin
{
    private readonly ISyncConfig? _syncConfig;
    private readonly IPruningConfig? _pruningConfig;
    private readonly IMergeConfig? _mergeConfig;
    private readonly IJsonRpcConfig _jsonRpcConfig = new JsonRpcConfig();

    /// <summary>
    /// The plugin with the sync and pruning settings: <see cref="Module"/> refuses those an Arkiv node cannot run with
    /// (<see cref="ArkivModule.RefuseUnsupportedConfiguration"/>).
    /// </summary>
    public ArkivPlugin(IArkivConfig config, ChainSpec chainSpec, ISyncConfig syncConfig, IPruningConfig pruningConfig)
        : this(config, chainSpec)
    {
        _syncConfig = syncConfig;
        _pruningConfig = pruningConfig;
    }

    /// <summary>
    /// The plugin as the plugin loader makes it, which takes the constructor with the most parameters it can supply:
    /// <see cref="Module"/> refuses the sync, pruning and block-building settings an Arkiv node cannot run with
    /// (<see cref="ArkivModule.RefuseUnsupportedConfiguration"/>).
    /// </summary>
    public ArkivPlugin(IArkivConfig config, ChainSpec chainSpec, ISyncConfig syncConfig, IPruningConfig pruningConfig, IMergeConfig mergeConfig, IJsonRpcConfig jsonRpcConfig)
        : this(config, chainSpec, syncConfig, pruningConfig)
    {
        _mergeConfig = mergeConfig;
        _jsonRpcConfig = jsonRpcConfig;
    }

    public string Name => "Arkiv";
    public string Description => "Arkiv database-chain (GolemDB) execution";
    public string Author => "Nethermind";
    public bool Enabled => config.Enabled;

    public IModule Module
    {
        get
        {
            // During composition, before the synchronizer's modules choose their feeds from these settings. The
            // two-parameter constructor has none of them, and nothing is checked.
            if (_syncConfig is not null && _pruningConfig is not null)
            {
                if (config.StateSync) _syncConfig.FastSync = _syncConfig.SnapSync = true;
                ArkivModule.RefuseUnsupportedConfiguration(config, _syncConfig, _pruningConfig, _mergeConfig);
            }
            return new ArkivModule(chainSpec, _jsonRpcConfig.Timeout);
        }
    }
}

/// <param name="chainSpec">The network's chain spec, or its genesis file.</param>
/// <param name="rpcTimeout">How long an <c>arkiv_*</c> read waits for its turn, in milliseconds (<see cref="IJsonRpcConfig.Timeout"/>).</param>
public sealed class ArkivModule(ChainSpec chainSpec, int rpcTimeout = 20000) : Module
{
    public const string DbName = "arkiv";

    /// <summary>How many <c>arkiv_*</c> state reads run at the same time, as in arkiv-reth; the others wait for their turn.</summary>
    internal const int MaxConcurrentReads = 32;

    /// <summary>Refuses the settings an Arkiv node cannot run with, naming them and what to set instead.</summary>
    /// <remarks>
    /// Full pruning visits the account trie from the header's state root, which on an Arkiv chain is GolemDB's, so no run
    /// of it could succeed; with it off, neither <c>admin_prune</c> nor an automatic trigger has a pruner to start. Fast or
    /// snap sync without <see cref="IArkivConfig.StateSync"/> would leave the node waiting for a state nothing fetches.
    /// Simulated block production builds a payload at a forkchoice update without payload attributes that the stock
    /// handler takes as far as payload building, the one <see cref="ArkivForkchoiceUpdatedHandler"/> applies before it
    /// refuses attributes with withdrawals included; that setting is checked only when given.
    /// </remarks>
    /// <exception cref="InvalidConfigurationException">One of these settings, or combinations, is on.</exception>
    internal static void RefuseUnsupportedConfiguration(IArkivConfig arkiv, ISyncConfig sync, IPruningConfig pruning, IMergeConfig? merge = null)
    {
        if (pruning.Mode.IsFull())
        {
            throw new InvalidConfigurationException(
                $"Arkiv cannot run full pruning, which Pruning.Mode={pruning.Mode} enables (Hybrid is the default when it is not set): full pruning reads the account trie at the header's state root, which on an Arkiv chain is GolemDB's. Set Pruning.Mode=Memory, as --config rabdi does, or Pruning.Mode=None for an archive node, as --config rabdi_archive does.",
                ExitCodes.ConflictingConfigurations);
        }

        if (!arkiv.StateSync && (sync.FastSync || sync.SnapSync))
        {
            throw new InvalidConfigurationException(
                $"Arkiv: Sync.FastSync={Lower(sync.FastSync)} and Sync.SnapSync={Lower(sync.SnapSync)} need Arkiv.StateSync=true, which sets both: remove them, or set Arkiv.StateSync=true to take a recent block's state from a peer instead of executing every block from genesis.",
                ExitCodes.ConflictingConfigurations);
        }

        if (arkiv.StateSync && arkiv.EntityHistory)
        {
            throw new InvalidConfigurationException(
                "Arkiv.StateSync=true cannot keep Arkiv.EntityHistory=true: a state from a peer has no history. Set Arkiv.EntityHistory=false, as --config rabdi does, or Arkiv.StateSync=false to execute every block from genesis.",
                ExitCodes.ConflictingConfigurations);
        }

        if (arkiv.StateSync && arkiv.MaxStateSyncBytes <= 0)
        {
            throw new InvalidConfigurationException(
                $"Arkiv.MaxStateSyncBytes={arkiv.MaxStateSyncBytes} admits no state: with Arkiv.StateSync=true set a positive number of bytes, or leave it out.",
                ExitCodes.ForbiddenOptionValue);
        }

        if (merge?.SimulateBlockProduction == true)
        {
            throw new InvalidConfigurationException(
                "Arkiv cannot simulate block production, which Merge.SimulateBlockProduction=true (a stress-testing setting) asks for: it can build a payload at a forkchoice update without payload attributes, including the one Arkiv applies before it refuses attributes that carry withdrawals. Remove the setting; it is off by default.",
                ExitCodes.ConflictingConfigurations);
        }

        static string Lower(bool value) => value ? "true" : "false";
    }

    /// <summary>Loads the native library as the node is composed, before any of its databases is made.</summary>
    /// <exception cref="InvalidConfigurationException">There is none for this platform, or not one the plugin can use.</exception>
    internal static void RequireNativeLibrary()
    {
        try
        {
            ArkivNative.Open(string.Empty, null);
        }
        catch (ArkivNativeException)
        {
            // The library itself refused the empty genesis, so it is there and of the right version.
            return;
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new InvalidConfigurationException($"Arkiv has no usable native library on this platform: {e.Message}", ExitCodes.ConflictingConfigurations);
        }
    }

    protected override void Load(ContainerBuilder builder)
    {
        base.Load(builder);
        RequireNativeLibrary();
        ApplyBaseFeeFloor(chainSpec);

        builder
            .AddDatabase(DbName)
            .AddDecorator<IRocksDbConfigFactory, ArkivRocksDbConfigFactory>()
            .AddSingleton<ArkivChain>(static ctx =>
            {
                IFlatDbConfig flat = ctx.Resolve<IFlatDbConfig>();
                if (flat.Enabled)
                {
                    throw new InvalidConfigurationException("Arkiv needs the patricia state backend: set FlatDb.Enabled=false.", ExitCodes.ConflictingConfigurations);
                }
                IArkivConfig arkiv = ctx.Resolve<IArkivConfig>();
                IInitConfig init = ctx.Resolve<IInitConfig>();
                ArkivChain chain = new(
                    arkiv,
                    init,
                    ctx.ResolveKeyed<IDb>(DbName),
                    new Lazy<IBlockTree>(ctx.Resolve<IComponentContext>().Resolve<IBlockTree>),
                    ctx.Resolve<IEthereumEcdsa>(),
                    ctx.Resolve<ILogManager>());
                if (arkiv.StateSync && chain.Head.Number > 0 && chain.InstalledState is null)
                {
                    string store = $"block {chain.Head.Number}";
                    chain.Dispose();
                    throw new InvalidConfigurationException(
                        $"Arkiv.StateSync=true is for a node that starts from nothing, and this one executed its own way to {store}: remove Arkiv.StateSync to go on from there, or remove the node's databases ({chain.StoreDirectory} included) to take a peer's state.",
                        ExitCodes.ConflictingConfigurations);
                }
                return chain;
            })
            .AddSingleton<ArkivRoots>()

            // The header's state root is GolemDB's; state is opened by the local account trie's root instead.
            .AddDecorator<IWorldStateManager, ArkivWorldStateManager>()
            .AddDecorator<IStateHeaderProvider, ArkivStateHeaderProvider>()
            .AddDecorator<IGenesisBuilder, ArkivGenesisBuilder>()

            // Execution: the block runs natively, transactions take its outcomes, system calls stay on the EVM.
            .AddScoped<ArkivBlockContext>()
            .AddSingleton<IBlockValidator, ArkivBlockValidator>()
            .AddScoped<IBlockProcessor, ArkivBlockProcessor>()
            .AddDecorator<ITransactionProcessor, ArkivTransactionProcessor>()
            // Tracing: the debug_* and trace_* modules replay blocks on the block processor under this key, which refuses
            // each replay before any of it runs (an Arkiv transaction is no EVM execution to replay).
            .AddKeyedScoped<BlockProcessor, ArkivTraceBlockProcessor>(TransactionTraceModule.BlockProcessorKey)
            // Building: the protocol purge first, candidates taken or refused by Arkiv's executor, not by the trie.
            .AddScoped<BlockProcessor.IBlockProductionTransactionPicker, ArkivTransactionPicker>()
            // An Arkiv chain has no consensus-layer withdrawals: forkchoice updates asking to build with any are refused (-38003).
            .AddDecorator<IForkchoiceUpdatedHandler, ArkivForkchoiceUpdatedHandler>()
            // An Arkiv block carries the protocol's own transaction and must be imported: no explicit lists, no commits.
            .AddDecorator<ITestingRpcModule, ArkivTestingRpcModule>()
            // An Arkiv block has no execution witness (its state root is GolemDB's): the witness methods and endpoints are
            // not advertised, over JSON-RPC or HTTP, and every way to a witness is refused.
            .AddDecorator<IRpcCapabilitiesProvider, ArkivEngineCapabilities>()
            .AddDecorator<IJsonRpcServiceConfigurer, ArkivSszEndpoints>()
            .AddDecorator<IWitnessGeneratingBlockProcessingEnvFactory>(static (_, _) => ArkivWitnessRefusal.Instance)
            .AddDecorator<IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV3>, NewPayloadWithWitnessV1Result>>(static (_, _) => ArkivWitnessRefusal.Instance)
            .AddDecorator<IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV4>, NewPayloadWithWitnessV1Result>>(static (_, _) => ArkivWitnessRefusal.Instance)
            .AddDecorator<IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result>>(static (_, _) => ArkivWitnessRefusal.Instance)

            // State sync: the state is GolemDB's, so its rows are fetched (arkiv/1) instead of the account trie (snap).
            .AddMessageSerializer<GetStateOfferMessage, GetStateOfferMessageSerializer>()
            .AddMessageSerializer<StateOfferMessage, StateOfferMessageSerializer>()
            .AddMessageSerializer<GetStateChunkMessage, GetStateChunkMessageSerializer>()
            .AddMessageSerializer<StateChunkMessage, StateChunkMessageSerializer>()
            .AddProtocolHandler<ArkivProtocolHandler>()
            .AddLast<IP2PCapabilityResolver, ArkivCapabilityResolver>()
            .AddSingleton<IStateSyncRunner, ArkivStateSyncRunner>()
            .AddDecorator<IFullStateFinder, ArkivFullStateFinder>()

            .AddScoped<IArkivRpcModule, ArkivRpcModule>()
            .RegisterBoundedJsonRpcModule<IArkivRpcModule, AutoRpcModuleFactory<IArkivRpcModule>>(MaxConcurrentReads, rpcTimeout);
    }

    /// <summary>
    /// Arkiv's one consensus rule on top of Ethereum's: <c>next base fee = max(EIP-1559(parent), genesis base fee)</c>
    /// from block 0 (<c>arkiv-reth-chainspec</c>), which is Nethermind's <c>Eip1559BaseFeeMinValue</c>.
    /// </summary>
    /// <remarks>
    /// A network's published genesis file serves as its chain spec, and carries no such parameter, so it is taken from
    /// the genesis header unless the chain spec sets it.
    /// </remarks>
    internal static void ApplyBaseFeeFloor(ChainSpec chainSpec)
    {
        if (chainSpec.Parameters.Eip1559BaseFeeMinValue is not null || chainSpec.Genesis is not { } genesis) return;
        chainSpec.Parameters.Eip1559BaseFeeMinValue = genesis.BaseFeePerGas;
        chainSpec.Parameters.Eip1559BaseFeeMinValueTransition = 0;
    }
}
