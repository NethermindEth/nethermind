// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.Precompiles;

namespace Nethermind.Evm.ZkEvm.Test;

/// <summary>A precompile with the gas schedule of RIPEMD-160 and a fixed 32-byte output, to put at its address.</summary>
/// <remarks>
/// The guest build of <see cref="Ripemd160Precompile"/> runs RIPEMD-160 as a zkVM call, which the test host cannot bind.
/// The guest routes a call to RIPEMD-160 by its address, so a stand-in there takes the same path.
/// </remarks>
internal sealed class Ripemd160StandIn : IPrecompile
{
    public static Ripemd160StandIn Instance { get; } = new();

    public static byte[] Output { get; } = [.. Enumerable.Range(1, 32).Select(static b => (byte)b)];

    private Ripemd160StandIn() { }

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => Ripemd160Precompile.Instance.BaseGasCost(releaseSpec);

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) =>
        Ripemd160Precompile.Instance.DataGasCost(inputData, releaseSpec);

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => Output.ToArray();
}
