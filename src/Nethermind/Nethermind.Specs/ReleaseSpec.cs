// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Specs;

public class ReleaseSpec : IReleaseSpec
{
    public string Name { get; set; } = "Custom";
    public long MaximumExtraDataSize { get; set; }
    public long MaxCodeSize { get; set; }
    public ulong MinGasLimit { get; set; }
    public ulong MinHistoryRetentionEpochs { get; set; }
    public ulong MinBalRetentionEpochs { get; set; }
    public ulong GasLimitBoundDivisor { get; set; }
    public UInt256 BlockReward { get; set; }
    public ulong DifficultyBombDelay { get; set; }
    public ulong DifficultyBoundDivisor { get; set; }
    public ulong? FixedDifficulty { get; set; }
    public int MaximumUncleCount { get; set; }
    public bool IsTimeAdjustmentPostOlympic { get; set; }
    public bool IsEip2Enabled { get; set; }
    public bool IsEip7Enabled { get; set; }
    public bool IsEip100Enabled { get; set; }
    public bool IsEip140Enabled { get; set; }
    public bool IsEip150Enabled { get; set; }
    public bool IsEip155Enabled { get; set; }
    public bool IsEip158Enabled { get; set; }
    public bool IsEip160Enabled { get; set; }
    public bool IsEip170Enabled { get; set; }
    public bool IsEip196Enabled { get; set; }
    public bool IsEip197Enabled { get; set; }
    public bool IsEip198Enabled { get; set; }
    public bool IsEip211Enabled { get; set; }
    public bool IsEip214Enabled { get; set; }
    public bool IsEip649Enabled { get; set; }
    public bool IsEip658Enabled { get; set; }
    public bool IsEip145Enabled { get; set; }
    public bool IsEip1014Enabled { get; set; }
    public bool IsEip1052Enabled { get; set; }
    public bool IsEip1283Enabled { get; set; }
    public bool IsEip1234Enabled { get; set; }
    public bool IsEip1344Enabled { get; set; }
    public bool IsEip2028Enabled { get; set; }
    public bool IsEip152Enabled { get; set; }
    public bool IsEip1108Enabled { get; set; }
    public bool IsEip1884Enabled { get; set; }
    public bool IsEip2200Enabled { get; set; }
    public bool IsEip2537Enabled { get; set; }
    public bool IsEip2565Enabled { get; set; }
    public bool IsEip2929Enabled { get; set; }
    public bool IsEip2930Enabled { get; set; }
    public bool IsEip1559Enabled { get => field || IsEip4844Enabled; set; }
    public Address? Eip158IgnoredAccount { get; set; }
    public bool IsEip3198Enabled { get; set; }
    public bool IsEip3529Enabled { get; set; }
    public bool IsEip3607Enabled { get; set; }
    public bool IsEip3541Enabled { get; set; }
    public bool ValidateChainId { get; set; }
    public bool ValidateReceipts { get; set; }
    public ulong Eip1559TransitionBlock { get; set; }
    public ulong WithdrawalTimestamp { get; set; }
    public ulong Eip4844TransitionTimestamp { get; set; }
    public Address? FeeCollector { get; set; }
    public UInt256? Eip1559BaseFeeMinValue { get; set; }
    public UInt256 ForkBaseFee { get; set; } = Eip1559Constants.DefaultForkBaseFee;
    public UInt256 BaseFeeMaxChangeDenominator { get; set; } = Eip1559Constants.DefaultBaseFeeMaxChangeDenominator;
    public ulong ElasticityMultiplier { get; set; } = Eip1559Constants.DefaultElasticityMultiplier;
    public IBaseFeeCalculator BaseFeeCalculator { get; set; } = new DefaultBaseFeeCalculator();
    public bool IsEip1153Enabled { get; set; }
    public bool IsEip3651Enabled { get; set; }
    public bool IsEip3855Enabled { get; set; }
    public bool IsEip3860Enabled { get; set; }
    public bool IsEip4895Enabled { get; set; }
    public bool IsEip4844Enabled { get; set; }
    public bool IsEip7951Enabled { get; set; }
    public bool IsRip7212Enabled { get; set; }
    public bool IsEip7623Enabled { get; set; }
    public bool IsEip7976Enabled { get; set; }
    public bool IsEip7981Enabled { get; set; }
    public bool IsEip8131Enabled { get; set; }
    public bool IsEip8279Enabled { get; set; }
    public bool IsEip7883Enabled { get; set; }
    public bool IsEip5656Enabled { get; set; }
    public bool IsEip6780Enabled { get; set; }
    public bool IsEip8038Enabled { get; set; }
    public bool IsEip8282Enabled { get; set; }
    public bool IsEip8483Enabled { get; set; }
    public bool IsEip8141Enabled { get; set; }
    public bool IsEip8250Enabled { get; set; }
    public bool IsEip8272Enabled { get; set; }
    public bool IsEip7906Enabled { get; set; }
    public bool IsEip8151Enabled { get; set; }
    public bool IsEip7979Enabled { get; set; }
    public bool IsEip4788Enabled { get; set; }
    public bool IsEip7702Enabled { get; set; }
    public bool IsEip7823Enabled { get; set; }
    public bool IsEip4844FeeCollectorEnabled { get; set; }
    public bool IsEip7002Enabled { get; set; }
    public bool IsEip7251Enabled { get; set; }
    public bool IsEip7825Enabled { get; set; }
    public bool IsEip7918Enabled { get; set; }
    public bool IsEip7934Enabled { get; set; }
    public int Eip7934MaxRlpBlockSize { get; set; }
    public ulong TargetBlobCount { get; set; }
    public ulong MaxBlobCount { get; set; }
    public ulong MaxBlobsPerTx => IsEip7594Enabled ? Math.Min(Eip7594Constants.MaxBlobsPerTx, MaxBlobCount) : MaxBlobCount;
    public ulong BlobBaseFeeUpdateFraction { get; set; }
    public Address? Eip7251ContractAddress { get => IsEip7251Enabled ? field : null; set; }
    public Address? Eip7002ContractAddress { get => IsEip7002Enabled ? field : null; set; }
    public Address? Eip8483ValidatorContractAddress { get => IsEip8483Enabled ? field : null; set; }
    public Address? Eip8483BuilderContractAddress { get => IsEip8483Enabled ? field : null; set; }
    public Address? Eip4788ContractAddress { get => IsEip4788Enabled ? field : null; set; }
    public bool IsEip8024Enabled { get; set; }
    public bool IsEip6110Enabled { get; set; }
    public Address? DepositContractAddress { get => IsEip6110Enabled ? field : null; set; }
    public bool IsEip2935Enabled { get; set; }
    public bool IsEip7709Enabled { get; set; }
    public Address? Eip2935ContractAddress { get => IsEip2935Enabled ? field : null; set; }
    public bool IsEip7594Enabled { get; set; }
    public bool IsEip7939Enabled { get; set; }
    /// <summary>The fork's precompiles, with the low-numbered ones also held as a bitmask.</summary>
    /// <param name="Addresses">Every precompile active at this fork.</param>
    /// <param name="LowMask">Bit <c>n</c> set when precompile number <c>n</c> is active, for numbers
    /// below 64 — which is all of them on Ethereum bar RIP-7212 at 0x100.</param>
    /// <remarks>One object so that a single reference publish carries both. Held as two fields, a thread
    /// racing the lazy initialisation could see the set already assigned and the mask still empty, and
    /// would then miss every precompile.</remarks>
    private sealed record PrecompileIndex(FrozenSet<AddressAsKey> Addresses, ulong LowMask);

    private PrecompileIndex? _precompiles;

    private PrecompileIndex Precompiled => _precompiles ??= BuildPrecompileIndex();

    private PrecompileIndex BuildPrecompileIndex()
    {
        FrozenSet<AddressAsKey> addresses = BuildPrecompilesCache();
        ulong lowMask = 0;
        foreach (AddressAsKey key in addresses)
        {
            Address address = key;
            if (!address.CouldBePrecompile()) ThrowUnreachablePrecompile(address);

            int index = address.PrecompileIndexOrNegative();
            if ((uint)index < 64) lowMask |= 1UL << index;
        }

        return new PrecompileIndex(addresses, lowMask);
    }

    /// <summary>Rejects a registration <see cref="IsPrecompile"/> could never find.</summary>
    /// <remarks>Membership rejects on address shape before consulting the set, so a precompile with a
    /// non-zero byte above its number is unreachable: the call would resolve as an ordinary empty account,
    /// with no exception anywhere and a consensus divergence to show for it. The set is built on first use,
    /// so failing here surfaces as a failed block on the chain that registered one — loudly, and before it
    /// can be mistaken for a valid state root.</remarks>
    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnreachablePrecompile(Address address) =>
        throw new InvalidOperationException(
            $"Precompile {address} has a non-zero byte above its trailing number, so IsPrecompile can never find it; a precompile number must fit 32 bits.");

    FrozenSet<AddressAsKey> IReleaseSpec.Precompiles => Precompiled.Addresses;

    /// <inheritdoc cref="IReleaseSpec.IsPrecompile" />
    /// <remarks>The precompile's number is its address, so membership is a bit test rather than hashing
    /// and probing twenty bytes. Numbers above the mask fall back to the set, which is what keeps this
    /// correct for a chain registering one far away — Taiko's sit at 0x10001 and 0x10002.</remarks>
    public bool IsPrecompile(Address address)
    {
        // The shape test is the guard, not the sign of the index: a tail that overflows int also comes
        // back negative. Testing it first means an ordinary call target — almost all of them — is rejected
        // on two loads without touching the index or the lazily built set.
        if (!address.CouldBePrecompile()) return false;

        PrecompileIndex precompiles = Precompiled;
        int index = address.PrecompileIndexOrNegative();
        return (uint)index < 64
            ? (precompiles.LowMask & (1UL << index)) != 0
            : precompiles.Addresses.Contains(address);
    }
    private SpecGasCosts? _gasCosts;
    public SpecGasCosts GasCosts => _gasCosts ??= new SpecGasCosts(this);
    public ulong Eip2935RingBufferSize { get; set; } = Eip2935Constants.RingBufferSize;
    public virtual FrozenSet<AddressAsKey> BuildPrecompilesCache()
    {
        HashSet<AddressAsKey> cache =
        [
            PrecompiledAddresses.ECRecover,
            PrecompiledAddresses.Sha256,
            PrecompiledAddresses.Ripemd160,
            PrecompiledAddresses.Identity,
        ];

        if (IsEip198Enabled) cache.Add(PrecompiledAddresses.ModExp);
        if (IsEip196Enabled && IsEip197Enabled)
        {
            cache.Add(PrecompiledAddresses.BN254Add);
            cache.Add(PrecompiledAddresses.BN254Mul);
            cache.Add(PrecompiledAddresses.BN254PairingCheck);
        }

        if (IsEip152Enabled) cache.Add(PrecompiledAddresses.Blake2F);
        if (IsEip4844Enabled) cache.Add(PrecompiledAddresses.PointEvaluation);
        if (IsEip2537Enabled)
        {
            cache.Add(PrecompiledAddresses.Bls12381G1Add);
            cache.Add(PrecompiledAddresses.Bls12381G1Msm);
            cache.Add(PrecompiledAddresses.Bls12381G2Add);
            cache.Add(PrecompiledAddresses.Bls12381G2Msm);
            cache.Add(PrecompiledAddresses.Bls12381PairingCheck);
            cache.Add(PrecompiledAddresses.Bls12381FpToG1);
            cache.Add(PrecompiledAddresses.Bls12381Fp2ToG2);
        }

        if (IsRip7212Enabled || IsEip7951Enabled) cache.Add(PrecompiledAddresses.P256Verify);

        return cache.ToFrozenSet();
    }

    public bool IsEip7928Enabled { get; set; }
    public bool IsEip8037Enabled { get; set; }
    public bool IsEip7778Enabled { get; set; }
    public bool IsEip8116Enabled { get; set; }
    public bool IsEip7668Enabled { get; set; }
    public bool IsEip7843Enabled { get; set; }

    public bool IsEip7708Enabled { get; set; }
    public bool IsEip7954Enabled { get; set; }
    public bool IsEip8246Enabled { get; set; }
    public bool IsEip8253Enabled { get; set; }
    public IReadOnlyList<Address> Eip8253Accounts { get => IsEip8253Enabled ? field : []; set; } = [];
    public bool IsEip2780Enabled { get; set; }
    public bool IsEip5920Enabled { get; set; }
    public bool IsEip8563Enabled { get; set; }
    public bool IsMulFieldEnabled { get; set; }
    public bool IsLeanPcsEnabled { get; set; }
    public bool IsEip8360Enabled { get; set; }
    public bool IsEip3298Enabled { get; set; }

    public bool IsEip7805Enabled { get; set; }
    public bool IsEip8298Enabled { get; set; }
    public bool IsEip4758Enabled { get; set; }
    public bool IsEip7851Enabled { get; set; }
    public bool IsEip8565Enabled { get; set; }

    private ReleaseSpec? _systemSpec;

    internal ReleaseSpec SystemSpec => _systemSpec ??= CreateSystemSpec();

    private ReleaseSpec CreateSystemSpec()
    {
        ReleaseSpec clone = Clone();
        clone.IsEip158Enabled = false;
        return clone;
    }

    // used only in testing
    public ReleaseSpec Clone() => (ReleaseSpec)MemberwiseClone();
}
