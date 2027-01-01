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
/// These are the EIP-7997 factory deployments of the sys-asm 7ac11570 init code with
/// the salts <c>2027595</c> (validator) and <c>8768294</c> (builder) mined in sys-asm#64, so they change whenever that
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

    // 0x8b60B223EedAaffD3d87794C0233a8cB540a8483
    public static readonly Address PqValidatorRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0x8b, 0x60, 0xb2, 0x23, 0xee, 0xda, 0xaf, 0xfd, 0x3d, 0x87, 0x79, 0x4c, 0x02, 0x33, 0xa8, 0xcb, 0x54, 0x0a, 0x84, 0x83]);

    // 0xfdA7E1f25B9142e1E4E3e2B01cF8Be40620b8483
    public static readonly Address PqBuilderRegistrationRequestPredeployAddress = new((ReadOnlySpan<byte>)[0xfd, 0xa7, 0xe1, 0xf2, 0x5b, 0x91, 0x42, 0xe1, 0xe4, 0xe3, 0xe2, 0xb0, 0x1c, 0xf8, 0xbe, 0x40, 0x62, 0x0b, 0x84, 0x83]);

    /// <summary> Keccak-256 of the validator registration request predeploy bytecode (sys-asm 7ac11570). </summary>
    // 0x41b415a30bf54531b9d83eff972e923f1f0ac593f7ea68250da2c995b6941726
    public static readonly ValueHash256 PqValidatorRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x41, 0xb4, 0x15, 0xa3, 0x0b, 0xf5, 0x45, 0x31, 0xb9, 0xd8, 0x3e, 0xff, 0x97, 0x2e, 0x92, 0x3f, 0x1f, 0x0a, 0xc5, 0x93, 0xf7, 0xea, 0x68, 0x25, 0x0d, 0xa2, 0xc9, 0x95, 0xb6, 0x94, 0x17, 0x26]);

    /// <summary> Keccak-256 of the builder registration request predeploy bytecode (sys-asm 7ac11570). </summary>
    // 0x8a2a466e7a51832a35ff7ed014845711047012400e3dab65878727e945eb3ce6
    public static readonly ValueHash256 PqBuilderRegistrationCodeHash = new((ReadOnlySpan<byte>)[0x8a, 0x2a, 0x46, 0x6e, 0x7a, 0x51, 0x83, 0x2a, 0x35, 0xff, 0x7e, 0xd0, 0x14, 0x84, 0x57, 0x11, 0x04, 0x70, 0x12, 0x40, 0x0e, 0x3d, 0xab, 0x65, 0x87, 0x87, 0x27, 0xe9, 0x45, 0xeb, 0x3c, 0xe6]);
}
