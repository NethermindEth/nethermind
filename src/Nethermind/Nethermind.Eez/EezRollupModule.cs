// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Security;
using Autofac;
using Nethermind.Api;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc.Client;
using Nethermind.KeyStore;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.TxPool;

namespace Nethermind.Eez;

/// <summary>Registers the node services specific to an EEZ profile.</summary>
public abstract class EezRollupModule : Module
{
    private const string BuilderRpcClientKey = "Eez.Builder";

    /// <summary>Rejects roles that the profile cannot run with the node configuration.</summary>
    public abstract void ValidateRoles();
    /// <summary>Registers transaction decoder, validator and RPC bindings for the node process.</summary>
    public abstract void RegisterTransactionTypes(INethermindApi api);

    /// <summary>Publishes the profile's transaction decoder to the node's RPC and compatibility registries.</summary>
    protected static void RegisterTransactionType<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(
        INethermindApi api, EezChainRules rules, ITxValidator validator) where T : TransactionForRpc, IFromTransaction<T> =>
        api.RegisterTxType<T>(rules.TransactionDecoder.GetDecoder(T.TxType), validator);

    /// <summary>
    /// Registers what every sequencer and composer settles its batches with: the attesters on <paramref name="service"/>,
    /// the quorum registration reader, the L1 posting API through the builder and the poster.
    /// </summary>
    /// <param name="builderTimeout">How long a call to the builder may take.</param>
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
            .AddSingleton<IL1PostingApi>(static ctx => new L1PostingApi(ctx.ResolveKeyed<IJsonRpcClient>(EezModule.L1RpcClientKey),
                ctx.ResolveKeyed<IJsonRpcClient>(BuilderRpcClientKey), ctx.Resolve<IJsonSerializer>()))
            .AddSingleton<IPostBatchPoster, IL1PostingApi, IEezL1Api, IKeyStore, ILogManager>((api, l1, keyStore, logManager) =>
                new PostBatchPoster(api, l1, PosterSigner(config, keyStore, logManager), posting(), logManager));

    /// <summary>
    /// The poster key, read from the keystore with its own password file into a signer only the sequencer holds, so no
    /// JSON-RPC signing method of the node's wallet can reach the key that pays for L1.
    /// </summary>
    /// <exception cref="InvalidConfigurationException">The keystore does not open the poster key with the password.</exception>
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
