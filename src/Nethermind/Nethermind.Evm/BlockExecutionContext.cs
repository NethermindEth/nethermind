// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Evm;

public readonly struct BlockExecutionContext
{
    public readonly BlockHeader Header;
    public readonly Address Coinbase;
    public readonly ulong Number;
    public readonly ulong GasLimit;
    public readonly ValueHash256 BlobBaseFee;
    public readonly IReleaseSpec Spec;
    public readonly ValueHash256 PrevRandao;
    public readonly bool IsGenesis;

    /// <summary>The value the BASEFEE opcode pushes in place of the header's base fee, when <see cref="HasBaseFeeOverride"/> is set.</summary>
    public readonly UInt256 BaseFeeOverride;

    /// <summary>Whether a chain sets the BASEFEE opcode's value apart from <see cref="BlockHeader.BaseFeePerGas"/>.</summary>
    public readonly bool HasBaseFeeOverride;

    public BlockExecutionContext(BlockHeader blockHeader, IReleaseSpec spec)
        : this(blockHeader, spec, GetBlobBaseFee(blockHeader, spec), GetDefaultPrevRandao(blockHeader)) { }

    public BlockExecutionContext(BlockHeader blockHeader, IReleaseSpec spec, in UInt256 blobBaseFee)
        : this(blockHeader, spec, blobBaseFee, GetDefaultPrevRandao(blockHeader)) { }

    public static BlockExecutionContext WithPrevRandao(
        BlockHeader blockHeader,
        IReleaseSpec spec,
        in ValueHash256 prevRandao)
        => new(blockHeader, spec, GetBlobBaseFee(blockHeader, spec), prevRandao);

    public static BlockExecutionContext WithPrevRandaoAndBlobBaseFee(
        BlockHeader blockHeader,
        IReleaseSpec spec,
        in ValueHash256 prevRandao,
        in UInt256 blobBaseFee)
        => new(blockHeader, spec, blobBaseFee, prevRandao);

    /// <summary>Returns a copy of this context with PREVRANDAO and BLOBBASEFEE replaced.</summary>
    /// <remarks>Unlike <see cref="WithPrevRandaoAndBlobBaseFee"/>, it keeps chain-specific values such as <see cref="BaseFeeOverride"/>.</remarks>
    public BlockExecutionContext With(in ValueHash256 prevRandao, in UInt256 blobBaseFee) =>
        new(Header, Spec, blobBaseFee, prevRandao, HasBaseFeeOverride, BaseFeeOverride);

    /// <summary>Returns a copy of this context whose BASEFEE opcode pushes <paramref name="baseFee"/> instead of the header's base fee.</summary>
    /// <remarks>Transaction fees are still charged against <see cref="BlockHeader.BaseFeePerGas"/>.</remarks>
    public BlockExecutionContext WithBaseFeeOverride(in UInt256 baseFee) =>
        new(Header, Spec, new UInt256(BlobBaseFee.Bytes, isBigEndian: true), PrevRandao, hasBaseFeeOverride: true, baseFee);

    private BlockExecutionContext(
        BlockHeader blockHeader,
        IReleaseSpec spec,
        in UInt256 blobBaseFee,
        in ValueHash256 prevRandao,
        bool hasBaseFeeOverride = false,
        in UInt256 baseFeeOverride = default)
    {
        Header = blockHeader;
        Coinbase = blockHeader.GasBeneficiary ?? Address.Zero;
        Number = blockHeader.Number;
        GasLimit = blockHeader.GasLimit;
        BlobBaseFee = blobBaseFee.ToValueHash();
        Spec = spec;
        PrevRandao = prevRandao;
        IsGenesis = blockHeader.IsGenesis;
        HasBaseFeeOverride = hasBaseFeeOverride;
        BaseFeeOverride = baseFeeOverride;
    }

    private static ValueHash256 GetDefaultPrevRandao(BlockHeader blockHeader) => blockHeader.IsPostMerge
        ? (blockHeader.Random ?? Hash256.Zero).ValueHash256
        : blockHeader.Difficulty.ToValueHash();

    private static UInt256 GetBlobBaseFee(BlockHeader? blockHeader, IReleaseSpec spec) =>
        blockHeader?.ExcessBlobGas is not null
            ? !BlobGasCalculator.TryCalculateFeePerBlobGas(blockHeader.ExcessBlobGas.Value, spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas)
                ? throw new OverflowException("Blob gas price calculation led to overflow.")
                : feePerBlobGas
            : UInt256.Zero;
}
