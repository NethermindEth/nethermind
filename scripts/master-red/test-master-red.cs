#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:include ../ci/script-process.helpers.cs
#:include master-red.helpers.cs

using System.Text.Json;
using static MasterRed;
using Failures = System.Collections.Generic.Dictionary<string, string[]>;

var passed = 0;
void Test(string name, bool success)
{
    if (!success) throw new InvalidOperationException($"FAIL {name}");
    Console.WriteLine($"PASS {name}");
    passed++;
}

const string Core = "Run Nethermind.Core.Test";
const string Parses = "failed Parses(1)";
const string ErrorLine = "Builder.cs(12,5): error CS1002: ; expected";
const string Timestamp = "2026-12-19T23:27:16.5267871Z ";
const string BuildLog = Timestamp + "\e[0K\e[1;31m" + ErrorLine + "\e[0m\n" + Timestamp + "\e]0;title\a\e[36mBuild FAILED.\e[0m\n";
var failure = new Failures { [Core] = [Parses] };
foreach (var (step, log) in new[] { ("Download test binaries", "timeout"), ("Test", "##[error]runner lost communication"),
    ("Test", "##[error]network timeout"), ("Test", "##[error]The job was cancelled"), ("Test", "") })
{
    var lines = Diagnostics(log == "" ? "" : log + "\n" + Parses, step);
    Test($"infrastructure_skips {step} {log}", Decide(new() { [Core] = lines }, failure).Contains("infrastructure"));
}
var repeated = Diagnostics(Timestamp + "\e[31mfailed Parses(1) (15ms)\e[m", Core);
Test("repeated_test_proceeds", Decide(new() { [Core] = repeated }, failure) == "proceed");
Test("different_test_skips", Decide(new() { [Core] = ["failed Other"] }, failure) != "proceed");
var jobs = new Failures(failure) { ["Build"] = Diagnostics("Foo.cs(4,5): error CS0103: unknown", "Build") };
Test("cleared_flake_keeps_repeat", Decide(new() { ["Build"] = jobs["Build"] }, jobs) == "proceed");
Test("new_diagnostic_skips", Decide(new() { ["Build"] = [.. jobs["Build"], "failed New"] }, jobs) != "proceed");
JsonElement Pull(string branch) => JsonSerializer.SerializeToElement(new { head = new { @ref = branch },
    body = $"<!-- master-red-fix: {Signature(jobs)} -->", title = "fix(master): build" });
Test("duplicate_open_pr_skips_regardless_of_job_order", CompetingFix(jobs.Reverse().ToDictionary(), [Pull("master-red-fix/42")], []).Contains("signature"));
Test("unrelated_branch_proceeds", CompetingFix(jobs, [Pull("another-branch")], []) == "proceed");
Test("flaky_bot_branch_skips", CompetingFix(failure, [], ["fix: stabilize Parses"]).Contains("branch"));
var mention = Diagnostics("Connection refused (127.0.0.1:30303)\nThe operation was cancelled.\n" + Parses, "Test");
Test("test_output_mentioning_infrastructure_proceeds", Decide(new() { [Core] = mention }, failure) == "proceed");
foreach (var annotation in new[] { "##[warning]Download canceled, retrying", "##[group]Canceled tests" })
    Test($"infrastructure_wording_outside_error_annotation_proceeds {annotation}", Decide(new() { [Core] = Diagnostics(annotation + "\n" + Parses, "Test") }, failure) == "proceed");
var other = new Failures { ["Run Nethermind.Evm.Test (windows-11-arm)"] = [Parses] };
Test("failure_only_on_another_runner_skips", Decide(other, other).Contains("recheck"));
other["Run Nethermind.Evm.Test (ubuntu-latest)"] = [Parses];
Test("both_runners_proceed", Decide(other, other) == "proceed");
var chunk = Signature(new() { ["Run Nethermind.Evm.Test (1of2) (ubuntu-latest)"] = [Parses] });
Test("signature_ignores_runner_and_chunk", chunk == Signature(new() { ["Run Nethermind.Evm.Test (ubuntu-24.04-arm)"] = [Parses] }) && chunk != Signature(failure));
var parallel = new Failures { [Core] = [Parses, "failed B", Parses] };
var reordered = new Failures { [Core] = ["failed B", Parses] };
Test("signature_uses_diagnostic_sets", Decide(parallel, reordered) == "proceed" && Signature(parallel) == Signature(reordered) &&
    Signature(parallel) != Signature(failure));
Test("signature_unions_shards", Signature(parallel) == Signature(new() { [Core + " (1of2)"] = [Parses], [Core + " (2of2)"] = ["failed B"] }));
Test("signature_includes_every_job", Signature(jobs) != Signature(new(jobs) { [Core] = ["failed B"] }));

const string Audit = "/home/runner/work/nethermind/nethermind/src/Nethermind/Nethermind.Runner/Nethermind.Runner.csproj : error NU1903: Warning As Error: Package 'X' 1.0.0 has a known high severity vulnerability";
Test("nuget_audit_error_skips", Decide(new() { ["Build"] = Diagnostics(Audit, "Build") }, null) != "proceed");
Test("log_with_escape_sequences", Diagnostics(BuildLog, "Build") is [ErrorLine]);
using (var client = new HttpClient(new LogHandler(BuildLog)))
{
    var log = JobLog(client, "https://api.github.com", "repo", "17", "secret", default);
    Test("log_redirect_drops_token", Diagnostics(log, "Build") is [ErrorLine]);
    Test("failed_log_fetch_not_fatal", JobLog(client, "https://api.github.com", "repo", "18", "secret", default) == "");
}
const string Pack = "Run Nethermind tests 6 (ubuntu-latest)";
Test("packed_projects", TestProjects(Pack, "##[error]Failed: Nethermind.Core.Test Nethermind.Evm.Test") is ["Nethermind.Core.Test", "Nethermind.Evm.Test"]);
Test("chunked_project", TestProjects("Run Nethermind.Runner.Test (1of2) (windows-latest)", "") is ["Nethermind.Runner.Test"]);
Test("unsafe_project_rejected", TestProjects(Pack, "##[error]Failed: Nethermind.X/../../Y.Test") is []);
const string Entry = ":100644 100644 abc def M\t";
const string Source = "src/Nethermind/Nethermind.Core.Test/ParserTests.cs";
Test("regular_source_and_tests", Projects(Entry + Source).SetEquals(["Nethermind.Core.Test"]));
foreach (var entry in new[] { Entry + ".github/workflows/build.yml", Entry + "src/Nethermind/Nethermind.Core/Directory.Build.props",
    Entry + "src/Nethermind/Nethermind.Analyzers/Foo.cs", Entry + "scripts/ci/test.cs", ":000000 120000 abc def A\t" + Source })
{
    try { Projects(Entry + Source + "\n" + entry); }
    catch (InvalidDataException) { Test("reject_unsafe_patch " + entry, true); continue; }
    throw new InvalidOperationException("Accepted " + entry);
}
Test("reuse_only_verified_branch", CanReuse("base", "tree", "base", "tree") && !CanReuse("base", "tree", "wrong", "tree") &&
    !CanReuse("base", "tree", "base", "other") && !CanReuse("base", "tree", "base merge", "tree"));

const string Broken = "broken";
const string Completed = "2026-12-18T01:00:00Z";
const string BotTitle = "Flaky test auto-fix for run 42";
const string BotUrl = "https://github.com/repo/actions/runs/50";
var red = new { id = 42, path = ".github/workflows/nethermind-tests.yml", name = "Nethermind/Ethereum tests", @event = "push",
    head_branch = "master", head_repository = new { full_name = "repo" }, head_sha = "bad", workflow_id = 7, status = "completed",
    conclusion = "failure", run_number = 12, run_attempt = 1, created_at = "2026-12-18T00:00:00Z", updated_at = Completed };
var rerun = red with { run_attempt = 2 };
var green = new { run_number = 11, head_sha = "good-old" };
var newer = green with { run_number = 13, head_sha = "too-new" };
var busy = new { id = 50, status = "in_progress", head_sha = "bad", display_title = BotTitle, created_at = Completed, html_url = BotUrl };
var queued = busy with { status = "queued" };
var done = busy with { status = "completed" };
object Job(string name, params string[] labels) => new { name, id = 17, conclusion = "failure", labels, steps = new[] { new { name = "Test", conclusion = "failure" } } };

(string Decision, string Projects, string Output, string Summary, int Sleeps, int Reruns, int Logs, string Evidence, string Builds) Inspect(
    string log = ErrorLine, object[]? failed = null, bool dry = false, bool recheck = false, bool existing = false,
    object[]? runs = null, object[]? greens = null, object[]? bots = null, object[]? polls = null,
    bool open = false, bool flaky = false, int maxSleeps = 5, object[]? initial = null, bool merged = false, bool closed = false,
    bool closedOld = false, bool closedBroken = false)
{
    var temp = Directory.CreateTempSubdirectory();
    var data = temp.FullName + "/evidence";
    var attempts = new Queue<object>(runs ?? [existing || recheck ? rerun : red]);
    var history = new Queue<object>(greens ?? []);
    var updates = new Queue<object>(polls ?? []);
    var sleeps = 0;
    var reruns = 0;
    var logs = 0;
    var output = "";
    var summary = "";
    var closedMarker = $"<!-- master-red-fix: {Signature(failure)} -->";
    var recentClosed = DateTime.UtcNow.AddDays(-1).ToString("o");
    var staleClosed = DateTime.UtcNow.AddDays(-20).ToString("o");
    object ClosedPr(string at, bool wasMerged) => new { head = new { @ref = "master-red-fix/99" }, body = closedMarker,
        merged_at = wasMerged ? at : null, closed_at = at, updated_at = at };
    string Gh(string[] command)
    {
        if (command is ["run", "rerun", "42", "--failed", "-R", "repo"]) { reruns++; return ""; }
        if (command is not ["api", var path, ..]) throw new InvalidOperationException(string.Join(' ', command));
        var response = path["repos/repo/".Length..] switch
        {
            "actions/runs/42" => attempts.Dequeue(),
            "actions/runs/50" => updates.Dequeue(),
            "actions/runs/51/attempts/1/jobs?per_page=100" => new[] { new { jobs = new[] { new { name = Core, conclusion = "success" } } } },
            var p when initial is not null && p.StartsWith("actions/runs/42/attempts/1/") => new[] { new { jobs = initial } },
            var p when p.StartsWith("actions/runs/42/attempts/") => new[] { new { jobs = failed ?? [Job(Core)] } },
            var p when p.StartsWith("actions/workflows/flaky-test-fix.yml/") => new[] { new { workflow_runs = bots ?? [] } },
            var p when p.EndsWith("&head_sha=bad") => new { workflow_runs = flaky ? new[] { red with { id = 51 } } : [] },
            var p when p.EndsWith("&created=%3C" + red.created_at) => new { workflow_runs = new[] { green } },
            var p when p.EndsWith("&status=success&per_page=1") => new { workflow_runs = new[] { history.TryDequeue(out var next) ? next : green } },
            "pulls?state=closed&sort=updated&direction=desc&per_page=100&page=1" => closedBroken ? Broken :
                closed ? new object[] { ClosedPr(recentClosed, false) } :
                merged ? new object[] { ClosedPr(recentClosed, true) } :
                closedOld ? new object[] { ClosedPr(staleClosed, false) } : Array.Empty<object>(),
            var p when p.StartsWith("pulls?state=closed&") => Array.Empty<object>(),
            "pulls?state=open&per_page=100" => new[] { open ? new[] { new { head = new { @ref = "test/flaky-1" }, title = "fix: stabilize Parses" } } : [] },
            "compare/good-old...bad" => new { commits = Array.Empty<object>(), files = Array.Empty<object>() },
            _ => throw new InvalidOperationException(path)
        };
        return response is Broken ? throw new InvalidOperationException("gh: failed") : JsonSerializer.Serialize(response);
    }
    try
    {
        if (recheck)
        {
            Directory.CreateDirectory(data);
            File.WriteAllText(data + "/failures.json", JsonSerializer.Serialize(new { attempt = 2, failures = failure }));
        }
        bool Pause(long deadline)
        {
            if (sleeps >= maxSleeps) return false;
            sleeps++;
            return true;
        }
        string Log(string id)
        {
            logs++;
            return id == "17" ? log : throw new InvalidOperationException(id);
        }
        var bot = new MasterRed("repo", temp.FullName, Gh, Log, Pause);
        var decision = bot.Check("42", dry, recheck, text => output += text, text => summary += text);
        var file = data + "/failed-projects.txt";
        var builds = data + "/failed-builds.txt";
        var evidence = data + "/logs.txt";
        return (decision, File.Exists(file) ? File.ReadAllText(file) : "", output, summary, sleeps, reruns, logs, File.Exists(evidence) ? File.ReadAllText(evidence) : "", File.Exists(builds) ? File.ReadAllText(builds) : "");
    }
    finally { temp.Delete(true); }
}

var first = Inspect(failed: [Job("Run Nethermind.Evm.Test (ubuntu-latest)", "ubuntu-latest")], dry: true);
Test("dry_run_uses_first_attempt", first is { Decision: "proceed", Reruns: 0, Logs: 1, Projects: "Nethermind.Evm.Test\n" } && first.Summary.Contains("dry run: rerun skipped"));
var dryRun = Inspect(dry: true, greens: [newer]);
Test("dry_run_uses_base_before_failure", dryRun.Decision == "proceed" && dryRun.Summary.Contains("master has since passed, continuing") &&
    dryRun.Output.Contains("base=good-old") && !dryRun.Output.Contains("too-new"));
var build = Inspect(ErrorLine + " [/path/src/Nethermind/Nethermind.Abi.Test/Nethermind.Abi.Test.csproj]\n" + ErrorLine + " [Other.Abi.Test.csproj]", [Job("Build")], dry: true);
Test("solution_build_includes_test_project", build is { Decision: "proceed", Projects: "Nethermind.Abi.Test\n" });
const string Compiler = "Nethermind.Core.Test/FrameTxValidationTests.cs(758,56): error CS0117: unknown [/src/Nethermind/Nethermind.Core.Test/Nethermind.Core.Test.csproj]";
var shard = Inspect(Compiler, [Job("Run Ethereum.Legacy.Blockchain.Test (1of8) (macos-latest)"), Job("build / Build release (linux-x64)")], existing: true);
Test("ethereum_shard_and_x64_build_50308703343", shard.Decision == "proceed" && shard.Projects == "Nethermind.Core.Test\n");
var chunked = Inspect(Parses, [Job("Run Ethereum.Legacy.Blockchain.Test (3of8) (macos-latest)"), Job("Run Nethermind.Core.Test", "ubuntu-latest")], dry: true);
Test("chunked_other_runner_project_not_verified", chunked is { Decision: "proceed", Projects: "Nethermind.Core.Test\n" });
var pack = Inspect("failed TestEmpty (2ms)\n##[error]Failed: Ethereum.Rlp.Test", [Job("Run Ethereum tests (ubuntu-latest)")], dry: true);
Test("ethereum_packed_tests", pack is { Decision: "proceed", Projects: "Ethereum.Rlp.Test\n" });
foreach (var label in new[] { "ubuntu-24.04-arm", "macos-latest", "windows-latest" })
    Test("runner_label_skips " + label, Inspect(failed: [Job("Build", label)], dry: true).Decision.Contains("recheck"));
foreach (var rid in new[] { "linux-arm64", "osx-x64", "win-x64" })
    Test("rid_suffix_skips " + rid, Inspect(failed: [Job($"build / Build release ({rid})")], dry: true).Decision.Contains("recheck"));

Test("flaky_classifier_skips", Inspect(Parses, flaky: true).Decision.Contains("flaky"));
Test("human_rerun_waits_for_flaky_bot", Inspect(Parses, existing: true, runs: [rerun, rerun], bots: [queued], polls: [busy, done]) is { Decision: "proceed", Sleeps: 2, Reruns: 0 });
Test("rerun_waits_for_flaky_bot", Inspect(Parses, runs: [red, red, rerun], bots: [queued], polls: [busy, done]) is { Decision: "proceed", Sleeps: 3, Reruns: 1 });
Test("publication_after_flaky_bot_finishes", Inspect(recheck: true, runs: [rerun, rerun], bots: [busy], polls: [done]) is { Decision: "proceed", Sleeps: 1, Reruns: 0 });
var afterWait = Inspect(Parses, runs: [red, red], greens: [green, newer], bots: [busy], polls: [done]);
Test("green_during_wait_stops_rerun", afterWait.Decision.Contains("since passed") && afterWait.Reruns == 0);
var unrelated = Inspect(recheck: true, bots: [busy with { id = 52, display_title = "Flaky test auto-fix for run 43" }, done], maxSleeps: 0);
Test("wait_ignores_other_failing_runs", unrelated is { Decision: "proceed", Sleeps: 0 });
var moved = Inspect(Parses, bots: [done with { id = 49 }, busy with { head_sha = "moved" }], polls: [busy], maxSleeps: 1);
Test("wait_finds_flaky_run_after_master_moved", moved is { Reruns: 0 } && moved.Decision.Contains("gave up waiting for the flaky bot run " + BotUrl));
foreach (var recheck in new[] { false, true })
{
    var timeout = Inspect(Parses, recheck: recheck, bots: [queued], polls: [busy], maxSleeps: 1);
    Test($"flaky_wait_timeout_links_run recheck={recheck}", timeout is { Sleeps: 1, Reruns: 0 } && timeout.Summary.Contains("gave up waiting for the flaky bot run " + BotUrl));
    var run = recheck ? rerun : red;
    var pr = Inspect(Parses, recheck: recheck, runs: [run, run], bots: [busy], polls: [done], open: true);
    Test($"flaky_pr_during_wait_skips recheck={recheck}", pr is { Sleeps: 1, Reruns: 0 } && pr.Decision.Contains("PR or branch"));
}
Test("unfinished_rerun_stops", Inspect(maxSleeps: 0) is { Decision: "rerun did not finish in time", Reruns: 1 });
Test("waits_for_new_attempt_and_skips_success", Inspect(runs: [red, red, rerun with { conclusion = "success" }]) is { Decision: "flaky: failed jobs passed on rerun", Reruns: 1 });
Test("green_during_rerun_skips", Inspect(runs: [red, rerun], greens: [green, newer]) is { Decision: "master has since passed this workflow", Reruns: 1 });
Test("existing_attempt_not_rerun", Inspect(existing: true) is { Decision: "proceed", Reruns: 0 });
Test("newer_green_skips", Inspect(greens: [newer]) is { Decision: "master has since passed this workflow", Reruns: 0 });
Test("different_failure_on_rerun_skips", Inspect(Parses, initial: [Job("Run Nethermind.Evm.Test")], runs: [red, rerun]) is { Decision: "the same failure did not repeat", Reruns: 1 });
Test("new_attempt_stops_publication", Inspect(recheck: true, runs: [rerun with { run_attempt = 3 }]) is { Decision: "another attempt has run" });
Test("attempt_three_during_rerun_skips", Inspect(Parses, runs: [red, rerun with { run_attempt = 3 }]) is { Decision: "another attempt has run", Reruns: 1 });
Test("failed_poll_during_rerun_retries", Inspect(Parses, runs: [red, Broken, rerun]) is { Decision: "proceed", Sleeps: 2, Reruns: 1 });
Test("failed_poll_during_flaky_wait_retries", Inspect(Parses, runs: [red, red, rerun], bots: [queued], polls: [Broken, busy, done]) is { Decision: "proceed", Sleeps: 4, Reruns: 1 });
Test("closed_fix_pr_skips", Inspect(Parses, existing: true, closed: true).Decision == "a fix PR for this failure was closed without merging");
Test("merged_flaky_branch_does_not_block", Inspect(Parses, existing: true, merged: true) is { Decision: "proceed" });
Test("closed_fix_pr_older_than_14_days_does_not_block", Inspect(Parses, existing: true, closedOld: true) is { Decision: "proceed" });
Test("closed_fix_pr_lookup_failure_does_not_throw", Inspect(Parses, existing: true, closedBroken: true) is { Decision: "proceed" });
const string Grouped = "##[group]Nethermind.Core.Test\nfailed Parses\n##[endgroup]\n##[group]Nethermind.Network.Test\nfailed Parses\n##[endgroup]\nfailed Parses";
var grouped = Diagnostics(Grouped, "Test");
Test("diagnostics_carry_project", grouped is ["Nethermind.Core.Test: failed Parses", "Nethermind.Network.Test: failed Parses", "failed Parses"]);
Test("same_test_in_two_projects_differs", Signature(new() { [Pack] = [grouped[0]] }) != Signature(new() { [Pack] = [grouped[1]] }));
Test("project_prefix_keeps_test_name", CompetingFix(new() { [Pack] = [grouped[0]] }, [], ["fix: stabilize Parses"]).Contains("branch"));
var named = Diagnostics("failed Ns.Abi.Encodes(expected 4, got 5) (3ms)\nfailed Ns.Fixture(False).Method(1, [a]) [<1ms]\nfailed Ns.Abi.Decodes [expected 4, got 5]\nfailed to start", "Test");
Test("diagnostics_keep_full_test_names", named is ["failed Ns.Abi.Encodes(expected 4, got 5)", "failed Ns.Fixture(False).Method(1, [a])", "failed Ns.Abi.Decodes [expected 4, got 5]"]);
Test("spaced_arguments_match_flaky_pr", CompetingFix(new() { [Core] = [named[0]] }, [], ["fix: stabilize Encodes"]).Contains("branch"));
Test("fixture_and_method_arguments_match_flaky_pr", CompetingFix(new() { [Core] = [named[1]] }, [], ["fix: stabilize Method"]).Contains("branch"));
Test("bracketed_name_matches_flaky_pr", CompetingFix(new() { [Core] = [named[2]] }, [], ["fix: stabilize Decodes"]).Contains("branch"));
Test("fixture_name_does_not_match_flaky_pr", !CompetingFix(new() { [Core] = [named[1]] }, [], ["fix: stabilize Fixture"]).Contains("branch"));
var longLog = "failed Parses (3ms)\nAssertion message: expected 4\n   at Parses.Test()\n" + string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 2000)) + "last line";
var excerpt = Inspect(longLog, existing: true).Evidence;
Test("evidence_keeps_details_of_early_failure", excerpt.Contains("Assertion message: expected 4") && excerpt.Contains("at Parses.Test()") && excerpt.Contains("last line") && excerpt.Length < 100000);
var adjacent = string.Join("\n", Enumerable.Range(0, 40).Select(n => $"failed Case{n} (1ms)\n" + new string('y', 990))) + "\n" + string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 2000));
Test("evidence_keeps_last_of_adjacent_failures", Excerpt(adjacent).Contains("failed Case39") && Excerpt(adjacent).Length < 100000);
var plugin = Inspect(ErrorLine + " [/src/Nethermind/Nethermind.Merge.Plugin/Nethermind.Merge.Plugin.csproj]", [Job("EEST nethtest / Prepare nethtest matrix")], dry: true);
Test("non_test_project_build_error_is_rebuilt", plugin is { Decision: "proceed", Projects: "", Builds: "Nethermind.Merge.Plugin\n" });
var compare = JsonSerializer.SerializeToElement(new { files = new object[] { new { filename = "a.cs", patch = "@@ -1 +1 @@" }, new { filename = "b.png" } } });
Test("suspects_diff_lists_patches", Suspects(compare) == "a.cs\n@@ -1 +1 @@\n\nb.png\n(no text patch)");
var huge = Suspects(JsonSerializer.SerializeToElement(new { files = new[] { new { filename = "c.cs", patch = new string('x', 300000) } } }));
Test("suspects_diff_truncated", huge.Length < 201000 && huge.EndsWith("\n(truncated)"));
var limitDir = Directory.CreateTempSubdirectory("master-red-limit");
try
{
    var workflow = File.ReadAllLines(".github/workflows/master-red-fix.yml");
    var start = Array.FindIndex(workflow, l => l.Trim() == "id: count");
    var body = workflow.Skip(Array.FindIndex(workflow, start, l => l.Trim() == "run: |") + 1).TakeWhile(l => l.Length == 0 || l.StartsWith("          "));
    var step = limitDir.FullName + "/step.sh";
    File.WriteAllLines(step, body.Select(l => l.Length > 10 ? l[10..] : l));
    var fakeGh = limitDir.FullName + "/gh";
    File.WriteAllText(fakeGh, "#!/bin/bash\nwhile [ $# -gt 0 ]; do case $1 in repos/*) url=$1;; --jq) filter=$2;; esac; shift; done\n" +
        "case $url in *actions/runs/*) cat $RUNS/${url##*/} 2>/dev/null || echo completed; exit;; *master-red-attempt*) file=$ATTEMPTS;; *) file=$MARKERS;; esac\njq -r \"$filter\" \"$file\"\n");
    var fakeDate = limitDir.FullName + "/date";
    File.WriteAllText(fakeDate, "#!/bin/bash\necho 2026-12-29\n");
    ScriptProcess.Run("chmod", ["+x", fakeGh, fakeDate], default).GetAwaiter().GetResult();
    var attemptRuns = new List<object>();
    object Attempt(int run, string created) => new { created_at = created, workflow_run = new { id = run } };
    object Marker(int id, int run, string created) => new { id, expired = false, created_at = created, workflow_run = new { id = run } };
    bool Allowed(params object[] markers)
    {
        File.WriteAllText(limitDir.FullName + "/attempts.json", JsonSerializer.Serialize(new { artifacts = attemptRuns }));
        File.WriteAllText(limitDir.FullName + "/markers.json", JsonSerializer.Serialize(new { artifacts = markers }));
        File.WriteAllText(limitDir.FullName + "/output", "");
        var result = ScriptProcess.Run("env", ["PATH=" + limitDir.FullName + ":" + Environment.GetEnvironmentVariable("PATH"), "MARKERS=" + limitDir.FullName + "/markers.json",
            "ATTEMPTS=" + limitDir.FullName + "/attempts.json", "RUNS=" + limitDir.FullName, "GITHUB_OUTPUT=" + limitDir.FullName + "/output", "GITHUB_REPOSITORY=repo", "GITHUB_RUN_ID=300",
            "GITHUB_EVENT_NAME=schedule", "SIGNATURE=sig", "bash", "-eo", "pipefail", step], default).GetAwaiter().GetResult();
        if (result.Code != 0) throw new InvalidOperationException(result.Error);
        return File.ReadAllText(limitDir.FullName + "/output").Contains("ok=true");
    }
    var yesterday = Marker(100, 90, "2026-12-28T23:50:00Z");
    attemptRuns.Add(Attempt(90, "2026-12-28T23:50:00Z"));
    Test("yesterdays_marker_does_not_block_today", Allowed(yesterday));
    var completedToday = Marker(200, 395, "2026-12-29T09:00:00Z");
    Test("completed_run_without_attempt_does_not_block", Allowed(yesterday, completedToday, Marker(400, 300, "2026-12-29T09:05:00Z")));
    attemptRuns.Add(Attempt(395, "2026-12-29T09:00:00Z"));
    Test("todays_lower_marker_blocks", !Allowed(yesterday, completedToday, Marker(400, 300, "2026-12-29T09:05:00Z")));
    attemptRuns.Clear();
    attemptRuns.Add(Attempt(90, "2026-12-28T23:50:00Z"));
    File.WriteAllText(limitDir.FullName + "/90", "in_progress");
    Test("unfinished_run_from_before_midnight_blocks", !Allowed(yesterday));
    File.Delete(limitDir.FullName + "/90");
    Test("own_marker_from_before_midnight_does_not_block", Allowed(Marker(100, 300, "2026-12-28T23:59:00Z")));
}
finally { limitDir.Delete(true); }
Console.WriteLine($"Passed {passed} tests.");

sealed class LogHandler(string log) : HttpMessageHandler
{
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        (request.RequestUri?.AbsoluteUri, request.Headers.Authorization?.ToString()) switch
        {
            ("https://api.github.com/repos/repo/actions/jobs/17/logs", "Bearer secret") => new(System.Net.HttpStatusCode.Found) { Headers = { Location = new("https://blob.example/log?sig=1") } },
            ("https://blob.example/log?sig=1", null) => new() { Content = new StringContent(log) },
            ("https://api.github.com/repos/repo/actions/jobs/18/logs", _) => throw new HttpRequestException("no route"),
            _ => throw new InvalidOperationException("Unexpected request or authorization")
        };
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new NotSupportedException();
}
