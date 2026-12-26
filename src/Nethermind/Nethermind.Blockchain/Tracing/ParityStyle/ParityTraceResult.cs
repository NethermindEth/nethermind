// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Serialization;
using Nethermind.Core;

namespace Nethermind.Blockchain.Tracing.ParityStyle;

[JsonConverter(typeof(ParityTraceResultConverter))]
public class ParityTraceResult
{
    public ulong GasUsed { get; set; }
    /// <summary>The signed net EIP-8037 state gas of the action and its descendants, from Amsterdam.</summary>
    public long? StateGasUsed { get; set; }
    public byte[]? Output { get; set; }
    public Address? Address { get; set; }
    public byte[]? Code { get; set; }
}
