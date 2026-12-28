// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    static partial void LoadPointEvaluationLines(nint setup)
    {
        // For the polynomial X opened at zero, the commitment is [tau]G1 and the proof is G1.
        // Checking that opening binds the ceremony constants to the setup c-kzg actually loaded.
        byte[] tauG1 = Convert.FromHexString("ad3eb50121139aa34db1d545093ac9374ab7bca2c0f3bf28e27c8dcd8fc7cb42d25926fc0c97b336e9f0fb35e5a04c81");
        Span<byte> zero = stackalloc byte[Ckzg.BytesPerFieldElement];
        zero.Clear();
        if (!Ckzg.VerifyKzgProof(tauG1, zero, zero, G1Affine.Generator(stackalloc long[G1Affine.Sz]).Compress(), setup))
        {
            // Other ceremonies use c-kzg directly. Check that their commitment and verification keys agree.
            byte[] blob = new byte[Ckzg.BytesPerBlob];
            blob[Ckzg.BytesPerFieldElement - 1] = 1;
            Span<byte> commitment = stackalloc byte[Ckzg.BytesPerCommitment];
            Span<byte> proof = stackalloc byte[Ckzg.BytesPerProof];
            Span<byte> y = stackalloc byte[Ckzg.BytesPerFieldElement];
            Ckzg.BlobToKzgCommitment(commitment, blob, setup);
            Ckzg.ComputeKzgProof(proof, y, blob, zero, setup);
            if (!Ckzg.VerifyKzgProof(commitment, zero, y, proof, setup))
                throw new InvalidOperationException("The trusted setup's commitment and verification keys do not match");
            return;
        }

        G2Affine tauG2 = new(stackalloc long[G2Affine.Sz]);
        if (!tauG2.TryDecode(Convert.FromHexString("b5bfd7dd8cdeb128843bc287230af38926187075cbfbefa81009a2ce615ac53d2914e5870cb452d2afaaab24f3499f72185cbfee53492714734429b7b38608e23926c911cceceac9a36851477ba4c60b087041de621000edc98edada20c1def2"), out _))
            throw new InvalidOperationException("Invalid ceremony [tau]G2 point");

        _tauG2Lines = new long[MillerLoopLinesLength];
        tauG2.PrecomputeLines(_tauG2Lines);
        _g2GeneratorLines = new long[MillerLoopLinesLength];
        G2Affine.Generator(stackalloc long[G2Affine.Sz]).PrecomputeLines(_g2GeneratorLines);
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
        nint setup = CkzgSetup;
        if (_tauG2Lines is null)
        {
            try
            {
                return Ckzg.VerifyKzgProof(commitment, z, y, proof, setup);
            }
            catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
            {
                return false;
            }
        }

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

        Span<long> affine = stackalloc long[G1Affine.Sz];
        G1ToAffine(affine, lhs.Point);
        return GT.FinalVerify(
            MillerLoop(_g2GeneratorLines!, new G1Affine(affine), stackalloc long[GT.Sz]),
            MillerLoop(_tauG2Lines, proofPoint, stackalloc long[GT.Sz]));
    }

    internal static bool TryRecoverCells(Span<byte> recovered, ReadOnlySpan<ulong> indices, ReadOnlySpan<byte> cells, nint setup)
    {
        if (indices.Length is < BlobCellsHelper.RequiredCellsForRecovery or > Ckzg.CellsPerExtBlob ||
            cells.Length != indices.Length * Ckzg.BytesPerCell || recovered.Length != Ckzg.CellsPerExtBlob * Ckzg.BytesPerCell)
            return false;

        return RecoverCells(recovered, 0, indices, cells, (ulong)indices.Length, setup) == 0;
    }

    [LibraryImport("ckzg", EntryPoint = "recover_cells_and_kzg_proofs")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int RecoverCells(Span<byte> recovered, nint proofs, ReadOnlySpan<ulong> indices, ReadOnlySpan<byte> cells, ulong count, nint setup);

    [LibraryImport("blst", EntryPoint = "blst_p1_to_affine")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void G1ToAffine(Span<long> destination, ReadOnlySpan<long> point);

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
