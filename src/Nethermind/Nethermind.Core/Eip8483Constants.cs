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
/// The EIP leaves both addresses TBD. These are the hegota-devnet-1 ones, where ethereum-genesis-generator#359 places
/// the sys-asm bc5fa02 code in genesis. They are the EIP-7997 factory addresses of the earlier sys-asm 2b0cdb69 code,
/// not of this code, so they may be re-mined before launch. The code calls the leanXMSS verifier at
/// <c>0x55A0529f56631235589839885Be55f8a40f704f8</c>. A chainspec or a geth-style genesis can override them with
/// <c>eip8483ValidatorContractAddress</c> and <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    public const string PqValidatorRegistrationContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string PqBuilderRegistrationContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    // 0x00009057c3716D5DE8F80c9222b4a07950008483
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x90, 0x57, 0xc3, 0x71, 0x6d, 0x5d, 0xe8, 0xf8, 0x0c, 0x92, 0x22, 0xb4, 0xa0, 0x79, 0x50, 0x00, 0x84, 0x83]);

    // 0x0000dC6522e0ee0a3De46BCc39423FD2eB0B8483
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0xdc, 0x65, 0x22, 0xe0, 0xee, 0x0a, 0x3d, 0xe4, 0x6b, 0xcc, 0x39, 0x42, 0x3f, 0xd2, 0xeb, 0x0b, 0x84, 0x83]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm bc5fa02). </summary>
    // 0xcfccc3b453e8d438c30b6c0b9e209fe213a5fe7bbaa637c99a2c025d9278d8ea
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xcf, 0xcc, 0xc3, 0xb4, 0x53, 0xe8, 0xd4, 0x38, 0xc3, 0x0b, 0x6c, 0x0b, 0x9e, 0x20, 0x9f, 0xe2, 0x13, 0xa5, 0xfe, 0x7b, 0xba, 0xa6, 0x37, 0xc9, 0x9a, 0x2c, 0x02, 0x5d, 0x92, 0x78, 0xd8, 0xea]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm bc5fa02). </summary>
    // 0xd804da685b5ebcf8cf362672ee3fc75e328ca7598ab9ec02fb1b3c1cfbc3f2c0
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xd8, 0x04, 0xda, 0x68, 0x5b, 0x5e, 0xbc, 0xf8, 0xcf, 0x36, 0x26, 0x72, 0xee, 0x3f, 0xc7, 0x5e, 0x32, 0x8c, 0xa7, 0x59, 0x8a, 0xb9, 0xec, 0x02, 0xfb, 0x1b, 0x3c, 0x1c, 0xfb, 0xc3, 0xf2, 0xc0]);
}
