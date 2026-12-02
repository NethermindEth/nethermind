#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false

// Summarises the EIP-8288 benchmark results under a directory as Markdown: per metric, the median across runs and, from three
// runs on, a 95% percentile-bootstrap interval of that median. Reads every builder.jsonl and every mempool run's results.json.
//
//   dotnet run --file tools/eip8288-bench/summarize.cs -- <results dir>

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

if (args.Length != 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("usage: summarize.cs <results dir>");
    return 2;
}

StringBuilder output = new();
List<JsonObject> builder = [];
foreach (string file in Files("builder.jsonl"))
    foreach (string line in File.ReadLines(file))
        if (line.Length > 0) builder.Add(JsonNode.Parse(line)!.AsObject());

if (builder.Count > 0)
{
    output.AppendLine("## Builder aggregation").AppendLine();
    foreach (string host in builder.Select(r => $"{r["cpuModel"] ?? "CPU model unknown"}, {r["processors"]} logical / {r["physicalCores"]} physical cores, leanVM tier {r["leanVmTier"]}, protocol {r["leanVmProtocolVersion"]}, profile {r["profile"]}").Distinct())
        output.AppendLine($"Hardware: {host}.");
    output.AppendLine().AppendLine("| profile | claims | schedule | runs | prove ms | CPU cores | peak RSS MiB | verify ms | proof bytes |")
        .AppendLine("|---|---:|---|---:|---:|---:|---:|---:|---:|");
    // Runs from different machine profiles are never pooled into one median.
    foreach (IGrouping<(string Profile, int Claims, string Schedule), JsonObject> group in builder
        .GroupBy(r => ((string?)r["profile"] ?? "", (int)r["claims"]!, (string)r["schedule"]!)).OrderBy(g => g.Key))
    {
        List<JsonObject> rows = [.. group];
        output.AppendLine($"| {group.Key.Profile} | {group.Key.Claims} | {group.Key.Schedule} | {rows.Count} | {Cell(rows, "proveMs")} | {Cell(rows, "cpuCores")} | " +
            $"{Cell(rows, "peakRssMiB")} | {Cell(rows, "verifyMs")} | {Cell(rows, "aggregatedProofBytes")} |");
    }
    output.AppendLine();
}

List<JsonObject> mempool = [.. Files("results.json").Select(f => JsonNode.Parse(File.ReadAllText(f))!.AsObject())
    .Where(r => (string?)r["scenario"] == "mempool-propagation")];
if (mempool.Count > 0)
{
    output.AppendLine("## Mempool propagation").AppendLine();
    // The load generator's container sees only its own CPU quota, so the host's vCPUs come from network.json.
    foreach (string host in mempool.Select(r => $"{r["load"]?["host"]?["cpuModel"] ?? "CPU model unknown"}, {r["network"]?["hostCpus"]} vCPUs, machine {r["load"]?["host"]?["machineType"]}, leanVM tier {r["load"]?["host"]?["leanVmTier"]}").Distinct())
        output.AppendLine($"Hardware: {host}.");
    output.AppendLine().AppendLine("| profile | arm | runs | nodes | propagation p50 ms | propagation p95 ms | coverage % | accepted % | node CPU cores | aggregation ms/proof |")
        .AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|");
    foreach (IGrouping<(string Profile, string Arm), JsonObject> group in mempool.GroupBy(r => ((string?)r["network"]?["profile"] ?? "", (string?)r["network"]?["aggregation"] ?? "")).OrderBy(g => g.Key))
    {
        List<JsonObject> runs = [.. group];
        output.AppendLine($"| {group.Key.Profile} | {group.Key.Arm} | {runs.Count} | {runs[0]["network"]?["nodes"]} | " +
            $"{CellBy(runs, r => Number(r["load"]?["propagationMs"]?["p50"]))} | {CellBy(runs, r => Number(r["load"]?["propagationMs"]?["p95"]))} | " +
            $"{CellBy(runs, r => Number(r["load"]?["coverage"]) * 100)} | " +
            $"{CellBy(runs, r => Number(r["load"]?["accepted"]) / Number(r["load"]?["offered"]?["transactions"]) * 100)} | " +
            $"{CellBy(runs, r => r["nodes"] is JsonArray nodes && nodes.Count > 0 ? nodes.Average(n => Number(n?["cpuCores"])) : double.NaN)} | {CellBy(runs, r => Number(r["derived"]?["aggregationMsPerProof"]))} |");
    }
    output.AppendLine();
}

if (output.Length == 0)
{
    Console.Error.WriteLine($"no builder.jsonl or mempool results.json under {args[0]}");
    return 1;
}

output.AppendLine("Each cell is the median across runs; from three runs on, `[low, high]` is its 95% bootstrap interval.");
Console.Write(output);
return 0;

IEnumerable<string> Files(string name) => Directory.GetFiles(args[0], name, SearchOption.AllDirectories).Order(StringComparer.Ordinal);

static double Number(JsonNode? node) =>
    node is JsonValue value && value.TryGetValue(out double number) ? number
    : node is JsonValue text && text.TryGetValue(out string? s) && double.TryParse(s, CultureInfo.InvariantCulture, out double parsed) ? parsed
    : double.NaN;

static string Cell(List<JsonObject> rows, string key) => CellBy(rows, r => Number(r[key]));

static string CellBy(List<JsonObject> rows, Func<JsonObject, double> metric) => CellOf([.. rows.Select(metric).Where(static v => !double.IsNaN(v))]);

static string CellOf(double[] values)
{
    if (values.Length == 0) return "n/a";
    double median = Median(values);
    if (values.Length < 3) return Format(median);
    // Percentile bootstrap of the median with a fixed seed, so summarising the same results gives the same interval.
    Random random = new(8288);
    double[] medians = new double[10_000];
    double[] sample = new double[values.Length];
    for (int b = 0; b < medians.Length; b++)
    {
        for (int i = 0; i < sample.Length; i++) sample[i] = values[random.Next(values.Length)];
        medians[b] = Median(sample);
    }
    Array.Sort(medians);
    // As many medians fall below the low bound as above the high one.
    return $"{Format(median)} [{Format(medians[(int)(0.025 * medians.Length) - 1])}, {Format(medians[(int)(0.975 * medians.Length)])}]";
}

static double Median(double[] values)
{
    double[] sorted = [.. values.Order()];
    int mid = sorted.Length / 2;
    return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
}

static string Format(double value) => value.ToString(Math.Abs(value) >= 100 ? "F0" : Math.Abs(value) >= 10 ? "F1" : "F2", CultureInfo.InvariantCulture);
