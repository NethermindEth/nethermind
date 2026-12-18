// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Sequencer;
using Nethermind.JsonRpc.Client;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.TxPool;
using Nethermind.TxPool.Filters;

namespace Nethermind.Eez;

internal sealed partial class RollupXModule
{
    /// <summary>Holds cross-chain transactions from both source chains for the sequencer's Sync slots.</summary>
    /// <param name="maxWindowBlocks">The most blocks a batch settles, which a Sync block with groups must end.</param>
    private void LoadCrossChain(ContainerBuilder builder, ulong maxWindowBlocks, Address beneficiary) => builder
        .AddSingleton<HeldPool>(_ => new HeldPool(HeldPoolLimits.From(config)))
        .AddSingleton<CrossChainIngress>(ctx => new CrossChainIngress(ctx.Resolve<HeldPool>(), Inbound(ctx), Outbound(ctx), ctx.Resolve<ILogManager>()))
        .AddSingleton<RollupXRichSettlement>(ctx => new RollupXRichSettlement(ctx.Resolve<ISpecProvider>(), rules, History(), config.RollupId, ctx.Resolve<ILogManager>()))
        .AddSingleton<ICrossChainSimulations>(ctx => new NodeCrossChainSimulations(ctx.Resolve<IWorldStateManager>(), ctx.Resolve<IDerivedHeaderRules>(),
            ctx.Resolve<ISpecProvider>(), ctx.Resolve<NativeL1Rules>().Specs, new BlockhashProvider(ctx.Resolve<IBlockhashCache>(), ctx.Resolve<ILogManager>()),
            ctx.ResolveKeyed<IJsonRpcClient>(EezModule.L1RpcClientKey), new Address(config.RegistryAddress!), rules.Eezl2Address, config.RollupId, beneficiary,
            ctx.Resolve<ILogManager>()))
        .AddSingleton<CrossChainSequencing>(ctx => new CrossChainSequencing(ctx.Resolve<CrossChainIngress>(),
            new CrossChainComposer(ctx.Resolve<HeldPool>(), config.CrossChainMaxTransactionsPerBundle, ctx.Resolve<ILogManager>()), ctx.Resolve<ICrossChainSimulations>(),
            ctx.Resolve<IBlockTree>(), new EezSettlementContext(config.RollupId, ctx.Resolve<ISpecProvider>().ChainId, Address.Zero, default, rules.Schedule!.BlockIntervalSeconds),
            rules, maxWindowBlocks, ctx.Resolve<ILogManager>()))
        .Bind<IRollupXCrossChain, CrossChainSequencing>()
        .Bind<IPostedBatchObserver, CrossChainSequencing>()
        .AddSingleton<IIncomingTxFilter, CrossChainNonceFilter>()
        .AddDecorator<ITxSender, CrossChainTxSender>()
        .RegisterSingletonJsonRpcModule<IEezCrossChainRpcModule, EezCrossChainRpcModule>();

    private NativeHistorySchedule History() => new(rules.Schedule!.GenesisTimestamp, rules.Schedule.BlockIntervalSeconds,
        rules.Schedule.SyncIntervalBlocks, rules.NativeHistoryOffset);

    private CrossChainSource Inbound(IComponentContext ctx)
    {
        string traceKey = string.IsNullOrEmpty(config.L1TraceRpcUrl) ? EezModule.L1RpcClientKey : EezModule.L1TraceRpcClientKey;
        return new CrossChainSource(CrossChainDirection.Inbound, config.L1ChainId, new RpcSourceState(ctx.ResolveKeyed<IJsonRpcClient>(EezModule.L1RpcClientKey)),
            new TraceCrossChainClassifier(ctx.ResolveKeyed<IJsonRpcClient>(traceKey), new Address(config.RegistryAddress!)));
    }

    private CrossChainSource Outbound(IComponentContext ctx)
    {
        ISpecProvider specs = ctx.Resolve<ISpecProvider>();
        IBlockTree blockTree = ctx.Resolve<IBlockTree>();
        return new CrossChainSource(CrossChainDirection.Outbound, specs.ChainId,
            new LocalSourceState(blockTree, ctx.Resolve<IStateReader>(), ctx.Resolve<ITxPool>(), specs),
            new LocalCrossChainClassifier(blockTree, ctx.Resolve<IShareableTxProcessorSource>(), specs, rules.Eezl2Address));
    }
}
