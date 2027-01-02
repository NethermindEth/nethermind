// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.TxPool.Filters;
using NUnit.Framework;
using static Nethermind.Core.Test.Builders.FrameTxTestFrames;

namespace Nethermind.TxPool.Test;

public class FrameTxPayerlessFilterTests
{
    // The filter verifies no claim, so a structural rejection cannot spend proof verification even when the
    // proof frames would be expensive to evaluate.
    [Test]
    public void Accept_PayerlessPrefixWithManyProofFrames_RejectedWithoutProofVerification()
    {
        long before = Metrics.PendingTransactionsFrameTxNoPayer;
        // A lone only_verify frame never approves a payer regardless of the proof frames ahead of it.
        TxFrame[] frames = new TxFrame[Eip8141Constants.MaxFrames];
        for (int i = 0; i < frames.Length - 1; i++)
        {
            frames[i] = Secp256k1Proof(TestItem.AddressA);
        }

        frames[^1] = OnlyVerify(PrefixFrameGas);
        Transaction tx = FrameTx(TestItem.AddressA, frames);

        AcceptTxResult result = Accept(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AcceptTxResult.FrameTxNoPayer));
            Assert.That(Metrics.PendingTransactionsFrameTxNoPayer, Is.EqualTo(before + 1));
        }
    }

    [Test]
    public void Accept_ExpiryOnlyPrefix_Rejected()
    {
        Transaction tx = FrameTx(Expiry());

        Assert.That(Accept(tx), Is.EqualTo(AcceptTxResult.FrameTxNoPayer));
    }

    [Test]
    public void Accept_PayerApprovingPrefix_Accepted()
    {
        // self_verify approves a payer, so the structural filter must let it through to later filters.
        Transaction tx = FrameTx(TestItem.AddressA, Secp256k1Proof(TestItem.AddressA), SelfVerify(PrefixFrameGas));

        Assert.That(Accept(tx), Is.EqualTo(AcceptTxResult.Accepted));
    }

    [Test]
    public void Accept_ExtraLeadingVerifyFrame_IsRejected([Values] bool trailingVerify)
    {
        Transaction tx = FrameTx(ExtraVerify(), SelfVerify(), trailingVerify ? OnlyVerify() : Execution());

        long before = Metrics.PendingTransactionsFrameTxUnrecognizedPrefix;
        AcceptTxResult result = Accept(tx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AcceptTxResult.FrameTxUnrecognizedPrefix));
            Assert.That(Metrics.PendingTransactionsFrameTxUnrecognizedPrefix, Is.EqualTo(before + 1));
        }
    }

    [Test]
    public void Accept_RecognizedPrefixes_AreAccepted([Values] bool expiry, [Values] bool deploy, [Values] bool paymaster)
    {
        List<TxFrame> frames = [];
        if (expiry) frames.Add(Expiry());
        if (deploy) frames.Add(Deploy());
        if (paymaster)
        {
            frames.Add(OnlyVerify());
            frames.Add(Pay());
        }
        else
        {
            frames.Add(SelfVerify());
        }
        frames.Add(Execution());

        Assert.That(Accept(FrameTx(deploy ? DeployedSender : TestItem.AddressA, frames.ToArray())),
            Is.EqualTo(deploy && paymaster ? AcceptTxResult.FrameTxUnrecognizedPrefix : AcceptTxResult.Accepted));
    }

    [Test]
    public void Accept_DeployFrameBehindProofAndExpiryFrames_Accepted()
    {
        Transaction tx = FrameTx(DeployedSender, Secp256k1Proof(DeployedSender), Expiry(), Deploy(), SelfVerify(PrefixFrameGas), Execution());

        Assert.That(Accept(tx), Is.EqualTo(AcceptTxResult.Accepted));
    }

    private static IEnumerable<TestCaseData> UnrecognizedDeployPrefixes()
    {
        TxFrame wrongTarget = new(FrameMode.Default, FrameFlags.None, TestItem.AddressD, 1_000, UInt256.Zero, DeployData);
        TxFrame shortData = new(FrameMode.Default, FrameFlags.None, Eip8141Constants.Eip7997FactoryAddress, 1_000, UInt256.Zero, new byte[Hash256.Size - 1]);
        TxFrame senderMode = new(FrameMode.Sender, FrameFlags.None, Eip8141Constants.Eip7997FactoryAddress, 1_000, UInt256.Zero, DeployData);
        TxFrame withFlags = new(FrameMode.Default, FrameFlags.AtomicBatch, Eip8141Constants.Eip7997FactoryAddress, 1_000, UInt256.Zero, DeployData);
        yield return new TestCaseData(DeployedSender, new[] { wrongTarget, SelfVerify() })
            .SetName("Accept_DeployFrameTargetingAnotherFactory_Rejected");
        yield return new TestCaseData(DeployedSender, new[] { shortData, SelfVerify() })
            .SetName("Accept_DeployFrameWithDataShorterThanASalt_Rejected");
        yield return new TestCaseData(DeployedSender, new[] { senderMode, SelfVerify() })
            .SetName("Accept_DeployFrameInSenderMode_Rejected");
        yield return new TestCaseData(DeployedSender, new[] { withFlags, SelfVerify() })
            .SetName("Accept_DeployFrameWithNonZeroFlags_Rejected");
        yield return new TestCaseData(TestItem.AddressA, new[] { Deploy(), SelfVerify() })
            .SetName("Accept_DeployFrameCreatingAnotherAccountThanTheSender_Rejected");
        yield return new TestCaseData(DeployedSender, new[] { Deploy(), OnlyVerify(), Pay() })
            .SetName("Accept_DeployFrameAheadOfAPaymasterPrefix_Rejected");
        yield return new TestCaseData(DeployedSender, new[] { Deploy(), Deploy(), SelfVerify() })
            .SetName("Accept_TwoDeployFrames_Rejected");
    }

    [TestCaseSource(nameof(UnrecognizedDeployPrefixes))]
    public void Accept_UnrecognizedDeployPrefix_Rejected(Address sender, TxFrame[] frames) =>
        Assert.That(Accept(FrameTx(sender, [.. frames, Execution()])), Is.EqualTo(AcceptTxResult.FrameTxUnrecognizedPrefix));

    [Test]
    public void ValidationWork_DeployFrame_CountsTowardBothSums()
    {
        TxFrame deploy = new(FrameMode.Default, FrameFlags.None, Eip8141Constants.Eip7997FactoryAddress, 30_000, 200_000, UInt256.Zero, DeployData);
        TxFrame selfVerify = SelfVerify(PrefixFrameGas);
        Transaction tx = FrameTx(DeployedSender, deploy, selfVerify, Execution(3_000_000));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxValidation.ValidationWorkGas(tx), Is.EqualTo(deploy.ExecutionGasLimit + selfVerify.ExecutionGasLimit));
            Assert.That(FrameTxValidation.ValidationWorkStateGas(tx), Is.EqualTo(deploy.StateGasLimit));
        }
    }

    [Test]
    public void Accept_NonFrameTx_Accepted()
    {
        Transaction tx = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).TestObject;

        Assert.That(Accept(tx), Is.EqualTo(AcceptTxResult.Accepted));
    }

    private static AcceptTxResult Accept(Transaction tx)
    {
        FrameTxPayerlessFilter filter = new(LimboLogs.Instance.GetClassLogger<FrameTxPayerlessFilterTests>());
        TestReadOnlyStateProvider state = new();
        TxFilteringState filteringState = new(tx, state, Eip8141Prototype.Instance);
        return filter.Accept(tx, ref filteringState, TxHandlingOptions.None);
    }
}
