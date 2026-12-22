// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Blockchain.Historical;

/// <summary>Where history pruning cuts the values of a store off.</summary>
public interface IHistoryCutoff
{
    /// <summary>The block number below which values are pruned, or <see langword="null"/> when nothing is.</summary>
    ulong? CutoffBlockNumber { get; }
}
