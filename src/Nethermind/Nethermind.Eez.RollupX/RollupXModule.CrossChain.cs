// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.CrossChain;
using Nethermind.JsonRpc.Client;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.TxPool;

namespace Nethermind.Eez;

internal sealed partial class RollupXModule
{
    /// <summary>Holds cross-chain transactions from both source chains for the sequencer's Sync slots.</summary>
    private void LoadCrossChain(ContainerBuilder builder) => builder
        .AddSingleton<HeldPool>(_ => new HeldPool(HeldPoolLimits.From(config)))
        .AddSingleton<CrossChainIngress>(ctx => new CrossChainIngress(ctx.Resolve<HeldPool>(), Inbound(ctx), Outbound(ctx), ctx.Resolve<ILogManager>()))
        .AddDecorator<ITxSender, CrossChainTxSender>()
        .RegisterSingletonJsonRpcModule<IEezCrossChainRpcModule, EezCrossChainRpcModule>();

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
