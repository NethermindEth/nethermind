// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>The normalized subspace polynomials <c>What_i = W_i / W_i(beta_i)</c> for <c>i &lt;= mu</c>, at points
/// of the RS domain (<c>whir.rs</c>).</summary>
internal sealed class Subspace
{
    private readonly K[] _roots;
    private readonly K[] _inverses;

    public Subspace(int mu)
    {
        _roots = Roots(mu);
        _inverses = new K[_roots.Length];
        for (int i = 0; i < _roots.Length; i++) _inverses[i] = _roots[i].Inverse();
    }

    /// <summary>The subspace polynomials' normalizers. The subspaces are spanned by powers of x, so every one lies in K.</summary>
    private static K[] Roots(int logN)
    {
        K[] roots = new K[logN + 1];
        roots[0] = new K(1);
        List<K> layer = [];
        for (int i = 1; i <= logN; i++) layer.Add(new K(1UL << i));
        for (int n = 0; n < logN; n++)
        {
            K root = roots[n];
            for (int i = 0; i < layer.Count; i++) layer[i] = layer[i].Square() + root * layer[i];
            roots[n + 1] = layer[0];
            layer.RemoveAt(0);
        }
        return roots;
    }

    /// <summary><c>What_i(x)</c> for <c>i &lt;= mu</c>, by <c>W_(i+1) = W_i^2 + W_i(beta_i) W_i</c>.</summary>
    public K[] At(K x)
    {
        K basis = x;
        K[] values = new K[_roots.Length];
        for (int i = 0; i < _roots.Length; i++)
        {
            values[i] = basis * _inverses[i];
            basis = basis.Square() + _roots[i] * basis;
        }
        return values;
    }
}

/// <summary>The WHIR opening (<c>whir.rs</c>; <c>formal/Spec/Verifier/Whir.lean</c>, its constants in
/// <c>formal/Spec/Verifier/Parameters.lean</c>).</summary>
internal static class Whir
{
    public const int MinLogInvRate = 1;
    public const int MaxLogInvRate = 4;
    /// <summary>Level 0's fold count, which is also the number of lanes a level-0 leaf holds.</summary>
    public const int InitialFoldingFactor = 6;
    public const int SubsequentFoldingFactor = 4;
    public const int RsDomainInitialReductionFactor = 3;
    public const int RsDomainSubsequentReductionFactor = 1;
    /// <summary>Folding stops once at most this many variables remain: the final level is sent in clear.</summary>
    public const int ResidualMaxLog = 5;
    public const int QueryGrindingBits = 17;

    /// <summary>The query counts by log inverse rate (1 to 4), then stacked size (2^16 to 2^30), then level.</summary>
    private static readonly int[][][] Queries =
    [
        [[223,56,30], [223,56,31], [223,56,32], [223,56,32], [223,56,32,22], [223,56,32,22], [224,56,32,23], [224,56,32,23], [224,56,32,23,17], [224,56,32,23,17], [224,56,32,23,18], [225,56,32,23,18], [225,56,32,23,18,14], [225,56,32,23,18,14], [226,56,32,23,18,14]],
        [[112,45,27], [112,45,28], [112,45,28], [112,45,28], [112,45,28,20], [112,45,28,20], [112,45,28,21], [112,45,28,21], [112,45,28,21,16], [112,45,28,21,16], [112,45,28,21,16], [112,45,28,21,16], [112,45,28,21,16,13], [113,45,28,21,16,14], [113,45,28,21,17,14]],
        [[75,37,24], [75,37,25], [75,38,25], [75,38,25], [75,38,25,18], [75,38,25,19], [75,38,25,19], [75,38,25,19], [75,38,25,19,15], [75,38,25,19,15], [75,38,25,19,15], [75,38,25,19,15], [75,38,25,19,15,13], [75,38,25,19,15,13], [75,38,25,19,16,13]],
        [[56,32,22], [56,32,22], [56,32,23], [56,32,23], [56,32,23,17], [56,32,23,17], [56,32,23,18], [56,32,23,18], [56,32,23,18,14], [56,32,23,18,14], [56,32,23,18,14], [56,32,23,18,15], [56,32,23,18,15,12], [57,32,23,18,15,12], [57,33,23,18,15,12]],
    ];

    internal sealed record Config(int[] LogInvRates, int[] Folds, int[] QueryCounts);

    /// <summary>The opening shape at this size and rate: the ladder geometry, then the tabulated query counts.</summary>
    internal static Config DeriveConfig(int logN, int logInvRate)
    {
        bool tabulated = logInvRate >= MinLogInvRate && logInvRate <= MaxLogInvRate && logN >= Layout.MinStackedLog && logN <= Layout.MaxStackedLog;
        LeanVmRejection.Require(tabulated, LeanVmVerifierError.WhirShape);
        int[] queries = Queries[logInvRate - MinLogInvRate][logN - Layout.MinStackedLog];
        List<int> folds = [InitialFoldingFactor];
        List<int> rates = [logInvRate];
        int remaining = logN - InitialFoldingFactor;
        while (remaining > ResidualMaxLog)
        {
            int reduction = folds.Count == 1 ? RsDomainInitialReductionFactor : RsDomainSubsequentReductionFactor;
            rates.Add(rates[^1] + folds[^1] - reduction);
            int fold = Math.Min(SubsequentFoldingFactor, remaining);
            remaining -= fold;
            folds.Add(fold);
        }
        LeanVmRejection.Require(queries.Length == folds.Count, LeanVmVerifierError.QueryCountLadder);
        return new Config([.. rates], [.. folds], queries);
    }

    private static ulong[] SampleQueries(ref Transcript transcript, ulong blockLength, int count)
    {
        int depth = Multilinear.Log2Strict(blockLength);
        int perWord = 192 / depth;
        Span<ulong> limbs = stackalloc ulong[4];
        limbs[3] = 0;
        ulong[] result = new ulong[count];
        int filled = 0;
        while (filled < count)
        {
            E sample = transcript.Sample();
            limbs[0] = sample.C0;
            limbs[1] = sample.C1;
            limbs[2] = sample.C2;
            int take = Math.Min(perWord, count - filled);
            for (int chunk = 0; chunk < take; chunk++)
            {
                int bit = chunk * depth;
                int index = bit / 64;
                UInt128 word = new(limbs[index + 1], limbs[index]);
                result[filled++] = (ulong)(word >> (bit % 64)) & (blockLength - 1);
            }
        }
        return result;
    }

    /// <summary><c>P(x) = sum_c p_c X_c(x)</c>, <c>p</c> the coefficients in the novel basis, <c>X_c(x)</c> the product
    /// of <c>What_i(x)</c> over the set bits <c>i</c> of <c>c</c> (Annex D).</summary>
    private static E NovelEval(ReadOnlySpan<E> coefficients, K[] what)
    {
        K[] basis = new K[Math.Max(1, coefficients.Length)];
        basis[0] = new K(1);
        int length = 1;
        foreach (K value in what)
        {
            if (length >= coefficients.Length) break;
            int doubled = Math.Min(length, basis.Length - length);
            for (int i = 0; i < doubled; i++) basis[length + i] = basis[i] * value;
            length += doubled;
        }
        if (length < coefficients.Length) throw new InvalidOperationException("the novel basis needs What_i for every bit of its indices");
        E sum = E.Zero;
        for (int c = 0; c < coefficients.Length; c++) sum += coefficients[c] * basis[c];
        return sum;
    }

    internal static void VerifyFinalQuery(E[] row, E[] rounds, ReadOnlySpan<E> folded, K[] what)
    {
        E value = FoldRow(row, rounds);
        LeanVmRejection.Require(value == NovelEval(folded, what), LeanVmVerifierError.WhirFinalQuery);
    }

    private static E FoldRow(E[] values, E[] rounds)
    {
        int length = values.Length;
        foreach (E alpha in rounds)
        {
            length /= 2;
            for (int i = 0; i < length; i++) values[i] = values[2 * i] + alpha * (values[2 * i] + values[2 * i + 1]);
        }
        if (length != 1) throw new InvalidOperationException("one round per lane variable");
        return values[0];
    }

    /// <summary>The level's batched query claims, as one weight at <paramref name="point"/>: each query's novel-basis
    /// column weight <c>prod_k (1 + p_k (1 + What_k(x_q)))</c>, scaled by its power of the level's lambda.</summary>
    /// <param name="messageLog">The level's message log size, the length the point must have.</param>
    /// <param name="queryWhats">Each query's <c>What_k(x_q)</c>, from the level's subspace.</param>
    /// <param name="queryWeights">Each query's power of lambda.</param>
    /// <param name="point">The terminal point, restricted to the level's message coordinates.</param>
    private static E InducedWeight(int messageLog, K[][] queryWhats, E[] queryWeights, ReadOnlySpan<E> point)
    {
        LeanVmRejection.Require(point.Length == messageLog, LeanVmVerifierError.InducedBasisDimensions);
        E total = E.Zero;
        for (int q = 0; q < queryWhats.Length; q++)
        {
            K[] what = queryWhats[q];
            E product = queryWeights[q];
            for (int k = 0; k < point.Length; k++) product *= E.One + point[k] * (new K(1) + what[k]);
            total += product;
        }
        return total;
    }

    /// <summary>One claim glued into the running claim, and the weight it owes back: a power of the level's lambda
    /// times a function of the terminal point, restricted to the level's own message coordinates.</summary>
    private sealed record GluedClaim(E Scalar, int FoldStart, Func<E[], E> WeightAt);

    /// <summary>
    /// Verifies the base-field multilevel opening with a one-point terminal check.
    /// </summary>
    public static void Verify(ref Transcript transcript, int logN, int stackLanes, int logInvRate, E target, Digest root, Func<E[], E> evaluateBasis)
    {
        Config config = DeriveConfig(logN, logInvRate);
        int levels = config.Folds.Length;
        E claim = target;
        List<E> alphas = [];
        List<GluedClaim> glued = [];
        Digest currentRoot = root;

        for (int level = 0; level < levels; level++)
        {
            int foldCount = config.Folds[level];
            (E[] rounds, E foldedClaim) = transcript.Sumcheck(claim, 3, foldCount);
            claim = foldedClaim;
            alphas.AddRange(rounds);

            int mu = logN - alphas.Count;
            bool finalLevel = level == levels - 1;
            Subspace subspace = new(mu);
            int depth = mu + config.LogInvRates[level];
            ulong blockLength = 1UL << depth;
            int lanes = 1 << foldCount;
            int leafWords = level == 0 ? lanes : 3 * lanes;
            int rowWords = level == 0 ? stackLanes : leafWords;
            E[] LanesOf(K[] row)
            {
                // Level 0's leaf image is reversed into eq_kernel order.
                if (level == 0)
                {
                    E[] reversed = new E[row.Length];
                    for (int i = 0; i < row.Length; i++) reversed[i] = row[row.Length - 1 - i];
                    return reversed;
                }
                E[] values = new E[row.Length / 3];
                for (int i = 0; i < values.Length; i++) values[i] = new E(row[3 * i].Value, row[3 * i + 1].Value, row[3 * i + 2].Value);
                return values;
            }

            if (finalLevel)
            {
                E[] folded = transcript.NextScalars(1 << mu);
                transcript.GrindCheck(QueryGrindingBits);
                ulong[] finalQueries = SampleQueries(ref transcript, blockLength, config.QueryCounts[level]);
                K[][] finalWords = transcript.Merkle(currentRoot, depth, finalQueries, rowWords, leafWords);
                for (int q = 0; q < finalQueries.Length; q++)
                {
                    K x = new(finalQueries[q]);
                    VerifyFinalQuery(LanesOf(finalWords[q]), rounds, folded, subspace.At(x));
                }
                (E[] tail, E finalClaim) = transcript.Sumcheck(claim, 3, mu);
                // Each glued claim is rebound at the terminal point: the alphas its level drew after it was made, then the tail.
                E[] point = [.. alphas, .. tail];
                int laneFolds = config.Folds[0];
                E weight = evaluateBasis([.. point.AsSpan(laneFolds), .. point.AsSpan(0, laneFolds)]);
                foreach (GluedClaim gluedClaim in glued) weight += gluedClaim.Scalar * gluedClaim.WeightAt(point[gluedClaim.FoldStart..]);
                E terminal = weight * Multilinear.Evaluate(folded.AsSpan(0, 1 << mu), tail);
                LeanVmRejection.Require(terminal == finalClaim, LeanVmVerifierError.WhirTerminal);
                return;
            }

            Digest nextRoot = transcript.NextDigest();
            StackClaim ood = LeanVmVerifier.ReadOod(ref transcript, mu);
            // The queries and lambda, one message.
            transcript.GrindCheck(QueryGrindingBits);
            ulong[] queries = SampleQueries(ref transcript, blockLength, config.QueryCounts[level]);
            E lambda = transcript.Sample();
            E[] queryWeights = E.Powers(lambda, queries.Length);
            K[][] words = transcript.Merkle(currentRoot, depth, queries, rowWords, leafWords);
            E batched = E.Zero;
            K[][] queryWhats = new K[queries.Length][];
            for (int q = 0; q < queries.Length; q++)
            {
                K x = new(queries[q]);
                queryWhats[q] = subspace.At(x);
                batched += queryWeights[q] * FoldRow(LanesOf(words[q]), rounds);
            }
            // The OOD claim takes lambda, the query batch lambda^2 times its own powers of lambda.
            claim += lambda * ood.Value;
            int foldStart = alphas.Count;
            glued.Add(new GluedClaim(lambda, foldStart, ood.Weight));
            E lambda2 = lambda * lambda;
            claim += lambda2 * batched;
            int levelMu = mu;
            glued.Add(new GluedClaim(lambda2, foldStart, x => InducedWeight(levelMu, queryWhats, queryWeights, x)));
            currentRoot = nextRoot;
        }

        throw new LeanVmRejection(LeanVmVerifierError.WhirNoTerminalLevel);
    }
}
