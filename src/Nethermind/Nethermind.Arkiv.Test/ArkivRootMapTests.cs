// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// The block-to-trie-root map (<see cref="ArkivChain.TrieRootOf"/>): each import or build of a block stages a mapping of
/// its own, so another owner of the same block, refusing or accepting it, neither drops nor persists that mapping, and
/// the one staged last is read; a mapping counts as persisted, and leaves the staged ones, only once its write has
/// succeeded, and overlapping writes leave the value read as written; a mapping owed until settled stays written until
/// an owner owing it accepts it, which writes the mapping in its place, or the last owner owing it discards it. Real
/// Rabdi blocks over a GolemDB store on disk.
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

    // The managed database's key of the record a published install leaves (ArkivChain.PublishedInstall).
    private static readonly byte[] InstallKey = [0x05, (byte)'S'];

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
    /// A mapping staged until settled is written to the database as owed at once. One of two owners owing it dropping it
    /// leaves it owed; the other owner's settlement then removes it, its acceptance replacing it with the written
    /// mapping.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void An_owed_mapping_one_owner_drops_stays_until_the_other_settles(bool accept)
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

    /// <summary>
    /// The first of two owners owing a mapping to accept it writes it and forgets the owed one in the same write, though
    /// the other still owes it: the written mapping is read from then on. The other owner can still settle: accepting
    /// writes its own mapping, discarding leaves the written one.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void An_owed_mapping_one_owner_accepts_is_written_and_the_other_can_still_settle(bool otherAccepts)
    {
        Hash256 hash = B(1).Hash!;
        Hash256 root = Keccak.Compute("a kept build's root"), otherRoot = Keccak.Compute("another kept build's root");
        Hash256 expected = otherAccepts ? otherRoot : root;
        object build = new(), rebuild = new();
        Hash256? owedOnceAccepted, writtenOnceAccepted, live;
        bool accepted, settled;
        using (ArkivChain chain = Open())
        {
            chain.StageRootUntilSettled(hash, root, build);
            chain.StageRootUntilSettled(hash, otherRoot, rebuild);
            accepted = chain.AcceptRoot(hash, build);
            owedOnceAccepted = Stored(OwedRootPrefix, hash);
            writtenOnceAccepted = Stored(RootPrefix, hash);
            settled = otherAccepts ? chain.AcceptRoot(hash, rebuild) : chain.DiscardRoot(hash, rebuild);
            live = chain.TrieRootOf(hash);
        }

        using ArkivChain reopened = Open();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.True);
            Assert.That(owedOnceAccepted, Is.Null, "forgotten by the first acceptance");
            Assert.That(writtenOnceAccepted, Is.EqualTo(root), "written by the first acceptance");
            Assert.That(settled, Is.True, "the other owner can still settle");
            Assert.That(Stored(OwedRootPrefix, hash), Is.Null, "nothing is left owed");
            Assert.That(Stored(RootPrefix, hash), Is.EqualTo(expected));
            Assert.That(live, Is.EqualTo(expected), "read live");
            Assert.That(reopened.TrieRootOf(hash), Is.EqualTo(expected), "read once reopened");
        }
    }

    /// <summary>
    /// An owed mapping read after a restart is not cached as persisted: a renewed owner can replace and then discard it,
    /// leaving neither the owed mapping nor a stale cached answer.
    /// </summary>
    [Test]
    public void A_restarted_owed_mapping_is_removed_after_a_renewed_owner_discards_it()
    {
        Hash256 hash = B(1).Hash!;
        Hash256 root = Keccak.Compute("the first owed root");
        using (ArkivChain chain = Open())
        {
            chain.StageRootUntilSettled(hash, root, new object());
        }

        using ArkivChain reopened = Open();
        Hash256? readAfterRestart = reopened.TrieRootOf(hash);
        Hash256 renewedRoot = Keccak.Compute("the renewed owed root");
        object renewedOwner = new();
        reopened.StageRootUntilSettled(hash, renewedRoot, renewedOwner);
        Hash256? readWhileRenewed = reopened.TrieRootOf(hash);
        bool discarded = reopened.DiscardRoot(hash, renewedOwner);
        Hash256? readAfterDiscard = reopened.TrieRootOf(hash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(readAfterRestart, Is.EqualTo(root), "the owed mapping is readable after restart");
            Assert.That(readWhileRenewed, Is.EqualTo(renewedRoot), "the renewed staged mapping takes precedence");
            Assert.That(discarded, Is.True);
            Assert.That(Stored(OwedRootPrefix, hash), Is.Null, "the renewed owner removed the owed mapping");
            Assert.That(readAfterDiscard, Is.Null, "the discarded mapping is not returned from a stale cache");
        }
    }

    /// <summary>
    /// Two writes of one block's mapping that overlap leave the value read live the one written, which a chain reopened
    /// afterwards reads too: a second owner's acceptance that comes while a first owner's acceptance is writing its
    /// mapping, or while a lookup is filling the cache from the database, lands after it.
    /// </summary>
    [TestCase("acceptance")]
    [TestCase("lookup")]
    public async Task Overlapping_writes_of_a_mapping_leave_the_value_read_as_written(string first)
    {
        Hash256 hash = B(1).Hash!;
        Hash256 earlier = Keccak.Compute("the earlier root"), later = Keccak.Compute("the later root");
        object firstOwner = new(), secondOwner = new();
        if (first == "lookup")
        {
            using ArkivChain writer = Open();
            writer.MapRoot(hash, earlier);
        }

        Hash256? live, written;
        bool firstDone, secondDone;
        using (ArkivChain chain = Open())
        {
            using ManualResetEventSlim paused = new(), resume = new();
            void Pause()
            {
                paused.Set();
                resume.Wait(TimeSpan.FromSeconds(30));
            }

            Task<bool> firstCall;
            if (first == "acceptance")
            {
                chain.StageRoot(hash, earlier, firstOwner);
                _db.InsideNextRootWrite(Pause);
                firstCall = Task.Run(() => chain.AcceptRoot(hash, firstOwner));
            }
            else
            {
                _db.InsideNextRootRead(Pause);
                firstCall = Task.Run(() => chain.TrieRootOf(hash) == earlier);
            }
            Assert.That(paused.Wait(TimeSpan.FromSeconds(30)), Is.True, "the first call reached the database");

            Task<bool> second = Task.Run(() =>
            {
                chain.StageRoot(hash, later, secondOwner);
                return chain.AcceptRoot(hash, secondOwner);
            });
            // Time for the second acceptance to finish, unless it waits for the first call.
            second.Wait(TimeSpan.FromSeconds(1));
            resume.Set();
            firstDone = await firstCall;
            secondDone = await second;
            live = chain.TrieRootOf(hash);
            written = _db.Get(RootKey(hash)) is { } stored ? new Hash256(stored) : null;
        }

        using ArkivChain reopened = Open();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstDone, Is.True, "the first call");
            Assert.That(secondDone, Is.True, "the second acceptance");
            Assert.That(written, Is.EqualTo(later), "the acceptance that came second wrote last");
            Assert.That(live, Is.EqualTo(written), "read live as written");
            Assert.That(reopened.TrieRootOf(hash), Is.EqualTo(written));
        }
    }

    /// <summary>
    /// A store installed from a peer's copy stays recorded as installed (<see cref="ArkivChain.PublishedInstall"/>) while
    /// another mapping of its block is staged and no persisted one is cached, as on a chain opened again: the install is
    /// checked against the mapping written with it.
    /// </summary>
    [Test]
    public void An_install_stays_recorded_while_another_mapping_of_its_block_is_staged()
    {
        Hash256 root = Keccak.Compute("the installed block's root");
        using (ArkivChain chain = Open())
        {
            using ArkivImport import = chain.BeginImport(B(1), commit: true);
            import.MapRoot(B(1).Hash!, root);
            import.Accept();
        }
        // What an install publishes beside the head and the block's mapping: the block's number, hash and trie root.
        byte[] install = new byte[sizeof(ulong) + 2 * Hash256.Size];
        BinaryPrimitives.WriteUInt64BigEndian(install, 1);
        B(1).Hash!.Bytes.CopyTo(install.AsSpan(sizeof(ulong)));
        root.Bytes.CopyTo(install.AsSpan(sizeof(ulong) + Hash256.Size));
        _db.Set(InstallKey, install);

        using ArkivChain reopened = Open();
        reopened.StageRoot(B(1).Hash!, Keccak.Compute("another root"), new object());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.PublishedInstall?.Hash, Is.EqualTo(B(1).Hash));
            Assert.That(reopened.PublishedInstall?.TrieRoot, Is.EqualTo(root));
        }
    }

    private static byte[] RootKey(Hash256 blockHash) => [RootPrefix, .. blockHash.Bytes];

    private Hash256? Stored(byte prefix, Hash256 blockHash)
    {
        byte[] key = [prefix, .. blockHash.Bytes];
        return _db.Get(key) is { } stored ? new Hash256(stored) : null;
    }

    /// <summary>
    /// A database that can fail the next write of a root mapping, as a storage error would, or stop inside the next write
    /// or read of one, or as the next sync of its write-ahead log starts, until a test lets it go on.
    /// </summary>
    internal sealed class RootWriteFailingDb : MemDb
    {
        private Action? _insideNextRootWrite;
        private Action? _insideNextRootRead;
        private Action? _insideNextWalSync;

        public bool FailNextRootWrite { get; set; }

        /// <summary>Runs <paramref name="action"/> once, inside the next write of a root mapping, after the value is written.</summary>
        public void InsideNextRootWrite(Action action) => Volatile.Write(ref _insideNextRootWrite, action);

        /// <summary>Runs <paramref name="action"/> once, inside the next read of a root mapping, after the value is read.</summary>
        public void InsideNextRootRead(Action action) => Volatile.Write(ref _insideNextRootRead, action);

        /// <summary>Runs <paramref name="action"/> once, as the next sync of the write-ahead log starts.</summary>
        public void InsideNextWalSync(Action action) => Volatile.Write(ref _insideNextWalSync, action);

        public override void Flush(bool onlyWal = false)
        {
            if (onlyWal) Interlocked.Exchange(ref _insideNextWalSync, null)?.Invoke();
            base.Flush(onlyWal);
        }

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (FailNextRootWrite && IsRootKey(key))
            {
                FailNextRootWrite = false;
                throw new IOException("injected failure of a root mapping write");
            }
            base.Set(key, value, flags);
            if (IsRootKey(key)) Interlocked.Exchange(ref _insideNextRootWrite, null)?.Invoke();
        }

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            byte[]? value = base.Get(key, flags);
            if (IsRootKey(key)) Interlocked.Exchange(ref _insideNextRootRead, null)?.Invoke();
            return value;
        }

        private static bool IsRootKey(ReadOnlySpan<byte> key) => key.Length == 1 + Hash256.Size && key[0] == RootPrefix;
    }
}
