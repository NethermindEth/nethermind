using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Analysis;
using Microsoft.Diagnostics.Tracing.Etlx;
using TraceLog = Microsoft.Diagnostics.Tracing.Etlx.TraceLog;

if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--stacks") || !File.Exists(args[0]) || new FileInfo(args[0]).Length == 0)
{
    Console.Error.WriteLine("Usage: TraceMemory <completed.nettrace> <new-output-directory> [--stacks]");
    return 2;
}

string trace = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
Directory.CreateDirectory(output);
using StreamWriter events = new(new FileStream(Path.Combine(output, "memory-events.jsonl"), FileMode.CreateNew));
using StreamWriter pauses = new(new FileStream(Path.Combine(output, "gc-pauses.jsonl"), FileMode.CreateNew));
using StreamWriter segments = new(new FileStream(Path.Combine(output, "gc-segment-events.jsonl"), FileMode.CreateNew));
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
    source.Clr.GCCreateSegment += data => WriteEvent(segments, data);
    source.Clr.GCFreeSegment += data => WriteEvent(segments, data);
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
    if (args.Length == 3) WriteAllocationStacks(trace, output);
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


static List<string> GetFrames(TraceEvent data)
{
    List<string> frames = [];
    for (TraceCallStack? stack = data.CallStack(); stack is not null && frames.Count < 64; stack = stack.Caller)
    {
        string frame = stack.CodeAddress.FullMethodName;
        if (!string.IsNullOrEmpty(frame) && frame != "?") frames.Add(frame);
    }
    return frames;
}

static void WriteAllocationStacks(string trace, string output)
{
    string index = Path.Combine(output, "allocation-index.etlx");
    Dictionary<(int Pid, string Type, string Owner), (long Ticks, long Bytes, string[] ExampleStack, DateTime FirstUtc, DateTime LastUtc)> sites = [];
    Dictionary<(string Event, int Pid, string Owner), (long Count, string[] ExampleStack)> gcSites = [];
    try
    {
        TraceLog.CreateFromEventPipeDataFile(trace, index, new TraceLogOptions { ContinueOnError = false });
        using TraceLog log = new(index);
        using TraceLogEventSource source = log.Events.GetSource();
        source.Clr.GCTriggered += RecordGcSite;
        source.Clr.GCStart += RecordGcSite;
        source.Clr.GCAllocationTick += data =>
        {
            List<string> frames = GetFrames(data);
            string owner = frames.FirstOrDefault(frame => frame.Contains("Nethermind.JsonRpc.TraceStore.Ots.PackedHistory", StringComparison.Ordinal))
                ?? frames.FirstOrDefault(frame => frame.Contains("Nethermind.", StringComparison.Ordinal)) ?? "<unresolved>";
            var key = (data.ProcessID, data.TypeName ?? "<unknown>", owner);
            var previous = sites.GetValueOrDefault(key);
            long amount = data.AllocationAmount64 > 0 ? data.AllocationAmount64 : data.AllocationAmount;
            DateTime utc = data.TimeStamp.ToUniversalTime();
            DateTime first = previous.Ticks == 0 || utc < previous.FirstUtc ? utc : previous.FirstUtc;
            DateTime last = previous.Ticks == 0 || utc > previous.LastUtc ? utc : previous.LastUtc;
            sites[key] = (previous.Ticks + 1, checked(previous.Bytes + amount), previous.ExampleStack ?? frames.ToArray(), first, last);
        };
        source.Process();
        object summary = new
        {
            log.EventsLost,
            interpretation = "Sample-weighted allocation sites, preferring the nearest PackedHistory frame, otherwise the nearest Nethermind frame; NOT retained-object roots, exact exclusive allocation totals, or native allocations. First/last UTC refer to SAMPLED allocations, not exact method invocation boundaries. Example stacks are capped at 64 resolved frames.",
            sites = sites.OrderByDescending(pair => pair.Value.Bytes).Select(pair => new
            {
                processID = pair.Key.Pid, type = pair.Key.Type, owner = pair.Key.Owner,
                sampledTicks = pair.Value.Ticks, sampledWeightedBytes = pair.Value.Bytes, exampleStack = pair.Value.ExampleStack,
                firstSampledAllocationUTC = pair.Value.FirstUtc, lastSampledAllocationUTC = pair.Value.LastUtc
            }).ToArray()
        };
        File.WriteAllText(Path.Combine(output, "allocation-stacks.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(output, "gc-request-stacks.json"), JsonSerializer.Serialize(new
        {
            scope = "Captured request/start event stacks ONLY, not memory ownership or GC-time causality. GC/Triggered is not a completed collection. Empty stacks remain unresolved; examples capped at 64 frames.",
            sites = gcSites.Select(pair => new { eventName = pair.Key.Event, processID = pair.Key.Pid, owner = pair.Key.Owner, count = pair.Value.Count, exampleStack = pair.Value.ExampleStack }).ToArray()
        }, new JsonSerializerOptions { WriteIndented = true }));
        if (log.EventsLost != 0) throw new InvalidDataException("Indexed trace lost events");

        void RecordGcSite(TraceEvent data)
        {
            List<string> frames = GetFrames(data);
            string owner = frames.FirstOrDefault(frame => frame.Contains("Nethermind.", StringComparison.Ordinal)) ?? "<unresolved>";
            var key = (data.EventName, data.ProcessID, owner);
            var previous = gcSites.GetValueOrDefault(key);
            gcSites[key] = (previous.Count + 1, previous.ExampleStack ?? frames.ToArray());
        }
    }
    finally
    {
        File.Delete(index);
    }
}
