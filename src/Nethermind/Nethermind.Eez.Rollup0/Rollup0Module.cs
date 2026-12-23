// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Compose;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Network;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Rpc;
using Nethermind.Eez.Sequencer;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.TxPool.Filters;

namespace Nethermind.Eez;

internal sealed class Rollup0Module(IEezConfig config, EezChainRules rules) : EezRollupModule
{
    public override void ValidateRoles() { }

    public override void RegisterTransactionTypes(INethermindApi api) =>
        api.RegisterTxType<EezNativeSystemTransactionForRpc>(EezTxType.CreateDecoder(rules), EezTxType.CreateValidator(api.SpecProvider!.ChainId, rules));

    protected override void Load(ContainerBuilder builder)
    {
        builder.AddSingleton<IBlockValidator, Rollup0NativeBlockValidator>();
        if (!config.FollowerEnabled) return;

        builder
            .AddSingleton<IEezFollowerRules>(Rollup0FollowerRules.Instance)
            .AddSingleton<IDerivedHeaderRules, Rollup0HeaderRules>()
            .AddSingleton<IBatchDerivation, Rollup0BatchDerivation>()
            .AddSingleton<IL1BatchScanner, IEezL1Api, IEezL1TraceApi, ILogManager>((l1, trace, logs) =>
                new L1BatchScanner(l1, trace, new Address(config.RegistryAddress!), config.RollupId, logs))
            .AddSingleton<IDerivedBlockExecutor>(static ctx => new DerivedBlockExecutor(
                ctx.Resolve<ILifetimeScope>(), ctx.Resolve<IWorldStateManager>(), ctx.Resolve<DerivedBlockBuilder>(),
                static scope => scope.AddScoped<NativeDerivedSuffix>()
                    .AddScoped<IBlockProcessor.IBlockTransactionsExecutor, NativeDerivedTransactionsExecutor>()));

        if (config.SequencerEnabled) LoadSequencer(builder);
        if (config.ComposerEnabled) LoadComposer(builder);
    }

    private void LoadSequencer(ContainerBuilder builder)
    {
        RollupTiming timing = RollupTiming.From(config);
        Address beneficiary = Beneficiary();
        int daBytesPerBlock = PostBatchGas.DaBytesPerBlock(config.MaxPostBatchGas, config.RollupId, beneficiary, config.Provers.Length, timing.K);
        bool composed = !string.IsNullOrEmpty(config.ComposeListen);
        if (composed) daBytesPerBlock = ComposedBlockCheck.BudgetFor(daBytesPerBlock);
        LoadSettlement(builder, config, timing, ProveService.V1 with { EarlyWindow = config.ProverEarlyWindow },
            () => new PostingSettings(config.L1ChainId, new Address(config.RegistryAddress!), config.RollupId, new Address(config.PosterAddress!),
                config.PostBatchPriorityFee, config.MaxPostBatchGas, !string.IsNullOrEmpty(config.L1BuilderRpcUrl)), TimeSpan.FromMinutes(5));
        builder
            .AddDatabase(WitnessStore.DbName, WitnessStore.DbName, "eezWitnesses")
            .AddSingleton<IWitnessStore, WitnessStore>()
            .AddSingleton<IWitnessRecorder, WitnessRecorder>()
            .AddSingleton<LiveBlockProducer, IBlockProducerEnvFactory, IDerivedHeaderRules>((envFactory, headerRules) =>
                new LiveBlockProducer(envFactory, headerRules, beneficiary, daBytesPerBlock))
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

        if (!composed)
        {
            builder.Bind<ILiveBlockSource, LiveBlockProducer>();
            return;
        }

        LoadComposeConfig(builder);
        builder
            .AddSingleton<ComposedBlockCheck, SequencerHeadCodec, IDerivedHeaderRules, IBlockTree>((codec, headerRules, blockTree) =>
                new ComposedBlockCheck(codec, headerRules, blockTree, daBytesPerBlock))
            .AddSingleton<ComposeHub, ComposedBlockCheck, IEezL2Engine, IBlockTree, ILogManager>((check, engine, blockTree, logManager) =>
                new ComposeHub(check, engine, blockTree, TimeSpan.FromMilliseconds(config.ComposeTicketTimeoutMs), config.L2BlockTimeSeconds, logManager))
            .Bind<ISequencerHeadSink, ComposeHub>()
            .AddSingleton<ILiveBlockSource, ComposeHub, LiveBlockProducer, ILogManager>((hub, producer, logManager) =>
                new ComposedLiveBlocks(hub, producer, timing.K, logManager))
            .AddSingleton<ComposeService, ComposeHub, ComposeConfig, IBlockTree, ILogManager>((hub, composeConfig, blockTree, logManager) =>
                new ComposeService(hub, composeConfig, new Address(config.SequencerAddress!), blockTree, logManager))
            .AddSingleton<ComposeServer, ComposeService, ILogManager>((service, logManager) =>
                new ComposeServer(IPEndPoint.Parse(config.ComposeListen!), ComposeTls.Load(config.ComposeTlsClientCaFile, config.ComposeTlsCertFile, config.ComposeTlsKeyFile),
                    service, logManager))
            .AddStep(typeof(StartComposeServer));
    }

    /// <summary>A composer of a Rollup0 sequencer: it follows the sequencer's signed heads over compose.v1 and answers its tickets.</summary>
    private void LoadComposer(ContainerBuilder builder)
    {
        RollupTiming timing = RollupTiming.From(config);
        Address beneficiary = Beneficiary();
        int daBytesPerBlock = ComposedBlockCheck.BudgetFor(
            PostBatchGas.DaBytesPerBlock(config.MaxPostBatchGas, config.RollupId, beneficiary, AttestationQuorum.MaxAttesters, timing.K));
        LoadComposeConfig(builder);
        builder
            .AddSingleton<ComposeRefusedTransactions>()
            .Bind<IIncomingTxFilter, ComposeRefusedTransactions>()
            .AddSingleton<LiveBlockProducer, IBlockProducerEnvFactory, IDerivedHeaderRules, ComposeRefusedTransactions>((envFactory, headerRules, refusals) =>
                new LiveBlockProducer(envFactory, headerRules, beneficiary, daBytesPerBlock, refusals.CanInclude))
            .Bind<ILiveBlockSource, LiveBlockProducer>()
            .AddSingleton<ComposeLink>(ctx =>
            {
                ComposeTls? tls = ComposeTls.Load(config.ComposeSequencerTlsCaFile, config.ComposeClientTlsCertFile, config.ComposeClientTlsKeyFile);
                return new ComposeLink(ComposeLink.Open(new Uri(config.ComposeSequencerUrl!), tls), ctx.Resolve<ComposeConfig>(), config.ComposerName ?? "",
                    new Address(config.SequencerAddress!), ctx.Resolve<SequencerHeadCodec>(), ctx.Resolve<SequencerHeadTracker>(), ctx.Resolve<IBlockValidator>(),
                    ctx.Resolve<ITimestamper>(), ctx.Resolve<IProcessExitSource>(), ctx.Resolve<ILogManager>(), tls);
            })
            .Bind<ISequencerHeadFeed, ComposeLink>()
            .Bind<ISequencerAncestry, ComposeLink>()
            .AddSingleton<IEezSequencer, ComposeTicketAnswerer>()
            .AddStep(typeof(StartComposeLink));
    }

    /// <summary>The config a composer and its sequencer must agree on, read from the L2 genesis once the node has loaded it.</summary>
    private void LoadComposeConfig(ContainerBuilder builder) =>
        builder.AddSingleton<ComposeConfig, IInitConfig, IBlockTree, ISpecProvider>((initConfig, blockTree, specProvider) =>
            ComposeConfig.Load(initConfig.ChainSpecPath.GetApplicationResourcePath(), config.RollupId, specProvider.ChainId, blockTree.Genesis!.Hash!,
                new Address(config.RegistryAddress!), rules.Eezl2Address, config.L1BlockTimeMs, config.L2BlockTimeSeconds * 1000));

    private Address Beneficiary() => string.IsNullOrEmpty(config.SequencerFeeRecipient) ? Address.Zero : new Address(config.SequencerFeeRecipient);
}
