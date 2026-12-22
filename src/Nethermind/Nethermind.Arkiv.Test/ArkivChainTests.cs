// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary><see cref="ArkivChain"/> on real Rabdi blocks over a store on disk: the roots it reaches, and the store kept in step with the chain.</summary>
[TestFixture]
[NonParallelizable]
public class ArkivChainTests : RabdiTestBase
{
    private MemDb _db = null!;

    [SetUp]
    public void SetUp() => _db = new MemDb();

    private ArkivChain Open(ulong checkpointInterval = 0, bool holdHeadBlock = false, bool entityHistory = true, IBlockTree? blockTree = null, ILogManager? logs = null) =>
        OpenNode(_db, checkpointInterval, holdHeadBlock, entityHistory, blockTree, logs);

    [Test]
    public void Opens_at_the_networks_genesis()
    {
        using ArkivChain chain = Open();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.GenesisHash, Is.EqualTo(RabdiFixture.GenesisHash));
            Assert.That(chain.GenesisRoot, Is.EqualTo(RabdiFixture.GenesisRoot));
            Assert.That(chain.Head, Is.EqualTo((0UL, RabdiFixture.GenesisHash)));
        }
    }

    /// <summary>As Nethermind finds it: the embedded one, not a file of its name in the working directory.</summary>
    [TestCase("chainspec/rabdi.json")]
    [TestCase("rabdi")]
    public void The_genesis_is_read_from_the_chain_spec_Nethermind_loads(string chainSpecPath)
    {
        Directory.CreateDirectory(Path.Combine(_directory, "chainspec"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "TestData", "arkiv-dev-genesis.json"), Path.Combine(_directory, "chainspec", "rabdi.json"));
        string workingDirectory = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(_directory);
            using ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { ChainSpecPath = chainSpecPath }, _db, RabdiFixture.BlockTreeOver(_tree));
            Assert.That(chain.GenesisHash, Is.EqualTo(RabdiFixture.GenesisHash));
        }
        finally
        {
            Directory.SetCurrentDirectory(workingDirectory);
        }
    }

    [Test]
    public void Every_block_reaches_its_headers_state_root_receipts_root_and_gas()
    {
        using ArkivChain chain = Open();
        foreach (Block block in RabdiFixture.Blocks)
        {
            ArkivBlockResult result = chain.Execute(block, commit: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.StateRoot, Is.EqualTo(block.StateRoot!), $"block {block.Number}");
                Assert.That(result.GasUsed, Is.EqualTo(block.GasUsed), $"block {block.Number}");
                Assert.That(result.RequestsEmpty, Is.True);
                Assert.That(ReceiptsRoot(block, result), Is.EqualTo(block.ReceiptsRoot!), $"block {block.Number}");
            }
        }
        Assert.That(chain.Head, Is.EqualTo((700UL, B(700).Hash!)));
    }

    [Test]
    public void Entity_transactions_log_and_touch_entities()
    {
        using ArkivChain chain = Open();
        int first = RabdiFixture.EntityBlockIndexes.First();
        chain.ExecuteBlocks(1, first);
        ArkivBlockResult result = chain.Execute(RabdiFixture.Blocks[first], commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Receipts.Skip(1).SelectMany(r => r.Logs).Any(), Is.True);
            Assert.That(result.Receipts.SelectMany(r => r.Logs).All(l => l.Address == RabdiFixture.ArkivAddress), Is.True);
            Assert.That(result.Entities, Is.Not.Empty);
        }
    }

    [TestCase("another state root", "state root mismatch")]
    [TestCase("a withdrawal", "withdrawals")]
    public void An_invalid_block_is_refused_and_commits_nothing(string with, string refusal)
    {
        using ArkivChain chain = Open();
        BlockHeader header = B(1).Header.Clone();
        Withdrawal[] withdrawals = [];
        if (with == "a withdrawal") withdrawals = [new Withdrawal { Index = 0, ValidatorIndex = 1, Address = RabdiFixture.PurgeCaller, AmountInGwei = 1 }];
        else header.StateRoot = Keccak.Compute("not the root");
        header.Hash = header.CalculateHash();

        InvalidBlockException refused = Assert.Throws<InvalidBlockException>(() => chain.Execute(new Block(header, new BlockBody(B(1).Transactions, [], withdrawals)), commit: true))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.Message, Does.Contain(refusal));
            Assert.That(chain.Head.Number, Is.Zero);
            Assert.That(chain.Execute(B(1), commit: true).StateRoot, Is.EqualTo(B(1).StateRoot!));
        }
    }

    [Test]
    public void A_read_only_run_leaves_the_store_where_it_was()
    {
        using ArkivChain chain = Open();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Execute(B(1), commit: false).StateRoot, Is.EqualTo(B(1).StateRoot!));
            Assert.That(chain.Head.Number, Is.EqualTo(0));
        }
        chain.Execute(B(1), commit: true);
        Assert.That(chain.Head.Number, Is.EqualTo(1));
    }

    [Test]
    public void After_a_restart_committed_blocks_replay_and_the_chain_continues()
    {
        using (ArkivChain chain = Open()) chain.ExecuteBlocks(1, 300);

        using ArkivChain reopened = Open();
        Assert.That(reopened.Head, Is.EqualTo((300UL, B(300).Hash!)));
        // Processed again, a block is answered from what was committed.
        ArkivBlockResult replayed = reopened.Execute(B(150), commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replayed.StateRoot, Is.EqualTo(B(150).StateRoot!));
            Assert.That(reopened.Head.Number, Is.EqualTo(300));
            Assert.That(reopened.Execute(B(301), commit: true).StateRoot, Is.EqualTo(B(301).StateRoot!));
        }
    }

    [Test]
    public void A_store_behind_the_chain_is_brought_forward_from_the_block_tree()
    {
        using ArkivChain chain = Open();
        chain.ExecuteBlocks(1, 100);

        // Say, the store directory was restored from an older copy.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Execute(B(200), commit: true).StateRoot, Is.EqualTo(B(200).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((200UL, B(200).Hash!)));
        }
    }

    [Test]
    public void A_store_copy_that_cannot_be_made_is_removed_and_the_imports_go_on()
    {
        LevelLogger logger = new();
        bool full = true;
        // The check of the free space stands for any step that fails after a part of the copy was written.
        using ArkivChain chain = OpenNode(_db, checkpointInterval: 5, logs: logger.Manager, availableSpace: directory =>
        {
            if (full) File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "next.partial")).FullName, "mdbx.dat"), "x");
            return full ? 0 : long.MaxValue;
        });

        chain.ExecuteBlocks(1, 7);
        using (Assert.EnterMultipleScope())
        {
            AssertHead(chain, B(7));
            Assert.That(logger.LevelsOf("making a store copy failed"), Is.EqualTo(new[] { "Error" }));
            Assert.That(Directory.GetDirectories(chain.StoreDirectory + ".checkpoints"), Is.Empty);
        }

        full = false;
        chain.ExecuteBlocks(8, 10);
        Assert.That(Directory.Exists(CheckpointAt(10)), Is.True, "the next one that is due");
    }

    [Test]
    public void A_reorg_below_the_head_restores_a_store_copy_and_replays()
    {
        using ArkivChain chain = Open(checkpointInterval: 50);
        chain.ExecuteBlocks(1, 120);

        // What an attempt stopped halfway left where the copy is staged is not part of the restored store.
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(chain.StoreDirectory + ".restore-staging").FullName, "leftover"), "x");
        Block fork101 = AddToTree(RabdiFixture.Sibling(B(101)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Execute(fork101, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((101UL, fork101.Hash!)));
            Assert.That(File.Exists(Path.Combine(chain.StoreDirectory, "leftover")), Is.False);
        }

        // And back: 121 builds on 120, through the original 101.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((121UL, B(121).Hash!)));
        }
    }

    private const string TooLarge = "too large for the free space", Unreadable = "unreadable", OfAnotherNetwork = "of another network",
        OfAnotherBlock = "of another block", OfASibling = "of a sibling with the same state root";

    [TestCase(TooLarge, "bytes free")]
    [TestCase(Unreadable, "being used by another process")]
    [TestCase(OfAnotherNetwork, nameof(ArkivNativeException))]
    [TestCase(OfAnotherBlock, "not block 100")]
    [TestCase(OfASibling, "is not the persisted head of checkpoint")]
    public void A_store_copy_that_cannot_be_restored_is_skipped_for_an_older_one(string newestIs, string failure)
    {
        LevelLogger logger = new();
        long available = long.MaxValue;
        // Only the restore can lack the space: the copy made once the fork is imported always fits.
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(_db, logs: logger.Manager, availableSpace: directory => directory.EndsWith(".checkpoints", StringComparison.Ordinal) ? long.MaxValue : available);
        using (chain)
        {
            string newest = CheckpointAt(100), older = CheckpointAt(50);
            FileStream? held = null;
            switch (newestIs)
            {
                case TooLarge:
                    available = CopyBytes(older);
                    File.WriteAllBytes(Path.Combine(newest, "padding"), new byte[Math.Max(0, available - CopyBytes(newest)) + 1]);
                    break;
                case Unreadable:
                    held = new FileStream(Path.Combine(newest, "mdbx.dat"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    break;
                case OfAnotherNetwork:
                    ArkivConfig other = RabdiFixture.Config(Path.Combine(_directory, "dev"));
                    string devGenesis = Path.Combine(AppContext.BaseDirectory, "TestData", "arkiv-dev-genesis.json");
                    RabdiFixture.OpenChain(other, new InitConfig { BaseDbPath = _directory, ChainSpecPath = devGenesis }, new MemDb(), RabdiFixture.BlockTreeOver(_tree)).Dispose();
                    Directory.Delete(newest, recursive: true);
                    RabdiFixture.CopyDirectory(Path.Combine(other.StoreDirectory!, "store"), newest);
                    break;
                case OfAnotherBlock:
                    Directory.Delete(newest, recursive: true);
                    RabdiFixture.CopyDirectory(older, newest);
                    break;
                case OfASibling:
                    Block sibling = AddToTree(RabdiFixture.Sibling(B(100)));
                    chain.ExecuteAndCopy(sibling);
                    Directory.Move(CheckpointAt(100), newest);
                    break;
            }

            ArkivBlockResult restored;
            using (held) restored = chain.ExecuteAndCopy(fork101);

            (string Level, string Text) skipped = logger.Containing("could not restore the store copy at").Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(restored.StateRoot, Is.EqualTo(B(101).StateRoot!));
                AssertHead(chain, fork101);
                Assert.That(skipped.Level, Is.EqualTo("Warn"));
                Assert.That(skipped.Text, Does.StartWith($"Arkiv: could not restore the store copy at {newest}; trying an older one: ").And.Contain(failure));
                Assert.That(logger.Containing("executing the 50 blocks after it").Single().Text, Does.Contain($"the store copy at block {B(50).Header.ToString(BlockHeader.Format.Short)}"));
                Assert.That((Directory.Exists(newest), Directory.Exists(older)), Is.EqualTo((newestIs == TooLarge, newestIs != TooLarge)),
                    "of the older copies the next one made keeps the newest that was not tried in vain");
            }

            Block fork102 = AddToTree(RabdiFixture.OnParent(B(102), fork101));
            Assert.That(chain.Execute(fork102, commit: true).StateRoot, Is.EqualTo(B(102).StateRoot!));
        }
    }

    [Test]
    public void When_no_store_copy_can_be_restored_the_last_failure_is_thrown_and_nothing_changes()
    {
        LevelLogger logger = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(_db, logs: logger.Manager);
        string newest = CheckpointAt(100), older = CheckpointAt(50);
        // Neither copy then reaches the state root its block's header records.
        SwapCopies(newest, older);
        string[] rows = Rows(_db);
        using (chain)
        {
            InvalidDataException failure = Assert.Throws<InvalidDataException>(() => chain.Execute(fork101, commit: true))!;

            (string Level, string Text)[] skipped = logger.Containing("could not restore the store copy at");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.Message, Does.Contain($"not block {B(50).Header.ToString(BlockHeader.Format.Short)}"), "the older copy's failure");
                Assert.That(failure.StackTrace, Does.Contain("ValidateCheckpointStore"), "with the trace of its own throw");
                Assert.That(skipped.Select(s => s.Level), Is.EqualTo(new[] { "Warn", "Warn" }));
                Assert.That(skipped[0].Text, Does.StartWith($"Arkiv: could not restore the store copy at {newest}; trying an older one: "));
                Assert.That(skipped[1].Text, Does.StartWith($"Arkiv: could not restore the store copy at {older}: "), "none is left to try");
                Assert.That(Directory.Exists(chain.StoreDirectory + ".restore-staging") || Directory.Exists(chain.StoreDirectory + ".restore-backup"), Is.False);
                AssertHead(chain, B(120));
                Assert.That(Rows(_db), Is.EqualTo(rows), "the head, the entity history and the journal");
            }
            Assert.That(chain.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
        }

        SwapCopies(newest, older);
        using ArkivChain reopened = Open(checkpointInterval: 50);
        Assert.That(reopened.Execute(fork101, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!), "tried again once the copies are good");
    }

    private static void SwapCopies(string first, string second)
    {
        Directory.Move(first, first + "-swap");
        Directory.Move(second, first);
        Directory.Move(first + "-swap", second);
    }

    /// <summary>The bytes a restore stages for a copy: every file but the lock files.</summary>
    private static long CopyBytes(string directory) => new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories)
        .Where(file => file.Name is not (".lock" or "mdbx.lck")).Sum(file => file.Length);

    /// <summary>A stop before the publication undoes the swap, one after it finishes the swap, in both cases before the store is opened.</summary>
    [TestCase("the live store was moved aside", 120)]
    [TestCase("the copy took its place", 120)]
    [TestCase("the swap was published", 100)]
    public void A_restore_stopped_in_its_swap_is_undone_or_finished_at_the_next_start(string stoppedAfter, int head)
    {
        using (ArkivChain chain = Open(checkpointInterval: 50)) chain.ExecuteBlocks(1, 120);
        string live = Path.Combine(_directory, "store"), backup = live + ".restore-backup", staging = live + ".restore-staging";
        bool published = stoppedAfter == "the swap was published";
        RabdiFixture.CopyDirectory(CheckpointAt(100), staging);
        _db[RestoreJournalKey] = [(byte)(published ? 2 : 1)];
        if (published) _db[HeadKey] = [.. HeightBytes(100), .. B(100).Hash!.Bytes];
        Directory.Move(live, backup);
        if (stoppedAfter != "the live store was moved aside") Directory.Move(staging, live);

        foreach (string start in (string[])["the next start", "the one after"])
        {
            using ArkivChain reopened = Open(checkpointInterval: 50);
            using (Assert.EnterMultipleScope())
            {
                AssertHead(reopened, B(head), start);
                Assert.That(Directory.Exists(backup) || Directory.Exists(staging), Is.False, start);
                Assert.That(_db[RestoreJournalKey], Is.Null, start);
            }
        }
    }

    /// <summary>A store folder that is gone, or holds no data file, is not filled with a new genesis store.</summary>
    [TestCase(null, false)]
    [TestCase(null, true)]
    [TestCase(".restore-backup", false)]
    [TestCase(".restore-staging", false)]
    public void A_missing_store_is_not_made_again_beside_progress_or_a_restore(string? leftover, bool folderLeft)
    {
        RabdiFixture.IgnoreOnWindows();
        string store = Path.Combine(_directory, "store");
        if (leftover is not null)
        {
            Directory.CreateDirectory(store + leftover);
        }
        else
        {
            using (ArkivChain chain = Open()) chain.Execute(B(1), commit: true);
            Directory.Move(store, store + ".away");
        }
        if (folderLeft) Directory.CreateDirectory(Path.Combine(store, "immutable-data"));
        string[] before = Rows(_db);

        InvalidDataException? refused = Assert.Throws<InvalidDataException>(() => Open());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain($"the store at {store} is missing").And.Contain("refusing to create a new genesis store"));
            Assert.That(File.Exists(Path.Combine(store, "mdbx.dat")), Is.False);
            Assert.That(Rows(_db), Is.EqualTo(before), "the head and the entity history are kept");
        }
    }

    [Test]
    public void A_store_past_genesis_beside_an_empty_arkiv_database_is_refused_at_the_start([Values] bool journal)
    {
        using (ArkivChain chain = Open()) chain.ExecuteBlocks(1, 3);

        // With a journal: of a restore stopped before it renamed anything, which the start clears before the check.
        MemDb emptied = new();
        if (journal) emptied[RestoreJournalKey] = [1];
        InvalidDataException? refused = Assert.Throws<InvalidDataException>(() => RabdiFixture.OpenChain(_directory, emptied, RabdiFixture.BlockTreeOver(_tree)));
        using ArkivChain kept = Open();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain("is past genesis").And.Contain("the arkiv database holds nothing"));
            Assert.That(emptied.GetAllKeys(), Is.Empty);
            Assert.That(kept.Head, Is.EqualTo((3UL, B(3).Hash!)), "the store opens again beside its own database");
        }
    }

    /// <summary>The configured folder may be a link to another disk, or a volume with entries of its own.</summary>
    [Test]
    public void A_restore_keeps_a_configured_folder_that_is_a_link_and_its_other_entries()
    {
        string volume = Path.Combine(_directory, "volume");
        Directory.CreateDirectory(Path.Combine(volume, "lost+found"));
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.StoreDirectory = Path.Combine(_directory, "link");
        Directory.CreateSymbolicLink(config.StoreDirectory, volume);
        using ArkivChain chain = RabdiFixture.OpenChain(config, RabdiFixture.Init(_directory), _db, RabdiFixture.BlockTreeOver(_tree));
        chain.ExecuteBlocks(1, 8);
        Block fork = AddToTree(RabdiFixture.Sibling(B(7)));

        chain.Execute(fork, commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((7UL, fork.Hash!)), "restored from the copy at block 5");
            Assert.That(new DirectoryInfo(config.StoreDirectory).LinkTarget, Is.EqualTo(volume));
            Assert.That(Directory.GetFileSystemEntries(volume).Select(Path.GetFileName), Is.EquivalentTo(new[] { "lost+found", "store", "store.checkpoints" }));
        }
    }

    [Test]
    public void Restoring_a_checkpoint_removes_abandoned_entity_history_and_replays_in_order()
    {
        int firstEntityHeight = RabdiFixture.EntityBlockIndexes.First() + 1;
        Assert.That(firstEntityHeight, Is.GreaterThan(3));
        using ArkivChain chain = Open(checkpointInterval: (ulong)(firstEntityHeight - 2));
        int forkHeight = firstEntityHeight - 1;
        int endHeight = firstEntityHeight + 1;
        Dictionary<Hash256, (ulong Number, string? Json)> touched = [];
        for (int n = 1; n <= endHeight; n++)
        {
            ArkivBlockResult result = chain.ExecuteAndCopy(B(n));
            foreach (ArkivEntitySnapshot entity in result.Entities)
                if (n > forkHeight) touched[entity.Key] = ((ulong)n, Text(entity.Json));
        }
        Assert.That(touched, Is.Not.Empty);
        Dictionary<Hash256, (bool Found, string? Json)> atFork = touched.Keys.ToDictionary(key => key, key =>
        {
            (bool found, JsonElement? entity) = chain.EntityAt(key, (ulong)forkHeight);
            return (found, entity?.GetRawText());
        });

        Block fork = AddToTree(RabdiFixture.Sibling(B(forkHeight)));
        chain.Execute(fork, commit: true);
        foreach (Hash256 key in touched.Keys)
        {
            (bool found, JsonElement? entity) = chain.EntityAt(key, (ulong)endHeight);
            Assert.That((found, entity?.GetRawText()), Is.EqualTo(atFork[key]));
        }

        chain.Execute(B(endHeight + 1), commit: true);
        foreach (KeyValuePair<Hash256, (ulong Number, string? Json)> entry in touched)
        {
            (bool found, JsonElement? entity) = chain.EntityAt(entry.Key, entry.Value.Number);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True);
                Assert.That(entity?.GetRawText(), Is.EqualTo(entry.Value.Json));
            }
        }
    }

    [Test]
    public void A_second_restore_rebuilds_entity_history_from_the_new_branch_when_its_checkpoint_is_ahead()
    {
        int entityHeight = RabdiFixture.EntityBlockIndexes.First() + 1;
        ulong checkpointInterval = (ulong)Math.Min(entityHeight / 2 + 1, entityHeight - 2);
        int canonicalCheckpointHeight = (int)(((ulong)entityHeight + checkpointInterval - 1) / checkpointInterval * checkpointInterval);
        int forkHeight = entityHeight - 1;
        using ArkivChain chain = Open(checkpointInterval: checkpointInterval);
        chain.ExecuteBlocks(1, canonicalCheckpointHeight);

        Block branch = AddToTree(RabdiFixture.Sibling(B(forkHeight)));
        chain.Execute(branch, commit: true);
        branch = AddToTree(RabdiFixture.OnParent(B(entityHeight), branch));
        ArkivBlockResult branchResult = chain.Execute(branch, commit: true);
        Assert.That(branchResult.Entities, Is.Not.Empty, "the first entity block must touch an entity");
        ArkivEntitySnapshot snapshot = branchResult.Entities[0];
        ulong snapshotNumber = (ulong)entityHeight;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((ulong)canonicalCheckpointHeight, Is.GreaterThanOrEqualTo(chain.Head.Number), "the copy is ahead of the abandoned branch");
            Assert.That(Path.GetFileName(CheckpointAt(canonicalCheckpointHeight)), Is.EqualTo($"{canonicalCheckpointHeight:D12}-{B(canonicalCheckpointHeight).Hash}"));
        }

        string? expected = Text(snapshot.Json);
        _db[EntityValueKey(snapshot.Key, snapshotNumber)] = JsonSerializer.SerializeToUtf8Bytes("stale branch snapshot");

        chain.Execute(B(canonicalCheckpointHeight + 1), commit: true);

        (bool found, JsonElement? restored) = chain.EntityAt(snapshot.Key, snapshotNumber);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo(((ulong)canonicalCheckpointHeight + 1, B(canonicalCheckpointHeight + 1).Hash!)));
            Assert.That(found, Is.True);
            Assert.That(restored?.GetRawText(), Is.EqualTo(expected));
        }
    }

    [Test]
    public void Held_blocks_commit_as_their_children_arrive_and_reach_every_headers_root()
    {
        using ArkivChain chain = Open(holdHeadBlock: true);
        foreach (Block block in RabdiFixture.Blocks)
        {
            Assert.That(chain.Execute(block, commit: true).StateRoot, Is.EqualTo(block.StateRoot!), $"block {block.Number}");
        }
        Assert.That(chain.Head, Is.EqualTo((699UL, B(699).Hash!)), "the last block waits for a child");
    }

    /// <summary>A block at the tip, then a competing one at its height (arkiv#287). With no store copy, anything that needed a restore would throw.</summary>
    [Test]
    public void A_one_block_reorg_at_the_tip_needs_no_store_copy([Values] bool competitorWins)
    {
        using ArkivChain chain = Open(holdHeadBlock: true);
        chain.ExecuteBlocks(1, 20);
        Block fork20 = AddToTree(RabdiFixture.Sibling(B(20)));

        Assert.That(chain.Execute(fork20, commit: true).StateRoot, Is.EqualTo(B(20).StateRoot!));
        Block winner = competitorWins ? fork20 : B(20);
        Block child = AddToTree(competitorWins ? RabdiFixture.OnParent(B(21), fork20) : B(21));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((19UL, B(19).Hash!)), "neither block at 20 is committed yet");
            Assert.That(chain.Execute(child, commit: true).StateRoot, Is.EqualTo(B(21).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((20UL, winner.Hash!)), "the block the chain went on from committed");
        }
        Block grandchild = competitorWins ? RabdiFixture.OnParent(B(22), child) : B(22);
        Assert.That(chain.Execute(grandchild, commit: true).StateRoot, Is.EqualTo(B(22).StateRoot!));
    }

    [Test]
    public void A_managed_batch_failure_after_held_adoption_recovers_staged_entities()
    {
        FaultingMemDb db = new();
        _db = db;
        int firstEntity = RabdiFixture.EntityBlockIndexes.First();
        Block block = RabdiFixture.Blocks[firstEntity];
        IBlockTree blockTree = RabdiFixture.BlockTreeOver(_tree);
        blockTree.Head.Returns(block);
        Hash256 persistedNativeTag;
        using (ArkivChain chain = Open(checkpointInterval: block.Number, holdHeadBlock: true, blockTree: blockTree))
        {
            chain.ExecuteBlocks(1, firstEntity);
            ArkivBlockResult held = chain.Execute(block, commit: true);
            db.FailNextHeadBatch = true;
            IOException? failure = Assert.Throws<IOException>(() => chain.PrepareBuild(RabdiFixture.Blocks[firstEntity + 1].Header));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(held.Entities, Is.Not.Empty);
                Assert.That(failure, Is.Not.Null);
            }
            int readCalls = 0;
            (bool available, _, _) = chain.TryReadAtCanonical(_ =>
            {
                readCalls++;
                return null;
            });
            using (Assert.EnterMultipleScope())
            {
                Assert.That(available, Is.False);
                Assert.That(readCalls, Is.Zero);
            }
            persistedNativeTag = NativeTag(chain);
        }

        string checkpoint = Path.Combine(_directory, "store.checkpoints", $"{block.Number:D12}-{block.Hash}");
        Assert.That(Directory.Exists(checkpoint), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedNativeTag, Is.EqualTo(block.Hash!));
            Assert.That(_db.Get(PendingKey), Is.EqualTo((byte[])[.. HeightBytes(block.Number), .. block.Hash!.Bytes]));
        }

        using ArkivChain reopened = Open(checkpointInterval: block.Number, holdHeadBlock: true, blockTree: blockTree);
        reopened.Checkpointing.Wait();
        bool resultFound = reopened.TryGetResult(block.Hash!, out ArkivBlockResult? result);
        Assert.That(resultFound, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Head, Is.EqualTo((block.Number, block.Hash!)));
            Assert.That(NativeTag(reopened), Is.EqualTo(block.Hash!));
            Assert.That(Directory.Exists(checkpoint), Is.True, "the copy of the recovered block is made");
            Assert.That(result!.StateRoot, Is.EqualTo(block.StateRoot!));
        }
        Assert.That(result.Entities, Is.Not.Empty);

        ArkivEntitySnapshot snapshot = result.Entities[0];
        int reopenedReadCalls = 0;
        (bool reopenedAvailable, _, _) = reopened.TryReadAtCanonical(_ =>
        {
            reopenedReadCalls++;
            return null;
        });
        (bool entityFound, JsonElement? entity) = reopened.EntityAt(snapshot.Key, block.Number);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopenedAvailable, Is.True);
            Assert.That(reopenedReadCalls, Is.EqualTo(1));
            Assert.That(entityFound, Is.True);
            Assert.That(entity?.GetRawText(), Is.EqualTo(Text(snapshot.Json)));
        }
    }

    [Test]
    public void A_read_after_an_unrecorded_adoption_never_sees_the_child([Values] bool canonicalIsChild)
    {
        FaultingMemDb db = new();
        _db = db;
        int firstEntity = RabdiFixture.EntityBlockIndexes.First();
        Block parent = RabdiFixture.Blocks[firstEntity - 1], child = RabdiFixture.Blocks[firstEntity];
        BlockHeader next = RabdiFixture.Blocks[firstEntity + 1].Header;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(child);
        using ArkivChain chain = Open(holdHeadBlock: true, blockTree: tree);
        chain.ExecuteBlocks(1, firstEntity);
        Hash256 key = chain.Execute(child, commit: true).Entities.First(e => e.Json is not null).Key;
        ArkivRpcModule rpc = new(chain, tree);
        string atParent = parent.Number.ToString();
        JsonElement queryAtParent = JsonSerializer.SerializeToElement(new { atBlock = $"0x{parent.Number:x}" });
        Assert.That(rpc.arkiv_debugEntityExists(key, atParent).Data?.GetBoolean(), Is.False, "the child is held: its parent is still read");

        // The native store adopts the child; the batch recording it fails.
        db.FailNextHeadBatch = true;
        Assert.Throws<IOException>(() => chain.PrepareBuild(next));
        Block view = canonicalIsChild ? child : parent;
        tree.Head.Returns(view);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.arkiv_debugEntityExists(key, atParent).ErrorCode, Is.EqualTo(-32006));
            Assert.That(rpc.arkiv_query("*", queryAtParent).ErrorCode, Is.EqualTo(-32006), "the store holds the child, not the parent");
            Assert.That(() => chain.Call(view.Header, new { }), Throws.TypeOf<ArkivNativeException>().With.Message.Contains("native store head does not match"));
            Assert.That(db[PendingKey], Is.Not.Null, "reads leave the staged adoption to recovery");
        }

        // The next block's preparation records the adoption.
        tree.Head.Returns(child);
        chain.PrepareBuild(next);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((child.Number, child.Hash!)));
            Assert.That(db[PendingKey], Is.Null);
            Assert.That(rpc.arkiv_debugEntityExists(key, atParent).Data?.GetBoolean(), Is.False);
            Assert.That(rpc.arkiv_debugEntityExists(key).Data?.GetBoolean(), Is.True, "the recorded child is read at the head");
        }
    }

    [Test]
    public void A_reorg_with_no_store_copy_on_the_new_branch_is_refused([Values(11, 20)] int forkHeight)
    {
        using ArkivChain chain = Open();
        chain.ExecuteBlocks(1, 20);
        Block fork = AddToTree(RabdiFixture.Sibling(B(forkHeight)));

        InvalidOperationException? refused = Assert.Throws<InvalidOperationException>(() => chain.Execute(fork, commit: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain("no store copy"));
            Assert.That(chain.Head.Number, Is.EqualTo(20));
        }
    }

    /// <summary>Every entity is asked for at each block that touched it and at the ones just before and after.</summary>
    [Test]
    public void Entity_history_answers_at_every_past_block()
    {
        using ArkivChain chain = Open();
        Dictionary<Hash256, List<(ulong Number, byte[]? Json)>> touches = [];
        foreach (Block block in RabdiFixture.Blocks)
        {
            ArkivBlockResult result = chain.Execute(block, commit: true);
            foreach (ArkivEntitySnapshot snapshot in result.Entities)
            {
                if (!touches.TryGetValue(snapshot.Key, out List<(ulong Number, byte[]? Json)>? touched)) touches[snapshot.Key] = touched = [];
                touched.Add((block.Number, snapshot.Json));
            }
        }
        ulong head = chain.Head.Number;
        Hash256? updated = touches.FirstOrDefault(t => t.Value.Count(s => s.Json is not null) >= 2).Key;
        Hash256? removed = touches.FirstOrDefault(t => t.Value[0].Json is not null && t.Value.Skip(1).Any(s => s.Json is null)).Key;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.Not.Null, "an entity is updated after its creation");
            Assert.That(removed, Is.Not.Null, "an entity is deleted or expires after its creation");
        }

        int asked = 0;
        List<string> wrong = [];
        foreach ((Hash256 key, List<(ulong Number, byte[]? Json)> touched) in touches)
        {
            SortedSet<ulong> blocks = [];
            foreach ((ulong number, _) in touched)
            {
                blocks.Add(number - 1);
                blocks.Add(number);
                if (number < head) blocks.Add(number + 1);
            }
            foreach (ulong number in blocks)
            {
                (bool expectedFound, string? expected) = StateAt(touched, number);
                (bool found, JsonElement? entity) = chain.EntityAt(key, number);
                asked++;
                if (found != expectedFound || entity?.GetRawText() != expected) wrong.Add($"{key} at block {number}: found {found} {entity?.GetRawText()}, expected {expectedFound} {expected}");
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrong, Is.Empty, $"{wrong.Count} of {asked} answers for {touches.Count} entities differ");
            foreach (Hash256 key in new[] { touches.First().Key, updated!, removed! })
            {
                (bool expectedFound, string? expected) = StateAt(touches[key], head);
                (bool found, JsonElement? archived) = chain.EntityAt(key, head);
                JsonElement live = chain.StoreRpc("arkiv_debugEntityExists", $"[\"{key}\"]");
                Assert.That((found, archived?.GetRawText()), Is.EqualTo((expectedFound, expected)), $"the archive's entity {key} at the head");
                Assert.That(live.GetProperty("result").GetBoolean(), Is.EqualTo(archived is not null), $"GolemDB's entity {key} at the head");
            }
        }

        static (bool Found, string? Json) StateAt(List<(ulong Number, byte[]? Json)> touched, ulong number)
        {
            (bool found, string? json) = (false, null);
            foreach ((ulong at, byte[]? snapshot) in touched)
            {
                if (at > number) break;
                (found, json) = (true, Text(snapshot));
            }
            return (found, json);
        }
    }

    [Test]
    public void Rpc_refuses_past_blocks_as_the_reference_does()
    {
        using ArkivChain chain = Open();
        chain.ExecuteBlocks(1, 10);
        JsonElement past = chain.StoreRpc("arkiv_getEntityCount", "[{\"block\":5}]");
        Assert.That(past.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32006));
        JsonElement head = chain.StoreRpc("arkiv_getEntityCount", "[]");
        Assert.That(head.GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Number));
    }

    [Test]
    public void Accounts_read_back_from_the_store()
    {
        // Block 409 carries Rabdi's first plain transfer, 100 ETH.
        Block block = B(409);
        Transaction transfer = block.Transactions[1];
        using ArkivChain chain = Open();
        chain.ExecuteBlocks(1, 409);

        (bool exists, _, ulong nonce) = chain.Account(transfer.SenderAddress!);
        (bool funded, UInt256 balance, _) = chain.Account(transfer.To!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists, Is.True);
            Assert.That(nonce, Is.EqualTo(transfer.Nonce + 1));
            Assert.That(funded, Is.True);
            Assert.That(balance, Is.GreaterThanOrEqualTo(transfer.Value));

            // The block reports both, with the store's values: they are what the account trie mirrors.
            Assert.That(chain.TryGetResult(block.Hash!, out ArkivBlockResult? result), Is.True);
            Assert.That(result!.Accounts, Does.Contain(new ArkivAccount(transfer.SenderAddress!, chain.Account(transfer.SenderAddress!).Balance, nonce)));
            Assert.That(result.Accounts, Does.Contain(new ArkivAccount(transfer.To!, balance, chain.Account(transfer.To!).Nonce)));
        }
    }

    [Test]
    public void The_protocol_purge_is_not_an_account_transaction()
    {
        // arkiv_transact runs purgeExpired with no sender checks and no charge, under the block number as its nonce.
        using ArkivChain chain = Open();
        chain.ExecuteBlocks(1, 5);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(B(5).Transactions[0].Nonce, Is.EqualTo(5UL));
            Assert.That(chain.Account(RabdiFixture.PurgeCaller).Exists, Is.False);
        }
    }

    [Test]
    public void A_restore_from_a_fully_recorded_prefix_clears_the_unknown_history_without_a_restart()
    {
        using (ArkivChain on = Open(checkpointInterval: 10)) on.ExecuteBlocks(1, 10);
        using (ArkivChain off = Open(checkpointInterval: 10, entityHistory: false)) off.ExecuteBlocks(11, 15);
        using ArkivChain chain = Open(checkpointInterval: 10);
        chain.ExecuteBlocks(16, 20);
        bool unknownBefore = chain.IsEntityHistoryUnavailable(12);

        // A fork at 12 restores the copy at 10, below the unrecorded blocks, and replays 11 with history on.
        Block fork = AddToTree(RabdiFixture.Sibling(B(12)));
        chain.Execute(fork, commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unknownBefore, Is.True);
            Assert.That(chain.Head, Is.EqualTo((12UL, fork.Hash!)));
            Assert.That(chain.IsEntityHistoryUnavailable(12), Is.False);
            Assert.That(_db[UnknownHistoryKey], Is.Null);
        }
    }

    [Test]
    public void A_new_unknown_history_height_is_logged_once_after_it_is_durable()
    {
        FaultingMemDb db = new();
        _db = db;
        LevelLogger logger = new();
        using (ArkivChain chain = Open(entityHistory: false, logs: logger.Manager))
        {
            db.FailNextHeadBatch = true;
            Assert.Throws<IOException>(() => chain.Execute(B(1), commit: true));
            Assert.That(CutoffMessages(logger), Is.Empty, "an aborted publication logs nothing");

            chain.ExecuteBlocks(2, 5);
            _ = chain.StoreRpc("arkiv_getEntityCount", "[]");
        }
        using (ArkivChain reopened = Open(entityHistory: false, logs: logger.Manager)) reopened.Execute(B(6), commit: true);

        (string Level, string Text)[] messages = CutoffMessages(logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(messages, Has.Length.EqualTo(1), "the retried publication logs once; later imports and reads add nothing");
            Assert.That(messages[0].Text, Does.Contain("unknown from block 1:").And.Contain("EntityHistory is off"));
            Assert.That(messages[0].Level, Is.EqualTo("Info"), "the operator turned history off");
        }
    }

    [Test]
    public void A_store_past_genesis_without_a_recorded_head_has_no_known_history([Values] bool entityHistory, [Values(null, 1UL, 10UL)] ulong? unknownFrom)
    {
        using (ArkivChain writer = Open()) writer.Execute(B(1), commit: true);
        _db[HeadKey] = null;
        _db[UnknownHistoryKey] = unknownFrom is { } from ? HeightBytes(from) : null;
        LevelLogger logger = new();
        using ArkivChain reopened = Open(entityHistory: entityHistory, logs: logger.Manager);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_db[UnknownHistoryKey], Is.EqualTo(HeightBytes(1)));
            Assert.That(reopened.IsEntityHistoryUnavailable(1), Is.True);
            Assert.That(logger.LevelsOf("unknown from block 1: the store is past genesis, but the arkiv database records no head beyond it."),
                Is.EqualTo(unknownFrom == 1 ? Array.Empty<string>() : ["Warn"]), "logged only when the height is new");
        }
    }

    [Test]
    public void A_restore_that_cannot_rebuild_history_logs_its_unknown_height_once()
    {
        LevelLogger logger = new();
        using ArkivChain chain = Open(checkpointInterval: 5, logs: logger.Manager);
        chain.ExecuteBlocks(1, 10);
        // A sibling of 9 restores the copy at 5 and replays 6-8: nothing is lost.
        Block sibling = AddToTree(RabdiFixture.Sibling(B(9)));
        chain.Execute(sibling, commit: true);
        Assert.That(CutoffMessages(logger), Is.Empty);

        // Back on 11 restores the copy at 10, whose block's cached result is gone, so its entity history is unknown.
        _db[ResultKey(B(10).Hash!)] = null;
        chain.ExecuteBlocks(11, 13);

        (string Level, string Text)[] messages = CutoffMessages(logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((13UL, B(13).Hash!)));
            Assert.That(messages, Has.Length.EqualTo(1));
            Assert.That(messages[0].Text, Does.Contain("unknown from block 10:").And.Contain("restoring the store copy at block 10"));
            Assert.That(messages[0].Level, Is.EqualTo("Warn"), "with EntityHistory on, history was lost");
            Assert.That(chain.IsEntityHistoryUnavailable(9), Is.False);
            Assert.That(chain.IsEntityHistoryUnavailable(10), Is.True);
        }
    }

    [Test]
    public void A_restore_with_entity_history_off_logs_its_unknown_height_at_info()
    {
        LevelLogger logger = new();
        using (ArkivChain on = Open(checkpointInterval: 10, logs: logger.Manager))
        {
            on.ExecuteBlocks(1, 20);
            // A sibling of 15 restores the copy at 10; the copy at 20 stays, above the fork.
            Block sibling = AddToTree(RabdiFixture.Sibling(B(15)));
            on.Execute(sibling, commit: true);
        }
        Assert.That(CutoffMessages(logger), Is.Empty);

        // With history off, back on 21 restores the copy at 20: blocks 15-20 come back unrecorded.
        using ArkivChain off = Open(checkpointInterval: 10, entityHistory: false, logs: logger.Manager);
        off.Execute(B(21), commit: true);

        (string Level, string Text)[] messages = CutoffMessages(logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(off.Head, Is.EqualTo((21UL, B(21).Hash!)));
            Assert.That(messages, Has.Length.EqualTo(1));
            Assert.That(messages[0].Text, Does.Contain("unknown from block 15:").And.Contain("restoring the store copy at block 20"));
            Assert.That(messages[0].Level, Is.EqualTo("Info"), "the operator turned history off");
        }
    }

    private static (string Level, string Text)[] CutoffMessages(LevelLogger logger) => logger.Containing("entity history is unknown from block");

    [Test]
    public void A_relative_database_path_finds_the_same_store_from_any_working_directory()
    {
        string relative = "arkiv-chain-tests-" + Guid.NewGuid().ToString("N");
        string runnerBase = Path.Combine(PathUtils.ExecutingDirectory, relative);
        string first = Directory.CreateDirectory(Path.Combine(_directory, "cwd-1")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(_directory, "cwd-2")).FullName;
        string workingDirectory = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(first);
            using (ArkivChain chain = OpenWithDefaultStore(relative)) chain.Execute(B(1), commit: true);

            Directory.SetCurrentDirectory(second);
            using ArkivChain reopened = OpenWithDefaultStore(relative);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened.StoreDirectory, Is.EqualTo(Path.Combine(runnerBase, "arkiv_golemdb", "store")));
                Assert.That(reopened.Head, Is.EqualTo((1UL, B(1).Hash!)));
                Assert.That(Directory.Exists(Path.Combine(first, relative)), Is.False, "nothing is made under the working directory");
            }
        }
        finally
        {
            Directory.SetCurrentDirectory(workingDirectory);
            if (Directory.Exists(runnerBase)) Directory.Delete(runnerBase, recursive: true);
        }
    }

    private ArkivChain OpenWithDefaultStore(string baseDbPath)
    {
        ArkivConfig config = RabdiFixture.Config(baseDbPath);
        config.StoreDirectory = null;
        return RabdiFixture.OpenChain(config, RabdiFixture.Init(baseDbPath), _db, RabdiFixture.BlockTreeOver(_tree));
    }

    private static byte[] EntityValueKey(Hash256 entity, ulong snapshotBlock)
    {
        byte[] key = new byte[1 + Hash256.Size + sizeof(ulong)];
        key[0] = 0x04;
        entity.Bytes.CopyTo(key.AsSpan(1));
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(1 + Hash256.Size), snapshotBlock);
        return key;
    }

    private static byte[] ResultKey(Hash256 blockHash)
    {
        byte[] key = new byte[1 + Hash256.Size];
        key[0] = 0x01;
        blockHash.Bytes.CopyTo(key.AsSpan(1));
        return key;
    }

    private static Hash256 ReceiptsRoot(Block block, ArkivBlockResult result)
    {
        TxReceipt[] receipts = block.Transactions.Select((tx, i) => new TxReceipt
        {
            TxType = tx.Type,
            StatusCode = result.Receipts[i].Success ? StatusCode.Success : StatusCode.Failure,
            GasUsedTotal = result.Receipts[i].CumulativeGasUsed,
            Logs = result.Receipts[i].Logs,
            Bloom = new Bloom(result.Receipts[i].Logs),
        }).ToArray();
        return ReceiptsRootCalculator.Instance.GetReceiptsRoot(receipts, Prague.Instance, block.ReceiptsRoot);
    }

    /// <summary>Can fail the next batch that writes the recorded head, which then writes nothing.</summary>
    private sealed class FaultingMemDb : MemDb
    {
        public bool FailNextHeadBatch { get; set; }

        public override IWriteBatch StartWriteBatch() => new Batch(this, new InMemoryWriteBatch(this));

        private sealed class Batch(FaultingMemDb db, IWriteBatch inner) : IWriteBatch
        {
            private bool _hasHead;

            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
            {
                _hasHead |= key.SequenceEqual(HeadKey);
                inner.Set(key, value, flags);
            }

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);

            public void Clear() => inner.Clear();

            public void Dispose()
            {
                bool fail = _hasHead && db.FailNextHeadBatch;
                if (fail) inner.Clear();
                inner.Dispose();
                if (!fail) return;
                db.FailNextHeadBatch = false;
                throw new IOException("injected managed batch failure");
            }
        }
    }
}
