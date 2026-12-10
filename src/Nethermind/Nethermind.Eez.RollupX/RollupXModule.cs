// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net.Http;
using Autofac;
using Nethermind.Api;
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
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;

namespace Nethermind.Eez;

internal sealed partial class RollupXModule(IEezConfig config, EezChainRules rules) : EezRollupModule
{
    private const string L1BeaconClientKey = "Eez.L1Beacon";

    public override void ValidateRoles()
    {
        RollupXSchedule schedule = rules.Schedule!;
        string? refused = config switch
        {
            { MaxFollowerBatchBlocks: <= 0 } =>
                $"{nameof(IEezConfig.MaxFollowerBatchBlocks)} must be positive for a native RollupX follower",
            { FollowerEnabled: false } =>
                $"{nameof(IEezConfig.FollowerEnabled)} is required for native RollupX execution",
            { FollowerEnabled: true, L1ChainConfigPath: null or "" } =>
                $"{nameof(IEezConfig.L1ChainConfigPath)} is required for a native RollupX follower",
            { SequencerEnabled: true, ComposerEnabled: true } =>
                $"{nameof(IEezConfig.SequencerEnabled)} excludes {nameof(IEezConfig.ComposerEnabled)}",
            { CrossChainEnabled: true, SequencerEnabled: false } =>
                $"{nameof(IEezConfig.CrossChainEnabled)} requires {nameof(IEezConfig.SequencerEnabled)}",
            { P2PEnabled: true } => $"{nameof(IEezConfig.P2PEnabled)} is not supported on a RollupX chain",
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

    /// <summary>RollupX sequences on the genesis grid with its own settlement start, and posts blob bundles through a builder.</summary>
    /// <remarks>rX:crates/eez-driver/src/timing.rs:204, rX:crates/eez-l1/src/config.rs:303 and rX:crates/eez-composer/src/settlement_policy/config.rs:39.</remarks>
    public override string? FindSequencerViolation() => config switch
    {
        _ when RollupXTiming.From(config, rules.Schedule!).FindViolation() is { } timing => $"needs a timing where {timing}",
        _ when RollupXPolicyConfig.FindViolation(config, RollupXTiming.From(config, rules.Schedule!).K) is { } policy => policy,
        { L1BuilderRpcUrl: null or "" } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.L1BuilderRpcUrl)}, which pins a bundle to the slot it was proven for",
        _ => null,
    };

    public override void RegisterTransactionTypes(INethermindApi api)
    {
        ulong chainId = api.SpecProvider!.ChainId;
        api.RegisterTxType<EezNativeSystemTransactionForRpc>(EezTxType.CreateDecoder(rules), EezTxType.CreateValidator(chainId, rules));
        api.RegisterTxType<EezNativeHistoryTransactionForRpc>(new EezNativeHistoryTxDecoder(), EezTxType.CreateValidator(chainId, rules));
    }

    protected override void Load(ContainerBuilder builder)
    {
        builder.AddDecorator<IHeaderValidator, RollupXHeaderValidator>();
        if (!config.FollowerEnabled) return;
        LoadNativeFollower(builder);
        LoadRollupXDerivation(builder);
        if (config.ComposerEnabled) LoadRollupXComposer(builder);
        if (config.SequencerEnabled) LoadRollupXSequencer(builder);
    }

    /// <summary>RollupX derives from the blobs a beacon node serves, under its genesis-pinned grid and seeds.</summary>
    private void LoadRollupXDerivation(ContainerBuilder builder) =>
        builder
            .AddSingleton<IEezFollowerRules, IEezL1Api>(l1 => new RollupXFollowerRules(l1, rules.Schedule!))
            .AddSingleton<IDerivedHeaderRules, RollupXHeaderRules>()
            .AddSingleton<NativeParentHistory>()
            .AddSingleton<IBatchDerivation, NativeBatchDerivation>()
            .AddSingleton<NativeDerivedBlockExecutor>()
            .Bind<IDerivedBlockExecutor, NativeDerivedBlockExecutor>()
            .AddKeyedSingleton<HttpClient>(L1BeaconClientKey, _ => new HttpClient { BaseAddress = BeaconBase(config.L1BeaconUrl!) })
            .AddSingleton<IL1BlobSource>(static ctx => new BeaconBlobSource(ctx.ResolveKeyed<HttpClient>(L1BeaconClientKey)))
            .AddSingleton<IL1BatchScanner, IEezL1Api, IL1BlobSource, ILogManager>((l1, blobs, logManager) =>
                new RollupXBatchScanner(l1, blobs, new Address(config.RegistryAddress!), config.RollupId, logManager));

    /// <summary>The beacon URL as a base that relative API paths extend rather than replace.</summary>
    private static Uri BeaconBase(string url) => new(url.EndsWith('/') ? url : url + "/");

}
