// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc.Contracts;

public class MintedRecordContract : IMintedRecordContract
{
    private static readonly Address MintedRecordAddress = Address.FromNumber(0x9a);
    private static readonly UInt256 MintedRecordOnsetEpochSlot = UInt256.One;
    private static readonly UInt256 MintedRecordOnsetBlockSlot = (UInt256)2;
    private static readonly UInt256 MintedRecordPostMintedBase = UInt256.Parse("0x0100000000000000000000000000000000000000000000000000000000000000");
    private static readonly UInt256 MintedRecordPostBurnedBase = UInt256.Parse("0x0200000000000000000000000000000000000000000000000000000000000000");
    private static readonly UInt256 MintedRecordPostRewardBlockBase = UInt256.Parse("0x0300000000000000000000000000000000000000000000000000000000000000");

    public void UpdateAccounting(
        ITransactionProcessor transactionProcessor,
        XdcBlockHeader header,
        XdcBlockHeader? parent,
        IXdcReleaseSpec spec,
        UInt256 mintedInEpoch,
        UInt256 burnedInEpoch)
    {
        XdcTransactionProcessor xdcTransactionProcessor = (XdcTransactionProcessor)transactionProcessor;
        IWorldState worldState = xdcTransactionProcessor.RewardWorldState;
        UInt256 epochNumber = spec.SwitchEpoch + (header.ExtraConsensusData?.BlockRound ?? 0) / spec.EpochLength;
        UInt256 blockNumber = (UInt256)header.Number;

        worldState.CreateAccountIfNotExists(MintedRecordAddress, UInt256.Zero);

        UInt256 totalMinted = UInt256.Zero;
        UInt256 totalBurned = UInt256.Zero;
        UInt256 nonce = worldState.GetNonce(MintedRecordAddress);

        if (nonce.IsZero)
        {
            WriteStorage(worldState, MintedRecordOnsetEpochSlot, epochNumber);
            WriteStorage(worldState, MintedRecordOnsetBlockSlot, blockNumber);
        }
        else
        {
            // Rounds increase along a chain, so no epoch above the parent's holds totals yet, and no epoch below the
            // onset epoch was ever booked. Bounding the walk on both sides gives the reference's result without
            // walking the empty epochs of a crafted round, which a trace replay of a block it does not validate can reach.
            ulong? parentRound = parent?.ExtraConsensusData?.BlockRound ?? header.ExtraConsensusData?.QuorumCert?.ProposedBlockInfo.Round;
            UInt256 epochNumberIter = parentRound is { } round
                ? UInt256.Min(epochNumber, (UInt256)spec.SwitchEpoch + round / spec.EpochLength + UInt256.One)
                : epochNumber;
            UInt256 onsetEpoch = ReadStorage(worldState, MintedRecordOnsetEpochSlot);
            while (epochNumberIter > onsetEpoch)
            {
                epochNumberIter -= UInt256.One;
                totalMinted = ReadStorage(worldState, MintedRecordPostMintedBase + epochNumberIter);
                totalBurned = ReadStorage(worldState, MintedRecordPostBurnedBase + epochNumberIter);
                if (!totalMinted.IsZero || !totalBurned.IsZero ||
                    !ReadStorage(worldState, MintedRecordPostRewardBlockBase + epochNumberIter).IsZero)
                {
                    break;
                }
            }
        }

        totalMinted = AddSaturating(totalMinted, mintedInEpoch);
        totalBurned = AddSaturating(totalBurned, burnedInEpoch);
        WriteStorage(worldState, MintedRecordPostMintedBase + epochNumber, totalMinted);
        WriteStorage(worldState, MintedRecordPostBurnedBase + epochNumber, totalBurned);
        WriteStorage(worldState, MintedRecordPostRewardBlockBase + epochNumber, blockNumber);
        worldState.IncrementNonce(MintedRecordAddress, 1UL, out _);
    }

    public bool TryGetOnsetEpoch(IWorldState worldState, out UInt256 onsetEpoch)
    {
        // The accounting account's nonce is bumped on every update, so a zero nonce means the upgrade never ran.
        if (worldState.GetNonce(MintedRecordAddress) == 0)
        {
            onsetEpoch = UInt256.Zero;
            return false;
        }

        onsetEpoch = ReadStorage(worldState, MintedRecordOnsetEpochSlot);
        return true;
    }

    public MintedRecordAccounting GetEpochAccounting(IWorldState worldState, UInt256 epoch) => new(
        ReadStorage(worldState, MintedRecordPostMintedBase + epoch),
        ReadStorage(worldState, MintedRecordPostBurnedBase + epoch),
        ReadStorage(worldState, MintedRecordPostRewardBlockBase + epoch));

    private static UInt256 ReadStorage(IWorldState worldState, in UInt256 slot)
    {
        worldState.Get(new StorageCell(MintedRecordAddress, slot), out UInt256 value);
        return value;
    }

    private static void WriteStorage(IWorldState worldState, UInt256 slot, in UInt256 value) =>
        worldState.Set(new StorageCell(MintedRecordAddress, slot), in value);

    private static UInt256 AddSaturating(UInt256 left, UInt256 right) =>
        UInt256.AddOverflow(left, right, out UInt256 result) ? UInt256.MaxValue : result;
}
