// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.PQ.Ethereum.LeanXmss;
using Nethermind.PQ.Lms;
using Nethermind.PQ.Xmss;

namespace Nethermind.PQ.Benchmark;

/// <summary>Key generation and verification of the schemes whose keys have a signature counter, with 1,024 leaves per key.</summary>
public class StatefulSignatureBenchmarks
{
    private const int BatchSize = 64;

    private readonly byte[] _message = new byte[LeanXmss.MessageSize];
    private readonly bool[] _results = new bool[BatchSize];
    private byte[] _lmsPublicKey = [], _lmsSignature = [];
    private byte[] _xmssPublicKey = [], _xmssSignature = [];
    private byte[] _leanPublicKey = [], _leanSignature = [], _leanPublicKeys = [], _leanSignatures = [];

    [GlobalSetup]
    public void Setup()
    {
        using LmsPrivateKey lms = StatefulKeys.Lms();
        _lmsPublicKey = lms.PublicKey.ToArray();
        _lmsSignature = new byte[lms.SignatureLength];
        lms.Sign(_message, _lmsSignature);

        using XmssPrivateKey xmss = StatefulKeys.Xmss();
        _xmssPublicKey = xmss.PublicKey.ToArray();
        _xmssSignature = new byte[xmss.SignatureLength];
        xmss.Sign(_message, _xmssSignature);

        using LeanXmssPrivateKey lean = StatefulKeys.LeanXmss();
        _leanPublicKey = lean.PublicKey.ToArray();
        _leanSignature = new byte[LeanXmss.SignatureSize];
        lean.Sign(0, _message, _leanSignature);
        _leanPublicKeys = [.. Enumerable.Repeat(_leanPublicKey, BatchSize).SelectMany(static b => b)];
        _leanSignatures = [.. Enumerable.Repeat(_leanSignature, BatchSize).SelectMany(static b => b)];
        LeanXmssVerifyBatch();
        if (!LmsVerify() || !XmssVerify() || !LeanXmssVerify() || _results.Contains(false))
            throw new InvalidOperationException("A signature does not verify.");
    }

    [Benchmark]
    public void LmsGenerateKey() => StatefulKeys.Lms().Dispose();

    [Benchmark]
    public bool LmsVerify() => LmsVerifier.Verify(_lmsPublicKey, _message, _lmsSignature);

    [Benchmark]
    public void XmssGenerateKey() => StatefulKeys.Xmss().Dispose();

    [Benchmark]
    public bool XmssVerify() => XmssVerifier.Verify(_xmssPublicKey, _message, _xmssSignature);

    [Benchmark]
    public void LeanXmssGenerateKey() => StatefulKeys.LeanXmss().Dispose();

    [Benchmark]
    public bool LeanXmssVerify() => LeanXmss.Verify(_leanPublicKey, _message, _leanSignature);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void LeanXmssVerifyBatch() => LeanXmss.VerifyBatch(_leanPublicKeys, _message, _leanSignatures, _results);
}

/// <summary>Signing with the keys of <see cref="StatefulSignatureBenchmarks"/>. Every iteration starts with a fresh key, because a leaf signs once.</summary>
[InvocationCount(Signatures, unrollFactor: 1)]
public class StatefulSigningBenchmarks
{
    private const int Signatures = 512;

    private readonly byte[] _message = new byte[LeanXmss.MessageSize];
    private readonly byte[] _signature = new byte[4096];
    private LmsPrivateKey? _lms;
    private XmssPrivateKey? _xmss;
    private LeanXmssPrivateKey? _lean;
    private uint _index;

    [IterationSetup]
    public void CreateKeys()
    {
        _lms = StatefulKeys.Lms();
        _xmss = StatefulKeys.Xmss();
        _lean = StatefulKeys.LeanXmss();
        _index = 0;
    }

    [IterationCleanup]
    public void DisposeKeys()
    {
        _lms?.Dispose();
        _xmss?.Dispose();
        _lean?.Dispose();
    }

    [Benchmark]
    public int LmsSign() => _lms!.Sign(_message, _signature);

    [Benchmark]
    public int XmssSign() => _xmss!.Sign(_message, _signature);

    [Benchmark]
    public void LeanXmssSign() => _lean!.Sign(_index++, _message, _signature.AsSpan(0, LeanXmss.SignatureSize));
}

internal static class StatefulKeys
{
    private static readonly byte[] Seed = [.. Enumerable.Range(0, 32).Select(static i => (byte)i)];

    internal static LmsPrivateKey Lms() =>
        LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4, Seed, Seed.AsSpan(0, 16));

    internal static XmssPrivateKey Xmss() => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed, Seed, Seed);

    internal static LeanXmssPrivateKey LeanXmss() => LeanXmssPrivateKey.FromSeed(b: 10, Seed, firstUnusedIndex: 0);
}
