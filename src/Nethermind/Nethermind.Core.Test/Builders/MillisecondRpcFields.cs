// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Nethermind.Core.Extensions;
using Nethermind.Facade.Eth;

namespace Nethermind.Core.Test.Builders;

/// <summary>
/// Builds <see cref="RpcBlockFields"/> shaped like a chain with millisecond block timestamps: <c>timestampMs</c> on blocks and
/// headers, <c>blockTimestampMs</c> on their transactions and logs.
/// </summary>
public static class MillisecondRpcFields
{
    public const string BlockField = "timestampMs";
    public const string ContentsField = "blockTimestampMs";

    public static RpcBlockFields Of(ulong timestampMs)
    {
        JsonElement value = JsonSerializer.SerializeToElement(timestampMs.ToHexString(true));
        return new RpcBlockFields(new Dictionary<string, JsonElement> { [BlockField] = value }, new Dictionary<string, JsonElement> { [ContentsField] = value });
    }

    /// <summary>Reads back the millisecond timestamp a transaction or log carries, or <see langword="null"/> when it has none.</summary>
    public static ulong? Read(IDictionary<string, JsonElement>? contents) =>
        contents is not null && contents.TryGetValue(ContentsField, out JsonElement value)
            ? ulong.Parse(value.GetString().AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : null;
}
