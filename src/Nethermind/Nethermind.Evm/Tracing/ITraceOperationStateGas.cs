// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.Tracing;

/// <summary>Receives an opcode's EIP-8037 state gas, which its remaining gas does not show.</summary>
public interface ITraceOperationStateGas : ITxTracer
{
    /// <summary>Sets the state-gas reservoir left before the current opcode.</summary>
    void ReportOperationStateGasReservoir(ulong reservoir);

    /// <summary>
    /// Sets the net state gas the current opcode charged, or refilled when negative, before entering any child frame.
    /// </summary>
    void ReportOperationStateGasCost(long stateGasCost);
}
