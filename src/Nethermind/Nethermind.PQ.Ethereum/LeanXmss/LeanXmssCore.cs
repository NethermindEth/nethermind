using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>One chain to walk: where it is, where it has to get to, and under which key.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ChainJob
{
    /// <summary>The public parameter of the key.</summary>
    internal ulong P0, P1;

    /// <summary>The first lane of the chain address without type and position: key index and layer.</summary>
    internal ulong Address;

    /// <summary>The chain value: the start before the walk, the end after it.</summary>
    internal ulong Lo, Hi;

    /// <summary>The number of the chain in its one-time key.</summary>
    internal uint Chain;

    /// <summary>The position of the value, and the position to stop at.</summary>
    internal int Position, End;
}

/// <summary>
/// The hashing of leanXMSS on Keccak lanes. A 16-byte value is two lanes, and every hash input of the scheme is
/// a whole number of lanes, so nothing here goes through bytes.
/// </summary>
internal static class LeanXmssCore
{
    internal const int Chains = 58;
    internal const int TargetSum = 106;
    internal const int Height = 16;
    internal const int TreeLeaves = 1 << Height;

    /// <summary>The lanes of one stored tree: two per node, levels one after another from the leaves up.</summary>
    internal const int TreeLanes = 2 * (2 * TreeLeaves - 1);

    /// <summary>The lanes of one layer's signature: randomizer, chain values, path.</summary>
    internal const int LayerLanes = 2 * (1 + Chains + Height);

    private const ulong Pad = 0x8000_0000_0000_0000UL;
    private const ulong Low = 0x5555_5555_5555_5555UL;
    private const ulong TypePrf = 0, TypeChain = 1, TypeLeaf = 2, TypeNode = 3, TypeParam = 5, TypeRnd = 7, TypeMsg = 12;

    /// <summary>The first lane of enc(type, mu, hi, lo); <paramref name="type"/> is type + 32 * mu. The second lane is zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Address(ulong type, ulong hi, ulong lo) => lo | (hi << 32) | (type << 56);

    /// <summary>hi_l(0): the top layer sets bit 23 of the middle field.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Layer(int layer) => (ulong)layer << 23;

    /// <summary>The lane at which the nodes of a level start in a stored tree.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int LevelOffset(int level) => 2 * ((2 << Height) - (2 << (Height - level)));

    internal static void ReadLanes(ReadOnlySpan<byte> source, Span<ulong> lanes)
    {
        if (BitConverter.IsLittleEndian) source[..(8 * lanes.Length)].CopyTo(MemoryMarshal.AsBytes(lanes));
        else for (int i = 0; i < lanes.Length; i++) lanes[i] = BinaryPrimitives.ReadUInt64LittleEndian(source[(8 * i)..]);
    }

    internal static void WriteLanes(ReadOnlySpan<ulong> lanes, Span<byte> destination)
    {
        if (BitConverter.IsLittleEndian) MemoryMarshal.AsBytes(lanes).CopyTo(destination);
        else for (int i = 0; i < lanes.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(destination[(8 * i)..], lanes[i]);
    }

    /// <summary>S = H("leanXMSS" ‖ S0) and P = Th(0^128, A_param, S).</summary>
    [SkipLocalsInit]
    internal static void ExpandSeed(ReadOnlySpan<byte> seed, Span<ulong> secret, out ulong p0, out ulong p1)
    {
        Span<ulong> s = stackalloc ulong[KeccakF1600.Lanes];
        s.Clear();
        s[0] = BinaryPrimitives.ReadUInt64LittleEndian("leanXMSS"u8);
        ReadLanes(seed, s.Slice(1, 4));
        s[5] = 1;
        s[16] = Pad;
        KeccakF1600.PermuteFirst4(ref s[0]);
        s[..4].CopyTo(secret);
        Th(0, 0, Address(TypeParam, 0, 0), secret[..4], out p0, out p1);
        s.Clear();
    }

    /// <summary>Th(P, A, M) for a message of at most twelve lanes: one permutation.</summary>
    [SkipLocalsInit]
    private static void Th(ulong p0, ulong p1, ulong address, ReadOnlySpan<ulong> message, out ulong lo, out ulong hi)
    {
        Span<ulong> s = stackalloc ulong[KeccakF1600.Lanes];
        s.Clear();
        s[0] = p0;
        s[1] = p1;
        s[2] = address;
        message.CopyTo(s[4..]);
        s[4 + message.Length] = 1;
        s[16] ^= Pad;
        KeccakF1600.PermuteFirst4(ref s[0]);
        lo = s[0];
        hi = s[1];
    }

    /// <summary>Writes every lane of eight one-block states except the message lanes 4 to <paramref name="padLane"/> - 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OneBlock(ref ulong s, Vector512<ulong> p0, Vector512<ulong> p1, Vector512<ulong> address, int padLane)
    {
        p0.StoreUnsafe(ref s);
        p1.StoreUnsafe(ref s, 8);
        address.StoreUnsafe(ref s, 16);
        Vector512<ulong>.Zero.StoreUnsafe(ref s, 24);
        Vector512.Create(1UL).StoreUnsafe(ref s, (nuint)(8 * padLane));
        for (int lane = padLane + 1; lane < KeccakF1600.Lanes; lane++) Vector512<ulong>.Zero.StoreUnsafe(ref s, (nuint)(8 * lane));
        Vector512.Create(Pad).StoreUnsafe(ref s, 8 * 16);
    }

    /// <summary>
    /// Writes the four lanes that <see cref="KeccakF1600.PermuteX8First4"/> overwrites with its result: P, the
    /// address, and the zero half of the address. The other lanes of the states stay as they were set up.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Head(ref ulong s, Vector512<ulong> p0, Vector512<ulong> p1, Vector512<ulong> address)
    {
        p0.StoreUnsafe(ref s);
        p1.StoreUnsafe(ref s, 8);
        address.StoreUnsafe(ref s, 16);
        Vector512<ulong>.Zero.StoreUnsafe(ref s, 24);
    }

    private static Vector512<ulong> Steps => Vector512.Create(0UL, 1, 2, 3, 4, 5, 6, 7);

    /// <summary>
    /// The leaves of eight one-time keys next to one another: chain starts, all chains to the end, the hash of the
    /// ends. 211 permutations of eight states.
    /// </summary>
    [SkipLocalsInit]
    internal static void LeavesX8(ulong p0, ulong p1, ReadOnlySpan<ulong> secret, int layer, ulong firstKey, ref ulong leaves)
    {
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        Span<ulong> values = stackalloc ulong[16 * Chains];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ref ulong e = ref MemoryMarshal.GetReference(values);
        Vector512<ulong> vp0 = Vector512.Create(p0), vp1 = Vector512.Create(p1);
        Vector512<ulong> keys = Vector512.Create(firstKey) + Steps;
        Vector512<ulong> s0 = Vector512.Create(secret[0]), s1 = Vector512.Create(secret[1]), s2 = Vector512.Create(secret[2]), s3 = Vector512.Create(secret[3]);
        ulong hi = Layer(layer);

        // Chain starts: each call gives two, the two halves of the 32-byte result.
        OneBlock(ref s, vp0, vp1, keys, 8);
        s0.StoreUnsafe(ref s, 32);
        s1.StoreUnsafe(ref s, 40);
        s2.StoreUnsafe(ref s, 48);
        s3.StoreUnsafe(ref s, 56);
        for (int j = 0; j < Chains / 2; j++)
        {
            Head(ref s, vp0, vp1, keys | Vector512.Create(Address(TypePrf, hi + (ulong)j, 0)));
            KeccakF1600.PermuteX8First4(ref s);
            Vector512.LoadUnsafe(ref s).StoreUnsafe(ref e, (nuint)(32 * j));
            Vector512.LoadUnsafe(ref s, 8).StoreUnsafe(ref e, (nuint)(32 * j + 8));
            Vector512.LoadUnsafe(ref s, 16).StoreUnsafe(ref e, (nuint)(32 * j + 16));
            Vector512.LoadUnsafe(ref s, 24).StoreUnsafe(ref e, (nuint)(32 * j + 24));
        }

        // Every chain from position 0 to position 3.
        Vector512<ulong> step0 = keys | Vector512.Create(Address(TypeChain, hi, 0));
        Vector512<ulong> step1 = keys | Vector512.Create(Address(TypeChain + 32, hi, 0));
        Vector512<ulong> step2 = keys | Vector512.Create(Address(TypeChain + 64, hi, 0));
        Vector512<ulong>.Zero.StoreUnsafe(ref s, 56);
        for (int i = 0; i < Chains; i++)
        {
            Vector512<ulong> lo = Vector512.LoadUnsafe(ref e, (nuint)(16 * i)), up = Vector512.LoadUnsafe(ref e, (nuint)(16 * i + 8));
            Vector512.Create((ulong)i).StoreUnsafe(ref s, 48);
            for (int mu = 0; mu < 3; mu++)
            {
                Head(ref s, vp0, vp1, mu == 0 ? step0 : mu == 1 ? step1 : step2);
                lo.StoreUnsafe(ref s, 32);
                up.StoreUnsafe(ref s, 40);
                KeccakF1600.PermuteX8First4(ref s);
                lo = Vector512.LoadUnsafe(ref s);
                up = Vector512.LoadUnsafe(ref s, 8);
            }
            lo.StoreUnsafe(ref e, (nuint)(16 * i));
            up.StoreUnsafe(ref e, (nuint)(16 * i + 8));
        }

        // The leaf: P, the address and 116 lanes of chain ends are 120 lanes, seven blocks of 17 and one lane more.
        state.Clear();
        vp0.StoreUnsafe(ref s);
        vp1.StoreUnsafe(ref s, 8);
        (keys | Vector512.Create(Address(TypeLeaf, hi, 0))).StoreUnsafe(ref s, 16);
        int taken = 0;
        for (int lane = 4; lane < 17; lane++, taken++) Vector512.LoadUnsafe(ref e, (nuint)(8 * taken)).StoreUnsafe(ref s, (nuint)(8 * lane));
        KeccakF1600.PermuteX8(ref s);
        for (int block = 1; block < 7; block++)
        {
            for (int lane = 0; lane < 17; lane++, taken++)
                (Vector512.LoadUnsafe(ref s, (nuint)(8 * lane)) ^ Vector512.LoadUnsafe(ref e, (nuint)(8 * taken))).StoreUnsafe(ref s, (nuint)(8 * lane));
            KeccakF1600.PermuteX8(ref s);
        }
        (Vector512.LoadUnsafe(ref s) ^ Vector512.LoadUnsafe(ref e, (nuint)(8 * taken))).StoreUnsafe(ref s);
        (Vector512.LoadUnsafe(ref s, 8) ^ Vector512.Create(1UL)).StoreUnsafe(ref s, 8);
        (Vector512.LoadUnsafe(ref s, 8 * 16) ^ Vector512.Create(Pad)).StoreUnsafe(ref s, 8 * 16);
        KeccakF1600.PermuteX8First4(ref s);
        for (int k = 0; k < 8; k++)
        {
            Unsafe.Add(ref leaves, 2 * k) = Unsafe.Add(ref s, k);
            Unsafe.Add(ref leaves, 2 * k + 1) = Unsafe.Add(ref s, 8 + k);
        }
        values.Clear();
        state.Clear();
    }

    /// <summary>The leaf of one key from the ends of its chains: eight permutations of one state.</summary>
    [SkipLocalsInit]
    private static void LeafOfEnds(ulong p0, ulong p1, int layer, ulong key, ReadOnlySpan<ChainJob> ends, out ulong lo, out ulong hi)
    {
        // The input is 120 lanes: seven whole blocks of 17, which go through the sponge with the state kept in
        // registers, and one lane, which is absorbed with the padding.
        const int Whole = (4 + 2 * Chains) / KeccakF1600Single.Rate17;
        Span<ulong> input = stackalloc ulong[4 + 2 * Chains];
        input[0] = p0;
        input[1] = p1;
        input[2] = Address(TypeLeaf, Layer(layer), key);
        input[3] = 0;
        for (int i = 0; i < Chains; i++)
        {
            input[4 + 2 * i] = ends[i].Lo;
            input[5 + 2 * i] = ends[i].Hi;
        }
        Span<ulong> s = stackalloc ulong[KeccakF1600.Lanes];
        s.Clear();
        KeccakF1600Single.Absorb17(ref s[0], ref input[0], Whole);
        s[0] ^= input[Whole * KeccakF1600Single.Rate17];
        s[1] ^= 1;
        s[16] ^= Pad;
        KeccakF1600.PermuteFirst4(ref s[0]);
        lo = s[0];
        hi = s[1];
    }

    /// <summary>
    /// Up to eight tree nodes next to one another on one level, each from its two children.
    /// </summary>
    [SkipLocalsInit]
    private static void NodesX8(ulong p0, ulong p1, int layer, int level, ulong firstIndex, ref ulong children, ref ulong parents, int count)
    {
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        Vector512<ulong> indices = Vector512.Create(firstIndex) + Steps;
        OneBlock(ref s, Vector512.Create(p0), Vector512.Create(p1), indices | Vector512.Create(Address(TypeNode, Layer(layer) + (ulong)level, 0)), 8);
        state.Slice(32, 32).Clear();
        for (int k = 0; k < count; k++)
        {
            Unsafe.Add(ref s, 32 + k) = Unsafe.Add(ref children, 4 * k);
            Unsafe.Add(ref s, 40 + k) = Unsafe.Add(ref children, 4 * k + 1);
            Unsafe.Add(ref s, 48 + k) = Unsafe.Add(ref children, 4 * k + 2);
            Unsafe.Add(ref s, 56 + k) = Unsafe.Add(ref children, 4 * k + 3);
        }
        KeccakF1600.PermuteX8First4(ref s);
        for (int k = 0; k < count; k++)
        {
            Unsafe.Add(ref parents, 2 * k) = Unsafe.Add(ref s, k);
            Unsafe.Add(ref parents, 2 * k + 1) = Unsafe.Add(ref s, 8 + k);
        }
    }

    /// <summary>
    /// Builds one tree of 2^16 one-time keys into <paramref name="tree"/> (<see cref="TreeLanes"/> lanes):
    /// 212 * 2^16 - 1 permutations. <paramref name="firstKey"/> is the index of its first key, which on the bottom
    /// layer also places its nodes among the nodes of all bottom trees.
    /// </summary>
    internal static void BuildTree(ulong p0, ulong p1, ulong[] secret, int layer, ulong firstKey, ulong[] tree, int threads)
    {
        const int PerTask = 64;
        if (threads == 1)
        {
            for (int j = 0; j < TreeLeaves; j += 8) LeavesX8(p0, p1, secret, layer, firstKey + (ulong)j, ref tree[2 * j]);
        }
        else
        {
            Parallel.For(0, TreeLeaves / PerTask, new ParallelOptions { MaxDegreeOfParallelism = threads }, task =>
            {
                for (int j = task * PerTask; j < (task + 1) * PerTask; j += 8) LeavesX8(p0, p1, secret, layer, firstKey + (ulong)j, ref tree[2 * j]);
            });
        }
        for (int level = 1; level <= Height; level++)
        {
            int nodes = TreeLeaves >> level, from = LevelOffset(level - 1), to = LevelOffset(level);
            ulong first = firstKey >> level;
            for (int j = 0; j < nodes; j += 8)
                NodesX8(p0, p1, layer, level, first + (ulong)j, ref tree[from + 4 * j], ref tree[to + 2 * j], Math.Min(8, nodes - j));
        }
    }

    /// <summary>Copies the path of the key with the given number in its tree: the sibling on every level.</summary>
    internal static void Path(ulong[] tree, int local, Span<ulong> path)
    {
        for (int level = 0; level < Height; level++)
        {
            int at = LevelOffset(level) + 2 * ((local >> level) ^ 1);
            path[2 * level] = tree[at];
            path[2 * level + 1] = tree[at + 1];
        }
    }

    /// <summary>The digit sum of a digest whose digits above the 58th are known to be zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DigitSum(ulong lo, ulong hi) =>
        BitOperations.PopCount(lo & Low) + BitOperations.PopCount(hi & Low) + 2 * (BitOperations.PopCount(lo & ~Low) + BitOperations.PopCount(hi & ~Low));

    /// <summary>A digest is a codeword when its digits 58 to 63 are zero and the others sum to 106.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCodeword(ulong lo, ulong hi) => hi >> (2 * Chains - 64) == 0 && DigitSum(lo, hi) == TargetSum;

    /// <summary>Digit i of a digest: two bits, counted from the least significant end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Digit(ulong lo, ulong hi, int i) => (int)((i < 32 ? lo >> (2 * i) : hi >> (2 * i - 64)) & 3);

    /// <summary>
    /// Tries the randomizers R0 + c for c from <paramref name="from"/> to <paramref name="to"/> (a multiple of
    /// eight apart), eight per permutation, and returns the least c whose digest is a codeword.
    /// </summary>
    [SkipLocalsInit]
    private static bool GrindRange(ulong p0, ulong p1, ulong address, ReadOnlySpan<ulong> message, UInt128 r0, ulong from, ulong to, out ulong counter, out ulong dlo, out ulong dhi)
    {
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        Vector512<ulong> vp0 = Vector512.Create(p0), vp1 = Vector512.Create(p1), va = Vector512.Create(address);
        Vector512<ulong> m0 = Vector512.Create(message[0]), m1 = Vector512.Create(message[1]);
        Vector512<ulong> m2 = default, m3 = default;
        int lanes = message.Length;
        if (lanes == 4) { m2 = Vector512.Create(message[2]); m3 = Vector512.Create(message[3]); }
        ulong r0lo = (ulong)r0, r0hi = (ulong)(r0 >> 64);
        OneBlock(ref s, vp0, vp1, va, 6 + lanes);
        m0.StoreUnsafe(ref s, 32);
        m1.StoreUnsafe(ref s, 40);
        if (lanes == 4) { m2.StoreUnsafe(ref s, 48); m3.StoreUnsafe(ref s, 56); }
        for (ulong c = from; c < to; c += 8)
        {
            Head(ref s, vp0, vp1, va);
            // The randomizer is a 128-bit sum; the carry into the upper lane is rare but real.
            Vector512<ulong> lo = Vector512.Create(r0lo + c) + Steps;
            Vector512<ulong> carry = Vector512.LessThan(lo, Vector512.Create(r0lo)) & Vector512.Create(1UL);
            lo.StoreUnsafe(ref s, (nuint)(8 * (4 + lanes)));
            (Vector512.Create(r0hi) + carry).StoreUnsafe(ref s, (nuint)(8 * (5 + lanes)));
            KeccakF1600.PermuteX8First4(ref s);
            ulong candidates = Vector512.Equals(Vector512.ShiftRightLogical(Vector512.LoadUnsafe(ref s, 8), 2 * Chains - 64), Vector512<ulong>.Zero).ExtractMostSignificantBits();
            while (candidates != 0)
            {
                int k = BitOperations.TrailingZeroCount(candidates);
                candidates &= candidates - 1;
                ulong l = Unsafe.Add(ref s, k), h = Unsafe.Add(ref s, 8 + k);
                if (DigitSum(l, h) == TargetSum)
                {
                    counter = c + (ulong)k;
                    dlo = l;
                    dhi = h;
                    return true;
                }
            }
        }
        counter = dlo = dhi = 0;
        return false;
    }

    /// <summary>The least c below 2^32 whose digest is a codeword, searched on one or on several threads.</summary>
    private static bool Grind(ulong p0, ulong p1, ulong address, ReadOnlySpan<ulong> message, UInt128 r0, int threads, out ulong counter, out ulong dlo, out ulong dhi)
    {
        const ulong Limit = 1UL << 32;
        if (threads == 1) return GrindRange(p0, p1, address, message, r0, 0, Limit, out counter, out dlo, out dhi);

        // Pieces of 2^12 trials, handed out in order: a thread takes the next piece when it is free. The piece with
        // the lowest number that finds a codeword wins, and every piece below it is searched to its end, so the
        // answer is the least c whatever the number of threads.
        const int PieceBits = 12;
        ulong[] m = message.ToArray();
        long next = -1, best = long.MaxValue;
        ulong[] found = new ulong[3];
        object gate = new();
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ =>
        {
            while (true)
            {
                long piece = Interlocked.Increment(ref next);
                if (piece >= (long)(Limit >> PieceBits) || piece > Volatile.Read(ref best)) return;
                if (!GrindRange(p0, p1, address, m, r0, (ulong)piece << PieceBits, ((ulong)piece + 1) << PieceBits, out ulong c, out ulong l, out ulong h)) continue;
                lock (gate)
                {
                    if (piece < best)
                    {
                        Volatile.Write(ref best, piece);
                        found[0] = c;
                        found[1] = l;
                        found[2] = h;
                    }
                }
                return;
            }
        });
        counter = found[0];
        dlo = found[1];
        dhi = found[2];
        return best != long.MaxValue;
    }

    /// <summary>
    /// Walks every chain from its position to its end, eight chains per permutation, the longest walks first and
    /// a new chain into a slot as soon as its chain is done, so that slots are idle only at the very end.
    /// </summary>
    [SkipLocalsInit]
    internal static void WalkChains(Span<ChainJob> jobs)
    {
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        Span<int> order = jobs.Length <= 512 ? stackalloc int[jobs.Length] : new int[jobs.Length];
        int waiting = 0;
        for (int length = 3; length > 0; length--)
            for (int i = 0; i < jobs.Length; i++)
                if (jobs[i].End - jobs[i].Position == length) order[waiting++] = i;
        Span<int> slots = stackalloc int[8];
        slots.Fill(-1);
        int next = 0;
        state.Clear();
        Vector512.Create(1UL).StoreUnsafe(ref s, 8 * 8);
        Vector512.Create(Pad).StoreUnsafe(ref s, 8 * 16);
        while (true)
        {
            int busy = 0;
            for (int k = 0; k < 8; k++)
            {
                if (slots[k] >= 0 && jobs[slots[k]].Position == jobs[slots[k]].End) slots[k] = -1;
                if (slots[k] < 0 && next < waiting) slots[k] = order[next++];
                if (slots[k] >= 0) busy++;
            }
            if (busy == 0) break;
            Vector512<ulong>.Zero.StoreUnsafe(ref s, 24);
            for (int k = 0; k < 8; k++)
            {
                if (slots[k] < 0) continue;
                ref ChainJob job = ref jobs[slots[k]];
                Unsafe.Add(ref s, k) = job.P0;
                Unsafe.Add(ref s, 8 + k) = job.P1;
                Unsafe.Add(ref s, 16 + k) = job.Address | ((TypeChain + 32 * (ulong)job.Position) << 56);
                Unsafe.Add(ref s, 32 + k) = job.Lo;
                Unsafe.Add(ref s, 40 + k) = job.Hi;
                Unsafe.Add(ref s, 48 + k) = job.Chain;
            }
            KeccakF1600.PermuteX8First4(ref s);
            for (int k = 0; k < 8; k++)
            {
                if (slots[k] < 0) continue;
                ref ChainJob job = ref jobs[slots[k]];
                job.Lo = Unsafe.Add(ref s, k);
                job.Hi = Unsafe.Add(ref s, 8 + k);
                job.Position++;
            }
        }
        state.Clear();
    }

    /// <summary>The starts of the 58 chains of one key: 29 hashes, done in four permutations of eight states.</summary>
    [SkipLocalsInit]
    private static void ChainStarts(ulong p0, ulong p1, ReadOnlySpan<ulong> secret, int layer, ulong key, Span<ChainJob> jobs)
    {
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ulong hi = Layer(layer);
        for (int first = 0; first < Chains / 2; first += 8)
        {
            Vector512<ulong> pairs = Vector512.Create((ulong)first) + Steps;
            OneBlock(ref s, Vector512.Create(p0), Vector512.Create(p1), Vector512.Create(Address(TypePrf, hi, key)) + Vector512.ShiftLeft(pairs, 32), 8);
            Vector512.Create(secret[0]).StoreUnsafe(ref s, 32);
            Vector512.Create(secret[1]).StoreUnsafe(ref s, 40);
            Vector512.Create(secret[2]).StoreUnsafe(ref s, 48);
            Vector512.Create(secret[3]).StoreUnsafe(ref s, 56);
            KeccakF1600.PermuteX8First4(ref s);
            for (int k = 0; k < 8 && first + k < Chains / 2; k++)
            {
                int j = first + k;
                jobs[2 * j].Lo = Unsafe.Add(ref s, k);
                jobs[2 * j].Hi = Unsafe.Add(ref s, 8 + k);
                jobs[2 * j + 1].Lo = Unsafe.Add(ref s, 16 + k);
                jobs[2 * j + 1].Hi = Unsafe.Add(ref s, 24 + k);
            }
        }
        state.Clear();
    }

    /// <summary>
    /// OtsSign: the randomizer and the 58 revealed chain values of key <paramref name="key"/> on a layer, for a
    /// message of four lanes (bottom) or two (top). Writes 2 + 116 lanes. False when no randomizer below 2^32 works.
    /// </summary>
    [SkipLocalsInit]
    internal static bool OtsSign(ulong p0, ulong p1, ReadOnlySpan<ulong> secret, int layer, ulong key, ReadOnlySpan<ulong> message, int threads, Span<ulong> signature)
    {
        // R0 = Th(P, A_rnd, S ‖ M).
        Span<ulong> input = stackalloc ulong[8];
        secret[..4].CopyTo(input);
        message.CopyTo(input[4..]);
        Th(p0, p1, Address(TypeRnd, Layer(layer), key), input[..(4 + message.Length)], out ulong r0lo, out ulong r0hi);
        input.Clear();
        UInt128 r0 = new(r0hi, r0lo);
        if (!Grind(p0, p1, Address(TypeMsg, Layer(layer), key), message, r0, threads, out ulong counter, out ulong dlo, out ulong dhi)) return false;
        UInt128 rho = r0 + counter;
        signature[0] = (ulong)rho;
        signature[1] = (ulong)(rho >> 64);

        Span<ChainJob> jobs = stackalloc ChainJob[Chains];
        ChainStarts(p0, p1, secret, layer, key, jobs);
        for (int i = 0; i < Chains; i++)
        {
            ref ChainJob job = ref jobs[i];
            job.P0 = p0;
            job.P1 = p1;
            job.Address = Address(0, Layer(layer), key);
            job.Chain = (uint)i;
            job.Position = 0;
            job.End = Digit(dlo, dhi, i);
        }
        WalkChains(jobs);
        for (int i = 0; i < Chains; i++)
        {
            signature[2 + 2 * i] = jobs[i].Lo;
            signature[3 + 2 * i] = jobs[i].Hi;
        }
        jobs.Clear();
        return true;
    }

    /// <summary>
    /// OtsLeaf followed by Fold: the root that one layer's signature leads to. False when the digest is not a
    /// codeword. 93 permutations, 68 of them eight at a time.
    /// </summary>
    [SkipLocalsInit]
    internal static bool LayerRoot(ulong p0, ulong p1, int layer, ulong key, ReadOnlySpan<ulong> message, ReadOnlySpan<ulong> signature, out ulong lo, out ulong hi)
    {
        Span<ulong> input = stackalloc ulong[6];
        message.CopyTo(input);
        input[message.Length] = signature[0];
        input[message.Length + 1] = signature[1];
        Th(p0, p1, Address(TypeMsg, Layer(layer), key), input[..(message.Length + 2)], out ulong dlo, out ulong dhi);
        if (!IsCodeword(dlo, dhi))
        {
            lo = hi = 0;
            return false;
        }
        Span<ChainJob> jobs = stackalloc ChainJob[Chains];
        for (int i = 0; i < Chains; i++)
        {
            ref ChainJob job = ref jobs[i];
            job.P0 = p0;
            job.P1 = p1;
            job.Address = Address(0, Layer(layer), key);
            job.Lo = signature[2 + 2 * i];
            job.Hi = signature[3 + 2 * i];
            job.Chain = (uint)i;
            job.Position = Digit(dlo, dhi, i);
            job.End = 3;
        }
        WalkChains(jobs);
        LeafOfEnds(p0, p1, layer, key, jobs, out lo, out hi);

        ReadOnlySpan<ulong> path = signature.Slice(2 + 2 * Chains, 2 * Height);
        Span<ulong> pair = stackalloc ulong[4];
        for (int level = 0; level < Height; level++)
        {
            int own = (int)((key >> level) & 1) * 2;
            pair[own] = lo;
            pair[own + 1] = hi;
            pair[2 - own] = path[2 * level];
            pair[3 - own] = path[2 * level + 1];
            Th(p0, p1, Address(TypeNode, Layer(layer) + (ulong)(level + 1), key >> (level + 1)), pair, out lo, out hi);
        }
        return true;
    }

    /// <summary>
    /// Verifies up to eight signatures together: every permutation works on eight states, 186 permutations for the
    /// eight. The first <paramref name="count"/> entries are real; the result has a bit set for each valid one.
    /// </summary>
    /// <param name="publicKeys">Eight public keys of 32 bytes, or fewer when <paramref name="count"/> is lower.</param>
    /// <param name="messages">The messages, <paramref name="messageStride"/> bytes apart; zero when all sign one message.</param>
    /// <param name="messageStride">32, or 0 for one shared message.</param>
    /// <param name="signatures">The signatures of 2,404 bytes, one after another.</param>
    /// <param name="count">The number of real entries, 1 to 8.</param>
    [SkipLocalsInit]
    internal static int VerifyX8(ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, int messageStride, ReadOnlySpan<byte> signatures, int count)
    {
        const int SignatureSize = 4 + 16 * LayerLanes, LayerSize = 8 * LayerLanes;
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        Span<ulong> p = stackalloc ulong[16], root = stackalloc ulong[16], keys = stackalloc ulong[8], value = stackalloc ulong[32], current = stackalloc ulong[16];
        Span<ulong> layers = stackalloc ulong[8 * LayerLanes];
        Span<ulong> four = stackalloc ulong[4];
        Span<uint> index = stackalloc uint[8];
        Span<ChainJob> jobs = stackalloc ChainJob[8 * Chains];
        int valid = (1 << count) - 1;
        for (int k = 0; k < 8; k++)
        {
            int from = k < count ? k : 0;
            ReadLanes(publicKeys.Slice(32 * from, 32), four);
            root[k] = four[0];
            root[8 + k] = four[1];
            p[k] = four[2];
            p[8 + k] = four[3];
            ReadLanes(messages.Slice(messageStride * from, 32), four);
            for (int i = 0; i < 4; i++) value[8 * i + k] = four[i];
            index[k] = BinaryPrimitives.ReadUInt32LittleEndian(signatures[(SignatureSize * from)..]);
        }
        for (int layer = 0; layer < 2; layer++)
        {
            int m = layer == 0 ? 4 : 2;
            ulong hi = Layer(layer);
            for (int k = 0; k < 8; k++)
            {
                int from = k < count ? k : 0;
                ReadLanes(signatures.Slice(SignatureSize * from + 4 + layer * LayerSize, LayerSize), layers.Slice(k * LayerLanes, LayerLanes));
                keys[k] = layer == 0 ? index[k] : index[k] >> Height;
            }

            // The digest of the message and the randomizer.
            state.Clear();
            for (int k = 0; k < 8; k++)
            {
                state[k] = p[k];
                state[8 + k] = p[8 + k];
                state[16 + k] = Address(TypeMsg, hi, keys[k]);
                for (int i = 0; i < m; i++) state[8 * (4 + i) + k] = value[8 * i + k];
                state[8 * (4 + m) + k] = layers[k * LayerLanes];
                state[8 * (5 + m) + k] = layers[k * LayerLanes + 1];
            }
            Vector512.Create(1UL).StoreUnsafe(ref s, (nuint)(8 * (6 + m)));
            Vector512.Create(Pad).StoreUnsafe(ref s, 8 * 16);
            KeccakF1600.PermuteX8First4(ref s);
            for (int k = 0; k < 8; k++)
            {
                ulong dlo = state[k], dhi = state[8 + k];
                bool codeword = IsCodeword(dlo, dhi);
                if (!codeword) valid &= ~(1 << k);
                for (int i = 0; i < Chains; i++)
                {
                    ref ChainJob job = ref jobs[k * Chains + i];
                    job.P0 = p[k];
                    job.P1 = p[8 + k];
                    job.Address = Address(0, hi, keys[k]);
                    job.Lo = layers[k * LayerLanes + 2 + 2 * i];
                    job.Hi = layers[k * LayerLanes + 3 + 2 * i];
                    job.Chain = (uint)i;
                    job.Position = codeword ? Digit(dlo, dhi, i) : 3;
                    job.End = 3;
                }
            }
            WalkChains(jobs);

            // The leaves, from the chain ends.
            state.Clear();
            for (int k = 0; k < 8; k++)
            {
                state[k] = p[k];
                state[8 + k] = p[8 + k];
                state[16 + k] = Address(TypeLeaf, hi, keys[k]);
            }
            int lane = 4;
            for (int i = 0; i < Chains; i++)
            {
                for (int k = 0; k < 8; k++) state[8 * lane + k] ^= jobs[k * Chains + i].Lo;
                if (++lane == 17) { KeccakF1600.PermuteX8(ref s); lane = 0; }
                for (int k = 0; k < 8; k++) state[8 * lane + k] ^= jobs[k * Chains + i].Hi;
                if (++lane == 17) { KeccakF1600.PermuteX8(ref s); lane = 0; }
            }
            (Vector512.LoadUnsafe(ref s, (nuint)(8 * lane)) ^ Vector512.Create(1UL)).StoreUnsafe(ref s, (nuint)(8 * lane));
            (Vector512.LoadUnsafe(ref s, 8 * 16) ^ Vector512.Create(Pad)).StoreUnsafe(ref s, 8 * 16);
            KeccakF1600.PermuteX8First4(ref s);
            state[..16].CopyTo(current);

            // The paths, level by level.
            for (int level = 0; level < Height; level++)
            {
                state.Clear();
                for (int k = 0; k < 8; k++)
                {
                    int own = (int)((keys[k] >> level) & 1) * 16, sibling = 16 - own;
                    state[k] = p[k];
                    state[8 + k] = p[8 + k];
                    state[16 + k] = Address(TypeNode, hi + (ulong)(level + 1), keys[k] >> (level + 1));
                    state[32 + own + k] = current[k];
                    state[40 + own + k] = current[8 + k];
                    state[32 + sibling + k] = layers[k * LayerLanes + 2 + 2 * Chains + 2 * level];
                    state[40 + sibling + k] = layers[k * LayerLanes + 3 + 2 * Chains + 2 * level];
                }
                Vector512.Create(1UL).StoreUnsafe(ref s, 8 * 8);
                Vector512.Create(Pad).StoreUnsafe(ref s, 8 * 16);
                KeccakF1600.PermuteX8First4(ref s);
                state[..16].CopyTo(current);
            }
            current.CopyTo(value);
        }
        for (int k = 0; k < 8; k++)
            if (current[k] != root[k] || current[8 + k] != root[8 + k]) valid &= ~(1 << k);
        return valid;
    }
}
