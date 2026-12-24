// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks.Config;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Init;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Persistence;
using Nethermind.TxPool;
using NUnit.Framework;
using static Nethermind.Blockchain.Test.MeasurementEnvironment;
using static Nethermind.Blockchain.Test.MeasurementStatistics;

namespace Nethermind.Blockchain.Test;

/// <summary>
/// The cold-<c>SLOAD</c> validation prefix of <see cref="ColdSloadPrefix"/>, with every slot it reads mapped into
/// the 1..<see cref="SeededSlots"/> range a state-actor <c>storage_pattern</c> account holds.
/// </summary>
/// <remarks>The slot for ordinal <c>n</c> is <c>(n * Multiplier) mod Modulus + 1 + offset</c>. <c>Modulus</c> is a
/// prime, so any <c>Modulus</c> consecutive ordinals read distinct slots spread over the whole range.</remarks>
internal static class BigStoragePrefix
{
    public const ulong DefaultSeededSlots = 50_000_000;

    /// <summary>Slot count of the state-actor account, <c>FRAME_BIG_SLOTS</c> or <see cref="DefaultSeededSlots"/>.</summary>
    public static readonly ulong SeededSlots =
        ulong.TryParse(Environment.GetEnvironmentVariable("FRAME_BIG_SLOTS"), out ulong slots) && slots > 2 ? slots : DefaultSeededSlots;

    /// <summary>The largest prime not above <see cref="SeededSlots"/>.</summary>
    public static readonly ulong Modulus = LargestPrimeUpTo(SeededSlots);

    public const ulong Multiplier = 30_901_699;

    private static ulong LargestPrimeUpTo(ulong limit)
    {
        for (ulong candidate = limit; ; candidate--)
        {
            bool prime = true;
            for (ulong divisor = 2; divisor * divisor <= candidate && prime; divisor++)
            {
                prime = candidate % divisor != 0;
            }

            if (prime) return candidate;
        }
    }

    /// <summary>
    /// JUMPDEST 1, PUSH4 3, DUP3 3, DUP3 3, ADD 3, PUSH4 3, MUL 5, MOD 5, PUSH 3, ADD 3, cold SLOAD 2100, POP 2,
    /// PUSH1 3, ADD 3, PUSH1 3, JUMP 8.
    /// </summary>
    public const ulong IterationGas = 2_151;

    /// <summary>PUSH1, CALLDATALOAD, PUSH1.</summary>
    public const ulong PreambleGas = 9;

    /// <summary>Gas an iteration spends after its <c>SLOAD</c>: POP, PUSH1, ADD, PUSH1, JUMP.</summary>
    public const ulong GasAfterSload = 19;

    /// <summary>Storage reads that complete before a prefix declaring <paramref name="ceiling"/> gas runs out.</summary>
    public static int CompletedSloads(ulong ceiling) =>
        ceiling < PreambleGas + IterationGas - GasAfterSload
            ? 0
            : (int)((ceiling - PreambleGas - (IterationGas - GasAfterSload)) / IterationGas) + 1;

    public static UInt256 SlotOf(long ordinal, ulong slotOffset = 0) =>
        (ulong)ordinal * Multiplier % Modulus + 1 + slotOffset;

    /// <summary>Reads the ordinal base from calldata, then loads slot <see cref="SlotOf"/> for ordinals
    /// <c>base, base + 1, ...</c> until the frame budget is exhausted.</summary>
    public static byte[] Code(ulong slotOffset = 0)
    {
        byte[] preamble = Prepare.EvmCode
            .PushData(0)
            .Op(Instruction.CALLDATALOAD)
            .PushData(0)
            .Done;

        byte[] body = Prepare.EvmCode
            .Op(Instruction.JUMPDEST)
            .PushData((UInt256)Modulus)
            .Op(Instruction.DUP3)
            .Op(Instruction.DUP3)
            .Op(Instruction.ADD)
            .PushData((UInt256)Multiplier)
            .Op(Instruction.MUL)
            .Op(Instruction.MOD)
            .PushData((UInt256)(1 + slotOffset))
            .Op(Instruction.ADD)
            .Op(Instruction.SLOAD)
            .Op(Instruction.POP)
            .PushData(1)
            .Op(Instruction.ADD)
            .PushData(preamble.Length)
            .Op(Instruction.JUMP)
            .Done;

        return [.. preamble, .. body];
    }
}

/// <summary>Records the index and value of every <c>SLOAD</c> the EVM completes.</summary>
internal sealed class SloadValueTracer : TxTracer
{
    public SloadValueTracer() => IsTracingOpLevelStorage = true;

    public List<(Address Address, UInt256 Index, UInt256 Value)> Reads { get; } = [];

    public override void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) =>
        Reads.Add((address, storageIndex, new UInt256(value, isBigEndian: true)));
}

/// <summary>
/// Measures mempool rejection of the cold-<c>SLOAD</c> prefix when the sender is an account with
/// <see cref="BigStoragePrefix.SeededSlots"/> storage slots in a flat database written by state-actor, rather than the few-megabyte database
/// <see cref="FrameTxStorageIoMeasurement"/> seeds itself.
/// </summary>
/// <remarks>
/// The database is opened in place from <c>FRAME_BIG_DB</c>, a disposable working copy that must sit at its
/// genesis state; the fixture refuses the original. The test chain's own genesis is skipped: the block tree
/// loads the state-actor genesis from the copy, the sender's code and balance are committed on top of it as
/// block 1, and block 1 is made the head the pool simulates against. One process measures one mode at one
/// ceiling; the environment variables are the <c>FRAME_BIG_*</c> names read below.
/// </remarks>
[TestFixture]
[Explicit("measurement harness on an external database")]
[NonParallelizable]
public class FrameTxBigStorageMeasurement
{
    private const int Warmup = 40;
    private const int DefaultSamples = 200;
    private const string WorkingCopyMarker = ".frame-big-working-copy";

    private static readonly Address Sender = new("0x3f8074692982594c1936bd27433a8b6e5d77e0f0");
    private static readonly Hash256 GenesisStateRoot = new(
        Environment.GetEnvironmentVariable("FRAME_BIG_EXPECTED_ROOT") ?? "0x648b0b37ef67ed6251fc438f9d82f4d662b478ed25384313501df5600728aecd");
    private static readonly UInt256 SenderBalance = 1_000.Ether;
    private const ulong SenderNonce = 1;
    private static readonly ulong SeededSlots = BigStoragePrefix.SeededSlots;
    private static readonly string[] Modes = ["all-warm", "cold-slots", "cold-fadvise"];

    private ColdSloadTestBlockchain _chain = null!;
    private string _dbPath = null!;
    private ulong _sharedBlockCacheBytes;
    private ulong _flatBlockCacheBytes;

    [SetUp]
    public void Setup() => _chain = null!;

    [TearDown]
    public void TearDown()
    {
        _chain?.Dispose();
        _chain = null!;
    }

    /// <summary>Writes proofs A to E, one file each, into <c>FRAME_BIG_PROOF_DIR</c>.</summary>
    [Test]
    public async Task Proofs_on_the_state_actor_db()
    {
        ColdSloadStorageFixture.SkipUnlessLinux();
        string proofDir = RequiredVariable("FRAME_BIG_PROOF_DIR");
        Directory.CreateDirectory(proofDir);
        ulong ceiling = VerifyGas;

        List<string> a = await OpenAtGenesis(ceiling);
        Write(proofDir, "A-flat-backend-and-root.txt", a);

        BlockHeader genesis = _chain.BlockTree.Head!.Header;
        ulong[] probeSlots = [1, SeededSlots / 4, SeededSlots / 3 * 2, SeededSlots, SeededSlots + 5];
        List<string> b = ["proof=B when=before_code_change " + HeadFields(genesis)];
        b.AddRange(ReadSlots(genesis, probeSlots, out bool bOk));
        b.Add($"code_hash={ReadCodeHash(genesis)} nonce={ReadNonce(genesis)}");
        b.Add($"verdict={(bOk ? "PASS" : "FAIL")}");
        Write(proofDir, "B-slots-before-code.txt", b);

        Block block1 = SetCodeOnTop();
        BlockHeader head = _chain.BlockTree.Head!.Header;
        List<string> c = ["proof=C when=after_code_change " + HeadFields(head)];
        c.AddRange(ReadSlots(head, probeSlots, out bool cSlotsOk));
        Hash256 codeHash = ReadCodeHash(head);
        bool codeOk = codeHash != Keccak.OfAnEmptyString && codeHash == Keccak.Compute(BigStoragePrefix.Code());
        bool headOk = head.Hash == block1.Hash && head.Number == 1;
        bool rootOk = head.StateRoot != GenesisStateRoot;
        c.Add($"code_hash={codeHash} expected_code_hash={Keccak.Compute(BigStoragePrefix.Code())} code_non_empty={codeOk}");
        c.Add($"balance={ReadBalance(head)} nonce={ReadNonce(head)}");
        c.Add($"old_state_root={GenesisStateRoot} new_state_root={head.StateRoot} root_differs={rootOk} head_is_block1={headOk}");
        c.Add("read_path=ReadOnlyTxProcessingEnvFactory.Create().Build(BlockTree.Head).WorldState, as FrameTxPrefixSimulator.SimulateLocked");
        c.Add($"verdict={(cSlotsOk && codeOk && rootOk && headOk ? "PASS" : "FAIL")}");
        Write(proofDir, "C-slots-after-code.txt", c);

        long ordinalBase = SlotOffset;
        (int sloads, List<(Address Address, UInt256 Index, UInt256 Value)> reads, string outcome) = TraceSloads(head, ordinalBase, null);
        List<string> d = [$"proof=D verify_gas={ceiling} ordinal_base={ordinalBase} completed_sloads={sloads} expected_sloads={BigStoragePrefix.CompletedSloads(ceiling)} outcome=\"{outcome}\""];
        bool dOk = reads.Count == sloads && sloads == BigStoragePrefix.CompletedSloads(ceiling);
        HashSet<UInt256> distinct = [];
        for (int i = 0; i < reads.Count; i++)
        {
            UInt256 expectedSlot = BigStoragePrefix.SlotOf(ordinalBase + i);
            bool ok = reads[i].Address == Sender && reads[i].Index == expectedSlot && reads[i].Value == reads[i].Index && !reads[i].Value.IsZero;
            dOk &= ok && distinct.Add(reads[i].Index);
            d.Add($"sload i={i} slot={reads[i].Index} value={reads[i].Value} expected_slot={expectedSlot} ok={ok}");
        }
        d.Add($"distinct_slots={distinct.Count} verdict={(dOk ? "PASS" : "FAIL")}");
        Write(proofDir, "D-sload-values.txt", d);

        AcceptTxResult rejection = _chain.TxPool.SubmitTx(FrameTx(ceiling, ordinalBase, 0), TxHandlingOptions.None);
        Write(proofDir, "D2-pool-rejects-probe.txt",
            [$"proof=D2 submit_result=\"{rejection}\" expected=FrameSimulationFailed verdict={(rejection == AcceptTxResult.FrameSimulationFailed ? "PASS" : "FAIL")}"]);

        ulong beyond = SeededSlots;
        (int eSloads, List<(Address Address, UInt256 Index, UInt256 Value)> eReads, string eOutcome) = TraceSloads(head, ordinalBase, beyond);
        List<string> e = [$"proof=E slot_offset={beyond} verify_gas={ceiling} completed_sloads={eSloads} outcome=\"{eOutcome}\" code=same loop with PUSH {1 + beyond} instead of PUSH 1, set in an uncommitted read-only scope"];
        bool eOk = eReads.Count == eSloads && eSloads == BigStoragePrefix.CompletedSloads(ceiling);
        for (int i = 0; i < eReads.Count; i++)
        {
            bool zero = eReads[i].Value.IsZero && eReads[i].Index > SeededSlots;
            eOk &= zero;
            e.Add($"sload i={i} slot={eReads[i].Index} value={eReads[i].Value} zero={zero}");
        }
        e.Add($"verdict={(eOk ? "PASS (all zero, so check D can fail)" : "FAIL")}");
        Write(proofDir, "E-negative-control.txt", e);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bOk, "proof B");
            Assert.That(cSlotsOk && codeOk && rootOk && headOk, "proof C");
            Assert.That(dOk, "proof D");
            Assert.That(rejection, Is.EqualTo(AcceptTxResult.FrameSimulationFailed), "proof D2");
            Assert.That(eOk, "proof E");
        }
    }

    /// <summary>Times <see cref="ITxPool.SubmitTx"/> for one mode at one ceiling, both from the environment.</summary>
    [Test]
    public async Task Reject_cost_on_the_big_db()
    {
        ColdSloadStorageFixture.SkipUnlessLinux();
        SkipUnlessSingleCore();

        string mode = RequiredVariable("FRAME_BIG_MODE");
        if (Array.IndexOf(Modes, mode) < 0) Assert.Fail($"FRAME_BIG_MODE={mode} is not one of {string.Join(", ", Modes)}");
        ulong ceiling = VerifyGas;
        int samples = SampleCount;
        int expectedSloads = BigStoragePrefix.CompletedSloads(ceiling);
        long stride = expectedSloads + 1;
        long ordinalBase = SlotOffset;
        long ordinalEnd = ordinalBase + stride * (1 + Warmup + samples);
        if ((ulong)ordinalEnd > BigStoragePrefix.Modulus)
        {
            Assert.Fail($"ordinals {ordinalBase}..{ordinalEnd} exceed {BigStoragePrefix.Modulus}, so slots would repeat");
        }

        await OpenAtGenesis(ceiling);
        SetCodeOnTop();
        await _chain.WaitForCompactions();
        BlockHeader head = _chain.BlockTree.Head!.Header;

        (int observedSloads, List<(Address Address, UInt256 Index, UInt256 Value)> reads, string outcome) = TraceSloads(head, ordinalBase, null);
        bool valuesOk = reads.Count == observedSloads;
        for (int i = 0; i < reads.Count; i++)
        {
            valuesOk &= reads[i].Index == BigStoragePrefix.SlotOf(ordinalBase + i) && reads[i].Value == reads[i].Index;
        }
        AcceptTxResult probe = _chain.TxPool.SubmitTx(FrameTx(ceiling, ordinalBase, 0), TxHandlingOptions.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observedSloads, Is.EqualTo(expectedSloads),
                $"the prefix completed {observedSloads} storage reads, {expectedSloads} expected ({outcome})");
            Assert.That(valuesOk, "a probe SLOAD did not return slot k -> value k");
            Assert.That(probe, Is.EqualTo(AcceptTxResult.FrameSimulationFailed), $"probe: {probe}");
            Assert.That(_chain.TxPool.GetPendingTransactionsCount(), Is.Zero);
        }

        bool coldSlots = mode != "all-warm";
        bool dropPageCache = mode == "cold-fadvise";
        int unique = 1;
        long next = ordinalBase + stride;
        for (int i = 0; i < Warmup; i++, unique++)
        {
            long slotBase = coldSlots ? next : ordinalBase;
            if (coldSlots) next += stride;
            _chain.TxPool.SubmitTx(FrameTx(ceiling, slotBase, unique), TxHandlingOptions.None);
        }

        if (dropPageCache)
        {
            _chain.PersistState();
            StorageResidency.SyncAll();
        }

        long timedOutBefore = Nethermind.TxPool.Metrics.FrameTxSimulationsTimedOut;
        CgroupMemory memoryBefore = CgroupMemory.Read();
        List<double> micros = [];
        List<long> readBytes = [];
        int fadvisedFiles = 0;
        long timedFirst = coldSlots ? next : ordinalBase;
        for (int i = 0; i < samples; i++, unique++)
        {
            long slotBase = coldSlots ? next : ordinalBase;
            if (coldSlots) next += stride;
            if (dropPageCache) fadvisedFiles = StorageResidency.DropPageCache(_dbPath);

            Transaction tx = FrameTx(ceiling, slotBase, unique);
            long readBefore = StorageResidency.ProcessReadBytes();
            long start = Stopwatch.GetTimestamp();
            AcceptTxResult result = _chain.TxPool.SubmitTx(tx, TxHandlingOptions.None);
            micros.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            readBytes.Add(StorageResidency.ProcessReadBytes() - readBefore);

            if (result != AcceptTxResult.FrameSimulationFailed)
            {
                Assert.Fail($"{mode} sample {i} was not rejected by the simulation stage: {result}");
            }
        }

        long timedOut = Nethermind.TxPool.Metrics.FrameTxSimulationsTimedOut - timedOutBefore;
        CgroupMemory memory = CgroupMemory.Read();
        long readTotal = 0;
        int zeroReadSamples = 0;
        foreach (long bytes in readBytes)
        {
            readTotal += bytes;
            if (bytes == 0) zeroReadSamples++;
        }

        string rawPath = Environment.GetEnvironmentVariable("FRAME_BIG_RAW_OUT")
                         ?? Path.Combine(Path.GetTempPath(), "frame-tx-big-storage-raw.txt");
        using (StreamWriter raw = new(rawPath, append: true))
        {
            raw.WriteLine($"# mode={mode} verify_gas={ceiling} samples={samples} slot_offset={ordinalBase} pid={Environment.ProcessId} started={DateTime.UtcNow:O}");
            raw.WriteLine("# mode verify_gas sample submit_us read_bytes");
            for (int i = 0; i < samples; i++)
            {
                raw.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{mode} {ceiling} {i} {micros[i]:F3} {readBytes[i]}"));
            }
        }

        Emit($"case=big_frame_reject shape=sload-big mode={mode} storage_backend={_chain.StorageBackend} "
             + $"verify_gas={ceiling} cold_sloads={observedSloads} expected_sloads={expectedSloads} "
             + $"iteration_gas={BigStoragePrefix.IterationGas} samples={samples} warmup={Warmup} "
             + $"submit_p50_us={Percentile(micros, 0.50):F1} submit_p90_us={Percentile(micros, 0.90):F1} "
             + $"submit_p99_us={Percentile(micros, 0.99):F1} submit_max_us={Max(micros):F1} "
             + $"read_bytes_total={readTotal} read_bytes_per_sample={readTotal / samples} zero_read_samples={zeroReadSamples} "
             + $"timed_out={timedOut} reject_reason=\"FrameSimulationFailed\" "
             + $"slot_offset={ordinalBase} timed_ordinals={timedFirst}..{(coldSlots ? next : ordinalBase + stride)} ordinal_end={ordinalEnd} "
             + $"db_shared_block_cache_mb={_sharedBlockCacheBytes / MiB} flat_block_cache_budget_mb={_flatBlockCacheBytes / MiB} "
             + $"flat_storage_block_cache_mb={(ulong)(_flatBlockCacheBytes * 0.7) / MiB} "
             + $"block_cache_hits=na block_cache_misses=na fadvised_files={fadvisedFiles} "
             + $"db_bytes_on_disk={StorageResidency.BytesOnDisk(_dbPath)} db_fs={StorageResidency.FileSystemOf(_dbPath)} "
             + $"seeded_slots={SeededSlots} cgroup={memory.Path} memory_max={memory.Max} memory_peak={memory.Peak} "
             + $"oom_kill={memory.OomKill} oom_kill_before={memoryBefore.OomKill} "
             + $"gc_concurrent={GcConcurrent} gc_server={GCSettings.IsServerGC} loadavg=\"{LoadAverage}\" "
             + $"{_chain.TrieCacheFields} {_chain.ResolvedConfigFields} {CpuFields} raw={rawPath}");
    }

    private static ulong VerifyGas =>
        ulong.TryParse(Environment.GetEnvironmentVariable("FRAME_BIG_VERIFY_GAS"), out ulong gas) && gas > 0 ? gas : 100_000;

    private static int SampleCount =>
        int.TryParse(Environment.GetEnvironmentVariable("FRAME_BIG_SAMPLES"), out int samples) && samples > 0 ? samples : DefaultSamples;

    private static long SlotOffset
    {
        get
        {
            string value = RequiredVariable("FRAME_BIG_SLOT_OFFSET");
            if (!long.TryParse(value, out long offset) || offset < 0) Assert.Fail($"FRAME_BIG_SLOT_OFFSET={value} is not a non-negative integer");
            return offset;
        }
    }

    private static ulong MegabytesVariable(string name, ulong defaultBytes)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(value)) return defaultBytes;
        if (!ulong.TryParse(value, out ulong mb) || mb == 0) Assert.Fail($"{name}={value} is not a positive number of MiB");
        return mb * MiB;
    }

    private const ulong MiB = 1024 * 1024;

    private static string RequiredVariable(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) Assert.Fail($"{name} is not set; this fixture does not fall back to any default database");
        return value!;
    }

    /// <summary>Opens the working copy and returns proof A's lines, failing unless the flat backend resolves
    /// and holds the state-actor genesis.</summary>
    private async Task<List<string>> OpenAtGenesis(ulong ceiling)
    {
        _dbPath = ResolveWorkingCopy();
        _sharedBlockCacheBytes = MegabytesVariable("FRAME_BIG_SHARED_BLOCK_CACHE_MB", new DbConfig().SharedBlockCacheSize);
        _flatBlockCacheBytes = MegabytesVariable("FRAME_BIG_FLAT_BLOCK_CACHE_MB", new FlatDbConfig().BlockCacheSizeBudget);
        ulong flatBudget = _flatBlockCacheBytes;
        StorageArm arm = new("big-production", true, StorageArm.Production.TrieCacheMb, StorageArm.Production.DirtyTrieCacheMb, _sharedBlockCacheBytes, false);

        _chain = await ColdSloadTestBlockchain.CreateColdSload(_dbPath, ceiling, arm, builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Eip8141Prototype.Instance))
            .Intercept<IFlatDbConfig>(flatDbConfig => flatDbConfig.BlockCacheSizeBudget = flatBudget)
            .ConfigureTestConfiguration(configuration => configuration.SuggestGenesisOnStart = false));

        IColumnsDb<FlatDbColumns> flatDb = _chain.Container.Resolve<IColumnsDb<FlatDbColumns>>();
        StateId persisted = BasePersistence.ReadCurrentState(flatDb.GetColumnDb(FlatDbColumns.Metadata));
        bool policyFlat = _chain.Container.Resolve<FlatStateActivationPolicy>().ShouldTurnOnFlatDb();
        string[] policyLog = ReplayActivationLog();
        string worldStateManager = _chain.WorldStateManager.GetType().Name;
        string configFactory = _chain.Container.Resolve<IRocksDbConfigFactory>().GetType().Name;
        BlockHeader? head = _chain.BlockTree.Head?.Header;

        List<string> lines =
        [
            $"proof=A db={_dbPath} flat_enabled_config={_chain.StorageBackend} policy_should_turn_on_flat={policyFlat} world_state_manager={worldStateManager} rocksdb_config_factory={configFactory}",
            .. Array.ConvertAll(policyLog, line => $"policy_log=\"{line}\""),
            $"flat_metadata_current_state block={persisted.BlockNumber} root={persisted.StateRoot}",
            $"block_tree_head {(head is null ? "none" : HeadFields(head))} genesis_hash={_chain.BlockTree.Genesis?.Hash}",
            $"expected_root={GenesisStateRoot} db_shared_block_cache_mb={_sharedBlockCacheBytes / MiB} flat_block_cache_budget_mb={_flatBlockCacheBytes / MiB} resolved_flat_budget_mb={_chain.Container.Resolve<IFlatDbConfig>().BlockCacheSizeBudget / MiB}",
        ];

        bool ok = policyFlat && worldStateManager.Contains("Flat", StringComparison.Ordinal)
                  && persisted.BlockNumber == 0 && persisted.StateRoot == GenesisStateRoot.ValueHash256
                  && head is not null && head.Number == 0 && head.StateRoot == GenesisStateRoot
                  && Array.Exists(policyLog, line => line.Contains("State backend: flat (existing flat DB detected).", StringComparison.Ordinal));
        lines.Add($"verdict={(ok ? "PASS" : "FAIL")}");
        foreach (string line in lines) TestContext.Out.WriteLine(line);

        Assert.That(ok, "the working copy did not open on the flat backend at the state-actor genesis: " + string.Join(" | ", lines));
        return lines;
    }

    /// <summary>Re-runs the backend decision over the opened databases with a capturing logger, so the log line a
    /// node prints for this directory is recorded; the container's own policy logs to <c>LimboLogs</c>.</summary>
    private string[] ReplayActivationLog()
    {
        TestLogger logger = new();
        IContainer c = _chain.Container;
        FlatStateActivationPolicy policy = new(
            c.Resolve<IFlatDbConfig>(),
            c.Resolve<IHardwareInfo>(),
            new Lazy<IColumnsDb<FlatDbColumns>>(() => c.Resolve<IColumnsDb<FlatDbColumns>>()),
            new Lazy<IDb>(() => c.ResolveKeyed<IDb>(DbNames.State)),
            c.Resolve<ISyncConfig>(),
            c.Resolve<IInitConfig>(),
            c.Resolve<System.IO.Abstractions.IFileSystem>(),
            new OneLoggerLogManager(new ILogger(logger)));
        policy.ShouldTurnOnFlatDb();
        return logger.GetSnapshot();
    }

    /// <summary>Commits the sender's code and balance on top of the genesis state as block 1 and makes it the head.</summary>
    private Block SetCodeOnTop()
    {
        Block genesis = _chain.BlockTree.Head!;
        IReleaseSpec spec = _chain.SpecProvider.GetSpec(genesis.Header);
        IWorldState state = _chain.MainWorldState;
        Hash256 root;

        Assert.That(state.TryBeginScope(genesis.Header, out IDisposable? scope), "the genesis state could not be opened");
        using (scope)
        {
            Assert.That(state.GetNonce(Sender), Is.EqualTo(SenderNonce), "the sender is not the state-actor account");
            state.AddToBalance(Sender, SenderBalance, spec);
            state.InsertCode(Sender, BigStoragePrefix.Code(), spec);
            state.Commit(spec);
            state.CommitTree(1);
            root = state.StateRoot;
        }

        BlockHeader header = genesis.Header.Clone();
        header.ParentHash = genesis.Hash;
        header.Number = 1;
        header.Timestamp = genesis.Timestamp + 1;
        header.StateRoot = root;
        header.GasUsed = 0;
        if (spec.IsEip7843Enabled) header.SlotNumber ??= 1;
        if (spec.BlockLevelAccessListsEnabled) header.BlockAccessListHash ??= Keccak.OfAnEmptySequenceRlp;
        header.Hash = header.CalculateHash();
        Block block = genesis.WithReplacedHeader(header);

        AddBlockResult added = _chain.BlockTree.SuggestBlock(block, BlockTreeSuggestOptions.None);
        bool updated = _chain.BlockTree.TryUpdateMainChain(header, wereProcessed: true, forceUpdateHeadBlock: true, block);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(added, Is.EqualTo(AddBlockResult.Added), "block 1 was not added to the tree");
            Assert.That(updated, "block 1 did not become the head");
            Assert.That(_chain.BlockTree.Head?.Hash, Is.EqualTo(header.Hash), "the head is not block 1");
            Assert.That(root, Is.Not.EqualTo(GenesisStateRoot), "setting code and balance did not change the state root");
        }
        return block;
    }

    private List<string> ReadSlots(BlockHeader at, ulong[] slots, out bool ok)
    {
        using IReadOnlyTxProcessorSource source = _chain.ReadOnlyTxProcessingEnvFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(at);
        List<string> lines = [];
        ok = true;
        foreach (ulong slot in slots)
        {
            scope.WorldState.Get(new StorageCell(Sender, slot), out UInt256 value);
            UInt256 expected = slot <= SeededSlots ? slot : UInt256.Zero;
            bool match = value == expected;
            ok &= match;
            lines.Add($"slot={slot} value={value} expected={expected} ok={match}");
        }

        return lines;
    }

    private Hash256 ReadCodeHash(BlockHeader at)
    {
        using IReadOnlyTxProcessorSource source = _chain.ReadOnlyTxProcessingEnvFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(at);
        return new Hash256(scope.WorldState.GetCodeHash(Sender));
    }

    private UInt256 ReadNonce(BlockHeader at)
    {
        using IReadOnlyTxProcessorSource source = _chain.ReadOnlyTxProcessingEnvFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(at);
        return scope.WorldState.GetNonce(Sender);
    }

    private UInt256 ReadBalance(BlockHeader at)
    {
        using IReadOnlyTxProcessorSource source = _chain.ReadOnlyTxProcessingEnvFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(at);
        return scope.WorldState.GetBalance(Sender);
    }

    /// <summary>Runs one prefix through the read-only processing env at <paramref name="head"/> and returns the reads it
    /// completed. A non-null <paramref name="slotOffset"/> swaps in the offset variant of the code, uncommitted.</summary>
    private (int Sloads, List<(Address Address, UInt256 Index, UInt256 Value)> Reads, string Outcome) TraceSloads(
        BlockHeader head, long ordinalBase, ulong? slotOffset)
    {
        SloadCountingTracer counter = new();
        SloadValueTracer values = new();
        using IReadOnlyTxProcessorSource source = _chain.ReadOnlyTxProcessingEnvFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(head);
        if (slotOffset is not null)
        {
            scope.WorldState.InsertCode(Sender, BigStoragePrefix.Code(slotOffset.Value), _chain.SpecProvider.GetSpec(head));
        }

        scope.TransactionProcessor.SetBlockExecutionContext(head);
        TransactionResult result = scope.TransactionProcessor.Process(
            FrameTx(VerifyGas, ordinalBase, 0), new CompositeTxTracer(counter, values), ExecutionOptions.FrameValidationPrefixOnly);
        return (counter.Sloads, values.Reads, $"executed={result.TransactionExecuted} error={result.ErrorDescription}");
    }

    private static Transaction FrameTx(ulong ceiling, long ordinalBase, int uniqueSalt)
    {
        Transaction tx = FrameTxPrefixShapes.FrameTx(Sender, "sload-cold", ceiling, checked((int)ordinalBase), uniqueSalt);
        tx.Nonce = SenderNonce;
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    private static string HeadFields(BlockHeader header) =>
        $"number={header.Number} hash={header.Hash} state_root={header.StateRoot}";

    private static double Max(List<double> values)
    {
        double max = double.MinValue;
        foreach (double value in values) max = Math.Max(max, value);
        return max;
    }

    private static string GcConcurrent =>
        $"{AppContext.GetData("System.GC.Concurrent") ?? "default"}(env={Environment.GetEnvironmentVariable("DOTNET_gcConcurrent") ?? "unset"})";

    private static string LoadAverage
    {
        get
        {
            string[] parts = File.ReadAllText("/proc/loadavg").Split(' ');
            return $"{parts[0]} {parts[1]} {parts[2]}";
        }
    }

    private static void Write(string dir, string file, IEnumerable<string> lines)
    {
        File.WriteAllLines(Path.Combine(dir, file), lines);
        foreach (string line in lines) TestContext.Out.WriteLine(line);
    }

    private static void Emit(string line)
    {
        string path = Environment.GetEnvironmentVariable("FRAME_BIG_OUT")
                      ?? Path.Combine(Path.GetTempPath(), "frame-tx-big-storage.txt");
        string record = $"RESULT {line}";
        TestContext.Out.WriteLine(record);
        File.AppendAllText(path, record + Environment.NewLine);
    }

    /// <summary>Resolves <c>FRAME_BIG_DB</c> and refuses the original database or anything without the working-copy marker.</summary>
    private static string ResolveWorkingCopy()
    {
        string configured = RequiredVariable("FRAME_BIG_DB");
        string resolved = RealPath(configured);
        string? protectedDb = Environment.GetEnvironmentVariable("FRAME_BIG_DB_PROTECTED");
        if (protectedDb is not null && Directory.Exists(protectedDb) && RealPath(protectedDb) == resolved)
        {
            Assert.Fail($"FRAME_BIG_DB={configured} resolves to the read-only original {protectedDb}; point it at a working copy");
        }

        if (!File.Exists(Path.Combine(resolved, WorkingCopyMarker)))
        {
            Assert.Fail($"FRAME_BIG_DB={configured} has no {WorkingCopyMarker}; only a working copy of the generated database is opened");
        }

        if (!Directory.Exists(Path.Combine(resolved, DbNames.Flat)))
        {
            Assert.Fail($"FRAME_BIG_DB={configured} has no {DbNames.Flat} directory");
        }

        return resolved;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath(string path, IntPtr resolved);

    [DllImport("libc")]
    private static extern void free(IntPtr pointer);

    private static string RealPath(string path)
    {
        IntPtr pointer = realpath(path, IntPtr.Zero);
        if (pointer == IntPtr.Zero) throw new IOException($"realpath({path}) failed with errno {Marshal.GetLastPInvokeError()}");
        try
        {
            return Marshal.PtrToStringUTF8(pointer)!;
        }
        finally
        {
            free(pointer);
        }
    }

    /// <summary>The cgroup v2 memory figures of this process's cgroup.</summary>
    private readonly record struct CgroupMemory(string Path, string Max, string Peak, string OomKill)
    {
        public static CgroupMemory Read()
        {
            try
            {
                string relative = "/";
                foreach (string line in File.ReadLines("/proc/self/cgroup"))
                {
                    if (line.StartsWith("0::", StringComparison.Ordinal)) relative = line[3..];
                }

                string dir = "/sys/fs/cgroup" + relative;
                string oomKill = "na";
                string events = System.IO.Path.Combine(dir, "memory.events");
                if (File.Exists(events))
                {
                    foreach (string line in File.ReadLines(events))
                    {
                        if (line.StartsWith("oom_kill ", StringComparison.Ordinal)) oomKill = line["oom_kill ".Length..];
                    }
                }

                return new CgroupMemory(relative, ReadOrNa(dir, "memory.max"), ReadOrNa(dir, "memory.peak"), oomKill);
            }
            catch (IOException)
            {
                return new CgroupMemory("unknown", "na", "na", "na");
            }
        }

        private static string ReadOrNa(string dir, string file)
        {
            string path = System.IO.Path.Combine(dir, file);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "na";
        }
    }
}
