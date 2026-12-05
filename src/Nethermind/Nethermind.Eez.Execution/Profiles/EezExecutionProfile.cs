// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;

namespace Nethermind.Eez.Execution.Profiles;

/// <summary>Defines the genesis and execution rules supplied by one EEZ profile.</summary>
public abstract class EezExecutionProfile
{
    /// <summary>The profile ID selected by the genesis.</summary>
    public abstract string Id { get; }

    internal static string ReadId(in JsonElement config)
    {
        if (config.ValueKind == JsonValueKind.Undefined) return Rollup0ExecutionProfile.ProfileId;
        if (!config.TryGetProperty("eezProfile", out JsonElement profile))
            return config.TryGetProperty(RollupXGenesis.SectionName, out _) ? RollupXExecutionProfile.ProfileId : Rollup0ExecutionProfile.ProfileId;
        string? id = profile.ValueKind == JsonValueKind.String ? profile.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("config.eezProfile must be a nonempty profile ID.");
        if ((id == RollupXExecutionProfile.ProfileId) != config.TryGetProperty(RollupXGenesis.SectionName, out _))
            throw new InvalidDataException("config.eezProfile disagrees with the rollupX genesis section.");
        return id;
    }

    /// <summary>Rejects a genesis that schedules an L2 fork after Osaka, even at a future time.</summary>
    /// <exception cref="InvalidDataException">The genesis sets <c>amsterdamTime</c> or <c>bogotaTime</c>.</exception>
    internal static void EnsureSupportedL2Forks(in JsonElement config)
    {
        if (config.ValueKind == JsonValueKind.Object && (IsScheduled(config, "amsterdamTime") || IsScheduled(config, "bogotaTime")))
            throw new InvalidDataException("L2 execution forks after Osaka are unsupported: native budgets require receipt gas accounting.");
    }

    private static bool IsScheduled(in JsonElement config, string fork) =>
        config.TryGetProperty(fork, out JsonElement activation) && activation.ValueKind != JsonValueKind.Null;

    /// <summary>Reads and validates the profile-specific genesis fields.</summary>
    protected internal abstract EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config);

    /// <summary>Binds common execution policy values to this profile.</summary>
    protected EezChainRules CreateRules(Address eezl2Address, Address? feeCollector, TxType systemTransactionType,
        Address[] protocolBalanceAccounts, ulong? baseFeeMaxChangeDenominator, bool callsConsensusContracts, bool usesPositionGas,
        bool finalizesProtocolBalances, bool checkDisabledConsensusFields) =>
        new(this, new(protocolBalanceAccounts, baseFeeMaxChangeDenominator, callsConsensusContracts, usesPositionGas,
            finalizesProtocolBalances, checkDisabledConsensusFields), eezl2Address, feeCollector: feeCollector,
            systemTransactionType: systemTransactionType);

    /// <summary>Registers transaction codecs before the node or prover uses the rules.</summary>
    protected internal virtual void RegisterTransactionDecoders(EezChainRules rules, TxDecoder<Transaction> decoder) =>
        EezTxType.RegisterDecoders(rules, decoder);

    /// <summary>Binds the validator factory to the chain's execution rules.</summary>
    protected internal abstract Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
        ISpecProvider specs, EezChainRules rules, ILogManager logs);
}

internal readonly record struct EezExecutionPolicy(Address[] ProtocolBalanceAccounts, ulong? BaseFeeMaxChangeDenominator,
    bool CallsConsensusContracts, bool UsesPositionGas, bool FinalizesProtocolBalances, bool CheckDisabledConsensusFields);
