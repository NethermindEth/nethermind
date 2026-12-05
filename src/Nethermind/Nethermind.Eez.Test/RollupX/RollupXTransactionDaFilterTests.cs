// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXTransactionDaFilterTests
{
    private static readonly NativeL1Rules L1Rules =
        NativeL1Rules.LoadEthereum(File.ReadAllBytes(StatelessFixtures.PathOf("rollupx/native-offline-bidirectional", "l1-genesis.json")));

    private readonly IBlockTree _tree = Substitute.For<IBlockTree>();
    private RollupXSequencingDa _da = null!;

    [SetUp]
    public void SetUp()
    {
        _tree.Head.Returns(Build.A.Block.WithNumber(6).WithTimestamp(14).TestObject);
        _da = new RollupXSequencingDa(_tree, L1Rules, 6, 2, RollupXWindows.MaxBlobsPerTransaction);
    }

    [Test]
    public void TransactionLimit_IsTheBudgetOfTheFirstBlockOfAFreshInterval()
    {
        BlockHeader head = _tree.Head!.Header;

        Assert.That(_da.TransactionLimit(head), Is.EqualTo(_da.BlockLimit(head, head.Timestamp + 2, 0)),
            "every other block of the interval is reserved empty (rX:crates/eez-composer/src/composer/sequencing.rs:244)");
    }

    [TestCase(0, true, TestName = "Accept_TransactionThatFitsABlock_IsAccepted")]
    [TestCase(1, false, TestName = "Accept_TransactionNoBlockCanCarry_IsRejected")]
    public void Accept_BoundsTheTransactionByTheFreshBlockBudget(int over, bool accepted)
    {
        int limit = _da.TransactionLimit(_tree.Head!.Header);
        int data = limit - Size(0);
        while (Size(data) > limit) data--;
        while (Size(data + 1) <= limit) data++;

        AcceptTxResult result = Accept(Transaction(data + over));

        Assert.That(result == AcceptTxResult.Accepted, Is.EqualTo(accepted), $"{result} (rX:crates/eez-node-common/src/payload.rs:113)");
    }

    [Test]
    public void Accept_NoHead_IsRejectedAsUnavailable()
    {
        _tree.Head.Returns((Block?)null);

        Assert.That(Accept(Transaction(0)), Is.EqualTo(AcceptTxResult.Invalid), "an unavailable limit admits nothing (rX:crates/eez-node-common/src/payload.rs:105)");
    }

    private AcceptTxResult Accept(Transaction transaction)
    {
        TxFilteringState state = new(transaction, Substitute.For<IAccountStateProvider>(), Amsterdam.Instance);
        return new RollupXTransactionDaFilter(_tree, _da, LimboLogs.Instance).Accept(transaction, ref state, TxHandlingOptions.None);
    }

    private static int Size(int data) => RollupXSequencingDa.EmptyBlockBytes + RollupXSequencingDa.TransactionBytes(Transaction(data));

    private static Transaction Transaction(int data) =>
        Build.A.Transaction.WithChainId(1).WithTo(TestItem.AddressB).WithData(new byte[data]).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
}
