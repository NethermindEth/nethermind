// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>A block Arkiv refuses or cannot decode is an invalid block; the node's own failures stay its own.</summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivChainExecuteStatusTests : RabdiTestBase
{
    private ArkivChain _chain = null!;

    [SetUp]
    public void SetUp() => _chain = OpenNode(new MemDb());

    [TearDown]
    public void TearDown() => _chain?.Dispose();

    /// <summary>Arkiv's executor cannot hold a fee cap of 2^128, so it cannot decode the block; arkiv-reth refuses it as invalid too.</summary>
    [TestCase("a spent nonce", "nonce")]
    [TestCase("a fee cap of 2^128", "block rlp")]
    public void A_block_with_a_transaction_Arkiv_refuses_is_invalid_and_its_parent_stays_usable(string with, string refusal)
    {
        Block parent = RabdiFixture.Blocks.First(static b => b.Transactions.Length > 1), child = B((int)parent.Number + 1);
        _chain.ExecuteBlocks(1, (int)parent.Number);
        Transaction extra = with == "a spent nonce"
            ? parent.Transactions[1]
            : Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithChainId(RabdiFixture.ChainId)
                .WithTo(TestItem.AddressB)
                .WithGasLimit(21_000)
                .WithMaxFeePerGas(UInt256.One << 128)
                .WithMaxPriorityFeePerGas(0)
                .SignedAndResolved(new EthereumEcdsa(RabdiFixture.ChainId), TestItem.PrivateKeyA)
                .TestObject;
        Block refused = AddToTree(ArkivHost.Craft(child, [.. child.Transactions, extra]));

        InvalidBlockException e = Assert.Throws<InvalidBlockException>(() => _chain.Execute(refused, commit: true))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(e.Message, Does.Contain("Arkiv refused the block").And.Contain(refusal));
            Assert.That(_chain.Execute(child, commit: true).StateRoot, Is.EqualTo(child.StateRoot));
            Assert.That(_chain.Head.Hash, Is.EqualTo(child.Hash));
        }
    }

    [Test]
    public void A_closed_chain_is_a_local_failure_not_an_invalid_block()
    {
        _chain.Dispose();

        ArkivNativeException e = Assert.Throws<ArkivNativeException>(() => _chain.Execute(B(1), commit: true))!;
        Assert.That(e.Status, Is.EqualTo(ArkivStatus.BadInput), e.Message);
    }

    /// <summary>The failure is of the build, whose base is no longer the store's head, not one more refused candidate.</summary>
    [Test]
    public void A_build_skips_a_refused_candidate_and_ends_on_a_local_failure()
    {
        Block first = B(1);
        Transaction purge = first.Transactions[0];
        // The same purge from anyone else.
        Transaction impostor = ArkivPurge.Create(RabdiFixture.ChainId, first.Number, []);
        impostor.SenderAddress = TestItem.AddressA;

        using ArkivBuild build = new(_chain.OpenBuildSession(first.Header));
        (ArkivReceipt? receipt, _, string? refused) = build.Apply(impostor);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt, Is.Null);
            Assert.That(refused, Does.Contain("protocol-only"));
        }

        _chain.Execute(first, commit: true);
        ArkivNativeException e = Assert.Throws<ArkivNativeException>(() => build.Apply(purge))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(e.Status, Is.EqualTo(ArkivStatus.Internal));
            Assert.That(e.NativeMessage, Does.Contain("no longer the store head"));
            Assert.That(Assert.Throws<ArkivNativeException>(() => build.Finish())!.Status, Is.EqualTo(ArkivStatus.Internal), "the build is over");
        }

        build.Dispose();
        using ArkivBuild next = new(_chain.OpenBuildSession(B(2).Header));
        foreach (Transaction tx in B(2).Transactions) Assert.That(next.Apply(tx).Refused, Is.Null);
        Assert.That(next.Finish().StateRoot, Is.EqualTo(B(2).StateRoot), "the next build runs");
    }
}
