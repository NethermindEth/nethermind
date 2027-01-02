#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:include ../ci/script-process.helpers.cs
#:include master-red.helpers.cs

using static MasterRed;
using static System.Environment;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var temp = Required("RUNNER_TEMP");
void Output(string text) => File.AppendAllText(Required("GITHUB_OUTPUT"), text + "\n");
string Run(string tool, params string[] arguments)
{
    var result = ScriptProcess.Run(tool, arguments, cancellation.Token).GetAwaiter().GetResult();
    return result.Code == 0 ? result.Output : throw new InvalidOperationException($"{tool}: {result.Error}");
}

if (args is ["apply", var sha, ..] && args.Length <= 3)
{
    Run("git", "fetch", "--depth=1", "origin", sha);
    Run("git", "checkout", "--detach", sha);
    Run("git", "apply", "--index", $"{temp}/fix/fix.patch");
    File.WriteAllLines($"{temp}/projects", Projects(Run("git", "diff", "--cached", "--raw", "--no-renames")));
    if (args is [_, _, var branch])
    {
        var summary = File.ReadLines($"{temp}/fix/pr.md").FirstOrDefault()?.TrimStart('#', ' ').Trim() ?? "";
        if (summary.Length == 0) throw new InvalidDataException("pr.md has an empty title line");
        Run("git", "checkout", "-b", branch);
        Run("git", "-c", "core.hooksPath=/dev/null", "commit", "-m", "fix(master): " + summary[..Math.Min(90, summary.Length)]);
        var remote = $"refs/heads/{branch}";
        if (Run("git", "ls-remote", "--heads", "origin", remote).Length > 0)
        {
            Run("git", "fetch", "--depth=2", "origin", remote);
            var parents = Run("git", "show", "-s", "--format=%P", "FETCH_HEAD").Trim();
            var tree = Run("git", "rev-parse", "HEAD^{tree}").Trim();
            var remoteTree = Run("git", "rev-parse", "FETCH_HEAD^{tree}").Trim();
            if (!CanReuse(sha, tree, parents, remoteTree))
                throw new InvalidOperationException($"{branch} does not match the verified fix");
            Output("reuse=true");
        }
    }
    return;
}
if (args.Length != 0) throw new ArgumentException("Expected no arguments or apply <sha> [branch]");
var repo = Required("GITHUB_REPOSITORY");
using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(120) };
var api = GetEnvironmentVariable("GITHUB_API_URL") ?? "https://api.github.com";
var token = GetEnvironmentVariable("GH_TOKEN") ?? GetEnvironmentVariable("GITHUB_TOKEN");
var bot = new MasterRed(repo, temp, command => Run("gh", command), id => JobLog(client, api, repo, id, token, cancellation.Token), Pause);
bot.Check(Required("RUN_ID"), GetEnvironmentVariable("DRY_RUN") == "true",
    !string.IsNullOrEmpty(GetEnvironmentVariable("RECHECK")), Output, Summary);

static string Required(string name) => GetEnvironmentVariable(name) ?? throw new ArgumentException($"Missing {name}");
static void Summary(string message)
{
    Console.WriteLine($"Master CI: {message}");
    File.AppendAllText(Required("GITHUB_STEP_SUMMARY"), $"Master CI: {message}\n");
}
bool Pause(long deadline)
{
    if (TickCount64 >= deadline) return false;
    Task.Delay(30000, cancellation.Token).GetAwaiter().GetResult();
    return true;
}
