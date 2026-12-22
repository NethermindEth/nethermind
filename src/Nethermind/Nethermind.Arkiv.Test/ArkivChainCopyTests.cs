// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// <see cref="ArkivChain"/>'s checkpoint copies of the store, on real Rabdi blocks: which are kept for reorgs, and the
/// restores that swap one in, with their journal and backup.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivChainCopyTests
{
    private static readonly byte[] RestoreJournalKey = [0x05, (byte)'R'];
    private static readonly byte[] HistoryTrackingKey = [0x05, (byte)'T'];
    private static readonly byte[] HeadKey = [0x05, (byte)'H'];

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
    public void A_leftover_restore_backup_refuses_a_restore_before_any_copy_is_staged()
    {
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(new MemDb(), probe);
        using (chain)
        {
            string backup = chain.StoreDirectory + ".restore-backup";
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(backup).FullName, "kept"), "operator");
            (int calls, Hash256 nativeTag) = (probe.Calls, NativeTag(chain));

            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.Contains("restore backup already exists"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(probe.Calls, Is.EqualTo(calls), "no copy was checked, staged or validated");
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((120UL, B(120).Hash!), nativeTag)));
                Assert.That(File.ReadAllText(Path.Combine(backup, "kept")), Is.EqualTo("operator"));
                Assert.That(Directory.Exists(chain.StoreDirectory + ".restore-staging"), Is.False);
            }
        }
    }

    [Test]
    public void A_restore_that_fails_while_staging_leaves_no_staging_and_can_be_retried()
    {
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(new MemDb(), probe);
        using (chain)
        {
            // Just before the copy starts, a directory takes the place of the store's data file: staging it fails.
            string staging = chain.StoreDirectory + ".restore-staging";
            probe.OnProbe = () => Directory.CreateDirectory(Path.Combine(staging, "mdbx.dat"));
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.Contains("while staging the checkpoint store"));
            probe.OnProbe = null;
            Assert.That(Directory.Exists(staging), Is.False);

            chain.Execute(fork, commit: true);
            Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)));
        }
    }

    [Test]
    public void A_restore_whose_journal_write_fails_is_undone_by_its_journal_and_can_be_retried()
    {
        WalFaultingDb db = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, probe);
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

    private const string ItsReopen = "its reopen", ItsRecovery = "its recovery";

    [TestCase(ItsReopen, TestName = "A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import(its reopen)")]
    [TestCase(ItsRecovery, TestName = "A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import(its recovery)")]
    public void A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import(string failing)
    {
        HookLogger logger = new();
        MemDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager);
        string staging = chain.StoreDirectory + ".restore-staging";
        bool faulty = true;
        // The restored store fails to open as the swap reopens it, and the rollback fails too: in its own reopen, or in
        // its recovery, which a directory left at the staging's name refuses.
        logger.OnInfo = text =>
        {
            if (!faulty || !text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
            if (failing == ItsRecovery) Directory.CreateDirectory(staging);
            throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
            string cause = failing == ItsReopen ? "injected open failure" : "has both an installed candidate and a staging directory";
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>()
                .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back").And.Message.Contains(cause),
                "tried again while the fault lasts, with an error that names the failed rollback");

            // Once the fault has cleared, the next import puts the old store back, reopens it, and restores the copy again.
            faulty = false;
            if (failing == ItsRecovery) Directory.Delete(staging, recursive: true);
            Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            using (Assert.EnterMultipleScope())
            {
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)));
                Assert.That(db[RestoreJournalKey], Is.Null);
                Assert.That(Directory.Exists(staging) || Directory.Exists(chain.StoreDirectory + ".restore-backup"), Is.False);
            }
        }
    }

    private const string ARead = "a read", AnRpc = "an RPC", ACall = "a call", TheServingWorker = "the serving worker",
        AnAcceptance = "a block's acceptance", ABuildsPreparation = "a build's preparation", APurgeKeyQuery = "a purge-key query",
        ABuild = "a build", ABuildSession = "a build session", AnInstall = "an install", ARegisteredRead = "a registered read";

    /// <summary>
    /// A rollback that failed after a failed swap leaves the store closed, and each operation that needs the native store,
    /// not only an import, tries it again first: once the fault has cleared, the first of them reopens the store and goes
    /// on over it. A call and an install then refuse (an incomplete call, a store past genesis), past the reopen.
    /// </summary>
    [TestCase(ARead)]
    [TestCase(AnRpc)]
    [TestCase(ACall)]
    [TestCase(TheServingWorker)]
    [TestCase(AnAcceptance)]
    [TestCase(ABuildsPreparation)]
    [TestCase(APurgeKeyQuery)]
    [TestCase(ABuild)]
    [TestCase(ABuildSession)]
    [TestCase(AnInstall)]
    public void A_rollback_that_fails_after_a_failed_swap_is_tried_again_by_the_first_operation_that_needs_the_store(string first)
    {
        HookLogger logger = new();
        MemDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager);
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
            logger.OnInfo = null;

            switch (first)
            {
                case ARead: _ = chain.Account(Address.Zero); break;
                case AnRpc: _ = chain.Rpc("arkiv_getEntityCount", "[]"); break;
                case ACall:
                    Assert.That(() => chain.Call(B(120).Header, new { }), Throws.Exception.With.Message.Contains("missing field"));
                    break;
                case TheServingWorker:
                    _ = chain.ServedState(120);
                    chain.Serving.Wait();
                    break;
                case AnAcceptance: chain.AcceptImport(B(121)); break;
                case ABuildsPreparation: chain.PrepareBuild(B(121).Header); break;
                case APurgeKeyQuery: _ = chain.PurgeKeys(121); break;
                case ABuild: chain.BeginBuild(B(121).Header).Dispose(); break;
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
    }

    private const string ClosedSinceAFailedSwap = "Arkiv: the store has been closed since a failed swap could not be rolled back";

    private const string Paused = "reads for requests and the serving worker can try it again on their next use once 5 s have passed since that try";

    /// <summary>The reads for requests that need the native store (<see cref="ClosedBySwap.Read"/>).</summary>
    private static readonly string[] ReadsForRequests = [ARead, AnRpc, ARegisteredRead];

    /// <summary>
    /// A rollback that failed after a failed swap, and keeps failing, tried again by reads for requests: the first read
    /// tries at once; a read within <see cref="ArkivChain.RollbackRetryInterval"/> of a failed try does not try, and
    /// throws that try's failure again, saying when reads can try again; once the interval has passed, the next read
    /// tries once. An import tries even within the interval, and its failed try does not hold the reads back. A fault
    /// that has cleared within the interval is found by the first read after it, which reopens the store.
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
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("injected open failure").And.Message.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "a read within the interval does not try");

        Assert.That(() => chain.Execute(closed.Fork, commit: true), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(2), "an import within the interval tries");

        // The interval runs from the read's try: the import's failed try just before does not hold the next read back.
        closed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("injected open failure").And.Message.Not.Contains(Paused));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(3), "one try once the interval has passed");

        // The fault clears within the interval: the store stays closed until the first read after it.
        closed.Fault = null;
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Contains(Paused));
        Assert.That((chain.Handle, closed.Opens), Is.EqualTo((0UL, 3)), "still closed within the interval");
        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        closed.Read(read);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(closed.Opens, Is.EqualTo(4), "reopened by one try");
            Assert.That(chain.Handle, Is.Not.Zero, "reopened by the first read after the interval");
            Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((120UL, B(120).Hash!), B(120).Hash!)));
            Assert.That(db[RestoreJournalKey], Is.Null);
        }
    }

    /// <summary>
    /// Reads for requests and the serving worker share the pause: once the worker alone has failed its try, a read
    /// within <see cref="ArkivChain.RollbackRetryInterval"/> does not try, although the fault has cleared, and throws
    /// the worker's failure, under the swap's; the first read after the interval reopens the store.
    /// </summary>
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
    /// The pause between tries is elapsed time, not the wall clock's: a wall clock stepped a day ahead, with no time
    /// elapsed, keeps a read within <see cref="ArkivChain.RollbackRetryInterval"/> from trying, and one stepped back a
    /// day keeps no read from trying once the interval has elapsed.
    /// </summary>
    [Test]
    public void A_rollback_retried_by_reads_is_paced_by_elapsed_time_not_by_the_wall_clock([ValueSource(nameof(ReadsForRequests))] string read)
    {
        using ClosedBySwap closed = CloseBySwap(new MemDb());
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "the first read tries at once");

        closed.Clock.StepWall(TimeSpan.FromDays(1));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "a wall clock a day ahead does not end the pause");

        closed.Clock.StepWall(-TimeSpan.FromDays(2));
        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(2), "a wall clock a day behind does not hold a read back once the interval has elapsed");
    }

    /// <summary>
    /// A node whose store a failed swap left closed, from <see cref="CloseBySwap"/>: it follows a block tree whose head
    /// is block 120, on <see cref="Clock"/>. Each open of the store after the swap's is counted in <see cref="Opens"/>,
    /// and fails with <see cref="Fault"/> while that is set.
    /// </summary>
    private sealed class ClosedBySwap(ArkivChain chain, Block fork, ArkivRpcModule module, ManualClock clock) : IDisposable
    {
        public ArkivChain Chain => chain;
        public Block Fork => fork;
        public ManualClock Clock => clock;
        public string? Fault { get; set; } = "injected open failure";
        public int Opens { get; set; }

        /// <summary>
        /// A read for a request that needs the native store: an account read (<see cref="ARead"/>), a direct RPC
        /// (<see cref="AnRpc"/>), or a registered module's read (<see cref="ARegisteredRead"/>), which must answer.
        /// </summary>
        public void Read(string read)
        {
            switch (read)
            {
                case ARead: _ = chain.Account(Address.Zero); break;
                case AnRpc: _ = chain.Rpc("arkiv_getEntityCount", "[]"); break;
                case ARegisteredRead:
                    Assert.That(module.arkiv_getEntityCount().Result.ResultType, Is.EqualTo(ResultType.Success));
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(read), read, null);
            }
        }

        public void Dispose() => chain.Dispose();
    }

    /// <summary>
    /// Imports blocks 1-120 over <paramref name="db"/> on a test clock, then the fork that restores the copy at 100:
    /// the restored store fails to open as the swap reopens it, and the rollback's reopen fails too, so the store stays
    /// closed.
    /// </summary>
    private ClosedBySwap CloseBySwap(MemDb db)
    {
        HookLogger logger = new();
        ManualClock clock = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(120));
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager, tree: tree, clock: clock);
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

    /// <summary>
    /// A rollback that failed after a failed swap, tried again by a read or an RPC once the store's files are missing (a
    /// detached volume, say) while the arkiv database records the node's progress, is refused as a start is: no genesis
    /// store is made over the progress. The store stays closed, the arkiv database (its head, its entity history) is left
    /// as it was, and the error names the refusal. Once the files are back, the next use after the pause between tries
    /// (<see cref="ArkivChain.RollbackRetryInterval"/>) reopens the store at the head the node had.
    /// </summary>
    [TestCase(ARead)]
    [TestCase(AnRpc)]
    public void A_rollback_tried_again_over_a_missing_store_is_refused_as_a_start_is(string first)
    {
        HookLogger logger = new();
        MemDb db = new();
        ManualClock clock = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager, clock: clock);
        string detached = chain.StoreDirectory + ".detached";
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            logger.OnInfo = null;
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
            Directory.Move(chain.StoreDirectory, detached);
            string[] before = Contents(db);
            void Use()
            {
                if (first == ARead) _ = chain.Account(Address.Zero);
                else _ = chain.Rpc("arkiv_getEntityCount", "[]");
            }

            Assert.That(() => Use(), Throws.TypeOf<IOException>()
                .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
                .And.Message.Contains("refusing to create a new genesis store"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Handle, Is.Zero, "still closed");
                Assert.That(Directory.Exists(chain.StoreDirectory), Is.False, "no store made");
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)), "the head kept");
                Assert.That(Contents(db), Is.EqualTo(before), "the arkiv database left as it was");
            }

            // Once the files are back, the next use after the pause between tries reopens the store at the head the node had.
            Directory.Move(detached, chain.StoreDirectory);
            clock.Advance(ArkivChain.RollbackRetryInterval);
            Use();
            Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((120UL, B(120).Hash!), B(120).Hash!)));
        }
    }

    /// <summary>
    /// A registered read over a database kept before the history-tracking stamp existed, while a rollback that failed
    /// after a failed swap leaves the store closed and its files are missing (a detached volume, say), with no restore's
    /// journal left. A read that needs the native store (a count, an existence read at the recorded head itself) tries
    /// the store's reopen again, or within the pause after a failed try throws its failure, before the one-time rebuild
    /// of the entity history, so its refusal runs no rebuild and leaves every row of the arkiv database as it was, with
    /// no stamp. A past entity, read from the arkiv database alone, is still answered while the store is closed, after
    /// the rebuild. Once the files are back, the next read that needs the store after the pause between tries
    /// (<see cref="ArkivChain.RollbackRetryInterval"/>) reopens it at the head the node had.
    /// </summary>
    [Test]
    public void A_registered_read_refused_by_the_reopen_after_a_failed_swap_writes_nothing_over_an_older_database()
    {
        HookLogger logger = new();
        MemDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(120));
        using (ArkivChain seed = OpenNode(db, tree: tree))
        {
            for (int n = 1; n <= 120; n++) seed.ExecuteAndCopy(B(n));
        }
        // As an earlier version left the database: no history-tracking stamp, so the next start arms the rebuild.
        db[HistoryTrackingKey] = null;

        ManualClock clock = new();
        using ArkivChain chain = OpenNode(db, logs: logger.Manager, tree: tree, clock: clock);
        ArkivRpcModule rpc = new(chain, tree);
        Block fork = RabdiFixture.Sibling(B(101));
        _tree[fork.Hash!] = fork;
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
        logger.OnInfo = null;
        string detached = chain.StoreDirectory + ".detached";
        Directory.Move(chain.StoreDirectory, detached);
        string[] before = Contents(db);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>()
                .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
                .And.Message.Contains("refusing to create a new genesis store"));
            // An existence read at the recorded head itself needs the store too, as one that names no block does.
            Assert.That(() => rpc.arkiv_debugEntityExists(Keccak.Zero, "120"), Throws.TypeOf<IOException>()
                .With.Message.Contains("refusing to create a new genesis store"));
            Assert.That(Contents(db), Is.EqualTo(before), "the arkiv database left as it was");
            Assert.That(db[HistoryTrackingKey], Is.Null, "no stamp");
            Assert.That(chain.Handle, Is.Zero, "still closed");
            Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)), "the head kept");
        }

        // The fixture's first entity comes after block 120, so the past read finds none, from the arkiv database alone.
        ResultWrapper<JsonElement?> past = rpc.arkiv_debugEntityExists(Keccak.Zero, "60");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(past.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(past.Data?.GetBoolean(), Is.False);
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }), "the rebuild certified the archive");
            Assert.That(chain.Handle, Is.Zero, "still closed");
        }

        Directory.Move(detached, chain.StoreDirectory);
        clock.Advance(ArkivChain.RollbackRetryInterval);
        ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(count.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((120UL, B(120).Hash!), B(120).Hash!)));
        }
    }

    /// <summary>
    /// A registered read that reopens the store after a failed swap is admitted again over the head the reopen's
    /// recovery leaves: a genesis store found in the store directory takes the recorded head back to genesis, so the
    /// read is refused as one whose head is not the canonical tip, not answered at genesis.
    /// </summary>
    [Test]
    public void A_registered_read_that_reopens_the_store_after_a_failed_swap_is_admitted_over_the_head_the_reopen_leaves()
    {
        HookLogger logger = new();
        MemDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(120));
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager, tree: tree);
        ArkivRpcModule rpc = new(chain, tree);
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            logger.OnInfo = null;
            // A genesis store takes the store's place.
            string other = Path.Combine(_directory, "other");
            using (RabdiFixture.OpenChain(other, new MemDb(), RabdiFixture.BlockTreeOver(_tree))) { }
            Directory.Delete(chain.StoreDirectory, recursive: true);
            Directory.Move(Path.Combine(other, "store"), chain.StoreDirectory);

            ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Handle, Is.Not.Zero, "reopened by the read");
                Assert.That(chain.Head.Number, Is.Zero, "the head the reopen left");
                Assert.That(count.ErrorCode, Is.EqualTo(-32006), "refused, not answered at genesis");
                Assert.That(count.Data?.GetProperty("latest").GetUInt64(), Is.Zero);
            }
        }
    }

    /// <summary>
    /// A registered read over a healthy store is admitted once: a canonical tip that moves on while the read runs (a
    /// forkchoice update between two looks at it) does not refuse the read already admitted.
    /// </summary>
    [Test]
    public void A_registered_read_over_a_healthy_store_is_admitted_once()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(3));
        using ArkivChain chain = OpenNode(new MemDb(), tree: tree);
        for (int n = 1; n <= 3; n++) chain.ExecuteAndCopy(B(n));
        ArkivRpcModule rpc = new(chain, tree);
        // The recorded head is the tip at the first look, and the next block is from then on.
        int looks = 0;
        tree.Head.Returns(_ => looks++ == 0 ? B(3) : B(4));

        Assert.That(rpc.arkiv_getEntityCount().Result.ResultType, Is.EqualTo(ResultType.Success));
    }

    /// <summary>
    /// A reopen after a failed swap that finds a genesis store in the store directory (a new volume, say) and fails
    /// during its rewind to genesis: in the scan of the entity history, in the read of the history-tracking stamp, or
    /// in a write to a batch that, as the production database's does, applies its writes only when it is disposed. The
    /// rewind reads everything first and writes the head, the history's removal and the stamp in one batch, so the head,
    /// the entity history and every other row are left as they were, and a past entity is answered as before, from the
    /// arkiv database alone. Once the fault clears, the next read that needs the store after the pause between tries
    /// (<see cref="ArkivChain.RollbackRetryInterval"/>) reopens it and completes the rewind, and is refused as one whose
    /// head is not the canonical tip.
    /// </summary>
    [TestCase("its history scan")]
    [TestCase("its stamp's read")]
    [TestCase("its batch")]
    public void A_reopen_whose_rewind_to_genesis_fails_writes_none_of_it(string fault)
    {
        HookLogger logger = new();
        RewindFaultingDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(560));
        ManualClock clock = new();
        using ArkivChain chain = OpenNode(db, logs: logger.Manager, tree: tree, clock: clock);
        for (int n = 1; n <= 560; n++) chain.ExecuteAndCopy(B(n));
        ArkivRpcModule rpc = new(chain, tree);
        Block fork = RabdiFixture.Sibling(B(551));
        _tree[fork.Hash!] = fork;
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
        logger.OnInfo = null;
        // A genesis store takes the store's place.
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
        string[] before = Contents(db);

        string failure;
        switch (fault)
        {
            case "its history scan": (db.FailScanAfter, failure) = (index.Key, "injected scan failure"); break;
            case "its stamp's read": (db.FailsStampRead, failure) = (true, "injected stamp read failure"); break;
            default: (db.FailsHeadWrite, failure) = (true, "injected head write failure"); break;
        }
        Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>()
            .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
            .And.Message.Contains(failure));
        (db.FailScanAfter, db.FailsStampRead, db.FailsHeadWrite) = (null, false, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.GreaterThan(0), "entity snapshots to keep");
            Assert.That(Contents(db), Is.EqualTo(before), "the arkiv database left as it was");
            Assert.That(chain.Head, Is.EqualTo((560UL, B(560).Hash!)), "the head kept");
            Assert.That(chain.Handle, Is.Zero, "still closed");
            Assert.That(rpc.arkiv_debugEntityExists(entity, past).Data?.GetBoolean(), Is.True, "the past entity answered as before");
        }

        clock.Advance(ArkivChain.RollbackRetryInterval);
        ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Handle, Is.Not.Zero, "reopened by the read");
            Assert.That(chain.Head.Number, Is.Zero, "the rewind completed");
            Assert.That(Contents(db).Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.Zero, "the history above genesis removed");
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(count.ErrorCode, Is.EqualTo(-32006), "refused, not answered at genesis");
            Assert.That(count.Data?.GetProperty("latest").GetUInt64(), Is.Zero);
        }
    }

    /// <summary>
    /// A reopen after a failed swap that finds a genesis store in the store directory, over an arkiv database whose
    /// history-tracking stamp is missing (as an earlier version leaves it), and fails after its rewind, at the open's
    /// next read of the stamp. The rewind writes the stamp in its own batch, so the head at genesis, the entity history
    /// removed above it and the stamp are all written, as a completed open leaves them, and the next read is refused as
    /// one whose head is not the canonical tip.
    /// </summary>
    [Test]
    public void A_reopen_that_fails_after_its_rewind_to_genesis_keeps_the_rewind_with_its_stamp()
    {
        HookLogger logger = new();
        RewindFaultingDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(560));
        using ArkivChain chain = OpenNode(db, logs: logger.Manager, tree: tree);
        for (int n = 1; n <= 560; n++) chain.ExecuteAndCopy(B(n));
        ArkivRpcModule rpc = new(chain, tree);
        Block fork = RabdiFixture.Sibling(B(551));
        _tree[fork.Hash!] = fork;
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
        logger.OnInfo = null;
        // A genesis store takes the store's place, and the stamp is missing.
        string other = Path.Combine(_directory, "other");
        using (RabdiFixture.OpenChain(other, new MemDb(), RabdiFixture.BlockTreeOver(_tree))) { }
        Directory.Move(chain.StoreDirectory, chain.StoreDirectory + ".kept");
        Directory.Move(Path.Combine(other, "store"), chain.StoreDirectory);
        db[HistoryTrackingKey] = null;
        int snapshots = Contents(db).Count(row => row.StartsWith("04", StringComparison.Ordinal));

        // The rewind reads the stamp once; the open's next read of it fails.
        db.StampReadsBeforeFailure = 1;
        Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>()
            .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
            .And.Message.Contains("injected stamp read failure"));
        db.StampReadsBeforeFailure = null;
        ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Is.GreaterThan(0), "entity snapshots to remove");
            Assert.That(chain.Head.Number, Is.Zero, "the rewind written");
            Assert.That(Contents(db).Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.Zero, "the history above genesis removed");
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }), "the stamp written with the rewind");
            Assert.That(chain.Handle, Is.Zero, "still closed");
            Assert.That(count.ErrorCode, Is.EqualTo(-32006), "refused at its admission");
            Assert.That(count.Data?.GetProperty("latest").GetUInt64(), Is.Zero);
        }
    }

    /// <summary>
    /// A restore whose last step fails after its publication, with its journal already cleared and the store's files
    /// missing by then (a detached volume, say): the reopen after the failure checks the store directory as a start
    /// does, and refuses to make a genesis store over the progress the arkiv database records. The store stays closed
    /// with the restored head kept, and the next operation that needs the store names the refusal. Once the files are
    /// back, the import that restored the copy goes on over it.
    /// </summary>
    [Test]
    public void A_restore_that_fails_after_its_publication_with_its_store_missing_makes_no_genesis_store()
    {
        HookLogger logger = new();
        ArkivRootMapTests.RootWriteFailingDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager);
        string detached = chain.StoreDirectory + ".detached";
        bool armed = true;
        // Armed as the swap reopens the restored copy: the publication's sync passes, and the sync after the journal is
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
            Assert.That(() => chain.Account(Address.Zero), Throws.TypeOf<IOException>()
                .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
                .And.Message.Contains("refusing to create a new genesis store"));

            Directory.Move(detached, chain.StoreDirectory);
            Hash256? imported = chain.Execute(fork, commit: true).StateRoot;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(imported, Is.EqualTo(B(101).StateRoot!));
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)));
            }
        }
    }

    [Test]
    public void A_store_copy_holding_another_block_is_refused_before_the_live_store_changes()
    {
        MemDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db);
        // The only copy on the fork's ancestry holds block 50's store under block 100's label: no older copy can serve.
        string copy = CheckpointAt(100);
        Directory.Delete(copy, recursive: true);
        Directory.Move(CheckpointAt(50), copy);
        Hash256 nativeTag = NativeTag(chain);
        string[] managed = Contents(db);
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.Exception.With.Message.EqualTo($"Arkiv: checkpoint store at {copy} could not be prepared or validated")
                .And.InnerException.TypeOf<InvalidDataException>());
        }

        using ArkivChain reopened = OpenNode(db);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((reopened.Head, NativeTag(reopened)), Is.EqualTo(((120UL, B(120).Hash!), nativeTag)));
            Assert.That(Contents(db), Is.EqualTo(managed), "the managed head, entity history and journal as they were");
            Assert.That(Directory.Exists(reopened.StoreDirectory + ".restore-staging") || Directory.Exists(reopened.StoreDirectory + ".restore-backup"), Is.False);
        }
        Assert.That(reopened.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
    }

    [Test]
    public void A_store_copy_holding_a_sibling_of_its_block_is_refused_and_an_older_copy_restored()
    {
        LevelLogger logger = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(new MemDb(), logs: logger.Manager);
        using (chain)
        {
            // A sibling of block 100 (the same contents under another hash, so the same state root), followed from the
            // copy at 50, leaves the copy at 100 holding it. That copy is then put under block 100's name.
            Block sibling = RabdiFixture.Sibling(B(100));
            _tree[sibling.Hash!] = sibling;
            chain.ExecuteAndCopy(sibling);
            string copy = Path.Combine(_directory, "store.checkpoints", $"{100:D12}-{B(100).Hash}");
            Directory.Move(CheckpointAt(100), copy);

            // A fork off block 100 finds the copy by its name, and its root is block 100's; but the block its store holds
            // is not block 100, so it is refused, and the copy at 50 is restored and replayed instead.
            Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            using (Assert.EnterMultipleScope())
            {
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)));
                Assert.That(logger.LevelsOf($"checkpoint store at {copy} could not be prepared or validated; trying an older store copy"), Is.EqualTo(new[] { "Warn" }));
                Assert.That(logger.LevelsOf($"checkpoint store head {sibling.Hash} is not the persisted head of checkpoint {B(100).Hash}"), Is.EqualTo(new[] { "Warn" }));
            }
        }
    }

    [Test]
    public void A_copy_at_a_height_copied_on_another_branch_keeps_the_common_older_copy()
    {
        (ArkivChain chain, _) = ImportWithCopies(new MemDb());
        using (chain)
        {
            // A branch off block 99: restored from the copy at 50 and replayed, its block 100 is copied too.
            Block other100 = RabdiFixture.Sibling(B(100));
            _tree[other100.Hash!] = other100;
            chain.ExecuteAndCopy(other100);
            Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{50:D12}-{B(50).Hash}", $"{100:D12}-{other100.Hash}" }));

            // A branch off block 98 needs the copy at 50.
            Block other99 = RabdiFixture.Sibling(B(99));
            _tree[other99.Hash!] = other99;
            Hash256 root = chain.Execute(other99, commit: true).StateRoot;
            Assert.That((root, chain.Head), Is.EqualTo((B(99).StateRoot!, (99UL, other99.Hash!))));
        }
    }

    [Test]
    public void Of_two_older_copies_at_one_height_the_one_on_the_new_copy_branch_is_kept()
    {
        using ArkivChain chain = OpenNode(new MemDb());
        for (int n = 1; n <= 149; n++) chain.ExecuteAndCopy(B(n));
        // A copy at 100 of another branch, whose name sorts after the copy of block 100. With the one at 50 there are
        // three before the next, as after a stop between a copy taking its name and the older ones being removed.
        string other = Path.Combine(_directory, "store.checkpoints", $"{100:D12}-0x{new string('f', 2 * Hash256.Size)}");
        RabdiFixture.CopyDirectory(CheckpointAt(100), other);

        chain.ExecuteAndCopy(B(150));
        Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{100:D12}-{B(100).Hash}", $"{150:D12}-{B(150).Hash}" }));
    }

    [Test]
    public void A_restore_whose_archive_scan_fails_writes_none_of_its_publication()
    {
        // The swap goes back to the block before the first entity's: its publication removes that entity's history,
        // over a database whose batches write each change at once, and the scan of the archive fails just after it.
        int created = RabdiFixture.EntityBlockIndexes.First() + 1;
        ScanFaultingDb db = new();
        string node = Path.Combine(_directory, "node");
        ulong interval = (ulong)(created - 2);
        Hash256 entity = null!;
        string[] managed;
        (Hash256 Tag, string Json) kept;
        using (ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree), checkpointInterval: interval))
        {
            for (int n = 1; n <= created + 1; n++)
            {
                ArkivBlockResult result = chain.ExecuteAndCopy(B(n));
                if (n == created) entity = result.Entities[0].Key;
            }
            (managed, kept) = (Contents(db), (NativeTag(chain), chain.EntityAt(entity, (ulong)created).Entity!.Value.GetRawText()));

            db.FailScanAfterEntityIndex = entity;
            Block fork = RabdiFixture.Sibling(B(created - 1));
            _tree[fork.Hash!] = fork;
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected scan failure"));
            AssertKept(chain, "in process");
        }
        using ArkivChain reopened = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree), checkpointInterval: interval);
        AssertKept(reopened, "after a restart");
        reopened.Execute(B(created + 2), commit: true);
        Assert.That(reopened.EntityAt(entity, (ulong)created).Entity?.GetRawText(), Is.EqualTo(kept.Json), "after the next block");

        void AssertKept(ArkivChain chain, string when)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Contents(db), Is.EqualTo(managed), $"the entity row and index, the unknown-history marker and the head {when}");
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo((((ulong)created + 1, B(created + 1).Hash!), kept.Tag)), when);
                Assert.That(chain.EntityAt(entity, (ulong)created).Entity?.GetRawText(), Is.EqualTo(kept.Json), when);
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
        (ArkivChain chain, Block fork) = ImportWithCopies(db, probe, logger.Manager);
        // A directory of the live store its owner may not change: once the store is the restore's backup, its removal
        // is denied, to root as well, as the test thread gives up the capabilities that override file modes.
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

            Block next = RabdiFixture.Sibling(fork);
            _tree[next.Hash!] = next;
            for (int start = 1; start <= 2; start++)
            {
                using ArkivChain reopened = OpenNode(db, probe);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((reopened.Head, NativeTag(reopened)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)), $"start {start}");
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

    /// <summary>
    /// Opens a node over <paramref name="db"/> with the store in <c>store</c>, copies every 50 blocks and
    /// <paramref name="probe"/> as its free-space probe, following <paramref name="tree"/>, or a block tree over the test's
    /// blocks with no tip set when null, with <paramref name="clock"/> as its clock between tries to reopen a store a
    /// failed swap left closed, or the system's.
    /// </summary>
    private ArkivChain OpenNode(IDb db, SpaceProbe? probe = null, ILogManager? logs = null, IBlockTree? tree = null, TimeProvider? clock = null) =>
        RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval: 50), new InitConfig { BaseDbPath = _directory }, db,
            tree ?? RabdiFixture.BlockTreeOver(_tree), logs, (probe ?? new SpaceProbe()).Probe, clock);

    /// <summary>Imports blocks 1-120 (copies at 50 and 100) and adds a sibling of 101, whose import restores the copy at 100.</summary>
    private (ArkivChain Chain, Block Fork) ImportWithCopies(IDb db, SpaceProbe? probe = null, ILogManager? logs = null, IBlockTree? tree = null,
        TimeProvider? clock = null)
    {
        ArkivChain chain = OpenNode(db, probe, logs, tree, clock);
        for (int n = 1; n <= 120; n++) chain.ExecuteAndCopy(B(n));
        Block fork = RabdiFixture.Sibling(B(101));
        _tree[fork.Hash!] = fork;
        return (chain, fork);
    }

    private string CheckpointAt(int number) => Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints"))
        .Single(directory => Path.GetFileName(directory).StartsWith($"{number:D12}-", StringComparison.Ordinal));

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
            if (handle != 0) ArkivNative.arkiv_close(handle);
        }
    }

    private static string[] Contents(IDb db) =>
        db.GetAll().Select(e => $"{Convert.ToHexString(e.Key)}={Convert.ToHexString(e.Value)}").Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// An arkiv database whose scans can fail just after they return the row <see cref="FailScanAfter"/>, whose reads of
    /// the history-tracking stamp can fail (each, or the one after <see cref="StampReadsBeforeFailure"/> reads), and
    /// whose batches write each change at once, as MemDb's do, or, while <see cref="FailsHeadWrite"/> is set, hold their
    /// writes until they are disposed, as the production database's do, and fail the write of the recorded head.
    /// </summary>
    private sealed class RewindFaultingDb : MemDb, IDb
    {
        public byte[]? FailScanAfter { get; set; }
        public bool FailsStampRead { get; set; }
        public int? StampReadsBeforeFailure { get; set; }
        public bool FailsHeadWrite { get; set; }

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            if (key.SequenceEqual(HistoryTrackingKey))
            {
                if (FailsStampRead || StampReadsBeforeFailure == 0) throw new IOException("injected stamp read failure");
                if (StampReadsBeforeFailure is { } left) StampReadsBeforeFailure = left - 1;
            }
            return base.Get(key, flags);
        }

        public override IWriteBatch StartWriteBatch() => FailsHeadWrite ? new HeadFailingBatch(new InMemoryWriteBatch(this)) : base.StartWriteBatch();

        IEnumerable<KeyValuePair<byte[], byte[]>> IDb.GetAll(bool ordered)
        {
            byte[]? failAfter = FailScanAfter;
            foreach (KeyValuePair<byte[], byte[]> entry in GetAll(ordered))
            {
                yield return entry;
                if (failAfter is not null && entry.Key.AsSpan().SequenceEqual(failAfter)) throw new IOException("injected scan failure");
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

    /// <summary>
    /// A database whose batches write each change at once, as MemDb's do, whose next scan can fail just after it
    /// returns one entity's history index, and that can run a step as a scan starts.
    /// </summary>
    private sealed class ScanFaultingDb : MemDb, IDb
    {
        public Hash256? FailScanAfterEntityIndex { get; set; }
        public Action? OnScan { get; set; }

        IEnumerable<KeyValuePair<byte[], byte[]>> IDb.GetAll(bool ordered)
        {
            OnScan?.Invoke();
            Hash256? entity = FailScanAfterEntityIndex;
            foreach (KeyValuePair<byte[], byte[]> entry in GetAll(ordered))
            {
                yield return entry;
                if (entity is not null && entry.Key.Length == 1 + Hash256.Size && entry.Key[0] == 0x03 && new Hash256(entry.Key.AsSpan(1)) == entity)
                {
                    FailScanAfterEntityIndex = null;
                    throw new IOException("injected scan failure");
                }
            }
        }
    }

    private static Hash256 NativeTag(ArkivChain chain) => new(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));
}
