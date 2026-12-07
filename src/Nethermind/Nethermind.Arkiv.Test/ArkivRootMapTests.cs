// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// The block-to-trie-root map (<see cref="ArkivChain.TrieRootOf"/>): each import or build of a block stages a mapping of
/// its own, so another owner of the same block, refusing or accepting it, neither drops nor persists that mapping, and
/// the one staged last is read; a mapping counts as persisted, and leaves the staged ones, only once its write has
/// succeeded; a mapping owed until settled stays written until the last owner owing it settles it. Real Rabdi blocks
/// over a GolemDB store on disk.
/// The managed database is in memory and outlives each chain: "reopened" here is a new chain over the same database,
/// which reads only what was written to it.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivRootMapTests
{
    private const byte RootPrefix = 0x02;
    // The managed database's prefix of a mapping owed until settled (ArkivChain.StageRootUntilSettled).
    private const byte OwedRootPrefix = 0x06;

    private string _directory = null!;
    private RootWriteFailingDb _db = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-root-map-tests-" + Guid.NewGuid().ToString("N"));
        _db = new RootWriteFailingDb();
        _tree = [];
        foreach (Block block in RabdiFixture.Blocks) _tree[block.Hash!] = block;
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private ArkivChain Open() => RabdiFixture.OpenChain(_directory, _db, RabdiFixture.BlockTreeOver(_tree));

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    /// <summary>
    /// An import that is accepted persists its own mapping though another owner of the block staged one of the block
    /// too and dropped it before the acceptance: a read-only import of it refused, or a mapping staged through the
    /// members without an owner (as a build kept by the testing namespace staged one) discarded.
    /// </summary>
    [TestCase("refused import")]
    [TestCase("discarded stage")]
    public void An_accepted_import_persists_its_mapping_though_another_owner_dropped_one(string other)
    {
        Hash256 root = Keccak.Compute("the import's root");
        Hash256 otherRoot = Keccak.Compute("the other owner's root");
        using (ArkivChain chain = Open())
        {
            using ArkivImport accepted = chain.BeginImport(B(1), commit: true);
            accepted.MapRoot(B(1).Hash!, root);
            if (other == "refused import")
            {
                using ArkivImport refused = chain.BeginImport(B(1), commit: false);
                refused.MapRoot(B(1).Hash!, otherRoot);
            }
            else
            {
                chain.StageRoot(B(1).Hash!, otherRoot);
                Assert.That(chain.DiscardRoot(B(1).Hash!), Is.True);
            }

            Assert.That(chain.TrieRootOf(B(1).Hash), Is.EqualTo(root), "the import's own mapping is still staged");
            accepted.Accept();
        }

        using ArkivChain reopened = Open();
        Assert.That(reopened.TrieRootOf(B(1).Hash), Is.EqualTo(root));
    }

    /// <summary>
    /// A mapping staged without an owner (as a build kept by the testing namespace staged one) is persisted by its
    /// acceptance though an import of the same block, which staged a mapping of its own, was refused in between.
    /// </summary>
    [Test]
    public void A_staged_mapping_is_persisted_though_an_import_of_the_block_was_refused()
    {
        Hash256 root = Keccak.Compute("the build's root");
        using (ArkivChain chain = Open())
        {
            chain.StageRoot(B(1).Hash!, root);
            using (ArkivImport refused = chain.BeginImport(B(1), commit: true))
            {
                refused.MapRoot(B(1).Hash!, Keccak.Compute("the import's root"));
            }

            Assert.That(chain.AcceptRoot(B(1).Hash!), Is.True, "the build's mapping was still staged");
        }

        using ArkivChain reopened = Open();
        Assert.That(reopened.TrieRootOf(B(1).Hash), Is.EqualTo(root));
    }

    /// <summary>
    /// An import whose root mapping failed to be written, after its block was adopted, writes it when accepted again:
    /// the block is not adopted a second time, the mapping stays readable in between, and a chain reopened afterwards
    /// reads it.
    /// </summary>
    [Test]
    public void An_import_whose_root_write_failed_writes_it_when_accepted_again()
    {
        Hash256 root = Keccak.Compute("trie root");
        using (ArkivChain chain = Open())
        {
            using ArkivImport import = chain.BeginImport(B(1), commit: true);
            import.MapRoot(B(1).Hash!, root);
            _db.FailNextRootWrite = true;

            Assert.Throws<IOException>(import.Accept);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Head.Hash, Is.EqualTo(B(1).Hash), "adopted before the write failed");
                Assert.That(chain.TrieRootOf(B(1).Hash), Is.EqualTo(root), "still staged");
                Assert.That(_db.Get(RootKey(B(1).Hash!)), Is.Null, "not written");
            }

            import.Accept();
            Assert.That(chain.Head.Hash, Is.EqualTo(B(1).Hash));
        }

        using ArkivChain reopened = Open();
        Assert.That(reopened.TrieRootOf(B(1).Hash), Is.EqualTo(root));
    }

    /// <summary>A mapping whose write failed is not read back as if it had been written.</summary>
    [Test]
    public void A_mapping_whose_write_failed_is_not_read()
    {
        using ArkivChain chain = Open();
        _db.FailNextRootWrite = true;

        Assert.Throws<IOException>(() => chain.MapRoot(B(1).Hash!, Keccak.Compute("trie root")));
        Assert.That(chain.TrieRootOf(B(1).Hash), Is.Null);
    }

    /// <summary>
    /// The mapping staged last is the one read: an owner that stages its block again, after another owner staged it,
    /// makes its new mapping the one read; once it drops that, the other owner's is read again.
    /// </summary>
    [Test]
    public void A_mapping_staged_again_is_the_one_read()
    {
        Hash256 hash = B(1).Hash!;
        Hash256 first = Keccak.Compute("first"), other = Keccak.Compute("another owner's"), again = Keccak.Compute("staged again");
        object owner = new(), otherOwner = new();
        using ArkivChain chain = Open();
        chain.StageRoot(hash, first, owner);
        chain.StageRoot(hash, other, otherOwner);
        chain.StageRoot(hash, again, owner);

        Hash256? read = chain.TrieRootOf(hash);
        bool dropped = chain.DiscardRoot(hash, owner);
        Hash256? readOnceDropped = chain.TrieRootOf(hash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(read, Is.EqualTo(again), "staged last");
            Assert.That(dropped, Is.True);
            Assert.That(readOnceDropped, Is.EqualTo(other), "the other owner's, once the one staged last is dropped");
        }
    }

    /// <summary>
    /// A mapping staged until settled is written to the database as owed at once, and stays there while any owner that
    /// staged it so has not settled it: the last owner dropping it removes it, the last owner accepting it replaces it
    /// with the written mapping.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void An_owed_mapping_stays_until_the_last_owner_owing_it_settles(bool accept)
    {
        Hash256 hash = B(1).Hash!;
        Hash256 root = Keccak.Compute("a kept build's root");
        object build = new(), rebuild = new();
        using ArkivChain chain = Open();
        chain.StageRootUntilSettled(hash, root, build);
        chain.StageRootUntilSettled(hash, root, rebuild);
        Hash256? owedOnceStaged = Stored(OwedRootPrefix, hash);
        bool dropped = chain.DiscardRoot(hash, build);
        Hash256? owedOnceOneDropped = Stored(OwedRootPrefix, hash);
        bool settled = accept ? chain.AcceptRoot(hash, rebuild) : chain.DiscardRoot(hash, rebuild);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(owedOnceStaged, Is.EqualTo(root), "owed once staged");
            Assert.That(dropped, Is.True);
            Assert.That(owedOnceOneDropped, Is.EqualTo(root), "still owed by the other owner");
            Assert.That(settled, Is.True);
            Assert.That(Stored(OwedRootPrefix, hash), Is.Null, "nothing is left owed");
            Assert.That(Stored(RootPrefix, hash), accept ? Is.EqualTo(root) : Is.Null);
        }
    }

    private static byte[] RootKey(Hash256 blockHash) => [RootPrefix, .. blockHash.Bytes];

    private Hash256? Stored(byte prefix, Hash256 blockHash)
    {
        byte[] key = [prefix, .. blockHash.Bytes];
        return _db.Get(key) is { } stored ? new Hash256(stored) : null;
    }

    /// <summary>A database that can fail the next write of a root mapping, as a storage error would.</summary>
    internal sealed class RootWriteFailingDb : MemDb
    {
        public bool FailNextRootWrite { get; set; }

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (FailNextRootWrite && IsRootKey(key))
            {
                FailNextRootWrite = false;
                throw new IOException("injected failure of a root mapping write");
            }
            base.Set(key, value, flags);
        }

        private static bool IsRootKey(ReadOnlySpan<byte> key) => key.Length == 1 + Hash256.Size && key[0] == RootPrefix;
    }
}
