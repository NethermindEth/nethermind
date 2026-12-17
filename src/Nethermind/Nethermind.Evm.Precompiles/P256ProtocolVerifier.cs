// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Int256;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 <c>P256_VERIFIER</c> protocol verifier: succeeds when <c>proof</c> is a canonical P-256 signature
/// of <c>msg</c> by the public key whose address is <c>key</c>.</summary>
/// <remarks>Input <c>0x20 || 0x20 || key || msg || r || s || qx || qy</c>, 32 bytes each but the two length bytes, <c>s</c> low, <c>key</c> the left-padded
/// <c>keccak256(qx || qy)[12:]</c>; any other input fails. <inheritdoc cref="FrameTxProofVerifier" path="/remarks"/></remarks>
public sealed class P256ProtocolVerifier : IPrecompile<P256ProtocolVerifier>, IProtocolVerifier
{
    private const int InputLength = TxFrame.MinClaimLength + Eip8141Constants.P256ProofLength;
    private const int AddressOffset = 32 - Address.Size;

    private P256ProtocolVerifier() { }

    public static P256ProtocolVerifier Instance { get; } = new();

    public static Address Address => Eip8141Constants.P256VerifierAddress;

    public string Name => "P256_VERIFIER";

    /// <inheritdoc/>
    /// <remarks>No spec lists it, so no precompile cache reaches it. Not metered either: pool admission settles its
    /// claims around the meter, so a count would miss them.</remarks>
    public bool SupportsCaching => false;

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => Eip8141Constants.P256VerifierGasCost;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    /// <inheritdoc/>
    /// <remarks>Every input of another length fails alike, so all of them share the empty key.</remarks>
    public ReadOnlyMemory<byte> NormalizeInput(ReadOnlyMemory<byte> inputData) =>
        inputData.Length == InputLength ? inputData : ReadOnlyMemory<byte>.Empty;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) =>
        FrameTxProofVerifier.Run(this, inputData.Span, releaseSpec);

    /// <inheritdoc/>
    public bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof, in ValueHash256 proofDigest, IReleaseSpec spec)
    {
        if (key.Length != Hash256.Size || msg.Length != Hash256.Size || proof.Length != Eip8141Constants.P256ProofLength) return false;
        if (ZkEvmFlag.IsActive) return VerifySignature(key, msg, proof, spec);

        ValueHash256 claimKey = FrameTxProofVerifier.ClaimKey(default, key, msg, in proofDigest);
        if (Verified.Claims.Get(in claimKey)) return true;
        if (!VerifySignature(key, msg, proof, spec)) return false;

        Verified.Claims.Set(in claimKey);
        return true;
    }

    private static bool VerifySignature(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof, IReleaseSpec spec)
    {
        // P256VERIFY accepts a high s, so the low-s rule that gives each signature one encoding is checked here.
        UInt256 r = new(proof[..32], isBigEndian: true);
        UInt256 s = new(proof[32..64], isBigEndian: true);
        if (r.IsZero || r >= SecP256r1Curve.N || s.IsZero || s > SecP256r1Curve.HalfN) return false;

        if (!key[..AddressOffset].IsZero()
            || !ValueKeccak.Compute(proof[64..]).Bytes[12..].SequenceEqual(key[AddressOffset..])) return false;

        // P256VERIFY's input is msg || r || s || qx || qy, and it takes memory, so the claim is assembled in a rented buffer.
        using ArrayPoolSpan<byte> input = new(Hash256.Size + Eip8141Constants.P256ProofLength);
        Span<byte> span = input;
        msg.CopyTo(span);
        proof.CopyTo(span[Hash256.Size..]);
        Result<byte[]> verified = SecP256r1Precompile.Instance.Run(input.AsReadOnlyMemory(), spec);
        return verified && verified.Data is { Length: > 0 };
    }

    // Nested so the zkEVM guest, which never reaches it, allocates and links none of it.
    private static class Verified
    {
        public static readonly AssociativeKeyCache<ValueHash256> Claims = new(1 << 15);
    }
}
