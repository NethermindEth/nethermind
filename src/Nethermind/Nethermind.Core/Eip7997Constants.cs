// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;

namespace Nethermind.Core;

/// <summary>
/// Represents the <see href="https://eips.ethereum.org/EIPS/eip-7997">EIP-7997</see> (deterministic factory predeploy) parameters.
/// </summary>
public static class Eip7997Constants
{
    /// <summary>The <c>FACTORY_ADDRESS</c> parameter.</summary>
    public static readonly Address FactoryAddress = new("0x4e59b44847b379578588920cA78FbF26c0B4956C");

    /// <summary>The runtime code of the factory: <c>CREATE2</c> of <c>data[32:]</c> with salt <c>data[:32]</c>, returning the created address.</summary>
    public static ReadOnlyMemory<byte> FactoryCode { get; } = Bytes.FromHexString("0x7fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffe03601600081602082378035828234f58015156039578182fd5b8082525050506014600cf3");

    /// <summary>The hash of <see cref="FactoryCode"/>.</summary>
    public static readonly ValueHash256 FactoryCodeHash = new("0x2fa86add0aed31f33a762c9d88e807c475bd51d0f52bd0955754b2608f7e4989");

    /// <summary>The length of the salt that leads the factory's calldata.</summary>
    public const int SaltLength = 32;
}
