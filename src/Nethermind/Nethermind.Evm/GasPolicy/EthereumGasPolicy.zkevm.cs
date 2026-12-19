// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Nethermind.Evm.GasPolicy;

public partial struct EthereumGasPolicy
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetRemainingGas(ref EthereumGasPolicy gas, ulong value) => gas.Value = value;

    /// <inheritdoc/>
    /// <remarks>
    /// Subtracts first and tests the sign, which saves the compare RISC-V has no immediate form for. The sign is
    /// exact while <see cref="Value"/> is at most 2^63-1, which header validation does not enforce: a gas limit may
    /// reach <see cref="ulong.MaxValue"/>. From Osaka EIP-7825 caps a transaction at 2^24; before it a transaction
    /// may not exceed its block's gas limit, which moves by at most 1/1024 of its parent's per block, so only a
    /// chain whose genesis gas limit is already near 2^63 reaches it. A system call runs on a fixed 30M.
    /// The guest's dispatch also charges a checked body with the shortfall an untested handler carried in. Dispatch
    /// sign-extends it from the native width, so on a 32-bit guest too it reads as a small negative value and fails the test.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool UpdateGas<TCost>(ref EthereumGasPolicy gas) where TCost : struct, IGasCost
    {
        Debug.Assert(gas.Value <= long.MaxValue || (long)gas.Value > int.MinValue, "The sign test is exact only for gas that fits a long or a carried shortfall.");
        long remaining = (long)gas.Value - (long)TCost.GasCost;
        if (remaining < 0)
        {
            gas.UnspentGasBeforeHalt = gas.Value;
            gas.Value = 0;
            return false;
        }

        gas.Value = (ulong)remaining;
        return true;
    }
}
