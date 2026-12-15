#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:include ../../../scripts/ci/script-process.helpers.cs
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var uri = Environment.GetEnvironmentVariable("RECORD_URI")!;
var id = Environment.GetEnvironmentVariable("RECORD_ID")!;
var deadline = DateTimeOffset.UtcNow.AddSeconds(int.Parse(Environment.GetEnvironmentVariable("TIMEOUT")!, CultureInfo.InvariantCulture));
JsonObject record;
var state = "";
while (true)
{
    using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
    call.CancelAfter(TimeSpan.FromSeconds(60));
    (int Code, string Output, string Error) result;
    try { result = await ScriptProcess.Run("gcloud", ["storage", "cat", uri], call.Token); }
    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
    {
        result = (-1, "", "gcloud storage cat did not answer within 60s");
    }
    if (result.Code == 0)
    {
        var parsed = ParseRecord(result.Output);
        if (parsed?["terminated_by"] is not null)
        {
            record = parsed;
            break;
        }
        state = parsed is null ? "the record is not a JSON object" : $"status {parsed["status"]}";
    }
    // The broker writes the record when it creates the job's VM, so a job that is already over and has none never got one.
    else if (result.Error.Contains("matched no objects", StringComparison.Ordinal))
    {
        Console.WriteLine($"::notice title=GCP broker::no record for {id}, so it never got a VM");
        return 0;
    }
    else state = result.Error.Trim();
    if (DateTimeOffset.UtcNow >= deadline)
    {
        // Reporting must not fail the run.
        Console.WriteLine($"::warning title=GCP broker::no finished record for {id} after the wait: {state}");
        return 0;
    }
    await Task.Delay(TimeSpan.FromSeconds(15), cancellation.Token);
}

static JsonObject? ParseRecord(string json)
{
    try { return JsonNode.Parse(json) as JsonObject; }
    catch (JsonException) { return null; }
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
