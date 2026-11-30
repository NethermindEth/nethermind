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

    private static readonly byte[] SuccessWord = [.. new byte[31], 1];

    private static byte[] Secp256k1Input(PrivateKey key)
    {
        Signature signature = Ecdsa.Sign(key, in Message);
        byte[] input = new byte[Secp256k1VerifierPrecompile.InputLength];
        Padded(key.Address).CopyTo(input, 0);
        Message.Bytes.CopyTo(input.AsSpan(32));
        input[64] = signature.RecoveryId;
        signature.Bytes.CopyTo(input.AsSpan(65));
        return input;
    }

    private static byte[] Padded(Address address)
    {
        byte[] result = new byte[32];
        address.Bytes.CopyTo(result.AsSpan(12));
        return result;
    }

    private static byte[] P256Input()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters pub = key.ExportParameters(includePrivateParameters: false);
        byte[] input = new byte[P256VerifierPrecompile.InputLength];
        Message.Bytes.CopyTo(input.AsSpan(32));
        key.SignHash(Message.Bytes).CopyTo(input.AsSpan(64));
        pub.Q.X!.CopyTo(input.AsSpan(128 + 32 - pub.Q.X!.Length));
        pub.Q.Y!.CopyTo(input.AsSpan(160 + 32 - pub.Q.Y!.Length));
        UInt256 s = new(input.AsSpan(96, 32), isBigEndian: true);
        if (s > SecP256r1Curve.HalfN) (SecP256r1Curve.N - s).ToBigEndian(input.AsSpan(96, 32));

        Keccak.Compute(input.AsSpan(128, 64)).Bytes[12..].CopyTo(input.AsSpan(12));
        return input;
    }

    [Test]
    public void Secp256k1Verifier_ValidSignature_ReturnsWordOne()
    {
        Result<byte[]> result = Secp256k1VerifierPrecompile.Instance.Run(Secp256k1Input(TestItem.PrivateKeyA), Osaka.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Data, Is.EqualTo(SuccessWord));
        }
    }

    [TestCase(128)]
    [TestCase(130)]
    public void Secp256k1Verifier_WrongLength_Fails(int length)
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        Array.Resize(ref input, length);
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void Secp256k1Verifier_VAboveOne_Fails()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        input[64] = 27;
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void Secp256k1Verifier_HighS_Fails()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        UInt256 s = new(input.AsSpan(97, 32), isBigEndian: true);
        (SecP256k1Curve.N - s).ToBigEndian(input.AsSpan(97, 32));
        input[64] ^= 1;
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void Secp256k1Verifier_ZeroR_Fails()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        input.AsSpan(65, 32).Clear();
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void Secp256k1Verifier_RAtOrder_Fails()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        SecP256k1Curve.N.ToBigEndian(input.AsSpan(65, 32));
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void Secp256k1Verifier_OtherMessage_Fails()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        input[32] ^= 1;
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void Secp256k1Verifier_OtherKey_Fails()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        Padded(TestItem.PrivateKeyB.Address).CopyTo(input, 0);
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void Secp256k1Verifier_KeyWithNonZeroPadding_Fails()
    {
        byte[] input = Secp256k1Input(TestItem.PrivateKeyA);
        input[0] = 1;
        Assert.That(Secp256k1VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void P256Verifier_ValidSignature_ReturnsWordOne()
    {
        Result<byte[]> result = P256VerifierPrecompile.Instance.Run(P256Input(), Osaka.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Data, Is.EqualTo(SuccessWord));
        }
    }

    [Test]
    public void P256Verifier_HighS_Fails()
    {
        byte[] input = P256Input();
        UInt256 s = new(input.AsSpan(96, 32), isBigEndian: true);
        (SecP256r1Curve.N - s).ToBigEndian(input.AsSpan(96, 32));
        Assert.That(P256VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void P256Verifier_TamperedMessage_Fails()
    {
        byte[] input = P256Input();
        input[32] ^= 1;
        Assert.That(P256VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [Test]
    public void P256Verifier_KeyNotMatchingPublicKey_Fails()
    {
        byte[] input = P256Input();
        input[31] ^= 1;
        Assert.That(P256VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [TestCase(191)]
    [TestCase(193)]
    public void P256Verifier_WrongLength_Fails(int length)
    {
        byte[] input = P256Input();
        Array.Resize(ref input, length);
        Assert.That(P256VerifierPrecompile.Instance.Run(input, Osaka.Instance).IsSuccess, Is.False);
    }

    [TestCase(LeanSphincsVerifierPrecompile.InputLength)]
    [TestCase(LeanSphincsVerifierPrecompile.InputLength - 1)]
    [TestCase(LeanSphincsVerifierPrecompile.InputLength + 1)]
    public void LeanSphincsVerifier_WithoutVerification_FailsEveryInput(int length) =>
        Assert.That(LeanSphincsVerifierPrecompile.Instance.Run(new byte[length], Osaka.Instance).IsSuccess, Is.False);

    [Test]
    public void Verifiers_ChargeSpecGas()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Secp256k1VerifierPrecompile.Instance.BaseGasCost(Osaka.Instance), Is.EqualTo(3000UL));
            Assert.That(P256VerifierPrecompile.Instance.BaseGasCost(Osaka.Instance), Is.EqualTo(6900UL));
            Assert.That(LeanSphincsVerifierPrecompile.Instance.BaseGasCost(Osaka.Instance), Is.EqualTo(13200UL));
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
