// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc;

internal sealed class XdcBlockExecutionContextFactory(XdcChainSpecEngineParameters engineParameters) : IBlockExecutionContextFactory
{
    /// <inheritdoc/>
    /// <remarks>
    /// A call without a gas price runs on a header whose base fee is zeroed so that no fee check fails. XDPoSChain skips
    /// only those checks: its BASEFEE still pushes the block's base fee. Once EIP-1559 is active an XDC block never has a
    /// zero base fee, so a zero one is restored from the gas price tier for BASEFEE, while fees stay charged against zero.
    /// </remarks>
    BlockExecutionContext IBlockExecutionContextFactory.Create(BlockHeader header, IReleaseSpec spec)
    {
        BlockExecutionContext context = Create(header, spec);
        return spec.IsEip1559Enabled && header.BaseFeePerGas.IsZero
            ? context.WithBaseFeeOverride(engineParameters.ResolveBaseFee(header.Number))
            : context;
    }

    /// <summary>Builds the context XDC executes the transactions of <paramref name="header"/> with.</summary>
    internal static BlockExecutionContext Create(BlockHeader header, IReleaseSpec spec)
    {
        // Match Go's big.Int.Bytes() behavior: zero produces empty bytes, not [0x00].
        ValueHash256 prevRandao = ValueKeccak.Compute(
            header.Number != 0 ? header.Number.ToBigEndianSpanWithoutLeadingZeros(out _) : default);

        BlockExecutionContext context;
        // XDC enables the BLOBBASEFEE opcode without blob transactions — ExcessBlobGas is never set. Check InstructionBlobBaseFee
        if (spec.BlobBaseFeeEnabled)
        {
            BlockHeader clone = header.Clone();
            clone.ExcessBlobGas = 0;
            context = BlockExecutionContext.WithPrevRandaoAndBlobBaseFee(clone, spec, prevRandao, UInt256.Zero);
        }
        else
        {
            context = BlockExecutionContext.WithPrevRandao(header, spec, prevRandao);
        }

        // XDPoSChain's BASEFEE pushes params.InitialBaseFee while a block has no base fee, i.e. before EIP-1559 and
        // always on subnets. Fees are still charged against the header's zero base fee.
        return spec.IsEip1559Enabled ? context : context.WithBaseFeeOverride(XdcBaseFeeCalculator.BaseFee);
    }
}
