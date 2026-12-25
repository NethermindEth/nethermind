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

[Parallelizable(ParallelScope.All)]
public class ProofFrameTests
{
    private delegate bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> proof);

    [Test]
    public void LeanSphincs()
    {
        using JsonDocument data = JsonDocument.Parse(TestData.ReadVerifiedData("mixed-signatures.json",
            "53fb15a8025ff9d513bf3f8008b9277e703a70e23294aa2685b72d317fb6b32e"));
        JsonElement vector = data.RootElement;
        static byte[] Bytes(JsonElement field) => Convert.FromHexString(field.GetString().AsSpan(2));
        byte[] claim = Bytes(vector.GetProperty("resolvedClaims")[1]);
        byte[] raw = Bytes(vector.GetProperty("rawTransaction"));

        // The second proof frame in this pinned transaction has a 6,854-byte payload at offset 230.
        Span<byte> input = raw.AsSpan(230, 6854);
        Assert.That(input[..42].ToArray(), Is.EqualTo(claim.AsSpan(0, 42).ToArray()));
        Span<byte> message = input[42..82];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.ToArray(), Is.EqualTo(new byte[40]));
            Assert.That(ProofFrameVerifier.VerifyLeanSphincs(input), Is.False, "unresolved claim");
        }
        Bytes(vector.GetProperty("sigHash")).CopyTo(message);
        Assert.That(ProofFrameVerifier.VerifyLeanSphincs(input), Is.False, "zero-padded short hash");
        Bytes(vector.GetProperty("wideSigHash")).CopyTo(message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(input[..82].ToArray(), Is.EqualTo(claim));
            Assert.That(ProofFrameVerifier.VerifyLeanSphincs(input), Is.True);
            Assert.That(ProofFrameVerifier.VerifyLeanSphincs(input[2..]), Is.False);
            Assert.That(ProofFrameVerifier.VerifyLeanSphincs(input[..^1]), Is.False);
            Assert.That(ProofFrameVerifier.VerifyLeanSphincs([.. input, 0]), Is.False);
        }
        foreach (int i in new[] { 0, 1, 2, 42, 82, input.Length - 1 })
        {
            input[i] ^= 1;
            Assert.That(ProofFrameVerifier.VerifyLeanSphincs(input), Is.False, $"changed byte {i}");
            input[i] ^= 1;
        }
    }

    [Test]
    public void SlhDsa()
    {
        using JsonDocument data = JsonDocument.Parse(TestData.ReadVerifiedData("SlhProofs.json",
            "61f0b996ac99f0e9855e3e5437e21e1db793554f8abad0a2a00a4595942c7263"));
        Assert.That(data.RootElement.GetArrayLength(), Is.EqualTo(2));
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
            byte[] seeds = TestData.Bytes($"proof frame {test.Set.Name}", 3 * n);
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(test.Set, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..]);
            byte[] message = TestData.Bytes("challenge", 40), signature = new byte[test.Set.SignatureSize];
            key.Sign(message, [], signature, deterministic: true);
            Assert.That(Slh.Verify(test.Set, key.PublicKey, message, [], signature), Is.True);
            byte[] commitment = new byte[32];
            Keccak.Keccak256(key.PublicKey, commitment);
            Assert.That(test.Verify(commitment, message, [.. key.PublicKey, .. signature]), Is.False);
        }
    }

    private static void CheckProof(Verify verify, byte[] key, byte[] msg, byte[] proof, int keyLength)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify(key, msg, proof), Is.True);
            Assert.That(verify(key.AsSpan(1), msg, proof), Is.False);
            Assert.That(verify([.. key, 0], msg, proof), Is.False);
            Assert.That(verify(key, msg.AsSpan(1), proof), Is.False);
            Assert.That(verify(key, [.. msg, 0], proof), Is.False);
            Assert.That(verify(key, msg, proof.AsSpan(0, proof.Length - 1)), Is.False);
            Assert.That(verify(key, msg, [.. proof, 1]), Is.False);
        }
        msg[0] ^= 1;
        Assert.That(verify(key, msg, proof), Is.False);
        msg[0] ^= 1;
        key[0] ^= 1;
        Assert.That(verify(key, msg, proof), Is.False);
        key[0] ^= 1;
        foreach (int i in new[] { 0, keyLength - 1, keyLength, proof.Length - 1 })
        {
            proof[i] ^= 1;
            Assert.That(verify(key, msg, proof), Is.False);
            proof[i] ^= 1;
        }
    }

    [Test]
    public void MlDsa()
    {
        MLDsaParameters parameters = MLDsaParameters.ml_dsa_44;
        MLDsaPrivateKeyParameters sk = MLDsaPrivateKeyParameters.FromSeed(parameters, TestData.Bytes("proof frame", 32));
        byte[] pk = sk.GetPublicKeyEncoded();
        byte[] key = new byte[32];
        Keccak.Keccak256(pk, key);
        byte[] msg = TestData.Bytes("challenge", 32);
        byte[] Sign(byte[] data)
        {
            MLDsaSigner signer = new(parameters, true);
            signer.Init(true, sk);
            signer.BlockUpdate(data);
            return signer.GenerateSignature();
        }

        byte[] direct = [.. pk, .. Sign(msg)];
        CheckProof(ProofFrameVerifier.VerifyMlDsa44, key, msg, direct, pk.Length);
        byte[] wide = TestData.Bytes("challenge", 40), signature = Sign(wide);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MlDsa44.Verify(pk, wide, [], signature), Is.True);
            Assert.That(ProofFrameVerifier.VerifyMlDsa44(key, wide, [.. pk, .. signature]), Is.False);
        }

        Verify web = ProofFrameVerifier.VerifyMlDsa44WebAuthn;
        Assert.That(web(key, msg, direct), Is.False);

        string challenge = Base64Url.EncodeToString(msg);
        byte[] Assertion(string type, string value, byte flags = 1, int authSize = 37)
        {
            byte[] auth = TestData.Bytes("auth", authSize);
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(web(key, wide, Assertion("webauthn.get", Base64Url.EncodeToString(wide))), Is.False);
            Assert.That(ProofFrameVerifier.VerifyMlDsa44(key, msg, proof), Is.False);
            Assert.That(web(key, msg, Assertion("webauthn.create", challenge)), Is.False);
            Assert.That(web(key, msg, Assertion("webauthn.get", challenge + "=")), Is.False);
            Assert.That(web(key, msg, Assertion("webauthn.get", challenge, 4)), Is.False);
            Assert.That(web(key, msg, Assertion("webauthn.get", challenge, 1, 36)), Is.False);
            Assert.That(web(key, msg, Assertion("webauthn.get", challenge, 5, 65)), Is.True);
        }
        const int header = MlDsa44.PublicKeySize + MlDsa44.SignatureSize + 4;
        byte[] padded = new byte[header + 1024];
        proof.CopyTo(padded, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(web(key, msg, padded), Is.True);
            Assert.That(web(key, msg, [.. padded, 0]), Is.False);
        }
        padded[^1] = 1;
        Assert.That(web(key, msg, padded), Is.False);
        foreach (int index in new[] { header - 4, header - 2 })
        {
            byte[] wrongLength = (byte[])proof.Clone();
            BinaryPrimitives.WriteUInt16BigEndian(wrongLength.AsSpan(index), ushort.MaxValue);
            Assert.That(web(key, msg, wrongLength), Is.False);
        }
    }
}
