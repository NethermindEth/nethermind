// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Db;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// <see cref="ArkivChain"/> on real Rabdi blocks, over a GolemDB store on disk: the state roots and receipts Arkiv's
/// executor reaches, and the store kept in step with Nethermind's chain across restarts, a store left behind, and reorgs.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ArkivChainTests
{
    private static readonly byte[] HeadKey = [0x05, (byte)'H'];
    private static readonly byte[] PendingKey = [0x05, (byte)'P'];
    private static readonly byte[] RestoreJournalKey = [0x05, (byte)'R'];

    private string _directory = null!;
    private MemDb _db = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-chain-tests-" + Guid.NewGuid().ToString("N"));
        _db = new MemDb();
        _tree = [];
        foreach (Block block in RabdiFixture.Blocks) _tree[block.Hash!] = block;
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private ArkivChain Open(ulong checkpointInterval = 0, bool holdHeadBlock = false, IBlockTree? blockTree = null) =>
        RabdiFixture.OpenChain(_directory, _db, blockTree ?? RabdiFixture.BlockTreeOver(_tree), checkpointInterval, holdHeadBlock);

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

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

    [Test]
    public void Store_copy_roots_use_the_normalized_live_store_path_with_a_trailing_separator()
    {
        using ArkivChain chain = RabdiFixture.OpenChain(
            _directory,
            _db,
            RabdiFixture.BlockTreeOver(_tree),
            trailingStoreDirectory: true);
        string normalizedStoreDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chain.StoreDirectory));
        string checkpointRoot = (string)typeof(ArkivChain).GetProperty("CheckpointRoot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chain)!;
        string servedRoot = (string)typeof(ArkivChain).GetProperty("ServedRoot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chain)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpointRoot, Is.EqualTo(normalizedStoreDirectory + ".checkpoints"));
            Assert.That(servedRoot, Is.EqualTo(normalizedStoreDirectory + ".served"));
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
        for (int i = 0; i < first; i++) chain.Execute(RabdiFixture.Blocks[i], commit: true);
        ArkivBlockResult result = chain.Execute(RabdiFixture.Blocks[first], commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Receipts.Skip(1).SelectMany(r => r.Logs).Any(), Is.True);
            Assert.That(result.Receipts.SelectMany(r => r.Logs).All(l => l.Address == RabdiFixture.ArkivAddress), Is.True);
            Assert.That(result.Entities, Is.Not.Empty);
        }
    }

    [Test]
    public void A_wrong_state_root_is_an_invalid_block_and_commits_nothing()
    {
        using ArkivChain chain = Open();
        Block tampered = B(1).WithReplacedHeader(B(1).Header.Clone());
        tampered.Header.StateRoot = Keccak.Compute("not the root");
        tampered.Header.Hash = tampered.Header.CalculateHash();

        InvalidBlockException? refused = Assert.Throws<InvalidBlockException>(() => chain.Execute(tampered, commit: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain("state root mismatch"));
            Assert.That(chain.Head.Number, Is.EqualTo(0));
            Assert.That(chain.Execute(B(1), commit: true).StateRoot, Is.EqualTo(B(1).StateRoot!));
        }
    }

    [Test]
    public void A_block_with_withdrawals_is_refused_as_arkiv_reth_refuses_it()
    {
        using ArkivChain chain = Open();
        Block withdrawing = new(B(1).Header.Clone(), new BlockBody(B(1).Transactions, [], [new Withdrawal { Index = 0, ValidatorIndex = 1, Address = RabdiFixture.PurgeCaller, AmountInGwei = 1 }]));

        InvalidBlockException? refused = Assert.Throws<InvalidBlockException>(() => chain.Execute(withdrawing, commit: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain("withdrawals"));
            Assert.That(chain.Head.Number, Is.EqualTo(0UL));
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
        using (ArkivChain chain = Open())
        {
            for (int n = 1; n <= 300; n++) chain.Execute(B(n), commit: true);
        }

        using ArkivChain reopened = Open();
        Assert.That(reopened.Head, Is.EqualTo((300UL, B(300).Hash!)));
        // Nethermind lost its last blocks and processes them again: answered from what was committed, not re-run.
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
        for (int n = 1; n <= 100; n++) chain.Execute(B(n), commit: true);

        // Nethermind is at 199 (say, the store directory was restored from an older copy); block 200 arrives.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Execute(B(200), commit: true).StateRoot, Is.EqualTo(B(200).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((200UL, B(200).Hash!)));
        }
    }

    [Test]
    public void A_reorg_below_the_head_restores_a_store_copy_and_replays()
    {
        using ArkivChain chain = Open(checkpointInterval: 50);
        for (int n = 1; n <= 120; n++) chain.Execute(B(n), commit: true);

        // 101' forks off 100: same contents, another hash.
        Block fork101 = RabdiFixture.Sibling(B(101));
        _tree[fork101.Hash!] = fork101;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Execute(fork101, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((101UL, fork101.Hash!)));
        }

        // And back: the original chain's 121 builds on 120, through the original 101.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((121UL, B(121).Hash!)));
        }
    }

    [Test]
    public void A_mismatching_newest_checkpoint_falls_back_to_an_older_copy_and_replays()
    {
        using ArkivChain chain = Open(checkpointInterval: 50);
        for (int n = 1; n <= 120; n++) chain.Execute(B(n), commit: true);

        string checkpointRoot = Path.Combine(_directory, "store.checkpoints");
        string newest = Directory.GetDirectories(checkpointRoot)
            .Single(directory => Path.GetFileName(directory).StartsWith("000000000100-", StringComparison.Ordinal));
        string older = Directory.GetDirectories(checkpointRoot)
            .Single(directory => Path.GetFileName(directory).StartsWith("000000000050-", StringComparison.Ordinal));
        Directory.Delete(newest, recursive: true);
        CopyDirectoryForRestoreTest(older, newest);
        Hash256 transplantedTag = CheckpointNativeTag(newest);
        Assert.That(transplantedTag, Is.EqualTo(CheckpointNativeTag(older)));
        BlockHeader transplantedHeader = _tree.Values.Select(block => block.Header).Single(header => header.Hash == transplantedTag);
        Assert.That(transplantedHeader.StateRoot, Is.Not.EqualTo(B(100).StateRoot!));

        Block fork101 = RabdiFixture.Sibling(B(101));
        _tree[fork101.Hash!] = fork101;
        ArkivBlockResult restored = chain.Execute(fork101, commit: true);

        Block fork102 = RabdiFixture.OnParent(B(102), fork101);
        _tree[fork102.Hash!] = fork102;
        ArkivBlockResult replayed = chain.Execute(fork102, commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(older), Is.True);
            Assert.That(restored.StateRoot, Is.EqualTo(B(101).StateRoot!));
            Assert.That(replayed.StateRoot, Is.EqualTo(B(102).StateRoot!));
            Assert.That(chain.Head, Is.EqualTo((102UL, fork102.Hash!)));
        }
    }

    [Test]
    public void When_every_store_copy_fails_the_last_failure_is_thrown_and_the_chain_carries_on()
    {
        LevelLogger logger = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(logger, new SpaceProbe());
        using (chain)
        {
            string newest = CheckpointAt(100), older = CheckpointAt(50);
            SwapCopies(newest, older);

            Exception failure = Assert.Catch(() => chain.Execute(fork101, commit: true))!;

            (string Level, string Text)[] skipped = logger.Containing("could not be prepared or validated");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.Message, Is.EqualTo($"Arkiv: checkpoint store at {older} could not be prepared or validated"));
                Assert.That(failure.InnerException, Is.TypeOf<InvalidDataException>());
                Assert.That(failure.StackTrace, Does.Contain("End of stack trace from previous location"), "rethrown with the trace of its own throw");
                Assert.That(skipped.Select(s => s.Level), Is.EqualTo(new[] { "Warn", "Warn" }));
                Assert.That(skipped[0].Text, Does.StartWith($"Arkiv: checkpoint store at {newest} could not be prepared or validated; trying an older store copy: "));
                Assert.That(skipped[1].Text, Does.StartWith($"Arkiv: checkpoint store at {older} could not be prepared or validated: "), "no older copy is left to try");
                Assert.That(Directory.Exists(chain.StoreDirectory + ".restore-staging"), Is.False);
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)));
                Assert.That(NativeTag(chain), Is.EqualTo(B(120).Hash));
                Assert.That(_db[RestoreJournalKey], Is.Null);
            }
            ArkivBlockResult next = chain.Execute(B(121), commit: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(next.StateRoot, Is.EqualTo(B(121).StateRoot!));
                Assert.That(chain.Head, Is.EqualTo((121UL, B(121).Hash!)));
            }
        }
    }

    [Test]
    public void A_store_copy_too_large_for_the_free_space_is_skipped_for_an_older_one()
    {
        LevelLogger logger = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(logger, probe);
        using (chain)
        {
            string newest = CheckpointAt(100), older = CheckpointAt(50);
            long olderBytes = CopyBytes(older);
            // Larger than the older copy, whatever the sizes of the two stores.
            File.WriteAllBytes(Path.Combine(newest, "padding"), new byte[Math.Max(0, olderBytes - CopyBytes(newest)) + 4096]);
            long newestBytes = CopyBytes(newest);
            probe.Available = olderBytes;

            ArkivBlockResult restored = chain.Execute(fork101, commit: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(restored.StateRoot, Is.EqualTo(B(101).StateRoot!));
                Assert.That(chain.Head, Is.EqualTo((101UL, fork101.Hash!)));
                Assert.That(logger.Containing("skipped without copying"), Is.EqualTo(new[]
                {
                    ("Warn", $"Arkiv: checkpoint store at {newest} needs {newestBytes} bytes, but {_directory} has {olderBytes} bytes free; skipped without copying; trying an older store copy"),
                }));
                Assert.That(logger.Containing("could not be prepared"), Is.Empty);
            }
        }
    }

    [Test]
    public void When_no_store_copy_fits_the_restore_is_refused_and_nothing_is_copied()
    {
        LevelLogger logger = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(logger, probe);
        using (chain)
        {
            long smallest = Math.Min(CopyBytes(CheckpointAt(100)), CopyBytes(CheckpointAt(50)));
            probe.Available = 1;

            IOException refused = Assert.Throws<IOException>(() => chain.Execute(fork101, commit: true))!;

            (string Level, string Text)[] skipped = logger.Containing("skipped without copying");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refused.Message, Is.EqualTo($"Arkiv: no store copy on the new branch's ancestry fits beside the store: the smallest needs {smallest} bytes, but {_directory} has 1 bytes free"));
                Assert.That(skipped.Select(s => s.Level), Is.EqualTo(new[] { "Warn", "Warn" }));
                Assert.That(skipped[0].Text, Does.EndWith("skipped without copying; trying an older store copy"));
                Assert.That(skipped[1].Text, Does.EndWith("skipped without copying"), "no older copy is left to try");
                Assert.That(Directory.Exists(chain.StoreDirectory + ".restore-staging"), Is.False, "nothing was copied");
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)));
                Assert.That(_db[RestoreJournalKey], Is.Null);
            }
            Assert.That(chain.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void An_unreadable_store_copy_is_skipped_for_an_older_one()
    {
        LevelLogger logger = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(logger, new SpaceProbe());
        using (chain)
        {
            string newest = CheckpointAt(100);
            string data = Path.Combine(newest, "mdbx.dat");
            UnixFileMode mode = File.GetUnixFileMode(data);
            File.SetUnixFileMode(data, UnixFileMode.None);
            ArkivBlockResult restored;
            try
            {
                using (new WithoutFileOverride()) restored = chain.Execute(fork101, commit: true);
            }
            finally
            {
                File.SetUnixFileMode(data, mode);
            }

            (string Level, string Text) skipped = logger.Containing("could not be prepared or validated").Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(restored.StateRoot, Is.EqualTo(B(101).StateRoot!));
                Assert.That(chain.Head, Is.EqualTo((101UL, fork101.Hash!)));
                Assert.That(skipped.Level, Is.EqualTo("Warn"));
                Assert.That(skipped.Text, Does.StartWith($"Arkiv: checkpoint store at {newest} could not be prepared or validated; trying an older store copy: System.UnauthorizedAccessException"));
            }
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_staging_copy_that_cannot_be_written_ends_the_restore_without_trying_older_copies()
    {
        LevelLogger logger = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(logger, probe);
        using (chain)
        {
            string newest = CheckpointAt(100);
            string staging = chain.StoreDirectory + ".restore-staging";
            int callsBefore = probe.Calls;
            UnixFileMode mode = File.GetUnixFileMode(_directory);
            // The directory the staging copy is made in takes no new entries: no store copy can avoid that.
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            IOException failure;
            try
            {
                using (new WithoutFileOverride()) failure = Assert.Throws<IOException>(() => chain.Execute(fork101, commit: true))!;
            }
            finally
            {
                File.SetUnixFileMode(_directory, mode);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.Message, Does.StartWith($"Arkiv: could not write {staging} while staging the checkpoint store at {newest}: "));
                Assert.That(probe.Calls, Is.EqualTo(callsBefore + 1), "the older copy is not tried");
                Assert.That(logger.Containing("could not be prepared"), Is.Empty);
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)));
                Assert.That(_db[RestoreJournalKey], Is.Null);
            }
            Assert.That(chain.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
        }
    }

    [Test]
    [Platform(Include = "Linux")] // a named pipe, Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_staged_store_whose_directory_takes_no_new_file_ends_the_restore_with_the_open_failure() =>
        AssertAFailedStagingCheckEndsTheRestore(fileInCopy: null, unlistable: false);

    // Creating a name that exists fails with "already exists" before the directory's permissions are looked at: a write
    // check under a name the copy can carry would meet the copy's file, not the refusal.
    [Test]
    [Platform(Include = "Linux")] // a named pipe, Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_file_in_the_copy_named_like_the_staging_check_does_not_hide_a_staged_root_that_takes_no_new_file() =>
        AssertAFailedStagingCheckEndsTheRestore(fileInCopy: ".arkiv-write-check", unlistable: false);

    // The staged root takes the test file, so only the listing fails: the message names the listing, not a write.
    [Test]
    [Platform(Include = "Linux")] // a named pipe, Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_staged_store_whose_directory_cannot_be_listed_ends_the_restore_naming_the_listing() =>
        AssertAFailedStagingCheckEndsTheRestore(fileInCopy: null, unlistable: true);

    /// <summary>
    /// Restores with the staged store unable to open and its root taking no new file or, when
    /// <paramref name="unlistable"/>, its data file unreadable and its root taking files but not listable: the restore
    /// ends with the open's failure, naming the step of the staging check that failed, and tries no older copy.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private void AssertAFailedStagingCheckEndsTheRestore(string? fileInCopy, bool unlistable)
    {
        LevelLogger logger = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(logger, probe);
        using (chain)
        {
            string newest = CheckpointAt(100);
            // A file of the copy's root is staged before its directories, so it is in place before the root is locked.
            if (fileInCopy is not null) File.WriteAllText(Path.Combine(newest, fileInCopy), "kept");
            string staging = chain.StoreDirectory + ".restore-staging";
            // The copy reads this pipe while it fills the staged immutable-data directory, the only one inside the
            // store: every other file and directory of the staged root is in place by then.
            string pipe = Path.Combine(newest, "immutable-data", "pipe");
            Libc.MakeFifo(pipe);
            int callsBefore = probe.Calls;
            // Then the staged root takes no new file: the copy completes, and opening the staged store, which creates
            // its lock file there, fails, as on a drive out of space or inodes. Or the store's data file cannot be read,
            // which fails the open, and the root takes files but cannot be listed.
            using ManualResetEventSlim over = new();
            Task release = Task.Run(() =>
            {
                string filling = Path.Combine(staging, "immutable-data");
                if (!SpinWait.SpinUntil(() => over.IsSet || Directory.Exists(filling), TimeSpan.FromMinutes(1)) || !Directory.Exists(filling)) return;
                if (unlistable) File.SetUnixFileMode(Path.Combine(staging, "mdbx.dat"), UnixFileMode.None);
                File.SetUnixFileMode(staging, unlistable ? UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.UserRead | UnixFileMode.UserExecute);
                using FileStream writer = new(pipe, FileMode.Open, FileAccess.Write);
            });
            IOException failure;
            try
            {
                using (new WithoutFileOverride()) failure = Assert.Throws<IOException>(() => chain.Execute(fork101, commit: true))!;
            }
            finally
            {
                // A writer still waiting for a copy that no longer reads the pipe is let go.
                over.Set();
                if (!release.Wait(TimeSpan.FromSeconds(1))) new FileStream(pipe, FileMode.Open, FileAccess.Read).Dispose();
                release.Wait(TimeSpan.FromMinutes(1));
                if (Directory.Exists(staging)) File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.Delete(pipe);
            }

            string step = unlistable ? $"the directories under {staging} could not be listed (" : $"a test file could not be created in {staging} (";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.Message, Does.StartWith($"Arkiv: the staged copy of the checkpoint store at {newest} could not be opened, and {step}"));
                Assert.That(failure.InnerException, Is.TypeOf<ArkivNativeException>(), "the native open's own error is the cause");
                Assert.That(probe.Calls, Is.EqualTo(callsBefore + 1), "the older copy is not tried");
                Assert.That(logger.Containing("could not be prepared"), Is.Empty, "not taken as the copy's failure");
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)));
                Assert.That(_db[RestoreJournalKey], Is.Null);
            }
            Assert.That(chain.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix file modes
    [SupportedOSPlatform("linux")]
    public void A_restored_store_keeps_modes_no_broader_than_the_checkpoint()
    {
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(new LevelLogger(), new SpaceProbe());
        using (chain)
        {
            string newest = CheckpointAt(100);
            const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            // Lock files are not copied; a segment's .conf is written anew, with the store's own mode, once the restored
            // store opens and commits, so neither shows what the staging made.
            string[] copied = Directory.GetFiles(newest, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(newest, file))
                .Where(file => Path.GetFileName(file) is not (".lock" or "mdbx.lck") && Path.GetExtension(file) != ".conf")
                .ToArray();
            foreach (string file in copied) File.SetUnixFileMode(Path.Combine(newest, file), OwnerOnly);
            const UnixFileMode OwnerOnlyDirectory = OwnerOnly | UnixFileMode.UserExecute;
            string[] directories = Directory.GetDirectories(newest, "*", SearchOption.AllDirectories)
                .Select(directory => Path.GetRelativePath(newest, directory))
                .Prepend(".")
                .ToArray();
            foreach (string directory in directories) File.SetUnixFileMode(Path.Combine(newest, directory), OwnerOnlyDirectory);
            uint umask = Libc.SetUmask(0x12); // 022, the usual default, which leaves group and others read access
            try
            {
                chain.Execute(fork101, commit: true);
            }
            finally
            {
                Libc.SetUmask(umask);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Head, Is.EqualTo((101UL, fork101.Hash!)), "restored from that copy");
                Assert.That(copied, Is.Not.Empty);
                Assert.That(copied.Select(file => $"{file}: {File.GetUnixFileMode(Path.Combine(chain.StoreDirectory, file))}"), Is.EqualTo(copied.Select(file => $"{file}: {OwnerOnly}")), "readable by the owner alone, as the copy was");
                Assert.That(directories, Has.Length.GreaterThan(1));
                Assert.That(directories.Select(directory => $"{directory}: {File.GetUnixFileMode(Path.Combine(chain.StoreDirectory, directory))}"), Is.EqualTo(directories.Select(directory => $"{directory}: {OwnerOnlyDirectory}")), "and its directories too");
            }
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_staging_copy_that_cannot_be_removed_keeps_the_candidates_failure()
    {
        LevelLogger logger = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(logger, probe);
        using (chain)
        {
            string newest = CheckpointAt(100), older = CheckpointAt(50);
            SwapCopies(newest, older);
            string staging = chain.StoreDirectory + ".restore-staging";
            string locked = Path.Combine(staging, "locked");
            int callsBefore = probe.Calls;
            // Just before the first copy is staged: a directory in the staging that its removal cannot empty.
            probe.OnProbe = _ =>
            {
                if (Directory.Exists(locked)) return;
                Directory.CreateDirectory(locked);
                File.WriteAllText(Path.Combine(locked, "file"), "x");
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            };
            Exception failure;
            try
            {
                using (new WithoutFileOverride()) failure = Assert.Catch(() => chain.Execute(fork101, commit: true))!;
            }
            finally
            {
                if (Directory.Exists(locked)) File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.Message, Is.EqualTo($"Arkiv: checkpoint store at {newest} could not be prepared or validated"), "the candidate's failure, not the cleanup's");
                Assert.That(failure.InnerException, Is.TypeOf<InvalidDataException>());
                Assert.That(logger.LevelsOf($"could not remove the unfinished store copy {staging}"), Is.EqualTo(new[] { "Warn" }));
                Assert.That(logger.Containing("could not be prepared or validated").Single().Text, Does.Not.Contain("trying an older store copy"), "the staging left behind leaves no room for another copy");
                Assert.That(probe.Calls, Is.EqualTo(callsBefore + 1), "the older copy is not tried");
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)));
                Assert.That(_db[RestoreJournalKey], Is.Null);
            }
        }
    }

    [Test]
    public void A_file_in_the_copy_named_like_the_staging_check_does_not_stop_the_fallback()
    {
        LevelLogger logger = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork101) = ImportWithTwoCopies(logger, probe);
        using (chain)
        {
            // The newest copy is another network's store, with a file under the staging check's earlier fixed name.
            string newest = CheckpointAt(100);
            ArkivConfig other = RabdiFixture.Config(Path.Combine(_directory, "dev"));
            other.GenesisFile = Path.Combine(AppContext.BaseDirectory, "TestData", "arkiv-dev-genesis.json");
            RabdiFixture.OpenChain(other, new InitConfig { BaseDbPath = _directory }, new MemDb(), RabdiFixture.BlockTreeOver(_tree)).Dispose();
            Directory.Delete(newest, recursive: true);
            ArkivChain.CopyDirectory(other.StoreDirectory!, newest);
            string sidecar = Path.Combine(newest, ".arkiv-write-check");
            File.WriteAllText(sidecar, "kept");
            // The replay through block 100 copies the store there again, and that copy takes the unusable one's place:
            // the file is read before each copy starts, the last time just before that one.
            List<string?> seen = [];
            probe.OnProbe = _ => seen.Add(File.Exists(sidecar) ? File.ReadAllText(sidecar) : null);

            ArkivBlockResult restored = chain.Execute(fork101, commit: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(restored.StateRoot, Is.EqualTo(B(101).StateRoot!));
                Assert.That(chain.Head, Is.EqualTo((101UL, fork101.Hash!)));
                Assert.That(logger.Containing($"Arkiv: checkpoint store at {newest} could not be prepared or validated; trying an older store copy"), Has.Length.EqualTo(1));
                Assert.That(seen, Is.EqualTo(new[] { "kept", "kept", "kept" }), "before the copy at 100 is staged, before the one at 50 is, and before the replay copies block 100");
                Assert.That(File.Exists(sidecar), Is.False, "the replay's copy at 100 replaced the unusable one");
            }
        }
    }

    /// <summary>
    /// Opens over <paramref name="logger"/> and <paramref name="probe"/>, imports blocks 1-120 with store copies at 50
    /// and 100, and adds a sibling of 101 to the block tree, whose import restores a copy.
    /// </summary>
    private (ArkivChain Chain, Block Fork) ImportWithTwoCopies(LevelLogger logger, SpaceProbe probe)
    {
        ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval: 50), new InitConfig { BaseDbPath = _directory }, _db,
            RabdiFixture.BlockTreeOver(_tree), logger.Manager, probe.Probe);
        for (int n = 1; n <= 120; n++) chain.Execute(B(n), commit: true);
        Block fork101 = RabdiFixture.Sibling(B(101));
        _tree[fork101.Hash!] = fork101;
        return (chain, fork101);
    }

    private string CheckpointAt(int number) => Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints"))
        .Single(directory => Path.GetFileName(directory).StartsWith($"{number:D12}-", StringComparison.Ordinal));

    /// <summary>Gives each copy the other's store, so that neither reaches the state root its block's header records.</summary>
    private static void SwapCopies(string first, string second)
    {
        Directory.Move(first, first + "-swap");
        Directory.Move(second, first);
        Directory.Move(first + "-swap", second);
    }

    /// <summary>The bytes a restore stages for a copy: every file but the lock files.</summary>
    private static long CopyBytes(string directory) => new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories)
        .Where(file => file.Name is not (".lock" or "mdbx.lck")).Sum(file => file.Length);

    private static Hash256 NativeTag(ArkivChain chain) => new(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));

    [TestCase(false, TestName = "An_interrupted_checkpoint_restore_before_new_directory_rename_rolls_back_before_native_open")]
    [TestCase(true, TestName = "An_interrupted_checkpoint_restore_after_new_directory_rename_rolls_back_before_native_open")]
    public void An_interrupted_checkpoint_restore_rolls_back_before_native_open(bool candidateInstalled)
    {
        Hash256 originalNativeTag;
        using (ArkivChain chain = Open(checkpointInterval: 50))
        {
            for (int n = 1; n <= 120; n++) chain.Execute(B(n), commit: true);
        }
        using (ArkivChain original = Open(checkpointInterval: 50))
        {
            originalNativeTag = new Hash256(ArkivNative.Head(original.Handle).AsSpan(sizeof(ulong), Hash256.Size));
        }

        string live = Path.Combine(_directory, "store");
        string backup = live + ".restore-backup";
        string staging = live + ".restore-staging";
        string checkpoint = Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints"))
            .Single(directory => Path.GetFileName(directory).StartsWith("000000000100-", StringComparison.Ordinal));
        CopyDirectoryForRestoreTest(checkpoint, staging);
        _db[RestoreJournalKey] = [1];
        Directory.Move(live, backup);
        if (candidateInstalled) Directory.Move(staging, live);

        using (ArkivChain reopened = Open(checkpointInterval: 50))
        {
            Hash256 restoredNativeTag = new(ArkivNative.Head(reopened.Handle).AsSpan(sizeof(ulong), Hash256.Size));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened.Head, Is.EqualTo((120UL, B(120).Hash!)));
                Assert.That(restoredNativeTag, Is.EqualTo(originalNativeTag));
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(backup), Is.False);
            Assert.That(Directory.Exists(staging), Is.False);
            Assert.That(_db[RestoreJournalKey], Is.Null);
        }
        using ArkivChain reopenedAgain = Open(checkpointInterval: 50);
        Assert.That(reopenedAgain.Head, Is.EqualTo((120UL, B(120).Hash!)));
    }

    [Test]
    public void A_leftover_restore_backup_is_rejected_before_the_live_store_changes()
    {
        using ArkivChain chain = Open(checkpointInterval: 50);
        for (int n = 1; n <= 120; n++) chain.Execute(B(n), commit: true);
        Directory.CreateDirectory(chain.StoreDirectory + ".restore-backup");

        Block fork101 = RabdiFixture.Sibling(B(101));
        _tree[fork101.Hash!] = fork101;
        IOException? refused = Assert.Throws<IOException>(() => chain.Execute(fork101, commit: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain("restore backup"));
            Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)));
            Assert.That(Directory.Exists(chain.StoreDirectory), Is.True);
            Assert.That(_db[RestoreJournalKey], Is.Null);
        }
    }

    [Test]
    public void A_missing_live_store_with_progressed_managed_state_refuses_to_reseed_genesis()
    {
        using (ArkivChain chain = Open()) chain.Execute(B(1), commit: true);

        string live = Path.Combine(_directory, "store");
        string moved = live + ".temporarily-away";
        Directory.Move(live, moved);
        try
        {
            InvalidDataException? refused = Assert.Throws<InvalidDataException>(() => Open());
            Assert.That(refused!.Message, Does.Contain("refusing to create a new genesis store"));
        }
        finally
        {
            if (Directory.Exists(moved)) Directory.Move(moved, live);
        }
    }

    [TestCase(true, TestName = "A_store_directory_holding_other_entries_but_no_store_is_refused(with recorded progress)")]
    [TestCase(false, TestName = "A_store_directory_holding_other_entries_but_no_store_is_refused(on a new node)")]
    public void A_store_directory_holding_other_entries_but_no_store_is_refused(bool progress)
    {
        RabdiFixture.RequireNativeLibrary();
        string store = Path.Combine(_directory, "store");
        if (progress)
        {
            int touched = RabdiFixture.EntityBlockIndexes.First() + 1;
            using (ArkivChain chain = Open())
            {
                for (int n = 1; n <= touched; n++) chain.Execute(B(n), commit: true);
            }
            Directory.Move(store, store + ".away");
        }
        string[] before = Rows();
        // A new volume for the store, its files not copied yet.
        Directory.CreateDirectory(Path.Combine(store, "lost+found"));

        InvalidDataException? refused = Assert.Throws<InvalidDataException>(() => Open());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain($"the store directory {store} holds other entries but no store"));
            Assert.That(refused.Message.Contains("reset the arkiv database's head to genesis"), Is.EqualTo(progress));
            Assert.That(refused.Message.Contains("or use an empty directory"), Is.EqualTo(!progress), "an empty directory only for a database without progress");
            Assert.That(refused.Message, Does.Contain("may already have been moved or removed by the recovery of its journal"), "the no-change statement qualified");
            Assert.That(Directory.GetFileSystemEntries(store).Select(Path.GetFileName), Is.EqualTo(new[] { "lost+found" }), "no store was created");
            Assert.That(Rows(), Is.EqualTo(before), "the head and the entity history are kept");
            Assert.That(before.Length > 0, Is.EqualTo(progress), "rows to keep only with recorded progress");
        }
    }

    [TestCase(false, TestName = "A_store_past_genesis_beside_an_empty_arkiv_database_is_refused_at_the_start")]
    [TestCase(true, TestName = "A_store_past_genesis_beside_an_empty_arkiv_database_is_refused_at_the_start(beside a restore's journal the start clears)")]
    public void A_store_past_genesis_beside_an_empty_arkiv_database_is_refused_at_the_start(bool journal)
    {
        using (ArkivChain chain = Open())
        {
            for (int n = 1; n <= 3; n++) chain.Execute(B(n), commit: true);
        }

        // The node's databases removed to sync again, and the store, configured elsewhere, kept. With a journal: all
        // that is left is a restore's journal, of a restore stopped before it renamed anything, which the start's
        // recovery clears before the check.
        MemDb emptied = new();
        byte[] restoreJournalKey = [0x05, (byte)'R'];
        if (journal) emptied[restoreJournalKey] = [1];
        InvalidDataException? refused = Assert.Throws<InvalidDataException>(() => RabdiFixture.OpenChain(_directory, emptied, RabdiFixture.BlockTreeOver(_tree)));
        using ArkivChain kept = Open();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain("is past genesis").And.Contain("the arkiv database holds nothing"));
            Assert.That(refused.Message, Does.Contain("opened only to read its head and closed again, and no block data was written")
                .And.Contain("may already have been moved or removed by the recovery of its journal before this check, and its journal cleared from the arkiv database"));
            Assert.That(emptied.GetAllKeys(), Is.Empty, journal ? "the journal cleared, and nothing else written" : "nothing was written to it");
            Assert.That(kept.Head, Is.EqualTo((3UL, B(3).Hash!)), "the store opens again beside its own database");
        }
    }

    [Test]
    public void A_store_directory_that_is_a_symbolic_link_is_refused_before_anything_is_opened()
    {
        RabdiFixture.RequireNativeLibrary();
        // The store meant for another disk, the configured directory a link to it.
        string target = Path.Combine(_directory, "disk", "golemdb");
        Directory.CreateDirectory(target);
        string store = Path.Combine(_directory, "store");
        Directory.CreateSymbolicLink(store, target);

        InvalidDataException? refused = Assert.Throws<InvalidDataException>(() => Open());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain($"the store directory {store} is a symbolic link to {target}"));
            Assert.That(Directory.GetFileSystemEntries(target), Is.Empty, "no store was created through the link");
            Assert.That(Rows(), Is.Empty);
        }
    }

    [Test]
    public void A_store_directory_that_is_a_mount_point_is_refused_before_anything_is_opened()
    {
        using (ArkivChain chain = Open()) chain.Execute(B(1), commit: true);
        string[] before = Rows();
        string store = Path.Combine(_directory, "store");
        // The same directory reached through a link to its parent: the mount table names it by its own path.
        ArkivConfig throughLink = RabdiFixture.Config(_directory);
        throughLink.StoreDirectory = Path.Combine(_directory, "alias", "store");
        Directory.CreateSymbolicLink(Path.Combine(_directory, "alias"), _directory);
        InitConfig init = new() { BaseDbPath = _directory };
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        static string MountedAt(string directory) => $"22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n35 22 8:17 / {directory} rw,noatime shared:12 - ext4 /dev/sdb1 rw\n";

        InvalidDataException? refused = Assert.Throws<InvalidDataException>(
            () => RabdiFixture.OpenChainWithMountTable(RabdiFixture.Config(_directory), init, _db, tree, () => MountedAt(store)));
        InvalidDataException? refusedThroughLink = Assert.Throws<InvalidDataException>(
            () => RabdiFixture.OpenChainWithMountTable(throughLink, init, _db, tree, () => MountedAt(store)));
        string[] after = Rows();
        using ArkivChain inside = RabdiFixture.OpenChainWithMountTable(RabdiFixture.Config(_directory), init, _db, tree, () => MountedAt(_directory));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain($"the store directory {store} is a mount point").And.Contain($"at the parent directory {_directory} instead"));
            Assert.That(refusedThroughLink!.Message, Does.Contain("is a mount point"), "through a link to its parent");
            Assert.That(after, Is.EqualTo(before), "nothing was recorded");
            Assert.That(inside.Head, Is.EqualTo((1UL, B(1).Hash!)), "a store inside a mounted volume opens");
        }
    }

    /// <summary>
    /// A link along the store directory's path whose target goes through another link and then up from it is followed
    /// as the filesystem follows it, the other link first and the parent of where it leads after: the mount table is
    /// read for the directory the store is in, not for the one the target names when its parent is taken first.
    /// </summary>
    [Test]
    public void A_link_target_that_goes_up_from_another_link_is_followed_in_the_order_the_filesystem_follows_it()
    {
        using (ArkivChain chain = Open()) chain.Execute(B(1), commit: true);
        // jump leads to physical/deep, and parent to jump/../alt: to physical/alt, where the store now is.
        string physical = Path.Combine(_directory, "physical");
        Directory.CreateDirectory(Path.Combine(physical, "deep"));
        Directory.CreateDirectory(Path.Combine(physical, "alt"));
        string actual = Path.Combine(physical, "alt", "store");
        Directory.Move(Path.Combine(_directory, "store"), actual);
        Directory.CreateSymbolicLink(Path.Combine(_directory, "jump"), Path.Combine(physical, "deep"));
        Directory.CreateSymbolicLink(Path.Combine(_directory, "parent"), "jump/../alt");
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.StoreDirectory = Path.Combine(_directory, "parent", "store");
        InitConfig init = new() { BaseDbPath = _directory };
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        static string MountedAt(string directory) => $"22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n35 22 8:17 / {directory} rw,noatime shared:12 - ext4 /dev/sdb1 rw\n";

        Exception? refused = null;
        try
        {
            using ArkivChain mounted = RabdiFixture.OpenChainWithMountTable(config, init, _db, tree, () => MountedAt(actual));
        }
        catch (InvalidDataException e)
        {
            refused = e;
        }
        Exception? refusedElsewhere = null;
        (ulong, Hash256)? head = null;
        try
        {
            using ArkivChain ordinary = RabdiFixture.OpenChainWithMountTable(config, init, _db, tree, () => MountedAt(Path.Combine(_directory, "alt", "store")));
            head = ordinary.Head;
        }
        catch (InvalidDataException e)
        {
            refusedElsewhere = e;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(config.StoreDirectory, "mdbx.dat")) && File.Exists(Path.Combine(actual, "mdbx.dat")), Is.True, "the path reaches the store");
            Assert.That(refused?.Message ?? "no refusal", Does.Contain("is a mount point"), "a volume mounted where the store is");
            Assert.That(refusedElsewhere, Is.Null, "a volume mounted at the directory the target names with its parent taken first");
            Assert.That(head, Is.EqualTo((1UL, B(1).Hash!)), "the store opens");
        }
    }

    [Test]
    public void A_mount_point_is_found_by_its_path_in_the_mount_table()
    {
        const string Table =
            "22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n" +
            "35 22 8:17 / /mnt/disk rw,noatime shared:12 - ext4 /dev/sdb1 rw\n" +
            "36 22 8:33 /volumes/arkiv /data/arkiv\\040golemdb rw master:3 - xfs /dev/sdc1 rw\n" +
            "37 22 0:42 / /odd\\134040name\\011tab rw - tmpfs tmpfs rw\n";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ArkivChain.IsMountPoint("/mnt/disk", Table), Is.True, "a volume's mount point");
            Assert.That(ArkivChain.IsMountPoint("/data/arkiv golemdb", Table), Is.True, "a space, written as \\040");
            Assert.That(ArkivChain.IsMountPoint("/odd\\040name\ttab", Table), Is.True, "a backslash and a tab");
            Assert.That(ArkivChain.IsMountPoint("/", Table), Is.True, "the root");
            Assert.That(ArkivChain.IsMountPoint("/mnt/disk/store", Table), Is.False, "a directory inside a volume");
            Assert.That(ArkivChain.IsMountPoint("/mnt", Table), Is.False, "a volume's parent");
            Assert.That(ArkivChain.IsMountPoint("/volumes/arkiv", Table), Is.False, "a directory of the mounted filesystem, not of this tree");
            Assert.That(ArkivChain.IsMountPoint("/data/arkiv\\040golemdb", Table), Is.False, "the written form is not the path");
        }
    }

    /// <summary>Every row of the arkiv database, in key order, as hex.</summary>
    private string[] Rows() =>
        _db.GetAll(ordered: true).Select(row => $"{Convert.ToHexString(row.Key)}={(row.Value is null ? "" : Convert.ToHexString(row.Value))}").ToArray();

    [Test]
    public void A_published_restore_marker_finishes_backup_cleanup_after_restart()
    {
        using (ArkivChain chain = Open(checkpointInterval: 50))
        {
            for (int n = 1; n <= 120; n++) chain.Execute(B(n), commit: true);
        }

        string live = Path.Combine(_directory, "store");
        string backup = live + ".restore-backup";
        string staging = live + ".restore-staging";
        string checkpoint = Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints"))
            .Single(directory => Path.GetFileName(directory).StartsWith("000000000100-", StringComparison.Ordinal));
        CopyDirectoryForRestoreTest(checkpoint, staging);

        Hash256 publishedTag;
        ulong candidateHandle = 0;
        try
        {
            byte[] opened = ArkivNative.Open(RabdiFixture.GenesisFile, staging);
            candidateHandle = BinaryPrimitives.ReadUInt64LittleEndian(opened);
            publishedTag = new Hash256(ArkivNative.Head(candidateHandle).AsSpan(sizeof(ulong), Hash256.Size));
        }
        finally
        {
            if (candidateHandle != 0) ArkivNative.arkiv_close(candidateHandle);
        }

        BlockHeader publishedHeader = _tree.Values.Select(block => block.Header).First(header => header.Hash == publishedTag);
        byte[] managedHead = new byte[sizeof(ulong) + Hash256.Size];
        BinaryPrimitives.WriteUInt64BigEndian(managedHead, publishedHeader.Number);
        publishedTag.Bytes.CopyTo(managedHead.AsSpan(sizeof(ulong)));
        _db[HeadKey] = managedHead;
        _db[RestoreJournalKey] = [2];
        Directory.Move(live, backup);
        Directory.Move(staging, live);

        using ArkivChain reopened = Open(checkpointInterval: 50);
        Hash256 restoredNativeTag = new(ArkivNative.Head(reopened.Handle).AsSpan(sizeof(ulong), Hash256.Size));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Head, Is.EqualTo((publishedHeader.Number, publishedTag)));
            Assert.That(restoredNativeTag, Is.EqualTo(publishedTag));
            Assert.That(Directory.Exists(backup), Is.False);
            Assert.That(_db[RestoreJournalKey], Is.Null);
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
            ArkivBlockResult result = chain.Execute(B(n), commit: true);
            foreach (ArkivEntitySnapshot entity in result.Entities)
                if (n > forkHeight) touched[entity.Key] = ((ulong)n, entity.Json is null ? null : System.Text.Encoding.UTF8.GetString(entity.Json));
        }
        Assert.That(touched, Is.Not.Empty);
        Dictionary<Hash256, (bool Found, string? Json)> atFork = touched.Keys.ToDictionary(key => key, key =>
        {
            (bool found, JsonElement? entity) = chain.EntityAt(key, (ulong)forkHeight);
            return (found, entity?.GetRawText());
        });

        Block fork = RabdiFixture.Sibling(B(forkHeight));
        _tree[fork.Hash!] = fork;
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

    [TestCase(false, TestName = "A_second_restore_rebuilds_entity_history_from_the_new_branch_when_its_checkpoint_is_ahead")]
    [TestCase(true, TestName = "A_missing_cached_restore_result_marks_the_suffix_unavailable")]
    public void A_second_restore_repairs_entity_history(bool missingCachedResult)
    {
        int entityHeight = RabdiFixture.EntityBlockIndexes.First() + 1;
        ulong checkpointInterval = (ulong)Math.Min(entityHeight / 2 + 1, entityHeight - 2);
        int canonicalCheckpointHeight = (int)(((ulong)entityHeight + checkpointInterval - 1) / checkpointInterval * checkpointInterval);
        int forkHeight = entityHeight - 1;
        IBlockTree? blockTree = missingCachedResult ? RabdiFixture.BlockTreeOver(_tree) : null;
        if (blockTree is not null) blockTree.Head.Returns(B(canonicalCheckpointHeight + 1));
        using ArkivChain chain = Open(checkpointInterval: checkpointInterval, blockTree: blockTree);
        for (int n = 1; n <= canonicalCheckpointHeight; n++) chain.Execute(B(n), commit: true);

        Block branch = RabdiFixture.Sibling(B(forkHeight));
        _tree[branch.Hash!] = branch;
        chain.Execute(branch, commit: true);
        branch = RabdiFixture.OnParent(B(entityHeight), branch);
        _tree[branch.Hash!] = branch;
        ArkivBlockResult branchResult = chain.Execute(branch, commit: true);
        Assert.That(branchResult.Entities, Is.Not.Empty, "the first entity block must touch an entity");
        ArkivEntitySnapshot snapshot = branchResult.Entities[0];
        ulong snapshotNumber = (ulong)entityHeight;
        ulong abandonedHead = chain.Head.Number;

        string? expected;
        if (snapshot.Json is null)
        {
            expected = null;
        }
        else
        {
            using JsonDocument document = JsonDocument.Parse(snapshot.Json);
            expected = document.RootElement.GetRawText();
        }
        _db[EntityValueKey(snapshot.Key, snapshotNumber)] = JsonSerializer.SerializeToUtf8Bytes("stale branch snapshot");

        string canonicalCheckpoint = Path.Combine(_directory, "store.checkpoints", $"{canonicalCheckpointHeight:D12}-{B(canonicalCheckpointHeight).Hash}");
        Assert.That(Directory.Exists(canonicalCheckpoint), Is.True);
        Hash256 missingHash = CheckpointNativeTag(canonicalCheckpoint);
        BlockHeader missingHeader = _tree.Values.Select(block => block.Header).Single(header => header.Hash == missingHash);
        if (missingCachedResult)
        {
            Assert.That(missingHeader.Number, Is.GreaterThan((ulong)forkHeight));
            _db[ResultKey(missingHash)] = null;
        }
        else
        {
            Assert.That(missingHeader.Number, Is.GreaterThanOrEqualTo(abandonedHead));
        }
        chain.Execute(B(canonicalCheckpointHeight + 1), commit: true);

        if (missingCachedResult)
        {
            ArkivRpcModule rpc = new(chain, blockTree!);
            ResultWrapper<JsonElement?> unavailable = rpc.arkiv_debugEntityExists(snapshot.Key, missingHeader.Number.ToString());
            ResultWrapper<JsonElement?> prefix = rpc.arkiv_debugEntityExists(snapshot.Key, (missingHeader.Number - 1).ToString());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Head, Is.EqualTo(((ulong)canonicalCheckpointHeight + 1, B(canonicalCheckpointHeight + 1).Hash!)));
                Assert.That(unavailable.ErrorCode, Is.EqualTo(-32006));
                Assert.That(prefix.Result.ResultType, Is.EqualTo(ResultType.Success));
                Assert.That(chain.IsEntityHistoryUnavailable(missingHeader.Number), Is.True);
            }
        }
        else
        {
            (bool found, JsonElement? restored) = chain.EntityAt(snapshot.Key, snapshotNumber);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Head, Is.EqualTo(((ulong)canonicalCheckpointHeight + 1, B(canonicalCheckpointHeight + 1).Hash!)));
                Assert.That(found, Is.True);
                Assert.That(restored?.GetRawText(), Is.EqualTo(expected));
            }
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

    /// <summary>
    /// The late-block case (arkiv#287): a block at the tip, then a competing one at its height. Held, the first leaves
    /// nothing to undo: the competitor executes over the same parent, and the chain goes on from either one. There is no
    /// store copy (CheckpointInterval 0), so anything that needed a restore would throw.
    /// </summary>
    [TestCase(true, TestName = "A_one_block_reorg_at_the_tip_needs_no_store_copy(the competitor wins)")]
    [TestCase(false, TestName = "A_one_block_reorg_at_the_tip_needs_no_store_copy(the first block wins after all)")]
    public void A_one_block_reorg_at_the_tip_needs_no_store_copy(bool competitorWins)
    {
        using ArkivChain chain = Open(holdHeadBlock: true);
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        Block fork20 = RabdiFixture.Sibling(B(20));
        _tree[fork20.Hash!] = fork20;

        Assert.That(chain.Execute(fork20, commit: true).StateRoot, Is.EqualTo(B(20).StateRoot!));
        Block winner = competitorWins ? fork20 : B(20);
        Block child = competitorWins ? RabdiFixture.OnParent(B(21), fork20) : B(21);
        _tree[child.Hash!] = child;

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
    public void Without_holding_a_one_block_reorg_at_the_tip_needs_a_store_copy()
    {
        using ArkivChain chain = Open();
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        Block fork20 = RabdiFixture.Sibling(B(20));
        _tree[fork20.Hash!] = fork20;

        InvalidOperationException? refused = Assert.Throws<InvalidOperationException>(() => chain.Execute(fork20, commit: true));
        Assert.That(refused!.Message, Does.Contain("no store copy"));
    }

    [Test]
    public void A_build_commits_the_held_parent_first()
    {
        using ArkivChain chain = Open(holdHeadBlock: true);
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        chain.PrepareBuild(B(21).Header);
        Assert.That(chain.Head, Is.EqualTo((20UL, B(20).Hash!)));
    }

    [Test]
    public void After_a_restart_a_held_block_is_executed_again()
    {
        using (ArkivChain chain = Open(holdHeadBlock: true))
        {
            for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        }

        using ArkivChain reopened = Open(holdHeadBlock: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Head, Is.EqualTo((19UL, B(19).Hash!)));
            Assert.That(reopened.Execute(B(21), commit: true).StateRoot, Is.EqualTo(B(21).StateRoot!));
            Assert.That(reopened.Head, Is.EqualTo((20UL, B(20).Hash!)));
        }
    }

    [Test]
    public void A_wal_failure_before_adoption_discards_the_staged_result_for_retry()
    {
        FaultingMemDb db = new();
        _db = db;
        using (ArkivChain chain = Open())
        {
            db.FailNextWal = true;
            IOException? failure = Assert.Throws<IOException>(() => chain.Execute(B(1), commit: true));
            ArkivBlockResult retried = chain.Execute(B(2), commit: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure, Is.Not.Null);
                Assert.That(retried.StateRoot, Is.EqualTo(B(2).StateRoot!));
                Assert.That(chain.Head, Is.EqualTo((2UL, B(2).Hash!)));
            }
        }

        using ArkivChain reopened = Open();
        bool replayFound = reopened.TryGetResult(B(2).Hash!, out ArkivBlockResult result);
        Assert.That(replayFound, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StateRoot, Is.EqualTo(B(2).StateRoot!));
            Assert.That(reopened.Head, Is.EqualTo((2UL, B(2).Hash!)));
        }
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
            for (int i = 0; i < firstEntity; i++) chain.Execute(RabdiFixture.Blocks[i], commit: true);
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
                return true;
            });
            using (Assert.EnterMultipleScope())
            {
                Assert.That(available, Is.False);
                Assert.That(readCalls, Is.Zero);
            }
            persistedNativeTag = new Hash256(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));
        }

        string checkpointRoot = Path.Combine(_directory, "store.checkpoints");
        string checkpoint = Path.Combine(checkpointRoot, $"{block.Number:D12}-{block.Hash}");
        Assert.That(Directory.Exists(checkpoint), Is.False);
        byte[]? pending = _db.Get(PendingKey);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedNativeTag, Is.EqualTo(block.Hash!));
            Assert.That(pending, Is.Not.Null);
            if (pending is not null)
            {
                Assert.That(pending, Has.Length.EqualTo(sizeof(ulong) + Hash256.Size));
                if (pending.Length == sizeof(ulong) + Hash256.Size)
                {
                    Assert.That(BinaryPrimitives.ReadUInt64BigEndian(pending), Is.EqualTo(block.Number));
                    Assert.That(new Hash256(pending.AsSpan(sizeof(ulong))), Is.EqualTo(persistedNativeTag));
                }
            }
        }

        using ArkivChain reopened = Open(checkpointInterval: block.Number, holdHeadBlock: true, blockTree: blockTree);
        bool resultFound = reopened.TryGetResult(block.Hash!, out ArkivBlockResult result);
        Assert.That(resultFound, Is.True);
        Hash256 reopenedNativeTag = new(ArkivNative.Head(reopened.Handle).AsSpan(sizeof(ulong), Hash256.Size));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Head, Is.EqualTo((block.Number, block.Hash!)));
            Assert.That(reopenedNativeTag, Is.EqualTo(block.Hash!));
            bool checkpointRootExists = Directory.Exists(checkpointRoot);
            Assert.That(checkpointRootExists, Is.True);
            string[] checkpointDirectories = checkpointRootExists ? Directory.GetDirectories(checkpointRoot) : [];
            Assert.That(checkpointDirectories, Is.EqualTo(new[] { checkpoint }));
            Assert.That(result.StateRoot, Is.EqualTo(block.StateRoot!));
        }
        Assert.That(result.Entities, Is.Not.Empty);

        ArkivEntitySnapshot snapshot = result.Entities[0];
        int reopenedReadCalls = 0;
        (bool reopenedAvailable, _, _) = reopened.TryReadAtCanonical(_ =>
        {
            reopenedReadCalls++;
            return true;
        });
        (bool entityFound, JsonElement? entity) = reopened.EntityAt(snapshot.Key, block.Number);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopenedAvailable, Is.True);
            Assert.That(reopenedReadCalls, Is.EqualTo(1));
            Assert.That(entityFound, Is.True);
            Assert.That(entity?.GetRawText(), Is.EqualTo(snapshot.Json is null ? null : System.Text.Encoding.UTF8.GetString(snapshot.Json)));
        }
    }

    [TestCase(true, TestName = "A_read_after_an_unrecorded_adoption_never_sees_the_child(canonical child)")]
    [TestCase(false, TestName = "A_read_after_an_unrecorded_adoption_never_sees_the_child(canonical parent)")]
    public void A_read_after_an_unrecorded_adoption_never_sees_the_child(bool canonicalIsChild)
    {
        FaultingMemDb db = new();
        _db = db;
        int firstEntity = RabdiFixture.EntityBlockIndexes.First();
        Block parent = RabdiFixture.Blocks[firstEntity - 1], child = RabdiFixture.Blocks[firstEntity];
        BlockHeader next = RabdiFixture.Blocks[firstEntity + 1].Header;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(child);
        using ArkivChain chain = Open(holdHeadBlock: true, blockTree: tree);
        for (int i = 0; i < firstEntity; i++) chain.Execute(RabdiFixture.Blocks[i], commit: true);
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
            Assert.That(chain.Rpc("arkiv_debugEntityExists", $"[\"{key}\"]").GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32006),
                "a raw read refuses as the module does: the store holds the child, which created the entity");
            Assert.That(db[PendingKey], Is.Not.Null, "reads leave the staged adoption to recovery");
        }

        // The next block's preparation records the adoption; the parent is then answered from the archive.
        tree.Head.Returns(child);
        chain.PrepareBuild(next);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((child.Number, child.Hash!)));
            Assert.That(db[PendingKey], Is.Null);
            Assert.That(rpc.arkiv_debugEntityExists(key, atParent).Data?.GetBoolean(), Is.False);
            Assert.That(chain.Rpc("arkiv_debugEntityExists", $"[\"{key}\"]").GetProperty("result").GetBoolean(), Is.True, "the recorded child is read at the head");
        }
    }

    private const string ZeroKey = "0x0000000000000000000000000000000000000000000000000000000000000000";

    [TestCase("arkiv_getEntity", "[\"" + ZeroKey + "\",0]", 0UL)]
    [TestCase("arkiv_debugEntityExists", "[\"" + ZeroKey + "\",\"0x0\"]", 0UL)]
    [TestCase("arkiv_debugEntityExists", "[\"" + ZeroKey + "\"]", 1UL)]
    [TestCase("arkiv_query", "[\"*\",{\"atBlock\":\"0x0\"}]", 0UL)]
    [TestCase("arkiv_getEntityCount", "[{\"block\":0}]", 0UL)]
    [TestCase("arkiv_getEntityCount", "[]", 1UL)]
    public void A_raw_read_refused_while_an_adoption_is_unrecorded_names_the_block_it_asked_for(string method, string parameters, ulong requested)
    {
        FaultingMemDb db = new();
        _db = db;
        using ArkivChain chain = Open();
        chain.Execute(B(1), commit: true);
        // Block 2's adoption is staged, and the sync after it fails before the store applies the block.
        db.FailNextWal = true;
        Assert.Throws<IOException>(() => chain.Execute(B(2), commit: true));

        JsonElement error = chain.Rpc(method, parameters).GetProperty("error");
        string message = $"block {requested} is unavailable: state for this block is not retained";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head.Number, Is.EqualTo(1UL));
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(-32006));
            Assert.That(error.GetProperty("message").GetString(), Is.EqualTo(message));
            Assert.That(error.GetProperty("data").GetRawText(), Is.EqualTo(JsonSerializer.Serialize(new { requested, latest = 1UL, message })), "the registered methods' error data");
        }
    }

    [Test]
    public void No_store_copy_is_served_while_an_adoption_is_unrecorded()
    {
        FaultingMemDb db = new();
        _db = db;
        int firstEntity = RabdiFixture.EntityBlockIndexes.First();
        Block parent = RabdiFixture.Blocks[firstEntity - 1], child = RabdiFixture.Blocks[firstEntity];
        BlockHeader next = RabdiFixture.Blocks[firstEntity + 1].Header;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(child);
        SpaceProbe probe = new();
        LevelLogger logger = new();
        ArkivConfig config = RabdiFixture.Config(_directory, holdHeadBlock: true);
        config.ServedCopyAge = 0;
        using ArkivChain chain = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, db, tree, logger.Manager, probe.Probe);
        for (int i = 0; i <= firstEntity; i++) chain.Execute(RabdiFixture.Blocks[i], commit: true);
        // The native store adopts the child; the batch recording it fails, so the arkiv database still records the parent.
        db.FailNextHeadBatch = true;
        Assert.Throws<IOException>(() => chain.PrepareBuild(next));

        Assert.That(chain.ServedCopy(parent.Number), Is.Null);
        Assert.That(() => logger.Containing("not copying the store to serve").Length, Is.EqualTo(1).After(10_000, 10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.Calls, Is.Zero, "no copy was started");
            Assert.That(ServedEntries(), Is.Empty);
            Assert.That(db[PendingKey], Is.Not.Null, "serving leaves the staged adoption to recovery");
        }

        chain.PrepareBuild(next);
        ArkivStoreCopy? copy = null;
        Assert.That(() => copy = chain.ServedCopy(child.Number), Is.Not.Null.After(60_000, 50));
        using (Assert.EnterMultipleScope())
        {
            Assert.That((copy!.Number, copy.Hash), Is.EqualTo((child.Number, child.Hash)));
            Assert.That(CheckpointNativeTag(copy.Directory), Is.EqualTo(child.Hash), "the copy holds the block it is named after");
        }
    }

    [Test]
    public void A_failed_checkpoint_restore_preserves_managed_head_and_entity_history()
    {
        FaultingMemDb db = new();
        _db = db;
        int firstEntityHeight = RabdiFixture.EntityBlockIndexes.First() + 1;
        int checkpointHeight = firstEntityHeight - 2;
        int forkHeight = firstEntityHeight - 1;
        ArkivEntitySnapshot? snapshot = null;
        (ulong Number, Hash256 Hash) previousHead;
        byte[] previousEntityRow;
        using ArkivChain chain = Open(checkpointInterval: (ulong)checkpointHeight);
        for (int number = 1; number <= firstEntityHeight + 1; number++)
        {
            ArkivBlockResult result = chain.Execute(B(number), commit: true);
            if (number == firstEntityHeight) snapshot = result.Entities[0];
        }

        Assert.That(snapshot, Is.Not.Null);
        ArkivEntitySnapshot capturedSnapshot = snapshot!.Value;
        previousHead = chain.Head;
        previousEntityRow = _db.Get(EntityValueKey(capturedSnapshot.Key, (ulong)firstEntityHeight))!;
        Assert.That(previousEntityRow, Is.Not.Null);

        Block fork = RabdiFixture.Sibling(B(forkHeight));
        _tree[fork.Hash!] = fork;
        db.FailNextGetAllAfterEntityIndex = capturedSnapshot.Key;
        IOException? failure = Assert.Throws<IOException>(() => chain.Execute(fork, commit: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Not.Null);
            Assert.That(chain.Head, Is.EqualTo(previousHead));
            Assert.That(_db.Get(EntityValueKey(capturedSnapshot.Key, (ulong)firstEntityHeight)), Is.EqualTo(previousEntityRow));
        }
    }

    [Test]
    public void A_reorg_with_no_store_copy_on_the_new_branch_is_refused()
    {
        using ArkivChain chain = Open();
        for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        Block fork11 = RabdiFixture.Sibling(B(11));
        _tree[fork11.Hash!] = fork11;

        InvalidOperationException? refused = Assert.Throws<InvalidOperationException>(() => chain.Execute(fork11, commit: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused!.Message, Does.Contain("no store copy"));
            Assert.That(chain.Head.Number, Is.EqualTo(20));
        }
    }

    /// <summary>
    /// The archive answers an entity as of a past block with what the last block at or before it that touched the
    /// entity left: its snapshot, or nothing once it was deleted or expired; before its first touch it is not found.
    /// Every entity the chain touches, among them one updated after its creation and one deleted or expired after it,
    /// is asked at each block that touched it and at the blocks just before and after, so a history that is right only
    /// at an entity's creation block and at the head fails at the blocks between. At the head, the archive is read for
    /// the first entity and those two, and GolemDB agrees with it on whether each exists.
    /// </summary>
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
        // At the head, the archive itself answers what the last touch left, and GolemDB agrees with it.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrong, Is.Empty, $"{wrong.Count} of {asked} answers for {touches.Count} entities differ");
            foreach (Hash256 key in new[] { touches.First().Key, updated!, removed! })
            {
                (bool expectedFound, string? expected) = StateAt(touches[key], head);
                (bool found, JsonElement? archived) = chain.EntityAt(key, head);
                JsonElement live = chain.Rpc("arkiv_debugEntityExists", $"[\"{key}\"]");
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
                (found, json) = (true, snapshot is null ? null : System.Text.Encoding.UTF8.GetString(snapshot));
            }
            return (found, json);
        }
    }

    [Test]
    public void Rpc_refuses_past_blocks_as_the_reference_does()
    {
        using ArkivChain chain = Open();
        for (int n = 1; n <= 10; n++) chain.Execute(B(n), commit: true);
        JsonElement past = chain.Rpc("arkiv_getEntityCount", "[{\"block\":5}]");
        Assert.That(past.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32006));
        JsonElement head = chain.Rpc("arkiv_getEntityCount", "[]");
        Assert.That(head.GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Number));
    }

    [Test]
    public void Accounts_read_back_from_the_store()
    {
        // Block 409 carries Rabdi's first plain transfer, 100 ETH.
        Block block = B(409);
        Transaction transfer = block.Transactions[1];
        using ArkivChain chain = Open();
        for (int n = 1; n <= 409; n++) chain.Execute(B(n), commit: true);

        (bool exists, _, ulong nonce) = chain.Account(transfer.SenderAddress!);
        (bool funded, UInt256 balance, _) = chain.Account(transfer.To!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists, Is.True);
            Assert.That(nonce, Is.EqualTo(transfer.Nonce + 1));
            Assert.That(funded, Is.True);
            Assert.That(balance, Is.GreaterThanOrEqualTo(transfer.Value));

            // The block reports both, with the store's values: they are what the account trie mirrors.
            Assert.That(chain.TryGetResult(block.Hash!, out ArkivBlockResult result), Is.True);
            Assert.That(result.Accounts, Does.Contain(new ArkivAccount(transfer.SenderAddress!, chain.Account(transfer.SenderAddress!).Balance, nonce)));
            Assert.That(result.Accounts, Does.Contain(new ArkivAccount(transfer.To!, balance, chain.Account(transfer.To!).Nonce)));
        }
    }

    [Test]
    public void The_protocol_purge_is_not_an_account_transaction()
    {
        // arkiv_transact runs purgeExpired with no sender checks and no charge: its nonce is the block number, and its
        // sender never becomes an account.
        using ArkivChain chain = Open();
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(B(5).Transactions[0].Nonce, Is.EqualTo(5UL));
            Assert.That(chain.Account(RabdiFixture.PurgeCaller).Exists, Is.False);
        }
    }

    [Test]
    public void A_store_directory_with_a_trailing_separator_copies_beside_the_store()
    {
        string store = Path.Combine(_directory, "store");
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.StoreDirectory = store + Path.DirectorySeparatorChar;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using ArkivChain chain = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, _db, tree).FollowedBy(tree, _tree);
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);
        ArkivStoreCopy? served = null;
        Assert.That(() => served = chain.ServedCopy(5), Is.Not.Null.After(60_000, 50));

        string copyName = $"{5:D12}-{B(5).Hash}";
        string checkpoint = Path.Combine(_directory, "store.checkpoints", copyName);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.StoreDirectory, Is.EqualTo(store));
            Assert.That(Directory.Exists(checkpoint), Is.True, "the checkpoint is a sibling of the store");
            Assert.That(served!.Directory, Is.EqualTo(Path.Combine(_directory, "store.served", copyName)));
            Assert.That(Directory.GetFileSystemEntries(store).Select(Path.GetFileName), Has.None.StartsWith("."), "no copy root inside the store");
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CheckpointNativeTag(checkpoint), Is.EqualTo(B(5).Hash));
            Assert.That(CheckpointNativeTag(served!.Directory), Is.EqualTo(B(5).Hash));
        }
    }

    [TestCase("", TestName = "A_copy_into_its_own_source_is_refused_before_anything_is_created(itself)")]
    [TestCase("/", TestName = "A_copy_into_its_own_source_is_refused_before_anything_is_created(itself with a separator)")]
    [TestCase("/nested/copy", TestName = "A_copy_into_its_own_source_is_refused_before_anything_is_created(inside)")]
    public void A_copy_into_its_own_source_is_refused_before_anything_is_created(string suffix)
    {
        string source = Path.Combine(_directory, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "data"), "x");
        string destination = source + suffix.Replace('/', Path.DirectorySeparatorChar);

        // Refused by the copy's own check, by its message: copying a file onto itself fails with an IOException too.
        Assert.That(() => ArkivChain.CopyDirectory(source, destination), Throws.TypeOf<IOException>()
            .With.Message.EqualTo($"Arkiv: refusing to copy {source} to {destination}, which is the source itself or lies inside it"));

        Assert.That(Directory.GetFileSystemEntries(source).Select(Path.GetFileName), Is.EqualTo(new[] { "data" }));
        ArkivChain.CopyDirectory(source, source + "-sibling");
        Assert.That(File.ReadAllText(Path.Combine(source + "-sibling", "data")), Is.EqualTo("x"), "a sibling destination is copied");
    }

    [Test]
    public void A_copy_into_its_own_source_through_a_directory_link_is_refused()
    {
        string source = Path.Combine(_directory, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "data"), "x");
        string alias = Path.Combine(_directory, "alias");
        Directory.CreateSymbolicLink(alias, source);
        string relativeAlias = Path.Combine(_directory, "relative-alias");
        Directory.CreateSymbolicLink(relativeAlias, "source");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => ArkivChain.CopyDirectory(source, Path.Combine(alias, "copy")), Throws.TypeOf<IOException>().With.Message.Contains("refusing to copy"), "into the source through a link to it");
            Assert.That(() => ArkivChain.CopyDirectory(alias, Path.Combine(source, "copy")), Throws.TypeOf<IOException>().With.Message.Contains("refusing to copy"), "from a link into its target");
            Assert.That(() => ArkivChain.CopyDirectory(source, relativeAlias), Throws.TypeOf<IOException>().With.Message.Contains("refusing to copy"), "onto a relative link to the source");
        }
        Assert.That(Directory.GetFileSystemEntries(source).Select(Path.GetFileName), Is.EqualTo(new[] { "data" }), "nothing was created");
        ArkivChain.CopyDirectory(alias, Path.Combine(_directory, "copy"));
        Assert.That(File.ReadAllText(Path.Combine(_directory, "copy", "data")), Is.EqualTo("x"), "a link to the source is copied elsewhere");
    }

    [Test]
    public void Switching_entity_history_off_and_on_leaves_the_unrecorded_blocks_unavailable()
    {
        int created = RabdiFixture.EntityBlockIndexes.First() + 1;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(created + 3));
        using (ArkivChain on = Open(blockTree: tree))
        {
            for (int n = 1; n < created - 1; n++) on.Execute(B(n), commit: true);
        }
        Hash256 key = Keccak.Zero;
        using (ArkivChain off = RabdiFixture.OpenChain(_directory, _db, tree, entityHistory: false))
        {
            for (int n = created - 1; n <= created + 1; n++)
            {
                ArkivBlockResult result = off.Execute(B(n), commit: true);
                if (n == created) key = result.Entities.First(e => e.Json is not null).Key;
            }
        }
        using ArkivChain again = Open(blockTree: tree);
        for (int n = created + 2; n <= created + 3; n++) again.Execute(B(n), commit: true);
        ArkivRpcModule rpc = new(again, tree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.arkiv_getEntity(key, created.ToString()).ErrorCode, Is.EqualTo(-32006), "the entity's creation block went unrecorded");
            Assert.That(rpc.arkiv_debugEntityExists(key, created.ToString()).ErrorCode, Is.EqualTo(-32006));
            Assert.That(rpc.arkiv_debugEntityExists(key, (created + 2).ToString()).ErrorCode, Is.EqualTo(-32006), "recording again does not recover the gap");
            Assert.That(rpc.arkiv_debugEntityExists(key, (created - 2).ToString()).Data?.GetBoolean(), Is.False, "blocks before the gap still answer");
            Assert.That(rpc.arkiv_debugEntityExists(key).Result.ResultType, Is.EqualTo(ResultType.Success), "the head is read from the store");
        }
    }

    [Test]
    public void A_restore_from_a_fully_recorded_prefix_clears_the_unknown_history_without_a_restart()
    {
        using (ArkivChain on = Open(checkpointInterval: 10))
        {
            for (int n = 1; n <= 10; n++) on.Execute(B(n), commit: true);
        }
        using (ArkivChain off = RabdiFixture.OpenChain(_directory, _db, RabdiFixture.BlockTreeOver(_tree), checkpointInterval: 10, entityHistory: false))
        {
            for (int n = 11; n <= 15; n++) off.Execute(B(n), commit: true);
        }
        using ArkivChain chain = Open(checkpointInterval: 10);
        for (int n = 16; n <= 20; n++) chain.Execute(B(n), commit: true);
        bool unknownBefore = chain.IsEntityHistoryUnavailable(12);

        // A fork at 12 restores the copy at 10, below the unrecorded blocks, and replays 11 with history on.
        Block fork = RabdiFixture.Sibling(B(12));
        _tree[fork.Hash!] = fork;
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
        ArkivConfig config = RabdiFixture.Config(_directory, entityHistory: false);
        using (ArkivChain chain = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, db, RabdiFixture.BlockTreeOver(_tree), logger.Manager))
        {
            db.FailNextHeadBatch = true;
            Assert.Throws<IOException>(() => chain.Execute(B(1), commit: true));
            Assert.That(CutoffMessages(logger), Is.Empty, "an aborted publication logs nothing");

            for (int n = 2; n <= 5; n++) chain.Execute(B(n), commit: true);
            _ = chain.Rpc("arkiv_getEntityCount", "[]");
        }
        using (ArkivChain reopened = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, db, RabdiFixture.BlockTreeOver(_tree), logger.Manager))
        {
            reopened.Execute(B(6), commit: true);
        }

        (string Level, string Text)[] messages = CutoffMessages(logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(messages, Has.Length.EqualTo(1), "the retried publication logs once; later imports and reads add nothing");
            Assert.That(messages[0].Text, Does.Contain("unknown from block 1:").And.Contain("EntityHistory is off"));
            Assert.That(messages[0].Level, Is.EqualTo("Info"), "the operator turned history off");
        }
    }

    [Test]
    public void An_earlier_unknown_history_height_is_logged_with_its_new_height()
    {
        LevelLogger logger = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = Open(blockTree: tree))
        {
            for (int n = 1; n <= 12; n++) chain.Execute(B(n), commit: true);
        }
        // As an earlier version left the database: no history-tracking stamp, history unknown from 10. With EntityHistory
        // off its archive is not checked, so history is unknown from genesis.
        _db[HistoryTrackingKey] = null;
        _db[UnknownHistoryKey] = HeightBytes(10);

        for (int open = 0; open < 2; open++)
        {
            using ArkivChain upgraded = RabdiFixture.OpenChain(RabdiFixture.Config(_directory, entityHistory: false), new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager);
            upgraded.Execute(B(13 + open), commit: true);
        }

        (string Level, string Text)[] messages = CutoffMessages(logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(messages, Has.Length.EqualTo(1), "the second open finds the stamp and logs nothing");
            Assert.That(messages[0].Text, Does.Contain("unknown from block 1:").And.Contain("without entity-history tracking"));
            Assert.That(messages[0].Level, Is.EqualTo("Warn"), "startup left history unknown");
            Assert.That(_db[UnknownHistoryKey], Is.EqualTo(HeightBytes(1)));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void A_store_past_genesis_without_a_recorded_head_is_named_as_the_reason_whatever_the_setting(bool entityHistory)
    {
        using (ArkivChain writer = Open()) writer.Execute(B(1), commit: true);
        // The store holds block 1; the arkiv database records no head and predates the history-tracking stamp.
        _db[HeadKey] = null;
        _db[HistoryTrackingKey] = null;
        LevelLogger logger = new();
        using ArkivChain reopened = RabdiFixture.OpenChain(RabdiFixture.Config(_directory, entityHistory: entityHistory), new InitConfig { BaseDbPath = _directory }, _db, RabdiFixture.BlockTreeOver(_tree), logger.Manager);

        (string Level, string Text)[] messages = CutoffMessages(logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(messages, Has.Length.EqualTo(1));
            Assert.That(messages[0].Text, Does.Contain("unknown from block 1: the store is past genesis, but the arkiv database records no head beyond it."));
            Assert.That(messages[0].Level, Is.EqualTo("Warn"));
        }
    }

    [Test]
    public void A_restore_that_cannot_rebuild_history_logs_its_unknown_height_once()
    {
        LevelLogger logger = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval: 5), new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager);
        for (int n = 1; n <= 10; n++) chain.Execute(B(n), commit: true);
        // A sibling of 9 restores the copy at 5 and replays 6-8: nothing is lost.
        Block sibling = RabdiFixture.Sibling(B(9));
        _tree[sibling.Hash!] = sibling;
        chain.Execute(sibling, commit: true);
        Assert.That(CutoffMessages(logger), Is.Empty);

        // Back on 11 restores the copy at 10, whose block's cached result is gone, so its entity history is unknown.
        _db[ResultKey(B(10).Hash!)] = null;
        for (int n = 11; n <= 13; n++) chain.Execute(B(n), commit: true);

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
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain on = RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval: 10), new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager))
        {
            for (int n = 1; n <= 20; n++) on.Execute(B(n), commit: true);
            // A sibling of 15 restores the copy at 10; the copy at 20 stays, above the fork.
            Block sibling = RabdiFixture.Sibling(B(15));
            _tree[sibling.Hash!] = sibling;
            on.Execute(sibling, commit: true);
        }
        Assert.That(CutoffMessages(logger), Is.Empty);

        // With history off, back on 21 restores the copy at 20: blocks 15-20 come back unrecorded.
        using ArkivChain off = RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval: 10, entityHistory: false), new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager);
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

    [Test]
    public void The_check_of_a_legacy_archive_records_the_blocks_imported_with_history_off()
    {
        int created = RabdiFixture.EntityBlockIndexes.First() + 1;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain on = Open(blockTree: tree))
        {
            for (int n = 1; n < created - 1; n++) on.Execute(B(n), commit: true);
        }
        ArkivEntitySnapshot snapshot = default;
        using (ArkivChain off = RabdiFixture.OpenChain(_directory, _db, tree, entityHistory: false))
        {
            for (int n = created - 1; n <= created + 1; n++)
            {
                ArkivBlockResult result = off.Execute(B(n), commit: true);
                if (n == created) snapshot = result.Entities.First(e => e.Json is not null);
            }
        }
        // As an earlier version left the database: nothing recorded for the blocks imported with history off, no stamp.
        _db[HistoryTrackingKey] = null;
        _db[UnknownHistoryKey] = null;

        LevelLogger logger = new();
        using ArkivChain upgraded = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager);
        bool unavailableBeforeTheCheck = upgraded.IsEntityHistoryUnavailable((ulong)created);
        upgraded.Execute(B(created + 2), commit: true);

        (bool found, JsonElement? entity) = upgraded.EntityAt(snapshot.Key, (ulong)created);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unavailableBeforeTheCheck, Is.True, "past reads wait for the check");
            Assert.That(upgraded.IsEntityHistoryUnavailable((ulong)created), Is.False);
            Assert.That(found, Is.True);
            Assert.That(entity?.GetRawText(), Is.EqualTo(System.Text.Encoding.UTF8.GetString(snapshot.Json!)));
            Assert.That(_db[UnknownHistoryKey], Is.Null);
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(logger.LevelsOf("predates entity-history tracking; rebuilding"), Is.EqualTo(new[] { "Info" }));
            Assert.That(logger.LevelsOf("is complete"), Is.EqualTo(new[] { "Info" }));
            Assert.That(CutoffMessages(logger), Is.Empty);
        }
    }

    [Test]
    public void Rebuilding_a_legacy_archive_drops_an_abandoned_blocks_entity_at_a_height_the_recorded_branch_never_touched()
    {
        int created = RabdiFixture.EntityBlockIndexes.First() + 1;
        // The recorded branch: an empty block where the abandoned one creates an entity, then another empty block.
        Block empty = EmptyAfter(B(created - 1));
        Block next = EmptyAfter(empty);
        _tree[empty.Hash!] = empty;
        _tree[next.Hash!] = next;
        // A sorted store, as RocksDB is; it can drop the archive's writes, as an earlier version's reorg left them.
        TestMemDb db = new();
        _db = db;
        bool keepArchive = false;
        db.WriteFunc = (key, _) => !keepArchive || key.Length == 0 || key[0] is not (0x03 or 0x04);
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        Hash256 key;
        using (ArkivChain earlier = Open(checkpointInterval: (ulong)(created - 1), blockTree: tree))
        {
            for (int n = 1; n < created; n++) earlier.Execute(B(n), commit: true);
            key = earlier.Execute(B(created), commit: true).Entities.First(e => e.Json is not null).Key;
            keepArchive = true;
            earlier.Execute(empty, commit: true);
            keepArchive = false;
            earlier.Execute(next, commit: true);
            Assert.That(earlier.EntityAt(key, (ulong)created).Found, Is.True, "the abandoned block's snapshot is left in the archive");
        }
        db[HistoryTrackingKey] = null;
        tree.Head.Returns(next);

        LevelLogger logger = new();
        using ArkivChain upgraded = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree, logger.Manager);
        ArkivRpcModule rpc = new(upgraded, tree);
        ResultWrapper<JsonElement?> exists = rpc.arkiv_debugEntityExists(key, created.ToString());
        ResultWrapper<JsonElement?> entity = rpc.arkiv_getEntity(key, created.ToString());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists.Data?.GetBoolean(), Is.False, "the recorded branch never created it");
            Assert.That(entity.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(entity.Data, Is.Null);
            Assert.That(upgraded.EntityAt(key, (ulong)created).Found, Is.False);
            Assert.That(db[EntityValueKey(key, (ulong)created)], Is.Null);
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(db[UnknownHistoryKey], Is.Null);
            Assert.That(logger.LevelsOf("is complete"), Is.EqualTo(new[] { "Info" }));
        }
    }

    [Test]
    public void Rebuilding_a_legacy_archive_over_a_missing_header_keeps_no_history()
    {
        int created = RabdiFixture.EntityBlockIndexes.First() + 1;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        Hash256 key;
        using (ArkivChain chain = Open(blockTree: tree))
        {
            for (int n = 1; n < created; n++) chain.Execute(B(n), commit: true);
            key = chain.Execute(B(created), commit: true).Entities.First(e => e.Json is not null).Key;
            for (int n = created + 1; n <= created + 3; n++) chain.Execute(B(n), commit: true);
        }
        _db[HistoryTrackingKey] = null;
        // Results missing above and below the entity's block, and a header missing below that.
        _db[ResultKey(B(created + 2).Hash!)] = null;
        _db[ResultKey(B(created - 1).Hash!)] = null;
        _tree.Remove(B(2).Hash!);

        // A preparation that moves the store rebuilds first; the empty block it commits adds no archive row.
        Block empty = EmptyAfter(B(created + 3));
        _tree[empty.Hash!] = empty;

        LevelLogger logger = new();
        using ArkivChain upgraded = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager);
        upgraded.PrepareBuild(EmptyAfter(empty).Header);

        (string Level, string Text)[] messages = CutoffMessages(logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_db[UnknownHistoryKey], Is.EqualTo(HeightBytes(1)), "nothing below a missing header is tied to the recorded branch");
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(upgraded.IsEntityHistoryUnavailable(1), Is.True);
            Assert.That(_db[EntityValueKey(key, (ulong)created)], Is.Null, "no row is kept where history is unknown");
            Assert.That(_db.GetAllKeys().Count(k => k[0] is 0x03 or 0x04), Is.Zero);
            Assert.That(messages, Has.Length.EqualTo(1));
            Assert.That(messages[0].Text, Does.Contain("unknown from block 1:").And.Contain("a header between its recorded head and genesis is missing"));
            Assert.That(messages[0].Level, Is.EqualTo("Warn"));
        }
    }

    [Test]
    public void A_refused_read_leaves_a_legacy_archive_unchanged()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = Open(blockTree: tree))
        {
            for (int n = 1; n <= 4; n++) chain.Execute(B(n), commit: true);
        }
        _db[HistoryTrackingKey] = null;
        // After the restart the block tree is behind the recorded head 4, and the header of 3 is not there yet.
        tree.Head.Returns(B(1));
        _tree.Remove(B(3).Hash!);
        using ArkivChain restarted = Open(blockTree: tree);
        ArkivRpcModule rpc = new(restarted, tree);

        ResultWrapper<JsonElement?> refused = rpc.arkiv_getEntityCount();
        byte[]? stampAfterRefusal = _db[HistoryTrackingKey];
        byte[]? cutoffAfterRefusal = _db[UnknownHistoryKey];
        _tree[B(3).Hash!] = B(3);
        tree.Head.Returns(B(4));
        ResultWrapper<JsonElement?> past = rpc.arkiv_debugEntityExists(Keccak.Zero, "1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ErrorCode, Is.EqualTo(-32006));
            Assert.That(stampAfterRefusal, Is.Null, "a refused read does not rebuild the archive");
            Assert.That(cutoffAfterRefusal, Is.Null);
            Assert.That(past.Result.ResultType, Is.EqualTo(ResultType.Success), "the rebuild ran once the read was answerable");
            Assert.That(past.Data?.GetBoolean(), Is.False);
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(_db[UnknownHistoryKey], Is.Null);
        }
    }

    [Test]
    public void A_read_only_overlay_does_not_certify_a_rebuilt_legacy_archive()
    {
        int created = RabdiFixture.EntityBlockIndexes.First() + 1;
        Block empty = EmptyAfter(B(created - 1));
        Block next = EmptyAfter(empty);
        _tree[empty.Hash!] = empty;
        _tree[next.Hash!] = next;
        TestMemDb db = new();
        _db = db;
        bool keepArchive = false;
        db.WriteFunc = (key, _) => !keepArchive || key.Length == 0 || key[0] is not (0x03 or 0x04);
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        Hash256 key;
        using (ArkivChain earlier = Open(checkpointInterval: (ulong)(created - 1), blockTree: tree))
        {
            for (int n = 1; n < created; n++) earlier.Execute(B(n), commit: true);
            key = earlier.Execute(B(created), commit: true).Entities.First(e => e.Json is not null).Key;
            keepArchive = true;
            earlier.Execute(empty, commit: true);
            keepArchive = false;
            earlier.Execute(next, commit: true);
        }
        db[HistoryTrackingKey] = null;
        tree.Head.Returns(next);

        // The adapter Init.DiagnosticMode=ReadOnlyDb gives: deletes only reach an in-memory layer over the disk rows.
        LevelLogger logger = new();
        using ReadOnlyDb overlay = new(db, createInMemWriteStore: true);
        using ArkivChain reader = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, overlay, tree, logger.Manager);
        ArkivRpcModule rpc = new(reader, tree);
        ResultWrapper<JsonElement?> exists = rpc.arkiv_debugEntityExists(key, created.ToString());
        ResultWrapper<JsonElement?> entity = rpc.arkiv_getEntity(key, created.ToString());
        ResultWrapper<JsonElement?> latest = rpc.arkiv_debugEntityExists(key);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists.ErrorCode, Is.EqualTo(-32006), "the abandoned block's entity is not served");
            Assert.That(entity.ErrorCode, Is.EqualTo(-32006));
            Assert.That(latest.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(latest.Data?.GetBoolean(), Is.False);
            Assert.That(overlay.Get(HistoryTrackingKey), Is.Null, "nothing claims the archive complete");
            Assert.That(db[HistoryTrackingKey], Is.Null);
            Assert.That(logger.LevelsOf("cannot be rebuilt"), Is.EqualTo(new[] { "Warn" }));
            Assert.That(logger.Containing("is complete"), Is.Empty);
        }
    }

    [TestCase(false, "a removed row still reads back")]
    [TestCase(true, "its key scan is not in strictly ascending order")]
    public void A_rebuild_the_database_cannot_support_publishes_nothing(bool descendingScan, string reason)
    {
        FaultingMemDb db = new();
        _db = db;
        // Through the second block that changes entities: at least two snapshot rows.
        int head = RabdiFixture.EntityBlockIndexes.Skip(1).First() + 1;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = Open(blockTree: tree))
        {
            for (int n = 1; n <= head; n++) chain.Execute(B(n), commit: true);
        }
        db[HistoryTrackingKey] = null;
        int snapshots = db.GetAllKeys().Count(k => k[0] == 0x04);
        // Each check alone: removals that do not take under an ordered scan, or a scan out of order with removals that do.
        if (descendingScan) db.DescendingKeys = true;
        else db.IgnoreHistoryRemovals = true;

        LevelLogger logger = new();
        using ArkivChain upgraded = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree, logger.Manager);
        // A preparation that moves the store, by one block: the rebuild runs first.
        upgraded.PrepareBuild(B(head + 2).Header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Is.GreaterThan(1), "the scan has keys to compare");
            Assert.That(db[HistoryTrackingKey], Is.Null, "nothing claims the archive complete");
            Assert.That(upgraded.IsEntityHistoryUnavailable(1), Is.True);
            Assert.That(logger.Containing(reason).Select(m => m.Level), Is.EqualTo(new[] { "Warn" }));
            Assert.That(upgraded.Head, Is.EqualTo(((ulong)head + 1, B(head + 1).Hash!)), "the store carries on");
        }
    }

    /// <summary>A block after <paramref name="parent"/> with no transactions: it changes nothing, so the store commits nothing for it.</summary>
    private static Block EmptyAfter(Block parent)
    {
        BlockHeader header = B((int)parent.Number + 1).Header.Clone();
        header.ParentHash = parent.Hash;
        header.StateRoot = parent.StateRoot;
        header.TxRoot = Keccak.EmptyTreeHash;
        header.ReceiptsRoot = Keccak.EmptyTreeHash;
        header.Bloom = Bloom.Empty;
        header.GasUsed = 0;
        header.Hash = header.CalculateHash();
        return new Block(header, [], [], []);
    }

    [Test]
    public void The_check_of_a_legacy_archive_leaves_history_unknown_from_a_block_without_its_result()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = Open(blockTree: tree))
        {
            for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        }
        _db[HistoryTrackingKey] = null;
        _db[ResultKey(B(12).Hash!)] = null;

        LevelLogger logger = new();
        using ArkivChain upgraded = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager);
        upgraded.Execute(B(21), commit: true);

        (string Level, string Text)[] messages = CutoffMessages(logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_db[UnknownHistoryKey], Is.EqualTo(HeightBytes(12)));
            Assert.That(_db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(upgraded.IsEntityHistoryUnavailable(11), Is.False);
            Assert.That(upgraded.IsEntityHistoryUnavailable(12), Is.True);
            Assert.That(messages, Has.Length.EqualTo(1));
            Assert.That(messages[0].Text, Does.Contain("unknown from block 12:").And.Contain("block 12's cached result is missing"));
            Assert.That(messages[0].Level, Is.EqualTo("Warn"), "a gap remains");
            Assert.That(logger.Containing("is complete"), Is.Empty);
        }
    }

    [Test]
    public void An_interrupted_check_of_a_legacy_archive_runs_again()
    {
        FaultingMemDb db = new();
        _db = db;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain chain = Open(blockTree: tree))
        {
            for (int n = 1; n <= 20; n++) chain.Execute(B(n), commit: true);
        }
        db[HistoryTrackingKey] = null;
        db[ResultKey(B(12).Hash!)] = null;

        LevelLogger logger = new();
        using (ArkivChain interrupted = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree, logger.Manager))
        {
            db.FailNextStampBatch = true;
            Assert.Throws<IOException>(() => interrupted.Execute(B(21), commit: true));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(db[HistoryTrackingKey], Is.Null, "the stamp is written last");
                Assert.That(db[UnknownHistoryKey], Is.EqualTo(HeightBytes(12)), "the unknown height is written and read back before the stamp");
                Assert.That(interrupted.IsEntityHistoryUnavailable(5), Is.True, "past reads still wait for the check");
                Assert.That(interrupted.Head, Is.EqualTo((21UL, B(21).Hash!)), "the stamp follows the block's adoption");
            }
        }

        using ArkivChain reopened = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, db, tree, logger.Manager);
        reopened.Execute(B(22), commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.LevelsOf("predates entity-history tracking; rebuilding"), Is.EqualTo(new[] { "Info", "Info" }), "the rebuild starts over");
            Assert.That(db[UnknownHistoryKey], Is.EqualTo(HeightBytes(12)));
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(reopened.Head, Is.EqualTo((22UL, B(22).Hash!)));
            Assert.That(reopened.IsEntityHistoryUnavailable(11), Is.False);
        }
    }

    private static (string Level, string Text)[] CutoffMessages(LevelLogger logger) => logger.Containing("entity history is unknown from block");

    private static readonly byte[] UnknownHistoryKey = [0x05, (byte)'U'];
    private static readonly byte[] HistoryTrackingKey = [0x05, (byte)'T'];

    private static byte[] HeightBytes(ulong height)
    {
        byte[] bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, height);
        return bytes;
    }

    [Test]
    public void A_served_copy_short_of_space_is_refused_before_copying_and_retried_only_after_the_interval()
    {
        SpaceProbe probe = new() { Available = 0 };
        using ArkivChain chain = OpenServing(probe, servedCopyAge: 5);
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);

        Assert.That(chain.ServedCopy(5), Is.Null);
        Assert.That(() => probe.Calls, Is.EqualTo(1).After(10_000, 10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RequestsStartNoCopy(chain, 5, probe, 1), Is.True, "a request after the failure starts no copy");
            Assert.That(ServedEntries(), Is.Empty, "refused before anything was copied");
        }

        for (int n = 6; n <= 9; n++) chain.Execute(B(n), commit: true);
        Assert.That(RequestsStartNoCopy(chain, 9, probe, 1), Is.True, "four blocks on, the interval has not passed");

        chain.Execute(B(10), commit: true);
        probe.Available = long.MaxValue;
        ArkivStoreCopy? copy = null;
        Assert.That(() => copy = chain.ServedCopy(10), Is.Not.Null.After(60_000, 50));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.Calls, Is.EqualTo(2));
            Assert.That((copy!.Number, copy.Hash), Is.EqualTo((10UL, B(10).Hash)));
            Assert.That(ServedEntries(), Is.EquivalentTo(new[] { $"{10:D12}-{B(10).Hash}", $"{10:D12}-{B(10).Hash}.label" }));
            Assert.That(copy.Files, Is.Not.Empty);
            Assert.That(CheckpointNativeTag(copy.Directory), Is.EqualTo(B(10).Hash));
        }
    }

    [Test]
    public void A_copy_failing_midway_leaves_no_partial_and_the_earlier_copy_stays_served()
    {
        SpaceProbe probe = new();
        using ArkivChain chain = OpenServing(probe, servedCopyAge: 5);
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);
        ArkivStoreCopy? first = null;
        Assert.That(() => first = chain.ServedCopy(5), Is.Not.Null.After(60_000, 50));
        for (int n = 6; n <= 10; n++) chain.Execute(B(n), commit: true);

        // A file the copy cannot read: it fails after the staging directory was made and partly filled.
        string unreadable = Path.Combine(_directory, "store", "zz-unreadable");
        File.CreateSymbolicLink(unreadable, Path.Combine(_directory, "missing"));
        try
        {
            Assert.That(chain.ServedCopy(10), Is.Null);
            Assert.That(() => probe.Calls, Is.EqualTo(2).After(10_000, 10));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(RequestsStartNoCopy(chain, 10, probe, 2), Is.True, "a request after the failure starts no copy");
                Assert.That(ServedEntries(), Is.EquivalentTo(new[] { $"{5:D12}-{B(5).Hash}", $"{5:D12}-{B(5).Hash}.label" }), "no partial copy is left");
                Assert.That(chain.ServedCopy(5), Is.SameAs(first), "the earlier copy is still served");
            }
        }
        finally
        {
            File.Delete(unreadable);
        }
    }

    [Test]
    public void Concurrent_requests_start_one_served_copy()
    {
        using ManualResetEventSlim spaceChecked = new();
        SpaceProbe probe = new() { Gate = spaceChecked };
        TestLogger logger = new();
        // No interval: only the copy already running keeps the others from starting one.
        using ArkivChain chain = OpenServing(probe, servedCopyAge: 0, new OneLoggerLogManager(new ILogger(logger)));
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);

        Parallel.For(0, 8, _ => chain.ServedCopy(5));
        Assert.That(() => probe.Calls, Is.EqualTo(1).After(10_000, 10));
        Task first = CopyWorker(chain);
        Parallel.For(0, 8, _ => chain.ServedCopy(5));
        spaceChecked.Set();

        // Every copy started logs when it is served, a later one too: it finds the first one's directory and reuses it.
        Assert.That(() => chain.ServedCopy(5), Is.Not.Null.After(60_000, 50));
        AwaitWorker(first);
        using (Assert.EnterMultipleScope())
        {
            // A request sets the worker of any copy it starts before it returns: none after the first started another.
            Assert.That(CopyWorker(chain), Is.SameAs(first), "one copy for all the requests");
            Assert.That(ServingMessages(logger), Is.EqualTo(1));
            Assert.That(probe.Calls, Is.EqualTo(1));
        }
    }

    private static int ServingMessages(TestLogger logger) =>
        logger.GetSnapshot().Count(m => m.Contains("serving a store copy at block"));

    [Test]
    public void A_request_past_the_head_starts_and_charges_no_copy()
    {
        SpaceProbe probe = new();
        using ArkivChain chain = OpenServing(probe, servedCopyAge: 64);
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RequestsStartNoCopy(chain, 6, probe, 0), Is.True);
            Assert.That(Directory.Exists(Path.Combine(_directory, "store.served")), Is.False, "no staging directory");
        }

        chain.Execute(B(6), commit: true);
        ArkivStoreCopy? copy = null;
        Assert.That(() => copy = chain.ServedCopy(6), Is.Not.Null.After(60_000, 50), "the request is served once the head reaches it");
        Assert.That((copy!.Number, probe.Calls), Is.EqualTo((6UL, 1)));
    }

    [Test]
    public void A_failed_copy_is_charged_at_the_block_it_tried_to_copy()
    {
        SpaceProbe probe = new() { Available = 0 };
        LevelLogger logger = new();
        using ArkivChain chain = OpenServing(probe, servedCopyAge: 5, logger.Manager);
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);

        // Queued at 5; the head reaches 8 before the copy takes the execution lock, and the copy at 8 fails.
        object executionLock = ExecutionLock(chain);
        Task worker;
        Monitor.Enter(executionLock);
        try
        {
            Assert.That(chain.ServedCopy(5), Is.Null);
            worker = CopyWorker(chain);
            Assert.That(worker.IsCompleted, Is.False, "the copy waits for the execution lock");
            for (int n = 6; n <= 8; n++) chain.Execute(B(n), commit: true);
        }
        finally
        {
            Monitor.Exit(executionLock);
        }
        Assert.That(() => logger.Containing("making a store copy to serve at block 8 failed").Length, Is.EqualTo(1).After(10_000, 10));
        // Single flight would hold back the requests below while this worker runs, whatever the charge.
        AwaitWorker(worker);

        for (int n = 9; n <= 10; n++) chain.Execute(B(n), commit: true);
        Assert.That(RequestsStartNoCopy(chain, 10, probe, 1), Is.True, "two blocks past the failed attempt, within the interval");

        for (int n = 11; n <= 13; n++) chain.Execute(B(n), commit: true);
        probe.Available = long.MaxValue;
        ArkivStoreCopy? copy = null;
        Assert.That(() => copy = chain.ServedCopy(13), Is.Not.Null.After(60_000, 50));
        Assert.That((copy!.Number, probe.Calls), Is.EqualTo((13UL, 2)));
    }

    [Test]
    public void A_copy_queued_for_a_block_a_reorg_then_takes_the_head_below_is_not_made()
    {
        SpaceProbe probe = new();
        LevelLogger logger = new();
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 0;
        using ArkivChain chain = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, _db, RabdiFixture.BlockTreeOver(_tree), logger.Manager, probe.Probe);
        for (int n = 1; n <= 12; n++) chain.Execute(B(n), commit: true);
        Block fork7 = RabdiFixture.Sibling(B(7));
        _tree[fork7.Hash!] = fork7;

        // Queued at 12; a reorg to a sibling of 7 lands before the copy takes the execution lock.
        object executionLock = ExecutionLock(chain);
        int callsAfterReorg;
        Task worker;
        Monitor.Enter(executionLock);
        try
        {
            Assert.That(chain.ServedCopy(12), Is.Null);
            worker = CopyWorker(chain);
            Assert.That(worker.IsCompleted, Is.False, "the copy waits for the execution lock");
            chain.Execute(fork7, commit: true);
            callsAfterReorg = probe.Calls;
        }
        finally
        {
            Monitor.Exit(executionLock);
        }

        Assert.That(() => logger.Containing("its head 7 is below the requested block 12").Length, Is.EqualTo(1).After(10_000, 10));
        // Single flight would hold back the requests below while this worker runs, whatever the charge.
        AwaitWorker(worker);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((7UL, fork7.Hash!)));
            Assert.That(probe.Calls, Is.EqualTo(callsAfterReorg), "no copy was started");
            Assert.That(ServedEntries(), Is.Empty);
        }
        // The attempt still counts at 12, the head it was queued at, so a request at the new head starts nothing.
        Assert.That(RequestsStartNoCopy(chain, 7, probe, callsAfterReorg), Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void A_copy_attempted_below_its_queued_head_is_charged_at_its_block(bool fails)
    {
        SpaceProbe probe = new();
        LevelLogger logger = new();
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 5;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using ArkivChain chain = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager, probe.Probe).FollowedBy(tree, _tree);
        for (int n = 1; n <= 12; n++) chain.Execute(B(n), commit: true);
        Block tip = RabdiFixture.Sibling(B(7));
        _tree[tip.Hash!] = tip;

        // Queued at 12 for a copy at 5 or later; a reorg to a sibling of 7 lands before the copy takes the execution
        // lock, so the copy is made, or fails for want of space, at 7.
        object executionLock = ExecutionLock(chain);
        Task worker;
        Monitor.Enter(executionLock);
        try
        {
            Assert.That(chain.ServedCopy(5), Is.Null);
            worker = CopyWorker(chain);
            Assert.That(worker.IsCompleted, Is.False, "the copy waits for the execution lock");
            chain.Execute(tip, commit: true);
            if (fails) probe.Available = 0;
        }
        finally
        {
            Monitor.Exit(executionLock);
        }
        AwaitWorker(worker);
        probe.Available = long.MaxValue;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Containing("making a store copy to serve at block 7 failed"), Has.Length.EqualTo(fails ? 1 : 0));
            Assert.That(chain.ServedCopy(5)?.Hash, Is.EqualTo(fails ? null : tip.Hash), "the copy at 7, when it was made");
        }

        for (int n = 8; n <= 12; n++)
        {
            tip = RabdiFixture.OnParent(B(n), tip);
            _tree[tip.Hash!] = tip;
            chain.Execute(tip, commit: true);
            // The checkpoint at 10 consults the space probe too, so the count is read here.
            if (n == 11) Assert.That(RequestsStartNoCopy(chain, 11, probe, probe.Calls), Is.True, "four blocks past the attempt at 7");
        }

        // Five blocks past the attempt at 7: had it kept the charge at 12, the queued head, none would start before 17.
        // The same request again after a failure; after the copy at 7, one that copy cannot serve.
        int calls = probe.Calls;
        ulong request = fails ? 5UL : 12UL;
        Assert.That(chain.ServedCopy(request), Is.Null);
        Task next = CopyWorker(chain);
        Assert.That(next, Is.Not.SameAs(worker), "a copy is started at 12");
        AwaitWorker(next);
        ArkivStoreCopy? copy = chain.ServedCopy(request);
        Assert.That((copy?.Number, copy?.Hash, probe.Calls), Is.EqualTo(((ulong?)12, tip.Hash, calls + 1)));
    }

    [Test]
    public void No_copy_is_served_under_a_block_that_changed_nothing()
    {
        Block empty = EmptyAfter(B(10));
        _tree[empty.Hash!] = empty;
        SpaceProbe probe = new();
        LevelLogger logger = new();
        using ArkivChain chain = OpenServing(probe, servedCopyAge: 0, logger.Manager);
        for (int n = 1; n <= 10; n++) chain.Execute(B(n), commit: true);
        ArkivStoreCopy? atTen = null;
        Assert.That(() => atTen = chain.ServedCopy(10), Is.Not.Null.After(60_000, 50));
        AwaitCopy(chain);

        // Block 11 changes nothing: the store's head commit stays tagged with block 10, which a copy would reopen at.
        chain.Execute(empty, commit: true);
        (Hash256 managed, Hash256 live) = (chain.Head.Hash, NativeTag(chain));
        Assert.That(chain.ServedCopy(11), Is.Null);
        AwaitCopy(chain);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((managed, live), Is.EqualTo((empty.Hash!, empty.Hash!)), "both live heads name block 11");
            Assert.That(logger.Containing($"its files hold block {B(10).Hash}, not the recorded head 11"), Has.Length.EqualTo(1));
            Assert.That(probe.Calls, Is.EqualTo(1), "only the copy at 10 was made");
            Assert.That(chain.ServedCopy(10), Is.SameAs(atTen), "the copy at 10 is still served");
            Assert.That(CheckpointNativeTag(atTen!.Directory), Is.EqualTo(B(10).Hash), "and reopens at its label");
            Assert.That(ServedEntries(), Is.EquivalentTo(new[] { $"{10:D12}-{B(10).Hash}", $"{10:D12}-{B(10).Hash}.label" }));
        }
    }

    [Test]
    public void No_copy_is_served_from_a_recorded_sibling_of_the_canonical_tip()
    {
        Block other = RabdiFixture.Sibling(B(2));
        _tree[other.Hash!] = other;
        SpaceProbe probe = new();
        LevelLogger logger = new();
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(2));
        using ArkivChain chain = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager, probe.Probe);
        chain.Execute(B(1), commit: true);
        // The store commits a sibling of the canonical block 2: its files hold the recorded head, with its root.
        chain.Execute(other, commit: true);
        (Hash256 managed, Hash256 native) = (chain.Head.Hash, NativeTag(chain));
        Assert.That(chain.ServedCopy(2), Is.Null);
        AwaitCopy(chain);
        (int callsOnSibling, string[] entriesOnSibling) = (probe.Calls, ServedEntries());

        // The canonical tip moves to the recorded block: the same request is served from it.
        tree.Head.Returns(other);
        ArkivStoreCopy? copy = null;
        Assert.That(() => copy = chain.ServedCopy(2), Is.Not.Null.After(60_000, 50));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((managed, native), Is.EqualTo((other.Hash!, other.Hash!)), "the tags agree");
            Assert.That(callsOnSibling, Is.Zero, "no copy of a block off the canonical chain");
            Assert.That(entriesOnSibling, Is.Empty);
            Assert.That(logger.Containing($"the recorded head 2 ({other.Hash}) is not the canonical tip"), Has.Length.EqualTo(1));
            Assert.That(copy!.Hash, Is.EqualTo(other.Hash));
            Assert.That(probe.Calls, Is.EqualTo(1));
        }
    }

    [Test]
    public void No_copy_is_served_while_the_heads_header_is_unavailable()
    {
        SpaceProbe probe = new();
        LevelLogger logger = new();
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(5));
        using ArkivChain chain = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, _db, tree, logger.Manager, probe.Probe);
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);
        // Block 5 is the canonical tip and the store's files hold it, as recorded, but its header cannot be looked up.
        _tree.Remove(B(5).Hash!);
        (Hash256 managed, Hash256 native) = (chain.Head.Hash, NativeTag(chain));
        Assert.That(chain.ServedCopy(5), Is.Null);
        AwaitCopy(chain);
        (int callsWithout, string[] entriesWithout) = (probe.Calls, ServedEntries());

        _tree[B(5).Hash!] = B(5);
        ArkivStoreCopy? copy = null;
        Assert.That(() => copy = chain.ServedCopy(5), Is.Not.Null.After(60_000, 50));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((managed, native), Is.EqualTo((B(5).Hash!, B(5).Hash!)), "the tags agree");
            Assert.That(callsWithout, Is.Zero, "no copy without the header");
            Assert.That(entriesWithout, Is.Empty);
            Assert.That(logger.Containing($"its state root is not the one block 5 ({B(5).Hash}) names"), Has.Length.EqualTo(1));
            Assert.That((copy!.Number, copy.Hash), Is.EqualTo((5UL, B(5).Hash)), "made once the header is back");
            Assert.That(probe.Calls, Is.EqualTo(1));
        }
    }

    [Test]
    public void After_a_restart_over_a_block_that_changed_nothing_only_labelled_copies_are_served()
    {
        Block empty = EmptyAfter(B(10));
        _tree[empty.Hash!] = empty;
        string unlabelled = Path.Combine(_directory, "store.served", $"{11:D12}-{empty.Hash}");
        using (ArkivChain chain = OpenServing(new SpaceProbe(), servedCopyAge: 0))
        {
            for (int n = 1; n <= 10; n++) chain.Execute(B(n), commit: true);
            Assert.That(() => chain.ServedCopy(10), Is.Not.Null.After(60_000, 50));
            AwaitCopy(chain);
            chain.Execute(empty, commit: true);
        }
        // As an earlier build published it: the store's files, which hold block 10, under block 11's name and unlabelled.
        CopyDirectoryForRestoreTest(Path.Combine(_directory, "store"), unlabelled);

        SpaceProbe probe = new();
        LevelLogger logger = new();
        using ArkivChain resumed = OpenServing(probe, servedCopyAge: 0, logger.Manager);
        (Hash256 managed, Hash256 native) = (resumed.Head.Hash, NativeTag(resumed));
        Assert.That(resumed.ServedCopy(11), Is.Null, "the unlabelled copy is not offered");
        AwaitCopy(resumed);
        ArkivStoreCopy? atTen = resumed.ServedCopy(10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((managed, native), Is.EqualTo((empty.Hash!, B(10).Hash!)), "the store reopens at the block its files hold");
            Assert.That(logger.Containing($"its files hold block {B(10).Hash}, not the recorded head 11"), Has.Length.EqualTo(1), "and none is made");
            Assert.That(probe.Calls, Is.Zero);
            Assert.That(Directory.Exists(unlabelled), Is.False, "the unlabelled copy is removed");
            Assert.That((atTen?.Number, atTen?.Hash), Is.EqualTo(((ulong?)10, B(10).Hash)), "the labelled copy at 10 is offered after the restart");
            Assert.That(CheckpointNativeTag(atTen!.Directory), Is.EqualTo(B(10).Hash), "and reopens at its label");
        }
    }

    [Test]
    public void No_copy_is_served_while_an_adoption_is_staged_but_not_applied()
    {
        FaultingMemDb db = new();
        _db = db;
        SpaceProbe probe = new();
        LevelLogger logger = new();
        using ArkivChain chain = OpenServing(probe, servedCopyAge: 0, logger.Manager);
        chain.Execute(B(1), commit: true);
        // Block 2's adoption is staged, and the sync after it fails before the store applies the block.
        db.FailNextWal = true;
        Assert.Throws<IOException>(() => chain.Execute(B(2), commit: true));
        (bool staged, Hash256 native) = (db[PendingKey] is not null, NativeTag(chain));

        Assert.That(chain.ServedCopy(1), Is.Null);
        AwaitCopy(chain);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((staged, native), Is.EqualTo((true, chain.Head.Hash)), "the marker alone: the store still holds the recorded head");
            Assert.That(logger.Containing("the arkiv database has not recorded the block the store adopted yet"), Has.Length.EqualTo(1));
            Assert.That(probe.Calls, Is.Zero, "no copy was started");
            Assert.That(ServedEntries(), Is.Empty);
        }
    }

    [Test]
    public void Entries_the_node_did_not_make_survive_serving_and_rotation()
    {
        string root = Path.Combine(_directory, "store.served");
        string notes = Path.Combine(root, "operator-notes");
        Directory.CreateDirectory(notes);
        File.WriteAllText(Path.Combine(notes, "readme.txt"), "kept");
        File.WriteAllText(Path.Combine(root, "operator.label"), "kept");
        // Names a copy's would have but for one character: a hash digit that is not hex, and a staging name's label.
        string nearCopy = $"{4:D12}-{B(4).Hash!.ToString()[..^1]}g";
        string stagingLabel = $"{4:D12}-{B(4).Hash}.partial.label";
        Directory.CreateDirectory(Path.Combine(root, nearCopy));
        File.WriteAllText(Path.Combine(root, stagingLabel), "kept");
        using ArkivChain chain = OpenServing(new SpaceProbe(), servedCopyAge: 0);
        for (int n = 1; n <= 5; n++) chain.Execute(B(n), commit: true);

        Assert.That(chain.ServedCopy(6), Is.Null, "a request past the head starts nothing");
        bool keptByTheFirstRequest = File.Exists(Path.Combine(notes, "readme.txt"));
        for (int n = 5; n <= 7; n++)
        {
            if (n > 5) chain.Execute(B(n), commit: true);
            Assert.That(() => chain.ServedCopy((ulong)n), Is.Not.Null.After(60_000, 50));
            AwaitCopy(chain);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keptByTheFirstRequest, Is.True);
            Assert.That(ServedEntries(), Is.EquivalentTo(new[]
            {
                "operator-notes", "operator.label", nearCopy, stagingLabel,
                $"{6:D12}-{B(6).Hash}", $"{6:D12}-{B(6).Hash}.label", $"{7:D12}-{B(7).Hash}", $"{7:D12}-{B(7).Hash}.label",
            }), "the rotation removed the copy at 5 and nothing else");
            Assert.That(File.ReadAllText(Path.Combine(notes, "readme.txt")), Is.EqualTo("kept"));
        }
    }

    /// <summary>Waits for the served-copy worker started last, so that what follows sees that attempt over.</summary>
    private static void AwaitCopy(ArkivChain chain) => AwaitWorker(CopyWorker(chain));

    /// <summary>Waits for <paramref name="worker"/>: once it is over, single flight no longer holds back a request.</summary>
    private static void AwaitWorker(Task worker) =>
        Assert.That(worker.Wait(TimeSpan.FromMinutes(1)), Is.True, "the copy worker finished");

    /// <summary>The served-copy worker started last.</summary>
    private static Task CopyWorker(ArkivChain chain) =>
        (Task)typeof(ArkivChain).GetField("_copying", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(chain)!;

    /// <summary>The lock every store operation takes; a test holding it keeps a queued copy from starting.</summary>
    private static object ExecutionLock(ArkivChain chain) =>
        typeof(ArkivChain).GetField("_lock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(chain)!;

    private ArkivChain OpenServing(SpaceProbe probe, ulong servedCopyAge, ILogManager? logManager = null)
    {
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = servedCopyAge;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        return RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, _db, tree, logManager, probe.Probe).FollowedBy(tree, _tree);
    }

    /// <summary>
    /// Asks for a copy at <paramref name="minNumber"/> once the copy worker started last has finished; true when the
    /// request served none and started none. A request decides whether to start a copy, and sets its worker, before it
    /// returns, so one request after the worker is done shows it: while a worker runs, no request starts another.
    /// </summary>
    private static bool RequestsStartNoCopy(ArkivChain chain, ulong minNumber, SpaceProbe probe, int callsBefore)
    {
        Task last = CopyWorker(chain);
        AwaitWorker(last);
        return chain.ServedCopy(minNumber) is null && ReferenceEquals(CopyWorker(chain), last) && probe.Calls == callsBefore;
    }

    private string[] ServedEntries()
    {
        string root = Path.Combine(_directory, "store.served");
        return Directory.Exists(root) ? Directory.GetFileSystemEntries(root).Select(e => Path.GetFileName(e)).ToArray() : [];
    }

    /// <summary>
    /// The free-space probe a copy consults: counts its calls, can hold a copy at its space check, and can run a step
    /// there, just before the copy starts.
    /// </summary>
    private sealed class SpaceProbe
    {
        private int _calls;
        public long Available { get; set; } = long.MaxValue;
        public ManualResetEventSlim? Gate { get; init; }
        public Action<string>? OnProbe { get; set; }
        public int Calls => Volatile.Read(ref _calls);

        public long? Probe(string directory)
        {
            Interlocked.Increment(ref _calls);
            Gate?.Wait(TimeSpan.FromMinutes(1));
            OnProbe?.Invoke(directory);
            return Available;
        }
    }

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
            using (ArkivChain chain = OpenWithDefaultStore(relative, _db)) chain.Execute(B(1), commit: true);

            Directory.SetCurrentDirectory(second);
            using ArkivChain reopened = OpenWithDefaultStore(relative, _db);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened.StoreDirectory, Is.EqualTo(Path.Combine(runnerBase, "arkiv_golemdb")));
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

    [Test]
    public void A_store_an_earlier_version_left_under_the_working_directory_is_named_not_reseeded()
    {
        string relative = "arkiv-chain-tests-" + Guid.NewGuid().ToString("N");
        string runnerStore = Path.Combine(PathUtils.ExecutingDirectory, relative, "arkiv_golemdb");
        string workingDirectory = Path.Combine(_directory, "cwd");
        string former = Path.Combine(workingDirectory, relative, "arkiv_golemdb");
        ArkivConfig explicitConfig = RabdiFixture.Config(_directory);
        explicitConfig.StoreDirectory = former;
        using (ArkivChain earlier = RabdiFixture.OpenChain(explicitConfig, new InitConfig { BaseDbPath = relative }, _db, RabdiFixture.BlockTreeOver(_tree)))
        {
            earlier.Execute(B(1), commit: true);
        }

        string previous = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(workingDirectory);
            // A fresh managed database too: nothing else would stop a new genesis store.
            InvalidDataException? refused = Assert.Throws<InvalidDataException>(() => OpenWithDefaultStore(relative, new MemDb()).Dispose());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refused!.Message, Does.Contain(former).And.Contain("Arkiv.StoreDirectory"));
                Assert.That(Directory.Exists(runnerStore), Is.False, "no genesis store is seeded");
            }
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
            if (Directory.Exists(Path.GetDirectoryName(runnerStore))) Directory.Delete(Path.GetDirectoryName(runnerStore)!, recursive: true);
        }

        using ArkivChain reopened = RabdiFixture.OpenChain(explicitConfig, new InitConfig { BaseDbPath = relative }, _db, RabdiFixture.BlockTreeOver(_tree));
        Assert.That(reopened.Head, Is.EqualTo((1UL, B(1).Hash!)), "the setting the message names reopens it");
    }

    [TestCase(false, TestName = "A_note_only_default_is_refused_beside_an_earlier_versions_store_at_either_layout(arkiv_golemdb, early layout empty)")]
    [TestCase(true, TestName = "A_note_only_default_is_refused_beside_an_earlier_versions_store_at_either_layout(early layout, arkiv_golemdb empty)")]
    public void A_note_only_default_is_refused_beside_an_earlier_versions_store_at_either_layout(bool earlyLayout)
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            string early = Path.Combine(Path.GetDirectoryName(at.Former)!, "arkiv", "golemdb");
            (string store, string empty) = earlyLayout ? (early, at.Former) : (at.Former, early);
            using (ArkivChain earlier = OpenAt(store, at.Relative, _db)) earlier.Execute(B(1), commit: true);
            Directory.CreateDirectory(empty);
            Directory.CreateDirectory(at.Preferred);
            File.WriteAllText(Path.Combine(at.Preferred, "note.txt"), "an operator's note");

            string message = AssertRefusedUnchanged(at, _db, $"a store at {store}");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(message, Does.Contain($"{at.Preferred}, which holds no store"));
                Assert.That(message, Does.Not.Contain($"at {empty}"), "an empty directory is not a store");
            }
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    [Test]
    public void An_older_store_of_the_same_chain_at_the_default_is_refused_beside_an_earlier_versions_store()
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            int created = RabdiFixture.EntityBlockIndexes.First() + 1;
            using (ArkivChain earlier = OpenAt(at.Former, at.Relative, _db))
            {
                for (int n = 1; n <= created + 1; n++) earlier.Execute(B(n), commit: true);
            }
            // The same chain's store a block behind, whose head block the arkiv database has a cached result for.
            using (ArkivChain older = OpenAt(at.Preferred, at.Relative, new MemDb()))
            {
                for (int n = 1; n <= created; n++) older.Execute(B(n), commit: true);
            }

            string message = AssertRefusedUnchanged(at, _db, $"a store at {at.Former}");

            Assert.That(message, Does.Contain($"{at.Preferred}, which holds a store too"));
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    [Test]
    public void A_held_siblings_store_at_the_default_is_refused_beside_an_earlier_versions_store()
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            // The recorded branch takes an empty block 2 over the held block 2, whose result stays cached.
            Block sibling = EmptyAfter(B(1));
            _tree[sibling.Hash!] = sibling;
            using (ArkivChain earlier = OpenAt(at.Former, at.Relative, _db, holdHeadBlock: true))
            {
                earlier.Execute(B(1), commit: true);
                earlier.Execute(B(2), commit: true);
                earlier.Execute(sibling, commit: true);
                earlier.PrepareBuild(EmptyAfter(sibling).Header);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(earlier.Head, Is.EqualTo((2UL, sibling.Hash!)));
                    Assert.That(earlier.TryGetResult(B(2).Hash!, out _), Is.True, "the held block's result stays cached");
                }
            }
            using (ArkivChain held = OpenAt(at.Preferred, at.Relative, new MemDb()))
            {
                for (int n = 1; n <= 2; n++) held.Execute(B(n), commit: true);
            }

            AssertRefusedUnchanged(at, _db, $"a store at {at.Former}");
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    [Test]
    public void A_store_of_another_genesis_at_the_default_is_refused_beside_an_earlier_versions_store()
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            using (ArkivChain earlier = OpenAt(at.Former, at.Relative, _db)) earlier.Execute(B(1), commit: true);
            ArkivConfig other = RabdiFixture.Config(_directory);
            other.StoreDirectory = at.Preferred;
            other.GenesisFile = Path.Combine(AppContext.BaseDirectory, "TestData", "arkiv-dev-genesis.json");
            RabdiFixture.OpenChain(other, new InitConfig { BaseDbPath = at.Relative }, new MemDb(), RabdiFixture.BlockTreeOver(_tree)).Dispose();

            string message = AssertRefusedUnchanged(at, _db, $"a store at {at.Former}");

            Assert.That(message, Does.Contain($"{at.Preferred}, which holds a store too"));
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    [Test]
    public void The_recorded_store_at_the_default_is_refused_beside_an_earlier_versions_store_until_the_setting_names_it()
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            using (ArkivChain earlier = OpenAt(at.Former, at.Relative, new MemDb())) earlier.Execute(B(1), commit: true);
            using (ArkivChain current = OpenAt(at.Preferred, at.Relative, _db))
            {
                for (int n = 1; n <= 2; n++) current.Execute(B(n), commit: true);
            }

            AssertRefusedUnchanged(at, _db, $"a store at {at.Former}");

            using ArkivChain named = InDirectory(at.WorkingDirectory, () => OpenAt(at.Preferred, at.Relative, _db));
            (ulong Number, Hash256 Hash) head = named.Head;
            ArkivBlockResult next = named.Execute(B(3), commit: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(head, Is.EqualTo((2UL, B(2).Hash!)), "the setting chooses the store");
                Assert.That(next.StateRoot, Is.EqualTo(B(3).StateRoot!));
            }
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    [Test]
    public void A_pending_adoption_at_the_default_is_kept_while_an_earlier_versions_store_is_refused()
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            FaultingMemDb db = new();
            int firstEntity = RabdiFixture.EntityBlockIndexes.First();
            Block child = RabdiFixture.Blocks[firstEntity];
            IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
            tree.Head.Returns(child);
            using (ArkivChain current = OpenAt(at.Preferred, at.Relative, db, holdHeadBlock: true, blockTree: tree))
            {
                for (int i = 0; i <= firstEntity; i++) current.Execute(RabdiFixture.Blocks[i], commit: true);
                // The store adopts the held block; the batch recording it fails.
                db.FailNextHeadBatch = true;
                Assert.Throws<IOException>(() => current.PrepareBuild(RabdiFixture.Blocks[firstEntity + 1].Header));
            }
            using (ArkivChain earlier = OpenAt(at.Former, at.Relative, new MemDb())) earlier.Execute(B(1), commit: true);
            Assert.That(db[PendingKey], Is.Not.Null);

            AssertRefusedUnchanged(at, db, $"a store at {at.Former}");

            using ArkivChain named = InDirectory(at.WorkingDirectory, () => OpenAt(at.Preferred, at.Relative, db, blockTree: tree));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(named.Head, Is.EqualTo((child.Number, child.Hash!)), "naming the default recovers the adoption there");
                Assert.That(db[PendingKey], Is.Null);
            }
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    [TestCase((byte)1, TestName = "An_unfinished_restore_is_left_as_it_is_while_an_earlier_versions_store_is_refused(pending)")]
    [TestCase((byte)2, TestName = "An_unfinished_restore_is_left_as_it_is_while_an_earlier_versions_store_is_refused(published)")]
    public void An_unfinished_restore_is_left_as_it_is_while_an_earlier_versions_store_is_refused(byte phase)
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            using (ArkivChain earlier = OpenAt(at.Former, at.Relative, _db)) earlier.Execute(B(1), commit: true);
            OpenAt(at.Preferred, at.Relative, new MemDb()).Dispose();
            // A restore's journal in the database, its backup beside the former store and its staging directory beside
            // the default: recovering it at the default would remove that directory and clear the journal.
            Directory.CreateDirectory(at.Former + ".restore-backup");
            Directory.CreateDirectory(at.Preferred + ".restore-staging");
            _db[RestoreJournalKey] = [phase];

            string message = AssertRefusedUnchanged(at, _db, $"a store at {at.Former}", $"a restore's backup at {at.Former}.restore-backup");

            Assert.That(message, Does.Contain("the unfinished restore the arkiv database records is finished or undone at the location set"));
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    [TestCase(true, TestName = "An_earlier_versions_store_left_only_as_a_restore_backup_still_counts(journal recorded)")]
    [TestCase(false, TestName = "An_earlier_versions_store_left_only_as_a_restore_backup_still_counts(no journal)")]
    public void An_earlier_versions_store_left_only_as_a_restore_backup_still_counts(bool journal)
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            using (ArkivChain earlier = OpenAt(at.Former, at.Relative, _db)) earlier.Execute(B(1), commit: true);
            // A restore an earlier version ran there stopped after moving the live store aside: no data file is left at
            // the former location, only the backup beside it.
            Directory.Move(at.Former, at.Former + ".restore-backup");
            if (journal) _db[RestoreJournalKey] = [1];

            string message = AssertRefusedUnchanged(at, _db, $"a restore's backup at {at.Former}.restore-backup", $"Arkiv.StoreDirectory to {at.Former} ");

            Assert.That(message, Does.Not.Contain($"a store at {at.Former}"));
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    [Test]
    public void The_node_refuses_a_former_location_from_the_files_before_it_has_the_arkiv_database()
    {
        DefaultLocations at = NewDefaultLocations();
        try
        {
            Directory.CreateDirectory(at.Former);
            File.WriteAllBytes(Path.Combine(at.Former, "mdbx.dat"), []);
            ArkivConfig config = RabdiFixture.Config(at.Relative);
            config.StoreDirectory = null;
            InitConfig init = new() { BaseDbPath = at.Relative };

            InvalidDataException refused = Assert.Throws<InvalidDataException>(() =>
                InDirectory(at.WorkingDirectory, () => { ArkivChain.RefuseFormerStoreLocations(config, init); return 0; }))!;
            bool defaultBaseCreated = Directory.Exists(Path.GetDirectoryName(at.Preferred));
            config.StoreDirectory = at.Former;
            // The default location set explicitly is a choice too, though a former store is still there.
            ArkivConfig preferred = RabdiFixture.Config(at.Relative);
            preferred.StoreDirectory = at.Preferred;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(refused.Message, Does.Contain($"left a store at {at.Former}").And.Contain($"the default store directory is now {at.Preferred}, which holds no store"));
                Assert.That(defaultBaseCreated, Is.False, "nothing is created at the default location");
                Assert.That(() => InDirectory(at.WorkingDirectory, () => { ArkivChain.RefuseFormerStoreLocations(config, init); return 0; }), Throws.Nothing, "a store directory the operator sets is theirs");
                Assert.That(() => InDirectory(at.WorkingDirectory, () => { ArkivChain.RefuseFormerStoreLocations(preferred, init); return 0; }), Throws.Nothing, "the default one set explicitly too");
            }
        }
        finally
        {
            DeleteRunnerBase(at);
        }
    }

    /// <summary>
    /// Opens with the default location from <paramref name="at"/>'s working directory and expects a refusal that names
    /// <paramref name="named"/>, the default location and the setting, with nothing created or written anywhere: the
    /// arkiv database (its journal included) and the files under both bases are as they were. Returns its message.
    /// </summary>
    private string AssertRefusedUnchanged(DefaultLocations at, IDb db, params string[] named)
    {
        string runnerBase = Path.GetDirectoryName(at.Preferred)!, formerBase = Path.GetDirectoryName(at.Former)!;
        Dictionary<string, string> recorded = Snapshot(db), runnerFiles = FileContents(runnerBase), formerFiles = FileContents(formerBase);

        InvalidDataException refused = Assert.Throws<InvalidDataException>(() => InDirectory(at.WorkingDirectory, () => OpenWithDefaultStore(at.Relative, db)).Dispose())!;

        using (Assert.EnterMultipleScope())
        {
            foreach (string text in named) Assert.That(refused.Message, Does.Contain(text));
            Assert.That(refused.Message, Does.Contain($"the default store directory is now {at.Preferred}").And.Contain("Set Arkiv.StoreDirectory to"));
            Assert.That(Snapshot(db), Is.EqualTo(recorded), "the arkiv database, its journal included, is unchanged");
            Assert.That(FileContents(runnerBase), Is.EqualTo(runnerFiles), "nothing at the default location is created or written");
            Assert.That(FileContents(formerBase), Is.EqualTo(formerFiles), "nothing at the former location is created or written");
        }
        return refused.Message;
    }

    /// <summary>Every directory and file under <paramref name="root"/>, each file with a hash of its bytes.</summary>
    private static Dictionary<string, string> FileContents(string root) =>
        !Directory.Exists(root)
            ? new() { [string.Empty] = "absent" }
            : Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).ToDictionary(
                entry => Path.GetRelativePath(root, entry),
                entry => Directory.Exists(entry) ? "directory" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(entry))));

    /// <summary>
    /// For a relative database path: where this version puts the store by default (beside the test runner), and where
    /// earlier versions did (under the working directory).
    /// </summary>
    private sealed record DefaultLocations(string Relative, string Preferred, string WorkingDirectory, string Former);

    private DefaultLocations NewDefaultLocations()
    {
        string relative = "arkiv-chain-tests-" + Guid.NewGuid().ToString("N");
        string workingDirectory = Path.Combine(_directory, "cwd");
        return new(relative, Path.Combine(PathUtils.ExecutingDirectory, relative, "arkiv_golemdb"), workingDirectory, Path.Combine(workingDirectory, relative, "arkiv_golemdb"));
    }

    /// <summary>Opens a chain on <paramref name="storeDirectory"/>, as an operator who sets Arkiv.StoreDirectory does.</summary>
    private ArkivChain OpenAt(string storeDirectory, string relative, IDb db, bool holdHeadBlock = false, IBlockTree? blockTree = null)
    {
        ArkivConfig config = RabdiFixture.Config(_directory, holdHeadBlock: holdHeadBlock);
        config.StoreDirectory = storeDirectory;
        return RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = relative }, db, blockTree ?? RabdiFixture.BlockTreeOver(_tree));
    }

    private static T InDirectory<T>(string directory, Func<T> action)
    {
        string previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(directory);
        try
        {
            return action();
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    private static void DeleteRunnerBase(DefaultLocations at)
    {
        string runnerBase = Path.GetDirectoryName(at.Preferred)!;
        if (Directory.Exists(runnerBase)) Directory.Delete(runnerBase, recursive: true);
    }

    private static Dictionary<string, string> Snapshot(IDb db) =>
        db.GetAll().ToDictionary(entry => Convert.ToHexString(entry.Key), entry => Convert.ToHexString(entry.Value));

    private ArkivChain OpenWithDefaultStore(string baseDbPath, IDb db, ILogManager? logManager = null)
    {
        ArkivConfig config = RabdiFixture.Config(baseDbPath);
        config.StoreDirectory = null;
        return RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = baseDbPath }, db, RabdiFixture.BlockTreeOver(_tree), logManager);
    }

    private static void CopyDirectoryForRestoreTest(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
        {
            string name = Path.GetFileName(file);
            if (name is ".lock" or "mdbx.lck") continue;
            File.Copy(file, Path.Combine(destination, name));
        }
        foreach (string directory in Directory.GetDirectories(source))
        {
            CopyDirectoryForRestoreTest(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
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

    private static Hash256 CheckpointNativeTag(string directory)
    {
        ulong handle = 0;
        try
        {
            byte[] opened = ArkivNative.Open(RabdiFixture.GenesisFile, directory);
            handle = BinaryPrimitives.ReadUInt64LittleEndian(opened);
            return new Hash256(ArkivNative.Head(handle).AsSpan(sizeof(ulong), Hash256.Size));
        }
        finally
        {
            if (handle != 0) ArkivNative.arkiv_close(handle);
        }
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

    private sealed class FaultingMemDb : MemDb, IDb
    {
        public bool FailNextWal { get; set; }
        public bool FailNextHeadBatch { get; set; }
        public Hash256? FailNextGetAllAfterEntityIndex { get; set; }

        /// <summary>Drops removals of entity-history rows, as a read-only overlay does for the rows on disk.</summary>
        public bool IgnoreHistoryRemovals { get; set; }

        /// <summary>Returns key scans in descending order.</summary>
        public bool DescendingKeys { get; set; }

        IEnumerable<byte[]> IDb.GetAllKeys(bool ordered) => DescendingKeys ? base.GetAllKeys(ordered).Reverse() : base.GetAllKeys(ordered);

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (IgnoreHistoryRemovals && value is null && key.Length > 0 && key[0] is (0x03 or 0x04)) return;
            base.Set(key, value, flags);
        }

        IEnumerable<KeyValuePair<byte[], byte[]>> IDb.GetAll(bool ordered)
        {
            Hash256? failAfterEntityIndex = FailNextGetAllAfterEntityIndex;
            foreach (KeyValuePair<byte[], byte[]> entry in base.GetAll(ordered))
            {
                yield return entry;
                if (failAfterEntityIndex is { } entity && entry.Key.Length == 1 + Hash256.Size && entry.Key[0] == 0x03 &&
                    new Hash256(entry.Key.AsSpan(1)) == entity)
                {
                    FailNextGetAllAfterEntityIndex = null;
                    throw new IOException("injected GetAll failure");
                }
            }
        }

        public override void Flush(bool onlyWal = false)
        {
            if (onlyWal && FailNextWal)
            {
                FailNextWal = false;
                throw new IOException("injected WAL failure");
            }
        }

        public override IWriteBatch StartWriteBatch() => new FaultingWriteBatch(new InMemoryWriteBatch(this), TakeHeadBatchFailure, TakeStampBatchFailure);

        /// <summary>Fails the next batch that writes the history-tracking stamp.</summary>
        public bool FailNextStampBatch { get; set; }

        private bool TakeHeadBatchFailure()
        {
            if (!FailNextHeadBatch) return false;
            FailNextHeadBatch = false;
            return true;
        }

        private bool TakeStampBatchFailure()
        {
            if (!FailNextStampBatch) return false;
            FailNextStampBatch = false;
            return true;
        }
    }

    private sealed class FaultingWriteBatch(IWriteBatch inner, Func<bool> failHeadBatch, Func<bool> failStampBatch) : IWriteBatch
    {
        private bool _hasHead;
        private bool _hasStamp;
        private bool _disposed;

        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            _hasHead |= key.Length == 2 && key[0] == 0x05 && key[1] == (byte)'H';
            _hasStamp |= key.Length == 2 && key[0] == 0x05 && key[1] == (byte)'T';
            inner.Set(key, value, flags);
        }

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);

        public void Clear() => inner.Clear();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if ((_hasHead && failHeadBatch()) || (_hasStamp && failStampBatch()))
            {
                inner.Clear();
                inner.Dispose();
                throw new IOException("injected managed batch failure");
            }
            inner.Dispose();
        }
    }
}
