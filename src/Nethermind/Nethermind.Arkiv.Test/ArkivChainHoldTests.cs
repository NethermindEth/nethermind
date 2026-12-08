// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// How <see cref="ArkivChain"/> stages and adopts blocks: only a block the store still holds is staged, one durable
/// intent goes before each native adoption, and an adoption that does not happen leaves every cached result in place
/// without letting it stand in for the block. Real Rabdi blocks over a GolemDB store on disk.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ArkivChainHoldTests
{
    private static readonly byte[] PendingKey = [0x05, (byte)'P'];
    private static readonly byte[] HistoryTrackingKey = [0x05, (byte)'T'];
    private static readonly byte[] UnknownHistoryKey = [0x05, (byte)'U'];

    // What the warning on a refused history rebuild, and the EntityHistory help, say a reopen does.
    private const string RetryAdvice = "A reopen of the still unstamped database arms another attempt, which the next eligible read or change runs; past reads resume, to the extent certified, only if that attempt passes the rebuild's checks";

    private string _directory = null!;
    private IntentDb _db = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-hold-tests-" + Guid.NewGuid().ToString("N"));
        _db = new IntentDb();
        _tree = [];
        foreach (Block block in RabdiFixture.Blocks) _tree[block.Hash!] = block;
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private ArkivChain Open(ulong checkpointInterval = 0, bool holdHeadBlock = false, IBlockTree? blockTree = null, ILogManager? logs = null) =>
        RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval, holdHeadBlock), new InitConfig { BaseDbPath = _directory }, _db,
            blockTree ?? RabdiFixture.BlockTreeOver(_tree), logs);

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    private static Hash256 NativeTag(ArkivChain chain) => new(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));

    /// <summary>
    /// After a restart nothing is held, so the block that was held is executed again with no attempt to adopt its
    /// cached result first: one durable intent before its adoption, not one for the failed attempt and one more.
    /// </summary>
    [Test]
    public void A_block_held_before_a_restart_is_staged_once_before_its_adoption()
    {
        using (ArkivChain chain = Open(holdHeadBlock: true))
        {
            for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        }

        using ArkivChain reopened = Open(holdHeadBlock: true);
        _db.Syncs.Clear();
        reopened.PrepareBuild(B(21).Header);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_db.Syncs, Is.EqualTo(new ulong?[] { 20 }), "WAL syncs, by the block the pending marker named");
            Assert.That(reopened.Head, Is.EqualTo((20UL, B(20).Hash!)));
            Assert.That(NativeTag(reopened), Is.EqualTo(B(20).Hash!));
        }
    }

    /// <summary>
    /// A replay after a restore stops between block 51's intent and its adoption. Its result, archived when the block
    /// was first adopted, survives the restart, so a later restore through it still rebuilds that block's history.
    /// </summary>
    [Test]
    public void An_interrupted_replay_keeps_the_archived_result_for_a_later_restore()
    {
        Block fork52 = RabdiFixture.Sibling(B(52)), fork51 = RabdiFixture.Sibling(B(51));
        _tree[fork52.Hash!] = fork52;
        _tree[fork51.Hash!] = fork51;
        using (ArkivChain chain = Open(checkpointInterval: 50))
        {
            for (int n = 1; n <= 120; n++) chain.Execute(B(n), commit: true);
            // 52' forks off 51: the copy at 50 is restored and 51 replayed, and the process stops at 51's intent.
            _db.FailSyncAfterIntentFor = B(51).Hash;
            Assert.Throws<IOException>(() => chain.Execute(fork52, commit: true));
        }

        using ArkivChain reopened = Open(checkpointInterval: 50);
        bool kept = reopened.TryGetResult(B(51).Hash!, out ArkivBlockResult result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(kept, Is.True, "the archived result of 51 survives the withdrawn intent");
            Assert.That(kept ? result.StateRoot : null, Is.EqualTo(B(51).StateRoot!));
            Assert.That(reopened.Head, Is.EqualTo((50UL, B(50).Hash!)));
            Assert.That(NativeTag(reopened), Is.EqualTo(B(50).Hash!));
            Assert.That(_db[PendingKey], Is.Null);
        }

        // Onto 51', then back to the original branch at 121: the copy at 100 is restored, and the history of 51-100 is
        // rebuilt from their cached results.
        reopened.Execute(fork51, commit: true);
        Assert.That(reopened.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Head, Is.EqualTo((121UL, B(121).Hash!)));
            Assert.That(reopened.IsEntityHistoryUnavailable(51), Is.False, "block 51's history is covered");
            Assert.That(reopened.IsEntityHistoryUnavailable(100), Is.False);
        }
    }

    /// <summary>
    /// With <c>HoldHeadBlock=false</c> the WAL sync of a block's intent fails, and the same block is offered again, at
    /// once or after a restart, before any child. The retry adopts it once, and its entity rows are recorded; the
    /// result row the failed intent left does not stand in for the block.
    /// </summary>
    [TestCase(false, TestName = "A_block_whose_intent_failed_is_adopted_by_its_own_retry(at once)")]
    [TestCase(true, TestName = "A_block_whose_intent_failed_is_adopted_by_its_own_retry(after a restart)")]
    public void A_block_whose_intent_failed_is_adopted_by_its_own_retry(bool restart)
    {
        int index = RabdiFixture.EntityBlockIndexes.First();
        Block block = RabdiFixture.Blocks[index];
        ArkivChain chain = Open();
        try
        {
            for (int i = 0; i < index; i++) chain.Execute(RabdiFixture.Blocks[i], commit: true);
            _db.FailSyncAfterIntentFor = block.Hash;
            Assert.Throws<IOException>(() => chain.Execute(block, commit: true));
            if (restart)
            {
                chain.Dispose();
                chain = Open();
            }

            _db.Syncs.Clear();
            ArkivBlockResult retried = chain.Execute(block, commit: true);
            ArkivEntitySnapshot created = retried.Entities.First(e => e.Json is not null);
            (bool found, JsonElement? entity) = chain.EntityAt(created.Key, block.Number);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retried.StateRoot, Is.EqualTo(block.StateRoot!));
                Assert.That(chain.Head, Is.EqualTo((block.Number, block.Hash!)));
                Assert.That(NativeTag(chain), Is.EqualTo(block.Hash!));
                Assert.That(_db.Syncs, Is.EqualTo(new ulong?[] { block.Number }), "one intent, one adoption");
                Assert.That(found, Is.True, "the retry recorded the block's entities");
                Assert.That(entity?.GetRawText(), Is.EqualTo(System.Text.Encoding.UTF8.GetString(created.Json!)));
            }
        }
        finally
        {
            chain.Dispose();
        }
    }

    /// <summary>
    /// With <c>HoldHeadBlock=false</c> an import refused after its execution (a later check of the block failed) moves
    /// nothing: the store's head, the recorded head, the published results and the root map stay at its parent, the
    /// staged mapping readable until then. The same block offered again is adopted from the hold the refusal left; a
    /// sibling instead imports straight over the parent. Either way with one intent and no recovery.
    /// </summary>
    [TestCase(false, TestName = "A_refused_import_moves_nothing_and_its_retry_is_adopted")]
    [TestCase(true, TestName = "A_refused_import_moves_nothing_and_its_sibling_imports_without_recovery")]
    public void A_refused_import_moves_nothing(bool sibling)
    {
        using ArkivChain chain = Open();
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        Hash256 trieRoot = Keccak.Compute("block 21's trie root");
        using (ArkivImport import = chain.BeginImport(B(21), commit: true))
        {
            import.MapRoot(B(21).Hash!, trieRoot);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(import.Result.StateRoot, Is.EqualTo(B(21).StateRoot!));
                Assert.That(chain.TrieRootOf(B(21).Hash), Is.EqualTo(trieRoot), "the staged mapping is readable before the import ends");
                Assert.That(NativeTag(chain), Is.EqualTo(B(20).Hash!), "held, not adopted");
                Assert.That(chain.TryGetResult(B(21).Hash!, out _), Is.False, "nothing published before the import is accepted");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((20UL, B(20).Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(B(20).Hash!));
            Assert.That(chain.TryGetResult(B(21).Hash!, out _), Is.False, "the refused block's result is not published");
            Assert.That(chain.TrieRootOf(B(21).Hash), Is.Null, "the staged mapping is dropped");
            Assert.That(_db[PendingKey], Is.Null);
        }

        Block next = sibling ? RabdiFixture.Sibling(B(21)) : B(21);
        _tree[next.Hash!] = next;
        _db.Syncs.Clear();
        Assert.That(chain.Execute(next, commit: true).StateRoot, Is.EqualTo(next.StateRoot!));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((21UL, next.Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(next.Hash!));
            Assert.That(_db.Syncs, Is.EqualTo(new ulong?[] { 21 }), "one intent, no recovery");
            Assert.That(chain.TryGetResult(next.Hash!, out _), Is.True);
        }
    }

    /// <summary>
    /// With <c>HoldHeadBlock=true</c> an import in progress holds its block and publishes nothing, and a child cannot
    /// adopt that hold until the import is accepted.
    /// </summary>
    [Test]
    public void A_held_import_is_adopted_by_its_child_only_once_accepted()
    {
        using ArkivChain chain = Open(holdHeadBlock: true);
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        using ArkivImport import = chain.BeginImport(B(21), commit: true);
        Assert.Throws<InvalidOperationException>(() => chain.Execute(B(22), commit: true));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.TryGetResult(B(21).Hash!, out _), Is.False, "nothing published before the import is accepted");
            Assert.That(chain.Head, Is.EqualTo((20UL, B(20).Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(B(20).Hash!), "the unaccepted hold is not adopted");
        }

        import.Accept();
        bool published = chain.TryGetResult(B(21).Hash!, out _);
        Hash256 root = chain.Execute(B(22), commit: true).StateRoot;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(published, Is.True, "published once accepted");
            Assert.That(root, Is.EqualTo(B(22).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((21UL, B(21).Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(B(21).Hash!));
        }
    }

    /// <summary>
    /// A staged block-to-trie-root mapping is read at once and is persisted only when accepted: one discarded, or never
    /// accepted before a restart, is gone. An accepted import persists the mapping staged through it.
    /// </summary>
    [Test]
    public void A_staged_root_is_readable_at_once_and_persists_only_once_accepted()
    {
        Hash256 accepted = Keccak.Compute("accepted"), discarded = Keccak.Compute("discarded"), forgotten = Keccak.Compute("forgotten");
        Hash256 rootA = Keccak.Compute("root a"), rootB = Keccak.Compute("root b"), rootC = Keccak.Compute("root c"), root1 = Keccak.Compute("root 1");
        using (ArkivChain chain = Open())
        {
            chain.StageRoot(accepted, rootA);
            chain.StageRoot(discarded, rootB);
            chain.StageRoot(forgotten, rootC);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.TrieRootOf(accepted), Is.EqualTo(rootA));
                Assert.That(chain.TrieRootOf(discarded), Is.EqualTo(rootB));
                Assert.That(chain.TrieRootOf(forgotten), Is.EqualTo(rootC));
                Assert.That(chain.AcceptRoot(accepted), Is.True);
                Assert.That(chain.DiscardRoot(discarded), Is.True);
                Assert.That(chain.AcceptRoot(discarded), Is.False, "nothing staged any more");
                Assert.That(chain.TrieRootOf(accepted), Is.EqualTo(rootA));
                Assert.That(chain.TrieRootOf(discarded), Is.Null);
            }

            using ArkivImport import = chain.BeginImport(B(1), commit: true);
            import.MapRoot(B(1).Hash!, root1);
            import.Accept();
        }

        using ArkivChain reopened = Open();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.TrieRootOf(accepted), Is.EqualTo(rootA), "accepted, so persisted");
            Assert.That(reopened.TrieRootOf(discarded), Is.Null);
            Assert.That(reopened.TrieRootOf(forgotten), Is.Null, "staged only, so gone with the process");
            Assert.That(reopened.TrieRootOf(B(1).Hash), Is.EqualTo(root1), "the accepted import's mapping");
        }
    }

    /// <summary>
    /// A build session call made while an import holds the store mid-adoption waits for it; the adoption moves the
    /// store's head, so the call then fails locally without reaching the store, finishing fails the same way,
    /// disposing is safe, and a build over the new head succeeds.
    /// </summary>
    [Test]
    public void A_build_call_waits_for_an_adoption_and_then_fails_locally()
    {
        using ArkivChain chain = Open();
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        ArkivBuildSession build = chain.OpenBuildSession(B(21).Header);
        Transaction purge = B(21).Transactions[0];
        Assert.That(Apply(build, purge), Is.Not.Empty, "the build takes the purge");

        _db.HoldSyncAfterIntentFor = B(21).Hash;
        Task import = Task.Run(() => chain.Execute(B(21), commit: true));
        Assert.That(_db.SyncHeld.Wait(TimeSpan.FromSeconds(60)), Is.True, "the import holds the store between its intent and its adoption");
        Exception? applyError = null;
        Thread applying = new(() =>
        {
            try
            {
                Apply(build, purge);
            }
            catch (Exception e)
            {
                applyError = e;
            }
        });
        applying.Start();
        // Nothing on the call's way to the store waits but the execution lock the import holds: once its thread is seen
        // blocked, still running, it is waiting for the import; a call that did not wait ends without ever blocking.
        bool waited = SpinWait.SpinUntil(() => !applying.IsAlive || (applying.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(60))
            && applying.IsAlive;
        _db.ReleaseSync.Set();
        bool imported = import.Wait(TimeSpan.FromSeconds(60));
        bool ended = applying.Join(TimeSpan.FromSeconds(60));
        ArkivNativeException? stale = applyError as ArkivNativeException;
        ArkivNativeException finished = Assert.Throws<ArkivNativeException>(() => build.Finish())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(imported && ended, Is.True, "the import and the call both ended");
            Assert.That(waited, Is.True, "the call waited for the import");
            Assert.That(chain.Head, Is.EqualTo((21UL, B(21).Hash!)));
            Assert.That(stale?.Status, Is.EqualTo(ArkivStatus.Internal), $"the call failed locally, not with {applyError}");
            Assert.That(stale?.NativeMessage, Does.Contain("is over: its parent is no longer the store head"), "failed locally");
            Assert.That(finished.Status, Is.EqualTo(ArkivStatus.Internal));
            Assert.That(build.Dispose, Throws.Nothing);
            Assert.That(build.Dispose, Throws.Nothing);
        }

        using ArkivBuildSession next = chain.OpenBuildSession(B(22).Header);
        foreach (Transaction tx in B(22).Transactions) Apply(next, tx);
        Assert.That(ArkivBlockResult.Decode(next.Finish()).StateRoot, Is.EqualTo(B(22).StateRoot!));
    }

    /// <summary>
    /// The native side reads exactly an address's 20 bytes for a build's sender, so a sender span of any other length is
    /// refused before it reaches the store (a longer one would be cut short, a shorter one overrun). The build goes on:
    /// with each sender's own 20 bytes the block seals to its header's root. Once the build is over, its own local
    /// failure comes first, whatever the sender's width.
    /// </summary>
    [TestCase(19)]
    [TestCase(21)]
    public void A_build_refuses_a_sender_that_is_not_an_address_wide(int width)
    {
        using ArkivChain chain = Open();
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        using ArkivBuildSession build = chain.OpenBuildSession(B(21).Header);
        Transaction purge = B(21).Transactions[0];
        // The sender's 20 bytes come first either way: a shorter span is read past its end into them.
        byte[] padded = [.. purge.SenderAddress!.Bytes, 0];
        byte[] encoded = Rlp.Encode(purge, RlpBehaviors.SkipTypedWrapping);

        Assert.That(() => build.Apply(encoded, padded.AsSpan(0, width)),
            Throws.ArgumentException.With.Message.Contains($"an address of 20 bytes, not {width}"));
        foreach (Transaction tx in B(21).Transactions) Apply(build, tx);
        Assert.That(ArkivBlockResult.Decode(build.Finish()).StateRoot, Is.EqualTo(B(21).StateRoot!));
        ArkivNativeException over = Assert.Throws<ArkivNativeException>(() => build.Apply(encoded, padded.AsSpan(0, width)))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(over.Status, Is.EqualTo(ArkivStatus.Internal));
            Assert.That(over.Message, Does.Contain("is over: it was finished"));
        }
    }

    /// <summary>
    /// A restore replaces the store under an open build session, and closing the chain closes it: the session's next
    /// call fails locally, disposing it is safe, and a build over the restored head runs.
    /// </summary>
    [Test]
    public void A_build_session_ends_when_the_store_is_replaced_or_closed()
    {
        Block fork52 = RabdiFixture.Sibling(B(52));
        _tree[fork52.Hash!] = fork52;
        ArkivChain chain = Open(checkpointInterval: 50);
        ArkivBuildSession closed;
        try
        {
            for (int n = 1; n <= 60; n++) chain.Execute(B(n), commit: true);
            ArkivBuildSession replaced = chain.OpenBuildSession(B(61).Header);
            // 52' forks off 51: the copy at 50 is restored under the session.
            chain.Execute(fork52, commit: true);
            ArkivNativeException e = Assert.Throws<ArkivNativeException>(() => Apply(replaced, B(61).Transactions[0]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.Status, Is.EqualTo(ArkivStatus.Internal));
                Assert.That(e.NativeMessage, Does.Contain("is over: the store was opened again"));
                Assert.That(replaced.Dispose, Throws.Nothing);
            }

            Block child = RabdiFixture.OnParent(B(53), fork52);
            using (ArkivBuildSession next = chain.OpenBuildSession(child.Header))
            {
                Assert.That(Apply(next, child.Transactions[0]), Is.Not.Empty, "a build over the restored head runs");
            }
            closed = chain.OpenBuildSession(child.Header);
        }
        finally
        {
            chain.Dispose();
        }

        ArkivNativeException afterClose = Assert.Throws<ArkivNativeException>(() => Apply(closed, B(53).Transactions[0]))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterClose.Status, Is.EqualTo(ArkivStatus.Internal));
            Assert.That(afterClose.NativeMessage, Does.Contain("is over: the store was closed"));
            Assert.That(closed.Dispose, Throws.Nothing);
        }
    }

    /// <summary>
    /// A read-only run on a parent other than the store's committed head (a child of the held block, a fork below the
    /// head) is refused as local unavailability (<see cref="ArkivStatus.NotOnHead"/>), not as an invalid block, and moves
    /// nothing: the store's tag, the recorded head, the archived results and the held block stay as they were. A
    /// read-only run on the committed parent still runs.
    /// </summary>
    [Test]
    public void A_read_only_run_off_the_head_moves_nothing()
    {
        Block fork52 = RabdiFixture.Sibling(B(52)), sibling60 = RabdiFixture.Sibling(B(60));
        _tree[fork52.Hash!] = fork52;
        _tree[sibling60.Hash!] = sibling60;
        LevelLogger logger = new();
        using ArkivChain chain = Open(checkpointInterval: 50, holdHeadBlock: true, logs: logger.Manager);
        for (int n = 1; n <= 60; n++) chain.Execute(B(n), commit: true);

        ArkivNativeException? overHeld = Assert.Catch<ArkivNativeException>(() => chain.Execute(B(61), commit: false));
        ArkivNativeException? belowHead = Assert.Catch<ArkivNativeException>(() => chain.Execute(fork52, commit: false));
        ArkivBlockResult atHead = chain.Execute(sibling60, commit: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(overHeld?.Status, Is.EqualTo(ArkivStatus.NotOnHead), "a child of the held block");
            Assert.That(belowHead?.Status, Is.EqualTo(ArkivStatus.NotOnHead), "a fork below the store's head");
            Assert.That(atHead.StateRoot, Is.EqualTo(B(60).StateRoot!), "a read-only run over the committed parent runs");
            Assert.That(chain.Head, Is.EqualTo((59UL, B(59).Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(B(59).Hash!));
            Assert.That(Enumerable.Range(51, 10).All(n => chain.TryGetResult(B(n).Hash!, out _)), Is.True, "every archived result stays");
            Assert.That(chain.TryGetResult(fork52.Hash!, out _), Is.False);
            Assert.That(chain.TryGetResult(sibling60.Hash!, out _), Is.False);
        }

        // The hold of 60 is intact: 61 adopts it without executing it again.
        _db.Syncs.Clear();
        chain.Execute(B(61), commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((60UL, B(60).Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(B(60).Hash!));
            Assert.That(_db.Syncs, Is.EqualTo(new ulong?[] { 60 }));
            Assert.That(logger.Containing("from the block tree"), Is.Empty, "nothing was executed again");
        }
    }

    /// <summary>
    /// A call at the canonical tip held over the store's head runs before a restart and after it: the first call after
    /// the restart holds that block again (executed over its parent, its cached result notwithstanding), reads the
    /// parent's state and leaves the store's tag where it was. A call at a sibling of the tip is still refused, and
    /// the next block adopts the tip from that hold without executing it again.
    /// </summary>
    [Test]
    public void A_call_at_the_held_tip_runs_across_a_restart()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(20));
        using (ArkivChain chain = Open(holdHeadBlock: true, blockTree: tree))
        {
            for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
            AssertCallRuns(chain, B(20), "before the restart");
        }

        LevelLogger logger = new();
        using ArkivChain reopened = Open(holdHeadBlock: true, blockTree: tree, logs: logger.Manager);
        AssertCallRuns(reopened, B(20), "after the restart");
        AssertCallRuns(reopened, B(20), "again");
        Block sibling = RabdiFixture.Sibling(B(20));
        Assert.That(() => reopened.Call(sibling.Header, CallAt(sibling.Header)), Throws.TypeOf<ArkivNativeException>(), "a sibling of the tip");

        _db.Syncs.Clear();
        reopened.Execute(B(21), commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.LevelsOf("held again"), Is.EqualTo(new[] { "Info" }), "held again once, at the first call");
            Assert.That(reopened.Head, Is.EqualTo((20UL, B(20).Hash!)));
            Assert.That(NativeTag(reopened), Is.EqualTo(B(20).Hash!));
            Assert.That(_db.Syncs, Is.EqualTo(new ulong?[] { 20 }));
            Assert.That(logger.Containing("from the block tree"), Is.Empty, "21 adopted 20 from the call's hold");
        }
    }

    private static void AssertCallRuns(ArkivChain chain, Block tip, string when)
    {
        JsonElement response = chain.Call(tip.Header, CallAt(tip.Header));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.GetProperty("status").GetString(), Is.EqualTo("success"), when);
            Assert.That(NativeTag(chain), Is.EqualTo(tip.ParentHash!), $"{when}: the store's tag stays the committed parent");
        }
    }

    /// <summary>A plain value-less call in the environment of the block <paramref name="header"/> describes.</summary>
    private static object CallAt(BlockHeader header) => new
    {
        from = Address.Zero.ToString(),
        to = new Address("0x00000000000000000000000000000000000000c0").ToString(),
        data = "0x",
        value = "0x0",
        gas = 100_000UL,
        gasPrice = 0UL,
        nonce = 0UL,
        blockNumber = header.Number,
        timestamp = header.Timestamp,
        baseFee = 0UL,
        blockGasLimit = header.GasLimit,
        beneficiary = (header.Beneficiary ?? Address.Zero).ToString(),
    };

    /// <summary>
    /// A held tip is lost with a restart, so the next block runs it again from the block tree. In hold mode, for the
    /// single canonical child of the recorded head, that is expected: logged at Info, with no warning. A longer
    /// recovery still warns.
    /// </summary>
    [Test]
    public void Executing_the_held_tip_again_after_a_restart_is_not_a_warning()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.IsMainChain(Arg.Any<BlockHeader>()).Returns(true);
        using (ArkivChain chain = Open(holdHeadBlock: true, blockTree: tree))
        {
            for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        }

        LevelLogger healthy = new();
        using (ArkivChain reopened = Open(holdHeadBlock: true, blockTree: tree, logs: healthy.Manager))
        {
            reopened.Execute(B(21), commit: true);
            Assert.That(reopened.Head, Is.EqualTo((20UL, B(20).Hash!)));
        }

        // Restarted again, 21 is lost too; 24 then needs 21-23 executed from the tree: not the expected single block.
        LevelLogger longer = new();
        using (ArkivChain reopened = Open(holdHeadBlock: true, blockTree: tree, logs: longer.Manager))
        {
            reopened.Execute(B(24), commit: true);
            Assert.That(reopened.Head, Is.EqualTo((23UL, B(23).Hash!)));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(healthy.Containing("from the block tree").Select(e => e.Level), Is.EqualTo(new[] { "Info" }));
            Assert.That(healthy.Containing("Arkiv").Where(e => e.Level == "Warn"), Is.Empty, "no warning at all");
            Assert.That(longer.Containing("from the block tree").Select(e => e.Level), Is.EqualTo(new[] { "Warn" }));
        }
    }

    /// <summary>
    /// Two store copies at one height, the other branch's sorting first: a fork restore takes the copy on its own
    /// ancestry and never tries the other.
    /// </summary>
    [Test]
    public void A_restore_takes_the_copy_on_its_ancestry_over_a_same_height_sibling()
    {
        Block sibling50 = SiblingSortingAbove(B(50)), fork52 = RabdiFixture.Sibling(B(52));
        _tree[sibling50.Hash!] = sibling50;
        _tree[fork52.Hash!] = fork52;
        string other = Path.Combine(_directory, "other");
        using (ArkivChain side = RabdiFixture.OpenChain(other, new MemDb(), RabdiFixture.BlockTreeOver(_tree), checkpointInterval: 50))
        {
            for (int n = 1; n < 50; n++) side.Execute(B(n), commit: true);
            side.Execute(sibling50, commit: true);
        }
        string siblingCopy = Path.Combine(other, "store.checkpoints", $"{50:D12}-{sibling50.Hash}");
        string ownCopy = $"{50:D12}-{B(50).Hash}";

        LevelLogger logger = new();
        using ArkivChain chain = Open(checkpointInterval: 50, logs: logger.Manager);
        for (int n = 1; n <= 60; n++) chain.Execute(B(n), commit: true);
        string checkpoints = Path.Combine(_directory, "store.checkpoints");
        CopyDirectory(siblingCopy, Path.Combine(checkpoints, Path.GetFileName(siblingCopy)));
        Assert.That(Directory.GetDirectories(checkpoints).Select(Path.GetFileName).OrderByDescending(d => d, StringComparer.Ordinal).First(),
            Is.EqualTo(Path.GetFileName(siblingCopy)), "the other branch's copy comes first by name");

        chain.Execute(fork52, commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((52UL, fork52.Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(fork52.Hash!));
            Assert.That(logger.Containing(sibling50.Hash!.ToString()), Is.Empty, "the other branch's copy is never tried");
            Assert.That(logger.Containing(ownCopy).Length + logger.Containing("restoring a store copy").Length, Is.GreaterThan(0), "a copy was restored");
        }
    }

    /// <summary>
    /// Two sibling blocks, one GolemDB root under two hashes, each keep their own local trie root, read from disk after
    /// an import, a restore and a reopen: the arkiv database is RocksDB on disk, closed and opened again, as is the
    /// native store.
    /// </summary>
    [Test]
    public void Sibling_trie_roots_are_read_from_disk_after_import_restore_and_reopen()
    {
        Block sibling55 = RabdiFixture.Sibling(B(55)), fork52 = RabdiFixture.Sibling(B(52));
        _tree[sibling55.Hash!] = sibling55;
        _tree[fork52.Hash!] = fork52;
        Hash256 root55 = Keccak.Compute("block 55's trie root"), rootSibling = Keccak.Compute("block 55' trie root");
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 50);
        InitConfig init = new() { BaseDbPath = _directory };
        using Nethermind.Db.Rocks.HyperClockCacheWrapper cache = new();
        using (IDb written = OpenDiskDatabase(cache))
        using (ArkivChain chain = RabdiFixture.OpenChain(config, init, written, RabdiFixture.BlockTreeOver(_tree)))
        {
            for (int n = 1; n <= 60; n++)
            {
                using ArkivImport import = chain.BeginImport(B(n), commit: true);
                if (n == 55) import.MapRoot(B(55).Hash!, root55);
                import.Accept();
            }
            chain.MapRoot(sibling55.Hash!, rootSibling);
            chain.Execute(fork52, commit: true);
            Assert.That(chain.Head, Is.EqualTo((52UL, fork52.Hash!)), "restored onto 52'");
        }

        using IDb readBack = OpenDiskDatabase(cache);
        using ArkivChain reopened = RabdiFixture.OpenChain(config, init, readBack, RabdiFixture.BlockTreeOver(_tree));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(B(55).StateRoot, Is.EqualTo(sibling55.StateRoot), "one GolemDB root");
            Assert.That(reopened.TrieRootOf(B(55).Hash), Is.EqualTo(root55));
            Assert.That(reopened.TrieRootOf(sibling55.Hash), Is.EqualTo(rootSibling));
        }
    }

    /// <summary>
    /// Entities tied on expiry, created out of key order, are named by the purge through the managed entry in
    /// arkiv-reth's order (expiry, then key); before they expire the selection is empty. Rabdi's own 100-block
    /// creations, signed again on the dev chain and taken in one block, make the tie.
    /// </summary>
    [Test]
    public async Task The_purge_names_keys_tied_on_expiry_in_key_order()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Transaction[] creates = [.. new[] { 539, 547, 563, 567, 569 }.Select((n, i) => SignedAgain(RabdiFixture.Blocks[n - 1].Transactions[1], (ulong)i))];
        Block created = await host.ProduceAndImport(creates);
        // The next block commits the held one, so its entities are in the store's committed index.
        await host.ProduceAndImport();
        Hash256[] inCreationOrder = [.. host.Receipts(created).Skip(1)
            .Select(r => r.Logs!.First(l => l.Address == RabdiFixture.ArkivAddress && l.Topics.Length > 1).Topics[1])];
        Hash256[] inKeyOrder = [.. inCreationOrder.OrderBy(k => k.ToString(), StringComparer.Ordinal)];
        ulong expiry = created.Number + 100;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.Transactions, Has.Length.EqualTo(creates.Length + 1), "the purge, then every creation");
            Assert.That(inCreationOrder, Is.Not.EqualTo(inKeyOrder), "created out of key order");
            Assert.That(host.Chain.PurgeKeys(expiry - 1), Is.Empty, "nothing has expired before");
            Assert.That(host.Chain.PurgeKeys(expiry), Is.EqualTo(inKeyOrder));
        }
    }

    /// <summary>
    /// A database kept before the history-tracking stamp is not rebuilt by a call that attempts no change of the store.
    /// While the block tree is behind the recorded head and a header below it is briefly missing, a cached block run
    /// again, a read-only run, a preparation over the current head or over an unknown parent, and a preparation refused
    /// before it attempts any change (no store copy for a fork below the head, no body for the first block to replay)
    /// run no rebuild and leave the database unstamped: once every header is back and the chain is reopened, the first
    /// past read rebuilds and finds the history complete. A call that attempts an adoption rebuilds before the block's
    /// intent, even when the adoption then fails (see the adoption-failure test below).
    /// </summary>
    [TestCase("cached import")]
    [TestCase("cached read-only run")]
    [TestCase("read-only run on the head")]
    [TestCase("preparation over the head")]
    [TestCase("preparation over an unknown parent")]
    [TestCase("preparation refused for want of a store copy")]
    [TestCase("preparation refused for want of a body to replay")]
    public void A_call_that_changes_nothing_leaves_a_legacy_archive_unstamped(string call)
    {
        IBlockTree tree = WriteLegacyArchiveWithAHeaderMissing();
        LevelLogger logger = new();
        using (ArkivChain restarted = Open(blockTree: tree, logs: logger.Manager))
        {
            switch (call)
            {
                case "cached import":
                    Assert.That(restarted.Execute(B(2), commit: true).StateRoot, Is.EqualTo(B(2).StateRoot));
                    break;
                case "cached read-only run":
                    Assert.That(restarted.Execute(B(2), commit: false).StateRoot, Is.EqualTo(B(2).StateRoot));
                    break;
                case "read-only run on the head":
                    Assert.That(restarted.Execute(B(5), commit: false).StateRoot, Is.EqualTo(B(5).StateRoot));
                    break;
                case "preparation over the head":
                    restarted.PrepareBuild(B(5).Header);
                    break;
                case "preparation refused for want of a store copy":
                    // A child of 1 forks below the head at 4, and no store copy was ever made.
                    Assert.That(() => restarted.PrepareBuild(B(2).Header),
                        Throws.InvalidOperationException.With.Message.Contains("no store copy lies on the new branch"));
                    break;
                case "preparation refused for want of a body to replay":
                    tree.FindBlock(B(5).Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns((Block?)null);
                    Assert.That(() => restarted.PrepareBuild(B(6).Header),
                        Throws.InvalidOperationException.With.Message.Contains("has no body to replay"));
                    break;
                default:
                    _tree.Remove(B(5).Hash!);
                    Assert.Throws<InvalidOperationException>(() => restarted.PrepareBuild(B(6).Header));
                    break;
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(restarted.Head, Is.EqualTo((4UL, B(4).Hash!)));
                Assert.That(NativeTag(restarted), Is.EqualTo(B(4).Hash));
                Assert.That(_db[HistoryTrackingKey], Is.Null, "nothing changed, so nothing was rebuilt");
                Assert.That(_db[UnknownHistoryKey], Is.Null);
                Assert.That(logger.Containing("predates entity-history tracking; rebuilding"), Is.Empty);
            }
        }

        // Every header back and the block tree caught up: the first admitted read rebuilds over the whole ancestry.
        _tree[B(3).Hash!] = B(3);
        tree.Head.Returns(B(4));
        using ArkivChain reopened = Open(blockTree: tree);
        ResultWrapper<JsonElement?> past = new ArkivRpcModule(reopened, tree).arkiv_debugEntityExists(Keccak.Zero, "1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(past.Result.ResultType, Is.EqualTo(ResultType.Success), "block 1 is not refused");
            Assert.That(past.Data?.GetBoolean(), Is.False);
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(_db[UnknownHistoryKey], Is.Null);
        }
    }

    /// <summary>
    /// A call that changes the store rebuilds an older database's entity history first. A header below the recorded
    /// head is missing, so nothing below it is tied to the recorded branch: history stays unknown from block 1. With
    /// holding on, an accepted import changes nothing until its child adopts it. A preparation that finds no body for a
    /// block further up is refused only after the blocks below it were replayed, so their adoption and its rebuild stay.
    /// </summary>
    [TestCase(false, "import")]
    [TestCase(false, "preparation")]
    [TestCase(false, "preparation refused for want of a body after a replayed block")]
    [TestCase(true, "import")]
    public void A_call_that_moves_the_store_rebuilds_a_legacy_archive_first(bool holdHeadBlock, string call)
    {
        IBlockTree tree = WriteLegacyArchiveWithAHeaderMissing();
        LevelLogger logger = new();
        using ArkivChain restarted = Open(holdHeadBlock: holdHeadBlock, blockTree: tree, logs: logger.Manager);
        if (call == "preparation")
        {
            restarted.PrepareBuild(B(6).Header);
        }
        else if (call != "import")
        {
            tree.FindBlock(B(6).Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns((Block?)null);
            Assert.That(() => restarted.PrepareBuild(B(7).Header),
                Throws.InvalidOperationException.With.Message.Contains("has no body to replay"));
        }
        else
        {
            restarted.Execute(B(5), commit: true);
            if (holdHeadBlock)
            {
                Assert.That(_db[HistoryTrackingKey], Is.Null, "a held block changes nothing yet");
                restarted.Execute(B(6), commit: true);
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restarted.Head, Is.EqualTo((5UL, B(5).Hash!)));
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(_db[UnknownHistoryKey], Is.EqualTo(HeightBytes(1)), "nothing below a missing header is tied to the recorded branch");
            Assert.That(logger.LevelsOf("a header between its recorded head and genesis is missing"), Is.EqualTo(new[] { "Warn" }));
        }
    }

    /// <summary>
    /// A preparation that restores a store copy changes the store, so an older database's entity history is rebuilt
    /// then, over the restored head: the header missing above the copy is not on the restored branch, and the history
    /// of blocks 1 and 2 is proven complete by their cached results.
    /// </summary>
    [Test]
    public void A_preparation_that_restores_a_copy_rebuilds_a_legacy_archive_from_the_restored_head()
    {
        Block fork3 = RabdiFixture.Sibling(B(3));
        _tree[fork3.Hash!] = fork3;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = Open(checkpointInterval: 2, blockTree: tree))
        {
            for (int n = 1; n <= 4; n++) chain.Execute(B(n), commit: true);
        }
        _db[HistoryTrackingKey] = null;
        _tree.Remove(B(3).Hash!);

        LevelLogger logger = new();
        using ArkivChain restarted = Open(checkpointInterval: 2, blockTree: tree, logs: logger.Manager);
        restarted.PrepareBuild(fork3.Header);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restarted.Head, Is.EqualTo((2UL, B(2).Hash!)), "the copy at 2 is restored");
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(_db[UnknownHistoryKey], Is.Null, "the missing header is above the restored head");
            Assert.That(logger.LevelsOf("the entity history of blocks 1 to 2 is complete"), Is.EqualTo(new[] { "Info" }));
        }
    }

    /// <summary>
    /// The read-only overlay of Init.DiagnosticMode=ReadOnlyDb keeps its writes in memory over the rows on disk, so it
    /// can remove neither an older writer's history rows nor its unknown-history height. Whatever keys the database
    /// holds (here no history row, with or without history unknown from block 1), the rebuild is refused before any
    /// work, with one warning: no stamp, nothing called complete, and past reads answer -32006. As the warning says, a
    /// reopen arms another attempt, which the next eligible read runs: over the database itself, which keeps its writes,
    /// that attempt passes the rebuild's checks, and block 1 is served.
    /// </summary>
    [TestCase(true, TestName = "A_read_only_overlay_refuses_the_rebuild_before_any_work(history unknown from 1)")]
    [TestCase(false, TestName = "A_read_only_overlay_refuses_the_rebuild_before_any_work(no unknown height)")]
    public void A_read_only_overlay_refuses_the_rebuild_before_any_work(bool olderCutoff)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = Open(blockTree: tree))
        {
            for (int n = 1; n <= 3; n++) chain.Execute(B(n), commit: true);
        }
        // As an older writer could leave it: no stamp and no history row.
        _db[HistoryTrackingKey] = null;
        foreach (byte[] key in _db.GetAllKeys().Where(k => k[0] is 0x03 or 0x04).ToArray()) _db[key] = null;
        if (olderCutoff) _db[UnknownHistoryKey] = HeightBytes(1);
        tree.Head.Returns(B(3));

        LevelLogger logger = new();
        using (ReadOnlyDb overlay = new(_db, createInMemWriteStore: true))
        using (ArkivChain reader = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, overlay, tree, logger.Manager))
        {
            ArkivRpcModule rpc = new(reader, tree);
            ResultWrapper<JsonElement?> past = rpc.arkiv_debugEntityExists(Keccak.Zero, "1");
            ResultWrapper<JsonElement?> latest = rpc.arkiv_debugEntityExists(Keccak.Zero);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(past.ErrorCode, Is.EqualTo(-32006));
                Assert.That(latest.Result.ResultType, Is.EqualTo(ResultType.Success), "reads at the committed head are unaffected");
                Assert.That(overlay.Get(HistoryTrackingKey), Is.Null, "nothing claims the archive complete");
                Assert.That(logger.LevelsOf("cannot be rebuilt: it is the read-only overlay"), Is.EqualTo(new[] { "Warn" }));
                Assert.That(logger.LevelsOf(RetryAdvice), Is.EqualTo(new[] { "Warn" }));
                Assert.That(logger.Containing("then rebuilds"), Is.Empty, "the warning promises no rebuild");
                Assert.That(logger.Containing("is complete"), Is.Empty);
                Assert.That(logger.Containing("predates entity-history tracking; rebuilding"), Is.Empty, "refused before any work");
            }
        }

        using ArkivChain reopened = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, _db, tree);
        ResultWrapper<JsonElement?> served = new ArkivRpcModule(reopened, tree).arkiv_debugEntityExists(Keccak.Zero, "1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(served.Result.ResultType, Is.EqualTo(ResultType.Success), "the first past read after the reopen rebuilds");
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(_db[UnknownHistoryKey], Is.Null);
        }
    }

    /// <summary>
    /// A reopen of a database whose rebuild was refused only arms another attempt: over a database that keeps its
    /// writes but whose key scan still comes in descending order, the first past read after the reopen runs the rebuild,
    /// which is refused again with the same warning, and no stamp is written. Once the scan is in order, the first past
    /// read after the next reopen passes the rebuild's checks, writes the stamp and is served.
    /// </summary>
    [Test]
    public void A_reopen_retries_a_refused_rebuild_and_past_reads_resume_only_once_it_passes()
    {
        DescendingScanDb db = new();
        // Through the second block that changes entities: at least two snapshot rows for the scan to compare.
        int head = RabdiFixture.EntityBlockIndexes.Skip(1).First() + 1;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree))
        {
            for (int n = 1; n <= head; n++) chain.Execute(B(n), commit: true);
        }
        db[HistoryTrackingKey] = null;
        db.Descending = true;
        tree.Head.Returns(B(head));

        List<int> refusedCodes = [];
        List<string[]> warnings = [];
        List<string[]> advice = [];
        for (int start = 0; start < 2; start++)
        {
            LevelLogger logger = new();
            using ArkivChain reopened = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree, logger.Manager);
            refusedCodes.Add(new ArkivRpcModule(reopened, tree).arkiv_debugEntityExists(Keccak.Zero, "1").ErrorCode);
            warnings.Add(logger.LevelsOf("cannot be rebuilt: its key scan is not in strictly ascending order"));
            advice.Add(logger.LevelsOf(RetryAdvice));
        }
        byte[]? stampAfterRefusals = db[HistoryTrackingKey];

        db.Descending = false;
        using ArkivChain passing = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree);
        ResultWrapper<JsonElement?> served = new ArkivRpcModule(passing, tree).arkiv_debugEntityExists(Keccak.Zero, "1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusedCodes, Is.EqualTo(new[] { -32006, -32006 }), "past reads after the first start and after the reopen");
            Assert.That(warnings, Is.EqualTo(new[] { new[] { "Warn" }, new[] { "Warn" } }), "refused again after the reopen");
            Assert.That(advice, Is.EqualTo(new[] { new[] { "Warn" }, new[] { "Warn" } }));
            Assert.That(stampAfterRefusals, Is.Null, "nothing claims the archive complete");
            Assert.That(served.Result.ResultType, Is.EqualTo(ResultType.Success), "the attempt that passes the checks serves block 1");
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
        }
    }

    /// <summary>
    /// The EntityHistory help says what the warning on a refused rebuild says: a reopen arms another attempt, and past
    /// reads resume only if it passes the rebuild's checks; it promises no rebuild.
    /// </summary>
    [Test]
    public void The_history_help_says_a_reopen_only_retries_a_refused_rebuild()
    {
        string help = typeof(IArkivConfig).GetProperty(nameof(IArkivConfig.EntityHistory))!.GetCustomAttribute<ConfigItemAttribute>()!.Description;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(help, Does.Contain(RetryAdvice));
            Assert.That(help, Does.Not.Contain("then rebuilds"));
        }
    }

    /// <summary>
    /// A database that keeps an unknown-history height the rebuild removes: every cached result reaches its header's root,
    /// but history unknown from block 1, left by an older writer, still reads back. Nothing calls the archive complete:
    /// one warning, no stamp written, so that a later start arms the check again, and past reads answer -32006.
    /// </summary>
    [Test]
    public void A_rebuild_whose_unknown_height_does_not_read_back_is_not_certified()
    {
        CutoffKeepingDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree))
        {
            for (int n = 1; n <= 4; n++) chain.Execute(B(n), commit: true);
        }
        db[HistoryTrackingKey] = null;
        db[UnknownHistoryKey] = HeightBytes(1);
        db.KeepUnknownHeight = true;
        tree.Head.Returns(B(4));

        LevelLogger logger = new();
        using ArkivChain upgraded = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree, logger.Manager);
        ResultWrapper<JsonElement?> past = new ArkivRpcModule(upgraded, tree).arkiv_debugEntityExists(Keccak.Zero, "1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(past.ErrorCode, Is.EqualTo(-32006));
            Assert.That(db[HistoryTrackingKey], Is.Null, "nothing claims the archive complete");
            Assert.That(logger.Containing("is complete"), Is.Empty);
            Assert.That(logger.LevelsOf("it wrote none and reads block 1"), Is.EqualTo(new[] { "Warn" }));
        }
    }

    /// <summary>
    /// The process stops right after the rebuild's stamp reaches a database that keeps an older writer's unknown-history
    /// height. The height is read back before any stamp is written, so there is none to stop after: after a restart
    /// over a database that keeps its writes, the first past read rebuilds again, and block 1 is served.
    /// </summary>
    [Test]
    public void A_stop_after_the_stamp_leaves_no_certified_height_that_does_not_read_back()
    {
        CutoffKeepingDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree))
        {
            for (int n = 1; n <= 4; n++) chain.Execute(B(n), commit: true);
        }
        db[HistoryTrackingKey] = null;
        db[UnknownHistoryKey] = HeightBytes(1);
        db.KeepUnknownHeight = true;
        db.StopAfterStamp = true;
        tree.Head.Returns(B(4));

        using (ArkivChain stopped = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree))
        {
            try
            {
                new ArkivRpcModule(stopped, tree).arkiv_debugEntityExists(Keccak.Zero, "1");
            }
            catch (IOException)
            {
                // The process stops here, with the database as the stamp's write left it.
            }
        }

        db.KeepUnknownHeight = false;
        db.StopAfterStamp = false;
        using ArkivChain restarted = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree);
        ResultWrapper<JsonElement?> past = new ArkivRpcModule(restarted, tree).arkiv_debugEntityExists(Keccak.Zero, "1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(past.Result.ResultType, Is.EqualTo(ResultType.Success), "block 1 is not refused");
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(db[UnknownHistoryKey], Is.Null);
        }
    }

    /// <summary>
    /// The rebuild of an older database runs before a block's intent, here over a header still missing, and the
    /// adoption then fails before the store takes the block: the WAL sync of its intent fails, as a stop there would
    /// leave it. Neither head moves, so nothing is certified: no stamp, and no cutoff logged. Once every header is back,
    /// the reopened chain only arms the rebuild; the first past read runs it, and block 1 is served.
    /// </summary>
    [TestCase("import")]
    [TestCase("replay")]
    public void An_adoption_that_fails_before_the_store_takes_its_block_certifies_no_rebuild(string call)
    {
        IBlockTree tree = WriteLegacyArchiveWithAHeaderMissing();
        LevelLogger logger = new();
        using (ArkivChain restarted = Open(blockTree: tree, logs: logger.Manager))
        {
            _db.FailSyncAfterIntentFor = B(5).Hash;
            if (call == "import") Assert.Throws<IOException>(() => restarted.Execute(B(5), commit: true));
            else Assert.Throws<IOException>(() => restarted.PrepareBuild(B(6).Header));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(logger.Containing("predates entity-history tracking; rebuilding"), Has.Length.EqualTo(1), "the rebuild ran first");
                Assert.That(restarted.Head, Is.EqualTo((4UL, B(4).Hash!)));
                Assert.That(NativeTag(restarted), Is.EqualTo(B(4).Hash));
                Assert.That(_db[HistoryTrackingKey], Is.Null, "nothing was adopted, so nothing is certified");
                Assert.That(logger.Containing("entity history is unknown from block"), Is.Empty);
                Assert.That(restarted.IsEntityHistoryUnavailable(1), Is.True, "past reads still wait for a certified rebuild");
            }
        }

        _tree[B(3).Hash!] = B(3);
        tree.Head.Returns(B(4));
        using ArkivChain reopened = Open(blockTree: tree);
        ResultWrapper<JsonElement?> past = new ArkivRpcModule(reopened, tree).arkiv_debugEntityExists(Keccak.Zero, "1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(past.Result.ResultType, Is.EqualTo(ResultType.Success), "block 1 is not refused");
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(_db[UnknownHistoryKey], Is.Null);
        }
    }

    /// <summary>
    /// Blocks 1-4 imported, then the history-tracking stamp removed, as an earlier version left the database. After the
    /// restart the block tree is behind, at 1, and the header of 3 is not there yet.
    /// </summary>
    private IBlockTree WriteLegacyArchiveWithAHeaderMissing()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = Open(blockTree: tree))
        {
            for (int n = 1; n <= 4; n++) chain.Execute(B(n), commit: true);
        }
        _db[HistoryTrackingKey] = null;
        tree.Head.Returns(B(1));
        _tree.Remove(B(3).Hash!);
        return tree;
    }

    /// <summary>
    /// The arkiv database in RocksDB under the test directory, as a node opens it: disposing it closes its files, and
    /// opening it again reads them back.
    /// </summary>
    private IDb OpenDiskDatabase(Nethermind.Db.Rocks.HyperClockCacheWrapper cache)
    {
        Nethermind.Db.Rocks.Config.DbConfig dbConfig = new();
        Nethermind.Db.Rocks.Config.RocksDbConfigFactory configs = new(dbConfig, new PruningConfig(),
            new Nethermind.Core.Test.TestHardwareInfo(1_073_741_824L), LimboLogs.Instance, validateConfig: false);
        Nethermind.Db.Rocks.RocksDbFactory factory = new(configs, dbConfig, cache, new Testably.Abstractions.RealFileSystem(), LimboLogs.Instance, _directory);
        return factory.CreateDb(new DbSettings("arkiv", "arkiv-managed"));
    }

    private static byte[] HeightBytes(ulong height)
    {
        byte[] bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, height);
        return bytes;
    }

    private static Transaction SignedAgain(Transaction original, ulong nonce) => Build.A.Transaction
        .WithType(TxType.EIP1559)
        .WithChainId(ArkivHost.ChainId)
        .WithNonce(nonce)
        .WithTo(original.To)
        .WithData(original.Data.ToArray())
        .WithGasLimit(original.GasLimit)
        .WithMaxFeePerGas(10 * Unit.GWei)
        .WithMaxPriorityFeePerGas(Unit.GWei)
        .SignedAndResolved(ArkivHost.Ecdsa, ArkivHost.Keys[0])
        .TestObject;

    /// <summary>A sibling of <paramref name="block"/> whose hash sorts above its own.</summary>
    private static Block SiblingSortingAbove(Block block)
    {
        Block sibling = RabdiFixture.Sibling(block);
        while (string.CompareOrdinal(sibling.Hash!.ToString(), block.Hash!.ToString()) <= 0) sibling = RabdiFixture.Sibling(sibling);
        return sibling;
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (string directory in Directory.GetDirectories(from)) CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
    }

    private static byte[] Apply(ArkivBuildSession build, Transaction tx) =>
        build.Apply(Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping), tx.SenderAddress!.Bytes);

    /// <summary>
    /// A database that records, for every WAL sync, the block the pending marker named as it ran, and can fail the sync
    /// of one block's intent: a stop between the intent and the native adoption.
    /// </summary>
    private sealed class IntentDb : MemDb
    {
        private ulong? _pending;
        private bool _failNextSync;

        public List<ulong?> Syncs { get; } = [];

        public Hash256? FailSyncAfterIntentFor { get; set; }

        /// <summary>The WAL sync of this block's intent waits, inside the execution lock, until <see cref="ReleaseSync"/> is set.</summary>
        public Hash256? HoldSyncAfterIntentFor { get; set; }

        public ManualResetEventSlim SyncHeld { get; } = new();

        public ManualResetEventSlim ReleaseSync { get; } = new();

        private bool _holdNextSync;

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (key.SequenceEqual(PendingKey))
            {
                _pending = value is null ? null : BinaryPrimitives.ReadUInt64BigEndian(value);
                if (value is not null && FailSyncAfterIntentFor is { } failing && failing.Bytes.SequenceEqual(value.AsSpan(sizeof(ulong), Hash256.Size)))
                {
                    _failNextSync = true;
                    FailSyncAfterIntentFor = null;
                }
                if (value is not null && HoldSyncAfterIntentFor is { } holding && holding.Bytes.SequenceEqual(value.AsSpan(sizeof(ulong), Hash256.Size)))
                {
                    _holdNextSync = true;
                    HoldSyncAfterIntentFor = null;
                }
            }
            base.Set(key, value, flags);
        }

        public override void Flush(bool onlyWal = false)
        {
            if (!onlyWal) return;
            Syncs.Add(_pending);
            if (_holdNextSync)
            {
                _holdNextSync = false;
                SyncHeld.Set();
                ReleaseSync.Wait(TimeSpan.FromSeconds(60));
            }
            if (!_failNextSync) return;
            _failNextSync = false;
            throw new IOException("injected stop after an adoption intent");
        }
    }

    /// <summary>
    /// A database that, once told to, drops every removal of the unknown-history height, and can stop the process right
    /// after a history-tracking stamp is written.
    /// </summary>
    private sealed class CutoffKeepingDb : MemDb
    {
        public bool KeepUnknownHeight { get; set; }

        public bool StopAfterStamp { get; set; }

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (KeepUnknownHeight && value is null && key.SequenceEqual(UnknownHistoryKey)) return;
            base.Set(key, value, flags);
            if (StopAfterStamp && value is not null && key.SequenceEqual(HistoryTrackingKey)) throw new IOException("injected stop right after a stamp is written");
        }
    }

    /// <summary>A database whose key scan, once told to, comes in descending order; every write takes.</summary>
    private sealed class DescendingScanDb : MemDb, IDb
    {
        public bool Descending { get; set; }

        IEnumerable<byte[]> IDb.GetAllKeys(bool ordered) => Descending ? base.GetAllKeys(ordered).Reverse() : base.GetAllKeys(ordered);
    }
}
