// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

/// <summary>The manager's native network profile inputs.</summary>
/// <remarks>Validation does not establish that profile fields match locally authenticated genesis and L1 rules.</remarks>
internal static class NativeOfflineProfile
{
    internal static void Validate(in Inputs input, in UInt256 l1ChainId)
    {
        if (input.HistoryCodeHash != NativeProxyHistory.RuntimeHash)
            throw new ArgumentException("Network profile history runtime differs from validation version 7.");
        if (input.L1ChainId.IsZero || input.L1ChainId != l1ChainId || input.L2ChainId.IsZero || input.GenesisHash == default ||
            input.L1ConfigHash == default ||
            input.FeeCollector == Address.Zero || input.FeeCollector == Address.SystemUser || input.FeeCollector == EezConstants.RollupXEezl2Address)
            throw new ArgumentException("Invalid native offline network profile.");
        _ = new NativeHistorySchedule(input.GenesisTimestamp, input.BlockInterval, input.SyncInterval, input.UpdateOffset);
    }

    internal readonly record struct Inputs(UInt256 L1ChainId, UInt256 L2ChainId, ValueHash256 GenesisHash, ulong GenesisTimestamp,
        ulong BlockInterval, uint SyncInterval, uint UpdateOffset, ValueHash256 L1ConfigHash, ValueHash256 HistoryCodeHash, Address FeeCollector);
}
