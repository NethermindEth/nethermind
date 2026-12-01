// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Eez.Execution.Profiles;

internal sealed class RollupXExecutionProfile : EezExecutionProfile
{
    internal static readonly RollupXExecutionProfile Instance = new();
    private static readonly Address[] NativeBalanceAccounts = [EezConstants.RollupXEezl2Address, Address.SystemUser];
    private static readonly EezExecutionPolicy Policy = new([EezConstants.RollupXEezl2Address, EezConstants.SystemAddress],
        EezChainRules.RollupXBaseFeeMaxChangeDenominator, CallsConsensusContracts: false,
        UsesPositionGas: true, FinalizesProtocolBalances: false, CheckDisabledConsensusFields: false);

    public const string ProfileId = "rollupx";
    public override string Id => ProfileId;

    private RollupXExecutionProfile() { }

    internal EezChainRules Create(RollupXSchedule schedule) =>
        new(this, Policy, EezConstants.RollupXEezl2Address, schedule);

    internal EezChainRules CreateNative(RollupXSchedule schedule, Address feeCollector, NativeSystemTxFormat format, uint historyOffset)
    {
        if (format is not (NativeSystemTxFormat.RecordedV1 or NativeSystemTxFormat.ContractV3 or NativeSystemTxFormat.ContractV4 or NativeSystemTxFormat.ContractV6 or NativeSystemTxFormat.ContractV7))
            throw new ArgumentOutOfRangeException(nameof(format));
        if (feeCollector == Address.Zero || feeCollector == Address.SystemUser || feeCollector == EezConstants.RollupXEezl2Address)
            throw new ArgumentException("Native fee collector uses a reserved address.", nameof(feeCollector));

        EezExecutionPolicy policy = Policy with { ProtocolBalanceAccounts = NativeBalanceAccounts, FinalizesProtocolBalances = format.UsesProxyHistory() };
        return new(this, policy, EezConstants.RollupXEezl2Address, schedule, feeCollector,
            EezConstants.NativeSystemTxType, format, historyOffset);
    }

    protected internal override EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config)
    {
        JsonElement section = config.GetProperty(RollupXGenesis.SectionName);
        if (section.ValueKind == JsonValueKind.Object &&
            (section.TryGetProperty("historyUpdateOffset", out _) || section.TryGetProperty("feeCollector", out _)))
            return NativeGenesisSnapshot.Load(JsonSerializer.SerializeToUtf8Bytes(genesis), NativeSystemTxFormat.ContractV7).Rules;

        RollupXSchedule schedule = RollupXGenesis.Read(genesis)!;
        if (config.TryGetProperty("feeCollector", out _))
            throw new InvalidDataException("feeCollector must be a 20-byte address on a rollup0 chain");

        return Create(schedule);
    }

    protected internal override Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
        ISpecProvider specs, EezChainRules rules, ILogManager logs) =>
        (tx, header, uncles) => new EezBlockValidator(tx, new RollupXHeaderValidator(header, rules), uncles, specs, logs, rules);
}
