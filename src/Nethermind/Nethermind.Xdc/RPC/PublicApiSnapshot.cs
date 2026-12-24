// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using System.Collections.Generic;

namespace Nethermind.Xdc.RPC;

public class PublicApiSnapshot
{
    /// <summary>
    /// Block number where the snapshot was created
    /// </summary>
    public ulong Number { get; set; }

    /// <summary>
    /// Block hash where the snapshot was created
    /// </summary>
    public required Hash256 Hash { get; set; }

    /// <summary>
    /// Set of authorized signers at this moment, keyed by address with an empty object as each value
    /// </summary>
    /// <remarks>Mirrors the reference client's <c>map[common.Address]struct{}</c>, which serializes as a JSON object.</remarks>
    public required Dictionary<Address, Empty> Signers { get; set; }

    public sealed class Empty
    {
        public static readonly Empty Instance = new();

        private Empty() { }
    }

}
