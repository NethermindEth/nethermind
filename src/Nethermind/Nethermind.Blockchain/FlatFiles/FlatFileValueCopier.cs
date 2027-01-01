// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.FlatFiles;

/// <summary>Moves values unchanged.</summary>
public sealed class FlatFileValueCopier : IFlatFileValueConverter
{
    public static readonly FlatFileValueCopier Instance = new();

    public void Write(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, IFlatFileWriter writer) => writer.Write(value);
}
