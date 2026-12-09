// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Int256;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 <c>P256_VERIFIER</c> protocol verifier: succeeds when <c>proof</c> is a canonical P-256 signature
/// of <c>msg</c> by the public key whose address is <c>key</c>.</summary>
/// <remarks>Input <c>key || msg || r || s || qx || qy</c>, 32 bytes each, <c>s</c> low, <c>key</c> the left-padded
/// <c>keccak256(qx || qy)[12:]</c>; any other input fails. <inheritdoc cref="FrameTxProofVerifier" path="/remarks"/></remarks>
public sealed class P256ProtocolVerifier : IPrecompile<P256ProtocolVerifier>
{
    private const int InputLength = 2 * 32 + Eip8141Constants.P256ProofLength;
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
        VerifyCached(inputData, releaseSpec) ? Array.Empty<byte>() : Errors.Failed;

    private static bool VerifyCached(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
    {
        if (ZkEvmFlag.IsActive || inputData.Length != InputLength) return Verify(inputData, releaseSpec);
        if (Verified.Inputs.Contains(inputData.Span, out ValueHash256 key)) return true;
        if (!Verify(inputData, releaseSpec)) return false;

        Verified.Inputs.Add(in key);
        return true;
    }

    private static bool Verify(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
    {
        ReadOnlySpan<byte> input = inputData.Span;
        if (input.Length != InputLength) return false;

        // P256VERIFY accepts a high s, so the low-s rule that gives each signature one encoding is checked here.
        UInt256 r = new(input[64..96], isBigEndian: true);
        UInt256 s = new(input[96..128], isBigEndian: true);
        if (r.IsZero || r >= SecP256r1Curve.N || s.IsZero || s > SecP256r1Curve.HalfN) return false;

        if (!input[..AddressOffset].IsZero()
            || !ValueKeccak.Compute(input[128..]).Bytes[12..].SequenceEqual(input[AddressOffset..32])) return false;

        // P256VERIFY's input is msg || r || s || qx || qy: this input past the key.
        Result<byte[]> verified = SecP256r1Precompile.Instance.Run(inputData[32..], releaseSpec);
        return verified && verified.Data is { Length: > 0 };
    }

    // Nested so the zkEVM guest, which never reaches it, allocates and links none of it.
    private static class Verified
    {
        public static readonly VerifiedInputCache Inputs = new(1 << 15);
    }
}
