// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nethermind.Tools.ProfilingMcp.Memory;
using Nethermind.Tools.ProfilingMcp.Native;
using NativeMaps = Nethermind.Tools.ProfilingMcp.Native.NativeMemory;

if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--native-only")) throw new ArgumentException("Expected ready-marker, output directory and optional --native-only");
string marker = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
Directory.CreateDirectory(output);
using JsonDocument ready = JsonDocument.Parse(File.ReadAllText(marker));
int pid = ready.RootElement.GetProperty("processID").GetInt32();
bool withReferences = !ready.RootElement.TryGetProperty("withReferences", out JsonElement referencesRequested) || referencesRequested.GetBoolean();
using Process target = Process.GetProcessById(pid);
string command = File.ReadAllText($"/proc/{pid}/cmdline");
if (!command.Contains("pk64-memory-repro/output/Repro.dll", StringComparison.Ordinal))
    throw new InvalidOperationException("Refusing a process other than the owned diagnostic wrapper");
DateTime started = target.StartTime.ToUniversalTime();
DateTime begin = DateTime.UtcNow;
if (args.Length == 3)
{
    try
    {
        string[] smaps = File.ReadAllLines($"/proc/{pid}/smaps");
        File.WriteAllLines(Path.Combine(output, "native-smaps.txt"), smaps);
        IReadOnlyList<Mapping> mappings = NativeMaps.ParseSmaps(smaps);
        (IReadOnlyList<KnownRange> Ranges, long GcCommitted)? runtime = NativeMaps.RuntimeRanges(pid);
        if (runtime is null || !runtime.Value.Ranges.Any(range => range.Label.StartsWith(NativeMaps.GcPrefix, StringComparison.Ordinal)))
            throw new InvalidOperationException("Runtime GC ranges unavailable: refusing to classify the anonymous remainder as native memory");
        List<KnownRange> known = [.. runtime.Value.Ranges, .. NativeMaps.ThreadStackRanges(pid, mappings), .. NativeMaps.MallocMmappedRanges(pid, mappings)];
        IReadOnlyList<MemoryShare> shares = NativeMaps.Attribute(mappings, known);
        IReadOnlyList<MemoryCategory> categories = NativeMaps.Categorize(shares);
        using Process afterNative = Process.GetProcessById(pid);
        if (afterNative.StartTime.ToUniversalTime() != started) throw new InvalidOperationException("Native capture target PID changed");
        File.WriteAllText(Path.Combine(output, "native-known-ranges.json"), JsonSerializer.Serialize(known));
        File.WriteAllText(Path.Combine(output, "native-memory-shares.json"), JsonSerializer.Serialize(shares));
        File.WriteAllText(Path.Combine(output, "native-memory-categories.json"), JsonSerializer.Serialize(categories));
        File.WriteAllText(Path.Combine(output, "native-memory-report.html"), (string)typeof(HeapSnapshot).Assembly.GetType("Nethermind.Tools.ProfilingMcp.Native.MemoryReport", throwOnError: true)!.GetMethod("Render", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [$"Owned PK64 process {pid}", shares, (long?)runtime.Value.GcCommitted])!);
        File.WriteAllText(Path.Combine(output, "NATIVE-CAPTURE-COMPLETE.json"), JsonSerializer.Serialize(new
        {
            processID = pid, processStartUTC = started, beginUTC = begin, endUTC = DateTime.UtcNow,
            runtimeGcRangesRead = true, runtime.Value.GcCommitted,
            mappingRss = mappings.Sum(mapping => mapping.Rss), categoryRss = categories.Sum(category => category.Rss),
            scope = "Existing ProfilingMcp NativeMemory/ClrMD address-range attribution, non-suspending, BEFORE induced GC. Mixed-mapping residency is apportioned by address extent; other anonymous remains unassigned to an allocator. NOT native allocation stacks or RSS-minus-committed proof"
        }));
    }
    catch (Exception error)
    {
        File.WriteAllText(Path.Combine(output, "NATIVE-CAPTURE-FAILED.json"), JsonSerializer.Serialize(new { processID = pid, utc = DateTime.UtcNow, error = error.ToString() }));
        throw;
    }
    return;
}
File.WriteAllText(Path.Combine(output, "FORCED-GC-WINDOW-START.json"), JsonSerializer.Serialize(new { processID = pid, processStartUTC = started, utc = begin, scope = "Separate forced blocking GC heap/root capture, NOT natural memory or performance evidence" }));

try
{
    Assembly assembly = typeof(HeapSnapshot).Assembly;
    Type collector = assembly.GetType("Nethermind.Tools.ProfilingMcp.Memory.GcHeapDump", throwOnError: true)!;
    MethodInfo collect = collector.GetMethod("CollectAsync", BindingFlags.Public | BindingFlags.Static)!;
    using CancellationTokenSource bound = new(TimeSpan.FromSeconds(120));
    Task task = (Task)collect.Invoke(null, [pid, withReferences, bound.Token])!;
    await task;
    object result = task.GetType().GetProperty("Result")!.GetValue(task)!;
    Type resultType = result.GetType();
    int eventsLost = (int)resultType.GetProperty("EventsLost")!.GetValue(result)!;
    if (eventsLost != 0) throw new InvalidDataException($"Heap snapshot lost {eventsLost} events");
    object? graph = withReferences ? resultType.GetProperty("CompleteGraph")!.GetValue(result)! : null;
    HeapSnapshot snapshot = (HeapSnapshot)resultType.GetProperty("Snapshot")!.GetValue(result)!;
    snapshot.Save(Path.Combine(output, "live-heap-snapshot.json"));
    using Process afterCapture = Process.GetProcessById(pid);
    if (afterCapture.StartTime.ToUniversalTime() != started)
        throw new InvalidOperationException("Target PID changed during heap capture");
    File.WriteAllText(Path.Combine(output, "HEAP-CAPTURE-COMPLETE.json"), JsonSerializer.Serialize(new
    {
        processID = pid, utc = DateTime.UtcNow, completeGraph = withReferences, snapshotOnly = !withReferences,
        eventsLost = resultType.GetProperty("EventsLost")!.GetValue(result),
        pauseMs = resultType.GetProperty("PauseMs")!.GetValue(result),
        elapsed = resultType.GetProperty("Elapsed")!.GetValue(result),
        reuse = "Existing ProfilingMcp GcHeapDump/HeapSnapshot/HeapGraph/RetentionAnalyzer, not a custom heap parser"
    }));
    File.WriteAllText(Path.Combine(Path.GetDirectoryName(marker)!, "HEAP-RELEASE"), "capture complete\n");

    if (graph is null) return;

    Type analyzer = assembly.GetType("Nethermind.Tools.ProfilingMcp.Memory.RetentionAnalyzer", throwOnError: true)!;
    MethodInfo analyze = analyzer.GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name == "Analyze" && method.GetParameters()[0].ParameterType == graph.GetType());
    RetentionReport retention = (RetentionReport)analyze.Invoke(null,
        [graph, new Regex("^Nethermind\\.JsonRpc\\.TraceStore\\.Ots\\.PackedHistory(?:PendingBlocks|Recovery)?$", RegexOptions.CultureInvariant), 20, 1_000_000L])!;
    File.WriteAllText(Path.Combine(output, "index-root-paths.json"), JsonSerializer.Serialize(retention, new JsonSerializerOptions { WriteIndented = true }));

    Type graphType = graph.GetType();
    string[] names = (string[])graphType.GetProperty("TypeNames")!.GetValue(graph)!;
    int[] types = (int[])graphType.GetProperty("NodeTypes")!.GetValue(graph)!;
    long[] sizes = (long[])graphType.GetProperty("Sizes")!.GetValue(graph)!;
    MethodInfo references = graphType.GetMethod("References")!;
    List<int> roots = [];
    for (int node = 0; node < types.Length; node++)
        if (names[types[node]].StartsWith("System.Collections.Generic.Dictionary<Nethermind.Core.Address, System.Collections.Generic.SortedList<", StringComparison.Ordinal)) roots.Add(node);
    HashSet<int> visited = [];
    Queue<int> pending = new(roots);
    long bytes = 0;
    while (pending.TryDequeue(out int node))
    {
        if (!visited.Add(node)) continue;
        bytes = checked(bytes + sizes[node]);
        foreach (int reference in (IEnumerable<int>)references.Invoke(graph, [node])!) pending.Enqueue(reference);
    }
    File.WriteAllText(Path.Combine(output, "recent-postings-reachable.json"), JsonSerializer.Serialize(new
    {
        matchingDictionaryRoots = roots.Count, rootTypes = roots.Select(node => names[types[node]]).Distinct().ToArray(),
        reachableObjects = visited.Count, reachableShallowBytes = bytes,
        interpretation = "Union reachable from address-to-SortedList dictionaries after induced GC. Includes shared objects; NOT exclusive retained bytes or total incremental RSS."
    }, new JsonSerializerOptions { WriteIndented = true }));
}
catch (Exception exception)
{
    File.WriteAllText(Path.Combine(output, "FAILED.json"), JsonSerializer.Serialize(new { error = exception.ToString(), processID = pid, utc = DateTime.UtcNow }));
    throw;
}
finally
{
    File.WriteAllText(Path.Combine(output, "FORCED-GC-WINDOW-END.json"), JsonSerializer.Serialize(new { processID = pid, utc = DateTime.UtcNow }));
    File.WriteAllText(Path.Combine(Path.GetDirectoryName(marker)!, "HEAP-RELEASE"), "capture finished or failed\n");
}
