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

/// <summary>The WHIR opening (<c>whir.rs</c>; <c>formal/Statement/Verifier/Whir.lean</c>, its constants in
/// <c>formal/Statement/LeanVmVerifier.lean</c>).</summary>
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
    public const int FoldGrindingBits = 7;
    public const int BatchGrindingBits = 13;
    public const int OodGrindingBits = 15;

    /// <summary>The query counts by log inverse rate (1 to 4), then stacked size (2^16 to 2^30), then level.</summary>
    private static readonly int[][][] Queries =
    [
        [[230, 60, 42], [225, 58, 38], [222, 57, 35], [220, 56, 34], [219, 55, 33, 27], [218, 55, 32, 25], [218, 55, 32, 24], [218, 55, 32, 23], [218, 55, 32, 23, 20], [218, 55, 32, 23, 19], [218, 55, 32, 23, 18], [218, 55, 32, 23, 18], [218, 55, 32, 23, 18, 16], [218, 55, 32, 23, 18, 15], [218, 55, 32, 23, 18, 15]],
        [[112, 47, 35], [111, 46, 32], [110, 45, 31], [110, 45, 29], [109, 44, 29, 24], [109, 44, 28, 23], [109, 44, 28, 22], [109, 44, 28, 21], [109, 44, 28, 21, 18], [109, 44, 28, 21, 17], [109, 44, 28, 21, 17], [109, 44, 28, 21, 17], [109, 44, 28, 21, 17, 15], [109, 44, 28, 21, 17, 15], [109, 44, 28, 21, 17, 15]],
        [[74, 39, 30], [74, 38, 28], [73, 37, 27], [73, 37, 26], [73, 37, 25, 22], [73, 37, 25, 20], [73, 37, 25, 20], [73, 37, 25, 19], [73, 37, 25, 19, 17], [73, 37, 25, 19, 16], [73, 37, 25, 19, 16], [73, 37, 25, 19, 16], [73, 37, 25, 19, 16, 15], [73, 37, 25, 19, 16, 14], [73, 37, 25, 19, 16, 15]],
        [[56, 33, 27], [55, 32, 25], [55, 32, 24], [55, 32, 23], [55, 32, 23, 20], [55, 32, 23, 19], [55, 32, 23, 18], [55, 32, 23, 18], [55, 32, 23, 18, 16], [55, 32, 23, 18, 15], [55, 32, 23, 18, 15], [55, 32, 23, 18, 15], [55, 32, 23, 18, 15, 14], [55, 32, 23, 18, 16, 14], [55, 32, 23, 18, 16, 14]],
    ];

    private sealed record Config(int[] LogInvRates, int[] Folds, int[] QueryCounts);

    /// <summary>The opening shape at this size and rate: the ladder geometry, then the tabulated query counts.</summary>
    private static Config DeriveConfig(int logN, int logInvRate)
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

    private static ulong[] SampleQueries(Transcript transcript, ulong blockLength, int count)
    {
        int depth = Multilinear.Log2Strict(blockLength);
        int perWord = 128 / depth;
        ulong[] result = new ulong[count];
        int filled = 0;
        while (filled < count)
        {
            E sample = transcript.Sample();
            UInt128 word = new(sample.C1, sample.C0);
            int take = Math.Min(perWord, count - filled);
            for (int chunk = 0; chunk < take; chunk++) result[filled++] = (ulong)(word >> (chunk * depth)) & (blockLength - 1);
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

    private readonly record struct FoldRound(E Alpha, E Beta);

    /// <summary>One opened row, its lanes in eq_kernel order, folded at its domain point <paramref name="x"/> round by
    /// round as the prover folds the lanes, F and G the lanes 2m and 2m + 1.</summary>
    private static E FoldRow(E[] values, K x, List<FoldRound> rounds)
    {
        int length = values.Length;
        foreach (FoldRound round in rounds)
        {
            E affine = round.Alpha + round.Beta * x;
            length /= 2;
            for (int i = 0; i < length; i++) values[i] = values[2 * i + 1] + affine * values[2 * i];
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
    /// <remarks>
    /// A level's rounds fold its lanes by the affine combiner <c>G + (alpha + beta X) F</c>, the claim carried by four
    /// scalars a round and the weight folded at alpha, so the alphas are the weight's point. A non-final level then
    /// commits the folded lane's low part, sends its high part, and glues its OOD claim and its queries, each opened row
    /// folded as the lanes were and corrected by the high part. The final level sends the whole folded lane, checks the
    /// queries against it, and closes with a sumcheck over the low part.
    /// </remarks>
    public static void Verify(Transcript transcript, int logN, int logInvRate, E target, Digest root, Func<E[], E> evaluateBasis)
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
            List<FoldRound> rounds = new(foldCount);
            for (int round = 0; round < foldCount; round++)
            {
                E[] table = transcript.NextScalars(4);
                E u0 = table[0], w = table[1], c0 = table[2], c1 = table[3];
                transcript.GrindCheck(FoldGrindingBits);
                E alpha = transcript.Sample();
                E beta = transcript.Sample();
                claim = u0 + beta * c0 + alpha * (u0 + claim + alpha * w + beta * (c0 + c1));
                alphas.Add(alpha);
                rounds.Add(new FoldRound(alpha, beta));
            }

            int mu = logN - alphas.Count;
            bool finalLevel = level == levels - 1;
            Subspace subspace = new(mu);
            ulong blockLength = 1UL << (mu + config.LogInvRates[level]);
            // Level 0 committed the K witness, one leaf word per lane; every deeper level a folded E one, two words a lane.
            int lanes = 1 << foldCount;
            int leafWords = level == 0 ? lanes : 2 * lanes;
            E[] LanesOf(K[] row)
            {
                // Level 0's leaf image is reversed into eq_kernel order.
                if (level == 0)
                {
                    E[] reversed = new E[row.Length];
                    for (int i = 0; i < row.Length; i++) reversed[i] = row[row.Length - 1 - i];
                    return reversed;
                }
                E[] values = new E[row.Length / 2];
                for (int i = 0; i < values.Length; i++) values[i] = new E(row[2 * i].Value, row[2 * i + 1].Value);
                return values;
            }

            if (finalLevel)
            {
                E[] folded = transcript.NextScalars((1 << mu) + foldCount);
                transcript.GrindCheck(QueryGrindingBits);
                ulong[] finalQueries = SampleQueries(transcript, blockLength, config.QueryCounts[level]);
                K[][] finalWords = transcript.Merkle(currentRoot, blockLength, finalQueries, leafWords);
                for (int q = 0; q < finalQueries.Length; q++)
                {
                    K x = new(finalQueries[q]);
                    E value = FoldRow(LanesOf(finalWords[q]), x, rounds);
                    LeanVmRejection.Require(value == NovelEval(folded, subspace.At(x)), LeanVmVerifierError.WhirFinalQuery);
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

            E[] halves = transcript.NextScalars(2);
            Digest nextRoot = Digest.FromHalves(halves[0], halves[1]);
            E[] high = transcript.NextScalars(foldCount);
            StackClaim ood = LeanVmVerifier.ReadOod(transcript, mu, OodGrindingBits);
            // The queries and lambda, one message.
            transcript.GrindCheck(QueryGrindingBits);
            ulong[] queries = SampleQueries(transcript, blockLength, config.QueryCounts[level]);
            E lambda = transcript.Sample();
            E[] queryWeights = E.Powers(lambda, queries.Length);
            K[][] words = transcript.Merkle(currentRoot, blockLength, queries, leafWords);
            // Each row folds to the folded lane at its point; less the high part it is the low part's value there.
            E batched = E.Zero;
            K[][] queryWhats = new K[queries.Length][];
            for (int q = 0; q < queries.Length; q++)
            {
                K x = new(queries[q]);
                K[] what = queryWhats[q] = subspace.At(x);
                E correction = NovelEval(high, what) * what[mu];
                batched += queryWeights[q] * (FoldRow(LanesOf(words[q]), x, rounds) + correction);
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
