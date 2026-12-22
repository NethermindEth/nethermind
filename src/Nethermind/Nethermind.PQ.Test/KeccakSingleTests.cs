// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Hashing;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Digests;

namespace Nethermind.PQ.Test;

/// <summary>
/// The one-state Keccak-f[1600] of <see cref="KeccakF1600Single"/>: every design against
/// <see cref="KeccakF1600.PermutePlain"/>, against the published permutation of the zero state, and inside SHA3-256
/// against BouncyCastle; then the first-four-lanes permutation and the rate-17 sponge, both paths of each.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class KeccakSingleTests
{
    private delegate void Permutation(ref ulong state);

    private delegate void Absorption(ref ulong state, ref ulong lanes, int count);

    // Keccak-f[1600] of the all-zero state, from the Keccak team's KeccakF-1600-IntermediateValues.txt
    // (keccak.team, known-answer test files), lanes 0 to 24.
    private static readonly ulong[] ZeroStateResult =
    [
        0xF1258F7940E1DDE7, 0x84D5CCF933C0478A, 0xD598261EA65AA9EE, 0xBD1547306F80494D, 0x8B284E056253D057,
        0xFF97A42D7F8E6FD4, 0x90FEE5A0A44647C4, 0x8C5BDA0CD6192E76, 0xAD30A6F71B19059C, 0x30935AB7D08FFC64,
        0xEB5AA93F2317D635, 0xA9A6E6260D712103, 0x81A57C16DBCF555F, 0x43B831CD0347C826, 0x01F22F1A11A5569F,
        0x05E5635A21D9AE61, 0x64BEFEF28CC970F2, 0x613670957BC46611, 0xB87C5A554FD00ECB, 0x8C3EE88A1CCF32C8,
        0x940C7922AE3A2614, 0x1841F924A2C509E4, 0x16F53526E70465C2, 0x75F644E97F30A13B, 0xEAF1FF7B5CECA249,
    ];

    [Test]
    public void EveryDesign()
    {
        List<(string Name, Permutation Permute)> designs =
        [
            ("Permute", KeccakF1600Single.Permute),
            ("fallback", KeccakF1600Single.PermuteFallback),
            ("ScalarTwoRound", KeccakF1600Single.PermuteScalarTwoRound),
            ("ScalarMemory", KeccakF1600Single.PermuteScalarMemory),
        ];
        if (Avx512F.IsSupported)
        {
            designs.Add(("Avx512FusedLateRho", KeccakF1600Single.PermuteAvx512FusedLateRho));
            designs.Add(("Avx512Fused", KeccakF1600Single.PermuteAvx512Fused));
            designs.Add(("Avx512Planes", KeccakF1600Single.PermuteAvx512Planes));
            if (Avx512F.VL.IsSupported) designs.Add(("LanesTwoRound", KeccakF1600Single.PermuteLanesTwoRound));
        }
        else
        {
            TestContext.Out.WriteLine("No AVX-512 here; its designs are not tested.");
        }
        if (Sha3.IsSupported) designs.Add(("LanesSha3", KeccakF1600Single.PermuteLanesSha3));
        else TestContext.Out.WriteLine("No Arm64 SHA3 here; its designs are not tested.");
        Assert.That(KeccakF1600Single.IsAccelerated, Is.EqualTo(Avx512F.IsSupported || Sha3.IsSupported), "IsAccelerated");

        const int count = 2000;
        Random random = new(0x4b53);
        foreach ((string name, Permutation permute) in designs)
        {
            CheckPermutation(name, permute, random, count);
            CheckSha3(name, permute, random);
        }
    }

    [Test]
    public void FirstLanesAndAbsorption()
    {
        Random random = new(0x4b54);
        CheckFirst4("PermuteFirst4", KeccakF1600Single.PermuteFirst4, random);
        CheckFirst4("PermuteFirst4, fallback", KeccakF1600Single.PermuteFirst4Fallback, random);
        CheckAbsorb("Absorb17", KeccakF1600Single.Absorb17, random);
        CheckAbsorb("Absorb17, fallback", KeccakF1600Single.Absorb17Fallback, random);
        if (Avx512F.IsSupported)
        {
            CheckFirst4("PermuteFirst4, AVX-512", KeccakF1600Single.PermuteFirst4Avx512, random);
            CheckAbsorb("Absorb17, AVX-512", KeccakF1600Single.Absorb17Avx512, random);
        }
        if (Sha3.IsSupported)
        {
            CheckFirst4("PermuteFirst4, Arm64 SHA3", KeccakF1600Single.PermuteFirst4LanesSha3, random);
            CheckAbsorb("Absorb17, Arm64 SHA3", KeccakF1600Single.Absorb17LanesSha3, random);
        }
    }

    private static void RandomState(Random random, ulong[] state, int trial)
    {
        for (int i = 0; i < 25; i++) state[i] = (ulong)random.NextInt64() ^ ((ulong)random.Next() << 63);
        if (trial % 7 == 1) state[random.Next(25)] = ulong.MaxValue;
        if (trial % 11 == 2) Array.Fill(state, ulong.MaxValue);
    }

    private static void CheckPermutation(string name, Permutation permute, Random random, int count)
    {
        ulong[] input = new ulong[25], expected = new ulong[25], actual = new ulong[25 + 8];

        // The zero state against the published result, then once more from that (all lanes busy).
        permute(ref actual[0]);
        Assert.That(actual.AsSpan(0, 25).SequenceEqual(ZeroStateResult), Is.True, $"{name}: zero state");
        Array.Copy(ZeroStateResult, expected, 25);
        KeccakF1600.PermutePlain(ref expected[0]);
        permute(ref actual[0]);
        Assert.That(actual.AsSpan(0, 25).SequenceEqual(expected), Is.True, $"{name}: zero state, twice");

        for (int trial = 0; trial < count; trial++)
        {
            RandomState(random, input, trial);
            input.CopyTo(expected, 0);
            KeccakF1600.PermutePlain(ref expected[0]);
            // The lanes after the state must not be touched.
            input.CopyTo(actual, 0);
            for (int i = 25; i < actual.Length; i++) actual[i] = 0xA5A5A5A5A5A5A5A5UL + (ulong)i;
            permute(ref actual[0]);
            Assert.That(actual.AsSpan(0, 25).SequenceEqual(expected), Is.True, $"{name}: random state {trial}");
            for (int i = 25; i < actual.Length; i++) Assert.That(actual[i], Is.EqualTo(0xA5A5A5A5A5A5A5A5UL + (ulong)i), $"{name}: lane {i} outside");
        }
    }

    /// <summary>SHA3-256 written over the permutation against BouncyCastle, for lengths around the rate of 136 bytes.</summary>
    private static void CheckSha3(string name, Permutation permute, Random random)
    {
        byte[] message = new byte[700], ours = new byte[32], theirs = new byte[32];
        for (int length = 0; length <= 700; length += length < 300 ? 1 : 53)
        {
            random.NextBytes(message.AsSpan(0, length));
            Sha3_256(permute, message.AsSpan(0, length), ours);
            Sha3Digest sha3 = new(256);
            sha3.BlockUpdate(message, 0, length);
            sha3.DoFinal(theirs, 0);
            Assert.That(ours, Is.EqualTo(theirs), $"{name}: SHA3-256 of {length} bytes");
        }
    }

    /// <summary>Lanes 0 to 3 as the full permutation gives them; lanes 4 to 24 and the memory after untouched.</summary>
    private static void CheckFirst4(string name, Permutation permute, Random random)
    {
        ulong[] input = new ulong[25], expected = new ulong[25], actual = new ulong[25 + 8];
        for (int trial = 0; trial < 300; trial++)
        {
            RandomState(random, input, trial);
            if (trial == 0) Array.Clear(input);
            input.CopyTo(expected, 0);
            KeccakF1600.PermutePlain(ref expected[0]);
            input.CopyTo(actual, 0);
            for (int i = 25; i < actual.Length; i++) actual[i] = 0x5A5A5A5A5A5A5A5AUL + (ulong)i;
            permute(ref actual[0]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual.AsSpan(0, 4).SequenceEqual(expected.AsSpan(0, 4)), Is.True, $"{name}: lanes 0 to 3, {trial}");
                Assert.That(actual.AsSpan(4, 21).SequenceEqual(input.AsSpan(4)), Is.True, $"{name}: lanes 4 to 24 untouched, {trial}");
            }
            for (int i = 25; i < actual.Length; i++) Assert.That(actual[i], Is.EqualTo(0x5A5A5A5A5A5A5A5AUL + (ulong)i), $"{name}: lane {i} outside");
        }
    }

    /// <summary>The sponge against XOR and <see cref="KeccakF1600.PermutePlain"/> block by block; it must not read past the blocks.</summary>
    private static void CheckAbsorb(string name, Absorption absorb, Random random)
    {
        ulong[] input = new ulong[25], expected = new ulong[25], actual = new ulong[25];
        for (int count = 0; count <= 12; count++)
        {
            // The blocks start one lane into the array and end where it ends (the AVX-512 loads are arranged so as
            // not to read past the last block).
            ulong[] lanes = new ulong[KeccakF1600Single.Rate17 * count + 1];
            for (int i = 0; i < lanes.Length; i++) lanes[i] = (ulong)random.NextInt64();
            RandomState(random, input, count);
            input.CopyTo(expected, 0);
            for (int block = 0; block < count; block++)
            {
                for (int i = 0; i < 17; i++) expected[i] ^= lanes[1 + 17 * block + i];
                KeccakF1600.PermutePlain(ref expected[0]);
            }
            input.CopyTo(actual, 0);
            absorb(ref actual[0], ref System.Runtime.CompilerServices.Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(lanes), 1), count);
            Assert.That(actual.SequenceEqual(expected), Is.True, $"{name}: {count} blocks");
        }
        input.CopyTo(actual, 0);
        absorb(ref actual[0], ref MemoryMarshal.GetArrayDataReference(input), 0);
        Assert.That(actual.SequenceEqual(input), Is.True, $"{name}: no block");
    }

    /// <summary>SHA3-256 over a given permutation: rate 136 bytes, little-endian lanes, padding 0x06 ... 0x80.</summary>
    private static void Sha3_256(Permutation permute, ReadOnlySpan<byte> message, Span<byte> output)
    {
        Span<ulong> state = stackalloc ulong[25];
        state.Clear();
        Span<byte> block = stackalloc byte[136];
        while (true)
        {
            int take = Math.Min(136, message.Length);
            bool last = take < 136;
            block.Clear();
            message[..take].CopyTo(block);
            if (last)
            {
                block[take] ^= 0x06;
                block[135] ^= 0x80;
            }
            for (int i = 0; i < 17; i++) state[i] ^= BinaryPrimitives.ReadUInt64LittleEndian(block[(8 * i)..]);
            permute(ref state[0]);
            message = message[take..];
            if (last) break;
        }
        for (int i = 0; i < 4; i++) BinaryPrimitives.WriteUInt64LittleEndian(output[(8 * i)..], state[i]);
    }
}
