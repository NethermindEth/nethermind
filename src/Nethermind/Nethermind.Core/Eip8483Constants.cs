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
/// Provisional deployments from execution-specs#4183 at 9f2d117, using sys-asm#62 at bc5fa024 and
/// lean-xmss at 68163947. The EIP leaves deployment addresses unspecified. Chainspecs can override the
/// queue addresses with eip8483ValidatorContractAddress and eip8483BuilderContractAddress.
/// </remarks>
public static class Eip8483Constants
{
    public const string PqValidatorRegistrationContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string PqBuilderRegistrationContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x14, 0xed, 0x7c, 0xe6, 0x74, 0x07, 0x83, 0x24, 0xd6, 0xd3, 0xee, 0x18, 0xe9, 0x0b, 0x21, 0xb0, 0x35, 0x2a]);

    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x00, 0x00, 0x8b, 0x81, 0xf8, 0xff, 0x6a, 0xc0, 0xb3, 0x5b, 0x7a, 0x43, 0x1d, 0xaf, 0x33, 0x5d, 0x97, 0x48, 0xa8, 0x8f]);

    /// <summary>Keccak-256 of the sys-asm bc5fa024 registration bytecode.</summary>
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xcf, 0xcc, 0xc3, 0xb4, 0x53, 0xe8, 0xd4, 0x38, 0xc3, 0x0b, 0x6c, 0x0b, 0x9e, 0x20, 0x9f, 0xe2, 0x13, 0xa5, 0xfe, 0x7b, 0xba, 0xa6, 0x37, 0xc9, 0x9a, 0x2c, 0x02, 0x5d, 0x92, 0x78, 0xd8, 0xea]);

    /// <summary>Keccak-256 of the sys-asm bc5fa024 registration bytecode.</summary>
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xd8, 0x04, 0xda, 0x68, 0x5b, 0x5e, 0xbc, 0xf8, 0xcf, 0x36, 0x26, 0x72, 0xee, 0x3f, 0xc7, 0x5e, 0x32, 0x8c, 0xa7, 0x59, 0x8a, 0xb9, 0xec, 0x02, 0xfb, 0x1b, 0x3c, 0x1c, 0xfb, 0xc3, 0xf2, 0xc0]);

    /// <summary>The standalone leanXMSS verifier called by the registration contracts.</summary>
    public static readonly Address LeanXmssVerifierAddress = new((ReadOnlySpan<byte>)[0x55, 0xa0, 0x52, 0x9f, 0x56, 0x63, 0x12, 0x35, 0x58, 0x98, 0x39, 0x88, 0x5b, 0xe5, 0x5f, 0x8a, 0x40, 0xf7, 0x04, 0xf8]);
}
