// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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

    /// <summary>Returns whether this trace captured zero-value precompile and query metadata.</summary>
    public bool HasCapturedPrecompiles() => Precompiles is not null;

    /// <summary>Merges captured zero-value precompile calls back into <see cref="Action"/> and renumbers trace addresses.</summary>
    /// <returns><see langword="false"/> if precompile capture metadata is missing or malformed.</returns>
    public bool TryMergeCapturedPrecompiles()
    {
        if (Precompiles is not { } calls) return false;
        if (calls.Count == 0) return true;
        if (Action is null) return false;
        int next = 0;
        MergePrecompiles(Action, calls, ref next);
        if (next != calls.Count) return false;
        RenumberTraceAddresses(Action);
        calls.Clear();
        return true;
    }

    // Excluded leaves have the position of the next visible sibling. Merge in execution
    // order using the original paths before assigning the full tree's trace addresses.
    private static void MergePrecompiles(ParityTraceAction parent, List<ParityTraceAction> calls, ref int next)
    {
        List<ParityTraceAction> children = parent.Subtraces;
        List<ParityTraceAction>? merged = null;
        for (int i = 0; i <= children.Count; i++)
        {
            while (next < calls.Count)
            {
                ParityTraceAction leaf = calls[next];
                ReadOnlySpan<int> path = leaf.TraceAddress.AsSpan();
                if (path.IsEmpty || path[^1] != i || !path[..^1].SequenceEqual(parent.TraceAddress.AsSpan())) break;
                merged ??= children.GetRange(0, i);
                leaf.IncludeInTrace = true;
                merged.Add(leaf);
                next++;
            }
            if (i == children.Count) break;
            ParityTraceAction child = children[i];
            if (next < calls.Count) MergePrecompiles(child, calls, ref next);
            merged?.Add(child);
        }
        if (merged is not null) parent.Subtraces = merged;
    }

    private static void RenumberTraceAddresses(ParityTraceAction parent)
    {
        for (int i = 0; i < parent.Subtraces.Count; i++)
        {
            ParityTraceAction child = parent.Subtraces[i];
            Span<int> path = child.TraceAddress.AsSpan();
            parent.TraceAddress.AsSpan().CopyTo(path);
            path[^1] = i;
            RenumberTraceAddresses(child);
        }
    }
}
