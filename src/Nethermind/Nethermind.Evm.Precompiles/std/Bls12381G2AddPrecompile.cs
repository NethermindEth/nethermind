// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Specs;

namespace Nethermind.Evm.Precompiles;

public partial class Bls12381G2AddPrecompile
{
    public static Address Address { get; } = Address.FromNumber(0x0d);

    public partial Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec _) =>
        ValidateInputLength(inputData)
            ? Eip2537.AddAffine<Bls12381Fp2>(inputData.Span)
            : Errors.InvalidInputLength;
}
