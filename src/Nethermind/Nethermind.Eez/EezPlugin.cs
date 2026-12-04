// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac.Core;
using Nethermind.Api.Extensions;
using Nethermind.Api;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core.Exceptions;
using Nethermind.Core;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.JsonRpc;
using Nethermind.KeyStore.Config;
using Nethermind.Logging;
using Nethermind.Specs.ChainSpecStyle;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using System;

namespace Nethermind.Eez;

public abstract class EezPlugin(ChainSpec chainSpec, IEezConfig eezConfig, IInitConfig initConfig)
{
    private EezChainRules? _rules;
    private EezRollupModule? _profileModule;
    private bool _profileLoaded;

    protected abstract EezExecutionProfile ExecutionProfile { get; }

    protected abstract EezRollupModule CreateProfileModule(IEezConfig config, EezChainRules rules);

    public string Name => "Eez " + ExecutionProfile.Id;
    public string Description => "EEZ rollup L2 execution rules";
    public string Author => "Nethermind";
    public bool Enabled => eezConfig.Enabled && SelectRules() is not null;

    public void InitTxTypesAndRlpDecoders(INethermindApi api)
    {
        EnsureEezGenesis(chainSpec, Rules);
        ProfileModule.ValidateRoles();
        EnsureFollowerConfig(eezConfig);
        EnsurePeerSyncConfig(eezConfig, Rules);
        if (eezConfig.SnapBootstrapEnabled)
            EnsureSnapBootstrapConfig(eezConfig, Rules, api.Config<ISyncConfig>(), initConfig, api.Config<IJsonRpcConfig>());
        EnsureSequencerConfig(eezConfig, api.Config<IKeyStoreConfig>());
        EnsureComposerConfig(eezConfig, Rules, api.Config<IKeyStoreConfig>());
        ProfileModule.RegisterTransactionTypes(api);
    }

    public IModule Module => new EezModule(eezConfig, Rules, ProfileModule);

    private EezChainRules Rules => SelectRules() ?? throw new InvalidOperationException("The selected genesis belongs to another EEZ profile.");
    private EezRollupModule ProfileModule => _profileModule ??= CreateProfileModule(eezConfig, Rules);

    private EezChainRules? SelectRules()
    {
        if (!_profileLoaded)
        {
            string genesisPath = initConfig.ChainSpecPath.GetApplicationResourcePath();
            try
            {
                _rules = EezChainRules.LoadProfile(genesisPath, ExecutionProfile);
                if (_rules is not null)
                    _rules = ConfigureRules(_rules, eezConfig.SkipConsensusLayerCalls, eezConfig.Rollup0NativeSystemTransactions);
                _profileLoaded = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new InvalidConfigurationException($"Eez.Enabled needs a valid EEZ genesis at {genesisPath}: {exception.Message}",
                    ExitCodes.ConflictingConfigurations);
            }
        }

        return _rules;
    }

    /// <summary>Rejects EEZ startup unless exactly one installed plugin matches the genesis.</summary>
    public static void ValidateProfileSet(IEezConfig config, IEnumerable<INethermindPlugin> enabledPlugins)
    {
        if (config.Enabled && enabledPlugins.Count(static plugin => plugin is EezPlugin) != 1)
            throw new InvalidConfigurationException("Eez.Enabled requires exactly one installed plugin matching the genesis EEZ profile.",
                ExitCodes.ConflictingConfigurations);
    }

    private static EezChainRules ConfigureRules(EezChainRules rules, bool skipConsensusLayerCalls, bool rollup0NativeSystemTransactions)
    {
        if (rollup0NativeSystemTransactions) rules = rules.WithRollup0NativeTransactions();
        return skipConsensusLayerCalls ? rules.WithoutConsensusLayerCalls() : rules;
    }

    internal static void EnsureSnapBootstrapConfig(IEezConfig config, EezChainRules rules, ISyncConfig sync, IInitConfig init, IJsonRpcConfig rpc)
    {
        string? violation = !rules.UsesNativeContract || !config.FollowerEnabled || config.SequencerEnabled
            ? "requires a native EEZ follower"
            : string.IsNullOrEmpty(config.SequencerRpcUrl) ? "requires a pivot block source in Eez.SequencerRpcUrl"
            : sync.PivotNumber == 0 || sync.PivotHash is not { Length: 66 } pivot || !pivot.StartsWith("0x", StringComparison.Ordinal) || pivot.AsSpan(2).ContainsAnyExcept("0123456789abcdefABCDEF") ? "requires Sync.PivotNumber and Sync.PivotHash"
            : sync.SynchronizationEnabled && (!sync.NetworkingEnabled || !sync.FastSync || !sync.SnapSync || !sync.StaticSnapPivot
                || !sync.DownloadHeadersInFastSync
                || sync.ExitOnSynced || init.ProcessingEnabled || rpc.Enabled || !init.PeerManagerEnabled)
                ? "download requires networking, peer management, fast/static SNAP sync, all headers, and disabled processing, RPC and automatic sync exit"
            : !sync.SynchronizationEnabled && !init.ProcessingEnabled ? "checkpoint installation requires Init.ProcessingEnabled=true"
            : null;
        if (violation is not null)
            throw new InvalidConfigurationException($"Eez.SnapBootstrapEnabled {violation}.", ExitCodes.ConflictingConfigurations);
    }

    internal static void EnsureFollowerConfig(IEezConfig config)
    {
        if (!config.FollowerEnabled)
        {
            return;
        }

        string? missing = config switch
        {
            { L1RpcUrl: null or "" } => nameof(IEezConfig.L1RpcUrl),
            _ when !Address.TryParse(config.RegistryAddress, out _) => nameof(IEezConfig.RegistryAddress),
            { RegistryDeployBlock: 0 } => nameof(IEezConfig.RegistryDeployBlock),
            { RollupId: 0 } => nameof(IEezConfig.RollupId),
            { L1ChainId: 0 } => nameof(IEezConfig.L1ChainId),
            { L2BlockTimeSeconds: 0 } => nameof(IEezConfig.L2BlockTimeSeconds),
            { L1LogScanBlocks: 0 } => nameof(IEezConfig.L1LogScanBlocks),
            { L1PollingIntervalMs: <= 0 } => nameof(IEezConfig.L1PollingIntervalMs),
            _ => null,
        };
        if (missing is not null)
        {
            throw new InvalidConfigurationException(
                $"{nameof(IEezConfig)}.{nameof(IEezConfig.FollowerEnabled)} requires a valid {nameof(IEezConfig)}.{missing}.", ExitCodes.ConflictingConfigurations);
        }
    }

    internal static void EnsurePeerSyncConfig(IEezConfig config, EezChainRules rules)
    {
        if (!config.PeerSyncEnabled)
        {
            if (!string.IsNullOrEmpty(config.SequencerHeadKeyFile))
                throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.SequencerHeadKeyFile)} requires Eez.PeerSyncEnabled.",
                    ExitCodes.ConflictingConfigurations);
            return;
        }
        string? violation = config switch
        {
            { FollowerEnabled: false } => "requires an L1 follower",
            _ when !rules.UsesRollup0NativeTransactions => "requires the Rollup0 0x45 peer profile",
            { SequencerEnabled: true, SequencerHeadKeyFile: null or "" } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerHeadKeyFile)} on a sequencer",
            { SequencerEnabled: false, SequencerHeadKeyFile: { Length: > 0 } } => "signs heads only on a sequencer",
            { SnapBootstrapEnabled: true } => "cannot run during static SNAP bootstrap",
            { SequencerRpcUrl: { Length: > 0 } } => "excludes sequencer RPC",
            { SequencerP2PPort: < 1 or > ushort.MaxValue } => "requires a fixed nonzero TCP port",
            _ when !IPAddress.TryParse(config.SequencerP2PHost, out _) => "requires a listener IP address",
            _ when !Address.TryParse(config.SequencerP2PSigner, out Address? signer) || signer == Address.Zero => "requires an authorized sequencer signing address",
            { SequencerP2PStaticPeers: null } => "requires a non-null static peer list",
            _ => null
        };
        if (violation is not null)
            throw new InvalidConfigurationException($"Eez.PeerSyncEnabled {violation}.", ExitCodes.ConflictingConfigurations);
        foreach (string peer in config.SequencerP2PStaticPeers!)
        {
            try
            {
                if (Multiaddress.Decode(peer).GetPeerId() is null)
                    throw new ArgumentException("Static overlay addresses require a peer ID.");
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidOperationException)
            {
                throw new InvalidConfigurationException($"Invalid EEZ static overlay peer: {exception.Message}", ExitCodes.ConflictingConfigurations);
            }
        }
    }

    internal static void EnsureSequencerConfig(IEezConfig config, IKeyStoreConfig keyStoreConfig)
    {
        if (!config.SequencerEnabled)
        {
            return;
        }

        RollupTiming timing = RollupTiming.From(config);
        string? violation = config switch
        {
            { FollowerEnabled: false } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.FollowerEnabled)}, which confirms what L1 settled",
            { SequencerRpcUrl: { Length: > 0 } } => $"excludes {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerRpcUrl)}: the node is the sequencer",
            { SequencerFeeRecipient: { Length: > 0 } recipient } when !Address.TryParse(recipient, out _) =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerFeeRecipient)} to be an address",
            _ => PostingViolation(config, keyStoreConfig)
                ?? (timing.FindViolation() is { } rule ? $"needs a timing where {rule}" : ProversViolation(config.Provers) ?? DaViolation(config, timing)),
        };
        if (violation is not null)
        {
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.SequencerEnabled)} {violation}.", ExitCodes.ConflictingConfigurations);
        }
    }

    internal static void EnsureComposerConfig(IEezConfig config, EezChainRules rules, IKeyStoreConfig keyStoreConfig)
    {
        if (!config.ComposerEnabled) return;
        string? violation = config switch
        {
            _ when !rules.IsRollupX || !rules.UsesNativeContract => "requires a native RollupX chain",
            { FollowerEnabled: false } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.FollowerEnabled)}, which confirms what L1 settled",
            { SequencerEnabled: true } => $"excludes {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerEnabled)}",
            _ when !Uri.TryCreate(config.SequencerRpcUrl, UriKind.Absolute, out _) =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerRpcUrl)}, the source of the blocks it settles",
            _ when !Uri.TryCreate(config.WitnessRpcUrl, UriKind.Absolute, out _) => $"requires a valid {nameof(IEezConfig)}.{nameof(IEezConfig.WitnessRpcUrl)}",
            { ComposerSettleBlocks: 0 } => $"requires a positive {nameof(IEezConfig)}.{nameof(IEezConfig.ComposerSettleBlocks)}",
            _ when config.MaxBlocksPerBatch < rules.Schedule!.SyncIntervalBlocks =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.MaxBlocksPerBatch)} of at least one Sync interval, the shortest batch it settles",
            { ProofTimeMs: 0 } => $"requires a positive {nameof(IEezConfig)}.{nameof(IEezConfig.ProofTimeMs)}",
            _ when (ulong)config.ProofTimeMs + config.SubmissionSlackMs >= rules.Schedule!.L1SlotSeconds * 1000 =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.ProofTimeMs)} plus {nameof(IEezConfig)}.{nameof(IEezConfig.SubmissionSlackMs)} below the L1 slot",
            { L1BuilderRpcUrl: null or "" } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.L1BuilderRpcUrl)}, which pins a batch to the slot it was proven for",
            _ => PostingViolation(config, keyStoreConfig) ?? ProversViolation(config.Provers),
        };
        if (violation is not null)
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.ComposerEnabled)} {violation}.", ExitCodes.ConflictingConfigurations);
    }

    private static string? PostingViolation(IEezConfig config, IKeyStoreConfig keyStoreConfig) => config switch
    {
        { Provers.Length: 0 or > AttestationQuorum.MaxAttesters } => $"requires 1 to {AttestationQuorum.MaxAttesters} {nameof(IEezConfig)}.{nameof(IEezConfig.Provers)}",
        _ when !Address.TryParse(config.PosterAddress, out _) => $"requires a valid {nameof(IEezConfig)}.{nameof(IEezConfig.PosterAddress)}",
        { PosterPasswordFile: null or "" } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.PosterPasswordFile)}",
        _ when keyStoreConfig.FindUnlockAccountIndex(new Address(config.PosterAddress!)) >= 0 =>
            $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.PosterAddress)} to stay out of {nameof(IKeyStoreConfig)}.{nameof(IKeyStoreConfig.UnlockAccounts)}, " +
            "where the node's JSON-RPC signing methods would reach it",
        _ => null,
    };

    private static string? DaViolation(IEezConfig config, RollupTiming timing)
    {
        Address beneficiary = string.IsNullOrEmpty(config.SequencerFeeRecipient) ? Address.Zero : new Address(config.SequencerFeeRecipient);
        return PostBatchGas.DaBytesPerBlock(config.MaxPostBatchGas, config.RollupId, beneficiary, config.Provers.Length, timing.K) == 0
            ? $"needs a {nameof(IEezConfig)}.{nameof(IEezConfig.MaxPostBatchGas)} that leaves room for the transactions of a slot's blocks"
            : null;
    }

    private static string? ProversViolation(string[] provers)
    {
        HashSet<Address> proofSystems = [];
        foreach (string entry in provers)
        {
            if (ProverEndpoint.Parse(entry) is not { } endpoint)
            {
                return $"requires every {nameof(IEezConfig)}.{nameof(IEezConfig.Provers)} entry as url=attester=proofSystem, not '{entry}'";
            }

            if (!proofSystems.Add(endpoint.ProofSystem))
            {
                return $"names proof system {endpoint.ProofSystem} in more than one {nameof(IEezConfig)}.{nameof(IEezConfig.Provers)} entry";
            }
        }

        return null;
    }

    internal static void EnsureEezGenesis(ChainSpec chainSpec, EezChainRules rules)
    {
        ChainSpecAllocation? eezl2 = chainSpec.Allocations is { } allocations
            && allocations.TryGetValue(rules.Eezl2Address, out ChainSpecAllocation? allocation)
                ? allocation
                : null;
        if (eezl2?.Code is not { Length: > 0 })
        {
            throw new InvalidConfigurationException(
                $"{nameof(IEezConfig)}.{nameof(IEezConfig.Enabled)} requires an EEZ genesis with the EEZL2 predeploy at {rules.Eezl2Address}.",
                ExitCodes.ConflictingConfigurations);
        }
    }
}
