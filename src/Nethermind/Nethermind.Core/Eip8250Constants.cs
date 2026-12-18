// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;

namespace Nethermind.Core;

/// <summary><see href="https://eips.ethereum.org/EIPS/eip-8250">EIP-8250</see> (Keyed Nonces) parameters.</summary>
public static class Eip8250Constants
{
    public const int MaxNonceKeys = 16;
    public const ulong MaxNonceSeq = ulong.MaxValue;

    /// <summary><c>KEYED_NONCE_ACCESS_COST</c>: the cold read and the write of one <c>NONCE_MANAGER</c> slot.</summary>
    public const ulong KeyedNonceAccessCost = Eip8038Constants.ColdStorageAccess + Eip8038Constants.StorageWrite;

    public static readonly Address NonceManagerAddress = new("0x8250968C12e01A19d6F667b9B2F3b3A4d0e51cB7");

    /// <summary>The canonical runtime code of <c>NONCE_MANAGER</c>.</summary>
    /// <remarks>
    /// <c>NONCE_MANAGER_CODE</c> in the EIP-8250 Constants table, a runtime equivalent to <c>revert(0, 0)</c>, so only the
    /// protocol writes keyed nonces. The protocol does not install it: per EIP-8250 Activation, the chain must already hold
    /// it at <see cref="NonceManagerAddress"/>, from the keyless deployment transaction or from genesis.
    /// </remarks>
    public static ReadOnlyMemory<byte> NonceManagerCode { get; } = Bytes.FromHexString("0x60006000fd");

    public static ValueHash256 NonceManagerCodeHash { get; } = ValueKeccak.Compute(NonceManagerCode.Span);
}
