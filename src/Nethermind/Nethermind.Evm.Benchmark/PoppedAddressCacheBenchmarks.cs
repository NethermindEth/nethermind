// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using BenchmarkDotNet.Attributes;
using Nethermind.Core;

namespace Nethermind.Evm.Benchmark;

/// <summary>
/// Measures <see cref="PoppedAddressCache"/> over cyclic address working sets: 1 = hit path,
/// larger sets miss the front entry on every pop and exercise collisions in the table.
/// </summary>
[MemoryDiagnoser]
public class PoppedAddressCacheBenchmarks
{
    private const int OpsPerInvoke = 8192;

    [Params(1, 2, 4, 8, 16, 32, 64, 256)]
    public int WorkingSet { get; set; }

    private byte[][] _addresses = null!;
    private PoppedAddressCache _cache = null!;

    [GlobalSetup]
    public void Setup()
    {
        Random random = new(42);
        _addresses = new byte[WorkingSet][];
        for (int i = 0; i < WorkingSet; i++)
        {
            _addresses[i] = new byte[Address.Size];
            random.NextBytes(_addresses[i]);
        }

        _cache = new PoppedAddressCache();
    }

    [Benchmark(OperationsPerInvoke = OpsPerInvoke)]
    public Address CyclicPops()
    {
        Address last = null!;
        byte[][] addresses = _addresses;
        int mask = WorkingSet - 1;
        PoppedAddressCache cache = _cache;
        for (int i = 0; i < OpsPerInvoke; i++)
        {
            last = cache.GetOrCreate(addresses[i & mask]);
        }

        return last;
    }
}
