// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.Tracing;

/// <summary>Receives the EIP-8037 state-gas reservoir an action is entered with and its net state gas.</summary>
public interface ITraceActionStateGas : ITxTracer
{
    /// <summary>Sets the state-gas reservoir of the action reported next.</summary>
    void ReportActionStateGasReservoir(ulong reservoir);

    /// <summary>Reports the net state charge of a successful nested action.</summary>
    void ReportActionStateGasUsed(long stateGasUsed);
}
