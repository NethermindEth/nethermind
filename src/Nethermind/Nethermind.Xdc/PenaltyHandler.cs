// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Xdc.Spec;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Nethermind.Xdc;

internal class PenaltyHandler(IBlockTree tree, ISpecProvider specProvider, IEpochSwitchManager epochSwitchManager, ISigningTxCache signingTxCache) : IPenaltyHandler
{
    private readonly EthereumEcdsa _ethereumEcdsa = new(specProvider.ChainId);

    public Address[] GetPenalties(XdcBlockHeader header) => epochSwitchManager.GetEpochSwitchInfo(header)?.Penalties ?? [];

    /// <summary>
    /// Returns the penalties recorded at the epoch switches of the epoch of <paramref name="currentHash"/> and the
    /// <paramref name="epochs"/> - 1 epochs before it, newest first.
    /// </summary>
    /// <remarks>
    /// Walks back across epoch switch headers from <paramref name="currentHash"/> rather than searching from the chain
    /// head, so the result does not depend on how far the head is from the block being validated. It reads only
    /// headers, so epochs below a fast sync pivot, which have no snapshot, still count. An epoch whose rounds were all
    /// missed has no switch block and yields no penalties, as in XDPoSChain's <c>GetPreviousPenaltyByHash</c>. The
    /// sequence ends early when the walk reaches an epoch it cannot look past, for which XDPoSChain also returns no
    /// penalties.
    /// </remarks>
    private IEnumerable<ImmutableArray<Address>> GetPreviousPenalties(Hash256 currentHash, IXdcReleaseSpec spec, ulong epochs)
    {
        if (tree.FindHeader(currentHash) is not XdcBlockHeader header
            || epochSwitchManager.FindEpochSwitchHeader(header) is not { } epochSwitchHeader)
            yield break;

        ulong currentEpoch = GetEpochNumber(epochSwitchHeader, spec);
        ulong epochNumber = currentEpoch;
        for (ulong i = 0; i < epochs && i <= currentEpoch; i++)
        {
            ulong targetEpoch = currentEpoch - i;
            while (epochNumber > targetEpoch)
            {
                if (epochSwitchHeader.Number <= spec.SwitchBlock
                    || tree.FindHeader(epochSwitchHeader.ParentHash!, epochSwitchHeader.Number - 1) is not XdcBlockHeader switchParent
                    || epochSwitchManager.FindEpochSwitchHeader(switchParent) is not { } previousEpochSwitchHeader)
                    yield break;

                epochSwitchHeader = previousEpochSwitchHeader;
                epochNumber = GetEpochNumber(epochSwitchHeader, spec);
            }

            yield return epochNumber == targetEpoch && epochSwitchHeader.PenaltiesAddress is { } penalties ? penalties : [];
        }
    }

    private static ulong GetEpochNumber(XdcBlockHeader epochSwitchHeader, IXdcReleaseSpec spec) =>
        spec.SwitchEpoch + (epochSwitchHeader.ExtraConsensusData?.BlockRound ?? 0) / spec.EpochLength;

    public Address[] HandlePenalties(ulong number, Hash256 parentHash, Address[] candidates)
    {
        List<Hash256> listBlockHash = [parentHash];
        Dictionary<Address, ulong> minerStatistics = [];

        // Walk down to (but not past) block 1; block 0 is genesis and never an epoch switch body block.
        ulong parentNumber = number - 1;
        Hash256 currentHash = parentHash;
        while (parentNumber > 0)
        {
            XdcBlockHeader? parentHeader = (XdcBlockHeader?)tree.FindHeader(currentHash, parentNumber);
            if (parentHeader is null) return [];

            bool isEpochSwitch = epochSwitchManager.IsEpochSwitchAtBlock(parentHeader);
            if (isEpochSwitch)
                break;

            Address miner = parentHeader.Beneficiary!;
            minerStatistics[miner] = minerStatistics.TryGetValue(miner, out ulong count) ? count + 1 : 1;

            parentNumber--;
            currentHash = parentHeader.ParentHash!;
            listBlockHash.Add(currentHash);
        }

        XdcBlockHeader? header = (XdcBlockHeader?)tree.FindHeader(parentHash, number - 1);
        // The V2 config follows the parent's round, while the penalty upgrade is active from the new block's number.
        IXdcReleaseSpec currentSpec = specProvider.GetXdcSpec(number, header!.ExtraConsensusData?.BlockRound ?? 0);
        Address[] preMasternodes = epochSwitchManager.GetEpochSwitchInfo(parentHash)!.Masternodes;
        HashSet<Address> penalties = [];

        ulong minMinerBlockPerEpoch = currentSpec.IsTipUpgradePenaltyEnabled
            ? currentSpec.MinimumMinerBlockPerEpoch
            : XdcConstants.MinimumMinerBlockPerEpoch;

        foreach ((Address miner, ulong total) in minerStatistics)
        {
            if (total < minMinerBlockPerEpoch)
                penalties.Add(miner);
        }
        penalties.UnionWith(
            preMasternodes.Except(minerStatistics.Keys)
        );

        if (!currentSpec.IsTipUpgradePenaltyEnabled)
        {
            ulong comebackHeight = XdcConstants.LimitPenaltyEpochV2 * currentSpec.EpochLength + currentSpec.SwitchBlock;
            if (number > comebackHeight)
            {
                ImmutableArray<Address> prevPenalties = GetPreviousPenalties(parentHash, currentSpec, 1).FirstOrDefault([]);
                HashSet<Address> penComebacks = prevPenalties.Intersect(candidates).ToHashSet();

                HashSet<Hash256> blockHashes = [];
                int startRange = (int)Math.Min(currentSpec.RangeReturnSigner, (ulong)listBlockHash.Count) - 1;

                for (int i = startRange; i >= 0; i--)
                {
                    if (penComebacks.Count == 0)
                        break;

                    ulong blockNumber = number - (ulong)i - 1;
                    Hash256 blockHash = listBlockHash[i];

                    if (blockNumber % currentSpec.MergeSignRange == 0)
                        blockHashes.Add(blockHash);

                    Transaction[] signingTxs = signingTxCache.GetSigningTransactions(blockHash, blockNumber, currentSpec);
                    foreach (Transaction tx in signingTxs)
                    {
                        Hash256 signedBlockHash = new(tx.Data.Span[^32..]);
                        tx.SenderAddress ??= _ethereumEcdsa.RecoverAddress(tx);
                        Address fromSigner = tx.SenderAddress!;

                        if (blockHashes.Contains(signedBlockHash))
                            penComebacks.Remove(fromSigner);
                    }
                }

                penalties.UnionWith(penComebacks);
            }
        }
        else
        {
            // LimitPenaltyEpoch of 0 is treated as 1 to avoid division/multiplication by zero.
            ulong limitPenaltyEpoch = currentSpec.LimitPenaltyEpoch > 0 ? currentSpec.LimitPenaltyEpoch : 1;
            ulong comebackHeight = limitPenaltyEpoch * currentSpec.EpochLength + currentSpec.SwitchBlock;
            if (number > comebackHeight)
            {
                Dictionary<Address, ulong> penaltyParolees = [];
                ImmutableArray<Address> lastPenalty = [];

                bool isLastEpoch = true;
                foreach (ImmutableArray<Address> previousPenalties in GetPreviousPenalties(parentHash, currentSpec, limitPenaltyEpoch))
                {
                    foreach (Address previousPenalty in previousPenalties)
                    {
                        penaltyParolees[previousPenalty] = penaltyParolees.TryGetValue(previousPenalty, out ulong count)
                            ? count + 1
                            : 1;
                    }

                    if (isLastEpoch) lastPenalty = previousPenalties;
                    isLastEpoch = false;
                }

                HashSet<Hash256> blockHashes = [];
                Dictionary<Address, ulong> txSignerMap = [];
                // Repeated signatures of one block must not add up to the parole threshold.
                HashSet<(Address Signer, Hash256 SignedBlock)> countedSignatures = [];
                int startRange = (int)Math.Min(currentSpec.EpochLength, (ulong)listBlockHash.Count) - 1;

                for (int i = startRange; i >= 0; i--)
                {
                    ulong blockNumber = number - (ulong)i - 1;
                    Hash256 blockHash = listBlockHash[i];

                    if (blockNumber % currentSpec.MergeSignRange == 0)
                        blockHashes.Add(blockHash);

                    Transaction[] signingTxs = signingTxCache.GetSigningTransactions(blockHash, blockNumber, currentSpec);
                    foreach (Transaction tx in signingTxs)
                    {
                        Hash256 signedBlockHash = new(tx.Data.Span[^32..]);
                        tx.SenderAddress ??= _ethereumEcdsa.RecoverAddress(tx);
                        Address fromSigner = tx.SenderAddress!;
                        if (blockHashes.Contains(signedBlockHash) && countedSignatures.Add((fromSigner, signedBlockHash)))
                        {
                            txSignerMap[fromSigner] = txSignerMap.TryGetValue(fromSigner, out ulong count) ? count + 1 : 1;
                        }
                    }
                }

                foreach (Address penalty in lastPenalty)
                {
                    penaltyParolees.TryGetValue(penalty, out ulong epochs);
                    if (epochs == limitPenaltyEpoch)
                    {
                        txSignerMap.TryGetValue(penalty, out ulong signedCount);
                        if (signedCount >= currentSpec.MinimumSigningTx)
                            continue;
                    }
                    penalties.Add(penalty);
                }
            }
        }

        return penalties.ToArray();
    }
}
