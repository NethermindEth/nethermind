// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Serialization;

namespace Nevm;

/// <summary>Source-generated metadata for the JSON-RPC responses <see cref="RpcForkDb"/> reads, so it needs no reflection.</summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RpcResponse))]
[JsonSerializable(typeof(RpcResponse[]))]
internal sealed partial class RpcJsonContext : JsonSerializerContext;

/// <summary>A JSON-RPC 2.0 response whose result, if any, is a string, as for every method <see cref="RpcForkDb"/> calls.</summary>
internal sealed class RpcResponse
{
    public long? Id { get; set; }

    public string? Result { get; set; }

    public RpcError? Error { get; set; }
}

/// <summary>The error member of a JSON-RPC 2.0 response.</summary>
internal sealed class RpcError
{
    public long Code { get; set; }

    public string? Message { get; set; }
}
