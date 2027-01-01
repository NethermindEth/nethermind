// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.FlatFiles;

/// <summary>Writes a value that moves to the flat file store in the form that it is kept there.</summary>
/// <remarks>Values in the flat file store are never rewritten, so a conversion that the database still gets has to happen on the move.</remarks>
public interface IFlatFileValueConverter
{
    /// <summary>Writes <paramref name="value"/>, the database value of the block, to <paramref name="writer"/>.</summary>
    void Write(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, IFlatFileWriter writer);
}
