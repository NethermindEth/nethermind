// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.PQ.Lms;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using Org.BouncyCastle.Security;
using BcLmsParameters = Org.BouncyCastle.Pqc.Crypto.Lms.LmsParameters;
using LmsParameters = Nethermind.PQ.Lms.LmsParameters;

namespace Nethermind.PQ.Test;

/// <summary>LMS and HSS against BouncyCastle 2.7.0: same seed and identifier give the same keys and signatures, and signatures verify in both directions.</summary>
[Parallelizable(ParallelScope.All)]
public class LmsBouncyCastleTests
{
    /// <summary>Returns fixed bytes to BouncyCastle's key generation, which draws its identifier and seed from the generator.</summary>
    private sealed class FixedBytes(byte[] bytes) : IRandomGenerator
    {
        private int _position;
        public void AddSeedMaterial(byte[] seed) { }
        public void AddSeedMaterial(ReadOnlySpan<byte> seed) { }
        public void AddSeedMaterial(long seed) { }
        public void NextBytes(byte[] buffer) => NextBytes(buffer, 0, buffer.Length);
        public void NextBytes(byte[] buffer, int start, int length) { bytes.AsSpan(_position, length).CopyTo(buffer.AsSpan(start)); _position += length; }
        public void NextBytes(Span<byte> buffer) { bytes.AsSpan(_position, buffer.Length).CopyTo(buffer); _position += buffer.Length; }
    }

    private static LMSigParameters Bc(LmsParameters p) => LMSigParameters.GetParametersByID((int)p.TypeCode);
    private static LMOtsParameters Bc(LmotsParameters p) => LMOtsParameters.GetParametersByID((int)p.TypeCode);
    private static BcLmsParameters Bc(LmsLevel l) => new(Bc(l.Lms), Bc(l.Ots));

    private static readonly byte[] Message = TestData.Bytes("lms bouncycastle message", 77);

    private static readonly TestCaseData[] LmsSets =
    [
        new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W2),
        new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8),
        new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W1), new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W2),
        new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W4), new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W8),
        new(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W2), new(LmsParameters.Sha256M24H10, LmotsParameters.Sha256N24W4),
        new TestCaseData(LmsParameters.Sha256M32H15, LmotsParameters.Sha256N32W1).Explicit("Takes long").SetCategory("LongRunning"),
    ];

    [Test]
    public void Hss()
    {
        OneHss([new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W2), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4)], Message);
        OneHss([new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W1), new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W2), new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W4)], Message);
        OneHss([new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8)], Message);
    }

    [TestCaseSource(nameof(LmsSets))]
    public void Lms(LmsParameters lms, LmotsParameters ots)
    {
        byte[] message = Message;
        string name = $"{lms.Name}/{ots.Name}";
        byte[] seed = TestData.Bytes("lms seed " + name, ots.N), identifier = TestData.Bytes("lms identifier " + name, 16);
        using LmsPrivateKey mine = LmsPrivateKey.FromSeed(lms, ots, seed, identifier);
        LmsPrivateKeyParameters theirs = Org.BouncyCastle.Pqc.Crypto.Lms.Lms.GenerateKeys(Bc(lms), Bc(ots), 0, identifier, seed);
        byte[] theirPublic = theirs.GetPublicKey().GetEncoded();
        Assert.That(mine.PublicKey.ToArray(), Is.EqualTo(theirPublic), $"public key from the same seed and identifier, {name}");

        LmsPublicKeyParameters bcPublic = LmsPublicKeyParameters.GetInstance(mine.PublicKey.ToArray());
        LmsSigner bcSigner = new(), bcVerifier = new();
        bcSigner.Init(true, theirs);
        bcVerifier.Init(false, bcPublic);
        byte[] signature = new byte[mine.SignatureLength];
        for (int i = 0; i < 3; i++)
        {
            byte[] m = message.AsSpan(0, 20 * i + 1).ToArray();
            mine.Sign(m, signature);
            byte[] bcSignature = bcSigner.GenerateSignature(m);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bcVerifier.VerifySignature(m, signature), Is.True, $"BouncyCastle verifies our signature, {name}, index {i}");
                Assert.That(LmsVerifier.Verify(mine.PublicKey, m, bcSignature), Is.True, $"we verify the BouncyCastle signature, {name}, index {i}");
                Assert.That(signature, Is.EqualTo(bcSignature), $"same signature as BouncyCastle, {name}, index {i}");
            }
            // A changed signature: both libraries agree that it does not verify.
            byte[] bad = (byte[])signature.Clone();
            bad[bad.Length / 2] ^= 1;
            Assert.That(!LmsVerifier.Verify(mine.PublicKey, m, bad) && !bcVerifier.VerifySignature(m, bad), Is.True, $"changed signature, {name}");
        }
    }

    private static void OneHss(LmsLevel[] levels, byte[] message)
    {
        string name = string.Join("+", levels.Select(l => l.Lms.Name + "/" + l.Ots.Name));
        int n = levels[0].Ots.N;
        byte[] seed = TestData.Bytes("hss seed " + name, n), identifier = TestData.Bytes("hss identifier " + name, 16);
        // BouncyCastle draws the root seed and then the identifier of the top tree from the generator, and derives the lower trees.
        HssKeyPairGenerator generator = new();
        generator.Init(new HssKeyGenerationParameters(levels.Select(Bc).ToArray(), new SecureRandom(new FixedBytes([.. seed, .. identifier]))));
        HssPrivateKeyParameters theirs = (HssPrivateKeyParameters)generator.GenerateKeyPair().Private;
        using HssPrivateKey mine = HssPrivateKey.FromSeed(levels, seed, identifier);
        Assert.That(mine.PublicKey.ToArray(), Is.EqualTo(theirs.GetPublicKey().GetEncoded()), $"HSS public key from the same seed, {name}");

        HssPublicKeyParameters bcPublic = HssPublicKeyParameters.GetInstance(mine.PublicKey.ToArray());
        HssSigner bcSigner = new(), bcVerifier = new();
        bcSigner.Init(true, theirs);
        bcVerifier.Init(false, bcPublic);
        byte[] signature = new byte[mine.SignatureLength];
        for (int i = 0; i < 3; i++)
        {
            byte[] m = message.AsSpan(0, 20 * i + 1).ToArray();
            mine.Sign(m, signature);
            byte[] bcSignature = bcSigner.GenerateSignature(m);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bcVerifier.VerifySignature(m, signature), Is.True, $"BouncyCastle verifies our HSS signature, {name}, index {i}");
                Assert.That(HssVerifier.Verify(mine.PublicKey, m, bcSignature), Is.True, $"we verify the BouncyCastle HSS signature, {name}, index {i}");
                Assert.That(signature, Is.EqualTo(bcSignature), $"same HSS signature as BouncyCastle, {name}, index {i}");
            }
        }
    }
}
