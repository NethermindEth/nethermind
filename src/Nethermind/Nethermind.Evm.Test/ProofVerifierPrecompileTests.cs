// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Security.Cryptography;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class ProofVerifierPrecompileTests
{
    private static readonly EthereumEcdsa Ecdsa = new(BlockchainIds.Mainnet);
    private static readonly ValueHash256 Message = Keccak.Compute("proof verifier message");

    private static byte[] Secp256k1Input(PrivateKey key)
    {
        Signature signature = Ecdsa.Sign(key, in Message);
        byte[] input = new byte[Secp256k1VerifierPrecompile.InputLength];
        Message.Bytes.CopyTo(input);
        input[32] = signature.RecoveryId;
        signature.Bytes.CopyTo(input.AsSpan(33));
        return input;
    }

    private static byte[] Padded(Address address)
    {
        byte[] result = new byte[32];
        address.Bytes.CopyTo(result.AsSpan(12));
        return result;
    }

    private static byte[] P256Input(out byte[] expectedKey)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters pub = key.ExportParameters(includePrivateParameters: false);
        byte[] input = new byte[P256VerifierPrecompile.InputLength];
        Message.Bytes.CopyTo(input);
        key.SignHash(Message.Bytes).CopyTo(input.AsSpan(32));
        pub.Q.X!.CopyTo(input.AsSpan(96 + 32 - pub.Q.X!.Length));
        pub.Q.Y!.CopyTo(input.AsSpan(128 + 32 - pub.Q.Y!.Length));
        UInt256 s = new(input.AsSpan(64, 32), isBigEndian: true);
        if (s > SecP256r1Curve.HalfN) (SecP256r1Curve.N - s).ToBigEndian(input.AsSpan(64, 32));

        expectedKey = new byte[32];
        Keccak.Compute(input.AsSpan(96, 64)).Bytes[12..].CopyTo(expectedKey.AsSpan(12));
        return input;
    }

    [Test]
    public void Secp256k1Verifier_ValidSignature_ReturnsPaddedSigner()
    {
        byte[] output = Secp256k1VerifierPrecompile.Instance.Run(Secp256k1Input(TestItem.PrivateKeyA), Osaka.Instance).Data!;
        Assert.That(output, Is.EqualTo(Padded(TestItem.PrivateKeyA.Address)));
    }

    [TestCase(96)]
    [TestCase(98)]
    public void Secp256k1Verifier_WrongLength_ReturnsEmpty(int length)
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        Array.Resize(ref input, length);
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Empty);
    }

    [Test]
    public void Secp256k1Verifier_VAboveOne_ReturnsEmpty()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        input[32] = 27;
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Empty);
    }

    [Test]
    public void Secp256k1Verifier_HighS_ReturnsEmpty()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        UInt256 s = new(input.AsSpan(65, 32), isBigEndian: true);
        (SecP256k1Curve.N - s).ToBigEndian(input.AsSpan(65, 32));
        input[32] ^= 1;
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Empty);
    }

    [Test]
    public void Secp256k1Verifier_ZeroR_ReturnsEmpty()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        input.AsSpan(33, 32).Clear();
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Empty);
    }

    [Test]
    public void Secp256k1Verifier_RAtOrder_ReturnsEmpty()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        SecP256k1Curve.N.ToBigEndian(input.AsSpan(33, 32));
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Empty);
    }

    [Test]
    public void Secp256k1Verifier_OtherMessage_RecoversOtherKey()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        input[0] ^= 1;
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Not.EqualTo(Padded(TestItem.PrivateKeyA.Address)));
    }

    [Test]
    public void P256Verifier_ValidSignature_ReturnsKeyAddress()
    {
        byte[] input = P256Input(out byte[] expectedKey);
        Assert.That(P256VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.EqualTo(expectedKey));
    }

    [Test]
    public void P256Verifier_HighS_ReturnsEmpty()
    {
        byte[] input = P256Input(out _);
        UInt256 s = new(input.AsSpan(64, 32), isBigEndian: true);
        (SecP256r1Curve.N - s).ToBigEndian(input.AsSpan(64, 32));
        Assert.That(P256VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Empty);
    }

    [Test]
    public void P256Verifier_TamperedMessage_ReturnsEmpty()
    {
        byte[] input = P256Input(out _);
        input[0] ^= 1;
        Assert.That(P256VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Empty);
    }

    [TestCase(159)]
    [TestCase(161)]
    public void P256Verifier_WrongLength_ReturnsEmpty(int length)
    {
        byte[] input = P256Input(out _);
        Array.Resize(ref input, length);
        Assert.That(P256VerifierPrecompile.Instance.Run(input, Osaka.Instance).Data, Is.Empty);
    }

    [Test]
    public void LeanSphincsVerifier_Stub_ReturnsEmpty() =>
        Assert.That(LeanSphincsVerifierPrecompile.Instance.Run(new byte[LeanSphincsVerifierPrecompile.InputLength], Osaka.Instance).Data, Is.Empty);

    [Test]
    public void Verifiers_ChargeSpecGas()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Secp256k1VerifierPrecompile.Instance.BaseGasCost(Osaka.Instance), Is.EqualTo(2800UL));
            Assert.That(P256VerifierPrecompile.Instance.BaseGasCost(Osaka.Instance), Is.EqualTo(6700UL));
            Assert.That(LeanSphincsVerifierPrecompile.Instance.BaseGasCost(Osaka.Instance), Is.EqualTo(12600UL));
            Assert.That(Secp256k1VerifierPrecompile.Instance.DataGasCost(new byte[1000], Osaka.Instance), Is.Zero);
        }
    }

    [Test]
    public void Verifiers_ActiveOnlyWithProofMode()
    {
        ReleaseSpec off = new();
        ReleaseSpec on = new() { IsEip8141ProofModeEnabled = true };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(off.IsPrecompile(PrecompiledAddresses.Secp256k1Verifier), Is.False);
            Assert.That(on.IsPrecompile(PrecompiledAddresses.Secp256k1Verifier), Is.True);
            Assert.That(on.IsPrecompile(PrecompiledAddresses.P256Verifier), Is.True);
            Assert.That(on.IsPrecompile(PrecompiledAddresses.LeanSphincsVerifier), Is.True);
        }
    }
}
