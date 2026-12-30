// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.TxPool.Filters;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Core.Test.Builders.FrameTxTestFrames;

namespace Nethermind.TxPool.Test;

internal class AlreadyKnownTxFilterTests
{
    [Test]
    public void Accept_ProofVariantOfATransactionAwaitingValidation_IsNotADuplicate()
    {
        HashCache hashCache = new(16);
        AlreadyKnownTxFilter filter = new(hashCache, LimboLogs.Instance.GetClassLogger<AlreadyKnownTxFilter>());
        Transaction first = Variant(0x11);
        Transaction second = Variant(0x22);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Hash, Is.EqualTo(first.Hash));
            Assert.That(Accept(filter, first), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(Accept(filter, first), Is.EqualTo(AcceptTxResult.AlreadyKnown));
            Assert.That(Accept(filter, second), Is.EqualTo(AcceptTxResult.Accepted));
        }
    }

    [Test]
    public void Accept_ProofVariantOfAValidatedTransaction_IsADuplicate()
    {
        HashCache hashCache = new(16);
        AlreadyKnownTxFilter filter = new(hashCache, LimboLogs.Instance.GetClassLogger<AlreadyKnownTxFilter>());
        Transaction pooled = Variant(0x11);
        hashCache.SetLongTerm(pooled.Hash!);

        Assert.That(Accept(filter, Variant(0x22)), Is.EqualTo(AcceptTxResult.AlreadyKnown));
    }

    private static Transaction Variant(byte proofFill)
    {
        byte[] proof = new byte[65];
        proof.AsSpan().Fill(proofFill);
        Transaction tx = FrameTx(TestItem.AddressA,
            Proof(TestItem.AddressB, TestItem.AddressA.Bytes, default, proof, PrefixFrameGas), SelfVerify(PrefixFrameGas));
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    private static AcceptTxResult Accept(AlreadyKnownTxFilter filter, Transaction tx)
    {
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);
        return filter.Accept(tx, ref state, TxHandlingOptions.None);
    }
}
