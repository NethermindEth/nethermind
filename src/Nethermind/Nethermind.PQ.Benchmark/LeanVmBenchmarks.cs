// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using BenchmarkDotNet.Attributes;
using Nethermind.PQ.Ethereum.LeanVm;

namespace Nethermind.PQ.Benchmark;

/// <summary>Verification of the aggregate proofs that the tests use: three leanSPHINCS claims, and a node over two proofs.</summary>
public class LeanVmBenchmarks
{
    private byte[] _proof = [], _leanXmssClaims = [], _leanSphincsClaims = [];

    [Params("LeanVmLeaf", "LeanVmRoot")]
    public string Proof { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Data", Proof);
        _proof = File.ReadAllBytes(path + ".proof");
        byte[] claims = File.ReadAllBytes(path + ".claims");
        int leanXmssLength = (int)BinaryPrimitives.ReadUInt64LittleEndian(claims) * LeanVmAggregate.ClaimSize;
        ReadOnlySpan<byte> rest = claims.AsSpan(sizeof(ulong) + leanXmssLength);
        int leanSphincsLength = (int)BinaryPrimitives.ReadUInt64LittleEndian(rest) * LeanVmAggregate.ClaimSize;
        _leanXmssClaims = claims.AsSpan(sizeof(ulong), leanXmssLength).ToArray();
        _leanSphincsClaims = rest.Slice(sizeof(ulong), leanSphincsLength).ToArray();
        LeanVmAggregate.Prepare();
        if (!Verify()) throw new InvalidOperationException("The proof does not verify.");
    }

    [Benchmark]
    public bool Verify() => LeanVmAggregate.Verify(_proof, _leanXmssClaims, _leanSphincsClaims);
}
