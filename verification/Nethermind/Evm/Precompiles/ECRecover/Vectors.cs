// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the compiled ECRECOVER precompile on the vectors in Vectors.txt and exits with 1 on any
// difference from EELS. Each input runs twice, so the second run of a 128-byte or longer input
// takes the cached result, then once more as its result-cache key, NormalizeInput.
// Run from this directory: dotnet run Vectors.cs
#:project ../../../../../src/Nethermind/Nethermind.Evm.Precompiles/Nethermind.Evm.Precompiles.csproj
#:project ../../../../../src/Nethermind/Nethermind.Specs/Nethermind.Specs.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs.Forks;

IReleaseSpec spec = Osaka.Instance;
ECRecoverPrecompile precompile = ECRecoverPrecompile.Instance;
int checkedCount = 0;
int mismatches = 0;
if (precompile.BaseGasCost(spec) != 3000 || precompile.DataGasCost(new byte[200], spec) != 0)
{
    mismatches++;
    Console.Error.WriteLine("Nethermind's ECRECOVER gas is not 3000");
}

foreach (string line in File.ReadLines("Vectors.txt"))
{
    string[] fields = line.Split(' ');
    byte[] input = Bytes(fields[1]);
    string expected = fields[2] == "-" ? "" : fields[2];
    for (int run = 0; run < 3; run++)
    {
        ReadOnlyMemory<byte> data = run < 2 ? input : precompile.NormalizeInput(input);
        Result<byte[]> result = precompile.Run(data, spec);
        string actual = result.IsSuccess ? Convert.ToHexStringLower(result.Data!) : $"error {result.Error}";
        checkedCount++;
        if (actual != expected)
        {
            mismatches++;
            Console.Error.WriteLine($"Nethermind disagrees on {fields[0]} (run {run}): {actual}");
        }
    }
}

Console.Error.WriteLine($"{checkedCount - mismatches} of {checkedCount} runs agree");
return mismatches == 0 && checkedCount > 0 ? 0 : 1;

static byte[] Bytes(string hex) => hex == "-" ? [] : Convert.FromHexString(hex);
