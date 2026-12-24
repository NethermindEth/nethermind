// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Serialization.Rlp;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Nethermind.Xdc.RPC;

internal class XdcRpcModule(IBlockTree tree, ISnapshotManager snapshotManager, ISpecProvider specProvider, IEpochSwitchManager epochSwitchManager, IVotesManager voteManager, ITimeoutCertificateManager timeoutCertificateManager, IRewardsStore rewardsStore, IHeaderDecoder headerDecoder) : IXdcRpcModule
{
    public ResultWrapper<EpochNumInfo> XDPoS_calculateBlockInfoByV1EpochNum(ulong targetEpochNum) =>
        ResultWrapper<EpochNumInfo>.Fail("V1 epoch is not supported");

    public ResultWrapper<EpochNumInfo> XDPoS_getBlockInfoByEpochNum(ulong epochNumber)
    {
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(tree.Head?.Header?.Number ?? 0);

        return epochNumber < (ulong)spec.SwitchEpoch ?
            XDPoS_calculateBlockInfoByV1EpochNum(epochNumber) :
            XDPoS_getBlockInfoByV2EpochNum(epochNumber);
    }

    public ResultWrapper<EpochNumInfo> XDPoS_getBlockInfoByV2EpochNum(ulong epochNumber)
    {
        BlockRoundInfo? thisEpoch = epochSwitchManager.GetBlockByEpochNumber(epochNumber);
        if (thisEpoch is null)
        {
            return ResultWrapper<EpochNumInfo>.Fail($"Cannot find epoch {epochNumber}");
        }

        EpochNumInfo info = new()
        {
            EpochBlockHash = thisEpoch.Hash,
            EpochRound = thisEpoch.Round,
            EpochFirstBlockNumber = (UInt256)thisEpoch.BlockNumber,
            EpochConsensusVersion = "v2"
        };

        BlockRoundInfo? nextEpoch = epochSwitchManager.GetBlockByEpochNumber(epochNumber + 1);
        if (nextEpoch != null)
        {
            info.EpochLastBlockNumber = (UInt256)(nextEpoch.BlockNumber - 1);
        }

        return ResultWrapper<EpochNumInfo>.Success(info);
    }

    public ResultWrapper<ulong[]> XDPoS_getEpochNumbersBetween(ulong begin, ulong end)
    {
        BlockHeader? beginHeader = tree.FindHeader(begin);
        if (beginHeader is null)
        {
            return ResultWrapper<ulong[]>.Fail($"illegal begin block number {begin}");
        }

        BlockHeader? endHeader = tree.FindHeader(end);
        if (endHeader is null)
        {
            return ResultWrapper<ulong[]>.Fail($"illegal end block number {end}");
        }

        if (endHeader.Number < beginHeader.Number)
        {
            return ResultWrapper<ulong[]>.Fail("illegal begin and end block number, begin > end");
        }
        ulong diff = endHeader.Number - beginHeader.Number;
        if (diff > 50_000)
        {
            return ResultWrapper<ulong[]>.Fail("block range over limit of 50,000 blocks");
        }

        if (beginHeader is not XdcBlockHeader xdcBeginHeader || endHeader is not XdcBlockHeader xdcEndHeader)
        {
            return ResultWrapper<ulong[]>.Fail("Headers are not XDC block headers");
        }

        EpochSwitchInfo[]? epochSwitchInfos = epochSwitchManager.GetEpochSwitchInfoBetween(xdcBeginHeader, xdcEndHeader);
        if (epochSwitchInfos is null)
        {
            return ResultWrapper<ulong[]>.Fail("Failed to get epoch switch info");
        }

        ulong[] epochSwitchNumbers = new ulong[epochSwitchInfos.Length];
        for (int i = 0; i < epochSwitchInfos.Length; i++)
        {
            epochSwitchNumbers[i] = epochSwitchInfos[i].EpochSwitchBlockInfo.BlockNumber;
        }

        return ResultWrapper<ulong[]>.Success(epochSwitchNumbers);
    }

    /// <param name="poolKeySelector">
    /// Renders a pool item as the JSON object name of its bucket. Must reproduce the reference client's
    /// <c>PoolKey()</c> format, since the tuple key the pool is stored under is not part of the RPC contract.
    /// </param>
    private static IDictionary<string, SignerTypes> CalculateSigners<T>(
        IDictionary<(ulong Round, Hash256 Hash), Dictionary<Address, T>> pool,
        Address[] masternodes,
        Func<T, string> poolKeySelector)
    {
        Dictionary<string, SignerTypes> message = [with(pool.Count)];

        foreach (Dictionary<Address, T> objs in pool.Values)
        {
            List<Address> currentSigners = [];
            HashSet<Address> missingSigners = [.. masternodes];
            string? poolKey = null;

            int num = objs.Count;
            foreach ((Address signer, T obj) in objs)
            {
                //Every item in a bucket shares the same pool key, so any of them names the bucket
                poolKey ??= poolKeySelector(obj);
                currentSigners.Add(signer);
                missingSigners.Remove(signer);
            }

            if (poolKey is null)
                continue;

            message[poolKey] = new SignerTypes
            {
                CurrentNumber = num,
                CurrentSigners = [.. currentSigners],
                MissingSigners = [.. missingSigners]
            };
        }

        return message;
    }

    public ResultWrapper<PoolStatus> XDPoS_getLatestPoolStatus()
    {
        BlockHeader? header = tree.Head?.Header;
        if (header is null)
        {
            return ResultWrapper<PoolStatus>.Fail("Cannot get current block header");
        }

        if (header is not XdcBlockHeader xdcHeader)
        {
            return ResultWrapper<PoolStatus>.Fail("Current header is not an XDC block header");
        }
        EpochSwitchInfo? epochSwitchInfo = epochSwitchManager.GetEpochSwitchInfo(xdcHeader);
        if (epochSwitchInfo is null)
        {
            return ResultWrapper<PoolStatus>.Fail($"Cannot get epoch switch info for current block {header.Number}");
        }

        Address[] masternodes = epochSwitchInfo.Masternodes;

        IDictionary<(ulong Round, Hash256 Hash), Dictionary<Address, Vote>> receivedVotes = voteManager.GetReceivedVotes();
        IDictionary<(ulong Round, Hash256 Hash), Dictionary<Address, Timeout>> receivedTimeouts = timeoutCertificateManager.GetReceivedTimeouts();

        PoolStatus info = new();

        info.Timeout = CalculateSigners(receivedTimeouts, masternodes,
            static timeout => $"{timeout.Round}:{timeout.GapNumber}");
        info.Vote = CalculateSigners(receivedVotes, masternodes,
            static vote => $"{vote.ProposedBlockInfo.Round}:{vote.GapNumber}:{vote.ProposedBlockInfo.BlockNumber}:{vote.ProposedBlockInfo.Hash}");

        return ResultWrapper<PoolStatus>.Success(info);
    }

    /// <summary>
    /// Resolves the latest block, the committed (finalized) block or a block number to its header, as the reference
    /// client's <c>getHeaderFromApiBlockNum</c> does.
    /// </summary>
    /// <returns><see langword="false"/> when the parameter cannot be resolved; a <see langword="null"/> header otherwise means the block is unknown.</returns>
    private bool TryFindHeader(BlockParameter? blockParameter, out BlockHeader? header, [NotNullWhen(false)] out string? error)
    {
        error = null;
        header = null;

        switch (blockParameter)
        {
            case null or { Type: BlockParameterType.Latest }:
                header = tree.Head?.Header;
                return true;
            case { Type: BlockParameterType.Finalized }:
                if (tree.FinalizedHash is null)
                {
                    error = "No finalized block found from consensus";
                    return false;
                }

                header = tree.FindHeader(tree.FinalizedHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
                return true;
            case { BlockNumber: ulong number }:
                header = tree.FindHeader(number);
                return true;
            default:
                error = "Block number is required.";
                return false;
        }
    }

    public ResultWrapper<MasternodesStatus> XDPoS_getMasternodesByNumber(BlockParameter blockNumber)
    {
        if (!TryFindHeader(blockNumber, out BlockHeader? header, out string? error))
        {
            return ResultWrapper<MasternodesStatus>.Fail(error);
        }

        if (header is null)
        {
            return ResultWrapper<MasternodesStatus>.Fail($"can not get header by number {blockNumber.BlockNumber}");
        }

        if (header is not XdcBlockHeader xdcHeader)
        {
            return ResultWrapper<MasternodesStatus>.Fail("Header is not an XDC block header");
        }

        if (xdcHeader.ExtraConsensusData is null)
        {
            return ResultWrapper<MasternodesStatus>.Fail($"Block {header.Number} does not contain consensus data (round information)");
        }

        ulong round = xdcHeader.ExtraConsensusData.BlockRound;
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(xdcHeader);

        ulong epochNum = spec.SwitchEpoch + round / spec.EpochLength;

        EpochSwitchInfo? epochSwitchInfo = epochSwitchManager.GetEpochSwitchInfo(xdcHeader);
        if (epochSwitchInfo is null)
        {
            return ResultWrapper<MasternodesStatus>.Fail($"Cannot get epoch switch info for block {header.Number}, hash {header.Hash}");
        }

        Address[] masternodes = epochSwitchInfo.Masternodes;
        Address[] penalties = epochSwitchInfo.Penalties;
        Address[] standbynodes = epochSwitchInfo.StandbyNodes;

        MasternodesStatus info = new()
        {
            Epoch = epochNum,
            Number = header.Number,
            Round = round,
            MasternodesLen = masternodes.Length,
            Masternodes = masternodes,
            PenaltyLen = penalties.Length,
            Penalty = penalties
        };

        if (!spec.IsTipUpgradeRewardEnabled)
        {
            info.Standbynodes = standbynodes;
            info.StandbynodesLen = standbynodes.Length;
            return ResultWrapper<MasternodesStatus>.Success(info);
        }

        // As in XDPoSChain, the fork flag and caps come from the requested block, not from the block that pays its
        // epoch, so around a fork or a cap change these tiers can differ from the ones paid. Empty tiers are omitted.
        StandbyRewardTiers tiers = StandbyRewardTiers.Split(standbynodes, spec);
        if (tiers.Protectors.Count > 0)
        {
            info.Protectornodes = tiers.Protectors.ToArray();
            info.ProtectorLen = tiers.Protectors.Count;
        }

        if (tiers.Observers.Count > 0)
        {
            info.Observernodes = tiers.Observers.ToArray();
            info.ObserverLen = tiers.Observers.Count;
        }

        if (tiers.Standby.Count > 0)
        {
            info.Standbynodes = tiers.Standby.ToArray();
            info.StandbynodesLen = tiers.Standby.Count;
        }

        return ResultWrapper<MasternodesStatus>.Success(info);
    }

    public ResultWrapper<PublicApiMissedRoundsMetadata> XDPoS_getMissedRoundsInEpochByBlockNum(BlockParameter blockNumber)
    {
        if (!TryFindHeader(blockNumber, out BlockHeader? header, out string? error))
        {
            return ResultWrapper<PublicApiMissedRoundsMetadata>.Fail(error);
        }

        if (header is null)
        {
            return ResultWrapper<PublicApiMissedRoundsMetadata>.Fail("can not get header by number");
        }

        if (header is not XdcBlockHeader xdcHeader)
        {
            return ResultWrapper<PublicApiMissedRoundsMetadata>.Fail("Header is not an XDC block header");
        }

        try
        {
            PublicApiMissedRoundsMetadata result = xdcHeader.CalculateMissingRounds(tree, epochSwitchManager, specProvider);
            return ResultWrapper<PublicApiMissedRoundsMetadata>.Success(result);
        }
        catch (Exception ex)
        {
            return ResultWrapper<PublicApiMissedRoundsMetadata>.Fail(ex.Message);
        }
    }

    public ResultWrapper<AccountRewardResponse> XDPoS_getRewardByAccount(Address account, ulong begin, ulong end)
    {
        BlockHeader? beginHeader = tree.FindHeader(begin);
        if (beginHeader is null)
        {
            return ResultWrapper<AccountRewardResponse>.Fail($"illegal begin block number {begin}");
        }

        BlockHeader? endHeader = tree.FindHeader(end);
        if (endHeader is null)
        {
            return ResultWrapper<AccountRewardResponse>.Fail($"illegal end block number {end}");
        }

        if (endHeader.Number < beginHeader.Number)
        {
            return ResultWrapper<AccountRewardResponse>.Fail("illegal begin and end block number, begin > end");
        }
        ulong diff = endHeader.Number - beginHeader.Number;
        if (diff > 50_000)
        {
            return ResultWrapper<AccountRewardResponse>.Fail("block range over limit of 50,000 blocks");
        }

        if (beginHeader is not XdcBlockHeader xdcBeginHeader || endHeader is not XdcBlockHeader xdcEndHeader)
        {
            return ResultWrapper<AccountRewardResponse>.Fail("Headers are not XDC block headers");
        }

        EpochSwitchInfo[]? epochSwitchInfos = epochSwitchManager.GetEpochSwitchInfoBetween(xdcBeginHeader, xdcEndHeader);
        if (epochSwitchInfos is null)
        {
            return ResultWrapper<AccountRewardResponse>.Fail("Failed to get epoch switch info");
        }

        List<AccountEpochReward> epochRewards = [with(epochSwitchInfos.Length)];
        UInt256 totalAccountReward = UInt256.Zero;
        Dictionary<string, UInt256> totalDelegatedReward = [];

        foreach (EpochSwitchInfo epochSwitchInfo in epochSwitchInfos)
        {
            ulong epochBlockNumber = epochSwitchInfo.EpochSwitchBlockInfo.BlockNumber;
            Hash256 epochBlockHash = epochSwitchInfo.EpochSwitchBlockInfo.Hash;
            if (!rewardsStore.TryGetEpochRewards(epochBlockHash, out XdcEpochRewards? epochRewardData)
                || epochRewardData is null)
            {
                return ResultWrapper<AccountRewardResponse>.Fail($"Reward data not available for epoch block {epochBlockNumber}");
            }

            AccountEpochReward epochReward = epochRewardData.BuildAccountEpochReward(account, epochBlockNumber);
            epochRewards.Add(epochReward);

            if (epochReward.AccountReward is UInt256 accountReward)
            {
                totalAccountReward += accountReward;
            }

            foreach ((string holder, UInt256 amount) in epochReward.DelegatedReward ?? [])
            {
                ref UInt256 total = ref CollectionsMarshal.GetValueRefOrAddDefault(totalDelegatedReward, holder, out _);
                total += amount;
            }
        }

        return ResultWrapper<AccountRewardResponse>.Success(new AccountRewardResponse
        {
            EpochRewards = [.. epochRewards],
            Total = new TotalRewards
            {
                Address = account,
                StartBlockNum = (ulong)begin,
                EndBlockNum = (ulong)end,
                TotalAccountReward = totalAccountReward,
                TotalDelegatedReward = totalDelegatedReward
            }
        });
    }

    public ResultWrapper<Address[]> XDPoS_getSigners(BlockParameter blockParam)
    {
        BlockHeader? header;

        if (blockParam is null || blockParam.Type == BlockParameterType.Latest)
        {
            header = tree.Head?.Header;
        }
        else if (blockParam.BlockNumber is null)
        {
            return ResultWrapper<Address[]>.Fail("Block number is required.");
        }
        else
        {
            header = tree.FindHeader(blockParam.BlockNumber.Value);
        }

        if (header is null)
        {
            return ResultWrapper<Address[]>.Fail("Unknown block");
        }

        IXdcReleaseSpec spec = specProvider.GetXdcSpec(header.Number);

        if (header.Number < spec.SwitchBlock)
        {
            return ResultWrapper<Address[]>.Fail("Unsupported block version : V1");
        }

        Snapshot? snapshot = snapshotManager.GetSnapshotByBlockNumber(header.Number, spec);
        if (snapshot is null)
        {
            return ResultWrapper<Address[]>.Fail($"Snapshot not found for block {header.Number}");
        }

        return ResultWrapper<Address[]>.Success(snapshot.NextEpochCandidates);
    }

    public ResultWrapper<Address[]> XDPoS_getSignersAtHash(BlockParameter blockParam)
    {
        BlockHeader? header;
        if (blockParam is null || blockParam.Type == BlockParameterType.Latest)
        {
            header = tree.Head?.Header;
        }
        else if (blockParam.BlockHash is null)
        {
            return ResultWrapper<Address[]>.Fail("Block hash must be provided");
        }
        else
        {
            header = tree.FindHeader(blockParam.BlockHash);
        }
        if (header is null)
        {
            return ResultWrapper<Address[]>.Fail("Unknown block");
        }
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(header.Number);


        if (header.Number < spec.SwitchBlock)
        {
            return ResultWrapper<Address[]>.Fail("Unsupported block version : V1");
        }

        Snapshot? snapshot = snapshotManager.GetSnapshotByBlockNumber(header.Number, spec);
        if (snapshot is null)
        {
            return ResultWrapper<Address[]>.Fail($"Snapshot not found for block {header.Number}");
        }
        return ResultWrapper<Address[]>.Success(snapshot.NextEpochCandidates);
    }

    public ResultWrapper<PublicApiSnapshot> XDPoS_getSnapshot(BlockParameter blockParam)
    {
        BlockHeader? header;

        if (blockParam is null || blockParam.Type == BlockParameterType.Latest)
        {
            header = tree.Head?.Header;
        }
        else if (blockParam.BlockNumber is null)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail("Block number is required.");
        }
        else
        {
            header = tree.FindHeader(blockParam.BlockNumber.Value);
        }

        if (header is null)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail("Unknown block");
        }

        IXdcReleaseSpec spec = specProvider.GetXdcSpec(header.Number);

        if (header.Number < spec.SwitchBlock)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail("Unsupported block version : V1");
        }

        if (header is not XdcBlockHeader)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail("Header is not an XDC block header");
        }

        Snapshot? snapshot = snapshotManager.GetSnapshotByBlockNumber(header.Number, spec);
        if (snapshot is null)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail($"Snapshot not found for block {header.Number}");
        }
        return ResultWrapper<PublicApiSnapshot>.Success(snapshot.BuildRpcSnapshot());
    }

    public ResultWrapper<PublicApiSnapshot> XDPoS_getSnapshotAtHash(BlockParameter blockParam)
    {
        BlockHeader? header;
        if (blockParam is null || blockParam.Type == BlockParameterType.Latest)
        {
            header = tree.Head?.Header;
        }
        else if (blockParam.BlockHash is null)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail("Block hash must be provided");
        }
        else
        {
            header = tree.FindHeader(blockParam.BlockHash);
        }
        if (header is null)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail("Unknown block");
        }
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(header.Number);

        if (header.Number < spec.SwitchBlock)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail("Unsupported block version : V1");
        }

        if (header is not XdcBlockHeader)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail("Header is not an XDC block header");
        }

        Snapshot? snapshot = snapshotManager.GetSnapshotByBlockNumber(header.Number, spec);
        if (snapshot is null)
        {
            return ResultWrapper<PublicApiSnapshot>.Fail($"Snapshot not found for block {header.Number}");
        }
        return ResultWrapper<PublicApiSnapshot>.Success(snapshot.BuildRpcSnapshot());
    }

    public ResultWrapper<V2BlockInfo> XDPoS_getV2BlockByHash(BlockParameter blockParam)
    {
        BlockHeader? header;
        if (blockParam is null || blockParam.Type == BlockParameterType.Latest)
        {
            header = tree.Head?.Header;
        }
        else if (blockParam.BlockHash is null)
        {
            return ResultWrapper<V2BlockInfo>.Fail("Block hash must be provided");
        }
        else
        {
            header = tree.FindHeader(blockParam.BlockHash);
        }

        return header is null ?
             ResultWrapper<V2BlockInfo>.Fail("Unknown block") :
            BuildV2BlockInfo(header);
    }

    private ResultWrapper<V2BlockInfo> BuildV2BlockInfo(BlockHeader header)
    {
        if (header is null)
        {
            return ResultWrapper<V2BlockInfo>.Fail("Header cannot be null");
        }

        if (header is not XdcBlockHeader xdcHeader)
        {
            return ResultWrapper<V2BlockInfo>.Fail("Header is not an XDC block header");
        }

        if (tree.FinalizedHash is null)
        {
            return ResultWrapper<V2BlockInfo>.Success(new V2BlockInfo
            {
                Hash = header.Hash,
                Error = "can not find latest committed block from consensus"
            });
        }

        bool committed = header.Number <= tree.LastFinalizedBlockLevel && tree.IsMainChain(header);

        // Get round number from extra consensus data
        ulong round;
        if (xdcHeader.ExtraConsensusData != null)
        {
            round = xdcHeader.ExtraConsensusData.BlockRound;
        }
        else
        {
            return ResultWrapper<V2BlockInfo>.Fail($"Block {xdcHeader.Hash} does not contain consensus data (round information)");
        }

        // Encode header to RLP
        byte[] encodedBytes;
        try
        {
            encodedBytes = headerDecoder.Encode(xdcHeader);
        }
        catch (Exception ex)
        {
            return ResultWrapper<V2BlockInfo>.Fail(ex.Message);
        }

        // Build and return V2BlockInfo
        return ResultWrapper<V2BlockInfo>.Success(new V2BlockInfo
        {
            Hash = header.Hash,
            ParentHash = header.ParentHash,
            Number = (UInt256)header.Number,
            Round = round,
            Committed = committed,
            Miner = header.Beneficiary is null ? null : new Hash256(header.Beneficiary.Bytes.PadLeft(Hash256.Size)),
            Timestamp = header.Timestamp,
            EncodedRLP = Convert.ToBase64String(encodedBytes)
        });
    }

    public ResultWrapper<V2BlockInfo> XDPoS_getV2BlockByNumber(BlockParameter blockNumber)
    {
        if (!TryFindHeader(blockNumber, out BlockHeader? header, out string? error))
        {
            return ResultWrapper<V2BlockInfo>.Fail(error);
        }
        return (header is null) ?
            ResultWrapper<V2BlockInfo>.Fail("Unknown block") :
            BuildV2BlockInfo(header);
    }

    public ResultWrapper<NetworkInformation> XDPoS_networkInformation()
    {
        IXdcReleaseSpec spec = specProvider.GetXdcSpec(tree.Head?.Header?.Number ?? 0);

        NetworkInformation info = new()
        {
            NetworkId = (UInt256)specProvider.NetworkId,
            XDCValidatorAddress = spec.MasternodeVotingContract,
            RelayerRegistrationAddress = spec.RelayerRegistrationSMC ?? Address.Zero,
            XDCXListingAddress = spec.XDCXListingSMC ?? Address.Zero,
            XDCZAddress = spec.TRC21IssuerSMC ?? Address.Zero,
            LendingAddress = spec.LendingRegistrationSMC ?? Address.Zero,
            ConsensusConfigs = new XDPoSConfig
            {
                Epoch = spec.EpochLength,
                Gap = spec.Gap,
                Period = spec.MinePeriod,
                Reward = spec.Reward,
                SwitchEpoch = spec.SwitchEpoch,
                SwitchBlock = spec.SwitchBlock,
                V2Configs = spec.V2Configs
            }
        };

        return ResultWrapper<NetworkInformation>.Success(info);
    }
}
