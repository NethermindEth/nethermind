// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Specs;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Reflection;

namespace Nethermind.Xdc.Spec;

public class XdcReleaseSpec : ReleaseSpec, IXdcReleaseSpec
{
    public ulong EpochLength { get; set; }
    public ulong Gap { get; set; }
    public ulong Reward { get; set; }
    public ulong SwitchEpoch { get; set; }
    public ulong SwitchBlock { get; set; }
    public int MaxMasternodes { get; set; }              // v2 max masternodes
    public int MaxProtectorNodes { get; set; }           // v2 max ProtectorNodes
    public int MaxObserverNodes { get; set; }            // v2 max ObserverNodes
    public ulong SwitchRound { get; set; }               // v1 to v2 switch block number
    public ulong MinePeriod { get; set; }                // Minimum seconds between a parent block and its child
    public int TimeoutSyncThreshold { get; set; }        // send syncInfo after number of timeout
    public int TimeoutPeriod { get; set; }               // Duration in seconds
    public double CertificateThreshold { get; set; }     // Necessary number of messages from master nodes to form a certificate
    public UInt256 MasternodeReward { get; set; }        // Block reward per masternode (core validator) in Wei
    public UInt256 ProtectorReward { get; set; }         // Block reward per protector in Wei
    public UInt256 ObserverReward { get; set; }          // Block reward per observer in Wei
    public ulong MinimumMinerBlockPerEpoch { get; set; }   // Minimum block per epoch for a miner to not be penalized
    public ulong LimitPenaltyEpoch { get; set; }         // Epochs in a row that a penalty node needs to be penalized
    public ulong MinimumSigningTx { get; set; }            // Signing txs that a node needs to produce to get out of penalty, after `LimitPenaltyEpoch`
    public List<V2ConfigParams> V2Configs { get; set; } = [];

    public Address[] GenesisMasterNodes { get; set; } = null!;
    public ulong MergeSignRange { get; set; }
    public HashSet<Address> BlackListedAddresses { get; set; } = null!;
    public Address BlockSignerContract { get; set; } = null!;
    public Address RandomizeSMCBinary { get; set; } = null!;
    public Address XDCXLendingFinalizedTradeAddressBinary { get; set; } = null!;
    public Address XDCXLendingAddressBinary { get; set; } = null!;
    public Address XDCXAddressBinary { get; set; } = null!;
    public Address TradingStateAddressBinary { get; set; } = null!;
    public Address? TRC21IssuerSMC { get; set; }
    public Address? XDCXListingSMC { get; set; }
    public Address? RelayerRegistrationSMC { get; set; }
    public Address? LendingRegistrationSMC { get; set; }
    public Address FoundationWallet { get; set; } = null!;
    public Address MasternodeVotingContract { get; set; } = null!;
    public bool IsTipUpgradeRewardEnabled { get; set; }
    public bool IsTipProportionalRewardEnabled { get; set; }
    public bool IsTipUpgradePenaltyEnabled { get; set; }
    public bool IsTipTrc21FeeEnabled { get; set; }
    public bool IsTipBaseFeeBurnEnabled { get; set; }
    public bool IsTipValidatorOrderEnabled { get; set; }
    public bool IsBlackListingEnabled { get; set; }
    public bool IsTIP2019 { get; set; }
    public bool IsTIPXDCXMiner { get; set; }
    public bool IsTIPXDCXReceiver { get; set; }
    public bool IsDynamicGasLimitBlock { get; set; }
    public UInt256 MinimumGasPrice { get; set; }
    public ulong RangeReturnSigner { get; set; }

    public void ApplyV2Config(ulong round)
    {
        V2ConfigParams configParams = GetConfigAtRound(V2Configs, round);
        SwitchRound = configParams.SwitchRound;
        MaxMasternodes = configParams.MaxMasternodes;
        MaxProtectorNodes = configParams.MaxProtectorNodes;
        MaxObserverNodes = configParams.MaxObserverNodes;
        CertificateThreshold = configParams.CertificateThreshold;
        TimeoutSyncThreshold = configParams.TimeoutSyncThreshold;
        TimeoutPeriod = configParams.TimeoutPeriod;
        MinePeriod = configParams.MinePeriod;
        MasternodeReward = configParams.MasternodeReward;
        ProtectorReward = configParams.ProtectorReward;
        ObserverReward = configParams.ObserverReward;
        MinimumMinerBlockPerEpoch = configParams.MinimumMinerBlockPerEpoch;
        LimitPenaltyEpoch = configParams.LimitPenaltyEpoch;
        MinimumSigningTx = configParams.MinimumSigningTx;
    }

    internal static V2ConfigParams GetConfigAtRound(List<V2ConfigParams> list, ulong round)
    {
        // list.Count >= 1 and list[0].SwitchRound == 0 guaranteed by CheckConfig
        int lo = 0, hi = list.Count; // [lo,hi)
        while (lo + 1 < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (list[mid].SwitchRound <= round) lo = mid;
            else hi = mid;
        }
        return list[lo];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// XDPoSChain has no Cancun precompile set: 0x0a stays an ordinary empty account whatever EIP-4844 says, and
    /// joins the set with Prague (the EIP-2537 set) as <see cref="XdcKzgStubPrecompile"/>.
    /// </remarks>
    public override FrozenSet<AddressAsKey> BuildPrecompilesCache()
    {
        HashSet<AddressAsKey> precompiles = [.. base.BuildPrecompilesCache()];
        if (IsEip2537Enabled)
            precompiles.Add(PrecompiledAddresses.PointEvaluation);
        else
            precompiles.Remove(PrecompiledAddresses.PointEvaluation);

        return precompiles.ToFrozenSet();
    }

    public static XdcReleaseSpec FromReleaseSpec(IReleaseSpec spec)
    {
        XdcReleaseSpec xdcSpec = new();

        Type baseType = typeof(ReleaseSpec);
        PropertyInfo[] properties = baseType.GetProperties();
        foreach (PropertyInfo property in properties)
        {
            if (property.CanRead && property.CanWrite)
            {
                object? value = property.GetValue(spec);
                property.SetValue(xdcSpec, value);
            }
        }

        return xdcSpec;
    }
}

public interface IXdcReleaseSpec : IReleaseSpec
{
    public ulong EpochLength { get; }
    public ulong Gap { get; }
    public ulong Reward { get; }
    public ulong SwitchEpoch { get; set; }
    public ulong SwitchBlock { get; set; }
    public int MaxMasternodes { get; set; }              // v2 max masternodes
    public int MaxProtectorNodes { get; set; }           // v2 max ProtectorNodes
    public int MaxObserverNodes { get; set; }            // v2 max ObserverNodes
    public ulong SwitchRound { get; set; }               // v1 to v2 switch block number
    public ulong MinePeriod { get; set; }                // Minimum seconds between a parent block and its child
    public int TimeoutSyncThreshold { get; set; }        // send syncInfo after number of timeout
    public int TimeoutPeriod { get; set; }               // Duration in seconds
    public double CertificateThreshold { get; set; }     // Necessary number of messages from master nodes to form a certificate
    public UInt256 MasternodeReward { get; set; }        // Block reward per masternode (core validator) in Wei
    public UInt256 ProtectorReward { get; set; }         // Block reward per protector in Wei
    public UInt256 ObserverReward { get; set; }          // Block reward per observer in Wei
    public ulong MinimumMinerBlockPerEpoch { get; set; }   // Minimum block per epoch for a miner to not be penalized
    public ulong LimitPenaltyEpoch { get; set; }         // Epochs in a row that a penalty node needs to be penalized
    public ulong RangeReturnSigner { get; set; }
    public ulong MinimumSigningTx { get; set; }            // Signing txs that a node needs to produce to get out of penalty, after `LimitPenaltyEpoch`
    public List<V2ConfigParams> V2Configs { get; set; }
    public Address[] GenesisMasterNodes { get; set; }
    public ulong MergeSignRange { get; set; }
    public Address BlockSignerContract { get; set; }
    public Address RandomizeSMCBinary { get; set; }
    public Address XDCXLendingFinalizedTradeAddressBinary { get; set; }
    public Address XDCXLendingAddressBinary { get; set; }
    public Address XDCXAddressBinary { get; set; }
    public Address TradingStateAddressBinary { get; set; }
    public Address? TRC21IssuerSMC { get; set; }
    public Address? XDCXListingSMC { get; set; }
    public Address? RelayerRegistrationSMC { get; set; }
    public Address? LendingRegistrationSMC { get; set; }
    public HashSet<Address> BlackListedAddresses { get; set; }
    public Address FoundationWallet { get; set; }
    public Address MasternodeVotingContract { get; set; }
    public bool IsTipUpgradeRewardEnabled { get; set; }

    /// <summary>Whether each tiered signer is paid in proportion to the sign slots it signed rather than a fixed amount.</summary>
    /// <remarks>XDPoSChain's <c>CalculateRewardForSignerProportional</c>, from <c>TIPProportionalRewardBlock</c>.</remarks>
    public bool IsTipProportionalRewardEnabled { get; set; }
    public bool IsTipTrc21FeeEnabled { get; set; }

    /// <summary>Whether the base fee is burned, leaving only the tip to the masternode owner.</summary>
    /// <remarks>Only affects fees paid under <see cref="IsTipTrc21FeeEnabled"/>; before it the beneficiary already receives the tip alone.</remarks>
    public bool IsTipBaseFeeBurnEnabled { get; set; }

    /// <summary>Whether an epoch switch header must list its validators in the expected order, which is the epoch's leader schedule.</summary>
    /// <remarks>Before it the lists are compared as sets, the rule the existing headers were accepted under.</remarks>
    public bool IsTipValidatorOrderEnabled { get; set; }
    public bool IsBlackListingEnabled { get; set; }
    public bool IsTIP2019 { get; set; }
    public bool IsTIPXDCXMiner { get; set; }
    public bool IsTIPXDCXReceiver { get; set; }
    public bool IsTipUpgradePenaltyEnabled { get; set; }
    public bool IsDynamicGasLimitBlock { get; set; }

    /// <summary>Gas price, in wei, below which the transaction pool rejects a non-special transaction. Zero disables the check.</summary>
    /// <remarks>
    /// A mempool-admission rule rather than a consensus rule, so only the pool reads it. Resolved from the chainspec by
    /// <see cref="XdcChainSpecEngineParameters.ResolveMinGasPrice"/>.
    /// </remarks>
    public UInt256 MinimumGasPrice { get; set; }
    public void ApplyV2Config(ulong round);
}
