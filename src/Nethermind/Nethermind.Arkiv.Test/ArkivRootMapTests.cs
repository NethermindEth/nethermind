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
/// its own, so another owner of the same block, refusing or accepting it, neither drops nor persists that mapping; and a
/// mapping counts as persisted, and leaves the staged ones, only once its write has succeeded. Real Rabdi blocks over a
/// GolemDB store on disk. The managed database is in memory and outlives each chain: "reopened" here is a new chain over
/// the same database, which reads only what was written to it.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivRootMapTests
{
    private const byte RootPrefix = 0x02;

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

    private static byte[] RootKey(Hash256 blockHash) => [RootPrefix, .. blockHash.Bytes];

    /// <summary>A database that can fail the next write of a root mapping, as a storage error would.</summary>
    private sealed class RootWriteFailingDb : MemDb
    {
        public bool FailNextRootWrite { get; set; }

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (FailNextRootWrite && key.Length == 1 + Hash256.Size && key[0] == RootPrefix)
            {
                FailNextRootWrite = false;
                throw new IOException("injected failure of a root mapping write");
            }
            base.Set(key, value, flags);
        }
    }
}
