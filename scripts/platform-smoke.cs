#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:property PublishAot=false
#:include ci/script-process.helpers.cs
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Runtime and packaging smoke of the release packages of one commit (cutoff-platform-smoke.yml).
// Each subcommand appends its steps to a relab.platform-smoke/1 result file, saved after every step, and exits 0
// once they are recorded; `verdict` and `merge` judge them. A step that cannot run is recorded as nodata, never pass.
if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine(Smoke.Usage);
    return args.Length == 0 ? 2 : 0;
}
try
{
    var options = Smoke.Options(args[1..]);
    return args[0] switch
    {
        "record" => await Smoke.Record(options),
        "winget-compat" => await Smoke.WingetCompat(options),
        "run" => await Smoke.RunNode(options),
        "winget" => await Smoke.Winget(options),
        "brew" => await Smoke.Brew(options),
        "verdict" => Smoke.Verdict(options),
        "merge" => Smoke.Merge(options),
        _ => throw new ArgumentException($"unknown subcommand '{args[0]}'")
    };
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine($"error: {exception.Message}");
    return 2;
}

readonly record struct Outcome(string Status, string Detail)
{
    internal static Outcome Pass(string detail) => new("pass", detail);
    internal static Outcome Fail(string detail) => new("fail", detail);
    internal static Outcome Warn(string detail) => new("warn", detail);
    internal static Outcome NoData(string detail) => new("nodata", detail);
    internal static Outcome Error(string detail) => new("error", detail);
}

sealed class RpcException(string message) : Exception(message);

/// <summary>One job's result file: header plus steps, rewritten after every step so a cancelled job keeps its evidence.</summary>
sealed class Part(string path, JsonObject root)
{
    private readonly JsonArray _steps = root["steps"]!.AsArray();
    private string? _blocked;
    private string _blockedStatus = "nodata";

    internal string Rid => (string)root["rid"]!;
    internal string Sha => (string)root["sha"]!;
    internal string Version => (string)root["version"]!;
    internal string ResultDirectory => Path.GetDirectoryName(Path.GetFullPath(path))!;

    internal static Part Open(IReadOnlyDictionary<string, string> options)
    {
        var path = Smoke.Required(options, "result");
        var rid = Smoke.Required(options, "rid");
        var sha = Smoke.Required(options, "sha");
        if (rid != "build" && !Smoke.Rids.Contains(rid)) throw new ArgumentException($"unknown rid '{rid}'");
        if (!Smoke.ShaPattern().IsMatch(sha)) throw new ArgumentException("--sha must be a full 40-character lowercase commit SHA");
        JsonObject root;
        if (File.Exists(path))
        {
            root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            if ((string?)root["rid"] != rid || (string?)root["sha"] != sha)
                throw new ArgumentException($"{path} holds results of {root["rid"]} at {root["sha"]}, not {rid} at {sha}");
        }
        else
        {
            root = new JsonObject
            {
                ["schema"] = Smoke.Schema,
                ["rid"] = rid,
                ["sha"] = sha,
                ["checked_out_sha"] = options.GetValueOrDefault("checked-out-sha", ""),
                ["version"] = options.GetValueOrDefault("version", ""),
                ["chain_id"] = options.GetValueOrDefault("chain-id", ""),
                ["planted"] = options.GetValueOrDefault("planted", ""),
                ["runner"] = new JsonObject
                {
                    ["label"] = options.GetValueOrDefault("runner-label", ""),
                    ["os"] = Environment.GetEnvironmentVariable("RUNNER_OS") ?? "",
                    ["arch"] = Environment.GetEnvironmentVariable("RUNNER_ARCH") ?? "",
                    ["image"] = Environment.GetEnvironmentVariable("ImageOS") ?? "",
                    ["image_version"] = Environment.GetEnvironmentVariable("ImageVersion") ?? ""
                },
                ["os_version"] = RuntimeInformation.OSDescription,
                ["run"] = Smoke.RunInfo(),
                ["started_at"] = Smoke.Now(),
                ["finished_at"] = Smoke.Now(),
                ["expected_steps"] = new JsonArray([.. Smoke.Expected(rid).Select(step => JsonValue.Create(step))]),
                ["steps"] = new JsonArray()
            };
        }
        var part = new Part(path, root);
        part.Save();
        return part;
    }

    internal void Set(string key, string value)
    {
        root[key] = value;
        Save();
    }

    internal string Get(string key) => (string?)root[key] ?? "";

    /// <summary>Runs a step unless an earlier failure blocks it; returns whether it passed (or warned).</summary>
    internal async Task<bool> Step(string id, Func<Task<Outcome>> body)
    {
        if (_blocked is not null)
        {
            Add(id, new Outcome(_blockedStatus, _blocked), 0);
            return false;
        }
        var watch = Stopwatch.StartNew();
        Outcome outcome;
        try
        {
            outcome = await body();
        }
        catch (Exception exception)
        {
            outcome = Outcome.Error($"{exception.GetType().Name}: {exception.Message}");
        }
        Add(id, outcome, watch.Elapsed.TotalSeconds);
        return outcome.Status is "pass" or "warn";
    }

    internal Task<bool> Step(string id, Func<Outcome> body) => Step(id, () => Task.FromResult(body()));

    /// <summary>Records every later step with <paramref name="reason"/> instead of running it; the first reason wins.</summary>
    internal void Block(string reason, string status = "nodata")
    {
        if (_blocked is not null) return;
        _blocked = reason;
        _blockedStatus = status;
    }

    internal void Add(string id, Outcome outcome, double seconds)
    {
        for (var i = _steps.Count - 1; i >= 0; i--)
            if ((string?)_steps[i]!["step"] == id) _steps.RemoveAt(i);
        var detail = outcome.Detail.ReplaceLineEndings(" | ");
        if (detail.Length > 500) detail = detail[..497] + "...";
        _steps.Add(new JsonObject
        {
            ["step"] = id,
            ["status"] = outcome.Status,
            ["seconds"] = Math.Round(seconds, 1),
            ["detail"] = detail
        });
        Console.WriteLine($"{outcome.Status.ToUpperInvariant(),-6} {Rid} {id} ({seconds:F1} s): {detail}");
        Save();
    }

    private void Save()
    {
        root["finished_at"] = Smoke.Now();
        Directory.CreateDirectory(ResultDirectory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, root.ToJsonString(Smoke.Indented));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>A spaceneth dev-chain node started from a package, with its console captured to a log file.</summary>
sealed class Node(Process process, StreamWriter writer, Task drain, string logPath, int port) : IAsyncDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromMinutes(2);

    internal static Node Start(string executable, string dataDirectory, string logPath)
    {
        var rpcPort = Smoke.FreePort();
        var p2pPort = Smoke.FreePort();
        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // On Windows the node gets its own hidden console, so Ctrl+C can reach it without reaching this process.
            CreateNoWindow = true,
            WorkingDirectory = dataDirectory
        };
        foreach (var argument in new[]
        {
            "-c", "spaceneth_persistent", "-dd", dataDirectory, "--Merge.Enabled", "false",
            "--JsonRpc.Host", "127.0.0.1", "--JsonRpc.Port", rpcPort.ToString(CultureInfo.InvariantCulture),
            "--Network.P2PPort", p2pPort.ToString(CultureInfo.InvariantCulture),
            "--Network.DiscoveryPort", p2pPort.ToString(CultureInfo.InvariantCulture)
        })
            start.ArgumentList.Add(argument);
        start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(dataDirectory, "bundle");
        var writer = new StreamWriter(logPath, append: true) { AutoFlush = true };
        var synchronized = TextWriter.Synchronized(writer);
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch
        {
            writer.Dispose();
            throw;
        }
        var drain = Task.WhenAll(Copy(process.StandardOutput, synchronized), Copy(process.StandardError, synchronized));
        return new Node(process, writer, drain, logPath, rpcPort);
    }

    private static async Task Copy(StreamReader reader, TextWriter writer)
    {
        while (await reader.ReadLineAsync() is { } line) writer.WriteLine(line);
    }

    internal async Task<Outcome> WaitReady()
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < ReadyTimeout)
        {
            if (process.HasExited) return Outcome.Fail($"exited with code {process.ExitCode} before RPC answered; log: {Tail()}");
            try
            {
                await Rpc("eth_chainId");
                return Outcome.Pass($"RPC answered on 127.0.0.1:{port} after {watch.Elapsed.TotalSeconds:F0} s");
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or RpcException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
        return Outcome.Fail($"RPC did not answer within {ReadyTimeout.TotalSeconds:F0} s; log: {Tail()}");
    }

    internal async Task<JsonNode?> Rpc(string method, params JsonNode?[] parameters)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = new JsonArray(parameters) };
        using var content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync($"http://127.0.0.1:{port}/", content);
        var reply = JsonNode.Parse(await response.Content.ReadAsStringAsync())?.AsObject()
            ?? throw new RpcException($"{method}: empty response, HTTP {(int)response.StatusCode}");
        if (reply["error"] is { } error) throw new RpcException($"{method}: {error.ToJsonString()}");
        return reply["result"];
    }

    /// <summary>Asks for block <paramref name="number"/> through evm_mine and returns its hash once the node reports it.</summary>
    internal async Task<(Outcome Outcome, string? Hash)> Mine(long number)
    {
        // RPC can answer a moment before the dev producer starts, and a trigger sent before then is dropped, so it repeats
        var watch = Stopwatch.StartNew();
        var triggers = 0;
        long head;
        do
        {
            var mined = await Rpc("evm_mine");
            triggers++;
            if (mined?.GetValueKind() != JsonValueKind.True) return (Outcome.Fail($"evm_mine returned {mined?.ToJsonString() ?? "null"}"), null);
            var poll = Stopwatch.StartNew();
            while ((head = Smoke.Quantity(await Rpc("eth_blockNumber"))) < number && poll.Elapsed < TimeSpan.FromSeconds(3))
                await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
        while (head < number && watch.Elapsed < TimeSpan.FromSeconds(30));
        if (head < number) return (Outcome.Fail($"head stayed at {head} for 30 s and {triggers} evm_mine calls; log: {Tail()}"), null);
        var hash = (string?)(await Rpc("eth_getBlockByNumber", $"0x{number:x}", false))?["hash"];
        return hash is null
            ? (Outcome.Fail($"eth_getBlockByNumber({number}) returned no block"), null)
            : (Outcome.Pass($"block {number} {hash} after {triggers} evm_mine call(s)"), hash);
    }

    /// <summary>Stops the node the way an operator does (SIGTERM, or Ctrl+C on Windows) and checks it shut down cleanly.</summary>
    internal async Task<Outcome> Stop()
    {
        if (process.HasExited) return Outcome.Fail($"had already exited with code {process.ExitCode}; log: {Tail()}");
        var windows = OperatingSystem.IsWindows();
        var signal = windows ? "Ctrl+C" : "SIGTERM";
        var expectedCode = windows ? 130 : 143;
        var watch = Stopwatch.StartNew();
        try
        {
            var signalError = windows ? WindowsConsole.SendCtrlC(process.Id) : Terminate(process.Id);
            if (signalError is not null) return Outcome.Error(signalError);
            using var timeout = new CancellationTokenSource(StopTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                return Outcome.Fail($"still running {StopTimeout.TotalSeconds:F0} s after {signal}; log: {Tail()}");
            }
        }
        finally
        {
            if (windows) WindowsConsole.Detach();
        }
        await drain;
        var log = ReadLog();
        var problems = new List<string>();
        if (process.ExitCode != expectedCode) problems.Add($"exit code {process.ExitCode}, expected {expectedCode} after {signal}");
        if (!log.Contains("Nethermind is shut down", StringComparison.Ordinal))
            problems.Add(log.Contains("Failed to load logging configuration file", StringComparison.Ordinal)
                ? "'Nethermind is shut down' not logged because the node could not load its logging configuration (NLog.config)"
                : "'Nethermind is shut down' not logged");
        return problems.Count == 0
            ? Outcome.Pass($"exit {process.ExitCode} {watch.Elapsed.TotalSeconds:F1} s after {signal}, shutdown logged")
            : Outcome.Fail($"{string.Join("; ", problems)}; log: {Tail()}");
    }

    private static string? Terminate(int processId) =>
        Kill(processId, 15) == 0 ? null : $"kill({processId}, SIGTERM) failed with errno {Marshal.GetLastPInvokeError()}";

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int processId, int signal);

    /// <summary>The node log without the console colour codes, which split logged phrases.</summary>
    private string ReadLog()
    {
        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return Smoke.AnsiEscape().Replace(reader.ReadToEnd(), "");
    }

    internal string Tail() => string.Join(" | ", ReadLog().Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(6).Select(line => line.Trim()));

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
        await drain;
        await writer.DisposeAsync();
        process.Dispose();
    }
}

/// <summary>Delivers Ctrl+C to a process that owns its own console, as a Windows operator stopping the node does.</summary>
static class WindowsConsole
{
    internal static string? SendCtrlC(int processId)
    {
        FreeConsole();
        if (!AttachConsole((uint)processId)) return $"AttachConsole({processId}) failed with error {Marshal.GetLastPInvokeError()}";
        // Children inherit the ignore flag, so Detach clears it once the target has exited, before the next node starts.
        SetConsoleCtrlHandler(IntPtr.Zero, true);
        return GenerateConsoleCtrlEvent(0, 0) ? null : $"GenerateConsoleCtrlEvent failed with error {Marshal.GetLastPInvokeError()}";
    }

    internal static void Detach()
    {
        FreeConsole();
        SetConsoleCtrlHandler(IntPtr.Zero, false);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
}

/// <summary>Serves one package over loopback HTTP, as WinGet installs only from a URL.</summary>
sealed class PackageServer(HttpListener listener, string file) : IDisposable
{
    internal string Url { get; } = $"{listener.Prefixes.Single()}{Path.GetFileName(file)}";

    internal static PackageServer Start(string file)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{Smoke.FreePort()}/");
        listener.Start();
        var server = new PackageServer(listener, file);
        _ = server.Serve();
        return server;
    }

    private async Task Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
            {
                return;
            }
            using var response = context.Response;
            if (context.Request.Url?.AbsolutePath != "/" + Path.GetFileName(file))
            {
                response.StatusCode = 404;
                continue;
            }
            response.ContentType = "application/zip";
            response.ContentLength64 = new FileInfo(file).Length;
            if (context.Request.HttpMethod == "HEAD") continue;
            await using var stream = File.OpenRead(file);
            try
            {
                await stream.CopyToAsync(response.OutputStream);
            }
            catch (HttpListenerException)
            {
                // The client closed the connection; it retries or reports the failure itself.
            }
        }
    }

    public void Dispose() => listener.Close();
}

static partial class Smoke
{
    internal const string Schema = "relab.platform-smoke/1";
    internal const string SummarySchema = "relab.platform-smoke-summary/1";
    internal static readonly string[] Rids = ["linux-x64", "linux-arm64", "win-x64", "win-arm64", "osx-x64", "osx-arm64"];
    internal static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly string[] NodeSteps =
        ["unpack", "version", "binary_arch", "devchain.start", "rpc.chain_id", "rpc.client_version", "devchain.mine", "stop",
         "reopen.start", "reopen.state", "reopen.mine", "reopen.stop"];
    private static readonly string[] WingetSteps = ["winget.manifest", "winget.validate", "winget.install", "winget.run", "winget.uninstall"];
    private static readonly string[] BrewSteps = ["brew.render", "brew.audit", "brew.install", "brew.run", "brew.uninstall"];
    private static readonly string[] BuildSteps = ["build.release", "build.archive", "winget.update_compat"];
    private static readonly HttpClient Web = CreateWebClient();

    internal const string Usage = """
        Usage: dotnet run --file scripts/platform-smoke.cs -- <subcommand> [--option value]...
          record        --result F --rid build --sha S --step ID --outcome success|failure|cancelled|skipped [--tree DIR] [--detail TEXT]
          winget-compat --result F --rid build --sha S --tree DIR [--baseline VERSION]
          run           --result F --rid RID --sha S --checked-out-sha S --version V --chain-id HEX --package-dir DIR --work DIR [--runner-label L] [--planted RID]
          winget        --result F --rid win-* --sha S --checked-out-sha S --version V --chain-id HEX --package-dir DIR --work DIR
          brew          --result F --rid osx-* --sha S --checked-out-sha S --version V --chain-id HEX --package-dir DIR --work DIR
          verdict       --result F                     exit 1 unless every expected step passed or warned
          merge         --sha S --in DIR --out F       merge every result.json under DIR, filling missing ones as nodata
        --checked-out-sha is the commit the build job checked out and packaged; a mismatch with --sha is an error.
        Statuses: pass, warn, fail, nodata (no evidence: not run, tool missing), error (harness failure).
        """;

    [GeneratedRegex("^[0-9a-f]{40}$")]
    internal static partial Regex ShaPattern();

    [GeneratedRegex(@"^(?<key>[A-Za-z][A-Za-z ]*):[ \t]+(?<value>.*)$", RegexOptions.Multiline)]
    private static partial Regex VersionLine();

    [GeneratedRegex(@"""[^""]*""|\S+")]
    private static partial Regex ShellToken();

    // archive.sh names Windows packages either "$PACKAGE_PREFIX-windows-x64.zip" (2.3.0) or "archive win-x64 windows-x64" (master)
    [GeneratedRegex(@"\bwindows-(?<arch>[a-z0-9]+)(?=\.zip\b|\s|$)")]
    private static partial Regex WindowsZip();

    [GeneratedRegex(@"\S+://\S+|\b\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?\b|\b[0-9a-f]{64}\b")]
    private static partial Regex AuditNoise();

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    internal static partial Regex AnsiEscape();

    internal static string Now() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    internal static JsonObject RunInfo()
    {
        var server = Environment.GetEnvironmentVariable("GITHUB_SERVER_URL");
        var repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY");
        var runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
        return new JsonObject
        {
            ["id"] = runId ?? "",
            ["attempt"] = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") ?? "",
            ["url"] = server is null || repository is null || runId is null ? "" : $"{server}/{repository}/actions/runs/{runId}"
        };
    }

    internal static Dictionary<string, string> Options(string[] arguments)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < arguments.Length; i += 2)
        {
            if (!arguments[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= arguments.Length)
                throw new ArgumentException($"expected '--option value', got '{arguments[i]}'");
            options[arguments[i][2..]] = arguments[i + 1];
        }
        return options;
    }

    internal static string Required(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && value.Length > 0 ? value : throw new ArgumentException($"--{name} is required");

    internal static string[] Expected(string rid) => rid switch
    {
        "build" => BuildSteps,
        _ when rid.StartsWith("win-", StringComparison.Ordinal) => [.. NodeSteps, .. WingetSteps],
        _ when rid.StartsWith("osx-", StringComparison.Ordinal) => [.. NodeSteps, .. BrewSteps],
        _ => NodeSteps
    };

    private static (string Os, string Arch) SplitRid(string rid) => (rid[..rid.IndexOf('-')], rid[(rid.IndexOf('-') + 1)..]);

    private static string? RunnerMismatch(string rid)
    {
        var os = OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsWindows() ? "win" : "other";
        var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        return $"{os}-{arch}" == rid ? null : $"runner is {os}-{arch}, not {rid}";
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static long Quantity(JsonNode? value) =>
        long.Parse(((string?)value ?? throw new RpcException("expected a hex quantity, got null")).AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static HttpClient CreateWebClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("nethermind-cutoff-platform-smoke");
        return client;
    }

    private static async Task<string> Fetch(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var token = Environment.GetEnvironmentVariable("GH_TOKEN");
        if (url.StartsWith("https://api.github.com/", StringComparison.Ordinal) && !string.IsNullOrEmpty(token))
            request.Headers.Authorization = new("Bearer", token);
        using var response = await Web.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<(int Code, string Output)> Exec(string executable, string[] arguments, TimeSpan timeout, string? workingDirectory = null)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            var (code, output, error) = await ScriptProcess.Run(executable, arguments, cancellation.Token, workingDirectory: workingDirectory);
            return (code, output + error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"{Path.GetFileName(executable)} {string.Join(' ', arguments)} did not finish within {timeout.TotalMinutes:F0} min");
        }
    }

    private static string TailOf(string output, int lines = 8) =>
        string.Join(" | ", output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).Where(line => line.Length > 0).TakeLast(lines));

    private static string? FindOnPath(string name)
    {
        var names = OperatingSystem.IsWindows() ? new[] { name + ".exe", name + ".cmd" } : new[] { name };
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var candidate in names)
                if (File.Exists(Path.Combine(directory, candidate))) return Path.Combine(directory, candidate);
        return null;
    }

    private static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string? FindZip(string directory) =>
        Directory.Exists(directory) && Directory.GetFiles(directory, "*.zip") is [var zip] ? Path.GetFullPath(zip) : null;

    private static string ExecutablePath(string directory, string rid) =>
        Path.Combine(directory, rid.StartsWith("win-", StringComparison.Ordinal) ? "nethermind.exe" : "nethermind");

    /// <summary>Checks the dev chain reports the chain ID that the build job read from the tested tree's spaceneth chainspec.</summary>
    private static async Task<Outcome> CheckChainId(Part part, Node node)
    {
        var expected = part.Get("chain_id");
        if (expected.Length == 0) return Outcome.NoData("the build job reported no spaceneth chain ID to compare with");
        var actual = Quantity(await node.Rpc("eth_chainId"));
        return actual == Quantity(expected) ? Outcome.Pass($"eth_chainId {actual}") : Outcome.Fail($"eth_chainId {actual}, the spaceneth chainspec says {Quantity(expected)}");
    }

    private static Part OpenFor(IReadOnlyDictionary<string, string> options, string prefix)
    {
        var part = Part.Open(options);
        if (part.Rid == "build" || !part.Rid.StartsWith(prefix, StringComparison.Ordinal))
            throw new ArgumentException($"this subcommand needs a {prefix}* platform rid, not {part.Rid}");
        if (part.Version.Length == 0) throw new ArgumentException("--version is required");
        if (part.Get("checked_out_sha") != part.Sha) part.Block($"the packages were built from '{part.Get("checked_out_sha")}', not {part.Sha}", "error");
        if (RunnerMismatch(part.Rid) is { } mismatch) part.Block(mismatch, "error");
        return part;
    }

    internal static async Task<int> Record(IReadOnlyDictionary<string, string> options)
    {
        var part = Part.Open(options);
        var step = Required(options, "step");
        if (options.TryGetValue("tree", out var tree)) part.Set("checked_out_sha", (await Exec("git", ["-C", tree, "rev-parse", "HEAD"], TimeSpan.FromMinutes(1))).Output.Trim());
        var detail = options.GetValueOrDefault("detail", "");
        var outcome = Required(options, "outcome") switch
        {
            _ when part.Get("checked_out_sha") is var checkedOut && checkedOut.Length > 0 && checkedOut != part.Sha =>
                Outcome.Error($"checked out {checkedOut}, not {part.Sha}"),
            "success" => Outcome.Pass(detail),
            "failure" => Outcome.Fail(detail.Length > 0 ? detail : "step failed; see the job log"),
            "cancelled" or "skipped" => Outcome.NoData($"step {options["outcome"]}"),
            var other => throw new ArgumentException($"unknown outcome '{other}'")
        };
        part.Add(step, outcome, 0);
        return 0;
    }

    /// <summary>
    /// Replays the publish-packages WinGet step against the manifest it would update: wingetcreate update rejects a
    /// different number of installer URLs than the published manifest has (2.3.0, publish-packages run 46913605633).
    /// </summary>
    internal static async Task<int> WingetCompat(IReadOnlyDictionary<string, string> options)
    {
        var part = Part.Open(options);
        var tree = Required(options, "tree");
        await part.Step("winget.update_compat", async () =>
        {
            var workflow = await File.ReadAllTextAsync(Path.Combine(tree, ".github/workflows/publish-packages.yml"));
            var archive = await File.ReadAllTextAsync(Path.Combine(tree, "scripts/build/archive.sh"));
            var command = workflow.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Contains("wingetcreate update", StringComparison.Ordinal));
            if (command is null) return Outcome.NoData("publish-packages.yml has no 'wingetcreate update' command to model");
            var tokens = ShellToken().Matches(command).Select(match => match.Value).ToArray();
            var urlIndex = Array.IndexOf(tokens, "-u");
            if (urlIndex < 0) return Outcome.NoData($"cannot find the -u installer URLs in: {command}");
            var urls = tokens.Skip(urlIndex + 1).TakeWhile(token => !token.StartsWith('-')).ToArray();
            var passedArchs = urls.Select(url => url.Trim('"').Split('|') is [_, var arch] ? arch.ToLowerInvariant() : "(detected)").ToArray();
            var builtArchs = WindowsZip().Matches(archive).Select(match => match.Groups["arch"].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
            if (builtArchs.Length == 0) return Outcome.Error("cannot find the Windows packages in scripts/build/archive.sh");
            var (version, installer) = await PublishedWinget(options.GetValueOrDefault("baseline"));
            var published = installer.Split('\n').Select(line => line.Trim()).ToArray();
            var publishedUrls = published.Where(line => line.StartsWith("InstallerUrl:", StringComparison.Ordinal)).Distinct().Count();
            var publishedArchs = published.Where(line => line.StartsWith("- Architecture:", StringComparison.Ordinal)).Select(line => line[15..].Trim()).ToArray();
            var facts = $"published manifest {version} has {publishedUrls} installer URL(s) [{string.Join(", ", publishedArchs)}]; " +
                $"publish-packages passes {urls.Length} [{string.Join(", ", passedArchs)}]; archive.sh builds windows [{string.Join(", ", builtArchs)}]";
            if (publishedUrls != urls.Length)
                return Outcome.Fail($"wingetcreate update will fail: 'Updating a manifest is only supported with the same number of installer URLs'; {facts}");
            var unpublished = builtArchs.Where(arch => !passedArchs.Contains(arch) && !passedArchs.Contains("(detected)")).ToArray();
            return unpublished.Length > 0
                ? Outcome.Warn($"built but never submitted to WinGet: {string.Join(", ", unpublished)}; {facts}")
                : Outcome.Pass(facts);
        });
        return 0;
    }

    /// <summary>The newest (or the given) published Nethermind.Nethermind version and its installer manifest.</summary>
    private static async Task<(string Version, string Installer)> PublishedWinget(string? baseline)
    {
        var version = baseline;
        if (string.IsNullOrEmpty(version))
        {
            var listing = JsonNode.Parse(await Fetch("https://api.github.com/repos/microsoft/winget-pkgs/contents/manifests/n/Nethermind/Nethermind"))!.AsArray();
            version = listing
                .Where(entry => (string?)entry!["type"] == "dir")
                .Select(entry => (string)entry!["name"]!)
                .Select(name => (Name: name, Parsed: System.Version.TryParse(name.Split('-')[0], out var parsed) ? parsed : null))
                .Where(entry => entry.Parsed is not null)
                .MaxBy(entry => entry.Parsed).Name
                ?? throw new InvalidDataException("microsoft/winget-pkgs lists no Nethermind.Nethermind version");
        }
        var installer = await Fetch(WingetRaw(version, "installer"));
        return (version, installer.ReplaceLineEndings("\n"));
    }

    private static string WingetRaw(string version, string kind) =>
        $"https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/n/Nethermind/Nethermind/{version}/Nethermind.Nethermind{(kind.Length == 0 ? "" : "." + kind)}.yaml";

    internal static async Task<int> RunNode(IReadOnlyDictionary<string, string> options)
    {
        var part = OpenFor(options, "");
        var work = Path.GetFullPath(Required(options, "work"));
        var logs = Path.Combine(part.ResultDirectory, "logs");
        var package = Path.Combine(work, "package");
        var zip = FindZip(Required(options, "package-dir"));
        var executable = ExecutablePath(package, part.Rid);
        if (!await part.Step("unpack", async () =>
        {
            if (zip is null) return Outcome.NoData($"expected exactly one package zip in {options["package-dir"]}");
            Directory.CreateDirectory(package);
            var (code, output) = OperatingSystem.IsWindows()
                ? await Exec("tar", ["-xf", zip, "-C", package], TimeSpan.FromMinutes(5))
                : await Exec("unzip", ["-q", "-o", zip, "-d", package], TimeSpan.FromMinutes(5));
            if (code != 0) return Outcome.Fail($"extracting {Path.GetFileName(zip)} failed ({code}): {TailOf(output)}");
            var entries = string.Join(", ", Directory.EnumerateFileSystemEntries(package).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            return File.Exists(executable)
                ? Outcome.Pass($"{Path.GetFileName(zip)} sha256 {Sha256(zip)}; top level: {entries}")
                : Outcome.Fail($"{Path.GetFileName(executable)} missing from {Path.GetFileName(zip)}; top level: {entries}");
        }))
            part.Block("not run: unpack did not pass");
        await part.Step("version", () => CheckVersion(executable, part.Rid, part.Version, part.Sha));
        await part.Step("binary_arch", () => CheckBinary(executable, part.Rid));
        await Lifecycle(part, executable, Path.Combine(work, "data"), logs);
        return 0;
    }

    private static async Task<Outcome> CheckVersion(string executable, string rid, string version, string sha)
    {
        int code;
        string output;
        try
        {
            (code, output) = await Exec(executable, ["--version"], TimeSpan.FromMinutes(3));
        }
        catch (Win32Exception exception)
        {
            return Outcome.Fail($"cannot execute {Path.GetFileName(executable)}: {exception.Message}");
        }
        catch (TimeoutException exception)
        {
            return Outcome.Fail(exception.Message);
        }
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var match in VersionLine().Matches(output).Cast<Match>()) fields.TryAdd(match.Groups["key"].Value.Trim(), match.Groups["value"].Value.Trim());
        var (os, arch) = SplitRid(rid);
        var expected = new Dictionary<string, string>
        {
            ["Version"] = $"{version}+{sha[..8]}",
            ["Commit"] = sha,
            ["Platform"] = $"{os switch { "linux" => "Linux", "osx" => "macOS", _ => "Windows" }} {arch}"
        };
        var problems = expected
            .Where(pair => fields.GetValueOrDefault(pair.Key) != pair.Value)
            .Select(pair => $"{pair.Key} '{fields.GetValueOrDefault(pair.Key) ?? "(missing)"}', expected '{pair.Value}'")
            .ToList();
        if (code != 0) problems.Insert(0, $"exit code {code}");
        return problems.Count == 0
            ? Outcome.Pass($"{fields["Version"]} {fields["Platform"]} {fields.GetValueOrDefault("Runtime")}")
            : Outcome.Fail($"{string.Join("; ", problems)}; output: {TailOf(output)}");
    }

    /// <summary>Reads the executable header, which tells a wrong-RID publish apart even when the runner can emulate it.</summary>
    private static Outcome CheckBinary(string executable, string rid)
    {
        var header = new byte[4096];
        int read;
        using (var stream = File.OpenRead(executable)) read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        var (format, machine) = Identify(header.AsSpan(0, read));
        var (os, arch) = SplitRid(rid);
        var expectedFormat = os switch { "linux" => "ELF", "osx" => "Mach-O", _ => "PE" };
        return format == expectedFormat && machine == arch
            ? Outcome.Pass($"{Path.GetFileName(executable)} is {format} {machine}")
            : Outcome.Fail($"{Path.GetFileName(executable)} is {format} {machine}; {rid} needs {expectedFormat} {arch}");
    }

    private static (string Format, string Machine) Identify(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 20 && header[..4].SequenceEqual("\u007FELF"u8))
            return ("ELF", Machine(BinaryPrimitives.ReadUInt16LittleEndian(header[18..])));
        if (header.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(header) == 0xFEEDFACF)
            return ("Mach-O", BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) switch
            {
                0x01000007 => "x64",
                0x0100000C => "arm64",
                var cpu => $"cputype 0x{cpu:x}"
            });
        if (header.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(header) == 0xCAFEBABE) return ("Mach-O universal", "multiple");
        if (header.Length >= 0x40 && header[0] == 'M' && header[1] == 'Z')
        {
            var pe = BinaryPrimitives.ReadInt32LittleEndian(header[0x3C..]);
            if (pe > 0 && pe + 6 <= header.Length && header.Slice(pe, 4).SequenceEqual("PE\0\0"u8))
                return ("PE", Machine(BinaryPrimitives.ReadUInt16LittleEndian(header[(pe + 4)..])));
        }
        return ("unknown format", "");
    }

    private static string Machine(ushort machine) => machine switch
    {
        0x3E or 0x8664 => "x64",
        0xB7 or 0xAA64 => "arm64",
        _ => $"machine 0x{machine:x}"
    };

    /// <summary>Start, RPC identity, one block, graceful stop, reopen of the same database, another block, graceful stop.</summary>
    private static async Task Lifecycle(Part part, string executable, string data, string logs)
    {
        var (os, arch) = SplitRid(part.Rid);
        // The version postfix between the commit and the platform (e.g. -fit for the flat layout) depends on configuration
        var clientHead = $"Nethermind/v{part.Version}+{part.Sha[..8]}";
        var clientPlatform = $"/{os switch { "linux" => "linux", "osx" => "macos", _ => "windows" }}-{arch}/dotnet";
        Node? node = null;
        string? firstBlock = null;
        try
        {
            if (!await part.Step("devchain.start", () => StartNode(executable, data, Path.Combine(logs, "devchain.log"), started => node = started)))
                part.Block("not run: devchain.start did not pass");
            await part.Step("rpc.chain_id", () => CheckChainId(part, node!));
            await part.Step("rpc.client_version", async () =>
            {
                var version = (string?)await node!.Rpc("web3_clientVersion") ?? "";
                return version.StartsWith(clientHead, StringComparison.Ordinal) && version.IndexOf('/', clientHead.Length) is var slash and >= 0
                    && version.AsSpan(slash).StartsWith(clientPlatform, StringComparison.Ordinal)
                    ? Outcome.Pass(version)
                    : Outcome.Fail($"web3_clientVersion '{version}', expected '{clientHead}[postfix]{clientPlatform}...'");
            });
            await part.Step("devchain.mine", async () =>
            {
                (var outcome, firstBlock) = await node!.Mine(1);
                return outcome;
            });
            if (!await part.Step("stop", () => node!.Stop())) part.Block("not run: stop did not pass");
            if (node is not null) await node.DisposeAsync();
            node = null;
            if (!await part.Step("reopen.start", () => StartNode(executable, data, Path.Combine(logs, "reopen.log"), started => node = started)))
                part.Block("not run: reopen.start did not pass");
            await part.Step("reopen.state", async () =>
            {
                if (firstBlock is null) return Outcome.NoData("not run: devchain.mine produced no block to look for");
                var head = Quantity(await node!.Rpc("eth_blockNumber"));
                var hash = (string?)(await node.Rpc("eth_getBlockByNumber", "0x1", false))?["hash"];
                return head >= 1 && hash == firstBlock
                    ? Outcome.Pass($"head {head}, block 1 {hash} kept across the restart")
                    : Outcome.Fail($"after reopen head {head}, block 1 {hash ?? "missing"}, expected {firstBlock}");
            });
            await part.Step("reopen.mine", async () =>
            {
                var head = Quantity(await node!.Rpc("eth_blockNumber"));
                return (await node.Mine(head + 1)).Outcome;
            });
            await part.Step("reopen.stop", () => node!.Stop());
        }
        finally
        {
            if (node is not null) await node.DisposeAsync();
        }
    }

    /// <summary>Starts a node and waits for RPC; an executable the OS refuses to run is a package failure, not a harness error.</summary>
    private static async Task<Outcome> StartNode(string executable, string data, string log, Action<Node> started)
    {
        Node node;
        try
        {
            node = Node.Start(executable, data, log);
        }
        catch (Win32Exception exception)
        {
            return Outcome.Fail($"cannot execute {Path.GetFileName(executable)}: {exception.Message}");
        }
        started(node);
        return await node.WaitReady();
    }

    /// <summary>Runs an installed copy: --version, then the dev chain until RPC answers with the right chain ID, then a graceful stop.</summary>
    private static async Task<Outcome> QuickRun(Part part, string executable, string work, string log)
    {
        var version = await CheckVersion(executable, part.Rid, part.Version, part.Sha);
        if (version.Status != "pass") return version with { Detail = $"--version: {version.Detail}" };
        await using var node = Node.Start(executable, Path.Combine(work, Path.GetFileNameWithoutExtension(log)), log);
        var ready = await node.WaitReady();
        if (ready.Status != "pass") return ready;
        var chainId = await CheckChainId(part, node);
        var stop = await node.Stop();
        if (chainId.Status != "pass") return chainId;
        return stop.Status != "pass" ? stop with { Detail = $"stop: {stop.Detail}" } : Outcome.Pass($"{executable}: {version.Detail}; dev chain up ({chainId.Detail}) and stopped");
    }

    /// <summary>Generates the manifest publish-packages would submit, then validates, installs, runs and uninstalls it.</summary>
    internal static async Task<int> Winget(IReadOnlyDictionary<string, string> options)
    {
        var part = OpenFor(options, "win-");
        var work = Path.GetFullPath(Required(options, "work"));
        var manifest = Path.Combine(work, "winget-manifest");
        var arch = SplitRid(part.Rid).Arch;
        var zip = FindZip(Required(options, "package-dir"));
        if (zip is null) part.Block($"expected exactly one package zip in {options["package-dir"]}");
        using var server = zip is null ? null : PackageServer.Start(zip);
        var winget = FindOnPath("winget");
        if (!await part.Step("winget.manifest", async () =>
        {
            var (published, installer) = await PublishedWinget(null);
            var locale = (await Fetch(WingetRaw(published, "locale.en-US"))).ReplaceLineEndings("\n");
            var versionManifest = (await Fetch(WingetRaw(published, ""))).ReplaceLineEndings("\n");
            Directory.CreateDirectory(manifest);
            await File.WriteAllTextAsync(Path.Combine(manifest, "Nethermind.Nethermind.installer.yaml"), RenderInstaller(installer, part.Version, arch, server!.Url, Sha256(zip!)));
            await File.WriteAllTextAsync(Path.Combine(manifest, "Nethermind.Nethermind.locale.en-US.yaml"),
                SetVersion(locale, part.Version).Replace($"/releases/tag/{published}", $"/releases/tag/{part.Version}", StringComparison.Ordinal));
            await File.WriteAllTextAsync(Path.Combine(manifest, "Nethermind.Nethermind.yaml"), SetVersion(versionManifest, part.Version));
            return Outcome.Pass($"rendered from published {published} for {arch}, installer {server.Url}");
        }))
            part.Block("not run: winget.manifest did not pass");
        if (winget is null) part.Block("winget is not installed on this runner");
        await part.Step("winget.validate", async () =>
        {
            var (code, output) = await Exec(winget!, ["validate", "--manifest", manifest, "--disable-interactivity"], TimeSpan.FromMinutes(5));
            if (output.Contains("with warnings", StringComparison.OrdinalIgnoreCase)) return Outcome.Warn(TailOf(output));
            return code == 0 ? Outcome.Pass(TailOf(output, 2)) : Outcome.Fail($"exit 0x{code:X8}: {TailOf(output)}");
        });
        var links = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "nethermind.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinGet", "Links", "nethermind.exe")
        };
        if (!await part.Step("winget.install", async () =>
        {
            var (settingsCode, settings) = await Exec(winget!, ["settings", "--enable", "LocalManifestFiles"], TimeSpan.FromMinutes(2));
            if (settingsCode != 0) return Outcome.Error($"cannot enable LocalManifestFiles (exit 0x{settingsCode:X8}): {TailOf(settings)}");
            var (code, output) = await Exec(winget!,
                ["install", "--manifest", manifest, "--silent", "--disable-interactivity", "--accept-package-agreements", "--accept-source-agreements"],
                TimeSpan.FromMinutes(15));
            if (code != 0) return Outcome.Fail($"exit 0x{code:X8}: {TailOf(output)}");
            return links.FirstOrDefault(File.Exists) is { } link
                ? Outcome.Pass($"installed; command alias {link}")
                : Outcome.Fail($"winget reported success but no nethermind.exe alias exists in {string.Join(" or ", links)}");
        }))
            part.Block("not run: winget.install did not pass");
        await part.Step("winget.run", () => QuickRun(part, links.First(File.Exists), work, Path.Combine(part.ResultDirectory, "logs", "winget-run.log")));
        await part.Step("winget.uninstall", async () =>
        {
            var (code, output) = await Exec(winget!, ["uninstall", "--manifest", manifest, "--silent", "--disable-interactivity", "--accept-source-agreements"], TimeSpan.FromMinutes(10));
            if (code != 0) return Outcome.Fail($"exit 0x{code:X8}: {TailOf(output)}");
            return links.FirstOrDefault(File.Exists) is { } left ? Outcome.Fail($"uninstall left {left}") : Outcome.Pass("uninstalled; command alias removed");
        });
        return 0;
    }

    private static string SetVersion(string manifest, string version) =>
        string.Join('\n', manifest.Split('\n').Select(line => line.StartsWith("PackageVersion:", StringComparison.Ordinal) ? $"PackageVersion: {version}" : line));

    /// <summary>The published installer manifest with its version and its installer list replaced by this package's.</summary>
    private static string RenderInstaller(string published, string version, string arch, string url, string sha256)
    {
        var lines = published.Split('\n');
        var output = new List<string>();
        for (var i = 0; i < lines.Length;)
        {
            var line = lines[i];
            if (line.StartsWith("ReleaseDate:", StringComparison.Ordinal))
            {
                i++;
                continue;
            }
            if (line != "Installers:")
            {
                output.Add(line.StartsWith("PackageVersion:", StringComparison.Ordinal) ? $"PackageVersion: {version}" : line);
                i++;
                continue;
            }
            var installers = new List<List<string>>();
            for (i++; i < lines.Length && (lines[i].StartsWith("- ", StringComparison.Ordinal) || lines[i].StartsWith("  ", StringComparison.Ordinal)); i++)
            {
                if (lines[i].StartsWith("- ", StringComparison.Ordinal)) installers.Add([]);
                if (installers.Count == 0) throw new InvalidDataException("the published Installers list does not start with an installer");
                installers[^1].Add(lines[i]);
            }
            // Per-installer fields, e.g. the VC++ redistributable dependency, carry over from the published installer of this architecture.
            var template = installers.FirstOrDefault(installer => installer[0] == $"- Architecture: {arch}") ?? [];
            output.AddRange(["Installers:", $"- Architecture: {arch}", $"  InstallerUrl: {url}", $"  InstallerSha256: {sha256}"]);
            output.AddRange(template.Skip(1).Where(field => !field.StartsWith("  InstallerUrl:", StringComparison.Ordinal) && !field.StartsWith("  InstallerSha256:", StringComparison.Ordinal)));
        }
        return string.Join('\n', output);
    }

    /// <summary>Renders the Homebrew formula as publish-packages does, audits it against the published one, installs it from a local tap.</summary>
    internal static async Task<int> Brew(IReadOnlyDictionary<string, string> options)
    {
        var part = OpenFor(options, "osx-");
        var work = Path.GetFullPath(Required(options, "work"));
        var arch = SplitRid(part.Rid).Arch;
        var zip = FindZip(Required(options, "package-dir"));
        if (zip is null) part.Block($"expected exactly one package zip in {options["package-dir"]}");
        var brew = FindOnPath("brew");
        foreach (var (name, value) in new[] { ("HOMEBREW_NO_AUTO_UPDATE", "1"), ("HOMEBREW_NO_INSTALL_CLEANUP", "1"), ("HOMEBREW_NO_ANALYTICS", "1"), ("HOMEBREW_NO_ENV_HINTS", "1") })
            Environment.SetEnvironmentVariable(name, value);
        string? published = null, release = null, local = null;
        if (!await part.Step("brew.render", async () =>
        {
            published = (await Fetch("https://raw.githubusercontent.com/NethermindEth/homebrew-nethermind/main/nethermind.rb")).ReplaceLineEndings("\n");
            var sha256 = Sha256(zip!).ToLowerInvariant();
            var releaseUrl = $"https://github.com/NethermindEth/nethermind/releases/download/{part.Version}/{Path.GetFileName(zip)}";
            release = RenderFormula(published, part.Version, arch, releaseUrl, sha256);
            local = RenderFormula(published, part.Version, arch, new Uri(zip!).AbsoluteUri, sha256);
            return release is null || local is null
                ? Outcome.Fail($"the published formula has no {(arch == "x64" ? "first" : "second")} url/sha256 line for publish-packages to update")
                : Outcome.Pass($"{arch} url {releaseUrl}, sha256 {sha256}");
        }))
            part.Block("not run: brew.render did not pass");
        if (brew is null) part.Block("brew is not installed on this runner");
        var taps = new[] { "relab/smoke", "relab/smokebase" };
        try
        {
            await part.Step("brew.audit", async () =>
            {
                foreach (var tap in taps)
                {
                    var (tapCode, tapOutput) = await Exec(brew!, ["tap-new", "--no-git", tap], TimeSpan.FromMinutes(5));
                    if (tapCode != 0) return Outcome.Error($"brew tap-new {tap} failed: {TailOf(tapOutput)}");
                }
                await WriteFormula(brew!, taps[0], release!);
                await WriteFormula(brew!, taps[1], published!);
                var (code, output) = await Exec(brew!, ["audit", "--formula", $"{taps[0]}/nethermind"], TimeSpan.FromMinutes(10));
                if (code == 0) return Outcome.Pass("brew audit clean");
                var (_, baselineOutput) = await Exec(brew!, ["audit", "--formula", $"{taps[1]}/nethermind"], TimeSpan.FromMinutes(10));
                var problems = AuditProblems(output);
                if (problems.Count == 0) return Outcome.Fail($"brew audit exit {code}: {TailOf(output)}");
                var added = problems.Except(AuditProblems(baselineOutput)).ToArray();
                return added.Length == 0
                    ? Outcome.Warn($"only problems the published formula already has: {string.Join("; ", problems)}")
                    : Outcome.Fail($"new audit problems: {string.Join("; ", added)}");
            });
            string? prefix = null, link = null;
            if (!await part.Step("brew.install", async () =>
            {
                await WriteFormula(brew!, taps[0], local!);
                var (code, output) = await Exec(brew!, ["install", "--formula", $"{taps[0]}/nethermind"], TimeSpan.FromMinutes(15));
                if (code != 0) return Outcome.Fail($"brew install exit {code}: {TailOf(output)}");
                var (prefixCode, prefixOutput) = await Exec(brew!, ["--prefix", "nethermind"], TimeSpan.FromMinutes(1));
                prefix = prefixOutput.Trim();
                if (prefixCode != 0 || !Directory.Exists(prefix)) return Outcome.Error($"brew --prefix nethermind failed: {TailOf(prefixOutput)}");
                var (rootCode, rootOutput) = await Exec(brew!, ["--prefix"], TimeSpan.FromMinutes(1));
                if (rootCode != 0) return Outcome.Error($"brew --prefix failed: {TailOf(rootOutput)}");
                link = Path.Combine(rootOutput.Trim(), "bin", "nethermind");
                using var archive = ZipFile.OpenRead(zip!);
                var packaged = archive.Entries.Select(entry => entry.FullName.Split('/')[0]).Where(name => name.Length > 0).ToHashSet(StringComparer.Ordinal);
                var missing = packaged.Where(name => !Path.Exists(Path.Combine(prefix, "bin", name))).Order(StringComparer.Ordinal).ToArray();
                return missing.Length == 0
                    ? Outcome.Pass($"installed to {prefix}, all {packaged.Count} top-level package entries present")
                    : Outcome.Warn($"installed to {prefix}; the formula does not install package entries: {string.Join(", ", missing)}");
            }))
                part.Block("not run: brew.install did not pass");
            await part.Step("brew.run", () => QuickRun(part, link!, work, Path.Combine(part.ResultDirectory, "logs", "brew-run.log")));
            await part.Step("brew.uninstall", async () =>
            {
                var (code, output) = await Exec(brew!, ["uninstall", "--formula", $"{taps[0]}/nethermind"], TimeSpan.FromMinutes(5));
                if (code != 0) return Outcome.Fail($"brew uninstall exit {code}: {TailOf(output)}");
                return Path.Exists(link) || Directory.Exists(prefix) ? Outcome.Fail($"uninstall left {link} or {prefix}") : Outcome.Pass("uninstalled");
            });
        }
        finally
        {
            if (brew is not null)
                foreach (var tap in taps)
                    await Exec(brew, ["untap", "--force", tap], TimeSpan.FromMinutes(2));
        }
        return 0;
    }

    private static async Task WriteFormula(string brew, string tap, string formula)
    {
        var (code, output) = await Exec(brew, ["--repository", tap], TimeSpan.FromMinutes(1));
        if (code != 0) throw new InvalidOperationException($"brew --repository {tap} failed: {TailOf(output)}");
        var directory = Path.Combine(output.Trim(), "Formula");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "nethermind.rb"), formula);
        // Homebrew 6 refuses to load formulae from untrusted taps (https://docs.brew.sh/Tap-Trust); older versions have no brew trust
        var (trustCode, trustOutput) = await Exec(brew, ["trust", "--formula", $"{tap}/nethermind"], TimeSpan.FromMinutes(1));
        if (trustCode != 0 && !trustOutput.Contains("Unknown command", StringComparison.Ordinal))
            throw new InvalidOperationException($"brew trust --formula {tap}/nethermind failed: {TailOf(trustOutput)}");
    }

    private static HashSet<string> AuditProblems(string output) => output.Split('\n')
        .Select(line => line.Trim())
        .Where(line => line.StartsWith("* ", StringComparison.Ordinal))
        .Select(line => AuditNoise().Replace(line[2..], "<x>"))
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>The awk/sed edits of publish-packages: version line, then the n-th url and sha256 lines (x64 first, arm64 second).</summary>
    private static string? RenderFormula(string formula, string version, string arch, string url, string sha256)
    {
        var occurrence = arch == "x64" ? 1 : 2;
        var lines = formula.Split('\n');
        var urls = 0;
        var hashes = 0;
        var replaced = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var at = line.IndexOf("version ", StringComparison.Ordinal);
            if (at >= 0) line = line[..at] + $"version \"{version}\"";
            if ((at = line.IndexOf("url", StringComparison.Ordinal)) >= 0 && ++urls == occurrence)
            {
                line = line[..at] + $"url \"{url}\"";
                replaced++;
            }
            if ((at = line.IndexOf("sha256", StringComparison.Ordinal)) >= 0 && ++hashes == occurrence)
            {
                line = line[..at] + $"sha256 \"{sha256}\"";
                replaced++;
            }
            lines[i] = line;
        }
        return replaced == 2 ? string.Join('\n', lines) : null;
    }

    private static readonly string[] StatusOrder = ["fail", "error", "nodata", "warn", "pass"];

    /// <summary>The worst status; no status at all is nodata and an unknown one is an error, so absence never reads as pass.</summary>
    private static string Worst(IEnumerable<string> statuses) =>
        StatusOrder[statuses.Select(status => Array.IndexOf(StatusOrder, status) is var rank && rank >= 0 ? rank : 1).DefaultIfEmpty(2).Min()];

    /// <summary>Every expected step of a part, in order, with missing ones as nodata; foreign-SHA results become errors.</summary>
    private static JsonArray Judge(JsonObject? part, string rid, string sha, string missingReason)
    {
        var recorded = (part?["steps"]?.AsArray() ?? []).Select(step => step!.AsObject()).ToList();
        var steps = new JsonArray();
        var foreign = part is not null && (string?)part["sha"] != sha ? $"result is for {(string?)part["sha"]}, not {sha}" : null;
        foreach (var id in Expected(rid).Concat(recorded.Select(step => (string)step["step"]!)).Distinct(StringComparer.Ordinal))
        {
            var step = recorded.LastOrDefault(candidate => (string?)candidate["step"] == id);
            steps.Add(foreign is not null || step is null
                ? new JsonObject { ["step"] = id, ["status"] = foreign is null ? "nodata" : "error", ["seconds"] = 0, ["detail"] = foreign ?? missingReason }
                : step.DeepClone());
        }
        return steps;
    }

    internal static int Verdict(IReadOnlyDictionary<string, string> options)
    {
        var path = Required(options, "result");
        var part = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))!.AsObject() : null;
        if (part is null)
        {
            Console.WriteLine($"NODATA: {path} was not written");
            return 1;
        }
        var steps = Judge(part, (string)part["rid"]!, (string)part["sha"]!, "missing: the step never recorded a result");
        foreach (var step in steps) Console.WriteLine($"{((string)step!["status"]!).ToUpperInvariant(),-6} {step["step"]}: {step["detail"]}");
        var status = Worst(steps.Select(step => (string)step!["status"]!));
        Console.WriteLine($"{part["rid"]}: {status}");
        return status is "pass" or "warn" ? 0 : 1;
    }

    internal static int Merge(IReadOnlyDictionary<string, string> options)
    {
        var sha = Required(options, "sha");
        var input = Required(options, "in");
        var parts = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (Directory.Exists(input))
            foreach (var file in Directory.GetFiles(input, "result.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject part && (string?)part["schema"] == Schema && part["rid"] is JsonValue rid)
                    parts[(string)rid!] = part;
        var merged = new JsonObject();
        var planted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rid in Rids.Prepend("build"))
        {
            parts.TryGetValue(rid, out var part);
            var steps = Judge(part, rid, sha, part is null ? "no result.json: the job was skipped, cancelled or failed before writing one" : "missing: the step never recorded a result");
            var entry = part?.DeepClone().AsObject() ?? new JsonObject { ["schema"] = Schema, ["rid"] = rid, ["sha"] = sha };
            entry["steps"] = steps;
            entry["status"] = Worst(steps.Select(step => (string)step!["status"]!));
            if ((string?)entry["planted"] is { Length: > 0 } plant) planted.Add(plant);
            merged[rid] = entry;
        }
        var status = Worst(merged.Select(pair => (string)pair.Value!["status"]!));
        var summary = new JsonObject
        {
            ["schema"] = SummarySchema,
            ["sha"] = sha,
            ["planted"] = string.Join(",", planted.Order(StringComparer.Ordinal)),
            ["status"] = status,
            ["generated_at"] = Now(),
            ["run"] = RunInfo(),
            ["parts"] = merged
        };
        var output = Required(options, "out");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, summary.ToJsonString(Indented));
        var table = new StringBuilder($"## Cutoff platform smoke `{sha}`: {status.ToUpperInvariant()}\n\n| Part | Status | Not passing |\n|---|---|---|\n");
        foreach (var (rid, part) in merged)
        {
            var bad = part!["steps"]!.AsArray().Where(step => (string?)step!["status"] is not ("pass" or "warn")).Select(step => $"{step!["step"]} {step["status"]}");
            table.Append(CultureInfo.InvariantCulture, $"| {rid} | {part["status"]} | {string.Join(", ", bad)} |\n");
        }
        Console.Write(table);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } stepSummary) File.AppendAllText(stepSummary, table.ToString());
        return status is "pass" or "warn" ? 0 : 1;
    }
}
