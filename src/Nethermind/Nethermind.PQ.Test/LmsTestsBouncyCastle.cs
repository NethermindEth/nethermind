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
public class LmsTestsBouncyCastle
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

    [Test]
    public void SameKeysAndSignatures()
    {
        byte[] message = Check.Bytes("lms bouncycastle message", 77);
        foreach (LmotsParameters ots in new[]
        {
            LmotsParameters.Sha256N32W1, LmotsParameters.Sha256N32W2, LmotsParameters.Sha256N32W4, LmotsParameters.Sha256N32W8,
            LmotsParameters.Sha256N24W1, LmotsParameters.Sha256N24W2, LmotsParameters.Sha256N24W4, LmotsParameters.Sha256N24W8,
        })
        {
            LmsParameters lms = ots.N == 32 ? LmsParameters.Sha256M32H5 : LmsParameters.Sha256M24H5;
            OneLms(lms, ots, message);
        }
        OneLms(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W2, message);
        OneLms(LmsParameters.Sha256M24H10, LmotsParameters.Sha256N24W4, message);
        if (!TestOptions.Quick) OneLms(LmsParameters.Sha256M32H15, LmotsParameters.Sha256N32W1, message);

        OneHss([new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W2), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4)], message);
        OneHss([new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W1), new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W2), new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W4)], message);
        OneHss([new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8)], message);
    }

    private static void OneLms(LmsParameters lms, LmotsParameters ots, byte[] message)
    {
        string name = $"{lms.Name}/{ots.Name}";
        byte[] seed = Check.Bytes("lms seed " + name, ots.N), identifier = Check.Bytes("lms identifier " + name, 16);
        using LmsPrivateKey mine = LmsPrivateKey.FromSeed(lms, ots, seed, identifier);
        LmsPrivateKeyParameters theirs = Org.BouncyCastle.Pqc.Crypto.Lms.Lms.GenerateKeys(Bc(lms), Bc(ots), 0, identifier, seed);
        byte[] theirPublic = theirs.GetPublicKey().GetEncoded();
        Check.Equal(theirPublic, mine.PublicKey, $"public key from the same seed and identifier, {name}");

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
            Check.True(bcVerifier.VerifySignature(m, signature), $"BouncyCastle verifies our signature, {name}, index {i}");
            Check.True(LmsVerifier.Verify(mine.PublicKey, m, bcSignature), $"we verify the BouncyCastle signature, {name}, index {i}");
            Check.Equal(bcSignature, signature, $"same signature as BouncyCastle, {name}, index {i}");
            // A changed signature: both libraries agree that it does not verify.
            byte[] bad = (byte[])signature.Clone();
            bad[bad.Length / 2] ^= 1;
            Check.True(!LmsVerifier.Verify(mine.PublicKey, m, bad) && !bcVerifier.VerifySignature(m, bad), $"changed signature, {name}");
        }
    }

    private static void OneHss(LmsLevel[] levels, byte[] message)
    {
        string name = string.Join("+", levels.Select(l => l.Lms.Name + "/" + l.Ots.Name));
        int n = levels[0].Ots.N;
        byte[] seed = Check.Bytes("hss seed " + name, n), identifier = Check.Bytes("hss identifier " + name, 16);
        // BouncyCastle draws the root seed and then the identifier of the top tree from the generator, and derives the lower trees.
        HssKeyPairGenerator generator = new();
        generator.Init(new HssKeyGenerationParameters(levels.Select(Bc).ToArray(), new SecureRandom(new FixedBytes([.. seed, .. identifier]))));
        HssPrivateKeyParameters theirs = (HssPrivateKeyParameters)generator.GenerateKeyPair().Private;
        using HssPrivateKey mine = HssPrivateKey.FromSeed(levels, seed, identifier);
        Check.Equal(theirs.GetPublicKey().GetEncoded(), mine.PublicKey, $"HSS public key from the same seed, {name}");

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
            Check.True(bcVerifier.VerifySignature(m, signature), $"BouncyCastle verifies our HSS signature, {name}, index {i}");
            Check.True(HssVerifier.Verify(mine.PublicKey, m, bcSignature), $"we verify the BouncyCastle HSS signature, {name}, index {i}");
            Check.Equal(bcSignature, signature, $"same HSS signature as BouncyCastle, {name}, index {i}");
        }
    }
}
