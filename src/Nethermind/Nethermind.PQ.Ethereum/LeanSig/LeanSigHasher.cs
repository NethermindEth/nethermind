// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using static Nethermind.PQ.Ethereum.LeanSig.PoseidonTables;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// The tweakable hash of the specification (xmss/poseidon.py) for one public parameter: chain steps
/// (width-16 compression of digest, parameter, tweak), Merkle nodes (width-24 compression of parameter, tweak,
/// left, right), leaves (width-24 sponge with capacity 9 over parameter, tweak and the chain ends) and the message
/// hash (encoding.py). Values are in the internal form of <see cref="PoseidonTables"/> unless a name says
/// canonical. The X16 methods work on sixteen independent inputs, element by element (element i of input k at
/// 16 i + k).
/// </summary>
internal sealed class LeanSigHasher
{
    public const int Lanes = LeanSigPoseidon.Batch;
    private const int H = 8;
    private const int TweakPrefixChain = 0x00, TweakPrefixTree = 0x01, TweakPrefixMessage = 0x02;

    public readonly LeanSigParameters Config;

    /// <summary>The public parameter, internal form.</summary>
    public readonly uint[] Parameter;

    public LeanSigHasher(LeanSigParameters config, ReadOnlySpan<uint> parameterCanonical)
    {
        Config = config;
        Parameter = new uint[config.ParameterLength];
        for (int i = 0; i < Parameter.Length; i++) Parameter[i] = ToInternal(parameterCanonical[i]);
    }

    /// <summary>The two base-p limbs of a packed tweak, internal form.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Tweak(ulong packed, out uint low, out uint high)
    {
        low = ToInternal((uint)(packed % LeanSigField.P));
        high = ToInternal((uint)(packed / LeanSigField.P));
    }

    /// <summary>The internal forms of 2^8 (one chain step in a packed chain tweak) and of 1.</summary>
    private static readonly uint StepInternal = ToInternal(256), OneInternal = ToInternal(1);

    /// <summary>The tweak of a chain step with its low limb also canonical, for <see cref="NextChainStep"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ChainStepTweak(ulong epoch, int chain, int step, out uint canonicalLow, out uint low, out uint high)
    {
        ulong packed = ChainTweak(epoch, chain, step);
        canonicalLow = (uint)(packed % LeanSigField.P);
        low = ToInternal(canonicalLow);
        high = ToInternal((uint)(packed / LeanSigField.P));
    }

    /// <summary>
    /// Moves a chain-step tweak to the next step (packed value plus 2^8) without a division: the low limb gains
    /// 2^8 modulo p, and the high limb gains one when the low limb wraps.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void NextChainStep(ref uint canonicalLow, ref uint low, ref uint high)
    {
        low = LeanSigField.Add(low, StepInternal);
        canonicalLow += 256;
        if (canonicalLow >= LeanSigField.P)
        {
            canonicalLow -= LeanSigField.P;
            high = LeanSigField.Add(high, OneInternal);
        }
    }

    public static ulong ChainTweak(ulong epoch, int chain, int step) => (epoch << 24) | ((ulong)chain << 16) | ((ulong)step << 8) | TweakPrefixChain;

    public static ulong TreeTweak(int level, ulong index) => ((ulong)level << 40) | (index << 8) | TweakPrefixTree;

    /// <summary>
    /// safe_domain_separator: the lengths packed in 32-bit slots, split into 24 base-p limbs, compressed with the
    /// width-24 permutation, truncated to <paramref name="capacity"/> elements (internal form).
    /// </summary>
    public static uint[] DomainSeparator(uint[] lengths, int capacity)
    {
        UInt128 packed = 0;
        foreach (uint length in lengths) packed = (packed << 32) | length;
        Span<uint> state = stackalloc uint[24], input = stackalloc uint[24];
        for (int i = 0; i < 24; i++)
        {
            input[i] = ToInternal((uint)(packed % LeanSigField.P));
            packed /= LeanSigField.P;
        }
        input.CopyTo(state);
        LeanSigPoseidon.Permute24(state);
        uint[] result = new uint[capacity];
        for (int i = 0; i < capacity; i++) result[i] = LeanSigField.Add(state[i], input[i]);
        return result;
    }

    // ---- One input at a time ----

    /// <summary>Walks one chain: <paramref name="steps"/> steps from step <paramref name="startStep"/>.</summary>
    [SkipLocalsInit]
    public void Chain(ulong epoch, int chain, int startStep, int steps, Span<uint> digest)
    {
        Span<uint> state = stackalloc uint[16];
        for (int n = 0; n < steps; n++)
        {
            digest[..H].CopyTo(state);
            Parameter.CopyTo(state[H..]);
            Tweak(ChainTweak(epoch, chain, startStep + n + 1), out state[13], out state[14]);
            state[15] = 0;
            LeanSigPoseidon.Permute16(state);
            for (int i = 0; i < H; i++) digest[i] = LeanSigField.Add(state[i], digest[i]);
        }
    }

    /// <summary>The leaf of one epoch: the sponge over parameter, tweak and the chain ends (DIM x 8 elements).</summary>
    [SkipLocalsInit]
    public void Leaf(ulong epoch, ReadOnlySpan<uint> chainEnds, Span<uint> leaf)
    {
        Span<uint> state = stackalloc uint[24];
        uint[] capacity = Config.LeafCapacity;
        int cap = capacity.Length, rate = 24 - cap;
        capacity.CopyTo(state);
        state[cap..].Clear();
        Span<uint> head = stackalloc uint[7];
        Parameter.CopyTo(head);
        Tweak(TreeTweak(0, epoch), out head[5], out head[6]);
        int total = 7 + chainEnds.Length;
        for (int offset = 0; offset < total; offset += rate)
        {
            for (int i = 0; i < rate; i++)
            {
                int e = offset + i;
                state[cap + i] = e < 7 ? head[e] : e < total ? chainEnds[e - 7] : 0;
            }
            LeanSigPoseidon.Permute24(state);
        }
        state.Slice(cap, H).CopyTo(leaf);
    }

    /// <summary>One Merkle node at (level, index) from its two children.</summary>
    [SkipLocalsInit]
    public void Node(int level, ulong index, ReadOnlySpan<uint> left, ReadOnlySpan<uint> right, Span<uint> parent)
    {
        Span<uint> state = stackalloc uint[24], input = stackalloc uint[24];
        Parameter.CopyTo(input);
        Tweak(TreeTweak(level, index), out input[5], out input[6]);
        left[..H].CopyTo(input[7..]);
        right[..H].CopyTo(input[15..]);
        input[23] = 0;
        input.CopyTo(state);
        LeanSigPoseidon.Permute24(state);
        for (int i = 0; i < H; i++) parent[i] = LeanSigField.Add(state[i], input[i]);
    }

    /// <summary>
    /// Encodes the message (32 bytes, little-endian integer) into base-p limbs, canonical (encode_message).
    /// </summary>
    public static void EncodeMessage(ReadOnlySpan<byte> message, Span<uint> limbs)
    {
        Span<uint> words = stackalloc uint[8];
        for (int i = 0; i < 8; i++) words[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(message[(4 * i)..]);
        for (int n = 0; n < limbs.Length; n++)
        {
            ulong remainder = 0;
            for (int i = 7; i >= 0; i--)
            {
                ulong current = (remainder << 32) | words[i];
                words[i] = (uint)(current / LeanSigField.P);
                remainder = current % LeanSigField.P;
            }
            limbs[n] = (uint)remainder;
        }
    }

    /// <summary>The fixed part of the message-hash input: message, parameter, epoch tweak (internal form).</summary>
    public void MessageHashPrefix(ReadOnlySpan<byte> message, ulong epoch, Span<uint> prefix)
    {
        Span<uint> limbs = stackalloc uint[9];
        EncodeMessage(message, limbs);
        for (int i = 0; i < 9; i++) prefix[i] = ToInternal(limbs[i]);
        Parameter.CopyTo(prefix[9..]);
        Tweak((epoch << 8) | TweakPrefixMessage, out prefix[14], out prefix[15]);
    }

    /// <summary>
    /// The codeword of one attempt (aborting decode of the width-24 compression, then the target-sum check);
    /// false when the attempt is rejected.
    /// </summary>
    [SkipLocalsInit]
    public bool Codeword(ReadOnlySpan<uint> prefix, ReadOnlySpan<uint> rhoCanonical, Span<byte> digits)
    {
        Span<uint> state = stackalloc uint[24], input = stackalloc uint[24];
        prefix[..16].CopyTo(input);
        for (int i = 0; i < 7; i++) input[16 + i] = ToInternal(rhoCanonical[i]);
        input[23] = 0;
        input.CopyTo(state);
        LeanSigPoseidon.Permute24(state);
        Span<uint> output = stackalloc uint[Config.MessageHashLength];
        for (int i = 0; i < output.Length; i++) output[i] = FromInternal(LeanSigField.Add(state[i], input[i]));
        return Decode(output, digits);
    }

    /// <summary>aborting_decode followed by the target-sum check; false on rejection.</summary>
    public bool Decode(ReadOnlySpan<uint> hashCanonical, Span<byte> digits)
    {
        LeanSigParameters c = Config;
        if (c.Quotient != 127 || c.Base != 8 || c.DigitsPerElement != 8) return DecodeGeneral(hashCanonical, digits);

        // Q = 127, base 8, eight digits per element (both configurations): constant divisors, and the digit sum of
        // the octal number q is q - 7 (q >> 3 + q >> 6 + ...), so a rejected attempt costs no digit extraction.
        int dimension = c.Dimension, elements = (dimension + 7) / 8, sum = 0;
        if (hashCanonical.Length < elements) return false;
        for (int e = 0; e < elements; e++)
        {
            uint x = hashCanonical[e];
            if (x >= LeanSigField.P - 1) return false;
            uint q = x / 127;
            int used = Math.Min(8, dimension - 8 * e);
            if (used < 8) q &= (1u << (3 * used)) - 1;
            sum += (int)(q - 7 * ((q >> 3) + (q >> 6) + (q >> 9) + (q >> 12) + (q >> 15) + (q >> 18) + (q >> 21)));
        }
        if (sum != c.TargetSum) return false;
        for (int e = 0, count = 0; e < elements; e++)
        {
            uint q = hashCanonical[e] / 127;
            for (int z = 0; z < 8 && count < dimension; z++, q >>= 3) digits[count++] = (byte)(q & 7);
        }
        return true;
    }

    /// <summary>aborting_decode and the target-sum check for any shape, as the specification writes them.</summary>
    internal bool DecodeGeneral(ReadOnlySpan<uint> hashCanonical, Span<byte> digits)
    {
        LeanSigParameters c = Config;
        uint threshold = (uint)c.Quotient * (uint)Math.Pow(c.Base, c.DigitsPerElement);
        int count = 0, sum = 0;
        foreach (uint element in hashCanonical)
        {
            if (element >= threshold) return false;
            uint quotient = element / (uint)c.Quotient;
            for (int z = 0; z < c.DigitsPerElement; z++)
            {
                uint digit = quotient % (uint)c.Base;
                quotient /= (uint)c.Base;
                if (count < c.Dimension) { digits[count++] = (byte)digit; sum += (int)digit; }
            }
        }
        return sum == c.TargetSum;
    }

    // ---- Sixteen inputs at a time ----

    /// <summary>
    /// One chain step on sixteen digests (8 x 16, internal, element by element) with per-lane tweaks.
    /// </summary>
    [SkipLocalsInit]
    public void StepX16(Span<uint> digests, ReadOnlySpan<uint> tweakLow, ReadOnlySpan<uint> tweakHigh)
    {
        Span<uint> state = stackalloc uint[16 * Lanes];
        digests[..(H * Lanes)].CopyTo(state);
        for (int i = 0; i < 5; i++) state.Slice((H + i) * Lanes, Lanes).Fill(Parameter[i]);
        tweakLow[..Lanes].CopyTo(state[(13 * Lanes)..]);
        tweakHigh[..Lanes].CopyTo(state[(14 * Lanes)..]);
        state.Slice(15 * Lanes, Lanes).Clear();
        LeanSigPoseidon.Permute16X16(state);
        LeanSigVectors.Add(digests[..(H * Lanes)], state);
    }

    /// <summary>
    /// Sixteen leaves: the sponge over parameter, tweak (level 0, epoch k) and the chain ends of each lane
    /// (DIM x 8 elements per lane, element e of lane k at 16 e + k). Writes 8 x 16 elements.
    /// </summary>
    [SkipLocalsInit]
    public void LeafX16(ReadOnlySpan<ulong> epochs, ReadOnlySpan<uint> chainEnds, Span<uint> leaves)
    {
        Span<uint> state = stackalloc uint[24 * Lanes];
        uint[] capacity = Config.LeafCapacity;
        int cap = capacity.Length, rate = 24 - cap;
        for (int i = 0; i < cap; i++) state.Slice(i * Lanes, Lanes).Fill(capacity[i]);
        Span<uint> tweakLow = stackalloc uint[Lanes], tweakHigh = stackalloc uint[Lanes];
        for (int k = 0; k < Lanes; k++) Tweak(TreeTweak(0, epochs[k]), out tweakLow[k], out tweakHigh[k]);
        int ends = chainEnds.Length / Lanes, total = 7 + ends;
        for (int offset = 0; offset < total; offset += rate)
        {
            for (int i = 0; i < rate; i++)
            {
                int e = offset + i;
                Span<uint> target = state.Slice((cap + i) * Lanes, Lanes);
                if (e < 5) target.Fill(Parameter[e]);
                else if (e == 5) tweakLow.CopyTo(target);
                else if (e == 6) tweakHigh.CopyTo(target);
                else if (e < total) chainEnds.Slice((e - 7) * Lanes, Lanes).CopyTo(target);
                else target.Clear();
            }
            LeanSigPoseidon.Permute24X16(state);
        }
        state.Slice(cap * Lanes, H * Lanes).CopyTo(leaves);
    }

    /// <summary>
    /// Sixteen Merkle nodes of one level: parents[k] = H(level, firstIndex + k, children[2k], children[2k + 1]),
    /// children and parents canonical, eight elements per node one node after another.
    /// </summary>
    [SkipLocalsInit]
    public void NodesX16(int level, ulong firstIndex, ReadOnlySpan<uint> childrenCanonical, Span<uint> parentsCanonical)
    {
        Span<uint> state = stackalloc uint[24 * Lanes], input = stackalloc uint[24 * Lanes];
        for (int i = 0; i < 5; i++) input.Slice(i * Lanes, Lanes).Fill(Parameter[i]);
        for (int k = 0; k < Lanes; k++)
        {
            Tweak(TreeTweak(level, firstIndex + (ulong)k), out input[5 * Lanes + k], out input[6 * Lanes + k]);
            for (int i = 0; i < 2 * H; i++) input[(7 + i) * Lanes + k] = ToInternal(childrenCanonical[16 * k + i]);
        }
        input.Slice(23 * Lanes, Lanes).Clear();
        input.CopyTo(state);
        LeanSigPoseidon.Permute24X16(state);
        for (int k = 0; k < Lanes; k++)
            for (int i = 0; i < H; i++)
                parentsCanonical[8 * k + i] = FromInternal(LeanSigField.Add(state[i * Lanes + k], input[i * Lanes + k]));
    }

    /// <summary>
    /// The message-hash outputs of sixteen attempts: prefix shared, randomness per lane (canonical,
    /// RandomnessLength per lane one after another); writes MessageHashLength canonical elements per lane.
    /// </summary>
    [SkipLocalsInit]
    public void MessageHashX16(ReadOnlySpan<uint> prefix, ReadOnlySpan<uint> rhoCanonical, Span<uint> hashesCanonical)
    {
        Span<uint> state = stackalloc uint[24 * Lanes], input = stackalloc uint[24 * Lanes];
        for (int i = 0; i < 16; i++) input.Slice(i * Lanes, Lanes).Fill(prefix[i]);
        for (int k = 0; k < Lanes; k++)
            for (int i = 0; i < 7; i++)
                input[(16 + i) * Lanes + k] = rhoCanonical[7 * k + i];
        LeanSigVectors.MulConstant(input.Slice(16 * Lanes, 7 * Lanes), ToInternalFactor);
        input.Slice(23 * Lanes, Lanes).Clear();
        input.CopyTo(state);
        LeanSigPoseidon.Permute24X16(state);
        int m = Config.MessageHashLength;
        Span<uint> output = state[..(m * Lanes)];
        LeanSigVectors.Add(output, input);
        LeanSigVectors.MulConstant(output, FromInternalFactor);
        for (int k = 0; k < Lanes; k++)
            for (int i = 0; i < m; i++)
                hashesCanonical[m * k + i] = output[i * Lanes + k];
    }
}
