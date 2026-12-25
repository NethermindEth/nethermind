// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.PQ.Ethereum;
using Nethermind.PQ.Hashing;
using NUnit.Framework;
using static Nethermind.PQ.Ethereum.TweakableHashX8;

namespace Nethermind.PQ.Test;

/// <summary>The hashing that keeps eight inputs in Keccak lanes, against Keccak-256 of the same inputs written as bytes.</summary>
[Parallelizable(ParallelScope.All)]
public class TweakableHashX8Tests
{
    private static void One(ReadOnlySpan<byte> prefix, uint word2, uint word3, ReadOnlySpan<byte> payload, Span<byte> hash)
    {
        byte[] input = [.. prefix, .. payload];
        BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(Prefix - 8), word2);
        BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(Prefix - 4), word3);
        byte[] full = new byte[32];
        Keccak.Keccak256(input, full);
        full.AsSpan(0, N).CopyTo(hash);
    }

    private static byte[] Prefixes(Random random, int count)
    {
        byte[] prefixes = new byte[count * Prefix];
        random.NextBytes(prefixes);
        for (int k = 0; k < count; k++) prefixes.AsSpan((k + 1) * Prefix - 8, 8).Clear();
        return prefixes;
    }

    [TestCase(1, 40, 15)]
    [TestCase(8, 40, 15)]
    [TestCase(1, 80, 3)]
    [TestCase(8, 80, 3)]
    [TestCase(3, 7, 15)]
    [TestCase(2, 256, 2)]
    public void Walks(int owners, int chains, int end)
    {
        Random random = new(0x5458);
        const int gap = 5;
        int stride = chains * N + gap;
        byte[] from = new byte[owners * chains], to = new byte[owners * chains];
        for (int round = 0; round < 12; round++)
        {
            byte[] prefixes = Prefixes(random, owners), values = new byte[owners * stride];
            random.NextBytes(values);
            for (int c = 0; c < from.Length; c++)
            {
                // Whole chains, then chains that do not move, then any mixture.
                from[c] = (byte)(round == 0 ? 0 : round == 1 ? end : random.Next(end + 1));
                to[c] = (byte)(round == 0 ? end : round == 2 ? from[c] : random.Next(from[c], end + 1));
            }
            byte[] expected = [.. values];
            for (int c = 0; c < from.Length; c++)
            {
                Span<byte> value = expected.AsSpan(c / chains * stride + c % chains * N, N);
                for (int j = from[c]; j < to[c]; j++) One(prefixes.AsSpan(c / chains * Prefix, Prefix), (uint)(c % chains), (uint)j, value, value);
            }
            Walk(prefixes, chains, values, stride, from, to);
            Assert.That(values, Is.EqualTo(expected), $"walk {round}");
        }
    }

    [TestCase(N)]
    [TestCase(2 * N)]
    public void Payloads(int size)
    {
        Random random = new(0x5459);
        for (int count = 0; count <= 33; count++)
        {
            byte[] prefix = Prefixes(random, 1), payloads = new byte[count * size], expected = new byte[count * N], actual = new byte[count * N];
            random.NextBytes(payloads);
            uint word2 = (uint)random.NextInt64(1L << 32), word3 = (uint)random.NextInt64((1L << 32) - count);
            for (int j = 0; j < count; j++) One(prefix, word2, word3 + (uint)j, payloads.AsSpan(j * size, size), expected.AsSpan(j * N, N));
            TweakableHashX8.Hash(prefix, word2, word3, payloads, size, actual);
            Assert.That(actual, Is.EqualTo(expected), $"{count} payloads");
        }
    }
}
