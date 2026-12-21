// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;

namespace Nethermind.Evm
{
    public static class CodeDepositHandler
    {
        private const byte InvalidStartingCodeByte = 0xEF;

        public static ulong CalculateCost(IReleaseSpec spec, int byteCodeLength) =>
            CalculateCost(spec, byteCodeLength, out ulong executionCost, out long stateCost)
                ? executionCost + (ulong)stateCost
                : ulong.MaxValue;

        public static ulong CalculateCost<TGasPolicy>(IReleaseSpec spec, int byteCodeLength, in TGasPolicy gas)
            where TGasPolicy : struct, IGasPolicy<TGasPolicy> =>
            CalculateCost(spec, byteCodeLength, in gas, out ulong executionCost, out long stateCost)
                ? executionCost + (ulong)stateCost
                : ulong.MaxValue;

        public static bool CalculateCost(IReleaseSpec spec, int byteCodeLength, out ulong executionCost, out long stateCost)
        {
            stateCost = 0;

            if (spec.LimitCodeSize && byteCodeLength > spec.MaxCodeSize)
            {
                executionCost = ulong.MaxValue;
                return false;
            }

            ulong length = (ulong)byteCodeLength;
            if (!spec.IsEip8037Enabled)
            {
                executionCost = GasCostOf.CodeDeposit * length;
                return true;
            }

            ulong words = EvmCalculations.Div32Ceiling(length, out bool outOfGas);
            if (outOfGas)
            {
                executionCost = ulong.MaxValue;
                stateCost = long.MaxValue;
                return false;
            }

            executionCost = GasCostOf.CodeDepositExecutionPerWord * words;
            stateCost = GasCostOf.CodeDepositState * byteCodeLength;
            return true;
        }

        public static bool CalculateCost<TGasPolicy>(IReleaseSpec spec, int byteCodeLength, in TGasPolicy gas, out ulong executionCost, out long stateCost)
            where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        {
            stateCost = 0;

            if (spec.LimitCodeSize && byteCodeLength > spec.MaxCodeSize)
            {
                executionCost = ulong.MaxValue;
                return false;
            }

            ulong length = (ulong)byteCodeLength;
            if (!spec.IsEip8037Enabled)
            {
                executionCost = GasCostOf.CodeDeposit * length;
                return true;
            }

            ulong words = EvmCalculations.Div32Ceiling(length, out bool outOfGas);
            if (outOfGas)
            {
                executionCost = ulong.MaxValue;
                stateCost = long.MaxValue;
                return false;
            }

            executionCost = GasCostOf.CodeDepositExecutionPerWord * words;
            stateCost = TGasPolicy.GetCodeDepositStateCost(byteCodeLength);
            return true;
        }

        public static bool CodeIsInvalid(IReleaseSpec spec, ReadOnlyMemory<byte> code)
            => !CodeIsValid(spec, code);

        public static bool CodeIsValid(IReleaseSpec spec, ReadOnlyMemory<byte> code)
            => !spec.IsEip3541Enabled || !code.StartsWith(InvalidStartingCodeByte);

        /// <summary>Selects the code a creation deposits: its pending EIP-7851 indicator, else its returned code.</summary>
        /// <remarks>
        /// A pending indicator replaces the returned code, so non-empty returned code makes the creation invalid, and the
        /// EIP-3541 prefix check is skipped for the indicator it deposits.
        /// </remarks>
        internal static ReadOnlyMemory<byte> SelectDepositCode(IReleaseSpec spec, ReadOnlyMemory<byte> output, byte[]? pendingIndicator, out bool invalidCode)
        {
            if (pendingIndicator is not null)
            {
                invalidCode = !output.IsEmpty;
                return pendingIndicator;
            }

            invalidCode = CodeIsInvalid(spec, output);
            return output;
        }

        /// <summary>Whether <paramref name="gasAvailable"/> pays the code deposit priced by <see cref="CalculateCost{TGasPolicy}(IReleaseSpec, int, in TGasPolicy, out ulong, out long)"/>.</summary>
        /// <param name="gas">The gas of the creating frame, which decides how much state gas spills into regular gas.</param>
        /// <param name="gasAvailable">The regular gas left to pay the deposit.</param>
        /// <param name="executionCost">The execution part of the deposit cost.</param>
        /// <param name="stateCost">The state part of the deposit cost.</param>
        /// <param name="stateSpill">The state gas the reservoir does not cover, paid from <paramref name="gasAvailable"/>.</param>
        internal static bool HasGasForDeposit<TGasPolicy>(in TGasPolicy gas, ulong gasAvailable, ulong executionCost, long stateCost, out ulong stateSpill)
            where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        {
            stateSpill = TGasPolicy.CalculateStateGasSpill(in gas, stateCost);
            return gasAvailable >= executionCost && gasAvailable - executionCost >= stateSpill;
        }

        /// <summary>Reports Geth's error for a code deposit that fails its size limit or its deposit gas.</summary>
        /// <remarks>
        /// Before EIP-8037, Geth charges the deposit before it checks the EIP-170 size (go-ethereum #33601), so oversized
        /// code the frame cannot pay for runs out of code storage gas; from EIP-8037 the size is checked first. Every order
        /// fails the frame alike, so it changes only the reported error. The pre-EIP-8037 price repeats
        /// <see cref="CalculateCost(IReleaseSpec, int)"/>, which prices no oversized code.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void TraceCodeDepositError(ITxTracer txTracer, IReleaseSpec spec, int codeLength, ulong gasAvailable, bool hasEnoughGas)
        {
            if (spec.LimitCodeSize && codeLength > spec.MaxCodeSize
                && (spec.IsEip8037Enabled || gasAvailable >= GasCostOf.CodeDeposit * (ulong)codeLength))
            {
                txTracer.ReportCodeDepositError(string.Create(CultureInfo.InvariantCulture,
                    $"max code size exceeded: code size {codeLength} limit {spec.MaxCodeSize}"));
            }
            else if (!hasEnoughGas)
            {
                txTracer.ReportCodeDepositError("contract creation code storage out of gas");
            }
        }

        /// <summary>
        /// Whether the initcode of <paramref name="createdAccount"/> adopted code through SETCODEFROM (EIP-8298).
        /// </summary>
        /// <remarks>
        /// When it did, creation completion ignores the initcode's return data: it is not validated, installed or
        /// charged code-deposit gas. Checked only under EIP-8298, the one way a created account gets code early.
        /// </remarks>
        internal static bool HasAdoptedCode(IReleaseSpec spec, IWorldState worldState, Address createdAccount)
            => SpecFlags.Eip8298(spec) && worldState.GetCodeHash(createdAccount) != ValueKeccak.OfAnEmptyString;
    }
}
