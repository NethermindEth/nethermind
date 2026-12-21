namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>Why a proof was rejected (<c>VerifierError</c> of <c>lib.rs</c>).</summary>
public enum LeanVmVerifierError
{
    /// <summary>The proof was accepted.</summary>
    None,
    /// <summary>The bytes are not the encoding of an aggregate proof.</summary>
    Malformed,
    /// <summary>Multilinear table has the wrong size.</summary>
    MultilinearSize,
    /// <summary>Expected a power of two.</summary>
    NotPowerOfTwo,
    /// <summary>Proof stream exhausted.</summary>
    StreamExhausted,
    /// <summary>Invalid grinding nonce.</summary>
    GrindingNonce,
    /// <summary>Merkle opening missing.</summary>
    MerkleOpeningMissing,
    /// <summary>Merkle opening has the wrong shape.</summary>
    MerkleOpeningShape,
    /// <summary>Merkle opening at the wrong position.</summary>
    MerkleOpeningPosition,
    /// <summary>Merkle root mismatch.</summary>
    MerkleRootMismatch,
    /// <summary>Proof stream not fully consumed.</summary>
    StreamNotConsumed,
    /// <summary>Merkle openings not fully consumed.</summary>
    MerkleNotConsumed,
    /// <summary>A GKR layer: its children do not match the sumcheck.</summary>
    GkrLayer,
    /// <summary>A bus count is zero.</summary>
    BusCountZero,
    /// <summary>Bytecode sumcheck terminal mismatch.</summary>
    BytecodeShare,
    /// <summary>Bytecode evaluation mismatch.</summary>
    BytecodeValue,
    /// <summary>Table sumcheck terminal mismatch.</summary>
    TableSumcheckTerminal,
    /// <summary>Invalid announced table sizes.</summary>
    AnnouncedTableSizes,
    /// <summary>Invalid WHIR shape.</summary>
    WhirShape,
    /// <summary>Tabulated query count does not match the ladder.</summary>
    QueryCountLadder,
    /// <summary>Bad induced-basis dimensions.</summary>
    InducedBasisDimensions,
    /// <summary>WHIR final query does not match the final polynomial.</summary>
    WhirFinalQuery,
    /// <summary>WHIR terminal check failed.</summary>
    WhirTerminal,
    /// <summary>WHIR verification ended without a terminal level.</summary>
    WhirNoTerminalLevel,
    /// <summary>Keccak product polynomial does not carry the claim.</summary>
    KeccakProduct,
    /// <summary>Keccak layer evaluations do not match the sumcheck.</summary>
    KeccakLayer,
    /// <summary>Keccak output opening ends on the wrong value.</summary>
    KeccakOutputOpening,
    /// <summary>Keccak input opening ends on the wrong value.</summary>
    KeccakInputOpening,
    /// <summary>Announced size has a nonzero high limb.</summary>
    AnnouncedHighLimb,
    /// <summary>Invalid PCS inverse rate.</summary>
    PcsInverseRate,
    /// <summary>Committed size outside the PCS window.</summary>
    CommittedSize,
    /// <summary>Too many stacked claims.</summary>
    StackedClaims,
}

/// <summary>A rejection, thrown inside the verifier and turned into a verdict at its entry point.</summary>
internal sealed class LeanVmRejection(LeanVmVerifierError error) : Exception(error.ToString())
{
    public LeanVmVerifierError Error { get; } = error;

    public static void Require(bool condition, LeanVmVerifierError error)
    {
        if (!condition) throw new LeanVmRejection(error);
    }
}

/// <summary>
/// A duplex sponge over Keccak-f[1600], in overwrite mode (<c>transcript.rs</c>; <c>formal/Statement/Verifier/Transcript.lean</c>).
/// </summary>
/// <remarks>
/// The rate is lanes 0..16 and the capacity lanes 16..25. A permutation writes waiting scalar <c>i</c> over lanes
/// <c>4i..4i+4</c> (its two limbs, a zero lane and its tag), zeroes the rest of the rate and keeps the capacity. A fifth
/// scalar, or a challenge, permutes what waits, and every challenge takes a permutation of its own.
/// </remarks>
internal sealed class Sponge
{
    private const ulong DsObserve = 1;
    public const ulong DsPowNonce = 4;
    public const int RateScalars = 4;

    private readonly ulong[] _state = new ulong[LeanVmHash.StateLanes];
    private readonly E[] _pendingValues = new E[RateScalars];
    private readonly ulong[] _pendingTags = new ulong[RateScalars];
    private int _pending;
    private E? _ground;

    /// <summary>One permutation of the IV and the public input, from the zero state.</summary>
    public Sponge(Digest fiatShamirIv, Digest publicInput)
    {
        _state[0] = fiatShamirIv.W0;
        _state[1] = fiatShamirIv.W1;
        _state[2] = fiatShamirIv.W2;
        _state[3] = fiatShamirIv.W3;
        _state[4] = publicInput.W0;
        _state[5] = publicInput.W1;
        _state[6] = publicInput.W2;
        _state[7] = publicInput.W3;
        LeanVmHash.Permute(_state);
    }

    private void Duplex()
    {
        Array.Clear(_state, 0, 16);
        for (int i = 0; i < _pending; i++)
        {
            _state[4 * i] = _pendingValues[i].C0;
            _state[4 * i + 1] = _pendingValues[i].C1;
            _state[4 * i + 3] = _pendingTags[i];
        }
        LeanVmHash.Permute(_state);
        _pending = 0;
    }

    private void Absorb(E value, ulong tag)
    {
        if (_ground is not null) throw new InvalidOperationException("A grind is followed by a challenge.");
        if (_pending == RateScalars) Duplex();
        _pendingValues[_pending] = value;
        _pendingTags[_pending] = tag;
        _pending++;
    }

    public void Observe(E value) => Absorb(value, DsObserve);

    public E Sample()
    {
        if (_ground is { } ground)
        {
            _ground = null;
            return ground;
        }
        Duplex();
        return new E(_state[0], _state[1]);
    }

    /// <summary>Absorbs a grinding nonce and permutes: the output's first two lanes are the next challenge, kept for
    /// <see cref="Sample"/>, and its third lane is returned, the proof of work.</summary>
    public ulong AbsorbNonce(E nonce)
    {
        Absorb(nonce, DsPowNonce);
        Duplex();
        _ground = new E(_state[0], _state[1]);
        return _state[2];
    }
}

/// <summary>The verifier's view of a proof: the stream and openings it reads, and the sponge they feed
/// (<c>transcript.rs</c>; <c>formal/Statement/Verifier/Transcript.lean</c>).</summary>
/// <remarks>Its reads, challenges, grinds and openings are virtual so that a test can stand in for the prover and reach
/// a check no single change of a real proof reaches first.</remarks>
internal class Transcript(LeanVmProof proof, Digest fiatShamirIv, Digest publicInput)
{
    /// <summary>Round-by-round target in bits: every verifier message's error, after its grind, is at most 2^-125.</summary>
    public const int SecurityBits = 125;

    private readonly Sponge _sponge = new(fiatShamirIv, publicInput);
    private int _streamOffset;
    private int _openingOffset;

    /// <summary>The grind before a verifier message whose round-by-round error is <c>numerator / |E|</c>: the fewest
    /// bits that bring it to 2^-<see cref="SecurityBits"/>.</summary>
    public static int GrindingBits(UInt128 numerator)
    {
        int log = numerator <= 1 ? 0 : 128 - (int)UInt128.LeadingZeroCount(numerator - 1);
        return Math.Max(0, log - (128 - SecurityBits));
    }

    public int StreamOffset => _streamOffset;

    public virtual E Sample() => _sponge.Sample();

    public E[] Samples(int count)
    {
        E[] result = new E[count];
        for (int i = 0; i < count; i++) result[i] = Sample();
        return result;
    }

    protected virtual E Next()
    {
        LeanVmRejection.Require(_streamOffset < proof.Stream.Length, LeanVmVerifierError.StreamExhausted);
        return proof.Stream[_streamOffset++];
    }

    public E NextScalar()
    {
        E value = Next();
        _sponge.Observe(value);
        return value;
    }

    public E[] NextScalars(int count)
    {
        E[] result = new E[count];
        for (int i = 0; i < count; i++) result[i] = NextScalar();
        return result;
    }

    /// <summary>The nonce is absorbed with its own tag, and the permutation that draws the next challenge must leave
    /// its third lane with the low <paramref name="bits"/> bits zero. A grind of zero bits is nothing.</summary>
    public virtual void GrindCheck(int bits)
    {
        if (bits == 0) return;
        E nonce = Next();
        ulong pow = _sponge.AbsorbNonce(nonce);
        ulong mask = bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1;
        LeanVmRejection.Require((pow & mask) == 0, LeanVmVerifierError.GrindingNonce);
    }

    /// <summary>The leaf images at <paramref name="queries"/>, authenticated against <paramref name="root"/>.</summary>
    /// <remarks>The Rust verifier recomputes each path's root; the decoder has hashed the phase's tree once, every path's
    /// nodes among it, so its one root is every path's (<see cref="MerklePhase"/>).</remarks>
    public virtual K[][] Merkle(Digest root, ulong blockLength, ulong[] queries, int leafWords)
    {
        int height = Multilinear.Log2Strict(blockLength);
        LeanVmRejection.Require(_openingOffset < proof.Phases.Length, LeanVmVerifierError.MerkleOpeningMissing);
        MerklePhase phase = proof.Phases[_openingOffset++];
        MerklePath[] paths = phase.Paths;
        foreach (MerklePath path in paths)
            LeanVmRejection.Require(path.Leaf.Length == leafWords && phase.Height == height, LeanVmVerifierError.MerkleOpeningShape);
        bool positions = paths.Length == queries.Length;
        for (int i = 0; positions && i < paths.Length; i++) positions = paths[i].LeafIndex == queries[i];
        LeanVmRejection.Require(positions, LeanVmVerifierError.MerkleOpeningPosition);
        LeanVmRejection.Require(phase.Root == root, LeanVmVerifierError.MerkleRootMismatch);
        K[][] leaves = new K[paths.Length][];
        for (int i = 0; i < paths.Length; i++) leaves[i] = paths[i].Leaf;
        return leaves;
    }

    /// <summary>
    /// A sumcheck round's polynomial <c>c0 + c1 X + c2 X^2 + ...</c>, after the round's grind. Without an equality
    /// factor <c>q(0) + q(1) == claim</c> and the stream holds <c>c0, c2, c3, ...</c>; with one, <c>r</c>,
    /// <c>(1 + r) q(0) + r q(1) == claim</c> and the stream holds <c>c1, c2, ...</c>.
    /// </summary>
    public E[] SumcheckRoundPoly(int count, E claim, E? eqFactor)
    {
        E[] poly = new E[count];
        if (eqFactor is not { } r)
        {
            poly[0] = NextScalar();
            E[] tail = NextScalars(count - 2);
            poly[1] = claim + E.Sum(tail);
            tail.CopyTo(poly, 2);
        }
        else
        {
            E[] tail = NextScalars(count - 1);
            poly[0] = claim + r * E.Sum(tail);
            tail.CopyTo(poly, 1);
        }
        GrindCheck(GrindingBits((UInt128)(count - 1 + (eqFactor is null ? 0 : 1))));
        return poly;
    }

    /// <summary>Nothing of the proof is left unread.</summary>
    public void Finish()
    {
        LeanVmRejection.Require(_streamOffset == proof.Stream.Length, LeanVmVerifierError.StreamNotConsumed);
        LeanVmRejection.Require(_openingOffset == proof.Phases.Length, LeanVmVerifierError.MerkleNotConsumed);
    }

    /// <summary>Rounds of sumcheck, one per entry of <paramref name="equalities"/>: the point and the final claim.</summary>
    public (E[] Point, E Claim) Sumcheck(E claim, int count, ReadOnlySpan<E?> equalities)
    {
        E[] point = new E[equalities.Length];
        for (int i = 0; i < equalities.Length; i++)
        {
            E[] message = SumcheckRoundPoly(count, claim, equalities[i]);
            E challenge = Sample();
            point[i] = challenge;
            claim = Multilinear.PolyEval(message, challenge);
        }
        return (point, claim);
    }

    /// <summary><see cref="Sumcheck(E, int, ReadOnlySpan{E?})"/> with no equality factor in any of
    /// <paramref name="rounds"/> rounds.</summary>
    public (E[] Point, E Claim) Sumcheck(E claim, int count, int rounds) => Sumcheck(claim, count, new E?[rounds]);
}
