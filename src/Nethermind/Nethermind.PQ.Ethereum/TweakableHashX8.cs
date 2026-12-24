// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum;

/// <summary>
/// The tweakable hash of leanSPHINCS and leanXMSS, the first 20 bytes of Keccak-256(P ‖ ADRS ‖ x), eight at a time
/// with the inputs kept as Keccak lanes.
/// </summary>
/// <remarks>
/// P is 20 bytes, the compressed address ADRS of FIPS 205 is 22 and a value is 20, so x starts 16 bits into lane 5.
/// The result of a chain step is the value of the next one: a few shifts put it in place, and it never becomes bytes.
/// The permutation leaves lanes 4 to 24 as they were, so the padding and most of the address are written only once.
/// </remarks>
internal static class TweakableHashX8
{
    internal const int N = 20;
    internal const int Prefix = N + 22;                          // P ‖ ADRS
    private const int Width = KeccakF1600.Width;
    private const int LastRateLane = Keccak.Rate256 / sizeof(ulong) - 1;
    private const int MaxChains = 8 * 80;                        // eight leanXMSS keys
    private const int MaxSteps = 15;                             // a leanSPHINCS chain

    // What the walk keeps of its eight chains: lanes 0 to 3 of their inputs, the three lanes of their values, and
    // their positions where lane 5 has them, in its second byte.
    private const int Values = 4 * Width, Positions = 7 * Width, WalkSize = 8 * Width;
    private const int PositionShift = 8;

    /// <summary>
    /// Moves chains from one position to another. Chain i of owner k has the address of prefix k with i as word 2 and
    /// the position as word 3; its value is at k * stride + i * N.
    /// </summary>
    /// <param name="prefixes">P ‖ ADRS of every owner, with words 2 and 3 zero.</param>
    /// <param name="chains">The number of chains of one owner, at most 256.</param>
    /// <param name="values">The values at the first positions, replaced by those at the last ones.</param>
    /// <param name="stride">The distance between the values of two owners.</param>
    /// <param name="from">The first position of every chain, owner by owner.</param>
    /// <param name="to">The last position of every chain, at most 15 and not below the first.</param>
    [SkipLocalsInit]
    internal static void Walk(ReadOnlySpan<byte> prefixes, int chains, Span<byte> values, int stride,
        ReadOnlySpan<byte> from, ReadOnlySpan<byte> to)
    {
        Debug.Assert(from.Length <= MaxChains && from.Length == to.Length);

        // The longest walks first, so that the eight lanes run out of work at about the same time.
        Span<int> starts = stackalloc int[MaxSteps + 2];
        Span<ushort> order = stackalloc ushort[MaxChains];
        starts.Clear();
        for (int c = 0; c < from.Length; c++) starts[MaxSteps - (to[c] - from[c]) + 1]++;
        for (int i = 1; i < starts.Length; i++) starts[i] += starts[i - 1];
        int count = starts[MaxSteps];
        for (int c = 0; c < from.Length; c++) order[starts[MaxSteps - (to[c] - from[c])]++] = (ushort)c;

        Span<ulong> state = stackalloc ulong[Width * KeccakF1600.Lanes];
        Span<ulong> walk = stackalloc ulong[WalkSize];
        Span<int> remaining = stackalloc int[Width];
        Span<int> targets = stackalloc int[Width];
        state.Clear();
        walk.Clear();
        state.Slice(LastRateLane * Width, Width).Fill(1UL << 63);
        remaining.Clear();

        int next = 0, active = 0;
        while (true)
        {
            int run = int.MaxValue;
            for (int k = 0; k < Width; k++)
            {
                if (remaining[k] == 0 && next < count)
                {
                    int chain = order[next++], owner = chain / chains, index = chain - owner * chains;
                    targets[k] = owner * stride + index * N;
                    remaining[k] = to[chain] - from[chain];
                    active++;

                    ReadOnlySpan<byte> prefix = prefixes.Slice(owner * Prefix, Prefix), value = values.Slice(targets[k], N);
                    for (int i = 0; i < 4; i++) walk[i * Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(prefix[(8 * i)..]);
                    state[4 * Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(prefix[32..]) | (ulong)index << 40;
                    walk[Values + k] = BinaryPrimitives.ReadUInt64LittleEndian(value);
                    walk[Values + Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(value[8..]);
                    walk[Values + 2 * Width + k] = BinaryPrimitives.ReadUInt32LittleEndian(value[16..]);
                    walk[Positions + k] = (ulong)from[chain] << PositionShift;
                }
                if (remaining[k] != 0) run = Math.Min(run, remaining[k]);
            }
            if (active == 0) break;

            Steps(ref MemoryMarshal.GetReference(state), ref MemoryMarshal.GetReference(walk), run);
            for (int k = 0; k < Width; k++)
            {
                if (remaining[k] == 0 || (remaining[k] -= run) != 0) continue;
                WriteValue(values.Slice(targets[k], N), walk[Values + k], walk[Values + Width + k], walk[Values + 2 * Width + k]);
                active--;
            }
        }
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(state));
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(walk));
    }

    /// <summary>Moves all eight chains by <paramref name="count"/> positions.</summary>
    private static void Steps(ref ulong state, ref ulong walk, int count)
    {
        Vector512<ulong> first = Vector512.LoadUnsafe(ref walk, Values);
        Vector512<ulong> second = Vector512.LoadUnsafe(ref walk, Values + Width);
        Vector512<ulong> third = Vector512.LoadUnsafe(ref walk, Values + 2 * Width);
        Vector512<ulong> position = Vector512.LoadUnsafe(ref walk, Positions);
        for (; count > 0; count--)
        {
            Vector512.LoadUnsafe(ref walk, 0).StoreUnsafe(ref state, 0);
            Vector512.LoadUnsafe(ref walk, Width).StoreUnsafe(ref state, Width);
            Vector512.LoadUnsafe(ref walk, 2 * Width).StoreUnsafe(ref state, 2 * Width);
            Vector512.LoadUnsafe(ref walk, 3 * Width).StoreUnsafe(ref state, 3 * Width);
            (position | first << 16).StoreUnsafe(ref state, 5 * Width);
            (first >>> 48 | second << 16).StoreUnsafe(ref state, 6 * Width);
            (second >>> 48 | third << 32 >>> 16 | Vector512.Create((ulong)Keccak.KeccakSuffix << 48)).StoreUnsafe(ref state, 7 * Width);
            KeccakF1600.PermuteX8First4(ref state);
            first = Vector512.LoadUnsafe(ref state, 0);
            second = Vector512.LoadUnsafe(ref state, Width);
            third = Vector512.LoadUnsafe(ref state, 2 * Width);
            position += Vector512.Create(1UL << PositionShift);
        }
        first.StoreUnsafe(ref walk, Values);
        second.StoreUnsafe(ref walk, Values + Width);
        third.StoreUnsafe(ref walk, Values + 2 * Width);
        position.StoreUnsafe(ref walk, Positions);
    }

    /// <summary>
    /// Hashes consecutive payloads of one value (leaves) or two (nodes). Payload j has the address of the prefix with
    /// <paramref name="word2"/> and <paramref name="word3"/> + j.
    /// </summary>
    /// <param name="prefix">P ‖ ADRS with words 2 and 3 zero.</param>
    /// <param name="word2">Word 2 of the addresses.</param>
    /// <param name="word3">Word 3 of the first address.</param>
    /// <param name="payloads">The payloads, one after another.</param>
    /// <param name="payloadSize">The size of one payload: <see cref="N"/> or twice that.</param>
    /// <param name="hashes">The results, <see cref="N"/> bytes each. Their number is the number of payloads.</param>
    [SkipLocalsInit]
    internal static void Hash(ReadOnlySpan<byte> prefix, uint word2, uint word3, ReadOnlySpan<byte> payloads, int payloadSize, Span<byte> hashes)
    {
        Debug.Assert(payloadSize is N or 2 * N);
        int count = hashes.Length / N, done = 0;

        // Leave a lane idle only when that is no slower than one hash after another.
        if (Width - count <= KeccakF1600.VectorWidth)
        {
            Span<ulong> state = stackalloc ulong[Width * KeccakF1600.Lanes];
            state.Clear();
            state.Slice(LastRateLane * Width, Width).Fill(1UL << 63);
            ulong fourth = BinaryPrimitives.ReadUInt64LittleEndian(prefix[32..]) | (ulong)BinaryPrimitives.ReverseEndianness(word2) << 16;
            for (; done < count && Width - (count - done) <= KeccakF1600.VectorWidth; done += Width)
            {
                int used = Math.Min(Width, count - done);
                for (int i = 0; i < 4; i++) state.Slice(i * Width, Width).Fill(BinaryPrimitives.ReadUInt64LittleEndian(prefix[(8 * i)..]));
                for (int k = 0; k < used; k++)
                {
                    ReadOnlySpan<byte> payload = payloads.Slice((done + k) * payloadSize, payloadSize);
                    uint word = BinaryPrimitives.ReverseEndianness(word3 + (uint)(done + k));
                    state[4 * Width + k] = fourth | (ulong)word << 48;
                    state[5 * Width + k] = word >> 16 | BinaryPrimitives.ReadUInt64LittleEndian(payload) << 16;
                    state[6 * Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(payload[6..]);
                    if (payloadSize == N)
                    {
                        state[7 * Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(payload[12..]) >> 16 | (ulong)Keccak.KeccakSuffix << 48;
                        continue;
                    }
                    state[7 * Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(payload[14..]);
                    state[8 * Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(payload[22..]);
                    state[9 * Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(payload[30..]);
                    state[10 * Width + k] = BinaryPrimitives.ReadUInt16LittleEndian(payload[38..]) | (ulong)Keccak.KeccakSuffix << 16;
                }
                KeccakF1600.PermuteX8First4(ref MemoryMarshal.GetReference(state));
                for (int k = 0; k < used; k++)
                    WriteValue(hashes.Slice((done + k) * N, N), state[k], state[Width + k], state[2 * Width + k]);
            }
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(state));
        }

        if (done >= count) return;
        Span<byte> input = stackalloc byte[Prefix + 2 * N];
        prefix[..Prefix].CopyTo(input);
        BinaryPrimitives.WriteUInt32BigEndian(input[(Prefix - 8)..], word2);
        for (; done < count; done++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(input[(Prefix - 4)..], word3 + (uint)done);
            payloads.Slice(done * payloadSize, payloadSize).CopyTo(input[Prefix..]);
            Keccak.Hash(Keccak.Rate256, Keccak.KeccakSuffix, input[..(Prefix + payloadSize)], hashes.Slice(done * N, N));
        }
        CryptographicOperations.ZeroMemory(input);
    }

    /// <summary>Sets eight states to the same message, padded for Keccak-256. It must fit in one block.</summary>
    internal static void Fill(Span<ulong> states, ReadOnlySpan<byte> message)
    {
        Span<byte> block = stackalloc byte[Keccak.Rate256];
        block.Clear();
        message.CopyTo(block);
        block[message.Length] = Keccak.KeccakSuffix;
        block[^1] |= 0x80;
        states.Clear();
        for (int i = 0; i <= LastRateLane; i++)
            states.Slice(i * Width, Width).Fill(BinaryPrimitives.ReadUInt64LittleEndian(block[(8 * i)..]));
    }

    private static void WriteValue(Span<byte> value, ulong first, ulong second, ulong third)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(value, first);
        BinaryPrimitives.WriteUInt64LittleEndian(value[8..], second);
        BinaryPrimitives.WriteUInt32LittleEndian(value[16..], (uint)third);
    }
}
