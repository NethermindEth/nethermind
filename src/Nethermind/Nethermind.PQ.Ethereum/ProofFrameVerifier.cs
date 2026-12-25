// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Buffers.Text;
using Nethermind.PQ.Ethereum.LeanSphincs;
using Nethermind.PQ.Hashing;
using Nethermind.PQ.MlDsa;
using Nethermind.PQ.SlhDsa;

namespace Nethermind.PQ.Ethereum;

/// <summary>Signature checks for the EIP-8141 leanSPHINCS verifier and the SLH-DSA and ML-DSA-44 drafts.</summary>
/// <remarks>
/// The caller resolves the claim. The SLH-DSA and ML-DSA-44 drafts take a 32-byte key commitment,
/// 32-byte message and proof separately. Address selection, gas and transaction validity belong to the execution client.
/// </remarks>
public static class ProofFrameVerifier
{
    private const int MlProofSize = MlDsa44.PublicKeySize + MlDsa44.SignatureSize;
    private const int WebAuthnHeaderSize = MlProofSize + 4;
    private const int MaxEnvelopeSize = 1024;

    /// <summary>Verifies the resolved EIP-8141 leanSPHINCS protocol verifier input.</summary>
    /// <param name="input">Two length bytes (40, 40), the public key, the resolved message and the 6,772-byte signature.</param>
    public static bool VerifyLeanSphincs(ReadOnlySpan<byte> input) =>
        input.Length == 6854 && input[0] == 40 && input[1] == 40 &&
        LeanSphincsN20.Verify(input[2..42], input[42..82], input[82..]);

    /// <summary>Verifies a pure SLH-DSA-SHAKE-256s signature with the empty context.</summary>
    public static bool VerifySlhDsaShake256s(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> proof) =>
        VerifySlh(SlhDsaParameters.Shake256s, key, message, proof);

    /// <summary>Verifies a pure SLH-DSA-SHAKE-256f signature with the empty context.</summary>
    public static bool VerifySlhDsaShake256f(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> proof) =>
        VerifySlh(SlhDsaParameters.Shake256f, key, message, proof);

    private static bool VerifySlh(SlhDsaParameters set, ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> proof)
    {
        if (message.Length != 32 || proof.Length != set.PublicKeySize + set.SignatureSize) return false;
        ReadOnlySpan<byte> pk = proof[..set.PublicKeySize];
        return MatchesKey(key, pk) && SlhDsa.SlhDsa.Verify(set, pk, message, [], proof[set.PublicKeySize..]);
    }

    /// <summary>Verifies a direct pure ML-DSA-44 signature with the empty context.</summary>
    public static bool VerifyMlDsa44(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> proof)
    {
        if (message.Length != 32 || proof.Length != MlProofSize) return false;
        ReadOnlySpan<byte> pk = proof[..MlDsa44.PublicKeySize];
        return MatchesKey(key, pk) && MlDsa44.Verify(pk, message, [], proof[MlDsa44.PublicKeySize..]);
    }

    /// <summary>Verifies the draft ML-DSA-44 WebAuthn assertion with the message as its challenge.</summary>
    /// <remarks>
    /// The draft checks presence, type and challenge. It does not enforce an application's origin or RP ID policy.
    /// The proof can end in zero padding: EIP-8141 signs the length of a proof, which a wallet has to fix before it
    /// knows the length of the client data.
    /// </remarks>
    public static bool VerifyMlDsa44WebAuthn(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> proof)
    {
        if (message.Length != 32 || proof.Length is < WebAuthnHeaderSize or > WebAuthnHeaderSize + MaxEnvelopeSize)
            return false;
        int authLength = BinaryPrimitives.ReadUInt16BigEndian(proof[MlProofSize..]);
        int clientLength = BinaryPrimitives.ReadUInt16BigEndian(proof[(MlProofSize + 2)..]);
        int end = WebAuthnHeaderSize + authLength + clientLength;
        if (authLength < 37 || end > proof.Length || proof[end..].ContainsAnyExcept((byte)0)) return false;

        ReadOnlySpan<byte> auth = proof.Slice(WebAuthnHeaderSize, authLength);
        if ((auth[32] & 1) == 0) return false;
        ReadOnlySpan<byte> client = proof[(WebAuthnHeaderSize + authLength)..end];
        ReadOnlySpan<byte> prefix = "{\"type\":\"webauthn.get\",\"challenge\":\""u8;
        if (!client.StartsWith(prefix)) return false;
        Span<byte> challenge = stackalloc byte[44];
        Base64Url.EncodeToUtf8(message, challenge[..43]);
        challenge[43] = (byte)'"';
        if (!client[prefix.Length..].StartsWith(challenge)) return false;

        ReadOnlySpan<byte> pk = proof[..MlDsa44.PublicKeySize];
        if (!MatchesKey(key, pk)) return false;
        Span<byte> signed = stackalloc byte[authLength + 32];
        auth.CopyTo(signed);
        Sha256.Hash(client, signed[authLength..]);
        return MlDsa44.Verify(pk, signed, [], proof[MlDsa44.PublicKeySize..MlProofSize]);
    }

    private static bool MatchesKey(ReadOnlySpan<byte> key, ReadOnlySpan<byte> publicKey)
    {
        if (key.Length != 32) return false;
        Span<byte> hash = stackalloc byte[32];
        Keccak.Keccak256(publicKey, hash);
        return hash.SequenceEqual(key);
    }
}
