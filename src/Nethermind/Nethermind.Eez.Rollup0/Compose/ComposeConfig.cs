// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Eez.Compose;

/// <summary>The config a composer and its sequencer must agree on before the link carries anything.</summary>
/// <remarks>
/// The sequencer compares every field of a subscription with its own and refuses one that differs with
/// <c>FAILED_PRECONDITION</c>, naming each field; the version is compared first, so a composer of another version is refused for
/// it alone. The fields and their wire form follow upstream eez-rollup0 <c>eez-compose-rpc</c>'s <c>ComposeConfig</c>.
/// </remarks>
public sealed record ComposeConfig(
    ulong RollupId,
    ulong L2ChainId,
    Hash256 GenesisHash,
    Address Registry,
    Address Eezl2,
    ulong L1BlockTimeMs,
    ulong L2BlockTimeMs,
    Hash256 ChainSpecDigest,
    uint BlockRulesVersion,
    Address? FeeCollector)
{
    /// <summary>The compose.v1 protocol version both sides must speak.</summary>
    public const uint Version = 1;

    /// <summary>
    /// The version of the rules a block is built and checked by: upstream's <c>BLOCK_RULES_VERSION</c>, bumped whenever a block one
    /// release builds is invalid for another.
    /// </summary>
    public const uint BlockRules = 1;

    private static readonly UInt256 MainnetParisTtd = UInt256.Parse("58750000000000000000000");
    private static readonly UInt256 SepoliaParisTtd = UInt256.Parse("17000000000000000");

    private static readonly (string Fork, string Key)[] BlockForks =
    [
        ("Homestead", "homesteadBlock"), ("Dao", "daoForkBlock"), ("Tangerine", "eip150Block"), ("SpuriousDragon", "eip155Block"),
        ("Byzantium", "byzantiumBlock"), ("Constantinople", "constantinopleBlock"), ("Petersburg", "petersburgBlock"),
        ("Istanbul", "istanbulBlock"), ("MuirGlacier", "muirGlacierBlock"), ("Berlin", "berlinBlock"), ("London", "londonBlock"),
        ("ArrowGlacier", "arrowGlacierBlock"), ("GrayGlacier", "grayGlacierBlock"),
    ];

    private static readonly (string Fork, string Key)[] TimeForks =
    [
        ("Shanghai", "shanghaiTime"), ("Cancun", "cancunTime"), ("Prague", "pragueTime"), ("Osaka", "osakaTime"),
        ("Bpo1", "bpo1Time"), ("Bpo2", "bpo2Time"), ("Bpo3", "bpo3Time"), ("Bpo4", "bpo4Time"), ("Bpo5", "bpo5Time"),
        ("Amsterdam", "amsterdamTime"), ("Bogota", "bogotaTime"),
    ];

    /// <summary>The config of a node whose L2 genesis file is <paramref name="genesisPath"/>.</summary>
    /// <exception cref="InvalidDataException">The genesis file or its config cannot be read.</exception>
    public static ComposeConfig Load(string genesisPath, ulong rollupId, ulong l2ChainId, Hash256 genesisHash, Address registry, Address eezl2,
        ulong l1BlockTimeMs, ulong l2BlockTimeMs)
    {
        using JsonDocument genesis = JsonDocument.Parse(File.ReadAllBytes(genesisPath));
        if (!genesis.RootElement.TryGetProperty("config", out JsonElement config) || config.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{genesisPath} has no config object.");

        Address? feeCollector = config.TryGetProperty("feeCollector", out JsonElement collector) && collector.ValueKind != JsonValueKind.Null
            ? Address.TryParse(collector.GetString(), out Address? parsed) ? parsed : throw new InvalidDataException("The genesis feeCollector is not an address.")
            : null;
        return new ComposeConfig(rollupId, l2ChainId, genesisHash, registry, eezl2, l1BlockTimeMs, l2BlockTimeMs,
            Digest(genesisHash, config), BlockRules, feeCollector);
    }

    /// <summary>A digest of the L2 chain spec: its genesis hash and every hardfork with its activation, as reth reads them.</summary>
    /// <remarks>
    /// keccak256 of the genesis hash followed by one <c>"{fork}: {activation}\n"</c> line per scheduled fork, sorted. The forks and
    /// their activations are those reth v2.11.0's <c>ChainSpec::from(Genesis)</c> takes from the genesis config, and the lines those
    /// upstream's <c>chain_spec_digest</c> writes, so a Nethermind node and an upstream one on the same genesis agree on it.
    /// </remarks>
    /// <exception cref="InvalidDataException">A fork's activation is not a number.</exception>
    public static Hash256 Digest(Hash256 genesisHash, JsonElement config)
    {
        List<string> forks = ["Frontier: block 0\n"];
        foreach ((string fork, string key) in BlockForks)
        {
            if (Quantity(config, key) is { } block) forks.Add($"{fork}: block {block}\n");
        }

        if (BigQuantity(config, "terminalTotalDifficulty") is { } ttd)
        {
            ulong? netsplit = Quantity(config, "mergeNetsplitBlock");
            ulong chainId = Quantity(config, "chainId") ?? 0;
            ulong activation = netsplit ?? (chainId == 1 && ttd == MainnetParisTtd ? 15537394UL
                : chainId == 11155111 && ttd == SepoliaParisTtd ? 1735371UL : 0UL);
            forks.Add($"Paris: total difficulty {ttd} from block {activation}, fork block {(netsplit is { } n ? $"Some({n})" : "None")}\n");
        }

        foreach ((string fork, string key) in TimeForks)
        {
            if (Quantity(config, key) is { } time) forks.Add($"{fork}: timestamp {time}\n");
        }

        forks.Sort(StringComparer.Ordinal);
        byte[] lines = Encoding.UTF8.GetBytes(string.Concat(forks));
        byte[] preimage = new byte[Hash256.Size + lines.Length];
        genesisHash.Bytes.CopyTo(preimage);
        lines.CopyTo(preimage, Hash256.Size);
        return Keccak.Compute(preimage);
    }

    /// <summary>The subscription a composer process with <paramref name="secret"/> sends with this config.</summary>
    public SubscribeRequest ToRequest(byte[] secret, string name) => new()
    {
        Version = Version,
        RollupId = RollupId,
        L2ChainId = L2ChainId,
        GenesisHash = ByteString.CopyFrom(GenesisHash.Bytes),
        Registry = ByteString.CopyFrom(Registry.Bytes),
        Eezl2 = ByteString.CopyFrom(Eezl2.Bytes),
        L1BlockTimeMs = L1BlockTimeMs,
        L2BlockTimeMs = L2BlockTimeMs,
        ChainSpecDigest = ByteString.CopyFrom(ChainSpecDigest.Bytes),
        BlockRulesVersion = BlockRulesVersion,
        Name = name,
        Secret = ByteString.CopyFrom(secret),
        FeeCollector = FeeCollector is null ? ByteString.Empty : ByteString.CopyFrom(FeeCollector.Bytes),
    };

    /// <summary>The config a subscription carries.</summary>
    /// <exception cref="RpcException">
    /// <c>FAILED_PRECONDITION</c> for another version, compared before any other field; <c>INVALID_ARGUMENT</c> for a field that
    /// is absent or malformed.
    /// </exception>
    public static ComposeConfig FromRequest(SubscribeRequest request)
    {
        uint version = Wire.Required(request.HasVersion, request.Version, "version");
        if (version != Version) throw Refused([$"version: composer has {version}, sequencer has {Version}"]);

        return new ComposeConfig(
            Wire.Required(request.HasRollupId, request.RollupId, "rollup_id"),
            Wire.Required(request.HasL2ChainId, request.L2ChainId, "l2_chain_id"),
            Wire.Hash(request.GenesisHash, "genesis_hash"),
            Wire.Address(request.Registry, "registry"),
            Wire.Address(request.Eezl2, "eezl2"),
            Wire.Required(request.HasL1BlockTimeMs, request.L1BlockTimeMs, "l1_block_time_ms"),
            Wire.Required(request.HasL2BlockTimeMs, request.L2BlockTimeMs, "l2_block_time_ms"),
            Wire.Hash(request.ChainSpecDigest, "chain_spec_digest"),
            Wire.Required(request.HasBlockRulesVersion, request.BlockRulesVersion, "block_rules_version"),
            request.FeeCollector.IsEmpty ? null : Wire.Address(request.FeeCollector, "fee_collector"));
    }

    /// <summary>Each field where <paramref name="composer"/> differs from this, the sequencer's config.</summary>
    public IReadOnlyList<string> Mismatches(ComposeConfig composer)
    {
        List<string> mismatches = [];
        Add("rollup_id", composer.RollupId, RollupId);
        Add("l2_chain_id", composer.L2ChainId, L2ChainId);
        Add("genesis_hash", composer.GenesisHash, GenesisHash);
        Add("registry", composer.Registry, Registry);
        Add("eezl2", composer.Eezl2, Eezl2);
        Add("l1_block_time_ms", composer.L1BlockTimeMs, L1BlockTimeMs);
        Add("l2_block_time_ms", composer.L2BlockTimeMs, L2BlockTimeMs);
        Add("chain_spec_digest", composer.ChainSpecDigest, ChainSpecDigest);
        Add("block_rules_version", composer.BlockRulesVersion, BlockRulesVersion);
        Add("fee_collector", composer.FeeCollector?.ToString() ?? "none", FeeCollector?.ToString() ?? "none");
        return mismatches;

        void Add(string field, object theirs, object ours)
        {
            if (Mismatch(field, theirs, ours) is { } mismatch) mismatches.Add(mismatch);
        }
    }

    /// <summary>The refusal of a subscription for <paramref name="mismatches"/>.</summary>
    public static RpcException Refused(IReadOnlyList<string> mismatches) =>
        new(new Status(StatusCode.FailedPrecondition, $"config mismatch: {string.Join("; ", mismatches)}"));

    private static string? Mismatch(string field, object composer, object sequencer)
    {
        string theirs = Convert.ToString(composer, CultureInfo.InvariantCulture)!;
        string ours = Convert.ToString(sequencer, CultureInfo.InvariantCulture)!;
        return theirs == ours ? null : $"{field}: composer has {theirs}, sequencer has {ours}";
    }

    private static ulong? Quantity(JsonElement config, string key) => BigQuantity(config, key) is not { } value ? null
        : value <= ulong.MaxValue ? (ulong)value : throw new InvalidDataException($"The genesis {key} exceeds 64 bits.");

    private static UInt256? BigQuantity(JsonElement config, string key)
    {
        if (!config.TryGetProperty(key, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return null;

        string text = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString()!,
            _ => throw new InvalidDataException($"The genesis {key} is not a number."),
        };
        bool parsed = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? UInt256.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out UInt256 result)
            : UInt256.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        return parsed ? result : throw new InvalidDataException($"The genesis {key} is not a number: {text}.");
    }
}
