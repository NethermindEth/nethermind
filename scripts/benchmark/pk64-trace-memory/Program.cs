using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Analysis;

if (args.Length != 2 || !File.Exists(args[0]) || new FileInfo(args[0]).Length == 0)
{
    Console.Error.WriteLine("Usage: TraceMemory <completed.nettrace> <new-output-directory>");
    return 2;
}

string trace = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
Directory.CreateDirectory(output);
using StreamWriter events = new(new FileStream(Path.Combine(output, "memory-events.jsonl"), FileMode.CreateNew));
using StreamWriter pauses = new(new FileStream(Path.Combine(output, "gc-pauses.jsonl"), FileMode.CreateNew));
Dictionary<string, long> eventCounts = new(StringComparer.Ordinal);
Dictionary<(int Pid, string Type), (long Ticks, long WeightedBytes)> allocations = [];
HashSet<int> processes = [];
long allocationTicks = 0, heapStats = 0, runtimeCounters = 0;
long totalEvents = 0;
double firstMs = double.NaN, lastMs = double.NaN;
FileInfo before = new(trace);
long length = before.Length;
DateTime modified = before.LastWriteTimeUtc;
string hash;
using (FileStream input = File.OpenRead(trace)) hash = Convert.ToHexStringLower(SHA256.HashData(input));

try
{
    using EventPipeEventSource source = new(trace);
    source.AllEvents += data =>
    {
        string name = data.ProviderName + "/" + data.EventName;
        eventCounts[name] = eventCounts.GetValueOrDefault(name) + 1;
        processes.Add(data.ProcessID);
        totalEvents++;
        if (double.IsNaN(firstMs)) firstMs = data.TimeStampRelativeMSec;
        lastMs = data.TimeStampRelativeMSec;
    };
    source.NeedLoadedDotNetRuntimes();
    source.AddCallbackOnProcessStart(process => process.AddCallbackOnDotNetRuntimeLoad(runtime => runtime.GCEnd += (_, gc) =>
        pauses.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "GcAnalysis", process.ProcessID, gc.Number, gc.Generation,
            Type = gc.Type.ToString(), Reason = gc.Reason.ToString(),
            gc.PauseStartRelativeMSec, gc.PauseDurationMSec, gc.PromotedMB
        }))));
    source.Clr.GCHeapStats += data =>
    {
        heapStats++;
        WriteEvent(events, data);
    };
    source.Clr.GCAllocationTick += data =>
    {
        allocationTicks++;
        (int, string) key = (data.ProcessID, data.TypeName ?? "<unknown>");
        (long ticks, long bytes) = allocations.GetValueOrDefault(key);
        long amount = data.AllocationAmount64 > 0 ? data.AllocationAmount64 : data.AllocationAmount;
        allocations[key] = (ticks + 1, checked(bytes + amount));
    };
    source.Dynamic.All += data =>
    {
        if (data.ProviderName == "System.Runtime" && data.EventName == "EventCounters")
        {
            runtimeCounters++;
            WriteEvent(events, data);
        }
    };
    source.Process();
    FileInfo after = new(trace);
    if (after.Length != length || after.LastWriteTimeUtc != modified) throw new IOException("Trace changed during analysis");
    object summary = new
    {
        trace, sha256 = hash, traceBytes = length, completeRead = true,
        parser = typeof(EventPipeEventSource).Assembly.GetName().FullName,
        totalEvents, source.EventsLost, firstMs, lastMs, processIDs = processes.Order().ToArray(),
        heapStatsEvents = heapStats, runtimeCounterEvents = runtimeCounters, allocationTicks,
        allocationInterpretation = "Sample-weighted GCAllocationTick bytes by type; NOT exact per-object allocation counts, retained/live heap, or native allocations. GCHeapStats fields are raw runtime generation statistics, not universal retained-object evidence. Preserve EventCounter units/intervals.",
        allocationTypes = allocations.OrderByDescending(pair => pair.Value.WeightedBytes).Select(pair => new
        {
            processID = pair.Key.Pid, type = pair.Key.Type,
            sampledTicks = pair.Value.Ticks, sampledWeightedBytes = pair.Value.WeightedBytes
        }).ToArray(),
        eventCounts
    };
    File.WriteAllText(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
    return totalEvents > 0 && heapStats > 0 && source.EventsLost == 0 ? 0 : 1;
}
catch (Exception exception)
{
    File.WriteAllText(Path.Combine(output, "FAILED.json"), JsonSerializer.Serialize(new { completeRead = false, error = exception.ToString(), totalEvents, heapStats, runtimeCounters, allocationTicks }));
    Console.Error.WriteLine(exception);
    return 1;
}

static void WriteEvent(StreamWriter output, TraceEvent data)
{
    Dictionary<string, object?> payload = new(StringComparer.Ordinal);
    for (int index = 0; index < data.PayloadNames.Length; index++) payload[data.PayloadNames[index]] = data.PayloadValue(index);
    output.WriteLine(JsonSerializer.Serialize(new { utc = data.TimeStamp.ToUniversalTime(), data.TimeStampRelativeMSec, data.ProcessID, data.ProviderName, data.EventName, data.Version, payload }));
}
