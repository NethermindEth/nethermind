// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the C# BN254, point evaluation and P256VERIFY precompiles on the vectors in Vectors.txt and
// exits with 1 on any difference from EELS. Run from this directory: dotnet run Vectors.cs
#:project ../../../../../src/Nethermind/Nethermind.Specs/Nethermind.Specs.csproj
#:project ../../../../../src/Nethermind/Nethermind.Evm.Precompiles/Nethermind.Evm.Precompiles.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs;

await KzgPolynomialCommitments.InitializeAsync();
ReleaseSpec byzantium = new() { IsEip1108Enabled = false };
ReleaseSpec osaka = new() { IsEip1108Enabled = true, IsEip7951Enabled = true };
int checkedCount = 0;
int mismatches = 0;
foreach (string line in File.ReadLines("Vectors.txt"))
{
    string[] fields = line.Split(' ');
    ReleaseSpec spec = fields[1] == "osaka" ? osaka : byzantium;
    byte[] input = fields[2] == "-" ? [] : Convert.FromHexString(fields[2]);
    IPrecompile precompile = fields[0] switch
    {
        "add" => BN254AddPrecompile.Instance,
        "mul" => BN254MulPrecompile.Instance,
        "pairing" => BN254PairingCheckPrecompile.Instance,
        "kzg" => KzgPointEvaluationPrecompile.Instance,
        "p256" => SecP256r1Precompile.Instance,
        _ => throw new FormatException(line)
    };
    ulong gas = precompile.BaseGasCost(spec) + precompile.DataGasCost(input, spec);
    Result<byte[]> result = precompile.Run(input, spec);
    string outcome = result.Error is not null ? "fail" : result.Data!.Length == 0 ? "-" : Convert.ToHexStringLower(result.Data);
    checkedCount++;
    // A failure consumes all the gas, so the price is compared on success only.
    if (outcome != fields[4] || (outcome != "fail" && gas.ToString() != fields[3]))
    {
        mismatches++;
        Console.Error.WriteLine($"Nethermind disagrees on `{line}`: {gas} {outcome}");
    }
}

Console.Error.WriteLine($"{checkedCount - mismatches} of {checkedCount} vectors agree");
return mismatches == 0 && checkedCount > 0 ? 0 : 1;
