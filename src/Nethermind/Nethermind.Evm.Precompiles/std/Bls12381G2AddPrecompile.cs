// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Specs;
using G2 = Nethermind.Crypto.Bls.P2;
using G2Affine = Nethermind.Crypto.Bls.P2Affine;

namespace Nethermind.Evm.Precompiles;

public partial class Bls12381G2AddPrecompile
{
    public static Address Address { get; } = Address.FromNumber(0x0d);

    [SkipLocalsInit]
    public partial Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec _)
    {
        if (!ValidateInputLength(inputData))
            return Errors.InvalidInputLength;

        // Affine inputs take the cheaper curve check and the mixed addition; the sum is the first point, made Jacobian in place
        Span<long> sum = stackalloc long[G2.Sz];
        G2Affine x = new(sum[..G2Affine.Sz]);
        G2Affine y = new(stackalloc long[G2Affine.Sz]);
        Result result =
            x.TryDecodeRaw(inputData[..Eip2537.LenG2].Span) &&
            y.TryDecodeRaw(inputData[Eip2537.LenG2..].Span);

        if (result)
        {
            // adding to infinity point has no effect
            if (x.IsInf())
                return inputData[Eip2537.LenG2..].ToArray();

            if (y.IsInf())
                return inputData[..Eip2537.LenG2].ToArray();

            // z = 1 + 0·u
            Span<long> z = sum[G2Affine.Sz..];
            Bls12381Affine.MontgomeryOne.CopyTo(z);
            z[Bls12381Affine.MontgomeryOne.Length..].Clear();
            G2 res = new G2(sum).Add(y);
            return res.EncodeRaw();
        }

        return result.Error!;
    }
}
