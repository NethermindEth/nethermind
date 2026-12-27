// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Core;
using Nethermind.Api.Extensions;
using Nethermind.Api;
using Nethermind.Api.Steps;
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
    private string? _genesisProfileId;
    private EezRollupModule? _profileModule;
    private bool _profileLoaded;

    protected abstract EezExecutionProfile ExecutionProfile { get; }

    protected abstract EezRollupModule CreateProfileModule(IEezConfig config, EezChainRules rules);

    public string Name => "Eez " + ExecutionProfile.Id;
    public string Description => "EEZ rollup L2 execution rules";
    public string Author => "Nethermind";

    /// <remarks>
    /// The genesis selects the plugin, as the chain spec selects a consensus plugin. A plugin also stays enabled when the
    /// genesis cannot be read or selects no built-in profile, so <see cref="InitializeEezPlugin"/> stops a node that no
    /// installed plugin, or more than one, can run.
    /// </remarks>
    public bool Enabled => eezConfig.Enabled && !GenesisSelectsAnotherBuiltInProfile();

    public void InitTxTypesAndRlpDecoders(INethermindApi api)
    {
        if (SelectRules() is not null) ProfileModule.RegisterTransactionTypes(api);
    }

    /// <summary>Rejects a configuration the selected profile cannot run.</summary>
    internal void EnsureConfig(IKeyStoreConfig keyStoreConfig, ISyncConfig syncConfig)
    {
        EnsureEezGenesis(chainSpec, Rules);
        EnsureForkConfig(eezConfig, syncConfig, Rules);
        ProfileModule.ValidateRoles();
        EnsureFollowerConfig(eezConfig);
        EnsureP2PConfig(eezConfig);
        EnsureSequencerConfig(eezConfig, keyStoreConfig);
        EnsureComposerConfig(eezConfig, Rules, keyStoreConfig);
    }

    public IModule Module => new EezPluginModule(MatchesGenesis()
        ? new EezModule(eezConfig, Rules, ProfileModule, GetBlockGasLimit())
        : null);

    private ulong GetBlockGasLimit() => Rules.Fork is not null ? EezChainRules.Rollup0BlockGasLimit
        : chainSpec.Genesis?.GasLimit ?? throw new InvalidConfigurationException("EEZ requires a genesis block.", ExitCodes.ConflictingConfigurations);

    private EezChainRules Rules => SelectRules() ?? throw new InvalidOperationException("The selected genesis belongs to another EEZ profile.");
    private EezRollupModule ProfileModule => _profileModule ??= CreateProfileModule(eezConfig, Rules);

    /// <summary>Whether the genesis belongs to this profile; an unreadable genesis is reported by the startup step.</summary>
    private bool MatchesGenesis()
    {
        try
        {
            return SelectRules() is not null;
        }
        catch (InvalidConfigurationException)
        {
            return false;
        }
    }

    private bool GenesisSelectsAnotherBuiltInProfile()
    {
        try
        {
            return SelectRules() is null && EezExecutionProfile.IsBuiltIn(_genesisProfileId!);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private EezChainRules? SelectRules()
    {
        if (!_profileLoaded)
        {
            _rules = string.IsNullOrEmpty(eezConfig.ForkConfigPath)
                ? LoadGenesisRules(initConfig.ChainSpecPath.GetApplicationResourcePath(), ExecutionProfile, eezConfig, out _genesisProfileId)
                : LoadForkRules(eezConfig.ForkConfigPath.GetApplicationResourcePath(), ExecutionProfile, eezConfig, out _genesisProfileId);
            _profileLoaded = true;
        }

        return _rules;
    }

    internal static EezChainRules? LoadGenesisRules(string genesisPath, EezExecutionProfile profile, IEezConfig config, out string selectedId)
    {
        try
        {
            EezChainRules? rules = EezChainRules.LoadProfile(genesisPath, profile, out selectedId);
            return rules is not null && config.SkipConsensusLayerCalls ? rules.WithoutConsensusLayerCalls() : rules;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidConfigurationException($"Eez.Enabled needs a valid EEZ genesis at {genesisPath}: {exception.Message}",
                ExitCodes.ConflictingConfigurations);
        }
    }

    /// <summary>The fork file's rules if <paramref name="profile"/> matches its profile; the fork file is their only source.</summary>
    internal static EezChainRules? LoadForkRules(string forkPath, EezExecutionProfile profile, IEezConfig config, out string selectedId)
    {
        if (config.SkipConsensusLayerCalls)
            throw new InvalidConfigurationException(
                $"{nameof(IEezConfig)}.{nameof(IEezConfig.SkipConsensusLayerCalls)} cannot be set with {nameof(IEezConfig)}.{nameof(IEezConfig.ForkConfigPath)}: " +
                "the fork file sets it.", ExitCodes.ConflictingConfigurations);

        try
        {
            EezChainRules rules = ForkAnchorFile.LoadRules(forkPath);
            selectedId = rules.Profile.Id;
            return selectedId == profile.Id ? rules : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.ForkConfigPath)} needs a valid fork file at {forkPath}: {exception.Message}",
                ExitCodes.ConflictingConfigurations);
        }
    }

    /// <summary>Rejects EEZ startup unless exactly one enabled plugin matches the genesis.</summary>
    /// <returns>The plugin of the genesis profile.</returns>
    /// <exception cref="InvalidConfigurationException">No plugin or more than one matches, or the genesis cannot be read.</exception>
    internal static EezPlugin EnsureSingleProfile(IEnumerable<INethermindPlugin> enabledPlugins)
    {
        EezPlugin[] profiles = [.. enabledPlugins.OfType<EezPlugin>().Where(static plugin => plugin.SelectRules() is not null)];
        return profiles.Length == 1
            ? profiles[0]
            : throw new InvalidConfigurationException("Eez.Enabled requires exactly one installed plugin matching the genesis EEZ profile.",
                ExitCodes.ConflictingConfigurations);
    }

    internal static void EnsureFollowerConfig(IEezConfig config)
    {
        if (!config.FollowerEnabled) return;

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

    internal static void EnsureP2PConfig(IEezConfig config)
    {
        if (!config.P2PEnabled)
        {
            if (!string.IsNullOrEmpty(config.SequencerHeadKeyFile) && (!config.SequencerEnabled || string.IsNullOrEmpty(config.ComposeListen)))
                throw new InvalidConfigurationException(
                    $"{nameof(IEezConfig)}.{nameof(IEezConfig.SequencerHeadKeyFile)} requires Eez.P2PEnabled or {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeListen)}.",
                    ExitCodes.ConflictingConfigurations);
            return;
        }
        string? violation = config switch
        {
            { FollowerEnabled: false } => "requires an L1 follower",
            { SequencerEnabled: true, SequencerHeadKeyFile: null or "" } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerHeadKeyFile)} on a sequencer",
            { SequencerEnabled: false, SequencerHeadKeyFile: { Length: > 0 } } => "signs heads only on a sequencer",
            { SequencerRpcUrl: { Length: > 0 } } => "excludes sequencer RPC",
            { P2PPort: < 1 or > ushort.MaxValue } => "requires a fixed nonzero TCP port",
            _ when !IPAddress.TryParse(config.P2PLocalIp, out _) => "requires a listener IP address",
            _ when !Address.TryParse(config.SequencerAddress, out Address? signer) || signer == Address.Zero => "requires an authorized sequencer signing address",
            _ => null
        };
        if (violation is not null)
            throw new InvalidConfigurationException($"Eez.P2PEnabled {violation}.", ExitCodes.ConflictingConfigurations);
        foreach (string peer in config.StaticPeerAddresses())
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
            if (config is { ComposeListen.Length: > 0 } or { ComposeTlsCertFile.Length: > 0 }
                or { ComposeTlsKeyFile.Length: > 0 } or { ComposeTlsClientCaFile.Length: > 0 })
                throw new InvalidConfigurationException($"The compose.v1 listener and server TLS options require {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerEnabled)}.",
                    ExitCodes.ConflictingConfigurations);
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
                ?? (timing.FindViolation() is { } rule ? $"needs a timing where {rule}" : ProversViolation(config.Provers) ?? DaViolation(config, timing))
                ?? ComposeListenViolation(config),
        };
        if (violation is not null)
        {
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.SequencerEnabled)} {violation}.", ExitCodes.ConflictingConfigurations);
        }
    }

    private static string? ComposeListenViolation(IEezConfig config)
    {
        bool tls = TlsViolation(config.ComposeTlsCertFile, config.ComposeTlsKeyFile, config.ComposeTlsClientCaFile, out string? tlsViolation);
        if (string.IsNullOrEmpty(config.ComposeListen))
        {
            return tls || tlsViolation is not null ? $"serves compose.v1 over mutual TLS only with {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeListen)}" : null;
        }

        ulong l2BlockTimeMs = config.L2BlockTimeSeconds * 1000;
        return config switch
        {
            _ when !IPEndPoint.TryParse(config.ComposeListen, out IPEndPoint? listen) || listen.Port == 0 =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeListen)} as an IP address and a nonzero port",
            { SequencerHeadKeyFile: null or "" } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerHeadKeyFile)} to sign the heads its composers follow",
            _ when !Address.TryParse(config.SequencerAddress, out Address? signer) || signer == Address.Zero =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerAddress)}, the address its composers check its heads against",
            { ComposeTicketTimeoutMs: < 100 } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeTicketTimeoutMs)} of at least 100 ms",
            _ when config.ComposeTicketTimeoutMs >= l2BlockTimeMs => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeTicketTimeoutMs)} below the L2 block time",
            _ => tlsViolation,
        };
    }

    /// <returns>Whether mutual TLS is set: all three files, which <paramref name="violation"/> says are not set together otherwise.</returns>
    private static bool TlsViolation(string? certificate, string? key, string? ca, out string? violation)
    {
        int set = (string.IsNullOrEmpty(certificate) ? 0 : 1) + (string.IsNullOrEmpty(key) ? 0 : 1) + (string.IsNullOrEmpty(ca) ? 0 : 1);
        violation = set is 1 or 2 ? "needs the certificate, key and CA files of mutual TLS together" : null;
        return set == 3;
    }

    internal static void EnsureComposerConfig(IEezConfig config, EezChainRules rules, IKeyStoreConfig keyStoreConfig)
    {
        if (!config.ComposerEnabled) return;
        string? violation = config switch
        {
            _ when !rules.IsRollupX => Rollup0ComposerViolation(config),
            { ComposeSequencerUrl: { Length: > 0 } } =>
                $"does not support {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeSequencerUrl)} on RollupX",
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

    private static string? Rollup0ComposerViolation(IEezConfig config)
    {
        bool tls = TlsViolation(config.ComposeClientTlsCertFile, config.ComposeClientTlsKeyFile, config.ComposeSequencerTlsCaFile, out string? tlsViolation);
        Uri.TryCreate(config.ComposeSequencerUrl, UriKind.Absolute, out Uri? url);
        return config switch
        {
            { FollowerEnabled: false } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.FollowerEnabled)}, which confirms what L1 settled",
            { SequencerEnabled: true } => $"excludes {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerEnabled)}",
            _ when url is null || url.Scheme is not ("http" or "https") =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeSequencerUrl)}, the http or https URL of the sequencer's compose.v1 listener",
            _ when url.HostNameType == UriHostNameType.IPv6 => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeSequencerUrl)} to name an IPv4 address or a host",
            _ when tlsViolation is not null => tlsViolation,
            _ when url.Scheme == "https" != tls => $"requires the TLS files of {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeSequencerTlsCaFile)}, " +
                $"{nameof(IEezConfig)}.{nameof(IEezConfig.ComposeClientTlsCertFile)} and {nameof(IEezConfig)}.{nameof(IEezConfig.ComposeClientTlsKeyFile)} " +
                "exactly when the sequencer's URL is https",
            _ when !Address.TryParse(config.SequencerAddress, out Address? signer) || signer == Address.Zero =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerAddress)}, the signer of the heads it follows",
            { P2PEnabled: true } or { SequencerRpcUrl: { Length: > 0 } } => "follows the sequencer over compose.v1 only, without Eez.P2PEnabled or Eez.SequencerRpcUrl",
            { PosterAddress: { Length: > 0 } } or { SequencerHeadKeyFile: { Length: > 0 } } or { ComposeListen: { Length: > 0 } } =>
                "neither posts batches nor signs heads: the sequencer's poster and head key and its listener stay on the sequencer",
            _ => RollupTiming.From(config).FindViolation() is { } rule ? $"needs the sequencer's timing, where {rule}" : null,
        };
    }

    private static string? PostingViolation(IEezConfig config, IKeyStoreConfig keyStoreConfig) => config switch
    {
        { Provers.Length: 0 or > AttestationQuorum.MaxAttesters } => $"requires 1 to {AttestationQuorum.MaxAttesters} {nameof(IEezConfig)}.{nameof(IEezConfig.Provers)}",
        { L1TargetRpcUrl: { Length: > 0 } target } when !Uri.TryCreate(target, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https") =>
            $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.L1TargetRpcUrl)} to be an http or https URL",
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

    internal static void EnsureForkConfig(IEezConfig config, ISyncConfig syncConfig, EezChainRules rules)
    {
        if (rules.Fork is null) return;

        string? violation = config switch
        {
            { FollowerEnabled: false } => $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.FollowerEnabled)}: the fork chain is derived from L1",
            _ when rules.IsRollupX => "does not support a RollupX profile",
            { ComposerEnabled: true } or { ComposeListen.Length: > 0 } => "requires the in-process sequencer and composer for a fork chain",
            _ when syncConfig.SnapSync => $"cannot run with {nameof(ISyncConfig)}.{nameof(ISyncConfig.SnapSync)}: the snap sync boot does not wait for the fork block check",
            _ when config.L2BlockTimeSeconds != ForkAnchor.BlockIntervalSeconds =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.L2BlockTimeSeconds)} to be {ForkAnchor.BlockIntervalSeconds}, the block interval of the era grid",
            _ when config.L1BlockTimeMs != ForkAnchor.SyncIntervalMilliseconds =>
                $"requires {nameof(IEezConfig)}.{nameof(IEezConfig.L1BlockTimeMs)} to be {ForkAnchor.SyncIntervalMilliseconds}, one L1 slot of {ForkAnchor.SyncIntervalBlocks} era blocks",
            _ => null,
        };
        if (violation is not null)
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.ForkConfigPath)} {violation}.", ExitCodes.ConflictingConfigurations);
    }

    internal static void EnsureEezGenesis(ChainSpec chainSpec, EezChainRules rules)
    {
        if (rules.Fork is not null) return;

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

    private sealed class EezPluginModule(EezModule? eezModule) : Autofac.Module
    {
        protected override void Load(ContainerBuilder builder)
        {
            if (builder.Properties.TryAdd(nameof(InitializeEezPlugin), null)) builder.AddStep(typeof(InitializeEezPlugin));
            if (eezModule is not null) builder.RegisterModule(eezModule);
        }
    }
}
