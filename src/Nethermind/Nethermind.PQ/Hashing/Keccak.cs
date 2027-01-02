// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Nethermind.PQ.Hashing;

/// <summary>
/// The sponge functions built on Keccak-f[1600]: Keccak-256 as Ethereum uses it, SHA3 and SHAKE of FIPS 202.
/// </summary>
/// <remarks>
/// A function is named by its rate in bytes and by the suffix byte that is added after the message: 0x01 for the
/// original Keccak, 0x06 for SHA3, 0x1F for SHAKE. The methods with X8 in the name hash eight messages of one length
/// at once; they are the reason this class exists, because a hash-based signature spends nearly all of its time on
/// many short hashes that do not depend on one another.
/// </remarks>
public static class Keccak
{
    /// <summary>The rate of Keccak-256, SHA3-256 and SHAKE256 in bytes.</summary>
    public const int Rate256 = 136;

    /// <summary>The rate of SHAKE128 in bytes.</summary>
    public const int Rate128 = 168;

    /// <summary>The suffix byte of the original Keccak padding.</summary>
    public const byte KeccakSuffix = 0x01;

    /// <summary>The suffix byte of SHA3.</summary>
    public const byte Sha3Suffix = 0x06;

    /// <summary>The suffix byte of SHAKE.</summary>
    public const byte ShakeSuffix = 0x1F;

    /// <summary>Keccak-256 with the original padding: the hash function of Ethereum.</summary>
    public static void Keccak256(ReadOnlySpan<byte> input, Span<byte> output) => Hash(Rate256, KeccakSuffix, input, output[..32]);

    /// <summary>SHA3-256 of FIPS 202.</summary>
    public static void Sha3_256(ReadOnlySpan<byte> input, Span<byte> output) => Hash(Rate256, Sha3Suffix, input, output[..32]);

    /// <summary>SHAKE256 of FIPS 202; the output can have any length.</summary>
    public static void Shake256(ReadOnlySpan<byte> input, Span<byte> output) => Hash(Rate256, ShakeSuffix, input, output);

    /// <summary>SHAKE128 of FIPS 202; the output can have any length.</summary>
    public static void Shake128(ReadOnlySpan<byte> input, Span<byte> output) => Hash(Rate128, ShakeSuffix, input, output);

    /// <summary>Hashes one message with the sponge of the given rate and suffix.</summary>
    [SkipLocalsInit]
    public static void Hash(int rate, byte suffix, ReadOnlySpan<byte> input, Span<byte> output)
    {
        CheckRate(rate);
        Span<ulong> state = stackalloc ulong[KeccakF1600.Lanes];
        state.Clear();
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ref byte source = ref MemoryMarshal.GetReference(input);
        int lanes = rate / 8, length = input.Length;
        for (; length >= rate; length -= rate, source = ref Unsafe.Add(ref source, rate))
        {
            for (int i = 0; i < lanes; i++) Unsafe.Add(ref s, i) ^= ReadLane(ref Unsafe.Add(ref source, 8 * i));
            KeccakF1600.Permute(ref s);
        }
        int whole = length >> 3, tail = length & 7;
        for (int i = 0; i < whole; i++) Unsafe.Add(ref s, i) ^= ReadLane(ref Unsafe.Add(ref source, 8 * i));
        ulong last = suffix;
        for (int j = tail - 1; j >= 0; j--) last = (last << 8) | Unsafe.Add(ref source, 8 * whole + j);
        Unsafe.Add(ref s, whole) ^= last;
        Unsafe.Add(ref s, lanes - 1) ^= 0x8000_0000_0000_0000UL;
        if (output.Length <= Math.Min(32, rate)) KeccakF1600.PermuteFirst4(ref s);
        else KeccakF1600.Permute(ref s);
        while (true)
        {
            int take = Math.Min(rate, output.Length);
            WriteLanes(ref s, output[..take]);
            output = output[take..];
            if (output.IsEmpty) break;
            KeccakF1600.Permute(ref s);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadLane(ref byte source) => Unsafe.ReadUnaligned<ulong>(ref source);

    /// <summary>Writes the first bytes of consecutive lanes that are <paramref name="stride"/> elements apart.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteLanes(ref ulong lanes, Span<byte> output, int stride = 1)
    {
        ref byte target = ref MemoryMarshal.GetReference(output);
        int whole = output.Length >> 3;
        for (int i = 0; i < whole; i++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, 8 * i), Unsafe.Add(ref lanes, i * stride));
        if ((output.Length & 7) != 0)
        {
            ulong lane = Unsafe.Add(ref lanes, whole * stride);
            for (int j = 8 * whole; j < output.Length; j++, lane >>= 8) Unsafe.Add(ref target, j) = (byte)lane;
        }
    }

    /// <summary>
    /// Hashes eight messages of the same length. The messages lie one after another in <paramref name="inputs"/>,
    /// the results one after another in <paramref name="outputs"/>.
    /// </summary>
    /// <param name="rate">The rate in bytes: a multiple of eight, at most 192.</param>
    /// <param name="suffix">The suffix byte.</param>
    /// <param name="inputs">Eight messages of <paramref name="inputLength"/> bytes each.</param>
    /// <param name="inputLength">The length of one message.</param>
    /// <param name="outputs">Room for eight results of <paramref name="outputLength"/> bytes each.</param>
    /// <param name="outputLength">The length of one result.</param>
    [SkipLocalsInit]
    public static void HashX8(int rate, byte suffix, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputLength);
        ArgumentOutOfRangeException.ThrowIfNegative(outputLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputs.Length, 8L * inputLength, nameof(inputs));
        ArgumentOutOfRangeException.ThrowIfLessThan(outputs.Length, 8L * outputLength, nameof(outputs));
        CheckRate(rate);
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        state.Clear();
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ref byte source = ref MemoryMarshal.GetReference(inputs);
        int lanes = rate / 8, length = inputLength;
        for (; length >= rate; length -= rate, source = ref Unsafe.Add(ref source, rate))
        {
            for (int k = 0; k < 8; k++)
            {
                ref byte block = ref Unsafe.Add(ref source, k * inputLength);
                for (int i = 0; i < lanes; i++) Unsafe.Add(ref s, 8 * i + k) ^= ReadLane(ref Unsafe.Add(ref block, 8 * i));
            }
            KeccakF1600.PermuteX8(ref s);
        }
        int whole = length >> 3, tail = length & 7;
        for (int k = 0; k < 8; k++)
        {
            ref byte block = ref Unsafe.Add(ref source, k * inputLength);
            for (int i = 0; i < whole; i++) Unsafe.Add(ref s, 8 * i + k) ^= ReadLane(ref Unsafe.Add(ref block, 8 * i));
            ulong last = suffix;
            for (int j = tail - 1; j >= 0; j--) last = (last << 8) | Unsafe.Add(ref block, 8 * whole + j);
            Unsafe.Add(ref s, 8 * whole + k) ^= last;
            Unsafe.Add(ref s, 8 * (lanes - 1) + k) ^= 0x8000_0000_0000_0000UL;
        }
        if (outputLength <= Math.Min(32, rate)) KeccakF1600.PermuteX8First4(ref s);
        else KeccakF1600.PermuteX8(ref s);
        for (int written = 0; ;)
        {
            int take = Math.Min(rate, outputLength - written);
            for (int k = 0; k < 8; k++) WriteLanes(ref Unsafe.Add(ref s, k), outputs.Slice(k * outputLength + written, take), 8);
            written += take;
            if (written == outputLength) break;
            KeccakF1600.PermuteX8(ref s);
        }
    }

    /// <summary>Keccak-256 of eight messages of the same length; see <see cref="HashX8"/>.</summary>
    public static void Keccak256X8(ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength = 32) =>
        HashX8(Rate256, KeccakSuffix, inputs, inputLength, outputs, outputLength);

    /// <summary>SHAKE256 of eight messages of the same length; see <see cref="HashX8"/>.</summary>
    public static void Shake256X8(ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int outputLength) =>
        HashX8(Rate256, ShakeSuffix, inputs, inputLength, outputs, outputLength);

    internal static void CheckRate(int rate)
    {
        if (rate <= 0 || rate > 192 || (rate & 7) != 0) throw new ArgumentOutOfRangeException(nameof(rate));
    }
}

/// <summary>
/// One sponge: absorb any number of pieces, then squeeze any number of pieces. Lives on the stack.
/// </summary>
public ref struct KeccakSponge
{
    private State _state;
    private readonly int _rate;
    private readonly byte _suffix;
    private int _position;
    private bool _squeezing;

    [InlineArray(KeccakF1600.Lanes)]
    private struct State
    {
        private ulong _lane;
    }

    /// <summary>Starts a sponge with the given rate in bytes and suffix byte.</summary>
    public KeccakSponge(int rate, byte suffix)
    {
        Keccak.CheckRate(rate);
        _rate = rate;
        _suffix = suffix;
    }

    /// <summary>Adds a piece of the message.</summary>
    public void Absorb(scoped ReadOnlySpan<byte> input)
    {
        if (_squeezing) throw new InvalidOperationException("The sponge is already being squeezed.");
        Span<ulong> state = _state;
        int position = _position;
        while (!input.IsEmpty)
        {
            if ((position & 7) == 0 && input.Length >= 8 && position + 8 <= _rate)
            {
                state[position >> 3] ^= BinaryPrimitives.ReadUInt64LittleEndian(input);
                input = input[8..];
                position += 8;
            }
            else
            {
                state[position >> 3] ^= (ulong)input[0] << (8 * (position & 7));
                input = input[1..];
                position++;
            }
            if (position == _rate)
            {
                KeccakF1600.Permute(ref state[0]);
                position = 0;
            }
        }
        _position = position;
    }

    /// <summary>Takes the next piece of the output. The first call ends the message.</summary>
    public void Squeeze(scoped Span<byte> output)
    {
        Span<ulong> state = _state;
        if (!_squeezing)
        {
            state[_position >> 3] ^= (ulong)_suffix << (8 * (_position & 7));
            state[(_rate - 1) >> 3] ^= 0x80UL << (8 * ((_rate - 1) & 7));
            KeccakF1600.Permute(ref state[0]);
            _position = 0;
            _squeezing = true;
        }
        int position = _position;
        while (!output.IsEmpty)
        {
            if (position == _rate)
            {
                KeccakF1600.Permute(ref state[0]);
                position = 0;
            }
            if ((position & 7) == 0 && output.Length >= 8 && position + 8 <= _rate)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(output, state[position >> 3]);
                output = output[8..];
                position += 8;
            }
            else
            {
                output[0] = (byte)(state[position >> 3] >> (8 * (position & 7)));
                output = output[1..];
                position++;
            }
        }
        _position = position;
    }

    /// <summary>Clears the state, for a sponge that absorbed secret data, and starts a new message.</summary>
    public void Clear()
    {
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes((Span<ulong>)_state));
        _position = 0;
        _squeezing = false;
    }
}
