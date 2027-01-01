// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Ethereum.Test.Base;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using NUnit.Framework;

namespace Ethereum.Transaction.Test;

/// <summary>
/// Guards that the <c>transaction_tests</c> harness applies the static EIP-8141 proof frame rules and nothing more.
/// </summary>
/// <remarks>
/// EIP-8141 verifies a proof frame's claim as the transaction executes, so a claim that does not hold leaves the
/// transaction statically valid, as EELS's <c>transaction_test</c> fixtures expect. Each case perturbs only the proof
/// frame of one otherwise valid transaction, so the control below fails with them if the shared payload stops
/// validating for an unrelated reason.
/// </remarks>
public class FrameTxSignatureTransactionTestTests : TransactionTestBase
{
    private const string Fork = "Eip8141Prototype";

    [Test]
    public void ValidFrameSignatureIsAccepted()
    {
        Result result = RunTest(TestFor(SignedFrameTx(), expectedException: null));

        Assert.That((bool)result, Is.True, result.Error);
    }

    private static IEnumerable<TestCaseData> FailingClaimCases()
    {
        yield return new TestCaseData(HighSFrameTx()).SetName("A high-s signature");
        yield return new TestCaseData(SignedFrameTx(signer: TestItem.PrivateKeyC.Address)).SetName("A signature from another key");
        yield return new TestCaseData(SignedFrameTx(proofGasLimit: 1)).SetName("A gas limit below the verifier's cost");
    }

    [TestCaseSource(nameof(FailingClaimCases))]
    public void FailingPrecompileClaimIsStaticallyValid(Nethermind.Core.Transaction tx)
    {
        Result result = RunTest(TestFor(tx, expectedException: null));

        Assert.That((bool)result, Is.True, result.Error);
    }

    private static IEnumerable<TestCaseData> MalformedProofFrameCases()
    {
        Nethermind.Core.Transaction zeroKey = SignedFrameTx();
        TxFrame[] frames = zeroKey.Frames ?? throw new AssertionException("Missing proof frame");
        frames[0] = FrameTxTestFrames.Secp256k1Proof(Address.Zero);
        yield return new TestCaseData(zeroKey).SetName("A zero key");

        Nethermind.Core.Transaction truncated = SignedFrameTx();
        TxFrame proof = truncated.Frames![0];
        truncated.Frames[0] = new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value,
            proof.Data[..(TxFrame.MinClaimLength - 1)].ToArray());
        yield return new TestCaseData(truncated).SetName("Data shorter than a claim");
    }

    [TestCaseSource(nameof(MalformedProofFrameCases))]
    public void MalformedProofFrameIsRejectedAsInvalidFrameFormat(Nethermind.Core.Transaction tx)
    {
        Result result = RunTest(TestFor(tx, "TransactionException.TYPE_6_INVALID_FRAME_FORMAT"));

        Assert.That((bool)result, Is.True, result.Error);
    }

    /// <summary>A default-code frame transaction that <c>TxValidator</c> accepts, its secp256k1 proof frame claiming
    /// <paramref name="signer"/> (the signing key's address by default) over the canonical sig hash.</summary>
    private static Nethermind.Core.Transaction SignedFrameTx(Address? signer = null, ulong proofGasLimit = FrameTxTestFrames.Secp256k1ProofGas)
    {
        Address sender = TestItem.PrivateKeyB.Address;
        Nethermind.Core.Transaction tx = FrameTxTestFrames.FrameTx(sender,
            FrameTxTestFrames.Secp256k1Proof(signer ?? sender, proofGasLimit), FrameTxTestFrames.SelfVerify(100_000));
        tx.ChainId = MainnetSpecProvider.Instance.ChainId;
        tx.Nonce = 0;
        tx.GasPrice = 1;
        tx.DecodedMaxFeePerGas = 100;
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyB);
        return tx;
    }

    /// <summary>EIP-2 low-s: the malleable complement of an otherwise verifying signature.</summary>
    private static Nethermind.Core.Transaction HighSFrameTx()
    {
        Nethermind.Core.Transaction tx = SignedFrameTx();
        TxFrame proof = tx.Frames![0];
        byte[] data = proof.Data.ToArray();
        Span<byte> sBytes = data.AsSpan(TxFrame.MinClaimLength + 33, 32);
        UInt256 s = new(sBytes, isBigEndian: true);
        (SecP256k1Curve.N - s).ToBigEndian(sBytes);
        tx.Frames[0] = new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value, data);
        return tx;
    }

    private static TransactionTest TestFor(Nethermind.Core.Transaction tx, string? expectedException) =>
        new()
        {
            Name = TestContext.CurrentContext.Test.Name,
            Fork = Fork,
            TxBytes = Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping).ToHexString(true),
            ExpectedException = expectedException,
        };
}
