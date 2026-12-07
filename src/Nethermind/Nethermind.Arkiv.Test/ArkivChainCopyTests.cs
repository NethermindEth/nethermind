// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// <see cref="ArkivChain"/>'s copies of the store and its swaps, on real Rabdi blocks: the copies served to peers and
/// the chain they must be on, and what a peer install records.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivChainCopyTests
{
    private static readonly byte[] InstallKey = [0x05, (byte)'S'];

    private string _directory = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-copy-tests-" + Guid.NewGuid().ToString("N"));
        _tree = RabdiFixture.Blocks.ToDictionary(b => b.Hash!);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    [Test]
    public void A_served_copy_is_offered_only_while_its_block_is_on_the_followed_chain()
    {
        Hash256 tip = B(5).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        using ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, new MemDb(), tree);
        for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy atFive = WaitForCopy(server, 5);
        for (int n = 6; n <= 10; n++) server.Execute(B(n), commit: true);
        tip = B(10).Hash!;
        ArkivStoreCopy atTen = WaitForCopy(server, 10);

        // The chain the node follows moves to a branch off block 7: the copy at 10 is on the abandoned branch.
        Block fork = RabdiFixture.Sibling(B(8));
        _tree[fork.Hash!] = fork;
        tip = fork.Hash!;
        (ArkivStoreCopy? forOld, ArkivStoreCopy? forNew) = (server.ServedCopy(3), server.ServedCopy(6));
        AwaitWorker(server);

        tip = B(10).Hash!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forOld, Is.SameAs(atFive), "the copy before it is still on the chain");
            Assert.That(forNew, Is.Null, "no copy at 6 or later is on the chain");
            Assert.That(server.ServedCopy(6), Is.SameAs(atTen), "offered again once its branch is followed again");
        }
    }

    [TestCase(false, TestName = "An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(before the install)")]
    [TestCase(true, TestName = "An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(before its publication)")]
    public void An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(bool duringInstall)
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 tip = B(20).Hash!;
        MemDb db = new();
        string node = Path.Combine(_directory, "node");
        using ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip));
        chain.Execute(B(1), commit: true);
        Hash256 nativeTag = NativeTag(chain);
        ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
        if (!duringInstall) tip = sibling.Hash!;

        // During the install, a forkchoice change lands while the local trie is built, after the first check.
        Assert.That(() => chain.InstallStore(B(20).Header, _ =>
        {
            if (duringInstall) tip = sibling.Hash!;
            return Keccak.Compute("trie root");
        }), Throws.InvalidOperationException.With.Message.Contains("is no longer on the chain this node follows"));

        string store = Path.Combine(node, "store");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((1UL, B(1).Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(nativeTag));
            Assert.That(chain.TrieRootOf(B(20).Hash), Is.Null);
            Assert.That(db[InstallKey], Is.Null);
            Assert.That(Directory.Exists(store + ".restore-backup") || Directory.Exists(store + ".restore-staging"), Is.False);
            Assert.That(Directory.Exists(chain.IncomingStoreDirectory), Is.EqualTo(!duringInstall), "refused before it was moved, or moved and removed with the rolled-back swap");
            Assert.That(chain.Execute(B(2), commit: true).StateRoot, Is.EqualTo(B(2).StateRoot!));
        }
    }

    [Test]
    public void A_published_install_is_recorded_until_the_node_finishes_syncing_from_it()
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        MemDb db = new();
        string node = Path.Combine(_directory, "node");
        Hash256 trieRoot = Keccak.Compute("trie root");
        (ulong, Hash256, Hash256) installed = (20UL, B(20).Hash!, trieRoot);
        using (ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree)))
        {
            Assert.That(chain.PublishedInstall, Is.Null, "nothing installed");
            ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
            chain.InstallStore(B(20).Header, _ => trieRoot);
            Assert.That(chain.PublishedInstall, Is.EqualTo(installed));
        }

        // A restart before the node finished syncing from it: the record is read back with the head and the mapping.
        byte[] record = db[InstallKey]!;
        using ArkivChain reopened = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree));
        Assert.That(reopened.PublishedInstall, Is.EqualTo(installed));
        reopened.FinishInstall(B(19).Hash!);
        Assert.That(reopened.PublishedInstall, Is.EqualTo(installed), "another block's finish changes nothing");
        reopened.FinishInstall(B(20).Hash!);
        Assert.That(reopened.PublishedInstall, Is.Null, "finished; as for a store an earlier version installed, which has no record");
        reopened.FinishInstall(B(20).Hash!);
        Assert.That(reopened.PublishedInstall, Is.Null, "a second finish is harmless");

        db[InstallKey] = record;
        reopened.Execute(B(21), commit: true);
        Assert.That(reopened.PublishedInstall, Is.Null, "the head has moved on");
    }

    [Test]
    public void A_restored_store_copy_drops_the_install_record()
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        MemDb db = new();
        using ArkivChain chain = RabdiFixture.OpenChain(Path.Combine(_directory, "node"), db, RabdiFixture.BlockTreeOver(_tree), checkpointInterval: 10);
        ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
        chain.InstallStore(B(20).Header, _ => Keccak.Compute("trie root"));
        for (int n = 21; n <= 40; n++) chain.Execute(B(n), commit: true);
        Assert.That(db[InstallKey], Is.Not.Null);

        Block fork = RabdiFixture.Sibling(B(35));
        _tree[fork.Hash!] = fork;
        chain.Execute(fork, commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((35UL, fork.Hash!)), "restored from the copy at 30");
            Assert.That(db[InstallKey], Is.Null);
        }
    }

    /// <summary>A copy of the store at block <paramref name="number"/>, served by a node that imported blocks 1 to it.</summary>
    private ArkivStoreCopy ServedCopyAt(int number)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using ArkivChain server = RabdiFixture.OpenChain(Path.Combine(_directory, "server"), new MemDb(), tree).FollowedBy(tree, _tree);
        for (int n = 1; n <= number; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, (ulong)number);
        Assert.That((copy.Number, copy.Hash), Is.EqualTo(((ulong)number, B(number).Hash)));
        return copy;
    }

    private static ArkivStoreCopy WaitForCopy(ArkivChain chain, ulong minNumber)
    {
        ArkivStoreCopy? copy = null;
        Assert.That(() => copy = chain.ServedCopy(minNumber), Is.Not.Null.After(60_000, 50));
        AwaitWorker(chain);
        return copy!;
    }

    /// <summary>Waits for the served-copy worker started last.</summary>
    private static void AwaitWorker(ArkivChain chain)
    {
        Task worker = (Task)typeof(ArkivChain).GetField("_copying", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(chain)!;
        Assert.That(worker.Wait(TimeSpan.FromMinutes(1)), Is.True, "the copy worker finished");
    }

    private static Hash256 NativeTag(ArkivChain chain) => new(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));
}
