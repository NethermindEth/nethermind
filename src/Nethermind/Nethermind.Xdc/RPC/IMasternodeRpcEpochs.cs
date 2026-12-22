// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc.RPC;

/// <summary>
/// Maps the epoch numbers the masternode RPC methods take and report to the epochs whose checkpoints they read.
/// </summary>
/// <remarks>
/// Checkpoint epochs are numbered as <see cref="IEpochSwitchManager.GetBlockByEpochNumber"/> expects them.
/// </remarks>
internal interface IMasternodeRpcEpochs
{
    /// <summary>Returns the checkpoint epoch that <paramref name="header"/> belongs to.</summary>
    ulong GetEpochNumber(XdcBlockHeader header, IXdcReleaseSpec spec);

    /// <summary>Resolves a requested epoch against the chain head.</summary>
    /// <param name="requestedEpoch">The requested epoch, or <see langword="null"/> for the latest one.</param>
    /// <param name="head">The chain head.</param>
    /// <param name="spec">The release spec at <paramref name="head"/>.</param>
    MasternodeRpcEpoch Resolve(ulong? requestedEpoch, XdcBlockHeader head, IXdcReleaseSpec spec);

    /// <summary>The number of checkpoints before the resolved one whose penalties also mark a candidate as slashed.</summary>
    ulong PenaltyEpochLookback { get; }
}

/// <param name="Reported">The epoch number reported back to the caller.</param>
/// <param name="Checkpoint">The epoch whose checkpoint is read for it.</param>
internal readonly record struct MasternodeRpcEpoch(ulong Reported, ulong Checkpoint);

/// <summary>Numbers epochs by round, as XDPoS 2.0 does on XDC mainnet and Apothem.</summary>
internal sealed class MasternodeRpcEpochs : IMasternodeRpcEpochs
{
    /// <summary>Returns the epoch of <paramref name="header"/> numbered by round.</summary>
    public static ulong GetRoundEpochNumber(XdcBlockHeader header, IXdcReleaseSpec spec) =>
        spec.SwitchEpoch + (header.ExtraConsensusData?.BlockRound ?? 0) / spec.EpochLength;

    public ulong GetEpochNumber(XdcBlockHeader header, IXdcReleaseSpec spec) => GetRoundEpochNumber(header, spec);

    public MasternodeRpcEpoch Resolve(ulong? requestedEpoch, XdcBlockHeader head, IXdcReleaseSpec spec)
    {
        ulong epoch = requestedEpoch ?? GetEpochNumber(head, spec);
        return new MasternodeRpcEpoch(epoch, epoch);
    }

    public ulong PenaltyEpochLookback => XdcConstants.PenaltyEpochLookback;
}

/// <summary>Numbers epochs by block, as XDC subnets do.</summary>
/// <remarks>
/// Follows <c>GetPreviousCheckpointFromEpoch</c> of XDC-Subnet: an explicit epoch <c>N</c> reads the checkpoint at
/// block <c>(N - 1) * EpochLength</c>, and block 0 for <c>N &lt; 2</c>. The latest epoch reads the checkpoint at or
/// below the head and is reported as the head's block number divided by the epoch length, rounded up, so a head
/// sitting on a checkpoint reports the epoch that a later explicit request maps to the previous checkpoint.
/// Only the resolved checkpoint's own penalties count, as XDC-Subnet reads no earlier checkpoints.
/// </remarks>
internal sealed class SubnetMasternodeRpcEpochs : IMasternodeRpcEpochs
{
    public ulong GetEpochNumber(XdcBlockHeader header, IXdcReleaseSpec spec) => header.Number / spec.EpochLength;

    public MasternodeRpcEpoch Resolve(ulong? requestedEpoch, XdcBlockHeader head, IXdcReleaseSpec spec)
    {
        if (requestedEpoch is ulong epoch)
        {
            return new MasternodeRpcEpoch(epoch, epoch < 2 ? 0 : epoch - 1);
        }

        ulong checkpointEpoch = GetEpochNumber(head, spec);
        return new MasternodeRpcEpoch(head.Number % spec.EpochLength == 0 ? checkpointEpoch : checkpointEpoch + 1, checkpointEpoch);
    }

    public ulong PenaltyEpochLookback => 0;
}
