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
/// The EIP leaves both addresses TBD. These are the execution-specs ones: the EIP-7997 factory deployments of the
/// sys-asm a38d73b init code with the provisional salts <c>0x20ae1</c> (validator) and <c>0x185c2</c> (builder), chosen
/// for <c>0x0000</c>-prefixed addresses, so they change whenever that code does. A chainspec or a geth-style
/// genesis can override them with <c>eip8483ValidatorContractAddress</c> and <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    public const string PqValidatorRegistrationContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string PqBuilderRegistrationContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    // 0x00001d5A7FefeD30F9D0C889bC8C7936b6a96258
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x1d, 0x5a, 0x7f, 0xef, 0xed, 0x30, 0xf9, 0xd0, 0xc8, 0x89, 0xbc, 0x8c, 0x79, 0x36, 0xb6, 0xa9, 0x62, 0x58]);

    // 0x00001d225e8c1148b8f9C412a514727f9808ee20
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x1d, 0x22, 0x5e, 0x8c, 0x11, 0x48, 0xb8, 0xf9, 0xc4, 0x12, 0xa5, 0x14, 0x72, 0x7f, 0x98, 0x08, 0xee, 0x20]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm a38d73b). </summary>
    // 0x3d7996430907dabbe3ee136ffda11e3b56225a368a081fe0e2ea851b199ff8cb
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x3d, 0x79, 0x96, 0x43, 0x09, 0x07, 0xda, 0xbb, 0xe3, 0xee, 0x13, 0x6f, 0xfd, 0xa1, 0x1e, 0x3b, 0x56, 0x22, 0x5a, 0x36, 0x8a, 0x08, 0x1f, 0xe0, 0xe2, 0xea, 0x85, 0x1b, 0x19, 0x9f, 0xf8, 0xcb]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm a38d73b). </summary>
    // 0xcd3c2a3262cd9c9353a5f0728a5102efdc93db933745d3a66c9e74654703d09d
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xcd, 0x3c, 0x2a, 0x32, 0x62, 0xcd, 0x9c, 0x93, 0x53, 0xa5, 0xf0, 0x72, 0x8a, 0x51, 0x02, 0xef, 0xdc, 0x93, 0xdb, 0x93, 0x37, 0x45, 0xd3, 0xa6, 0x6c, 0x9e, 0x74, 0x65, 0x47, 0x03, 0xd0, 0x9d]);
}
