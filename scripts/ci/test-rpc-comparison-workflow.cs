#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:package YamlDotNet
#:property PublishAot=false
#:include ci-workflow-tests.helpers.cs
using System.Text.Json.Nodes;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Workflow fixtures require Linux Bash.");
using var tests = new RpcScriptTests();
var comparison = new WorkflowTest("rpc-comparison.yml");
var singleNode = new WorkflowTest("run-a-single-node-from-branch.yml");

tests.Case("spawned Nethermind nodes take sync_source, auto by default", () =>
{
    var input = WorkflowTest.Get(WorkflowTest.Get(WorkflowTest.Get(WorkflowTest.Get(comparison.Document, "on"), "workflow_dispatch"), "inputs"), "sync_source");
    var options = ((YamlDotNet.RepresentationModel.YamlSequenceNode)WorkflowTest.Get(input, "options")!).Children.Select(node => node.ToString());
    RpcScriptTests.Assert(WorkflowTest.Text(input, "default") == "auto" && options.SequenceEqual(["auto", "network"]), "sync_source must offer auto (default) and network");
    foreach (var job in new[] { "create_main_node", "create_reference_node" })
        foreach (var source in new[] { "auto", "network" })
        {
            var with = WorkflowTest.Get(comparison.Job(job), "with");
            var json = WorkflowTest.Expand(WorkflowTest.Text(with, "additional_options"), new() { ["inputs.sync_source"] = source, ["toJSON(inputs.ssh_keys)"] = "\"\"" });
            RpcScriptTests.Assert(JsonNode.Parse(json)!["sync_source"]!.ToString() == source, $"{job} must pass sync_source={source} to the node");
        }
});

foreach (var (given, expected) in new[] { ("auto", "auto"), ("network", "network"), (null, "") })
    tests.Case($"run-a-single-node-from-branch forwards sync_source={given ?? "<unset>"}", () =>
    {
        var trigger = WorkflowTest.Get(WorkflowTest.Get(singleNode.Document, "on"), "workflow_dispatch");
        var options = JsonNode.Parse(WorkflowTest.Text(WorkflowTest.Get(WorkflowTest.Get(trigger, "inputs"), "additional_options"), "default"))!.AsObject();
        if (given is null) options.Remove("sync_source"); else options["sync_source"] = given;
        var l2 = WorkflowTest.Text(WorkflowTest.Get(WorkflowTest.Get(trigger, "inputs"), "additional_l2_options"), "default");
        var output = tests.Write($"extract-{given}.out", "");
        var env = tests.Write($"extract-{given}.env", "");
        var result = singleNode.Run(WorkflowTest.Text(singleNode.Step("trigger_node_and_vm_creation", "Extract Variables"), "run"),
            new() { ["GITHUB_OUTPUT"] = output, ["GITHUB_ENV"] = env }, tests.DirectoryPath,
            new() { ["inputs.additional_options"] = options.ToJsonString(), ["inputs.additional_l2_options"] = l2 });
        RpcScriptTests.Assert(result.Code == 0, result.ToString());
        RpcScriptTests.Assert(CiWorkflow.Outputs(output)["sync_source"] == expected, "extracted sync_source differs");
        var dispatch = WorkflowTest.Text(WorkflowTest.Get(singleNode.Step("trigger_node_and_vm_creation", "Trigger Node creation Repo Action"), "with"), "inputs");
        var forwarded = JsonNode.Parse(JsonNode.Parse(WorkflowTest.Expand(dispatch, new() { ["steps.extract_variables.outputs.sync_source"] = expected, ["steps.extract_variables.outputs.NON_VALIDATOR_MODE"] = "true" }))!["additional_options"]!.ToString())!;
        RpcScriptTests.Assert(forwarded["sync_source"]!.ToString() == expected, "dispatched additional_options lose sync_source");
    });

// The fake node serves each stage in turn, and an eth_syncing poll counts every stage as served. Its head is the early
// one (number, and a recent, stale or literal timestamp) until every stage is served and more than earlySyncing polls
// have been answered, then a recent block.
foreach (var (name, stages, earlyNumber, earlyTimestamp, earlySyncing, expected, forbidden) in new[]
{
    ("restored node already at head", "Full, FastBodies", "0x10", "recent", 0, "restored from a snapshot", null),
    ("restored node waiting for blocks", "WaitingForBlock", "0x10", "recent", 0, "restored from a snapshot", null),
    ("stale head keeps waiting for snap sync", "WaitingForBlock;FastHeaders;SnapSync", "0x10", "stale", 0, "SnapSync/StateNodes stage reached", "restored from a snapshot"),
    ("genesis head keeps waiting for snap sync", "WaitingForBlock;SnapSync", "0x0", "recent", 0, "SnapSync/StateNodes stage reached", "restored from a snapshot"),
    ("malformed timestamp keeps waiting for snap sync", "WaitingForBlock;SnapSync", "0x10", "soon", 0, "SnapSync/StateNodes stage reached", "restored from a snapshot"),
    ("snap-syncing node", "FastHeaders;SnapSync", "0x10", "recent", 0, "SnapSync/StateNodes stage reached", null),
    ("eth_syncing check rejects a malformed timestamp", "SnapSync", "0x10", "soon", 1, "unreadable", null),
})
    tests.Case("sync-stage gate: " + name, () =>
    {
        var bin = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, "bin-" + Guid.NewGuid().ToString("N"))).FullName;
        CiWorkflow.Executable(Path.Combine(bin, "sleep"), "exit 0");
        CiWorkflow.Executable(Path.Combine(bin, "curl"), """
            while [ $# -gt 0 ]; do [ "$1" = --data ] && payload=$2; shift; done
            IFS=';' read -ra stages <<< "$FAKE_STAGES"
            calls=$(cat "$FAKE_STATE" 2>/dev/null || echo 0)
            polls=$(cat "$FAKE_STATE.syncing" 2>/dev/null || echo 0)
            case "$payload" in
              *debug_getSyncStage*)
                stage=${stages[$(( calls < ${#stages[@]} ? calls : ${#stages[@]} - 1 ))]}
                echo $(( calls + 1 )) > "$FAKE_STATE"
                printf '{"result":{"currentStage":"%s"}}' "$stage" ;;
              *eth_getBlockByNumber*)
                number=0x10; timestamp=$(printf '0x%x' $(( $(date +%s) - 20 )))
                if [ "$calls" -lt "${#stages[@]}" ] || [ "$polls" -le "$FAKE_EARLY_SYNCING" ]; then
                  number=$FAKE_EARLY_NUMBER
                  case "$FAKE_EARLY_TIMESTAMP" in
                    recent) ;;
                    stale) timestamp=$(printf '0x%x' $(( $(date +%s) - 5000 ))) ;;
                    *) timestamp=$FAKE_EARLY_TIMESTAMP ;;
                  esac
                fi
                printf '{"result":{"number":"%s","timestamp":"%s"}}' "$number" "$timestamp" ;;
              *eth_syncing*) echo 99 > "$FAKE_STATE"; echo $(( polls + 1 )) > "$FAKE_STATE.syncing"; echo '{"result":false}' ;;
            esac
            """);
        var result = comparison.Run(WorkflowTest.Text(comparison.Step("compare", "Wait for the nodes to sync"), "run"), new()
        {
            ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH"),
            ["SPAWN_NM"] = "true", ["NM_URL"] = "http://node:8545", ["SPAWN_GETH"] = "false", ["GETH_URL"] = "", ["REFERENCE_REF"] = "", ["REFERENCE_NM_URL"] = "",
            ["FAKE_STAGES"] = stages, ["FAKE_STATE"] = Path.Combine(bin, "calls"), ["FAKE_EARLY_NUMBER"] = earlyNumber, ["FAKE_EARLY_TIMESTAMP"] = earlyTimestamp,
            ["FAKE_EARLY_SYNCING"] = earlySyncing.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }, tests.DirectoryPath);
        RpcScriptTests.Assert(result.Code == 0 && result.Output.Contains(expected, StringComparison.Ordinal) && result.Output.Contains("reports synced", StringComparison.Ordinal), result.ToString());
        RpcScriptTests.Assert(forbidden is null || !result.Output.Contains(forbidden, StringComparison.Ordinal), result.ToString());
    });

tests.Complete();
