// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Ethereum.PostQuantum;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Crypto;
using Nethermind.Crypto;

namespace Nethermind.Benchmarks.Core;

/// <summary>One leanSPHINCS verification on one thread: the managed verifier against leanVM's native one.</summary>
public class LeanSphincsVerifyBenchmarks
{
    private ValueHash256 _publicKey;
    private ValueHash256 _message;
    private byte[] _signature = [];

    [GlobalSetup]
    public void Setup()
    {
        using SphincsSecretKey key = SphincsSecretKey.FromSeed(TestItem.KeccakA.BytesToArray());
        _publicKey = new ValueHash256(key.GetPublicKey());
        _message = TestItem.KeccakB.ValueHash256;
        _signature = key.Sign(_message.ToByteArray());
    }

    [Benchmark(Baseline = true)]
    public bool Native() => NativeLeanSphincsVerifier.Instance.Verify(in _publicKey, in _message, _signature);

    [Benchmark]
    public bool Managed() => ManagedLeanSphincsVerifier.Instance.Verify(in _publicKey, in _message, _signature);
}
