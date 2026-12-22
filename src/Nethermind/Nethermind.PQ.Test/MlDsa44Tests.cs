// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text;
using System.Text.Json;
using Nethermind.PQ.MlDsa;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Nethermind.PQ.Test;

[Parallelizable(ParallelScope.All)]
public class MlDsa44Tests
{
    [Test]
    public void Acvp()
    {
        // NIST ACVP-Server c719d09, gen-val/json-files/ML-DSA-sigVer-FIPS204, external pure, tgId 1.
        byte[] vectors = TestData.ReadVerifiedData("MlDsa44.txt",
            "c0403c826b8a8f9f198fef02e5abecb145046305bacae430d09c56581c90e233");
        string[] lines = Encoding.ASCII.GetString(vectors).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines.Length, Is.EqualTo(15));
        int id = 0;
        foreach (string line in lines)
        {
            string[] fields = line.Split(' ');
            Assert.That(int.Parse(fields[0]), Is.EqualTo(++id));
            bool valid = MlDsa44.Verify(TestData.FromHex(fields[2]), TestData.FromHex(fields[3]),
                TestData.FromHex(fields[4]), TestData.FromHex(fields[5]));
            Assert.That(valid, Is.EqualTo(fields[1] == "1"), $"ACVP tcId {fields[0]}");
        }
    }

    [Test]
    public void BouncyCastle()
    {
        MLDsaParameters parameters = MLDsaParameters.ml_dsa_44;
        foreach (int length in new[] { 0, 1, 32, 40, 135, 136, 137, 1024 })
        {
            MLDsaPrivateKeyParameters key = MLDsaPrivateKeyParameters.FromSeed(parameters, TestData.Bytes($"ML-DSA-44 {length}", 32));
            byte[] pk = key.GetPublicKeyEncoded();
            byte[] message = TestData.Bytes("message", length);
            MLDsaSigner signer = new(parameters, true);
            signer.Init(true, key);
            signer.BlockUpdate(message);
            byte[] signature = signer.GenerateSignature();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(MlDsa44.Verify(pk, message, [], signature), Is.True);
                Assert.That(MlDsa44.Verify(pk, message, [0], signature), Is.False);
                Assert.That(MlDsa44.Verify(pk, [.. message, 0], [], signature), Is.False);
            }
            if (length == 32) Failures(pk, message, signature);
        }
    }

    [Test]
    public void Wycheproof()
    {
        using JsonDocument data = JsonDocument.Parse(TestData.ReadVerifiedData("Wycheproof/mldsa_44_verify_test.json",
            "f70759c95146ff3057ae9708438f6e8d25ba822e3af11d2e87bb20d9a9c39d0e"));
        int count = 0;
        foreach (JsonElement group in data.RootElement.GetProperty("testGroups").EnumerateArray())
        {
            byte[] pk = Convert.FromHexString(group.GetProperty("publicKey").GetString().AsSpan());
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                byte[] message = Convert.FromHexString(test.GetProperty("msg").GetString().AsSpan());
                byte[] signature = Convert.FromHexString(test.GetProperty("sig").GetString().AsSpan());
                byte[] context = test.TryGetProperty("ctx", out JsonElement ctx) ? Convert.FromHexString(ctx.GetString().AsSpan()) : [];
                bool expected = test.GetProperty("result").GetString() switch
                {
                    "valid" => true,
                    "invalid" => false,
                    _ => throw new InvalidDataException()
                };
                Assert.That(MlDsa44.Verify(pk, message, context, signature), Is.EqualTo(expected), $"Wycheproof tcId {test.GetProperty("tcId")}");
                count++;
            }
        }
        Assert.That(count, Is.EqualTo(180));
    }

    private static void Failures(byte[] pk, byte[] message, byte[] signature)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MlDsa44.Verify(pk.AsSpan(1), message, [], signature), Is.False);
            Assert.That(MlDsa44.Verify([.. pk, 0], message, [], signature), Is.False);
            Assert.That(MlDsa44.Verify(pk, message, [], signature.AsSpan(1)), Is.False);
            Assert.That(MlDsa44.Verify(pk, message, [], [.. signature, 0]), Is.False);
            Assert.That(MlDsa44.Verify(pk, message, new byte[256], signature), Is.False);
        }

        foreach (int offset in new[] { 0, 31, 32, 607, 2335, 2336, 2419 })
        {
            signature[offset] ^= 1;
            Assert.That(MlDsa44.Verify(pk, message, [], signature), Is.False);
            signature[offset] ^= 1;
        }
        foreach (int offset in new[] { 0, 31, 32, 1311 })
        {
            pk[offset] ^= 1;
            Assert.That(MlDsa44.Verify(pk, message, [], signature), Is.False);
            pk[offset] ^= 1;
        }

        byte[] invalid = (byte[])signature.Clone();
        invalid[^1] = 81;
        Assert.That(MlDsa44.Verify(pk, message, [], invalid), Is.False);
        invalid[^1] = 0;
        Assert.That(MlDsa44.Verify(pk, message, [], invalid), Is.False);
        invalid[^1] = signature[^1];
        invalid[^83] = invalid[^84];
        Assert.That(MlDsa44.Verify(pk, message, [], invalid), Is.False);
        invalid[^83] = signature[^83];
        Span<byte> hints = invalid.AsSpan(^84);
        int end = hints[^1];
        Assert.That(end > hints[^2] && end < 80, Is.True);
        invalid[^5] = 1;
        Assert.That(MlDsa44.Verify(pk, message, [], invalid), Is.False);
        invalid[^5] = 0;

        // A repeated final index preserves the set of hints but violates strict ordering.
        hints[end] = hints[end - 1];
        hints[^1]++;
        Assert.That(MlDsa44.Verify(pk, message, [], invalid), Is.False, "duplicate hint in the final polynomial");
    }
}
