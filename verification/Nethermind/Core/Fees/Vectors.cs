// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the C# fee code on the inputs of Vectors.py, one per line; see Vectors.py --nethermind.
#:project ../../../../src/Nethermind/Nethermind.Specs/Nethermind.Specs.csproj
#:project ../../../../src/Nethermind/Nethermind.Evm/Nethermind.Evm.csproj
#:property NuGetAudit=false

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Specs;

ReleaseSpec spec = new() { IsEip1559Enabled = true, Eip1559TransitionBlock = 0 };
string? line;
while ((line = Console.ReadLine()) is not null)
{
    string[] input = line.Split(' ');
    switch (input[0])
    {
        case "base":
        {
            BlockHeader parent = new(Keccak.Zero, Keccak.Zero, Address.Zero, UInt256.Zero, 100, ulong.Parse(input[1]), 0, [])
            {
                GasUsed = ulong.Parse(input[2]),
                BaseFeePerGas = UInt256.Parse(input[3])
            };
            bool fits = BaseFeeCalculator.TryCalculate(parent, spec, out UInt256 fee);
            Console.WriteLine($"{(fits ? 1 : 0)}:{fee}");
            break;
        }
        case "blob":
        {
            bool fits = BlobGasCalculator.TryCalculateFeePerBlobGas(ulong.Parse(input[1]), ulong.Parse(input[2]), out UInt256 fee);
            Console.WriteLine($"{(fits ? 1 : 0)}:{fee}");
            break;
        }
        case "limit":
            Console.WriteLine(GasLimitRange.Accepts(ulong.Parse(input[1]), ulong.Parse(input[2])) ? 1 : 0);
            break;
    }
}

// HeaderValidator.ValidateGasLimitRange is protected and needs a validator, so its checks are
// repeated here verbatim, away from the transition block.
static class GasLimitRange
{
    public static bool Accepts(ulong gasLimit, ulong parentGasLimit)
    {
        ulong maxGasLimitDifference = parentGasLimit / 1024;
        ulong maxNextGasLimit = parentGasLimit + maxGasLimitDifference;
        bool maxNextGasLimitOverflowed = ulong.MaxValue - maxGasLimitDifference < parentGasLimit;
        bool gasLimitNotTooHigh = maxNextGasLimitOverflowed || gasLimit < maxNextGasLimit;
        bool gasLimitNotTooLow = gasLimit > parentGasLimit - maxGasLimitDifference && gasLimit >= 5000;
        return gasLimitNotTooHigh && gasLimitNotTooLow;
    }
}
