// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;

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
    /// <summary>Merkle root mismatch.</summary>
    MerkleRootMismatch,
    /// <summary>Proof stream not fully consumed.</summary>
    StreamNotConsumed,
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
    /// <summary>Keccak opening ends on the wrong value.</summary>
    KeccakOpening,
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
/// A duplex sponge over Keccak-f[1600], in overwrite mode (<c>transcript.rs</c>; <c>formal/Spec/Verifier/Transcript.lean</c>).
/// </summary>
/// <remarks>
/// The rate is lanes 0..16 and the capacity lanes 16..25. A permutation writes waiting scalar <c>i</c> over lanes
/// <c>4i..4i+4</c> (its three limbs and its tag), zeroes the rest of the rate and keeps the capacity. A fifth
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
            _state[4 * i + 2] = _pendingValues[i].C2;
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
        return Challenge();
    }

    private E Challenge() => new(_state[0] ^ _state[3], _state[1] ^ _state[3], _state[2]);

    public ulong AbsorbNonce(E nonce)
    {
        Absorb(nonce, DsPowNonce);
        Duplex();
        _ground = Challenge();
        return _state[3];
    }
}

/// <summary>The verifier's view of a proof: the stream and openings it reads, and the sponge they feed
/// (<c>transcript.rs</c>; <c>formal/Spec/Verifier/Transcript.lean</c>).</summary>
internal ref struct Transcript(ReadOnlySpan<byte> proof, Digest fiatShamirIv, Digest publicInput)
{
    private readonly Sponge _sponge = new(fiatShamirIv, publicInput);
    private ReadOnlySpan<byte> _remaining = proof;

    public E Sample() => _sponge.Sample();

    public E[] Samples(int count)
    {
        E[] result = new E[count];
        for (int i = 0; i < count; i++) result[i] = Sample();
        return result;
    }

    private ReadOnlySpan<byte> Take(int size, bool fromEnd = false)
    {
        LeanVmRejection.Require(size <= _remaining.Length, LeanVmVerifierError.StreamExhausted);
        ReadOnlySpan<byte> result = fromEnd ? _remaining[^size..] : _remaining[..size];
        _remaining = fromEnd ? _remaining[..^size] : _remaining[size..];
        return result;
    }

    private E Next() => MemoryMarshal.Read<E>(Take(24));

    public Digest NextDigest()
    {
        Digest digest = Digest.FromBytes(Take(32));
        _sponge.Observe(digest.Low);
        _sponge.Observe(digest.High);
        return digest;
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
    /// its fourth lane with the low <paramref name="bits"/> bits zero. A grind of zero bits is nothing.</summary>
    public void GrindCheck(int bits)
    {
        if (bits == 0) return;
        E nonce = Next();
        ulong pow = _sponge.AbsorbNonce(nonce);
        ulong mask = bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1;
        LeanVmRejection.Require((pow & mask) == 0, LeanVmVerifierError.GrindingNonce);
    }

    /// <summary>The leaf images at <paramref name="queries"/>, authenticated against <paramref name="root"/>.</summary>
    /// <remarks>Rows and missing siblings are read from the back in ascending position order. All dimensions
    /// derive from the verifier's query schedule. Only one frontier of the pruned tree is live at a time.</remarks>
    public K[][] Merkle(Digest root, int height, ulong[] queries, int rowWords, int leafWords)
    {
        ulong[] positions = (ulong[])queries.Clone();
        Array.Sort(positions);
        int count = 0;
        foreach (ulong q in positions)
            if (count == 0 || q != positions[count - 1]) positions[count++] = q;

        // Level zero is the widest row (64 K words). Deeper levels have at most 16 E values each.
        Span<byte> batch = stackalloc byte[8 * 8 * (1 << Whir.InitialFoldingFactor)];
        int width = leafWords * 8;
        K[][] leaves = new K[count][];
        Digest[] nodes = new Digest[count];
        for (int i = 0; i < count; i++)
        {
            K[] row = new K[leafWords];
            Take(rowWords * 8, true).CopyTo(MemoryMarshal.AsBytes(row.AsSpan(leafWords - rowWords)));
            leaves[i] = row;
            MemoryMarshal.AsBytes(row.AsSpan()).CopyTo(batch[((i % 8) * width)..]);
            if (i % 8 == 7 || i + 1 == count)
                LeanVmHash.HashEach(batch, width, nodes.AsSpan(i - i % 8, i % 8 + 1));
        }
        K[][] results = new K[queries.Length][];
        for (int i = 0; i < results.Length; i++)
            results[i] = leaves[Array.BinarySearch(positions, 0, count, queries[i])];

        for (int level = 0; level < height; level++)
        {
            int parents = 0;
            for (int i = 0; i < count; i++)
            {
                ulong position = positions[i];
                Digest node = nodes[i];
                Digest sibling = i + 1 < count && positions[i + 1] == (position ^ 1)
                    ? nodes[++i] : Digest.FromBytes(Take(32, true));
                int offset = (int)(position & 1) * 32;
                Span<byte> pair = batch.Slice((parents % 8) * 64, 64);
                node.WriteTo(pair[offset..]);
                sibling.WriteTo(pair[(32 - offset)..]);
                positions[parents] = position >> 1;
                if (parents % 8 == 7 || i + 1 == count)
                    LeanVmHash.HashEach(batch, 64, nodes.AsSpan(parents - parents % 8, parents % 8 + 1));
                parents++;
            }
            count = parents;
        }
        LeanVmRejection.Require(count == 1 && nodes[0] == root, LeanVmVerifierError.MerkleRootMismatch);
        return results;
    }

    /// <summary>
    /// A sumcheck round's polynomial <c>c0 + c1 X + c2 X^2 + ...</c>, without a grind. Without an equality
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
        return poly;
    }

    /// <summary>Nothing of the proof is left unread.</summary>
    public void Finish() => LeanVmRejection.Require(_remaining.IsEmpty, LeanVmVerifierError.StreamNotConsumed);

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
