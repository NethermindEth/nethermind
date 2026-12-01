// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Eez.Execution.Profiles;

internal abstract class EezExecutionProfile
{
    internal static EezExecutionProfile Select(in JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(RollupXGenesis.SectionName, out _)
            ? RollupXExecutionProfile.Instance
            : Rollup0ExecutionProfile.Instance;

    internal abstract EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config);

    internal abstract Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
        ISpecProvider specs, EezChainRules rules, ILogManager logs);
}

internal readonly record struct EezExecutionPolicy(Address[] ProtocolBalanceAccounts, ulong? BaseFeeMaxChangeDenominator,
    bool CallsConsensusContracts, bool UsesPositionGas, bool FinalizesProtocolBalances, bool CheckDisabledConsensusFields);
