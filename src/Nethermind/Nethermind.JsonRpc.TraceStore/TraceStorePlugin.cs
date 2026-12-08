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
using Nethermind.Consensus.Processing;
using Nethermind.Db.Rocks.Config;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Specs;
using Nethermind.Evm.Tracing;
using Nethermind.JsonRpc.Modules;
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
    public bool Enabled => traceStoreConfig.Enabled || traceStoreConfig.AddressIndexEnabled
        && (PackedWriterEnabled || AppContext.GetData(PackedHistoryReader.PathSetting) is not null);

    private static bool PackedWriterEnabled => AppContext.TryGetSwitch(TraceAddressIndex.PackedWriterSwitch, out bool enabled) && enabled;

    public IModule Module => new TracerStorePluginModule(traceStoreConfig, jsonRpcConfig);

    private class TracerStorePluginModule(ITraceStoreConfig traceStoreConfig, IJsonRpcConfig jsonRpcConfig) : Module
    {
        protected override void Load(ContainerBuilder builder)
        {
            if (traceStoreConfig.Enabled)
            {
                if (traceStoreConfig.AddressIndexEnabled && !PackedWriterEnabled && AppContext.GetData(PackedHistoryReader.PathSetting) is null)
                    TraceAddressIndex.ValidateConfiguration(traceStoreConfig, TraceAddressIndex.ExperimentalPositionsEnabled);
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
                            ctx.ResolveOptional<TraceAddressIndex>(), ctx.ResolveOptional<IStateReader>()))
                    .AddSingleton<IMainProcessingModule, TraceStoreMainProcessingModule>()
                    .AddScoped<IOtsRpcModule, OtsRpcModule>();
                builder.ResolveOnServiceActivation<TraceStorePruner, IBlockTree>();
            }
            else
            {
                builder
                    .AddScoped<OtsArchiveTraceReader>()
                    .AddScoped<IOtsRpcModule>(ctx => new OtsRpcModule(
                        ctx.Resolve<OtsArchiveTraceReader>().Read,
                        ctx.Resolve<IBlockFinder>(), ctx.Resolve<IReceiptFinder>(), ctx.Resolve<ISpecProvider>(),
                        ctx.Resolve<IJsonRpcConfig>(), ctx.ResolveOptional<TraceAddressIndex>()));
            }

            builder.RegisterBoundedJsonRpcModule<IOtsRpcModule, AutoRpcModuleFactory<IOtsRpcModule>>(
                int.Max(1, traceStoreConfig.OtsModuleConcurrentInstances), jsonRpcConfig.Timeout);

            if (traceStoreConfig.AddressIndexEnabled)
            {
                if (PackedWriterEnabled || AppContext.GetData(PackedHistoryReader.PathSetting) is not null)
                    builder.AddSingleton<TraceAddressIndex>(ctx => new TraceAddressIndex(ctx.Resolve<IDbFactory>(),
                        ctx.Resolve<IBlockFinder>(), ctx.Resolve<ITraceStoreConfig>(), ctx.Resolve<ILogManager>(), PackedWriterEnabled));
                else
                    builder.AddSingleton<TraceAddressIndex>();
                builder.AddStep(typeof(StartTraceAddressIndex));
                if (PackedWriterEnabled) builder.AddSingleton<IMainProcessingModule, PackedHistoryMainProcessingModule>();
            }
        }
    }

    private class PackedHistoryMainProcessingModule : Module, IMainProcessingModule
    {
        protected override void Load(ContainerBuilder builder) => builder
            .AddSingleton<PackedHistoryBlockTracer>(_ => new())
            .Bind<IBlockTracer, PackedHistoryBlockTracer>()
            .AddDecorator<IBlockProcessor, PackedHistoryBlockProcessor>();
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
            new ParityLikeBlockTracer(traceStoreConfig.TraceTypes, specProvider),
            db,
            traceSerializer,
            logManager);
}
