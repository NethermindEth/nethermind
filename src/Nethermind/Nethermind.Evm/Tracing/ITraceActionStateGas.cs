// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.Tracing;

/// <summary>Receives the EIP-8037 state-gas reservoir an action is entered with and its net state gas.</summary>
public interface ITraceActionStateGas : ITxTracer
{
    /// <summary>Sets the state-gas reservoir of the action reported next.</summary>
    void ReportActionStateGasReservoir(ulong reservoir);

    /// <summary>
    /// Sets the execution gas of a transaction's creation that collides with an existing account, for which no action
    /// is reported.
    /// </summary>
    void ReportCollidedCreationGas(ulong gas) { }

    /// <summary>
    /// Sets the state gas of the action that returns or reverts next, before its end is reported.
    /// </summary>
    /// <param name="stateGasUsed">
    /// The signed net state gas of the action and its descendants, negative for a net refill. Charges funded by
    /// execution gas count, as does a creation's code deposit; charges made before the action was entered do not.
    /// </param>
    /// <param name="stateGasReservoir">The state-gas reservoir the action leaves.</param>
    /// <remarks>
    /// The gas left that the end reports includes neither pool's state gas, so the execution gas the action used is
    /// its gas less the gas left, plus the reservoir it was entered with less <paramref name="stateGasReservoir"/>,
    /// less <paramref name="stateGasUsed"/>.
    /// </remarks>
    void ReportActionStateGasUsed(long stateGasUsed, ulong stateGasReservoir);
}
