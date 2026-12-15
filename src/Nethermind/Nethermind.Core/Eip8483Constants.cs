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
/// sys-asm 31048c8 init code with the provisional salts <c>0x3652</c> (validator) and <c>0x3c9ac</c> (builder), chosen
/// for <c>0x0000</c>-prefixed addresses, so they change whenever that code does. The code calls the leanXMSS verifier
/// at <c>0xEF9df76BFB80819dB58B480FD4bfE3B623E79ABF</c> (salt 42), so a new verifier moves both. A chainspec or a
/// geth-style genesis can override them with <c>eip8483ValidatorContractAddress</c> and
/// <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    public const string PqValidatorRegistrationContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string PqBuilderRegistrationContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    // 0x00008c3762c281b0aeE4831230d8C5ED5D65c964
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x8c, 0x37, 0x62, 0xc2, 0x81, 0xb0, 0xae, 0xe4, 0x83, 0x12, 0x30, 0xd8, 0xc5, 0xed, 0x5d, 0x65, 0xc9, 0x64]);

    // 0x00001F97d1872Df5cd974f1f686566c54A45DfaA
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x1f, 0x97, 0xd1, 0x87, 0x2d, 0xf5, 0xcd, 0x97, 0x4f, 0x1f, 0x68, 0x65, 0x66, 0xc5, 0x4a, 0x45, 0xdf, 0xaa]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm 31048c8). </summary>
    // 0xf67d90eea978e0f57c76a0ddc8161288a42a6a654b39983838beef03584dd89c
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xf6, 0x7d, 0x90, 0xee, 0xa9, 0x78, 0xe0, 0xf5, 0x7c, 0x76, 0xa0, 0xdd, 0xc8, 0x16, 0x12, 0x88, 0xa4, 0x2a, 0x6a, 0x65, 0x4b, 0x39, 0x98, 0x38, 0x38, 0xbe, 0xef, 0x03, 0x58, 0x4d, 0xd8, 0x9c]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm 31048c8). </summary>
    // 0x1f600019205474d872b3baf733ff719089668a341e89136ef8daee931aad6a24
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x1f, 0x60, 0x00, 0x19, 0x20, 0x54, 0x74, 0xd8, 0x72, 0xb3, 0xba, 0xf7, 0x33, 0xff, 0x71, 0x90, 0x89, 0x66, 0x8a, 0x34, 0x1e, 0x89, 0x13, 0x6e, 0xf8, 0xda, 0xee, 0x93, 0x1a, 0xad, 0x6a, 0x24]);
}
