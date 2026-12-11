// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the C# fee code on the vectors in Vectors.txt and exits with 1 on any difference from EELS.
// Run from this directory: dotnet run Vectors.cs
#:project ../../../../src/Nethermind/Nethermind.Specs/Nethermind.Specs.csproj
#:project ../../../../src/Nethermind/Nethermind.Evm/Nethermind.Evm.csproj
#:project ../../../../src/Nethermind/Nethermind.Consensus/Nethermind.Consensus.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using System.Reflection;
using Nethermind.Blockchain;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;

ReleaseSpec spec = new()
{
    IsEip1559Enabled = true,
    Eip1559TransitionBlock = 0,
    GasLimitBoundDivisor = 1024,
    MinGasLimit = 5000
};
GasLimitRange range = new(spec);
int checkedCount = 0;
int mismatches = 0;
foreach (string line in File.ReadLines("Vectors.txt"))
{
    string[] input = line.Split(' ');
    string actual = input[0] switch
    {
        "base" => BaseFee(ulong.Parse(input[1]), ulong.Parse(input[2]), UInt256.Parse(input[3])),
        "blob" => BlobFee(ulong.Parse(input[1]), ulong.Parse(input[2])),
        "limit" => range.Accepts(ulong.Parse(input[1]), ulong.Parse(input[2])) ? "1" : "0",
        _ => throw new FormatException(line)
    };
    checkedCount++;
    if (actual != input[^1])
    {
        mismatches++;
        Console.Error.WriteLine($"Nethermind disagrees on `{line}`: {actual}");
    }
}

Console.Error.WriteLine($"{checkedCount - mismatches} of {checkedCount} vectors agree");
return mismatches == 0 && checkedCount > 0 ? 0 : 1;

string BaseFee(ulong gasLimit, ulong gasUsed, UInt256 baseFee)
{
    BlockHeader parent = new(Keccak.Zero, Keccak.Zero, Address.Zero, UInt256.Zero, 100, gasLimit, 0, [])
    {
        GasUsed = gasUsed,
        BaseFeePerGas = baseFee
    };
    bool fits = BaseFeeCalculator.TryCalculate(parent, spec, out UInt256 fee);
    return $"{(fits ? 1 : 0)}:{fee}";
}

static string BlobFee(ulong excess, ulong fraction)
{
    bool fits = BlobGasCalculator.TryCalculateFeePerBlobGas(excess, fraction, out UInt256 fee);
    return $"{(fits ? 1 : 0)}:{fee}";
}

/// <summary>Calls <c>HeaderValidator.ValidateGasLimitRange</c> away from the EIP-1559 transition block.</summary>
sealed class GasLimitRange(ReleaseSpec spec) : HeaderValidator(
    DispatchProxy.Create<IBlockTree, Unused>(), Always.Valid, new SingleReleaseSpecProvider(spec, 1, 1), LimboLogs.Instance)
{
    public bool Accepts(ulong gasLimit, ulong parentGasLimit)
    {
        BlockHeader parent = new(Keccak.Zero, Keccak.Zero, Address.Zero, UInt256.Zero, 99, parentGasLimit, 0, []);
        BlockHeader header = new(Keccak.Zero, Keccak.Zero, Address.Zero, UInt256.Zero, 100, gasLimit, 0, []);
        string? error = null;
        return ValidateGasLimitRange(header, parent, spec, ref error);
    }
}

/// <summary>A block tree that the gas limit check never reads.</summary>
class Unused : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        throw new NotSupportedException(targetMethod?.Name);
}
