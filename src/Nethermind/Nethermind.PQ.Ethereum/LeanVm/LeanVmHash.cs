using System.Buffers.Binary;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>A 256-bit digest as four little-endian 64-bit words (<c>hash.rs</c>; <c>formal/Statement/Keccak.lean</c>).</summary>
internal readonly struct Digest(ulong w0, ulong w1, ulong w2, ulong w3) : IEquatable<Digest>
{
    public readonly ulong W0 = w0;
    public readonly ulong W1 = w1;
    public readonly ulong W2 = w2;
    public readonly ulong W3 = w3;

    public static Digest FromBytes(ReadOnlySpan<byte> bytes) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(bytes),
        BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]),
        BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]),
        BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]));

    /// <summary>Its two 128-bit halves, the one form a digest travels in.</summary>
    public E Low => new(W0, W1);

    public E High => new(W2, W3);

    public static Digest FromHalves(E low, E high) => new(low.C0, low.C1, high.C0, high.C1);

    public void WriteTo(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(destination, W0);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], W1);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..], W2);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..], W3);
    }

    public byte[] ToBytes()
    {
        byte[] bytes = new byte[32];
        WriteTo(bytes);
        return bytes;
    }

    public static bool operator ==(Digest a, Digest b) => a.Equals(b);

    public static bool operator !=(Digest a, Digest b) => !a.Equals(b);

    public bool Equals(Digest other) => W0 == other.W0 && W1 == other.W1 && W2 == other.W2 && W3 == other.W3;

    public override bool Equals(object? obj) => obj is Digest other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(W0, W1, W2, W3);
}

/// <summary>Keccak-256 and Keccak-f[1600] as the verifier uses them (<c>hash.rs</c>, <c>merkle.rs</c>; <c>formal/Statement/Keccak.lean</c>).</summary>
internal static partial class LeanVmHash
{
    public const int StateLanes = KeccakF1600.Lanes;

    /// <summary>Keccak-f[1600] on 25 lanes, in place.</summary>
    public static void Permute(Span<ulong> state) => KeccakF1600Single.Permute(ref state[0]);

    /// <summary>Keccak-256 of <paramref name="data"/>, Ethereum's padding.</summary>
    public static Digest Hash(ReadOnlySpan<byte> data)
    {
        Span<byte> output = stackalloc byte[32];
        Keccak.Keccak256(data, output);
        return Digest.FromBytes(output);
    }

    /// <summary>Keccak-256 of each <paramref name="inputLength"/>-byte input in turn, into <paramref name="outputs"/>.</summary>
    /// <param name="inputs">The inputs, one after another.</param>
    /// <param name="inputLength">The length of each input.</param>
    /// <param name="outputs">One digest per input.</param>
    /// <param name="batched">Whether to hash full groups of eight inputs together, the rest one at a time.</param>
    public static void HashEach(ReadOnlySpan<byte> inputs, int inputLength, Span<Digest> outputs, bool batched)
    {
        Span<byte> digests = stackalloc byte[8 * 32];
        int i = 0;
        if (batched)
        {
            for (; i + 8 <= outputs.Length; i += 8)
            {
                Keccak.Keccak256X8(inputs.Slice(i * inputLength, 8 * inputLength), inputLength, digests);
                for (int k = 0; k < 8; k++) outputs[i + k] = Digest.FromBytes(digests[(32 * k)..]);
            }
        }
        for (; i < outputs.Length; i++) outputs[i] = Hash(inputs.Slice(i * inputLength, inputLength));
    }
}
