// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Eez.Execution.Profiles;

namespace Nethermind.Eez.Execution;

public sealed class EezChainRules
{
    /// <summary>The gas limit of every Rollup0 block, the one its builder sets.</summary>
    public const ulong Rollup0BlockGasLimit = 30_000_000;

    /// <summary>The gas limit of every RollupX block, without the Ethereum 1/1024 drift.</summary>
    public const ulong RollupXBlockGasLimit = 30_000_000;

    public const ulong RollupXBaseFeeMaxChangeDenominator = 50;

    /// <summary>The cap on a native system transaction's gas, which otherwise takes what the block has left.</summary>
    public static readonly ulong SystemTxGasCap = Eip7825Constants.DefaultTxGasLimitCap;

    private readonly EezExecutionPolicy _policy;

    internal EezChainRules(EezExecutionProfile profile, EezExecutionPolicy policy, Address eezl2Address,
        RollupXSchedule? schedule = null, Address? feeCollector = null, uint nativeHistoryOffset = 0, ForkAnchor? fork = null)
    {
        Profile = profile;
        Fork = fork;
        _policy = policy;
        Eezl2Address = eezl2Address;
        Schedule = schedule;
        FeeCollector = feeCollector;
        NativeHistoryOffset = nativeHistoryOffset;
        IsRollupX = profile is RollupXExecutionProfile;
        RejectsConsensusLayerFields = policy.CheckDisabledConsensusFields && !policy.CallsConsensusContracts;
    }

    public static EezChainRules Rollup0 { get; } = Rollup0ExecutionProfile.Instance.Create();

    internal static EezChainRules NativeRollupX(RollupXSchedule schedule, Address feeCollector, uint historyOffset = 0) =>
        RollupXExecutionProfile.Instance.CreateNative(schedule, feeCollector, historyOffset);

    /// <exception cref="InvalidDataException">The genesis is malformed or selects an unsupported profile.</exception>
    public static EezChainRules FromGenesis(JsonElement genesis)
    {
        JsonElement config = ReadConfig(genesis);
        EezExecutionProfile profile = EezExecutionProfile.ReadId(in config) switch
        {
            Rollup0ExecutionProfile.ProfileId => Rollup0ExecutionProfile.Instance,
            RollupXExecutionProfile.ProfileId => RollupXExecutionProfile.Instance,
            string id => throw new InvalidDataException($"Unsupported EEZ profile '{id}'."),
        };
        return profile.ReadGenesis(in genesis, in config);
    }

    public static EezChainRules FromGenesisFile(string path)
    {
        using JsonDocument document = ReadGenesisFile(path);
        return FromGenesis(document.RootElement);
    }

    /// <summary>Loads the genesis rules if the supplied profile matches the genesis ID.</summary>
    /// <param name="selectedId">The profile ID the genesis selects.</param>
    /// <exception cref="InvalidDataException">The genesis has no <c>config</c> section, as an AuRa chain spec, or is malformed.</exception>
    public static EezChainRules? LoadProfile(string path, EezExecutionProfile profile, out string selectedId)
    {
        using JsonDocument document = ReadGenesisFile(path);
        JsonElement genesis = document.RootElement;
        JsonElement config = ReadConfig(genesis);
        if (config.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("the chain spec has no config section to select an EEZ profile; a Gnosis chain spec needs Eez.ForkConfigPath");
        selectedId = EezExecutionProfile.ReadId(in config);
        return selectedId == profile.Id ? profile.ReadGenesis(in genesis, in config) : null;
    }

    private static JsonElement ReadConfig(JsonElement genesis)
    {
        if (genesis.ValueKind != JsonValueKind.Object
            || (genesis.TryGetProperty("config", out JsonElement config) && config.ValueKind != JsonValueKind.Object))
            throw new InvalidDataException("An EEZ genesis and its config must be JSON objects.");
        EezExecutionProfile.EnsureSupportedL2Forks(in config);
        return config;
    }

    private static JsonDocument ReadGenesisFile(string path)
    {
        using FileStream file = File.OpenRead(path);
        try { return JsonDocument.Parse(file); }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path} is not a JSON genesis: {e.Message}", e);
        }
    }

    /// <summary>The boundary data of a chain that continues another chain's database; <c>null</c> for a chain that starts at genesis.</summary>
    public ForkAnchor? Fork { get; }

    public Address Eezl2Address { get; }

    /// <summary>RollupX's block grid; <c>null</c> under rollup0, whose timing is not part of consensus.</summary>
    public RollupXSchedule? Schedule { get; }

    /// <summary>The fixed genesis recipient of ordinary transaction base fees; null preserves burn behavior.</summary>
    public Address? FeeCollector { get; }

    internal EezExecutionProfile Profile { get; }
    internal uint NativeHistoryOffset { get; }
    internal Address SystemAddress => Address.SystemUser;
    internal bool RejectsConsensusLayerFields { get; }

    public bool IsRollupX { get; }

    /// <summary>
    /// The accounts whose balance RollupX zeroes when a cross-chain group completes and at the end of every block:
    /// ether left on the execution manager or sent to the system address does not carry over.
    /// </summary>
    internal Address[] ProtocolBalanceAccounts => _policy.ProtocolBalanceAccounts;
    internal bool FinalizesProtocolBalances => ProtocolBalanceAccounts.Length != 0;

    /// <summary>The EIP-1559 denominator the chain uses instead of the fork's, if any.</summary>
    public ulong? BaseFeeMaxChangeDenominator => _policy.BaseFeeMaxChangeDenominator;

    /// <summary>Whether a block calls the EIP-4788 beacon roots contract; RollupX headers carry a zero root and skip the call.</summary>
    public bool CallsBeaconRootsContract => _policy.CallsConsensusContracts;

    internal EezChainRules WithoutConsensusLayerCalls() =>
        new(Profile, _policy with { CallsConsensusContracts = false }, Eezl2Address, Schedule, FeeCollector,
            NativeHistoryOffset, Fork);

    /// <summary>The same rules on a chain that continues another chain's database at <paramref name="fork"/>.</summary>
    internal EezChainRules WithFork(ForkAnchor fork) =>
        new(Profile, _policy, Eezl2Address, Schedule, FeeCollector, NativeHistoryOffset, fork);

    /// <summary>Whether <paramref name="gasLimit"/> is one a system transaction of this chain can carry.</summary>
    public bool IsSystemTransactionGas(ulong gasLimit) =>
        gasLimit <= SystemTxGasCap;

    internal bool HasNativePositionGas(Transaction tx, BlockHeader header) =>
        header.GasUsed <= header.GasLimit && tx.GasLimit == Math.Min(header.GasLimit - header.GasUsed,
            tx.To == EezConstants.L1HistoryAddress ? EezConstants.L1HistoryTxGasCap : SystemTxGasCap);
}
