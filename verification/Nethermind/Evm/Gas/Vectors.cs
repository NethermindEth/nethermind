// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the C# memory, call and create gas code on the vectors in Vectors.txt and exits with 1 on any
// difference from EELS. Run from this directory: dotnet run Vectors.cs
#:project ../../../../src/Nethermind/Nethermind.Specs/Nethermind.Specs.csproj
#:project ../../../../src/Nethermind/Nethermind.Evm/Nethermind.Evm.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.Specs;

ReleaseSpec frontier = new() { IsEip150Enabled = false };
ReleaseSpec tangerineWhistle = new() { IsEip150Enabled = true };
int checkedCount = 0;
int mismatches = 0;
foreach (string line in File.ReadLines("Vectors.txt"))
{
    string[] input = line.Split(' ');
    ReleaseSpec spec = input[1] == "1" ? tangerineWhistle : frontier;
    string actual = input[0] switch
    {
        "memory" => Memory(ulong.Parse(input[1]), UInt256.Parse(input[2]), UInt256.Parse(input[3])),
        "call" => Call(spec, ulong.Parse(input[2]), UInt256.Parse(input[3])),
        "create" => Create(spec, ulong.Parse(input[2])),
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

// Both overloads of CalculateMemoryCost, on a memory grown to `size` bytes; they must agree.
static string Memory(ulong size, UInt256 start, UInt256 length)
{
    EvmPooledMemory wide = Grown(size);
    ulong cost = wide.CalculateMemoryCost(in start, in length, out bool outOfGas);
    string result = outOfGas ? "1" : $"0:{cost}:{wide.Size}";
    if (length.IsUint64)
    {
        EvmPooledMemory narrow = Grown(size);
        ulong narrowCost = narrow.CalculateMemoryCost(in start, length.u0, out bool narrowOutOfGas);
        string narrowResult = narrowOutOfGas ? "1" : $"0:{narrowCost}:{narrow.Size}";
        if (narrowResult != result) return $"overloads differ: {narrowResult} and {result}";
    }

    return result;
}

static EvmPooledMemory Grown(ulong size)
{
    EvmPooledMemory memory = default;
    memory.CalculateMemoryCost(UInt256.Zero, size, out bool outOfGas);
    if (outOfGas || memory.Size != size) throw new InvalidOperationException($"cannot grow memory to {size}");
    return memory;
}

static string Call(ReleaseSpec spec, ulong value, UInt256 requested)
{
    EthereumGasPolicy gas = EthereumGasPolicy.FromULong(value);
    bool reserved = EthereumGasPolicy.TryReserveChildGas(ref gas, in requested, spec, out ulong childGas);
    return reserved ? $"1:{childGas}:{gas.Value}" : "0";
}

static string Create(ReleaseSpec spec, ulong value)
{
    EthereumGasPolicy gas = EthereumGasPolicy.FromULong(value);
    bool reserved = EthereumGasPolicy.TryReserveChildGas(ref gas, spec, out ulong childGas);
    return reserved ? $"{childGas}:{gas.Value}" : "failed";
}
