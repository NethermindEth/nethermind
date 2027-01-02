// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.State.Proofs;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// What <see cref="ArkivChain.Execute"/> makes of a block Arkiv cannot decode, of a transaction it refuses and of a
/// closed handle's BadInput, and what a build makes of a refused candidate and of an Internal failure: a block Arkiv
/// refuses or cannot decode is an invalid block, the node's own failures stay its own. Real Rabdi blocks on Rabdi's
/// genesis.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivChainExecuteStatusTests
{
    private string _directory = null!;
    private Dictionary<Hash256, Block> _blocks = null!;
    private ArkivChain _chain = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"arkiv-status-{Guid.NewGuid():N}");
        _blocks = [];
        _chain = null!;
        _chain = RabdiFixture.OpenChain(_directory, new MemDb(), RabdiFixture.BlockTreeOver(_blocks));
    }

    [TearDown]
    public void TearDown()
    {
        _chain?.Dispose();
        _chain = null!;
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    /// <summary>A signed transfer replayed with its spent nonce; Arkiv's executor refuses it.</summary>
    [Test]
    public void A_transfer_Arkiv_refuses_makes_an_invalid_block_and_the_parent_stays_usable()
    {
        int index = CommitThroughFirstTransfer();
        Block next = RabdiFixture.Blocks[index + 1];
        Block refused = WithExtra(next, RabdiFixture.Blocks[index].Transactions[1]);

        InvalidBlockException e = Assert.Throws<InvalidBlockException>(() => Execute(refused))!;
        Assert.That(e.Message, Does.Contain("Arkiv refused the block").And.Contain("nonce"));
        AssertTheParentImportsItsChild(index);
    }

    /// <summary>
    /// A fee cap of 2^128, which Arkiv's executor cannot hold, so it cannot decode the block; arkiv-reth refuses such a
    /// block as invalid, and so does the node.
    /// </summary>
    [Test]
    public void A_block_Arkiv_cannot_decode_is_an_invalid_block_and_the_parent_stays_usable()
    {
        int index = CommitThroughFirstTransfer();
        Transaction wide = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(RabdiFixture.ChainId)
            .WithTo(TestItem.AddressB)
            .WithGasLimit(21_000)
            .WithMaxFeePerGas(UInt256.One << 128)
            .WithMaxPriorityFeePerGas(0)
            .SignedAndResolved(new EthereumEcdsa(RabdiFixture.ChainId), TestItem.PrivateKeyA)
            .TestObject;
        Block refused = WithExtra(RabdiFixture.Blocks[index + 1], wide);

        InvalidBlockException e = Assert.Throws<InvalidBlockException>(() => Execute(refused))!;
        Assert.That(e.Message, Does.Contain("Arkiv refused the block: block rlp"));
        AssertTheParentImportsItsChild(index);
    }

    /// <summary>The control: a closed chain is the node's own failure (BadInput), never an invalid block.</summary>
    [Test]
    public void A_closed_chain_is_a_local_failure_not_an_invalid_block()
    {
        Block first = RabdiFixture.Blocks[0];
        _chain.Dispose();

        ArkivNativeException e = Assert.Throws<ArkivNativeException>(() => Execute(first))!;
        Assert.That(e.Status, Is.EqualTo(ArkivStatus.BadInput), e.Message);
    }

    /// <summary>
    /// A build skips a candidate Arkiv refuses and goes on; a failure that is not the candidate's (here, a block
    /// committed under the open build, so its base is no longer the store's head) ends it, rather than counting as one
    /// more refused candidate.
    /// </summary>
    [Test]
    public void A_build_skips_a_refused_candidate_and_ends_on_a_local_failure()
    {
        Block first = RabdiFixture.Blocks[0];
        Transaction purge = first.Transactions[0];
        // The same purge from anyone else.
        Transaction impostor = ArkivPurge.Create(RabdiFixture.ChainId, first.Number, []);
        impostor.SenderAddress = TestItem.AddressA;

        using ArkivBuild build = _chain.BeginBuild(first.Header);
        (ArkivReceipt? receipt, _, string? refused) = build.Apply(impostor);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt, Is.Null);
            Assert.That(refused, Does.Contain("protocol-only"));
        }

        Execute(first);
        ArkivNativeException e = Assert.Throws<ArkivNativeException>(() => build.Apply(purge))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(e.Status, Is.EqualTo(ArkivStatus.Internal));
            Assert.That(e.NativeMessage, Does.Contain("no longer the store head"));
            Assert.That(Assert.Throws<ArkivNativeException>(() => build.Finish())!.Status, Is.EqualTo(ArkivStatus.Internal), "the build is over");
        }
    }

    /// <summary>The control for the build above: with nothing under it, the same build takes the purge and seals the block's root.</summary>
    [Test]
    public void A_build_with_its_base_in_place_seals_the_blocks_root()
    {
        Block first = RabdiFixture.Blocks[0];
        using ArkivBuild build = _chain.BeginBuild(first.Header);
        foreach (Transaction tx in first.Transactions)
        {
            Assert.That(build.Apply(tx).Refused, Is.Null);
        }
        Assert.That(build.Finish().StateRoot, Is.EqualTo(first.StateRoot));
    }

    private ArkivBlockResult Execute(Block block)
    {
        _blocks[block.Hash!] = block;
        return _chain.Execute(block, commit: true);
    }

    /// <summary>Commits Rabdi's blocks up to the first with a user transfer; its index.</summary>
    private int CommitThroughFirstTransfer()
    {
        int index = Enumerable.Range(0, RabdiFixture.Blocks.Count).First(static i => RabdiFixture.Blocks[i].Transactions.Length > 1);
        for (int i = 0; i <= index; i++) Execute(RabdiFixture.Blocks[i]);
        return index;
    }

    private void AssertTheParentImportsItsChild(int index)
    {
        Block child = RabdiFixture.Blocks[index + 1];
        ArkivBlockResult result = Execute(child);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StateRoot, Is.EqualTo(child.StateRoot));
            Assert.That(_chain.Head.Hash, Is.EqualTo(child.Hash));
        }
    }

    /// <summary><paramref name="block"/> carrying <paramref name="extra"/> after its own transactions, re-rooted and re-hashed.</summary>
    private static Block WithExtra(Block block, Transaction extra)
    {
        Transaction[] transactions = [.. block.Transactions, extra];
        BlockHeader header = block.Header.Clone();
        header.TxRoot = TxTrie.CalculateRoot(transactions);
        header.Hash = header.CalculateHash();
        return new Block(header, block.Body.WithChangedTransactions(transactions));
    }
}
