// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Int256;
using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Test.Helpers;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NSubstitute;
using NUnit.Framework;
using DbMetrics = Nethermind.Db.Metrics;

#nullable enable

namespace Nethermind.Consensus.Test.Processing;

/// <summary>
/// Integration tests verifying that EVM metrics flow correctly into slow block JSON logs.
/// Uses threshold=0 so every block is logged.
/// </summary>
[TestFixture]
public class SlowBlockIntegrationTests
{
    private EvmTestHarness _harness = null!;
    private WaitableTestLogger _slowBlockLogger = null!;
    private ProcessingStats _stats = null!;
    private bool _trieCommitWasEnabled;

    [SetUp]
    public void Setup()
    {
        // Every capture of _stats turns the process-wide commit-time trie switch on; the teardown puts it back.
        _trieCommitWasEnabled = TrieCommitMetrics.IsEnabled;
        _harness = new EvmTestHarness();

        IStateReader stateReader = Substitute.For<IStateReader>();
        stateReader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(true);
        _slowBlockLogger = new WaitableTestLogger();
        _stats = new ProcessingStats(stateReader, new ILogger(new TestLogger()), new ILogger(_slowBlockLogger), slowBlockThresholdMs: 0);
    }

    [TearDown]
    public void TearDown()
    {
        TrieCommitMetrics.SetEnabled(_trieCommitWasEnabled);
        _harness.Dispose();
    }

    private SlowBlockLogEntry Execute(Transaction tx, Block block)
    {
        _stats.Start();
        _stats.CaptureStartStats();
        _harness.ExecuteTx(tx, block);
        _stats.UpdateStats(new[] { block }, Build.A.BlockHeader.TestObject, blockProcessingTimeInMicros: 100_000);

        // Report is queued to ThreadPool — wait deterministically on the logger's MRES.
        _slowBlockLogger.WaitForEntry(TimeSpan.FromSeconds(5));
        Assert.That(_slowBlockLogger.LogList, Is.Not.Empty, "Expected slow block log");
        SlowBlockLogEntry? entry = JsonSerializer.Deserialize<SlowBlockLogEntry>(_slowBlockLogger.LogList.Last());
        Assert.That(entry, Is.Not.Null);
        return entry!;
    }

    [Test]
    public void ETH_transfer_tracks_account_reads_and_writes()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        _harness.WorldState.CreateAccount(sender.Address, 10.Ether);

        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressB).WithValue(1.Ether)
            .WithGasLimit(21_000).SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;

        SlowBlockLogEntry log = Execute(tx, _harness.CreateBlock(tx));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.StateReads.Accounts, Is.GreaterThan(0));
            Assert.That(log.StateWrites.Accounts, Is.GreaterThan(0));
        }
    }

    [Test]
    public void SLOAD_tracks_storage_reads()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        Address contract = TestItem.AddressC;
        _harness.WorldState.CreateAccount(sender.Address, 10.Ether);

        byte[] code = Prepare.EvmCode.Op(Instruction.PUSH0).Op(Instruction.SLOAD).Op(Instruction.POP).Op(Instruction.STOP).Done;
        _harness.DeployCode(contract, code);
        _harness.WorldState.Set(new StorageCell(contract, 0), new UInt256(new byte[] { 0x42 }, isBigEndian: true));
        _harness.WorldState.Commit(Prague.Instance);

        Transaction tx = Build.A.Transaction.WithTo(contract).WithGasLimit(100_000)
            .SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;

        SlowBlockLogEntry log = Execute(tx, _harness.CreateBlock(tx));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.StateReads.StorageSlots, Is.GreaterThan(0));
            Assert.That(log.Evm.Sload, Is.GreaterThan(0));
        }
    }

    [Test]
    public void SSTORE_tracks_storage_writes_and_deletions()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        Address contract = TestItem.AddressC;
        _harness.WorldState.CreateAccount(sender.Address, 10.Ether);

        // Write 0x42 to slot 0, then delete slot 1 (pre-populated)
        byte[] code = Prepare.EvmCode
            .PushData(0x42).Op(Instruction.PUSH0).Op(Instruction.SSTORE)
            .Op(Instruction.PUSH0).PushData(1).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done;
        _harness.DeployCode(contract, code);
        _harness.WorldState.Set(new StorageCell(contract, 1), new UInt256(new byte[] { 0xFF }, isBigEndian: true));
        _harness.WorldState.Commit(Prague.Instance);

        Transaction tx = Build.A.Transaction.WithTo(contract).WithGasLimit(200_000)
            .SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;

        SlowBlockLogEntry log = Execute(tx, _harness.CreateBlock(tx));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.StateWrites.StorageSlots, Is.GreaterThan(0));
            Assert.That(log.StateWrites.StorageSlotsDeleted, Is.GreaterThanOrEqualTo(1));
            Assert.That(log.Evm.Sstore, Is.GreaterThanOrEqualTo(2));
        }
    }

    [Test]
    public void Cache_stats_report_first_touch_hit_rate_when_preblock_counters_present()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        _harness.WorldState.CreateAccount(sender.Address, 10.Ether);

        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressB).WithValue(1.Ether)
            .WithGasLimit(21_000).SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;
        Block block = _harness.CreateBlock(tx);

        _stats.Start();
        _stats.CaptureStartStats();

        // Simulate the pre-block wrapper's first-touch probes (the harness world state has no
        // prewarmer scope, so these are the only pre-block increments in the delta window) plus
        // legacy blended hits, on the block-processing thread so they land in the main bucket.
        bool wasProcessingThread = ProcessingThread.IsBlockProcessingThread;
        ProcessingThread.IsBlockProcessingThread = true;
        try
        {
            DbMetrics.AddPreBlockAccountHits(90);
            DbMetrics.AddPreBlockAccountMisses(10);
            DbMetrics.AddPreBlockStorageHits(80);
            DbMetrics.AddPreBlockStorageMisses(20);
            // Legacy counters blend change-dict repeats with pre-block hits: 60 repeats + the 90/80 above.
            DbMetrics.AddStateTreeCacheHits(150);
            DbMetrics.AddStorageTreeCache(140);

            _harness.ExecuteTx(tx, block);
        }
        finally
        {
            ProcessingThread.IsBlockProcessingThread = wasProcessingThread;
        }

        _stats.UpdateStats(new[] { block }, Build.A.BlockHeader.TestObject, blockProcessingTimeInMicros: 100_000);
        _slowBlockLogger.WaitForEntry(TimeSpan.FromSeconds(5));
        SlowBlockLogEntry log = JsonSerializer.Deserialize<SlowBlockLogEntry>(_slowBlockLogger.LogList.Last())!;

        // hits/misses/hit_rate must be the first-touch pre-block numbers, NOT the legacy blend
        // (which would fold the 150/140 repeat-layer hits into hits and inflate misses).
        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Cache.Account.Hits, Is.EqualTo(90));
            Assert.That(log.Cache.Account.Misses, Is.EqualTo(10));
            Assert.That(log.Cache.Account.HitRate, Is.EqualTo(90.0));
            Assert.That(log.Cache.Storage.Hits, Is.EqualTo(80));
            Assert.That(log.Cache.Storage.Misses, Is.EqualTo(20));
            Assert.That(log.Cache.Storage.HitRate, Is.EqualTo(80.0));
            // repeat_hits = legacy hits minus pre-block hits; the real tx adds its own dict hits on top.
            Assert.That(log.Cache.Account.RepeatHits, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Cache.Account.RepeatHits, Is.GreaterThanOrEqualTo(60));
            Assert.That(log.Cache.Storage.RepeatHits, Is.GreaterThanOrEqualTo(60));
        }
    }

    [Test]
    public void Cache_stats_fall_back_to_legacy_when_prewarmer_scope_absent()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        _harness.WorldState.CreateAccount(sender.Address, 10.Ether);

        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressB).WithValue(1.Ether)
            .WithGasLimit(21_000).SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;

        SlowBlockLogEntry log = Execute(tx, _harness.CreateBlock(tx));

        // No pre-block counters moved: legacy semantics, and no repeat_hits field emitted.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Cache.Account.RepeatHits, Is.Null);
            Assert.That(log.Cache.Storage.RepeatHits, Is.Null);
        }
    }

    [Test]
    public void Contract_CALL_tracks_code_reads()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        Address caller = TestItem.AddressC;
        Address callee = TestItem.AddressD;
        _harness.WorldState.CreateAccount(sender.Address, 10.Ether);

        _harness.DeployCode(callee, Prepare.EvmCode.Op(Instruction.STOP).Done);
        _harness.DeployCode(caller, Prepare.EvmCode.Call(callee, 50_000).Op(Instruction.STOP).Done);

        Transaction tx = Build.A.Transaction.WithTo(caller).WithGasLimit(200_000)
            .SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;

        SlowBlockLogEntry log = Execute(tx, _harness.CreateBlock(tx));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.StateReads.Code, Is.GreaterThan(0));
            Assert.That(log.Evm.Calls, Is.GreaterThan(0));
        }
    }

    [Test]
    public void EIP7702_delegation_set_tracked()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _harness.WorldState.CreateAccount(sender.Address, 1.Ether);
        _harness.DeployCode(codeSource, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction setTx = Build.A.Transaction.WithType(TxType.SetCode).WithTo(signer.Address).WithGasLimit(100_000)
            .WithAuthorizationCode(_harness.Ecdsa.Sign(signer, _harness.SpecProvider.ChainId, codeSource, 0))
            .SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;

        SlowBlockLogEntry setLog = Execute(setTx, _harness.CreateBlock(setTx));
        Assert.That(setLog.StateWrites.Eip7702DelegationsSet, Is.EqualTo(1));
    }

    [Test]
    public void EIP7702_delegation_clear_tracked()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _harness.WorldState.CreateAccount(sender.Address, 1.Ether);

        // Pre-set delegation on signer
        byte[] existingDelegation = new byte[23];
        Eip7702Constants.DelegationHeader.CopyTo(existingDelegation);
        codeSource.Bytes.CopyTo(existingDelegation.AsSpan(3));
        _harness.WorldState.CreateAccount(signer.Address, 0);
        _harness.WorldState.InsertCode(signer.Address, existingDelegation, Prague.Instance);
        _harness.WorldState.IncrementNonce(signer.Address);

        Transaction clearTx = Build.A.Transaction.WithType(TxType.SetCode).WithTo(signer.Address).WithGasLimit(100_000)
            .WithAuthorizationCode(_harness.Ecdsa.Sign(signer, _harness.SpecProvider.ChainId, Address.Zero, 1))
            .SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;

        SlowBlockLogEntry clearLog = Execute(clearTx, _harness.CreateBlock(clearTx));
        Assert.That(clearLog.StateWrites.Eip7702DelegationsCleared, Is.EqualTo(1));
    }

    [Test]
    [NonParallelizable]
    public void Commit_trie_counters_are_switched_by_each_capture_and_reported_as_window_deltas()
    {
        IStateReader stateReader = Substitute.For<IStateReader>();
        ILogger logger = new(new TestLogger());
        bool[] switched = new bool[4];
        TrieCommitMetrics.SetEnabled(false);
        new ProcessingStats(stateReader, logger, logger, slowBlockThresholdMs: 0).CaptureStartStats();
        switched[0] = TrieCommitMetrics.IsEnabled;
        new ProcessingStats(stateReader, logger).CaptureStartStats();
        switched[1] = TrieCommitMetrics.IsEnabled;
        new ProcessingStats(stateReader, logger, NullLogger.Instance, slowBlockThresholdMs: 0).CaptureStartStats();
        switched[2] = TrieCommitMetrics.IsEnabled;
        new ProcessingStats(stateReader, logger).CaptureStartStats();
        switched[3] = TrieCommitMetrics.IsEnabled;
        // Threshold 0 with the SlowBlocks logger at Warn: on; threshold -1: as it was; threshold 0 below Warn: off.
        Assert.That(switched, Is.EqualTo(new[] { true, true, false, false }));

        Block block = Build.A.Block.WithNumber(1).TestObject;
        bool wasProcessingThread = ProcessingThread.IsBlockProcessingThread;
        ProcessingThread.IsBlockProcessingThread = true;
        try
        {
            _stats.Start();
            _stats.CaptureStartStats();
            Assert.That(TrieCommitMetrics.IsEnabled, Is.True);
            TrieCommitMetrics.ReportWriteBatchStart(11);
            TrieCommitMetrics.ReportWriteBatchStart(14);
            TrieCommitMetrics.AddStateBulkSetTicks(4_000);
            for (int i = 0; i < 3; i++) TrieCommitMetrics.AddSyncLoad(storage: false, 5_000);
            for (int i = 0; i < 4; i++) TrieCommitMetrics.AddSyncLoad(storage: true, 6_000);
            // A lookup off the block-processing thread counts in the storage time, not in the main thread's.
            ProcessingThread.IsBlockProcessingThread = false;
            TrieCommitMetrics.AddSyncLoad(storage: true, 7_000);
            ProcessingThread.IsBlockProcessingThread = true;
            TrieCommitMetrics.IncrementLateAccountHint();
            Transaction(TrieCommitMetrics.HintSource.ReplayedMempool, accounts: 0, slots: 6);
            Transaction(TrieCommitMetrics.HintSource.ReplayedBlock, accounts: 7, slots: 0);
            Transaction(TrieCommitMetrics.HintSource.Executed, accounts: 0, slots: 8);
            TrieCommitMetrics.IncrementLateAccountHint();
            TrieCommitMetrics.IncrementLateAccountHint();
            TrieCommitMetrics.AddEarlyApply(applied: 41, reused: 37, restored: 4, abandoned: 9);
            SlowBlockLogEntry.CommitTrieInfo filled = Report(1);

            _stats.CaptureStartStats();
            SlowBlockLogEntry.CommitTrieInfo empty = Report(2);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Numbers(filled), Is.EqualTo(new[] { 2, 25, 0.4, 3, 1.5, 5, 3.1, 3.9, 10, 14, 6, 7, 8, 23, 41, 37, 4, 9 }));
                Assert.That(Numbers(empty), Is.All.Zero, "the next block starts from zero");
            }
        }
        finally
        {
            ProcessingThread.IsBlockProcessingThread = wasProcessingThread;
        }

        static void Transaction(TrieCommitMetrics.HintSource source, int accounts, int slots)
        {
            long mark = TrieCommitMetrics.MarkTransactionStart();
            for (int i = 0; i < accounts; i++) TrieCommitMetrics.IncrementLateAccountHint();
            for (int i = 0; i < slots; i++) TrieCommitMetrics.IncrementLateSlotHint();
            TrieCommitMetrics.AddTransactionLateHints(mark, source);
        }

        SlowBlockLogEntry.CommitTrieInfo Report(int entries)
        {
            _stats.UpdateStats(new[] { block }, Build.A.BlockHeader.TestObject, blockProcessingTimeInMicros: 100_000);
            Assert.That(() => { lock (_slowBlockLogger.LogList) return _slowBlockLogger.LogList.Count; }, Is.EqualTo(entries).After(5000, 10));
            SlowBlockLogEntry.CommitTrieInfo? commitTrie = JsonSerializer.Deserialize<SlowBlockLogEntry>(_slowBlockLogger.LogList[entries - 1])!.CommitTrie;
            Assert.That(commitTrie, Is.Not.Null, "commit_trie is written with every record");
            return commitTrie!;
        }

        static double[] Numbers(SlowBlockLogEntry.CommitTrieInfo c) =>
        [
            c.WriteBatches, c.OutstandingWarmups, c.StateBulkSetMs,
            c.SyncLoads.State, c.SyncLoads.StateMs, c.SyncLoads.Storage, c.SyncLoads.StorageMs, c.SyncLoads.MainThreadMs,
            c.LateHints.Accounts, c.LateHints.Slots, c.LateHints.ReplayedMempool, c.LateHints.ReplayedBlock, c.LateHints.Executed, c.LateHints.Tail,
            c.EarlyApply.Applied, c.EarlyApply.Reused, c.EarlyApply.Restored, c.EarlyApply.Abandoned
        ];
    }

    // Rounded one by one to 0.001 ms, two loads of 14 ticks would read 0.001 + 0.001 < 0.003.
    [Test]
    [NonParallelizable]
    public void Commit_trie_load_times_are_written_exactly()
    {
        Block block = Build.A.Block.WithNumber(1).TestObject;
        bool wasProcessingThread = ProcessingThread.IsBlockProcessingThread;
        ProcessingThread.IsBlockProcessingThread = true;
        try
        {
            _stats.Start();
            _stats.CaptureStartStats();
            TrieCommitMetrics.AddSyncLoad(storage: false, 14);
            TrieCommitMetrics.AddSyncLoad(storage: true, 14);
            // The window the capture opened is read even when the switch has gone off since.
            TrieCommitMetrics.SetEnabled(false);
            _stats.UpdateStats(new[] { block }, Build.A.BlockHeader.TestObject, blockProcessingTimeInMicros: 100_000);
        }
        finally
        {
            ProcessingThread.IsBlockProcessingThread = wasProcessingThread;
        }

        Assert.That(_slowBlockLogger.WaitForEntry(TimeSpan.FromSeconds(5)), Is.True, "Expected slow block log");
        using JsonDocument json = JsonDocument.Parse(_slowBlockLogger.LogList.Last());
        JsonElement loads = json.RootElement.GetProperty("commit_trie").GetProperty("sync_loads");
        decimal state = loads.GetProperty("state_ms").GetDecimal();
        decimal storage = loads.GetProperty("storage_ms").GetDecimal();
        decimal main = loads.GetProperty("main_thread_ms").GetDecimal();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((state, storage, main), Is.EqualTo((0.0014m, 0.0014m, 0.0028m)));
            Assert.That(main, Is.LessThanOrEqualTo(state + storage));
        }
    }

    // A capture whose SlowBlocks logger is below Warn writes no record, so it opens no trie window: its record holds zeros
    // whatever is counted before the update, and a fresh thread gets no transaction marks from it.
    [Test]
    [NonParallelizable]
    public void Commit_trie_window_opens_only_for_a_capture_with_the_SlowBlocks_logger_at_Warn()
    {
        (TrieCommitMetrics.Counters muted, long mutedTailBefore, long mutedTailAfter) =
            OnNewProcessingThread(static () => CaptureCountAndUpdate(NullLogger.Instance));
        (TrieCommitMetrics.Counters warn, long warnTailBefore, long warnTailAfter) =
            OnNewProcessingThread(static () => CaptureCountAndUpdate(new ILogger(new TestLogger())));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(muted, Is.EqualTo(default(TrieCommitMetrics.Counters)), "the muted record");
            // Without marks, the tail of a thread that never opened a window keeps every late hint, so the transaction's
            // hint adds to it; with a ring, the tail restarts at the transaction.
            Assert.That(mutedTailAfter, Is.EqualTo(mutedTailBefore + 1), "the muted thread's tail");
            Assert.That((warn.WriteBatches, warn.OutstandingWarmups, warn.StateLoads, warn.StateLoadTicks, warn.MainThreadLoadTicks),
                Is.EqualTo((1L, 3L, 1L, 100L, 100L)), "the Warn record's counts");
            Assert.That((warn.LateAccountHints, warn.LateSlotHints, warn.LateExecuted, warn.LateTail),
                Is.EqualTo((1L, 1L, 1L, 1L)), "the Warn record's late hints");
            Assert.That((warnTailBefore, warnTailAfter), Is.EqualTo((1L, 1L)), "the Warn thread's tail");
        }
    }

    // Captures on the calling thread, counts one of each, reads the thread's tail around a transaction, then updates.
    private static (TrieCommitMetrics.Counters Record, long TailBefore, long TailAfter) CaptureCountAndUpdate(ILogger slowBlockLogger)
    {
        TrieWindowStats stats = new(slowBlockLogger);
        stats.CaptureStartStats();
        TrieCommitMetrics.ReportWriteBatchStart(3);
        TrieCommitMetrics.AddSyncLoad(storage: false, 100);
        TrieCommitMetrics.IncrementLateAccountHint();
        long tailBefore = TrieCommitMetrics.Read().LateTail;
        long mark = TrieCommitMetrics.MarkTransactionStart();
        TrieCommitMetrics.IncrementLateSlotHint();
        TrieCommitMetrics.AddTransactionLateHints(mark, TrieCommitMetrics.HintSource.Executed);
        long tailAfter = TrieCommitMetrics.Read().LateTail;
        stats.UpdateStats(new[] { Build.A.Block.WithNumber(1).TestObject }, Build.A.BlockHeader.TestObject, blockProcessingTimeInMicros: 100_000);
        return (stats.Record, tailBefore, tailAfter);
    }

    // A new thread flagged as block processing, so no window, mark or ring of another test is on it.
    private static T OnNewProcessingThread<T>(Func<T> work)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;
        Thread thread = new(() =>
        {
            ProcessingThread.IsBlockProcessingThread = true;
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
        })
        { IsBackground = true };
        thread.Start();
        Assert.That(thread.Join(TimeSpan.FromSeconds(30)), Is.True, "the processing thread finished");
        error?.Throw();
        return result;
    }

    // Keeps its record's trie data instead of reporting it; production logs the record only with the SlowBlocks logger at Warn.
    private sealed class TrieWindowStats(ILogger slowBlockLogger)
        : ProcessingStats(Substitute.For<IStateReader>(), new ILogger(new TestLogger()), slowBlockLogger, slowBlockThresholdMs: 0)
    {
        private readonly TaskCompletionSource<TrieCommitMetrics.Counters> _record = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TrieCommitMetrics.Counters Record => _record.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

        protected override void GenerateReport(BlockData data) => _record.TrySetResult(data.TrieCommit);
    }

    [Test]
    public void Block_identification_matches_block_data()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        _harness.WorldState.CreateAccount(sender.Address, 10.Ether);

        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressB).WithValue(1.Ether)
            .WithGasLimit(21_000).SignedAndResolved(_harness.Ecdsa, sender, true).TestObject;

        Block block = Build.A.Block.WithNumber(12345).WithTimestamp(Nethermind.Specs.MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx).WithGasLimit(30_000_000).TestObject;

        SlowBlockLogEntry log = Execute(tx, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Block.Number, Is.EqualTo(12345));
            Assert.That(log.Block.GasLimit, Is.EqualTo(30_000_000));
            Assert.That(log.Block.TxCount, Is.EqualTo(1));
            Assert.That(log.Block.BlobCount, Is.EqualTo(0));
            Assert.That(log.Block.Hash, Does.StartWith("0x"));
        }
    }
}
