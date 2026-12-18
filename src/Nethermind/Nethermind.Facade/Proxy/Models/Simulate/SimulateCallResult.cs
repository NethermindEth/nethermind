// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nethermind.Core;

namespace Nethermind.Facade.Proxy.Models.Simulate;

public class SimulateCallResult
{
    /// <summary>The account a frame transaction's gas was charged to; absent for other transactions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Address? Payer { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FrameResult[]? FrameResults { get; set; }
    public ulong Status { get; set; }
    public byte[]? ReturnData { get; set; }
    public ulong? GasUsed { get; set; }
    public ulong? MaxUsedGas { get; set; }
    public Error? Error { get; set; }
    public ICollection<Log> Logs { get; set; } = [];
}
