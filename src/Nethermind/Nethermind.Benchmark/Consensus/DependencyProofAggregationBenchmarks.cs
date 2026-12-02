// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Ethereum.PostQuantum;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;

namespace Nethermind.Benchmarks.Consensus;

/// <summary>EIP-8288 builder aggregation: folds the leanSPHINCS signatures of <see cref="Claims"/> claims into one leanVM
/// aggregate, the dependency proof, as <see cref="AggregatingBlockProcessor"/> does for a block it builds.</summary>
/// <remarks>
/// <para><see cref="Prove"/> is the production schedule: the fewest equal leaves of up to 256 signatures, merged sixteen to
/// a step. <see cref="ProveNarrow"/> folds leaves of sixteen merged pairwise, the baseline the wide schedule has to beat.</para>
/// <para>Each case
/// appends a JSON line of what BenchmarkDotNet does not measure (CPU cores used, peak RSS, native calls, proof sizes, the
/// broadcast time of each proof form and the final proof's verify time) to <c>$EIP8288_BENCH_RESULTS/builder.jsonl</c>. Run
/// under <c>--quick</c>, as <c>tools/eip8288-bench/builder.sh</c> does: each case runs in a process of its own, so its peak
/// RSS is its own.</para>
/// </remarks>
public class DependencyProofAggregationBenchmarks
{
    /// <summary>EIP-7870's upload bandwidth for a local block builder, in bits per second.</summary>
    private const double BuilderUploadBitsPerSecond = 50_000_000;

    private const int NarrowLeafSignatures = 16;
    private const int MeasuredIterations = 3;

    [ParamsSource(nameof(ClaimCounts))]
    public int Claims { get; set; }

    /// <summary>The claim counts to run: <c>$EIP8288_BENCH_CLAIMS</c> (comma-separated), or 16, 64, 256 and 500.</summary>
    public static IEnumerable<int> ClaimCounts() =>
        Environment.GetEnvironmentVariable("EIP8288_BENCH_CLAIMS") is { Length: > 0 } counts
            ? counts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse)
            : [16, 64, 256, 500];

    private AggregationInput _input = null!;
    private List<AggregatedDependency> _claims = null!;
    private int _strippedProofBytes;
    private CountingVerifier _verifier = null!;
    private byte[] _lastProof = [];
    private readonly Stopwatch _wall = new();
    private readonly List<double> _iterationMs = [];
    private readonly List<double> _iterationCpuMs = [];
    private TimeSpan _cpuAtStart;
    private bool _narrow;

    [GlobalSetup]
    public void GlobalSetup()
    {
        NativeLeanProofVerifier.Instance.EnsureAvailable();
        (ValueHash256 key, List<(ValueHash256 Message, byte[] Signature)> claims) = SignaturePool.Load(Claims);

        List<AggregatedDependency> deps = [];
        Dictionary<AggregatedDependency, ReadOnlyMemory<byte>> witnessOf = [];
        foreach ((ValueHash256 message, byte[] signature) in claims)
        {
            AggregatedDependency dependency = Eip8288Dependencies.Map(key, message);
            deps.Add(dependency);
            witnessOf[dependency] = signature;
            _strippedProofBytes += signature.Length;
        }

        _claims = Eip8288Dependencies.Canonicalize(deps);
        _input = new AggregationInput { Deps = _claims, Witnesses = [.. _claims.Select(d => witnessOf[d])], Claims = _claims };
        _verifier = new CountingVerifier(NativeLeanProofVerifier.Instance);
    }

    [IterationSetup]
    public void IterationSetup()
    {
        _cpuAtStart = Process.GetCurrentProcess().TotalProcessorTime;
        _wall.Restart();
    }

    [IterationCleanup]
    public void IterationCleanup()
    {
        _wall.Stop();
        _iterationMs.Add(_wall.Elapsed.TotalMilliseconds);
        _iterationCpuMs.Add((Process.GetCurrentProcess().TotalProcessorTime - _cpuAtStart).TotalMilliseconds);
    }

    [Benchmark]
    public byte[] Prove()
    {
        _verifier.Proofs++;
        return _lastProof = DependencyProofAggregator.Prove(_input, _verifier);
    }

    [Benchmark(Baseline = true)]
    public byte[] ProveNarrow() => _lastProof = ProveInLeavesOf(NarrowLeafSignatures);

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (_lastProof.Length == 0) return;

        double[] verifyMs = new double[5];
        for (int i = 0; i < verifyMs.Length; i++)
        {
            long started = Stopwatch.GetTimestamp();
            if (!NativeLeanProofVerifier.Instance.VerifyAggregate(_lastProof, _claims))
                throw new InvalidOperationException($"the {Claims}-claim proof does not verify");
            verifyMs[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        string? directory = Environment.GetEnvironmentVariable("EIP8288_BENCH_RESULTS");
        if (string.IsNullOrEmpty(directory)) return;

        Directory.CreateDirectory(directory);
        string line = JsonSerializer.Serialize(new
        {
            schedule = _narrow ? "narrow" : "wide",
            claims = Claims,
            profile = Environment.GetEnvironmentVariable("EIP8288_BENCH_PROFILE") ?? "unspecified",
            processors = Environment.ProcessorCount,
            physicalCores = PhysicalCores(),
            cpuModel = CpuModel(),
            leanVmTier = LeanVmTier(),
            leanVmProtocolVersion = LeanPq.ProtocolVersion,
            // IterationSetup also runs around warmups; the --quick job's three measured iterations come last.
            proveMs = Median([.. _iterationMs.TakeLast(MeasuredIterations)]),
            slotMs = 12_000,
            cpuCores = _iterationCpuMs.TakeLast(MeasuredIterations).Sum() / Math.Max(1, _iterationMs.TakeLast(MeasuredIterations).Sum()),
            peakRssMiB = Process.GetCurrentProcess().PeakWorkingSet64 / (1024.0 * 1024.0),
            nativeCallsPerProof = _verifier.Calls / (double)Math.Max(1, _verifier.Proofs),
            aggregatedProofBytes = _lastProof.Length,
            strippedProofBytes = _strippedProofBytes,
            aggregatedBroadcastMs = BroadcastMs(_lastProof.Length),
            strippedBroadcastMs = BroadcastMs(_strippedProofBytes),
            verifyMs = Median(verifyMs),
        });
        File.AppendAllLines(Path.Combine(directory, "builder.jsonl"), [line]);
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return double.NaN;
        Array.Sort(values);
        return values[values.Length / 2];
    }

    private static double BroadcastMs(int bytes) => bytes * 8 / BuilderUploadBitsPerSecond * 1000;

    private static string? CpuModel() =>
        File.Exists("/proc/cpuinfo")
            ? File.ReadLines("/proc/cpuinfo").FirstOrDefault(static l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim()
            : null;

    /// <summary>Distinct (package, core) pairs in <c>/proc/cpuinfo</c>; null off Linux.</summary>
    private static int? PhysicalCores()
    {
        if (!File.Exists("/proc/cpuinfo")) return null;
        HashSet<string> cores = [];
        string package = "";
        foreach (string line in File.ReadLines("/proc/cpuinfo"))
        {
            if (line.StartsWith("physical id", StringComparison.Ordinal)) package = line.Split(':', 2)[1].Trim();
            else if (line.StartsWith("core id", StringComparison.Ordinal)) cores.Add(package + "/" + line.Split(':', 2)[1].Trim());
        }

        return cores.Count == 0 ? null : cores.Count;
    }

    /// <summary><c>LEANVM_TIER</c> when set; otherwise the tier leanVM's native library would pick, inferred from the CPU's features.</summary>
    private static string LeanVmTier() =>
        Environment.GetEnvironmentVariable("LEANVM_TIER") is { Length: > 0 } tier ? tier
        : RuntimeInformation.ProcessArchitecture != Architecture.X64 ? RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        : Avx512BW.IsSupported && Avx512Vbmi.IsSupported && Gfni.IsSupported ? "x86v4gfni"
        : Avx512BW.IsSupported ? "x86v4"
        : Avx2.IsSupported && Gfni.IsSupported ? "x86v3gfni"
        : Avx2.IsSupported && Pclmulqdq.IsSupported ? "x86v3clmul"
        : "x86avx2";

    /// <summary>The former schedule: leaves of <paramref name="leaf"/> signatures in order, merged pairwise.</summary>
    private byte[] ProveInLeavesOf(int leaf)
    {
        _narrow = true;
        _verifier.Proofs++;
        List<RecursiveProofInput> level = [];
        for (int offset = 0; offset < _input.Deps.Count; offset += leaf)
        {
            int take = Math.Min(leaf, _input.Deps.Count - offset);
            List<AggregatedDependency> deps = [.. _input.Deps.Skip(offset).Take(take)];
            level.Add(Step(new AggregationInput { Deps = deps, Witnesses = [.. _input.Witnesses.Skip(offset).Take(take)], Claims = Eip8288Dependencies.Canonicalize(deps) }));
        }

        while (level.Count > 1)
        {
            List<RecursiveProofInput> next = [];
            for (int i = 0; i < level.Count; i += 2)
            {
                if (i + 1 == level.Count)
                {
                    next.Add(level[i]);
                    continue;
                }

                List<AggregatedDependency> deps = Eip8288Dependencies.Canonicalize([.. level[i].InnerDeps, .. level[i + 1].InnerDeps]);
                next.Add(Step(new AggregationInput { RecursiveProofs = [level[i], level[i + 1]], Claims = deps }));
            }

            level = next;
        }

        return level[0].Proof.ToArray();
    }

    private RecursiveProofInput Step(AggregationInput input) => new(input.Claims, _verifier.ProveAggregate(input));

    /// <summary>Counts the native proving calls a schedule makes.</summary>
    private sealed class CountingVerifier(ILeanProofVerifier inner) : ILeanProofVerifier
    {
        public int Calls;
        public int Proofs;

        public void EnsureAvailable() => inner.EnsureAvailable();

        public bool VerifyAggregate(ReadOnlySpan<byte> proof, IReadOnlyList<AggregatedDependency> claims) => inner.VerifyAggregate(proof, claims);

        public byte[] ProveAggregate(AggregationInput input)
        {
            Calls++;
            return inner.ProveAggregate(input);
        }
    }

    /// <summary>Distinct claims signed by one leanSPHINCS key from a fixed seed.</summary>
    private static class SignaturePool
    {
        public static (ValueHash256 Key, List<(ValueHash256, byte[])> Claims) Load(int count)
        {
            using SphincsSecretKey secretKey = SphincsSecretKey.FromSeed(ValueKeccak.Compute("eip8288-bench-v2"u8).Bytes);
            ValueHash256 key = new(secretKey.GetPublicKey());
            (ValueHash256, byte[])[] claims = new (ValueHash256, byte[])[count];
            for (int i = 0; i < count; i++)
            {
                ValueHash256 message = Message(i);
                claims[i] = (message, secretKey.Sign(message.Bytes));
            }

            return (key, [.. claims]);
        }

        private static ValueHash256 Message(int index)
        {
            Span<byte> seed = stackalloc byte[20];
            "eip8288-bench-v1"u8.CopyTo(seed);
            BinaryPrimitives.WriteInt32BigEndian(seed[16..], index);
            return ValueKeccak.Compute(seed);
        }
    }
}
