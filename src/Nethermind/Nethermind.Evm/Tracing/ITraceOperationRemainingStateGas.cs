// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.Tracing;

/// <summary>Receives the EIP-8037 state-gas reservoir an opcode leaves.</summary>
public interface ITraceOperationRemainingStateGas : ITxTracer
{
    /// <summary>Sets the state-gas reservoir left after the current opcode, after any child frame it entered returned.</summary>
    void ReportOperationRemainingStateGas(ulong reservoir);
}
