// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using System.Security;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Crypto;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.JsonRpc.Client;
using Nethermind.KeyStore;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.TxPool;

namespace Nethermind.Eez;

internal sealed partial class RollupXModule
{
    private const string WitnessRpcClientKey = "Eez.Witness";
    private const string BuilderRpcClientKey = "Eez.Builder";

    /// <summary>Settles the RollupX chain the follower takes from the upstream sequencer, through <c>prove.v2</c> attesters.</summary>
    private void LoadRollupXComposer(ContainerBuilder builder)
    {
        // The batch's target timestamp must fall on the L1 slot the native schedule fixes, whatever the generic L1 block time says.
        RollupTiming timing = RollupTiming.From(config) with { L1BlockTimeMs = checked((uint)(rules.Schedule!.L1SlotSeconds * 1000)) };
        builder
            .AddSingleton<AttestationQuorum, ITimestamper, ILogManager>((clock, logManager) =>
                new AttestationQuorum(StreamingAttesters(), new ProveRetry(timing, clock), TimeSpan.FromMilliseconds(config.AttestationGraceMs), logManager))
            .AddSingleton<IQuorumRegistrationReader, IEezL1Api, ILogManager>((l1, logManager) =>
                new QuorumRegistrationReader(l1, new Address(config.RegistryAddress!), config.RollupId, logManager))
            .AddKeyedSingleton<IJsonRpcClient>(BuilderRpcClientKey, ctx =>
                new BasicJsonRpcClient(new Uri(config.L1BuilderRpcUrl!), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>(),
                    TimeSpan.FromMilliseconds(timing.L1BlockTimeMs)))
            .AddSingleton<IL1PostingApi>(static ctx => new L1PostingApi(ctx.ResolveKeyed<IJsonRpcClient>(EezModule.L1RpcClientKey),
                ctx.ResolveKeyed<IJsonRpcClient>(BuilderRpcClientKey), ctx.Resolve<IJsonSerializer>()))
            .AddSingleton<IPostBatchPoster, IL1PostingApi, IEezL1Api, IKeyStore, ILogManager>((posting, l1, keyStore, logManager) =>
                new PostBatchPoster(posting, l1, PosterSigner(keyStore, logManager),
                    new PostingSettings(config.L1ChainId, new Address(config.RegistryAddress!), config.RollupId, new Address(config.PosterAddress!),
                        config.PostBatchPriorityFee, config.MaxPostBatchGas, HasBuilder: true, BundlesOnly: true), logManager))
            .AddKeyedSingleton<HttpClient>(WitnessRpcClientKey, _ => NativeL1Client(config.WitnessRpcUrl!))
            .AddSingleton<IRollupXWindows>(ctx => new RollupXWindows(ctx.Resolve<IBlockTree>(), ctx.Resolve<NativeParentHistory>(), ctx.Resolve<NativeCanonicalHistory>(),
                ctx.Resolve<NativeL1Rules>(), ctx.ResolveKeyed<HttpClient>(WitnessRpcClientKey), ctx.Resolve<IJsonSerializer>(), config.RollupId,
                config.L1ChainId, rules.Schedule!.SyncIntervalBlocks, ctx.Resolve<ILogManager>()))
            .AddSingleton<IEezSequencer>(ctx => new RollupXComposer(ctx.Resolve<IBlockTree>(), ctx.Resolve<IRollupXWindows>(), ctx.Resolve<AttestationQuorum>(),
                ctx.Resolve<IQuorumRegistrationReader>(), ctx.Resolve<IPostBatchPoster>(), ctx.Resolve<IEezL1Api>(), new Address(config.RegistryAddress!), timing,
                new ComposerPolicy(config.ComposerSettleBlocks, config.MaxBlocksPerBatch, rules.Schedule!.SyncIntervalBlocks, TimeSpan.FromMilliseconds(config.L1PollingIntervalMs)),
                ctx.Resolve<ITimestamper>(), ctx.Resolve<ILogManager>()));
    }

    /// <summary>
    /// The poster key, read from the keystore with its own password file into a signer only the composer holds, so no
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
