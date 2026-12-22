// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>The block-to-trie-root map: a mapping counts as persisted, and leaves the staged ones, only once its write has succeeded.</summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivRootMapTests : RabdiTestBase
{
    private const byte RootPrefix = 0x02;

    private RootWriteFailingDb _db = null!;

    [SetUp]
    public void SetUp() => _db = new RootWriteFailingDb();

    private ArkivChain Open() => OpenNode(_db);

    /// <summary>The block is adopted before the write fails, and not a second time.</summary>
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

    [Test]
    public void A_refused_run_of_a_block_does_not_take_the_root_another_run_accepts()
    {
        Hash256 root = Keccak.Compute("trie root");
        using ArkivChain chain = Open();
        using ArkivImport accepted = chain.BeginImport(B(1), commit: true);
        accepted.MapRoot(B(1).Hash!, root);
        using (ArkivImport refused = chain.BeginImport(B(1), commit: true)) refused.MapRoot(B(1).Hash!, root);

        accepted.Accept();

        Assert.That(chain.TrieRootOf(B(1).Hash), Is.EqualTo(root));
    }

    [Test]
    public void A_mapping_whose_write_failed_is_not_read()
    {
        using ArkivChain chain = Open();
        _db.FailNextRootWrite = true;

        Assert.Throws<IOException>(() => chain.MapRoot(B(1).Hash!, Keccak.Compute("trie root")));
        Assert.That(chain.TrieRootOf(B(1).Hash), Is.Null);
    }

    /// <summary>An acceptance that comes while an earlier one writes its mapping, or while a lookup fills the cache from the database, lands after it.</summary>
    [TestCase("acceptance")]
    [TestCase("lookup")]
    public async Task Overlapping_writes_of_a_mapping_leave_the_value_read_as_written(string first)
    {
        Hash256 hash = B(1).Hash!;
        Hash256 earlier = Keccak.Compute("the earlier root"), later = Keccak.Compute("the later root");
        if (first == "lookup")
        {
            using ArkivChain writer = Open();
            writer.MapRoot(hash, earlier);
        }

        Hash256? live, written;
        using (ArkivChain chain = Open())
        {
            using ManualResetEventSlim paused = new(), resume = new();
            void Pause()
            {
                paused.Set();
                resume.Wait(TimeSpan.FromSeconds(30));
            }

            Task firstCall;
            if (first == "acceptance")
            {
                _db.InsideNextRootWrite(Pause);
                firstCall = Task.Run(() => chain.MapRoot(hash, earlier));
            }
            else
            {
                _db.InsideNextRootRead(Pause);
                firstCall = Task.Run(() => Assert.That(chain.TrieRootOf(hash), Is.EqualTo(earlier)));
            }
            Assert.That(paused.Wait(TimeSpan.FromSeconds(30)), Is.True, "the first call reached the database");

            Task second = Task.Run(() => chain.MapRoot(hash, later));
            // Time for the second acceptance to finish, unless it waits for the first call.
            second.Wait(TimeSpan.FromSeconds(1));
            resume.Set();
            await firstCall;
            await second;
            live = chain.TrieRootOf(hash);
            written = _db.Get(RootKey(hash)) is { } stored ? new Hash256(stored) : null;
        }

        using ArkivChain reopened = Open();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Is.EqualTo(later), "the acceptance that came second wrote last");
            Assert.That(live, Is.EqualTo(written), "read live as written");
            Assert.That(reopened.TrieRootOf(hash), Is.EqualTo(written));
        }
    }

    private static byte[] RootKey(Hash256 blockHash) => [RootPrefix, .. blockHash.Bytes];

    /// <summary>Can fail the next write of a root mapping, or run a step inside the next write or read of one or as the next WAL sync starts.</summary>
    internal sealed class RootWriteFailingDb : MemDb
    {
        private Action? _insideNextRootWrite;
        private Action? _insideNextRootRead;
        private Action? _insideNextWalSync;

        public bool FailNextRootWrite { get; set; }

        public void InsideNextRootWrite(Action action) => Volatile.Write(ref _insideNextRootWrite, action);

        public void InsideNextRootRead(Action action) => Volatile.Write(ref _insideNextRootRead, action);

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
