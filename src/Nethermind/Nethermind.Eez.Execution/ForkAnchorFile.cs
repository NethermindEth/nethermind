// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Eez.Execution.Profiles;

namespace Nethermind.Eez.Execution;

/// <summary>
/// The fork file: the boundary data under <c>fork</c> and the complete EEZ profile under <c>config</c>. A fork never falls back to
/// default rules, so a file without an explicit profile, fee collector or EEZL2 address is refused.
/// </summary>
public static class ForkAnchorFile
{
    /// <exception cref="InvalidDataException">The file is not JSON, misses a field, or names a profile the fork cannot use.</exception>
    public static EezChainRules LoadRules(string path)
    {
        using FileStream file = File.OpenRead(path);
        try
        {
            using JsonDocument document = JsonDocument.Parse(file);
            return Read(document.RootElement);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path} is not a JSON fork file: {e.Message}", e);
        }
    }

    public static EezChainRules Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("config", out JsonElement config) || config.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("A fork file needs a config object with the EEZ profile.");
        }

        if (!config.TryGetProperty("eezProfile", out JsonElement profile) || profile.ValueKind != JsonValueKind.String
            || profile.GetString() != Rollup0ExecutionProfile.ProfileId || config.TryGetProperty(RollupXGenesis.SectionName, out _))
        {
            throw new InvalidDataException($"A fork file needs config.eezProfile \"{Rollup0ExecutionProfile.ProfileId}\" and no {RollupXGenesis.SectionName} section: a fork runs Rollup0 rules only.");
        }

        if (!root.TryGetProperty("fork", out JsonElement fork) || fork.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("A fork file needs a fork object.");
        }

        return Rollup0ExecutionProfile.Instance.ReadFork(in config, ReadAnchor(fork));
    }

    private static ForkAnchor ReadAnchor(JsonElement fork)
    {
        ulong number = Number(fork, "number");
        if (number == ulong.MaxValue)
        {
            throw new InvalidDataException("fork.number must leave room for the first era block.");
        }

        ulong firstEraTimestamp = Number(fork, "firstEraTimestamp");
        if (firstEraTimestamp == 0)
        {
            throw new InvalidDataException("fork.firstEraTimestamp must be positive.");
        }

        Hash256 eezl2CodeHash = Hash(fork, "eezl2CodeHash");
        if (eezl2CodeHash == Keccak.OfAnEmptyString)
        {
            throw new InvalidDataException("fork.eezl2CodeHash must be the hash of deployed code, not of empty code.");
        }

        return new ForkAnchor(number, Hash(fork, "hash"), Hash(fork, "stateRoot"), firstEraTimestamp, eezl2CodeHash);
    }

    private static JsonElement Required(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement value) ? value : throw new InvalidDataException($"fork.{name} is missing.");

    private static ulong Number(JsonElement parent, string name)
    {
        JsonElement value = Required(parent, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out ulong number)
            ? number
            : throw new InvalidDataException($"{name} must be an unsigned integer.");
    }

    private static Hash256 Hash(JsonElement parent, string name)
    {
        JsonElement value = Required(parent, name);
        return HexBytes(value, name) is { Length: 32 } bytes
            ? new Hash256(bytes)
            : throw new InvalidDataException($"{name} must be a 32-byte hex string.");
    }

    private static byte[] HexBytes(JsonElement value, string name)
    {
        string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (text is null || !text.StartsWith("0x", StringComparison.Ordinal) || text.Length % 2 != 0 || text.AsSpan(2).ContainsAnyExcept("0123456789abcdefABCDEF"))
        {
            throw new InvalidDataException($"{name} must be a 0x-prefixed even-length hex string.");
        }

        return Bytes.FromHexString(text);
    }
}
