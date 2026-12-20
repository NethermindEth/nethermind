// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

internal static class CpuCounterDiagnostics
{
    private const string InstructionsEvent = "instructions:u";
    private const string CyclesEvent = "cycles:u";

    internal static async Task<CpuCounterSession?> StartAsync(string container, string output, CancellationToken cancellationToken)
    {
        if (container.Length == 0 && output.Length == 0) return null;
        if (container.Length == 0 || output.Length == 0) throw new IOException("CPU counter diagnostics need both a node container and an output path");
        if (!OperatingSystem.IsLinux()) throw new IOException("CPU counter diagnostics require a Linux host");

        var uid = await BenchmarkProcess.RunAsync("id", ["-u"], cancellationToken);
        if (uid.Code != 0 || uid.Output.Trim() != "0") throw new IOException("CPU counter diagnostics require the self-hosted runner to execute as root");

        var probe = await BenchmarkProcess.RunAsync("perf", ProbeArguments(), cancellationToken);
        if (probe.Code != 0 || Parse(probe.Output + probe.Error, requirePositive: false) is not { Count: 2 })
            throw new IOException("perf cannot provide simultaneous user instructions:u and cycles:u counters; check kernel perf support and event access");

        var target = await ResolveTargetAsync(container, cancellationToken);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var raw = output + ".perf.csv";
        var startedAt = DateTimeOffset.UtcNow;
        var process = StartRecorder(target.Cgroup, raw);
        try
        {
            await Task.Delay(250, cancellationToken);
            if (process.HasExited)
                throw new IOException("perf stat exited before the measured cell began");
            Console.WriteLine($"CPU counters (diagnostic-only): node cgroup across all threads (host pid {target.HostPid})");
            return new CpuCounterSession(process, raw, output, target.HostPid, target.Cgroup, startedAt);
        }
        catch
        {
            try { await StopAsync(process); }
            finally { process.Dispose(); }
            throw;
        }
    }

    internal static void Normalize(string path, long requests)
    {
        if (requests <= 0) throw new IOException("CPU counter diagnostics need a positive measured request count");
        JsonObject summary;
        try { summary = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new IOException("CPU counter output is not a JSON object"); }
        catch (System.Text.Json.JsonException) { throw new IOException("CPU counter output is not valid JSON"); }
        var instructions = RequirePositive(summary, "instructions");
        var cycles = RequirePositive(summary, "cycles");
        if (!summary.TryGetPropertyValue("time_running_percent", out var runningNode) || runningNode is null ||
            !runningNode.AsValue().TryGetValue<decimal>(out var running) || running != 100m)
            throw new IOException("CPU counter diagnostics were multiplexed or did not run for the full measurement");
        var runtime = RequirePositiveDouble(summary, "runtime_seconds");
        summary["diagnostic_only"] = true;
        summary["target"] = "node_cgroup_all_threads";
        summary["requests"] = requests;
        summary["instructions_per_request"] = Math.Round((double)instructions / requests, 4);
        summary["cycles_per_request"] = Math.Round((double)cycles / requests, 4);
        summary["runtime_seconds"] = Math.Round(runtime, 6);
        Write(path, summary);
    }

    internal static Dictionary<string, (ulong Count, decimal RunningPercent, string Cgroup)> Parse(string text, bool requirePositive, bool requireCgroup = false, string? expectedCgroup = null)
    {
        var result = new Dictionary<string, (ulong Count, decimal RunningPercent, string Cgroup)>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var fields = raw.Trim().Split(',', StringSplitOptions.None);
            if (fields.Length < 5) continue;
            var eventName = fields[2].Trim();
            if (eventName is not (InstructionsEvent or CyclesEvent)) continue;
            if (result.ContainsKey(eventName)) throw new IOException($"perf emitted duplicate {eventName} counter");
            var value = fields[0].Trim();
            if (value.Contains('<', StringComparison.Ordinal) || value.Contains('>', StringComparison.Ordinal) ||
                !ulong.TryParse(value.Replace(",", "", StringComparison.Ordinal), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
                throw new IOException($"perf did not emit a numeric {eventName} counter");
            var hasCgroup = fields.Length >= 6 && (requireCgroup || expectedCgroup is not null || !decimal.TryParse(fields[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _));
            var cgroup = hasCgroup ? fields[3].Trim() : "";
            if (requireCgroup && !hasCgroup) throw new IOException($"perf did not identify a cgroup for {eventName}");
            if (expectedCgroup is not null && cgroup != expectedCgroup) throw new IOException($"perf reported {eventName} for cgroup '{cgroup}', expected '{expectedCgroup}'");
            var runtimeIndex = hasCgroup ? 4 : 3;
            var percentIndex = hasCgroup ? 5 : 4;
            if (fields.Length <= percentIndex || !decimal.TryParse(fields[runtimeIndex].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var runtime) || runtime <= 0)
                throw new IOException($"perf did not emit a positive runtime for {eventName}");
            var percentText = fields[percentIndex].Trim().TrimEnd('%');
            if (!decimal.TryParse(percentText, NumberStyles.Float, CultureInfo.InvariantCulture, out var running))
                throw new IOException($"perf did not emit a running percentage for {eventName}");
            if (requirePositive && (count == 0 || running != 100m))
                throw new IOException($"perf emitted an invalid {eventName} counter (count={count}, running={running}%); counters must be positive and non-multiplexed");
            result[eventName] = (count, running, cgroup);
        }
        if (requirePositive && result.Count != 2) throw new IOException("perf did not emit both instructions:u and cycles:u counters");
        return result;
    }

    internal static string[] ProbeArguments() => ["stat", "--all-user", "--event", InstructionsEvent + "," + CyclesEvent, "--no-big-num", "--no-scale", "-x,", "--", "true"];

    internal static string[] RecorderArguments(string cgroup, string output) =>
        ["stat", "-a", "--all-user", "--event", InstructionsEvent + "," + CyclesEvent, "--no-big-num", "--no-scale", "-x,", "--cgroup", cgroup, "--output", output];

    private static async Task<(string HostPid, string Cgroup)> ResolveTargetAsync(string container, CancellationToken cancellationToken)
    {
        var inspected = await BenchmarkProcess.RunAsync("docker", ["inspect", "--format", "{{.State.Pid}}", container], cancellationToken);
        var hostPid = inspected.Output.Trim();
        if (inspected.Code != 0 || !PositiveInteger(hostPid)) throw new IOException($"could not resolve the host PID for node container '{container}'");
        var cgroup = File.ReadLines(Path.Combine("/proc", hostPid, "cgroup"))
            .FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal));
        if (cgroup is null) throw new IOException("node container does not expose a cgroup v2 path");
        var relative = NormalizeCgroupPath(cgroup);
        var path = Path.Combine("/sys/fs/cgroup", relative.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
        var processes = Path.Combine(path, "cgroup.procs");
        if (!Directory.Exists(path) || !File.Exists(processes) || !File.ReadLines(processes).Any(pid => pid.Trim() == hostPid))
            throw new IOException("node cgroup could not be validated as the running node target");
        return (hostPid, relative.TrimStart('/'));
    }

    internal static string NormalizeCgroupPath(string line)
    {
        if (!line.StartsWith("0::", StringComparison.Ordinal)) throw new IOException("node cgroup path is not cgroup v2");
        var relative = line[3..].Trim().TrimStart('/');
        var segments = relative.Split('/');
        if (relative.Length == 0 || relative.Contains(',', StringComparison.Ordinal) || segments.Any(segment => segment is "" or "." or ".."))
            throw new IOException("node cgroup path is empty or unsafe");
        return relative;
    }

    private static Process StartRecorder(string cgroup, string output)
    {
        var start = new ProcessStartInfo("perf");
        foreach (var argument in RecorderArguments(cgroup, output)) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("could not start perf stat");
    }

    internal static async Task StopAsync(Process process)
    {
        var requestedStop = false;
        if (!process.HasExited)
        {
            requestedStop = true;
            try { await BenchmarkProcess.RunAsync("kill", ["-INT", process.Id.ToString(CultureInfo.InvariantCulture)], CancellationToken.None); }
            catch (IOException) { }
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        ValidateStopExitCode(process.ExitCode, requestedStop);
    }

    internal static void ValidateStopExitCode(int exitCode, bool requestedStop)
    {
        if (!requestedStop) throw new IOException($"perf stat exited before the measured cell stopped (code {exitCode})");
        if (exitCode is not (0 or 130 or -2)) throw new IOException($"perf stat exited with unexpected code {exitCode}");
    }

    private static ulong RequirePositive(JsonObject summary, string name)
    {
        if (!summary.TryGetPropertyValue(name, out var node) || node is null || !node.AsValue().TryGetValue<ulong>(out var value) || value == 0)
            throw new IOException($"CPU counter output is missing a positive {name}");
        return value;
    }

    private static double RequirePositiveDouble(JsonObject summary, string name)
    {
        if (!summary.TryGetPropertyValue(name, out var node) || node is null || !node.AsValue().TryGetValue<double>(out var value) || !double.IsFinite(value) || value <= 0)
            throw new IOException($"CPU counter output is missing a positive {name}");
        return value;
    }

    private static void Write(string path, JsonObject summary)
    {
        var ordered = new JsonObject(summary.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
        File.WriteAllText(path, ordered.ToJsonString());
        Console.WriteLine($"CPU counters (diagnostic-only): {summary["instructions_per_request"]} instructions/request, {summary["cycles_per_request"]} cycles/request over {summary["requests"]} measured requests");
    }

    private static bool PositiveInteger(string value) => value.Length > 0 && value.All(char.IsAsciiDigit) && value != "0";
}

internal sealed class CpuCounterSession : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _rawPath;
    private readonly string _outputPath;
    private readonly string _hostPid;
    private readonly string _expectedCgroup;
    private readonly DateTimeOffset _startedAt;
    private bool _disposed;

    internal CpuCounterSession(Process process, string rawPath, string outputPath, string hostPid, string expectedCgroup, DateTimeOffset startedAt)
    {
        _process = process;
        _rawPath = rawPath;
        _outputPath = outputPath;
        _hostPid = hostPid;
        _expectedCgroup = expectedCgroup;
        _startedAt = startedAt;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            await CpuCounterDiagnosticsStop(_process, _rawPath, _outputPath, _hostPid, _expectedCgroup, _startedAt);
        }
        finally { _process.Dispose(); }
    }

    private static async Task CpuCounterDiagnosticsStop(Process process, string rawPath, string outputPath, string hostPid, string expectedCgroup, DateTimeOffset startedAt)
    {
        await CpuCounterDiagnostics.StopAsync(process);
        if (!File.Exists(rawPath)) throw new IOException($"perf stat produced no counter output for node host pid {hostPid}");
        var text = File.ReadAllText(rawPath);
        var counters = CpuCounterDiagnostics.Parse(text, requirePositive: true, requireCgroup: true, expectedCgroup: expectedCgroup);
        if (counters.Count != 2) throw new IOException("perf stat did not emit both instructions:u and cycles:u counters");
        if (counters.Values.Select(counter => counter.Cgroup).Distinct(StringComparer.Ordinal).Count() != 1)
            throw new IOException("perf emitted counters for more than one cgroup");
        var runtime = DateTimeOffset.UtcNow - startedAt;
        var summary = new JsonObject
        {
            ["instructions"] = counters["instructions:u"].Count,
            ["cycles"] = counters["cycles:u"].Count,
            ["time_running_percent"] = counters["instructions:u"].RunningPercent,
            ["runtime_seconds"] = Math.Max(runtime.TotalSeconds, 0.001)
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        File.WriteAllText(outputPath, summary.ToJsonString());
        File.Delete(rawPath);
    }

}
