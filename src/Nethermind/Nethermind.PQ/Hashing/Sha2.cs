// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Nethermind.PQ.Hashing;

/// <summary>
/// SHA-256 of FIPS 180-4 with its compression function in the open, for one message and for sixteen at once.
/// </summary>
/// <remarks>
/// The hash-based signatures on SHA-2 hash very many short messages that often start with the same block (a padded
/// public seed). So the useful operations are not "hash these bytes" but "compress one more block into this state",
/// and "do that for sixteen states at once". Sixteen states are kept word by word: element 16 * word + k is that
/// word of state k. With AVX-512 the sixteen states are one register per word; with AVX2 they are done as two groups
/// of eight; without either, one after another. The round code is generated
/// (Sha2Kernels.cs). Nothing branches on or indexes memory by the data, so the time does not depend on it.
/// </remarks>
public static partial class Sha256
{
    /// <summary>The block size in bytes.</summary>
    public const int BlockSize = 64;

    /// <summary>The number of 32-bit words in a state.</summary>
    public const int StateWords = 8;

    /// <summary>The number of states that <see cref="CompressX16(ref uint, ref byte, nint)"/> handles.</summary>
    public const int Width = 16;

    /// <summary>The number of 32-bit words in a block.</summary>
    public const int BlockWords = 16;

    /// <summary>The number of states that one vector instruction handles on this machine: 16, 8 or 1.</summary>
    public static int VectorWidth => UseAvx512 ? 16 : Avx2.IsSupported ? 8 : 1;

    internal static bool UseAvx512 => Avx512F.IsSupported && Avx512BW.IsSupported;

    /// <summary>The state before any block.</summary>
    public static ReadOnlySpan<uint> InitialState =>
    [
        0x6A09E667U, 0xBB67AE85U, 0x3C6EF372U, 0xA54FF53AU, 0x510E527FU, 0x9B05688CU, 0x1F83D9ABU, 0x5BE0CD19U,
    ];

    /// <summary>Compresses <paramref name="blocks"/> consecutive 64-byte blocks into one state of eight words.</summary>
    public static void Compress(ref uint state, ref byte data, nint blocks) => CompressScalar(ref state, ref data, blocks);

    /// <summary>
    /// Compresses one 64-byte block into each of sixteen states. The states are kept word by word (128 elements);
    /// the block of state k starts at <paramref name="data"/> plus k times <paramref name="stride"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CompressX16(ref uint states, ref byte data, nint stride)
    {
        if (UseAvx512) CompressX16Avx512(ref states, ref data, stride);
        else if (Avx2.IsSupported) CompressX16Avx2(ref states, ref data, stride);
        else CompressX16Scalar(ref states, ref data, stride);
    }

    /// <summary>
    /// Compresses one block into each of sixteen states, with the blocks given as message words kept word by word
    /// (256 elements): element 16 * i + k is word i of the block of state k, the number that the big-endian bytes
    /// 4i to 4i + 3 of that block stand for. Callers that build their blocks word by word save the transposition
    /// that <see cref="CompressX16(ref uint, ref byte, nint)"/> does.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CompressX16(ref uint states, ref uint words)
    {
        if (UseAvx512) CompressX16Avx512(ref states, ref words);
        else if (Avx2.IsSupported) CompressX16Avx2(ref states, ref words);
        else CompressX16Scalar(ref states, ref words);
    }

    [SkipLocalsInit]
    internal static unsafe void CompressX16Avx512(ref uint states, ref byte data, nint stride)
    {
        // The words on a 64-byte boundary, so that no load or store of a whole register spans two cache lines.
        byte* raw = stackalloc byte[Width * BlockWords * sizeof(uint) + 64];
        ref uint w = ref Unsafe.AsRef<uint>((void*)(((nint)raw + 63) & ~(nint)63));
        TransposeX16Avx512(ref data, stride, ref w);
        CompressX16Avx512(ref states, ref w);
    }

    [SkipLocalsInit]
    internal static void CompressX16Avx2(ref uint states, ref byte data, nint stride)
    {
        Span<uint> words = stackalloc uint[Width * BlockWords];
        ref uint w = ref MemoryMarshal.GetReference(words);
        Transpose8x8Avx2(ref data, stride, ref w);
        Transpose8x8Avx2(ref Unsafe.Add(ref data, 32), stride, ref Unsafe.Add(ref w, 8 * Width));
        ref byte upper = ref Unsafe.Add(ref data, 8 * stride);
        Transpose8x8Avx2(ref upper, stride, ref Unsafe.Add(ref w, 8));
        Transpose8x8Avx2(ref Unsafe.Add(ref upper, 32), stride, ref Unsafe.Add(ref w, 8 * Width + 8));
        CompressX8Avx2(ref states, ref w);
        CompressX8Avx2(ref Unsafe.Add(ref states, 8), ref Unsafe.Add(ref w, 8));
    }

    internal static void CompressX16Avx2(ref uint states, ref uint words)
    {
        CompressX8Avx2(ref states, ref words);
        CompressX8Avx2(ref Unsafe.Add(ref states, 8), ref Unsafe.Add(ref words, 8));
    }

    [SkipLocalsInit]
    internal static void CompressX16Scalar(ref uint states, ref byte data, nint stride)
    {
        Span<uint> one = stackalloc uint[StateWords];
        ref uint s = ref MemoryMarshal.GetReference(one);
        for (nint k = 0; k < Width; k++)
        {
            for (nint i = 0; i < StateWords; i++) Unsafe.Add(ref s, i) = Unsafe.Add(ref states, Width * i + k);
            CompressScalar(ref s, ref Unsafe.Add(ref data, k * stride), 1);
            for (nint i = 0; i < StateWords; i++) Unsafe.Add(ref states, Width * i + k) = Unsafe.Add(ref s, i);
        }
    }

    [SkipLocalsInit]
    internal static void CompressX16Scalar(ref uint states, ref uint words)
    {
        Span<uint> one = stackalloc uint[StateWords];
        ref uint s = ref MemoryMarshal.GetReference(one);
        for (nint k = 0; k < Width; k++)
        {
            for (nint i = 0; i < StateWords; i++) Unsafe.Add(ref s, i) = Unsafe.Add(ref states, Width * i + k);
            CompressWordsScalar(ref s, ref Unsafe.Add(ref words, k), Width);
            for (nint i = 0; i < StateWords; i++) Unsafe.Add(ref states, Width * i + k) = Unsafe.Add(ref s, i);
        }
    }

    /// <summary>SHA-256 of one message.</summary>
    public static void Hash(ReadOnlySpan<byte> input, Span<byte> output) => HashFrom(InitialState, 0, input, output[..32]);

    /// <summary>
    /// Finishes a hash that has already compressed <paramref name="prefixBytes"/> bytes (a multiple of 64) into
    /// <paramref name="state"/>: adds <paramref name="input"/>, pads, and writes the first bytes of the result.
    /// The given state is not changed.
    /// </summary>
    [SkipLocalsInit]
    public static void HashFrom(ReadOnlySpan<uint> state, ulong prefixBytes, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (output.Length > 32) throw new ArgumentOutOfRangeException(nameof(output));
        Span<uint> s = stackalloc uint[StateWords];
        state[..StateWords].CopyTo(s);
        ref uint s0 = ref MemoryMarshal.GetReference(s);
        int whole = input.Length / BlockSize, rest = input.Length - whole * BlockSize;
        if (whole > 0) CompressScalar(ref s0, ref MemoryMarshal.GetReference(input), whole);
        // The last block or two are built as words, not bytes: writing bytes and reading words would stall.
        int count = rest + 9 <= BlockSize ? BlockWords : 2 * BlockWords, full = rest >> 2, odd = rest & 3;
        Span<uint> w = stackalloc uint[2 * BlockWords];
        ref byte tail = ref Unsafe.Add(ref MemoryMarshal.GetReference(input), whole * BlockSize);
        for (int i = 0; i < full; i++) w[i] = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref tail, 4 * i)));
        uint partial = 0x80U << (24 - 8 * odd);
        for (int j = 0; j < odd; j++) partial |= (uint)Unsafe.Add(ref tail, 4 * full + j) << (24 - 8 * j);
        w[full] = partial;
        w[(full + 1)..count].Clear();
        ulong bits = (prefixBytes + (ulong)input.Length) * 8;
        w[count - 2] = (uint)(bits >> 32);
        w[count - 1] = (uint)bits;
        ref uint w0 = ref MemoryMarshal.GetReference(w);
        CompressWordsScalar(ref s0, ref w0, 1);
        if (count > BlockWords) CompressWordsScalar(ref s0, ref Unsafe.Add(ref w0, BlockWords), 1);
        WriteDigest(s, output);
    }

    /// <summary>
    /// Sixteen messages of the same length, each continuing from the same state; see <see cref="HashFrom"/>. The
    /// messages lie one after another in <paramref name="inputs"/>, the results one after another in
    /// <paramref name="outputs"/>, each cut to <paramref name="outputLength"/> bytes.
    /// </summary>
    public static void HashX16(ReadOnlySpan<uint> state, ulong prefixBytes, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(state.Length, StateWords, nameof(state));
        ArgumentOutOfRangeException.ThrowIfNegative(inputLength);
        ArgumentOutOfRangeException.ThrowIfNegative(outputLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputs.Length, (long)Width * inputLength, nameof(inputs));
        ArgumentOutOfRangeException.ThrowIfLessThan(outputs.Length, (long)Width * outputLength, nameof(outputs));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(outputLength, 32, nameof(outputLength));
        if (UseAvx512) HashX16Avx512(state, prefixBytes, inputs, inputLength, outputs, outputLength);
        else HashX16Portable(state, prefixBytes, inputs, inputLength, outputs, outputLength);
    }

    /// <summary>
    /// <see cref="HashX16"/> with AVX-512: the last block of each message is read with a masked load, padded and
    /// transposed in registers, so the short messages of the signatures cost little more than one compression.
    /// </summary>
    [SkipLocalsInit]
    internal static unsafe void HashX16Avx512(ReadOnlySpan<uint> state, ulong prefixBytes, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength)
    {
        Span<uint> buffer = stackalloc uint[Width * (StateWords + BlockWords)];
        ref uint s = ref MemoryMarshal.GetReference(buffer);
        ref uint w = ref Unsafe.Add(ref s, Width * StateWords);
        for (int i = 0; i < StateWords; i++) Vector512.Create(state[i]).StoreUnsafe(ref s, (nuint)(Width * i));
        int whole = inputLength / BlockSize, rest = inputLength - whole * BlockSize;
        ulong bits = (prefixBytes + (ulong)inputLength) * 8;
        Vector512<byte> index = Vector512<byte>.Indices;
        Vector512<byte> mask = Vector512.LessThan(index, Vector512.Create((byte)rest));
        Vector512<byte> pad = Vector512.Equals(index, Vector512.Create((byte)rest)) & Vector512.Create((byte)0x80);
        bool oneBlock = rest + 9 <= BlockSize;
        if (oneBlock) pad |= Vector512.Create(0UL, 0, 0, 0, 0, 0, 0, BinaryPrimitives.ReverseEndianness(bits)).AsByte();
        fixed (byte* input = inputs)
        {
            for (int block = 0; block < whole; block++)
                CompressX16Avx512(ref s, ref Unsafe.AsRef<byte>(input + block * BlockSize), inputLength);
            // With nothing to read, the masked loads get a valid address all the same.
            byte* tail = rest > 0 ? input + whole * BlockSize : (byte*)Unsafe.AsPointer(ref w);
            TransposeX16Avx512(tail, rest > 0 ? inputLength : 0, mask, pad, ref w);
        }
        CompressX16Avx512(ref s, ref w);
        if (!oneBlock)
        {
            for (int i = 0; i < BlockWords - 2; i++) Vector512<uint>.Zero.StoreUnsafe(ref w, (nuint)(Width * i));
            Vector512.Create((uint)(bits >> 32)).StoreUnsafe(ref w, Width * 14);
            Vector512.Create((uint)bits).StoreUnsafe(ref w, Width * 15);
            CompressX16Avx512(ref s, ref w);
        }
        if (outputLength == 32) StoreX16Avx512(ref s, ref MemoryMarshal.GetReference(outputs));
        else
        {
            Span<byte> full = stackalloc byte[Width * 32];
            ref byte f = ref MemoryMarshal.GetReference(full);
            StoreX16Avx512(ref s, ref f);
            ref byte o = ref MemoryMarshal.GetReference(outputs);
            for (int k = 0; k < Width; k++) CopyShort(ref Unsafe.Add(ref f, 32 * k), ref Unsafe.Add(ref o, k * outputLength), outputLength);
        }
    }

    /// <summary><see cref="HashX16"/> without AVX-512: the last blocks are copied, padded and compressed.</summary>
    [SkipLocalsInit]
    internal static void HashX16Portable(ReadOnlySpan<uint> state, ulong prefixBytes, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength)
    {
        Span<uint> states = stackalloc uint[Width * StateWords];
        ref uint s = ref MemoryMarshal.GetReference(states);
        for (int i = 0; i < StateWords; i++) states.Slice(Width * i, Width).Fill(state[i]);
        int whole = inputLength / BlockSize, rest = inputLength - whole * BlockSize;
        ref byte input = ref MemoryMarshal.GetReference(inputs);
        for (int block = 0; block < whole; block++)
            CompressX16(ref s, ref Unsafe.Add(ref input, block * BlockSize), inputLength);
        int stride = rest + 9 <= BlockSize ? BlockSize : 2 * BlockSize;
        Span<byte> last = stackalloc byte[Width * 2 * BlockSize];
        ref byte l = ref MemoryMarshal.GetReference(last);
        Sha2Tails.Build(inputs, inputLength, Width, BlockSize, (prefixBytes + (ulong)inputLength) * 8, last, stride);
        CompressX16(ref s, ref l, stride);
        if (stride > BlockSize) CompressX16(ref s, ref Unsafe.Add(ref l, BlockSize), stride);
        ref byte full = ref l;
        for (int k = 0; k < Width; k++)
            for (int i = 0; i < StateWords; i++)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref full, 32 * k + 4 * i), BinaryPrimitives.ReverseEndianness(Unsafe.Add(ref s, Width * i + k)));
        ref byte o = ref MemoryMarshal.GetReference(outputs);
        for (int k = 0; k < Width; k++) CopyShort(ref Unsafe.Add(ref full, 32 * k), ref Unsafe.Add(ref o, k * outputLength), outputLength);
    }

    /// <summary>Copies <paramref name="length"/> bytes, at most 32, with a few overlapping moves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopyShort(ref byte source, ref byte target, int length)
    {
        if (length >= 16)
        {
            Unsafe.WriteUnaligned(ref target, Unsafe.ReadUnaligned<Vector128<byte>>(ref source));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, length - 16), Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref source, length - 16)));
        }
        else if (length >= 8)
        {
            Unsafe.WriteUnaligned(ref target, Unsafe.ReadUnaligned<ulong>(ref source));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, length - 8), Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, length - 8)));
        }
        else
        {
            for (int i = 0; i < length; i++) Unsafe.Add(ref target, i) = Unsafe.Add(ref source, i);
        }
    }

    /// <summary>Writes the first bytes of the big-endian digest of one state.</summary>
    [SkipLocalsInit]
    private static void WriteDigest(ReadOnlySpan<uint> state, Span<byte> output)
    {
        Span<byte> full = stackalloc byte[32];
        Span<byte> target = output.Length == 32 ? output : full;
        for (int i = 0; i < StateWords; i++) BinaryPrimitives.WriteUInt32BigEndian(target[(4 * i)..], state[i]);
        if (output.Length != 32) full[..output.Length].CopyTo(output);
    }
}

/// <summary>
/// SHA-512 of FIPS 180-4 with its compression function in the open, for one message and for eight at once.
/// Eight states are kept word by word: element 8 * word + k is that word of state k.
/// </summary>
/// <remarks>
/// With AVX-512 the eight states are one register per word; with AVX2 they are done as two groups of four; without
/// either, one after another. Nothing branches on or indexes memory by the data.
/// </remarks>
public static partial class Sha512
{
    /// <summary>The block size in bytes.</summary>
    public const int BlockSize = 128;

    /// <summary>The number of 64-bit words in a state.</summary>
    public const int StateWords = 8;

    /// <summary>The number of states that <see cref="CompressX8(ref ulong, ref byte, nint)"/> handles.</summary>
    public const int Width = 8;

    /// <summary>The number of 64-bit words in a block.</summary>
    public const int BlockWords = 16;

    /// <summary>The number of states that one vector instruction handles on this machine: 8, 4 or 1.</summary>
    public static int VectorWidth => UseAvx512 ? 8 : Avx2.IsSupported ? 4 : 1;

    internal static bool UseAvx512 => Avx512F.IsSupported && Avx512BW.IsSupported;

    /// <summary>The state before any block.</summary>
    public static ReadOnlySpan<ulong> InitialState =>
    [
        0x6A09E667F3BCC908UL, 0xBB67AE8584CAA73BUL, 0x3C6EF372FE94F82BUL, 0xA54FF53A5F1D36F1UL,
        0x510E527FADE682D1UL, 0x9B05688C2B3E6C1FUL, 0x1F83D9ABFB41BD6BUL, 0x5BE0CD19137E2179UL,
    ];

    /// <summary>Compresses <paramref name="blocks"/> consecutive 128-byte blocks into one state of eight words.</summary>
    public static void Compress(ref ulong state, ref byte data, nint blocks) => CompressScalar(ref state, ref data, blocks);

    /// <summary>
    /// Compresses one 128-byte block into each of eight states. The states are kept word by word (64 elements);
    /// the block of state k starts at <paramref name="data"/> plus k times <paramref name="stride"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CompressX8(ref ulong states, ref byte data, nint stride)
    {
        if (UseAvx512) CompressX8Avx512(ref states, ref data, stride);
        else if (Avx2.IsSupported) CompressX8Avx2(ref states, ref data, stride);
        else CompressX8Scalar(ref states, ref data, stride);
    }

    /// <summary>
    /// Compresses one block into each of eight states, with the blocks given as message words kept word by word
    /// (128 elements): element 8 * i + k is word i of the block of state k, the number that the big-endian bytes
    /// 8i to 8i + 7 of that block stand for.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CompressX8(ref ulong states, ref ulong words)
    {
        if (UseAvx512) CompressX8Avx512(ref states, ref words);
        else if (Avx2.IsSupported) CompressX8Avx2(ref states, ref words);
        else CompressX8Scalar(ref states, ref words);
    }

    [SkipLocalsInit]
    internal static void CompressX8Avx512(ref ulong states, ref byte data, nint stride)
    {
        Span<ulong> words = stackalloc ulong[Width * BlockWords];
        ref ulong w = ref MemoryMarshal.GetReference(words);
        Transpose8x8Avx512(ref data, stride, ref w);
        Transpose8x8Avx512(ref Unsafe.Add(ref data, 64), stride, ref Unsafe.Add(ref w, 8 * Width));
        CompressX8Avx512(ref states, ref w);
    }

    [SkipLocalsInit]
    internal static void CompressX8Avx2(ref ulong states, ref byte data, nint stride)
    {
        Span<ulong> words = stackalloc ulong[Width * BlockWords];
        ref ulong w = ref MemoryMarshal.GetReference(words);
        for (int group = 0; group < 2; group++)
        {
            ref byte rows = ref Unsafe.Add(ref data, 4 * group * stride);
            for (int quarter = 0; quarter < 4; quarter++)
                Transpose4x4Avx2(ref Unsafe.Add(ref rows, 32 * quarter), stride, ref Unsafe.Add(ref w, 4 * Width * quarter + 4 * group));
        }
        CompressX4Avx2(ref states, ref w);
        CompressX4Avx2(ref Unsafe.Add(ref states, 4), ref Unsafe.Add(ref w, 4));
    }

    internal static void CompressX8Avx2(ref ulong states, ref ulong words)
    {
        CompressX4Avx2(ref states, ref words);
        CompressX4Avx2(ref Unsafe.Add(ref states, 4), ref Unsafe.Add(ref words, 4));
    }

    [SkipLocalsInit]
    internal static void CompressX8Scalar(ref ulong states, ref byte data, nint stride)
    {
        Span<ulong> one = stackalloc ulong[StateWords];
        ref ulong s = ref MemoryMarshal.GetReference(one);
        for (nint k = 0; k < Width; k++)
        {
            for (nint i = 0; i < StateWords; i++) Unsafe.Add(ref s, i) = Unsafe.Add(ref states, Width * i + k);
            CompressScalar(ref s, ref Unsafe.Add(ref data, k * stride), 1);
            for (nint i = 0; i < StateWords; i++) Unsafe.Add(ref states, Width * i + k) = Unsafe.Add(ref s, i);
        }
    }

    [SkipLocalsInit]
    internal static void CompressX8Scalar(ref ulong states, ref ulong words)
    {
        Span<ulong> one = stackalloc ulong[StateWords];
        ref ulong s = ref MemoryMarshal.GetReference(one);
        for (nint k = 0; k < Width; k++)
        {
            for (nint i = 0; i < StateWords; i++) Unsafe.Add(ref s, i) = Unsafe.Add(ref states, Width * i + k);
            CompressWordsScalar(ref s, ref Unsafe.Add(ref words, k), Width);
            for (nint i = 0; i < StateWords; i++) Unsafe.Add(ref states, Width * i + k) = Unsafe.Add(ref s, i);
        }
    }

    /// <summary>SHA-512 of one message.</summary>
    public static void Hash(ReadOnlySpan<byte> input, Span<byte> output) => HashFrom(InitialState, 0, input, output[..64]);

    /// <summary>
    /// Finishes a hash that has already compressed <paramref name="prefixBytes"/> bytes (a multiple of 128) into
    /// <paramref name="state"/>: adds <paramref name="input"/>, pads, and writes the first bytes of the result.
    /// The given state is not changed.
    /// </summary>
    [SkipLocalsInit]
    public static void HashFrom(ReadOnlySpan<ulong> state, ulong prefixBytes, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (output.Length > 64) throw new ArgumentOutOfRangeException(nameof(output));
        Span<ulong> s = stackalloc ulong[StateWords];
        state[..StateWords].CopyTo(s);
        ref ulong s0 = ref MemoryMarshal.GetReference(s);
        int whole = input.Length / BlockSize, rest = input.Length - whole * BlockSize;
        if (whole > 0) CompressScalar(ref s0, ref MemoryMarshal.GetReference(input), whole);
        // The last block or two are built as words, not bytes: writing bytes and reading words would stall.
        int count = rest + 17 <= BlockSize ? BlockWords : 2 * BlockWords, full = rest >> 3, odd = rest & 7;
        Span<ulong> w = stackalloc ulong[2 * BlockWords];
        ref byte tail = ref Unsafe.Add(ref MemoryMarshal.GetReference(input), whole * BlockSize);
        for (int i = 0; i < full; i++) w[i] = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref tail, 8 * i)));
        ulong partial = 0x80UL << (56 - 8 * odd);
        for (int j = 0; j < odd; j++) partial |= (ulong)Unsafe.Add(ref tail, 8 * full + j) << (56 - 8 * j);
        w[full] = partial;
        w[(full + 1)..count].Clear();
        w[count - 1] = (prefixBytes + (ulong)input.Length) * 8;
        ref ulong w0 = ref MemoryMarshal.GetReference(w);
        CompressWordsScalar(ref s0, ref w0, 1);
        if (count > BlockWords) CompressWordsScalar(ref s0, ref Unsafe.Add(ref w0, BlockWords), 1);
        WriteDigest(s, output);
    }

    /// <summary>
    /// Eight messages of the same length, each continuing from the same state; see <see cref="HashFrom"/>. The
    /// messages lie one after another in <paramref name="inputs"/>, the results one after another in
    /// <paramref name="outputs"/>, each cut to <paramref name="outputLength"/> bytes.
    /// </summary>
    public static void HashX8(ReadOnlySpan<ulong> state, ulong prefixBytes, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(state.Length, StateWords, nameof(state));
        ArgumentOutOfRangeException.ThrowIfNegative(inputLength);
        ArgumentOutOfRangeException.ThrowIfNegative(outputLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputs.Length, (long)Width * inputLength, nameof(inputs));
        ArgumentOutOfRangeException.ThrowIfLessThan(outputs.Length, (long)Width * outputLength, nameof(outputs));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(outputLength, 64, nameof(outputLength));
        if (UseAvx512) HashX8Avx512(state, prefixBytes, inputs, inputLength, outputs, outputLength);
        else HashX8Portable(state, prefixBytes, inputs, inputLength, outputs, outputLength);
    }

    /// <summary><see cref="HashX8"/> with AVX-512: the last block of each message is read with masked loads.</summary>
    [SkipLocalsInit]
    internal static unsafe void HashX8Avx512(ReadOnlySpan<ulong> state, ulong prefixBytes, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength)
    {
        Span<ulong> buffer = stackalloc ulong[Width * (StateWords + BlockWords)];
        ref ulong s = ref MemoryMarshal.GetReference(buffer);
        ref ulong w = ref Unsafe.Add(ref s, Width * StateWords);
        for (int i = 0; i < StateWords; i++) Vector512.Create(state[i]).StoreUnsafe(ref s, (nuint)(Width * i));
        int whole = inputLength / BlockSize, rest = inputLength - whole * BlockSize;
        ulong bits = (prefixBytes + (ulong)inputLength) * 8;
        bool oneBlock = rest + 17 <= BlockSize;
        Vector512<byte> index = Vector512<byte>.Indices, end = Vector512.Create((byte)rest), high = Vector512.Create((byte)(rest - 64));
        Vector512<byte> mask0 = Vector512.LessThan(index, end);
        Vector512<byte> pad0 = Vector512.Equals(index, end) & Vector512.Create((byte)0x80);
        Vector512<byte> mask1 = rest > 64 ? Vector512.LessThan(index, high) : Vector512<byte>.Zero;
        Vector512<byte> pad1 = rest >= 64 ? Vector512.Equals(index, high) & Vector512.Create((byte)0x80) : Vector512<byte>.Zero;
        if (oneBlock) pad1 |= Vector512.Create(0UL, 0, 0, 0, 0, 0, 0, BinaryPrimitives.ReverseEndianness(bits)).AsByte();
        fixed (byte* input = inputs)
        {
            for (int block = 0; block < whole; block++)
                CompressX8Avx512(ref s, ref Unsafe.AsRef<byte>(input + block * BlockSize), inputLength);
            // With nothing to read, the masked loads get a valid address all the same.
            bool read = rest > 0;
            byte* tail = read ? input + whole * BlockSize : (byte*)Unsafe.AsPointer(ref w);
            nint stride = read ? inputLength : 0;
            Transpose8x8Avx512(tail, stride, mask0, pad0, ref w);
            Transpose8x8Avx512(read ? tail + 64 : tail, stride, mask1, pad1, ref Unsafe.Add(ref w, 8 * Width));
        }
        CompressX8Avx512(ref s, ref w);
        if (!oneBlock)
        {
            for (int i = 0; i < BlockWords - 1; i++) Vector512<ulong>.Zero.StoreUnsafe(ref w, (nuint)(Width * i));
            Vector512.Create(bits).StoreUnsafe(ref w, Width * 15);
            CompressX8Avx512(ref s, ref w);
        }
        if (outputLength == 64) StoreX8Avx512(ref s, ref MemoryMarshal.GetReference(outputs));
        else
        {
            Span<byte> full = stackalloc byte[Width * 64];
            ref byte f = ref MemoryMarshal.GetReference(full);
            StoreX8Avx512(ref s, ref f);
            ref byte o = ref MemoryMarshal.GetReference(outputs);
            for (int k = 0; k < Width; k++)
            {
                ref byte source = ref Unsafe.Add(ref f, 64 * k);
                ref byte target = ref Unsafe.Add(ref o, k * outputLength);
                if (outputLength >= 32)
                {
                    Unsafe.WriteUnaligned(ref target, Unsafe.ReadUnaligned<Vector256<byte>>(ref source));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, outputLength - 32), Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref source, outputLength - 32)));
                }
                else Sha256.CopyShort(ref source, ref target, outputLength);
            }
        }
    }

    /// <summary><see cref="HashX8"/> without AVX-512: the last blocks are copied, padded and compressed.</summary>
    [SkipLocalsInit]
    internal static void HashX8Portable(ReadOnlySpan<ulong> state, ulong prefixBytes, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength)
    {
        Span<ulong> states = stackalloc ulong[Width * StateWords];
        ref ulong s = ref MemoryMarshal.GetReference(states);
        for (int i = 0; i < StateWords; i++) states.Slice(Width * i, Width).Fill(state[i]);
        int whole = inputLength / BlockSize, rest = inputLength - whole * BlockSize;
        ref byte input = ref MemoryMarshal.GetReference(inputs);
        for (int block = 0; block < whole; block++)
            CompressX8(ref s, ref Unsafe.Add(ref input, block * BlockSize), inputLength);
        int stride = rest + 17 <= BlockSize ? BlockSize : 2 * BlockSize;
        Span<byte> last = stackalloc byte[Width * 2 * BlockSize];
        ref byte l = ref MemoryMarshal.GetReference(last);
        Sha2Tails.Build(inputs, inputLength, Width, BlockSize, (prefixBytes + (ulong)inputLength) * 8, last, stride);
        CompressX8(ref s, ref l, stride);
        if (stride > BlockSize) CompressX8(ref s, ref Unsafe.Add(ref l, BlockSize), stride);
        ref byte full = ref l;
        for (int k = 0; k < Width; k++)
            for (int i = 0; i < StateWords; i++)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref full, 64 * k + 8 * i), BinaryPrimitives.ReverseEndianness(Unsafe.Add(ref s, Width * i + k)));
        ref byte o = ref MemoryMarshal.GetReference(outputs);
        for (int k = 0; k < Width; k++)
        {
            ref byte source = ref Unsafe.Add(ref full, 64 * k);
            ref byte target = ref Unsafe.Add(ref o, k * outputLength);
            if (outputLength > 32)
            {
                Sha256.CopyShort(ref source, ref target, 32);
                Sha256.CopyShort(ref Unsafe.Add(ref source, outputLength - 32), ref Unsafe.Add(ref target, outputLength - 32), 32);
            }
            else Sha256.CopyShort(ref source, ref target, outputLength);
        }
    }

    /// <summary>Writes the first bytes of the big-endian digest of one state.</summary>
    [SkipLocalsInit]
    private static void WriteDigest(ReadOnlySpan<ulong> state, Span<byte> output)
    {
        Span<byte> full = stackalloc byte[64];
        Span<byte> target = output.Length == 64 ? output : full;
        for (int i = 0; i < StateWords; i++) BinaryPrimitives.WriteUInt64BigEndian(target[(8 * i)..], state[i]);
        if (output.Length != 64) full[..output.Length].CopyTo(output);
    }
}

/// <summary>The padded last blocks of several messages of one length, for the hash helpers without AVX-512.</summary>
internal static class Sha2Tails
{
    /// <summary>
    /// Writes the last one or two blocks of each of <paramref name="count"/> messages of <paramref name="inputLength"/>
    /// bytes, with the padding of FIPS 180-4 (0x80, zeros, the length <paramref name="bits"/> in the last eight
    /// bytes), to <paramref name="last"/>, <paramref name="stride"/> bytes apart. With 256-bit vectors each block is
    /// put together in registers and written in whole registers, which the compression then reads back at once.
    /// </summary>
    [SkipLocalsInit]
    internal static void Build(ReadOnlySpan<byte> inputs, int inputLength, int count, int blockSize, ulong bits, Span<byte> last, int stride)
    {
        int whole = inputLength / blockSize, rest = inputLength - whole * blockSize, covered = (rest + 31) & ~31;
        Span<byte> pattern = stackalloc byte[4 * 64];
        pattern = pattern[..stride];
        pattern.Clear();
        pattern[rest] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(pattern[(stride - 8)..], bits);
        ref byte input = ref MemoryMarshal.GetReference(inputs);
        ref byte pad = ref MemoryMarshal.GetReference(pattern);
        ref byte target = ref MemoryMarshal.GetReference(last);
        for (int k = 0; k < count; k++)
        {
            int offset = k * inputLength + whole * blockSize;
            ref byte source = ref Unsafe.Add(ref input, offset);
            ref byte block = ref Unsafe.Add(ref target, k * stride);
            if (Vector256.IsHardwareAccelerated && offset + covered <= inputs.Length)
            {
                for (int j = 0; j < stride; j += 32)
                {
                    Vector256<byte> padding = Vector256.LoadUnsafe(ref pad, (nuint)j);
                    if (j < rest)
                    {
                        Vector256<byte> mask = Vector256.LessThan(Vector256<byte>.Indices + Vector256.Create((byte)j), Vector256.Create((byte)rest));
                        padding = Vector256.ConditionalSelect(mask, Vector256.LoadUnsafe(ref source, (nuint)j), padding);
                    }
                    padding.StoreUnsafe(ref block, (nuint)j);
                }
            }
            else
            {
                pattern.CopyTo(last.Slice(k * stride, stride));
                inputs.Slice(offset, rest).CopyTo(last.Slice(k * stride, rest));
            }
        }
    }
}
