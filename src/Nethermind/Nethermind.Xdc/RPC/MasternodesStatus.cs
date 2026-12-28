// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Xdc.RPC;

/// <remarks>
/// Before the per-role reward tiers are active, the protector and observer fields are absent and the whole standby
/// pool is reported as standby. Once they are active, each of the protector, observer and standby pairs is present
/// only when that tier has nodes, as in XDPoSChain.
/// </remarks>
public class MasternodesStatus
{
    public ulong Epoch { get; set; }
    public ulong Number { get; set; }
    public UInt256 Round { get; set; }
    public int MasternodesLen { get; set; }
    public Address[]? Masternodes { get; set; }
    public int PenaltyLen { get; set; }
    public Address[]? Penalty { get; set; }
    public int? ProtectorLen { get; set; }
    public Address[]? Protectornodes { get; set; }
    public int? ObserverLen { get; set; }
    public Address[]? Observernodes { get; set; }
    public int? StandbynodesLen { get; set; }
    public Address[]? Standbynodes { get; set; }
}
