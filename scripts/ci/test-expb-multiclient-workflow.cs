#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:package YamlDotNet
#:include ci-workflow-tests.helpers.cs
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Workflow fixtures require Linux Bash.");
using var tests = new RpcScriptTests();
var workflow = new WorkflowTest("run-expb-reproducible-benchmarks.yml");
string Body(string name) => CiWorkflow.Bodies(workflow, name).Single();
var resolver = Body("Resolve branch and configuration");
var analyzer = Body("Analyze benchmark output");
var text = File.ReadAllText(Path.Combine(workflow.Root, ".github/workflows/run-expb-reproducible-benchmarks.yml"));
const string automated = """[{"id":"fusaka","payload_set":"fusaka","amount":"1000","delay_seconds":"0.05"},{"id":"fusaka-delay1s","payload_set":"fusaka","amount":"100","delay_seconds":"1"}]""";
void Require(bool condition, string message) => RpcScriptTests.Assert(condition, message);
void Contains(string value, params string[] fragments) { foreach (var fragment in fragments) Require(value.Contains(fragment, StringComparison.Ordinal), "missing " + fragment + " in " + value); }
string[] CliTokens(string flags) => flags.Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
int CliFlagCount(string flags, string key) => CliTokens(flags).Count(flag => Regex.IsMatch(flag, $"(?i)^--{Regex.Escape(key)}(?=[=\\s])"));
(int Code, Dictionary<string, string> Values, string Log) Run(string body, Dictionary<string, string> environment, string? directory = null)
{
    var output = tests.Write("outputs", "");
    environment["GITHUB_OUTPUT"] = output;
    var result = CiWorkflow.Run(body, environment, directory ?? workflow.Root);
    return (result.Code, CiWorkflow.Outputs(output), result.Output + result.Error);
}
(int Code, Dictionary<string, string> Values, string Log) Resolve(params (string Key, string Value)[] overrides)
{
    var environment = new Dictionary<string, string>
    {
        ["EVENT_NAME"] = "workflow_dispatch", ["PUSH_BRANCH"] = "feature/test-client", ["DISPATCH_CLIENT"] = "nethermind",
        ["DISPATCH_MEASUREMENT_SOURCE"] = "auto", ["DISPATCH_STATE_LAYOUT"] = "flat", ["DISPATCH_ARCH"] = "amd64",
        ["DISPATCH_PAYLOAD_SET"] = "fusaka", ["DISPATCH_EXPB_REPO"] = "NethermindEth/execution-payloads-benchmarks", ["DISPATCH_EXPB_BRANCH"] = "main",
        ["DISPATCH_DELAY_SECONDS"] = "0", ["DISPATCH_AMOUNT"] = "25", ["DISPATCH_ADDITIONAL_EXTRA_FLAGS"] = "", ["DISPATCH_FLAT_WRITE_BUFFER_FLOOR"] = "off",
        ["DISPATCH_EXPB_ENV"] = "", ["DISPATCH_REBUILD_DOCKER"] = "true", ["DISPATCH_RUN_COUNT"] = "1", ["DISPATCH_DOCKER_IMAGES"] = "vendor/client:latest",
        ["DISPATCH_ENABLE_RETROSPECTIVE"] = "false", ["DISPATCH_RETROSPECTIVE_LAST"] = "100", ["DISPATCH_RETROSPECTIVE_STEP"] = "10",
        ["DISPATCH_DOTTRACE"] = "false", ["DISPATCH_PERF"] = "false", ["DISPATCH_TRACE_BLOCKS"] = "", ["DISPATCH_CLIENT_ENV"] = "", ["DISPATCH_DOCKER_CPU_OVERRIDES"] = "",
        ["DISPATCH_MEASUREMENT_MODE"] = "standard"
    };
    foreach (var (key, value) in overrides) environment[key] = value;
    return Run(resolver, environment);
}
tests.Case("campaign checkpoint selection outputs reach the driver", () =>
{
    var (code, values, log) = Resolve(("DISPATCH_STATE_LAYOUT", "flat"));
    Require(code == 0 && values["state_layout"] == "flat", log);
    var step = text.Split("      - name: Run sequential EXPB campaign\n", StringSplitOptions.None)[1];
    var settings = step[..step.IndexOf("        run: |\n", StringComparison.Ordinal)];
    Contains(Body("Run sequential EXPB campaign"), "dotnet run --file \"${GITHUB_WORKSPACE}/scripts/expb/sequential-driver.cs\"");
    foreach (var (name, output) in new[] { ("STATE_LAYOUT", "state_layout"), ("FLAT_SNAPSHOT_BLOCK_DIR", "flat_snapshot_block_dir") })
        Contains(settings, "          " + name + ": ${{ needs.resolve.outputs." + output + " }}");
});
tests.Case("dispatch input count", () => Require(((YamlMappingNode)WorkflowTest.Get(WorkflowTest.Get(WorkflowTest.Get(workflow.Document, "on"), "workflow_dispatch"), "inputs")!).Children.Count <= 25, "GitHub dispatch input limit exceeded"));
foreach (var (packed, cpu, cpuset, infra) in new[] { ("", "", "", ""), ("cpu=16; cpuset=0-15  infra_cpuset=0-1,8-9", "16", "0-15", "0-1,8-9"), ("CPU=0", "all", "", ""), ("cpuset=ALL", "all", "all", "") })
    tests.Case("CPU override " + packed, () =>
    {
        var result = Resolve(("DISPATCH_DOCKER_CPU_OVERRIDES", packed));
        Require(result.Code == 0, result.Log);
        Require(result.Values["docker_cpu"] == cpu && result.Values["docker_cpuset"] == cpuset && result.Values["docker_infra_cpuset"] == infra, "packed CPU overrides changed");
    });
foreach (var packed in new[] { "cores=4", "cpu=1.5", "cpuset=2-7:10", "cpu=8 cpuset=all" })
    tests.Case("invalid CPU override " + packed, () => { var result = Resolve(("DISPATCH_DOCKER_CPU_OVERRIDES", packed)); Require(result.Code != 0, "accepted malformed overrides"); Contains(result.Log, "docker_cpu_overrides"); });
foreach (var arch in new[] { "amd64", "arm64" })
    tests.Case("reth snapshot " + arch, () =>
    {
        var result = Resolve(("DISPATCH_CLIENT", "reth"), ("DISPATCH_ARCH", arch));
        Require(result.Code == 0, result.Log);
        Require(result.Values["client"] == "reth" && result.Values["measurement_source"] == "engine-api" && result.Values["snapshot_mount_path"] == "/execution-data" && result.Values["rebuild_docker"] == "false", "reference client timing/policy");
        Require(result.Values["client_snapshot_dir"] == (arch == "arm64" ? "/data/reth/reth-25490000" : "/mnt/sda/reth-25490000"), "reference snapshot");
        if (arch == "arm64") Require(result.Values["runner_label"] == "reproducible-benchmarks-arm", "ARM runner");
    });
foreach (var (client, key, value, message) in new[] { ("reth", "DISPATCH_STATE_LAYOUT", "halfpath", "requires state_layout=flat"), ("geth", "DISPATCH_STATE_LAYOUT", "halfpath", "requires state_layout=flat"), ("geth", "DISPATCH_ARCH", "arm64", "client=geth requires arch=amd64"), ("reth", "DISPATCH_PAYLOAD_SET", "realblocks", "payload_set=fusaka only"), ("reth", "DISPATCH_DOCKER_IMAGES", "", "requires explicit docker_images") })
    tests.Case($"reject {client} {key}={value}", () => { var result = Resolve(("DISPATCH_CLIENT", client), (key, value)); Require(result.Code != 0, "unsupported client configuration accepted"); Contains(result.Log, message); });
tests.Case("reject Nethermind halfpath layout", () =>
{
    var result = Resolve(("DISPATCH_STATE_LAYOUT", "halfpath"));
    Require(result.Code != 0, "unsupported state layout accepted");
    Contains(result.Log, "Only the FlatDB state layout is supported.");
});
foreach (var eventName in new[] { "push", "pull_request" })
    tests.Case("automated cells " + eventName, () =>
    {
        var result = Resolve(("EVENT_NAME", eventName), ("PUSH_BRANCH", "master"), ("PR_LABEL", "performance is good"), ("PR_HEAD_BRANCH", "perf/example"), ("PR_HEAD_REPO", "NethermindEth/nethermind"), ("CURRENT_REPO", "NethermindEth/nethermind"));
        Require(result.Code == 0, result.Log);
        Require(!result.Values.ContainsKey("payload_sets") && JsonNode.DeepEquals(JsonNode.Parse(result.Values["cells"]), JsonNode.Parse(automated)), "automated cells differ");
        Require(result.Values["client_env"] == "NETHERMIND_RECEIPTCONFIG_STORETXHASHES=false", "automated Nethermind run did not disable receipt transaction hashes");
        var flags = result.Values["additional_extra_flags"];
        Require(CliFlagCount(flags, "Db.AdditionalRocksDbOptions") == 1 &&
            CliTokens(flags).Contains("--Db.AdditionalRocksDbOptions=ttl=0;periodic_compaction_seconds=0;", StringComparer.Ordinal) &&
            CliTokens(flags).Contains("--FlatDb.PersistenceWriteBufferFloor=67108864", StringComparer.Ordinal) &&
            CliTokens(flags).Contains("--FlatDb.CompactionOffset=0", StringComparer.Ordinal), "automated steady-state run did not use the RocksDB default");
        Require(result.Values["measurement_mode"] == "steady-state", "automated run did not select steady-state measurement");
        if (eventName == "pull_request") Require(result.Values["should_run"] == "true", "performance label ignored");
    });
foreach (var (label, headRepo, expected) in new[]
{
    ("performance is good", "NethermindEth/nethermind", true),
    ("other", "NethermindEth/nethermind", false),
    ("performance is good", "someone-else/nethermind", false)
})
    tests.Case($"PR guard label={label} repo={headRepo}", () =>
    {
        var result = Resolve(("EVENT_NAME", "pull_request"), ("PR_LABEL", label), ("PR_HEAD_BRANCH", "perf/example"),
            ("PR_HEAD_REPO", headRepo), ("CURRENT_REPO", "NethermindEth/nethermind"));
        Require(result.Code == 0 && result.Values["should_run"] == expected.ToString().ToLowerInvariant(), "PR label/fork guard changed");
        if (expected)
        {
            Require(result.Values["measurement_mode"] == "steady-state", "accepted PR did not select steady-state measurement");
            Require(CliFlagCount(result.Values["additional_extra_flags"], "Db.AdditionalRocksDbOptions") == 1, "accepted PR did not use the RocksDB default");
        }
        else Require(CliFlagCount(result.Values["additional_extra_flags"], "Db.AdditionalRocksDbOptions") == 0, "ineligible PR received the RocksDB default");
    });
tests.Case("manual steady-state dispatch is one Nethermind cell", () =>
{
    var result = Resolve(("DISPATCH_MEASUREMENT_MODE", "steady-state"), ("DISPATCH_DOCKER_IMAGES", ""));
    Require(result.Code == 0, result.Log);
    var cells = JsonNode.Parse(result.Values["cells"])!.AsArray();
    Require(result.Values["mode"] == "single" && result.Values["client"] == "nethermind" && result.Values["state_layout"] == "flat" &&
        cells.Count == 1 && cells[0]!["payload_set"]!.ToString() == "fusaka" && result.Values["measurement_source"] == "auto" &&
        result.Values["measurement_mode"] == "steady-state",
        "manual steady-state policy changed");
    Require(result.Values["additional_extra_flags"] == "--Db.AdditionalRocksDbOptions=ttl=0;periodic_compaction_seconds=0;", "manual steady-state run did not use the RocksDB default");
});
tests.Case("manual standard dispatch remains standard", () =>
{
    var result = Resolve(("DISPATCH_MEASUREMENT_MODE", "standard"));
    Require(result.Code == 0 && result.Values["measurement_mode"] == "standard" &&
        !result.Values["additional_extra_flags"].Contains("AdditionalRocksDbOptions", StringComparison.Ordinal), "standard dispatch guard changed");
});
tests.Case("manual compute-warm dispatch leaves the RocksDB default unchanged", () =>
{
    var result = Resolve(("DISPATCH_MEASUREMENT_MODE", "compute-warm"));
    Require(result.Code == 0 && result.Values["measurement_mode"] == "compute-warm" &&
        !result.Values["additional_extra_flags"].Contains("AdditionalRocksDbOptions", StringComparison.Ordinal), "compute-warm dispatch changed the RocksDB options");
});
foreach (var (extraFlags, expectedDefault) in new[]
{
    ("--Db.AdditionalRocksDbOptions=ttl=1;periodic_compaction_seconds=2", false),
    ("--db-additionalrocksdboptions=ttl=1;periodic_compaction_seconds=2", false),
    ("--Db.AdditionalRocksDbOptions:ttl=1;periodic_compaction_seconds=2", false),
    ("--db-additionalrocksdboptions:ttl=1;periodic_compaction_seconds=2", false),
    ("--db.additionalrocksdboptions ttl=1;periodic_compaction_seconds=2", true),
    ("--DB.ADDITIONALROCKSDBOPTIONS=custom\n--Other.Flag=value", true),
    ("--Init.LogFileName=\"benchmark --Db.AdditionalRocksDbOptions=custom\"", true),
    ("--Other.Flag=one, --Db.AdditionalRocksDbOptions custom", false)
})
    tests.Case("steady-state RocksDB CLI override " + extraFlags, () =>
    {
        var result = Resolve(("DISPATCH_MEASUREMENT_MODE", "steady-state"), ("DISPATCH_DOCKER_IMAGES", ""),
            ("DISPATCH_ADDITIONAL_EXTRA_FLAGS", extraFlags));
        Require(result.Code == 0, result.Log);
        var flags = result.Values["additional_extra_flags"];
        Require(flags.Contains(extraFlags, StringComparison.Ordinal) || extraFlags.Contains('\n') && flags.Contains("--Other.Flag=value", StringComparison.Ordinal), "explicit CLI flags changed");
        Require(CliTokens(flags).Count(flag => flag == "--Db.AdditionalRocksDbOptions=ttl=0;periodic_compaction_seconds=0;") == (expectedDefault ? 1 : 0), "steady-state RocksDB options were duplicated or missing");
    });
foreach (var (clientEnv, expectedDefault) in new[]
{
    ("NETHERMIND_DBCONFIG_ADDITIONALROCKSDBOPTIONS=ttl=1;periodic_compaction_seconds=2", false),
    ("nethermind_dbconfig_additionalrocksdboptions=ttl=1;periodic_compaction_seconds=2", true),
    ("NETHERMIND_DBCONFIG_ADDITIONALROCKSDBOPTIONS =ttl=1;periodic_compaction_seconds=2", true)
})
    tests.Case("steady-state client environment " + clientEnv, () =>
    {
        var result = Resolve(("DISPATCH_MEASUREMENT_MODE", "steady-state"), ("DISPATCH_DOCKER_IMAGES", ""), ("DISPATCH_CLIENT_ENV", clientEnv));
        Require(result.Code == 0, result.Log);
        Require(CliTokens(result.Values["additional_extra_flags"]).Contains("--Db.AdditionalRocksDbOptions=ttl=0;periodic_compaction_seconds=0;", StringComparer.Ordinal) == expectedDefault,
            "client environment changed the default decision");
        Contains(result.Values["client_env"], clientEnv);
    });
tests.Case("steady-state RocksDB default is independent of the write-buffer floor", () =>
{
    var result = Resolve(("DISPATCH_MEASUREMENT_MODE", "steady-state"), ("DISPATCH_DOCKER_IMAGES", ""), ("DISPATCH_FLAT_WRITE_BUFFER_FLOOR", "67108864"));
    Require(result.Code == 0, result.Log);
    var flags = result.Values["additional_extra_flags"];
    Require(CliFlagCount(flags, "Db.AdditionalRocksDbOptions") == 1, "RocksDB default was duplicated with the write-buffer floor");
    Contains(flags, "FlatDb.PersistenceWriteBufferFloor=67108864", "Db.AdditionalRocksDbOptions=ttl=0;periodic_compaction_seconds=0;");
});
foreach (var (key, value, message) in new[]
{
    ("DISPATCH_CLIENT", "reth", "requires client=nethermind"),
    ("DISPATCH_STATE_LAYOUT", "halfpath", "requires client=nethermind"),
    ("DISPATCH_PAYLOAD_SET", "realblocks", "requires client=nethermind"),
    ("DISPATCH_MEASUREMENT_SOURCE", "engine-api", "requires client=nethermind"),
    ("DISPATCH_DOCKER_IMAGES", "vendor/client:latest", "cannot be combined with docker_images"),
    ("DISPATCH_ENABLE_RETROSPECTIVE", "true", "cannot be combined with docker_images"),
    ("DISPATCH_EXPB_ENV", "EXPB_SKIP_OVERRIDE=1", "cannot be combined with"),
    ("DISPATCH_EXPB_ENV", "EXPB_WARMUP_OVERRIDE=11", "cannot be combined with"),
    ("DISPATCH_EXPB_ENV", "EXPB_EVM_WARMUP=1", "cannot be combined with"),
    ("DISPATCH_EXPB_ENV", "EXPB_SKIP_OVERRIDE=1,EXPB_WARMUP_OVERRIDE=11", "cannot be combined with"),
    ("DISPATCH_EXPB_ENV", "MEASUREMENT_MODE=compute-warm", "MEASUREMENT_MODE"),
    ("DISPATCH_EXPB_ENV", "measurement_source=auto", "MEASUREMENT_SOURCE"),
    ("DISPATCH_EXPB_ENV", " UNRELATED=one\nOTHER=two, mEaSuReMeNt_MoDe=compute-warm ", "MEASUREMENT_MODE")
})
    tests.Case($"manual steady-state rejects {key}", () =>
    {
        var images = key == "DISPATCH_CLIENT" ? "vendor/reth:latest" : "";
        var result = Resolve(("DISPATCH_MEASUREMENT_MODE", "steady-state"), ("DISPATCH_DOCKER_IMAGES", images), (key, value));
        Require(result.Code != 0, "steady-state conflict accepted");
        Contains(result.Log, message);
    });
foreach (var (payload, delay, amount, expectedAmount) in new[] { ("fusaka", "1", "25", "25"), ("fusaka", "0.25", "25", "25"), ("superblocks", "0", "", "100") })
    tests.Case($"dispatch cell {payload} delay={delay}", () =>
    {
        var result = Resolve(("DISPATCH_PAYLOAD_SET", payload), ("DISPATCH_DELAY_SECONDS", delay), ("DISPATCH_AMOUNT", amount), ("DISPATCH_DOCKER_IMAGES", ""));
        Require(result.Code == 0, result.Log);
        var cells = JsonNode.Parse(result.Values["cells"])!.AsArray();
        Require(cells.Count == 1 && cells[0]!["id"]!.ToString() == payload && cells[0]!["payload_set"]!.ToString() == payload && cells[0]!["delay_seconds"]!.ToString() == delay && cells[0]!["amount"]!.ToString() == expectedAmount, "dispatch cell changed");
    });
foreach (var (key, value) in new[] { ("DELAY_SECONDS", "1s"), ("DELAY_SECONDS", "-1"), ("DELAY_SECONDS", "1x5"), ("AMOUNT", "10\"0"), ("AMOUNT", "abc"), ("AMOUNT", "0") })
    tests.Case($"invalid {key}={value}", () =>
    {
        var result = Resolve(("DISPATCH_" + key, value));
        Require(result.Code != 0 && !result.Values.ContainsKey("cells"), "invalid numeric input produced cells");
        Contains(result.Log, key == "AMOUNT" ? "amount must be a positive whole number of payloads" : "delay_seconds must be a non-negative number of seconds");
    });
tests.Case("cell-specific cache keys", () =>
{
    Require(!text.Contains("matrix.payload_set", StringComparison.Ordinal), "old matrix field");
    Contains(text, "cell: ${{ fromJson(needs.resolve.outputs.cells) }}", "Restore master metrics (fusaka)", "Restore master metrics (fusaka-delay1s)");
    var keys = MetricsCacheRegex().Matches(text);
    Require(keys.Count > 0 && keys.All(key => key.Value.Contains("-run-", StringComparison.Ordinal)), "baseline restore prefix can collide");
});
foreach (var (floor, extra, expected) in new[] { ("67108864", "", "FlatDb.CompactionOffset=0"), ("67108864", "--FlatDb.CompactionOffset=5", "FlatDb.CompactionOffset=5"), ("off", "", "") })
    tests.Case("nethermind floor and offset " + floor + extra, () =>
    {
        var result = Resolve(("DISPATCH_FLAT_WRITE_BUFFER_FLOOR", floor), ("DISPATCH_ADDITIONAL_EXTRA_FLAGS", extra));
        Require(result.Code == 0, result.Log);
        Require(result.Values["client"] == "nethermind" && result.Values["measurement_source"] == "auto" && result.Values["client_snapshot_dir"] == "" && result.Values["snapshot_mount_path"] == "", "default timing/snapshot changed");
        var flags = result.Values["additional_extra_flags"];
        Require(CompactionOffsetRegex().Matches(flags).Count == (expected.Length == 0 ? 0 : 1), "caller offset duplicated or floor-off altered");
        if (expected.Length > 0) Contains(flags, expected, "FlatDb.PersistenceWriteBufferFloor=67108864");
    });
foreach (var (clientEnv, extraFlags, expected) in new[]
{
    ("", "", "NETHERMIND_RECEIPTCONFIG_STORETXHASHES=false"),
    ("DOTNET_GCgen0size=0x20000000", "", "DOTNET_GCgen0size=0x20000000, NETHERMIND_RECEIPTCONFIG_STORETXHASHES=false"),
    ("NETHERMIND_RECEIPTCONFIG_STORETXHASHES=true", "", "NETHERMIND_RECEIPTCONFIG_STORETXHASHES=true"),
    ("", "--Receipt.StoreTxHashes=true", "NETHERMIND_RECEIPTCONFIG_STORETXHASHES=false")
})
    tests.Case("receipt transaction hashes " + (clientEnv.Length > 0 ? "explicit env" : extraFlags.Length > 0 ? "explicit CLI" : "default"), () =>
    {
        var result = Resolve(("DISPATCH_CLIENT_ENV", clientEnv), ("DISPATCH_ADDITIONAL_EXTRA_FLAGS", extraFlags));
        Require(result.Code == 0, result.Log);
        Require(result.Values["client_env"] == expected, "receipt transaction hash default or override changed");
    });
tests.Case("receipt transaction hashes in unrelated CLI value keep default", () =>
{
    const string extraFlags = "--Init.LogFileName=\"benchmark --Receipt.StoreTxHashes=true\"";
    var result = Resolve(("DISPATCH_ADDITIONAL_EXTRA_FLAGS", extraFlags));
    Require(result.Code == 0, result.Log);
    Require(result.Values["additional_extra_flags"] == extraFlags, "unrelated CLI value changed");
    Require(result.Values["client_env"] == "NETHERMIND_RECEIPTCONFIG_STORETXHASHES=false", "receipt transaction hash default was suppressed by unrelated CLI value");
});
tests.Case("receipt transaction hashes are Nethermind-only", () =>
{
    var result = Resolve(("DISPATCH_CLIENT", "reth"), ("DISPATCH_CLIENT_ENV", ""), ("DISPATCH_DOCKER_IMAGES", "vendor/reth:latest"));
    Require(result.Code == 0, result.Log);
    Require(result.Values["client_env"] == "" && !result.Values["additional_extra_flags"].Contains("AdditionalRocksDbOptions", StringComparison.Ordinal), "reference client received Nethermind defaults");
});
tests.Case("receipt transaction hashes dispatch single", () =>
{
    var result = Resolve(("DISPATCH_DOCKER_IMAGES", ""));
    Require(result.Code == 0, result.Log);
    Require(result.Values["mode"] == "single" && result.Values["client_env"] == "NETHERMIND_RECEIPTCONFIG_STORETXHASHES=false", "single-image dispatch did not disable receipt transaction hashes");
});
foreach (var images in new[] { " , , ", "a/x:latest,b/x:latest,a/x:latest" })
    tests.Case("image matrix " + images, () =>
    {
        var result = Run(Body("Resolve Docker images"), new() { ["DOCKER_IMAGES"] = images, ["LAST"] = "100", ["STEP"] = "10", ["RUN_COUNT"] = "1" });
        if (images.Trim().StartsWith(',')) { Require(result.Code != 0 && !result.Values.ContainsKey("images"), "empty images accepted"); Contains(result.Log, "must contain at least one non-empty image reference"); return; }
        Require(result.Code == 0, result.Log);
        var rows = JsonNode.Parse(result.Values["images"])!.AsArray();
        Require(rows.Select(row => row!["image"]!.ToString()).SequenceEqual(images.Split(',')) && rows.All(row => row!["tag"]!.ToString() == "latest"), "full image references lost");
        var ids = rows.Select(row => row!["id"]!.ToString()).ToArray();
        Require(ids.Distinct().Count() == 3 && ids.Select((id, index) => ImageIdRegex().IsMatch(id) && id.StartsWith($"image-{index + 1}-", StringComparison.Ordinal)).All(valid => valid), "duplicate tags share ids");
    });
var installers = CiWorkflow.Bodies(workflow, "Install or upgrade expb").Concat(CiWorkflow.Bodies(workflow, "Install or upgrade expb and yq")).ToArray();
Require(installers.Length == 2, "both EXPB install paths required");
foreach (var (installer, index) in installers.Select((body, index) => (body, index)))
    foreach (var failure in new[] { false, true })
        foreach (var startupBlock in index == 0 ? new[] { "", "25490000" } : new[] { "" })
            tests.Case($"capability probe installer={index} failure={failure} checkpoint={startupBlock}", () =>
            {
                var mock = Path.Combine(tests.DirectoryPath, "expb-mock");
                var observed = Path.Combine(tests.DirectoryPath, "args");
                CiWorkflow.Executable(mock, "printf '%s\\n' \"$@\" > \"$MOCK_ARGS\"\n[[ $MOCK_FAIL_HELP != true ]] || { echo 'No such option: --no-client-metrics' >&2; exit 2; }");
                var probe = installer[installer.IndexOf("requested_flags=()", StringComparison.Ordinal)..installer.IndexOf("echo \"$(uv tool dir --bin)\" >> \"${GITHUB_PATH}\"", StringComparison.Ordinal)];
                var result = Run("expb_bin=\"${MOCK_EXPB}\"\nexpb_source=mock-source\n" + probe, new() { ["PERF"] = "true", ["MEASUREMENT_SOURCE"] = "engine-api", ["STARTUP_BLOCK"] = startupBlock, ["MOCK_EXPB"] = mock, ["MOCK_ARGS"] = observed, ["MOCK_FAIL_HELP"] = failure.ToString().ToLowerInvariant() });
                var expected = startupBlock.Length == 0
                    ? new[] { "execute-scenarios", "--perf", "--no-client-metrics", "--help" }
                    : new[] { "execute-scenarios", "--perf", "--no-client-metrics", "--startup-block", startupBlock, "--help" };
                Require((result.Code != 0) == failure && File.ReadAllLines(observed).SequenceEqual(expected), "capability probe arguments/status changed");
                if (failure) Contains(result.Log, "Installed expb from mock-source does not support requested capability flag(s):", "--no-client-metrics");
            });
tests.Case("PR comment compares each cell with its own baseline", () =>
{
    var metrics = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, "metrics"));
    var cache = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, "cache"));
    foreach (var (cell, average) in new[] { ("fusaka", "40.0"), ("fusaka-delay1s", "30.0") })
    {
        var directory = Directory.CreateDirectory(Path.Combine(metrics.FullName, $"expb-single-metrics-{cell}-run1"));
        File.WriteAllText(Path.Combine(directory.FullName, "expb-metrics.env"), $"SOURCE=k6\nAVG={average}\nMEDIAN={average}\nP95={average}\n");
    }
    var baseline = Directory.CreateDirectory(Path.Combine(cache.FullName, "expb-master-metrics-cache-fusaka-delay1s"));
    File.WriteAllText(Path.Combine(baseline.FullName, "master-metrics.env"), "SOURCE=k6\nAVG=33.0\nMEDIAN=33.0\nP95=33.0\n");
    var result = Run(Body("Build PR comparison comment"), new() { ["METRICS_DIR"] = metrics.FullName, ["MASTER_CACHE_ROOT"] = cache.FullName,
        ["CELLS"] = automated, ["STATE_LAYOUT"] = "flat", ["CLEAN_BRANCH"] = "perf-example", ["IMAGE"] = "nethermindeth/nethermind:perf-example",
        ["BENCHMARK_RESULT"] = "success", ["IMAGE_REVISION"] = new string('a', 40), ["RUN_URL"] = "https://example.invalid/run", ["CLIENT"] = "nethermind", ["MEASUREMENT_MODE"] = "steady-state", ["RUNNER_TEMP"] = tests.DirectoryPath });
    Require(result.Code == 0, result.Log);
    var comment = result.Values["body"];
    Contains(comment, "#### fusaka: 1000 scored payloads + 1 final probe, 0.05 s delay", "#### fusaka: 100 scored payloads + 1 final probe, 1 s delay", "Steady-state scores each cell's configured payload count after 300 native warmup requests paced at 50 ms", "Steady-state defaults to `--Db.AdditionalRocksDbOptions=ttl=0;periodic_compaction_seconds=0;`. Normal compactions remain active.", "Warmed sync/catch-up at zero delay is a manual steady-state workflow dispatch with `measurement_mode=steady-state` and `delay_seconds=0`", "nethermind-flat-fusaka-perf-example-delay0.05s", "nethermind-flat-fusaka-perf-example-delay1s", "No cached master baseline for `fusaka`.", "| Avg | 33.0 | 30.0 | -9% |", "P95");
    Require(!comment.Contains("No cached master baseline for `fusaka-delay1s`.", StringComparison.Ordinal), "wrong missing-baseline cell");
});
foreach (var (rows, source, amount, feed, expectedCode, expectedMessage) in new[]
{
    (3, "engine-api", "3", -1, 0, ""), (2, "engine-api", "3", -1, 1, "refusing an incomplete benchmark"),
    (2, "auto", "3", -1, 1, "refusing an incomplete benchmark"), (3, "auto", "3", 3, 0, ""), (3, "auto", "3", 2, 0, ""), (3, "auto", "3", 1, 0, ""),
    (2, "engine-api", "", -1, 1, "benchmark completeness cannot be checked"), (2, "engine-api", "all", -1, 1, "benchmark completeness cannot be checked"),
    (0, "engine-api", "3", -1, 1, "Could not extract any processing_ms data")
})
    tests.Case($"analyze rows={rows} source={source} amount={amount} feed={feed}", () =>
    {
        var directory = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, Guid.NewGuid().ToString("N")));
        var log = string.Concat(Enumerable.Range(0, Math.Max(0, feed)).Select(index => $"[payload-server] client_metric block_number={100 + index} processing_ms=20\n"))
            + string.Concat(Enumerable.Range(1, rows).Select(index => $"| {index} | 30000000 | {20 + index}.0 |\n"));
        var logPath = Path.Combine(directory.FullName, "run.log");
        File.WriteAllText(logPath, log.Length > 0 ? log : "nothing parseable here\n");
        var result = Run("set +e\n" + analyzer, new() { ["RAW_RUN_LOG"] = logPath, ["RUNNER_TEMP"] = directory.FullName, ["TAG"] = "latest-0", ["RUN"] = "1",
            ["RUN_OUTCOME"] = "success", ["MEASUREMENT_SOURCE"] = source, ["MEASUREMENT_MODE"] = "standard", ["EXPECTED_AMOUNT"] = amount, ["GITHUB_STEP_SUMMARY"] = Path.Combine(directory.FullName, "summary"), ["LC_ALL"] = "C.UTF-8" });
        Require((result.Code == 0) == (expectedCode == 0), result.Log);
        if (expectedMessage.Length > 0) Contains(result.Log, expectedMessage);
        var metricPath = Path.Combine(directory.FullName, "expb-metrics.env");
        var metrics = File.Exists(metricPath) ? File.ReadAllText(metricPath) : "";
        if (expectedCode != 0) Require(metrics.Length == 0, "invalid run produced metrics");
        if (feed >= 0)
        {
            Contains(metrics, "SOURCE=sse", "TTFB_MGAS_S=");
            Require(("\n" + metrics).Contains("\nMGAS_S=", StringComparison.Ordinal) == (feed >= 2) && metrics.Contains("OUTSIDE_AVG=", StringComparison.Ordinal) == (feed >= 2), "incomplete feed paired with k6");
        }
    });
foreach (var (client, child, expected) in new[] { ("reth", "absent", "does not exist on this runner"), ("reth", "", "does not contain the db directory"), ("geth", "", "does not contain chaindata contents"), ("geth", "db", "does not contain chaindata contents"), ("reth", "db", ""), ("geth", "chaindata", "") })
    tests.Case($"snapshot preflight {client}/{child}", () =>
    {
        var directory = Path.Combine(tests.DirectoryPath, Guid.NewGuid().ToString("N"));
        if (child != "absent") Directory.CreateDirectory(Path.Combine(directory, child));
        if (child.Length > 0 && child != "absent") File.WriteAllText(Path.Combine(directory, "_snapshot_metadata.json"), "{\"head\":25490000}");
        var result = Run(Body("Verify client snapshot and provenance"), new() { ["CLIENT"] = client, ["SNAPSHOT_SOURCE"] = child == "absent" ? "" : directory, ["SNAPSHOT_MOUNT_PATH"] = "/snapshot" });
        Require((result.Code == 0) == (expected.Length == 0), result.Log);
        if (expected.Length > 0) Contains(result.Log, expected);
        else Contains(result.Log, "Snapshot provenance: client=" + client, "_snapshot_metadata.json");
    });
var yq = Environment.GetEnvironmentVariable("YQ") ?? CiWorkflow.Run("command -v yq", [], workflow.Root).Output.Trim();
if (yq.Length == 0) Console.WriteLine("SKIP resource rendering: Mike Farah yq is unavailable (set YQ).");
else foreach (var (cpu, cpuset, infra, expectedCpuSet, expectedInfra) in new[] { ("", "", "", "2,3,4,5,10,11,12,13", "0-1,8-9"), ("12", "0-15", "0-1", "0,1,2,3,4,5,8,9,10,11,12,13", "0-1"), ("all", "all", "all", "", ""), ("all", "", "", "2-7,10-15", "0-1,8-9") })
    tests.Case($"render resource overrides {cpu}/{cpuset}/{infra}", () =>
    {
        var directory = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, Guid.NewGuid().ToString("N")));
        var topology = Path.Combine(directory.FullName, "cpu");
        for (var index = 0; index < 16; index++)
        {
            var core = Directory.CreateDirectory(Path.Combine(topology, $"cpu{index}/topology"));
            File.WriteAllText(Path.Combine(core.FullName, "thread_siblings_list"), $"{index % 8},{index % 8 + 8}\n");
        }
        const string original = "resources:\n  cpu: 8\n  cpuset: \"2-7,10-15\"\n  infra_cpuset: \"0-1,8-9\"\n  mem: 64g\nscenarios:\n  nethermind:\n    amount: 10\n";
        var source = Path.Combine(directory.FullName, "source.yaml");
        var rendered = Path.Combine(directory.FullName, "rendered.yaml");
        File.WriteAllText(source, original);
        var render = Body("Render benchmark config");
        var result = Run(render[render.IndexOf("sed \\", StringComparison.Ordinal)..render.IndexOf("scenario_key=\"${SCENARIO_NAME}\"", StringComparison.Ordinal)],
            new() { ["YQ"] = yq, ["SOURCE_CONFIG_FILE"] = source, ["RENDERED_CONFIG_FILE"] = rendered, ["DOCKER_TAG"] = "test", ["DELAY_SECONDS"] = "0", ["AMOUNT"] = "10",
                ["EXPB_DATA_DIR"] = "/data/expb-data", ["FLAT_SNAPSHOT_DIR"] = "/data/snapshot", ["FLAT_SNAPSHOT_BLOCK_DIR"] = "/data/snapshot-block", ["SCENARIO_NAME"] = "test",
                ["CPU_TOPOLOGY_DIR"] = topology, ["DOCKER_CPU"] = cpu, ["DOCKER_CPUSET"] = cpuset, ["DOCKER_INFRA_CPUSET"] = infra });
        Require(result.Code == 0 && File.ReadAllText(source) == original, result.Log);
        var parsed = CiWorkflow.Run(CiWorkflow.Quote(yq) + " -o=json .resources " + CiWorkflow.Quote(rendered), [], workflow.Root);
        Require(parsed.Code == 0, parsed.Error);
        var resources = JsonNode.Parse(parsed.Output)!;
        Require(resources["cpu"]!.GetValue<int>() == 0 && resources["mem"]!.ToString() == "64g" && (resources["cpuset"]?.ToString() ?? "") == expectedCpuSet && (resources["infra_cpuset"]?.ToString() ?? "") == expectedInfra, "resource limits differ");
    });
if (yq.Length > 0)
    foreach (var (name, delayProperty, delay, expectedCode) in new[]
    {
        ("numeric zero", "delay", "0", 0), ("decimal delay", "delay", "0.05", 0), ("one second", "delay", "1", 0),
        ("delay_seconds without delay", "delay_seconds", "0.05", 1)
    })
        tests.Case($"steady-state render {name}", () =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, Guid.NewGuid().ToString("N")));
            var original = $"scenarios:\n  test:\n    amount: 11\n    warmup: 11\n    warmup_delay: 0\n    skip: 0\n    {delayProperty}: {delay}\n";
            var source = Path.Combine(directory.FullName, "source.yaml");
            var rendered = Path.Combine(directory.FullName, "rendered.yaml");
            File.WriteAllText(source, original);
            var render = Body("Render benchmark config");
            Contains(render, "echo \"steady_state_first_request_id=${steady_state_first_request_id}\"", "echo \"steady_state_sse_first_block=${steady_state_sse_first_block}\"");
            var start = render.IndexOf("scored_amount=\"\"", StringComparison.Ordinal);
            var end = render.IndexOf("# Append extra flags using yq", start, StringComparison.Ordinal);
            Require(start >= 0 && end > start, "steady-state render block disappeared");
            var block = render[start..end];
            var result = Run($"scenario_key=test\ncp \"${{SOURCE_CONFIG_FILE}}\" \"${{RENDERED_CONFIG_FILE}}\"\n{block}", new()
            {
                ["YQ"] = yq, ["SOURCE_CONFIG_FILE"] = source, ["RENDERED_CONFIG_FILE"] = rendered,
                ["MEASUREMENT_MODE"] = "steady-state", ["SCENARIO_NAME"] = "test", ["AMOUNT"] = "11", ["DELAY_SECONDS"] = delay
            });
            Require((result.Code == 0) == (expectedCode == 0), result.Log);
            Require(File.ReadAllText(source) == original, "steady-state render modified the source fixture");
            if (expectedCode != 0)
            {
                Contains(result.Log, "steady-state rendered delay must equal numeric matrix delay");
                return;
            }
            var parsed = CiWorkflow.Run(CiWorkflow.Quote(yq) + " -o=json '.scenarios.test' " + CiWorkflow.Quote(rendered), [], workflow.Root);
            Require(parsed.Code == 0, parsed.Error);
            var scenario = JsonNode.Parse(parsed.Output)!;
            Require(scenario["amount"]!.GetValue<int>() == 12 && scenario["warmup"]!.GetValue<int>() == 311 &&
                scenario["warmup_delay"]!.GetValue<double>() == 0.05 && scenario["delay"]!.ToString() == delay,
                "steady-state render did not preserve the fixture delay or add 300 warmup requests");
            Contains(result.Log, "steady-state prelude: warmup=311 (added 300), warmup_delay=0.05, amount=12, scored=11");
        });
(int Code, Dictionary<string, string> Values, string Log, string Metrics) Analyze(string contents, params (string Key, string Value)[] overrides)
{
    var directory = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, Guid.NewGuid().ToString("N"))).FullName;
    var logPath = Path.Combine(directory, "run.log");
    File.WriteAllText(logPath, contents);
    var environment = new Dictionary<string, string>()
    {
        ["RAW_RUN_LOG"] = logPath, ["RUNNER_TEMP"] = directory, ["TAG"] = "latest-0", ["RUN"] = "1",
        ["RUN_OUTCOME"] = "success", ["MEASUREMENT_SOURCE"] = "engine-api", ["MEASUREMENT_MODE"] = "standard",
        ["EXPECTED_AMOUNT"] = "3", ["GITHUB_STEP_SUMMARY"] = Path.Combine(directory, "summary"), ["LC_ALL"] = "C.UTF-8"
    };
    foreach (var (key, value) in overrides) environment[key] = value;
    var (code, values, log) = Run("set +e\n" + analyzer, environment);
    var metrics = Path.Combine(directory, "expb-metrics.env");
    return (code, values, log, File.Exists(metrics) ? File.ReadAllText(metrics) : "");
}
string K6Window(int firstId, params (string Gas, string Time)[] rows) => string.Concat(rows.Select((row, index) => $"| {firstId + index} | {row.Gas} | {row.Time} |\n"));
string K6Rows(params (int Id, string Gas, string Time)[] rows) => string.Concat(rows.Select(row => $"| {row.Id} | {row.Gas} | {row.Time} |\n"));
string SseWindow(int firstBlock, params string[] times) => string.Concat(times.Select((time, index) => $"[payload-server] client_metric block_number={firstBlock + index} processing_ms={time}\n"));
string SseRows(params (int Block, string Time)[] rows) => string.Concat(rows.Select(row => $"[payload-server] client_metric block_number={row.Block} processing_ms={row.Time}\n"));
(int Code, Dictionary<string, string> Values, string Log, string Metrics) AnalyzeSteady(string k6, string sse, int scoredAmount = 3, int firstRequestId = 311, int firstSseBlock = 25490301)
    => Analyze(sse + k6, ("MEASUREMENT_MODE", "steady-state"), ("EXPECTED_AMOUNT", (scoredAmount + 1).ToString()),
        ("SCORED_AMOUNT", scoredAmount.ToString()), ("STEADY_STATE_FIRST_REQUEST_ID", firstRequestId.ToString()),
        ("STEADY_STATE_SSE_FIRST_BLOCK", firstSseBlock.ToString()), ("MEASUREMENT_SOURCE", "auto"));
tests.Case("steady-state analyzer scores one exact k6/SSE window", () =>
{
    var k6 = K6Window(311, ("1000000", "20"), ("1000000", "21"), ("1000000", "22"), ("100000000", "9999"));
    var sse = SseWindow(25490301, "10", "10", "10");
    var result = AnalyzeSteady(k6, sse);
    Require(result.Code == 0, result.Log);
    Contains(result.Log, "3 scored k6/SSE rows", "one excluded final probe");
    Contains(result.Metrics, "SOURCE=sse", "COUNT=3", "P95=10", "TTFB_COUNT=3", "TTFB_P95=22", "OUTSIDE_COUNT=3", "OUTSIDE_MAX=12.00");
    Require(!result.Metrics.Contains("9999", StringComparison.Ordinal), "trailing probe leaked into scored metrics");
    Contains(result.Metrics, "MGAS_S=100.00", "TTFB_MGAS_S=47.62");
});
tests.Case("steady-state accepts one trailing SSE flush sample", () =>
{
    var result = AnalyzeSteady(K6Window(311, ("30000000", "20"), ("30000000", "21"), ("30000000", "22"), ("30000000", "23")),
        SseWindow(25490301, "10", "11", "12", "9999"));
    Require(result.Code == 0, result.Log);
    Contains(result.Metrics, "COUNT=3", "TTFB_COUNT=3", "OUTSIDE_COUNT=3");
    Require(!result.Metrics.Contains("9999", StringComparison.Ordinal), "trailing SSE flush sample leaked into scored metrics");
});
var validSteadyK6 = K6Window(311, ("30000000", "20"), ("30000000", "21"), ("30000000", "22"), ("30000000", "23"));
var validSteadySse = SseWindow(25490301, "10", "11", "12");
foreach (var (name, k6, sse) in new[]
{
    ("missing k6 row", K6Window(311, ("30000000", "20"), ("30000000", "21"), ("30000000", "22")), validSteadySse),
    ("k6 mismatched id", K6Rows((311, "30000000", "20"), (312, "30000000", "21"), (999, "30000000", "22"), (314, "30000000", "23")), validSteadySse),
    ("k6 reordered ids", K6Rows((311, "30000000", "20"), (313, "30000000", "21"), (312, "30000000", "22"), (314, "30000000", "23")), validSteadySse),
    ("k6 gap", K6Rows((311, "30000000", "20"), (312, "30000000", "21"), (314, "30000000", "22"), (315, "30000000", "23")), validSteadySse),
    ("k6 duplicated id", K6Rows((311, "30000000", "20"), (312, "30000000", "21"), (312, "30000000", "22"), (313, "30000000", "23")), validSteadySse),
    ("k6 off-by-one", K6Window(310, ("30000000", "20"), ("30000000", "21"), ("30000000", "22"), ("30000000", "23")), validSteadySse),
    ("missing SSE row", validSteadyK6, SseWindow(25490301, "10", "11")),
    ("SSE mismatched block", validSteadyK6, SseRows((25490301, "10"), (25490402, "11"), (25490303, "12"))),
    ("SSE reordered blocks", validSteadyK6, SseRows((25490301, "10"), (25490303, "11"), (25490302, "12"))),
    ("SSE gap", validSteadyK6, SseRows((25490301, "10"), (25490303, "11"), (25490304, "12"))),
    ("SSE duplicated block", validSteadyK6, SseRows((25490301, "10"), (25490301, "11"), (25490302, "12"))),
    ("SSE off-by-one", validSteadyK6, SseWindow(25490300, "10", "11", "12")),
    ("SSE extra trailing rows", validSteadyK6, SseWindow(25490301, "10", "11", "12", "9999", "9998")),
    ("SSE absent no fallback", validSteadyK6, "")
})
    tests.Case("steady-state rejects " + name, () =>
    {
        var result = AnalyzeSteady(k6, sse);
        Require(result.Code != 0 && result.Metrics.Length == 0, "invalid steady-state window was accepted or published metrics");
        Contains(result.Log, "steady-state");
    });
string Table(int rows) => string.Concat(Enumerable.Range(1, rows).Select(index => $"| {index} | 30000000 | {20 + index}.0 |\n"));
foreach (var source in new[] { "auto", "engine-api" })
    foreach (var (rows, valid) in new[] { (Table(3), true), (Table(2), false), (Table(2) + Table(1), false) })
        tests.Case($"delivery completeness source={source} rows={rows.Replace('\n', ' ')}", () =>
        {
            var (code, _, log, metrics) = Analyze(rows, ("MEASUREMENT_SOURCE", source));
            Require((code == 0) == valid, log);
            if (!valid) { Contains(log, "refusing an incomplete benchmark"); Require(metrics.Length == 0, "invalid delivery produced metrics"); }
        });
foreach (var (outcome, diagnostic) in new[]
{
    ("failure", ""), ("cancelled", ""), ("skipped", ""), ("success", "payload status SYNCING"), ("success", "payload status ACCEPTED"),
    ("success", "payload status INVALID"), ("success", "payload status missing"), ("success", "JSON-RPC error"), ("success", "HTTP status 500")
})
    foreach (var kind in new[] { "newPayload", "forkchoiceUpdated" })
        tests.Case($"invalid run outcome={outcome} kind={kind} diagnostic={diagnostic}", () =>
        {
            var line = diagnostic.Length == 0 ? "" : $"time=\"2026-10-26\" level=error msg=\"[engine] {kind} idx=1 {diagnostic}\"\n";
            var (code, _, log, metrics) = Analyze(line + Table(3), ("RUN_OUTCOME", outcome));
            Require(code != 0 && metrics.Length == 0, "invalid run published metrics: " + log);
        });
foreach (var outcome in new[] { "failure", "success" })
    tests.Case("bounded failure diagnostics " + outcome, () =>
    {
        var lines = string.Concat(Enumerable.Range(1, 41).Select(index => $"System.InvalidOperationException: record {index}\n"))
            + string.Concat(Enumerable.Range(1, 41).Select(index => $"Invalid Block {26000000 + index}\n"));
        var (code, values, log, metrics) = Analyze(lines + "time=\"2026-10-26\" level=error msg=\"[engine] newPayload idx=1 payload status SYNCING\"\n" + Table(3), ("RUN_OUTCOME", outcome));
        Require(code != 0 && metrics.Length == 0 && !values.ContainsKey("metrics_file"), "failed run produced a metric path");
        Require(values["exception_found"] == "true" && values["invalid_block_found"] == "true", "failure diagnostics missing");
        Require(values["exception_lines_file"].EndsWith("expb-exceptions.log", StringComparison.Ordinal) && values["invalid_block_lines_file"].EndsWith("expb-invalid-blocks.log", StringComparison.Ordinal), "diagnostic paths missing");
        Contains(log, "System.InvalidOperationException: record 40", "Invalid Block 26000040");
        Require(!log.Contains("System.InvalidOperationException: record 41", StringComparison.Ordinal) && !log.Contains("Invalid Block 26000041", StringComparison.Ordinal), "diagnostics exceeded the bound");
    });
foreach (var benchmarkResult in new[] { "failure", "cancelled", "skipped", "" })
    foreach (var revision in new[] { new string('a', 40), "", "invalid" })
        tests.Case($"failed comparison outcome={benchmarkResult} revision={revision}", () =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, Guid.NewGuid().ToString("N"))).FullName;
            var metrics = Directory.CreateDirectory(Path.Combine(directory, "metrics", "expb-single-metrics-fusaka-run1")).FullName;
            File.WriteAllText(Path.Combine(metrics, "expb-metrics.env"), "SOURCE=k6\nAVG=1.6\nMGAS_S=19000\n");
            var (code, values, log) = Run(Body("Build PR comparison comment"), new()
            {
                ["METRICS_DIR"] = Path.Combine(directory, "metrics"), ["MASTER_CACHE_ROOT"] = directory, ["CELLS"] = automated,
                ["STATE_LAYOUT"] = "flat", ["CLEAN_BRANCH"] = "test", ["IMAGE"] = "", ["IMAGE_REVISION"] = revision,
                ["RUN_URL"] = "https://example.invalid/run", ["CLIENT"] = "nethermind", ["MEASUREMENT_MODE"] = "steady-state", ["RUNNER_TEMP"] = directory, ["BENCHMARK_RESULT"] = benchmarkResult
            });
            Require(code == 0, log);
            var body = values["body"];
            Contains(body, "Invalid benchmark run");
            Require(!body.Contains("Tested against commit", StringComparison.Ordinal) && !body.Contains("| Avg |", StringComparison.Ordinal) && !body.Contains("19000", StringComparison.Ordinal), "invalid comparison retained timing data");
        });
foreach (var benchmarkResult in new[] { "failure", "cancelled", "skipped", "" })
    tests.Case("failed summary " + benchmarkResult, () =>
    {
        var directory = Directory.CreateDirectory(Path.Combine(tests.DirectoryPath, Guid.NewGuid().ToString("N"))).FullName;
        var summary = Path.Combine(directory, "summary.md");
        var (code, _, log) = Run(Body("Build summary"), new()
        {
            ["METRICS_DIR"] = directory, ["CELLS"] = automated, ["RUN_COUNT"] = "1", ["STATE_LAYOUT"] = "flat", ["CLEAN_BRANCH"] = "test",
            ["RUN_URL"] = "https://example.invalid/run", ["CLIENT"] = "nethermind", ["MEASUREMENT_MODE"] = "steady-state", ["RUNNER_TEMP"] = directory, ["GITHUB_STEP_SUMMARY"] = summary, ["BENCHMARK_RESULT"] = benchmarkResult
        });
        Require(code == 0, log);
        var body = File.ReadAllText(summary);
        Contains(body, "Invalid benchmark run");
        Require(!body.Contains("| Metric |", StringComparison.Ordinal), "invalid summary retained timing data");
    });
tests.Case("publication and cache require quality gates", () =>
{
    var quality = text.IndexOf("      - name: Enforce run quality gates", StringComparison.Ordinal);
    foreach (var name in new[] { "Upload metrics artifact", "Prepare master metrics cache", "Save master metrics cache" })
    {
        var start = text.IndexOf($"      - name: {name}", StringComparison.Ordinal);
        var end = text.IndexOf("\n      - name:", start + 1, StringComparison.Ordinal);
        Require(quality >= 0 && quality < start, "metrics publication precedes quality gates");
        Contains(text[start..end], "steps.quality.outcome == 'success'");
    }
    Require(!text.Contains("expb-master-metrics-v6-", StringComparison.Ordinal), "invalid baseline cache version retained");
    Require(!text.Contains("expb-master-metrics-v7-", StringComparison.Ordinal), "migration-enabled baseline cache namespace retained");
    Require(!text.Contains("expb-master-metrics-v8-", StringComparison.Ordinal), "migration-enabled baseline cache namespace retained");
    Contains(text, "expb-master-metrics-v10-${{ matrix.cell.id }}-run-");
    Require(text.Contains("key: expb-master-metrics-v10-fusaka-run-${{ github.event.pull_request.base.sha }}", StringComparison.Ordinal) &&
        text.Contains("key: expb-master-metrics-v10-fusaka-delay1s-run-${{ github.event.pull_request.base.sha }}", StringComparison.Ordinal),
        "PR baseline restore keys do not use v10");
});
foreach (var (client, payload, layout, source, expected) in new (string, string, string, string, string?)[]
{
    ("nethermind", "fusaka", "flat", "/mnt/sda/nethermind-flat-25490000", "25490000"),
    ("nethermind", "fusaka", "flat", "/data/nethermind/nethermind-flat-25490000", "25490000"),
    ("nethermind", "fusaka", "flat", "/mnt/sda/nethermind-flat-26000000", "26000000"),
    ("nethermind", "fusaka", "flat", "/data/nethermind/nethermind-flat-26000000", "26000000"),
    ("nethermind", "fusaka", "flat", "/mnt/sda/nethermind-flat-invalid", null),
    ("nethermind", "fusaka", "flat", "/mnt/sda/nethermind-flat--1", null),
    ("nethermind", "fusaka", "flat", "/snapshots/custom", ""),
    ("nethermind", "fusaka", "halfpath", "/mnt/sda/nethermind-flat-25490000", ""),
    ("nethermind", "realblocks", "flat", "/mnt/sda/nethermind-flat-25490000", ""),
    ("custom", "fusaka", "flat", "/mnt/sda/nethermind-flat-25490000", "")
})
    tests.Case($"known snapshot checkpoint {client}/{payload}/{layout}/{source}", () =>
    {
        var renderer = Body("Render benchmark config");
        var start = renderer.IndexOf("snapshot_source=\"$(", StringComparison.Ordinal);
        var end = renderer.IndexOf("echo \"expected_amount=", start, StringComparison.Ordinal);
        var mock = Path.Combine(tests.DirectoryPath, "checkpoint-yq");
        var calls = Path.Combine(tests.DirectoryPath, "checkpoint-yq-" + Guid.NewGuid().ToString("N"));
        CiWorkflow.Executable(mock, "echo \"$*\" >> \"${MOCK_CALLS}\"\nprintf '%s\\n' \"${MOCK_SOURCE}\"\n");
        var fixture = source.StartsWith("/data/", StringComparison.Ordinal) || source.StartsWith("/mnt/sda/nethermind-flat-", StringComparison.Ordinal) ? source : "/mnt/sda/nethermind-flat-25490000";
        var (code, values, log) = Run("scenario_key=\"test\"\n" + renderer[start..end], new()
        {
            ["YQ"] = mock, ["RENDERED_CONFIG_FILE"] = "unused.yaml", ["MOCK_SOURCE"] = source, ["MOCK_CALLS"] = calls, ["CLIENT"] = client,
            ["PAYLOAD_SET"] = payload, ["STATE_LAYOUT"] = layout, ["FLAT_SNAPSHOT_BLOCK_DIR"] = fixture
        });
        if (expected is null) { Require(code != 0 && !values.ContainsKey("startup_block"), "invalid fixture accepted"); Contains(log, "has no numeric block suffix"); }
        else
        {
            Require(code == 0 && values["startup_block"] == expected, log);
            Require(File.ReadAllText(calls).Contains("startup_wait_for_head = true", StringComparison.Ordinal) == (client == "nethermind" && expected.Length == 0), log);
        }
    });
tests.Case("checkpoint connects render install and launch", () =>
{
    Contains(Body("Run expb scenarios"), "startup_flags+=(--startup-block \"${STARTUP_BLOCK}\")", "${startup_flags[@]+\"${startup_flags[@]}\"}");
    foreach (var name in new[] { "Install or upgrade expb", "Run expb scenarios" })
    {
        var step = text.Split($"      - name: {name}\n", StringSplitOptions.None)[1].Split("\n      - name:", StringSplitOptions.None)[0];
        Contains(step[..step.IndexOf("run: |", StringComparison.Ordinal)], "STARTUP_BLOCK: ${{ steps.render-config.outputs.startup_block }}");
    }
});
tests.Complete();

partial class Program
{
    [GeneratedRegex(@"^image-[0-9]+-[0-9a-f]{12}$")]
    private static partial Regex ImageIdRegex();
    [GeneratedRegex(@"expb-master-metrics-v\d+-.*")]
    private static partial Regex MetricsCacheRegex();
    [GeneratedRegex("CompactionOffset")]
    private static partial Regex CompactionOffsetRegex();
}
