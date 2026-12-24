// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.PQ.MlDsa;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Nethermind.PQ.Benchmark;

public class MlDsa44Benchmarks
{
    private readonly byte[] _message = new byte[32];
    private byte[] _publicKey = [];
    private byte[] _signature = [];

    [GlobalSetup]
    public void Setup()
    {
        MLDsaPrivateKeyParameters key = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_44, new byte[32]);
        _publicKey = key.GetPublicKeyEncoded();
        MLDsaSigner signer = new(MLDsaParameters.ml_dsa_44, deterministic: true);
        signer.Init(true, key);
        signer.BlockUpdate(_message);
        _signature = signer.GenerateSignature();
        if (!Verify() || !BouncyCastle()) throw new InvalidOperationException("The signature does not verify.");
    }

    [Benchmark]
    public bool Verify() => MlDsa44.Verify(_publicKey, _message, [], _signature);

    [Benchmark(Baseline = true)]
    public bool BouncyCastle()
    {
        MLDsaSigner verifier = new(MLDsaParameters.ml_dsa_44, deterministic: false);
        verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_44, _publicKey));
        verifier.BlockUpdate(_message);
        return verifier.VerifySignature(_signature);
    }
}
