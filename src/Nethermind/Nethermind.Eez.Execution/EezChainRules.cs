// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Eez.Execution.Profiles;

namespace Nethermind.Eez.Execution;

/// <summary>
/// The execution rules of one EEZ L2 chain. A genesis whose configuration has a <c>rollupX</c> section follows
/// RollupX; any other follows rollup0. The two differ in the execution manager's address, the gas of system
/// transactions, a balance burn at every block start, the EIP-1559 denominator and whether the EIP-4788 call and
/// execution requests run.
/// </summary>
public sealed class EezChainRules
{
    /// <summary>The gas limit of every RollupX block, without the Ethereum 1/1024 drift.</summary>
    public const ulong RollupXBlockGasLimit = 30_000_000;

    /// <summary>RollupX's EIP-1559 base fee max change denominator.</summary>
    public const ulong RollupXBaseFeeMaxChangeDenominator = 50;

    /// <summary>The cap on a RollupX system transaction's gas, which otherwise takes what the block has left.</summary>
    public static readonly ulong RollupXSystemTxGasCap = Eip7825Constants.DefaultTxGasLimitCap;
    internal static readonly ulong SystemTransactionGasCap = Eip7825Constants.DefaultTxGasLimitCap;

    private readonly EezExecutionPolicy _policy;

    internal EezChainRules(EezExecutionProfile profile, EezExecutionPolicy policy, Address eezl2Address,
        RollupXSchedule? schedule = null, Address? feeCollector = null,
        TxType systemTransactionType = EezConstants.SystemTxType, NativeSystemTxFormat nativeFormat = NativeSystemTxFormat.RecordedV1, uint nativeHistoryOffset = 0)
    {
        Profile = profile;
        _policy = policy;
        Eezl2Address = eezl2Address;
        Schedule = schedule;
        FeeCollector = feeCollector;
        SystemTransactionType = systemTransactionType;
        SystemAddress = systemTransactionType == EezConstants.NativeSystemTxType ? Address.SystemUser : EezConstants.SystemAddress;
        NativeFormat = nativeFormat;
        NativeHistoryOffset = nativeHistoryOffset;
        IsRollupX = profile is RollupXExecutionProfile;
        RejectsConsensusLayerFields = policy.CheckDisabledConsensusFields && !policy.CallsConsensusContracts;
    }

    public static EezChainRules Rollup0 { get; } = Rollup0ExecutionProfile.Instance.Create();

    public static EezChainRules RollupX(RollupXSchedule schedule) => RollupXExecutionProfile.Instance.Create(schedule);

    internal static EezChainRules NativeRollupX(RollupXSchedule schedule, Address feeCollector,
        NativeSystemTxFormat format = NativeSystemTxFormat.RecordedV1, uint historyOffset = 0) =>
        RollupXExecutionProfile.Instance.CreateNative(schedule, feeCollector, format, historyOffset);

    /// <exception cref="InvalidDataException">The genesis has a <c>rollupX</c> section that breaks a RollupX rule.</exception>
    public static EezChainRules FromGenesis(JsonElement genesis)
    {
        if (genesis.ValueKind != JsonValueKind.Object
            || (genesis.TryGetProperty("config", out JsonElement config) && config.ValueKind != JsonValueKind.Object))
        {
            throw new InvalidDataException("An EEZ genesis and its config must be JSON objects.");
        }

        return EezExecutionProfile.Select(in config).ReadGenesis(in genesis, in config);
    }

    /// <exception cref="InvalidDataException">The file is not JSON, or its <c>rollupX</c> section breaks a RollupX rule.</exception>
    public static EezChainRules FromGenesisFile(string path)
    {
        using FileStream file = File.OpenRead(path);
        try
        {
            using JsonDocument document = JsonDocument.Parse(file);
            return FromGenesis(document.RootElement);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path} is not a JSON genesis: {e.Message}", e);
        }
    }

    /// <summary>The L2 execution manager, the only target of a system transaction.</summary>
    public Address Eezl2Address { get; }

    /// <summary>RollupX's block grid; <c>null</c> under rollup0, whose timing is not part of consensus.</summary>
    public RollupXSchedule? Schedule { get; }

    /// <summary>The fixed genesis recipient of ordinary transaction base fees; null preserves burn behavior.</summary>
    public Address? FeeCollector { get; }

    internal EezExecutionProfile Profile { get; }
    internal TxType SystemTransactionType { get; }
    internal NativeSystemTxFormat NativeFormat { get; }
    internal uint NativeHistoryOffset { get; }
    internal bool UsesNativeContract => UsesNativeSystemTransactions && NativeFormat is NativeSystemTxFormat.ContractV3 or NativeSystemTxFormat.ContractV4 or NativeSystemTxFormat.ContractV6 or NativeSystemTxFormat.ContractV7;
    internal bool UsesNativeSystemTransactions => SystemTransactionType == EezConstants.NativeSystemTxType;
    internal bool UsesRollup0NativeTransactions => NativeFormat == NativeSystemTxFormat.Rollup0;
    internal Address SystemAddress { get; }
    internal bool RejectsConsensusLayerFields { get; }

    public bool IsRollupX { get; }

    /// <summary>
    /// The accounts whose balance RollupX zeroes before the first transaction of every block, after the EIP-2935
    /// history update: ether left on the execution manager or sent to the system address does not carry over.
    /// </summary>
    public Address[] BurnedAtBlockStart => FinalizesProtocolBalances ? [] : ProtocolBalanceAccounts;
    internal Address[] ProtocolBalanceAccounts => _policy.ProtocolBalanceAccounts;
    internal bool FinalizesProtocolBalances => _policy.FinalizesProtocolBalances;

    /// <summary>The EIP-1559 denominator the chain uses instead of the fork's, if any.</summary>
    public ulong? BaseFeeMaxChangeDenominator => _policy.BaseFeeMaxChangeDenominator;

    /// <summary>Whether a block calls the EIP-4788 beacon roots contract; RollupX headers carry a zero root and skip the call.</summary>
    public bool CallsBeaconRootsContract => _policy.CallsConsensusContracts;

    /// <summary>Whether blocks read deposits and request contracts; RollupX blocks never carry requests.</summary>
    public bool ReadsExecutionRequests => _policy.CallsConsensusContracts;

    internal EezChainRules WithoutConsensusLayerCalls() =>
        new(Profile, _policy with { CallsConsensusContracts = false }, Eezl2Address, Schedule, FeeCollector,
            SystemTransactionType, NativeFormat, NativeHistoryOffset);

    internal EezChainRules WithRollup0NativeTransactions() =>
        Profile is Rollup0ExecutionProfile rollup0
            ? rollup0.EnableNativeTransactions(this)
            : throw new InvalidDataException("The Rollup0 native transaction profile requires a Rollup0 genesis.");

    /// <summary>
    /// The gas a RollupX system transaction executes with, given the gas the block has used before it: what is left,
    /// up to the cap. <c>null</c> under rollup0, whose system transactions keep their fixed budget.
    /// </summary>
    public ulong? SystemTransactionGas(BlockHeader header) =>
        _policy.UsesPositionGas ? Math.Min(header.GasLimit - Math.Min(header.GasUsed, header.GasLimit), RollupXSystemTxGasCap) : null;

    /// <summary>Whether <paramref name="gasLimit"/> is one a system transaction of this chain can carry.</summary>
    public bool IsSystemTransactionGas(ulong gasLimit) =>
        _policy.UsesPositionGas || UsesNativeSystemTransactions ? gasLimit <= RollupXSystemTxGasCap : gasLimit == EezConstants.SystemTxGasLimit;

    internal bool HasNativePositionGas(Transaction tx, BlockHeader header) =>
        header.GasUsed <= header.GasLimit && tx.GasLimit == Math.Min(header.GasLimit - header.GasUsed,
            tx.To == EezConstants.L1HistoryAddress ? EezConstants.L1HistoryTxGasCap : RollupXSystemTxGasCap);
}
