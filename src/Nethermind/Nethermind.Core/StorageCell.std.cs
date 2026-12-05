// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Nethermind.Int256;

namespace Nethermind.Core;

public readonly partial struct StorageCell(Address address, in UInt256 index)
{
    // Index first: a cell is built with a 32-byte store of the index and an 8-byte store of the address, copied
    // between locals as a 32-byte move from offset 0 plus an 8-byte move, and copied to the heap as the
    // index's 32 bytes plus a barriered store of the reference. With the address first, those copies load
    // 32 bytes from offset 8 or 0 across two narrower stores, which cannot be forwarded and stall the load.
    [JsonInclude]
    public readonly UInt256 Index = index;
    private readonly AddressAsKey _address = address;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetHashCode64() => _address.Value.GetHashCode64(in Index);
}
