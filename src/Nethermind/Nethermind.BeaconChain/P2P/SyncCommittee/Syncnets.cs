// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.P2P.SyncCommittee;

/// <summary>The altair <c>syncnets</c> bitvector: a set of the <see cref="SyncCommitteeContribution.SubnetCount"/> sync committee subnets.</summary>
/// <remarks>Immutable, as <see cref="Attnets"/>.</remarks>
public sealed record Syncnets
{
    public static readonly Syncnets None = new(0);

    // Subnet n is bit n, as in the SSZ encoding.
    private readonly byte _subnets;

    private Syncnets(byte subnets) => _subnets = subnets;

    public bool IsEmpty => _subnets == 0;

    /// <returns>This set with <paramref name="subnet"/> added.</returns>
    public Syncnets With(ulong subnet)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(subnet, (ulong)SyncCommitteeContribution.SubnetCount);
        return new((byte)(_subnets | 1 << (int)subnet));
    }

    /// <returns>The SSZ encoding, one byte, as carried by the ENR <c>syncnets</c> entry.</returns>
    public byte[] ToBytes() => [_subnets];

    /// <returns>The bitvector as <c>MetaData.syncnets</c> holds it.</returns>
    public BitArray ToBitArray() => new(ToBytes()) { Length = SyncCommitteeContribution.SubnetCount };

    public override string ToString() => $"0x{_subnets:x}";
}
