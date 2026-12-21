// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Historical;

namespace Nethermind.History;

public class HistoryConfig : IHistoryConfig
{
    public PruningModes Pruning { get; set; } = PruningModes.Disabled;
    public uint? RetentionEpochs { get; set; }
    public uint? BalRetentionEpochs { get; set; }
    public ulong PruningInterval { get; set; } = 8;
    public uint PruningTimeoutSeconds { get; set; } = 2;
    public bool CompactBlocksOnPrune { get; set; }
    public bool FlatFiles { get; set; }
    public HistoricalBlobCodec FlatFilesCompression { get; set; } = HistoricalBlobCodec.None;
}
