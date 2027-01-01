// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.ParityStyle;

public class ParityLikeTxTrace
{
    /// <summary>The format version the trace store wrote this trace with; zero for a trace that is not stored or was stored before versions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int StoreVersion { get; set; }

    public byte[]? Output { get; set; }

    public Hash256? BlockHash { get; set; }

    [JsonConverter(typeof(ULongRawJsonConverter))]
    public ulong BlockNumber { get; set; }

    public int? TransactionPosition { get; set; }

    public Hash256? TransactionHash { get; set; }

    public ParityVmTrace? VmTrace { get; set; }

    public ParityTraceAction? Action { get; set; }

    [JsonPropertyName("stateDiff")]
    public Dictionary<Address, ParityAccountStateChange>? StateChanges { get; set; }
}
