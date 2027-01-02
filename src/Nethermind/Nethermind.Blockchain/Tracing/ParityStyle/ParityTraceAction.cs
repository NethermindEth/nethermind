// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.ParityStyle;

public class ParityTraceAction
{
    public CappedArray<int> TraceAddress { get; set; }
    public string? CallType { get; set; }
    public bool IncludeInTrace { get; set; } = true;
    public bool IsPrecompiled { get; set; }
    public string? Type { get; set; }
    public string? CreationMethod { get; set; }
    public Address? From { get; set; }
    public Address? To { get; set; }
    public ulong Gas { get; set; }
    public UInt256 Value { get; set; }
    public CappedArray<byte> Input { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public ParityTraceResult? Result { get; set; } = new();

    public List<ParityTraceAction> Subtraces { get; set; } = [];
    public Address? Author { get; set; }
    public string? RewardType { get; set; }
    public string? Error { get; set; }

    // Internal TraceStore/query metadata (populated only when CapturePrecompiles is enabled).
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ulong? ExecutionGasUsed { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool CodeDepositSkipped { get; set; }

    public void Reset()
    {
        TraceAddress = default;
        CallType = null;
        IncludeInTrace = true;
        IsPrecompiled = false;
        Type = null;
        CreationMethod = null;
        From = null;
        To = null;
        Gas = 0;
        Value = default;
        Input = default;
        if (Result is null)
        {
            Result = new ParityTraceResult();
        }
        else
        {
            Result.GasUsed = 0;
            Result.Output = null;
            Result.Address = null;
            Result.Code = null;
        }
        Subtraces.Clear();
        Author = null;
        RewardType = null;
        Error = null;
        ExecutionGasUsed = null;
        CodeDepositSkipped = false;
    }
}
