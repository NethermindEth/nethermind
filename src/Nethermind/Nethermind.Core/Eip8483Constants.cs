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
/// The EIP leaves both addresses TBD. These are the EIP-7997 factory deployments of the sys-asm a20561b0 init code with
/// the salts <c>79058036</c> (validator) and <c>58387999</c> (builder) mined in sys-asm#64, so they change whenever that
/// code does. The code calls the leanXMSS verifier at <c>0xF6CC809047689a1aDf3cee4F53D6F1aA980c8483</c> (salt 8465200),
/// so a new verifier moves both.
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

    // 0x49712d0f0EB49256e45299F9b50F1Df6080A8483
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x49, 0x71, 0x2d, 0x0f, 0x0e, 0xb4, 0x92, 0x56, 0xe4, 0x52, 0x99, 0xf9, 0xb5, 0x0f, 0x1d, 0xf6, 0x08, 0x0a, 0x84, 0x83]);

    // 0x6314E499445033fc9Cd5facdde35275e550B8483
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x63, 0x14, 0xe4, 0x99, 0x44, 0x50, 0x33, 0xfc, 0x9c, 0xd5, 0xfa, 0xcd, 0xde, 0x35, 0x27, 0x5e, 0x55, 0x0b, 0x84, 0x83]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm a20561b0). </summary>
    // 0x41b415a30bf54531b9d83eff972e923f1f0ac593f7ea68250da2c995b6941726
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x41, 0xb4, 0x15, 0xa3, 0x0b, 0xf5, 0x45, 0x31, 0xb9, 0xd8, 0x3e, 0xff, 0x97, 0x2e, 0x92, 0x3f, 0x1f, 0x0a, 0xc5, 0x93, 0xf7, 0xea, 0x68, 0x25, 0x0d, 0xa2, 0xc9, 0x95, 0xb6, 0x94, 0x17, 0x26]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm a20561b0). </summary>
    // 0x8a2a466e7a51832a35ff7ed014845711047012400e3dab65878727e945eb3ce6
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x8a, 0x2a, 0x46, 0x6e, 0x7a, 0x51, 0x83, 0x2a, 0x35, 0xff, 0x7e, 0xd0, 0x14, 0x84, 0x57, 0x11, 0x04, 0x70, 0x12, 0x40, 0x0e, 0x3d, 0xab, 0x65, 0x87, 0x87, 0x27, 0xe9, 0x45, 0xeb, 0x3c, 0xe6]);
}
