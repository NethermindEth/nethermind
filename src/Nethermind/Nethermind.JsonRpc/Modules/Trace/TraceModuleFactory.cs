// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Tracing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.State.OverridableEnv;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.JsonRpc.Modules.Eth.Query;
using Nethermind.State;

namespace Nethermind.JsonRpc.Modules.Trace;

/// <param name="readOnlyQueryModules">The <see cref="ReadOnlyQueryKind.Trace"/> modules among them configure the call
/// and replay environments of every module instance and those of the parallel block tracer, loaded after everything
/// else those environments register.</param>
[method: Experimental("NMEVM0001")]
public class TraceModuleFactory(
    ITraceEnvFactory overridableEnvFactory,
    ILifetimeScope rootLifetimeScope,
    IReadOnlyList<IBlockValidationModule> validationBlockProcessingModules,
    IPrefixStateSeedSource prefixSeeds,
    ParallelTraceBudgets parallelBudgets,
    ILogManager logManager,
    IReadOnlyQueryModule[] readOnlyQueryModules
) : ModuleFactoryBase<ITraceRpcModule>, IQueryTraceReplayerFactory
{
    /// <summary>A factory whose environments load no read-only query modules.</summary>
    public TraceModuleFactory(
        ITraceEnvFactory overridableEnvFactory,
        ILifetimeScope rootLifetimeScope,
        IReadOnlyList<IBlockValidationModule> validationBlockProcessingModules,
        IPrefixStateSeedSource prefixSeeds,
        ParallelTraceBudgets parallelBudgets,
        ILogManager logManager)
        : this(overridableEnvFactory, rootLifetimeScope, validationBlockProcessingModules, prefixSeeds, parallelBudgets, logManager, [])
    {
    }

    private readonly SharedParallelBlockTracer _parallelTracer = new(overridableEnvFactory, rootLifetimeScope, prefixSeeds, parallelBudgets, logManager,
        builder => ConfigureCommonBlockProcessing(builder, static p => new ExecuteTransactionProcessorAdapter(p), validationBlockProcessingModules),
        builder => builder.AddReadOnlyQueryModules(readOnlyQueryModules, ReadOnlyQueryKind.Trace));

    private static ContainerBuilder ConfigureCommonBlockProcessing(ContainerBuilder builder, TransactionProcessorAdapterFactory adapterFactory, IReadOnlyList<IBlockValidationModule> validationBlockProcessingModules) =>
        builder
            .AddModule(validationBlockProcessingModules)
            .AddModule(new TransactionTraceModule(validationBlockProcessingModules))

            .AddScoped<TransactionProcessorAdapterFactory>(adapterFactory)
            .AddScoped<IBlockValidator>(Always.Valid); // Why?

    public override ITraceRpcModule Create() => CreateRpcLifetimeScope().Resolve<ITraceRpcModule>();

    IQueryTraceReplayer IQueryTraceReplayerFactory.Create() => CreateRpcLifetimeScope().Resolve<IQueryTraceReplayer>();

    private ILifetimeScope CreateRpcLifetimeScope()
    {
        IOverridableEnv env = overridableEnvFactory.CreateForTracing();

        // Unsigned calls use the RPC processing scope. Signed execution and sequential replay use the validation scope.
        // Only the RPC processing scope accepts state overrides, so only its block access list workers apply the env's
        // precompile overrides. The modules come last, as in every query environment, so what a module registers takes
        // precedence.
        ILifetimeScope rpcProcessingScope = rootLifetimeScope.BeginLifetimeScope((builder) =>
            ConfigureCommonBlockProcessing(builder, static p => new UnpricedCallTraceAdapter(p, ExecutionOptions.SkipRollupFees), validationBlockProcessingModules)
                .AddDecorator<TransactionProcessorAdapterFactory>(static (ctx, adapterFactory) =>
                {
                    ICallTransactionProcessorDecorator callDecorator = ctx.Resolve<ICallTransactionProcessorDecorator>();
                    return p => adapterFactory(callDecorator.DecorateFor(p, RpcCallKind.TraceCall));
                })
                .AddDecorator<ITransactionProcessor.IBlobBaseFeeCalculator, UnpricedBlobFeeCalculator>()
                .AddSingleton<RewardContractGasLimit>(RewardContractGasLimit.Rpc)
                .AddModule(env)
                .AddBalWorkerPrecompileOverrides()
                .AddReadOnlyQueryModules(readOnlyQueryModules, ReadOnlyQueryKind.Trace));
        ILifetimeScope validationProcessingScope = rootLifetimeScope.BeginLifetimeScope((builder) =>
            ConfigureCommonBlockProcessing(builder, static p => new ExecuteTransactionProcessorAdapter(p), validationBlockProcessingModules)
                .AddModule(env)
                .AddReadOnlyQueryModules(readOnlyQueryModules, ReadOnlyQueryKind.Trace));

        ILifetimeScope tracerLifetimeScope = rootLifetimeScope.BeginLifetimeScope((builder) => builder
            .AddModule(env)
            .AddScoped<TraceRpcModule.BlockProcessingComponents>()
            .AddScoped<ITracer, IStateReader>((stateReader) => new Tracer(
                stateReader,
                rpcProcessingScope.Resolve<BlockchainProcessorFacade>(),
                validationProcessingScope.Resolve<BlockchainProcessorFacade>(),
                traceOptions: TraceProcessingOptions.ReadOnlyReplay | ProcessingOptions.UseBlockAsBase,
                executeSignedOptions: TraceProcessingOptions.ReadOnlySigned | ProcessingOptions.UseBlockAsBase)));

        // Split out only the env to prevent accidental leak
        IOverridableEnv<TraceRpcModule.BlockProcessingComponents> tracerEnv = tracerLifetimeScope.Resolve<IOverridableEnv<TraceRpcModule.BlockProcessingComponents>>();

        IParallelBlockTracer? parallelTracer = _parallelTracer.Get();
        ILifetimeScope rpcLifetimeScope = rootLifetimeScope.BeginLifetimeScope((builder) =>
        {
            builder.AddScoped(tracerEnv);
            builder.AddScoped(rpcProcessingScope.Resolve<IRewardCalculator>());
            if (parallelTracer is not null) builder.AddScoped<IParallelBlockTracer>(parallelTracer);
        });

        tracerLifetimeScope.Disposer.AddInstanceForAsyncDisposal(rpcProcessingScope);
        tracerLifetimeScope.Disposer.AddInstanceForAsyncDisposal(validationProcessingScope);
        rpcLifetimeScope.Disposer.AddInstanceForAsyncDisposal(tracerLifetimeScope);
        rootLifetimeScope.Disposer.AddInstanceForAsyncDisposal(rpcLifetimeScope);

        return rpcLifetimeScope;
    }
}
