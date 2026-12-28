// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.PQ.Ethereum.LeanSig;

namespace Nethermind.PQ.Benchmark;

/// <summary>leanSig with the production parameters. Signing searches for a randomizer, so it is averaged over several messages.</summary>
public class LeanSigBenchmarks
{
    private const int BatchSize = 64;

    private readonly byte[][] _messages = new byte[BatchSize][];
    private readonly ulong[] _epochs = new ulong[BatchSize];
    private readonly bool[] _results = new bool[BatchSize];
    private byte[] _publicKey = [], _batchMessages = [], _batchSignatures = [];
    private byte[] _signature = [];
    private LeanSigSecretKey? _key;

    [GlobalSetup]
    public void Setup()
    {
        (LeanSigPublicKey publicKey, _key) = LeanSig.GenerateKey(LeanSigParameters.Prod, activationEpoch: 0, activeEpochs: 1 << 17, maxDegreeOfParallelism: 0);
        _publicKey = publicKey.ToBytes();
        Random random = new(1);
        for (int i = 0; i < BatchSize; i++)
        {
            random.NextBytes(_messages[i] = new byte[32]);
            _epochs[i] = (ulong)i;
        }
        _batchMessages = [.. _messages.SelectMany(static m => m)];
        _batchSignatures = [.. _messages.SelectMany((m, i) => LeanSig.Sign(_key, _epochs[i], m).ToBytes())];
        _signature = _batchSignatures[..(_batchSignatures.Length / BatchSize)];
        VerifyBatch();
        if (!Verify() || _results.Contains(false)) throw new InvalidOperationException("A signature does not verify.");
    }

    [GlobalCleanup]
    public void Cleanup() => _key?.Dispose();

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void Sign()
    {
        for (int i = 0; i < BatchSize; i++) LeanSig.Sign(_key!, _epochs[i], _messages[i]);
    }

    [Benchmark]
    public bool Verify() => LeanSig.Verify(LeanSigParameters.Prod, _publicKey, _epochs[0], _messages[0], _signature);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void VerifyBatch() => LeanSig.VerifyBatch(LeanSigParameters.Prod, _publicKey, _epochs, _batchMessages, _batchSignatures, _results);
}
