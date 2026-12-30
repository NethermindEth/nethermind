// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Xdc.Spec;

public class XdcChainSpecEngineParameters : IChainSpecEngineParameters
{
    public virtual string EngineName => SealEngineType;
    public virtual string SealEngineType => XdcConstants.XDPoS;
    public ulong Epoch { get; set; }
    public ulong Gap { get; set; }
    public Address FoundationWalletAddr { get; set; } = null!;
    public ulong Reward { get; set; }
    public ulong SwitchEpoch { get; set; }
    public ulong SwitchBlock { get; set; }
    public ulong RangeReturnSigner { get; set; }
    public Address[] GenesisMasternodes { get; set; } = Array.Empty<Address>();

    public Address BlockSignerContract { get; set; } = null!;
    public Address RandomizeSMCBinary { get; set; } = null!;
    public Address XDCXLendingFinalizedTradeAddressBinary { get; set; } = null!;
    public Address XDCXLendingAddressBinary { get; set; } = null!;
    public Address XDCXAddressBinary { get; set; } = null!;
    public Address TradingStateAddressBinary { get; set; } = null!;

    public Address MasternodeVotingContract { get; set; } = null!;

    public Address? TRC21IssuerSMC { get; set; }
    public Address? XDCXListingSMC { get; set; }
    public Address? RelayerRegistrationSMC { get; set; }
    public Address? LendingRegistrationSMC { get; set; }

    private List<V2ConfigParams> _v2Configs = [];
    public List<V2ConfigParams> V2Configs
    {
        get => _v2Configs;
        set
        {
            Span<V2ConfigParams> v2Configs = CollectionsMarshal.AsSpan(value);
            v2Configs.Sort(default(V2ConfigBySwitchRoundComparer));
            CheckConfig(v2Configs);
            _v2Configs = value;
        }
    }

    public ulong? TipTrc21Fee { get; set; }
    public ulong TIP2019Block { get; set; }

    // These fork blocks are only required for fork ID calculation, and are not actually supported
    public ulong? TipSigningBlock { get; set; }
    public ulong? TipRandomizeBlock { get; set; }
    public ulong? TipIncreaseMasternodesBlock { get; set; }
    public ulong? TipNoHalvingMNRewardBlock { get; set; }
    public ulong? TipXDCXLendingBlock { get; set; }
    public ulong? TipXDCXCancellationFeeBlock { get; set; }
    public ulong? Gas50xBlock { get; set; }
    public ulong? Gas2500xBlock { get; set; }

    /// <summary>
    /// Gas price floor, in wei, that the transaction pool applies before <see cref="Gas50xBlock"/>; from then on it is
    /// multiplied by the active gas price tier. Defaults to <see cref="XdcConstants.DefaultMinGasPrice"/> (0.25 gwei,
    /// so 12.5 gwei from <see cref="Gas50xBlock"/> and 625 gwei from <see cref="Gas2500xBlock"/>).
    /// </summary>
    /// <remarks>
    /// Mirrors the reference client's <c>--miner-gasprice</c>: a value below the default is raised to it, so the floor
    /// can never be weakened below what the network expects. Zero means the same as unset here; only a subnet can
    /// disable the check, via <see cref="XdcSubnetChainSpecEngineParameters"/>.
    /// </remarks>
    public UInt256? MinGasPrice { get; set; }

    public ulong? TipUpgradePenalty { get; set; }
    public ulong? TipUpgradeReward { get; set; }

    /// <summary>Block from which the reference client pays signers in proportion to the sign slots they signed.</summary>
    /// <remarks>
    /// <c>TIPProportionalRewardBlock</c> of XDPoSChain. It also enables the per-role reward tiers on its own, as
    /// <see cref="TipUpgradeReward"/> does.
    /// </remarks>
    public ulong? TipProportionalReward { get; set; }

    /// <summary>Block from which the base fee is burned and the masternode owner receives only the tip.</summary>
    /// <remarks>
    /// <c>TIPBaseFeeBurnBlock</c> of XDPoSChain. The default leaves the rule inactive. When set, EIP-1559,
    /// <see cref="TipTrc21Fee"/> and <see cref="Gas50xBlock"/> must be scheduled at or before it.
    /// </remarks>
    public ulong? TipBaseFeeBurn { get; set; }

    /// <summary>Block from which the foundation share of the epoch reward goes to <see cref="NewFoundationWalletAddr"/>.</summary>
    /// <remarks>
    /// <c>TIPFoundationWalletBlock</c> of XDPoSChain. The default leaves the rule inactive. It must not precede
    /// <see cref="TipProportionalReward"/> when both are set.
    /// </remarks>
    public ulong? TipFoundationWallet { get; set; }

    /// <summary>Receives the foundation share from <see cref="TipFoundationWallet"/>, which requires it.</summary>
    public Address? NewFoundationWalletAddr { get; set; }

    /// <summary>Block from which an epoch switch header must list its validators in the expected order, not only as a set.</summary>
    /// <remarks><c>TIPValidatorOrderBlock</c> of XDPoSChain. The default leaves the rule inactive.</remarks>
    public ulong? TipValidatorOrder { get; set; }
    [JsonConverter(typeof(XdcToWeiConverter))]
    public UInt256 MasternodeReward { get; set; }
    [JsonConverter(typeof(XdcToWeiConverter))]
    public UInt256 ProtectorReward { get; set; }
    [JsonConverter(typeof(XdcToWeiConverter))]
    public UInt256 ObserverReward { get; set; }
    public ulong MergeSignRange { get; set; }
    public Address[]? BlackListedAddresses { get; set; }
    public ulong? BlackListHFNumber { get; set; }
    public ulong? TipXDCX { get; set; }
    public ulong? TIPXDCXMinerDisable { get; set; }
    public ulong? TIPXDCXReceiverDisable { get; set; }
    public ulong? DynamicGasLimitBlock { get; set; }

    /// <summary>First block that requires a canonical seal recovery byte. The default leaves the rule inactive.</summary>
    public ulong? CanonicalSealTransition { get; set; }

    /// <summary>The transaction pool's gas price floor, in wei, at <paramref name="blockNumber"/>.</summary>
    /// <remarks>Mirrors <c>params.GetMinGasPrice</c> of XDPoSChain: the configured floor below
    /// <see cref="Gas50xBlock"/>, raised by the active gas price tier from it.</remarks>
    internal virtual UInt256 ResolveMinGasPrice(ulong blockNumber) =>
        ConfiguredMinGasPrice * (ResolveGasTierMultiplier(blockNumber) ?? 1);

    /// <summary>The EIP-1559 base fee, in wei, of the block at <paramref name="blockNumber"/>.</summary>
    /// <remarks>Mirrors <c>params.BaseFeeForBlock</c> of XDPoSChain: the price of the active gas price tier, or
    /// <see cref="XdcBaseFeeCalculator.BaseFee"/> before any tier. It does not check whether EIP-1559 is active.</remarks>
    internal UInt256 ResolveBaseFee(ulong blockNumber) =>
        ResolveGasTierMultiplier(blockNumber) is { } multiplier
            ? XdcConstants.DefaultMinGasPrice * (UInt256)multiplier
            : (UInt256)XdcBaseFeeCalculator.BaseFee;

    /// <summary>The multiplier of the newest gas price tier active at <paramref name="blockNumber"/>, or
    /// <see langword="null"/> before any tier.</summary>
    private uint? ResolveGasTierMultiplier(ulong blockNumber) =>
        (Gas2500xBlock ?? ulong.MaxValue) <= blockNumber ? XdcConstants.Gas2500xMultiplier
        : (Gas50xBlock ?? ulong.MaxValue) <= blockNumber ? XdcConstants.Gas50xMultiplier
        : null;

    /// <summary>The stated floor, never below <see cref="XdcConstants.DefaultMinGasPrice"/>.</summary>
    private protected UInt256 ConfiguredMinGasPrice =>
        UInt256.Max(MinGasPrice.GetValueOrDefault(), XdcConstants.DefaultMinGasPrice);

    private readonly struct V2ConfigBySwitchRoundComparer : IComparer<V2ConfigParams>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(V2ConfigParams? a, V2ConfigParams? b) => a!.SwitchRound.CompareTo(b!.SwitchRound);
    }

    private static void CheckConfig(ReadOnlySpan<V2ConfigParams> list)
    {
        if (list.Length == 0 || list[0].SwitchRound != 0)
            throw new InvalidOperationException("There should be a default configuration with switchRound = 0");
        for (int i = 1; i < list.Length; i++)
        {
            if (list[i].SwitchRound == list[i - 1].SwitchRound)
                throw new InvalidOperationException($"Duplicate config for round {list[i].SwitchRound}.");
        }
    }

    public void ApplyToChainSpec(ChainSpec chainSpec)
    {
        CheckFoundationWalletFork();

        if (TipBaseFeeBurn is not { } burnBlock) return;

        Require("EIP-1559", chainSpec.Parameters.Eip1559Transition);
        Require(nameof(TipTrc21Fee), TipTrc21Fee);
        Require(nameof(Gas50xBlock), Gas50xBlock);

        void Require(string prerequisite, ulong? block)
        {
            if (block is null)
                throw new InvalidDataException($"Unsupported fork ordering: {prerequisite} not enabled, but {nameof(TipBaseFeeBurn)} enabled at block {burnBlock}");
            if (block > burnBlock)
                throw new InvalidDataException($"Unsupported fork ordering: {prerequisite} enabled at block {block}, but {nameof(TipBaseFeeBurn)} enabled at block {burnBlock}");
        }
    }

    private void CheckFoundationWalletFork()
    {
        if (TipFoundationWallet is not { } walletBlock) return;

        if (NewFoundationWalletAddr is null || NewFoundationWalletAddr == Address.Zero)
            throw new InvalidDataException($"{nameof(NewFoundationWalletAddr)} is required when {nameof(TipFoundationWallet)} is scheduled at block {walletBlock}");
        if (NewFoundationWalletAddr == FoundationWalletAddr)
            throw new InvalidDataException($"{nameof(NewFoundationWalletAddr)} {NewFoundationWalletAddr} equals {nameof(FoundationWalletAddr)}");
        if (TipProportionalReward > walletBlock)
            throw new InvalidDataException($"Unsupported fork ordering: {nameof(TipProportionalReward)} enabled at block {TipProportionalReward}, but {nameof(TipFoundationWallet)} enabled at block {walletBlock}");
    }

    public void ApplyToReleaseSpec(ReleaseSpec spec, ulong startBlock, ulong? startTimestamp) => spec.BaseFeeCalculator = new XdcBaseFeeCalculator(this);

    public void AddTransitions(SortedSet<ulong> blockNumbers, SortedSet<ulong> timestamps)
    {
        if (TipTrc21Fee is not null)
            blockNumbers.Add(TipTrc21Fee.Value);
        if (TipUpgradePenalty is not null)
            blockNumbers.Add(TipUpgradePenalty.Value);
        if (TipUpgradeReward is not null)
            blockNumbers.Add(TipUpgradeReward.Value);
        if (TipProportionalReward is not null)
            blockNumbers.Add(TipProportionalReward.Value);
        if (TipBaseFeeBurn is not null)
            blockNumbers.Add(TipBaseFeeBurn.Value);
        if (TipFoundationWallet is not null)
            blockNumbers.Add(TipFoundationWallet.Value);
        if (TipValidatorOrder is not null)
            blockNumbers.Add(TipValidatorOrder.Value);
        // Without its own release spec boundary the flag would only flip on whichever transition encloses it.
        if (DynamicGasLimitBlock is not null)
            blockNumbers.Add(DynamicGasLimitBlock.Value);
        if (Gas50xBlock is not null)
            blockNumbers.Add(Gas50xBlock.Value);
        if (Gas2500xBlock is not null)
            blockNumbers.Add(Gas2500xBlock.Value);
        if (TipXDCX is not null)
            blockNumbers.Add(TipXDCX.Value);
        if (TIPXDCXMinerDisable is not null)
            blockNumbers.Add(TIPXDCXMinerDisable.Value);
        if (TIPXDCXReceiverDisable is not null)
            blockNumbers.Add(TIPXDCXReceiverDisable.Value);
    }
}

public sealed class V2ConfigParams
{
    public ulong SwitchRound { get; init; }
    public int MaxMasternodes { get; init; }
    public int MaxProtectorNodes { get; init; }
    public int MaxObserverNodes { get; init; }
    public double CertificateThreshold { get; init; }
    public int TimeoutSyncThreshold { get; init; }
    public int TimeoutPeriod { get; init; }
    public ulong MinePeriod { get; init; }
    [JsonConverter(typeof(XdcToWeiConverter))]
    public UInt256 MasternodeReward { get; init; }
    [JsonConverter(typeof(XdcToWeiConverter))]
    public UInt256 ProtectorReward { get; init; }
    [JsonConverter(typeof(XdcToWeiConverter))]
    public UInt256 ObserverReward { get; init; }
    public ulong MinimumMinerBlockPerEpoch { get; init; }
    public ulong LimitPenaltyEpoch { get; init; }
    public ulong MinimumSigningTx { get; init; }
}
