// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.JsonRpc;

namespace Nethermind.Arkiv.Rpc;

/// <summary><c>arkiv_*</c>: Arkiv's own reads at the head, run natively, and this node's entity archive for past blocks, as GolemDB keeps no history.</summary>
/// <remarks>Every state read answers <c>-32006</c> unless the recorded head is the canonical one or its held parent (<see cref="ArkivChain.TryReadAtCanonical"/>).</remarks>
public sealed class ArkivRpcModule(ArkivChain chain, IBlockTree blockTree) : IArkivRpcModule
{
    public const string ModuleName = "arkiv";
    private const int BlockUnavailableCode = -32006;
    private const string StateNotRetained = "state for this block is not retained";

    public ResultWrapper<JsonElement?> arkiv_getEntity(Hash256 key, string? block = null) =>
        TryBlock(block, out ulong? requested)
            ? Read("arkiv_getEntity", Params(key.ToString(), requested), requested,
                number => chain.EntityAt(key, number).Entity is { } entity && IsLive(entity, number) ? entity : null)
            : InvalidBlock(block);

    public ResultWrapper<JsonElement?> arkiv_debugEntityExists(Hash256 key, string? block = null) =>
        TryBlock(block, out ulong? requested)
            ? Read("arkiv_debugEntityExists", Params(key.ToString(), requested), requested,
                number => JsonSerializer.SerializeToElement(chain.EntityAt(key, number).Entity is not null))
            : InvalidBlock(block);

    public ResultWrapper<JsonElement?> arkiv_query(string query, JsonElement? options = null) =>
        Read("arkiv_query", Params(query, options), RequestedBlock(options, "atBlock"));

    public ResultWrapper<JsonElement?> arkiv_getEntityCount(JsonElement? request = null) =>
        Read("arkiv_getEntityCount", Params(request), RequestedBlock(request, "block"));

    /// <summary>The canonical head's number, timestamp and distance from its parent; no Arkiv state is read, so no state check refuses it.</summary>
    public ResultWrapper<JsonElement?> arkiv_getBlockTiming()
    {
        BlockHeader head = blockTree.Head?.Header ?? throw new InvalidOperationException("no head");
        BlockHeader? parent = head.Number == 0 ? null : blockTree.FindHeader(head.ParentHash!, BlockTreeLookupOptions.None);
        return ResultWrapper<JsonElement?>.Success(JsonSerializer.SerializeToElement(new Dictionary<string, ulong>
        {
            ["current_block"] = head.Number,
            ["current_block_time"] = head.Timestamp,
            ["duration"] = parent is null ? 0 : head.Timestamp - parent.Timestamp,
        }));
    }

    /// <summary>The block argument, a number as arkiv-reth takes it or a hex quantity as <c>eth_*</c> methods do; the binder hands over both as a string.</summary>
    public static bool TryBlock(string? block, out ulong? number)
    {
        number = null;
        if (string.IsNullOrEmpty(block) || block == "latest") return true;
        if (block.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!ulong.TryParse(block.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex)) return false;
            number = hex;
            return true;
        }
        if (!ulong.TryParse(block, NumberStyles.None, CultureInfo.InvariantCulture, out ulong n)) return false;
        number = n;
        return true;
    }

    /// <summary>The block an options object names, for a refused read's error only: the native method parses and checks it.</summary>
    private static ulong? RequestedBlock(JsonElement? options, string property) =>
        options is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(property, out JsonElement block) ? BlockValue(block) : null;

    private static ulong? BlockValue(JsonElement block) => block.ValueKind switch
    {
        JsonValueKind.Number when block.TryGetUInt64(out ulong value) => value,
        JsonValueKind.String when TryBlock(block.GetString(), out ulong? value) => value,
        _ => null,
    };

    private static ResultWrapper<JsonElement?> InvalidBlock(string? block) =>
        ResultWrapper<JsonElement?>.Fail($"invalid block param: {block}", ErrorCodes.InvalidParams);

    private static ResultWrapper<JsonElement?> BlockUnavailable(ulong requested, ulong latest)
    {
        string message = $"block {requested} is unavailable: {StateNotRetained}";
        JsonElement data = JsonSerializer.SerializeToElement(new { requested, latest, message });
        return ResultWrapper<JsonElement?>.Fail(message, BlockUnavailableCode, data);
    }

    /// <summary>Runs a state read; every refusal names the recorded height as the latest.</summary>
    /// <param name="readPast">Answers from the entity archive below the recorded height; null for a method that has no past.</param>
    private ResultWrapper<JsonElement?> Read(string method, string parameters, ulong? requested, Func<ulong, JsonElement?>? readPast = null)
    {
        ResultWrapper<JsonElement?>? past = null;
        (bool available, ulong latest, byte[]? response) = chain.TryReadAtCanonical(committed =>
        {
            if (readPast is null || requested is not { } number || number >= committed)
            {
                return (handle, commit) => ArkivNative.Rpc(handle, commit, method, parameters, committed);
            }
            past = chain.IsEntityHistoryUnavailable(number)
                ? BlockUnavailable(number, committed)
                : ResultWrapper<JsonElement?>.Success(readPast(number));
            return null;
        }, pastBlock: readPast is null ? null : requested);
        if (!available) return BlockUnavailable(requested ?? latest, latest);
        return response is null ? past! : Answer(response);
    }

    /// <summary>An entity is live at a block while its expiry is after it, as <c>arkiv-reth-rpc</c>'s <c>is_live</c>.</summary>
    private static bool IsLive(JsonElement entity, ulong block) =>
        entity.TryGetProperty("expiresAt", out JsonElement expiresAt)
        && ulong.Parse(expiresAt.GetString()!.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) > block;

    private static string Params(params object?[] values)
    {
        int length = values.Length;
        while (length > 0 && values[length - 1] is null) length--;
        return JsonSerializer.Serialize(values[..length]);
    }

    /// <summary>The answer in the native method's JSON, which holds <c>result</c> or <c>error</c>.</summary>
    private static ResultWrapper<JsonElement?> Answer(byte[] json)
    {
        JsonElement response = JsonSerializer.Deserialize<JsonElement>(json);
        if (response.TryGetProperty("result", out JsonElement result))
        {
            return ResultWrapper<JsonElement?>.Success(result.ValueKind == JsonValueKind.Null ? null : result);
        }
        JsonElement error = response.GetProperty("error");
        string message = error.GetProperty("message").GetString() ?? "error";
        int code = error.GetProperty("code").GetInt32();
        return new NativeError(message, code, error.TryGetProperty("data", out JsonElement data) ? data : null);
    }

    /// <summary>An error of Arkiv's own reads; <c>-32005</c>, a cursor it will not resume, is marked as the request's fault, or the server would answer HTTP 503.</summary>
    private sealed class NativeError : ResultWrapper<JsonElement?>
    {
        public NativeError(string message, int code, JsonElement? data)
        {
            Result = Result.Fail(message);
            ErrorCode = code;
            Data = data;
            HasErrorData = data is not null;
            IsRequestError = code == ErrorCodes.LimitExceeded;
        }
    }
}
