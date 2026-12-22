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
/// The EIP leaves both addresses TBD. These are the EIP-7997 factory deployments of the sys-asm 38c6ece0 init code with
/// the salts <c>20016546</c> (validator) and <c>11116990</c> (builder) mined in sys-asm#63, which
/// ethereum-genesis-generator#359 (b5e4484f6) also uses, so they change whenever that code does. The code calls the
/// leanXMSS verifier at <c>0x0435CdB9d078c10dD7bf49838f916C1A260c8483</c> (salt 5845599), so a new verifier moves both.
/// A chainspec or a geth-style genesis can override them with <c>eip8483ValidatorContractAddress</c> and
/// <c>eip8483BuilderContractAddress</c>.
/// </remarks>
public static class Eip8483Constants
{
    public const string PqValidatorRegistrationContractAddressKey = "VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";
    public const string PqBuilderRegistrationContractAddressKey = "BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS";

    /// <summary>
    /// <c>BAL_SYSTEM_ITEMS</c>: block access list items allowed on top of <c>block_gas_limit // ITEM_COST</c>, which cover
    /// the system contract dequeues and withdrawals (EIPs#12978).
    /// </summary>
    public const ulong BalSystemItems = 12_000;

    // 0x8874C93c00294137fc7f76089058d1cdf40A8483
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x88, 0x74, 0xc9, 0x3c, 0x00, 0x29, 0x41, 0x37, 0xfc, 0x7f, 0x76, 0x08, 0x90, 0x58, 0xd1, 0xcd, 0xf4, 0x0a, 0x84, 0x83]);

    // 0xB02e5E352e1aBbD14eBB6968110CAc90270b8483
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0xb0, 0x2e, 0x5e, 0x35, 0x2e, 0x1a, 0xbb, 0xd1, 0x4e, 0xbb, 0x69, 0x68, 0x11, 0x0c, 0xac, 0x90, 0x27, 0x0b, 0x84, 0x83]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm 38c6ece0). </summary>
    // 0x24e33823ffd7e6de6b25fcfb75d6d47636953f1ddb3a1b4cb4986cdb3589b05b
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x24, 0xe3, 0x38, 0x23, 0xff, 0xd7, 0xe6, 0xde, 0x6b, 0x25, 0xfc, 0xfb, 0x75, 0xd6, 0xd4, 0x76, 0x36, 0x95, 0x3f, 0x1d, 0xdb, 0x3a, 0x1b, 0x4c, 0xb4, 0x98, 0x6c, 0xdb, 0x35, 0x89, 0xb0, 0x5b]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm 38c6ece0). </summary>
    // 0xdbdd2675b1729e4277b58dffda3a9f25bb836da5e583ab6a34f470802f2e8b26
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0xdb, 0xdd, 0x26, 0x75, 0xb1, 0x72, 0x9e, 0x42, 0x77, 0xb5, 0x8d, 0xff, 0xda, 0x3a, 0x9f, 0x25, 0xbb, 0x83, 0x6d, 0xa5, 0xe5, 0x83, 0xab, 0x6a, 0x34, 0xf4, 0x70, 0x80, 0x2f, 0x2e, 0x8b, 0x26]);
}
