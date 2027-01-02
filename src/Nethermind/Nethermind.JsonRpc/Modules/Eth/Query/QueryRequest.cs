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

/// <summary>A validated block bound: either a node <see cref="BlockParameter"/> or a canonical hex quantity above <see cref="ulong.MaxValue"/>.</summary>
internal readonly struct QueryBlockBound : IEquatable<QueryBlockBound>
{
    public BlockParameter? Parameter { get; }
    private readonly string? _aboveUInt64Hex;

    private QueryBlockBound(BlockParameter? parameter, string? aboveUInt64Hex)
    {
        Parameter = parameter;
        _aboveUInt64Hex = aboveUInt64Hex;
    }

    public bool IsAboveUInt64 => _aboveUInt64Hex is not null;

    public static QueryBlockBound FromParameter(BlockParameter parameter) => new(parameter, null);

    public static QueryBlockBound AboveUInt64(string canonicalHexLower) => new(null, canonicalHexLower);

    public static int CompareAboveUInt64(QueryBlockBound left, QueryBlockBound right)
    {
        string a = left._aboveUInt64Hex!;
        string b = right._aboveUInt64Hex!;
        int lenCmp = a.Length.CompareTo(b.Length);
        return lenCmp != 0 ? lenCmp : string.CompareOrdinal(a, b);
    }

    public bool Equals(QueryBlockBound other) =>
        _aboveUInt64Hex is not null
            ? string.Equals(_aboveUInt64Hex, other._aboveUInt64Hex, StringComparison.Ordinal)
            : other._aboveUInt64Hex is null && Parameter == other.Parameter;

    public override bool Equals(object? obj) => obj is QueryBlockBound other && Equals(other);

    public override int GetHashCode() => _aboveUInt64Hex is not null ? StringComparer.Ordinal.GetHashCode(_aboveUInt64Hex) : Parameter?.GetHashCode() ?? 0;

    public static bool operator ==(QueryBlockBound left, QueryBlockBound right) => left.Equals(right);

    public static bool operator !=(QueryBlockBound left, QueryBlockBound right) => !left.Equals(right);
}

/// <summary>A query request that passed validation, with typed filter values.</summary>
internal sealed class QueryRequest
{
    private static readonly string[] AddressFilters = ["miner", "from", "to", "address"];

    public QueryBlockBound? FromBlock { get; private set; }
    public QueryBlockBound? ToBlock { get; private set; }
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

    private static ReadOnlySpan<char> ValidateCanonicalHexQuantity(string? text, string message)
    {
        if (text is not { Length: >= 3 } || !text.StartsWith("0x", StringComparison.Ordinal) || (text.Length > 3 && text[2] == '0'))
            throw QueryException.Invalid(message);

        ReadOnlySpan<char> hex = text.AsSpan(2);
        for (int i = 0; i < hex.Length; i++)
        {
            char c = hex[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                throw QueryException.Invalid(message);
        }

        return hex;
    }

    private static ulong ParseTarget(string? text)
    {
        ReadOnlySpan<char> hex = ValidateCanonicalHexQuantity(text, "target must be a quantity");

        if (hex.Length == 1 && hex[0] == '0')
            throw QueryException.Invalid("target must be at least 0x1");

        if (hex.Length > 16)
            return ulong.MaxValue;

        return ulong.Parse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    }

    private static QueryBlockBound ParseBlockQuantity(string text, string name)
    {
        ReadOnlySpan<char> hex = ValidateCanonicalHexQuantity(text, $"{name} must be a quantity");
        if (hex.Length > 16)
            return QueryBlockBound.AboveUInt64(hex.ToString().ToLowerInvariant());

        return QueryBlockBound.FromParameter(new BlockParameter(ulong.Parse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)));
    }

    private static QueryBlockBound ParseBlock(JsonElement value, string name) => ReadString(value) switch
    {
        // MIP-16 defines earliest (explicit or omitted) as genesis (block 0), independent of LowestServedBlock.
        "earliest" => QueryBlockBound.FromParameter(new BlockParameter(0UL)),
        "latest" => QueryBlockBound.FromParameter(BlockParameter.Latest),
        "safe" => QueryBlockBound.FromParameter(BlockParameter.Safe),
        "finalized" => QueryBlockBound.FromParameter(BlockParameter.Finalized),
        string text => ParseBlockQuantity(text, name),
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
