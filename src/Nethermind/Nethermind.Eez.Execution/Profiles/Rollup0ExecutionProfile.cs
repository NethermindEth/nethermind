// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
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
        CheckDisabledConsensusFields: true);
    private static readonly EezExecutionPolicy ForkPolicy = new([], ForkBaseFeeMaxChangeDenominator, CallsConsensusContracts: false,
        CheckDisabledConsensusFields: true);

    private static readonly HashSet<string> ForkConfigFields = ["eezProfile", "feeCollector", "eezl2Address", "skipConsensusLayerCalls", "callsBeaconRootsContract"];

    /// <summary>The EIP-1559 denominator of the blocks after a fork block.</summary>
    public const ulong ForkBaseFeeMaxChangeDenominator = 50;

    public const string ProfileId = "rollup0";
    public override string Id => ProfileId;

    private Rollup0ExecutionProfile() { }

    internal EezChainRules Create(Address? feeCollector = null, Address? eezl2Address = null) =>
        new(this, Policy, eezl2Address ?? EezConstants.Eezl2Address, feeCollector: feeCollector);

    protected internal override EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config)
    {
        if (config.ValueKind == JsonValueKind.Undefined || !config.TryGetProperty("feeCollector", out JsonElement collector))
            return EezChainRules.Rollup0;

        if (collector.ValueKind != JsonValueKind.String || !Address.TryParse(collector.GetString(), out Address? address))
            throw new InvalidDataException("feeCollector must be a 20-byte address on a rollup0 chain");

        return Create(address);
    }

    /// <summary>
    /// The final rules of a chain that continues another chain's database at <paramref name="fork"/>, read from the fork file's
    /// <c>config</c>: every value is explicit, so a fork never falls back to the default Rollup0 rules.
    /// </summary>
    /// <exception cref="InvalidDataException">A field is missing or malformed, or two fields contradict each other.</exception>
    internal EezChainRules ReadFork(in JsonElement config, ForkAnchor fork)
    {
        foreach (JsonProperty property in config.EnumerateObject())
        {
            if (!ForkConfigFields.Contains(property.Name))
                throw new InvalidDataException($"config.{property.Name} is not a fork file field: the era blocks carry the Rollup0 gas limit, the era grid's block interval and native system transactions.");
        }

        if (config.TryGetProperty("skipConsensusLayerCalls", out _) && !OptionalBoolean(config, "skipConsensusLayerCalls"))
            throw new InvalidDataException("config.skipConsensusLayerCalls cannot be false in the fork file: era blocks call no consensus layer contracts.");
        if (OptionalBoolean(config, "callsBeaconRootsContract"))
            throw new InvalidDataException("config.callsBeaconRootsContract cannot be true in the fork file: era blocks call no consensus layer contracts and carry no requests.");

        return new(this, ForkPolicy, RequiredAddress(config, "eezl2Address"), feeCollector: RequiredAddress(config, "feeCollector"), fork: fork);
    }

    private static Address RequiredAddress(in JsonElement config, string name) =>
        config.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String && Address.TryParse(value.GetString(), out Address? address)
            && address is not null
            ? address
            : throw new InvalidDataException($"config.{name} must be a 20-byte address in the fork file.");

    private static bool OptionalBoolean(in JsonElement config, string name)
    {
        if (!config.TryGetProperty(name, out JsonElement value))
            return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException($"config.{name} must be a boolean in the fork file.");
        return value.GetBoolean();
    }

    protected internal override Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
        ISpecProvider specs, EezChainRules rules, ILogManager logs) =>
        (tx, header, uncles) => new Rollup0NativeBlockValidator(tx, header, uncles, specs, logs, rules);
}
