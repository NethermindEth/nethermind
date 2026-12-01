// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Rpc;
using Nethermind.Logging;

namespace Nethermind.Eez;

internal sealed partial class RollupXModule(IEezConfig config, EezChainRules rules) : EezRollupModule
{
    private const string L1BeaconClientKey = "Eez.L1Beacon";

    internal override void ValidateRoles()
    {
        RollupXSchedule schedule = rules.Schedule!;
        string? refused = config switch
        {
            { MaxFollowerBatchBlocks: <= 0 } when rules.UsesNativeContract =>
                $"{nameof(IEezConfig.MaxFollowerBatchBlocks)} must be positive for a native RollupX follower",
            { FollowerEnabled: false } when rules.UsesNativeContract =>
                $"{nameof(IEezConfig.FollowerEnabled)} is required for native RollupX execution",
            { FollowerEnabled: true, L1ChainConfigPath: null or "" } when rules.UsesNativeContract =>
                $"{nameof(IEezConfig.L1ChainConfigPath)} is required for a native RollupX follower",
            { SequencerEnabled: true } => $"{nameof(IEezConfig.SequencerEnabled)} is not supported on a RollupX chain yet",
            { FollowerEnabled: true } when !Uri.TryCreate(config.L1BeaconUrl, UriKind.Absolute, out _) =>
                $"{nameof(IEezConfig.FollowerEnabled)} on a RollupX chain requires a valid {nameof(IEezConfig.L1BeaconUrl)}, its batches being in blobs",
            { FollowerEnabled: true } when config.L1ChainId != schedule.L1Reference.ChainId =>
                $"{nameof(IEezConfig.L1ChainId)} must be {schedule.L1Reference.ChainId}, the L1 the genesis is pinned to",
            _ => null,
        };
        if (refused is not null)
        {
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{refused}.", ExitCodes.ConflictingConfigurations);
        }
    }

    internal override void RegisterTransactionTypes(INethermindApi api)
    {
        ulong chainId = api.SpecProvider!.ChainId;
        if (!rules.UsesNativeSystemTransactions)
        {
            api.RegisterTxType<EezSystemTransactionForRpc>(EezTxType.CreateDecoder(), EezTxType.CreateValidator(chainId));
            return;
        }
        if (rules.UsesNativeContract)
        {
            api.RegisterTxType<EezNativeContractTransactionForRpc>(EezTxType.CreateDecoder(rules), EezTxType.CreateValidator(chainId, rules));
            api.RegisterTxType<EezNativeHistoryTransactionForRpc>(new EezNativeHistoryTxDecoder(rules.NativeFormat), EezTxType.CreateValidator(chainId, rules));
            return;
        }
        api.RegisterTxType<EezNativeSystemTransactionForRpc>(EezTxType.CreateDecoder(rules), EezTxType.CreateValidator(chainId, rules));
    }

    protected override void Load(ContainerBuilder builder)
    {
        builder.AddDecorator<IHeaderValidator, RollupXHeaderValidator>();
        if (!config.FollowerEnabled) return;
        if (rules.UsesNativeContract) LoadNativeFollower(builder);
        LoadRollupXDerivation(builder);
    }

    /// <summary>RollupX derives from the blobs a beacon node serves, under its genesis-pinned grid and seeds.</summary>
    private void LoadRollupXDerivation(ContainerBuilder builder)
    {
        builder
            .AddSingleton<IEezFollowerRules, IEezL1Api, IBlockTree>((l1, tree) =>
                new RollupXFollowerRules(l1, tree, new Address(config.RegistryAddress!), config.RollupId, config.RegistryDeployBlock,
                    rules.Schedule!, rules.UsesNativeSystemTransactions))
            .AddSingleton<IDerivedHeaderRules, RollupXHeaderRules>()
            .AddSingleton<IBatchDerivation, RollupXBatchDerivation>()
            .AddKeyedSingleton<HttpClient>(L1BeaconClientKey, _ => new HttpClient { BaseAddress = BeaconBase(config.L1BeaconUrl!) })
            .AddSingleton<IL1BlobSource>(static ctx => new BeaconBlobSource(ctx.ResolveKeyed<HttpClient>(L1BeaconClientKey)))
            .AddSingleton<IL1BatchScanner, IEezL1Api, IL1BlobSource, ILogManager>((l1, blobs, logManager) =>
                new RollupXBatchScanner(l1, blobs, new Address(config.RegistryAddress!), config.RollupId, logManager));
        if (rules.UsesNativeContract)
            builder.AddSingleton<NativeParentHistory>()
                .AddSingleton<IBatchDerivation, NativeBatchDerivation>()
                .AddSingleton<IDerivedBlockExecutor, NativeDerivedBlockExecutor>();
    }

    /// <summary>The beacon URL as a base that relative API paths extend rather than replace.</summary>
    private static Uri BeaconBase(string url) => new(url.EndsWith('/') ? url : url + "/");

}
