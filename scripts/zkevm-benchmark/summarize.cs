#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
//
// Merge the per-shard guest cost rows into one results file and a Markdown report.
//
//   summarize.cs --results <dir> --release <tag> --commit <sha> --shards <json> --into <file> --summary <file>
//
// Each row is one benchmark block: its gas value, test id, and the ziskemu step count, cost buckets
// and cost model version that scripts/zisk-bench/parse-stats.cs extracts. The report lists, per gas value, the
// costliest blocks and the costliest block of every test module, which is where a regression or a
// new worst case shows first, and lists the blocks that failed. Blocks are ranked by the cost model's
// total rather than steps:
// precompile calls cost far more than the few steps they take, so steps understate precompile-heavy
// blocks. `--shards` maps each gas value to its shard count, e.g. {"30M": 8}.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

const int Top = 25;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

Dictionary<string, string> options = [];
for (var i = 0; i < args.Length; i += 2)
{
    if (!args[i].StartsWith("--") || i + 1 >= args.Length)
        return Usage();
    options[args[i][2..]] = args[i + 1];
}

foreach (var name in (string[])["results", "release", "commit", "shards", "into", "summary"])
{
    if (!options.ContainsKey(name))
        return Usage();
}

Dictionary<string, int> shardCounts = [];
using (var shards = JsonDocument.Parse(options["shards"]))
{
    foreach (var gas in shards.RootElement.EnumerateObject())
        shardCounts[gas.Name] = gas.Value.GetInt32();
}

// A shard writes `<gas>-<shard>.json` with the rows of the blocks that passed once all of its blocks
// ran and `<gas>-<shard>.failed.json` beside it for the ones that did not, so a missing rows file is a
// shard that never got as far as measuring.
var files = Directory.GetFiles(options["results"], "*.json", SearchOption.AllDirectories);
Array.Sort(files, StringComparer.Ordinal);
List<string> rowFiles = [];
List<Row> rows = [];
List<Failure> failures = [];
foreach (var file in files)
{
    using var stream = File.OpenRead(file);
    using var shard = JsonDocument.Parse(stream);
    if (file.EndsWith(".failed.json", StringComparison.Ordinal))
    {
        foreach (var failure in shard.RootElement.EnumerateArray())
        {
            failures.Add(new Failure(
                failure.GetProperty("gas").GetString()!,
                failure.GetProperty("id").GetString()!,
                failure.GetProperty("reason").GetString()!));
        }

        continue;
    }

    rowFiles.Add(file);
    foreach (var row in shard.RootElement.EnumerateArray())
    {
        rows.Add(new Row(
            row.GetProperty("gas").GetString()!,
            row.GetProperty("id").GetString()!,
            row.GetProperty("steps").GetInt64(),
            row.GetProperty("main").GetInt64(),
            row.GetProperty("opcodes").GetInt64(),
            row.GetProperty("precompiles").GetInt64(),
            row.GetProperty("memory").GetInt64(),
            row.GetProperty("total").GetInt64(),
            row.TryGetProperty("cost_version", out var version) ? version.GetInt32() : null));
    }
}

rows.Sort(static (a, b) => GasKey(a.Gas) != GasKey(b.Gas) ? GasKey(a.Gas).CompareTo(GasKey(b.Gas)) : string.CompareOrdinal(a.Id, b.Id));
WriteResults(options["into"], rows);

List<string> gasValues = [.. shardCounts.Keys.OrderBy(GasKey)];
StringBuilder report = new();
report.AppendLine("## Stateless benchmark fixtures")
    .AppendLine()
    .AppendLine($"ZisK guest cost per benchmark block of `{options["release"]}`, built from `{options["commit"]}`.")
    .AppendLine();
if (rows.Count > 0)
{
    // Costs of different models are not comparable, so a reader of two reports needs the model of each.
    var models = rows.Select(static row => row.CostVersion).Distinct().Order().Select(static version => version is null ? "unnamed" : $"v{version}");
    report.AppendLine($"ZisK cost model: {string.Join(", ", models)}. Costs compare only within one model.").AppendLine();
}

report.AppendLine("| Gas value | Shards | Blocks | Failed | Max cost | Total cost |")
    .AppendLine("| --- | ---: | ---: | ---: | ---: | ---: |");

var incomplete = false;
foreach (var gas in gasValues)
{
    var measured = rows.FindAll(row => row.Gas == gas);
    var failed = failures.Count(failure => failure.Gas == gas);
    var done = rowFiles.Count(file => Path.GetFileName(file).StartsWith($"{gas}-", StringComparison.Ordinal));
    var expected = shardCounts[gas];
    incomplete |= done != expected;
    var shardCell = done == expected ? $"{done}" : $"{done} of {expected}";
    var max = measured.Count == 0 ? 0 : measured.Max(static row => row.Total);
    report.AppendLine($"| {gas} | {shardCell} | {measured.Count} | {failed} | {max:N0} | {measured.Sum(static row => row.Total):N0} |");
}

if (failures.Count > 0)
{
    report.AppendLine().AppendLine("### Failed blocks").AppendLine()
        .AppendLine("| Gas value | Case | Reason |").AppendLine("| --- | --- | --- |");
    foreach (var failure in failures.OrderBy(static failure => GasKey(failure.Gas)).ThenBy(static failure => failure.Id, StringComparer.Ordinal))
        report.AppendLine($"| {failure.Gas} | `{Case(failure.Id)}` | {failure.Reason} |");
}

foreach (var gas in gasValues)
{
    List<Row> costliest = [.. rows.Where(row => row.Gas == gas).OrderByDescending(static row => row.Total)];
    if (costliest.Count == 0)
        continue;

    Dictionary<string, Row> worstPerModule = [];
    foreach (var row in costliest)
        worstPerModule.TryAdd(Module(row.Id), row);

    report.AppendLine().AppendLine($"### {gas}").AppendLine()
        .AppendLine("<details><summary>Costliest blocks</summary>").AppendLine();
    AppendTable(report, "Case", costliest.Take(Top), static row => Case(row.Id));
    report.AppendLine().AppendLine("</details>").AppendLine()
        .AppendLine("<details><summary>Costliest block per test module</summary>").AppendLine();
    AppendTable(report, "Module", worstPerModule.Values.OrderByDescending(static row => row.Total), static row => Module(row.Id));
    report.AppendLine().AppendLine("</details>");
}

File.AppendAllText(options["summary"], report.ToString());

if (incomplete || failures.Count > 0)
{
    Console.Error.WriteLine("Some blocks failed or some shards produced no results; see the report.");
    return 1;
}

return 0;

static int Usage()
{
    Console.Error.WriteLine("usage: summarize.cs --results <dir> --release <tag> --commit <sha> --shards <json> --into <file> --summary <file>");
    return 2;
}

static int GasKey(string gas) => int.Parse(gas.AsSpan(0, gas.Length - 1));

static string Case(string id) => id[(id.IndexOf("::", StringComparison.Ordinal) + 2)..];

// `tests/benchmark/compute/precompile/test_modexp.py::test_modexp[...]` -> `precompile/test_modexp`
static string Module(string id)
{
    var match = ModuleRegex.Pattern.Match(id);
    return match.Success ? match.Groups[1].Value : id[..id.IndexOf("::", StringComparison.Ordinal)];
}

static void AppendTable(StringBuilder report, string header, IEnumerable<Row> rows, Func<Row, string> label)
{
    report.AppendLine($"| {header} | Cost | Steps |").AppendLine("| --- | ---: | ---: |");
    foreach (var row in rows)
        report.AppendLine($"| `{label(row)}` | {row.Total:N0} | {row.Steps:N0} |");
}

static void WriteResults(string path, List<Row> rows)
{
    using var stream = File.Create(path);
    using Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true });
    writer.WriteStartArray();
    foreach (var row in rows)
    {
        writer.WriteStartObject();
        writer.WriteString("gas", row.Gas);
        writer.WriteString("id", row.Id);
        writer.WriteNumber("steps", row.Steps);
        writer.WriteNumber("main", row.Main);
        writer.WriteNumber("opcodes", row.Opcodes);
        writer.WriteNumber("precompiles", row.Precompiles);
        writer.WriteNumber("memory", row.Memory);
        writer.WriteNumber("total", row.Total);
        if (row.CostVersion is { } version)
            writer.WriteNumber("cost_version", version);
        writer.WriteEndObject();
    }

    writer.WriteEndArray();
}

record Row(string Gas, string Id, long Steps, long Main, long Opcodes, long Precompiles, long Memory, long Total, int? CostVersion);

record Failure(string Gas, string Id, string Reason);

static partial class ModuleRegex
{
    [GeneratedRegex(@"^tests/benchmark/compute/(.+?)\.py::")]
    public static partial Regex Pattern { get; }
}
