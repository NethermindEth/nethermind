// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>A batch of <c>2^LogSteps</c> permutations, a state committed every <see cref="Depth"/> rounds.</summary>
internal readonly record struct KeccakShape(int LogSteps, int Depth)
{
    public int Segments => LeanVmHash.Rounds / Depth;

    public int PackBits => LogSteps - KeccakGkr.PackBits;

    /// <summary>The slot index of q_keccak: lane <c>l</c> of the state segment <c>m</c> starts from is slot <c>25 m + l</c>.</summary>
    public int SlotBits => Multilinear.Log2Ceil((ulong)(LeanVmHash.StateLanes * Segments));
}

/// <summary>
/// Keccak, by GKR over its rounds: a claim on the permutation's output, <c>depth</c> layers down to openings of the
/// committed states (<c>keccak.rs</c>; <c>formal/Spec/Verifier/Keccak.lean</c>).
/// </summary>
/// <remarks>
/// A claim is a weighted sum of the bits of one state per segment: the weight of bit <c>j</c> of instance <c>i</c> of
/// pack <c>y</c> in segment <c>m</c> is <c>eq(point, (y, m)) weights[j] mu[i]</c>. A pack is sixteen consecutive steps.
/// </remarks>
internal static class KeccakGkr
{
    public const int PackBits = 4;
    public const int Pack = 1 << PackBits;
    private const int EmbedBits = 24;
    private const int ProductBits = 2 * EmbedBits - 1;
    /// <summary>The state's bit positions: <c>j = z + 64 (x + 5 y)</c> is bit <c>z</c> of lane <c>x + 5 y</c>.</summary>
    private const int Bits = 64 * LeanVmHash.StateLanes;
    private const int LocalBits = 11;
    public const int OutputWords = LeanVmHash.StateLanes + 1 + 10;
    public const int PartLow = Layout.KeccakFlags + 8;
    public const int InputWords = PartLow + 6;

    private static readonly int[] WindowOffsets = [-6, -4, -2, 2, 4, 6, 10, 12, 14, 18];
    private static readonly (int From, int To, int At)[] ValueWords =
    [
        (42, 48, 2), (80, 82, 0), (42, 50, 0), (50, 58, 0),
        (58, 62, 0), (62, 70, 0), (70, 78, 0), (78, 82, 0)
    ];

    public static int ValueWord(int from, int to, int at) =>
        Layout.KeccakFlags + Array.IndexOf(ValueWords, (from, to, at));

    public static int WindowWord(int offset) => offset switch
    {
        0 => 0,
        8 => 1,
        16 => LeanVmHash.StateLanes,
        _ => LeanVmHash.StateLanes + 1 + Array.IndexOf(WindowOffsets, offset),
    };

    /// <summary>Sixteen bits embed in a binary polynomial of degree at most 23, and a product of two embeddings
    /// projects to the AND of what they embed: each unit vector's embedding, and per bit of the projection the product
    /// coefficients it is the parity of.</summary>
    private static readonly uint[] RmfeEmbed =
    [
        0x40c50b, 0x7f79f2, 0x4b4e0a, 0x72740c, 0x5357da, 0x1d1c9e, 0x04be6e, 0x785246, 0x097cdc, 0x109e7e, 0x1f1454,
        0x213cfc, 0x4cfcc8, 0x775770, 0x187386, 0x818a16,
    ];

    private static readonly ulong[] RmfeProject =
    [
        0x1, 0x7fffffffffff, 0x274e9d3a74e9, 0x1d3a74e9d3a7, 0x65cb972e5cb9, 0x5cb972e5cb97, 0x6690aec7cd21, 0x5d8f9a42bb1f,
        0x73485763e690, 0x3750967c6ea1, 0x12cf8dd4259f, 0x1ba84b3e3750, 0x0ad0c9f715a1, 0x064fb8ad0c9f, 0x456864fb8ad0,
        0x400000000000,
    ];

    private sealed record Claim(E Value, E[] Mu, E[] Point, E[] Weights);

    /// <summary>The position <paramref name="k"/> columns along from <paramref name="j"/>, in the same row and slice.</summary>
    private static int Along(int j, int k)
    {
        int lane = j / 64, z = j % 64;
        return 64 * ((lane % 5 + k) % 5 + 5 * (lane / 5)) + z;
    }

    /// <summary>The transpose of theta, rho, pi on weight vectors, <c>&lt;w, L(a)&gt; = &lt;L^T(w), a&gt;</c>, for
    /// <c>w[j] = laneWeights[j / 64] eqZ[j % 64]</c>, into <paramref name="result"/>.</summary>
    private static void LinearTranspose(ReadOnlySpan<E> laneWeights, ReadOnlySpan<E> eqZ, E[] result)
    {
        // First the weight each position of theta's output carries, and its column sums.
        Span<E> columns = stackalloc E[5 * 64];
        columns.Clear();
        for (int lane = 0; lane < LeanVmHash.StateLanes; lane++)
        {
            E laneWeight = laneWeights[LeanVmHash.Pi[lane]];
            int rho = LeanVmHash.Rho[lane];
            Span<E> column = columns.Slice(64 * (lane % 5), 64);
            for (int z = 0; z < 64; z++)
            {
                E g = laneWeight * eqZ[(z + rho) % 64];
                result[64 * lane + z] = g;
                column[z] += g;
            }
        }
        for (int j = 0; j < Bits; j++)
        {
            int x = j / 64 % 5, z = j % 64;
            result[j] += columns[64 * ((x + 1) % 5) + z] + columns[64 * ((x + 4) % 5) + (z + 1) % 64];
        }
    }

    /// <summary>The instance weights of a claim made at the polynomial point <paramref name="s"/>: each unit vector's
    /// embedding at s.</summary>
    private static E[] InstanceWeights(E s)
    {
        E[] powers = new E[EmbedBits];
        powers[0] = E.One;
        for (int b = 1; b < EmbedBits; b++) powers[b] = powers[b - 1] * s;
        E[] result = new E[Pack];
        for (int i = 0; i < Pack; i++)
        {
            E sum = E.Zero;
            for (int b = 0; b < EmbedBits; b++)
                if (((RmfeEmbed[i] >> b) & 1) == 1) sum += powers[b];
            result[i] = sum;
        }
        return result;
    }

    /// <summary>A claim on the states <paramref name="step"/> layers below the committed outputs becomes one on the
    /// states a layer further down, its weights written to <paramref name="weights"/>, which the claim then holds.</summary>
    private static Claim VerifyLayer(ref Transcript transcript, KeccakShape shape, int step, Claim claim, E[] weights)
    {
        // 1] The product polynomial: the claim's weighted sum of the packs' unprojected chi.
        E[] product = transcript.NextScalars(ProductBits);
        E projected = E.Zero;
        for (int c = 0; c < ProductBits; c++)
        {
            E functional = E.Zero;
            for (int i = 0; i < Pack; i++)
                if (((RmfeProject[i] >> c) & 1) == 1) functional += claim.Mu[i];
            projected += functional * product[c];
        }
        // iota flips known positions of lane 0 in every instance.
        E[] segments = Multilinear.EqKernel(claim.Point.AsSpan(shape.PackBits));
        E iota = E.Zero;
        for (int segment = 0; segment < Math.Min(segments.Length, shape.Segments); segment++)
        {
            ulong constant = LeanVmHash.RoundConstants[shape.Depth * (segment + 1) - step - 1];
            E bits = E.Zero;
            for (int z = 0; z < 64; z++)
                if (((constant >> z) & 1) == 1) bits += claim.Weights[z];
            iota += segments[segment] * bits;
        }
        LeanVmRejection.Require(projected + iota * E.Sum(claim.Mu) == claim.Value, LeanVmVerifierError.KeccakProduct);

        // 2] At a random point a pack is one field element, and the polynomial's value a sumcheck claim.
        E challenge = transcript.Sample();
        E s = (challenge.Square() + challenge + new E(1UL << 61, 0)) * new E(1, 0, 1);
        E[] mu = InstanceWeights(s);
        E kappa = E.Sum(mu);
        E value = Multilinear.PolyEval(product, s);

        // 3] The pack and the segment.
        E?[] equalities = new E?[claim.Point.Length];
        for (int i = 0; i < equalities.Length; i++) equalities[i] = claim.Point[i];
        (E[] point, value) = transcript.Sumcheck(value, 3, equalities);

        // 4] The bit position: sum_j w[j] (kappa T[j] + (kappa + T[j + 1]) T[j + 2]), the weights one more factor.
        (E[] local, value) = transcript.Sumcheck(value, 4, LocalBits);
        E[] t = transcript.NextScalars(3);
        // Position j = 64 lane + z splits the point in two, so eq(local, j) = eq_z[z] eq_lane[lane].
        E[] eqZ = Multilinear.EqKernel(local.AsSpan(0, 6));
        E[] eqLane = Multilinear.EqKernel(local.AsSpan(6));
        E atLocal = E.Zero;
        for (int lane = 0; lane < LeanVmHash.StateLanes; lane++)
            atLocal += eqLane[lane] * Multilinear.Dot(eqZ, claim.Weights.AsSpan(64 * lane, 64));
        LeanVmRejection.Require(atLocal * (kappa * t[0] + (kappa + t[1]) * t[2]) == value, LeanVmVerifierError.KeccakLayer);

        // 5] t[k] = sum_j eq[j] T[j + k]: one claim on the state before chi, then on the round's input through the
        // linear map. The next claim is quadratic in beta.
        E beta = transcript.Sample();
        E[] laneWeights = new E[LeanVmHash.StateLanes];
        for (int lane = 0; lane < laneWeights.Length; lane++)
        {
            E Shifted(int k) => eqLane[Along(64 * lane, k) / 64];
            laneWeights[lane] = eqLane[lane] + beta * (Shifted(4) + beta * Shifted(3));
        }
        LinearTranspose(laneWeights, eqZ, weights);
        return new Claim(t[0] + beta * (t[1] + beta * t[2]), mu, point, weights);
    }

    private static E[] SlotRow(KeccakShape shape, Claim claim, int first, int count, E[] slots)
    {
        E[] segments = Multilinear.EqKernel(claim.Point.AsSpan(shape.PackBits));
        E[] row = new E[64];
        for (int segment = 0; segment < count; segment++)
        {
            for (int lane = 0; lane < LeanVmHash.StateLanes; lane++)
            {
                E scale = segments[segment] * slots[LeanVmHash.StateLanes * (first + segment) + lane];
                for (int z = 0; z < 64; z++) row[z] += scale * claim.Weights[64 * lane + z];
            }
        }
        return row;
    }

    private static void AddWindow(E[] weights, E word, int from, int length, int to)
    {
        for (int z = 0; z < length; z++) weights[from + z] += word * new K(1UL << (to + z));
    }

    public static void WriteOutputWords(ReadOnlySpan<ulong> lanes, Span<E> output)
    {
        for (int lane = 0; lane < lanes.Length; lane++) output[lane] = new E(lanes[lane], 0);
        output[LeanVmHash.StateLanes] = new E((uint)lanes[2], 0);
        foreach (int offset in WindowOffsets)
        {
            ulong word = 0;
            for (int b = Math.Max(0, offset); b < Math.Min(offset + 8, 20); b++)
                word |= ((lanes[b / 8] >> (8 * (b % 8))) & 255) << (8 * (b - offset));
            output[WindowWord(offset)] = new E(word, 0);
        }
    }

    public static E[] OutputWeights(E[] words)
    {
        E[] result = new E[Bits];
        for (int lane = 0; lane < LeanVmHash.StateLanes; lane++) AddWindow(result, words[lane], 64 * lane, 64, 0);
        AddWindow(result, words[LeanVmHash.StateLanes], 64 * 2, 32, 0);
        foreach (int offset in WindowOffsets)
        {
            int from = Math.Max(offset, 0);
            int to = Math.Min(offset + 8, 20);
            AddWindow(result, words[WindowWord(offset)], 8 * from, 8 * (to - from), 8 * (from - offset));
        }
        return result;
    }

    private static E[] InputSliceWeights(E[] words, E[] slots)
    {
        E[] result = new E[64];
        for (int flag = 0; flag < Layout.KeccakFlags; flag++)
            result[flag] += words[flag] * slots[Layout.QKeccakSlots + Layout.KeccakFlagCol];

        for (int i = 0; i < ValueWords.Length; i++)
        {
            (int from, int to, int at) = ValueWords[i];
            for (int b = from; b < to; b++)
                AddWindow(result, words[Layout.KeccakFlags + i] * slots[b / 8], 8 * (b % 8), 8, 8 * (at + b - from));
        }

        for (int i = 0; i < 6; i++)
        {
            int slot = Layout.QKeccakSlots + (i < 3 ? Layout.KeccakPartBCol : Layout.KeccakPartACol);
            AddWindow(result, words[PartLow + i] * slots[slot], 0, 16 * (1 + i % 3), 0);
        }
        return result;
    }

    public static (E[] Point, E[] Slices) Verify(ref Transcript transcript, KeccakShape shape, E[] instance,
        E[] output, E outputValue, E[] inputs, E inputValue)
    {
        E[] segment = transcript.Samples(Multilinear.Log2Ceil((ulong)shape.Segments));
        E[] point = [.. instance.AsSpan(PackBits), .. segment];
        E committed = transcript.NextScalar();
        Claim first = new(committed + Multilinear.EqKernel(segment)[shape.Segments - 1] * outputValue,
            Multilinear.EqKernel(instance.AsSpan(0, PackBits)), point, output);
        Claim claim = first;
        E[] scratch = new E[Bits];
        for (int step = 0; step < shape.Depth; step++)
            claim = VerifyLayer(ref transcript, shape, step, claim, scratch);

        E gamma = transcript.Sample();
        E target = claim.Value + gamma * (committed + gamma * inputValue);
        (E[] at, E value) = transcript.Sumcheck(target, 3, shape.LogSteps + shape.SlotBits);
        E[] slices = transcript.NextScalars(64);
        ReadOnlySpan<E> stepPoint = at.AsSpan(0, shape.LogSteps);
        E[] slots = Multilinear.EqKernel(at.AsSpan(shape.LogSteps));
        E onInputs = Multilinear.Evaluate(claim.Mu, stepPoint[..PackBits])
            * Multilinear.EqEval(claim.Point.AsSpan(0, shape.PackBits), stepPoint[PackBits..]);
        E onInstance = Multilinear.EqEval(instance, stepPoint);
        E[] inputsRow = SlotRow(shape, claim, 0, shape.Segments, slots);
        E[] committedRow = SlotRow(shape, first, 1, shape.Segments - 1, slots);
        E[] wordsRow = InputSliceWeights(inputs, slots);
        E total = E.Zero;
        for (int z = 0; z < 64; z++)
            total += slices[z] * (onInputs * inputsRow[z] + onInstance * gamma * (committedRow[z] + gamma * wordsRow[z]));
        LeanVmRejection.Require(total == value, LeanVmVerifierError.KeccakOpening);
        return (at, slices);
    }
}
