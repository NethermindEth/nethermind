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
/// The EIP leaves both addresses TBD. These are the execution-specs ones: the EIP-7997 factory deployments with the
/// provisional salts of the sys-asm 894003a init code, so they change whenever that code does. Chainspecs can override them
/// with <c>eip8483ValidatorContractAddress</c> and <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    public const string ValidatorContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string BuilderContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    // 0x0000cb477fCdAFcE22307A89f990BFF8f87795Aa
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0xcb, 0x47, 0x7f, 0xcd, 0xaf, 0xce, 0x22, 0x30, 0x7a, 0x89, 0xf9, 0x90, 0xbf, 0xf8, 0xf8, 0x77, 0x95, 0xaa]);

    // 0x000018973c6adDcd2AbdDE521F97BC7Bc5F4B9a3
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x18, 0x97, 0x3c, 0x6a, 0xdd, 0xcd, 0x2a, 0xbd, 0xde, 0x52, 0x1f, 0x97, 0xbc, 0x7b, 0xc5, 0xf4, 0xb9, 0xa3]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm 894003a). </summary>
    // 0x449d251c4b9f2d82fec3bf7e6bfe6825cd34d987032817584b31b82088df9ea3
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x44, 0x9d, 0x25, 0x1c, 0x4b, 0x9f, 0x2d, 0x82, 0xfe, 0xc3, 0xbf, 0x7e, 0x6b, 0xfe, 0x68, 0x25, 0xcd, 0x34, 0xd9, 0x87, 0x03, 0x28, 0x17, 0x58, 0x4b, 0x31, 0xb8, 0x20, 0x88, 0xdf, 0x9e, 0xa3]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm 894003a). </summary>
    // 0x918c3b18c8fe149c41e80d9f4b2ae7af3d023fa6f5fdad15f1aee3c85f652cd6
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x91, 0x8c, 0x3b, 0x18, 0xc8, 0xfe, 0x14, 0x9c, 0x41, 0xe8, 0x0d, 0x9f, 0x4b, 0x2a, 0xe7, 0xaf, 0x3d, 0x02, 0x3f, 0xa6, 0xf5, 0xfd, 0xad, 0x15, 0xf1, 0xae, 0xe3, 0xc8, 0x5f, 0x65, 0x2c, 0xd6]);
}
