// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.BeaconChain.Spec;

/// <summary>The 4-byte p2p fork digest of an epoch.</summary>
/// <remarks>
/// <see cref="Compute"/> implements <c>compute_fork_digest</c> including the EIP-7892 (Fulu) extension: from the Fulu
/// fork onward, the base digest is XOR-masked with the first 4 bytes of
/// <c>sha256(uint64_le(blob_params.epoch) ++ uint64_le(blob_params.max_blobs_per_block))</c>,
/// so blob-parameter-only forks rotate the digest without a fork version bump.
/// </remarks>
public readonly record struct ForkDigest
{
    internal const int Length = 4;

    private readonly uint _value;

    /// <exception cref="ArgumentException"><paramref name="bytes"/> is not 4 bytes long.</exception>
    public ForkDigest(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Length)
        {
            throw new ArgumentException($"Fork digest must be {Length} bytes.", nameof(bytes));
        }

        _value = BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    public static ForkDigest Compute(BeaconChainSpec spec, ulong epoch)
    {
        Hash256 forkDataRoot = Domains.ComputeForkDataRoot(spec.VersionForEpoch(epoch), spec.GenesisValidatorsRoot);
        Span<byte> digest = stackalloc byte[Length];
        forkDataRoot.Bytes[..Length].CopyTo(digest);

        if (spec.GetBlobParameters(epoch) is not { } blobParameters)
        {
            return new ForkDigest(digest);
        }

        Span<byte> input = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(input, blobParameters.Epoch);
        BinaryPrimitives.WriteUInt64LittleEndian(input[8..], blobParameters.MaxBlobsPerBlock);
        Span<byte> mask = stackalloc byte[32];
        ThreadSha256.HashData(input, mask);

        for (int i = 0; i < digest.Length; i++)
        {
            digest[i] ^= mask[i];
        }

        return new ForkDigest(digest);
    }

    /// <summary>The digest's bytes as sent on the wire.</summary>
    public byte[] ToArray()
    {
        byte[] bytes = new byte[Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, _value);
        return bytes;
    }

    /// <summary>The digest as 8 lowercase hex digits without a prefix, as gossip topic names spell it.</summary>
    public override string ToString() => _value.ToString("x8");
}
