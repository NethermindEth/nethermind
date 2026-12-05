// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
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
using Nethermind.State;

namespace Nethermind.Eez;

internal sealed class Rollup0Module(IEezConfig config, EezChainRules rules) : EezRollupModule
{
    public override void ValidateRoles()
    {
        if (config.SequencerEnabled && !rules.UsesRollup0NativeTransactions)
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.SequencerEnabled)} produces the 0x45 blocks of " +
                $"{nameof(IEezConfig)}.{nameof(IEezConfig.Rollup0NativeSystemTransactions)}.", ExitCodes.ConflictingConfigurations);
        if (config.PeerSyncEnabled && !rules.UsesRollup0NativeTransactions)
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.PeerSyncEnabled)} carries the 0x45 blocks of " +
                $"{nameof(IEezConfig)}.{nameof(IEezConfig.Rollup0NativeSystemTransactions)}.", ExitCodes.ConflictingConfigurations);
    }

    public override void RegisterTransactionTypes(INethermindApi api)
    {
        ulong chainId = api.SpecProvider!.ChainId;
        if (rules.UsesRollup0NativeTransactions)
            RegisterTransactionType<EezNativeSystemTransactionForRpc>(api, rules, EezTxType.CreateValidator(chainId, rules));
        else
            RegisterTransactionType<EezSystemTransactionForRpc>(api, rules, EezTxType.CreateValidator(chainId));
    }

    protected override void Load(ContainerBuilder builder)
    {
        if (rules.UsesRollup0NativeTransactions)
            builder.AddSingleton<IBlockValidator, Rollup0NativeBlockValidator>();
        if (!config.FollowerEnabled) return;

        builder
            .AddSingleton<IEezFollowerRules>(rules.UsesRollup0NativeTransactions ? Rollup0FollowerRules.Native : Rollup0FollowerRules.Legacy)
            .AddSingleton<IDerivedHeaderRules, Rollup0HeaderRules>()
            .AddSingleton<IBatchDerivation, Rollup0BatchDerivation>()
            .AddSingleton<IL1BatchScanner, IEezL1Api, IEezL1TraceApi, ILogManager>((l1, trace, logs) =>
                new L1BatchScanner(l1, trace, new Address(config.RegistryAddress!), config.RollupId, logs));

        if (rules.UsesRollup0NativeTransactions)
            builder.AddSingleton<IDerivedBlockExecutor>(static ctx => new DerivedBlockExecutor(
                ctx.Resolve<ILifetimeScope>(), ctx.Resolve<IWorldStateManager>(), ctx.Resolve<DerivedBlockBuilder>(),
                static scope => scope.AddScoped<NativeDerivedSuffix>()
                    .AddScoped<IBlockProcessor.IBlockTransactionsExecutor, NativeDerivedTransactionsExecutor>()));

        if (config.SequencerEnabled) LoadSequencer(builder);
    }

    private void LoadSequencer(ContainerBuilder builder)
    {
        RollupTiming timing = RollupTiming.From(config);
        Address beneficiary = string.IsNullOrEmpty(config.SequencerFeeRecipient) ? Address.Zero : new Address(config.SequencerFeeRecipient);
        LoadSettlement(builder, config, timing, ProveService.V1,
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
                ctx.Resolve<ISyncSlotComposer>(), ctx.Resolve<ITimestamper>(), config.MaxSpeculativeDepth, ctx.Resolve<ILogManager>()));
    }
}
