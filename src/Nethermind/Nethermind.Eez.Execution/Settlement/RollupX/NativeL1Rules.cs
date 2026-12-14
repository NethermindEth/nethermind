// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.ChainSpecStyle.Json;
using Nethermind.Specs.Forks;
using Nethermind.Specs.GnosisForks;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

internal sealed partial class NativeL1Rules
{
    private readonly ulong _lastBlockFork;
    internal ISpecProvider Specs { get; }
    internal NativeL1HeaderRules Headers { get; }
    internal ValueHash256 GenesisHash { get; }
    internal ValueHash256 SourceDigest { get; }
    internal ValueHash256 ConfigHash { get; }
    internal ulong MaximumHistoricalBlobCount { get; }

    private NativeL1Rules(ChainSpec spec, in ValueHash256 sourceDigest, GethGenesisConfigJson config)
    {
        SourceDigest = sourceDigest;
        Headers = new NativeL1HeaderRules(config.LondonBlock, config.ShanghaiTime, config.CancunTime, config.PragueTime,
            Earliest(config.AmsterdamTime, config.BogotaTime));
        BlockHeader genesis = spec.Genesis!.Header;
        if (genesis.BaseFeePerGas > ulong.MaxValue) throw Invalid("genesis base fee exceeds the supported L1 header range");
        if (config.LondonBlock is not 0) genesis.BaseFeePerGas = 0;
        GenesisHash = EezGenesisHash.Compute(spec).ValueHash256;
        _ = NativeL1Header.Decode(Rlp.Encode(genesis), Headers);
        SortedSet<ulong> times = [0];
        JsonObject forks = Forks(config, times, out _lastBlockFork);
        JsonObject blobs = BlobRules(config, times, spec, out ulong maximum);
        MaximumHistoricalBlobCount = maximum;
        JsonObject document = new()
        {
            ["domain"] = "EEZ_ROLLUPX_EFFECTIVE_L1_RULES_V1",
            ["chainId"] = config.ChainId,
            ["genesisHash"] = GenesisHash.ToString(),
            ["forks"] = forks,
            ["headerRules"] = new JsonObject
            {
                ["londonBlock"] = Headers.LondonBlock,
                ["shanghaiTime"] = Headers.ShanghaiTime,
                ["cancunTime"] = Headers.CancunTime,
                ["pragueTime"] = Headers.PragueTime,
                ["unsupportedTime"] = Headers.UnsupportedTime
            },
            ["blobRules"] = blobs
        };
        ConfigHash = ValueKeccak.Compute(RollupXCanonicalJson.Encode(JsonSerializer.SerializeToUtf8Bytes(document)).Span);
        Specs = new ChainSpecBasedSpecProvider(spec);
    }

    internal static NativeL1Rules LoadEthereum(ReadOnlyMemory<byte> input)
    {
        try
        {
            (byte[] normalized, ValueHash256 digest) = NativeChainDocument.Read(input);
            using JsonDocument document = JsonDocument.Parse(normalized);
            ValidateDocument(document.RootElement);
            EthereumJsonSerializer serializer = new();
            GethGenesisConfigJson config = serializer.Deserialize<GethGenesisConfigJson>(document.RootElement.GetProperty("config").GetRawText())
                ?? throw Invalid("missing L1 config");
            if (config.ChainId is 0 or BlockchainIds.Gnosis or BlockchainIds.Chiado) throw Invalid("an Ethereum L1 profile cannot select a Gnosis network");
            using MemoryStream stream = new(normalized, writable: false);
            ChainSpec spec = new GethGenesisLoader(serializer).Load(stream);
            return new NativeL1Rules(spec, in digest, config);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException or EezSettlementException)
        {
            throw new InvalidDataException("Invalid native L1 rules.", exception);
        }
    }

    internal NativeNetworkProfile.Inputs Profile(NativeGenesisSnapshot l2)
    {
        RollupXSchedule schedule = l2.Rules.Schedule!;
        ValidateBootstrap(schedule.L1Reference);
        NativeNetworkProfile.Inputs result = new(Specs.ChainId, l2.Specs.ChainId, l2.GenesisHash, schedule.GenesisTimestamp,
            schedule.BlockIntervalSeconds, schedule.SyncIntervalBlocks, checked((uint)(l2.History.Delay / l2.History.BlockInterval - 1)),
            ConfigHash, l2.Rules.FeeCollector!);
        NativeNetworkProfile.Validate(in result, result.L1ChainId);
        return result;
    }

    internal void ValidateBootstrap(RollupXL1Reference reference)
    {
        if (reference.ChainId != Specs.ChainId || reference.Number < _lastBlockFork)
            throw Invalid("L2 bootstrap differs from L1 chain or precedes a block-based fork");
    }

    internal ulong PostingBlobLimit(ulong? timestamp, ulong parentNumber)
    {
        if (timestamp is null) return MaximumHistoricalBlobCount;
        if (parentNumber == ulong.MaxValue || Headers.UnsupportedTime is { } unsupported && timestamp.Value >= unsupported) return 0;
        IReleaseSpec spec = Specs.GetSpec(parentNumber + 1, timestamp.Value);
        return spec.IsEip4844Enabled ? Math.Min(spec.MaxBlobCount, spec.MaxBlobsPerTx) : 0;
    }

    private static ulong? Earliest(ulong? left, ulong? right) => left is null ? right : right is null ? left : Math.Min(left.Value, right.Value);
    private static InvalidDataException Invalid(string reason) => new($"Invalid native L1 rules: {reason}.");

    private static JsonObject Forks(GethGenesisConfigJson config, SortedSet<ulong> times, out ulong lastBlockFork)
    {
        JsonObject forks = [];
        lastBlockFork = 0;
        foreach ((string name, ulong? at) in BlockForks(config))
        {
            if (at is not { } block) continue;
            forks[name] = new JsonObject { ["block"] = block };
            lastBlockFork = Math.Max(lastBlockFork, block);
        }
        if (config.TerminalTotalDifficulty is { } difficulty)
        {
            ulong activation = MergeActivation(config, in difficulty);
            forks["Paris"] = new JsonObject
            {
                ["activationBlock"] = activation,
                ["advertisedForkBlock"] = config.MergeNetsplitBlock,
                ["totalDifficulty"] = "0x" + difficulty.ToString("x", CultureInfo.InvariantCulture)
            };
            lastBlockFork = Math.Max(lastBlockFork, activation);
        }
        foreach ((string name, ulong? at) in TimestampForks(config))
        {
            if (at is not { } timestamp) continue;
            forks[name] = new JsonObject { ["timestamp"] = timestamp };
            times.Add(timestamp);
        }
        if (config.ChainId == BlockchainIds.Chiado) forks.Remove("Frontier");
        return forks;
    }

    private static ulong MergeActivation(GethGenesisConfigJson config, in UInt256 difficulty)
    {
        if (config.ChainId == BlockchainIds.Chiado) return ChiadoMergeBlock;
        if (config.MergeNetsplitBlock is { } block) return block;
        if (config.ChainId == BlockchainIds.Mainnet && difficulty == MainnetSpecProvider.Instance.TerminalTotalDifficulty)
            return MainnetSpecProvider.ParisBlockNumber + 1;
        // Sepolia's first PoS block differs from its advertised merge fork-id block.
        if (config.ChainId == BlockchainIds.Sepolia && difficulty == SepoliaSpecProvider.Instance.TerminalTotalDifficulty)
            return 1_450_409;
        return 0;
    }

    private static (string Name, ulong? At)[] BlockForks(GethGenesisConfigJson c) =>
    [
        ("Frontier", 0), ("Homestead", c.HomesteadBlock), ("Dao", c.DaoForkBlock), ("Tangerine", c.Eip150Block),
        ("SpuriousDragon", c.Eip155Block), ("Byzantium", c.ByzantiumBlock), ("Constantinople", c.ConstantinopleBlock),
        ("Petersburg", c.PetersburgBlock), ("Istanbul", c.IstanbulBlock), ("MuirGlacier", c.MuirGlacierBlock),
        ("Berlin", c.BerlinBlock), ("London", c.LondonBlock), ("ArrowGlacier", c.ArrowGlacierBlock), ("GrayGlacier", c.GrayGlacierBlock)
    ];

    private static (string Name, ulong? At)[] TimestampForks(GethGenesisConfigJson c) =>
    [
        ("Shanghai", c.ShanghaiTime), ("Cancun", c.CancunTime), ("Prague", c.PragueTime), ("Osaka", c.OsakaTime),
        ("Bpo1", c.Bpo1Time), ("Bpo2", c.Bpo2Time), ("Bpo3", c.Bpo3Time), ("Bpo4", c.Bpo4Time), ("Bpo5", c.Bpo5Time),
        ("Amsterdam", c.AmsterdamTime), ("Bogota", c.BogotaTime)
    ];

    private static readonly string[] ConfigFields =
    [
        "chainId", "homesteadBlock", "daoForkBlock", "daoForkSupport", "eip150Block", "eip155Block", "eip158Block", "byzantiumBlock",
        "constantinopleBlock", "petersburgBlock", "istanbulBlock", "muirGlacierBlock", "berlinBlock", "londonBlock", "arrowGlacierBlock",
        "grayGlacierBlock", "mergeNetsplitBlock", "terminalTotalDifficulty", "terminalTotalDifficultyPassed", "shanghaiTime", "cancunTime",
        "pragueTime", "osakaTime", "amsterdamTime", "bogotaTime", "bpo1Time", "bpo2Time", "bpo3Time", "bpo4Time", "bpo5Time",
        "depositContractAddress", "blobSchedule", "ethash", "clique", "parlia"
    ];
    private static readonly string[] BlobKeys = ["cancun", "prague", "osaka", "bpo1", "bpo2", "bpo3", "bpo4", "bpo5", "Amsterdam"];
    private static readonly string[] BlobFields = ["target", "max", "baseFeeUpdateFraction"];

    private static void ValidateDocument(JsonElement genesis)
    {
        NativeChainDocument.ValidateGenesis(genesis);
        JsonElement config = NativeChainDocument.Required(genesis, "config");
        NativeChainDocument.EnsureFields(config, ConfigFields);
        _ = Number(NativeChainDocument.Required(config, "chainId"));
        foreach (string name in new[] { "daoForkSupport", "terminalTotalDifficultyPassed" })
            if (config.TryGetProperty(name, out JsonElement flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid($"{name} must be a boolean");
        foreach (string name in new[] { "ethash", "clique", "parlia" })
        {
            if (!config.TryGetProperty(name, out JsonElement engine) || engine.ValueKind == JsonValueKind.Null) continue;
            NativeChainDocument.EnsureFields(engine, name == "ethash" ? [] : ["period", "epoch"]);
            foreach (JsonProperty value in engine.EnumerateObject()) _ = NativeChainDocument.Quantity(value.Value);
        }
        if (!config.TryGetProperty("blobSchedule", out JsonElement blobs)) return;
        NativeChainDocument.EnsureFields(blobs, BlobKeys);
        foreach (JsonProperty fork in blobs.EnumerateObject())
        {
            NativeChainDocument.EnsureFields(fork.Value, BlobFields);
            ulong target = Number(NativeChainDocument.Required(fork.Value, "target"));
            ulong max = Number(NativeChainDocument.Required(fork.Value, "max"));
            ulong fraction = Number(NativeChainDocument.Required(fork.Value, "baseFeeUpdateFraction"));
            if (target > max || max == 0 || fraction == 0) throw Invalid("invalid blob parameters");
        }
    }

    private static ulong Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out ulong number)
        ? number : throw Invalid("expected an unsigned integer");

    private static JsonObject BlobRules(GethGenesisConfigJson config, SortedSet<ulong> times, ChainSpec spec, out ulong maximum)
    {
        bool chiado = config.ChainId == BlockchainIds.Chiado;
        BlobParameters cancun = Blob(config, "cancun", chiado ? CancunGnosis.Instance : Cancun.Instance);
        BlobParameters prague = Blob(config, "prague", chiado ? PragueGnosis.Instance : Prague.Instance);
        BlobParameters osaka = Blob(config, "osaka", chiado ? OsakaGnosis.Instance : Osaka.Instance);
        maximum = Math.Max(cancun.Allowance, Math.Max(prague.Allowance, osaka.Allowance));
        List<(ulong At, BlobParameters Value)> scheduled = [with(6)];
        foreach ((string key, ulong? at) in BlobUpdates(config))
        {
            if (at is not { } timestamp || config.BlobSchedule is null || !config.BlobSchedule.TryGetValue(key, out GethBlobScheduleEntry? entry))
                continue;
            scheduled.Add((timestamp, new BlobParameters(entry.Target, entry.Max, entry.BaseFeeUpdateFraction, Osaka.Instance.MaxBlobsPerTx)));
        }
        scheduled.Sort(static (left, right) => left.At.CompareTo(right.At));
        JsonArray updates = [];
        for (int index = 0; index < scheduled.Count; index++)
        {
            (ulong at, BlobParameters value) = scheduled[index];
            if (index > 0 && at <= scheduled[index - 1].At) throw Invalid("blob updates must strictly increase");
            maximum = Math.Max(maximum, value.Allowance);
            times.Add(at);
            updates.Add(new JsonArray(JsonValue.Create(at), value.Json()));
        }
        spec.Parameters.BlobSchedule = [];
        foreach (ulong timestamp in times)
        {
            if (config.CancunTime is not { } first || timestamp < first) continue;
            BlobParameters current = cancun;
            if (config.PragueTime is { } p && timestamp >= p) current = prague;
            if (config.OsakaTime is { } o && timestamp >= o)
            {
                current = osaka;
                foreach ((ulong at, BlobParameters value) in scheduled)
                {
                    if (at > timestamp) break;
                    current = value;
                }
            }
            spec.Parameters.BlobSchedule.Add(new BlobScheduleSettings
            {
                Timestamp = timestamp,
                Target = current.Target,
                Max = current.Max,
                BaseFeeUpdateFraction = current.Fraction
            });
        }
        return new JsonObject { ["cancun"] = cancun.Json(), ["prague"] = prague.Json(), ["osaka"] = osaka.Json(), ["scheduled"] = updates };
    }

    private static BlobParameters Blob(GethGenesisConfigJson config, string name, IReleaseSpec defaults) =>
        config.BlobSchedule is { } schedule && schedule.TryGetValue(name, out GethBlobScheduleEntry? entry)
            ? new(entry.Target, entry.Max, entry.BaseFeeUpdateFraction, name == "osaka" ? Osaka.Instance.MaxBlobsPerTx : entry.Max)
            : new(defaults.TargetBlobCount, defaults.MaxBlobCount, defaults.BlobBaseFeeUpdateFraction, defaults.MaxBlobsPerTx);

    private static (string Key, ulong? At)[] BlobUpdates(GethGenesisConfigJson c) =>
    [
        ("bpo1", c.Bpo1Time), ("bpo2", c.Bpo2Time), ("bpo3", c.Bpo3Time), ("bpo4", c.Bpo4Time), ("bpo5", c.Bpo5Time),
        ("Amsterdam", c.AmsterdamTime)
    ];

    private readonly record struct BlobParameters(ulong Target, ulong Max, ulong Fraction, ulong MaxPerTransaction)
    {
        internal ulong Allowance => Math.Min(Max, MaxPerTransaction);
        internal JsonObject Json() => new() { ["target"] = Target, ["max"] = Max, ["baseFeeUpdateFraction"] = Fraction };
    }
}
