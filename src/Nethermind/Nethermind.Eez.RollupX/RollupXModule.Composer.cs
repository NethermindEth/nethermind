// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;

namespace Nethermind.Eez;

internal sealed partial class RollupXModule
{
    private const string WitnessRpcClientKey = "Eez.Witness";

    /// <summary>Settles the RollupX chain the follower takes from the upstream sequencer, through <c>prove.v2</c> attesters.</summary>
    private void LoadRollupXComposer(ContainerBuilder builder)
    {
        // The batch's target timestamp must fall on the L1 slot the native schedule fixes, whatever the generic L1 block time says.
        RollupTiming timing = RollupTiming.From(config) with { L1BlockTimeMs = checked((uint)(rules.Schedule!.L1SlotSeconds * 1000)) };
        LoadSettlement(builder, config, timing, ProveService.V2,
            () => new PostingSettings(config.L1ChainId, new Address(config.RegistryAddress!), config.RollupId, new Address(config.PosterAddress!),
                config.PostBatchPriorityFee, config.MaxPostBatchGas, HasBuilder: true, BundlesOnly: true), TimeSpan.FromMilliseconds(timing.L1BlockTimeMs));
        builder
            .AddKeyedSingleton<HttpClient>(WitnessRpcClientKey, _ => NativeL1Client(config.WitnessRpcUrl!))
            .AddSingleton<IRollupXWindows>(ctx => new RollupXWindows(ctx.Resolve<IBlockTree>(), ctx.Resolve<NativeParentHistory>(), ctx.Resolve<NativeCanonicalHistory>(),
                ctx.Resolve<NativeL1Rules>(), ctx.ResolveKeyed<HttpClient>(WitnessRpcClientKey), config.RollupId,
                config.L1ChainId, rules.Schedule!.SyncIntervalBlocks, ctx.Resolve<ILogManager>()))
            .AddSingleton<IEezSequencer>(ctx => new RollupXComposer(ctx.Resolve<IBlockTree>(), ctx.Resolve<IRollupXWindows>(), ctx.Resolve<AttestationQuorum>(),
                ctx.Resolve<IQuorumRegistrationReader>(), ctx.Resolve<IPostBatchPoster>(), ctx.Resolve<IEezL1Api>(), new Address(config.RegistryAddress!), timing,
                new ComposerPolicy(config.ComposerSettleBlocks, config.BlocksPerBatch(), rules.Schedule!.SyncIntervalBlocks, TimeSpan.FromMilliseconds(config.L1PollingIntervalMs)),
                ctx.Resolve<ITimestamper>(), ctx.Resolve<ILogManager>()));
    }
}
