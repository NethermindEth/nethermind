// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Int256;

namespace Nethermind.Evm;

internal sealed class MulModProfile
{
    private static readonly UInt256[] KnownModuli =
    [
        UInt256.Parse("0x30644e72e131a029b85045b68181585d2833e84879b9709143e1f593f0000001"),
        UInt256.Parse("0x30644e72e131a029b85045b68181585d97816a916871ca8d3c208c16d87cfd47"),
        UInt256.Parse("0xfffffffffffffffffffffffffffffffebaaedce6af48a03bbfd25e8cd0364141"),
        UInt256.Parse("0xffffffff00000001000000000000000000000000ffffffffffffffffffffffff"),
        UInt256.Parse("0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551"),
        UInt256.Parse("0x0800000000000011000000000000000000000000000000000000000000000001"),
    ];

    [ThreadStatic] private static MulModProfile? _local;
    private readonly UInt256[] _cache = new UInt256[4];
    private int _next;
    private UInt256 _lastMiss;
    private static long _total;
    private static long _wide;
    private static long _residual;
    private static long _hits;
    private static long _admissions;

    static MulModProfile() => AppDomain.CurrentDomain.ProcessExit += static (_, _) => Report();

    internal static void Record(in UInt256 a, in UInt256 b, in UInt256 m)
    {
        if (m.u3 != 0 && UInt256.MultiplyOverflow(a, b, out _))
        {
            Interlocked.Increment(ref _wide);
            if (a < m && b < m && !(m.u3 == ulong.MaxValue && m.u2 == ulong.MaxValue && m.u1 == ulong.MaxValue && m.u0 > 1)
                && !KnownModuli.AsSpan().Contains(m))
            {
                Interlocked.Increment(ref _residual);
                (_local ??= new()).Observe(in m);
            }
        }

        long count = Interlocked.Increment(ref _total);
        if (count < 16 || (count & 4095) == 0) Report();
    }

    private void Observe(in UInt256 modulus)
    {
        if (_cache.AsSpan().Contains(modulus))
        {
            Interlocked.Increment(ref _hits);
            return;
        }
        if (_lastMiss == modulus)
        {
            _cache[_next] = modulus;
            _next = (_next + 1) & 3;
            Interlocked.Increment(ref _admissions);
        }
        _lastMiss = modulus;
    }

    private static void Report() =>
        Console.WriteLine($"MULMOD_PROFILE nonzero={Interlocked.Read(ref _total)} overflowFullModulus={Interlocked.Read(ref _wide)} reducedResidual={Interlocked.Read(ref _residual)} fourSlotHits={Interlocked.Read(ref _hits)} admitted={Interlocked.Read(ref _admissions)}");
}
