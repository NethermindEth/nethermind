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
/// sys-asm fa4dbd6 init code (the builder's is unchanged since a38d73b) with the provisional salts <c>0x2ed53</c>
/// (validator) and <c>0x185c2</c> (builder), chosen for <c>0x0000</c>-prefixed addresses, so they change whenever
/// that code does. A chainspec or a geth-style genesis can override them with <c>eip8483ValidatorContractAddress</c>
/// and <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    public const string PqValidatorRegistrationContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string PqBuilderRegistrationContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    // 0x0000A087e18201ADFAb5f03b33Cb571F7E158344
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0xa0, 0x87, 0xe1, 0x82, 0x01, 0xad, 0xfa, 0xb5, 0xf0, 0x3b, 0x33, 0xcb, 0x57, 0x1f, 0x7e, 0x15, 0x83, 0x44]);

    // 0x00001d225e8c1148b8f9C412a514727f9808ee20
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x1d, 0x22, 0x5e, 0x8c, 0x11, 0x48, 0xb8, 0xf9, 0xc4, 0x12, 0xa5, 0x14, 0x72, 0x7f, 0x98, 0x08, 0xee, 0x20]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm fa4dbd6). </summary>
    // 0x9c834d0c1bdf2e65eb4070ab448457de21f80f3bdffc227a2ffce1b13b012c22
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x9c, 0x83, 0x4d, 0x0c, 0x1b, 0xdf, 0x2e, 0x65, 0xeb, 0x40, 0x70, 0xab, 0x44, 0x84, 0x57, 0xde, 0x21, 0xf8, 0x0f, 0x3b, 0xdf, 0xfc, 0x22, 0x7a, 0x2f, 0xfc, 0xe1, 0xb1, 0x3b, 0x01, 0x2c, 0x22]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm a38d73b). </summary>
    // 0xcd3c2a3262cd9c9353a5f0728a5102efdc93db933745d3a66c9e74654703d09d
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xcd, 0x3c, 0x2a, 0x32, 0x62, 0xcd, 0x9c, 0x93, 0x53, 0xa5, 0xf0, 0x72, 0x8a, 0x51, 0x02, 0xef, 0xdc, 0x93, 0xdb, 0x93, 0x37, 0x45, 0xd3, 0xa6, 0x6c, 0x9e, 0x74, 0x65, 0x47, 0x03, 0xd0, 0x9d]);
}
