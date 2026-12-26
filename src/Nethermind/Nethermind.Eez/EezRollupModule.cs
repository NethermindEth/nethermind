// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Security;
using Autofac;
using Nethermind.Api;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.JsonRpc.Client;
using Nethermind.KeyStore;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.Eez;

/// <summary>Registers the node services specific to an EEZ profile.</summary>
public abstract class EezRollupModule : Module
{
    private const string BuilderRpcClientKey = "Eez.Builder";
    private const string TargetRpcClientKey = "Eez.Target";

    /// <summary>Rejects roles that the profile cannot run with the node configuration.</summary>
    public abstract void ValidateRoles();
    /// <summary>Registers transaction decoder, validator and RPC bindings for the node process.</summary>
    public abstract void RegisterTransactionTypes(INethermindApi api);

    private protected static void LoadSettlement(ContainerBuilder builder, IEezConfig config, RollupTiming timing, ProveService service,
        Func<PostingSettings> posting, TimeSpan builderTimeout) =>
        builder
            .AddSingleton<AttestationQuorum, ITimestamper, ILogManager>((clock, logManager) =>
                new AttestationQuorum(StreamingAttester.For(config.Provers, service), new ProveRetry(timing, clock), TimeSpan.FromMilliseconds(config.AttestationGraceMs), logManager))
            .AddSingleton<IQuorumRegistrationReader, IEezL1Api, ILogManager>((l1, logManager) =>
                new QuorumRegistrationReader(l1, new Address(config.RegistryAddress!), config.RollupId, logManager))
            .AddKeyedSingleton<IJsonRpcClient>(BuilderRpcClientKey, ctx => string.IsNullOrEmpty(config.L1BuilderRpcUrl)
                ? ctx.ResolveKeyed<IJsonRpcClient>(EezModule.L1RpcClientKey)
                : new BasicJsonRpcClient(new Uri(config.L1BuilderRpcUrl), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>(), builderTimeout))
            .AddKeyedSingleton<IJsonRpcClient>(TargetRpcClientKey, ctx =>
                new BasicJsonRpcClient(new Uri(config.L1TargetRpcUrl!), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>(), builderTimeout))
            .AddSingleton<IL1PostingApi>(static ctx => new L1PostingApi(ctx.ResolveKeyed<IJsonRpcClient>(EezModule.L1RpcClientKey),
                ctx.ResolveKeyed<IJsonRpcClient>(BuilderRpcClientKey), ctx.Resolve<IJsonSerializer>()))
            .AddSingleton<IPostBatchPoster>(ctx =>
            {
                ILogManager logs = ctx.Resolve<ILogManager>();
                IEezL1Api? targetL1 = string.IsNullOrEmpty(config.L1TargetRpcUrl) ? null
                    : new EezL1Api(ctx.ResolveKeyed<IJsonRpcClient>(TargetRpcClientKey));
                return new PostBatchPoster(ctx.Resolve<IL1PostingApi>(), ctx.Resolve<IEezL1Api>(),
                    PosterSigner(config, ctx.Resolve<IKeyStore>(), logs), posting(), logs, ctx.Resolve<ITimestamper>(), timing, targetL1);
            });

    /// <summary>
    /// The poster key, read from the keystore with its own password file into a signer only the sequencer holds, so no
    /// JSON-RPC signing method of the node's wallet can reach the key that pays for L1.
    /// </summary>
    private static Signer PosterSigner(IEezConfig config, IKeyStore keyStore, ILogManager logManager)
    {
        Address poster = new(config.PosterAddress!);
        using SecureString password = FilePasswordProvider.GetPasswordFromFile(config.PosterPasswordFile!);
        (ProtectedPrivateKey? key, Result result) = keyStore.GetProtectedKey(poster, password);
        return key is null
            ? throw new InvalidConfigurationException($"The keystore does not open poster key {poster} with {nameof(IEezConfig)}.{nameof(IEezConfig.PosterPasswordFile)}: {result.Error}",
                ExitCodes.ConflictingConfigurations)
            : new Signer(config.L1ChainId, key, logManager);
    }
}
