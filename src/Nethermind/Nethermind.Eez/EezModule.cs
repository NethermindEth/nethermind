// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using System.Security;
using Autofac;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Network;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Init.Modules;
using Nethermind.JsonRpc.Client;
using Nethermind.KeyStore;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.TxPool;
using Nethermind.Synchronization.FastSync;

namespace Nethermind.Eez;

public partial class EezModule(IEezConfig config, EezChainRules rules) : Module
{
    private const string L1RpcClientKey = "Eez.L1";
    internal const string SequencerRpcClientKey = "Eez.Sequencer";
    private const string BuilderRpcClientKey = "Eez.Builder";
    private const string L1BeaconClientKey = "Eez.L1Beacon";

    protected override void Load(ContainerBuilder builder)
    {
        base.Load(builder);

        builder
            .AddSingleton(rules)
            .AddDecorator<ISpecProvider, EezSpecProvider>()
            .AddScoped<ITransactionProcessor, EezTransactionProcessor>()
            .AddSingleton<ITransactionProcessorFactory, EezTransactionProcessorFactory>()
            .AddSingleton(EezExecutionRequests.For(rules))
            .AddSingleton<IBlockValidator, EezBlockValidator>()
            .AddKeyedSingleton<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey,
                static ctx => new EezSpecChangeTxValidator(ctx.Resolve<ISpecProvider>().ChainId));

        if (!rules.CallsBeaconRootsContract)
        {
            builder.AddSingleton<IBeaconBlockRootHandler>(NoBeaconRootsCall.Instance);
            builder.AddSingleton<IRewardCalculator>(NoBlockRewards.Instance);
        }

        if (rules.ProtocolBalanceAccounts.Length != 0)
        {
            builder.AddDecorator<IBlockProcessor.IBlockTransactionsExecutor, ProtocolBalanceCleanup>();
        }

        if (rules.IsRollupX)
        {
            builder.AddDecorator<IHeaderValidator, RollupXHeaderValidator>();
        }

        if (rules.UsesNativeContract && config.FollowerEnabled)
            LoadNativeFollower(builder);

        if (config.FollowerEnabled)
        {
            LoadFollower(builder);
        }
    }

    private void LoadFollower(ContainerBuilder builder)
    {
        builder
            .AddKeyedSingleton<IJsonRpcClient>(L1RpcClientKey, static ctx =>
            {
                IEezConfig eez = ctx.Resolve<IEezConfig>();
                return new BasicJsonRpcClient(new Uri(eez.L1RpcUrl!), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>());
            })
            .AddSingleton<IEezL1Api>(static ctx => new EezL1Api(ctx.ResolveKeyed<IJsonRpcClient>(L1RpcClientKey)))
            .AddSingleton<EezSettlementContext, ISpecProvider>(specProvider =>
                new EezSettlementContext(config.RollupId, specProvider.ChainId, Address.Zero, default, config.L2BlockTimeSeconds, config.L2GasLimit))
            .AddSingleton<DerivedBlockBuilder>()
            .AddSingleton<IDerivedBlockExecutor, DerivedBlockExecutor>()
            .AddSingleton<IEezL2Engine, EezL2Engine>()
            .AddSingleton<ResumePointFinder, IEezL1Api, IBlockTree>((l1, blockTree) =>
                new ResumePointFinder(l1, blockTree, new Address(config.RegistryAddress!), config.RollupId, config.RegistryDeployBlock, config.L1LogScanBlocks, rules.Schedule))
            .AddSingleton<IBatchReconciler, BatchReconciler>()
            .AddSingleton<IUnsafeHeadSource>(NullUnsafeHeadSource.Instance)
            .AddSingleton<EezFollower>()
            .AddSingleton<EezDriver>(static ctx => new EezDriver(ctx.Resolve<EezFollower>(),
                ctx.Resolve<IEezConfig>() is { SequencerEnabled: true } or { ComposerEnabled: true } ? ctx.Resolve<IEezSequencer>() : null, ctx.Resolve<IEezConfig>(), ctx.Resolve<ITimestamper>(),
                ctx.Resolve<IProcessExitSource>(), ctx.Resolve<ILogManager>(),
                ctx.Resolve<IEezConfig>().PeerSyncEnabled ? ctx.Resolve<EezPeerNetwork>() : null));

        if (config.SnapBootstrapEnabled)
        {
            builder.AddSingleton<StartEezDriver>()
                .AddSingleton<EezSnapBootstrap>()
                .AddDecorator<IStateSyncRunner, EezSnapSyncRunner>()
                .AddStep(typeof(PrepareEezSnapBootstrap))
                .AddStep(typeof(StartEezSnapBootstrap));
        }
        else
        {
            builder.AddStep(typeof(StartEezDriver));
        }

        if (rules.IsRollupX)
        {
            LoadRollupXDerivation(builder);
        }
        else
        {
            builder
                .AddSingleton<IDerivedHeaderRules, Rollup0HeaderRules>()
                .AddSingleton<IBatchDerivation, Rollup0BatchDerivation>()
                .AddSingleton<IL1BatchScanner, IEezL1Api, ILogManager>((l1, logManager) =>
                    new L1BatchScanner(l1, new Address(config.RegistryAddress!), config.RollupId, logManager));
        }

        if (config.SequencerEnabled)
        {
            LoadSequencer(builder);
        }

        if (config.ComposerEnabled)
        {
            LoadRollupXComposer(builder);
        }

        if (config.PeerSyncEnabled)
        {
            builder
                .AddSingleton<EezPeerNetwork>()
                .AddSingleton<SequencerHeadTracker, EezPeerNetwork>(static network => network.Tracker)
                .AddSingleton<SequencerPeerBlocks>()
                .AddSingleton<IUnsafeHeadSource, SequencerPeerHeadSource>()
                .AddDecorator<INodeSource, EezPeerDiscovery>()
                .AddSingleton<EezPeerRecordProvider>()
                .AddDecorator<INodeRecordProvider>(static (context, inner) =>
                    context.Resolve<EezPeerRecordProvider>(TypedParameter.From(inner)));
        }

        if (!string.IsNullOrEmpty(config.SequencerRpcUrl))
        {
            builder
                .AddKeyedSingleton<IJsonRpcClient>(SequencerRpcClientKey, static ctx =>
                {
                    IEezConfig eez = ctx.Resolve<IEezConfig>();
                    return new BasicJsonRpcClient(new Uri(eez.SequencerRpcUrl!), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>(), EezFollower.SequencerBudget);
                })
                .AddSingleton<IEezSequencerApi>(static ctx => new EezSequencerApi(ctx.ResolveKeyed<IJsonRpcClient>(SequencerRpcClientKey)))
                .AddSingleton<IUnsafeHeadSource, UnsafeHeadFollower>();
        }
    }

    /// <summary>RollupX derives from the blobs a beacon node serves, under its genesis-pinned grid and seeds.</summary>
    private void LoadRollupXDerivation(ContainerBuilder builder)
    {
        builder
            .AddSingleton<IDerivedHeaderRules, RollupXHeaderRules>()
            .AddSingleton<IBatchDerivation, RollupXBatchDerivation>()
            .AddKeyedSingleton<HttpClient>(L1BeaconClientKey, _ => new HttpClient { BaseAddress = BeaconBase(config.L1BeaconUrl!) })
            .AddSingleton<IL1BlobSource>(static ctx => new BeaconBlobSource(ctx.ResolveKeyed<HttpClient>(L1BeaconClientKey)))
            .AddSingleton<IL1BatchScanner, IEezL1Api, IL1BlobSource, ILogManager>((l1, blobs, logManager) =>
                new RollupXBatchScanner(l1, blobs, new Address(config.RegistryAddress!), config.RollupId, logManager));
        if (rules.UsesNativeContract)
            builder.AddSingleton<NativeParentHistory>()
                .AddSingleton<IBatchDerivation, NativeBatchDerivation>()
                .AddSingleton<IDerivedBlockExecutor, NativeDerivedBlockExecutor>();
    }

    /// <summary>The beacon URL as a base that relative API paths extend rather than replace.</summary>
    private static Uri BeaconBase(string url) => new(url.EndsWith('/') ? url : url + "/");

    private void LoadSequencer(ContainerBuilder builder)
    {
        RollupTiming timing = RollupTiming.From(config);
        LoadPosting(builder, timing, Attesters);
        Address beneficiary = string.IsNullOrEmpty(config.SequencerFeeRecipient) ? Address.Zero : new Address(config.SequencerFeeRecipient);
        builder
            .AddDatabase(WitnessStore.DbName, WitnessStore.DbName, "eezWitnesses")
            .AddSingleton<IWitnessStore, WitnessStore>()
            .AddSingleton<IWitnessRecorder, WitnessRecorder>()
            .AddSingleton<ILiveBlockProducer, IBlockProducerEnvFactory, IDerivedHeaderRules>((envFactory, headerRules) =>
                new LiveBlockProducer(envFactory, headerRules, beneficiary,
                    PostBatchGas.DaBytesPerBlock(config.MaxPostBatchGas, config.RollupId, beneficiary, config.Provers.Length, timing.K)))
            .AddSingleton<ISequencedBlocks, ILiveBlockProducer, IDerivedBlockExecutor, IEezL2Engine, IWitnessRecorder, ILogManager>(
                (live, derived, engine, witnesses, logManager) => new SequencedBlocks(live, derived, engine, witnesses, beneficiary, logManager))
            .AddSingleton<OptimisticLedger>()
            .AddSingleton<IBatchCheck, LocalSettlementCheck>()
            .AddSingleton<ISyncSlotComposer>(ctx => new SyncSlotComposer(ctx.Resolve<IBlockTree>(), ctx.Resolve<ISequencedBlocks>(), ctx.Resolve<IWitnessRecorder>(),
                ctx.Resolve<OptimisticLedger>(), ctx.Resolve<AttestationQuorum>(), ctx.Resolve<IQuorumRegistrationReader>(), ctx.Resolve<IPostBatchPoster>(),
                ctx.Resolve<IBatchCheck>(), ctx.Resolve<EezSettlementContext>(), timing,
                new ComposerSettings(Math.Max(config.MaxBlocksPerBatch / timing.K, 1) * timing.K, config.MaxPostBatchGas), ctx.Resolve<ILogManager>()))
            .AddSingleton<IEezSequencer>(ctx => new EezSequencer(timing, ctx.Resolve<IBlockTree>(), ctx.Resolve<ISequencedBlocks>(),
                ctx.Resolve<ISyncSlotComposer>(), ctx.Resolve<ITimestamper>(), config.MaxSpeculativeDepth, ctx.Resolve<ILogManager>()));
    }

    /// <summary>The attesters' quorum and the poster that submits what they sign.</summary>
    private void LoadPosting(ContainerBuilder builder, RollupTiming timing, Func<IAttester[]> attesters, bool bundlesOnly = false) => builder
        .AddSingleton<AttestationQuorum, ITimestamper, ILogManager>((clock, logManager) =>
            new AttestationQuorum(attesters(), new ProveRetry(timing, clock), TimeSpan.FromMilliseconds(config.AttestationGraceMs), logManager))
        .AddSingleton<IQuorumRegistrationReader, IEezL1Api, ILogManager>((l1, logManager) =>
            new QuorumRegistrationReader(l1, new Address(config.RegistryAddress!), config.RollupId, logManager))
        .AddKeyedSingleton<IJsonRpcClient>(BuilderRpcClientKey, static ctx =>
        {
            IEezConfig eez = ctx.Resolve<IEezConfig>();
            return string.IsNullOrEmpty(eez.L1BuilderRpcUrl)
                ? ctx.ResolveKeyed<IJsonRpcClient>(L1RpcClientKey)
                : new BasicJsonRpcClient(new Uri(eez.L1BuilderRpcUrl), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>());
        })
        .AddSingleton<IL1PostingApi>(static ctx => new L1PostingApi(ctx.ResolveKeyed<IJsonRpcClient>(L1RpcClientKey),
            ctx.ResolveKeyed<IJsonRpcClient>(BuilderRpcClientKey), ctx.Resolve<IJsonSerializer>()))
        .AddSingleton<IPostBatchPoster, IL1PostingApi, IEezL1Api, IKeyStore, ILogManager>((posting, l1, keyStore, logManager) =>
            new PostBatchPoster(posting, l1, PosterSigner(keyStore, logManager),
                new PostingSettings(config.L1ChainId, new Address(config.RegistryAddress!), config.RollupId, new Address(config.PosterAddress!),
                    config.PostBatchPriorityFee, config.MaxPostBatchGas, !string.IsNullOrEmpty(config.L1BuilderRpcUrl), bundlesOnly), logManager));

    /// <summary>
    /// The poster key, read from the keystore with its own password file into a signer only the sequencer holds, so no
    /// JSON-RPC signing method of the node's wallet can reach the key that pays for L1.
    /// </summary>
    /// <exception cref="InvalidConfigurationException">The keystore does not open the poster key with the password.</exception>
    private ITxSigner PosterSigner(IKeyStore keyStore, ILogManager logManager)
    {
        Address poster = new(config.PosterAddress!);
        using SecureString password = FilePasswordProvider.GetPasswordFromFile(config.PosterPasswordFile!);
        (ProtectedPrivateKey? key, Result result) = keyStore.GetProtectedKey(poster, password);
        return key is null
            ? throw new InvalidConfigurationException($"The keystore does not open poster key {poster} with {nameof(IEezConfig)}.{nameof(IEezConfig.PosterPasswordFile)}: {result.Error}",
                ExitCodes.ConflictingConfigurations)
            : new Signer(config.L1ChainId, key, logManager);
    }

    private RemoteAttester[] Attesters()
    {
        RemoteAttester[] attesters = new RemoteAttester[config.Provers.Length];
        for (int i = 0; i < attesters.Length; i++)
        {
            ProverEndpoint endpoint = ProverEndpoint.Parse(config.Provers[i])!;
            attesters[i] = new RemoteAttester(endpoint.Url, endpoint.ProofSystem, endpoint.Attester);
        }

        return attesters;
    }
}
