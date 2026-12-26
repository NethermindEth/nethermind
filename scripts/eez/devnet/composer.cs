#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:property PublishAot=false
#:include ../../ci/script-process.helpers.cs
#:include composer-builder.helpers.cs

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Settles the live RollupX devnet with the candidate composer and a mixed 2-of-3 quorum registered on L1: the candidate
// prover and two upstream ones. Each batch must be posted by the candidate's poster with a quorum of proofs; with one
// upstream prover down the candidate and the other must still settle, with both down the composer must send nothing,
// and it must settle again once one is back.
if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The composer test requires Linux.");
using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(20));
var token = lifetime.Token;
var enclave = Env("KURTOSIS_ENCLAVE");
var results = Path.Combine(Env("EEZ_CI_RESULT_DIR"), "composer");
var work = Directory.CreateTempSubdirectory("eez-composer-").FullName;
Directory.CreateDirectory(results);
var suffix = Guid.NewGuid().ToString("N")[..12];
string[] containers = ["eez-composer-" + suffix, "eez-composer-prover-" + suffix];
var report = new JsonObject();
// Quorum members, by index into the members and the upstream provers' processes.
const int Candidate = 0, UpstreamA = 1, UpstreamB = 2;
// Indexed by member; the candidate's entry stays empty, as it runs in a container.
var upstreamProvers = new Process?[3];
try
{
    var l1 = await Endpoint("el-1-reth-lighthouse", "rpc");
    var beacon = await Endpoint("cl-1-lighthouse-reth", "http");
    var builder = await Endpoint("el-2-reth-builder-lighthouse", "rbuilder-rpc");
    await using var builderProbe = new ComposerBuilderProbe(builder, FreePort(), token);
    var l2 = await Endpoint("eez-node", "l2-rpc");
    var front = await Endpoint("eez-node", "l2-xchain");
    await Run("kurtosis", ["files", "download", enclave, "eez-deployments", Path.Combine(work, "out")]);
    await Run("kurtosis", ["files", "download", enclave, "el_cl_genesis_data", Path.Combine(work, "genesis")]);
    var deployment = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var line in File.ReadLines(Path.Combine(work, "out", "deployments.env")))
        if (Checks.Assignment().Match(line) is { Success: true } assignment) deployment[assignment.Groups[1].Value] = assignment.Groups[2].Value;
    var registry = deployment["EEZ_REGISTRY_ADDRESS"];
    var manager = deployment["EEZ_ROLLUP_MANAGER_ADDRESS"];
    var l2Genesis = Path.Combine(work, "out", "l2-genesis.json");
    var l1Genesis = Path.Combine(work, "genesis", "genesis.json");
    var owner = Checks.PosterKey().Match(await File.ReadAllTextAsync(Env("KURTOSIS_ARGS_FILE"), token)).Groups[1].Value;
    if (owner.Length == 0) throw new InvalidOperationException("The devnet arguments name no deployer key.");

    // The deployer owns the manager and also posts the upstream composer's batches, so its transactions are retried
    // whenever a batch takes their nonce. Once the threshold is 2, the upstream composer, which asks one prover, stops.
    var networkProfile = (await Run("eez-genesis-block-hash", [l2Genesis, "--network-profile", l1Genesis])).Trim();
    var artifact = JsonNode.Parse(await File.ReadAllTextAsync(
        Path.Combine(Env("EEZ_UPSTREAM"), "contracts/out/ECDSAProofSystem.sol/ECDSAProofSystem.json"), token))!;
    var bytecode = artifact["bytecode"]!["object"]!.GetValue<string>();
    var members = new List<(string Key, string Attester, string System, string Vkey, int Port)>();
    for (var i = 0; i < 3; i++)
    {
        var key = NewKey();
        var attester = await Address(key);
        var constructor = (await Cast(["abi-encode", "f(address)", attester]))[2..];
        var system = (await Send(owner, l1, ["--create", bytecode + constructor]))["contractAddress"]!.GetValue<string>();
        var preimage = await Cast(["abi-encode", "f(bytes32,bytes32,address,address,address)",
            await Cast(["keccak", "EEZ_ROLLUPX_VERIFICATION_KEY_V1"]), networkProfile, registry, system, attester]);
        members.Add((key, attester, system, await Cast(["keccak", preimage]), FreePort()));
    }
    foreach (var member in members)
        await Send(owner, l1, [manager, "addProofSystem(address,bytes32)", member.System, member.Vkey]);
    var posterKey = NewKey();
    var poster = await Address(posterKey);
    await Send(owner, l1, [poster, "--value", "10ether"]);
    await Send(owner, l1, [manager, "setThreshold(uint256)", "2"]);
    report["proofSystems"] = new JsonArray([.. members.Select(static m => (JsonNode)m.System)]);
    report["poster"] = poster;

    Dictionary<string, string> Prover((string Key, string Attester, string System, string Vkey, int Port) member) =>
        new(deployment, StringComparer.Ordinal)
        {
            ["EEZ_PROOF_SIGNER_KEY"] = member.Key,
            ["EEZ_ATTESTER_ADDRESS"] = member.Attester,
            ["EEZ_PROOF_SYSTEM"] = member.System,
            ["EEZ_ECDSA_PROOF_SYSTEM_ADDRESS"] = member.System,
            ["EEZ_VKEY"] = member.Vkey,
            ["EEZ_L2_BLOCK_TIME_SECS"] = "2",
            ["RUST_LOG"] = "info"
        };
    var image = Env("EEZ_PROOF_SIGNER_IMAGE");
    var candidate = Prover(members[Candidate]);
    candidate["EEZ_CI_H2C_BIND"] = $"127.0.0.1:{members[Candidate].Port}";
    await Run("docker", ["run", "-d", "--init", "--name", containers[1], "--network", "host",
        "--mount", $"type=bind,src={l2Genesis},dst=/out/l2-genesis.json,readonly",
        "--mount", $"type=bind,src={l1Genesis},dst=/genesis/genesis.json,readonly",
        .. candidate.SelectMany(static e => new[] { "--env", $"{e.Key}={e.Value}" }),
        image, "--listen-addr=0.0.0.0:50061", "--chain-config=/out/l2-genesis.json", "--l1-chain-config=/genesis/genesis.json"]);
    void StartUpstream(int member) => upstreamProvers[member] = Spawn("eez-proof-signer",
        [$"--listen-addr=127.0.0.1:{members[member].Port}", $"--chain-config={l2Genesis}", $"--l1-chain-config={l1Genesis}"],
        Prover(members[member]), Path.Combine(results, $"upstream-prover-{member}.log"));
    async Task StopUpstream(int member)
    {
        var prover = upstreamProvers[member]!;
        prover.Kill(entireProcessTree: true);
        upstreamProvers[member] = null;
        using (prover) await prover.WaitForExitAsync(token);
    }
    StartUpstream(UpstreamA);
    StartUpstream(UpstreamB);
    foreach (var member in members) await Listening(member.Port);

    var data = Path.Combine(work, "composer");
    Directory.CreateDirectory(Path.Combine(data, "keystore"));
    await File.WriteAllTextAsync(Path.Combine(data, "password"), "ci-only-public-devnet-key", token);
    var import = await ScriptProcess.Run("sh", ["-c", "printf %s \"$1\" | docker run -i --rm --user 0:0 --entrypoint /attester/nethermind-eez-attester " +
        "--mount type=bind,src=\"$2\",dst=/data \"$3\" keystore-import --keystore-directory /data/keystore --password-file /data/password",
        "sh", posterKey, data, image], token);
    if (import.Code != 0 || !import.Output.Trim().EndsWith(poster[2..], StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException($"Could not import the poster key: {import.Error}");
    var provers = new JsonArray([.. members.Select(static m => (JsonNode)$"http://127.0.0.1:{m.Port}={m.Attester}={m.System}")]).ToJsonString();
    var start = ulong.Parse(await Cast(["block-number", "--rpc-url", l1]));
    await Run("docker", ["run", "-d", "--init", "--name", containers[0], "--network", "host",
        "--mount", $"type=bind,src={l2Genesis},dst=/out/l2-genesis.json,readonly",
        "--mount", $"type=bind,src={l1Genesis},dst=/genesis/genesis.json,readonly",
        "--mount", $"type=bind,src={data},dst=/data",
        "--entrypoint", "/nethermind/nethermind-eez-composer", Env("EEZ_NETHERMIND_ROLE_IMAGE"),
        "--Init.ChainSpecPath", "/out/l2-genesis.json", "--Init.BaseDbPath", "/data/db", "--Init.LogDirectory", "/data/logs",
        "--KeyStore.KeyStoreDirectory", "/data/keystore",
        "--Eez.Enabled", "true", "--Eez.SkipConsensusLayerCalls", "true", "--Eez.FollowerEnabled", "true",
        "--Eez.L1RpcUrl", l1, "--Eez.L1ChainId", await Cast(["chain-id", "--rpc-url", l1]), "--Eez.L1BeaconUrl", beacon,
        "--Eez.L1ChainConfigPath", "/genesis/genesis.json", "--Eez.RegistryAddress", registry,
        "--Eez.RegistryDeployBlock", deployment["EEZ_REGISTRY_DEPLOY_BLOCK"], "--Eez.RollupId", deployment["EEZ_ROLLUP_ID"],
        "--Eez.L1PollingIntervalMs", "500", "--Eez.L2BlockTimeSeconds", "2", "--Eez.L1LogScanBlocks", "128",
        "--Eez.SequencerRpcUrl", l2, "--Eez.ComposerEnabled", "true", "--Eez.WitnessRpcUrl", front, "--Eez.ComposerSettleBlocks", "12",
        "--Eez.Provers", provers, "--Eez.PosterAddress", poster, "--Eez.PosterPasswordFile", "/data/password",
        "--Eez.L1BuilderRpcUrl", builderProbe.Endpoint, "--Eez.PostBatchPriorityFee", "1000000000",
        "--Eez.ProofTimeMs", "2500", "--Eez.SubmissionSlackMs", "7500",
        "--Sync.FastSync", "false", "--Sync.SnapSync", "false", "--Init.DiscoveryEnabled", "false", "--Pruning.Mode", "None",
        "--JsonRpc.Enabled", "true", "--JsonRpc.Host", "127.0.0.1", "--JsonRpc.Port", FreePort().ToString(),
        "--JsonRpc.EnginePort", FreePort().ToString(), "--Network.P2PPort", FreePort().ToString(), "--Metrics.Enabled", "false"]);
    report["startBlock"] = start;

    // The manager accepts a batch only with a quorum of proofs from registered systems, which the calldata names.
    var topic = await Cast(["keccak", "BatchPosted(bytes32,uint64[])"]);
    async Task<JsonArray> Settled(int count, int from, TimeSpan timeout, Func<string[], bool> proven)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var batches = Checks.SettledBatch().Matches(await ComposerLog()).Select(static m => m.Groups[1].Value).Distinct().ToArray();
            if (batches.Length >= count)
            {
                var verified = new JsonArray();
                foreach (var hash in batches[from..])
                {
                    var receipt = JsonNode.Parse(await Cast(["receipt", hash, "--json", "--rpc-url", l1]))!;
                    var input = (await Cast(["tx", hash, "input", "--rpc-url", l1])).ToLowerInvariant();
                    var systems = members.Select(static m => m.System).Where(system => input.Contains(system[2..].ToLowerInvariant(), StringComparison.Ordinal)).ToArray();
                    if (receipt["status"]!.GetValue<string>() != "0x1" ||
                        !string.Equals(receipt["from"]!.GetValue<string>(), poster, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(receipt["to"]!.GetValue<string>(), registry, StringComparison.OrdinalIgnoreCase) ||
                        !receipt["logs"]!.AsArray().Any(log => log!["topics"]![0]!.GetValue<string>() == topic) ||
                        !proven(systems))
                        throw new InvalidOperationException($"Batch {hash} is not the poster's settlement with the expected proofs: {string.Join(',', systems)}.");
                    verified.Add(new JsonObject { ["hash"] = hash, ["l1Block"] = receipt["blockNumber"]!.GetValue<string>(),
                        ["proofSystems"] = new JsonArray([.. systems.Select(static system => (JsonNode)system)]) });
                }
                return verified;
            }
            if (deadline.Elapsed > timeout) throw new TimeoutException($"The composer settled {batches.Length} of {count} batches in {timeout}.");
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        }
    }
    async Task<int> Count() => Checks.SettledBatch().Matches(await ComposerLog()).Select(static m => m.Groups[1].Value).Distinct().Count();
    bool Mixed(string[] systems) => systems.Contains(members[Candidate].System) && systems.Contains(members[UpstreamA].System);
    report["settled"] = await Settled(2, 0, TimeSpan.FromMinutes(8), static systems => systems.Length >= 2);

    // A batch signed before an outage may still land in the next two blocks.
    await StopUpstream(UpstreamB);
    await Blocks(l1, 2);
    var settled = await Count();
    report["oneDown"] = await Settled(settled + 1, settled, TimeSpan.FromMinutes(4), Mixed);

    await StopUpstream(UpstreamA);
    await Blocks(l1, 2);
    var nonce = await Cast(["nonce", poster, "--rpc-url", l1]);
    var submissions = builderProbe.Requests;
    var failures = Checks.Retried().Count(await ComposerLog());
    var from = await Cast(["block-number", "--rpc-url", l1]);
    await Blocks(l1, 5);
    if (builderProbe.Requests != submissions) throw new InvalidOperationException("The composer called the builder without a quorum.");
    if (await Cast(["nonce", poster, "--rpc-url", l1]) != nonce) throw new InvalidOperationException("The composer posted a batch without a quorum.");
    if (Checks.Retried().Count(await ComposerLog()) <= failures) throw new InvalidOperationException("The composer did not try to settle without a quorum.");
    report["withoutQuorum"] = new JsonObject { ["fromBlock"] = from, ["toBlock"] = await Cast(["block-number", "--rpc-url", l1]), ["nonce"] = nonce, ["builderRequests"] = 0 };

    settled = await Count();
    StartUpstream(UpstreamA);
    await Listening(members[UpstreamA].Port);
    report["recovered"] = await Settled(settled + 1, settled, TimeSpan.FromMinutes(4), Mixed);
    report["result"] = "pass";
    Console.WriteLine($"Composer settled {settled + 1} batches with a mixed 2-of-3 quorum and sent nothing below it.");
    return 0;
}
catch (Exception error)
{
    report["result"] = "fail";
    report["error"] = error.Message;
    Console.Error.WriteLine(error);
    return 1;
}
finally
{
    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    foreach (var process in upstreamProvers)
    {
        using var prover = process;
        if (prover is { HasExited: false }) prover.Kill(entireProcessTree: true);
    }
    foreach (var (container, name) in containers.Zip(new[] { "composer.log", "candidate-prover.log" }))
    {
        var logs = await ScriptProcess.Run("docker", ["logs", container], cleanup.Token);
        await File.WriteAllTextAsync(Path.Combine(results, name), logs.Output + logs.Error, cleanup.Token);
        await ScriptProcess.Run("docker", ["rm", "-f", container], cleanup.Token);
    }
    await File.WriteAllTextAsync(Path.Combine(results, "composer.json"), report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cleanup.Token);
}

// Without the console colors that wrap the logged values.
async Task<string> ComposerLog()
{
    var logs = await ScriptProcess.Run("docker", ["logs", containers[0]], token);
    return Checks.Color().Replace(logs.Output + logs.Error, "");
}

async Task<string> Endpoint(string service, string port)
{
    var value = (await Run("kurtosis", ["port", "print", enclave, service, port])).Trim();
    return value.StartsWith("http://", StringComparison.Ordinal) || value.StartsWith("https://", StringComparison.Ordinal) ? value : "http://" + value;
}

async Task<string> Address(string key) => await Cast(["wallet", "address", "--private-key", key]);

async Task<string> Cast(string[] arguments) => (await Run("cast", arguments)).Trim();

// Retried while the upstream composer's batches take the deployer's nonce.
async Task<JsonNode> Send(string key, string rpc, string[] arguments)
{
    for (var attempt = 1; ; attempt++)
    {
        var result = await ScriptProcess.Run("cast", ["send", "--private-key", key, "--rpc-url", rpc, "--json", "--timeout", "60", .. arguments], token);
        if (result.Code == 0 && JsonNode.Parse(result.Output) is { } receipt && receipt["status"]?.GetValue<string>() == "0x1") return receipt;
        if (attempt == 5) throw new InvalidOperationException($"cast send {string.Join(' ', arguments.Take(2))} failed: {result.Error}{result.Output}");
        await Task.Delay(TimeSpan.FromSeconds(3), token);
    }
}

async Task Blocks(string rpc, ulong count)
{
    var target = ulong.Parse(await Cast(["block-number", "--rpc-url", rpc])) + count;
    while (ulong.Parse(await Cast(["block-number", "--rpc-url", rpc])) < target) await Task.Delay(TimeSpan.FromSeconds(2), token);
}

async Task Listening(int port)
{
    for (var attempt = 0; attempt < 120; attempt++)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            return;
        }
        catch (SocketException)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
    }
    throw new TimeoutException($"No prover listens on port {port}.");
}

Process Spawn(string executable, string[] arguments, Dictionary<string, string> environment, string log)
{
    var start = new ProcessStartInfo("sh") { UseShellExecute = false };
    foreach (var argument in (string[])["-c", "exec \"$0\" \"$@\" >> \"$EEZ_COMPOSER_TEST_LOG\" 2>&1", executable, .. arguments])
        start.ArgumentList.Add(argument);
    foreach (var (name, value) in environment) start.Environment[name] = value;
    start.Environment["EEZ_COMPOSER_TEST_LOG"] = log;
    return Process.Start(start)!;
}

async Task<string> Run(string executable, string[] arguments)
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
    timeout.CancelAfter(TimeSpan.FromMinutes(2));
    var result = await ScriptProcess.Run(executable, arguments, timeout.Token);
    if (result.Code != 0) throw new InvalidOperationException($"{executable} {string.Join(' ', arguments.Take(2))} failed: {result.Error}");
    return result.Output;
}

static string Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"Missing {name}.");

static string NewKey() => "0x" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

static partial class Checks
{
    [GeneratedRegex("^([A-Z0-9_]+)=\"?([^\"]*)\"?$", RegexOptions.CultureInvariant, 1000)]
    internal static partial Regex Assignment();

    [GeneratedRegex("(?m)^\\s*poster_key:\\s*\"?(0x[0-9a-fA-F]{64})\"?\\s*$", RegexOptions.CultureInvariant, 1000)]
    internal static partial Regex PosterKey();

    [GeneratedRegex("Batch (0x[0-9a-f]{64}) settled L2 blocks \\d+-\\d+ in L1 block \\d+ with [2-9] proofs", RegexOptions.CultureInvariant, 1000)]
    internal static partial Regex SettledBatch();

    [GeneratedRegex("\\x1B\\[[0-9;]*m", RegexOptions.CultureInvariant, 1000)]
    internal static partial Regex Color();

    [GeneratedRegex("failed; the next window retries", RegexOptions.CultureInvariant, 1000)]
    internal static partial Regex Retried();
}
