// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:project ../src/Nethermind/Nethermind.Evm.Precompiles/Nethermind.Evm.Precompiles.csproj

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs.Forks;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var kernel = Environment.GetEnvironmentVariable("NETHERMIND_GMP_VARIANT")!;
var limbs = Environment.GetEnvironmentVariable("NETHERMIND_GMP_LIMB_IO")!;
if (args.Length == 2)
{
    var inputs = File.ReadLines(args[1]).Select(Convert.FromHexString).ToArray();
    if (inputs.Length != 274) throw new InvalidOperationException("Incomplete replay corpus.");
    foreach (var input in inputs)
    {
        var header = input.AsSpan(0, 96);
        foreach (var offset in new[] { 0, 32, 64 })
            if (new BigInteger(header.Slice(offset, 32), true, true) != 32) throw new InvalidOperationException("Unexpected MODEXP shape.");
        var data = new byte[96];
        input.AsSpan(96, Math.Min(input.Length - 96, data.Length)).CopyTo(data);
        var modulus = new BigInteger(data.AsSpan(64), true, true);
        var expected = modulus.IsZero ? BigInteger.Zero : BigInteger.ModPow(
            new BigInteger(data.AsSpan(0, 32), true, true), new BigInteger(data.AsSpan(32, 32), true, true), modulus);
        var actual = ModExpPrecompile.Instance.Run(input, Osaka.Instance).Data!;
        if (actual.Length != 32 || new BigInteger(actual, true, true) != expected) throw new InvalidOperationException("Replay MODEXP mismatch.");
    }
    VerifyKernel();
    const int passes = 60;
    var start = Stopwatch.GetTimestamp();
    for (var pass = 0; pass < passes; pass++)
        foreach (var input in inputs) ModExpPrecompile.Instance.Run(input, Osaka.Instance);
    var ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / (passes * inputs.Length);
    Console.WriteLine($"{args[0]},{kernel},{limbs},32,32,{ns:F1}");
    return;
}
var random = new Random(198);
foreach (var (width, exponentBytes, iterations) in new[] { (32, 3, 12000), (65, 3, 6000), (256, 3, 1200), (1024, 1, 500), (128, 128, 100), (257, 32, 200) })
{
    var input = new byte[96 + 2 * width + exponentBytes];
    BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(28), width);
    BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(60), exponentBytes);
    BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(92), width);
    random.NextBytes(input.AsSpan(96));
    var a = input.AsSpan(96, width);
    var e = input.AsSpan(96 + width, exponentBytes);
    var n = input.AsSpan(96 + width + exponentBytes);
    if (exponentBytes == 1) e[0] = 2;
    if (exponentBytes == 3) new byte[] { 1, 0, 1 }.CopyTo(e);
    n[0] |= 0x80;
    n[^1] |= 1;
    var expected = BigInteger.ModPow(new BigInteger(a, true, true), new BigInteger(e, true, true), new BigInteger(n, true, true));
    var output = ModExpPrecompile.Instance.Run(input, Osaka.Instance).Data!;
    if (output.Length != width || new BigInteger(output, true, true) != expected)
        throw new InvalidOperationException($"MODEXP mismatch at {width}/{exponentBytes}.");
    VerifyKernel();
    for (var i = 0; i < Math.Max(30, iterations / 10); i++)
        ModExpPrecompile.Instance.Run(input, Osaka.Instance);
    var start = Stopwatch.GetTimestamp();
    for (var i = 0; i < iterations; i++)
        ModExpPrecompile.Instance.Run(input, Osaka.Instance);
    var ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / iterations;
    Console.WriteLine($"{args[0]},{kernel},{limbs},{width},{exponentBytes},{ns:F1}");
}

void VerifyKernel()
{
    if (File.ReadLines("/proc/self/maps").Any(line => line.EndsWith("/libgmp-adx.so", StringComparison.Ordinal)) != (kernel == "adx"))
        throw new InvalidOperationException($"Requested GMP {kernel} differs from the mapped kernel.");
}
