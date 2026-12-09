// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Int256;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 <c>SECP256K1_VERIFIER</c> protocol verifier: succeeds when <c>proof</c> is a canonical secp256k1
/// signature of <c>msg</c> by the address <c>key</c>.</summary>
/// <remarks>Input <c>key (32) || msg (32) || v (1) || r (32) || s (32)</c>, <c>v</c> the 0/1 recovery id and <c>s</c> low
/// per EIP-2; any other input fails. <inheritdoc cref="FrameTxProofVerifier" path="/remarks"/></remarks>
public sealed class Secp256k1ProtocolVerifier : IPrecompile<Secp256k1ProtocolVerifier>
{
    private const int InputLength = 2 * 32 + Eip8141Constants.Secp256k1ProofLength;
    private const int KeyPadding = 32 - Address.Size;
    private const int EcRecoverInputLength = 128;

    private Secp256k1ProtocolVerifier() { }

    public static Secp256k1ProtocolVerifier Instance { get; } = new();

    public static Address Address => Eip8141Constants.Secp256k1VerifierAddress;

    public string Name => "SECP256K1_VERIFIER";

    /// <inheritdoc/>
    /// <remarks>No spec lists it, so no precompile cache reaches it. Not metered either: pool admission and recovered
    /// signers settle its claims around the meter, so a count would miss them.</remarks>
    public bool SupportsCaching => false;

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => Eip8141Constants.Secp256k1VerifierGasCost;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    /// <inheritdoc/>
    /// <remarks>Every input of another length fails alike, so all of them share the empty key.</remarks>
    public ReadOnlyMemory<byte> NormalizeInput(ReadOnlyMemory<byte> inputData) =>
        inputData.Length == InputLength ? inputData : ReadOnlyMemory<byte>.Empty;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) =>
        Verify(inputData.Span, releaseSpec) ? Array.Empty<byte>() : Errors.Failed;

    private static bool Verify(ReadOnlySpan<byte> input, IReleaseSpec releaseSpec)
    {
        if (input.Length != InputLength) return false;

        ReadOnlySpan<byte> proof = input[64..];
        UInt256 r = new(proof[1..33], isBigEndian: true);
        UInt256 s = new(proof[33..65], isBigEndian: true);
        if (proof[0] > 1 || r.IsZero || r >= SecP256k1Curve.N || s.IsZero || s > SecP256k1Curve.HalfN) return false;

        // The guest has no pool to warm the sender cache, so it links none of it.
        return ZkEvmFlag.IsActive ? RecoversKey(input, releaseSpec) : RecoversKeyCached(input);
    }

    private static bool RecoversKey(ReadOnlySpan<byte> input, IReleaseSpec releaseSpec)
    {
        ReadOnlySpan<byte> proof = input[64..];

        // ecrecover's input is msg || v || r || s, with v the 27/28 form as a word.
        byte[] recoverInput = new byte[EcRecoverInputLength];
        input[32..64].CopyTo(recoverInput);
        recoverInput[63] = (byte)(proof[0] + Signature.VOffset);
        proof[1..].CopyTo(recoverInput.AsSpan(64));

        // The address comes back left-padded to a word, as the key holds it.
        Result<byte[]> recovered = ECRecoverPrecompile.Instance.Run(recoverInput, releaseSpec);
        return recovered && recovered.Data is { Length: 32 } signer && signer.AsSpan().SequenceEqual(input[..32]);
    }

    /// <remarks>Shares the sender cache, so a proof verified on admission is not recovered again on import.</remarks>
    private static bool RecoversKeyCached(ReadOnlySpan<byte> input)
    {
        if (input[..KeyPadding].IndexOfAnyExcept((byte)0) >= 0) return false;

        ReadOnlySpan<byte> proof = input[64..];
        Address? signer = Cached.Ecdsa.RecoverAddressCached(proof[1..], proof[0], new ValueHash256(input[32..64]));
        return signer is not null && signer.Bytes.SequenceEqual(input[KeyPadding..32]);
    }

    // Nested so the zkEVM guest allocates and links none of it.
    private static class Cached
    {
        // Recovery over an explicit digest is chain-agnostic.
        public static readonly EthereumEcdsa Ecdsa = new(0);
    }
}
