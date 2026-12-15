// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution;

/// <summary>
/// A fork as an EEZ chain runs it: a genesis that names no EIP-6110 deposit contract gets the mainnet one, and
/// the chain's EIP-1559 denominator replaces the fork's. On a chain that continues another chain's database, only the era
/// specs, from the first era block on, carry the chain's rules, and they allow no blobs in a transaction.
/// </summary>
/// <remarks>A geth-style genesis without <c>depositContractAddress</c> loads as <see cref="Address.Zero"/>.</remarks>
public sealed class EezReleaseSpec(IReleaseSpec spec, EezChainRules rules, bool isEraSpec) : ReleaseSpecDecorator(spec)
{
    private const string EraNameSuffix = " EEZ";

    private readonly string _name = isEraSpec ? spec.Name + EraNameSuffix : spec.Name;
    private SpecGasCosts? _eraGasCosts;

    public static bool Changes(IReleaseSpec spec, EezChainRules rules, bool isEraSpec) =>
        rules.Fork is not null
            ? isEraSpec
            : NeedsDepositContractDefault(spec) || rules.BaseFeeMaxChangeDenominator is not null || rules.FeeCollector is not null;

    public static bool NeedsDepositContractDefault(IReleaseSpec spec) =>
        spec.IsEip6110Enabled && (spec.DepositContractAddress is null || spec.DepositContractAddress == Address.Zero);

    public override Address? DepositContractAddress =>
        base.IsEip6110Enabled && (base.DepositContractAddress is null || base.DepositContractAddress == Address.Zero)
            ? Eip6110Constants.MainnetDepositContractAddress
            : base.DepositContractAddress;

    public override Address? FeeCollector => rules.FeeCollector ?? base.FeeCollector;

    internal bool IsEraSpec => isEraSpec;

    public override ulong MaxBlobsPerTx => isEraSpec ? 0 : base.MaxBlobsPerTx;

    /// <summary>The era specs derive their gas costs from their own values, so the blob gas limit of a transaction is 0 as well.</summary>
    public override SpecGasCosts GasCosts => isEraSpec ? _eraGasCosts ??= new SpecGasCosts(this) : base.GasCosts;

    public override string Name => _name;

    public override UInt256 BaseFeeMaxChangeDenominator => rules.BaseFeeMaxChangeDenominator ?? base.BaseFeeMaxChangeDenominator;
}
