// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using BenchmarkDotNet.Attributes;
using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm.Benchmark;

[MemoryDiagnoser]
public class OverrideCodeCacheBenchmarks
{
    private const int Operations = 2048;
    private byte[][] _codes = null!;

    [Params(1, 64, 128, 256, 1024)]
    public int WorkingSet { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        Random random = new(42);
        _codes = new byte[WorkingSet * 2][];
        for (int i = 0; i < WorkingSet; i++)
        {
            byte[] code = new byte[12 * 1024];
            random.NextBytes(code);
            _codes[i] = code;
            // Each request deserializes a separate copy of the same override.
            _codes[i + WorkingSet] = (byte[])code.Clone();
        }
    }

    [Benchmark(OperationsPerInvoke = Operations)]
    public CodeInfo Resolve()
    {
        CodeInfo info = CodeInfo.Empty;
        int mask = _codes.Length - 1;
        for (int i = 0; i < Operations; i++)
            OverrideCodeCache.Resolve(_codes[i & mask], out _, out info);
        return info;
    }
}
