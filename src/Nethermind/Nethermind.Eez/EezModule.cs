// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Config;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Network;
using Nethermind.Eez.Sequencer;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;
using Nethermind.Synchronization.FastSync;

namespace Nethermind.Eez;

public class EezModule(IEezConfig config, EezChainRules rules, EezRollupModule profile) : Module
{
    internal const string L1RpcClientKey = "Eez.L1";
    internal const string L1TraceRpcClientKey = "Eez.L1Trace";
    internal const string SequencerRpcClientKey = "Eez.Sequencer";

    protected override void Load(ContainerBuilder builder)
    {
        base.Load(builder);

        builder
            .AddSingleton(rules)
            .AddSingleton(rules.TransactionDecoder)
            .AddSingleton<BlockDecoder, IHeaderDecoder, TxDecoder>(static (header, transaction) => new BlockDecoder(header, transaction))
            .AddSingleton<BlockBodyDecoder, IHeaderDecoder, TxDecoder>(static (header, transaction) => new BlockBodyDecoder(header, transaction))
            .AddDecorator<ISpecProvider, EezSpecProvider>()
            .AddScoped<ITransactionProcessor, EezTransactionProcessor>()
            .AddSingleton<ITransactionProcessorFactory, EezTransactionProcessorFactory>()
            .AddSingleton<IExecutionRequestsProcessor>(EezEmptyExecutionRequestsProcessor.Instance)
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

        if (config.FollowerEnabled)
            LoadFollower(builder);

        builder.RegisterModule(profile);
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
            .AddSingleton<IEezL1TraceApi>(static ctx => new EezL1Api(ctx.ResolveKeyed<IJsonRpcClient>(
                string.IsNullOrEmpty(ctx.Resolve<IEezConfig>().L1TraceRpcUrl) ? L1RpcClientKey : L1TraceRpcClientKey)))
            .AddKeyedSingleton<IJsonRpcClient>(L1TraceRpcClientKey, static ctx =>
                new BasicJsonRpcClient(new Uri(ctx.Resolve<IEezConfig>().L1TraceRpcUrl!), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>()))
            .AddSingleton<EezSettlementContext, ISpecProvider>(specProvider =>
                new EezSettlementContext(config.RollupId, specProvider.ChainId, Address.Zero, default, config.L2BlockTimeSeconds, config.L2GasLimit))
            .AddSingleton<DerivedBlockBuilder>()
            .AddSingleton<IDerivedBlockExecutor, DerivedBlockExecutor>()
            .AddSingleton<IEezL2Engine, EezL2Engine>()
            .AddSingleton<ResumePointFinder, IEezL1Api, IBlockTree, IEezFollowerRules>((l1, blockTree, followerRules) =>
                new ResumePointFinder(l1, blockTree, new Address(config.RegistryAddress!), config.RollupId, config.RegistryDeployBlock, config.L1LogScanBlocks, followerRules))
            .AddSingleton<IBatchReconciler, BatchReconciler>()
            .AddSingleton<IUnsafeHeadSource>(NullUnsafeHeadSource.Instance)
            .AddSingleton<EezFollower>()
            .AddSingleton<EezDriver>(static ctx => new EezDriver(ctx.Resolve<EezFollower>(),
                ctx.Resolve<IEezConfig>() is { SequencerEnabled: true } or { ComposerEnabled: true } ? ctx.Resolve<IEezSequencer>() : null, ctx.Resolve<IEezConfig>(), ctx.Resolve<ITimestamper>(),
                ctx.Resolve<IProcessExitSource>(), ctx.Resolve<ILogManager>(),
                ctx.Resolve<IEezConfig>() is { PeerSyncEnabled: true, SequencerEnabled: false } ? ctx.Resolve<EezPeerNetwork>() : null,
                ctx.Resolve<IEezConfig>() is { PeerSyncEnabled: true, SequencerEnabled: true } ? ctx.Resolve<SequencerHeadPublisher>() : null));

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

        if (config.PeerSyncEnabled)
        {
            builder
                .AddSingleton<EezPeerNetwork>()
                .AddSingleton<SequencerHeadTracker, EezPeerNetwork>(static network => network.Tracker)
                .AddDecorator<INodeSource, EezPeerDiscovery>()
                .AddSingleton<EezPeerRecordProvider>()
                .AddDecorator<INodeRecordProvider>(static (context, inner) =>
                    context.Resolve<EezPeerRecordProvider>(TypedParameter.From(inner)));
            if (config.SequencerEnabled)
            {
                builder.AddSingleton<SequencerHeadPublisher, EezPeerNetwork, IBlockTree, ITimestamper, ILogManager>((peers, blockTree, clock, logManager) =>
                    new SequencerHeadPublisher(peers.Codec, peers.Publish, blockTree,
                        SequencerHeadPublisher.ReadKey(config.SequencerHeadKeyFile!, new Address(config.SequencerP2PSigner!)), config.RollupId, clock, logManager));
            }
            else
            {
                builder
                    .AddSingleton<SequencerPeerBlocks>()
                    .AddSingleton<IUnsafeHeadSource, SequencerPeerHeadSource>();
            }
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

}
