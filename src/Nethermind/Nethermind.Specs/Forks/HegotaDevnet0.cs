// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>
/// The hegota-devnet-0 execution layer set: EIP-8141 frame transactions with PROOF frames, EIP-8298 SETCODEFROM,
/// EIP-8151 restricted ecRecover and EIP-8483 post-quantum registration requests, on top of Amsterdam.
/// </summary>
/// <remarks>
/// Like the prototype labels, <c>hegotaDevnet0Time</c> schedules only the EIPs this class adds; EIP-8141 comes
/// from <see cref="Eip8141Prototype"/>.
/// </remarks>
public class HegotaDevnet0() : NamedReleaseSpec<HegotaDevnet0>(Eip8141Prototype.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "HegotaDevnet0";
        spec.IsEip8298Enabled = true;
        spec.IsEip8151Enabled = true;
        spec.IsEip8483Enabled = true;
    }
}
