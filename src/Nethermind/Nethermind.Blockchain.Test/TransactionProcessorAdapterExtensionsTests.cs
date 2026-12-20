// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

public class TransactionProcessorAdapterExtensionsTests
{
    [Test]
    public void ProcessTransaction_NonceLoadedFromState_DropsFrameSigHash()
    {
        Transaction tx = Build.A.Transaction.WithType(TxType.FrameTx).WithSenderAddress(TestItem.AddressA).TestObject;
        tx.FrameSigHash = TestItem.KeccakA;

        ProcessLoadingNonceFromState(tx, Substitute.For<IWorldState>());

        Assert.That(tx.FrameSigHash, Is.Null);
    }

    [Test]
    public void ProcessTransaction_KeyedNonce_KeepsNonceAndFrameSigHash()
    {
        Transaction tx = Build.A.Transaction.WithType(TxType.FrameTx).WithSenderAddress(TestItem.AddressA).WithNonce(0).WithNonceKeys(1).TestObject;
        tx.FrameSigHash = TestItem.KeccakA;
        IWorldState state = Substitute.For<IWorldState>();
        state.GetNonce(TestItem.AddressA).Returns(5UL);

        ProcessLoadingNonceFromState(tx, state);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.Nonce, Is.Zero);
            Assert.That(tx.FrameSigHash, Is.EqualTo(TestItem.KeccakA));
        }
    }

    private static void ProcessLoadingNonceFromState(Transaction tx, IWorldState state)
    {
        BlockReceiptsTracer tracer = new();
        tracer.StartNewBlockTrace(Build.A.Block.TestObject);
        Substitute.For<ITransactionProcessorAdapter>().ProcessTransaction(tx, tracer, ProcessingOptions.LoadNonceFromState, state);
    }
}
