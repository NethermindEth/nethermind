// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// The state files a node makes for peers (<see cref="ArkivChain.ServedState"/>), on real Rabdi blocks: when one is made,
/// which block it is of, and that blocks are imported meanwhile.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivServingTests
{
    private string _directory = null!;
    private string _store = null!;
    private Dictionary<Hash256, Block> _tree = null!;
    private Hash256? _tip;
    private readonly ManualClock _clock = new();
    private Action? _onSpaceCheck;
    private long? _space = long.MaxValue;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-serving-tests-" + Guid.NewGuid().ToString("N"));
        _tree = RabdiFixture.Blocks.ToDictionary(b => b.Hash!);
        (_tip, _onSpaceCheck, _space) = (null, null, long.MaxValue);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    /// <summary>A serving node at block <paramref name="number"/>, whose followed chain ends at <see cref="_tip"/> or, while that is null, at its head.</summary>
    private ArkivChain NodeAt(int number, bool serve = true, ulong checkpointInterval = 0, IDb? db = null)
    {
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval);
        config.ServeState = serve;
        ArkivChain? chain = null;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => _tip ?? chain?.Head.Hash);
        chain = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, db ?? new MemDb(), tree, availableSpace: _ =>
        {
            _onSpaceCheck?.Invoke();
            return _space;
        }, servingClock: _clock);
        _store = chain.StoreDirectory;
        while (chain.Head.Number < (ulong)number) chain.Execute(B((int)chain.Head.Number + 1), commit: true);
        return chain;
    }

    /// <summary>What a peer gets that asks for <paramref name="minNumber"/> and, told there is nothing yet, asks again once the file is made.</summary>
    private static ArkivServedState? Asked(ArkivChain chain, ulong minNumber)
    {
        if (chain.ServedState(minNumber) is { } ready) return ready;
        Assert.That(chain.Serving.Wait(TimeSpan.FromMinutes(1)), Is.True, "the state file is made");
        return chain.ServedState(minNumber);
    }

    private string[] ServedFiles() => new DirectoryInfo(_store + ".served").GetFileSystemInfos().Select(static f => f.Name).Order().ToArray();

    private static string NameOf(Block block) => $"{block.Number:D12}-{block.Hash}";

    [Test]
    public void One_state_file_is_made_per_interval_whatever_peers_ask_and_the_two_newest_are_served()
    {
        using ArkivChain chain = NodeAt(5);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.ServedState(6), Is.Null, "past the head");
            Assert.That(chain.Serving, Is.SameAs(Task.CompletedTask), "which starts nothing, and does not count");
        }
        ArkivServedState atFive = Asked(chain, 3)!;
        Assert.That((atFive.Number, atFive.Hash, atFive.Bytes), Is.EqualTo((5UL, B(5).Hash!, new FileInfo(atFive.File).Length)));

        chain.Execute(B(6), commit: true);
        _clock.Advance(ArkivChain.ServedStateInterval - TimeSpan.FromSeconds(1));
        Task last = chain.Serving;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.ServedState(6), Is.Null, "too soon after the last");
            Assert.That(chain.Serving, Is.SameAs(last));
            Assert.That(chain.ServedState(5), Is.SameAs(atFive), "what is there is served at once");
        }

        _clock.Advance(TimeSpan.FromSeconds(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Asked(chain, 6)!.Number, Is.EqualTo(6UL));
            Assert.That(ServedFiles(), Is.EqualTo(new[] { NameOf(B(5)), NameOf(B(6)) }));
        }

        chain.Execute(B(7), commit: true);
        _clock.Advance(ArkivChain.ServedStateInterval);
        Assert.That(Asked(chain, 7)!.Number, Is.EqualTo(7UL));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServedFiles(), Is.EqualTo(new[] { NameOf(B(6)), NameOf(B(7)) }), "the third takes the place of the oldest");
            Assert.That(chain.ReadServedState(B(5).Hash!, 0, 1), Is.Empty);
        }
    }

    /// <summary>The first pass of the copy waits for no block and holds none up: it runs to its end while the execution lock is held elsewhere.</summary>
    [Test]
    public void Blocks_are_imported_while_a_state_file_is_made()
    {
        using ArkivChain chain = NodeAt(5);
        object executionLock = chain.ExecutionLock();
        using ManualResetEventSlim aboutToCopy = new(), importing = new();
        _onSpaceCheck = () =>
        {
            aboutToCopy.Set();
            importing.Wait(TimeSpan.FromMinutes(1));
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.ServedState(5), Is.Null);
            Assert.That(aboutToCopy.Wait(TimeSpan.FromMinutes(1)), Is.True);
        }

        string source = Path.Combine(_store, "mdbx.dat"), copy = Path.Combine(_store + ".served", "database", "mdbx.dat");
        Assert.That(Monitor.TryEnter(executionLock, TimeSpan.FromSeconds(30)), Is.True, "the copy starts without the lock");
        try
        {
            importing.Set();
            Assert.That(() => File.Exists(copy) ? new FileInfo(copy).Length : 0, Is.EqualTo(new FileInfo(source).Length).After(30_000, 10));
            chain.Execute(B(6), commit: true);
        }
        finally
        {
            Monitor.Exit(executionLock);
        }
        Assert.That(chain.Serving.Wait(TimeSpan.FromMinutes(1)), Is.True);
        ArkivServedState served = chain.ServedState(5)!;
        Assert.That((served.Number, served.Hash), Is.EqualTo((6UL, B(6).Hash!)), "the block the store held when the copy was completed");
    }

    /// <summary>However blocks and state files fall together, a file is the state of the block it is served as: a store built from it has that block's root.</summary>
    [Test]
    public void State_files_made_while_blocks_commit_are_the_state_of_their_block()
    {
        using ArkivChain chain = NodeAt(1);
        using ArkivChain joiner = RabdiFixture.OpenChain(Path.Combine(_directory, "joiner"), new MemDb(), RabdiFixture.BlockTreeOver(_tree));
        // A file for each hundred blocks at least, the next one started as they go on.
        using SemaphoreSlim next = new(1);
        Task import = Task.Run(() =>
        {
            for (int n = 2; n <= 700; n++)
            {
                if (n % 100 == 0) Assert.That(next.Wait(TimeSpan.FromMinutes(1)), Is.True, "no state file was made");
                chain.Execute(B(n), commit: true);
            }
        });
        List<ulong> made = [];
        while (!import.IsCompleted)
        {
            if (Asked(chain, made.Count == 0 ? 1 : made[^1] + 1) is not { } served) continue;
            _clock.Advance(ArkivChain.ServedStateInterval);
            joiner.PrepareIncoming();
            File.Copy(served.File, joiner.IncomingStateFile);
            Assert.That(() => joiner.ImportState(B((int)served.Number).Header, new ArkivNativeControl()), Throws.Nothing, $"block {served.Number}");
            made.Add(served.Number);
            next.Release();
        }
        import.GetAwaiter().GetResult();
        Assert.That(made, Has.Count.GreaterThan(5).And.Ordered.And.Unique);
    }

    [Test]
    public void A_state_is_offered_only_while_its_block_is_on_the_followed_chain()
    {
        using ArkivChain chain = NodeAt(5);
        ArkivServedState atFive = Asked(chain, 5)!;
        Block sibling = RabdiFixture.Sibling(B(5));
        _tree[sibling.Hash!] = sibling;

        _tip = sibling.Hash;
        Assert.That(chain.ServedState(5), Is.Null);
        _tip = B(8).Hash;
        Assert.That(chain.ServedState(5), Is.SameAs(atFive));
    }

    /// <summary>
    /// A block that changes nothing commits nothing: the store's files still hold the block before, so a file is of that
    /// block, and a request for a later one gets none and leaves the next request free to start one.
    /// </summary>
    [Test]
    public void After_a_block_that_changed_nothing_the_state_is_served_as_the_block_the_files_hold()
    {
        using ArkivChain chain = NodeAt(5);
        Block empty = RabdiFixture.EmptyAfter(B(5));
        _tree[empty.Hash!] = empty;
        chain.Execute(empty, commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((6UL, empty.Hash!)));
            Assert.That(Asked(chain, 6), Is.Null, "nothing at block 6");
        }
        chain.Serving.Wait();
        Assert.That(Directory.Exists(_store + ".served"), Is.False, "no file is made that would not answer the request");
        ArkivServedState? atFive = Asked(chain, 5);
        Assert.That((atFive?.Number, atFive?.Hash), Is.EqualTo((5UL, B(5).Hash)), "and those requests did not count");
    }

    [Test]
    public void A_state_file_that_cannot_be_made_leaves_nothing_behind_and_is_tried_after_the_interval()
    {
        using ArkivChain chain = NodeAt(5);
        _space = 2 * new FileInfo(Path.Combine(_store, "mdbx.dat")).Length - 1;
        Assert.That(Asked(chain, 5), Is.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServedFiles(), Is.Empty);
            Assert.That(Asked(chain, 5), Is.Null, "it counted");
        }

        _space++;
        _clock.Advance(ArkivChain.ServedStateInterval);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Asked(chain, 5)?.Number, Is.EqualTo(5UL));
            Assert.That(ServedFiles(), Is.EqualTo(new[] { NameOf(B(5)) }), "without the copy it was made from");
        }
    }

    [Test]
    public void A_node_that_does_not_serve_makes_no_state_file()
    {
        using ArkivChain chain = NodeAt(5, serve: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.ServedState(1), Is.Null);
            Assert.That(chain.Serving, Is.SameAs(Task.CompletedTask));
        }
    }

    [Test]
    public void A_start_removes_served_files_unfinished_copies_and_downloads_but_no_checkpoint()
    {
        MemDb db = new();
        using (ArkivChain chain = NodeAt(4, checkpointInterval: 5, db: db)) chain.ExecuteAndCopy(B(5));
        string[] leftovers =
        [
            Path.Combine(_store + ".served", "000000000003-0x00"),
            Path.Combine(_store + ".served", "database", "mdbx.dat"),
            Path.Combine(_store + ".incoming", "state"),
            Path.Combine(_store + ".checkpoints", "next.partial", "mdbx.dat"),
            Path.Combine(_store + ".checkpoints", $"{NameOf(B(3))}.partial", "mdbx.dat"),
        ];
        foreach (string leftover in leftovers)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
            File.WriteAllBytes(leftover, [1]);
        }

        using ArkivChain reopened = NodeAt(5, checkpointInterval: 5, db: db);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(leftovers.Where(File.Exists), Is.Empty);
            Assert.That(Directory.GetFileSystemEntries(_store + ".checkpoints").Select(Path.GetFileName), Is.EqualTo(new[] { NameOf(B(5)) }));
        }
    }

    /// <summary>Every range of the file a peer asks for, and nothing outside it or of a block that is not served.</summary>
    [Test]
    public void Chunks_are_read_only_within_the_file()
    {
        using ArkivChain chain = NodeAt(5);
        ArkivServedState served = Asked(chain, 5)!;
        byte[] file = File.ReadAllBytes(served.File);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.ReadServedState(served.Hash, 0, 16), Is.EqualTo(file[..16]));
            Assert.That(chain.ReadServedState(served.Hash, 5, 16), Is.EqualTo(file[5..21]));
            Assert.That(chain.ReadServedState(served.Hash, served.Bytes - 3, 16), Is.EqualTo(file[^3..]));
            Assert.That(chain.ReadServedState(served.Hash, served.Bytes, 16), Is.Empty);
            Assert.That(chain.ReadServedState(served.Hash, long.MaxValue, int.MaxValue), Is.Empty);
            Assert.That(chain.ReadServedState(served.Hash, -1, 16), Is.Empty);
            Assert.That(chain.ReadServedState(served.Hash, 0, -1), Is.Empty);
            Assert.That(chain.ReadServedState(B(4).Hash!, 0, 16), Is.Empty);
        }
    }
}
