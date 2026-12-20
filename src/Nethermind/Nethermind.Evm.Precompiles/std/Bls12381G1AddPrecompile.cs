// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Specs;
using G1 = Nethermind.Crypto.Bls.P1;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.Evm.Precompiles;

public partial class Bls12381G1AddPrecompile
{
    public static Address Address { get; } = Address.FromNumber(0x0b);

    [SkipLocalsInit]
    public partial Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec _)
    {
        if (!ValidateInputLength(inputData))
            return Errors.InvalidInputLength;

        // Affine inputs take the cheaper curve check and the mixed addition; the sum is the first point, made Jacobian in place
        Span<long> sum = stackalloc long[G1.Sz];
        G1Affine x = new(sum[..G1Affine.Sz]);
        G1Affine y = new(stackalloc long[G1Affine.Sz]);
        Result result =
            x.TryDecodeRaw(inputData[..Eip2537.LenG1].Span) &&
            y.TryDecodeRaw(inputData[Eip2537.LenG1..].Span);

        if (result)
        {
            // adding to infinity point has no effect
            if (x.IsInf())
                return inputData[Eip2537.LenG1..].ToArray();

            if (y.IsInf())
                return inputData[..Eip2537.LenG1].ToArray();

            Bls12381Affine.MontgomeryOne.CopyTo(sum[G1Affine.Sz..]);
            G1 res = new G1(sum).Add(y);
            return res.EncodeRaw();
        }

        return result.Error!;
    }
}
