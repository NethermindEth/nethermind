// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.PQ.SlhDsa;
using Slh = Nethermind.PQ.SlhDsa.SlhDsa;

namespace Nethermind.PQ.Benchmark;

public class SlhDsaBenchmarks
{
    private const int BatchSize = 64;

    private readonly byte[] _message = new byte[64];
    private readonly bool[] _results = new bool[BatchSize];
    private byte[] _seeds = [];
    private byte[] _publicKey = [];
    private byte[] _signature = [];
    private byte[] _batchPublicKeys = [];
    private byte[] _batchMessages = [];
    private byte[] _batchSignatures = [];
    private SlhDsaPrivateKey? _key;

    [Params("SLH-DSA-SHA2-128s", "SLH-DSA-SHA2-128f", "SLH-DSA-SHAKE-128f", "SLH-DSA-SHAKE-256s")]
    public string Set { get; set; } = "";

    private SlhDsaParameters Parameters => SlhDsaParameters.FromName(Set)!;

    [GlobalSetup]
    public void Setup()
    {
        _seeds = new byte[3 * Parameters.N];
        new Random(205).NextBytes(_seeds);
        _key = CreateKey();
        _publicKey = _key.PublicKey.ToArray();
        _signature = new byte[Parameters.SignatureSize];
        Sign();
        _batchPublicKeys = [.. Enumerable.Repeat(_publicKey, BatchSize).SelectMany(static b => b)];
        _batchMessages = new byte[BatchSize * _message.Length];
        _batchSignatures = [.. Enumerable.Repeat(_signature, BatchSize).SelectMany(static b => b)];
        VerifyBatch();
        if (!Verify() || _results.Contains(false)) throw new InvalidOperationException("The signature does not verify.");
    }

    [GlobalCleanup]
    public void Cleanup() => _key?.Dispose();

    [Benchmark]
    public void GenerateKey() => CreateKey().Dispose();

    [Benchmark]
    public void Sign() => _key!.Sign(_message, [], _signature, deterministic: true);

    [Benchmark]
    public bool Verify() => Slh.Verify(Parameters, _publicKey, _message, [], _signature);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void VerifyBatch() => Slh.VerifyBatch(Parameters, _batchPublicKeys, _batchMessages, _message.Length, [], _batchSignatures, _results);

    private SlhDsaPrivateKey CreateKey()
    {
        int n = Parameters.N;
        return SlhDsaPrivateKey.FromSeeds(Parameters, _seeds.AsSpan(0, n), _seeds.AsSpan(n, n), _seeds.AsSpan(2 * n, n));
    }
}
