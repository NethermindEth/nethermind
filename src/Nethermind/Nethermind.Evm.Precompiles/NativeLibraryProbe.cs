// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Specs;

namespace Nethermind.Evm.Precompiles;

/// <summary>A valid call of a natively backed precompile, which loads its native library the way a block would.</summary>
/// <remarks>The probe runs when the spec enables any of <paramref name="Addresses"/>. Its data is immutable, as the default
/// probes are shared by every user.</remarks>
public sealed record NativeLibraryProbe(string Library, string UsedBy, IPrecompile Precompile, ImmutableArray<byte> Input, params ImmutableArray<Address> Addresses)
{
    /// <summary>One probe per native library of the Ethereum precompiles, other than c-kzg, which the KZG trusted setup loads.</summary>
    /// <remarks>No probe call can be answered without its library. The inputs come from the precompile test vectors, except a
    /// minimal hand-made MODEXP call.</remarks>
    public static IReadOnlyList<NativeLibraryProbe> DefaultProbes { get; } =
    [
        new("secp256k1", "the ECRECOVER precompile", ECRecoverPrecompile.Instance,
            Hex(
                "38d18acb67d25c8bb9942764b62f18e17054f66a817bd4295423adf9ed98873e000000000000000000000000000000000000000000000000000000000000001b" +
                "38d18acb67d25c8bb9942764b62f18e17054f66a817bd4295423adf9ed98873e789d1dd423d25f0772d2748d60f7e4b81bb14d086eba8e8e8efb6dcff8a4ae02"),
            ECRecoverPrecompile.Address),
        // 3 ** 2 mod 5 with one-byte operands: no shortcut answers it before GMP.
        new("GMP", "the MODEXP precompile", ModExpPrecompile.Instance,
            Hex(
                "00000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000001" +
                "0000000000000000000000000000000000000000000000000000000000000001030205"),
            ModExpPrecompile.Address),
        new("MCL", "the BN254 precompiles", BN254AddPrecompile.Instance,
            Hex(
                "089142debb13c461f61523586a60732d8b69c5b38a3380a74da7b2961d867dbf2d5fc7bbc013c16d7945f190b232eacc25da675c0eb093fe6b9f1b4b4e107b36" +
                "25f8c89ea3437f44f8fc8b6bfbb6312074dc6f983809a5e809ff4e1d076dd5850b38c7ced6e4daef9c4347f370d6d8b58f4b1d8dc61a3c59d651a0644a2a27cf"),
            BN254AddPrecompile.Address),
        // The point evaluation precompile describes a failed proof with blst.
        new("blst", "the BLS12-381 and point evaluation precompiles", Bls12381G1AddPrecompile.Instance,
            Hex(
                "0000000000000000000000000000000017f1d3a73197d7942695638c4fa9ac0fc3688c4f9774b905a14e3a3f171bac586c55e83ff97a1aeffb3af00adb22c6bb" +
                "0000000000000000000000000000000008b3f481e3aaa0f1a09e30ed741d8ae4fcf5e095d5d00af600db18cb2c04b3edd03cc744a2888ae40caa232946c5e7e1" +
                "00000000000000000000000000000000112b98340eee2777cc3c14163dea3ec97977ac3dc5c70da32e6e87578f44912e902ccef9efe28d4a78b8999dfbca9426" +
                "00000000000000000000000000000000186b28d92356c4dfec4b5201ad099dbdede3781f8998ddf929b4cd7756192185ca7b8f4ef7088f813270ac3d48868a21"),
            Bls12381G1AddPrecompile.Address, KzgPointEvaluationPrecompile.Address),
        new("secp256r1", "the P256VERIFY precompile", SecP256r1Precompile.Instance,
            Hex(
                "bb5a52f42f9c9261ed4361f59422a1e30036e7c32b270c8807a419feca6050232ba3a8be6b94d5ec80a6d9d1190a436effe50d85a1eee859b8cc6af9bd5c2e18" +
                "4cd60b855d442f5b3c7b11eb6c4e0ae7525fe710fab9aa7c77a67f79e6fadd762927b10512bae3eddcfe467828128bad2903269919f7086069c8c4df6c732838" +
                "c7787964eaac00e5921fb1498a60f4606766b3d9685001558d1a974e7341513e"),
            SecP256r1Precompile.Address),
    ];

    /// <summary>Whether <paramref name="spec"/> enables any of the precompiles that this probe stands for.</summary>
    public bool IsNeeded(IReleaseSpec spec)
    {
        foreach (Address address in Addresses)
        {
            if (spec.IsPrecompile(address))
                return true;
        }

        return false;
    }

    /// <summary>Runs each of <paramref name="probes"/> that <paramref name="spec"/> needs, in order, and reports each library that cannot be loaded.</summary>
    /// <param name="probes">The probes to run.</param>
    /// <param name="spec">The fork whose precompiles must run.</param>
    /// <param name="onLoadFailure">Called with the probe and the loader's exception for each library that cannot be loaded.</param>
    /// <returns><c>false</c> if at least one library cannot be loaded.</returns>
    /// <remarks>Any other exception from a probe propagates: a valid call that fails means the precompile cannot run.</remarks>
    public static bool TryLoadAll(IEnumerable<NativeLibraryProbe> probes, IReleaseSpec spec, Action<NativeLibraryProbe, Exception> onLoadFailure)
    {
        bool loaded = true;
        foreach (NativeLibraryProbe probe in probes)
        {
            if (!probe.IsNeeded(spec)) continue;

            try
            {
                _ = probe.Precompile.Run(probe.Input.AsMemory(), spec);
            }
            catch (Exception e) when (VirtualMachineStatics.FindNativeLoadFailure(e) is { } failure)
            {
                loaded = false;
                onLoadFailure(probe, failure);
            }
        }

        return loaded;
    }

    private static ImmutableArray<byte> Hex(string hex) => ImmutableCollectionsMarshal.AsImmutableArray(Convert.FromHexString(hex));
}
