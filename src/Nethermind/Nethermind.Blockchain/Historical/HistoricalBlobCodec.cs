// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Blockchain.Historical;

/// <summary>How the payload of a blob is stored.</summary>
/// <remarks>The values are written to disk.</remarks>
public enum HistoricalBlobCodec : byte
{
    None = 0,
    Snappy = 1,
    Lz4 = 2,
}
