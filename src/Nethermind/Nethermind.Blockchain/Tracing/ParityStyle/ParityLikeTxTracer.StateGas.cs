// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Evm.Tracing;

namespace Nethermind.Blockchain.Tracing.ParityStyle;

/// <remarks>
/// From Amsterdam (EIP-8037) every call and creation reports the state-gas reservoir it is entered with, and its result
/// the signed net state gas it used, zero when it reverted. Its <c>gasUsed</c> is execution gas alone, so state gas
/// that spilled into the execution budget is taken out of it, as it is out of an operation's <c>cost</c>. A
/// <c>vmTrace</c> operation reports the state gas it charged and the reservoir it left. An EIP-8141 frame transaction
/// reports none of these, only the execution gas, which its state gas never spills into.
/// </remarks>
public partial class ParityLikeTxTracer : ITraceActionStateGas, ITraceOperationStateGas, ITraceOperationRemainingStateGas
{
    private ulong? _nextActionStateGasReservoir;
    private ulong? _collidedCreationGas;
    private ulong _operationStateGasReservoir;
    private (long Used, ulong Reservoir)? _endingActionStateGas;

    void ITraceActionStateGas.ReportActionStateGasReservoir(ulong reservoir)
    {
        if (_frameTx is null) _nextActionStateGasReservoir = reservoir;
    }

    void ITraceActionStateGas.ReportCollidedCreationGas(ulong gas) => _collidedCreationGas = gas;

    void ITraceActionStateGas.ReportActionStateGasUsed(long stateGasUsed, ulong stateGasReservoir) =>
        _endingActionStateGas = (stateGasUsed, stateGasReservoir);

    void ITraceOperationStateGas.ReportOperationStateGasReservoir(ulong reservoir) => _operationStateGasReservoir = reservoir;

    void ITraceOperationStateGas.ReportOperationStateGasCost(long stateGasCost)
    {
        if (_frameTx is null) SetOperationStateGasCost(stateGasCost);
    }

    void ITraceOperationRemainingStateGas.ReportOperationRemainingStateGas(ulong reservoir)
    {
        if (_frameTx is null) SetOperationRemainingStateGas(reservoir);
    }

    protected virtual void SetOperationStateGasCost(long stateGasCost)
    {
        if (_currentOperation is not null) _currentOperation.StateGasCost = stateGasCost;
    }

    protected virtual void SetOperationRemainingStateGas(ulong reservoir)
    {
        if (_currentOperation is not null) _currentOperation.StateUsed = reservoir;
    }

    /// <summary>The part of the current operation's state charge that its reservoir could not pay.</summary>
    /// <remarks>It was taken from the execution gas left, which therefore overstates the operation's execution cost.</remarks>
    private ulong GetSpilledStateGas(long stateGasCost) =>
        stateGasCost > 0 && (ulong)stateGasCost > _operationStateGasReservoir ? (ulong)stateGasCost - _operationStateGasReservoir : 0;

    private ulong? TakeNextActionStateGasReservoir()
    {
        ulong? reservoir = _nextActionStateGasReservoir;
        _nextActionStateGasReservoir = null;
        return reservoir;
    }

    /// <summary>Sets the gas used by an action that returned or reverted with <paramref name="gasLeft"/>.</summary>
    /// <remarks>
    /// An action that reported no state gas, such as a value transfer or a precompile call, used none and left its
    /// reservoir as it found it.
    /// </remarks>
    private void SetResultGas(ParityTraceAction action, ParityTraceResult result, ulong gasLeft, bool reverted)
    {
        (long stateGasUsed, ulong reservoirLeft) = _endingActionStateGas ?? (0, action.StateGasReservoir ?? 0);
        _endingActionStateGas = null;

        if (action.StateGasReservoir is not { } reservoir)
        {
            result.GasUsed = action.Gas - gasLeft;
            return;
        }

        Int128 executionGasUsed = (Int128)action.Gas - gasLeft + reservoir - reservoirLeft - stateGasUsed;
        result.GasUsed = (ulong)Int128.Max(0, executionGasUsed);
        result.StateGasUsed = reverted ? 0 : stateGasUsed;
    }
}
