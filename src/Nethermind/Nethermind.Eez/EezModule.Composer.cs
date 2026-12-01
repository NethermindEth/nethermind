// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.Eez;

public partial class EezModule
{
    private const string WitnessRpcClientKey = "Eez.Witness";

    /// <summary>Settles the RollupX chain the follower takes from the upstream sequencer, through <c>prove.v2</c> attesters.</summary>
    private void LoadRollupXComposer(ContainerBuilder builder)
    {
        // The batch's target timestamp must fall on the L1 slot the native schedule fixes, whatever the generic L1 block time says.
        RollupTiming timing = RollupTiming.From(config) with { L1BlockTimeMs = checked((uint)(rules.Schedule!.L1SlotSeconds * 1000)) };
        LoadPosting(builder, timing, StreamingAttesters, bundlesOnly: true);
        builder
            .AddKeyedSingleton<HttpClient>(WitnessRpcClientKey, _ => NativeL1Client(config.WitnessRpcUrl!))
            .AddSingleton<IRollupXWindows>(ctx => new RollupXWindows(ctx.Resolve<IBlockTree>(), ctx.Resolve<NativeParentHistory>(), ctx.Resolve<NativeL1Rpc>(),
                ctx.Resolve<NativeL1Rules>(), ctx.ResolveKeyed<HttpClient>(WitnessRpcClientKey), ctx.Resolve<IJsonSerializer>(), config.RollupId,
                config.L1ChainId, rules.Schedule!.SyncIntervalBlocks))
            .AddSingleton<IEezSequencer>(ctx => new RollupXComposer(ctx.Resolve<IBlockTree>(), ctx.Resolve<IRollupXWindows>(), ctx.Resolve<AttestationQuorum>(),
                ctx.Resolve<IQuorumRegistrationReader>(), ctx.Resolve<IPostBatchPoster>(), ctx.Resolve<IEezL1Api>(), new Address(config.RegistryAddress!), timing,
                new ComposerPolicy(config.ComposerSettleBlocks, config.MaxBlocksPerBatch, rules.Schedule!.SyncIntervalBlocks, TimeSpan.FromMilliseconds(config.L1PollingIntervalMs)),
                ctx.Resolve<ITimestamper>(), ctx.Resolve<ILogManager>()));
    }

    private StreamingAttester[] StreamingAttesters()
    {
        StreamingAttester[] attesters = new StreamingAttester[config.Provers.Length];
        for (int i = 0; i < attesters.Length; i++)
        {
            ProverEndpoint endpoint = ProverEndpoint.Parse(config.Provers[i])!;
            attesters[i] = new StreamingAttester(endpoint.Url, endpoint.ProofSystem, endpoint.Attester);
        }

        return attesters;
    }
}
