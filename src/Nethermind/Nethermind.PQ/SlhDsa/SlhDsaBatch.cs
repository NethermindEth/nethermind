// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.SlhDsa;

/// <summary>
/// A batch of independent calls of one tweakable hash function (F, PRF or H) of FIPS 205, one per slot. Each slot
/// keeps its address and its input; <see cref="Run"/> hashes all slots at once. The algorithms in
/// <see cref="SlhDsaCore"/> are generic over this interface and are compiled once per implementation, so the
/// calls below inline.
/// </summary>
internal interface ISlhDsaBatch
{
    /// <summary>The number of slots.</summary>
    int Width { get; }

    /// <summary>Sets up the batch for F and PRF (inputs of n bytes) or for H (inputs of 2n bytes).</summary>
    void Init(ref readonly SlhDsaContext context, bool twoInputs);

    /// <summary>
    /// Gives one slot the PK.seed of another key (for verifying signatures of different keys together). After
    /// <see cref="Init"/> every slot has the PK.seed of the context given there.
    /// </summary>
    void SetSeed(int slot, ref readonly SlhDsaContext context);

    /// <summary>Sets the whole address of a slot (the fields of FIPS 205, Section 4.2).</summary>
    void SetAddress(int slot, uint layer, ulong tree, uint type, uint keyPair, uint chain, uint hash);

    /// <summary>Sets the hash address (or tree index) of one slot.</summary>
    void SetHash(int slot, uint hash);

    /// <summary>Sets the chain address (or tree height) and the hash address of one slot; keeps the other fields.</summary>
    void SetChain(int slot, uint chain, uint hash);

    /// <summary>Sets the hash address (or tree index) of all slots.</summary>
    void SetHashAll(uint hash);

    /// <summary>Sets the type of all slots and keeps the other fields.</summary>
    void SetTypeAll(uint type);

    /// <summary>Sets the input of one slot: n bytes (or 2n for H).</summary>
    void SetInput(int slot, ReadOnlySpan<byte> input);

    /// <summary>Sets the input of one slot for H: two nodes of n bytes.</summary>
    void SetInput(int slot, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);

    /// <summary>Makes the output of the last run the input of the next one, in every slot (F and PRF only).</summary>
    void ChainAll();

    /// <summary>Makes the output of the last run the input of the next one, in one slot (F and PRF only).</summary>
    void Chain(int slot);

    /// <summary>Adds one to the hash address of every slot (F only; hash addresses stay below 255).</summary>
    void NextHashAll();

    /// <summary>Hashes the slots whose bits are set in <paramref name="active"/> (others may be hashed too).</summary>
    void Run(uint active);

    /// <summary>Copies the n-byte output of one slot.</summary>
    void GetOutput(int slot, Span<byte> output);
}

/// <summary>Stores of eight 64-bit lanes with the widest vectors the machine has.</summary>
internal static class SlhDsaLanes
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Fill(ref ulong destination, ulong value)
    {
        if (Vector512.IsHardwareAccelerated) Vector512.Create(value).StoreUnsafe(ref destination);
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> v = Vector256.Create(value);
            v.StoreUnsafe(ref destination);
            v.StoreUnsafe(ref destination, 4);
        }
        else for (int k = 0; k < 8; k++) Unsafe.Add(ref destination, k) = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Copy(ref ulong destination, ref ulong source)
    {
        if (Vector512.IsHardwareAccelerated) Vector512.LoadUnsafe(ref source).StoreUnsafe(ref destination);
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256.LoadUnsafe(ref source).StoreUnsafe(ref destination);
            Vector256.LoadUnsafe(ref source, 4).StoreUnsafe(ref destination, 4);
        }
        else for (int k = 0; k < 8; k++) Unsafe.Add(ref destination, k) = Unsafe.Add(ref source, k);
    }
}

/// <summary>
/// How many single compressions or permutations cost as much as one call of the many-state version, measured
/// once. A run with at most that many active slots is done one slot at a time. This changes only the speed.
/// </summary>
internal static class SlhDsaCalibration
{
    internal static int Keccak = Measure(
        () => { Span<ulong> s = stackalloc ulong[200]; s.Clear(); for (int i = 0; i < 32; i++) KeccakF1600.PermuteX8(ref s[0]); },
        () => { Span<ulong> s = stackalloc ulong[25]; s.Clear(); for (int i = 0; i < 32; i++) KeccakF1600.Permute(ref s[0]); }, 8);

    internal static int Sha256Limit = Measure(
        () => { Span<uint> s = stackalloc uint[128]; Span<byte> b = stackalloc byte[1024]; s.Clear(); b.Clear(); for (int i = 0; i < 32; i++) Sha256.CompressX16(ref s[0], ref b[0], 64); },
        () => { Span<uint> s = stackalloc uint[8]; Span<byte> b = stackalloc byte[64]; s.Clear(); b.Clear(); for (int i = 0; i < 32; i++) Sha256.Compress(ref s[0], ref b[0], 1); }, 16);

    internal static int Sha512Limit = Measure(
        () => { Span<ulong> s = stackalloc ulong[64]; Span<byte> b = stackalloc byte[1024]; s.Clear(); b.Clear(); for (int i = 0; i < 32; i++) Sha512.CompressX8(ref s[0], ref b[0], 128); },
        () => { Span<ulong> s = stackalloc ulong[8]; Span<byte> b = stackalloc byte[128]; s.Clear(); b.Clear(); for (int i = 0; i < 32; i++) Sha512.Compress(ref s[0], ref b[0], 1); }, 8);

    private static int Measure(Action many, Action one, int width)
    {
        many();
        one();
        double tMany = double.MaxValue, tOne = double.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long start = Stopwatch.GetTimestamp();
            many();
            tMany = Math.Min(tMany, Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            start = Stopwatch.GetTimestamp();
            one();
            tOne = Math.Min(tOne, Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        }
        return Math.Clamp((int)(tMany / tOne), 0, width - 1);
    }
}

[InlineArray(200)]
internal struct SlhDsaLanes200
{
    private ulong _element;
}

[InlineArray(64)]
internal struct SlhDsaLanes64
{
    private ulong _element;
}

[InlineArray(32)]
internal struct SlhDsaLanes32
{
    private ulong _element;
}

[InlineArray(256)]
internal struct SlhDsaWords256
{
    private uint _element;
}

[InlineArray(128)]
internal struct SlhDsaWords128
{
    private uint _element;
}

[InlineArray(128)]
internal struct SlhDsaLongs128
{
    private ulong _element;
}

/// <summary>
/// F, PRF and H of the SHAKE sets for eight slots: SHAKE256(PK.seed ‖ ADRS ‖ M) where the whole input is one
/// block of the sponge. The eight Keccak states are kept lane by lane (element 8 * lane + slot), and every lane is
/// written straight from the slot's address and input: PK.seed in lanes 0 to n/8 - 1, ADRS in the next four,
/// then M, then the padding. The output is the first n/8 lanes of the permuted state.
/// </summary>
[SkipLocalsInit]
internal struct SlhDsaShakeBatch : ISlhDsaBatch
{
    private SlhDsaLanes200 _state;
    private SlhDsaLanes32 _adrs;
    private SlhDsaLanes64 _input;
    private SlhDsaLanes32 _seed;
    private int _seedLanes, _inputLanes;

    /// <summary>For tests: 0 lets the engine choose; 1, 2, 3 force its scalar, AVX2 or AVX-512 path.</summary>
    internal static int KeccakPath;

    public readonly int Width => 8;

    public void Init(ref readonly SlhDsaContext context, bool twoInputs)
    {
        _seedLanes = context.P.N / 8;
        _inputLanes = twoInputs ? 2 * _seedLanes : _seedLanes;
        for (int j = 0; j < 4; j++) SlhDsaLanes.Fill(ref _seed[8 * j], context.SeedLanes[j]);
        ((Span<ulong>)_adrs).Clear();
        ((Span<ulong>)_input).Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSeed(int slot, ref readonly SlhDsaContext context)
    {
        for (int j = 0; j < _seedLanes; j++) _seed[8 * j + slot] = context.SeedLanes[j];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetAddress(int slot, uint layer, ulong tree, uint type, uint keyPair, uint chain, uint hash)
    {
        // Lanes are read little-endian; ADRS fields are big-endian. Lane 0: layer, then the four high bytes of
        // the 12-byte tree address (zero). Lane 1: the low eight bytes of the tree address.
        _adrs[slot] = BinaryPrimitives.ReverseEndianness(layer);
        _adrs[8 + slot] = BinaryPrimitives.ReverseEndianness(tree);
        _adrs[16 + slot] = BinaryPrimitives.ReverseEndianness(type) | (ulong)BinaryPrimitives.ReverseEndianness(keyPair) << 32;
        _adrs[24 + slot] = BinaryPrimitives.ReverseEndianness(chain) | (ulong)BinaryPrimitives.ReverseEndianness(hash) << 32;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHash(int slot, uint hash) =>
        _adrs[24 + slot] = (uint)_adrs[24 + slot] | (ulong)BinaryPrimitives.ReverseEndianness(hash) << 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetChain(int slot, uint chain, uint hash) =>
        _adrs[24 + slot] = BinaryPrimitives.ReverseEndianness(chain) | (ulong)BinaryPrimitives.ReverseEndianness(hash) << 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHashAll(uint hash)
    {
        ulong high = (ulong)BinaryPrimitives.ReverseEndianness(hash) << 32;
        ref ulong a = ref _adrs[24];
        if (Vector512.IsHardwareAccelerated)
            ((Vector512.LoadUnsafe(ref a) & Vector512.Create(0xFFFFFFFFUL)) | Vector512.Create(high)).StoreUnsafe(ref a);
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> low = Vector256.Create(0xFFFFFFFFUL), top = Vector256.Create(high);
            ((Vector256.LoadUnsafe(ref a) & low) | top).StoreUnsafe(ref a);
            ((Vector256.LoadUnsafe(ref a, 4) & low) | top).StoreUnsafe(ref a, 4);
        }
        else for (int k = 0; k < 8; k++) Unsafe.Add(ref a, k) = (uint)Unsafe.Add(ref a, k) | high;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTypeAll(uint type)
    {
        ulong low = BinaryPrimitives.ReverseEndianness(type);
        for (int k = 0; k < 8; k++) _adrs[16 + k] = (_adrs[16 + k] & 0xFFFFFFFF00000000UL) | low;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInput(int slot, ReadOnlySpan<byte> input)
    {
        for (int j = 0; j < _inputLanes; j++) _input[8 * j + slot] = BinaryPrimitives.ReadUInt64LittleEndian(input[(8 * j)..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInput(int slot, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int s = _seedLanes;
        for (int j = 0; j < s; j++)
        {
            _input[8 * j + slot] = BinaryPrimitives.ReadUInt64LittleEndian(left[(8 * j)..]);
            _input[8 * (s + j) + slot] = BinaryPrimitives.ReadUInt64LittleEndian(right[(8 * j)..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ChainAll()
    {
        for (int j = 0; j < _seedLanes; j++) SlhDsaLanes.Copy(ref _input[8 * j], ref _state[8 * j]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Chain(int slot)
    {
        for (int j = 0; j < _seedLanes; j++) _input[8 * j + slot] = _state[8 * j + slot];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void NextHashAll()
    {
        // The hash address is the last byte of ADRS: the top byte of lane 3.
        ref ulong a = ref _adrs[24];
        if (Vector512.IsHardwareAccelerated) (Vector512.LoadUnsafe(ref a) + Vector512.Create(1UL << 56)).StoreUnsafe(ref a);
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> one = Vector256.Create(1UL << 56);
            (Vector256.LoadUnsafe(ref a) + one).StoreUnsafe(ref a);
            (Vector256.LoadUnsafe(ref a, 4) + one).StoreUnsafe(ref a, 4);
        }
        else for (int k = 0; k < 8; k++) Unsafe.Add(ref a, k) += 1UL << 56;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Run(uint active)
    {
        ref ulong st = ref _state[0];
        int s = _seedLanes, lane = 0;
        for (; lane < s; lane++) SlhDsaLanes.Copy(ref Unsafe.Add(ref st, 8 * lane), ref _seed[8 * lane]);
        for (int j = 0; j < 4; j++, lane++) SlhDsaLanes.Copy(ref Unsafe.Add(ref st, 8 * lane), ref _adrs[8 * j]);
        for (int j = 0; j < _inputLanes; j++, lane++) SlhDsaLanes.Copy(ref Unsafe.Add(ref st, 8 * lane), ref _input[8 * j]);
        // Padding of SHAKE256 (rate 136 bytes = 17 lanes): 0x1F after the input, 0x80 in the last byte of the block.
        if (lane < 16)
        {
            SlhDsaLanes.Fill(ref Unsafe.Add(ref st, 8 * lane), 0x1F);
            for (lane++; lane < 16; lane++) SlhDsaLanes.Fill(ref Unsafe.Add(ref st, 8 * lane), 0);
            SlhDsaLanes.Fill(ref Unsafe.Add(ref st, 8 * 16), 0x8000000000000000UL);
        }
        else SlhDsaLanes.Fill(ref Unsafe.Add(ref st, 8 * 16), 0x800000000000001FUL);
        for (lane = 17; lane < KeccakF1600.Lanes; lane++) SlhDsaLanes.Fill(ref Unsafe.Add(ref st, 8 * lane), 0);

        if (BitOperations.PopCount(active) > SlhDsaCalibration.Keccak)
        {
            switch (KeccakPath)
            {
                case 1: KeccakF1600.PermuteX8Scalar(ref st); break;
                case 2: KeccakF1600.PermuteX8Avx2(ref st); break;
                case 3: KeccakF1600.PermuteX8Avx512(ref st); break;
                default: KeccakF1600.PermuteX8(ref st); break;
            }
        }
        else
        {
            Span<ulong> one = stackalloc ulong[KeccakF1600.Lanes];
            for (uint bits = active; bits != 0; bits &= bits - 1)
            {
                int k = BitOperations.TrailingZeroCount(bits);
                for (int i = 0; i < KeccakF1600.Lanes; i++) one[i] = Unsafe.Add(ref st, 8 * i + k);
                KeccakF1600.Permute(ref one[0]);
                for (int i = 0; i < s; i++) Unsafe.Add(ref st, 8 * i + k) = one[i];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void GetOutput(int slot, Span<byte> output)
    {
        for (int j = 0; j < _seedLanes; j++) BinaryPrimitives.WriteUInt64LittleEndian(output[(8 * j)..], _state[8 * j + slot]);
    }

    internal void Clear()
    {
        ((Span<ulong>)_state).Clear();
        ((Span<ulong>)_input).Clear();
    }
}

/// <summary>
/// F and PRF of all SHA2 sets, and H of the category 1 SHA2 sets, for sixteen slots: one SHA-256 compression of
/// ADRSc ‖ M (plus padding) from the state that has absorbed PK.seed ‖ 0^(64-n). Message words are kept word by
/// word (element 16 * word + slot) as big-endian 32-bit words, built straight from the address fields and from
/// the output words of the previous run: M starts at byte 22 of the block, so each word is two half words.
/// </summary>
[SkipLocalsInit]
internal struct SlhDsaSha256Batch : ISlhDsaBatch
{
    private SlhDsaWords256 _words;
    private SlhDsaWords128 _states;
    private SlhDsaWords128 _seeded;
    private int _inputWords, _outputWords;

    public readonly int Width => 16;

    public void Init(ref readonly SlhDsaContext context, bool twoInputs)
    {
        int n = context.P.N;
        _outputWords = n / 4;
        _inputWords = twoInputs ? 2 * _outputWords : _outputWords;
        for (int i = 0; i < 8; i++) ((Span<uint>)_seeded).Slice(16 * i, 16).Fill(context.Seeded256[i]);
        ((Span<uint>)_words).Clear();
        uint bits = (uint)(64 + 22 + 4 * _inputWords) * 8;
        for (int k = 0; k < 16; k++)
        {
            _words[16 * (5 + _inputWords) + k] = 0x8000;
            _words[16 * 15 + k] = bits;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSeed(int slot, ref readonly SlhDsaContext context)
    {
        for (int i = 0; i < 8; i++) _seeded[16 * i + slot] = context.Seeded256[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetAddress(int slot, uint layer, ulong tree, uint type, uint keyPair, uint chain, uint hash)
    {
        // ADRSc: layer (1 byte), tree (8), type (1), key pair (4), chain or height (4), hash or index (4).
        _words[slot] = layer << 24 | (uint)(tree >> 40);
        _words[16 + slot] = (uint)(tree >> 8);
        _words[32 + slot] = (uint)tree << 24 | (type & 0xFF) << 16 | keyPair >> 16;
        _words[48 + slot] = keyPair << 16 | chain >> 16;
        _words[64 + slot] = chain << 16 | hash >> 16;
        _words[80 + slot] = (_words[80 + slot] & 0xFFFF) | hash << 16;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHash(int slot, uint hash)
    {
        _words[64 + slot] = (_words[64 + slot] & 0xFFFF0000) | hash >> 16;
        _words[80 + slot] = (_words[80 + slot] & 0xFFFF) | hash << 16;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetChain(int slot, uint chain, uint hash)
    {
        _words[48 + slot] = (_words[48 + slot] & 0xFFFF0000) | chain >> 16;
        _words[64 + slot] = chain << 16 | hash >> 16;
        _words[80 + slot] = (_words[80 + slot] & 0xFFFF) | hash << 16;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHashAll(uint hash)
    {
        ref uint w4 = ref _words[64];
        ref uint w5 = ref _words[80];
        if (Vector512.IsHardwareAccelerated)
        {
            ((Vector512.LoadUnsafe(ref w4) & Vector512.Create(0xFFFF0000U)) | Vector512.Create(hash >> 16)).StoreUnsafe(ref w4);
            ((Vector512.LoadUnsafe(ref w5) & Vector512.Create(0xFFFFU)) | Vector512.Create(hash << 16)).StoreUnsafe(ref w5);
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<uint> keep4 = Vector256.Create(0xFFFF0000U), keep5 = Vector256.Create(0xFFFFU);
            Vector256<uint> high = Vector256.Create(hash >> 16), low = Vector256.Create(hash << 16);
            for (nuint half = 0; half < 16; half += 8)
            {
                ((Vector256.LoadUnsafe(ref w4, half) & keep4) | high).StoreUnsafe(ref w4, half);
                ((Vector256.LoadUnsafe(ref w5, half) & keep5) | low).StoreUnsafe(ref w5, half);
            }
        }
        else for (int k = 0; k < 16; k++) SetHash(k, hash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetTypeAll(uint type)
    {
        for (int k = 0; k < 16; k++) _words[32 + k] = (_words[32 + k] & 0xFF00FFFF) | (type & 0xFF) << 16;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInput(int slot, ReadOnlySpan<byte> input)
    {
        int count = _inputWords;
        uint previous = BinaryPrimitives.ReadUInt32BigEndian(input);
        _words[80 + slot] = (_words[80 + slot] & 0xFFFF0000) | previous >> 16;
        for (int j = 1; j < count; j++)
        {
            uint word = BinaryPrimitives.ReadUInt32BigEndian(input[(4 * j)..]);
            _words[16 * (5 + j) + slot] = previous << 16 | word >> 16;
            previous = word;
        }
        _words[16 * (5 + count) + slot] = previous << 16 | 0x8000;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInput(int slot, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int half = _outputWords, count = _inputWords;
        uint previous = BinaryPrimitives.ReadUInt32BigEndian(left);
        _words[80 + slot] = (_words[80 + slot] & 0xFFFF0000) | previous >> 16;
        for (int j = 1; j < count; j++)
        {
            uint word = j < half ? BinaryPrimitives.ReadUInt32BigEndian(left[(4 * j)..]) : BinaryPrimitives.ReadUInt32BigEndian(right[(4 * (j - half))..]);
            _words[16 * (5 + j) + slot] = previous << 16 | word >> 16;
            previous = word;
        }
        _words[16 * (5 + count) + slot] = previous << 16 | 0x8000;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ChainAll()
    {
        int count = _inputWords;
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<uint> previous = Vector512.LoadUnsafe(ref _states[0]);
            ref uint w5 = ref _words[80];
            ((Vector512.LoadUnsafe(ref w5) & Vector512.Create(0xFFFF0000U)) | (previous >>> 16)).StoreUnsafe(ref w5);
            for (int j = 1; j < count; j++)
            {
                Vector512<uint> word = Vector512.LoadUnsafe(ref _states[16 * j]);
                ((previous << 16) | (word >>> 16)).StoreUnsafe(ref _words[16 * (5 + j)]);
                previous = word;
            }
            ((previous << 16) | Vector512.Create(0x8000U)).StoreUnsafe(ref _words[16 * (5 + count)]);
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            for (nuint half = 0; half < 16; half += 8)
            {
                Vector256<uint> previous = Vector256.LoadUnsafe(ref _states[0], half);
                ref uint w5 = ref _words[80];
                ((Vector256.LoadUnsafe(ref w5, half) & Vector256.Create(0xFFFF0000U)) | (previous >>> 16)).StoreUnsafe(ref w5, half);
                for (int j = 1; j < count; j++)
                {
                    Vector256<uint> word = Vector256.LoadUnsafe(ref _states[16 * j], half);
                    ((previous << 16) | (word >>> 16)).StoreUnsafe(ref _words[16 * (5 + j)], half);
                    previous = word;
                }
                ((previous << 16) | Vector256.Create(0x8000U)).StoreUnsafe(ref _words[16 * (5 + count)], half);
            }
        }
        else for (int k = 0; k < 16; k++) Chain(k);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Chain(int slot)
    {
        int count = _inputWords;
        uint previous = _states[slot];
        _words[80 + slot] = (_words[80 + slot] & 0xFFFF0000) | previous >> 16;
        for (int j = 1; j < count; j++)
        {
            uint word = _states[16 * j + slot];
            _words[16 * (5 + j) + slot] = previous << 16 | word >> 16;
            previous = word;
        }
        _words[16 * (5 + count) + slot] = previous << 16 | 0x8000;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void NextHashAll()
    {
        // The hash address is bytes 18 to 21 of ADRSc: its low half word is the high half of word 5.
        ref uint w5 = ref _words[80];
        if (Vector512.IsHardwareAccelerated) (Vector512.LoadUnsafe(ref w5) + Vector512.Create(1U << 16)).StoreUnsafe(ref w5);
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<uint> one = Vector256.Create(1U << 16);
            (Vector256.LoadUnsafe(ref w5) + one).StoreUnsafe(ref w5);
            (Vector256.LoadUnsafe(ref w5, 8) + one).StoreUnsafe(ref w5, 8);
        }
        else for (int k = 0; k < 16; k++) Unsafe.Add(ref w5, k) += 1U << 16;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Run(uint active)
    {
        ref uint st = ref _states[0];
        if (Vector512.IsHardwareAccelerated)
            for (int i = 0; i < 8; i++) Vector512.LoadUnsafe(ref _seeded[16 * i]).StoreUnsafe(ref st, (nuint)(16 * i));
        else ((ReadOnlySpan<uint>)_seeded).CopyTo(_states);
        if (BitOperations.PopCount(active) > SlhDsaCalibration.Sha256Limit) SlhDsaSha2.CompressX16(ref st, ref _words[0]);
        else for (uint bits = active; bits != 0; bits &= bits - 1) SlhDsaSha2.CompressOne(ref st, ref _words[0], BitOperations.TrailingZeroCount(bits));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void GetOutput(int slot, Span<byte> output)
    {
        for (int j = 0; j < _outputWords; j++) BinaryPrimitives.WriteUInt32BigEndian(output[(4 * j)..], _states[16 * j + slot]);
    }

    internal void Clear()
    {
        ((Span<uint>)_words).Clear();
        ((Span<uint>)_states).Clear();
    }
}

/// <summary>
/// H of the category 3 and 5 SHA2 sets for eight slots: one SHA-512 compression of ADRSc ‖ M (plus padding) from
/// the state that has absorbed PK.seed ‖ 0^(128-n). Message words kept word by word (element 8 * word + slot).
/// F and PRF are not available here: they use SHA-256 (see <see cref="SlhDsaSha256Batch"/>).
/// </summary>
[SkipLocalsInit]
internal struct SlhDsaSha512Batch : ISlhDsaBatch
{
    private SlhDsaLongs128 _words;
    private SlhDsaLanes64 _states;
    private SlhDsaLanes64 _seeded;
    private int _inputWords, _outputWords;

    public readonly int Width => 8;

    public void Init(ref readonly SlhDsaContext context, bool twoInputs)
    {
        int n = context.P.N;
        if (!twoInputs) throw new InvalidOperationException("SHA-512 is only used for H.");
        _outputWords = n / 8;
        _inputWords = 2 * _outputWords;
        for (int i = 0; i < 8; i++) SlhDsaLanes.Fill(ref _seeded[8 * i], context.Seeded512[i]);
        ((Span<ulong>)_words).Clear();
        ulong bits = (ulong)(128 + 22 + 8 * _inputWords) * 8;
        for (int k = 0; k < 8; k++) _words[8 * 15 + k] = bits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSeed(int slot, ref readonly SlhDsaContext context)
    {
        for (int i = 0; i < 8; i++) _seeded[8 * i + slot] = context.Seeded512[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetAddress(int slot, uint layer, ulong tree, uint type, uint keyPair, uint chain, uint hash)
    {
        _words[slot] = (ulong)layer << 56 | tree >> 8;
        _words[8 + slot] = tree << 56 | (ulong)(type & 0xFF) << 48 | (ulong)keyPair << 16 | chain >> 16;
        _words[16 + slot] = (ulong)(chain & 0xFFFF) << 48 | (ulong)hash << 16 | (_words[16 + slot] & 0xFFFF);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHash(int slot, uint hash) =>
        _words[16 + slot] = (_words[16 + slot] & 0xFFFF00000000FFFFUL) | (ulong)hash << 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetChain(int slot, uint chain, uint hash)
    {
        _words[8 + slot] = (_words[8 + slot] & 0xFFFFFFFFFFFF0000UL) | chain >> 16;
        _words[16 + slot] = (ulong)(chain & 0xFFFF) << 48 | (ulong)hash << 16 | (_words[16 + slot] & 0xFFFF);
    }

    public void SetHashAll(uint hash)
    {
        for (int k = 0; k < 8; k++) SetHash(k, hash);
    }

    public void SetTypeAll(uint type)
    {
        for (int k = 0; k < 8; k++) _words[8 + k] = (_words[8 + k] & 0xFF00FFFFFFFFFFFFUL) | (ulong)(type & 0xFF) << 48;
    }

    public void SetInput(int slot, ReadOnlySpan<byte> input) => SetInput(slot, input, input[(8 * _outputWords)..]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInput(int slot, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int half = _outputWords, count = _inputWords;
        ulong previous = BinaryPrimitives.ReadUInt64BigEndian(left);
        _words[16 + slot] = (_words[16 + slot] & 0xFFFFFFFFFFFF0000UL) | previous >> 48;
        for (int j = 1; j < count; j++)
        {
            ulong word = j < half ? BinaryPrimitives.ReadUInt64BigEndian(left[(8 * j)..]) : BinaryPrimitives.ReadUInt64BigEndian(right[(8 * (j - half))..]);
            _words[8 * (2 + j) + slot] = previous << 16 | word >> 48;
            previous = word;
        }
        _words[8 * (2 + count) + slot] = previous << 16 | 0x8000;
    }

    public void ChainAll() => throw new InvalidOperationException("SHA-512 is only used for H.");

    public void Chain(int slot) => throw new InvalidOperationException("SHA-512 is only used for H.");

    public void NextHashAll() => throw new InvalidOperationException("SHA-512 is only used for H.");

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Run(uint active)
    {
        ref ulong st = ref _states[0];
        for (int i = 0; i < 8; i++) SlhDsaLanes.Copy(ref Unsafe.Add(ref st, 8 * i), ref _seeded[8 * i]);
        if (BitOperations.PopCount(active) > SlhDsaCalibration.Sha512Limit) SlhDsaSha2.CompressX8(ref st, ref _words[0]);
        else for (uint bits = active; bits != 0; bits &= bits - 1) SlhDsaSha2.CompressOne(ref st, ref _words[0], BitOperations.TrailingZeroCount(bits));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void GetOutput(int slot, Span<byte> output)
    {
        for (int j = 0; j < _outputWords; j++) BinaryPrimitives.WriteUInt64BigEndian(output[(8 * j)..], _states[8 * j + slot]);
    }

    internal void Clear()
    {
        ((Span<ulong>)_words).Clear();
        ((Span<ulong>)_states).Clear();
    }
}

/// <summary>
/// The bridge from message words kept word by word to the SHA-2 engines of <c>Hashing/Sha2.cs</c>, which take
/// them as they are (no transposition). <see cref="Path"/> lets the tests force an engine path.
/// </summary>
internal static class SlhDsaSha2
{
    /// <summary>For tests: 0 lets the engine choose; 1, 2, 3 force its scalar, AVX2 or AVX-512 path.</summary>
    internal static int Path;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CompressX16(ref uint states, ref uint words)
    {
        switch (Path)
        {
            case 1: Sha256.CompressX16Scalar(ref states, ref words); break;
            case 2: Sha256.CompressX16Avx2(ref states, ref words); break;
            case 3: Sha256.CompressX16Avx512(ref states, ref words); break;
            default: Sha256.CompressX16(ref states, ref words); break;
        }
    }

    [SkipLocalsInit]
    internal static void CompressOne(ref uint states, ref uint words, int slot)
    {
        Span<byte> block = stackalloc byte[Sha256.BlockSize];
        Span<uint> one = stackalloc uint[8];
        for (int i = 0; i < 16; i++) BinaryPrimitives.WriteUInt32BigEndian(block[(4 * i)..], Unsafe.Add(ref words, 16 * i + slot));
        for (int i = 0; i < 8; i++) one[i] = Unsafe.Add(ref states, 16 * i + slot);
        Sha256.Compress(ref one[0], ref block[0], 1);
        for (int i = 0; i < 8; i++) Unsafe.Add(ref states, 16 * i + slot) = one[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CompressX8(ref ulong states, ref ulong words)
    {
        switch (Path)
        {
            case 1: Sha512.CompressX8Scalar(ref states, ref words); break;
            case 2: Sha512.CompressX8Avx2(ref states, ref words); break;
            case 3: Sha512.CompressX8Avx512(ref states, ref words); break;
            default: Sha512.CompressX8(ref states, ref words); break;
        }
    }

    [SkipLocalsInit]
    internal static void CompressOne(ref ulong states, ref ulong words, int slot)
    {
        Span<byte> block = stackalloc byte[Sha512.BlockSize];
        Span<ulong> one = stackalloc ulong[8];
        for (int i = 0; i < 16; i++) BinaryPrimitives.WriteUInt64BigEndian(block[(8 * i)..], Unsafe.Add(ref words, 8 * i + slot));
        for (int i = 0; i < 8; i++) one[i] = Unsafe.Add(ref states, 8 * i + slot);
        Sha512.Compress(ref one[0], ref block[0], 1);
        for (int i = 0; i < 8; i++) Unsafe.Add(ref states, 8 * i + slot) = one[i];
    }
}
