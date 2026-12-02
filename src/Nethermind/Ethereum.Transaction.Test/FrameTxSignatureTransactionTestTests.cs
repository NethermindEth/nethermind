// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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
/// Guards that the <c>transaction_tests</c> harness evaluates EIP-8141 verifier-precompile proof frames.
/// </summary>
/// <remarks>
/// The rule is stateless but sits outside <c>TxValidator</c>, so a harness stopping there accepts every
/// frame transaction whose only defect is a proof — silently passing the reject-shaped fixtures. Each
/// case perturbs only the proof frame of one otherwise valid transaction, so the control below fails
/// with them if the shared payload stops validating for an unrelated reason.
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

    [Test]
    public void HighSFrameSignatureIsRejectedAsInvalidFrameExecution()
    {
        // EIP-2 low-s: the malleable complement of an otherwise verifying signature.
        Nethermind.Core.Transaction tx = SignedFrameTx();
        TxFrame proof = tx.Frames![0];
        byte[] data = proof.Data.ToArray();
        Span<byte> sBytes = data.AsSpan(TxFrame.ClaimLength + 33, 32);
        UInt256 s = new(sBytes, isBigEndian: true);
        (SecP256k1Curve.N - s).ToBigEndian(sBytes);
        tx.Frames[0] = new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value, data);

        Result result = RunTest(TestFor(tx, "TransactionException.TYPE_6_INVALID_FRAME_EXECUTION"));

        Assert.That((bool)result, Is.True, result.Error);
    }

    [Test]
    public void FrameSignatureFromAnotherKeyIsRejectedAsInvalidFrameExecution()
    {
        Nethermind.Core.Transaction tx = SignedFrameTx(signer: TestItem.PrivateKeyC.Address);

        Result result = RunTest(TestFor(tx, "TransactionException.TYPE_6_INVALID_FRAME_EXECUTION"));

        Assert.That((bool)result, Is.True, result.Error);
    }

    [Test]
    public void ProofFrameWithAZeroKeyIsRejectedAsInvalidFrameFormat()
    {
        Nethermind.Core.Transaction tx = SignedFrameTx(signer: Address.Zero);

        Result result = RunTest(TestFor(tx, "TransactionException.TYPE_6_INVALID_FRAME_FORMAT"));

        Assert.That((bool)result, Is.True, result.Error);
    }

    /// <summary>A default-code frame transaction that <c>TxValidator</c> accepts, its secp256k1 proof frame claiming
    /// <paramref name="signer"/> (the signing key's address by default) over the canonical sig hash.</summary>
    private static Nethermind.Core.Transaction SignedFrameTx(Address signer = null)
    {
        Address sender = TestItem.PrivateKeyB.Address;
        Nethermind.Core.Transaction tx = FrameTxTestFrames.FrameTx(sender,
            FrameTxTestFrames.Secp256k1Proof(signer ?? sender), FrameTxTestFrames.DefaultSelfVerify(0, 100_000));
        tx.ChainId = MainnetSpecProvider.Instance.ChainId;
        tx.Nonce = 0;
        tx.GasPrice = 1;
        tx.DecodedMaxFeePerGas = 100;
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyB);
        return tx;
    }

    private static TransactionTest TestFor(Nethermind.Core.Transaction tx, string expectedException) =>
        new()
        {
            Name = TestContext.CurrentContext.Test.Name,
            Fork = Fork,
            TxBytes = MempoolTxDecoder.Instance.Encode(new MempoolTransaction(tx, null), RlpBehaviors.SkipTypedWrapping).ToHexString(true),
            ExpectedException = expectedException,
        };
}
