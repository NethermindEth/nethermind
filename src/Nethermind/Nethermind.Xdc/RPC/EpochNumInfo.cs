// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Int256;
using System.Text.Json.Serialization;

namespace Nethermind.Xdc.RPC;

public class EpochNumInfo
{
    [JsonPropertyName("hash")]
    public Hash256? EpochBlockHash { get; set; }

    [JsonPropertyName("round")]
    public UInt256? EpochRound { get; set; }

    [JsonPropertyName("firstBlock")]
    public UInt256? EpochFirstBlockNumber { get; set; }

    [JsonPropertyName("lastBlock")]
    public UInt256? EpochLastBlockNumber { get; set; }

    [JsonPropertyName("consensusVersion")]
    public string? EpochConsensusVersion { get; set; }
}
