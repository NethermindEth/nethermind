// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

/// <summary>The exact conditional manager context for a native settlement and its later inclusion check.</summary>
/// <remarks>Local profile/deployment authentication and on-chain context equality remain required before proof acceptance.</remarks>
internal sealed class NativeOfflineContext
{
    private readonly NativeOfflineProfile.Inputs _profile;
    private readonly byte[] _customData;

    internal NativeEvidenceAnchor Anchor { get; }
    internal ulong Selector => Anchor.Selector;
    internal ulong RollupId { get; }
    internal ValueHash256 AcceptedL2BlockHash { get; }
    internal ReadOnlySpan<byte> CustomData => _customData;

    internal NativeOfflineContext(in NativeOfflineProfile.Inputs profile,
        Address registry, Address manager, ulong rollupId, in ValueHash256 acceptedL2BlockHash,
        in NativeEvidenceAnchor anchor, NativeL1Header endpoint)
    {
        _profile = profile;
        NativeOfflineProfile.Validate(in _profile, _profile.L1ChainId);
        if (registry == Address.Zero || manager == Address.Zero || rollupId == 0 || acceptedL2BlockHash == default ||
            anchor.Hash == default || anchor.Number == ulong.MaxValue || endpoint.Number != anchor.Number || endpoint.Hash != anchor.Hash ||
            (anchor.TargetTimestamp is { } target ? target <= endpoint.Timestamp : anchor.Number == 0))
            throw NativeL1Header.Invalid("invalid offline deployment, accepted block or anchor");
        Anchor = anchor;
        RollupId = rollupId;
        AcceptedL2BlockHash = acceptedL2BlockHash;
        _customData = new L1PostingTarget(anchor.TargetTimestamp ?? 0, new Hash256(anchor.Hash)).CustomData();
    }

    internal NativeLiveSource LiveSource()
    {
        if (Anchor.TargetTimestamp is null || _profile.L2ChainId > ulong.MaxValue)
            throw NativeL1Header.Invalid("historical context or unsupported chain ID cannot authorize native cross-chain actions");
        return new NativeLiveSource((ulong)_profile.L2ChainId, Anchor.Hash);
    }

    internal void ValidateInclusion(NativeL1Header inclusion)
    {
        if (Anchor.TargetTimestamp is { } timestamp)
        {
            if (inclusion.Number != Anchor.Number + 1 || inclusion.ParentHash != Anchor.Hash || inclusion.Timestamp != timestamp)
                throw NativeL1Header.Invalid("actual-parent inclusion mismatch");
        }
        else if (inclusion.Number <= Anchor.Number || inclusion.Number - Anchor.Number > 256)
            throw NativeL1Header.Invalid("historical inclusion anchor unavailable");
    }
}
