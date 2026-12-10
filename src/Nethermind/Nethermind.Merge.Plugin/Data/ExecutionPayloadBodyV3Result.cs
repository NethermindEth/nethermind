// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Serialization;
using Nethermind.Core;

namespace Nethermind.Merge.Plugin.Data;

/// <summary>An <see cref="ExecutionPayloadBodyV2Result"/> with the block's EIP-8141 dependency proof.</summary>
public class ExecutionPayloadBodyV3Result(Transaction[] transactions, Withdrawal[]? withdrawals, byte[]? blockAccessList, byte[]? dependencyProof)
    : ExecutionPayloadBodyV2Result(transactions, withdrawals, blockAccessList)
{
    /// <summary>The block's dependency proof, <c>0x</c> when it is the empty one.</summary>
    /// <remarks>Engine API: the key is always present, a literal <c>null</c> for a block before the fork or whose proof is not stored.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonPropertyOrder(1)]
    public byte[]? DependencyProof { get; set; } = dependencyProof;
}
