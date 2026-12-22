// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.JsonRpc;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary><see cref="ArkivChain"/>'s store copies: which are kept for reorgs, and the restores that swap one in, with their journal and backup.</summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivChainCopyTests : RabdiTestBase
{
    [Test]
    public void A_leftover_restore_backup_refuses_a_restore_before_any_copy_is_staged()
    {
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork) = ImportWithTwoCopies(new MemDb(), availableSpace: probe.Probe);
        using (chain)
        {
            string backup = chain.StoreDirectory + ".restore-backup";
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(backup).FullName, "kept"), "operator");
            int calls = probe.Calls;

            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.Contains("restore backup already exists"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(probe.Calls, Is.EqualTo(calls), "no copy was checked, staged or validated");
                AssertHead(chain, B(120));
                Assert.That(File.ReadAllText(Path.Combine(backup, "kept")), Is.EqualTo("operator"));
                Assert.That(Directory.Exists(chain.StoreDirectory + ".restore-staging"), Is.False);
            }
        }
    }

    [Test]
    public void A_restore_whose_journal_write_fails_is_undone_by_its_journal_and_can_be_retried()
    {
        WalFaultingDb db = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork) = ImportWithTwoCopies(db, availableSpace: probe.Probe);
        using (chain)
        {
            // The first WAL sync after the copy's space check is the journal's: written, but not known to be durable.
            probe.OnProbe = () => db.FailNextWal = true;
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected WAL failure"));
            probe.OnProbe = null;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(db[RestoreJournalKey], Is.Null);
                Assert.That(Directory.Exists(chain.StoreDirectory + ".restore-staging"), Is.False);
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)));
            }
            Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!), "retried in the same process");
        }
    }

    [Test]
    public void A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import([Values("reopen", "recovery")] string failing)
    {
        HookLogger logger = new();
        MemDb db = new();
        (ArkivChain chain, Block fork) = ImportWithTwoCopies(db, logs: logger.Manager);
        string staging = chain.StoreDirectory + ".restore-staging";
        bool faulty = true;
        // The store fails to open as the swap reopens it, and the rollback fails too: in its own reopen, or in its
        // recovery, which a directory left at the staging's name refuses.
        logger.OnInfo = text =>
        {
            if (!faulty || !text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
            if (failing == "recovery") Directory.CreateDirectory(staging);
            throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
            string cause = failing == "reopen" ? "injected open failure" : "has both an installed candidate and a staging directory";
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains(cause),
                "tried again while the fault lasts, with an error that names the failed rollback");

            // The next import then puts the old store back, reopens it, and restores the copy again.
            faulty = false;
            if (failing == "recovery") Directory.Delete(staging, recursive: true);
            Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            using (Assert.EnterMultipleScope())
            {
                AssertHead(chain, fork);
                Assert.That(db[RestoreJournalKey], Is.Null);
                Assert.That(Directory.Exists(staging) || Directory.Exists(chain.StoreDirectory + ".restore-backup"), Is.False);
            }
        }
    }

    private const string ACall = "a call", ARegisteredRead = "a registered read", TheServingWorker = "the serving worker",
        AnAcceptance = "a block's acceptance", ABuildsPreparation = "a build's preparation", APurgeKeyQuery = "a purge-key query",
        ABuildSession = "a build session", AnInstall = "an install";

    /// <summary>An install refuses past the reopen, as the store is past genesis.</summary>
    [TestCase(ACall)]
    [TestCase(ARegisteredRead)]
    [TestCase(TheServingWorker)]
    [TestCase(AnAcceptance)]
    [TestCase(ABuildsPreparation)]
    [TestCase(APurgeKeyQuery)]
    [TestCase(ABuildSession)]
    [TestCase(AnInstall)]
    public void A_rollback_that_fails_after_a_failed_swap_is_tried_again_by_the_first_operation_that_needs_the_store(string first)
    {
        MemDb db = new();
        using ClosedBySwap closed = CloseBySwap(db);
        ArkivChain chain = closed.Chain;
        closed.Fault = null;

        switch (first)
        {
            case ACall or ARegisteredRead: closed.Read(first); break;
            case TheServingWorker:
                _ = chain.ServedState(120);
                chain.Serving.Wait();
                break;
            case AnAcceptance: chain.AcceptImport(B(121)); break;
            case ABuildsPreparation: chain.PrepareBuild(B(121).Header); break;
            case APurgeKeyQuery: _ = chain.PurgeKeys(121); break;
            case ABuildSession: chain.OpenBuildSession(B(121).Header).Dispose(); break;
            case AnInstall:
                Assert.That(chain.InstallState(B(120).Header, Keccak.Zero), Is.False);
                break;
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Handle, Is.Not.Zero, "reopened by the operation");
            Assert.That(chain.Head.Number, Is.EqualTo(first == AnAcceptance ? 121UL : 120UL));
            Assert.That(db[RestoreJournalKey], Is.Null);
        }
    }

    private const string ClosedSinceAFailedSwap = "Arkiv: the store has been closed since a failed swap could not be rolled back";

    private const string Paused = "reads for requests and the serving worker can try it again on their next use once 5 s have passed since that try";

    private static readonly string[] ReadsForRequests = [ACall, ARegisteredRead];

    /// <summary>
    /// The interval is elapsed time, not the wall clock's, and runs from the last try of a read: an import tries within it,
    /// and its failure does not hold the reads back.
    /// </summary>
    [Test]
    public void A_rollback_retried_by_reads_is_tried_at_most_once_per_interval([ValueSource(nameof(ReadsForRequests))] string read)
    {
        MemDb db = new();
        using ClosedBySwap closed = CloseBySwap(db);
        ArkivChain chain = closed.Chain;
        TimeSpan almost = ArkivChain.RollbackRetryInterval - TimeSpan.FromMilliseconds(1);

        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("injected open failure").And.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "the first read tries at once");

        closed.Clock.Advance(almost);
        closed.Clock.StepWall(TimeSpan.FromDays(1));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("injected open failure").And.Message.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "a read within the interval does not try");

        Assert.That(() => chain.Execute(closed.Fork, commit: true), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(2), "an import within the interval tries");

        closed.Clock.StepWall(-TimeSpan.FromDays(2));
        closed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("injected open failure").And.Message.Not.Contains(Paused));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(3), "one try once the interval has passed");

        // The fault clears within the interval.
        closed.Fault = null;
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Contains(Paused));
        Assert.That((chain.Handle, closed.Opens), Is.EqualTo((0UL, 3)), "still closed within the interval");
        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        closed.Read(read);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(closed.Opens, Is.EqualTo(4), "reopened by one try");
            Assert.That(chain.Handle, Is.Not.Zero, "reopened by the first read after the interval");
            AssertHead(chain, B(120));
            Assert.That(db[RestoreJournalKey], Is.Null);
        }
    }

    /// <summary>Reads for requests and the serving worker share the pause.</summary>
    [Test]
    public void A_read_within_the_interval_after_the_serving_workers_failed_try_throws_its_failure([ValueSource(nameof(ReadsForRequests))] string read)
    {
        using ClosedBySwap closed = CloseBySwap(new MemDb());
        closed.Fault = "the serving worker's open failure";
        _ = closed.Chain.ServedState(120);
        closed.Chain.Serving.Wait();
        Assert.That(closed.Opens, Is.EqualTo(1), "the serving worker tries");

        closed.Fault = null;
        IOException? paused = Assert.Throws<IOException>(() => closed.Read(read));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paused?.Message, Does.StartWith($"{ClosedSinceAFailedSwap} (injected open failure)").And.Contains(Paused));
            Assert.That(paused?.InnerException, Is.TypeOf<IOException>().With.Message.EqualTo("the serving worker's open failure"));
            Assert.That((closed.Chain.Handle, closed.Opens), Is.EqualTo((0UL, 1)), "no try within the interval");
        }

        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        closed.Read(read);
        Assert.That((closed.Chain.Handle != 0, closed.Opens), Is.EqualTo((true, 2)), "reopened by the first read after the interval");
    }

    /// <summary>
    /// A node a failed swap left with its store closed. Each open of the store since is counted in <see cref="Opens"/>, and
    /// fails with <see cref="Fault"/> while that is set.
    /// </summary>
    private sealed class ClosedBySwap(ArkivChain chain, Block fork, ArkivRpcModule module, ManualClock clock) : IDisposable
    {
        public ArkivChain Chain => chain;
        public Block Fork => fork;
        public ArkivRpcModule Module => module;
        public ManualClock Clock => clock;
        public string? Fault { get; set; } = "injected open failure";
        public int Opens { get; set; }

        public void Read(string read)
        {
            switch (read)
            {
                case ACall:
                    // Incomplete, so an open store refuses it.
                    try { _ = chain.Call(B(120).Header, new { }); }
                    catch (ArkivNativeException e) when (e.Message.Contains("missing field")) { }
                    break;
                case ARegisteredRead:
                    Assert.That(module.arkiv_getEntityCount().Result.ResultType, Is.EqualTo(ResultType.Success));
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(read), read, null);
            }
        }

        public void Dispose() => chain.Dispose();
    }

    /// <summary>
    /// Imports a sibling of block <paramref name="forkAt"/> at block <paramref name="head"/>, the canonical tip: the restored
    /// store fails to open as the swap reopens it, and so does the old one as the rollback reopens it.
    /// </summary>
    private ClosedBySwap CloseBySwap(IDb db, int head = 120, int forkAt = 101)
    {
        HookLogger logger = new();
        ManualClock clock = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(head));
        ArkivChain chain = OpenNode(db, checkpointInterval: 50, blockTree: tree, logs: logger.Manager, clock: clock);
        chain.ExecuteBlocks(1, head);
        Block fork = AddToTree(RabdiFixture.Sibling(B(forkAt)));
        ClosedBySwap closed = new(chain, fork, new ArkivRpcModule(chain, tree), clock);
        logger.OnInfo = text =>
        {
            if (!text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
            closed.Opens++;
            if (closed.Fault is { } fault) throw new IOException(fault);
        };
        try
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
        }
        catch
        {
            chain.Dispose();
            throw;
        }
        closed.Opens = 0;
        return closed;
    }

    /// <summary>As when the volume with the store is detached; the retry checks the store directory as a start does.</summary>
    [Test]
    public void A_rollback_tried_again_over_a_missing_store_is_refused_as_a_start_is()
    {
        MemDb db = new();
        using ClosedBySwap closed = CloseBySwap(db);
        ArkivChain chain = closed.Chain;
        string detached = chain.StoreDirectory + ".detached";
        closed.Fault = null;
        Directory.Move(chain.StoreDirectory, detached);
        string[] before = Rows(db);

        Assert.That(() => closed.Read(ARegisteredRead), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("refusing to create a new genesis store"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Handle, Is.Zero, "still closed");
            Assert.That(Directory.Exists(chain.StoreDirectory), Is.False, "no store made");
            Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)), "the head kept");
            Assert.That(Rows(db), Is.EqualTo(before), "the arkiv database left as it was");
        }

        Directory.Move(detached, chain.StoreDirectory);
        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        closed.Read(ARegisteredRead);
        AssertHead(chain, B(120));
    }

    [Test]
    public void A_registered_read_over_a_healthy_store_is_admitted_once()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(3));
        using ArkivChain chain = OpenNode(new MemDb(), blockTree: tree);
        chain.ExecuteBlocks(1, 3);
        ArkivRpcModule rpc = new(chain, tree);
        // The tip moves on once the read has looked at it.
        int looks = 0;
        tree.Head.Returns(_ => looks++ == 0 ? B(3) : B(4));

        Assert.That(rpc.arkiv_getEntityCount().Result.ResultType, Is.EqualTo(ResultType.Success));
    }

    /// <summary>
    /// A reopen that finds a genesis store in the store's place rewinds the arkiv database to genesis: it reads everything
    /// first and writes in one batch, which here, as the production database's, applies its writes only when disposed.
    /// </summary>
    [TestCase("its history scan")]
    [TestCase("its batch")]
    public void A_reopen_whose_rewind_to_genesis_fails_writes_none_of_it(string fault)
    {
        RewindFaultingDb db = new();
        using ClosedBySwap closed = CloseBySwap(db, head: 560, forkAt: 551);
        ArkivChain chain = closed.Chain;
        ArkivRpcModule rpc = closed.Module;
        closed.Fault = null;
        string other = Path.Combine(_directory, "other");
        using (RabdiFixture.OpenChain(other, new MemDb(), RabdiFixture.BlockTreeOver(_tree))) { }
        Directory.Move(chain.StoreDirectory, chain.StoreDirectory + ".kept");
        Directory.Move(Path.Combine(other, "store"), chain.StoreDirectory);
        // An entity the archive holds at a past block, which the rewind would remove.
        KeyValuePair<byte[], byte[]> index = db.GetAll().First(row => row.Key.Length == 1 + Hash256.Size && row.Key[0] == 0x03
            && BinaryPrimitives.ReadUInt64BigEndian(row.Value) < 560
            && chain.EntityAt(new Hash256(row.Key.AsSpan(1)), BinaryPrimitives.ReadUInt64BigEndian(row.Value)).Entity is not null);
        Hash256 entity = new(index.Key.AsSpan(1));
        string past = BinaryPrimitives.ReadUInt64BigEndian(index.Value).ToString();
        Assert.That(rpc.arkiv_debugEntityExists(entity, past).Data?.GetBoolean(), Is.True);
        string[] before = Rows(db);

        string failure = "injected head write failure";
        if (fault == "its history scan") (db.FailScanAfter, failure) = (index.Key, "injected scan failure");
        else db.FailsHeadWrite = true;
        Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>().With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains(failure));
        (db.FailScanAfter, db.FailsHeadWrite) = (null, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.GreaterThan(0), "entity snapshots to keep");
            Assert.That(Rows(db), Is.EqualTo(before), "the arkiv database left as it was");
            Assert.That(chain.Head, Is.EqualTo((560UL, B(560).Hash!)), "the head kept");
            Assert.That(chain.Handle, Is.Zero, "still closed");
            Assert.That(rpc.arkiv_debugEntityExists(entity, past).Data?.GetBoolean(), Is.True, "the past entity answered as before");
            Assert.That(() => rpc.arkiv_debugEntityExists(entity, "560"), Throws.TypeOf<IOException>(), "at the recorded head the store answers");
        }

        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Handle, Is.Not.Zero, "reopened by the read");
            Assert.That(chain.Head.Number, Is.Zero, "the rewind completed");
            Assert.That(Rows(db).Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.Zero, "the history above genesis removed");
            Assert.That(count.ErrorCode, Is.EqualTo(-32006), "refused, not answered at genesis");
            Assert.That(count.Data?.GetProperty("latest").GetUInt64(), Is.Zero);
        }
    }

    /// <summary>The journal is cleared by then; the reopen after the failure checks the store directory as a start does.</summary>
    [Test]
    public void A_restore_that_fails_after_its_publication_with_its_store_missing_makes_no_genesis_store()
    {
        HookLogger logger = new();
        ArkivRootMapTests.RootWriteFailingDb db = new();
        (ArkivChain chain, Block fork) = ImportWithTwoCopies(db, logs: logger.Manager);
        string detached = chain.StoreDirectory + ".detached";
        bool armed = true;
        // Armed as the swap reopens the restored copy: the publication's sync passes, and the one after the journal is
        // cleared fails, with the store's files moved away first.
        logger.OnInfo = text =>
        {
            if (!armed || !text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
            armed = false;
            db.InsideNextWalSync(() => db.InsideNextWalSync(() =>
            {
                Directory.Move(chain.StoreDirectory, detached);
                throw new IOException("injected failure after the journal was cleared");
            }));
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected failure after the journal was cleared"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Handle, Is.Zero, "the store is closed");
                Assert.That(Directory.Exists(chain.StoreDirectory), Is.False, "no store made");
                Assert.That(db[RestoreJournalKey], Is.Null, "the journal cleared");
                Assert.That(chain.Head, Is.EqualTo((100UL, B(100).Hash!)), "the restored head kept");
            }
            Assert.That(() => chain.Call(B(100).Header, new { }), Throws.TypeOf<IOException>()
                .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("refusing to create a new genesis store"));

            Directory.Move(detached, chain.StoreDirectory);
            Hash256? imported = chain.Execute(fork, commit: true).StateRoot;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(imported, Is.EqualTo(B(101).StateRoot!));
                AssertHead(chain, fork);
            }
        }
    }

    /// <summary>Blocks are imported while the store is copied: the copy is then of the last of them, and named after it.</summary>
    [Test]
    public void A_store_copy_holds_the_block_imported_while_it_was_made()
    {
        using ManualResetEventSlim importing = new();
        SpaceProbe probe = new() { OnProbe = () => importing.Wait(TimeSpan.FromMinutes(1)) };
        using ArkivChain chain = OpenNode(new MemDb(), checkpointInterval: 50, availableSpace: probe.Probe);
        for (int n = 1; n <= 50; n++) chain.Execute(B(n), commit: true); // without waiting for the copy
        string source = Path.Combine(chain.StoreDirectory, "mdbx.dat"), copy = Path.Combine(_directory, "store.checkpoints", "next.partial", "mdbx.dat");
        lock (chain.ExecutionLock())
        {
            importing.Set();
            Assert.That(() => File.Exists(copy) ? new FileInfo(copy).Length : 0, Is.EqualTo(new FileInfo(source).Length).After(30_000, 10), "copied without the lock");
            chain.Execute(B(51), commit: true);
        }
        Assert.That(chain.Checkpointing.Wait(TimeSpan.FromMinutes(1)), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{51:D12}-{B(51).Hash}" }));
            Assert.That(StoreTag(CheckpointAt(51)), Is.EqualTo(B(51).Hash!));
        }
    }

    /// <summary>As after a stop that cut the copy at 5 short, or after a state sync to block 6.</summary>
    [Test]
    public void An_interval_without_a_store_copy_gets_one_at_its_next_block_and_no_second_one()
    {
        MemDb db = new();
        using (ArkivChain none = OpenNode(db)) none.ExecuteBlocks(1, 6);
        foreach ((int first, int last, int[] copies) in new (int, int, int[])[] { (7, 8, [7]), (9, 9, [7]), (10, 11, [7, 10]) })
        {
            using ArkivChain chain = OpenNode(db, checkpointInterval: 5);
            chain.ExecuteBlocks(first, last);
            Assert.That(CheckpointNames(), Is.EqualTo(copies.Select(static n => $"{n:D12}-{B(n).Hash}")));
        }
    }

    /// <summary>The copy's first pass ends before the constructor goes on, and its second starts once the constructor has ended.</summary>
    [Test]
    public void The_store_copy_a_start_makes_as_it_records_an_adoption_is_complete()
    {
        ReadHookDb db = new();
        using (ArkivChain chain = OpenNode(db)) chain.ExecuteBlocks(1, 60);
        // As after a stop between the store's commit of block 60 and its record.
        db[HeadKey] = [.. HeightBytes(59), .. B(59).Hash!.Bytes];
        db[PendingKey] = [.. HeightBytes(60), .. B(60).Hash!.Bytes];

        using ManualResetEventSlim copied = new(), started = new();
        int starting = Environment.CurrentManagedThreadId;
        db.OnRead = () =>
        {
            // The copy reads the database only between its passes.
            if (Environment.CurrentManagedThreadId != starting)
            {
                copied.Set();
                started.Wait(TimeSpan.FromMinutes(1));
            }
            else if (!db.KeyExists(PendingKey)) copied.Wait(TimeSpan.FromMinutes(1));
        };
        using ArkivChain restarted = OpenNode(db, checkpointInterval: 50);
        Assert.That(copied.IsSet, Is.True, "a copy was started");
        started.Set();
        restarted.Checkpointing.Wait(TimeSpan.FromMinutes(1));
        Assert.That(StoreTag(CheckpointAt(60)), Is.EqualTo(B(60).Hash!));
    }

    [Test]
    public void A_copy_at_a_height_copied_on_another_branch_keeps_the_common_older_copy()
    {
        (ArkivChain chain, _) = ImportWithTwoCopies(new MemDb());
        using (chain)
        {
            // A branch off block 99, whose block 100 is copied too.
            Block other100 = AddToTree(RabdiFixture.Sibling(B(100)));
            chain.ExecuteAndCopy(other100);
            Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{50:D12}-{B(50).Hash}", $"{100:D12}-{other100.Hash}" }));

            // A branch off block 98 needs the copy at 50.
            Block other99 = AddToTree(RabdiFixture.Sibling(B(99)));
            Hash256 root = chain.Execute(other99, commit: true).StateRoot;
            Assert.That((root, chain.Head), Is.EqualTo((B(99).StateRoot!, (99UL, other99.Hash!))));
        }
    }

    [Test]
    public void Of_two_older_copies_at_one_height_the_one_on_the_new_copy_branch_is_kept()
    {
        using ArkivChain chain = OpenNode(new MemDb(), checkpointInterval: 50);
        chain.ExecuteBlocks(1, 149);
        // As after a stop between a copy taking its name and the older ones being removed; this one's name sorts last.
        string other = Path.Combine(_directory, "store.checkpoints", $"{100:D12}-0x{new string('f', 2 * Hash256.Size)}");
        RabdiFixture.CopyDirectory(CheckpointAt(100), other);

        chain.ExecuteAndCopy(B(150));
        Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{100:D12}-{B(100).Hash}", $"{150:D12}-{B(150).Hash}" }));
    }

    /// <summary>The walk down the new copy's branch reads an interval of headers, by hash and number, and block import does not wait for it.</summary>
    [Test]
    public void The_older_copy_is_chosen_without_the_execution_lock()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using ArkivChain chain = OpenNode(new MemDb(), checkpointInterval: 50, blockTree: tree);
        chain.ExecuteBlocks(1, 149);
        object executionLock = chain.ExecutionLock();
        int importing = Environment.CurrentManagedThreadId;
        List<(ulong? Number, bool Locked)> walk = [];
        tree.When(static t => t.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())).Do(c =>
        {
            if (Environment.CurrentManagedThreadId != importing) walk.Add((c.ArgAt<ulong?>(2), Monitor.IsEntered(executionLock)));
        });

        chain.Execute(B(150), commit: true);
        // Not Task.Wait, which can run the copy on this thread.
        SpinWait.SpinUntil(() => chain.Checkpointing.IsCompleted, TimeSpan.FromMinutes(1));
        Assert.That(walk, Is.EqualTo(Enumerable.Range(0, 51).Select(static n => ((ulong?)(150 - n), false))));
    }

    /// <summary>The restore uses the copy at 50, below the one at 100 that was chosen to stay beside the new copy.</summary>
    [Test]
    public void A_store_copy_overtaken_by_a_restore_is_dropped_and_the_older_ones_stay()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        Block other99 = AddToTree(RabdiFixture.Sibling(B(99)));
        using ArkivChain chain = OpenNode(new MemDb(), checkpointInterval: 50, blockTree: tree);
        chain.ExecuteBlocks(1, 149);
        using ManualResetEventSlim choosing = new(), restored = new();
        int importing = Environment.CurrentManagedThreadId;
        tree.When(static t => t.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())).Do(_ =>
        {
            if (Environment.CurrentManagedThreadId == importing) return;
            choosing.Set();
            restored.Wait(TimeSpan.FromMinutes(1));
        });

        chain.Execute(B(150), commit: true);
        Assert.That(choosing.Wait(TimeSpan.FromMinutes(1)), Is.True, "the copy of block 150 is complete");
        chain.Execute(other99, commit: true);
        Assert.That(chain.Checkpointing.IsCompleted, Is.False, "the restore did not wait for the copy");
        restored.Set();
        chain.Checkpointing.Wait(TimeSpan.FromMinutes(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{50:D12}-{B(50).Hash}", $"{100:D12}-{B(100).Hash}" }));
            Assert.That(Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints"), "*.partial"), Is.Empty);
            AssertHead(chain, other99);
        }
    }

    /// <summary>The abandoned branch's copy is the newer of the two, as the copy at its height on the new branch was not made.</summary>
    [Test]
    public void An_older_copy_on_the_new_copy_branch_is_kept_over_a_newer_one_on_an_abandoned_branch()
    {
        long free = long.MaxValue;
        using ArkivChain chain = OpenNode(new MemDb(), checkpointInterval: 50,
            availableSpace: directory => directory.EndsWith(".checkpoints", StringComparison.Ordinal) ? free : long.MaxValue);
        chain.ExecuteBlocks(1, 99);
        chain.ExecuteAndCopy(AddToTree(RabdiFixture.Sibling(B(100))));
        free = 0;
        chain.ExecuteAndCopy(B(100));
        free = long.MaxValue;
        chain.ExecuteBlocks(101, 150);
        Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{50:D12}-{B(50).Hash}", $"{150:D12}-{B(150).Hash}" }));

        // A branch off block 119 needs the copy at 50.
        Block other120 = AddToTree(RabdiFixture.Sibling(B(120)));
        chain.Execute(other120, commit: true);
        AssertHead(chain, other120);
    }

    [Test]
    public void A_restore_whose_archive_scan_fails_writes_none_of_its_publication()
    {
        // The publication removes the first entity's history, over a database whose batches write each change at once.
        int created = RabdiFixture.EntityBlockIndexes.First() + 1;
        RewindFaultingDb db = new();
        ulong interval = (ulong)(created - 2);
        Hash256 entity = null!;
        string[] managed;
        string keptJson;
        using (ArkivChain chain = OpenNode(db, checkpointInterval: interval))
        {
            for (int n = 1; n <= created + 1; n++)
            {
                ArkivBlockResult result = chain.ExecuteAndCopy(B(n));
                if (n == created) entity = result.Entities[0].Key;
            }
            (managed, keptJson) = (Rows(db), chain.EntityAt(entity, (ulong)created).Entity!.Value.GetRawText());

            db.FailScanAfter = [0x03, .. entity.Bytes];
            Block fork = AddToTree(RabdiFixture.Sibling(B(created - 1)));
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected scan failure"));
            AssertKept(chain, "in process");
        }
        using ArkivChain reopened = OpenNode(db, checkpointInterval: interval);
        AssertKept(reopened, "after a restart");
        reopened.Execute(B(created + 2), commit: true);
        Assert.That(reopened.EntityAt(entity, (ulong)created).Entity?.GetRawText(), Is.EqualTo(keptJson), "after the next block");

        void AssertKept(ArkivChain chain, string when)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Rows(db), Is.EqualTo(managed), $"the entity row and index, the unknown-history marker and the head {when}");
                AssertHead(chain, B(created + 1), when);
                Assert.That(chain.EntityAt(entity, (ulong)created).Entity?.GetRawText(), Is.EqualTo(keptJson), when);
            }
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_backup_a_restore_cannot_remove_is_kept_and_refuses_the_next_swap_until_it_is_removed()
    {
        MemDb db = new();
        SpaceProbe probe = new();
        LevelLogger logger = new();
        (ArkivChain chain, Block fork) = ImportWithTwoCopies(db, logs: logger.Manager, availableSpace: probe.Probe);
        // Once the store is the restore's backup, removing this directory is denied, to root as well: the test thread
        // gives up the capabilities that override file modes.
        string held = Path.Combine(chain.StoreDirectory, "held");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(held).FullName, "file"), "kept");
        string backup = chain.StoreDirectory + ".restore-backup";
        string heldInBackup = Path.Combine(backup, "held");
        File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using (chain)
            {
                using (new WithoutFileOverride()) Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(logger.LevelsOf($"could not remove old store backup {backup}"), Is.EqualTo(new[] { "Warn" }));
                    Assert.That(db[RestoreJournalKey], Is.Null);
                    Assert.That(File.ReadAllText(Path.Combine(heldInBackup, "file")), Is.EqualTo("kept"));
                }
            }

            Block next = AddToTree(RabdiFixture.Sibling(fork));
            for (int start = 1; start <= 2; start++)
            {
                using ArkivChain reopened = OpenNode(db, checkpointInterval: 50, availableSpace: probe.Probe);
                using (Assert.EnterMultipleScope())
                {
                    AssertHead(reopened, fork, $"start {start}");
                    Assert.That(File.Exists(Path.Combine(heldInBackup, "file")), Is.True, $"the backup is kept at start {start}");
                }
                if (start == 1) continue;

                // The next swap is refused before it copies anything until the operator removes the backup.
                int calls = probe.Calls;
                Assert.That(() => reopened.Execute(next, commit: true), Throws.TypeOf<IOException>().With.Message.Contains($"restore backup already exists at {backup}"));
                Assert.That(probe.Calls, Is.EqualTo(calls));
                File.SetUnixFileMode(heldInBackup, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Directory.Delete(backup, recursive: true);
                Assert.That(reopened.Execute(next, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            }
        }
        finally
        {
            foreach (string directory in (string[])[held, heldInBackup])
            {
                if (Directory.Exists(directory)) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    /// <summary>The names of the completed checkpoint copies, in order.</summary>
    private string[] CheckpointNames() => Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints"))
        .Select(d => Path.GetFileName(d)).Where(name => !name.EndsWith(".partial", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The block the head commit of the store in <paramref name="directory"/> is tagged with.</summary>
    private static Hash256 StoreTag(string directory)
    {
        ulong handle = 0;
        try
        {
            handle = BinaryPrimitives.ReadUInt64LittleEndian(ArkivNative.Open(RabdiFixture.GenesisFile, directory));
            return new Hash256(ArkivNative.Head(handle).AsSpan(sizeof(ulong), Hash256.Size));
        }
        finally
        {
            if (handle != 0) ArkivNative.Close(handle);
        }
    }

    /// <summary>
    /// Can fail the next scan just after the row <see cref="FailScanAfter"/>, and the write of the recorded head, over
    /// batches that then, as the production database's, hold their writes until they are disposed.
    /// </summary>
    private sealed class RewindFaultingDb : MemDb, IDb
    {
        public byte[]? FailScanAfter { get; set; }
        public bool FailsHeadWrite { get; set; }

        public override IWriteBatch StartWriteBatch() => FailsHeadWrite ? new HeadFailingBatch(new InMemoryWriteBatch(this)) : base.StartWriteBatch();

        IEnumerable<KeyValuePair<byte[], byte[]>> IDb.GetAll(bool ordered)
        {
            foreach (KeyValuePair<byte[], byte[]> entry in GetAll(ordered))
            {
                yield return entry;
                if (FailScanAfter is null || !entry.Key.AsSpan().SequenceEqual(FailScanAfter)) continue;
                FailScanAfter = null;
                throw new IOException("injected scan failure");
            }
        }

        private sealed class HeadFailingBatch(IWriteBatch inner) : IWriteBatch
        {
            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
            {
                if (key.SequenceEqual(HeadKey)) throw new IOException("injected head write failure");
                inner.Set(key, value, flags);
            }

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);

            public void Clear() => inner.Clear();

            public void Dispose() => inner.Dispose();
        }
    }

    /// <summary>Runs a step before every read of a row.</summary>
    private sealed class ReadHookDb : MemDb
    {
        public Action? OnRead { get; set; }

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            OnRead?.Invoke();
            return base.Get(key, flags);
        }
    }

    /// <summary>The free-space probe a copy consults just before it starts: counts its calls and can run a step there.</summary>
    private sealed class SpaceProbe
    {
        private int _calls;
        public Action? OnProbe { get; set; }
        public int Calls => Volatile.Read(ref _calls);

        public long? Probe(string directory)
        {
            Interlocked.Increment(ref _calls);
            OnProbe?.Invoke();
            return long.MaxValue;
        }
    }
}
