// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Config;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using Nethermind.TxPool.Filters;

namespace Nethermind.Eez;

internal sealed partial class RollupXModule
{
    /// <summary>
    /// How the sequencer posts. With cross-chain groups a batch goes only as a bundle: its inbound L1 transactions must land
    /// right after it, and through the mempool the batch could settle without them.
    /// </summary>
    /// <remarks>rX:crates/eez-l1/src/submitter.rs treats a builder without bundle support as an error, never as a mempool fallback.</remarks>
    internal static PostingSettings SequencerPosting(IEezConfig eez) =>
        new(eez.L1ChainId, new Address(eez.RegistryAddress!), eez.RollupId, new Address(eez.PosterAddress!), eez.PostBatchPriorityFee,
            eez.MaxPostBatchGas, !string.IsNullOrEmpty(eez.L1BuilderRpcUrl), BundlesOnly: eez.CrossChainEnabled);

    /// <summary>Sequences the native RollupX chain and settles it through <c>prove.v2</c> attesters, with the witnesses the node records.</summary>
    private void LoadRollupXSequencer(ContainerBuilder builder)
    {
        RollupXTiming timing = RollupXTiming.From(config, rules.Schedule!);
        Address beneficiary = string.IsNullOrEmpty(config.SequencerFeeRecipient) ? Address.Zero : new Address(config.SequencerFeeRecipient);
        ulong maxBlocks = RollupXSettlementPlanner.MaxWindowBlocks / timing.K * timing.K;
        LoadSettlement(builder, config, timing.Common, ProveService.V2, () => SequencerPosting(config), TimeSpan.FromMilliseconds(timing.L1BlockTimeMs));
        builder
            .AddDatabase(WitnessStore.DbName, WitnessStore.DbName, "eezWitnesses")
            .AddSingleton<IWitnessStore, WitnessStore>()
            .AddSingleton<IWitnessRecorder, WitnessRecorder>()
            .AddSingleton<SequencedBlockCommitter>()
            .AddSingleton<OptimisticLedger>()
            .AddSingleton<SequencerSettlement>()
            .AddSingleton<IRollupXWindows>(ctx => new RollupXWindows(ctx.Resolve<IBlockTree>(), ctx.Resolve<NativeParentHistory>(), ctx.Resolve<NativeCanonicalHistory>(),
                ctx.Resolve<NativeL1Rules>(), RecordedWitness(ctx.Resolve<IWitnessRecorder>()), config.RollupId, config.L1ChainId, rules.Schedule!.SyncIntervalBlocks, ctx.Resolve<ILogManager>(),
                ctx.ResolveOptional<RollupXRichSettlement>()))
            .AddSingleton<RollupXSequencingDa>(ctx => new RollupXSequencingDa(ctx.Resolve<IBlockTree>(), ctx.Resolve<NativeL1Rules>(), timing.K, timing.L2BlockSeconds,
                RollupXWindows.MaxBlobsPerTransaction))
            .AddSingleton<IIncomingTxFilter, RollupXTransactionDaFilter>()
            .AddSingleton<IRollupXBlocks>(ctx => new RollupXBlocks(ctx.Resolve<SequencedBlockCommitter>(), ctx.Resolve<NativeDerivedBlockExecutor>(),
                ctx.Resolve<IBlockProducerTxSourceFactory>().Create(), ctx.Resolve<RollupXSequencingDa>(),
                ctx.Resolve<IDerivedHeaderRules>(), ctx.Resolve<NativeParentHistory>(), ctx.Resolve<NativeCanonicalHistory>(), rules, ctx.Resolve<ISpecProvider>().ChainId, beneficiary))
            .AddSingleton<IRollupXSlotSettlement>(ctx => new RollupXSlotSettlement(ctx.Resolve<IRollupXWindows>(), ctx.Resolve<AttestationQuorum>(),
                ctx.Resolve<IQuorumRegistrationReader>(), ctx.Resolve<SequencerSettlement>(), rules.Schedule!.SyncIntervalBlocks, maxBlocks, ctx.Resolve<ILogManager>(),
                ctx.ResolveOptional<IRollupXCrossChain>()))
            .AddSingleton<IRollupXSettlementAnchors>(ctx => new RollupXSettlementAnchors(ctx.Resolve<ISettledAnchorSource>(), ctx.Resolve<IEezL1Api>(),
                new Address(config.RegistryAddress!), config.RollupId, config.RegistryDeployBlock))
            .AddSingleton<IRollupXSettlementPolicy>(ctx => new RollupXSettlementPlanner(RollupXPolicyConfig.From(config), ctx.Resolve<IRollupXSettlementAnchors>(),
                ctx.Resolve<IBlockTree>(), ctx.Resolve<NativeL1Rules>(), timing.K, ctx.Resolve<ILogManager>()))
            .AddSingleton<IEezSequencer>(ctx => new RollupXSequencer(timing, ctx.Resolve<IRollupXBlocks>(), ctx.Resolve<IRollupXSlotSettlement>(),
                ctx.Resolve<IRollupXSettlementPolicy>(), ctx.Resolve<ITimestamper>(),
                ctx.Resolve<IBlockTree>().Genesis!.Timestamp, config.MaxSpeculativeDepth, ctx.Resolve<ILogManager>(), ctx.ResolveOptional<IRollupXCrossChain>()));
        if (config.CrossChainEnabled) LoadCrossChain(builder, maxBlocks, beneficiary);
    }

    /// <summary>The witness the node recorded when it committed the block, or generates now.</summary>
    private static WindowWitness RecordedWitness(IWitnessRecorder recorder) => (parent, block, _, _, _) =>
    {
        using Witness witness = recorder.Get(parent, block);
        return Task.FromResult<FrontWitness?>(new FrontWitness([.. witness.State], [.. witness.Codes], [.. witness.Keys], [.. witness.Headers]));
    };
}
