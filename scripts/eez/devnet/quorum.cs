#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:include ../../ci/script-process.helpers.cs

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Quorum node tests require Linux.");
var rollupx = Env("EEZ_PROFILE") == "rollupx";
using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(20));
var cancellationToken = lifetime.Token;
var upstream = Env("EEZ_UPSTREAM");
var output = Path.Combine(Env("EEZ_CI_RESULT_DIR"), "quorum");
var runtime = Env("EEZ_RUNTIME_DIR");
Directory.CreateDirectory(output);
using var images = JsonDocument.Parse(await Run("docker", ["image", "inspect", args[0]], cancellationToken));
var imageId = images.RootElement[0].GetProperty("Id").GetString()!;
using var inventoryFile = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Env("EEZ_CI_RESULT_DIR"), "test-binaries.json"), cancellationToken));
var binary = Path.Combine(upstream, inventoryFile.RootElement.GetProperty(rollupx ? "node_e2e" : "e2e").GetString()!);
if (rollupx)
{
    Environment.SetEnvironmentVariable("EEZ_TEST_PREBUILT", "true");
    Environment.SetEnvironmentVariable("EEZ_TEST_DOCKER_PROVER", "1");
    Environment.SetEnvironmentVariable("EEZ_TEST_RUNTIME_BIN_DIR", runtime);
    Environment.SetEnvironmentVariable("CARGO_MANIFEST_DIR", Path.Combine(upstream, "crates", "eez-testkit"));
}
else
{
    Environment.SetEnvironmentVariable("CARGO_BIN_EXE_eez-composer", Path.Combine(runtime, "eez-composer"));
    Environment.SetEnvironmentVariable("CARGO_BIN_EXE_eez-follower", Path.Combine(runtime, "eez-follower"));
}
var nativeSigner = Path.Combine(runtime, "eez-proof-signer");
string[] cases = rollupx
    ? ["cross_chain::attestation_quorum::two_of_three_settle_while_an_admitted_member_is_still_suspended"]
    : [
        "happy_case_quorum_two_of_two",
        "quorum_two_of_three_settles_with_an_unresponsive_attester",
        "quorum_settles_without_an_attester_signing_the_wrong_digest",
        "quorum_prover_rejects_a_foreign_rollup_identity"
    ];
var inventory = await Run(binary, ["--list", "--format", "terse", "--color", "never"], cancellationToken, upstream);
var available = inventory.Split('\n').ToHashSet(StringComparer.Ordinal);
foreach (var name in cases)
    if (!available.Contains(name + ": test"))
        throw new InvalidOperationException($"Missing upstream test: {name}");
var failures = 0;
foreach (var name in cases)
{
    var directory = Path.Combine(output, name.Replace("::", "-", StringComparison.Ordinal));
    Directory.CreateDirectory(directory);
    var container = "eez-quorum-" + Guid.NewGuid().ToString("N");
    var launcher = Path.Combine(directory, "eez-proof-signer");
    File.Copy("scripts/eez/devnet/quorum-prover.sh", launcher);
    File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    await File.WriteAllTextAsync(Path.Combine(directory, "config.json"), new JsonObject
    {
        ["image"] = imageId,
        ["profile"] = rollupx ? "rollupx" : "rollup0",
        ["runtime"] = runtime,
        ["nativeSigner"] = nativeSigner,
        ["container"] = container
    }.ToJsonString());
    Environment.SetEnvironmentVariable("EEZ_TEST_PROOF_SIGNER_BIN", launcher);
    Environment.SetEnvironmentVariable("EEZ_TEST_LOG_DIR", Path.Combine(directory, "logs"));
    var started = Stopwatch.StartNew();
    var passed = false;
    try
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(rollupx ? 8 : 3));
        var result = await ScriptProcess.Run(binary, ["--exact", name, "--test-threads=1", "--color", "never"], timeout.Token,
            echo: true, workingDirectory: upstream);
        await File.WriteAllTextAsync(Path.Combine(directory, "test.log"), result.Output + result.Error);
        if (result.Code != 0 || !Checks.OnePassed().IsMatch(result.Output))
            throw new InvalidOperationException($"Upstream test did not pass exactly once: {name}");
        using var participant = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "participant.json")));
        if (participant.RootElement.GetProperty("image").GetString() != imageId)
            throw new InvalidOperationException("Test did not use the selected candidate.");
        using var running = JsonDocument.Parse(await Run("docker", ["container", "inspect", container], cancellationToken));
        if (running.RootElement[0].GetProperty("Image").GetString() != imageId)
            throw new InvalidOperationException("Running prover image differs from the candidate.");
        if (rollupx)
        {
            var prover = await ScriptProcess.Run("docker", ["logs", container], cancellationToken);
            if (prover.Code != 0 || !(prover.Output + prover.Error).Split('\n').Any(line =>
                line.Contains("\"event_name\":\"eez.proof_signer.window_signed\"", StringComparison.Ordinal) &&
                line.Contains("\"wire\":\"prove.v2\"", StringComparison.Ordinal)))
                throw new InvalidOperationException("The Nethermind candidate did not sign a RollupX prove.v2 window.");
        }
        passed = true;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{name}: {error}");
        failures++;
    }
    finally
    {
        try
        {
            using var diagnostics = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var logs = await ScriptProcess.Run("docker", ["logs", container], diagnostics.Token);
            await File.WriteAllTextAsync(Path.Combine(directory, "prover.log"), logs.Output + logs.Error);
            var proxy = await ScriptProcess.Run("docker", ["exec", container, "cat", "/data/keystore/streaming/haproxy.log"], diagnostics.Token);
            await File.WriteAllTextAsync(Path.Combine(directory, "proxy.log"), proxy.Output + proxy.Error);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var removal = await ScriptProcess.Run("docker", ["rm", "-f", container], cleanup.Token);
            if (removal.Code != 0 && !removal.Error.Contains("No such container", StringComparison.Ordinal))
                throw new InvalidOperationException($"Could not remove owned test prover: {removal.Error}");
            await File.WriteAllTextAsync(Path.Combine(directory, "result.json"), new JsonObject
            {
                ["test"] = name,
                ["passed"] = passed,
                ["elapsedSeconds"] = started.Elapsed.TotalSeconds
            }.ToJsonString());
        }
    }
}
Console.WriteLine($"Quorum interoperability: {cases.Length - failures}/{cases.Length} passed.");
return failures == 0 ? 0 : 1;

static async Task<string> Run(string executable, string[] arguments, CancellationToken cancellationToken, string? directory = null)
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(30));
    var result = await ScriptProcess.Run(executable, arguments, timeout.Token, workingDirectory: directory);
    if (result.Code != 0) throw new InvalidOperationException($"{executable} failed: {result.Error}");
    return result.Output;
}

static string Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"Missing {name}.");

static partial class Checks
{
    [GeneratedRegex(@"test result: ok\. 1 passed; 0 failed; 0 ignored;", RegexOptions.CultureInvariant, 1000)]
    internal static partial Regex OnePassed();
}
