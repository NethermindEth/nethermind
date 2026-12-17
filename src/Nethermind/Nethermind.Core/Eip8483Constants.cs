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
/// sys-asm bc5fa02 init code with the provisional salts <c>0x37b93</c> (validator) and <c>0xa6af</c> (builder), chosen
/// for <c>0x0000</c>-prefixed addresses, so they change whenever that code does. The code calls the leanXMSS verifier
/// at <c>0x55A0529f56631235589839885Be55f8a40f704f8</c> (salt 42), so a new verifier moves both. A chainspec or a
/// geth-style genesis can override them with <c>eip8483ValidatorContractAddress</c> and
/// <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    public const string PqValidatorRegistrationContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string PqBuilderRegistrationContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    // 0x000014Ed7CE674078324D6D3Ee18E90B21B0352A
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x14, 0xed, 0x7c, 0xe6, 0x74, 0x07, 0x83, 0x24, 0xd6, 0xd3, 0xee, 0x18, 0xe9, 0x0b, 0x21, 0xb0, 0x35, 0x2a]);

    // 0x00008B81f8fF6AC0b35b7a431dAF335d9748A88F
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x8b, 0x81, 0xf8, 0xff, 0x6a, 0xc0, 0xb3, 0x5b, 0x7a, 0x43, 0x1d, 0xaf, 0x33, 0x5d, 0x97, 0x48, 0xa8, 0x8f]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm bc5fa02). </summary>
    // 0xcfccc3b453e8d438c30b6c0b9e209fe213a5fe7bbaa637c99a2c025d9278d8ea
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xcf, 0xcc, 0xc3, 0xb4, 0x53, 0xe8, 0xd4, 0x38, 0xc3, 0x0b, 0x6c, 0x0b, 0x9e, 0x20, 0x9f, 0xe2, 0x13, 0xa5, 0xfe, 0x7b, 0xba, 0xa6, 0x37, 0xc9, 0x9a, 0x2c, 0x02, 0x5d, 0x92, 0x78, 0xd8, 0xea]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm bc5fa02). </summary>
    // 0xd804da685b5ebcf8cf362672ee3fc75e328ca7598ab9ec02fb1b3c1cfbc3f2c0
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xd8, 0x04, 0xda, 0x68, 0x5b, 0x5e, 0xbc, 0xf8, 0xcf, 0x36, 0x26, 0x72, 0xee, 0x3f, 0xc7, 0x5e, 0x32, 0x8c, 0xa7, 0x59, 0x8a, 0xb9, 0xec, 0x02, 0xfb, 0x1b, 0x3c, 0x1c, 0xfb, 0xc3, 0xf2, 0xc0]);
}
