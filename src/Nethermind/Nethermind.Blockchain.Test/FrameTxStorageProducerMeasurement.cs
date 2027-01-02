// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Int256;
using NUnit.Framework;
using static Nethermind.Blockchain.Test.MeasurementEnvironment;
using static Nethermind.Blockchain.Test.MeasurementStatistics;

namespace Nethermind.Blockchain.Test;

/// <summary>
/// Measures what one block-production attempt costs when the EIP-8141 validation prefix it re-executes
/// spends its whole declared budget on cold <c>SLOAD</c>s, against a real RocksDB-backed state database.
/// </summary>
/// <remarks>
/// The admission-side counterpart is <see cref="FrameTxStorageIoMeasurement"/>. This fixture establishes whether a
/// cold-<c>SLOAD</c> prefix also costs more than the CPU shapes per unit of declared gas during block production.
///
/// The producer re-executes a pending transaction on every build attempt, so the decisive question is
/// whether its storage reads are re-done each attempt or served from a cache warmed by the first.
/// <see cref="Storage_reads_repeat_per_production_attempt"/> answers it directly by timing the first
/// attempts against a never-read slot range and reporting <c>read_bytes</c> per attempt.
/// <see cref="Production_cost_by_shape"/> then prices a build for every ranked shape on one chain, so the
/// three are comparable without carrying CI absolutes onto other hardware.
///
/// Every ceiling is swept on every <see cref="StorageArm"/>, so one run answers whether the cold cost
/// survives the backend and the cache sizes a default node runs, rather than leaving that
/// comparison to two runs on two machines. An arm whose cold rung stops reaching the device says so on its
/// rows (<c>cold_rung=COLLAPSED</c>); that is the experiment's outcome, not its failure.
///
/// Every row names the environment it ran in rather than the one it asked for: the resolved backend, cache
/// sizes, pruning mode, file system and database size (<see cref="ColdSloadTestBlockchain.ResolvedConfigFields"/>),
/// the bytes the timed window pulled from the storage layer, and the CPU set the process was allowed to run
/// on. A run whose temp directory is <c>tmpfs</c> has no block device under it, so no arrangement of caches
/// can make a rung reach one and every figure is a memory-resident lower bound; point <c>TMPDIR</c> at a
/// disk-backed directory to measure the other regime.
///
/// Rows are appended as <c>RESULT key=value</c> lines to <c>FRAME_FLOOD_OUT</c>, or
/// <c>frame-tx-storage-producer.txt</c> in the temp directory. Run under <c>taskset -c 0</c>, which the
/// harness refuses to run without.
/// </remarks>
[TestFixture]
[Explicit("measurement harness")]
[NonParallelizable]
public class FrameTxStorageProducerMeasurement
{
    private static readonly ulong[] SweptCeilings = [100_000ul, 235_800ul, 300_000ul];

    /// <summary>Untimed build attempts used to move tiered-JIT work outside measurement.</summary>
    private const int Warmup = 40;

    /// <summary>
    /// Timed build attempts per row. Far below the CPU harnesses' counts because every cold attempt needs
    /// its own never-read slot range, and the seeded slot count is this fixture's dominant cost.
    /// </summary>
    private const int Samples = 200;

    /// <summary>Build attempts whose cost the per-attempt ladder reports separately.</summary>
    private const int LadderAttempts = 6;

    /// <summary>Independent ladders, each over a never-read slot range.</summary>
    private const int LadderRepeats = 20;

    private static readonly UInt256 AttackerBalance = 1_000.Ether;

    private static readonly Address SloadAttacker = TestItem.AddressF;
    private static readonly Address KeccakAttacker = TestItem.AddressD;

    /// <summary>The signature-stuffed shape is rejected before the frame loop, so its code never runs; the
    /// account still needs one, and the banned opcode is what the admission harness gives it.</summary>
    private static readonly Address SignatureAttacker = TestItem.AddressE;

    private ColdSloadTestBlockchain _chain = null!;
    private TempPath _dbDirectory = null!;
    private StorageArm _arm = null!;
    private ulong _ceiling;
    private int _slotsPerTx;

    /// <summary>Slot ordinals reserved per attempt, one above the reads a prefix completes so that the
    /// out-of-gas read at the end of one attempt cannot warm the next attempt's first slot.</summary>
    private int _saltStride;

    /// <summary>Next unused slot range. All rows draw from one rising sequence, so a later row can never be
    /// served by a range an earlier one already read.</summary>
    private int _nextRange;

    /// <summary>Never reset, unlike <see cref="_nextRange"/>: a repeat that rebuilt an earlier repeat's transactions
    /// would find their signers in the process-wide signer cache.</summary>
    private static int s_nextSalt;

    /// <summary>Repeated builds before the first case, so the runtime has optimised the storage read path; without
    /// it the first case of a process costs several times a later one.</summary>
    private static readonly TimeSpan ProcessWarmupWindow = TimeSpan.FromSeconds(15);

    private static readonly HashSet<bool> s_warmedBackends = [];

    [SetUp]
    public void Setup()
    {
        _chain = null!;
        _dbDirectory = null!;
    }

    [TearDown]
    public void TearDown() => DisposeChain();

    private void DisposeChain()
    {
        _chain?.Dispose();
        _dbDirectory?.Dispose();
        _chain = null!;
        _dbDirectory = null!;
    }

    private static IEnumerable<TestCaseData> ArmCeilingCases()
    {
        foreach (StorageArm arm in StorageArm.Swept())
        {
            foreach (ulong ceiling in SweptCeilings)
            {
                yield return new TestCaseData(arm, ceiling).SetArgDisplayNames(arm.Name, ceiling.ToString());
            }
        }
    }

    /// <summary>
    /// Times the first build attempts of a transaction whose slot range no earlier attempt read, so the
    /// rows show whether the producer pays the storage reads once or on every attempt.
    /// </summary>
    /// <remarks>
    /// If attempt two costs what attempt one costs, storage amplifies
    /// across production retries exactly as CPU does. If it collapses to the warm cost, the producer pays
    /// the reads once per transaction and the concern only survives across distinct pending transactions.
    ///
    /// Every attempt runs on its own rig, as every build opens its own processing scope: a shared scope would serve
    /// the later attempts from its own dictionary and hide what the database charges them. Two controls run beside it: a
    /// <c>reused</c> ladder, whose slot range a throwaway rig already read, and a <c>keccak-wide</c> ladder,
    /// which touches no storage at all. Only a fall that appears in <c>fresh</c> and in neither control is
    /// the storage read, and <c>read_bytes_total</c> says whether the device served it. <c>later_over_first</c> compares
    /// latency only. The database's clean pages are dropped before the first attempt of each <c>fresh</c>
    /// ladder, so that attempt pays the device wherever the arm's own caches do not hold the slots.
    /// </remarks>
    [TestCaseSource(nameof(ArmCeilingCases))]
    public async Task Storage_reads_repeat_per_production_attempt(StorageArm arm, ulong ceiling)
    {
        ColdSloadStorageFixture.SkipUnlessLinux();
        SkipUnlessSingleCore();

        Prepare(arm, ceiling);
        await BuildChain(Warmup + 3 * LadderRepeats + 3);

        // The ladder's first attempt is the one under test, so the JIT must already be warm when it runs.
        using (ProducerRig warmRig = RigOver(DistinctRanges(Warmup))) warmRig.RunFor(TimeSpanOfBuilds(Warmup));

        MeasureLadder("sload-cold", "fresh");
        MeasureLadder("sload-cold", "reused");
        MeasureLadder("keccak-wide", "fresh");
    }

    private void MeasureLadder(string shape, string range)
    {
        bool reused = range == "reused";

        List<double>[] byAttempt = new List<double>[LadderAttempts];
        for (int i = 0; i < LadderAttempts; i++) byAttempt[i] = [];
        long[] readBytesByAttempt = new long[LadderAttempts];

        for (int repeat = 0; repeat < LadderRepeats; repeat++)
        {
            Transaction[] txs = Transactions(shape, 1);
            int failingExecutions = 0;

            if (reused)
            {
                using ProducerRig primer = RigOver(txs);
                primer.ProduceOnce();
                primer.ProduceOnce();
            }

            for (int attempt = 0; attempt < LadderAttempts; attempt++)
            {
                using ProducerRig rig = RigOver(txs);
                if (!reused && attempt == 0)
                {
                    StorageResidency.SyncAll();
                    StorageResidency.DropPageCache(_dbDirectory.Path);
                }

                long readBefore = StorageResidency.ProcessReadBytes();
                byAttempt[attempt].Add(rig.ProduceOnce());
                readBytesByAttempt[attempt] += StorageResidency.ProcessReadBytes() - readBefore;
                failingExecutions += rig.FailingExecutions;
            }

            Assert.That(failingExecutions, Is.EqualTo(LadderAttempts),
                $"{shape}/{range} repeat {repeat} ran {failingExecutions} executions for {LadderAttempts} "
                + "build attempts, so the producer was not re-executing the frame transaction on every "
                + "attempt; every ratio_to_first_attempt below would then read as a cache hit rather than "
                + "as the absent work it is");
        }

        double firstAttempt = Percentile(byAttempt[0], 0.50);
        double secondAttempt = Percentile(byAttempt[1], 0.50);

        for (int attempt = 0; attempt < LadderAttempts; attempt++)
        {
            double p50 = Percentile(byAttempt[attempt], 0.50);
            Emit($"case=producer_attempt_ladder shape={shape} range={range} "
                 + $"storage_backend={_chain.StorageBackend} ceiling={_ceiling} cold_sloads={ColdSloadsFor(shape)} attempt={attempt + 1} "
                 + $"repeats={LadderRepeats} "
                 + $"build_p50_us={p50:F1} build_p90_us={Percentile(byAttempt[attempt], 0.90):F1} "
                 + $"build_min_us={Min(byAttempt[attempt]):F1} "
                 + $"ratio_to_first_attempt={p50 / firstAttempt:F3} "
                 + $"read_bytes_total={readBytesByAttempt[attempt]} {_chain.TrieCacheFields} "
                 + $"{_chain.DbFileFields} {RowEnvironment}");
        }

        Emit($"case=producer_attempt_summary shape={shape} range={range} "
             + $"storage_backend={_chain.StorageBackend} ceiling={_ceiling} cold_sloads={ColdSloadsFor(shape)} first_attempt_p50_us={firstAttempt:F1} "
             + $"later_attempt_p50_us={secondAttempt:F1} "
             + $"later_over_first={secondAttempt / firstAttempt:F3} "
             + $"{_chain.DbFileFields} {_chain.TrieCacheFields} {RowEnvironment}");

        if (!reused && shape == "sload-cold")
        {
            ColdRung.AssertReachedDevice(_arm, "fresh ladder", readBytesByAttempt[0] / LadderRepeats, _slotsPerTx,
                StorageResidency.FileSystemOf(_dbDirectory.Path));
        }
    }

    private int ColdSloadsFor(string shape) => shape == "sload-cold" ? _slotsPerTx : 0;

    /// <summary>The resolved settings and CPU affinity every row of this fixture carries.</summary>
    private string RowEnvironment => $"{_chain.ResolvedConfigFields} {CpuFields}";

    /// <summary>
    /// Prices one production attempt for every ranked shape on one chain, so the storage shape can be placed
    /// against keccak-wide and signature stuffing without carrying CI absolutes onto other hardware.
    /// </summary>
    /// <remarks>
    /// The signature shape is always <c>distinct</c>: a re-executed transaction would find its signers in the
    /// process-wide signer cache. The <c>sload-cold</c> shape appears three times. <c>fixed</c> re-executes one transaction, each time
    /// on its own rig, which is what a producer retrying a single pending transaction in every build does. <c>distinct</c> gives every attempt its
    /// own never-read range, which is what a producer walking a pool full of attacker transactions does.
    /// <c>distinct-fadvise</c> is the same with the database's clean pages dropped before each attempt, and
    /// is the rung the cold-over-warm ratio rests on. Whether it is colder than <c>distinct</c> at all
    /// is what the arms decide, so its rows carry that verdict instead of assuming it.
    /// </remarks>
    [TestCaseSource(nameof(ArmCeilingCases))]
    public async Task Production_cost_by_shape(StorageArm arm, ulong ceiling)
    {
        ColdSloadStorageFixture.SkipUnlessLinux();
        SkipUnlessSingleCore();

        int repeats = StorageRepetition.Repeats;
        List<double> keccak = [];
        List<double> signature = [];
        List<double> storageFixed = [];
        List<double> storageWarm = [];
        List<double> storageCold = [];
        long coldReadBytesMin = long.MaxValue;
        string fileSystem = string.Empty;

        // Each repeat seeds its own database, because a repeat that followed another would find the page cache
        // the previous cold rung emptied and its warm rungs would no longer be warm.
        for (int repeat = 1; repeat <= repeats; repeat++)
        {
            Prepare(arm, ceiling);
            await BuildChain(3 * (Warmup + Samples) + Warmup + 3);

            keccak.Add(MeasureShape("keccak-wide", "fixed", dropPageCache: false, repeat).UsPerKgas);
            signature.Add(MeasureShape("signature-stuffed", "distinct", dropPageCache: false, repeat).UsPerKgas);
            storageFixed.Add(MeasureShape("sload-cold", "fixed", dropPageCache: false, repeat).UsPerKgas);

            ShapeSample warm = MeasureShape("sload-cold", "distinct", dropPageCache: false, repeat);
            storageWarm.Add(warm.UsPerKgas);

            ShapeSample cold = MeasureShape("sload-cold", "distinct-fadvise", dropPageCache: true, repeat, warm.UsPerKgas);
            storageCold.Add(cold.UsPerKgas);
            coldReadBytesMin = Math.Min(coldReadBytesMin, cold.ReadBytesPerSample);
            fileSystem = cold.FileSystem;

            if (repeat < repeats) DisposeChain();
        }

        double signatureMedian = StorageRepetition.Median(signature);
        double warmMedian = StorageRepetition.Median(storageWarm);
        double coldMedian = StorageRepetition.Median(storageCold);

        Emit($"case=storage_arm_verdict storage_backend={_chain.StorageBackend} ceiling={_ceiling} "
             + $"cold_sloads={_slotsPerTx} repeats={repeats} samples={Samples} "
             + $"keccak_us_per_kgas={StorageRepetition.Median(keccak):F3} "
             + $"signature_us_per_kgas={signatureMedian:F3} "
             + $"storage_fixed_us_per_kgas={StorageRepetition.Median(storageFixed):F3} "
             + $"storage_warm_us_per_kgas={warmMedian:F3} storage_cold_us_per_kgas={coldMedian:F3} "
             + $"cold_over_signature={coldMedian / signatureMedian:F3} "
             + $"warm_over_signature={warmMedian / signatureMedian:F3} "
             + $"cold_read_bytes_per_sample_min={coldReadBytesMin} "
             + $"{ColdRung.Fields(coldReadBytesMin, _slotsPerTx, fileSystem, coldMedian / warmMedian)} "
             + $"{StorageRepetition.SpreadFields("keccak_us_per_kgas", keccak)} "
             + $"{StorageRepetition.SpreadFields("signature_us_per_kgas", signature)} "
             + $"{StorageRepetition.SpreadFields("warm_us_per_kgas", storageWarm)} "
             + $"{StorageRepetition.SpreadFields("cold_us_per_kgas", storageCold)} "
             + $"{_chain.DbFileFields} {_chain.TrieCacheFields} {RowEnvironment}");
    }

    /// <summary>What one repeat of one shape cost, and what it read while doing so.</summary>
    private readonly record struct ShapeSample(double UsPerKgas, long ReadBytesPerSample, string FileSystem);

    /// <param name="warmUsPerKgas">The same shape's page-cache-warm cost in this repeat, against which a rung
    /// that claims to be colder is judged. <see cref="double.NaN"/> for rungs that make no such claim.</param>
    private ShapeSample MeasureShape(
        string shape, string rotation, bool dropPageCache, int repeat, double warmUsPerKgas = double.NaN)
    {
        bool distinct = rotation != "fixed";
        int warmupRanges = distinct ? Warmup : 1;
        int sampleRanges = distinct ? Samples : 1;

        using ProducerRig warmRig = RigOver(Transactions(shape, warmupRanges));
        for (int i = 0; i < Warmup; i++) warmRig.ProduceOnce();

        Transaction[] samples = Transactions(shape, sampleRanges);
        ulong declaredGas = FrameTxValidation.ValidationWorkGas(samples[0]);
        using ProducerRig sharedRig = RigOver(samples);

        if (dropPageCache)
        {
            _chain.PersistState();
            StorageResidency.SyncAll();
        }

        // Read bytes are bracketed per sample rather than over the whole loop: DropPageCache walks the
        // database directory and opens every file in it, and that walk's own reads would otherwise be
        // reported as reads the prefix performed.
        long readBytes = 0;
        int fadvisedFiles = 0;
        int fadvisedFilesTotal = 0;
        int failingExecutions = 0;
        List<double> micros = [];
        for (int i = 0; i < Samples; i++)
        {
            if (dropPageCache)
            {
                fadvisedFiles = StorageResidency.DropPageCache(_dbDirectory.Path);
                fadvisedFilesTotal += fadvisedFiles;
            }

            using ProducerRig? retryRig = distinct ? null : RigOver(samples);
            long readBefore = StorageResidency.ProcessReadBytes();
            micros.Add((retryRig ?? sharedRig).ProduceOnce());
            readBytes += StorageResidency.ProcessReadBytes() - readBefore;
            failingExecutions += retryRig?.FailingExecutions ?? 0;
        }

        failingExecutions += sharedRig.FailingExecutions;
        Assert.That(failingExecutions, Is.EqualTo(Samples),
            $"{shape}/{rotation} ran {failingExecutions} executions for {Samples} build attempts, so the "
            + "producer was not re-executing the frame transaction on every attempt and these rows would "
            + "describe an ordinary block");

        double p50 = Percentile(micros, 0.50);
        double usPerKgas = p50 * 1_000 / declaredGas;
        long readBytesPerSample = readBytes / Samples;
        string fileSystem = StorageResidency.FileSystemOf(_dbDirectory.Path);

        string coldFields = double.IsNaN(warmUsPerKgas)
            ? string.Empty
            : $" {ColdRung.Fields(readBytesPerSample, ColdSloadsFor(shape), fileSystem, usPerKgas / warmUsPerKgas)}";

        Emit($"case=production_cost shape={shape} rotation={rotation} storage_backend={_chain.StorageBackend} "
             + $"ceiling={_ceiling} cold_sloads={ColdSloadsFor(shape)} samples={Samples} "
             + $"build_p50_us={p50:F1} build_p90_us={Percentile(micros, 0.90):F1} "
             + $"build_p99_us={Percentile(micros, 0.99):F1} build_min_us={Min(micros):F1} "
             + $"us_per_kgas={usPerKgas:F3} us_per_Mgas_basis=declared declared_gas={declaredGas} "
             + $"read_bytes_total={readBytes} read_bytes_per_sample={readBytesPerSample} "
             + $"fadvised_files={fadvisedFiles} db_bytes_on_disk={StorageResidency.BytesOnDisk(_dbDirectory.Path)} "
             + $"db_fs={fileSystem} {_chain.TrieCacheFields} "
             + $"repeat={repeat} fadvised_files_total={fadvisedFilesTotal}{coldFields} {RowEnvironment}");

        // Emitted first: an arm that claims a device and did not reach one is a failure worth stopping for,
        // but the row that proves it has to survive the stop.
        if (dropPageCache) ColdRung.AssertReachedDevice(_arm, rotation, readBytesPerSample, ColdSloadsFor(shape), fileSystem);

        return new ShapeSample(usPerKgas, readBytesPerSample, fileSystem);
    }

    private void Prepare(StorageArm arm, ulong ceiling)
    {
        _arm = arm;
        _ceiling = ceiling;
        _slotsPerTx = ColdSloadPrefix.SlotsPerPrefix(ceiling);
        _saltStride = _slotsPerTx + 1;
        _nextRange = 1;
    }

    private async Task BuildChain(int rangesNeeded)
    {
        _dbDirectory = TempPath.GetTempDirectory();
        Directory.CreateDirectory(_dbDirectory.Path);

        _chain = await ColdSloadStorageFixture.BuildChain(
            _dbDirectory.Path, _ceiling, _arm, SloadAttacker, AttackerBalance, (rangesNeeded + 1) * _saltStride,
            [(KeccakAttacker, "keccak-wide"), (SignatureAttacker, "banned-opcode")]);
        WarmProcessOnce();
    }

    private void WarmProcessOnce()
    {
        if (s_warmedBackends.Contains(_arm.UseFlatDb)) return;

        Transaction[] txs = DistinctRanges(1);
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < ProcessWarmupWindow)
        {
            using ProducerRig rig = RigOver(txs);
            rig.ProduceOnce();
        }
        s_warmedBackends.Add(_arm.UseFlatDb);
    }

    private ProducerRig RigOver(IReadOnlyList<Transaction> txs) =>
        ProducerRig.Create(_chain, kRetry: 1, txs, ColdSloadTestBlockchain.BlockGasLimit);

    /// <summary>Cold-<c>SLOAD</c> transactions over <paramref name="count"/> ranges no earlier caller read.</summary>
    private Transaction[] DistinctRanges(int count) => Transactions("sload-cold", count);

    private Transaction[] Transactions(string shape, int count)
    {
        Transaction[] txs = new Transaction[count];
        for (int i = 0; i < count; i++, _nextRange++)
        {
            txs[i] = FrameTxPrefixShapes.FrameTx(
                AttackerFor(shape), shape, _ceiling, _nextRange * _saltStride, s_nextSalt++);
        }
        return txs;
    }

    private static Address AttackerFor(string shape) => shape switch
    {
        "sload-cold" => SloadAttacker,
        "keccak-wide" => KeccakAttacker,
        "signature-stuffed" => SignatureAttacker,
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown prefix shape")
    };

    /// <summary>A window generous enough to cover <paramref name="builds"/> attempts of any swept shape.</summary>
    private static TimeSpan TimeSpanOfBuilds(int builds) => TimeSpan.FromMilliseconds(builds * 20);

    private static double Min(List<double> values)
    {
        double min = double.MaxValue;
        foreach (double value in values)
        {
            if (value < min) min = value;
        }
        return min;
    }

    private static void Emit(string line)
    {
        string path = Environment.GetEnvironmentVariable("FRAME_FLOOD_OUT")
                      ?? Path.Combine(Path.GetTempPath(), "frame-tx-storage-producer.txt");
        string record = $"RESULT {line}";
        TestContext.Out.WriteLine(record);
        File.AppendAllText(path, record + Environment.NewLine);
    }
}
