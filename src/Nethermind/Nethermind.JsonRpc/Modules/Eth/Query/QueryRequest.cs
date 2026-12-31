// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.JsonRpc.Modules.Eth.Query;

/// <summary>The primary object type, joinable relations and filter keys of one query method.</summary>
internal sealed record QueryKind(string Primary, string[] Relations, string[] Filters);

/// <summary>A query failure with its JSON-RPC error code.</summary>
internal sealed class QueryException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;

    public static QueryException Invalid(string message) => new(ErrorCodes.InvalidParams, message);
}

/// <summary>A query request that passed validation, with typed filter values.</summary>
internal sealed class QueryRequest
{
    private static readonly string[] AddressFilters = ["miner", "from", "to", "address"];

    public BlockParameter? FromBlock { get; private set; }
    public BlockParameter? ToBlock { get; private set; }
    public bool Descending { get; private set; }
    public ulong? Target { get; private set; }

    /// <summary>The address sets of the address filters that are present, keyed by filter name.</summary>
    public Dictionary<string, HashSet<Address>> Addresses { get; } = [];
    public byte[][]? Selectors { get; private set; }
    public Hash256[]?[]? Topics { get; private set; }
    public bool IncludeReverted { get; private set; }

    /// <summary>The selected field names per object type; <c>null</c> selects every field.</summary>
    public Dictionary<string, HashSet<string>?> Fields { get; private set; } = [];

    /// <summary>Validates <paramref name="request"/> against <paramref name="kind"/>.</summary>
    /// <exception cref="QueryException">The request is invalid (<see cref="ErrorCodes.InvalidParams"/>).</exception>
    public static QueryRequest Parse(JsonElement request, QueryKind kind, IReadOnlyDictionary<string, HashSet<string>> supportedFields)
    {
        if (request.ValueKind != JsonValueKind.Object) throw QueryException.Invalid("request must be an object");

        QueryRequest r = new() { Fields = { [kind.Primary] = null } };
        foreach (JsonProperty property in request.EnumerateObject())
        {
            JsonElement value = property.Value;
            switch (property.Name)
            {
                case "fromBlock":
                    r.FromBlock = ParseBlock(value, property.Name);
                    break;
                case "toBlock":
                    r.ToBlock = ParseBlock(value, property.Name);
                    break;
                case "order":
                    r.Descending = ReadString(value) switch
                    {
                        "asc" => false,
                        "desc" => true,
                        _ => throw QueryException.Invalid("order must be asc or desc")
                    };
                    break;
                case "target":
                    r.Target = ParseTarget(ReadString(value));
                    break;
                case "filter":
                    r.ParseFilter(value, kind);
                    break;
                case "fields":
                    r.Fields = ParseFields(value, kind, supportedFields);
                    break;
                default:
                    throw QueryException.Invalid($"unknown request key {property.Name}");
            }
        }

        return r;
    }

    private static string? ReadString(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ulong ParseTarget(string? text)
    {
        if (text is not { Length: >= 3 } || !text.StartsWith("0x", StringComparison.Ordinal) || (text.Length > 3 && text[2] == '0'))
            throw QueryException.Invalid("target must be a quantity");

        ReadOnlySpan<char> hex = text.AsSpan(2);
        for (int i = 0; i < hex.Length; i++)
        {
            char c = hex[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                throw QueryException.Invalid("target must be a quantity");
        }

        if (hex.Length == 1 && hex[0] == '0')
            throw QueryException.Invalid("target must be at least 0x1");

        if (hex.Length > 16)
            return ulong.MaxValue;

        return ulong.Parse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    }

    private static ulong ParseQuantity(string? text, string name) =>
        text is { Length: >= 3 and <= 18 } && text.StartsWith("0x", StringComparison.Ordinal) &&
        (text.Length == 3 || text[2] != '0') && text[^1] != '\0' &&
        ulong.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong number)
            ? number : throw QueryException.Invalid($"{name} must be a quantity");

    private static BlockParameter ParseBlock(JsonElement value, string name) => ReadString(value) switch
    {
        "earliest" => BlockParameter.Earliest,
        "latest" => BlockParameter.Latest,
        "safe" => BlockParameter.Safe,
        "finalized" => BlockParameter.Finalized,
        string text => new BlockParameter(ParseQuantity(text, name)),
        _ => throw QueryException.Invalid($"{name} must be a quantity or a tag")
    };

    private void ParseFilter(JsonElement filter, QueryKind kind)
    {
        if (filter.ValueKind != JsonValueKind.Object) throw QueryException.Invalid("filter must be an object");

        foreach (JsonProperty property in filter.EnumerateObject())
        {
            string name = property.Name;
            JsonElement value = property.Value;
            if (Array.IndexOf(kind.Filters, name) < 0) throw QueryException.Invalid($"unknown filter {name}");

            if (Array.IndexOf(AddressFilters, name) >= 0)
            {
                Addresses[name] = [.. OneOrMany(value, name, Address.Size, static bytes => new Address(bytes))];
            }
            else if (name == "selector")
            {
                Selectors = OneOrMany(value, name, 4, static bytes => bytes);
            }
            else if (name == "topics")
            {
                Topics = ParseTopics(value);
            }
            else
            {
                IncludeReverted = value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw QueryException.Invalid($"{name} must be a boolean")
                };
            }
        }
    }

    private static Hash256[]?[] ParseTopics(JsonElement value)
    {
        int count = value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 0;
        if (count is 0 or > 4) throw QueryException.Invalid("topics must be a non-empty array of at most 4 entries");

        Hash256[]?[] topics = new Hash256[]?[count];
        int i = 0;
        foreach (JsonElement entry in value.EnumerateArray())
        {
            topics[i++] = entry.ValueKind == JsonValueKind.Null ? null : OneOrMany(entry, "topics", Hash256.Size, static bytes => new Hash256(bytes));
        }

        return topics;
    }

    /// <summary>Reads a filter value given as one item or as a non-empty array of items without <c>null</c>.</summary>
    private static T[] OneOrMany<T>(JsonElement value, string name, int size, Func<byte[], T> decode)
    {
        T Read(JsonElement item)
        {
            if (ReadString(item) is not { } text || text.Length != 2 + size * 2 || !text.StartsWith("0x", StringComparison.Ordinal))
                throw QueryException.Invalid($"filter {name} must be {size} bytes of hex data");

            try
            {
                return decode(Convert.FromHexString(text.AsSpan(2)));
            }
            catch (FormatException)
            {
                throw QueryException.Invalid($"invalid filter {name}");
            }
        }

        if (value.ValueKind != JsonValueKind.Array) return [Read(value)];
        T[] items = new T[value.GetArrayLength()];
        if (items.Length == 0) throw QueryException.Invalid($"filter {name} cannot be an empty array");

        int i = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            items[i++] = Read(item);
        }

        return items;
    }

    private static Dictionary<string, HashSet<string>?> ParseFields(JsonElement value, QueryKind kind, IReadOnlyDictionary<string, HashSet<string>> supportedFields)
    {
        if (value.ValueKind != JsonValueKind.Object) throw QueryException.Invalid("fields must be an object");

        Dictionary<string, HashSet<string>?> fields = [];
        foreach (JsonProperty property in value.EnumerateObject())
        {
            string type = property.Name;
            if (type != kind.Primary && Array.IndexOf(kind.Relations, type) < 0) throw QueryException.Invalid($"unsupported relation {type}");

            JsonElement names = property.Value;
            if (names.ValueKind == JsonValueKind.String && names.GetString() == "all")
            {
                fields[type] = null;
                continue;
            }

            if (names.ValueKind != JsonValueKind.Array || names.GetArrayLength() == 0)
                throw QueryException.Invalid($"fields.{type} must be \"all\" or a non-empty array");

            HashSet<string> selected = [];
            foreach (JsonElement name in names.EnumerateArray())
            {
                string? field = ReadString(name);
                if (field is null || !supportedFields[type].Contains(field)) throw QueryException.Invalid($"unsupported {type} field {name}");
                selected.Add(field);
            }

            fields[type] = selected;
        }

        return fields.ContainsKey(kind.Primary) ? fields : throw QueryException.Invalid($"fields must select {kind.Primary}");
    }
}
