#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:include cpu-counter-diagnostics.helpers.cs
#:include benchmark-process.helpers.cs
#:include rpc-script-tests.helpers.cs

using System.Text.Json.Nodes;

using var tests = new RpcScriptTests();
const string valid = "123456,,instructions:u,GROUP,1000000000,100.00,1\n654321,,cycles:u,GROUP,1000000000,100.00,1\n";

tests.Case("parses both user hardware counters without multiplexing", () =>
{
    var counters = CpuCounterDiagnostics.Parse(valid, requirePositive: true, requireCgroup: true, expectedCgroup: "GROUP");
    RpcScriptTests.Assert(counters["instructions:u"].Count == 123456 && counters["cycles:u"].Count == 654321 &&
                          counters.Values.All(counter => counter.RunningPercent == 100m), "counter fields changed");
});
tests.Case("rejects counters from an unexpected cgroup", () =>
{
    try { _ = CpuCounterDiagnostics.Parse(valid, requirePositive: true, requireCgroup: true, expectedCgroup: "other"); }
    catch (IOException) { return; }
    throw new InvalidOperationException("unexpected cgroup accepted");
});
tests.Case("treats a numeric cgroup name as the cgroup column", () =>
{
    const string numericCgroup = "123,,instructions:u,123,1000000000,100.00\n456,,cycles:u,123,1000000000,100.00\n";
    var counters = CpuCounterDiagnostics.Parse(numericCgroup, requirePositive: true, requireCgroup: true, expectedCgroup: "123");
    RpcScriptTests.Assert(counters.Count == 2 && counters.Values.All(counter => counter.Cgroup == "123"), "numeric cgroup column was not preserved");
});
foreach (var line in new[] { "0::/", "0::/.", "0::/node/../other", "0::/node,other" })
    tests.Case($"rejects unsafe cgroup path {line}", () =>
    {
        try { _ = CpuCounterDiagnostics.NormalizeCgroupPath(line); }
        catch (IOException) { return; }
        throw new InvalidOperationException("unsafe cgroup path accepted");
    });
tests.Case("normalizes a non-root cgroup path", () =>
{
    RpcScriptTests.Assert(CpuCounterDiagnostics.NormalizeCgroupPath("0::/system.slice/node.scope") == "system.slice/node.scope", "cgroup path changed");
});

tests.Case("normalizes counters by delivered measured requests", () =>
{
    var path = tests.Write("cpu-counters.json", "{\"instructions\":123456,\"cycles\":654321,\"time_running_percent\":100,\"runtime_seconds\":2.5}");
    CpuCounterDiagnostics.Normalize(path, 1000);
    var summary = JsonNode.Parse(File.ReadAllText(path))!;
    RpcScriptTests.Assert(summary["diagnostic_only"]!.GetValue<bool>() && summary["target"]!.GetValue<string>() == "node_cgroup_all_threads" &&
                          summary["requests"]!.GetValue<long>() == 1000 && summary["instructions_per_request"]!.GetValue<double>() == 123.456 &&
                          summary["cycles_per_request"]!.GetValue<double>() == 654.321, summary.ToJsonString());
});

foreach (var (name, text) in new[]
{
    ("multiplexed", "123456,,instructions:u,1000000000,99.00\n654321,,cycles:u,1000000000,100.00\n"),
    ("zero", "0,,instructions:u,1000000000,100.00\n654321,,cycles:u,1000000000,100.00\n"),
    ("zero runtime", "123456,,instructions:u,0,100.00\n654321,,cycles:u,1000000000,100.00\n"),
    ("unsupported", "<not supported>,,instructions:u,0,0.00\n654321,,cycles:u,1000000000,100.00\n"),
    ("missing", "123456,,instructions:u,1000000000,100.00\n")
})
    tests.Case($"rejects invalid counter set {name}", () =>
    {
        try { _ = CpuCounterDiagnostics.Parse(text, requirePositive: true); }
        catch (IOException) { return; }
        throw new InvalidOperationException("invalid counter set accepted");
    });

tests.Case("recorder targets the validated node cgroup and all-user events", () =>
{
    var arguments = CpuCounterDiagnostics.RecorderArguments("system.slice/docker-node.scope", "/tmp/counters.csv");
    RpcScriptTests.Assert(arguments.Contains("-a") && arguments.Contains("--cgroup") && arguments.Contains("system.slice/docker-node.scope") && arguments.Contains("--all-user") &&
                          arguments.Contains("instructions:u,cycles:u") && !arguments.Contains("sleep"), string.Join(' ', arguments));
});
tests.Case("availability probe stays process-scoped", () =>
{
    var arguments = CpuCounterDiagnostics.ProbeArguments();
    RpcScriptTests.Assert(!arguments.Contains("-a") && arguments.Contains("true") && !arguments.Contains("--cgroup"), string.Join(' ', arguments));
});

foreach (var requests in new[] { 0L, -1L })
    tests.Case($"requires positive measured requests {requests}", () =>
    {
        var path = tests.Write("no-requests.json", "{\"instructions\":1,\"cycles\":1,\"time_running_percent\":100,\"runtime_seconds\":1}");
        try { CpuCounterDiagnostics.Normalize(path, requests); }
        catch (IOException) { return; }
        throw new InvalidOperationException("non-positive request count accepted");
    });

foreach (var exitCode in new[] { 0, 130, -2 })
    tests.Case($"accepts intentional perf stop code {exitCode}", () => CpuCounterDiagnostics.ValidateStopExitCode(exitCode, requestedStop: true));
tests.Case("rejects a recorder that exited before stop", () =>
{
    try { CpuCounterDiagnostics.ValidateStopExitCode(0, requestedStop: false); }
    catch (IOException) { return; }
    throw new InvalidOperationException("premature recorder exit accepted");
});
tests.Case("rejects unexpected intentional stop code", () =>
{
    try { CpuCounterDiagnostics.ValidateStopExitCode(1, requestedStop: true); }
    catch (IOException) { return; }
    throw new InvalidOperationException("unexpected recorder exit accepted");
});

tests.Complete();
