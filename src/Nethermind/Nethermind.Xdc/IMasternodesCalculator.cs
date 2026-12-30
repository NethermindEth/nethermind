// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc;

public interface IMasternodesCalculator
{
    /// <summary>Calculates the masternodes and penalized nodes of the epoch that starts at <paramref name="blockNumber"/>.</summary>
    /// <returns>The masternodes and penalties, or <c>null</c> when the gap snapshot they derive from is not available.</returns>
    (Address[] Masternodes, Address[] PenalizedNodes)? CalculateNextEpochMasternodes(ulong blockNumber, Hash256 parentHash, IXdcReleaseSpec spec);
}
