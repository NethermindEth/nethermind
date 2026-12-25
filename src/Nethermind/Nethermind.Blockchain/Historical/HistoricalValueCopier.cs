// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>Moves values unchanged.</summary>
public sealed class HistoricalValueCopier : IHistoricalValueConverter
{
    public static readonly HistoricalValueCopier Instance = new();

    public void Write(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, IHistoricalBlobWriter writer) => writer.Write(value);
}
