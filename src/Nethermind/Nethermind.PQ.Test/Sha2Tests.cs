// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Hashing;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>
/// The SHA-2 engine against the example vectors of FIPS 180-4, against a plain implementation written here from the
/// standard, and against the implementation that .NET calls; every instruction-set path of the engine is run.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class Sha2Tests
{
    // FIPS 180-4 examples (NIST CSRC "Examples with intermediate values", SHA256.pdf, SHA512.pdf): "abc", the two-block
    // message of 448 (SHA-256) or 896 (SHA-512) bits, and one million times "a".
    private const string Two256 = "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq";
    private const string Two512 = "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu";

    [Test]
    public void KnownAnswers()
    {
        (string Message, string? Sha256, string? Sha512)[] vectors =
        [
            ("abc",
             "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
             "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f"),
            (Two256, "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1", null),
            (Two512, null,
             "8e959b75dae313da8cf4f72814fc143f8f7779c6eb9f7fa17299aeadb6889018501d289e4900f7e4331b99dec4b5433ac7d329eeb6dd26545e96e55b874be909"),
            (new string('a', 1_000_000),
             "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0",
             "e718483d0ce769644e2e42c7bc15b4638e1f98b13b2044285632a803afa973ebde0ff244877ea60a4cb0432ce577c31beb009c5c2c49aa2e4eadb217ad8cc09b"),
        ];
        byte[] output = new byte[16 * 64];
        foreach ((string message, string? sha256, string? sha512) in vectors)
        {
            byte[] input = System.Text.Encoding.ASCII.GetBytes(message);
            string what = message.Length > 20 ? $"{message.Length} bytes" : message;
            if (sha256 is not null)
            {
                byte[] expected = TestData.FromHex(sha256);
                Sha256.Hash(input, output);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(output.AsSpan(0, 32).ToArray(), Is.EqualTo(expected), $"SHA-256 of {what}");
                    Assert.That(System.Security.Cryptography.SHA256.HashData(input), Is.EqualTo(expected), "the vector itself");
                }
                if (input.Length < 1000)
                {
                    byte[] sixteen = [.. Enumerable.Range(0, 16).SelectMany(_ => input)];
                    foreach (HashX16Method hash in HashX16Paths())
                    {
                        Array.Clear(output);
                        hash(Sha256.InitialState, 0, sixteen, input.Length, output, 32);
                        for (int k = 0; k < 16; k++) Assert.That(output.AsSpan(32 * k, 32).ToArray(), Is.EqualTo(expected), $"SHA-256 of {what}, sixteen at once");
                    }
                }
            }
            if (sha512 is not null)
            {
                byte[] expected = TestData.FromHex(sha512);
                Sha512.Hash(input, output);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(output.AsSpan(0, 64).ToArray(), Is.EqualTo(expected), $"SHA-512 of {what}");
                    Assert.That(System.Security.Cryptography.SHA512.HashData(input), Is.EqualTo(expected), "the vector itself");
                }
                if (input.Length < 1000)
                {
                    byte[] eight = [.. Enumerable.Range(0, 8).SelectMany(_ => input)];
                    foreach (HashX8Method hash in HashX8Paths())
                    {
                        Array.Clear(output);
                        hash(Sha512.InitialState, 0, eight, input.Length, output, 64);
                        for (int k = 0; k < 8; k++) Assert.That(output.AsSpan(64 * k, 64).ToArray(), Is.EqualTo(expected), $"SHA-512 of {what}, eight at once");
                    }
                }
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Sha256.VectorWidth, Is.EqualTo(Sha256.UseAvx512 ? 16 : Avx2.IsSupported ? 8 : 1), "SHA-256 states per instruction");
            Assert.That(Sha512.VectorWidth, Is.EqualTo(Sha512.UseAvx512 ? 8 : Avx2.IsSupported ? 4 : 1), "SHA-512 states per instruction");
        }
    }

    /// <summary>The plain implementation of this file against .NET, so that it can stand in for the standard.</summary>
    [Test]
    public void Reference()
    {
        Random random = new(0x5348);
        for (int length = 0; length < 400; length += 7)
        {
            byte[] message = new byte[length];
            random.NextBytes(message);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ReferenceHash256(message), Is.EqualTo(System.Security.Cryptography.SHA256.HashData(message)), $"reference SHA-256, {length} bytes");
                Assert.That(ReferenceHash512(message), Is.EqualTo(System.Security.Cryptography.SHA512.HashData(message)), $"reference SHA-512, {length} bytes");
            }
        }
    }

    private delegate void Compress256(ref uint states, ref byte data, nint stride);
    private delegate void CompressWords256(ref uint states, ref uint words);
    private delegate void Compress512(ref ulong states, ref byte data, nint stride);
    private delegate void CompressWords512(ref ulong states, ref ulong words);
    private delegate void HashX16Method(ReadOnlySpan<uint> state, ulong prefixBytes, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength);
    private delegate void HashX8Method(ReadOnlySpan<ulong> state, ulong prefixBytes, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength);

    private static IEnumerable<(string, Compress256, CompressWords256)> Paths256()
    {
        yield return ("dispatch", Sha256.CompressX16, Sha256.CompressX16);
        if (Sha256.UseAvx512) yield return ("AVX-512", Sha256.CompressX16Avx512, Sha256.CompressX16Avx512);
        if (Avx2.IsSupported) yield return ("AVX2", Sha256.CompressX16Avx2, Sha256.CompressX16Avx2);
        yield return ("scalar", Sha256.CompressX16Scalar, Sha256.CompressX16Scalar);
    }

    private static IEnumerable<(string, Compress512, CompressWords512)> Paths512()
    {
        yield return ("dispatch", Sha512.CompressX8, Sha512.CompressX8);
        if (Sha512.UseAvx512) yield return ("AVX-512", Sha512.CompressX8Avx512, Sha512.CompressX8Avx512);
        if (Avx2.IsSupported) yield return ("AVX2", Sha512.CompressX8Avx2, Sha512.CompressX8Avx2);
        yield return ("scalar", Sha512.CompressX8Scalar, Sha512.CompressX8Scalar);
    }

    private static IEnumerable<HashX16Method> HashX16Paths()
    {
        yield return Sha256.HashX16;
        if (Sha256.UseAvx512) yield return Sha256.HashX16Avx512;
        yield return Sha256.HashX16Portable;
    }

    private static IEnumerable<HashX8Method> HashX8Paths()
    {
        yield return Sha512.HashX8;
        if (Sha512.UseAvx512) yield return Sha512.HashX8Avx512;
        yield return Sha512.HashX8Portable;
    }

    /// <summary>Sixteen compressions on every path against the reference, with odd strides and unaligned blocks.</summary>
    [Test]
    public void Compressions256()
    {
        Random random = new(256);
        foreach (int stride in (int[])[64, 65, 67, 100, 127, 128, 200, 1000])
        {
            foreach (int offset in (int[])[0, 1, 3, 7])
            {
                byte[] data = new byte[offset + 15 * stride + 64];
                random.NextBytes(data);
                uint[] start = new uint[16 * 8];
                for (int i = 0; i < start.Length; i++) start[i] = (uint)random.NextInt64();
                uint[] expected = (uint[])start.Clone();
                uint[] one = new uint[8];
                for (int k = 0; k < 16; k++)
                {
                    for (int i = 0; i < 8; i++) one[i] = start[16 * i + k];
                    ReferenceCompress256(one, data.AsSpan(offset + k * stride, 64));
                    for (int i = 0; i < 8; i++) expected[16 * i + k] = one[i];
                }
                // The same blocks as words, at an address that is not a multiple of 64 bytes.
                uint[] words = new uint[3 + 16 * 16];
                for (int i = 0; i < 16; i++)
                    for (int k = 0; k < 16; k++)
                        words[3 + 16 * i + k] = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + k * stride + 4 * i));
                uint[] wordsBefore = (uint[])words.Clone();
                foreach ((string name, Compress256 compress, CompressWords256 compressWords) in Paths256())
                {
                    uint[] states = (uint[])start.Clone();
                    compress(ref states[0], ref data[offset], stride);
                    Assert.That(states.AsSpan().SequenceEqual(expected), Is.True, $"SHA-256 sixteen states, {name}, stride {stride}, offset {offset}");
                    states = (uint[])start.Clone();
                    compressWords(ref states[0], ref words[3]);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(states.AsSpan().SequenceEqual(expected), Is.True, $"SHA-256 sixteen states from words, {name}, stride {stride}");
                        Assert.That(words.AsSpan().SequenceEqual(wordsBefore), Is.True, "the words are not changed");
                    }
                }
            }
        }

        // One state, several blocks in one call, from an unaligned address.
        byte[] blocks = new byte[1 + 5 * 64];
        random.NextBytes(blocks);
        for (int count = 0; count <= 5; count++)
        {
            uint[] state = new uint[8], reference = new uint[8];
            for (int i = 0; i < 8; i++) reference[i] = state[i] = (uint)random.NextInt64();
            Sha256.Compress(ref state[0], ref blocks[1], count);
            for (int b = 0; b < count; b++) ReferenceCompress256(reference, blocks.AsSpan(1 + 64 * b, 64));
            Assert.That(state.AsSpan().SequenceEqual(reference), Is.True, $"SHA-256 compression of {count} blocks");
        }
    }

    [Test]
    public void Compressions512()
    {
        Random random = new(512);
        foreach (int stride in (int[])[128, 129, 131, 200, 255, 256, 1000])
        {
            foreach (int offset in (int[])[0, 1, 5])
            {
                byte[] data = new byte[offset + 7 * stride + 128];
                random.NextBytes(data);
                ulong[] start = new ulong[8 * 8];
                for (int i = 0; i < start.Length; i++) start[i] = (ulong)random.NextInt64() ^ ((ulong)random.Next() << 63);
                ulong[] expected = (ulong[])start.Clone();
                ulong[] one = new ulong[8];
                for (int k = 0; k < 8; k++)
                {
                    for (int i = 0; i < 8; i++) one[i] = start[8 * i + k];
                    ReferenceCompress512(one, data.AsSpan(offset + k * stride, 128));
                    for (int i = 0; i < 8; i++) expected[8 * i + k] = one[i];
                }
                ulong[] words = new ulong[1 + 16 * 8];
                for (int i = 0; i < 16; i++)
                    for (int k = 0; k < 8; k++)
                        words[1 + 8 * i + k] = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset + k * stride + 8 * i));
                ulong[] wordsBefore = (ulong[])words.Clone();
                foreach ((string name, Compress512 compress, CompressWords512 compressWords) in Paths512())
                {
                    ulong[] states = (ulong[])start.Clone();
                    compress(ref states[0], ref data[offset], stride);
                    Assert.That(states.AsSpan().SequenceEqual(expected), Is.True, $"SHA-512 eight states, {name}, stride {stride}, offset {offset}");
                    states = (ulong[])start.Clone();
                    compressWords(ref states[0], ref words[1]);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(states.AsSpan().SequenceEqual(expected), Is.True, $"SHA-512 eight states from words, {name}, stride {stride}");
                        Assert.That(words.AsSpan().SequenceEqual(wordsBefore), Is.True, "the words are not changed");
                    }
                }
            }
        }

        byte[] blocks = new byte[3 + 4 * 128];
        random.NextBytes(blocks);
        for (int count = 0; count <= 4; count++)
        {
            ulong[] state = new ulong[8], reference = new ulong[8];
            for (int i = 0; i < 8; i++) reference[i] = state[i] = (ulong)random.NextInt64();
            Sha512.Compress(ref state[0], ref blocks[3], count);
            for (int b = 0; b < count; b++) ReferenceCompress512(reference, blocks.AsSpan(3 + 128 * b, 128));
            Assert.That(state.AsSpan().SequenceEqual(reference), Is.True, $"SHA-512 compression of {count} blocks");
        }
    }

    /// <summary>Every message length from 0 to 300, after a prefix of zero, one or two blocks, on every path.</summary>
    [Test]
    public void Hashes256()
    {
        Random random = new(0x256);
        byte[] prefix = new byte[128];
        random.NextBytes(prefix);
        uint[][] seeded = [Sha256.InitialState.ToArray(), Sha256.InitialState.ToArray(), Sha256.InitialState.ToArray()];
        Sha256.Compress(ref seeded[1][0], ref prefix[0], 1);
        Sha256.Compress(ref seeded[2][0], ref prefix[0], 2);
        byte[] output = new byte[32], outputs = new byte[16 * 32 + 40];
        for (int length = 0; length <= 300; length++)
        {
            int blocks = length % 3, outputLength = length % 33;
            ulong prefixBytes = (ulong)(64 * blocks);
            // Sixteen messages at an odd address that end where the array ends.
            byte[] buffer = new byte[1 + 16 * length];
            random.NextBytes(buffer);
            ReadOnlySpan<byte> inputs = buffer.AsSpan(1);
            byte[][] expected = new byte[16][];
            for (int k = 0; k < 16; k++)
            {
                byte[] whole = [.. prefix.AsSpan(0, 64 * blocks), .. inputs.Slice(k * length, length)];
                expected[k] = System.Security.Cryptography.SHA256.HashData(whole);
            }
            Sha256.Hash(inputs[..length], output);
            Assert.That(output, Is.EqualTo(System.Security.Cryptography.SHA256.HashData(inputs[..length])), $"SHA-256, {length} bytes");
            Array.Clear(output);
            Sha256.HashFrom(seeded[blocks], prefixBytes, inputs[..length], output.AsSpan(0, outputLength));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(output.AsSpan(0, outputLength).ToArray(), Is.EqualTo(expected[0].AsSpan(0, outputLength).ToArray()), $"SHA-256 from a state, {length} bytes");
                Assert.That(output.AsSpan(outputLength).IndexOfAnyExcept((byte)0) < 0, Is.True, "nothing written after the output");
            }
            foreach (HashX16Method hash in HashX16Paths())
            {
                outputs.AsSpan().Fill(0xA5);
                hash(seeded[blocks], prefixBytes, inputs, length, outputs, outputLength);
                for (int k = 0; k < 16; k++)
                    Assert.That(outputs.AsSpan(k * outputLength, outputLength).ToArray(), Is.EqualTo(expected[k].AsSpan(0, outputLength).ToArray()), $"SHA-256 sixteen at once, message {k}, {length} bytes");
                Assert.That(outputs.AsSpan(16 * outputLength).IndexOfAnyExcept((byte)0xA5) < 0, Is.True, "nothing written after the outputs");
            }
        }
    }

    [Test]
    public void Hashes512()
    {
        Random random = new(0x512);
        byte[] prefix = new byte[256];
        random.NextBytes(prefix);
        ulong[][] seeded = [Sha512.InitialState.ToArray(), Sha512.InitialState.ToArray(), Sha512.InitialState.ToArray()];
        Sha512.Compress(ref seeded[1][0], ref prefix[0], 1);
        Sha512.Compress(ref seeded[2][0], ref prefix[0], 2);
        byte[] output = new byte[64], outputs = new byte[8 * 64 + 40];
        for (int length = 0; length <= 300; length++)
        {
            int blocks = length % 3, outputLength = length % 65;
            ulong prefixBytes = (ulong)(128 * blocks);
            byte[] buffer = new byte[3 + 8 * length];
            random.NextBytes(buffer);
            ReadOnlySpan<byte> inputs = buffer.AsSpan(3);
            byte[][] expected = new byte[8][];
            for (int k = 0; k < 8; k++)
            {
                byte[] whole = [.. prefix.AsSpan(0, 128 * blocks), .. inputs.Slice(k * length, length)];
                expected[k] = System.Security.Cryptography.SHA512.HashData(whole);
            }
            Sha512.Hash(inputs[..length], output);
            Assert.That(output, Is.EqualTo(System.Security.Cryptography.SHA512.HashData(inputs[..length])), $"SHA-512, {length} bytes");
            Array.Clear(output);
            Sha512.HashFrom(seeded[blocks], prefixBytes, inputs[..length], output.AsSpan(0, outputLength));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(output.AsSpan(0, outputLength).ToArray(), Is.EqualTo(expected[0].AsSpan(0, outputLength).ToArray()), $"SHA-512 from a state, {length} bytes");
                Assert.That(output.AsSpan(outputLength).IndexOfAnyExcept((byte)0) < 0, Is.True, "nothing written after the output");
            }
            foreach (HashX8Method hash in HashX8Paths())
            {
                outputs.AsSpan().Fill(0xA5);
                hash(seeded[blocks], prefixBytes, inputs, length, outputs, outputLength);
                for (int k = 0; k < 8; k++)
                    Assert.That(outputs.AsSpan(k * outputLength, outputLength).ToArray(), Is.EqualTo(expected[k].AsSpan(0, outputLength).ToArray()), $"SHA-512 eight at once, message {k}, {length} bytes");
                Assert.That(outputs.AsSpan(8 * outputLength).IndexOfAnyExcept((byte)0xA5) < 0, Is.True, "nothing written after the outputs");
            }
        }
    }

    [Test]
    public void Failures()
    {
        byte[] inputs = new byte[16 * 40], outputs = new byte[16 * 64];
        uint[] state256 = Sha256.InitialState.ToArray();
        ulong[] state512 = Sha512.InitialState.ToArray();
        Assert.That(() => Sha256.HashX16(state256, 0, inputs.AsSpan(1), 40, outputs, 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 inputs too short");
        Assert.That(() => Sha256.HashX16(state256, 0, inputs, 40, outputs.AsSpan(0, 16 * 32 - 1), 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 outputs too short");
        Assert.That(() => Sha256.HashX16(state256, 0, inputs, 40, outputs, 33), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 output longer than the digest");
        Assert.That(() => Sha256.HashX16(state256, 0, inputs, -1, outputs, 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 negative length");
        Assert.That(() => Sha256.HashX16(state256, 0, inputs, 1 << 28, outputs, 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 length that overflows");
        Assert.That(() => Sha256.HashX16(state256.AsSpan(0, 7), 0, inputs, 40, outputs, 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 short state");
        Assert.That(() => Sha256.HashFrom(state256, 0, inputs, outputs.AsSpan(0, 33)), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 output longer than the digest");
        Assert.That(() => Sha256.HashFrom(state256.AsSpan(0, 7), 0, inputs, outputs.AsSpan(0, 32)), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 short state");
        Assert.That(() => Sha256.Hash(inputs, outputs.AsSpan(0, 31)), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-256 output too short");
        Assert.That(() => Sha512.HashX8(state512, 0, inputs.AsSpan(0, 8 * 40 - 1), 40, outputs, 64), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-512 inputs too short");
        Assert.That(() => Sha512.HashX8(state512, 0, inputs, 40, outputs.AsSpan(0, 8 * 64 - 1), 64), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-512 outputs too short");
        Assert.That(() => Sha512.HashX8(state512, 0, inputs, 40, outputs, 65), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-512 output longer than the digest");
        Assert.That(() => Sha512.HashX8(state512, 0, inputs, 1 << 29, outputs, 64), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-512 length that overflows");
        Assert.That(() => Sha512.HashX8(state512.AsSpan(0, 7), 0, inputs, 40, outputs, 64), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-512 short state");
        Assert.That(() => Sha512.HashFrom(state512, 0, inputs, outputs.AsSpan(0, 65)), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-512 output longer than the digest");
        Assert.That(() => Sha512.Hash(inputs, outputs.AsSpan(0, 63)), Throws.InstanceOf<ArgumentOutOfRangeException>(), "SHA-512 output too short");

        // A changed byte changes the digest of its own message and of no other.
        byte[] message = TestData.Bytes("sha2 failure message", 16 * 100), digest = new byte[16 * 32], changed = new byte[16 * 32];
        Sha256.HashX16(state256, 0, message, 100, digest, 32);
        foreach (int position in (int[])[0, 55, 63, 64, 99, 15 * 100 + 50])
        {
            message[position] ^= 0x01;
            Sha256.HashX16(state256, 0, message, 100, changed, 32);
            int k = position / 100;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(digest.AsSpan(32 * k, 32).SequenceEqual(changed.AsSpan(32 * k, 32)), Is.False, $"changed byte {position}");
                Assert.That(digest.AsSpan(0, 32 * k).SequenceEqual(changed.AsSpan(0, 32 * k)), Is.True, "other messages unchanged");
                Assert.That(digest.AsSpan(32 * k + 32).SequenceEqual(changed.AsSpan(32 * k + 32)), Is.True, "other messages unchanged");
            }
            message[position] ^= 0x01;
        }
    }

    // A deliberately simple implementation, written from FIPS 180-4 (4.1.2, 4.1.3, 4.2.2, 4.2.3, 5.3.3, 5.3.5,
    // 6.2.2 and 6.4.2), with its constants copied from the standard.
    private static readonly uint[] K256 =
    [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    ];

    private static readonly ulong[] K512 =
    [
        0x428a2f98d728ae22, 0x7137449123ef65cd, 0xb5c0fbcfec4d3b2f, 0xe9b5dba58189dbbc, 0x3956c25bf348b538, 0x59f111f1b605d019,
        0x923f82a4af194f9b, 0xab1c5ed5da6d8118, 0xd807aa98a3030242, 0x12835b0145706fbe, 0x243185be4ee4b28c, 0x550c7dc3d5ffb4e2,
        0x72be5d74f27b896f, 0x80deb1fe3b1696b1, 0x9bdc06a725c71235, 0xc19bf174cf692694, 0xe49b69c19ef14ad2, 0xefbe4786384f25e3,
        0x0fc19dc68b8cd5b5, 0x240ca1cc77ac9c65, 0x2de92c6f592b0275, 0x4a7484aa6ea6e483, 0x5cb0a9dcbd41fbd4, 0x76f988da831153b5,
        0x983e5152ee66dfab, 0xa831c66d2db43210, 0xb00327c898fb213f, 0xbf597fc7beef0ee4, 0xc6e00bf33da88fc2, 0xd5a79147930aa725,
        0x06ca6351e003826f, 0x142929670a0e6e70, 0x27b70a8546d22ffc, 0x2e1b21385c26c926, 0x4d2c6dfc5ac42aed, 0x53380d139d95b3df,
        0x650a73548baf63de, 0x766a0abb3c77b2a8, 0x81c2c92e47edaee6, 0x92722c851482353b, 0xa2bfe8a14cf10364, 0xa81a664bbc423001,
        0xc24b8b70d0f89791, 0xc76c51a30654be30, 0xd192e819d6ef5218, 0xd69906245565a910, 0xf40e35855771202a, 0x106aa07032bbd1b8,
        0x19a4c116b8d2d0c8, 0x1e376c085141ab53, 0x2748774cdf8eeb99, 0x34b0bcb5e19b48a8, 0x391c0cb3c5c95a63, 0x4ed8aa4ae3418acb,
        0x5b9cca4f7763e373, 0x682e6ff3d6b2b8a3, 0x748f82ee5defb2fc, 0x78a5636f43172f60, 0x84c87814a1f0ab72, 0x8cc702081a6439ec,
        0x90befffa23631e28, 0xa4506cebde82bde9, 0xbef9a3f7b2c67915, 0xc67178f2e372532b, 0xca273eceea26619c, 0xd186b8c721c0c207,
        0xeada7dd6cde0eb1e, 0xf57d4f7fee6ed178, 0x06f067aa72176fba, 0x0a637dc5a2c898a6, 0x113f9804bef90dae, 0x1b710b35131c471b,
        0x28db77f523047d84, 0x32caab7b40c72493, 0x3c9ebe0a15c9bebc, 0x431d67c49c100d4c, 0x4cc5d4becb3e42b6, 0x597f299cfc657e2a,
        0x5fcb6fab3ad6faec, 0x6c44198c4a475817,
    ];

    private static uint Rotr(uint x, int n) => (x >> n) | (x << (32 - n));
    private static ulong Rotr(ulong x, int n) => (x >> n) | (x << (64 - n));

    private static void ReferenceCompress256(uint[] h, ReadOnlySpan<byte> block)
    {
        uint[] w = new uint[64];
        for (int t = 0; t < 16; t++) w[t] = (uint)(block[4 * t] << 24 | block[4 * t + 1] << 16 | block[4 * t + 2] << 8 | block[4 * t + 3]);
        for (int t = 16; t < 64; t++)
        {
            uint s0 = Rotr(w[t - 15], 7) ^ Rotr(w[t - 15], 18) ^ (w[t - 15] >> 3);
            uint s1 = Rotr(w[t - 2], 17) ^ Rotr(w[t - 2], 19) ^ (w[t - 2] >> 10);
            w[t] = s1 + w[t - 7] + s0 + w[t - 16];
        }
        uint a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
        for (int t = 0; t < 64; t++)
        {
            uint t1 = hh + (Rotr(e, 6) ^ Rotr(e, 11) ^ Rotr(e, 25)) + ((e & f) ^ (~e & g)) + K256[t] + w[t];
            uint t2 = (Rotr(a, 2) ^ Rotr(a, 13) ^ Rotr(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
            hh = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
        }
        h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
    }

    private static void ReferenceCompress512(ulong[] h, ReadOnlySpan<byte> block)
    {
        ulong[] w = new ulong[80];
        for (int t = 0; t < 16; t++)
        {
            ulong word = 0;
            for (int j = 0; j < 8; j++) word = word << 8 | block[8 * t + j];
            w[t] = word;
        }
        for (int t = 16; t < 80; t++)
        {
            ulong s0 = Rotr(w[t - 15], 1) ^ Rotr(w[t - 15], 8) ^ (w[t - 15] >> 7);
            ulong s1 = Rotr(w[t - 2], 19) ^ Rotr(w[t - 2], 61) ^ (w[t - 2] >> 6);
            w[t] = s1 + w[t - 7] + s0 + w[t - 16];
        }
        ulong a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
        for (int t = 0; t < 80; t++)
        {
            ulong t1 = hh + (Rotr(e, 14) ^ Rotr(e, 18) ^ Rotr(e, 41)) + ((e & f) ^ (~e & g)) + K512[t] + w[t];
            ulong t2 = (Rotr(a, 28) ^ Rotr(a, 34) ^ Rotr(a, 39)) + ((a & b) ^ (a & c) ^ (b & c));
            hh = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
        }
        h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
    }

    private static byte[] ReferenceHash256(byte[] message)
    {
        int padded = (message.Length + 9 + 63) / 64 * 64;
        byte[] m = new byte[padded];
        message.CopyTo(m, 0);
        m[message.Length] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(m.AsSpan(padded - 8), (ulong)message.Length * 8);
        uint[] h = [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19];
        for (int i = 0; i < padded; i += 64) ReferenceCompress256(h, m.AsSpan(i, 64));
        byte[] digest = new byte[32];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(digest.AsSpan(4 * i), h[i]);
        return digest;
    }

    private static byte[] ReferenceHash512(byte[] message)
    {
        int padded = (message.Length + 17 + 127) / 128 * 128;
        byte[] m = new byte[padded];
        message.CopyTo(m, 0);
        m[message.Length] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(m.AsSpan(padded - 8), (ulong)message.Length * 8);
        ulong[] h =
        [
            0x6a09e667f3bcc908, 0xbb67ae8584caa73b, 0x3c6ef372fe94f82b, 0xa54ff53a5f1d36f1,
            0x510e527fade682d1, 0x9b05688c2b3e6c1f, 0x1f83d9abfb41bd6b, 0x5be0cd19137e2179,
        ];
        for (int i = 0; i < padded; i += 128) ReferenceCompress512(h, m.AsSpan(i, 128));
        byte[] digest = new byte[64];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt64BigEndian(digest.AsSpan(8 * i), h[i]);
        return digest;
    }
}
