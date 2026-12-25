// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Blockchain.Historical;

/// <summary>Releases values that it lent out pinned.</summary>
public interface IPinnedValueOwner
{
    /// <summary>Releases the value lent with <paramref name="handle"/>; 0 releases nothing.</summary>
    void ReleasePinned(nint handle);
}
