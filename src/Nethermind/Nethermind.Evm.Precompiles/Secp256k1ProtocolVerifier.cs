// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 <c>SECP256K1_VERIFIER</c> protocol verifier: succeeds when <c>proof</c> is a canonical secp256k1
/// signature of <c>msg</c> by the address <c>key</c>.</summary>
/// <remarks>Input <c>0x20 || 0x20 || key (32) || msg (32) || v (1) || r (32) || s (32)</c>, <c>v</c> the 0/1 recovery id and <c>s</c> low
/// per EIP-2; any other input fails. <inheritdoc cref="FrameTxProofVerifier" path="/remarks"/></remarks>
public sealed class Secp256k1ProtocolVerifier : IPrecompile<Secp256k1ProtocolVerifier>, IProtocolVerifier
{
    private const int InputLength = TxFrame.MinClaimLength + Eip8141Constants.Secp256k1ProofLength;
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
        FrameTxProofVerifier.Run(this, inputData.Span, releaseSpec);

    /// <inheritdoc/>
    /// <remarks>Needs no <paramref name="proofDigest"/>: the sender cache it shares is keyed by the signature itself.</remarks>
    public bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof, in ValueHash256 proofDigest, IReleaseSpec spec)
    {
        if (key.Length != Hash256.Size || msg.Length != Hash256.Size || !FrameTxSecp256k1Proofs.IsCanonical(proof)) return false;

        // The guest has no pool to warm the sender cache, so it links none of it.
        return ZkEvmFlag.IsActive ? RecoversKey(key, msg, proof, spec) : RecoversKeyCached(key, msg, proof);
    }

    private static bool RecoversKey(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof, IReleaseSpec spec)
    {
        // ecrecover's input is msg || v || r || s, with v the 27/28 form as a word; Run takes memory, so it is rented.
        using ArrayPoolSpan<byte> recoverInput = new(EcRecoverInputLength);
        Span<byte> input = recoverInput;
        msg.CopyTo(input);
        input[Hash256.Size..(2 * Hash256.Size - 1)].Clear();
        input[2 * Hash256.Size - 1] = (byte)(proof[0] + Signature.VOffset);
        proof[1..].CopyTo(input[(2 * Hash256.Size)..]);

        // The address comes back left-padded to a word, as the key holds it.
        Result<byte[]> recovered = ECRecoverPrecompile.Instance.Run(recoverInput.AsReadOnlyMemory(), spec);
        return recovered && recovered.Data is { Length: 32 } signer && signer.AsSpan().SequenceEqual(key);
    }

    /// <remarks>Shares the sender cache, so a proof verified on admission is not recovered again on import.</remarks>
    private static bool RecoversKeyCached(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof)
    {
        if (key[..KeyPadding].IndexOfAnyExcept((byte)0) >= 0) return false;

        Address? signer = Cached.Ecdsa.RecoverAddressCached(proof[1..], proof[0], new ValueHash256(msg));
        return signer is not null && signer.Bytes.SequenceEqual(key[KeyPadding..]);
    }

    // Nested so the zkEVM guest allocates and links none of it.
    private static class Cached
    {
        // Recovery over an explicit digest is chain-agnostic.
        public static readonly EthereumEcdsa Ecdsa = new(0);
    }
}
