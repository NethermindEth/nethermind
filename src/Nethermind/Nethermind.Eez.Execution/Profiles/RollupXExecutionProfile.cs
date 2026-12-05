// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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
    private static readonly EezExecutionPolicy Policy = new([EezConstants.RollupXEezl2Address, Address.SystemUser],
        EezChainRules.RollupXBaseFeeMaxChangeDenominator, CallsConsensusContracts: false,
        FinalizesProtocolBalances: true, CheckDisabledConsensusFields: false);

    public const string ProfileId = "rollupx";
    public override string Id => ProfileId;

    private RollupXExecutionProfile() { }

    internal EezChainRules CreateNative(RollupXSchedule schedule, Address feeCollector, uint historyOffset)
    {
        if (feeCollector == Address.Zero || feeCollector == Address.SystemUser || feeCollector == EezConstants.RollupXEezl2Address)
            throw new ArgumentException("Native fee collector uses a reserved address.", nameof(feeCollector));

        return new(this, Policy, EezConstants.RollupXEezl2Address, schedule, feeCollector,
            EezConstants.NativeSystemTxType, historyOffset);
    }

    protected internal override EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config) =>
        NativeGenesisSnapshot.Load(JsonSerializer.SerializeToUtf8Bytes(genesis)).Rules;

    protected internal override Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
        ISpecProvider specs, EezChainRules rules, ILogManager logs) =>
        (tx, header, uncles) => new EezBlockValidator(tx, new RollupXHeaderValidator(header, rules), uncles, specs, logs, rules);
}
