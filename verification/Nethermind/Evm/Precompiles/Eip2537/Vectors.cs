// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the C# EIP-2537 precompiles on the vectors in Vectors.txt and exits with 1 on any difference
// from EELS. Run from this directory: dotnet run Vectors.cs
#:project ../../../../../src/Nethermind/Nethermind.Specs/Nethermind.Specs.csproj
#:project ../../../../../src/Nethermind/Nethermind.Evm.Precompiles/Nethermind.Evm.Precompiles.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using Nethermind.Core;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs.Forks;

int checkedCount = 0;
int mismatches = 0;
foreach (string line in File.ReadLines("Vectors.txt"))
{
    string[] fields = line.Split(' ');
    byte[] input = fields[1] == "-" ? [] : Convert.FromHexString(fields[1]);
    IPrecompile precompile = fields[0] switch
    {
        "g1add" => Bls12381G1AddPrecompile.Instance,
        "g1msm" => Bls12381G1MsmPrecompile.Instance,
        "g2add" => Bls12381G2AddPrecompile.Instance,
        "g2msm" => Bls12381G2MsmPrecompile.Instance,
        "pairing" => Bls12381PairingCheckPrecompile.Instance,
        "mapg1" => Bls12381FpToG1Precompile.Instance,
        "mapg2" => Bls12381Fp2ToG2Precompile.Instance,
        _ => throw new FormatException(line)
    };
    ulong gas = precompile.BaseGasCost(Osaka.Instance) + precompile.DataGasCost(input, Osaka.Instance);
    Result<byte[]> result = precompile.Run(input, Osaka.Instance);
    string outcome = result.Error is null && result.Data is { } data ? Convert.ToHexStringLower(data) : "fail";
    checkedCount++;
    // A failure consumes all the gas, so the price is compared on success only.
    if (outcome != fields[3] || (outcome != "fail" && gas.ToString() != fields[2]))
    {
        mismatches++;
        Console.Error.WriteLine($"Nethermind disagrees on `{line}`: {gas} {outcome}");
    }
}

Console.Error.WriteLine($"{checkedCount - mismatches} of {checkedCount} vectors agree");
return mismatches == 0 && checkedCount > 0 ? 0 : 1;
