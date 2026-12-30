// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Nethermind.Core.Collections;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Xdc.Spec;

public class XdcChainSpecBasedSpecProvider(ChainSpec chainSpec,
    XdcChainSpecEngineParameters chainSpecEngineParameters,
    ILogManager logManager)
    : ChainSpecBasedSpecProvider(chainSpec, logManager)
{
    private readonly ConcurrentDictionary<(int blockIndex, int roundIndex), XdcReleaseSpec> _specCache = new();

    public IXdcReleaseSpec GetXdcSpec(XdcBlockHeader header, ulong round = 0)
    {
        if (round == 0)
            round = header.ExtraConsensusData?.BlockRound ?? 0;
        return GetXdcSpec(header.Number, round);
    }

    public IXdcReleaseSpec GetXdcSpec(ulong blockNumber, ulong round = 0)
    {
        int blockIndex = GetBlockTransitionIndex(blockNumber);
        int roundIndex = GetRoundConfigIndex(round);

        if (_specCache.TryGetValue((blockIndex, roundIndex), out XdcReleaseSpec? cached))
            return cached;

        XdcReleaseSpec baseSpec = (XdcReleaseSpec)_blockTransitions[blockIndex].Spec;
        XdcReleaseSpec copy = (XdcReleaseSpec)baseSpec.Clone();
        copy.ApplyV2Config(round);

        return _specCache.GetOrAdd((blockIndex, roundIndex), copy);
    }

    private int GetBlockTransitionIndex(ulong blockNumber)
    {
        int result = _blockTransitions.BinarySearch(new ForkActivation(blockNumber),
            static (a, t) => a.CompareTo(t.Activation));
        return result >= 0 ? result : ~result - 1;
    }

    private int GetRoundConfigIndex(ulong round)
    {
        List<V2ConfigParams> configs = chainSpecEngineParameters.V2Configs;
        int result = configs.BinarySearch(round,
            static (r, c) => r.CompareTo(c.SwitchRound));
        return result >= 0 ? result : ~result - 1;
    }

    protected override ReleaseSpec CreateEmptyReleaseSpec() => new XdcReleaseSpec();

    protected override ReleaseSpec CreateReleaseSpec(ChainSpec chainSpec, ulong releaseStartBlock, ulong? releaseStartTimestamp = null)
    {
        XdcReleaseSpec releaseSpec = (XdcReleaseSpec)base.CreateReleaseSpec(chainSpec, releaseStartBlock, releaseStartTimestamp);

        releaseSpec.EpochLength = chainSpecEngineParameters.Epoch;
        releaseSpec.Gap = chainSpecEngineParameters.Gap;
        releaseSpec.SwitchEpoch = chainSpecEngineParameters.SwitchEpoch;
        releaseSpec.SwitchBlock = chainSpecEngineParameters.SwitchBlock;
        releaseSpec.V2Configs = chainSpecEngineParameters.V2Configs;
        releaseSpec.FoundationWallet = chainSpecEngineParameters.TipFoundationWallet <= releaseStartBlock
            && chainSpecEngineParameters.NewFoundationWalletAddr is { } newFoundationWallet
                ? newFoundationWallet
                : chainSpecEngineParameters.FoundationWalletAddr;
        releaseSpec.Reward = chainSpecEngineParameters.Reward;
        releaseSpec.MasternodeVotingContract = chainSpecEngineParameters.MasternodeVotingContract;
        releaseSpec.BlockSignerContract = chainSpecEngineParameters.BlockSignerContract;
        releaseSpec.MasternodeReward = chainSpecEngineParameters.MasternodeReward;
        releaseSpec.ProtectorReward = chainSpecEngineParameters.ProtectorReward;
        releaseSpec.ObserverReward = chainSpecEngineParameters.ObserverReward;

        releaseSpec.IsTipTrc21FeeEnabled = (chainSpecEngineParameters.TipTrc21Fee ?? ulong.MaxValue) <= releaseStartBlock;
        releaseSpec.IsTipBaseFeeBurnEnabled = (chainSpecEngineParameters.TipBaseFeeBurn ?? ulong.MaxValue) <= releaseStartBlock;
        releaseSpec.IsTipValidatorOrderEnabled = (chainSpecEngineParameters.TipValidatorOrder ?? ulong.MaxValue) <= releaseStartBlock;
        releaseSpec.IsBlackListingEnabled = (chainSpecEngineParameters.BlackListHFNumber ?? ulong.MaxValue) <= releaseStartBlock;
        releaseSpec.IsTIP2019 = chainSpecEngineParameters.TIP2019Block <= releaseStartBlock;
        releaseSpec.IsTIPXDCXMiner = (chainSpecEngineParameters.TipXDCX ?? ulong.MaxValue) <= releaseStartBlock && releaseStartBlock < (chainSpecEngineParameters.TIPXDCXMinerDisable ?? ulong.MaxValue);
        releaseSpec.IsTIPXDCXReceiver = (chainSpecEngineParameters.TipXDCX ?? ulong.MaxValue) <= releaseStartBlock && releaseStartBlock < (chainSpecEngineParameters.TIPXDCXReceiverDisable ?? ulong.MaxValue);
        releaseSpec.IsDynamicGasLimitBlock = (chainSpecEngineParameters.DynamicGasLimitBlock ?? ulong.MaxValue) <= releaseStartBlock;
        releaseSpec.MinimumGasPrice = chainSpecEngineParameters.ResolveMinGasPrice(releaseStartBlock);
        // Fall back to ulong.MaxValue so that a null TipUpgradeReward/Penalty means "never enabled".
        releaseSpec.IsTipProportionalRewardEnabled = (chainSpecEngineParameters.TipProportionalReward ?? ulong.MaxValue) <= releaseStartBlock;
        // The reference client's IsTIPTieredReward: either reward fork switches to the per-role tiers.
        releaseSpec.IsTipUpgradeRewardEnabled = (chainSpecEngineParameters.TipUpgradeReward ?? ulong.MaxValue) <= releaseStartBlock
            || releaseSpec.IsTipProportionalRewardEnabled;
        releaseSpec.IsTipUpgradePenaltyEnabled = (chainSpecEngineParameters.TipUpgradePenalty ?? ulong.MaxValue) <= releaseStartBlock;

        releaseSpec.MergeSignRange = chainSpecEngineParameters.MergeSignRange;
        releaseSpec.BlackListedAddresses = [.. chainSpecEngineParameters.BlackListedAddresses ?? []];

        releaseSpec.RandomizeSMCBinary = chainSpecEngineParameters.RandomizeSMCBinary;

        releaseSpec.XDCXLendingFinalizedTradeAddressBinary = chainSpecEngineParameters.XDCXLendingFinalizedTradeAddressBinary;
        releaseSpec.XDCXLendingAddressBinary = chainSpecEngineParameters.XDCXLendingAddressBinary;
        releaseSpec.XDCXAddressBinary = chainSpecEngineParameters.XDCXAddressBinary;
        releaseSpec.TradingStateAddressBinary = chainSpecEngineParameters.TradingStateAddressBinary;

        releaseSpec.TRC21IssuerSMC = chainSpecEngineParameters.TRC21IssuerSMC;
        releaseSpec.XDCXListingSMC = chainSpecEngineParameters.XDCXListingSMC;
        releaseSpec.RelayerRegistrationSMC = chainSpecEngineParameters.RelayerRegistrationSMC;
        releaseSpec.LendingRegistrationSMC = chainSpecEngineParameters.LendingRegistrationSMC;

        releaseSpec.RangeReturnSigner = chainSpecEngineParameters.RangeReturnSigner;

        releaseSpec.ApplyV2Config(0);

        if (releaseSpec.SwitchBlock == 0)
        {
            // We can parse genesis masternodes from genesis if the chain starts as V2
            byte[] genesisExtraData = chainSpec.Genesis?.ExtraData
                ?? throw new ArgumentException("Genesis ExtraData is required when SwitchBlock is 0", nameof(chainSpec));
            releaseSpec.GenesisMasterNodes = genesisExtraData.ParseV1Masternodes();
        }
        else
        {
            releaseSpec.GenesisMasterNodes = chainSpecEngineParameters.GenesisMasternodes;
        }

        return releaseSpec;
    }
}
