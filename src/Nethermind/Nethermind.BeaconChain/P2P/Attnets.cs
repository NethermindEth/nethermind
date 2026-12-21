// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections;
using Nethermind.BeaconChain.P2P.Gossip;

namespace Nethermind.BeaconChain.P2P;

/// <summary>The phase0 <c>Attnets</c> bitvector: a set of the <see cref="GossipTopics.AttestationSubnetCount"/> attestation subnets.</summary>
/// <remarks>Immutable, so it can be swapped in with <see cref="Volatile"/> and read without a lock.</remarks>
public sealed record Attnets
{
    public static readonly Attnets None = new(0);

    // Subnet n is bit n, as in the SSZ encoding read as a little-endian ulong.
    private readonly ulong _subnets;

    private Attnets(ulong subnets) => _subnets = subnets;

    public bool IsEmpty => _subnets == 0;

    public bool Contains(ulong subnet) => subnet < GossipTopics.AttestationSubnetCount && (_subnets >> (int)subnet & 1) != 0;

    /// <returns>This set with <paramref name="subnet"/> added.</returns>
    public Attnets With(ulong subnet)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(subnet, GossipTopics.AttestationSubnetCount);
        return new(_subnets | 1UL << (int)subnet);
    }

    /// <returns>The SSZ encoding, as carried by the ENR <c>attnets</c> entry.</returns>
    public byte[] ToBytes()
    {
        byte[] bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, _subnets);
        return bytes;
    }

    /// <returns>The bitvector as <c>MetaData.attnets</c> holds it.</returns>
    public BitArray ToBitArray() => new(ToBytes());

    public override string ToString() => $"0x{_subnets:x16}";
}
