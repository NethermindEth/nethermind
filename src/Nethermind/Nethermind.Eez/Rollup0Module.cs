// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Security;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Rpc;
using Nethermind.Eez.Sequencer;
using Nethermind.Init.Modules;
using Nethermind.JsonRpc.Client;
using Nethermind.KeyStore;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.State;
using Nethermind.TxPool;

namespace Nethermind.Eez;

internal sealed class Rollup0Module(IEezConfig config, EezChainRules rules) : EezRollupModule
{
    private const string BuilderRpcClientKey = "Eez.Builder";

    internal override void ValidateRoles()
    {
        if (rules.UsesRollup0NativeTransactions && config.SequencerEnabled)
            throw new InvalidConfigurationException("Native Rollup0 sequencing is not supported.", ExitCodes.ConflictingConfigurations);
    }

    internal override void RegisterTransactionTypes(INethermindApi api)
    {
        ulong chainId = api.SpecProvider!.ChainId;
        if (rules.UsesRollup0NativeTransactions)
            api.RegisterTxType<EezNativeContractTransactionForRpc>(EezTxType.CreateDecoder(rules), EezTxType.CreateValidator(chainId, rules));
        else
            api.RegisterTxType<EezSystemTransactionForRpc>(EezTxType.CreateDecoder(), EezTxType.CreateValidator(chainId));
    }

    protected override void Load(ContainerBuilder builder)
    {
        if (rules.UsesRollup0NativeTransactions)
            builder.AddSingleton<IBlockValidator, Rollup0NativeBlockValidator>();
        if (!config.FollowerEnabled) return;

        builder
            .AddSingleton<IEezFollowerRules>(rules.UsesRollup0NativeTransactions ? Rollup0FollowerRules.Native : Rollup0FollowerRules.Legacy)
            .AddSingleton<IDerivedHeaderRules, Rollup0HeaderRules>()
            .AddSingleton<IBatchDerivation, Rollup0BatchDerivation>()
            .AddSingleton<IL1BatchScanner, IEezL1Api, ILogManager>((l1, logs) =>
                new L1BatchScanner(l1, new Address(config.RegistryAddress!), config.RollupId, logs));

        if (rules.UsesRollup0NativeTransactions)
            builder.AddSingleton<IDerivedBlockExecutor>(static ctx => new DerivedBlockExecutor(
                ctx.Resolve<ILifetimeScope>(), ctx.Resolve<IWorldStateManager>(), ctx.Resolve<DerivedBlockBuilder>(),
                static scope => scope.AddScoped<NativeDerivedSuffix>()
                    .AddScoped<IBlockProcessor.IBlockTransactionsExecutor, NativeDerivedTransactionsExecutor>()));

        if (config.SequencerEnabled) LoadSequencer(builder);
    }

    private void LoadSequencer(ContainerBuilder builder)
    {
        RollupTiming timing = RollupTiming.From(config);
        Address beneficiary = string.IsNullOrEmpty(config.SequencerFeeRecipient) ? Address.Zero : new Address(config.SequencerFeeRecipient);
        builder
            .AddDatabase(WitnessStore.DbName, WitnessStore.DbName, "eezWitnesses")
            .AddSingleton<IWitnessStore, WitnessStore>()
            .AddSingleton<IWitnessRecorder, WitnessRecorder>()
            .AddSingleton<ILiveBlockProducer, IBlockProducerEnvFactory, IDerivedHeaderRules>((envFactory, headerRules) =>
                new LiveBlockProducer(envFactory, headerRules, beneficiary,
                    PostBatchGas.DaBytesPerBlock(config.MaxPostBatchGas, config.RollupId, beneficiary, config.Provers.Length, timing.K)))
            .AddSingleton<ISequencedBlocks, ILiveBlockProducer, IDerivedBlockExecutor, IEezL2Engine, IWitnessRecorder, ILogManager>(
                (live, derived, engine, witnesses, logManager) => new SequencedBlocks(live, derived, engine, witnesses, beneficiary, logManager))
            .AddSingleton<OptimisticLedger>()
            .AddSingleton<AttestationQuorum, ITimestamper, ILogManager>((clock, logManager) =>
                new AttestationQuorum(Attesters(), new ProveRetry(timing, clock), TimeSpan.FromMilliseconds(config.AttestationGraceMs), logManager))
            .AddSingleton<IQuorumRegistrationReader, IEezL1Api, ILogManager>((l1, logManager) =>
                new QuorumRegistrationReader(l1, new Address(config.RegistryAddress!), config.RollupId, logManager))
            .AddKeyedSingleton<IJsonRpcClient>(BuilderRpcClientKey, static ctx =>
            {
                IEezConfig eez = ctx.Resolve<IEezConfig>();
                return string.IsNullOrEmpty(eez.L1BuilderRpcUrl)
                    ? ctx.ResolveKeyed<IJsonRpcClient>(EezModule.L1RpcClientKey)
                    : new BasicJsonRpcClient(new Uri(eez.L1BuilderRpcUrl), ctx.Resolve<IJsonSerializer>(), ctx.Resolve<ILogManager>());
            })
            .AddSingleton<IL1PostingApi>(static ctx => new L1PostingApi(ctx.ResolveKeyed<IJsonRpcClient>(EezModule.L1RpcClientKey),
                ctx.ResolveKeyed<IJsonRpcClient>(BuilderRpcClientKey), ctx.Resolve<IJsonSerializer>()))
            .AddSingleton<IPostBatchPoster, IL1PostingApi, IEezL1Api, IKeyStore, ILogManager>((posting, l1, keyStore, logManager) =>
                new PostBatchPoster(posting, l1, PosterSigner(keyStore, logManager),
                    new PostingSettings(config.L1ChainId, new Address(config.RegistryAddress!), config.RollupId, new Address(config.PosterAddress!),
                        config.PostBatchPriorityFee, config.MaxPostBatchGas, !string.IsNullOrEmpty(config.L1BuilderRpcUrl)), logManager))
            .AddSingleton<IBatchCheck, LocalSettlementCheck>()
            .AddSingleton<ISyncSlotComposer>(ctx => new SyncSlotComposer(ctx.Resolve<IBlockTree>(), ctx.Resolve<ISequencedBlocks>(), ctx.Resolve<IWitnessRecorder>(),
                ctx.Resolve<OptimisticLedger>(), ctx.Resolve<AttestationQuorum>(), ctx.Resolve<IQuorumRegistrationReader>(), ctx.Resolve<IPostBatchPoster>(),
                ctx.Resolve<IBatchCheck>(), ctx.Resolve<EezSettlementContext>(), timing,
                new ComposerSettings(Math.Max(config.MaxBlocksPerBatch / timing.K, 1) * timing.K, config.MaxPostBatchGas), ctx.Resolve<ILogManager>()))
            .AddSingleton<IEezSequencer>(ctx => new EezSequencer(timing, ctx.Resolve<IBlockTree>(), ctx.Resolve<ISequencedBlocks>(),
                ctx.Resolve<ISyncSlotComposer>(), ctx.Resolve<ITimestamper>(), config.MaxSpeculativeDepth, ctx.Resolve<ILogManager>()));
    }

    /// <summary>
    /// The poster key, read from the keystore with its own password file into a signer only the sequencer holds, so no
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

    private RemoteAttester[] Attesters()
    {
        RemoteAttester[] attesters = new RemoteAttester[config.Provers.Length];
        for (int i = 0; i < attesters.Length; i++)
        {
            ProverEndpoint endpoint = ProverEndpoint.Parse(config.Provers[i])!;
            attesters[i] = new RemoteAttester(endpoint.Url, endpoint.ProofSystem, endpoint.Attester);
        }

        return attesters;
    }
}
