// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Crypto;
using Nethermind.Crypto;

namespace Nethermind.Benchmarks.Core;

/// <summary>One leanSPHINCS verification on one thread, with the managed verifier.</summary>
public class LeanSphincsVerifyBenchmarks
{
    private byte[] _publicKey = [];
    private byte[] _message = [];
    private byte[] _signature = [];

    [GlobalSetup]
    public void Setup()
    {
        _message = [.. TestItem.KeccakB.BytesToArray(), 0, 0, 0, 0];
        (_publicKey, _signature) = LeanSphincsTestSigner.Sign(TestItem.KeccakA.BytesToArray(), _message);
    }

    [Benchmark]
    public bool Managed() => ManagedLeanSphincsVerifier.Instance.Verify(_publicKey, _message, _signature);
}
