// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.State;

/// <summary>Reads the storage of a block access list state without marking a declared read as covered.</summary>
public interface IUncoveredStorageReader
{
    /// <summary>Reads <paramref name="storageCell"/> as a storage get does, without marking a declared read as covered.</summary>
    /// <remarks>
    /// For a check whose reads execution may not repeat: read coverage is block-wide and cannot be undone, so a marked
    /// read that execution never makes would hide an unused declared read and accept an invalid block.
    /// </remarks>
    void GetUncovered(in StorageCell storageCell, out UInt256 value);
}
