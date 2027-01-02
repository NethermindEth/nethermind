// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Core;
using Autofac.Features.AttributeFilters;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Db;
using Nethermind.Db.Rocks.Config;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Specs;
using Nethermind.Evm.Tracing;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Eth.Query;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Logging;
using Nethermind.State;

namespace Nethermind.JsonRpc.TraceStore;

public class TraceStorePlugin(ITraceStoreConfig traceStoreConfig, IJsonRpcConfig jsonRpcConfig) : INethermindPlugin
{
    public const string DbName = "TraceStore";

    public string Name => DbName;
    public string Description => "Allows to serve traces without the block state, by saving historical traces to DB.";
    public string Author => "Nethermind";
    public bool Enabled => traceStoreConfig.Enabled;

    public IModule Module => new TracerStorePluginModule(traceStoreConfig, jsonRpcConfig);

    private class TracerStorePluginModule(ITraceStoreConfig traceStoreConfig, IJsonRpcConfig jsonRpcConfig) : Module
    {
        protected override void Load(ContainerBuilder builder)
        {
            if (traceStoreConfig.AddressIndexEnabled) TraceAddressIndex.ValidateConfiguration(traceStoreConfig, TraceAddressIndex.ExperimentalPositionsEnabled);

            builder
                .AddKeyedSingleton<IDb>(DbName, ctx => ctx.Resolve<IDbFactory>().CreateDb(
                    new DbSettings(DbName, DbName) { PersistRepairMarkerUntilAcknowledged = true }))
                .AddDecorator<IRocksDbConfigFactory, TraceStoreRocksDbConfigFactory>()
                .AddSingleton<TraceStorePruner>()
                .AddSingleton<ITraceSerializer<ParityLikeTxTrace>, ITraceStoreConfig, ILogManager>((config, logManager) =>
                    new ParityLikeTraceSerializer(logManager, config.MaxDepth, config.VerifySerialized))
                .AddDecorator<ITraceRpcModule>((ctx, inner) =>
                    new TraceStoreRpcModule(
                        inner,
                        ctx.ResolveKeyed<IDb>(DbName),
                        ctx.Resolve<IBlockFinder>(),
                        ctx.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey),
                        ctx.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
                        ctx.Resolve<ITraceStoreConfig>().TraceTypes,
                        ctx.Resolve<IJsonRpcConfig>(),
                        ctx.Resolve<ILogManager>(),
                        ctx.Resolve<ITraceStoreConfig>().DeserializationParallelization,
                        ctx.ResolveOptional<TraceAddressIndex>(),
                        ctx.ResolveOptional<IStateReader>()))
                .AddSingleton<IMainProcessingModule, TraceStoreMainProcessingModule>()
                .RegisterBoundedJsonRpcModule<IOtsRpcModule, AutoRpcModuleFactory<IOtsRpcModule>>(int.Max(1, traceStoreConfig.OtsModuleConcurrentInstances), jsonRpcConfig.Timeout)
                .AddScoped<IOtsRpcModule, OtsRpcModule>();

            if ((traceStoreConfig.TraceTypes & ParityTraceTypes.Trace) != 0)
                builder.AddSingleton<IStoredTraceSource, StoredTraceSource>();

            if (traceStoreConfig.AddressIndexEnabled)
                builder.AddSingleton<TraceAddressIndex>().AddStep(typeof(StartTraceAddressIndex));

            builder.ResolveOnServiceActivation<TraceStorePruner, IBlockTree>();
        }
    }

    private class TraceStoreMainProcessingModule : Module, IMainProcessingModule
    {
        protected override void Load(ContainerBuilder builder) => builder
            .AddSingleton<IBlockTracer, TraceStoreBlockTracer>();
    }

    private class TraceStoreBlockTracer(
        [KeyFilter(DbName)] IDb db,
        ITraceStoreConfig traceStoreConfig,
        ITraceSerializer<ParityLikeTxTrace> traceSerializer,
        ISpecProvider specProvider,
        ILogManager logManager)
        : DbPersistingBlockTracer<ParityLikeTxTrace, ParityLikeTxTracer>(
            new ParityLikeBlockTracer(traceStoreConfig.TraceTypes, specProvider) { MaxRetainedBytes = long.MaxValue, CapturePrecompiles = traceStoreConfig.CapturePrecompiles },
            db,
            traceSerializer,
            logManager);
}
