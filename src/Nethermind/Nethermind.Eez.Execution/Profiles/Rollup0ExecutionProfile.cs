// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Eez.Execution.Profiles;

internal sealed class Rollup0ExecutionProfile : EezExecutionProfile
{
    internal static readonly Rollup0ExecutionProfile Instance = new();
    private static readonly EezExecutionPolicy Policy = new([], null, CallsConsensusContracts: true,
        UsesPositionGas: false, FinalizesProtocolBalances: false, CheckDisabledConsensusFields: true);

    public const string ProfileId = "rollup0";
    public override string Id => ProfileId;

    private Rollup0ExecutionProfile() { }

    internal EezChainRules Create(Address? feeCollector = null) =>
        new(this, Policy, EezConstants.Eezl2Address, feeCollector: feeCollector);

    protected internal override EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config)
    {
        if (config.ValueKind == JsonValueKind.Undefined || !config.TryGetProperty("feeCollector", out JsonElement collector))
            return EezChainRules.Rollup0;

        if (collector.ValueKind != JsonValueKind.String || !Address.TryParse(collector.GetString(), out Address? address))
            throw new InvalidDataException("feeCollector must be a 20-byte address on a rollup0 chain");

        return Create(address);
    }

    internal EezChainRules EnableNativeTransactions(EezChainRules rules) =>
        new(this, Policy with { CallsConsensusContracts = rules.CallsBeaconRootsContract }, EezConstants.Eezl2Address,
            feeCollector: rules.FeeCollector, systemTransactionType: EezConstants.NativeSystemTxType,
            nativeFormat: NativeSystemTxFormat.Rollup0);

    protected internal override Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
        ISpecProvider specs, EezChainRules rules, ILogManager logs) =>
        rules.UsesRollup0NativeTransactions
            ? (tx, header, uncles) => new Rollup0NativeBlockValidator(tx, header, uncles, specs, logs, rules)
            : (tx, header, uncles) => new EezBlockValidator(tx, header, uncles, specs, logs, rules);
}
