// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.JsonRpc;

namespace Nethermind.Arkiv.Rpc;

/// <summary>
/// <c>arkiv_*</c>. Reads at the head are Arkiv's own (<c>arkiv-reth-rpc</c> over the GolemDB store, natively), so their
/// answers and errors are the reference node's. GolemDB keeps no history, so a read at a past block refuses there with
/// <c>-32006</c>; this node can also archive every entity after every block, and answers <c>arkiv_getEntity</c> and
/// <c>arkiv_debugEntityExists</c> at a past block from that archive where it knows the archive is complete up to it.
/// Every state read (all but <c>arkiv_getBlockTiming</c>, which reads the canonical head's header) needs, once its
/// parameters are valid, the head the arkiv database records to be the canonical head (or, with
/// <see cref="IArkivConfig.HoldHeadBlock"/>, its parent) and no unrecorded adoption, which blocks reads until the
/// recovery the next import, build or start runs resolves it; otherwise it answers <c>-32006</c>. That check compares
/// the recorded head, not the store's files: an explicitly selected store can hold another block. A gap in entity
/// history alone leaves reads at the head available. A read the check admits first runs the one-time rebuild of an
/// older database's entity history, if one is due, and can still answer with an error; one that needs the native store,
/// while a failed swap has left it closed, tries the store's reopen before that, unless a read for a request or the
/// serving worker failed its try less than <see cref="ArkivChain.RollbackRetryInterval"/> before, when it throws that
/// try's failure; a reopen that fails again throws too, and neither runs the rebuild. The reopen itself can still have
/// written: the recovery of a restore's journal or of an unrecorded adoption, or a rewind to a genesis store found in
/// the store directory, which stays written, whole and with its stamp, when a later step fails. A failure within the
/// rewind writes none of it on the production database; a database whose batch writes each change at once can keep
/// part of it.
/// </summary>
public sealed class ArkivRpcModule(ArkivChain chain, IBlockTree blockTree) : IArkivRpcModule
{
    public const string ModuleName = "arkiv";
    private const int BlockUnavailableCode = -32006;
    private const string StateNotRetained = "state for this block is not retained";

    public ResultWrapper<JsonElement?> arkiv_getEntity(Hash256 key, string? block = null)
    {
        if (!TryBlock(block, out ulong? requested)) return InvalidBlock(block);
        return ReadAtCanonical(committedNumber =>
        {
            if (requested is { } number && number < committedNumber)
            {
                (bool found, JsonElement? entity) = chain.EntityAt(key, number);
                if (!found || entity is null) return ResultWrapper<JsonElement?>.Success(null);
                return ResultWrapper<JsonElement?>.Success(IsLive(entity.Value, number) ? entity : null);
            }
            return Native("arkiv_getEntity", Params(key.ToString(), requested));
        }, requested, historicalEntity: true);
    }

    public ResultWrapper<JsonElement?> arkiv_debugEntityExists(Hash256 key, string? block = null)
    {
        if (!TryBlock(block, out ulong? requested)) return InvalidBlock(block);
        return ReadAtCanonical(committedNumber =>
        {
            if (requested is { } number && number < committedNumber)
            {
                (bool found, JsonElement? entity) = chain.EntityAt(key, number);
                return ResultWrapper<JsonElement?>.Success(JsonSerializer.SerializeToElement(found && entity is not null));
            }
            return Native("arkiv_debugEntityExists", Params(key.ToString(), requested));
        }, requested, historicalEntity: true);
    }

    public ResultWrapper<JsonElement?> arkiv_query(string query, JsonElement? options = null) =>
        ReadAtCanonical(_ => Native("arkiv_query", Params(query, options)), RequestedBlock(options, "atBlock"));

    public ResultWrapper<JsonElement?> arkiv_getEntityCount(JsonElement? request = null) =>
        ReadAtCanonical(_ => Native("arkiv_getEntityCount", Params(request)), RequestedBlock(request, "block"));

    /// <summary>
    /// The canonical head's header: its number, timestamp and distance from its parent. It reads no Arkiv state, so
    /// neither the canonical-head check nor an unrecorded adoption refuses it, as they refuse the state reads.
    /// </summary>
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

    /// <summary>
    /// The block argument as arkiv-reth takes it — a JSON number (serde's <c>Option&lt;u64&gt;</c>) — and, as every
    /// <c>eth_*</c> method takes one, a hex quantity. A <c>string</c> parameter is how Nethermind's binder hands over
    /// both: a string's value, or a number's raw text.
    /// </summary>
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

    /// <summary>
    /// The block an options object names in <paramref name="property"/>, for a refused read's error only: when the read
    /// goes ahead, the native method parses and checks it. A JSON number or a string <see cref="TryBlock"/> takes;
    /// anything else counts as the head.
    /// </summary>
    private static ulong? RequestedBlock(JsonElement? options, string property) =>
        options is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(property, out JsonElement block) ? BlockValue(block) : null;

    /// <summary>
    /// The block a raw call of <paramref name="method"/> with the JSON array <paramref name="parametersJson"/> asks for,
    /// read as the registered method reads its block argument, for a refused read's error only; null when they name no
    /// block, or none it can read.
    /// </summary>
    internal static ulong? RequestedBlock(string method, string parametersJson)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(parametersJson);
            JsonElement parameters = document.RootElement;
            if (parameters.ValueKind != JsonValueKind.Array) return null;
            return method switch
            {
                "arkiv_getEntity" or "arkiv_debugEntityExists" => BlockValue(Parameter(parameters, 1)),
                "arkiv_query" => RequestedBlock(Parameter(parameters, 1), "atBlock"),
                "arkiv_getEntityCount" => RequestedBlock(Parameter(parameters, 0), "block"),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? Parameter(JsonElement parameters, int index) =>
        index < parameters.GetArrayLength() ? parameters[index] : null;

    private static ulong? BlockValue(JsonElement? block) => block switch
    {
        { ValueKind: JsonValueKind.Number } number when number.TryGetUInt64(out ulong value) => value,
        { ValueKind: JsonValueKind.String } text when TryBlock(text.GetString(), out ulong? value) => value,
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

    private ResultWrapper<JsonElement?> ReadAtCanonical(
        Func<ulong, ResultWrapper<JsonElement?>> read,
        ulong? requested = null,
        bool historicalEntity = false)
    {
        ResultWrapper<JsonElement?> Read(ulong committedNumber) =>
            historicalEntity && requested is { } number && number < committedNumber && chain.IsEntityHistoryUnavailable(number)
                ? BlockUnavailable(number, committedNumber)
                : read(committedNumber);

        // Every refusal reports the one recorded managed height the chain captured under its lock as the latest, and an
        // omitted block is that height too: not the canonical tip, and not always the block the store's files hold (an
        // explicitly selected store can hold another). A past entity is read from the arkiv database's history alone;
        // every other read asks the native store.
        (bool available, ulong latest, ResultWrapper<JsonElement?> result) =
            chain.TryReadAtCanonical(Read, needsStore: true, historicalBlock: historicalEntity ? requested : null);
        return available ? result : BlockUnavailable(requested ?? latest, latest);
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

    private ResultWrapper<JsonElement?> Native(string method, string parameters)
    {
        JsonElement response = chain.Rpc(method, parameters);
        if (response.TryGetProperty("result", out JsonElement result))
        {
            return ResultWrapper<JsonElement?>.Success(result.ValueKind == JsonValueKind.Null ? null : result);
        }
        JsonElement error = response.GetProperty("error");
        string message = error.GetProperty("message").GetString() ?? "error";
        int code = error.GetProperty("code").GetInt32();
        return new NativeError(message, code, error.TryGetProperty("data", out JsonElement data) ? data : null);
    }

    /// <summary>
    /// An error of Arkiv's own reads. Their <c>-32005</c> is a cursor the node will not resume from, so it is marked as
    /// the request's fault: the server otherwise takes that code for a limit of the node's own and answers HTTP 503.
    /// </summary>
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
