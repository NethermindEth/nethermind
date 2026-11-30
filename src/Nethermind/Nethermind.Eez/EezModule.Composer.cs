// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Grpc.Net.Client;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.Eez;

public partial class EezModule
{
    private const string WitnessRpcClientKey = "Eez.Witness";

    /// <summary>Settles the RollupX chain the follower takes from the upstream sequencer, through <c>prove.v2</c> attesters.</summary>
    private void LoadRollupXComposer(ContainerBuilder builder)
    {
        RollupTiming timing = RollupTiming.From(config);
        LoadPosting(builder, timing, StreamingAttesters);
        builder
            .AddKeyedSingleton<IJsonRpcClient>(WitnessRpcClientKey, ctx =>
                new BasicJsonRpcClient(new Uri(config.WitnessRpcUrl!), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>()))
            .AddSingleton<IRollupXWindows>(ctx => new RollupXWindows(ctx.Resolve<IBlockTree>(), ctx.Resolve<NativeParentHistory>(), ctx.Resolve<NativeL1Rpc>(),
                ctx.ResolveKeyed<IJsonRpcClient>(WitnessRpcClientKey), config.RollupId, config.L1ChainId, timing.L1BlockTimeMs / 1000))
            .AddSingleton<IEezSequencer>(ctx => new RollupXComposer(ctx.Resolve<IRollupXWindows>(), ctx.Resolve<AttestationQuorum>(),
                ctx.Resolve<IQuorumRegistrationReader>(), ctx.Resolve<IPostBatchPoster>(), ctx.Resolve<IEezL1Api>(), timing,
                new ComposerPolicy(config.ComposerSettleBlocks, config.MaxBlocksPerBatch, rules.Schedule!.SyncIntervalBlocks, TimeSpan.FromMilliseconds(config.L1PollingIntervalMs)),
                ctx.Resolve<ITimestamper>(), ctx.Resolve<ILogManager>()));
    }

    private StreamingAttester[] StreamingAttesters()
    {
        StreamingAttester[] attesters = new StreamingAttester[config.Provers.Length];
        for (int i = 0; i < attesters.Length; i++)
        {
            ProverEndpoint endpoint = ProverEndpoint.Parse(config.Provers[i])!;
            GrpcChannel channel = GrpcChannel.ForAddress(endpoint.Url, new GrpcChannelOptions { MaxSendMessageSize = 1 << 30, MaxReceiveMessageSize = 64 * 1024 });
            attesters[i] = new StreamingAttester(new StreamingProver(new Prover.ProverClient(channel)), endpoint.ProofSystem, endpoint.Attester);
        }

        return attesters;
    }
}
