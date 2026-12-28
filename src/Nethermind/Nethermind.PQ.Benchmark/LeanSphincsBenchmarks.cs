// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.PQ.Ethereum.LeanSphincs;

namespace Nethermind.PQ.Benchmark;

/// <summary>leanSPHINCS with the standard profile. Signing searches for a randomizer, so it is averaged over several messages.</summary>
public class LeanSphincsBenchmarks
{
    private const int BatchSize = 64;

    private readonly byte[] _seed = new byte[LeanSphincsN20.SeedSize];
    private readonly byte[] _publicKeys = new byte[BatchSize * LeanSphincsN20.PublicKeySize];
    private readonly byte[] _messages = new byte[BatchSize * LeanSphincsN20.MessageSize];
    private readonly byte[] _signatures = new byte[BatchSize * LeanSphincsN20.SignatureSize];
    private readonly byte[] _signature = new byte[LeanSphincsN20.SignatureSize];
    private readonly bool[] _results = new bool[BatchSize];
    private LeanSphincsN20PrivateKey? _key;

    [GlobalSetup]
    public void Setup()
    {
        new Random(1).NextBytes(_messages);
        _key = LeanSphincsN20PrivateKey.FromSeed(_seed);
        for (int i = 0; i < BatchSize; i++)
        {
            _key.PublicKey.CopyTo(_publicKeys.AsSpan(i * LeanSphincsN20.PublicKeySize));
            _key.Sign(Message(i), _signatures.AsSpan(i * LeanSphincsN20.SignatureSize, LeanSphincsN20.SignatureSize));
        }
        VerifyBatch();
        if (!Verify() || _results.Contains(false)) throw new InvalidOperationException("A signature does not verify.");
    }

    [GlobalCleanup]
    public void Cleanup() => _key?.Dispose();

    [Benchmark]
    public void GenerateKey() => LeanSphincsN20PrivateKey.FromSeed(_seed).Dispose();

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void Sign()
    {
        for (int i = 0; i < BatchSize; i++) _key!.Sign(Message(i), _signature);
    }

    [Benchmark]
    public bool Verify() => LeanSphincsN20.Verify(_publicKeys.AsSpan(0, LeanSphincsN20.PublicKeySize), Message(0), _signatures.AsSpan(0, LeanSphincsN20.SignatureSize));

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void VerifyBatch() => LeanSphincsN20.VerifyBatch(_publicKeys, _messages, _signatures, _results);

    private ReadOnlySpan<byte> Message(int i) => _messages.AsSpan(i * LeanSphincsN20.MessageSize, LeanSphincsN20.MessageSize);
}
