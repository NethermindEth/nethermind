// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Failures = System.Collections.Generic.Dictionary<string, string[]>;

sealed partial class MasterRed(string repo, string temp, Func<string[], string> gh, Func<string, string> jobLog, Func<long, bool> pause)
{
    const string Workflow = "Nethermind/Ethereum tests";
    const string Green = "&status=success&per_page=1";
    const string Project = @"(?:Nethermind|Ethereum)\.[\w.]+\.Test";

    [GeneratedRegex(@"(?i)runner (?:has )?(?:lost|disconnected)|lost communication|\bcancell?ed\b|no space left|" +
        @"connection (?:reset|refused|timed out)|could not resolve host|(?:network |download|http request|nuget).*(?:timed? out|timeout)|error NU1301")]
    private static partial Regex Infrastructure();
    [GeneratedRegex(@"(?i)download|checkout|check out|set up|upload|restore|submodule")]
    private static partial Regex Setup();
    [GeneratedRegex(@"(?i)^(?:" + Project + @": )?failed (?!to |with )(.+)$")]
    private static partial Regex Test();
    [GeneratedRegex(@"(?i)\berror (?!NU\d)[A-Z]+\d+:|\.cs\(\d+,\d+\): error ")]
    private static partial Regex Error();
    [GeneratedRegex(@"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[@-Z\\-_]")]
    private static partial Regex Escape();
    [GeneratedRegex(@"(?m)^\S+T[\d:.]+Z +")]
    private static partial Regex Timestamp();
    [GeneratedRegex(@" [(\[]<?\d[\d. msµ:]+[)\]]$")]
    private static partial Regex Duration();
    [GeneratedRegex(@"(?i)(?:^|\()(?:ubuntu(?!-latest\)?$)|windows|macos|linux-arm64|osx-|win-|arm64)[\w.-]*\)?$")]
    private static partial Regex OtherRunner();
    [GeneratedRegex(@"(?:\s*\([^()]*\))+$")]
    private static partial Regex Chunk();
    [GeneratedRegex(@"^" + Project + @"\z")]
    private static partial Regex TestProject();
    [GeneratedRegex(@"##\[error\]Failed: (.+)")]
    private static partial Regex FailedProjects();
    [GeneratedRegex(@"\[(?:[^\[\]]*[/\\])?(" + Project + @")\.csproj\]$")]
    private static partial Regex BuildProject();
    [GeneratedRegex(@"\[(?:[^\[\]]*[/\\])?([\w.]+)\.csproj\]$")]
    private static partial Regex BuiltProject();
    [GeneratedRegex(@"^src/Nethermind/([A-Za-z][\w.-]*)/(?:[\w-][\w.-]*/)*[\w-][\w.-]*\.cs$")]
    private static partial Regex Source();
    [GeneratedRegex(@"(?i)Generator|\.Analyzers|\.Fody|\.Build$")]
    private static partial Regex Protected();
    [GeneratedRegex(@"\w+")]
    private static partial Regex Word();

    internal static bool CanReuse(string sha, string tree, string parents, string remoteTree) => parents == sha && remoteTree == tree;
    internal static SortedSet<string> Projects(string diff)
    {
        var projects = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in diff.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = entry.Split('\t');
            if (fields.Length != 2 || fields[0].Split(' ') is not [":100644" or ":000000", "100644", ..] ||
                Source().Match(fields[1]) is not { Success: true } match || Protected().IsMatch(match.Groups[1].Value))
                throw new InvalidDataException($"Not a regular source or test file: {entry}");
            projects.Add(match.Groups[1].Value);
        }
        return projects.Count > 0 ? projects : throw new InvalidDataException("Empty patch");
    }

    internal static string[] Diagnostics(string log, string step)
    {
        if (Setup().IsMatch(step)) return [];
        var lines = new List<string>();
        string? group = null;
        foreach (var raw in Timestamp().Replace(Escape().Replace(log, ""), "").Split('\n'))
        {
            if (raw.StartsWith("##[error]", StringComparison.Ordinal) && Infrastructure().IsMatch(raw)) return [];
            var line = Duration().Replace(raw.Trim(), "");
            if (line.StartsWith("##[group]", StringComparison.Ordinal)) group = line["##[group]".Length..];
            else if (line.StartsWith("##[endgroup]", StringComparison.Ordinal)) group = null;
            else if (Test().Match(line) is { Success: true } test)
                lines.Add((group is not null && TestProject().IsMatch(group) ? group + ": " : "") + "failed " + test.Groups[1].Value);
            else if (Error().IsMatch(line))
                lines.Add(line);
        }
        return lines.ToArray();
    }

    internal static string Excerpt(string log)
    {
        var lines = Timestamp().Replace(Escape().Replace(log, ""), "").Split('\n');
        var keep = new bool[lines.Length];
        var tail = 0;
        for (var i = lines.Length - 1; i >= 0 && tail < 20000; i--)
        {
            keep[i] = true;
            tail += lines[i].Length + 1;
        }
        var details = 0;
        for (var i = 0; i < lines.Length && details < 60000; i++)
        {
            var line = Duration().Replace(lines[i].Trim(), "");
            if (!Test().IsMatch(line) && !Error().IsMatch(line)) continue;
            for (var j = i; j < Math.Min(lines.Length, i + 40); j++)
            {
                if (keep[j]) continue;
                keep[j] = true;
                details += lines[j].Length + 1;
            }
        }
        return string.Join('\n', lines.Where((_, i) => keep[i]));
    }

    internal static string[] TestProjects(string name, string log)
    {
        if (name.Split(' ') is ["Run", var project, ..] && TestProject().IsMatch(project)) return [project];
        var last = FailedProjects().Matches(log).LastOrDefault();
        var names = last?.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        return names.All(TestProject().IsMatch) ? names : [];
    }

    internal static string Signature(Failures failures)
    {
        var jobs = failures.GroupBy(job => Chunk().Replace(job.Key, "")).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new { group.Key, Lines = group.SelectMany(job => job.Value).Distinct().Order(StringComparer.Ordinal) });
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Workflow, jobs })));
    }

    static IEnumerable<string> FailedTests(Failures failures) => failures.Values.SelectMany(lines => lines)
        .Select(line => Test().Match(line)).Where(match => match.Success).Select(match => MethodName(match.Groups[1].Value));

    static string MethodName(string name)
    {
        while (name.Length > 0 && name[^1] is ')' or ']')
        {
            var depth = 0;
            var open = name.Length - 1;
            for (; open > 0; open--)
            {
                if (name[open] is ')' or ']') depth++;
                else if (name[open] is '(' or '[' && --depth == 0) break;
            }
            name = name[..open].TrimEnd();
        }
        return name.Split('.')[^1];
    }

    internal static bool Verifiable(string name, HashSet<string>? excluded = null) =>
        excluded?.Contains(name) != true && !OtherRunner().IsMatch(name.TrimEnd());

    internal static string Decide(Failures failures, Failures? previous, HashSet<string>? excluded = null)
    {
        if (failures.Count == 0 || failures.Values.Any(lines => lines.Length == 0))
            return "infrastructure failure or no recognized code diagnostic";
        if (!failures.Any(job => Verifiable(job.Key, excluded)))
            return "no failing job that the verification job can recheck on ubuntu-latest";
        if (previous is not null && (previous.Count != failures.Count || failures.Any(job =>
            !previous.TryGetValue(job.Key, out var lines) || !lines.ToHashSet().SetEquals(job.Value))))
            return "the same failure did not repeat";
        return "proceed";
    }

    internal static bool MatchesFix(JsonElement pr, string marker) =>
        pr.GetProperty("head").Text("ref").StartsWith("master-red-fix/", StringComparison.Ordinal) && pr.Text("body").Contains(marker);

    internal static string CompetingFix(Failures failures, IEnumerable<JsonElement> pulls, List<string> titles)
    {
        var marker = $"<!-- master-red-fix: {Signature(failures)} -->";
        foreach (var pr in pulls)
        {
            if (MatchesFix(pr, marker)) return "open PR with the same failure signature";
            titles.Add(pr.Text("title"));
        }
        var tests = FailedTests(failures).ToHashSet();
        return titles.Any(title => title.StartsWith("fix: stabilize ", StringComparison.Ordinal) && Word().Matches(title).Any(word => tests.Contains(word.Value)))
            ? "the flaky test bot already has a PR or branch for this test" : "proceed";
    }

    internal static string Suspects(JsonElement compare)
    {
        var diff = string.Join("\n\n", compare.Rows("files")
            .Select(file => file.Text("filename") + "\n" + (file.TryGetProperty("patch", out var patch) ? patch.ToString() : "(no text patch)")));
        return diff.Length <= 200000 ? diff : diff[..200000] + "\n(truncated)";
    }

    internal static string JobLog(HttpClient client, string api, string repo, string id, string? token, CancellationToken cancellation)
    {
        try
        {
            var url = new Uri($"{api}/repos/{repo}/actions/jobs/{id}/logs");
            for (var depth = 0; ; depth++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("User-Agent", "nethermind-master-red-fix");
                if (depth == 0 && !string.IsNullOrEmpty(token))
                {
                    request.Headers.Add("Authorization", "Bearer " + token);
                    request.Headers.Add("Accept", "application/vnd.github+json");
                    request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                }
                using var response = client.Send(request, cancellation);
                if (depth < 3 && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                    url = new Uri(url, location);
                else
                {
                    using var reader = new StreamReader(response.EnsureSuccessStatusCode().Content.ReadAsStream(cancellation));
                    return reader.ReadToEnd();
                }
            }
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException or UriFormatException)
        {
            Console.Error.WriteLine($"Could not fetch job {id} log: {e.GetType().Name}");
            return "";
        }
    }

    JsonElement Api(string path, params string[] options) => JsonElement.Parse(gh(["api", $"repos/{repo}/{path}", .. options]));
    JsonElement? TryApi(string path)
    {
        try { return Api(path); }
        catch (InvalidOperationException) { return null; }
    }
    IEnumerable<JsonElement> Pages(string path, string? key = null) => Api(path, "--paginate", "--slurp").EnumerateArray()
        .SelectMany(page => (key is null ? page : page.GetProperty(key)).EnumerateArray());
    IEnumerable<JsonElement> Jobs(string id, int attempt) => Pages($"actions/runs/{id}/attempts/{attempt}/jobs?per_page=100", "jobs");
    static string Title(JsonElement commit) => commit.GetProperty("commit").Text("message").Split('\n')[0].TrimEnd('\r');

    readonly List<string> evidence = [];
    readonly HashSet<string> projects = [];
    readonly HashSet<string> builds = [];
    readonly HashSet<string> excluded = [];

    Failures FailedJobs(string id, int attempt)
    {
        var failures = new Failures();
        excluded.Clear();
        foreach (var job in Jobs(id, attempt))
        {
            var name = job.Text("name");
            if (job.Text("conclusion") is "cancelled" or "timed_out") failures[name] = [];
            if (job.Text("conclusion") != "failure" || name == "Tests summary") continue;
            var steps = job.Rows("steps").Where(s => s.Text("conclusion") == "failure").Select(s => s.Text("name")).ToArray();
            failures[name] = [];
            if (steps.Length == 0) continue;
            if (job.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array &&
                labels.EnumerateArray().Any(label => OtherRunner().IsMatch(label.ToString())))
                excluded.Add(name);
            var log = jobLog(job.Text("id"));
            var lines = Diagnostics(log, string.Join(' ', steps));
            if (name.StartsWith("Run ", StringComparison.Ordinal) || lines.Any(Test().IsMatch))
            {
                var names = TestProjects(name, log);
                if (names.Length == 0) lines = [];
                if (Verifiable(name, excluded)) projects.UnionWith(names);
            }
            if (Verifiable(name, excluded))
                foreach (var line in lines)
                {
                    if (BuildProject().Match(line) is { Success: true } match) projects.Add(match.Groups[1].Value);
                    if (BuiltProject().Match(line) is { Success: true } built) builds.Add(built.Groups[1].Value);
                }
            failures[name] = lines;
            evidence.Add($"Attempt {attempt}, {name}, ['{string.Join("', '", steps)}']\n{Excerpt(log)}");
        }
        return failures;
    }

    bool PassedElsewhere(string workflow, JsonElement run, Failures failures)
    {
        foreach (var other in Api(workflow + "&head_sha=" + run.Text("head_sha")).Rows("workflow_runs"))
        {
            var last = other.Number("run_attempt") - (run.Text("id") == other.Text("id") ? 2 : 0);
            for (var attempt = 1; attempt <= last; attempt++)
                if (Jobs(other.Text("id"), attempt).Any(job => failures.ContainsKey(job.Text("name")) && job.Text("conclusion") == "success"))
                    return true;
        }
        return false;
    }

    bool ClosedWithoutMerge(Failures failures)
    {
        var marker = $"<!-- master-red-fix: {Signature(failures)} -->";
        var cutoff = DateTime.UtcNow.AddDays(-14);
        try
        {
            for (var page = 1; ; page++)
            {
                var pulls = Api($"pulls?state=closed&sort=updated&direction=desc&per_page=100&page={page}").EnumerateArray().ToArray();
                if (pulls.Length == 0) return false;
                foreach (var pr in pulls)
                {
                    if (DateTime.Parse(pr.Text("updated_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal) < cutoff) return false;
                    if (pr.GetProperty("merged_at").ValueKind != JsonValueKind.Null) continue;
                    if (DateTime.Parse(pr.Text("closed_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal) < cutoff) continue;
                    if (MatchesFix(pr, marker)) return true;
                }
            }
        }
        catch (InvalidOperationException) { return false; }
    }

    internal string Check(string id, bool dry, bool recheck, Action<string> output, Action<string> summary)
    {
        var decision = Classify(id, dry, recheck, output, summary);
        summary(decision);
        if (decision == "proceed") output("proceed=true");
        return decision;
    }

    string Classify(string id, bool dry, bool recheck, Action<string> output, Action<string> summary)
    {
        if (id.Length == 0 || !id.All(char.IsAsciiDigit)) return "invalid run ID";
        var path = $"actions/runs/{id}";
        var run = Api(path);
        if (run.Text("path") != ".github/workflows/nethermind-tests.yml" || run.Text("name") != Workflow || run.Text("event") != "push" ||
            run.Text("head_branch") != "master" || run.GetProperty("head_repository").Text("full_name") != repo)
            return "not a master push of the test workflow in this repository";
        if (run.Text("conclusion") != "failure") return "latest attempt is not a failure";
        var attempt = run.Number("run_attempt");
        var dryFirst = dry && attempt == 1;
        if (dryFirst) summary("dry run: rerun skipped");
        var workflow = $"actions/workflows/{run.Text("workflow_id")}/runs?branch=master&event=push";
        var data = $"{temp}/evidence";
        if (CheckMaster() is { } stop) return stop;
        if (recheck)
        {
            var proof = JsonElement.Parse(File.ReadAllText($"{data}/failures.json"));
            if (proof.Number("attempt") != attempt) return "another attempt has run";
            return Review(proof.GetProperty("failures").Deserialize<Failures>() ?? throw new JsonException(), null, true);
        }
        Failures? previous = null;
        var waitForFlakyBot = !dry && attempt > 1;
        if (!dryFirst && attempt == 1)
        {
            previous = FailedJobs(id, 1);
            var reason = Review(previous, null, true);
            if (reason != "proceed") return reason;
            gh(["run", "rerun", id, "--failed", "-R", repo]);
            var deadline = Environment.TickCount64 + 80 * 60000;
            while (attempt == 1 || run.Text("status") != "completed")
            {
                if (!pause(deadline)) return "rerun did not finish in time";
                if (TryApi(path) is not { } latest) continue;
                run = latest;
                attempt = run.Number("run_attempt");
            }
            if (attempt != 2) return "another attempt has run";
            if (run.Text("conclusion") == "success") return "flaky: failed jobs passed on rerun";
            if (run.Text("conclusion") != "failure") return "rerun cancelled or inconclusive";
            if (CheckMaster() is { } newer) return newer;
        }
        else if (!dryFirst) previous = FailedJobs(id, attempt - 1);
        var failures = FailedJobs(id, attempt);
        var decision = Review(failures, previous, waitForFlakyBot);
        if (decision != "proceed") return decision;
        var green = Api(workflow + Green + "&created=%3C" + run.Text("created_at")).Rows("workflow_runs").FirstOrDefault();
        if (green.ValueKind == JsonValueKind.Undefined) return "no last green master run found before the failure";
        var start = green.Text("head_sha");
        var head = run.Text("head_sha");
        var compare = Api($"compare/{start}...{head}");
        var commits = compare.Rows("commits");
        evidence.Add(string.Join('\n', commits.Select(c => c.Text("sha") + " " + Title(c))));
        Directory.CreateDirectory(data);
        File.Copy(".github/scripts/flaky-test.txt", $"{data}/flaky-test.txt");
        File.WriteAllLines($"{data}/failed-projects.txt", projects.Order(StringComparer.Ordinal));
        File.WriteAllLines($"{data}/failed-builds.txt", builds.Order(StringComparer.Ordinal));
        File.WriteAllText($"{data}/logs.txt", string.Join("\n\n", evidence));
        File.WriteAllText($"{data}/suspects.diff", Suspects(compare));
        File.WriteAllText($"{data}/failures.json", JsonSerializer.Serialize(new { attempt, failures }));
        output($"sha={head}\nbase={start}\nsignature={Signature(failures)}");
        return decision;

        string? CheckMaster()
        {
            var latest = Api(workflow + Green).Rows("workflow_runs").FirstOrDefault();
            if (latest.ValueKind == JsonValueKind.Undefined) return "no last green master run found";
            if (latest.Number("run_number") <= run.Number("run_number")) return null;
            if (!dry) return "master has since passed this workflow";
            summary("dry run: master has since passed, continuing");
            return null;
        }

        string Review(Failures jobs, Failures? prior, bool wait)
        {
            var reason = Decide(jobs, prior, excluded);
            if (reason != "proceed") return reason;
            var titles = new List<string>();
            if (FailedTests(jobs).Any())
            {
                if (wait && WaitForFlakyBot() is { } skip) return skip;
                if (PassedElsewhere(workflow, run, jobs)) return "flaky: passed on the same commit";
            }
            if (ClosedWithoutMerge(jobs)) return "a fix PR for this failure was closed without merging";
            return CompetingFix(jobs, Pages("pulls?state=open&per_page=100"), titles);
        }

        string? WaitForFlakyBot()
        {
            var deadline = Environment.TickCount64 + 240 * 60000;
            var query = $"actions/workflows/flaky-test-fix.yml/runs?event=workflow_run&created=%3E%3D{run.Text("created_at")}&per_page=100";
            var pending = Pages(query, "workflow_runs").Where(r => r.Text("display_title") == $"Flaky test auto-fix for run {id}" && r.Text("status") != "completed")
                .ToDictionary(r => "actions/runs/" + r.Text("id"), r => r);
            if (pending.Count == 0) return null;
            var url = pending.Values.First().Text("html_url");
            do
            {
                if (!pause(deadline)) return $"gave up waiting for the flaky bot run {url} (still processing)";
                foreach (var botPath in pending.Keys.ToArray())
                    if (TryApi(botPath) is { } bot && bot.Text("status") == "completed") pending.Remove(botPath);
            } while (pending.Count > 0);
            var latest = Api(path);
            return latest.Number("run_attempt") != attempt || latest.Text("conclusion") != "failure" ? "another attempt has run" : CheckMaster();
        }
    }
}

static class GitHubJson
{
    internal static string Text(this JsonElement item, string key) => item.GetProperty(key).ToString();
    internal static int Number(this JsonElement item, string key) => item.GetProperty(key).GetInt32();
    internal static JsonElement.ArrayEnumerator Rows(this JsonElement item, string key) => item.GetProperty(key).EnumerateArray();
}
