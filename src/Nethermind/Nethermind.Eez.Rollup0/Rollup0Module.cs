// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Rpc;
using Nethermind.Eez.Sequencer;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.State;

namespace Nethermind.Eez;

internal sealed class Rollup0Module(IEezConfig config, EezChainRules rules) : EezRollupModule
{
    public override void ValidateRoles() { }

    public override void RegisterTransactionTypes(INethermindApi api) =>
        api.RegisterTxType<EezNativeSystemTransactionForRpc>(EezTxType.CreateDecoder(rules), EezTxType.CreateValidator(api.SpecProvider!.ChainId, rules));

    protected override void Load(ContainerBuilder builder)
    {
        if (rules.Fork is not null) LoadFork(builder);
        builder.AddSingleton<IBlockValidator, Rollup0NativeBlockValidator>();
        if (!config.FollowerEnabled) return;

        builder
            .AddSingleton<IEezFollowerRules>(Rollup0FollowerRules.Instance)
            .AddSingleton<IDerivedHeaderRules, ISpecProvider, EezSettlementContext>((specs, context) => EezHeaderRules.For(rules, specs, context))
            .AddSingleton<IBatchDerivation, Rollup0BatchDerivation>()
            .AddSingleton<IL1BatchScanner, IEezL1Api, IEezL1TraceApi, ILogManager>((l1, trace, logs) =>
                new L1BatchScanner(l1, trace, new Address(config.RegistryAddress!), config.RollupId, logs))
            .AddSingleton<IDerivedBlockExecutor>(static ctx => new DerivedBlockExecutor(
                ctx.Resolve<ILifetimeScope>(), ctx.Resolve<IWorldStateManager>(), ctx.Resolve<DerivedBlockBuilder>(),
                static scope => scope.AddScoped<NativeDerivedSuffix>()
                    .AddScoped<IBlockProcessor.IBlockTransactionsExecutor, NativeDerivedTransactionsExecutor>()));

        if (config.SequencerEnabled) LoadSequencer(builder);
    }

    /// <summary>
    /// Replaces the legacy chain's processing on a fork chain: the node executes no block at or below the fork block, and
    /// every block above it runs like the stateless executor runs it, without legacy rewards, withdrawal calls or contract filters, and
    /// its headers are validated under the era rules.
    /// </summary>
    private void LoadFork(ContainerBuilder builder) => builder
        .AddSingleton<IRewardCalculator>(NoBlockRewards.Instance)
        .AddScoped<IBlockProcessor, StandardBlockProcessor>()
        .AddDecorator<IBlockProcessor, ForkReplayGuard>()
        .AddScoped<IWithdrawalProcessor, WithdrawalProcessor>()
        .AddSingleton<IWithdrawalProcessorFactory, WithdrawalProcessorFactory>()
        .AddSingleton<IBlockProducerTxSourceFactory, TxPoolTxSourceFactory>()
        .AddDecorator<IChainHeadSpecProvider>((ctx, inner) => new ForkHeadSpecProvider(inner, ctx.Resolve<IBlockFinder>(), rules.Fork!))
        .AddDecorator<IHeaderValidator>((ctx, legacy) => TrackInvalid(ctx, new ForkHeaderValidator(ctx.Resolve<IBlockTree>(), ctx.Resolve<ISealValidator>(),
            ctx.Resolve<ISpecProvider>(), ctx.Resolve<ILogManager>(), rules, legacy)));

    /// <summary>
    /// Keeps the merge plugin's invalid chain tracking outermost: the fork validator decorates the validator the tracker already wraps,
    /// so an era header it refuses is recorded only by a tracker around it.
    /// </summary>
    private static IHeaderValidator TrackInvalid(IComponentContext ctx, ForkHeaderValidator validator) =>
        ctx.ResolveOptional<IInvalidChainTracker>() is { } tracker ? new InvalidHeaderInterceptor(validator, tracker, ctx.Resolve<ILogManager>()) : validator;

    private void LoadSequencer(ContainerBuilder builder)
    {
        RollupTiming timing = RollupTiming.From(config);
        Address beneficiary = string.IsNullOrEmpty(config.SequencerFeeRecipient) ? Address.Zero : new Address(config.SequencerFeeRecipient);
        LoadSettlement(builder, config, timing, ProveService.V1 with { EarlyWindow = config.ProverEarlyWindow },
            () => new PostingSettings(config.L1ChainId, new Address(config.RegistryAddress!), config.RollupId, new Address(config.PosterAddress!),
                config.PostBatchPriorityFee, config.MaxPostBatchGas, !string.IsNullOrEmpty(config.L1BuilderRpcUrl)), TimeSpan.FromMinutes(5));
        builder
            .AddDatabase(WitnessStore.DbName, WitnessStore.DbName, "eezWitnesses")
            .AddSingleton<IWitnessStore, WitnessStore>()
            .AddSingleton<IWitnessRecorder, WitnessRecorder>()
            .AddSingleton<LiveBlockProducer, IBlockProducerEnvFactory, IDerivedHeaderRules>((envFactory, headerRules) =>
                new LiveBlockProducer(envFactory, headerRules, beneficiary,
                    PostBatchGas.DaBytesPerBlock(config.MaxPostBatchGas, config.RollupId, beneficiary, config.Provers.Length, timing.K)))
            .AddSingleton<ISequencedBlocks, SequencedBlocks>()
            .AddSingleton<OptimisticLedger>()
            .AddSingleton<SequencerSettlement>()
            .AddSingleton<IBatchCheck, LocalSettlementCheck>()
            .AddSingleton<ISyncSlotComposer>(ctx => new Rollup0SlotComposer(ctx.Resolve<IBlockTree>(), ctx.Resolve<ISequencedBlocks>(), ctx.Resolve<IWitnessRecorder>(),
                ctx.Resolve<SequencerSettlement>(), ctx.Resolve<AttestationQuorum>(), ctx.Resolve<IQuorumRegistrationReader>(), ctx.Resolve<IBatchCheck>(),
                ctx.Resolve<EezSettlementContext>(), timing,
                new ComposerSettings(Math.Max(config.MaxBlocksPerBatch / timing.K, 1) * timing.K, config.MaxPostBatchGas, beneficiary), ctx.Resolve<ILogManager>()))
            .AddSingleton<IEezSequencer>(ctx => new Rollup0Sequencer(timing, ctx.Resolve<IBlockTree>(), ctx.Resolve<ISequencedBlocks>(),
                ctx.Resolve<ISyncSlotComposer>(), ctx.Resolve<ITimestamper>(), config.MaxSpeculativeDepth, ctx.Resolve<ILogManager>(), rules.Fork));
    }
}
