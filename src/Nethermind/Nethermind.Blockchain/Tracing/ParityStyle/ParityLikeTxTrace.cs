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
    public byte[]? Output { get; set; }

    public Hash256? BlockHash { get; set; }

    [JsonConverter(typeof(ULongRawJsonConverter))]
    public ulong BlockNumber { get; set; }

    public int? TransactionPosition { get; set; }

    public Hash256? TransactionHash { get; set; }

    public ParityVmTrace? VmTrace { get; set; }

    // Inclusive [from0, to0, ...] frame index ranges rolled back by an EIP-8141 atomic batch unroll or failed ASSERT.
    // Declared before Action so streaming JSON readers see it before scanning the action tree.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal List<int>? RolledBackFrames { get; set; }

    public ParityTraceAction? Action { get; set; }

    // Null on legacy records. TraceStore keeps calls omitted by Parity outside its public tree.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal List<ParityTraceAction>? Precompiles { get; set; }

    [JsonPropertyName("stateDiff")]
    public Dictionary<Address, ParityAccountStateChange>? StateChanges { get; set; }
}
