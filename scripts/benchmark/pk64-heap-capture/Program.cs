// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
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
bool containerTarget = ready.RootElement.TryGetProperty("containerID", out JsonElement containerElement);
string? containerID = null, containerName = null, imageID = null, commandSHA256 = null;
ulong? expectedStartTicks = null;
if (containerTarget)
{
    if (args.Length != 3 || args[2] != "--native-only" || !ready.RootElement.GetProperty("nativeOnly").GetBoolean())
        throw new InvalidOperationException("Actual containers permit only native-only capture, never induced GC");
    containerID = containerElement.GetString() ?? throw new InvalidDataException("Missing container ID");
    containerName = ready.RootElement.GetProperty("containerName").GetString() ?? throw new InvalidDataException("Missing container name");
    imageID = ready.RootElement.GetProperty("imageID").GetString() ?? throw new InvalidDataException("Missing image ID");
    commandSHA256 = ready.RootElement.GetProperty("commandSHA256").GetString() ?? throw new InvalidDataException("Missing command hash");
    expectedStartTicks = ulong.Parse(ready.RootElement.GetProperty("processStartTicks").GetString()
        ?? throw new InvalidDataException("Missing process start ticks"), CultureInfo.InvariantCulture);
    if (!Regex.IsMatch(containerID, @"\A[0-9a-f]{64}\z") || !Regex.IsMatch(imageID, @"\Asha256:[0-9a-f]{64}\z")
        || !Regex.IsMatch(commandSHA256, @"\A[0-9a-f]{64}\z")
        || !containerName.StartsWith("expb-executor-", StringComparison.Ordinal) || !containerName.EndsWith("-nethermind", StringComparison.Ordinal))
        throw new InvalidDataException("Invalid owned container identity");
    DateTimeOffset createdAfter = DateTimeOffset.Parse(ready.RootElement.GetProperty("createdAfter").GetString()
        ?? throw new InvalidDataException("Missing job creation marker"), CultureInfo.InvariantCulture);
    using JsonDocument inspected = await InspectContainer(containerID);
    JsonElement containers = inspected.RootElement;
    if (containers.GetArrayLength() != 1) throw new InvalidDataException("Expected exactly one owned container");
    JsonElement actual = containers[0];
    JsonElement state = actual.GetProperty("State");
    JsonElement labels = actual.GetProperty("Config").GetProperty("Labels");
    if (actual.GetProperty("Id").GetString() != containerID || actual.GetProperty("Name").GetString() != "/" + containerName
        || actual.GetProperty("Image").GetString() != imageID || labels.ValueKind != JsonValueKind.Object || !labels.TryGetProperty("expb", out _)
        || !state.GetProperty("Running").GetBoolean() || pid <= 0 || state.GetProperty("Pid").GetInt32() != pid
        || DateTimeOffset.Parse(actual.GetProperty("Created").GetString() ?? throw new InvalidDataException("Missing container creation time"), CultureInfo.InvariantCulture) < createdAfter)
        throw new InvalidOperationException("Refusing mismatched, stale or stopped owned container");
    VerifyNativeProcess(pid, expectedStartTicks.Value, commandSHA256);
}
bool withReferences = !ready.RootElement.TryGetProperty("withReferences", out JsonElement referencesRequested) || referencesRequested.GetBoolean();
using Process target = Process.GetProcessById(pid);
string command = File.ReadAllText($"/proc/{pid}/cmdline");
if (!containerTarget && !command.Contains("pk64-memory-repro/output/Repro.dll", StringComparison.Ordinal))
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
        if (containerTarget) VerifyNativeProcess(pid, expectedStartTicks ?? throw new InvalidDataException("Missing start ticks"), commandSHA256 ?? throw new InvalidDataException("Missing command hash"));
        (IReadOnlyList<KnownRange> Ranges, long GcCommitted)? runtime = NativeMaps.RuntimeRanges(pid);
        if (runtime is null || !runtime.Value.Ranges.Any(range => range.Label.StartsWith(NativeMaps.GcPrefix, StringComparison.Ordinal)))
            throw new InvalidOperationException("Runtime GC ranges unavailable: refusing to classify the anonymous remainder as native memory");
        List<KnownRange> known = [.. runtime.Value.Ranges, .. NativeMaps.ThreadStackRanges(pid, mappings), .. NativeMaps.MallocMmappedRanges(pid, mappings)];
        IReadOnlyList<MemoryShare> shares = NativeMaps.Attribute(mappings, known);
        IReadOnlyList<MemoryCategory> categories = NativeMaps.Categorize(shares);
        using Process afterNative = Process.GetProcessById(pid);
        if (afterNative.StartTime.ToUniversalTime() != started) throw new InvalidOperationException("Native capture target PID changed");
        if (containerTarget) VerifyNativeProcess(pid, expectedStartTicks ?? throw new InvalidDataException("Missing start ticks"), commandSHA256 ?? throw new InvalidDataException("Missing command hash"));
        File.WriteAllText(Path.Combine(output, "native-known-ranges.json"), JsonSerializer.Serialize(known));
        File.WriteAllText(Path.Combine(output, "native-memory-shares.json"), JsonSerializer.Serialize(shares));
        File.WriteAllText(Path.Combine(output, "native-memory-categories.json"), JsonSerializer.Serialize(categories));
        File.WriteAllText(Path.Combine(output, "native-memory-report.html"), (string)typeof(HeapSnapshot).Assembly.GetType("Nethermind.Tools.ProfilingMcp.Native.MemoryReport", throwOnError: true)!.GetMethod("Render", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [$"Owned PK64 process {pid}", shares, (long?)runtime.Value.GcCommitted])!);
        File.WriteAllText(Path.Combine(output, "NATIVE-CAPTURE-COMPLETE.json"), JsonSerializer.Serialize(new
        {
            processID = pid, processStartUTC = started, beginUTC = begin, endUTC = DateTime.UtcNow,
            containerID, containerName, imageID, expectedStartTicks, commandSHA256, nativeOnly = containerTarget ? true : (bool?)null,
            runtimeGcRangesRead = true, runtime.Value.GcCommitted,
            mappingRss = mappings.Sum(mapping => mapping.Rss), categoryRss = categories.Sum(category => category.Rss),
            scope = containerTarget
                ? "Owned expb container: existing ProfilingMcp NativeMemory/ClrMD address-range attribution, non-suspending, no induced GC. Mixed-mapping residency is apportioned by address extent; other anonymous remains unassigned to an allocator. NOT native allocation stacks or RSS-minus-committed proof"
                : "Existing ProfilingMcp NativeMemory/ClrMD address-range attribution, non-suspending, BEFORE induced GC. Mixed-mapping residency is apportioned by address extent; other anonymous remains unassigned to an allocator. NOT native allocation stacks or RSS-minus-committed proof"
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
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

static void VerifyNativeProcess(int pid, ulong expectedStartTicks, string commandSHA256)
{
    if (ReadStartTicks(pid) != expectedStartTicks) throw new InvalidOperationException("Native target process start ticks changed");
    string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes($"/proc/{pid}/cmdline")));
    if (hash != commandSHA256 || ReadStartTicks(pid) != expectedStartTicks)
        throw new InvalidOperationException("Native target command or process identity changed");
}

static ulong ReadStartTicks(int pid)
{
    string stat = File.ReadAllText($"/proc/{pid}/stat");
    string[] fields = stat[(stat.LastIndexOf(')') + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    return ulong.Parse(fields[19], CultureInfo.InvariantCulture);
}

static async Task<JsonDocument> InspectContainer(string containerID)
{
    using CancellationTokenSource bound = new(TimeSpan.FromSeconds(10));
    using Process process = new()
    {
        StartInfo = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false }
    };
    process.StartInfo.ArgumentList.Add("inspect");
    process.StartInfo.ArgumentList.Add(containerID);
    if (!process.Start()) throw new InvalidOperationException("Could not inspect owned container");
    try
    {
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(bound.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(bound.Token);
        await Task.WhenAll(process.WaitForExitAsync(bound.Token), stdout, stderr);
        string text = await stdout;
        string error = await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException("Owned container inspect failed: " + error);
        return JsonDocument.Parse(text);
    }
    finally
    {
        if (!process.HasExited)
        {
            process.Kill();
            using CancellationTokenSource reap = new(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(reap.Token);
        }
    }
}
