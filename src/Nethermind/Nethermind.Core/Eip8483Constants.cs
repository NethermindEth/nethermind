// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Core;

/// <summary>
/// EIP-8483 post-quantum registration request predeploys, system-called at the end of each block
/// to dequeue validator and builder registration requests.
/// </summary>
/// <remarks>
/// The EIP leaves both addresses TBD. These are the execution-specs ones: the EIP-7997 factory deployments with a
/// zero salt of the sys-asm 894003a init code, so they change whenever that code does. A chainspec or a geth-style
/// genesis can override them with <c>eip8483ValidatorContractAddress</c> and <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    // 0xF9dEEA4E3482cDaCF690d97a3E82c555b73bDdCC
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0xf9, 0xde, 0xea, 0x4e, 0x34, 0x82, 0xcd, 0xac, 0xf6, 0x90, 0xd9, 0x7a, 0x3e, 0x82, 0xc5, 0x55, 0xb7, 0x3b, 0xdd, 0xcc]);

    // 0x17D2091847C9B8fCd5E91A7cC31AeeD4D8E4c8F0
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x17, 0xd2, 0x09, 0x18, 0x47, 0xc9, 0xb8, 0xfc, 0xd5, 0xe9, 0x1a, 0x7c, 0xc3, 0x1a, 0xee, 0xd4, 0xd8, 0xe4, 0xc8, 0xf0]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm 894003a). </summary>
    // 0x449d251c4b9f2d82fec3bf7e6bfe6825cd34d987032817584b31b82088df9ea3
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x44, 0x9d, 0x25, 0x1c, 0x4b, 0x9f, 0x2d, 0x82, 0xfe, 0xc3, 0xbf, 0x7e, 0x6b, 0xfe, 0x68, 0x25, 0xcd, 0x34, 0xd9, 0x87, 0x03, 0x28, 0x17, 0x58, 0x4b, 0x31, 0xb8, 0x20, 0x88, 0xdf, 0x9e, 0xa3]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm 894003a). </summary>
    // 0x918c3b18c8fe149c41e80d9f4b2ae7af3d023fa6f5fdad15f1aee3c85f652cd6
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x91, 0x8c, 0x3b, 0x18, 0xc8, 0xfe, 0x14, 0x9c, 0x41, 0xe8, 0x0d, 0x9f, 0x4b, 0x2a, 0xe7, 0xaf, 0x3d, 0x02, 0x3f, 0xa6, 0xf5, 0xfd, 0xad, 0x15, 0xf1, 0xae, 0xe3, 0xc8, 0x5f, 0x65, 0x2c, 0xd6]);
}
