// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Autofac;
using Nethermind.Db;
using Nethermind.State;
using Nethermind.Evm.Benchmark;

string output = Environment.GetEnvironmentVariable("NETHERMIND_PK64_EVIDENCE") ?? throw new InvalidOperationException("Missing evidence directory");
Directory.CreateDirectory(output);
bool indexed = args.Length == 1 && bool.Parse(args[0]);
bool collectorOnly = Environment.GetEnvironmentVariable("NETHERMIND_PK64_COLLECTOR_ONLY") == "1";
if (indexed && collectorOnly) throw new InvalidOperationException("Collector-only mode cannot enable the index");
string phase = "starting";
using CancellationTokenSource stop = new();
Task sampler = Task.Run(async () =>
{
    using Process process = Process.GetCurrentProcess();
    using StreamWriter stream = new(Path.Combine(output, "managed-process-memory.jsonl"), append: false);
    using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
    try
    {
        do
        {
            process.Refresh();
            GCMemoryInfo memory = GC.GetGCMemoryInfo();
            stream.WriteLine(JsonSerializer.Serialize(new
            {
                utc = DateTime.UtcNow, phase = Volatile.Read(ref phase), process.Id,
                elapsedTicks = Stopwatch.GetTimestamp(), allocatedBytesApprox = GC.GetTotalAllocatedBytes(precise: false),
                gcIndex = memory.Index, memory.Generation, memory.HeapSizeBytes, memory.FragmentedBytes,
                memory.TotalCommittedBytes, memory.TotalAvailableMemoryBytes, memory.MemoryLoadBytes,
                memory.PromotedBytes, memory.PinnedObjectsCount, memory.FinalizationPendingCount,
                gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2),
                process.WorkingSet64, process.PeakWorkingSet64, process.PrivateMemorySize64, process.VirtualMemorySize64,
                smapsRollup = OperatingSystem.IsLinux() ? File.ReadAllText("/proc/self/smaps_rollup") : null,
                interpretation = "GC info is the last observed GC snapshot; allocated bytes are cumulative approximate process allocations, NOT live heap. RSS and committed heap are distinct. Sampler never requests GC; any external induced-GC capture is separately phase-labeled."
            }));
            stream.Flush();
            if (long.TryParse(Environment.GetEnvironmentVariable("NETHERMIND_PK64_MEMORY_SAFETY_GIB"), out long ceilingGiB) && ceilingGiB > 0)
            {
                string availableLine = File.ReadLines("/proc/meminfo").First(line => line.StartsWith("MemAvailable:", StringComparison.Ordinal));
                long availableBytes = long.Parse(availableLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
                if (process.WorkingSet64 >= ceilingGiB * 1024 * 1024 * 1024 || availableBytes <= 8L * 1024 * 1024 * 1024)
                    File.WriteAllText(Path.Combine(output, "MEMORY-SAFETY-ABORT.json"), JsonSerializer.Serialize(new { processID = process.Id, utc = DateTime.UtcNow, process.WorkingSet64, hostAvailableBytes = availableBytes, ceilingGiB, reason = "Isolated diagnostic memory safety threshold; not a completed benchmark" }));
            }
        } while (await timer.WaitForNextTickAsync(stop.Token));
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
});

PackedHistoryProcessingBenchmark fixture = new() { Shape = "Mixed", IndexEnabled = indexed, CollectorOnly = collectorOnly, BalEnabled = false, HoldFinality = false };
try
{
    string plugin = typeof(Nethermind.JsonRpc.TraceStore.TraceStorePlugin).Assembly.Location;
    string hash;
    using (FileStream binary = File.OpenRead(plugin)) hash = Convert.ToHexStringLower(SHA256.HashData(binary));
    File.WriteAllText(Path.Combine(output, "identity.json"), JsonSerializer.Serialize(new
    {
        processID = Environment.ProcessId, indexed, collectorOnly, plugin, sha256 = hash,
        pluginSourceDateEpoch = typeof(Nethermind.JsonRpc.TraceStore.TraceStorePlugin).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == "SourceDateEpoch").Value,
        runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
        Environment.ProcessorCount, GCSettings.IsServerGC,
        scope = "NEW synthetic validated EVM/RocksDB FlatDb reproduction, density4/advancing finality every32 blocks. NOT the49152-blockmainnetcampaign. No RSS-cause or performance extrapolation.",
        collectorValidationScope = collectorOnly ? "Exact per-block membership validation inside the measured loop; includes validation overhead, not pure collector timing. No index service, staging, codec or publication." : "not collector-only",
        blocks = Environment.GetEnvironmentVariable("NETHERMIND_PK64_BLOCKS"),
        separateForcedGCHeapCapture = Environment.GetEnvironmentVariable("NETHERMIND_PK64_MEMORY_HEAP_CAPTURE") == "1",
        stateCoordinated = Environment.GetEnvironmentVariable("NETHERMIND_PK64_STATE_COORDINATED"),
        bufferMiB = Environment.GetEnvironmentVariable("NETHERMIND_PK64_FINALIZED_BUFFER_MIB")
    }, new JsonSerializerOptions { WriteIndented = true }));
    Volatile.Write(ref phase, "fixture-production");
    fixture.GlobalSetup();
    Volatile.Write(ref phase, "iteration-setup");
    fixture.IterationSetup();
    IContainer container = (IContainer)typeof(PackedHistoryProcessingBenchmark).GetField("_container", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture)!;
    string stateManager = container.Resolve<IWorldStateManager>().GetType().FullName!;
    IFlatDbConfig flat = container.Resolve<IFlatDbConfig>();
    bool? ramCoordinated = null;
    object? historyService = null;
    if (indexed)
    {
        object bridge = typeof(PackedHistoryProcessingBenchmark).GetField("_index", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture)!;
        historyService = bridge.GetType().GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bridge)!;
        ramCoordinated = (bool)historyService.GetType().GetProperty("RamCoordinated", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(historyService)!;
    }
    if (!stateManager.Contains("FlatWorldStateManager", StringComparison.Ordinal) || !flat.Enabled || !flat.HistoryEnabled || flat.HistoryRetention != HistoryRetentionMode.None || (indexed && ramCoordinated != true))
        throw new InvalidOperationException("Requested full-archive FlatDb/RAM coordination was not actually loaded");
    string collectorImplementation = fixture.CollectorImplementation;
    bool indexServiceRegistered = fixture.IndexServiceRegistered;
    if (collectorOnly && indexServiceRegistered) throw new InvalidOperationException("Collector-only mode registered an index service");
    Volatile.Write(ref phase, "validated-processing-and-state-flush");
    fixture.ProcessSegment();
    File.WriteAllText(Path.Combine(output, "actual-mode.json"), JsonSerializer.Serialize(new
    {
        indexed, collectorOnly, collectorImplementation, indexServiceRegistered,
        collectorValidatedBlocks = fixture.CollectorValidatedBlocks,
        collectorValidationScope = collectorOnly ? "Exact membership checked once per adopted block inside the measured loop; includes validation overhead, not pure collector timing. No index service, staging, codec or publication." : "not collector-only",
        stateManager, flat.Enabled, flat.HistoryEnabled, flat.HistoryRetention, flat.EnableLongFinality, ramCoordinated,
        flatColumnsType = container.Resolve<IColumnsDb<Nethermind.State.Flat.FlatDbColumns>>().GetType().FullName,
        scope = "Synthetic test module retains FlatDbManagerTestCompat and disables long-finality; not production state-memory qualification"
    }));
    if (historyService is not null) WriteIndexStatus(historyService, Path.Combine(output, "INDEX-AFTER-PROCESSING.json"));
    if (Environment.GetEnvironmentVariable("NETHERMIND_PK64_MEMORY_HEAP_CAPTURE") == "1")
    {
        Volatile.Write(ref phase, "separate-forced-GC-retention-capture");
        using Process process = Process.GetCurrentProcess();
        GCMemoryInfo beforeHeapCapture = GC.GetGCMemoryInfo();
        File.WriteAllText(Path.Combine(output, "HEAP-READY.json"), JsonSerializer.Serialize(new
        {
            processID = Environment.ProcessId, utc = DateTime.UtcNow, process.WorkingSet64,
            withReferences = Environment.GetEnvironmentVariable("NETHERMIND_PK64_MEMORY_HEAP_REFERENCES") != "0",
            beforeHeapCapture.HeapSizeBytes, beforeHeapCapture.FragmentedBytes, beforeHeapCapture.TotalCommittedBytes,
            scope = "Natural execution completed; awaiting separately labeled induced-GC heap capture BEFORE final publication"
        }));
        Stopwatch hold = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(output, "HEAP-RELEASE")) && hold.Elapsed < TimeSpan.FromSeconds(300)) await Task.Delay(100);
        if (!File.Exists(Path.Combine(output, "HEAP-RELEASE"))) throw new TimeoutException("Bounded retention capture was not released");
    }
    Volatile.Write(ref phase, "final-publication");
    if (historyService is not null)
    {
        MethodInfo flush = historyService.GetType().GetMethod("FlushBuffered", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        using CancellationTokenSource bound = new(TimeSpan.FromMinutes(2));
        while ((bool)flush.Invoke(historyService, [bound.Token])!) bound.Token.ThrowIfCancellationRequested();
        WriteIndexStatus(historyService, Path.Combine(output, "INDEX-AFTER-PUBLICATION.json"));
    }
    Volatile.Write(ref phase, "membership-receipt-hash-validation");
    fixture.IterationCleanup();
    File.WriteAllText(Path.Combine(output, "VALIDATED.json"), JsonSerializer.Serialize(new
    {
        validated = true, indexed, collectorOnly, collectorImplementation, indexServiceRegistered,
        collectorValidatedBlocks = fixture.CollectorValidatedBlocks,
        collectorValidationScope = collectorOnly ? "Exact membership validation ran inside the measured loop; includes validation overhead, not pure collector timing. No index service, staging, codec or publication." : "not collector-only",
        utc = DateTime.UtcNow
    }));
    return 0;
}
catch (Exception exception)
{
    File.WriteAllText(Path.Combine(output, "FAILED.json"), JsonSerializer.Serialize(new { error = exception.ToString(), phase }));
    throw;
}
finally
{
    Volatile.Write(ref phase, "cleanup");
    try { fixture.GlobalCleanup(); }
    finally
    {
        await stop.CancelAsync();
        await sampler;
    }
}


static void WriteIndexStatus(object history, string path)
{
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    Type type = history.GetType();
    ITuple tail = (ITuple)type.GetProperty("TailStatus", flags)!.GetValue(history)!;
    File.WriteAllText(path, JsonSerializer.Serialize(new
    {
        utc = DateTime.UtcNow,
        publishedBatches = (long)type.GetProperty("PublishedBatches", flags)!.GetValue(history)!,
        publishedBlocks = (long)type.GetProperty("PublishedBlocks", flags)!.GetValue(history)!,
        pendingRecords = (int)tail[0]!, pendingEncodedBytes = (long)tail[1]!, canonicalTailBlocks = (int)tail[2]!,
        configuredFinalizedBufferMiB = Environment.GetEnvironmentVariable("NETHERMIND_PK64_FINALIZED_BUFFER_MIB"),
        bufferStatus = type.GetProperty("BufferStatus", flags)!.GetValue(history),
        pendingDb = ReadDbMetric(history, "_pending"),
        finalizedDb = ReadDbMetric(history, "_finalized"),
        linuxProcessIo = File.ReadAllText("/proc/self/io"),
        processAllocatedBytesApprox = GC.GetTotalAllocatedBytes(precise: false),
        dbMetricScope = "Existing GatherMetric estimates, not resident/exclusive native allocations. Shared block cache intentionally reports zero here. Kernel IO includes concurrent background writes, not device amplification",
        scope = "Publication counters are actual append batches/blocks, not threshold-trigger counts or physical device write amplification"
    }));
}


static IDbMeta.DbMetric ReadDbMetric(object history, string field)
{
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    object component = history.GetType().GetField(field, flags)!.GetValue(history)!;
    IDbMeta db = (IDbMeta)component.GetType().GetField("_db", flags)!.GetValue(component)!;
    return db.GatherMetric();
}
