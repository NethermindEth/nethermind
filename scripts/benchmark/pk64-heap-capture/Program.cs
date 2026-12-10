// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nethermind.Tools.ProfilingMcp.Memory;

if (args.Length != 2) throw new ArgumentException("Expected ready-marker and output directory");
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
