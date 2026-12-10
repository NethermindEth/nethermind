// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Reflection;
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
                interpretation = "GC info is the last observed GC snapshot; allocated bytes are cumulative approximate process allocations, NOT live heap. RSS and committed heap are distinct. No forced GC."
            }));
            stream.Flush();
        } while (await timer.WaitForNextTickAsync(stop.Token));
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
});

PackedHistoryProcessingBenchmark fixture = new() { Shape = "Mixed", IndexEnabled = indexed, BalEnabled = false, HoldFinality = false };
try
{
    string plugin = typeof(Nethermind.JsonRpc.TraceStore.TraceStorePlugin).Assembly.Location;
    string hash;
    using (FileStream binary = File.OpenRead(plugin)) hash = Convert.ToHexStringLower(SHA256.HashData(binary));
    File.WriteAllText(Path.Combine(output, "identity.json"), JsonSerializer.Serialize(new
    {
        processID = Environment.ProcessId, indexed, plugin, sha256 = hash,
        runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
        Environment.ProcessorCount, GCSettings.IsServerGC,
        scope = "NEW synthetic validated EVM/RocksDB FlatDb reproduction, density4/advancing finality every32 blocks. NOT the49152-blockmainnetcampaign. No RSS-cause or performance extrapolation.",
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
    if (indexed)
    {
        object bridge = typeof(PackedHistoryProcessingBenchmark).GetField("_index", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture)!;
        object history = bridge.GetType().GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bridge)!;
        ramCoordinated = (bool)history.GetType().GetProperty("RamCoordinated", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(history)!;
    }
    if (!stateManager.Contains("FlatWorldStateManager", StringComparison.Ordinal) || !flat.Enabled || !flat.HistoryEnabled || flat.HistoryRetention != HistoryRetentionMode.None || (indexed && ramCoordinated != true))
        throw new InvalidOperationException("Requested full-archive FlatDb/RAM coordination was not actually loaded");
    File.WriteAllText(Path.Combine(output, "actual-mode.json"), JsonSerializer.Serialize(new { stateManager, flat.Enabled, flat.HistoryEnabled, flat.HistoryRetention, flat.EnableLongFinality, ramCoordinated, flatColumnsType = container.Resolve<IColumnsDb<Nethermind.State.Flat.FlatDbColumns>>().GetType().FullName, scope = "Synthetic test module retains FlatDbManagerTestCompat and disables long-finality; not production state-memory qualification" }));
    Volatile.Write(ref phase, "validated-processing-and-state-flush");
    fixture.ProcessSegment();
    if (Environment.GetEnvironmentVariable("NETHERMIND_PK64_MEMORY_HEAP_CAPTURE") == "1")
    {
        Volatile.Write(ref phase, "separate-forced-GC-retention-capture");
        using Process process = Process.GetCurrentProcess();
        GCMemoryInfo beforeHeapCapture = GC.GetGCMemoryInfo();
        File.WriteAllText(Path.Combine(output, "HEAP-READY.json"), JsonSerializer.Serialize(new
        {
            processID = Environment.ProcessId, utc = DateTime.UtcNow, process.WorkingSet64,
            beforeHeapCapture.HeapSizeBytes, beforeHeapCapture.FragmentedBytes, beforeHeapCapture.TotalCommittedBytes,
            scope = "Natural execution completed; awaiting separately labeled induced-GC heap capture BEFORE final publication"
        }));
        Stopwatch hold = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(output, "HEAP-RELEASE")) && hold.Elapsed < TimeSpan.FromSeconds(180)) await Task.Delay(100);
        if (!File.Exists(Path.Combine(output, "HEAP-RELEASE"))) throw new TimeoutException("Bounded retention capture was not released");
    }
    Volatile.Write(ref phase, "final-publication");
    if (indexed)
    {
        object bridge = typeof(PackedHistoryProcessingBenchmark).GetField("_index", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture)!;
        object history = bridge.GetType().GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bridge)!;
        MethodInfo flush = history.GetType().GetMethod("FlushBuffered", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        using CancellationTokenSource bound = new(TimeSpan.FromMinutes(2));
        while ((bool)flush.Invoke(history, [bound.Token])!) bound.Token.ThrowIfCancellationRequested();
    }
    Volatile.Write(ref phase, "membership-receipt-hash-validation");
    fixture.IterationCleanup();
    File.WriteAllText(Path.Combine(output, "VALIDATED.json"), JsonSerializer.Serialize(new { validated = true, indexed, utc = DateTime.UtcNow }));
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
