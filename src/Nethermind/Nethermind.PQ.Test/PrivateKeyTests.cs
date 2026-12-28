// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.PQ.Ethereum.LeanSig;
using Nethermind.PQ.Ethereum.LeanSphincs;
using Nethermind.PQ.Lms;
using Nethermind.PQ.Primitives;
using Nethermind.PQ.SlhDsa;
using Nethermind.PQ.Xmss;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>
/// What every private key promises, whatever its scheme: signing never returns a signature that does not verify,
/// neither when the buffers overlap nor when another thread disposes the key.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class PrivateKeyTests
{
    private delegate void SignMethod(ReadOnlySpan<byte> message, Span<byte> signature);

    private delegate bool VerifyMethod(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature);

    /// <param name="NextIndex">The index of the next one-time key; null for a stateless scheme.</param>
    private sealed record Signer(IDisposable Key, int SignatureLength, SignMethod Sign, VerifyMethod Verify, Func<ulong>? NextIndex = null);

    private static readonly string[] Schemes = ["LMS", "HSS", "XMSS", "XMSS^MT", "SLH-DSA-SHA2", "SLH-DSA-SHAKE", "Merkle"];

    private static Signer Create(string scheme)
    {
        byte[] seed = TestData.Bytes($"private key {scheme}", 96);
        switch (scheme)
        {
            case "LMS":
                LmsPrivateKey lms = LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, seed.AsSpan(0, 32), seed.AsSpan(32, 16));
                return new Signer(lms, lms.SignatureLength, (m, s) => lms.Sign(m, s), (m, s) => LmsVerifier.Verify(lms.PublicKey, m, s), () => lms.NextIndex);
            case "HSS":
                LmsLevel level = new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4);
                HssPrivateKey hss = HssPrivateKey.FromSeed([level, level], seed.AsSpan(0, 32), seed.AsSpan(32, 16));
                return new Signer(hss, hss.SignatureLength, (m, s) => hss.Sign(m, s), (m, s) => HssVerifier.Verify(hss.PublicKey, m, s), () => 1024 - hss.RemainingSignatures);
            case "XMSS":
                XmssPrivateKey xmss = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, seed.AsSpan(0, 32), seed.AsSpan(32, 32), seed.AsSpan(64, 32));
                return new Signer(xmss, xmss.SignatureLength, (m, s) => xmss.Sign(m, s), (m, s) => XmssVerifier.Verify(xmss.PublicKey, m, s), () => xmss.NextIndex);
            case "XMSS^MT":
                XmssMtPrivateKey mt = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_4_256, seed.AsSpan(0, 32), seed.AsSpan(32, 32), seed.AsSpan(64, 32));
                return new Signer(mt, mt.SignatureLength, (m, s) => mt.Sign(m, s), (m, s) => XmssMtVerifier.Verify(mt.PublicKey, m, s), () => mt.NextIndex);
            case "SLH-DSA-SHA2":
            case "SLH-DSA-SHAKE":
                SlhDsaParameters p = scheme == "SLH-DSA-SHA2" ? SlhDsaParameters.Sha2_128f : SlhDsaParameters.Shake128f;
                SlhDsaPrivateKey slhDsa = SlhDsaPrivateKey.FromSeeds(p, seed.AsSpan(0, p.N), seed.AsSpan(p.N, p.N), seed.AsSpan(2 * p.N, p.N));
                byte[] publicKey = slhDsa.PublicKey.ToArray();
                return new Signer(slhDsa, p.SignatureSize, (m, s) => slhDsa.Sign(m, [], s, deterministic: true), (m, s) => SlhDsa.SlhDsa.Verify(p, publicKey, m, [], s));
            case "Merkle":
                OneTimeScheme oneTime = OneTimeScheme.ForWotsPlus(16);
                // Index 1, so that the first bytes of the signature are not all zero.
                MerkleSignatureKey merkle = MerkleSignatureKey.Create(PrimitivesContext.Default, oneTime, 3, seed.AsSpan(0, 32), nextIndex: 1);
                return new Signer(merkle, merkle.SignatureLength, (m, s) => merkle.Sign(m, s),
                    (m, s) => MerkleSignature.Verify(PrimitivesContext.Default, oneTime, 3, merkle.PublicKey, m, s), () => (ulong)merkle.NextIndex);
            default:
                throw new ArgumentOutOfRangeException(nameof(scheme));
        }
    }

    /// <summary>A message inside the signature buffer is refused before a one-time key is used; one right behind it is fine.</summary>
    [Test]
    public void MessageInSignatureBuffer([ValueSource(nameof(Schemes))] string scheme)
    {
        const int messageLength = 40;
        Signer signer = Create(scheme);
        using IDisposable key = signer.Key;
        int length = signer.SignatureLength;
        byte[] buffer = new byte[length + messageLength];
        TestData.Bytes("message in the buffer", messageLength).CopyTo(buffer, length);
        ulong? before = signer.NextIndex?.Invoke();
        using (Assert.EnterMultipleScope())
        {
            foreach (int offset in new[] { 0, length / 2, length - 1 })
                Assert.That(() => signer.Sign(buffer.AsSpan(offset, messageLength), buffer.AsSpan(0, length)), Throws.ArgumentException, $"message at offset {offset}");
            Assert.That(signer.NextIndex?.Invoke(), Is.EqualTo(before), "a refused call does not use a one-time key");
        }

        signer.Sign(buffer.AsSpan(length), buffer.AsSpan(0, length));
        Assert.That(signer.Verify(buffer.AsSpan(length), buffer.AsSpan(0, length)), Is.True, "message behind the signature");
    }

    /// <summary>The context string of SLH-DSA is signed too. A pre-hashed message is read before anything is written, so it may overlap.</summary>
    [Test]
    public void SlhDsaContextInSignatureBuffer()
    {
        SlhDsaParameters p = SlhDsaParameters.Shake128f;
        using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, new byte[p.N], new byte[p.N], new byte[p.N]);
        byte[] message = TestData.Bytes("message to pre-hash", 40), buffer = new byte[p.SignatureSize];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => key.Sign(message, buffer.AsSpan(8, 20), buffer), Throws.ArgumentException, "context");
            Assert.That(() => key.SignPreHash(message, buffer.AsSpan(8, 20), SlhDsaPreHash.Sha256, buffer), Throws.ArgumentException, "context, pre-hash");
        }

        message.CopyTo(buffer, 0);
        key.SignPreHash(buffer.AsSpan(0, message.Length), [], SlhDsaPreHash.Sha256, buffer);
        Assert.That(SlhDsa.SlhDsa.VerifyPreHash(p, key.PublicKey, message, [], SlhDsaPreHash.Sha256, buffer), Is.True, "pre-hashed message");
    }

    /// <summary>Dispose waits for the signature that another thread is making, instead of clearing the secrets under it.</summary>
    [Test]
    public async Task DisposeWhileSigning([ValueSource(nameof(Schemes))] string scheme)
    {
        // Hashing the message takes long enough for Dispose to come in between the first bytes of the signature and the use of the seed.
        byte[] message = new byte[32 << 20];
        Signer signer = Create(scheme);
        byte[] signature = new byte[signer.SignatureLength];
        Task signing = Start(() => { signer.Sign(message, signature); return signature; });
        while (!signing.IsCompleted && signature.AsSpan(0, 16).IndexOfAnyExcept((byte)0) < 0) Thread.Yield();
        signer.Key.Dispose();
        await signing;
        Assert.That(signer.Verify(message, signature), Is.True);
    }

    [Test]
    public async Task DisposeWhileSigningLeanSig()
    {
        LeanSigParameters parameters = LeanSigParameters.Test;
        byte[] message = TestData.Bytes("leansig dispose", 32), encoded;
        (LeanSigPublicKey _, LeanSigSecretKey original) = LeanSig.GenerateKey(parameters, 0, 32);
        using (original) encoded = original.ToBytes();
        await SignUntilDisposed(10, () => LeanSigSecretKey.FromBytes(parameters, encoded)!, key => LeanSig.Sign(key, 3, message).ToBytes());
    }

    [Test]
    public async Task DisposeWhileSigningLeanSphincs()
    {
        byte[] seed = TestData.Bytes("leansphincs dispose seed", LeanSphincsN20.SeedSize), message = TestData.Bytes("leansphincs dispose", LeanSphincsN20.MessageSize);
        await SignUntilDisposed(3, () => LeanSphincsN20PrivateKey.FromSeed(seed), key =>
        {
            byte[] signature = new byte[LeanSphincsN20.SignatureSize];
            key.Sign(message, signature);
            return signature;
        });
    }

    /// <summary>
    /// As <see cref="DisposeWhileSigning"/> for keys that sign only short messages, which cannot be timed: three threads
    /// sign until the key is gone, and all their signatures are those of a single thread.
    /// </summary>
    private static async Task SignUntilDisposed<TKey>(int trials, Func<TKey> create, Func<TKey, byte[]> sign) where TKey : IDisposable
    {
        byte[] expected;
        using (TKey key = create()) expected = sign(key);
        for (int trial = 0; trial < trials; trial++)
        {
            TKey key = create();
            using CountdownEvent started = new(3);
            Task<byte[]>[] signers = new Task<byte[]>[started.InitialCount];
            for (int i = 0; i < signers.Length; i++) signers[i] = Start(() => LastSignature(key, started));
            started.Wait();
            key.Dispose();
            foreach (byte[] last in await Task.WhenAll(signers)) Assert.That(last, Is.EqualTo(expected), $"trial {trial}");
        }

        byte[] LastSignature(TKey key, CountdownEvent started)
        {
            byte[] last = sign(key);
            started.Signal();
            while (last.AsSpan().SequenceEqual(expected))
            {
                try { last = sign(key); }
                catch (ObjectDisposedException) { break; }
            }
            return last;
        }
    }

    /// <summary>Runs on a thread of its own: the pool is busy with the tests that run in parallel.</summary>
    private static Task<byte[]> Start(Func<byte[]> sign) =>
        Task.Factory.StartNew(sign, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
