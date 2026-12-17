// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Core;

/// <summary>
/// EIP-8483 post-quantum registration request predeploys, system-called at the end of each block
/// to dequeue validator registrations and consolidations and builder registrations.
/// </summary>
/// <remarks>
/// The EIP leaves both addresses TBD. These are the execution-specs#4183 ones: the EIP-7997 factory deployments of the
/// sys-asm#62 f5e68060 init code with the provisional salts <c>0xb27f</c> (validator) and <c>0x2de8</c> (builder), chosen
/// for <c>0x0000</c>-prefixed addresses, so they change whenever that code does. The code calls the leanXMSS verifier
/// at <c>0x9464A3560c62D1bc311ac0c5B83b9819a34d6eA1</c> (salt 42), so a new verifier moves both. A chainspec or a
/// geth-style genesis can override them with <c>eip8483ValidatorContractAddress</c> and
/// <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    public const string PqValidatorRegistrationContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string PqBuilderRegistrationContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    // 0x000026957c14f276f531c2F768AF61e16291cbBf
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x26, 0x95, 0x7c, 0x14, 0xf2, 0x76, 0xf5, 0x31, 0xc2, 0xf7, 0x68, 0xaf, 0x61, 0xe1, 0x62, 0x91, 0xcb, 0xbf]);

    // 0x0000c398098cFDFcBF35C5C83dcaD852d3cF23D3
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0xc3, 0x98, 0x09, 0x8c, 0xfd, 0xfc, 0xbf, 0x35, 0xc5, 0xc8, 0x3d, 0xca, 0xd8, 0x52, 0xd3, 0xcf, 0x23, 0xd3]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm#62 f5e68060). </summary>
    // 0x599e92653d6f06cbd0903c39b023bde5324953a2767f16c1a571f1ca6b82c38d
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x59, 0x9e, 0x92, 0x65, 0x3d, 0x6f, 0x06, 0xcb, 0xd0, 0x90, 0x3c, 0x39, 0xb0, 0x23, 0xbd, 0xe5, 0x32, 0x49, 0x53, 0xa2, 0x76, 0x7f, 0x16, 0xc1, 0xa5, 0x71, 0xf1, 0xca, 0x6b, 0x82, 0xc3, 0x8d]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm#62 f5e68060). </summary>
    // 0x192ba3b359f4fc39dbf9af3b5e30b94e340186dd695939c3313811870edcc940
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x19, 0x2b, 0xa3, 0xb3, 0x59, 0xf4, 0xfc, 0x39, 0xdb, 0xf9, 0xaf, 0x3b, 0x5e, 0x30, 0xb9, 0x4e, 0x34, 0x01, 0x86, 0xdd, 0x69, 0x59, 0x39, 0xc3, 0x31, 0x38, 0x11, 0x87, 0x0e, 0xdc, 0xc9, 0x40]);
}
