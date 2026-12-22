// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nethermind.PQ.Ethereum;
using Nethermind.PQ.Hashing;
using Nethermind.PQ.MlDsa;
using Nethermind.PQ.SlhDsa;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Params = Nethermind.PQ.SlhDsa.SlhDsaParameters;
using Slh = Nethermind.PQ.SlhDsa.SlhDsa;

namespace Nethermind.PQ.Test;

public class ProofFrameTests
{
    private delegate bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> proof);

    [Test]
    public void LeanSphincs()
    {
        using JsonDocument data = JsonDocument.Parse(Check.ReadVerifiedData("mixed-signatures.json",
            "53fb15a8025ff9d513bf3f8008b9277e703a70e23294aa2685b72d317fb6b32e"));
        JsonElement vector = data.RootElement;
        static byte[] Bytes(JsonElement field) => Convert.FromHexString(field.GetString().AsSpan(2));
        byte[] claim = Bytes(vector.GetProperty("resolvedClaims")[1]);
        byte[] raw = Bytes(vector.GetProperty("rawTransaction"));

        // The second proof frame in this pinned transaction has a 6,854-byte payload at offset 230.
        Span<byte> input = raw.AsSpan(230, 6854);
        Check.Equal(claim.AsSpan(0, 42), input[..42]);
        Span<byte> message = input[42..82];
        Check.Equal(new byte[40], message);
        Check.True(!ProofFrameVerifier.VerifyLeanSphincs(input), "unresolved claim");
        Bytes(vector.GetProperty("sigHash")).CopyTo(message);
        Check.True(!ProofFrameVerifier.VerifyLeanSphincs(input), "zero-padded short hash");
        Bytes(vector.GetProperty("wideSigHash")).CopyTo(message);
        Check.Equal(claim, input[..82]);
        Check.True(ProofFrameVerifier.VerifyLeanSphincs(input));
        Check.True(!ProofFrameVerifier.VerifyLeanSphincs(input[2..]));
        Check.True(!ProofFrameVerifier.VerifyLeanSphincs(input[..^1]));
        Check.True(!ProofFrameVerifier.VerifyLeanSphincs([.. input, 0]));
        foreach (int i in new[] { 0, 1, 2, 42, 82, input.Length - 1 })
        {
            input[i] ^= 1;
            Check.True(!ProofFrameVerifier.VerifyLeanSphincs(input), $"changed byte {i}");
            input[i] ^= 1;
        }
    }

    [Test]
    public void SlhDsa()
    {
        using JsonDocument data = JsonDocument.Parse(Check.ReadVerifiedData("SlhProofs.json",
            "61f0b996ac99f0e9855e3e5437e21e1db793554f8abad0a2a00a4595942c7263"));
        Check.Equal(2, data.RootElement.GetArrayLength());
        foreach (JsonElement entry in data.RootElement.EnumerateArray())
        {
            byte[] Bytes(string field) => Convert.FromHexString(entry.GetProperty(field).GetString()![2..]);
            (Params Set, Verify Verify) test = entry.GetProperty("parameterSet").GetString() switch
            {
                "SLH-DSA-SHAKE-256s" => (Params.Shake256s, ProofFrameVerifier.VerifySlhDsaShake256s),
                "SLH-DSA-SHAKE-256f" => (Params.Shake256f, ProofFrameVerifier.VerifySlhDsaShake256f),
                _ => throw new InvalidDataException()
            };
            CheckProof(test.Verify, Bytes("key"), Bytes("msg"), Bytes("proof"), test.Set.PublicKeySize);

            // A valid signature over a wider claim must fail the frame's length check.
            int n = test.Set.N;
            byte[] seeds = Check.Bytes($"proof frame {test.Set.Name}", 3 * n);
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(test.Set, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..]);
            byte[] message = Check.Bytes("challenge", 40), signature = new byte[test.Set.SignatureSize];
            key.Sign(message, [], signature, deterministic: true);
            Check.True(Slh.Verify(test.Set, key.PublicKey, message, [], signature));
            byte[] commitment = new byte[32];
            Keccak.Keccak256(key.PublicKey, commitment);
            Check.True(!test.Verify(commitment, message, [.. key.PublicKey, .. signature]));
        }
    }

    private static void CheckProof(Verify verify, byte[] key, byte[] msg, byte[] proof, int keyLength)
    {
        Check.True(verify(key, msg, proof));
        Check.True(!verify(key.AsSpan(1), msg, proof));
        Check.True(!verify([.. key, 0], msg, proof));
        Check.True(!verify(key, msg.AsSpan(1), proof));
        Check.True(!verify(key, [.. msg, 0], proof));
        Check.True(!verify(key, msg, proof.AsSpan(0, proof.Length - 1)));
        Check.True(!verify(key, msg, [.. proof, 1]));
        msg[0] ^= 1;
        Check.True(!verify(key, msg, proof));
        msg[0] ^= 1;
        key[0] ^= 1;
        Check.True(!verify(key, msg, proof));
        key[0] ^= 1;
        foreach (int i in new[] { 0, keyLength - 1, keyLength, proof.Length - 1 })
        {
            proof[i] ^= 1;
            Check.True(!verify(key, msg, proof));
            proof[i] ^= 1;
        }
    }

    [Test]
    public void MlDsa()
    {
        MLDsaParameters parameters = MLDsaParameters.ml_dsa_44;
        MLDsaPrivateKeyParameters sk = MLDsaPrivateKeyParameters.FromSeed(parameters, Check.Bytes("proof frame", 32));
        byte[] pk = sk.GetPublicKeyEncoded();
        byte[] key = new byte[32];
        Keccak.Keccak256(pk, key);
        byte[] msg = Check.Bytes("challenge", 32);
        byte[] Sign(byte[] data)
        {
            MLDsaSigner signer = new(parameters, true);
            signer.Init(true, sk);
            signer.BlockUpdate(data);
            return signer.GenerateSignature();
        }

        byte[] direct = [.. pk, .. Sign(msg)];
        CheckProof(ProofFrameVerifier.VerifyMlDsa44, key, msg, direct, pk.Length);
        byte[] wide = Check.Bytes("challenge", 40), signature = Sign(wide);
        Check.True(MlDsa44.Verify(pk, wide, [], signature));
        Check.True(!ProofFrameVerifier.VerifyMlDsa44(key, wide, [.. pk, .. signature]));

        Verify web = ProofFrameVerifier.VerifyMlDsa44WebAuthn;
        Check.True(!web(key, msg, direct));

        string challenge = Base64Url.EncodeToString(msg);
        byte[] Assertion(string type, string value, byte flags = 1, int authSize = 37)
        {
            byte[] auth = Check.Bytes("auth", authSize);
            auth[32] = flags;
            byte[] client = Encoding.UTF8.GetBytes($"{{\"type\":\"{type}\",\"challenge\":\"{value}\",\"origin\":\"https://example.org\"}}");
            byte[] signed = [.. auth, .. SHA256.HashData(client)];
            byte[] lengths = new byte[4];
            BinaryPrimitives.WriteUInt16BigEndian(lengths, (ushort)auth.Length);
            BinaryPrimitives.WriteUInt16BigEndian(lengths.AsSpan(2), (ushort)client.Length);
            return [.. pk, .. Sign(signed), .. lengths, .. auth, .. client];
        }

        byte[] proof = Assertion("webauthn.get", challenge);
        CheckProof(web, key, msg, proof, pk.Length);
        Check.True(!web(key, wide, Assertion("webauthn.get", Base64Url.EncodeToString(wide))));
        Check.True(!ProofFrameVerifier.VerifyMlDsa44(key, msg, proof));
        Check.True(!web(key, msg, Assertion("webauthn.create", challenge)));
        Check.True(!web(key, msg, Assertion("webauthn.get", challenge + "=")));
        Check.True(!web(key, msg, Assertion("webauthn.get", challenge, 4)));
        Check.True(!web(key, msg, Assertion("webauthn.get", challenge, 1, 36)));
        Check.True(web(key, msg, Assertion("webauthn.get", challenge, 5, 65)));
        const int header = MlDsa44.PublicKeySize + MlDsa44.SignatureSize + 4;
        byte[] padded = new byte[header + 1024];
        proof.CopyTo(padded, 0);
        Check.True(web(key, msg, padded));
        Check.True(!web(key, msg, [.. padded, 0]));
        padded[^1] = 1;
        Check.True(!web(key, msg, padded));
        foreach (int index in new[] { header - 4, header - 2 })
        {
            byte[] wrongLength = (byte[])proof.Clone();
            BinaryPrimitives.WriteUInt16BigEndian(wrongLength.AsSpan(index), ushort.MaxValue);
            Check.True(!web(key, msg, wrongLength));
        }
    }
}
