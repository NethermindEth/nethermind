// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Historical;

namespace Nethermind.History;

/// <summary>The history pruner's cutoff for blocks and receipts.</summary>
/// <remarks>Takes the pruner lazily, as the pruner depends on the stores that read this cutoff.</remarks>
public sealed class BlockHistoryCutoff(Lazy<IHistoryPruner> historyPruner) : IHistoryCutoff
{
    public ulong? CutoffBlockNumber => historyPruner.Value.CutoffBlockNumber;
}

/// <summary>The history pruner's cutoff for block access lists.</summary>
/// <remarks>Takes the pruner lazily, as the pruner depends on the stores that read this cutoff.</remarks>
public sealed class BlockAccessListHistoryCutoff(Lazy<IHistoryPruner> historyPruner) : IHistoryCutoff
{
    public ulong? CutoffBlockNumber => historyPruner.Value.BalCutoffBlockNumber;
}
