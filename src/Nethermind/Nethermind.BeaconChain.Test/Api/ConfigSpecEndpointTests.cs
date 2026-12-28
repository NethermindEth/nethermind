// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nethermind.BeaconChain.Api;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Test.Spec;

namespace Nethermind.BeaconChain.Test.Api;

public class ConfigSpecEndpointTests
{
    private static readonly Regex ScalarLine = new(@"^(?<key>[A-Z][A-Z0-9_]*):[ \t]*(?<value>[^#\r\n]*?)[ \t]*(#.*)?$", RegexOptions.Multiline);
    private static readonly Regex ScheduleEntry = new(@"^  - EPOCH: (?<epoch>\d+).*\r?\n    MAX_BLOBS_PER_BLOCK: (?<blobs>\d+)", RegexOptions.Multiline);
    private static readonly Regex GasLimitEntry = new(@"^  - EPOCH: (?<epoch>\d+).*\r?\n    GAS_LIMIT: (?<gas>\d+)", RegexOptions.Multiline);

    /// <summary>The keys this endpoint serves beyond the pinned files: the slot time in seconds that the pinned config replaced by <c>SLOT_DURATION_MS</c>.</summary>
    private static readonly string[] ServedBeyondPinnedFiles = ["SECONDS_PER_SLOT"];

    private static Dictionary<string, string> PinnedScalars() => Scalars(PinnedMainnetSpec.Yaml);

    private static Dictionary<string, string> Scalars(string yaml) =>
        ScalarLine.Matches(yaml)
            .Select(m => (Key: m.Groups["key"].Value, Value: Unquote(m.Groups["value"].Value)))
            .Where(entry => entry.Value.Length > 0 && entry.Value != "[]")
            .ToDictionary(entry => entry.Key, entry => entry.Value);

    private static string Unquote(string value) => value.Length >= 2 && value[0] == value[^1] && value[0] is '\'' or '"' ? value[1..^1] : value;

    private static async Task<JsonElement> ServedSpecAsync(BeaconChainSpec spec, ConfigSpecOverrides? overrides = null)
    {
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(spec, configSpecOverrides: overrides);
        HttpResponseMessage response = await host.GetAsync("/eth/v1/config/spec", "application/json");
        string raw = await BeaconApiTestHost.ReadSuccessfulBodyAsync(response);
        return JsonDocument.Parse(raw).RootElement.GetProperty("data").Clone();
    }

    [Test]
    public async Task Serves_every_key_of_the_pinned_mainnet_config_and_presets_with_its_mainnet_value()
    {
        JsonElement served = await ServedSpecAsync(BeaconChainSpec.Mainnet);
        Dictionary<string, string> pinned = PinnedScalars();
        Assert.That(pinned.Count, Is.GreaterThan(150), "the embedded files must parse into every preset and config key");

        Dictionary<string, JsonElement> data = served.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(pinned.Keys.Except(data.Keys), Is.Empty, "keys of the pinned files that are not served");
        Assert.That(data.Keys.Except(pinned.Keys).Except(ServedBeyondPinnedFiles).Except(["BLOB_SCHEDULE", "GAS_LIMIT_SCHEDULE"]).Except(PinnedSpecConstants.All.Select(c => c.Name)), Is.Empty, "served keys that no pinned file has");
        Assert.That(pinned.Where(entry => data.TryGetValue(entry.Key, out JsonElement actual) && (actual.ValueKind != JsonValueKind.String || actual.GetString() != entry.Value))
            .Select(entry => $"{entry.Key}={(data.TryGetValue(entry.Key, out JsonElement actual) ? actual.ToString() : "missing")} (pinned {entry.Value})"), Is.Empty);

        MatchCollection schedule = ScheduleEntry.Matches(PinnedMainnetSpec.Yaml);
        Assert.That(schedule, Is.Not.Empty);
        Assert.That(data["BLOB_SCHEDULE"].EnumerateArray().Select(e => (e.GetProperty("EPOCH").GetString(), e.GetProperty("MAX_BLOBS_PER_BLOCK").GetString())),
            Is.EqualTo(schedule.Select(m => (m.Groups["epoch"].Value, m.Groups["blobs"].Value))));
        MatchCollection gasLimits = GasLimitEntry.Matches(PinnedMainnetSpec.Yaml);
        Assert.That(gasLimits, Is.Not.Empty);
        Assert.That(data["GAS_LIMIT_SCHEDULE"].EnumerateArray().Select(e => (e.GetProperty("EPOCH").GetString(), e.GetProperty("GAS_LIMIT").GetString())),
            Is.EqualTo(gasLimits.Select(m => (m.Groups["epoch"].Value, m.Groups["gas"].Value))));
    }

    [TestCase("mainnet", null, "505600")]
    [TestCase("mainnet", 505601ul, "505601")]
    [TestCase("mainnet", Presets.FarFutureEpoch, null)]
    [TestCase("sepolia", null, "353024")]
    [TestCase("hoodi", null, "143616")]
    [TestCase("hoodi", 143617ul, "143617")]
    [TestCase("hoodi", Presets.FarFutureEpoch, null)]
    public async Task Serves_the_gas_limit_schedule_at_the_gloas_epoch_of_the_network(string network, ulong? gloasEpoch, string? epoch)
    {
        BeaconChainSpec spec = network switch
        {
            "mainnet" => BeaconChainSpec.Mainnet,
            "hoodi" => BeaconChainSpec.Hoodi,
            _ => BeaconChainSpec.Sepolia,
        };
        JsonElement served = await ServedSpecAsync(gloasEpoch is { } overridden ? spec with { GloasForkEpoch = overridden } : spec);
        JsonElement schedule = served.GetProperty("GAS_LIMIT_SCHEDULE");
        Assert.That(schedule.GetArrayLength(), Is.EqualTo(epoch is null ? 0 : 1));
        if (epoch is null)
        {
            return;
        }

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(schedule[0].GetProperty("EPOCH").GetString(), Is.EqualTo(epoch));
        Assert.That(schedule[0].GetProperty("GAS_LIMIT").GetString(), Is.EqualTo("200000000"));
    }

    private const string ArrayConstant = "PARTICIPATION_FLAG_WEIGHTS";

    private static string Rendered(string name, JsonElement value) =>
        name == ArrayConstant
            ? value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String) ? string.Join(',', value.EnumerateArray().Select(e => e.GetString())) : $"<{value.ValueKind}>"
            : value.ValueKind == JsonValueKind.String ? value.GetString()! : $"<{value.ValueKind}>";

    private static IEnumerable<string> ConstantMismatches(JsonElement served) =>
        PinnedSpecConstants.All.Select(c => served.TryGetProperty(c.Name, out JsonElement actual) ? (Name: c.Name, Actual: Rendered(c.Name, actual), Pinned: c.Value) : (Name: c.Name, Actual: "missing", Pinned: c.Value))
            .Where(c => c.Actual != c.Pinned)
            .Select(c => $"{c.Name}={c.Actual} (pinned {c.Pinned})");

    [Test]
    public async Task Serves_every_constant_of_the_specs_constants_tables_with_its_pinned_value()
    {
        JsonElement served = await ServedSpecAsync(BeaconChainSpec.Mainnet);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(PinnedSpecConstants.All.Length, Is.GreaterThan(80));
        Assert.That(ConstantMismatches(served), Is.Empty);
    }

    [TestCase("DOMAIN_BEACON_PROPOSER", "0x00000000")]
    [TestCase("DOMAIN_BEACON_ATTESTER", "0x01000000")]
    [TestCase("DOMAIN_BUILDER_DEPOSIT", "0x0e000000")]
    [TestCase("FAR_FUTURE_EPOCH", "18446744073709551615")]
    [TestCase("GENESIS_SLOT", "0")]
    [TestCase("GENESIS_EPOCH", "0")]
    [TestCase("BLS_WITHDRAWAL_PREFIX", "0x00")]
    [TestCase("ETH1_ADDRESS_WITHDRAWAL_PREFIX", "0x01")]
    [TestCase("COMPOUNDING_WITHDRAWAL_PREFIX", "0x02")]
    [TestCase("TARGET_AGGREGATORS_PER_COMMITTEE", "16")]
    [TestCase("PARTICIPATION_FLAG_WEIGHTS", "14,26,14")]
    public async Task Serves_the_constants_tooling_keys_on_in_the_getSpec_format(string key, string expected)
    {
        JsonElement served = await ServedSpecAsync(BeaconChainSpec.Mainnet);

        Assert.That(Rendered(key, served.GetProperty(key)), Is.EqualTo(expected));
    }

    /// <summary>The keys of the pinned <c>presets/mainnet/{heze,eip8148,eip8205,eip8321}.yaml</c>, which describe forks this node does not run.</summary>
    private static readonly string[] PresetKeysOfForksNotRun =
    [
        "INCLUSION_LIST_COMMITTEE_SIZE", "MAX_SIGNED_EXECUTION_PAYLOAD_BID_SIZE_HEZE", "MAX_SIGNED_INCLUSION_LIST_SIZE",
        "MAX_SET_SWEEP_THRESHOLD_REQUESTS_PER_PAYLOAD", "MAX_PREREGISTRATION_REQUESTS_PER_PAYLOAD", "PREREGISTRATIONS_LIMIT",
        "PREREGISTRATION_EXPIRY_SLOTS", "COMMITMENT_REGISTRATION_DELAY", "MAX_RANDAO_COMMITMENT_REGISTRATIONS",
    ];

    [Test]
    public async Task Does_not_serve_the_preset_keys_of_forks_the_node_does_not_run()
    {
        JsonElement served = await ServedSpecAsync(BeaconChainSpec.Mainnet);

        Assert.That(served.EnumerateObject().Select(p => p.Name).Intersect(PresetKeysOfForksNotRun), Is.Empty);
    }

    [Test]
    public async Task Serves_the_values_the_state_transition_reads_for_every_key_that_has_a_constant()
    {
        JsonElement served = await ServedSpecAsync(BeaconChainSpec.Mainnet);
        Dictionary<string, string> data = served.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!);

        List<string> compared = [];
        List<string> mismatched = [];
        foreach (FieldInfo constant in typeof(Presets).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == typeof(ulong) || f.FieldType == typeof(int)))
        {
            string key = Regex.Replace(constant.Name, "(?<=[a-z0-9])(?=[A-Z])", "_").ToUpperInvariant();
            if (!data.TryGetValue(key, out string? actual)) continue;

            compared.Add(key);
            string expected = Convert.ToString(constant.GetValue(null), System.Globalization.CultureInfo.InvariantCulture)!;
            if (actual != expected) mismatched.Add($"{key}: served {actual}, Presets.{constant.Name} = {expected}");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(compared, Has.Count.GreaterThan(60), "the comparison must reach most preset constants");
            Assert.That(mismatched, Is.Empty);
        }
    }

    [Test]
    public async Task A_network_config_file_serves_its_own_value_for_every_key_this_node_does_not_run_with_another()
    {
        // The node runs with these whatever the file says, and ThrowIfContradicts does not check them.
        (string Key, string Value)[] runByThisNode = [("INCLUSION_LIST_DUE_BPS", "7500"), ("SUBNETS_PER_NODE", "2"), ("AGGREGATE_DUE_BPS", "6667"), ("SYNC_COMMITTEE_SIZE", "512")];
        string config = BeaconChainSpecTests.DevnetConfig.Replace("  - EPOCH: 0\n    MAX_BLOBS_PER_BLOCK: 21", "  - EPOCH: 5\n    MAX_BLOBS_PER_BLOCK: 21\n  - EPOCH: 0\n    MAX_BLOBS_PER_BLOCK: 15")
            + "\nSUBNETS_PER_NODE: 4\nAGGREGATE_DUE_BPS: 5555\nSYNC_COMMITTEE_SIZE: 256";
        (BeaconChainSpec spec, ConfigSpecOverrides overrides) = BeaconChainSpecTests.ForDevnetWithOverrides(config, writeGenesisState: true, chainspecGenesisTime: null, bpo2Epoch: 5);
        JsonElement served = await ServedSpecAsync(spec, overrides);
        Dictionary<string, string> configured = Scalars(config);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(configured, Has.Count.GreaterThan(25));
        Assert.That(runByThisNode.Select(entry => (entry.Key, served.GetProperty(entry.Key).GetString())), Is.EqualTo(runByThisNode));
        Assert.That(configured.Where(entry => runByThisNode.All(run => run.Key != entry.Key) && (!served.TryGetProperty(entry.Key, out JsonElement actual) || actual.GetString() != entry.Value))
            .Select(entry => $"{entry.Key}={(served.TryGetProperty(entry.Key, out JsonElement actual) ? actual.ToString() : "missing")} (configured {entry.Value})"), Is.Empty);
        Assert.That(served.GetProperty("BLOB_SCHEDULE").EnumerateArray().Select(e => (e.GetProperty("EPOCH").GetString(), e.GetProperty("MAX_BLOBS_PER_BLOCK").GetString())),
            Is.EqualTo(new[] { ("0", "15"), ("5", "21") }), "in ascending epoch order, whatever the file's order");
    }

    [TestCase("GAS_LIMIT_SCHEDULE: '[]'")]
    [TestCase("GAS_LIMIT_SCHEDULE:")]
    public async Task A_network_config_file_scalar_does_not_replace_a_schedule(string gasLimitSchedule)
    {
        (BeaconChainSpec spec, ConfigSpecOverrides overrides) = BeaconChainSpecTests.ForDevnetWithOverrides(BeaconChainSpecTests.DevnetConfig.Replace("GAS_LIMIT_SCHEDULE: []", gasLimitSchedule), writeGenesisState: true, chainspecGenesisTime: null);
        JsonElement served = await ServedSpecAsync(spec, overrides);

        Assert.That(served.GetProperty("GAS_LIMIT_SCHEDULE").ValueKind, Is.EqualTo(JsonValueKind.Array));
    }

    [Test]
    public async Task A_network_config_file_without_a_deposit_contract_serves_its_chain_id_and_the_execution_deposit_contract([Values("", "DEPOSIT_CONTRACT_ADDRESS:\n")] string depositContractLine)
    {
        string config = BeaconChainSpecTests.DevnetConfig
            .Replace("DEPOSIT_CHAIN_ID: 3151908\n", "")
            .Replace("DEPOSIT_NETWORK_ID: 3151908\n", "")
            .Replace("DEPOSIT_CONTRACT_ADDRESS: 0x00000000219ab540356cBB839Cbe05303d7705Fa\n", depositContractLine);
        (BeaconChainSpec spec, ConfigSpecOverrides overrides) = BeaconChainSpecTests.ForDevnetWithOverrides(config, writeGenesisState: true, chainspecGenesisTime: null);
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(spec, configSpecOverrides: overrides);
        JsonElement served = JsonDocument.Parse(await BeaconApiTestHost.ReadSuccessfulBodyAsync(await host.GetAsync("/eth/v1/config/spec", "application/json"))).RootElement.GetProperty("data");
        JsonElement depositContract = JsonDocument.Parse(await BeaconApiTestHost.ReadSuccessfulBodyAsync(await host.GetAsync("/eth/v1/config/deposit_contract", "application/json"))).RootElement.GetProperty("data");

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(config, Does.Not.Contain("\nDEPOSIT_CHAIN_ID").And.Not.Contain("\nDEPOSIT_NETWORK_ID").And.Not.Contain("0x00000000219ab540356cBB839Cbe05303d7705Fa"));
        Assert.That(served.GetProperty("DEPOSIT_CHAIN_ID").GetString(), Is.EqualTo("3151908"));
        Assert.That(served.GetProperty("DEPOSIT_NETWORK_ID").GetString(), Is.EqualTo("3151908"));
        Assert.That(served.GetProperty("DEPOSIT_CONTRACT_ADDRESS").GetString(), Is.EqualTo("0x00000000219ab540356cBB839Cbe05303d7705Fa").IgnoreCase);
        Assert.That(depositContract.GetProperty("address").GetString(), Is.EqualTo("0x00000000219ab540356cBB839Cbe05303d7705Fa").IgnoreCase);
    }

    // eth-clients hoodi and sepolia metadata/config.yaml.
    private static IEnumerable<TestCaseData> NetworkValues()
    {
        (string Key, string Value)[] hoodi =
        [
            ("CONFIG_NAME", "hoodi"), ("PRESET_BASE", "mainnet"), ("GENESIS_FORK_VERSION", "0x10000910"), ("MIN_GENESIS_TIME", "1742212800"),
            ("GENESIS_DELAY", "600"), ("TERMINAL_TOTAL_DIFFICULTY", "0"), ("MIN_GENESIS_ACTIVE_VALIDATOR_COUNT", "16384"), ("SECONDS_PER_ETH1_BLOCK", "12"),
            ("ALTAIR_FORK_VERSION", "0x20000910"), ("ALTAIR_FORK_EPOCH", "0"), ("DENEB_FORK_VERSION", "0x50000910"), ("ELECTRA_FORK_VERSION", "0x60000910"),
            ("ELECTRA_FORK_EPOCH", "2048"), ("FULU_FORK_VERSION", "0x70000910"), ("FULU_FORK_EPOCH", "50688"),
            ("GLOAS_FORK_VERSION", "0x80000910"), ("GLOAS_FORK_EPOCH", "143616"),
            ("DEPOSIT_CHAIN_ID", "560048"), ("DEPOSIT_NETWORK_ID", "560048"),
            ("DEPOSIT_CONTRACT_ADDRESS", "0x00000000219ab540356cBB839Cbe05303d7705Fa"), ("SLOT_DURATION_MS", "12000"),
        ];
        (string Key, string Value)[] sepolia =
        [
            ("TERMINAL_BLOCK_HASH", "0xd07cce9785d39c0dd2409b7d8e69d6bff26a69a0fa5308ac781c63ffe2a37bc1"), ("TERMINAL_BLOCK_HASH_ACTIVATION_EPOCH", "3599"),
            ("CONFIG_NAME", "sepolia"), ("PRESET_BASE", "mainnet"), ("GENESIS_FORK_VERSION", "0x90000069"), ("MIN_GENESIS_TIME", "1655647200"),
            ("GENESIS_DELAY", "86400"), ("TERMINAL_TOTAL_DIFFICULTY", "17000000000000000"), ("MIN_GENESIS_ACTIVE_VALIDATOR_COUNT", "1300"), ("SECONDS_PER_ETH1_BLOCK", "14"),
            ("ALTAIR_FORK_VERSION", "0x90000070"), ("ALTAIR_FORK_EPOCH", "50"), ("CAPELLA_FORK_EPOCH", "56832"), ("ELECTRA_FORK_VERSION", "0x90000074"),
            ("FULU_FORK_EPOCH", "272640"), ("GLOAS_FORK_VERSION", "0x90000076"), ("GLOAS_FORK_EPOCH", "353024"),
            ("DEPOSIT_CHAIN_ID", "11155111"), ("DEPOSIT_NETWORK_ID", "11155111"), ("DEPOSIT_CONTRACT_ADDRESS", "0x7f02C3E3c98b133055B8B348B2Ac625669Ed295D"),
        ];
        foreach ((string key, string value) in hoodi) yield return new TestCaseData("hoodi", key, value).SetName($"Hoodi serves its own {key}");
        foreach ((string key, string value) in sepolia) yield return new TestCaseData("sepolia", key, value).SetName($"Sepolia serves its own {key}");
        foreach (string network in new[] { "gnosis", "chiado" })
        {
            foreach ((string key, string value) in new (string, string)[]
            {
                ("CONFIG_NAME", network), ("PRESET_BASE", "gnosis"), ("SLOTS_PER_EPOCH", "16"), ("SECONDS_PER_SLOT", "5"),
                ("SLOT_DURATION_MS", "5000"), ("BASE_REWARD_FACTOR", "25"), ("EPOCHS_PER_SYNC_COMMITTEE_PERIOD", "512"),
                ("MAX_WITHDRAWALS_PER_PAYLOAD", "8"), ("MAX_PENDING_PARTIALS_PER_WITHDRAWALS_SWEEP", "6"),
                ("CHURN_LIMIT_QUOTIENT", "4096"), ("MIN_EPOCHS_FOR_DATA_COLUMN_SIDECARS_REQUESTS", "16384"),
            }) yield return new TestCaseData(network, key, value).SetName($"{network} serves its own {key}");
        }
    }

    [Test]
    public async Task Forks_activating_at_one_epoch_serve_their_own_versions()
    {
        JsonElement served = await ServedSpecAsync(BeaconChainSpec.Mainnet with
        {
            Forks = [.. BeaconChainSpec.Mainnet.Forks.Select(static fork => fork with { Epoch = 0 })],
            ElectraForkEpoch = 0,
            FuluForkEpoch = 0,
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(served.GetProperty("ELECTRA_FORK_VERSION").GetString(), Is.EqualTo("0x05000000"));
            Assert.That(served.GetProperty("FULU_FORK_VERSION").GetString(), Is.EqualTo("0x06000000"));
        }
    }

    [TestCaseSource(nameof(NetworkValues))]
    public async Task Serves_the_values_of_the_network_it_runs_on(string network, string key, string expected)
    {
        JsonElement served = await ServedSpecAsync(network switch
        {
            "hoodi" => BeaconChainSpec.Hoodi,
            "gnosis" => BeaconChainSpec.Gnosis,
            "chiado" => BeaconChainSpec.Chiado,
            _ => BeaconChainSpec.Sepolia,
        });

        Assert.That(served.GetProperty(key).GetString(), Is.EqualTo(expected));
    }

    [Test]
    public async Task Every_network_serves_the_schedules_of_its_own_spec_and_every_pinned_key([Values("hoodi", "sepolia", "gnosis", "chiado")] string network)
    {
        BeaconChainSpec spec = network switch
        {
            "hoodi" => BeaconChainSpec.Hoodi,
            "gnosis" => BeaconChainSpec.Gnosis,
            "chiado" => BeaconChainSpec.Chiado,
            _ => BeaconChainSpec.Sepolia,
        };
        JsonElement served = await ServedSpecAsync(spec);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        string[] omittedKeys = network is "sepolia" or "hoodi" ? [] : ["GLOAS_FORK_EPOCH", "GLOAS_FORK_VERSION"];
        Assert.That(PinnedScalars().Keys.Except(omittedKeys).Except(served.EnumerateObject().Select(p => p.Name)), Is.Empty);
        Assert.That(served.EnumerateObject().Select(p => p.Name).Intersect(omittedKeys), Is.Empty);
        Assert.That(ConstantMismatches(served), Is.Empty);
        Assert.That(served.GetProperty("BLOB_SCHEDULE").EnumerateArray().Select(e => (e.GetProperty("EPOCH").GetString(), e.GetProperty("MAX_BLOBS_PER_BLOCK").GetString())),
            Is.EqualTo(spec.BlobSchedule.Select(e => (e.Epoch.ToString(), e.MaxBlobsPerBlock.ToString()))));
    }
}
