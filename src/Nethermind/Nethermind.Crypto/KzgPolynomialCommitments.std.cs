// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Serialization.Ssz.Merkleization;
using G1 = Nethermind.Crypto.Bls.P1;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;
using G2Affine = Nethermind.Crypto.Bls.P2Affine;
using GT = Nethermind.Crypto.Bls.PT;

namespace Nethermind.Crypto;

public static partial class KzgPolynomialCommitments
{
    // blst_precompute_lines writes 68 Fp6 values, each six 6-limb Fp elements
    private const int MillerLoopLinesLength = 68 * 6 * 6;

    private static long[]? _g2GeneratorLines;
    private static long[]? _tauG2Lines;

    /// <exception cref="ArgumentOutOfRangeException" />
    public static partial bool TryComputeCommitmentHashV1(ReadOnlySpan<byte> commitment, Span<byte> hashBuffer)
    {
        if (commitment.Length != Ckzg.BytesPerCommitment)
            return false;

        ArgumentOutOfRangeException.ThrowIfNotEqual(hashBuffer.Length, Eip4844Constants.BytesPerBlobVersionedHash, nameof(hashBuffer));

        if (ThreadSha256.TryHashDataArm(commitment, hashBuffer) || SHA256.TryHashData(commitment, hashBuffer, out _))
        {
            hashBuffer[0] = KzgBlobHashVersionV1;
            return true;
        }

        return false;
    }

    static partial void LoadPointEvaluationLines(string trustedSetupPath)
    {
        // c-kzg reads the file with fscanf, so only the order of the whitespace-separated tokens counts, not
        // the line layout. The tokens are the G1 and G2 point counts, the G1 Lagrange points, the G2 monomial
        // points [tau^i]G2 and the G1 monomial points [tau^i]G1.
        string[] tokens = File.ReadAllText(trustedSetupPath).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int g1Count = int.Parse(tokens[0]);
        int g2Count = int.Parse(tokens[1]);

        G2Affine tauG2 = new(stackalloc long[G2Affine.Sz]);
        G1Affine tauG1 = new(stackalloc long[G1Affine.Sz]);
        if (!tauG2.TryDecode(Convert.FromHexString(tokens[2 + g1Count + 1]), out _)
            || !tauG1.TryDecode(Convert.FromHexString(tokens[2 + g1Count + g2Count + 1]), out _))
            throw new InvalidOperationException("Invalid [tau] point in the trusted setup");

        long[] tauG2Lines = new long[MillerLoopLinesLength];
        tauG2.PrecomputeLines(tauG2Lines);

        long[] g2GeneratorLines = new long[MillerLoopLinesLength];
        G2Affine.Generator(stackalloc long[G2Affine.Sz]).PrecomputeLines(g2GeneratorLines);

        // e([tau]G1, G2) == e(G1, [tau]G2) holds only if both points are the ones the setup's tau defines
        if (!GT.FinalVerify(
                MillerLoop(g2GeneratorLines, tauG1, stackalloc long[GT.Sz]),
                MillerLoop(tauG2Lines, G1Affine.Generator(stackalloc long[G1Affine.Sz]), stackalloc long[GT.Sz])))
            throw new InvalidOperationException("The [tau]G1 and [tau]G2 points of the trusted setup do not match");

        _tauG2Lines = tauG2Lines;
        _g2GeneratorLines = g2GeneratorLines;
    }

    /// <remarks>
    /// Checks the EIP-4844 <c>verify_kzg_proof</c> equation e(C - [y]G1, G2) == e(π, [τ - z]G2) in the form
    /// e(C - [y]G1 + [z]π, G2) == e(π, [τ]G2). Both G2 points are then fixed, so their Miller-loop lines are
    /// precomputed at setup load, and a G1 multiplication replaces the G2 one. The input checks match c-kzg:
    /// z and y must be canonical field elements, and the commitment and proof compressed G1 subgroup points.
    /// </remarks>
    [SkipLocalsInit]
    public static partial bool VerifyProof(
        ReadOnlySpan<byte> commitment,
        ReadOnlySpan<byte> z,
        ReadOnlySpan<byte> y,
        ReadOnlySpan<byte> proof)
    {
        // read first: blocks until the setup, and with it the lines, is loaded, or throws when it never will be
        _ = CkzgSetup;

        if (commitment.Length != Ckzg.BytesPerCommitment || proof.Length != Ckzg.BytesPerProof
            || !IsCanonicalFieldElement(z) || !IsCanonicalFieldElement(y))
            return false;

        G1Affine commitmentPoint = new(stackalloc long[G1Affine.Sz]);
        G1Affine proofPoint = new(stackalloc long[G1Affine.Sz]);
        if (!commitmentPoint.TryDecode(commitment, out _) || !commitmentPoint.InGroup()
            || !proofPoint.TryDecode(proof, out _) || !proofPoint.InGroup())
            return false;

        Span<long> lhsBuffer = stackalloc long[G1.Sz];
        lhsBuffer.Clear();
        Span<byte> scalar = stackalloc byte[Ckzg.BytesPerFieldElement];

        G1 lhs = new G1(lhsBuffer).Add(proofPoint).Mult(ToLittleEndian(z, scalar));
        lhs.Add(G1.Generator(stackalloc long[G1.Sz]).Mult(ToLittleEndian(y, scalar)).Neg()).Add(commitmentPoint);

        return GT.FinalVerify(
            MillerLoop(_g2GeneratorLines!, lhs.ToAffine(), stackalloc long[GT.Sz]),
            MillerLoop(_tauG2Lines!, proofPoint, stackalloc long[GT.Sz]));
    }

    private static bool IsCanonicalFieldElement(ReadOnlySpan<byte> element) =>
        element.Length == Ckzg.BytesPerFieldElement && element.SequenceCompareTo(BlsModulusBigEndian) < 0;

    /// <returns><paramref name="destination"/> holding <paramref name="bigEndian"/> reversed, the byte order blst scalars take.</returns>
    private static ReadOnlySpan<byte> ToLittleEndian(ReadOnlySpan<byte> bigEndian, Span<byte> destination)
    {
        bigEndian.CopyTo(destination);
        destination.Reverse();
        return destination;
    }

    /// <remarks>
    /// The pairing with infinity is one, so infinity skips the loop rather than rely on how
    /// <c>blst_miller_loop_lines</c>, which has no infinity check, evaluates the lines at (0, 0).
    /// </remarks>
    private static GT MillerLoop(long[] g2Lines, G1Affine point, Span<long> buffer)
    {
        if (point.IsInf())
            return GT.One(buffer);

        GT result = new(buffer);
        result.MillerLoopLines(g2Lines, point);
        return result;
    }
}
