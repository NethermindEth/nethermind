#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:include ../../../scripts/ci/script-process.helpers.cs
using System.Globalization;
using System.Text.Json.Nodes;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var uri = Environment.GetEnvironmentVariable("RECORD_URI")!;
var id = Environment.GetEnvironmentVariable("RECORD_ID")!;
var deadline = DateTimeOffset.UtcNow.AddSeconds(int.Parse(Environment.GetEnvironmentVariable("TIMEOUT")!, CultureInfo.InvariantCulture));
JsonNode? record = null;
var error = "";
while (true)
{
    var result = await ScriptProcess.Run("gcloud", ["storage", "cat", uri], cancellation.Token);
    if (result.Code == 0)
    {
        record = JsonNode.Parse(result.Output);
        break;
    }
    error = result.Error.Trim();
    if (DateTimeOffset.UtcNow >= deadline) break;
    await Task.Delay(TimeSpan.FromSeconds(15), cancellation.Token);
}

if (record is null)
{
    // Reporting must not fail the run: a job cancelled before the broker saw it leaves no record.
    Console.WriteLine($"::warning title=GCP broker::no record for {id} at {uri}: {error}");
    return 0;
}

string Value(string key) => record[key] switch
{
    null => "",
    JsonValue value when value.TryGetValue<string>(out var text) => text,
    var node => node.ToJsonString()
};

Console.WriteLine(record.ToJsonString());
string[] keys = ["terminated_by", "preempted", "preempted_at", "spot_exhausted", "spot_exhausted_at", "model_used"];
File.AppendAllLines(Environment.GetEnvironmentVariable("GITHUB_OUTPUT")!, keys.Select(key => $"{key}={Value(key)}"));
File.AppendAllText(Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")!,
    $"- `{id}` → {Value("model_used")} {Value("machine")} in {Value("zone")}, ended by {Value("terminated_by")}\n");
if (Value("preempted") == "true")
    Console.WriteLine($"::warning title=GCP broker::{id} was preempted — infrastructure reclaim, not a job failure");
if (Value("spot_exhausted") == "true")
    Console.WriteLine($"::warning title=GCP broker::{id} found no Spot capacity — infrastructure event, not a job failure");
if (Value("model_used") == "STANDARD" && Value("model_requested") != "STANDARD")
    Console.WriteLine($"::warning title=GCP broker::{id} fell back to STANDARD (no Spot capacity), billed at on-demand rates");
return 0;
