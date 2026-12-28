// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.ComponentModel;
using Nethermind.Core.Attributes;

namespace Nethermind.Xdc;

public static class Metrics
{
    [CounterMetric]
    [Description("The number of XDC votes not cast because the highest voted round could not be read or stored.")]
    public static long VotesSkippedVotedRoundUnavailable { get; set; }
}
